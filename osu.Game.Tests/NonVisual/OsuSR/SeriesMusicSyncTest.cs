// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using NUnit.Framework;
using osu.Game.OsuSR;

namespace osu.Game.Tests.NonVisual.OsuSR
{
    [TestFixture]
    public class SeriesMusicSyncTest
    {
        [Test]
        public void TestInTimeDoesNotSeek()
        {
            var sync = new SeriesMusicSync();
            Assert.That(sync.ShouldSeek(0, true, 1000, 1050, false), Is.False);
        }

        [Test]
        public void TestNotRunningSeeks()
        {
            var sync = new SeriesMusicSync();
            Assert.That(sync.ShouldSeek(0, false, 0, 1000, false), Is.True);
        }

        [Test]
        public void TestRampToleratesMoreDrift()
        {
            var sync = new SeriesMusicSync();
            Assert.That(sync.ShouldSeek(0, true, 1000, 1150, true), Is.False);
            Assert.That(sync.ShouldSeek(0, true, 1000, 1150, false), Is.True);
        }

        [Test]
        public void TestRepeatedSeeksBackOff()
        {
            var sync = new SeriesMusicSync();
            int seeks = 0;

            // A track that never holds its position: without backoff this would seek about every 300 ms.
            for (double t = 0; t < 10000; t += 16)
            {
                if (sync.ShouldSeek(t, true, 0, 1000, false))
                    seeks++;
            }

            Assert.That(seeks, Is.LessThan(8));
            Assert.That(seeks, Is.GreaterThan(1));
        }

        [Test]
        public void TestBackoffEndsWhenStable()
        {
            var sync = new SeriesMusicSync();
            sync.ShouldSeek(0, true, 0, 1000, false);
            sync.ShouldSeek(400, true, 0, 1000, false);

            for (double t = 800; t < 20000; t += 100)
                sync.ShouldSeek(t, true, 1000, 1000, false);

            Assert.That(sync.ShouldSeek(20000, true, 0, 1000, false), Is.True);
            Assert.That(sync.ShouldSeek(20400, true, 0, 1000, false), Is.True);
        }
    }
}
