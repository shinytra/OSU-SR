// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.Collections.Generic;
using System.Linq;
using NUnit.Framework;
using osu.Game.Beatmaps;
using osu.Game.Beatmaps.ControlPoints;
using osu.Game.OsuSR;
using osu.Game.Rulesets.Objects;
using osu.Game.Rulesets.Osu.Objects;
using osu.Game.Rulesets.Osu.OsuSR;
using osu.Game.Tests.Beatmaps;
using osuTK;

namespace osu.Game.Rulesets.Osu.Tests.OsuSR
{
    /// <summary>The finder's other thresholds (<see cref="FinderTuning"/>), and the counts of what each of them costs (<see cref="FinderFunnel"/>).</summary>
    [TestFixture]
    public class FinderTuningTest
    {
        private const double beat = 60_000 / 230.0;

        [TestCase(null)]
        [TestCase("")]
        [TestCase(" , ")]
        public void TestNoTuningIsTheGamesThresholds(string? text)
        {
            var tuning = FinderTuning.Parse(text);

            Assert.That(tuning.IsDefault);
            Assert.That(tuning.ToString(), Is.Empty);
            Assert.That(tuning.MaximumSections, Is.Null);
            Assert.That(tuning.AltMaximumJumpShare, Is.EqualTo(SkillsetCombinations.ALT_MAX_JUMP_SHARE));

            foreach (var skillset in Enum.GetValues<Skillset>())
            {
                Assert.That(tuning.MinimumShare(skillset), Is.EqualTo(SkillsetCombinations.MinimumShare(skillset)));
                Assert.That(tuning.NotesOnly(skillset), Is.False);
                Assert.That(tuning.MinimumOfBest(skillset), Is.EqualTo(SkillsetSegmentFinder.MINIMUM_OF_BEST));
                Assert.That(tuning.ReservedMinimumDifficulty(skillset), Is.EqualTo(SkillsetSegmentFinder.RESERVED_MINIMUM_DIFFICULTY));
                Assert.That(tuning.MinimumLength(skillset), Is.Null);
            }
        }

        [Test]
        public void TestParse()
        {
            var tuning = FinderTuning.Parse("Alt.Floor=0.45, alt.jump=0.3,alt.share=count,alt.minofbest=0.2,alt.reserve=0,alt.minlength=6,spacedstreams.floor=0.5,cap=6");

            Assert.That(tuning.IsDefault, Is.False);
            Assert.That(tuning.MaximumSections, Is.EqualTo(6));
            Assert.That(tuning.AltMaximumJumpShare, Is.EqualTo(0.3));
            Assert.That(tuning.MinimumShare(Skillset.Alt), Is.EqualTo(0.45));
            Assert.That(tuning.NotesOnly(Skillset.Alt));
            Assert.That(tuning.MinimumOfBest(Skillset.Alt), Is.EqualTo(0.2));
            Assert.That(tuning.ReservedMinimumDifficulty(Skillset.Alt), Is.Zero);
            Assert.That(tuning.MinimumLength(Skillset.Alt), Is.EqualTo(6000));
            Assert.That(tuning.MinimumShare(Skillset.SpacedStreams), Is.EqualTo(0.5));

            // The others keep theirs.
            Assert.That(tuning.MinimumShare(Skillset.Jumps), Is.EqualTo(SkillsetCombinations.MinimumShare(Skillset.Jumps)));
            Assert.That(tuning.NotesOnly(Skillset.Jumps), Is.False);

            Assert.That(tuning.ToString(), Is.EqualTo("alt.floor=0.45,alt.jump=0.3,alt.minlength=6,alt.minofbest=0.2,alt.reserve=0,alt.share=count,cap=6,spacedstreams.floor=0.5"));
            Assert.That(FinderTuning.Parse(tuning.ToString()).ToString(), Is.EqualTo(tuning.ToString()));
        }

        [TestCase("alt.flor=0.45")]
        [TestCase("al.floor=0.45")]
        [TestCase("floor=0.45")]
        [TestCase("alt.floor")]
        [TestCase("alt.floor=45")]
        [TestCase("alt.floor=nan")]
        [TestCase("alt.share=0.5")]
        [TestCase("alt.minlength=0")]
        [TestCase("jumps.jump=0.3")]
        [TestCase("cap=0")]
        [TestCase("cap=2.5")]
        [TestCase("alt.minrun=4")]
        [TestCase("cap=4,cap=5")]
        public void TestMistakesAreErrors(string text) => Assert.Throws<FormatException>(() => FinderTuning.Parse(text));

