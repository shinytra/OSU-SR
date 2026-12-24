// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using osu.Framework.Extensions;
using osu.Framework.Logging;
using osu.Game.Beatmaps;
using osu.Game.Database;

namespace osu.Game.OsuSR.Screens
{
    public partial class TrainingSession
    {
        /// <summary>
        /// Analyses the whole library in the background (once: the results are kept on disk), so that picking a part is a lookup, not a search.
        /// Maps in the chosen star range come first. Parts are also found on demand meanwhile, so playing never waits for it.
        /// </summary>
        private void startIndexing()
        {
            indexCancellation?.Cancel();
            var cancellation = indexCancellation = new CancellationTokenSource();
            bool includeUnknown = IncludeUnknownStatus.Value;
            double min = MinimumStars.Value * map_stars_lower_factor;
            double max = MaximumStars.Value * map_stars_upper_factor;

            // The previous run (other mods, other range) is told to stop and has to be over before this one starts: they share the finder.
            var previous = indexThread;
            var view = segmentCache;

            indexThread = new Thread(() =>
            {
                previous?.Join();
                runIndexing(view, includeUnknown, min, max, cancellation.Token);
            })
            {
                Name = "OSU SR library index",
                IsBackground = true,
                Priority = ThreadPriority.BelowNormal,
            };

            indexThread.Start();
        }

        /// <summary>The workers of the index: one per core. Speed matters more than the game's frame rate while the library is being analysed (the first time only).</summary>
        private const int playing_workers = 2;

        /// <summary>How many maps a worker takes, and looks up in the database, at a time: opening the database is most of the lookup of a single map (1 ms, as much as a sixth of its analysis).</summary>
        private const int maps_per_lookup = 16;

        private static bool sessionRunning;

        private static int indexWorkers => Math.Max(1, Environment.ProcessorCount);

        private void runIndexing(SegmentCache cache, bool includeUnknown, double min, double max, CancellationToken token)
        {
            try
            {
                // OSU SR: no upper bound (it used to be 30★ × 1.8, which left out the few joke maps above 54★ for good).
                var library = loadPool(Array.Empty<Skillset>(), 0, no_star_limit, false, includeUnknown);

                // The pool's star filter is by map, so this uses the map's own rating.
                var stars = realm.Run(r => library.ToDictionary(p => p.ID, p => r.Find<BeatmapInfo>(p.ID)?.StarRating ?? 0));
                var inRange = library.Where(p => stars[p.ID] >= min && stars[p.ID] <= max).OrderBy(_ => Random.Shared.Next()).ToList();
                var outside = library.Where(p => stars[p.ID] < min || stars[p.ID] > max).OrderBy(_ => Random.Shared.Next()).ToList();
                var everything = Enum.GetValues<Skillset>();

                // Every skillset is analysed and rated in one go for each map, once (per mods): picking other skillsets later only filters what is already there.
                // The maps in the session's star range come first, so playing is possible as early as possible.
                var passes = new List<(List<(Guid ID, double Weight, double BPM, string Hash)> Maps, Skillset[] Skillsets, bool Rate)>
                {
                    (inRange, everything, true),
                    (outside, everything, true),
                };

                var clock = Stopwatch.StartNew();
                int indexed = 0;

                int passNumber = 0;

                foreach (var (maps, skillsets, rate) in passes)
                {
                    passNumber++;
                    token.ThrowIfCancellationRequested();
                    indexed += runPass(cache, maps, skillsets, rate, $"étape {passNumber}/{passes.Count}", token);
                }

                cache.Save();
                logDistribution(cache, inRange.Concat(outside));
                Logger.Log($"OSU SR: indexed {indexed} map passes in {clock.Elapsed.TotalSeconds:N0} s ({indexed / Math.Max(1, clock.Elapsed.TotalSeconds):N1} per second, {indexWorkers} workers)");
            }
            catch (OperationCanceledException)
            {
                // The session screen was left (or the mods changed): what was analysed is kept.
            }
            catch (Exception ex)
            {
                Logger.Error(ex, "OSU SR: indexing the library failed");
            }
        }

