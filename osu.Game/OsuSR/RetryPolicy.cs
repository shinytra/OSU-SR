// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

namespace osu.Game.OsuSR
{
    /// <summary>
    /// "Play it again until it is clean": a part played under the accuracy chosen is played again (the same section), a few times at most.
    /// </summary>
    public static class RetryPolicy
    {
        /// <summary>How many times a section is played again at most (so a session never gets stuck on a section that is too hard).</summary>
        public const int MAXIMUM_RETRIES = 2;

        /// <summary>Whether the part just played is to be played again.</summary>
        /// <param name="accuracy">The accuracy of the part just played (0 to 1).</param>
        /// <param name="thresholdPercent">The accuracy asked for, in % (0 = off).</param>
        /// <param name="retriesSoFar">How many times this section was already played again.</param>
        public static bool ShouldRetry(double accuracy, double thresholdPercent, int retriesSoFar)
            => thresholdPercent > 0 && retriesSoFar < MAXIMUM_RETRIES && accuracy * 100 < thresholdPercent;
    }
}