        [TestCase(FunnelRules.Length, FunnelStage.Matching)]
        [TestCase(FunnelRules.CountShare | FunnelRules.Break, FunnelStage.LongEnough)]
        [TestCase(FunnelRules.DifficultyShare, FunnelStage.CountShare)]
        [TestCase(FunnelRules.JumpLimit, FunnelStage.DifficultyShare)]
        [TestCase(FunnelRules.Break, FunnelStage.JumpLimit)]
        [TestCase(FunnelRules.None, FunnelStage.NoBreak)]
        public void TestStages(FunnelRules broken, FunnelStage stage)
        {
            var funnel = new FinderFunnel();
            funnel.Add(Skillset.Alt, new FunnelWindow(0, 1, 0.5, 0.5, 0.1, broken));

            Assert.That(funnel.Closest(Skillset.Alt)!.Stage, Is.EqualTo(stage));
            Assert.That(funnel.CountBreaking(Skillset.Alt, broken), Is.EqualTo(1));

            for (var s = FunnelStage.Matching; s <= FunnelStage.NoBreak; s++)
                Assert.That(funnel.Count(Skillset.Alt, s), Is.EqualTo(s <= stage ? 1 : 0), s.ToString());

            Assert.That(funnel.Count(Skillset.Jumps, FunnelStage.Matching), Is.Zero);
        }

        [Test]
        public void TestHighestShare()
        {
            var funnel = new FinderFunnel();
            funnel.Add(Skillset.Alt, new FunnelWindow(0, 1, 0.6, 0.4, 0.2, FunnelRules.DifficultyShare));
            funnel.Add(Skillset.Alt, new FunnelWindow(0, 1, 0.7, 0.65, 0.21, FunnelRules.JumpLimit));
            funnel.Add(Skillset.Alt, new FunnelWindow(0, 1, 0.9, 0.9, 0, FunnelRules.Break));

            Assert.That(funnel.HighestShare(Skillset.Alt, 0.15, true), Is.Zero);
            Assert.That(funnel.HighestShare(Skillset.Alt, 0.2, true), Is.EqualTo(0.6));
            Assert.That(funnel.HighestShare(Skillset.Alt, 0.2, false), Is.EqualTo(0.4));
            Assert.That(funnel.HighestShare(Skillset.Alt, 0.25, true), Is.EqualTo(0.7));
            Assert.That(funnel.HighestShare(Skillset.Alt, 1, false), Is.EqualTo(0.65));
            Assert.That(funnel.HighestShare(Skillset.Jumps, 1, true), Is.Zero);
        }

        [Test]
        public void TestFunnelCountsWithoutChangingAnything()
        {
            var profile = new SkillsetSegmentFinder().Analyse(altRuns(20, 0));
            var expected = new SkillsetSegmentFinder().SelectSegments(profile);

            var funnel = new FinderFunnel();
            var found = new SkillsetSegmentFinder { Funnel = funnel }.SelectSegments(profile);

            foreach (var skillset in Enum.GetValues<Skillset>())
                Assert.That(found[skillset].Select(s => s.ToString()), Is.EqualTo(expected[skillset].Select(s => s.ToString())));

            // All of it is alt: every long enough stretch gets to the end.
            Assert.That(funnel.Count(Skillset.Alt, FunnelStage.Notes), Is.GreaterThan(100));
            Assert.That(funnel.Count(Skillset.Alt, FunnelStage.NoBreak), Is.GreaterThan(0).And.EqualTo(funnel.Count(Skillset.Alt, FunnelStage.LongEnough)));
            Assert.That(funnel.Count(Skillset.Alt, FunnelStage.Picked), Is.EqualTo(new SkillsetSegmentFinder().FindSegments(profile, Skillset.Alt, 5).Count));
            Assert.That(funnel.Count(Skillset.Alt, FunnelStage.Selected), Is.EqualTo(expected[Skillset.Alt].Count(s => !s.Mixed)));
            Assert.That(funnel.Count(Skillset.Streams, FunnelStage.Matching), Is.Zero);
        }

