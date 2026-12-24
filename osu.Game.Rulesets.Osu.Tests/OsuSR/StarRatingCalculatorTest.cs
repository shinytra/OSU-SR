// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System.Collections.Generic;
using System.Linq;
using NUnit.Framework;
using osu.Game.Beatmaps;
using osu.Game.Rulesets.Difficulty;
using osu.Game.Rulesets.Difficulty.Preprocessing;
using osu.Game.Rulesets.Mods;
using osu.Game.Rulesets.Osu.Difficulty;
using osu.Game.Rulesets.Osu.Difficulty.Evaluators;
using osu.Game.Rulesets.Osu.Difficulty.Evaluators.Aim;
using osu.Game.Rulesets.Osu.Difficulty.Evaluators.Speed;
using osu.Game.Rulesets.Osu.Mods;
using osu.Game.Rulesets.Osu.OsuSR;
using osu.Game.Tests.Beatmaps;

namespace osu.Game.Rulesets.Osu.Tests.OsuSR
{
    /// <summary>
    /// The shortcuts that make indexing fast must give what lazer gives, to the last bit. They rely on what its difficulty code looks like, so an upstream update can break them: these tests tell.
    /// </summary>
    [TestFixture]
    public class StarRatingCalculatorTest : DifficultyCalculatorTest
    {
        protected override string ResourceAssembly => "osu.Game.Rulesets.Osu.Tests";

        private static readonly string[] maps = { "801165", "diffcalc-test", "2593923", "old-stacking", "nan-slider", "zero-length-sliders", "very-fast-slider" };

        private static readonly Mod[][] mods =
        {
            System.Array.Empty<Mod>(),
            new Mod[] { new OsuModDoubleTime() },
            new Mod[] { new OsuModHardRock(), new OsuModHidden() },
            new Mod[] { new OsuModFlashlight(), new OsuModRelax() },
        };

        [Test]
        public void TestSameStarsAsTheFullCalculation([ValueSource(nameof(maps))] string name, [Range(0, 3)] int combination)
        {
            var working = GetBeatmap(name);
            double expected = CreateDifficultyCalculator(working).Calculate(mods[combination]).StarRating;

            Assert.That(new StarRatingCalculator(working).Calculate(mods[combination]).StarRating, Is.EqualTo(expected));
            Assert.That(new ProfilingDifficultyCalculator(working).Calculate(mods[combination]).StarRating, Is.EqualTo(expected));
        }

        [Test]
        public void TestEvaluatedOnce([ValueSource(nameof(maps))] string name)
        {
            foreach (var note in new ObjectsCalculator(GetBeatmap(name)).Create())
            {
                // Twice: what is evaluated, then what was kept.
                for (int i = 0; i < 2; i++)
                {
                    foreach (bool flag in new[] { false, true })
                    {
                        Assert.That(EvaluatedOnce.Snap(note, flag), Is.EqualTo(SnapAimEvaluator.EvaluateDifficultyOf(note, flag)), $"snap of {note.Index}, sliders: {flag}");
                        Assert.That(EvaluatedOnce.Flow(note, flag), Is.EqualTo(FlowAimEvaluator.EvaluateDifficultyOf(note, flag)), $"flow of {note.Index}, sliders: {flag}");
                        Assert.That(EvaluatedOnce.Reading(note, flag), Is.EqualTo(ReadingEvaluator.EvaluateDifficultyOf(note, flag)), $"reading of {note.Index}, hidden: {flag}");
                    }

                    Assert.That(EvaluatedOnce.Agility(note), Is.EqualTo(AgilityEvaluator.EvaluateDifficultyOf(note)), $"agility of {note.Index}");
                    Assert.That(EvaluatedOnce.Rhythm(note), Is.EqualTo(RhythmEvaluator.EvaluateDifficultyOf(note)), $"rhythm of {note.Index}");
                    Assert.That(EvaluatedOnce.Speed(note), Is.EqualTo(SpeedEvaluator.EvaluateDifficultyOf(note)), $"speed of {note.Index}");
                }
            }
        }

        private class ObjectsCalculator : OsuDifficultyCalculator
        {
            public ObjectsCalculator(IWorkingBeatmap beatmap)
                : base(new OsuRuleset().RulesetInfo, beatmap)
            {
            }

            public IReadOnlyList<DifficultyHitObject> Create()
                => CreateDifficultyHitObjects(WorkingBeatmap.GetPlayableBeatmap(new OsuRuleset().RulesetInfo), System.Array.Empty<Mod>()).ToList();
        }

        protected override DifficultyCalculator CreateDifficultyCalculator(IWorkingBeatmap beatmap) => new OsuDifficultyCalculator(new OsuRuleset().RulesetInfo, beatmap);

        protected override Ruleset CreateRuleset() => new OsuRuleset();
    }
}
