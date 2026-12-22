// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.


using System.Collections.Generic;
using osu.Game.Rulesets.Difficulty.Preprocessing;
using osu.Game.Rulesets.Difficulty.Skills;
using osu.Game.Rulesets.Mods;
using osu.Game.Rulesets.Osu.Difficulty.Evaluators.Aim;
using osu.Game.Rulesets.Osu.Difficulty.Evaluators.Speed;

namespace osu.Game.Rulesets.Osu.OsuSR
{
    /// <summary>
    /// Keeps every processed object, and the raw values of the evaluators that the aim and speed skills combine,
    /// so each skillset can use the one that fits it.
    /// </summary>
    internal class ObjectRecorder : Skill
    {
        public readonly List<DifficultyHitObject> Objects = new List<DifficultyHitObject>();
        public readonly List<double> Snap = new List<double>();
        public readonly List<double> Flow = new List<double>();
        public readonly List<double> Agility = new List<double>();
        public readonly List<double> Rhythm = new List<double>();

        /// <summary>Tapping difficulty of each note, as the skill has it but without strains (see <see cref="NoteValues.Speed"/>).</summary>
        public readonly List<double> Speed = new List<double>();

        public ObjectRecorder(Mod[] mods)
            : base(mods)
        {
        }

        protected override double ProcessInternal(DifficultyHitObject current)
        {
            Objects.Add(current);

            // Same multipliers as the aim skill, so the values are on the scale lazer uses.
            double snap = SnapAimEvaluator.EvaluateDifficultyOf(current, true) * 70.9;
            double flow = FlowAimEvaluator.EvaluateDifficultyOf(current, true) * 242.0;
            double agility = AgilityEvaluator.EvaluateDifficultyOf(current) * 2.35;
            double rhythm = RhythmEvaluator.EvaluateDifficultyOf(current);

            Snap.Add(snap);
            Flow.Add(flow);
            Agility.Add(agility);
            Rhythm.Add(rhythm);

            Speed.Add(NoteValues.Finite(SpeedEvaluator.EvaluateDifficultyOf(current) * rhythm * 1.16));
            return 0;
        }

        public override double DifficultyValue() => 0;
    }
}
