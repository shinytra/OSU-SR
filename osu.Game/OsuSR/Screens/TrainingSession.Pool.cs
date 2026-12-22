// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using osu.Framework.Extensions;
using osu.Framework.Logging;
using osu.Game.Beatmaps;
using osu.Game.Database;
using osu.Game.Rulesets;
using Realms;

namespace osu.Game.OsuSR.Screens
{
    public partial class TrainingSession
    {
        /// <summary>The maps a session may pick from: ranked, approved or loved osu! maps whose star rating can have a segment in range.</summary>
        private List<(Guid ID, double Weight, double BPM, string Hash)> loadPool(Skillset[] skillsets, double minStars, double maxStars, bool preferTagged, bool includeUnknown, bool log = true)
        {
            string statuses = $"{nameof(BeatmapInfo.Status)} == $3 OR {nameof(BeatmapInfo.Status)} == $4 OR {nameof(BeatmapInfo.Status)} == $5"
                              + (includeUnknown ? $" OR {nameof(BeatmapInfo.Status)} == $6" : string.Empty);

            var pool = realm.Run(r => r.All<BeatmapInfo>()
                                       .Filter($"{nameof(BeatmapInfo.Ruleset)}.{nameof(RulesetInfo.ShortName)} == $0"
                                               + $" AND {nameof(BeatmapInfo.StarRating)} >= $1 AND {nameof(BeatmapInfo.StarRating)} <= $2"
                                               + $" AND ({statuses})"
                                               + $" AND {nameof(BeatmapInfo.Hidden)} == false"
                                               + $" AND {nameof(BeatmapInfo.BeatmapSet)}.{nameof(BeatmapSetInfo.DeletePending)} == false",
                                           osuRuleset.ShortName, minStars * map_stars_lower_factor, maxStars * map_stars_upper_factor,
                                           (int)BeatmapOnlineStatus.Ranked, (int)BeatmapOnlineStatus.Approved, (int)BeatmapOnlineStatus.Loved, (int)BeatmapOnlineStatus.None)
                                       .AsEnumerable()
                                       .Select(b => (b.ID, Weight: preferTagged ? SkillsetTags.Weight(skillsets, b.Metadata.UserTags.ToList()) : 1, b.BPM, b.MD5Hash))
                                       .ToList());

            if (log)
                Logger.Log($"OSU SR: {pool.Count} candidate maps for {minStars:N1}-{maxStars:N1}★ (unknown status {(includeUnknown ? "included" : "excluded")})");
            return pool;
        }

        /// <summary>Why no map can be used, in words: how many osu! maps are in range, and how many of them have no online status.</summary>
        private string describeEmptyPool()
        {
            double min = MinimumStars.Value * map_stars_lower_factor;
            double max = MaximumStars.Value * map_stars_upper_factor;

            var (inRange, unknown) = realm.Run(r =>
            {
                var all = r.All<BeatmapInfo>()
                           .Filter($"{nameof(BeatmapInfo.Ruleset)}.{nameof(RulesetInfo.ShortName)} == $0"
                                   + $" AND {nameof(BeatmapInfo.StarRating)} >= $1 AND {nameof(BeatmapInfo.StarRating)} <= $2"
                                   + $" AND {nameof(BeatmapInfo.Hidden)} == false",
                               osuRuleset.ShortName, min, max);

                return (all.Count(), all.Filter($"{nameof(BeatmapInfo.Status)} == $0", (int)BeatmapOnlineStatus.None).Count());
            });

            string skillsets = string.Join(" / ", SelectedSkillsets.Select(s => s.GetDescription()));

            if (inRange > 0 && !IncludeUnknownStatus.Value)
                return $"Aucun passage {skillsets} trouvé : {inRange} maps dans {MinimumStars.Value:N1}-{MaximumStars.Value:N1}★, dont {unknown} sans statut en ligne. Coche « Inclure les maps sans statut » pour les jouer.";

            return $"Aucun passage {skillsets} trouvé dans les maps entre {MinimumStars.Value:N1} et {MaximumStars.Value:N1} étoiles ({inRange} maps dans cette plage).";
        }

