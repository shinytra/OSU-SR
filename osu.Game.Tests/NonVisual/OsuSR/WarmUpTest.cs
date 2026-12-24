// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using NUnit.Framework;
using osu.Game.OsuSR;

namespace osu.Game.Tests.NonVisual.OsuSR
{
    [TestFixture]
    public class WarmUpTest
    {
        [Test]
        public void TestEasierAtFirstThenTheChosenRange()
        {
            Assert.That(WarmUp.Offset(0), Is.EqualTo(-1.5).Within(1e-9));
            Assert.That(WarmUp.Offset(1), Is.EqualTo(-1.0).Within(1e-9));
            Assert.That(WarmUp.Offset(2), Is.EqualTo(-0.5).Within(1e-9));
            Assert.That(WarmUp.Offset(WarmUp.PARTS), Is.EqualTo(0));
            Assert.That(WarmUp.Offset(50), Is.EqualTo(0));
            Assert.That(WarmUp.Offset(-1), Is.EqualTo(0));
        }

        [Test]
        public void TestRangeNeverGoesUnderZero()
        {
            var (min, max) = WarmUp.Shift(1, 3, 0);
            Assert.That(min, Is.EqualTo(0));
            Assert.That(max, Is.EqualTo(1.5).Within(1e-9));

            (min, max) = WarmUp.Shift(4, 6, 5);
            Assert.That((min, max), Is.EqualTo((4.0, 6.0)));
        }
    }
}
