// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;

namespace osu.Game.OsuSR
{
    /// <summary>
    /// Progressive warm-up of parts played one at a time: the first parts of a session are easier than the chosen range, then the range is the chosen one.
    /// </summary>
    public static class WarmUp
    {
        /// <summary>Number of parts the warm-up lasts.</summary>
        public const int PARTS = 3;

        /// <summary>Stars taken from the first part (then one third less for each part that follows).</summary>
        public const double FIRST_PART_OFFSET = 1.5;

        /// <summary>Stars to add to the range of the part at this index (0 for the first): negative during the warm-up, 0 after it.</summary>
        public static double Offset(int partIndex)
        {
            if (partIndex < 0 || partIndex >= PARTS)
                return 0;

            return -FIRST_PART_OFFSET * (PARTS - partIndex) / PARTS;
        }

        /// <summary>The range moved by the warm-up of this part (the low end never under 0).</summary>
        public static (double Minimum, double Maximum) Shift(double minimum, double maximum, int partIndex)
        {
            double offset = Offset(partIndex);
            return (Math.Max(0, minimum + offset), Math.Max(0, maximum + offset));
        }
    }
}
