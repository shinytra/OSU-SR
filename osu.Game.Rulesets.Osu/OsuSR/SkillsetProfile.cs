// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using osu.Game.Beatmaps;
using osu.Game.Beatmaps.ControlPoints;
using osu.Game.Beatmaps.Timing;
using osu.Game.OsuSR;
using osu.Game.Rulesets.Difficulty.Utils;
using osu.Game.Rulesets.Mods;

namespace osu.Game.Rulesets.Osu.OsuSR
{
    /// <summary>When a note starts and ends (ms, map time).</summary>
    public readonly record struct NoteSpan(double StartTime, double EndTime);

    /// <summary>
    /// What lazer's evaluators give for each note of a map: all that the difficulties of the skillsets are made of (see <see cref="SkillsetProfile.Difficulties"/>).
    /// </summary>
    /// <remarks>
    /// OSU SR: single precision (7 digits), always, not only once saved: a map gives the very same sections whether it was just analysed or read from the <see cref="AnalysisCache"/>.
    /// These are kept rather than the difficulties: they are fewer, and how the difficulties are made of them can change without analysing the maps again.
    /// </remarks>
    public class NoteValues
    {
        public static readonly NoteValues EMPTY = new NoteValues();

        /// <summary>Snap aim, flow aim and agility, with the multipliers of the aim skill.</summary>
        public float[] Snap { get; init; } = Array.Empty<float>();

        public float[] Flow { get; init; } = Array.Empty<float>();
        public float[] Agility { get; init; } = Array.Empty<float>();
        public float[] Rhythm { get; init; } = Array.Empty<float>();

        /// <summary>Tapping, rhythm included, with the multiplier of the speed skill but without strains: a note's own difficulty, not what the notes before it add.</summary>
        public float[] Speed { get; init; } = Array.Empty<float>();

        /// <summary>What the sliders add to the aim strain.</summary>
        public float[] Sliders { get; init; } = Array.Empty<float>();

        public float[] Reading { get; init; } = Array.Empty<float>();

        /// <summary>Every array, in the order they are saved.</summary>
        internal IEnumerable<float[]> All => new[] { Snap, Flow, Agility, Rhythm, Speed, Sliders, Reading };

        internal static double Finite(double value) => double.IsFinite(value) && value > 0 ? value : 0;
    }

    /// <summary>
    /// All that finding the sections of a map needs to know about it: when its notes are, their patterns and difficulties, and the tempos.
    /// <see cref="Difficulties"/>[skillset][i] is the difficulty of <see cref="Objects"/>[i] for that skillset, and <see cref="Patterns"/>[i] what it is.
    /// </summary>
    /// <remarks>
    /// The first hit object of a map has no difficulty value, so it is not included.
    /// Made by <see cref="SkillsetSegmentFinder.Analyse"/>, or read back from the <see cref="AnalysisCache"/>, which doesn't need the map (see <see cref="Serialize"/>).
    /// </remarks>
    public class SkillsetProfile
    {
        public IReadOnlyList<NoteSpan> Objects { get; }

        public IReadOnlyList<NotePattern> Patterns { get; }

        public NoteValues Values { get; }

        public IReadOnlyDictionary<Skillset, IReadOnlyList<double>> Difficulties { get; }

        /// <summary>
        /// How hard each of <see cref="Objects"/> is, whatever its skillset (aim and tapping together): the one scale on which notes of different skillsets compare.
        /// </summary>
        public IReadOnlyList<double> NoteDifficulties { get; }

        /// <summary>The map's tempos (its timing points; other control points may be missing).</summary>
        public ControlPointInfo Timing { get; }

        /// <summary>Star rating of the whole map, with the mods it was analysed with.</summary>
        public double StarRating { get; }

        /// <summary>How long (ms, map time) the map has notes to play, breaks left out.</summary>
        public double PlayedLength { get; }

        /// <summary>The measurements the patterns come from. Only when the map was just analysed: they are not saved.</summary>
        public IReadOnlyList<NoteFeatures> Notes { get; init; } = Array.Empty<NoteFeatures>();

        /// <summary>The converted map, with the mods applied. Only when it was just analysed.</summary>
        public IBeatmap? Beatmap { get; init; }

        /// <summary>The mods it was analysed with.</summary>
        public IReadOnlyList<Mod> Mods { get; init; } = Array.Empty<Mod>();

