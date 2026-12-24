// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;
using osu.Framework.Platform;

namespace osu.Game.OsuSR
{
    /// <summary>
    /// What is expensive to work out about a map and doesn't depend on how its sections are chosen, kept between sessions under the <see cref="SegmentCache"/>.
    /// </summary>
    /// <remarks>
    /// OSU SR: there are three layers, each with its own version, from the most expensive to the cheapest:
    /// <list type="number">
    /// <item>
    /// The profiles (<see cref="PROFILE_VERSION"/>), per map and mods: the notes' times, their patterns and the values of lazer's evaluators, the map's tempos and star rating.
    /// Needs the map's file and a whole difficulty calculation.
    /// </item>
    /// <item>
    /// The ratings (<see cref="RATING_VERSION"/>), per map, mods and bounds: the raw stars of a section, and of the notes of each of its skillsets.
    /// Needs the map's file, converted, and a difficulty calculation of the section for each.
    /// </item>
    /// <item>
    /// The sections (<see cref="SegmentCache.VERSION"/>), per map, mods, skillset and weights: chosen from the profile, labelled from the ratings.
    /// Needs neither the map nor lazer's difficulty calculation, but for sections with bounds that were never rated.
    /// </item>
    /// </list>
    /// So after a change:
    /// <list type="bullet">
    /// <item>to the skillsets' weights, the share of stars or notes a label needs (upwards), or <c>MAXIMUM_ABOVE_MAP</c>: no map is read;</item>
    /// <item>to the finder's floors, lengths, scoring, or how a skillset's difficulty is made of the evaluators' values: only the maps whose sections get other bounds are read,
    /// to rate those, and they are not analysed again;</item>
    /// <item>to how sections are rated, or which notes stand for a skillset: every map with a section is read and its sections rated, but not analysed;</item>
    /// <item>to the pattern classifier or lazer's evaluators: everything, as before.</item>
    /// </list>
    /// </remarks>
    public class AnalysisCache
    {
        /// <summary>
        /// Changes when a map's profile would: the pattern classifier, lazer's evaluators or star rating (an upstream update), what the finder records of a note, or the format.
        /// The ratings go with it (they are of the notes of a pattern).
        /// </summary>
        /// <remarks>2: more alt (moderate snaps at alt speed, runs of 5 notes, the first note of a run).</remarks>
        public const int PROFILE_VERSION = 2;

        /// <summary>
        /// Changes when the same section of the same map would get other raw stars: the section difficulty calculator, how long it goes on for,
        /// its history, or which notes are rated for a skillset.
        /// </summary>
        public const int RATING_VERSION = 1;

        /// <summary>The file of the profiles doesn't grow beyond this (bytes). A map of 800 notes takes about 18 kB, so that is over 50 000 maps, for one choice of mods.</summary>
        private const long maximum_profiles_size = 1L << 30;

        private const long maximum_ratings_size = 1L << 28;

        private const string directory = "osu-sr";

        private readonly BlobStore profiles;
        private readonly BlobStore ratings;

        private long profileHits;
        private long profileMisses;
        private long ratingHits;
        private long ratingMisses;

        /// <param name="storage">Where the files are kept (in the osu-sr folder).</param>
        /// <param name="profileVersion">Overrides <see cref="PROFILE_VERSION"/>, for tests.</param>
        /// <param name="ratingVersion">Overrides <see cref="RATING_VERSION"/>, for tests.</param>
        public AnalysisCache(Storage storage, int profileVersion = PROFILE_VERSION, int ratingVersion = RATING_VERSION)
        {
            storage = storage.GetStorageForDirectory(directory);
            profiles = new BlobStore(storage, "map-profiles.bin", profileVersion, maximum_profiles_size);
            ratings = new BlobStore(storage, "section-ratings.bin", profileVersion * 10_000 + ratingVersion, maximum_ratings_size);
        }