        /// <summary>
        /// The parts of an analysed map that can be played for what the player asks (see <see cref="SectionFit.Of"/>), each window once, with the player's corrections applied.
        /// In the alternate mode, the parts found for every skillset are looked at (a finger control part dominated by jumps is a jumps part);
        /// a part played for another skillset than the one it was found for is skipped when the player corrected the same window (under any skillset).
        /// </summary>
        private List<MapSegment> playableParts(Guid id, string hash, SectionRequest request)
        {
            var parts = new Dictionary<(double, double), (MapSegment Segment, bool Own)>();
            var sources = request.IsCombo ? request.Skillsets : Enum.GetValues<Skillset>();

            foreach (var skillset in sources)
            {
                if (!segmentCache.TryGet(hash, skillset, out var found))
                    continue;

                var detected = new HashSet<MapSegment>(found, ReferenceEqualityComparer.Instance);

                // OSU SR: the player's corrections (excluded sections, other skillsets or bounds) apply to what is played, not to the index.
                foreach (var segment in segmentCache.WithOverrides(hash, skillset, found))
                {
                    if (SectionFit.Of(segment with { BeatmapID = id }, request).Played is not MapSegment played)
                        continue;

                    bool own = played.Skillset == segment.Skillset;

                    if (!own && detected.Contains(segment) && segmentCache.Overrides.Covers(hash, segment))
                        continue;

                    // (The same window can be found for several skillsets: it is a candidate once, preferably as found for the skillset it is played for.)
                    var window = (played.FirstObjectTime, played.EndTime);

                    if (!parts.TryGetValue(window, out var existing) || (own && !existing.Own))
                        parts[window] = (played, own);
                }
            }

            return parts.Values.Select(p => p.Segment).ToList();
        }

        // candidates: the maps to pick from (see loadPool). history: what was played, whose maps and sections are skipped as long as there are others.