        public SkillsetProfile(IReadOnlyList<NoteSpan> objects, IReadOnlyList<NotePattern> patterns, NoteValues values, ControlPointInfo timing, double starRating)
        {
            Objects = objects;
            Patterns = patterns;
            Values = values;
            Timing = timing;
            StarRating = starRating;
            PlayedLength = objects.Zip(objects.Skip(1), (a, b) => b.StartTime - a.StartTime).Where(gap => gap < SkillsetSegmentFinder.BREAK_GAP).Sum();

            double[] snapOrFlow = new double[objects.Count];
            double[] speed = new double[objects.Count];
            double[] agility = new double[objects.Count];
            double[] alt = new double[objects.Count];
            double[] fingerControl = new double[objects.Count];
            double[] tech = new double[objects.Count];
            double[] sliders = new double[objects.Count];
            double[] reading = new double[objects.Count];
            double[] overall = new double[objects.Count];

            for (int i = 0; i < objects.Count; i++)
            {
                double snap = values.Snap[i];
                double flow = values.Flow[i];
                double rhythm = values.Rhythm[i];

                agility[i] = values.Agility[i];
                // OSU SR: the notes' own difficulty, not lazer's strain: that one takes seconds to build up, which made the first bars of a stream look easier than the rest of it
                // (and cut them off).
                speed[i] = values.Speed[i];
                sliders[i] = values.Sliders[i];
                reading[i] = values.Reading[i];

                // Aimed the easier way (snapped or flowed), which the aim skill does with a smooth step.
                double aim = NoteValues.Finite(Math.Min(DiffUtils.Norm(1.2, snap, agility[i]), flow) * 1.12);

                snapOrFlow[i] = Math.Max(snap, flow);
                alt[i] = speed[i] + flow;
                fingerControl[i] = speed[i] * rhythm;
                tech[i] = aim * rhythm;

                // The whole note, whatever its skillset. (Strains would give an easy note the difficulty of the hard ones before it.)
                overall[i] = DiffUtils.Norm(1.1, aim, speed[i]);
            }

            NoteDifficulties = overall;
            Difficulties = new Dictionary<Skillset, IReadOnlyList<double>>
            {
                // Jumps are snaps, and wide moves at any angle when slow: the harder of the two evaluators.
                [Skillset.Jumps] = snapOrFlow,
                [Skillset.Streams] = speed,
                [Skillset.SpacedStreams] = agility,
                [Skillset.Bursts] = speed,
                // Alt is tapping, and flowing aim at that speed.
                [Skillset.Alt] = alt,
                [Skillset.FingerControl] = fingerControl,
                [Skillset.Tech] = tech,
                [Skillset.Sliders] = sliders,
                // Low AR is chosen by how hard it is to read, not by how hard its notes are.
                [Skillset.LowAr] = reading,
                [Skillset.Reading] = reading,
            };
        }

        /// <summary>
        /// The profile in a compact form (about 23 bytes per note). Times are kept exactly: the notes of a section are found by theirs.
        /// Any change to the format needs another <see cref="AnalysisCache.PROFILE_VERSION"/>.
        /// </summary>
        public byte[] Serialize()
        {
            using var buffer = new MemoryStream();

            using (var compressed = new BrotliStream(buffer, CompressionLevel.Fastest, true))
            using (var writer = new BinaryWriter(compressed, Encoding.UTF8))
            {
                writer.Write(StarRating);
                writer.Write(Timing.TimingPoints.Count);

                foreach (var point in Timing.TimingPoints)
                {
                    writer.Write(point.Time);
                    writer.Write(point.BeatLength);
                    writer.Write(point.TimeSignature.Numerator);
                }

                writer.Write(Objects.Count);

                // Column by column, and byte by byte of each: what is alike comes together, which is what makes it compress.
                writeColumn(writer, 8, i => BitConverter.DoubleToUInt64Bits(Objects[i].StartTime));
                // (0 for a circle.)
                writeColumn(writer, 8, i => BitConverter.DoubleToUInt64Bits(Objects[i].EndTime) ^ BitConverter.DoubleToUInt64Bits(Objects[i].StartTime));
                writeColumn(writer, 4, i => (uint)Patterns[i]);

                foreach (float[] values in Values.All)
                    writeColumn(writer, 4, i => BitConverter.SingleToUInt32Bits(values[i]));
            }

            return buffer.ToArray();
        }

        private void writeColumn(BinaryWriter writer, int size, Func<int, ulong> valueAt)
        {
            byte[] column = new byte[size * Objects.Count];

            for (int i = 0; i < Objects.Count; i++)
            {
                ulong value = valueAt(i);

                for (int b = 0; b < size; b++)
                    column[b * Objects.Count + i] = (byte)(value >> (8 * b));
            }

            writer.Write(column);
        }

        /// <summary>Reads what <see cref="Serialize"/> wrote. Null if it can't be read.</summary>
        public static SkillsetProfile? Deserialize(byte[] data, IReadOnlyList<Mod> mods)
        {
            try
            {
                using var reader = new BinaryReader(new BrotliStream(new MemoryStream(data), CompressionMode.Decompress), Encoding.UTF8);

                double stars = reader.ReadDouble();
                var timing = new ControlPointInfo();
                int points = reader.ReadInt32();

                for (int i = 0; i < points; i++)
                {
                    double time = reader.ReadDouble();
                    timing.Add(time, new TimingControlPoint { BeatLength = reader.ReadDouble(), TimeSignature = new TimeSignature(reader.ReadInt32()) });
                }

                int count = reader.ReadInt32();
                ulong[] starts = readColumn(reader, 8, count);
                ulong[] ends = readColumn(reader, 8, count);
                var objects = new NoteSpan[count];

                for (int i = 0; i < count; i++)
                    objects[i] = new NoteSpan(BitConverter.UInt64BitsToDouble(starts[i]), BitConverter.UInt64BitsToDouble(ends[i] ^ starts[i]));

                var patterns = readColumn(reader, 4, count).Select(p => (NotePattern)p).ToArray();

                // (In the order of NoteValues.All.)
                var values = new NoteValues
                {
                    Snap = readFloats(),
                    Flow = readFloats(),
                    Agility = readFloats(),
                    Rhythm = readFloats(),
                    Speed = readFloats(),
                    Sliders = readFloats(),
                    Reading = readFloats(),
                };

                return new SkillsetProfile(objects, patterns, values, timing, stars) { Mods = mods };

                float[] readFloats() => readColumn(reader, 4, count).Select(v => BitConverter.UInt32BitsToSingle((uint)v)).ToArray();
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or InvalidOperationException or ArgumentException or OverflowException)
            {
                return null;
            }
        }

        private static ulong[] readColumn(BinaryReader reader, int size, int count)
        {
            byte[] column = reader.ReadBytes(size * count);

            if (column.Length < size * count)
                throw new EndOfStreamException();

            ulong[] values = new ulong[count];

            for (int i = 0; i < count; i++)
            {
                for (int b = 0; b < size; b++)
                    values[i] |= (ulong)column[b * count + i] << (8 * b);
            }

            return values;
        }
    }
}
