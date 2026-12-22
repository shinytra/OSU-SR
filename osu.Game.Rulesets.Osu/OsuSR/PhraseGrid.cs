// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.


using System;
using System.Collections.Generic;
using System.Linq;
using osu.Game.Beatmaps.ControlPoints;

namespace osu.Game.Rulesets.Osu.OsuSR
{
    /// <summary>
    /// The times a map's segments can start and end at: its bar lines, or every second without timing. Made once per map.
    /// </summary>
    internal class PhraseGrid
    {
        /// <summary>Bars are doubled, or halved, for the steps of the grid to be about this long (ms) at least, whatever the tempo.</summary>
        private const double minimum_step = 1_000;

        private const double maximum_step = 2_500;

        /// <summary>An object this close (ms) to an edge is on it.</summary>
        private const double leniency = 5;

        private readonly IReadOnlyList<NoteSpan> objects;

        /// <summary>The first object at or after each edge.</summary>
        private readonly int[] firstAt;

        /// <summary>The last object at or before each edge. A segment ends with the note on its last bar line, a downbeat.</summary>
        private readonly int[] lastAt;

        private readonly double[] dead;
        private readonly int[] breaks;

        /// <summary>In ms, in order.</summary>
        public IReadOnlyList<double> Edges { get; }

        public double LongestStep { get; }

        public PhraseGrid(SkillsetProfile profile, ControlPointInfo? timing)
        {
            objects = profile.Objects;
            Edges = objects.Count == 0 ? Array.Empty<double>() : edgesOf(objects[0].StartTime, objects[^1].StartTime, timing);
            LongestStep = Edges.Count < 2 ? 0 : Math.Min(maximum_step, Edges.Zip(Edges.Skip(1), (a, b) => b - a).Max());

            firstAt = new int[Edges.Count];
            lastAt = new int[Edges.Count];

            for (int e = 0, first = 0, last = -1; e < Edges.Count; e++)
            {
                while (first < objects.Count && objects[first].StartTime < Edges[e] - leniency)
                    first++;

                while (last + 1 < objects.Count && objects[last + 1].StartTime <= Edges[e] + leniency)
                    last++;

                firstAt[e] = first;
                lastAt[e] = last;
            }

            dead = new double[Math.Max(1, objects.Count)];
            breaks = new int[dead.Length];

            for (int i = 1; i < objects.Count; i++)
            {
                double gap = objects[i].StartTime - objects[i - 1].EndTime;
                dead[i] = dead[i - 1] + Math.Max(0, gap - SkillsetSegmentFinder.DEAD_GAP);
                breaks[i] = breaks[i - 1] + (gap >= SkillsetSegmentFinder.BREAK_GAP ? 1 : 0);
            }
        }

        public (int First, int Last) ObjectsBetween(int from, int to) => (firstAt[from], lastAt[to]);

        /// <summary>How long (ms) nothing happens between two objects, over <see cref="SkillsetSegmentFinder.DEAD_GAP"/> each time.</summary>
        public double DeadTime(int first, int last) => dead[last] - dead[first];

        public bool HasBreak(int first, int last) => breaks[last] > breaks[first];

        private static List<double> edgesOf(double start, double end, ControlPointInfo? timing)
        {
            var edges = new List<double>();
            var points = timing?.TimingPoints ?? (IReadOnlyList<TimingControlPoint>)Array.Empty<TimingControlPoint>();

            // The tempo of the first object, then each one until the next. (The first timing point goes for what is before it too.)
            int index = 0;
            while (index + 1 < points.Count && points[index + 1].Time <= start)
                index++;

            double from = start;

            while (true)
            {
                double until = index + 1 < points.Count ? Math.Min(points[index + 1].Time, end) : end;
                double origin = start;
                double step = minimum_step;

                if (index < points.Count && points[index].BeatLength > 0)
                {
                    origin = points[index].Time;
                    step = stepOf(points[index]);
                }

                // From the line at or before the first object to the line at or after the last one.
                for (double line = origin + Math.Floor((from - origin) / step + 1e-6) * step; ; line += step)
                {
                    bool isLast = until >= end;

                    if (isLast ? line >= until + step - 1e-3 : line >= until - 1e-3)
                        break;

                    // Tempo changes in the middle of a bar start a new one: lines too close to each other don't make a step. The new tempo's line stays.
                    if (edges.Count > 0 && line - edges[^1] < minimum_step / 2)
                    {
                        if (line <= edges[^1] || line != origin)
                            continue;

                        edges.RemoveAt(edges.Count - 1);
                    }

                    edges.Add(line);
                }

                if (until >= end)
                    return edges;

                from = until;
                index++;
            }
        }

        private static double stepOf(TimingControlPoint point)
        {
            double step = point.BeatLength * point.TimeSignature.Numerator;

            while (step < minimum_step)
                step *= 2;

            // Slow maps have very long bars: half bars, then beats.
            while (step > maximum_step && step / 2 >= point.BeatLength * 0.99)
                step /= 2;

            return step;
        }

        /// <summary>The difficulty per second of a skillset's notes in each step of the grid.</summary>
        public StepRates RatesOf(SkillsetSums sums)
        {
            double[] rates = new double[Math.Max(0, Edges.Count - 1)];

            for (int e = 0; e < rates.Length; e++)
            {
                // (A note on an edge belongs to the step that starts there.)
                int first = firstAt[e];
                int last = firstAt[e + 1] - 1;
                rates[e] = last < first ? 0 : sums.Difficulty(first, last) / ((Edges[e + 1] - Edges[e]) / 1000);
            }

            return new StepRates(Edges, rates);
        }
    }
}
