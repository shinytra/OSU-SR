// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.Collections.Generic;
using System.Linq;

namespace osu.Game.OsuSR
{
    /// <summary>
    /// What a session played, so that it doesn't come back to the same maps and sections too soon.
    /// How many maps are avoided depends on how many can be picked (<see cref="MemoryFor"/>): a big pool avoids many, a small one only the last few,
    /// so a rare skillset with a handful of maps still alternates between them. The very same section is avoided for the whole session, as long as there are others.
    /// Not thread safe: each session keeps its own, used by one thread at a time (take a <see cref="Snapshot"/> for another thread).
    /// </summary>
    public class PlayHistory
    {
        /// <summary>Never more than this many maps are avoided: beyond that, the oldest ones are fine again.</summary>
        public const int MAXIMUM_MEMORY = 20;

        /// <summary>At least the last two maps are avoided (when there are others).</summary>
        public const int MINIMUM_MEMORY = 2;

        /// <summary>A quarter of the maps that have a fitting part: with 8 such maps, the last 2 are avoided, with 80 or more, the last 20.</summary>
        public const int POOL_SHARE = 4;

        /// <summary>How many sections are remembered, for not playing the same one twice.</summary>
        private const int section_memory = 500;

        private readonly List<(Guid Map, double FirstObjectTime, double EndTime)> played = new List<(Guid, double, double)>();

        /// <summary>How many of the last played maps to avoid when <paramref name="poolMaps"/> maps have a part that fits.</summary>
        public static int MemoryFor(int poolMaps) => Math.Clamp(poolMaps / POOL_SHARE, MINIMUM_MEMORY, MAXIMUM_MEMORY);

        public int Count => played.Count;

        public void Add(Guid map, MapSegment segment)
        {
            played.Add((map, segment.FirstObjectTime, segment.EndTime));

            if (played.Count > section_memory)
                played.RemoveAt(0);
        }

        public void Clear() => played.Clear();

        /// <summary>The last <paramref name="count"/> different maps played (only counting the maps of <paramref name="among"/>, when given).</summary>
        public IReadOnlySet<Guid> RecentMaps(int count, IReadOnlySet<Guid>? among = null)
        {
            var maps = new HashSet<Guid>();

            for (int i = played.Count - 1; i >= 0 && maps.Count < count; i--)
            {
                if (among == null || among.Contains(played[i].Map))
                    maps.Add(played[i].Map);
            }

            return maps;
        }

        /// <summary>Whether this very section (same map, same window) was played already.</summary>
        public bool WasPlayed(Guid map, MapSegment segment)
            => played.Any(p => p.Map == map && Math.Abs(p.FirstObjectTime - segment.FirstObjectTime) < 1 && Math.Abs(p.EndTime - segment.EndTime) < 1);

        /// <summary>A copy, for a search running on another thread while this one goes on.</summary>
        public PlayHistory Snapshot()
        {
            var copy = new PlayHistory();
            copy.played.AddRange(played);
            return copy;
        }

        /// <summary>
        /// For the alternate mode: keeps the candidates of the skillset played least recently (see <paramref name="recentSkillsets"/>), then <see cref="Filter"/>s them
        /// with a memory sized from that skillset's own maps. A skillset with a handful of maps would otherwise be left out whenever its maps are among
        /// the last ones of a big pool's memory (3 tech maps next to 200 jumps maps: tech would only come back after 20 parts).
        /// Skillsets never played (or played as long ago) are filtered each on their own, then put together.
        /// </summary>
        /// <param name="candidates">The parts that fit, with their map.</param>
        /// <param name="mapOf">The map of a candidate.</param>
        /// <param name="segmentOf">The section of a candidate (its <see cref="MapSegment.Skillset"/> is what it is played for).</param>
        /// <param name="recentSkillsets">The skillsets of the parts played so far, oldest first.</param>
        public List<T> FilterForAlternation<T>(IReadOnlyList<T> candidates, Func<T, Guid> mapOf, Func<T, MapSegment> segmentOf, IReadOnlyList<Skillset> recentSkillsets)
        {
            if (candidates.Count == 0)
                return new List<T>();

            int lastPlayed(Skillset skillset)
            {
                for (int i = recentSkillsets.Count - 1; i >= 0; i--)
                {
                    if (recentSkillsets[i] == skillset)
                        return i;
                }

                return -1;
            }

            int oldest = candidates.Min(c => lastPlayed(segmentOf(c).Skillset));

            return candidates.Where(c => lastPlayed(segmentOf(c).Skillset) == oldest)
                             .GroupBy(c => segmentOf(c).Skillset)
                             .SelectMany(g => Filter(g.ToList(), mapOf, segmentOf))
                             .ToList();
        }

        /// <summary>
        /// Leaves out of <paramref name="candidates"/> the sections already played, then the ones of the last of their maps played (see <see cref="MemoryFor"/>),
        /// each time only if others remain, so a session never runs dry.
        /// </summary>
        /// <param name="candidates">The parts that fit, with their map.</param>
        /// <param name="mapOf">The map of a candidate.</param>
        /// <param name="segmentOf">The section of a candidate.</param>
        public List<T> Filter<T>(IReadOnlyList<T> candidates, Func<T, Guid> mapOf, Func<T, MapSegment> segmentOf)
        {
            var result = candidates.ToList();

            var fresh = result.Where(c => !WasPlayed(mapOf(c), segmentOf(c))).ToList();

            if (fresh.Count > 0)
                result = fresh;

            // The last maps of this pool that were played: maps of other skillsets played in between don't use up its memory.
            var pool = result.Select(mapOf).ToHashSet();
            var recent = RecentMaps(MemoryFor(pool.Count), pool);
            var elsewhere = result.Where(c => !recent.Contains(mapOf(c))).ToList();

            return elsewhere.Count > 0 ? elsewhere : result;
        }
    }
}