        [Test]
        public void TestFunnelTellsTheJumpLimitAndTuningLiftsIt()
        {
            // Runs of 8 alt notes, then 4 wide jumps: over half of alt, but a third of jumps.
            var profile = new SkillsetSegmentFinder().Analyse(altRuns(12, 4));
            var funnel = new FinderFunnel();

            // (The jumps are the hard notes: on the notes alone, for the jump limit to be the only thing left.)
            var finder = new SkillsetSegmentFinder { Funnel = funnel, Tuning = FinderTuning.Parse("alt.share=count") };

            Assert.That(finder.FindSegments(profile, Skillset.Alt), Is.Empty);
            Assert.That(funnel.Count(Skillset.Alt, FunnelStage.DifficultyShare), Is.GreaterThan(0));
            Assert.That(funnel.Count(Skillset.Alt, FunnelStage.JumpLimit), Is.Zero);
            Assert.That(funnel.CountBreaking(Skillset.Alt, FunnelRules.JumpLimit), Is.GreaterThan(0));

            var tuned = new SkillsetSegmentFinder { Tuning = FinderTuning.Parse("alt.share=count,alt.jump=0.4") };
            Assert.That(tuned.FindSegments(profile, Skillset.Alt), Is.Not.Empty);
            // A regular part now: not one for combos.
            Assert.That(tuned.FindSegments(profile, Skillset.Alt).All(s => s.Purity >= SkillsetCombinations.MinimumShare(Skillset.Alt)));
        }

        [Test]
        public void TestShareOfTheNotesAlone()
        {
            var profile = new SkillsetSegmentFinder().Analyse(altRuns(12, 4));
            const string no_jump_limit = "alt.jump=1";

            var funnel = new FinderFunnel();
            Assert.That(new SkillsetSegmentFinder { Funnel = funnel, Tuning = FinderTuning.Parse(no_jump_limit) }.FindSegments(profile, Skillset.Alt), Is.Empty);
            Assert.That(funnel.CountBreaking(Skillset.Alt, FunnelRules.DifficultyShare), Is.GreaterThan(0));
            Assert.That(new SkillsetSegmentFinder { Tuning = FinderTuning.Parse($"{no_jump_limit},alt.share=count") }.FindSegments(profile, Skillset.Alt), Is.Not.Empty);
            Assert.That(new SkillsetSegmentFinder { Tuning = FinderTuning.Parse($"{no_jump_limit},alt.floor=0.05") }.FindSegments(profile, Skillset.Alt), Is.Not.Empty);
        }

        [Test]
        public void TestMinimumLengthAndCap()
        {
            // Passages of about 5 s of alt (under the 6 s of an alt section), with breaks between them.
            var objects = new List<HitObject>();
            for (int i = 0; i < 6; i++)
                objects.AddRange(Enumerable.Range(0, 32).Select(n => alt(i * 12_000 + n * beat / 2, n)));

            var profile = new SkillsetSegmentFinder().Analyse(createBeatmap(objects));
            Assert.That(new SkillsetSegmentFinder().FindSegments(profile, Skillset.Alt), Is.Empty);

            var shorter = new SkillsetSegmentFinder { Tuning = FinderTuning.Parse("alt.minlength=5") };
            Assert.That(shorter.SelectSegments(profile)[Skillset.Alt].Count(s => !s.Mixed), Is.EqualTo(5));

            var capped = new SkillsetSegmentFinder { Tuning = FinderTuning.Parse("alt.minlength=5,cap=2") };
            Assert.That(capped.SelectSegments(profile)[Skillset.Alt].Count(s => !s.Mixed), Is.EqualTo(2));
        }

        /// <summary>Runs of 8 notes at 130 ms, back and forth over a short distance, each followed by some slow wide jumps.</summary>
        private static TestWorkingBeatmap altRuns(int runs, int jumps)
        {
            var corners = new[] { new Vector2(60, 60), new Vector2(450, 60), new Vector2(450, 330), new Vector2(60, 330) };
            var objects = new List<HitObject>();
            double time = 0;

            for (int run = 0; run < runs; run++)
            {
                for (int i = 0; i < 8; i++, time += beat / 2)
                    objects.Add(alt(time, i));

                if (jumps > 0)
                    time += beat / 2;

                for (int i = 0; i < jumps; i++, time += beat)
                    objects.Add(new HitCircle { StartTime = time, Position = corners[i % 4] });
            }

            return createBeatmap(objects);
        }

        private static HitObject alt(double time, int index) => new HitCircle { StartTime = time, Position = new Vector2(200 + index % 2 * 40, 192) };

        private static TestWorkingBeatmap createBeatmap(List<HitObject> objects)
        {
            var beatmap = new Beatmap
            {
                BeatmapInfo =
                {
                    Ruleset = new OsuRuleset().RulesetInfo,
                    Difficulty = { CircleSize = 4, ApproachRate = 9, OverallDifficulty = 8 },
                },
                HitObjects = objects,
            };

            beatmap.ControlPointInfo.Add(0, new TimingControlPoint { BeatLength = beat });
            return new TestWorkingBeatmap(beatmap);
        }
    }
}
