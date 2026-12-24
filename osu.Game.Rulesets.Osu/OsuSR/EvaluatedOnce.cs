// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using osu.Game.Rulesets.Difficulty.Preprocessing;
using osu.Game.Rulesets.Osu.Difficulty.Evaluators;
using osu.Game.Rulesets.Osu.Difficulty.Evaluators.Aim;
using osu.Game.Rulesets.Osu.Difficulty.Evaluators.Speed;
using osu.Game.Rulesets.Osu.Difficulty.Preprocessing;
using osu.Game.Rulesets.Osu.Objects;

namespace osu.Game.Rulesets.Osu.OsuSR
{
    /// <summary>
    /// OSU SR: lazer's evaluators, called once per note and kept with it. They are most of what a difficulty calculation costs, and only depend on the note and the ones around it,
    /// but the same value was asked for many times: by both aim skills, by the <see cref="ObjectRecorder"/>, and by each of the two passes of <see cref="SectionDifficultyCalculator"/>.
    /// </summary>
    /// <remarks>The notes must all be there before the first call, as they are in a difficulty calculation: what follows a note counts too.</remarks>
    public static class EvaluatedOnce
    {
        /// <summary>What was already evaluated of a note (NaN: not yet).</summary>
        public class Values
        {
            public double Snap = double.NaN;
            public double SnapWithoutSliders = double.NaN;
            public double Flow = double.NaN;
            public double FlowWithoutSliders = double.NaN;
            public double Agility = double.NaN;
            public double Rhythm = double.NaN;
            public double Speed = double.NaN;
            public double Reading = double.NaN;
            public double ReadingHidden = double.NaN;
        }

        public static double Snap(DifficultyHitObject current, bool withSliders)
        {
            var values = valuesOf(current);

            if (withSliders || !slidersCount(current))
                return double.IsNaN(values.Snap) ? values.Snap = SnapAimEvaluator.EvaluateDifficultyOf(current, true) : values.Snap;

            return double.IsNaN(values.SnapWithoutSliders) ? values.SnapWithoutSliders = SnapAimEvaluator.EvaluateDifficultyOf(current, false) : values.SnapWithoutSliders;
        }

        public static double Flow(DifficultyHitObject current, bool withSliders)
        {
            var values = valuesOf(current);

            if (withSliders || !slidersCount(current))
                return double.IsNaN(values.Flow) ? values.Flow = FlowAimEvaluator.EvaluateDifficultyOf(current, true) : values.Flow;

            return double.IsNaN(values.FlowWithoutSliders) ? values.FlowWithoutSliders = FlowAimEvaluator.EvaluateDifficultyOf(current, false) : values.FlowWithoutSliders;
        }

        public static double Agility(DifficultyHitObject current)
        {
            var values = valuesOf(current);
            return double.IsNaN(values.Agility) ? values.Agility = AgilityEvaluator.EvaluateDifficultyOf(current) : values.Agility;
        }

        public static double Rhythm(DifficultyHitObject current)
        {
            var values = valuesOf(current);
            return double.IsNaN(values.Rhythm) ? values.Rhythm = RhythmEvaluator.EvaluateDifficultyOf(current) : values.Rhythm;
        }

        public static double Speed(DifficultyHitObject current)
        {
            var values = valuesOf(current);
            return double.IsNaN(values.Speed) ? values.Speed = SpeedEvaluator.EvaluateDifficultyOf(current) : values.Speed;
        }

        public static double Reading(DifficultyHitObject current, bool hidden)
        {
            var values = valuesOf(current);

            if (hidden)
                return double.IsNaN(values.ReadingHidden) ? values.ReadingHidden = ReadingEvaluator.EvaluateDifficultyOf(current, true) : values.ReadingHidden;

            return double.IsNaN(values.Reading) ? values.Reading = ReadingEvaluator.EvaluateDifficultyOf(current, false) : values.Reading;
        }

        private static Values valuesOf(DifficultyHitObject current) => ((OsuDifficultyHitObject)current).Evaluated;

        /// <summary>
        /// Whether the aim evaluators may give another value with sliders than without. They only look at them in this note and the one before it, and through the distances to both,
        /// so among circles one evaluation is enough. (TestEvaluatedOnce checks this against the evaluators.)
        /// </summary>
        private static bool slidersCount(DifficultyHitObject current)
        {
            if (current.BaseObject is Slider || current.LastObject is Slider)
                return true;

            var note = (OsuDifficultyHitObject)current;

            // (The exact same numbers, not about the same: the result has to be the same to the last bit.)
            return !note.LazyJumpDistance.Equals(note.JumpDistance)
                   || (note.Previous() is OsuDifficultyHitObject last && !last.LazyJumpDistance.Equals(last.JumpDistance));
        }
    }
}
