// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using NUnit.Framework;
using osu.Game.Beatmaps;
using osu.Game.Beatmaps.Formats;
using osu.Game.IO;
using osu.Game.OsuSR;
using osu.Game.Rulesets.Mods;
using osu.Game.Rulesets.Osu.OsuSR;
using osu.Game.Tests.Beatmaps;

namespace osu.Game.Rulesets.Osu.Tests.OsuSR
{
    /// <summary>
    /// Measuring bench for the speed of a first indexation: where the time of a map goes, then how fast the whole corpus is gone through by several workers.
    /// <code>OSUSR_CORPUS=&lt;dir of .osu&gt; OSUSR_WORKERS=1,4 dotnet test osu.Game.Rulesets.Osu.Tests -c Release --filter "FullyQualifiedName~SkillsetIndexingSpeedTest" --logger "console;verbosity=detailed"</code>
    /// In Release: Debug builds are several times slower, and not in the same places. The best of <c>OSUSR_REPEAT</c> rounds (5) is kept for each phase, after one that isn't counted.
    /// </summary>
    [TestFixture]
    public class SkillsetIndexingSpeedTest
    {
        private static readonly Skillset[] all_skillsets = Enum.GetValues<Skillset>();

        [Test, Explicit("Measuring bench, needs a corpus (see the class summary).")]
        public void TestMeasure()
        {
            string? corpus = Environment.GetEnvironmentVariable("OSUSR_CORPUS");

            if (string.IsNullOrEmpty(corpus))
                Assert.Ignore("OSUSR_CORPUS isn't set.");

            var files = Directory.EnumerateFiles(corpus!, "*.osu", SearchOption.AllDirectories).OrderBy(f => f, StringComparer.Ordinal).Select(File.ReadAllBytes).Where(isUsable).ToList();
            int repeat = int.TryParse(Environment.GetEnvironmentVariable("OSUSR_REPEAT"), out int r) ? r : 5;

            measurePhases(files);
            var rounds = Enumerable.Range(0, repeat).Select(_ => measurePhases(files)).ToList();
            var best = Enumerable.Range(0, rounds[0].Count).Select(i => rounds.Select(p => p[i]).MinBy(p => p.Milliseconds)).ToList();
            double total = best.Sum(p => p.Milliseconds);

            TestContext.Out.WriteLine($"| Phase ({files.Count} maps, one thread) | ms per map | share | MB allocated per map |");
            TestContext.Out.WriteLine("|---|---|---|---|");

            foreach (var (name, ms, bytes) in best)
                TestContext.Out.WriteLine($"| {name} | {ms / files.Count:0.00} | {ms / total:P0} | {bytes / 1e6 / files.Count:0.0} |");

            TestContext.Out.WriteLine($"| total | {total / files.Count:0.00} | | {best.Sum(p => p.Bytes) / 1e6 / files.Count:0.0} |");

            foreach (int workers in (Environment.GetEnvironmentVariable("OSUSR_WORKERS") ?? "1").Split(',').Select(int.Parse))
            {
                var (wall, cpu, paused) = Enumerable.Range(0, repeat).Select(_ => measureWorkers(files, workers)).OrderBy(m => m.Wall).First();
                TestContext.Out.WriteLine($"{workers} workers: {wall / files.Count:0.00} ms per map (wall), {cpu / files.Count:0.00} ms per map (cpu), gc pauses {paused / wall:P0} of the time, server gc: {System.Runtime.GCSettings.IsServerGC}");
            }
        }

        private static bool isUsable(byte[] file)
        {
            try
            {
                var beatmap = decode(file);
                if (beatmap.BeatmapInfo.Ruleset.OnlineID != 0)
                    return false;

                newFinder().FindRefinedSegments(new TestWorkingBeatmap(beatmap), all_skillsets, 3);
                return true;
            }
            catch (Exception)
            {
                return false;
            }
        }

