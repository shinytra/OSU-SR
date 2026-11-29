// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.Collections.Generic;
using System.Linq;
using NUnit.Framework;
using osu.Game.OsuSR;

namespace osu.Game.Tests.NonVisual.OsuSR
{
    [TestFixture]
    public class PlayHistoryTest
    {
        private static MapSegment section(double first) => new MapSegment
        {
            Skillset = Skillset.Jumps,
            StartTime = first - 2000,
            FirstObjectTime = first,
            EndTime = first + 10_000,
            ObjectCount = 40,
            Scores = new Dictionary<Skillset, double> { [Skillset.Jumps] = 1 },
        };

        [Test]
        public void TestMemoryFollowsThePool()
        {
            Assert.That(PlayHistory.MemoryFor(1), Is.EqualTo(PlayHistory.MINIMUM_MEMORY));
            Assert.That(PlayHistory.MemoryFor(8), Is.EqualTo(2));
            Assert.That(PlayHistory.MemoryFor(40), Is.EqualTo(10));
            Assert.That(PlayHistory.MemoryFor(80), Is.EqualTo(PlayHistory.MAXIMUM_MEMORY));
            Assert.That(PlayHistory.MemoryFor(5000), Is.EqualTo(PlayHistory.MAXIMUM_MEMORY));
        }

        [Test]
        public void TestRecentMapsAreDistinctAndLatestFirst()
        {
            var history = new PlayHistory();
            var a = Guid.NewGuid();
            var b = Guid.NewGuid();
            var c = Guid.NewGuid();

            history.Add(a, section(0));
            history.Add(b, section(0));
            history.Add(b, section(20_000));
            history.Add(c, section(0));

            Assert.That(history.RecentMaps(2), Is.EquivalentTo(new[] { c, b }));
            Assert.That(history.RecentMaps(10), Is.EquivalentTo(new[] { a, b, c }));
        }

        [Test]
        public void TestBigPoolAvoidsMoreMapsThanASmallOne()
        {
            var maps = Enumerable.Range(0, 100).Select(_ => Guid.NewGuid()).ToList();
            var history = new PlayHistory();

            // The last 12 maps played.
            foreach (var map in maps.Take(12))
                history.Add(map, section(0));

            // 100 maps with a part: the last 20 are avoided, so none of the 12.
            var big = maps.Select(m => (Map: m, Segment: section(50_000))).ToList();
            var filtered = history.Filter(big, c => c.Map, c => c.Segment);
            Assert.That(filtered.Select(c => c.Map), Has.None.AnyOf(maps.Take(12).Cast<object>().ToArray()));

            // 8 maps with a part (7 of them played lately): only the last 2 are avoided, so the session still has 6 to pick from.
            var small = maps.Skip(5).Take(8).Select(m => (Map: m, Segment: section(50_000))).ToList();
            var smallFiltered = history.Filter(small, c => c.Map, c => c.Segment);
            Assert.That(smallFiltered, Has.Count.EqualTo(6));
            Assert.That(smallFiltered.Select(c => c.Map), Has.None.EqualTo(maps[10]).And.None.EqualTo(maps[11]));
        }

        [Test]
        public void TestScarceSkillsetComesBackOnEveryAlternation()
        {
            // Tech in 3 maps (20 sections each, so none runs out), jumps in 200: alternating, tech must come back every other part,
            // although its 3 maps are always among the last 20 maps played (the memory a 200-map pool gets).
            var techMaps = Enumerable.Range(0, 3).Select(_ => Guid.NewGuid()).ToList();
            var jumpsMaps = Enumerable.Range(0, 200).Select(_ => Guid.NewGuid()).ToList();

            var candidates = techMaps.SelectMany(m => Enumerable.Range(0, 20).Select(k => (Map: m, Segment: section(k * 20_000) with { Skillset = Skillset.Tech })))
                                     .Concat(jumpsMaps.Select(m => (Map: m, Segment: section(0))))
                                     .ToList();

            var history = new PlayHistory();
            var played = new List<Skillset>();
            var random = new Random(1);
            var lastTechMaps = new List<Guid>();

            for (int i = 0; i < 30; i++)
            {
                var left = history.FilterForAlternation(candidates, c => c.Map, c => c.Segment, played);
                var pick = left[random.Next(left.Count)];

                // Never the same skillset twice in a row.
                if (played.Count > 0)
                    Assert.That(pick.Segment.Skillset, Is.Not.EqualTo(played[^1]), $"part {i}");

                // Tech's own memory (3 maps: the last 2 tech maps) is applied, not the 20 maps of jumps' pool.
                if (pick.Segment.Skillset == Skillset.Tech)
                {
                    Assert.That(lastTechMaps.TakeLast(2), Has.None.EqualTo(pick.Map), $"part {i}");
                    lastTechMaps.Add(pick.Map);
                }

                history.Add(pick.Map, pick.Segment);
                played.Add(pick.Segment.Skillset);
            }

            Assert.That(played.Count(s => s == Skillset.Tech), Is.EqualTo(15));
        }

        [Test]
        public void TestSameSectionIsAvoidedButTheSessionNeverRunsDry()
        {
            var map = Guid.NewGuid();
            var history = new PlayHistory();
            history.Add(map, section(0));

            var candidates = new[] { (Map: map, Segment: section(0)), (Map: map, Segment: section(30_000)) };

            // The only map is the one just played: it stays, but the section played is left out.
            var filtered = history.Filter(candidates, c => c.Map, c => c.Segment);
            Assert.That(filtered.Single().Segment.FirstObjectTime, Is.EqualTo(30_000));

            // Nothing else: the same section again rather than nothing.
            Assert.That(history.Filter(candidates.Take(1).ToList(), c => c.Map, c => c.Segment), Has.Count.EqualTo(1));

            // A snapshot doesn't change with the history it was taken from.
            var snapshot = history.Snapshot();
            history.Add(map, section(30_000));
            Assert.That(snapshot.Count, Is.EqualTo(1));
            Assert.That(snapshot.WasPlayed(map, section(30_000)), Is.False);
            Assert.That(history.WasPlayed(map, section(30_000)), Is.True);
        }
    }
}
