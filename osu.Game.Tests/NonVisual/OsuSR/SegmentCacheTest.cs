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
    public class SegmentCacheTest
    {
        private static MapSegment segment(double? stars = null) => new MapSegment
        {
            Skillset = Skillset.Jumps,
            StartTime = 1000,
            FirstObjectTime = 3000,
            EndTime = 15000,
            ObjectCount = 80,
            StarRating = stars,
            Purity = 0.8,
            Scores = new Dictionary<Skillset, double> { [Skillset.Jumps] = 12.5 },
        };

        [Test]
        public void TestSegmentsSurviveARestart()
        {
            using var storage = new TemporaryNativeStorage("osu-sr-cache");

            var cache = new SegmentCache(storage);
            Assert.That(cache.TryGet("abc", Skillset.Jumps, out _), Is.False);

            cache.Set("abc", Skillset.Jumps, new[] { segment(4.2) });
            cache.Set("abc", Skillset.Streams, System.Array.Empty<MapSegment>());
            cache.Save();

            var reloaded = new SegmentCache(storage);
            Assert.That(reloaded.TryGet("abc", Skillset.Jumps, out var jumps), Is.True);
            Assert.That(jumps, Has.Count.EqualTo(1));
            Assert.That(jumps[0].StarRating, Is.EqualTo(4.2));
            Assert.That(jumps[0].Scores[Skillset.Jumps], Is.EqualTo(12.5));

            // "Nothing found" is remembered too, so the map isn't analysed again.
            Assert.That(reloaded.TryGet("abc", Skillset.Streams, out var streams), Is.True);
            Assert.That(streams, Is.Empty);
        }

        [Test]
        public void TestMapContentChangesTheEntry()
        {
            using var storage = new TemporaryNativeStorage("osu-sr-cache");
            var cache = new SegmentCache(storage);
            cache.Set("abc", Skillset.Jumps, new[] { segment() });

            Assert.That(cache.TryGet("changed", Skillset.Jumps, out _), Is.False);
        }

        [Test]
        public void TestThePlayersSectionsAreNotLimited()
        {
            using var storage = new TemporaryNativeStorage("osu-sr-cache");
            var cache = new SegmentCache(storage);

            // As many sections as the finder keeps of a map, and more that the player added: all of them are played.
            var found = Enumerable.Range(0, SkillsetCombinations.MAX_SECTIONS_PER_MAP)
                                  .Select(i => segment(4) with { StartTime = i * 20_000, FirstObjectTime = i * 20_000 + 2000, EndTime = i * 20_000 + 14_000 }).ToList();
            cache.Set("abc", Skillset.Jumps, found);

            for (int i = 0; i < 2; i++)
                cache.Overrides.Add("abc", SegmentOverrides.CreateManual(Skillset.Jumps, 200_000 + i * 20_000, 212_000 + i * 20_000, 5, 60));

            Assert.That(cache.WithOverrides("abc", Skillset.Jumps, found), Has.Count.EqualTo(SkillsetCombinations.MAX_SECTIONS_PER_MAP + 2));
            Assert.That(cache.TryGet("abc", Skillset.Jumps, out var kept) && kept.Count == found.Count);
        }
    }
}
