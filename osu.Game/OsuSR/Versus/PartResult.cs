// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;

namespace osu.Game.OsuSR.Versus
{
    /// <summary>How one player did on one part (a round).</summary>
    public class PartResult
    {
        public int Part { get; set; }
        public double Accuracy { get; set; }

        /// <summary>The score gained during the part.</summary>
        public long Score { get; set; }
    }
}
