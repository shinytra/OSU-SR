// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.Linq;
using NUnit.Framework;
using osu.Game.Beatmaps;
using osu.Game.OsuSR.Versus;

namespace osu.Game.Tests.NonVisual.OsuSR
{
    /// <summary>
    /// The audio offsets (global and per beatmap) are a matter of each player's own setup: nothing about them or about the local gameplay time
    /// may travel to the opponent, whether the connection is direct or through the relay.
    /// </summary>
    [TestFixture]
    public class VersusOffsetTest
    {
        [TestCase(typeof(VersusMessage))]
        [TestCase(typeof(VersusScore))]
        [TestCase(typeof(PartResult))]
        [TestCase(typeof(VersusConfig))]
        public void TestMessagesCarryNoOffsetOrLocalTime(Type message)
        {
            string[] forbidden = { "offset", "time", "latency", "delay" };

            string[] offending = message.GetProperties().Select(p => p.Name).Where(n => forbidden.Any(f => n.Contains(f, StringComparison.OrdinalIgnoreCase))).ToArray();

            Assert.That(offending, Is.Empty);
        }

        [Test]
        public void TestMapsWithoutLibraryEntryHaveNoBeatmapOffset()
        {
            // A map received from the host is not in the guest's library: it has no beatmap offset of its own, and the series must be able to read that as zero.
            var info = new BeatmapInfo();

            Assert.That(info.UserSettings, Is.Not.Null);
            Assert.That(info.UserSettings.Offset, Is.Zero);
        }
    }
}
