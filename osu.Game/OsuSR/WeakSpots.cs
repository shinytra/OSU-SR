// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.Collections.Generic;
using System.Linq;

namespace osu.Game.OsuSR
{
    /// <summary>
    /// "Train the weak spot": with several skillsets ticked, the ones the player did worst at in the past sessions come up more often than the others.
    /// </summary>
    public static class WeakSpots
    {
        /// <summary>The accuracy from which a skillset is no weak spot.</summary>
        public const double GOOD_ACCURACY = 0.97;

        /// <summary>How far under <see cref="GOOD_ACCURACY"/> a skillset gets its greatest weight.</summary>
        public const double WEAK_RANGE = 0.2;

        /// <summary>The weight of the weakest skillset (a skillset with a good or unknown accuracy weighs 1).</summary>
        public const double MAXIMUM_WEIGHT = 4;

        /// <summary>How often a skillset should come up compared with the others, from its accuracy last time (null when it was never played: neutral).</summary>
        public static double Weight(double? accuracy)
        {
            if (accuracy is not double a)
                return 1;

            double weakness = Math.Clamp((GOOD_ACCURACY - a) / WEAK_RANGE, 0, 1);
            return 1 + (MAXIMUM_WEIGHT - 1) * weakness;
        }

        /// <summary>
        /// The skillsets in the order they should be played next, first the one that is the most behind its share (its weight against the parts it has had this session).
        /// Ties keep the given order, so the caller decides (random, least recent first...).
        /// </summary>
        /// <param name="skillsets">The skillsets ticked.</param>
        /// <param name="playedThisSession">The skillsets of the parts started so far, oldest first.</param>
        /// <param name="lastAccuracy">The accuracy of each skillset the last time it was played (missing: never).</param>
        public static Skillset[] Order(IEnumerable<Skillset> skillsets, IReadOnlyCollection<Skillset> playedThisSession, Func<Skillset, double?> lastAccuracy)
            => skillsets.Select((s, i) => (Skillset: s, Index: i, Score: (playedThisSession.Count(p => p == s) + 1) / Weight(lastAccuracy(s))))
                        .OrderBy(x => x.Score).ThenBy(x => x.Index)
                        .Select(x => x.Skillset).ToArray();
    }
}
