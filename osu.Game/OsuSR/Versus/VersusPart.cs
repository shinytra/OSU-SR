// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using osu.Game.Online.API;

namespace osu.Game.OsuSR.Versus
{
    /// <summary>One part of the series, in the order they are played.</summary>
    public class VersusPart
    {
        public int Index { get; set; }

        /// <summary>MD5 of the beatmap's .osu file: how the other player finds the same map in their library.</summary>
        public string Hash { get; set; } = string.Empty;

        /// <summary>The part, already extended with its pre-drop and post-drop (so the two players play exactly the same objects).</summary>
        public MapSegment Segment { get; set; } = null!;
    }
}
