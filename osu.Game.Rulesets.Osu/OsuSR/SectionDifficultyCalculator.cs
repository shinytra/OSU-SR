// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.Collections.Generic;
using System.Linq;
using osu.Game.Beatmaps;
using osu.Game.Rulesets.Difficulty.Preprocessing;
using osu.Game.Rulesets.Difficulty.Skills;
using osu.Game.Rulesets.Mods;
using osu.Game.Rulesets.Osu.Difficulty;
using osu.Game.Rulesets.Osu.Difficulty.Skills;

namespace osu.Game.Rulesets.Osu.OsuSR
{
    /// <summary>
    /// OSU SR: rates a part of a map on the scale of whole maps: the star rating of a map whose notes would be the part's, going on for <see cref="sustain"/>.
    /// </summary>
    /// <remarks>
    /// Lazer's star rating is made for whole maps. Rating 10 to 20 s as a map of their own undervalues them for reasons that have nothing to do with how hard they are to play:
    /// <list type="bullet">
    /// <item>strains start from zero and take seconds to build up, so here each skill first goes through the part once without counting it;</item>
    /// <item>the rhythm evaluator looks 5 s back, so the notes before the part are given as history (they aren't rated, whatever their difficulty);</item>
    /// <item>aim reduces its hardest 4 s and sums strain sections over time, speed and reading sum notes, and reading takes the first minute as memorised:
    /// a short part has little left. So its strain peaks last, and its notes repeat, as long as if the part went on for <see cref="sustain"/>.</item>
    /// </list>
    /// The evaluators, the sums and the star formula are lazer's own.
    /// </remarks>
    internal class SectionDifficultyCalculator : OsuDifficultyCalculator
    {
        private readonly double firstObjectTime;
        private readonly double sustain;

        /// <param name="beatmap">The map, cut to the notes of the part to rate, with some notes before it as history.</param>
        /// <param name="firstObjectTime">When the part starts (ms, map time). The objects before it, and the first one, are only history.</param>
        /// <param name="sustain">How many times its own length the part goes on for (1 or more).</param>
        public SectionDifficultyCalculator(IWorkingBeatmap beatmap, double firstObjectTime, double sustain)
            : base(new OsuRuleset().RulesetInfo, beatmap)
        {
            this.firstObjectTime = firstObjectTime;
            this.sustain = Math.Max(1, sustain);
        }

        protected override Skill[] CreateSkills(IBeatmap beatmap, Mod[] mods) => new Skill[]
        {
            new SectionAim(mods, true, firstObjectTime, sustain),
            new SectionAim(mods, false, firstObjectTime, sustain),
            new SectionSpeed(mods, firstObjectTime, sustain),
            new SectionReading(mods, firstObjectTime, sustain),
        };

        /// <summary>Goes through the part once before it is rated, so its strains are the ones it settles at, whatever is before it in the map.</summary>
        private class WarmUp
        {
            private readonly double firstObjectTime;
            private bool done;

            public WarmUp(double firstObjectTime)
            {
                this.firstObjectTime = firstObjectTime;
            }

            /// <summary>
            /// The difficulty of a note, or 0 for the ones before the part, and its first one: a note is rated by the move into it, and the move into the part isn't played
            /// (out of a stream, it can be harder than anything in the part). Lazer has none for the first note of a map either.
            /// </summary>
            public double Rate(DifficultyHitObject current, Func<DifficultyHitObject, double> difficultyOf)
            {
                if (current.BaseObject.StartTime < firstObjectTime + 0.5)
                    return 0;

                if (!done)
                {
                    done = true;

                    for (DifficultyHitObject? o = current; o != null; o = o.Next())
                        difficultyOf(o);
                }

                return difficultyOf(current);
            }
        }

        /// <summary>The notes of the part over and over, in order (the last time only up to what is left).</summary>
        private static List<double> repeat(List<double> difficulties, double times)
        {
            // Lazer leaves out the notes without difficulty too (here, that is also the history).
            var counted = difficulties.Where(d => d > 0).ToList();
            int total = (int)Math.Round(counted.Count * times);
            var result = new List<double>(total);

            for (int i = 0; i < total; i++)
                result.Add(counted[i % counted.Count]);

            return result;
        }

        private class SectionAim : Aim
        {
            private readonly WarmUp warmUp;
            private readonly double sustain;

            public SectionAim(Mod[] mods, bool includeSliders, double firstObjectTime, double sustain)
                : base(mods, includeSliders)
            {
                warmUp = new WarmUp(firstObjectTime);
                this.sustain = sustain;
            }

            protected override double StrainValueAt(DifficultyHitObject current) => warmUp.Rate(current, base.StrainValueAt);

            // The sum is an integral over the sorted peaks: a peak that lasts n times longer is the same as n times that peak.
            public override IEnumerable<StrainPeak> GetCurrentStrainPeaks()
                => base.GetCurrentStrainPeaks().Where(p => p.Value > 0).Select(p => new StrainPeak(p.Value, p.SectionLength * sustain));
        }

        private class SectionSpeed : Speed
        {
            private readonly WarmUp warmUp;
            private readonly double sustain;

            public SectionSpeed(Mod[] mods, double firstObjectTime, double sustain)
                : base(mods)
            {
                warmUp = new WarmUp(firstObjectTime);
                this.sustain = sustain;
            }

            protected override double ObjectDifficultyOf(DifficultyHitObject current) => warmUp.Rate(current, base.ObjectDifficultyOf);

            protected override List<double> GetTransformedDifficulties(List<double> difficulties) => base.GetTransformedDifficulties(repeat(difficulties, sustain));
        }

        private class SectionReading : Reading
        {
            private readonly WarmUp warmUp;
            private readonly double sustain;
            private double firstTime = double.NaN;
            private double lastTime;

            public SectionReading(Mod[] mods, double firstObjectTime, double sustain)
                : base(mods)
            {
                warmUp = new WarmUp(firstObjectTime);
                this.sustain = sustain;
            }

            private double reducedNoteCount;

            protected override double ReducedNoteCount => reducedNoteCount;

            protected override double ObjectDifficultyOf(DifficultyHitObject current)
            {
                double difficulty = warmUp.Rate(current, base.ObjectDifficultyOf);

                if (difficulty > 0)
                {
                    if (double.IsNaN(firstTime))
                        firstTime = current.StartTime;

                    lastTime = current.StartTime;
                }

                return difficulty;
            }

            protected override List<double> GetTransformedDifficulties(List<double> difficulties)
            {
                var repeated = repeat(difficulties, sustain);

                // The notes of the first minute, at the pace of the part.
                double length = (lastTime - firstTime) * sustain;
                reducedNoteCount = length > REDUCED_DIFFICULTY_DURATION ? repeated.Count * REDUCED_DIFFICULTY_DURATION / length : repeated.Count;

                return base.GetTransformedDifficulties(repeated);
            }
        }
    }
}