        /// <summary>How many profiles and section ratings were found, and how many had to be made, since this was created.</summary>
        public (long ProfileHits, long ProfileMisses, long RatingHits, long RatingMisses) Statistics
            => (Interlocked.Read(ref profileHits), Interlocked.Read(ref profileMisses), Interlocked.Read(ref ratingHits), Interlocked.Read(ref ratingMisses));

        /// <summary>The profile of a map as the ruleset wrote it, or null.</summary>
        /// <param name="mapHash">The hash of the map's file.</param>
        /// <param name="modsSignature">The mods it was analysed with (<see cref="SegmentCache.ModsSignature"/>).</param>
        public byte[]? GetProfile(string mapHash, string modsSignature)
        {
            byte[]? data = profiles.Get(key(mapHash, modsSignature));
            Interlocked.Increment(ref data == null ? ref profileMisses : ref profileHits);
            return data;
        }

        public void SetProfile(string mapHash, string modsSignature, byte[] data) => profiles.Set(key(mapHash, modsSignature), data);

        /// <summary>The ratings of every section of a map that was rated so far, whatever rules it was chosen by.</summary>
        public Dictionary<(double FirstObjectTime, double EndTime), SectionRating> GetRatings(string mapHash, string modsSignature)
        {
            var result = new Dictionary<(double, double), SectionRating>();

            if (ratings.Get(key(mapHash, modsSignature)) is not byte[] data)
                return result;

            using var reader = new BinaryReader(new MemoryStream(data), Encoding.UTF8);
            int count = reader.ReadInt32();

            for (int i = 0; i < count; i++)
            {
                var bounds = (reader.ReadDouble(), reader.ReadDouble());
                var rating = new SectionRating { Whole = readStars(reader), Alone = readStars(reader) };
                int skillsets = reader.ReadByte();

                for (int s = 0; s < skillsets; s++)
                    rating.Only[(Skillset)reader.ReadByte()] = reader.ReadDouble();

                result[bounds] = rating;
            }

            return result;
        }

        public void SetRatings(string mapHash, string modsSignature, IReadOnlyDictionary<(double FirstObjectTime, double EndTime), SectionRating> all)
        {
            using var buffer = new MemoryStream();

            using (var writer = new BinaryWriter(buffer, Encoding.UTF8, true))
            {
                writer.Write(all.Count);

                foreach (var ((first, end), rating) in all)
                {
                    writer.Write(first);
                    writer.Write(end);
                    writer.Write(rating.Whole ?? double.NaN);
                    writer.Write(rating.Alone ?? double.NaN);
                    writer.Write((byte)rating.Only.Count);

                    foreach (var (skillset, stars) in rating.Only)
                    {
                        writer.Write((byte)skillset);
                        writer.Write(stars);
                    }
                }
            }

            ratings.Set(key(mapHash, modsSignature), buffer.ToArray());
        }

        /// <summary>Counts a rating that was kept, or that had to be calculated.</summary>
        public void CountRating(bool found) => Interlocked.Increment(ref found ? ref ratingHits : ref ratingMisses);

        private static double? readStars(BinaryReader reader)
        {
            double stars = reader.ReadDouble();
            return double.IsNaN(stars) ? null : stars;
        }

        private static string key(string mapHash, string modsSignature) => $"{mapHash}|{modsSignature}";
    }

    /// <summary>The raw stars of a section: what lazer's difficulty calculation gives, before any bound, scale or weight. What wasn't needed yet is missing.</summary>
    public class SectionRating
    {
        /// <summary>The section on the scale of whole maps, not bounded by its map's stars.</summary>
        public double? Whole { get; set; }

        /// <summary>The section as a map of its own.</summary>
        public double? Alone { get; set; }

        /// <summary>The notes of a skillset of the section alone, as a map of their own.</summary>
        public Dictionary<Skillset, double> Only { get; } = new Dictionary<Skillset, double>();
    }
}