        /// <summary>Writes to the log how many parts each skillset has, and how many of them are only that skillset (to check that each one can exist alone).</summary>
        private void logDistribution(SegmentCache cache, IEnumerable<(Guid ID, double Weight, double BPM, string Hash)> maps)
        {
            var hashes = maps.Select(m => m.Hash).Distinct().ToList();

            foreach (var skillset in Enum.GetValues<Skillset>())
            {
                var segments = hashes.SelectMany(h => cache.TryGet(h, skillset, out var found) ? found : Array.Empty<MapSegment>()).ToList();
                int alone = segments.Count(x => x.Labels.All(l => l == skillset));
                Logger.Log($"OSU SR distribution: {skillset.GetDescription()}: {segments.Count} parts, {alone} only of this skillset, {segments.Count(x => x.Labels.Contains(Skillset.Streams) && skillset == Skillset.Reading)} with streams (Reading only)");
            }
        }

        /// <summary>Analyses the given maps for the given skillsets on all the cores. Returns how many maps were gone through.</summary>
        private int runPass(SegmentCache cache, List<(Guid ID, double Weight, double BPM, string Hash)> maps, Skillset[] skillsets, bool rate, string label, CancellationToken token)
        {
            var queue = new ConcurrentQueue<(Guid ID, double Weight, double BPM, string Hash)>(maps);
            int done = 0;
            var lastSave = Stopwatch.StartNew();
            object saveLock = new object();

            Skillset[] missingOf(string hash) => skillsets.Where(s => !cache.TryGet(hash, s, out _)).ToArray();

            bool isDone(string hash) => missingOf(hash).Length == 0 && !(rate && needsStars(cache, hash, skillsets));

            // The next maps for a worker, with what the database has of those that aren't indexed yet (null for the others).
            Queue<((Guid ID, double Weight, double BPM, string Hash) Entry, BeatmapInfo? Info)> takeMaps()
            {
                var taken = new List<(Guid ID, double Weight, double BPM, string Hash)>();

                while (taken.Count < maps_per_lookup && queue.TryDequeue(out var entry))
                    taken.Add(entry);

                var infos = new Dictionary<Guid, BeatmapInfo>();
                var wanted = taken.Where(e => !isDone(e.Hash)).ToList();

                if (wanted.Count > 0)
                {
                    long realmStart = Stopwatch.GetTimestamp();

                    try
                    {
                        realm.Run(r =>
                        {
                            foreach (var entry in wanted)
                            {
                                if (r.Find<BeatmapInfo>(entry.ID)?.Detach() is BeatmapInfo info)
                                    infos[entry.ID] = info;
                            }
                        });
                    }
                    catch (Exception ex)
                    {
                        // The ones that weren't found are left for the next time the library is indexed.
                        Logger.Log($"OSU SR: could not look up the maps to index ({ex.Message})");
                    }

                    Interlocked.Add(ref realmTicks, Stopwatch.GetTimestamp() - realmStart);
                }

                return new Queue<((Guid, double, double, string), BeatmapInfo?)>(taken.Select(e => (e, infos.GetValueOrDefault(e.ID))));
            }

            void work(int worker)
            {
                var mine = new Queue<((Guid ID, double Weight, double BPM, string Hash) Entry, BeatmapInfo? Info)>();

                while (!token.IsCancellationRequested)
                {
                    // While parts are being found, loaded and played, most workers wait: loading a map must not compete with the whole library being analysed.
                    if (worker >= playing_workers && Volatile.Read(ref sessionRunning))
                    {
                        // (What was taken but not started goes to the others.)
                        while (mine.TryDequeue(out var left))
                            queue.Enqueue(left.Entry);

                        // (Nothing left to wait for: waiting here would hold back the next pass until the session ends.)
                        if (queue.IsEmpty)
                            break;

                        Thread.Sleep(200);
                        continue;
                    }

                    if (mine.Count == 0)
                        mine = takeMaps();

                    if (!mine.TryDequeue(out var next))
                        break;

                    var (entry, info) = next;

                    if (info != null)
                    {
                        try
                        {
                            indexMap(cache, info, skillsets, missingOf(entry.Hash), rate, token);
                        }
                        catch (OperationCanceledException)
                        {
                            return;
                        }
                        catch (Exception ex)
                        {
                            Logger.Log($"OSU SR: could not index a map ({ex.Message})");
                        }
                    }

                    int count = Interlocked.Increment(ref done);

                    if (count % 20 == 0)
                        Schedule(() => indexText.Text = $"Indexation de la bibliothèque, {label} : {count}/{maps.Count} maps (une seule fois, tu peux jouer pendant ce temps)");

                    // OSU SR: the cache is written on another thread, and one worker at a time: writing it all takes seconds once the library is big,
                    // and every worker used to wait for it at the lock.
                    bool saveDue;

                    lock (saveLock)
                    {
                        saveDue = lastSave.Elapsed.TotalSeconds > 60;

                        if (saveDue)
                            lastSave.Restart();
                    }

                    if (saveDue)
                        Task.Run(cache.Save);
                }
            }

            var workers = Enumerable.Range(0, indexWorkers).Select(i => new Thread(() => work(i)) { Name = $"OSU SR library index {i}", IsBackground = true, Priority = ThreadPriority.BelowNormal }).ToList();
            workers.ForEach(w => w.Start());

            // Every few seconds: the speed, how busy the cores are, and where the time goes (to find what holds indexing back).
            var process = Process.GetCurrentProcess();
            var wall = Stopwatch.StartNew();
            var lastCpu = process.TotalProcessorTime;
            var lastWall = TimeSpan.Zero;
            int lastDone = 0;

            while (!workers.All(w => w.Join(10_000)))
            {
                process.Refresh();
                var cpu = process.TotalProcessorTime;
                double seconds = (wall.Elapsed - lastWall).TotalSeconds;
                var (loading, analysing, rating) = finder.TimeSpent;
                int now = Volatile.Read(ref done);

                Logger.Log($"OSU SR index: {(now - lastDone) / seconds:N1} maps/s, cpu {(cpu - lastCpu).TotalSeconds / seconds / Environment.ProcessorCount:P0} of {Environment.ProcessorCount} cores, "
                           + $"totals over {now} maps: realm {(double)Interlocked.Read(ref realmTicks) / Stopwatch.Frequency:N0} s, loading files {loading:N0} s, "
                           + $"analysing {analysing:N0} s, rating {rating:N0} s (thread-seconds), gc pauses {GC.GetTotalPauseDuration().TotalSeconds:N0} s");

                lastCpu = cpu;
                lastWall = wall.Elapsed;
                lastDone = now;
            }

            if (!token.IsCancellationRequested && label.StartsWith("étape 2", StringComparison.Ordinal))
                Schedule(() =>
                {
                    indexText.Text = "Bibliothèque indexée";
                    refreshMapCounts();
                });

            return done;
        }

