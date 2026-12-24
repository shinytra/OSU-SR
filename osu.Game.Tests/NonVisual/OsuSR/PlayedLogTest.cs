// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System.Collections.Generic;
using NUnit.Framework;
using osu.Framework.Testing;
using osu.Game.Beatmaps;
using osu.Game.OsuSR;

namespace osu.Game.Tests.NonVisual.OsuSR
{
    [TestFixture]
    public class PlayedLogTest
    {
        [Test]
        public void TestLineSaysWhyAndIsKept()
        {
            using var storage = new TemporaryNativeStorage("played-log");
            var map = new BeatmapInfo(new osu.Game.Rulesets.Osu.OsuRuleset().RulesetInfo, new BeatmapDifficulty(), new BeatmapMetadata { Artist = "A", Title = "T" }) { DifficultyName = "Insane" };
            var segment = new MapSegment
            {
                Skillset = Skillset.Jumps,
                StartTime = 1000,
                FirstObjectTime = 1000,
                EndTime = 11000,
                ObjectCount = 40,
                StarRating = 5,
                Scores = new Dictionary<Skillset, double> { [Skillset.Jumps] = 1 },
                Shares = new Dictionary<Skillset, double> { [Skillset.Jumps] = 0.8, [Skillset.Alt] = 0.1 },
            };

            PlayedLog.Add(storage, map, segment, null);
            PlayedLog.Add(storage, map, segment, new SectionRequest(new[] { Skillset.Jumps }, SkillsetMixMode.Alternate, false));

            var lines = PlayedLog.Read(storage);
            Assert.That(lines, Has.Count.EqualTo(2));
            Assert.That(lines[0], Does.Contain("A - T [Insane]").And.Contain("80 %").Or.Contain("80%"));
            Assert.That(lines[1], Does.Contain("jouée en"));
        }
    }
}
