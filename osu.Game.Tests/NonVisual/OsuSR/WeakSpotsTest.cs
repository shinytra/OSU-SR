// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System.Collections.Generic;
using System.Linq;
using NUnit.Framework;
using osu.Game.OsuSR;

namespace osu.Game.Tests.NonVisual.OsuSR
{
    [TestFixture]
    public class WeakSpotsTest
    {
        [Test]
        public void TestWeightFollowsTheAccuracy()
        {
            Assert.That(WeakSpots.Weight(null), Is.EqualTo(1));
            Assert.That(WeakSpots.Weight(0.99), Is.EqualTo(1));
            Assert.That(WeakSpots.Weight(WeakSpots.GOOD_ACCURACY), Is.EqualTo(1));
            Assert.That(WeakSpots.Weight(WeakSpots.GOOD_ACCURACY - WeakSpots.WEAK_RANGE), Is.EqualTo(WeakSpots.MAXIMUM_WEIGHT).Within(1e-9));
            Assert.That(WeakSpots.Weight(0.5), Is.EqualTo(WeakSpots.MAXIMUM_WEIGHT).Within(1e-9));
            Assert.That(WeakSpots.Weight(0.87), Is.InRange(1.0, WeakSpots.MAXIMUM_WEIGHT));
        }

        [Test]
        public void TestWeakestSkillsetComesFirstAndMoreOften()
        {
            var skillsets = new[] { Skillset.Jumps, Skillset.Streams };
            double? accuracy(Skillset s) => s == Skillset.Streams ? 0.80 : 0.98;

            var played = new List<Skillset>();

            for (int i = 0; i < 100; i++)
                played.Add(WeakSpots.Order(skillsets, played, accuracy)[0]);

            int streams = played.Count(s => s == Skillset.Streams);
            int jumps = played.Count(s => s == Skillset.Jumps);

            // Weights 4 against 1: about 80% against 20%, but the strong one is never forgotten.
            Assert.That(streams, Is.InRange(70, 90));
            Assert.That(jumps, Is.GreaterThanOrEqualTo(10));
        }

        [Test]
        public void TestWithoutHistoryItAlternates()
        {
            var skillsets = new[] { Skillset.Jumps, Skillset.Streams, Skillset.Alt };
            var played = new List<Skillset>();

            for (int i = 0; i < 9; i++)
                played.Add(WeakSpots.Order(skillsets, played, _ => null)[0]);

            Assert.That(played.Count(s => s == Skillset.Jumps), Is.EqualTo(3));
            Assert.That(played.Count(s => s == Skillset.Streams), Is.EqualTo(3));
            Assert.That(played.Count(s => s == Skillset.Alt), Is.EqualTo(3));
        }
    }
}
