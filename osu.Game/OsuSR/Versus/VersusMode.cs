// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System.Collections.Generic;
using System.ComponentModel;

namespace osu.Game.OsuSR.Versus
{
    /// <summary>How a versus game is won.</summary>
    public enum VersusMode
    {
        [Description("Score total (le plus gros score à la fin)")]
        TotalScore,

        [Description("Manches (chaque passage est une manche)")]
        Rounds,

        [Description("Survie (série infinie, la difficulté monte)")]
        Survival,

        [Description("Tir à la corde (jauge entre vous deux)")]
        TugOfWar,
    }
}
