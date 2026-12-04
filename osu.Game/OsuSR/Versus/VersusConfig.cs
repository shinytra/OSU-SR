// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System.Collections.Generic;
using osu.Game.Online.API;

namespace osu.Game.OsuSR.Versus
{
    /// <summary>What the host decided for the series, which both players play.</summary>
    public class VersusConfig
    {
        public List<APIMod> Mods { get; set; } = new List<APIMod>();
        public bool Infinite { get; set; }
        public int SeriesLength { get; set; }

        public VersusMode Mode { get; set; }

        /// <summary>Rounds: how many rounds win the game (2 is a best of 3).</summary>
        public int RoundsToWin { get; set; } = 2;

        public VersusRoundMetric RoundMetric { get; set; }

        /// <summary>Multiplies the guest's score and accuracy when results are compared (1 = no handicap).</summary>
        public double GuestHandicap { get; set; } = 1;
    }
}
