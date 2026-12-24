// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.


using System;
using System.Collections.Generic;

namespace osu.Game.Rulesets.Osu.OsuSR
{
    /// <summary>
    /// Prefix sums of a skillset's matching notes and their difficulties, to score any window in constant time.
    /// </summary>
    internal class SkillsetSums
    {
        private readonly double[] difficulty;
        private readonly double[] matchingLoad;
        private readonly double[] load;
        private readonly int[] matching;
        private readonly IReadOnlyList<NoteSpan> objects;

        public SkillsetSums(SkillsetProfile profile, NotePattern patterns, IReadOnlyList<double> values)
        {
            objects = profile.Objects;

            difficulty = new double[objects.Count + 1];
            matching = new int[objects.Count + 1];
            matchingLoad = new double[objects.Count + 1];
            load = new double[objects.Count + 1];

            for (int i = 0; i < objects.Count; i++)
            {
                bool matches = (profile.Patterns[i] & patterns) != 0;
                difficulty[i + 1] = difficulty[i] + (matches ? values[i] : 0);
                matching[i + 1] = matching[i] + (matches ? 1 : 0);
                load[i + 1] = load[i] + profile.NoteDifficulties[i];
                matchingLoad[i + 1] = matchingLoad[i] + (matches ? profile.NoteDifficulties[i] : 0);
            }
        }

        public int Matching(int first, int last) => matching[last + 1] - matching[first];

        public bool Matches(int index) => matching[index + 1] > matching[index];

        public double Purity(int first, int last) => (double)Matching(first, last) / (last - first + 1);

        /// <summary>Share of the difficulty of the notes that is in the matching ones (their count share when nothing has any difficulty).</summary>
        public double WeightedShare(int first, int last)
        {
            double total = load[last + 1] - load[first];
            return total > 1e-9 ? Math.Clamp((matchingLoad[last + 1] - matchingLoad[first]) / total, 0, 1) : Purity(first, last);
        }

        /// <summary>Difficulty of all the notes, matching or not.</summary>
        public double Load(int first, int last) => load[last + 1] - load[first];

        /// <summary>Difficulty of the matching notes.</summary>
        public double Difficulty(int first, int last) => difficulty[last + 1] - difficulty[first];

        /// <summary>
        /// How much of a part is the skillset: the lower of its share of the notes (<see cref="Purity"/>) and of the difficulty (<see cref="WeightedShare"/>).
        /// </summary>
        /// <remarks>
        /// OSU SR: the lower one rather than a mean: with a mean, a part with too few notes of the skillset gets in because they are hard, or one whose hard notes
        /// are something else because it has many easy ones of the skillset. A part has to be mostly the skillset both ways, and Purity (what is shown,
        /// and what the session asks of it) is never under the skillset's minimum.
        /// </remarks>
        public double Share(int first, int last) => Math.Min(Purity(first, last), WeightedShare(first, last));

        /// <summary><see cref="Share(int, int)"/>, or the share of the notes alone (see <see cref="FinderTuning.NotesOnly"/>).</summary>
        public double Share(int first, int last, bool notesOnly) => notesOnly ? Purity(first, last) : Share(first, last);

        /// <summary>Difficulty of the matching notes per second, times their share.</summary>
        public double Score(int first, int last, double length)
        {
            // Divide by the full window length rather than the actual span, so that sparse windows don't get inflated scores.
            double seconds = Math.Max(length, objects[last].StartTime - objects[first].StartTime) / 1000;
            return Difficulty(first, last) / seconds * Share(first, last);
        }
    }
}
