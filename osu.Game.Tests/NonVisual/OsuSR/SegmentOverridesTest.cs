// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System.Collections.Generic;
using System.Linq;
using NUnit.Framework;
using osu.Framework.Testing;
using osu.Game.OsuSR;

namespace osu.Game.Tests.NonVisual.OsuSR
{
    [TestFixture]
    public class SegmentOverridesTest
    {
        private static MapSegment segment(Skillset skillset, double first, double end) => new MapSegment
        {
            Skillset = skillset,
            StartTime = first - 1000,
            FirstObjectTime = first,
            EndTime = end,
            ObjectCount = 50,
            StarRating = 5,
            Purity = 0.8,
            Labels = new[] { skillset },
            Scores = new Dictionary<Skillset, double> { [skillset] = 10 },
        };

        [Test]
        public void TestExcludedSectionIsLeftOutAndSurvivesRestartAndReindex()
        {
            using var storage = new TemporaryNativeStorage("osu-sr-overrides");
            var auto = segment(Skillset.Jumps, 10000, 20000);

            var overrides = new SegmentOverrides(storage);
            overrides.Exclude("map", overrides.Describe("map", new[] { auto }).Single());

            Assert.That(overrides.Apply("map", Skillset.Jumps, new[] { auto }), Is.Empty);
            Assert.That(overrides.Apply("other", Skillset.Jumps, new[] { auto }), Has.Count.EqualTo(1));

            // After a restart, and a new indexing that moved the section a little.
            var reloaded = new SegmentOverrides(storage);
            var moved = segment(Skillset.Jumps, 10500, 20500);
            Assert.That(reloaded.Apply("map", Skillset.Jumps, new[] { moved }), Is.Empty);
        }

        [Test]
        public void TestChangingTheSkillsetMovesTheSection()
        {
            using var storage = new TemporaryNativeStorage("osu-sr-overrides");
            var auto = segment(Skillset.Jumps, 10000, 20000);
            var overrides = new SegmentOverrides(storage);

            var entry = overrides.Describe("map", new[] { auto }).Single();
            overrides.Replace("map", entry, SegmentOverrides.Retarget(auto, Skillset.Streams, 12000, 18000, 6, 40));

            Assert.That(overrides.Apply("map", Skillset.Jumps, new[] { auto }), Is.Empty);

            var streams = overrides.Apply("map", Skillset.Streams, System.Array.Empty<MapSegment>()).Single();
            Assert.That(streams.Skillset, Is.EqualTo(Skillset.Streams));
            Assert.That(streams.Labels, Is.EqualTo(new[] { Skillset.Streams }));
            Assert.That(streams.FirstObjectTime, Is.EqualTo(12000));
            Assert.That(streams.StartTime, Is.EqualTo(11000));
            Assert.That(streams.StarRating, Is.EqualTo(6));
            Assert.That(streams.Score, Is.EqualTo(10));
        }

        [Test]
        public void TestRestoreAndManualSections()
        {
            using var storage = new TemporaryNativeStorage("osu-sr-overrides");
            var auto = segment(Skillset.Jumps, 10000, 20000);
            var overrides = new SegmentOverrides(storage);

            overrides.Exclude("map", overrides.Describe("map", new[] { auto }).Single());
            overrides.Restore("map", overrides.Describe("map", new[] { auto }).Single());
            Assert.That(overrides.Apply("map", Skillset.Jumps, new[] { auto }), Has.Count.EqualTo(1));
            Assert.That(overrides.HasOverrides("map"), Is.False);

            overrides.Add("map", SegmentOverrides.CreateManual(Skillset.JumpsStreams, 30000, 40000, 5.5, 60));
            var entries = overrides.Describe("map", new[] { auto });
            Assert.That(entries, Has.Count.EqualTo(2));
            Assert.That(entries[1].Auto, Is.Null);
            Assert.That(entries[1].Effective!.Labels, Is.EqualTo(new[] { Skillset.Jumps, Skillset.Streams }));

            // Excluding a section that only the player added deletes it.
            overrides.Exclude("map", entries[1]);
            Assert.That(overrides.Describe("map", new[] { auto }), Has.Count.EqualTo(1));
        }
    }
}
