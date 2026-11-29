// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System.Collections.Generic;
using NUnit.Framework;
using osu.Game.OsuSR;

namespace osu.Game.Tests.OsuSR
{
    [TestFixture]
    public class SegmentDurationTest
    {
        private static MapSegment segment(double seconds) => new MapSegment
        {
            Skillset = Skillset.Jumps,
            StartTime = 0,
            FirstObjectTime = 1000,
            EndTime = 1000 + seconds * 1000,
            ObjectCount = 10,
            Scores = new Dictionary<Skillset, double> { [Skillset.Jumps] = 1 },
        };

        [Test]
        public void TestDefaultsChangeNothing()
        {
            var duration = new SegmentDuration(0, SegmentDuration.MAXIMUM_LIMIT);
            Assert.That(duration.Fits(segment(40)), Is.True);
            Assert.That(duration.Missing(segment(5)), Is.EqualTo(0));
            var (before, after) = duration.SeriesExtension(segment(15), 12_000, 5_000);
            Assert.That(before, Is.EqualTo(12_000).Within(0.001));
            Assert.That(after, Is.EqualTo(5_000).Within(0.001));
        }

        [Test]
        public void TestMaximumDropsLongSegments()
        {
            var duration = new SegmentDuration(0, 20);
            Assert.That(duration.Fits(segment(20)), Is.True);
            Assert.That(duration.Fits(segment(21)), Is.False);
        }

        [Test]
        public void TestMinimumLengthensShortSegmentsUpToMaximum()
        {
            Assert.That(new SegmentDuration(30, 60).Missing(segment(12)), Is.EqualTo(18_000));
            Assert.That(new SegmentDuration(30, 25).Missing(segment(12)), Is.EqualTo(13_000));
        }

        [Test]
        public void TestSeriesExtensionKeepsRoomWithinMaximum()
        {
            var (before, after) = new SegmentDuration(0, 20).SeriesExtension(segment(15), 12_000, 5_000);
            Assert.That(before + after, Is.EqualTo(5_000).Within(0.001));
        }
    }
}
