// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using NUnit.Framework;
using osu.Game.OsuSR;
using osu.Game.OsuSR.Screens;

namespace osu.Game.Tests.NonVisual.OsuSR
{
    [TestFixture]
    public class AdaptiveStarsTest
    {
        [Test]
        public void TestRangeIsUnchangedUntilThePlayerIsFarFromTheMiddle()
        {
            var stars = new AdaptiveStars();
            stars.Update((SeriesPlayer.EASIER_BELOW_ACCURACY + SeriesPlayer.HARDER_ABOVE_ACCURACY) / 2);
            Assert.That(stars.Offset, Is.Zero);
            Assert.That(stars.Shift(4, 6), Is.EqualTo((4.0, 6.0)));
        }

        [Test]
        public void TestGoodPartsMakeItHarderAndBadOnesEasier()
        {
            var stars = new AdaptiveStars();

            stars.Update(0.99);
            Assert.That(stars.Offset, Is.EqualTo(SeriesPlayer.ADAPTIVE_STEP));
            Assert.That(stars.Shift(4, 6).Minimum, Is.EqualTo(4 + SeriesPlayer.ADAPTIVE_STEP).Within(1e-9));

            stars.Update(0.5);
            stars.Update(0.5);
            Assert.That(stars.Offset, Is.EqualTo(-SeriesPlayer.ADAPTIVE_STEP).Within(1e-9));
        }

        [Test]
        public void TestOffsetIsCappedAndTheRangeNeverGoesBelowZero()
        {
            var stars = new AdaptiveStars();

            for (int i = 0; i < 50; i++)
                stars.Update(1);

            Assert.That(stars.Offset, Is.EqualTo(SeriesFeed.MAXIMUM_STAR_OFFSET));

            for (int i = 0; i < 100; i++)
                stars.Update(0);

            Assert.That(stars.Offset, Is.EqualTo(-SeriesFeed.MAXIMUM_STAR_OFFSET));
            Assert.That(stars.Shift(0.5, 3).Minimum, Is.Zero);

            stars.Reset();
            Assert.That(stars.Offset, Is.Zero);
        }
    }
}