        private static bool needsStars(SegmentCache cache, string hash, Skillset[] all)
            => all.Any(s => cache.TryGet(hash, s, out var segments) && segments.Any(x => x.StarRating == null));

        private void indexMap(SegmentCache cache, BeatmapInfo info, Skillset[] all, Skillset[] missing, bool rate, CancellationToken token)
        {
            // OSU SR: the map's file is only read if the finder needs it (see AnalysisCache).
            var working = beatmaps.GetWorkingBeatmap(info);

            if (missing.Length > 0)
            {
                // Analysed and rated in one go: one analysis of the map for all of its parts.
                // (The finder chooses the few parts it keeps of a map among those of every skillset, whichever are missing: they fit the ones that aren't.)
                var found = rate
                    ? finder.FindRefinedSegments(working, missing, 3, token)
                    : finder.FindSegments(working, missing, 3, token);

                // Cancelled while analysing (other mods now): these results would be for the wrong ones.
                token.ThrowIfCancellationRequested();

                foreach (var skillset in missing)
                    cache.Set(info.MD5Hash, skillset, found.TryGetValue(skillset, out var s) ? s : Array.Empty<MapSegment>());
            }

            if (!rate)
                return;

            // Rate everything that isn't yet in one go: the map is analysed once for all of its parts.
            var pending = all.Select(s => (Skillset: s, Segments: cache.TryGet(info.MD5Hash, s, out var found) ? found : Array.Empty<MapSegment>()))
                             .Where(p => p.Segments.Any(x => x.StarRating == null))
                             .ToList();

            if (pending.Count == 0)
                return;

            token.ThrowIfCancellationRequested();
            var refined = finder.RefineSegments(working, pending.SelectMany(p => p.Segments).ToList(), token);
            token.ThrowIfCancellationRequested();
            int index = 0;

            foreach (var (skillset, segments) in pending)
            {
                cache.Set(info.MD5Hash, skillset, refined.Skip(index).Take(segments.Count).ToList());
                index += segments.Count;
            }
        }
    }
}
