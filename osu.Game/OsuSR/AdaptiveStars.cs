// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using osu.Game.OsuSR.Screens;

namespace osu.Game.OsuSR
{
    /// <summary>
    /// The adaptive difficulty of parts played one at a time: how many stars the chosen range is moved, after each part, from the accuracy of the player
    /// (the same thresholds and step as in a series, see <see cref="SeriesPlayer"/>). Never farther than <see cref="SeriesFeed.MAXIMUM_STAR_OFFSET"/> from the range.
    /// </summary>
    public class AdaptiveStars
    {
        /// <summary>Stars added to (or taken from) both ends of the chosen range.</summary>
        public double Offset { get; private set; }

        public void Reset() => Offset = 0;

        /// <summary>Moves the offset after a part: easier under <see cref="SeriesPlayer.EASIER_BELOW_ACCURACY"/>, harder over <see cref="SeriesPlayer.HARDER_ABOVE_ACCURACY"/>.</summary>
        public void Update(double accuracy)
        {
            if (accuracy < SeriesPlayer.EASIER_BELOW_ACCURACY)
                Offset -= SeriesPlayer.ADAPTIVE_STEP;
            else if (accuracy > SeriesPlayer.HARDER_ABOVE_ACCURACY)
                Offset += SeriesPlayer.ADAPTIVE_STEP;

            Offset = Math.Clamp(Offset, -SeriesFeed.MAXIMUM_STAR_OFFSET, SeriesFeed.MAXIMUM_STAR_OFFSET);
        }

        /// <summary>The range moved by the offset (the low end never under 0).</summary>
        public (double Minimum, double Maximum) Shift(double minimum, double maximum) => (Math.Max(0, minimum + Offset), maximum + Offset);
    }
}
