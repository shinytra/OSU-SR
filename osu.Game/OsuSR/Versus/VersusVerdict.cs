// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;

namespace osu.Game.OsuSR.Versus
{
    /// <summary>The end of a game. <see cref="Winner"/> is "host", "guest" or "draw".</summary>
    public class VersusVerdict
    {
        public string Winner { get; set; } = "draw";
        public string Reason { get; set; } = string.Empty;

        /// <summary>"Victoire", "Défaite" or "Égalité", from the point of view of a player.</summary>
        public string Describe(bool localIsHost) => Winner == "draw" ? "Égalité" : (Winner == "host") == localIsHost ? "Victoire" : "Défaite";
    }
}