        private (WorkingBeatmap Beatmap, MapSegment Segment)? findNextSegment(
            List<(Guid ID, double Weight, double BPM, string Hash)> candidates, SectionRequest request, double? previousBpm, PlayHistory history,
            Skillset[] recentSkillsets, CancellationToken cancellationToken)
        {
            var pool = candidates;
            var skillsets = request.Skillsets;

            if (pool.Count == 0)
                return null;

            // Keep the tempo: first maps within a few percent of the previous one, then a wider range, then any (the session must never stall).
            if (previousBpm is double bpm)
            {
                foreach (double tolerance in new[] { BpmMatcher.STRICT_TOLERANCE, BpmMatcher.RELAXED_TOLERANCE })
                {
                    var close = pool.Where(p => BpmMatcher.IsClose(bpm, p.BPM, tolerance)).ToList();

                    if (close.Count >= Math.Min(min_bpm_pool_size, pool.Count))
                    {
                        pool = close;
                        break;
                    }
                }
            }

            // With several skillsets, prefer the ones played least recently, so segments alternate between them.
            var preference = skillsets.OrderBy(s => Array.LastIndexOf(recentSkillsets, s)).ThenBy(_ => Random.Shared.Next()).ToArray();

            // Parts already analysed (see startIndexing) are looked up instead of tried: filter all of them, then pick one at random.
            var indexed = pickFromIndex(pool, request, history, recentSkillsets);

            if (indexed != null)
                return indexed;

            // Every map is tried at most once, in a random order (the favoured ones first); the ones played lately come last, so a small library never runs dry.
            // (Only the last few maps go to the end: the pool is every map in range, and a memory sized from it would push a scarce skillset's few maps
            // beyond the attempts. Which sections were played is checked on each map, below.)
            foreach (var id in tryOrder(pool, history.RecentMaps(PlayHistory.MINIMUM_MEMORY)).Take(max_attempts))
            {
                cancellationToken.ThrowIfCancellationRequested();

                var info = realm.Run(r => r.Find<BeatmapInfo>(id)?.Detach());

                if (info == null)
                    continue;

                var working = beatmaps.GetWorkingBeatmap(info);

                try
                {
                    string hash = info.MD5Hash;

                    // Maps analysed before (in this or an earlier session) are not analysed again.
                    var missing = skillsets.Where(s => !segmentCache.TryGet(hash, s, out _)).ToArray();

                    if (missing.Length > 0)
                    {
                        var found = finder.FindSegments(working, missing, 3, cancellationToken);

                        foreach (var skillset in missing)
                            segmentCache.Set(hash, skillset, found.TryGetValue(skillset, out var s) ? s : Array.Empty<MapSegment>());
                    }

                    // The star rating of a segment is calculated once, then remembered with it.
                    foreach (var skillset in preference)
                    {
                        if (segmentCache.TryGet(hash, skillset, out var segments) && segments.Any(s => s.StarRating == null))
                            segmentCache.Set(hash, skillset, finder.RefineSegments(working, segments, cancellationToken));
                    }

                    // OSU SR: the first skillset in preference order that has a part in range (found for it, or for another skillset it dominates), not one played already.
                    var parts = history.Filter(playableParts(id, hash, request), _ => id, p => p);

                    foreach (var skillset in preference)
                    {
                        var inRange = request.IsCombo ? parts : parts.Where(p => p.Skillset == skillset).ToList();

                        if (inRange.Count == 0)
                            continue;

                        // Mostly the hardest part, sometimes one of the next ones, for variety.
                        return (working, inRange[Random.Shared.Next(inRange.Count)]);
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    Logger.Log($"OSU SR: skipping {info} ({ex.Message})");
                }
            }

            return null;
        }

        /// <summary>
        /// Picks a part among all the analysed ones that fit (skillsets, star range, tempo): sections not played yet, maps not played lately
        /// (see <see cref="PlayHistory"/>) and skillsets played least recently first. Null if the analysed maps hold none, so the caller analyses more.
        /// </summary>
        private (WorkingBeatmap Beatmap, MapSegment Segment)? pickFromIndex(
            List<(Guid ID, double Weight, double BPM, string Hash)> pool, SectionRequest request, PlayHistory history, Skillset[] recentSkillsets)
        {
            var candidates = new List<(Guid ID, double Weight, MapSegment Segment)>();

            foreach (var (id, weight, _, hash) in pool)
            {
                foreach (var segment in playableParts(id, hash, request))
                    candidates.Add((id, weight, segment));
            }

            if (candidates.Count == 0)
                return null;

            // With several skillsets, the one played least recently comes first, so parts alternate between them (a combo part has all of them: nothing to alternate).
            // Its maps played lately are avoided as long as its own pool allows (see PlayHistory.FilterForAlternation).
            candidates = request.IsCombo
                ? history.Filter(candidates, c => c.ID, c => c.Segment)
                : history.FilterForAlternation(candidates, c => c.ID, c => c.Segment, recentSkillsets);

            double roll = Random.Shared.NextDouble() * candidates.Sum(c => c.Weight);
            var picked = candidates[^1];

            foreach (var candidate in candidates)
            {
                roll -= candidate.Weight;

                if (roll < 0)
                {
                    picked = candidate;
                    break;
                }
            }

            var info = realm.Run(r => r.Find<BeatmapInfo>(picked.ID)?.Detach());
            return info == null ? null : (beatmaps.GetWorkingBeatmap(info), picked.Segment);
        }

        /// <summary>The maps in a random order where heavier weights tend to come first, and the recently played ones at the end.</summary>
        private static IEnumerable<Guid> tryOrder(IReadOnlyList<(Guid ID, double Weight, double BPM, string Hash)> pool, IReadOnlySet<Guid> recentMaps)
        {
            var keyed = pool.Select(p => (p.ID, Key: -Math.Log(1 - Random.Shared.NextDouble()) / Math.Max(p.Weight, 1e-6), Recent: recentMaps.Contains(p.ID)));
            return keyed.OrderBy(k => k.Recent).ThenBy(k => k.Key).Select(k => k.ID);
        }
    }
}
