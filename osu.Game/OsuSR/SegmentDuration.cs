// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;

namespace osu.Game.OsuSR
{
    /// <summary>
    /// The length range (seconds) the player wants for a played part: parts longer than the maximum are not picked,
    /// parts shorter than the minimum are lengthened with the build-up before them and what follows them (see <see cref="ISkillsetSegmentFinder.ExtendSegment"/>).
    /// </summary>
    public readonly record struct SegmentDuration(double Minimum, double Maximum)
    {
        /// <summary>The maximum slider's top value: no part is ever longer than the analysis makes them, so this means "no limit".</summary>
        public const double MAXIMUM_LIMIT = 60;

        /// <summary>The shortest a part can be asked to be (the finder doesn't make parts shorter than this).</summary>
        public const double MINIMUM_LIMIT = 0;

        /// <summary>Length (ms) of what is played of a segment: from its first note to its last.</summary>
        public static double LengthOf(MapSegment segment) => segment.EndTime - segment.FirstObjectTime;

        /// <summary>Whether a segment is not longer than the maximum (shorter ones are lengthened, not dropped).</summary>
        public bool Fits(MapSegment segment) => Maximum >= MAXIMUM_LIMIT || LengthOf(segment) <= Maximum * 1000;

        /// <summary>
        /// How much to add to a segment to reach the minimum (ms), at most up to the maximum. Zero when it is long enough already.
        /// </summary>
        public double Missing(MapSegment segment)
        {
            double length = LengthOf(segment);
            double wanted = Math.Max(Minimum * 1000 - length, 0);

            return Maximum >= MAXIMUM_LIMIT ? wanted : Math.Min(wanted, Math.Max(Maximum * 1000 - length, 0));
        }

        /// <summary>
        /// The room (ms) a series part gets before and after the hard part: the usual pre-drop and post-drop, more if the minimum asks for it,
        /// less if the maximum doesn't leave room for them.
        /// </summary>
        public (double Before, double After) SeriesExtension(MapSegment segment, double preDrop, double postDrop)
        {
            double extra = Math.Max(preDrop + postDrop, Missing(segment));

            if (Maximum < MAXIMUM_LIMIT)
                extra = Math.Min(extra, Math.Max(Maximum * 1000 - LengthOf(segment), 0));

            double share = preDrop / (preDrop + postDrop);
            return (extra * share, extra * (1 - share));
        }
    }
}
