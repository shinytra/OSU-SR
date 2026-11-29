// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System.Collections.Generic;
using System.ComponentModel;

namespace osu.Game.OsuSR.Versus
{
    /// <summary>What decides a round in <see cref="VersusMode.Rounds"/>.</summary>
    public enum VersusRoundMetric
    {
        [Description("Précision")]
        Accuracy,

        [Description("Score")]
        Score,
    }
}
