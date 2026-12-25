// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using NUnit.Framework;
using osu.Game.OsuSR;

namespace osu.Game.Tests.NonVisual.OsuSR
{
    [TestFixture]
    public class RetryPolicyTest
    {
        [Test]
        public void TestOffByDefault()
        {
            Assert.That(RetryPolicy.ShouldRetry(0.2, 0, 0), Is.False);
        }

        [Test]
        public void TestRetriesUnderTheThresholdOnly()
        {
            Assert.That(RetryPolicy.ShouldRetry(0.90, 95, 0), Is.True);
            Assert.That(RetryPolicy.ShouldRetry(0.95, 95, 0), Is.False);
            Assert.That(RetryPolicy.ShouldRetry(0.99, 95, 0), Is.False);
        }

        [Test]
        public void TestGivesUpAfterTheMaximum()
        {
            Assert.That(RetryPolicy.ShouldRetry(0.5, 95, RetryPolicy.MAXIMUM_RETRIES - 1), Is.True);
            Assert.That(RetryPolicy.ShouldRetry(0.5, 95, RetryPolicy.MAXIMUM_RETRIES), Is.False);
        }
    }
}