        private static SkillsetSegmentFinder newFinder() => new SkillsetSegmentFinder { Weights = new SkillsetWeights() };

        private static Beatmap decode(byte[] file)
        {
            using var reader = new LineBufferedReader(new MemoryStream(file));
            var beatmap = osu.Game.Beatmaps.Formats.Decoder.GetDecoder<Beatmap>(reader).Decode(reader);

            if (beatmap.BeatmapInfo.Ruleset.OnlineID == 0)
                beatmap.BeatmapInfo.Ruleset = new OsuRuleset().RulesetInfo;

            beatmap.BeatmapInfo.MD5Hash = Convert.ToHexStringLower(MD5.HashData(file));
            return beatmap;
        }

        private static List<(string Name, double Milliseconds, long Bytes)> measurePhases(List<byte[]> files)
        {
            string[] names = { "reading the file", "converting the map (alone, for comparison: part of the next one)", "analysing", "writing the profile", "choosing the sections", "rating the sections" };
            long[] ticks = new long[names.Length];
            long[] bytes = new long[names.Length];
            var finder = newFinder();

            foreach (byte[] file in files)
            {
                var working = time(0, () => new TestWorkingBeatmap(decode(file)));
                time(1, () => working.GetPlayableBeatmap(new OsuRuleset().RulesetInfo, Array.Empty<Mod>()));
                var profile = time(2, () => finder.Analyse(working));
                time(3, profile.Serialize);
                var sections = time(4, () => all_skillsets.SelectMany(s => finder.FindAllSegments(profile, s, SkillsetCombinations.SegmentsPerMap(s, 3))).ToList());

                // (Rating on its own analyses the map again when there is no cache: what it takes on top of that.)
                long before = SkillsetSegmentFinder.RefineTicks;
                long allocated = GC.GetAllocatedBytesForCurrentThread();
                finder.RefineSegments(working, sections);
                ticks[5] += SkillsetSegmentFinder.RefineTicks - before;
                bytes[5] += GC.GetAllocatedBytesForCurrentThread() - allocated;
            }

            // The analysis that RefineSegments made isn't part of the rating.
            bytes[5] -= bytes[2];

            return Enumerable.Range(0, names.Length).Where(i => i != 1).Select(i => (names[i], ticks[i] * 1000.0 / Stopwatch.Frequency, bytes[i])).ToList();

            T time<T>(int phase, Func<T> action)
            {
                long allocated = GC.GetAllocatedBytesForCurrentThread();
                long start = Stopwatch.GetTimestamp();
                var result = action();
                ticks[phase] += Stopwatch.GetTimestamp() - start;
                bytes[phase] += GC.GetAllocatedBytesForCurrentThread() - allocated;
                return result;
            }
        }

        /// <summary>Goes through the maps as the index does: each worker takes the next one, reads, analyses and rates it.</summary>
        private static (double Wall, double Cpu, double Paused) measureWorkers(List<byte[]> files, int count)
        {
            var finder = newFinder();
            int next = -1;
            var process = Process.GetCurrentProcess();
            var cpu = process.TotalProcessorTime;
            var paused = GC.GetTotalPauseDuration();
            var clock = Stopwatch.StartNew();

            var workers = Enumerable.Range(0, count).Select(_ => new Thread(() =>
            {
                for (int i = Interlocked.Increment(ref next); i < files.Count; i = Interlocked.Increment(ref next))
                    finder.FindRefinedSegments(new TestWorkingBeatmap(decode(files[i])), all_skillsets, 3);
            })).ToList();

            workers.ForEach(w => w.Start());
            workers.ForEach(w => w.Join());

            double wall = clock.Elapsed.TotalMilliseconds;
            process.Refresh();
            return (wall, (process.TotalProcessorTime - cpu).TotalMilliseconds, (GC.GetTotalPauseDuration() - paused).TotalMilliseconds);
        }
    }
}
