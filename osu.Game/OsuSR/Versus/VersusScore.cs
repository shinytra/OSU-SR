// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using osu.Game.Online.API;

namespace osu.Game.OsuSR.Versus
{
    /// <summary>The state of a player's run, sent several times per second.</summary>
    public class VersusScore
    {
        public long Score { get; set; }
        public int Combo { get; set; }
        public int MaxCombo { get; set; }
        public double Accuracy { get; set; }
        public int Part { get; set; }

        /// <summary>The player's health, 0 to 1.</summary>
        public double Health { get; set; } = 1;

        /// <summary>For the final score: whether the series was played to its end, or the player left before.</summary>
        public bool Completed { get; set; }
    }
}
