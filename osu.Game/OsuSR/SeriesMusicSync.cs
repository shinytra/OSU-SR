// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;

namespace osu.Game.OsuSR
{
    /// <summary>
    /// Decides when the music of a series part has to be moved (seeked) to stay in time with its objects.
    /// Seeking a tempo-stretched track makes an audible glitch, so corrections are rare: the tolerance is wider while the tempo ramps,
    /// and when corrections keep coming (the track does not hold its position, which sounds like stuttering) they back off instead of repeating.
    /// </summary>
    public class SeriesMusicSync
    {
        /// <summary>Tolerance (ms) when the music plays at a steady tempo.</summary>
        public const double STEADY_DRIFT = 80;

        /// <summary>Tolerance (ms) while the tempo ramps (the expected position is only an estimate then).</summary>
        public const double RAMP_DRIFT = 200;

        /// <summary>Least time (ms) between two corrections.</summary>
        public const double MIN_INTERVAL = 300;

        /// <summary>Longest wait (ms) between two corrections after repeated ones.</summary>
        public const double MAX_INTERVAL = 4000;

        /// <summary>A correction within this time (ms) beyond the current wait counts as repeated.</summary>
        private const double repeat_window = 1000;

        private double lastSeekTime = double.MinValue;
        private int repeats;

        /// <summary>Forgets the corrections made so far (the music was stopped).</summary>
        public void Reset()
        {
            lastSeekTime = double.MinValue;
            repeats = 0;
        }

        /// <summary>Whether the music has to be moved to <paramref name="expected"/> now.</summary>
        /// <param name="now">A monotonic time (ms).</param>
        /// <param name="running">Whether the track is playing.</param>
        /// <param name="current">Where the track is (ms).</param>
        /// <param name="expected">Where it should be (ms).</param>
        /// <param name="ramping">Whether the tempo is changing.</param>
        public bool ShouldSeek(double now, bool running, double current, double expected, bool ramping)
        {
            double sinceLast = now - lastSeekTime;
            double interval = Math.Min(MAX_INTERVAL, MIN_INTERVAL * Math.Pow(2, repeats));

            if (sinceLast <= interval)
                return false;

            double tolerance = (ramping ? RAMP_DRIFT : STEADY_DRIFT) * (1 + repeats);

            if (running && Math.Abs(current - expected) <= tolerance)
            {
                if (sinceLast > 2 * interval + repeat_window)
                    repeats = 0;

                return false;
            }

            repeats = sinceLast <= 2 * interval + repeat_window ? repeats + 1 : 0;
            lastSeekTime = now;
            return true;
        }
    }
}
