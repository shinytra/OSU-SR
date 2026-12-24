// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using NUnit.Framework;
using osu.Framework.Platform;
using osu.Game.Beatmaps;
using osu.Game.Beatmaps.Formats;
using osu.Game.IO;
using osu.Game.OsuSR;
using osu.Game.Rulesets.Difficulty;
using osu.Game.Rulesets.Osu.Difficulty;
using osu.Game.Rulesets.Osu.OsuSR;
using osu.Game.Tests.Beatmaps;

namespace osu.Game.Rulesets.Osu.Tests.OsuSR
{
    /// <summary>
    /// Measuring bench for the skillset segment finder: runs it on a corpus of real maps and writes a deterministic report,
    /// so two runs (before / after a change) can be compared with <c>diff</c>.
    /// <code>OSUSR_CORPUS=&lt;dir&gt; OSUSR_REPORT=&lt;dir&gt; dotnet test osu.Game.Rulesets.Osu.Tests --filter "FullyQualifiedName~SkillsetCorpusReportTest"</code>
    /// With <c>OSUSR_CACHE=&lt;dir&gt;</c> the maps' analysis is kept there (<see cref="AnalysisCache"/>) and used by the next run, which must give the same report.
    /// With <c>OSUSR_TUNE=alt.floor=0.45,alt.jump=0.3</c> the finder has other thresholds (<see cref="FinderTuning.Parse"/>), printed at the top of the report.
    /// </summary>
    [TestFixture]
    public class SkillsetCorpusReportTest : DifficultyCalculatorTest
    {
        protected override string ResourceAssembly => "osu.Game.Rulesets.Osu.Tests";

        private const int max_segments = 3;

        private static readonly JsonSerializerOptions json_options = new JsonSerializerOptions { WriteIndented = true };

        private static readonly Skillset[] all_skillsets = Enum.GetValues<Skillset>();

        private static readonly NotePattern[] all_patterns = Enum.GetValues<NotePattern>().Where(p => p != NotePattern.None && System.Numerics.BitOperations.IsPow2((int)p)).ToArray();

        private TimeSpan findingTime;

        private record corpusMap(string Key, IWorkingBeatmap Beatmap);

        [Test, Explicit("Measuring bench, writes a report (see the class summary).")]
        public void TestWriteReport()
        {
            string? corpus = Environment.GetEnvironmentVariable("OSUSR_CORPUS");
            string reportDir = Environment.GetEnvironmentVariable("OSUSR_REPORT") is { Length: > 0 } r ? r : TestContext.CurrentContext.WorkDirectory;
            Directory.CreateDirectory(reportDir);

            // (First: a sweep with a typo must fail at once.)
            var tuning = FinderTuning.Parse(Environment.GetEnvironmentVariable("OSUSR_TUNE"));

            int skipped = 0;
            var maps = new List<corpusMap>();

            if (string.IsNullOrEmpty(corpus))
            {
                foreach (string name in new[] { "801165", "diffcalc-test" })
                    maps.Add(new corpusMap(name, GetBeatmap(name)));
            }
            else
            {
                // The folder may be osu!lazer's own file store (hashed names without extension): those are told apart by their header.
                // OSUSR_SAMPLE=N keeps about N of the files, evenly spread over the sorted list, to measure a big library quickly.
                var candidates = Directory.EnumerateFiles(corpus, "*", SearchOption.AllDirectories)
                                          .OrderBy(f => f, StringComparer.Ordinal)
                                          .Where(f => Path.GetExtension(f).ToLowerInvariant() is ".osu" or ".osz" || (Path.GetExtension(f).Length == 0 && isBeatmapFile(f)))
                                          .ToList();

                if (int.TryParse(Environment.GetEnvironmentVariable("OSUSR_SAMPLE"), out int sample) && sample > 0 && sample < candidates.Count)
                    candidates = Enumerable.Range(0, sample).Select(i => candidates[(int)((long)i * candidates.Count / sample)]).ToList();

                foreach (string file in candidates)
                {
                    string ext = Path.GetExtension(file).ToLowerInvariant();
                    string rel = Path.GetRelativePath(corpus, file).Replace('\\', '/');

                    if (ext == ".osu" || ext.Length == 0)
                    {
                        using var stream = File.OpenRead(file);
                        load(stream, rel, maps, ref skipped);
                    }
                    else if (ext == ".osz")
                    {
                        try
                        {
                            using var zip = ZipFile.OpenRead(file);

                            foreach (var entry in zip.Entries.Where(e => e.FullName.EndsWith(".osu", StringComparison.OrdinalIgnoreCase)).OrderBy(e => e.FullName, StringComparer.Ordinal))
                            {
                                using var stream = entry.Open();
                                load(stream, $"{rel}/{entry.FullName}", maps, ref skipped);
                            }
                        }
                        catch (InvalidDataException)
                        {
                            skipped++;
                        }
                    }
                }
            }

            var cache = Environment.GetEnvironmentVariable("OSUSR_CACHE") is { Length: > 0 } dir ? new AnalysisCache(new NativeStorage(dir)) : null;
            var finder = new SkillsetSegmentFinder { Weights = new SkillsetWeights(), Cache = cache, Tuning = tuning };
            var reports = new List<mapReport>();

            foreach (var map in maps.OrderBy(m => m.Key, StringComparer.Ordinal))
            {
                try
                {
                    reports.Add(analyse(finder, map));
                }
                catch (Exception e)
                {
                    TestContext.Out.WriteLine($"skipped {map.Key}: {e.GetType().Name} {e.Message}");
                    skipped++;
                }
            }

            File.WriteAllText(Path.Combine(reportDir, "corpus-report.json"), toJson(reports, skipped, tuning));
            File.WriteAllText(Path.Combine(reportDir, "corpus-report.md"), toMarkdown(reports, skipped, tuning));

            TestContext.Out.WriteLine($"{reports.Count} maps analysed, {skipped} skipped, {finder.TimeSpent.Analysing:0.0} s analysing, {finder.TimeSpent.Rating:0.0} s rating, report in {reportDir}");
            TestContext.Out.WriteLine($"finding and rating every section: {findingTime.TotalSeconds:0.00} s, cache: {cache?.Statistics.ToString() ?? "none"}");
            Assert.That(reports, Is.Not.Empty);
        }

        private static bool isBeatmapFile(string file)
        {
            try
            {
                using var stream = File.OpenRead(file);
                byte[] header = new byte[17];
                return stream.Read(header, 0, header.Length) == header.Length && System.Text.Encoding.ASCII.GetString(header) == "osu file format v";
            }
            catch (IOException)
            {
                return false;
            }
        }

        private void load(Stream source, string key, List<corpusMap> maps, ref int skipped)
        {
            try
            {
                using var content = new MemoryStream();
                source.CopyTo(content);
                content.Position = 0;
                using var reader = new LineBufferedReader(content, true);
                var decoder = (LegacyBeatmapDecoder)osu.Game.Beatmaps.Formats.Decoder.GetDecoder<Beatmap>(reader);
                decoder.ApplyOffsets = false;
                var beatmap = decoder.Decode(reader);

                if (beatmap.BeatmapInfo.Ruleset.OnlineID != 0)
                {
                    skipped++;
                    return;
                }

                beatmap.BeatmapInfo.Ruleset = new OsuRuleset().RulesetInfo;
                beatmap.BeatmapInfo.MD5Hash = Convert.ToHexStringLower(MD5.HashData(content.ToArray()));
                maps.Add(new corpusMap($"{key} [{beatmap.BeatmapInfo.DifficultyName}]", new TestWorkingBeatmap(beatmap)));
            }
            catch (Exception)
            {
                skipped++;
            }
        }

        private mapReport analyse(SkillsetSegmentFinder finder, corpusMap map)
        {
            var profile = finder.Analyse(map.Beatmap);
            var funnel = finder.Funnel = new FinderFunnel();
            var clock = Stopwatch.StartNew();
            var found = finder.FindRefinedSegments(map.Beatmap, all_skillsets, max_segments);
            findingTime += clock.Elapsed;

            double stars = new OsuDifficultyCalculator(new OsuRuleset().RulesetInfo, map.Beatmap).Calculate().StarRating;

            var coverage = new Dictionary<string, double>();

            foreach (var pattern in all_patterns)
                coverage[pattern.ToString()] = profile.Notes.Count == 0 ? 0 : (double)profile.Notes.Count(n => n.Pattern.HasFlag(pattern)) / profile.Notes.Count;

            var segments = new List<segmentReport>();
            // Numbers the physical sections of the map: the same one is often found for several skillsets.
            var sections = new List<MapSegment>();

            foreach (var skillset in all_skillsets)
            {
                if (!found.TryGetValue(skillset, out var list))
                    continue;

                foreach (var s in list)
                {
                    double own = s.Shares.TryGetValue(s.Skillset, out double share) ? share : s.Purity;

                    int section = sections.FindIndex(x => x.IsSameSection(s));

                    if (section < 0)
                    {
                        section = sections.Count;
                        sections.Add(s);
                    }

                    // Which skillset a session with everything ticked would play it for: not always the one it was found for.
                    var playedFor = SkillsetCombinations.PlayableAs(s, all_skillsets);

                    segments.Add(new segmentReport
                    {
                        Section = section,
                        PlayedFor = playedFor?.ToString(),
                        PlayedShare = playedFor is Skillset p ? round(SkillsetCombinations.PlayedAs(s, p).Purity) : null,
                        MapRatio = stars > 0 && s.StarRating is double rated ? round(rated / stars) : null,
                        Skillset = s.Skillset.ToString(),
                        Start = Math.Round(s.StartTime),
                        FirstObject = Math.Round(s.FirstObjectTime),
                        End = Math.Round(s.EndTime),
                        ObjectCount = s.ObjectCount,
                        Purity = round(s.Purity),
                        OwnShare = round(own),
                        WeightedShare = round(SkillsetSegmentFinder.WeightedShareOf(profile, s)),
                        RequiredPurity = round(finder.Tuning.MinimumShare(s.Skillset)),
                        PlayableAlone = SkillsetCombinations.PlayableAs(s, new[] { s.Skillset }) != null,
                        Long = s.Long,
                        Mixed = s.Mixed,
                        Shares = s.Shares.OrderBy(p => p.Key).ToDictionary(p => p.Key.ToString(), p => round(p.Value)),
                        Labels = s.Labels.OrderBy(l => l).Select(l => l.ToString()).ToList(),
                        StarRating = s.StarRating is double sr ? round(sr) : null,
                        LabelStars = s.LabelStars?.OrderBy(p => p.Key).ToDictionary(p => p.Key.ToString(), p => round(p.Value)),
                    });
                }
            }

            return new mapReport
            {
                Map = map.Key,
                Title = map.Beatmap.BeatmapInfo.Metadata.Title,
                Version = map.Beatmap.BeatmapInfo.DifficultyName,
                StarRating = round(stars),
                NoteCount = profile.Notes.Count,
                PatternCoverage = coverage,
                Segments = segments,
                Funnel = funnel,
            };
        }

        private static double round(double v) => Math.Round(v, 4);

        private static string toJson(List<mapReport> reports, int skipped, FinderTuning tuning)
            => JsonSerializer.Serialize(new { Skipped = skipped, Tuning = tuning.ToString(), Funnel = all_skillsets.ToDictionary(s => s.ToString(), s => funnelOf(reports, s)), Maps = reports }, json_options);

        /// <summary>The funnel of a skillset over all the maps.</summary>
        private static funnelReport funnelOf(List<mapReport> reports, Skillset skillset)
        {
            // Rules are only worth giving up on in the maps that have nothing.
            var without = reports.Where(m => m.Funnel.Count(skillset, FunnelStage.Matching) > 0 && m.Funnel.Count(skillset, FunnelStage.NoBreak) == 0).ToList();

            return new funnelReport
            {
                Stages = Enum.GetValues<FunnelStage>().ToDictionary(s => s.ToString(), s => new stageReport(
                    reports.Count(m => m.Funnel.Count(skillset, s) > 0),
                    reports.Sum(m => m.Funnel.Count(skillset, s)))),
                PlayableAlone = new stageReport(
                    reports.Count(m => m.Segments.Any(s => isPlayable(s, skillset))),
                    reports.Sum(m => m.Segments.Count(s => isPlayable(s, skillset)))),
                MapsWithoutAny = without.Count,
                MapsLostToOnly = blockers.ToDictionary(b => b.Name, b => without.Count(m => m.Funnel.CountBreaking(skillset, b.Rules) > 0)),
            };

            static bool isPlayable(segmentReport segment, Skillset skillset) => segment.Skillset == skillset.ToString() && !segment.Mixed && !segment.Long && segment.PlayableAlone;
        }

        private static readonly (string Name, FunnelRules Rules)[] blockers =
        {
            ("Length", FunnelRules.Length),
            ("Count share", FunnelRules.CountShare),
            ("Difficulty share", FunnelRules.DifficultyShare),
            ("Both shares", FunnelRules.CountShare | FunnelRules.DifficultyShare),
            ("Jump limit", FunnelRules.JumpLimit),
            ("Count share and jump limit", FunnelRules.CountShare | FunnelRules.JumpLimit),
            ("Difficulty share and jump limit", FunnelRules.DifficultyShare | FunnelRules.JumpLimit),
            ("Break", FunnelRules.Break),
        };

        /// <summary>One entry per physical section of each map.</summary>
        private static List<(mapReport Map, segmentReport Segment)> uniqueSections(IEnumerable<(mapReport Map, segmentReport Segment)> sections)
            => sections.GroupBy(s => (s.Map, s.Segment.Section)).Select(g => g.First()).ToList();

        private static double percentile(List<double> sorted, double p)
        {
            if (sorted.Count == 0)
                return double.NaN;

            double pos = p * (sorted.Count - 1);
            int lo = (int)Math.Floor(pos);
            int hi = (int)Math.Ceiling(pos);
            return sorted[lo] + (sorted[hi] - sorted[lo]) * (pos - lo);
        }

        private static string f(double v, string format = "0.000") => double.IsNaN(v) ? "-" : v.ToString(format, CultureInfo.InvariantCulture);

        private static string toMarkdown(List<mapReport> reports, int skipped, FinderTuning tuning)
        {
            var sb = new StringBuilder();
            sb.AppendLine("# Skillset corpus report");
            sb.AppendLine();
            sb.AppendLine($"Tuning (OSUSR_TUNE): {(tuning.IsDefault ? "none, the game's own thresholds" : tuning.ToString())}");
            sb.AppendLine();
            sb.AppendLine($"Maps analysed: {reports.Count}, skipped (other mode / undecodable / failed): {skipped}");
            sb.AppendLine();

            double medianMapStars = percentile(reports.Select(m => m.StarRating).OrderBy(v => v).ToList(), 0.5);
            sb.AppendLine($"Median map star rating: {f(medianMapStars, "0.00")}");
            sb.AppendLine();

            var unique = uniqueSections(reports.SelectMany(m => m.Segments.Select(s => (m, s))));
            int listed = reports.Sum(m => m.Segments.Count);
            sb.AppendLine($"Sections: {listed} listed, {unique.Count} unique (same first and last object: found for several skillsets)");
            sb.AppendLine();

            var perMap = reports.GroupBy(m => m.Segments.Select(s => s.Section).Distinct().Count()).OrderBy(g => g.Key).Select(g => $"{g.Key}:{g.Count()}");
            sb.AppendLine($"Unique sections per map (sections:maps, at most {tuning.MaximumSections ?? SkillsetCombinations.MAX_SECTIONS_PER_MAP}): {string.Join(' ', perMap)}");
            sb.AppendLine();

            var ratios = unique.Where(s => s.Segment.MapRatio != null).Select(s => s.Segment.MapRatio!.Value).OrderBy(v => v).ToList();
            var hardest = unique.Where(s => s.Segment.MapRatio != null).GroupBy(s => s.Map).Select(g => g.Max(s => s.Segment.MapRatio!.Value)).OrderBy(v => v).ToList();
            sb.AppendLine($"Section ★ / map ★ (unique sections): p10 {f(percentile(ratios, 0.1))}, median {f(percentile(ratios, 0.5))}, p90 {f(percentile(ratios, 0.9))}, max {f(percentile(ratios, 1))}");
            sb.AppendLine($"Hardest section of each map ★ / map ★: p10 {f(percentile(hardest, 0.1))}, median {f(percentile(hardest, 0.5))}, p90 {f(percentile(hardest, 0.9))}");
            sb.AppendLine();

            sb.AppendLine("## Per skillset");
            sb.AppendLine();
            sb.AppendLine("Unique sections: different sections found for the skillset. Only here: those that no other skillset has. The other columns are about the unique ones.");
            sb.AppendLine();
            sb.AppendLine("| Skillset | Maps | Sections | Unique sections | Only here | Purity p10 | Purity median | Purity p90 | Pure only | Median length (s) | Median section ★ | Median map ★ | Median section / map ★ |");
            sb.AppendLine("|---|---|---|---|---|---|---|---|---|---|---|---|---|");

            var perSkillset = new List<(Skillset Skillset, List<(mapReport Map, segmentReport Segment)> Sections)>();

            foreach (var skillset in all_skillsets)
            {
                string name = skillset.ToString();
                var all = reports.SelectMany(m => m.Segments.Where(s => s.Skillset == name).Select(s => (Map: m, Segment: s))).ToList();
                var sections = uniqueSections(all);
                int onlyHere = sections.Count(s => s.Map.Segments.All(o => o.Section != s.Segment.Section || o.Skillset == name));
                var mapRatios = sections.Where(s => s.Segment.MapRatio != null).Select(s => s.Segment.MapRatio!.Value).OrderBy(v => v).ToList();
                perSkillset.Add((skillset, sections));

                var purity = sections.Select(s => s.Segment.Purity).OrderBy(v => v).ToList();
                var lengths = sections.Select(s => (s.Segment.End - s.Segment.Start) / 1000).OrderBy(v => v).ToList();
                var secStars = sections.Where(s => s.Segment.StarRating != null).Select(s => s.Segment.StarRating!.Value).OrderBy(v => v).ToList();
                var mapStars = sections.Select(s => s.Map).Distinct().Select(m => m.StarRating).OrderBy(v => v).ToList();
                int pureOnly = sections.Count(s => s.Segment.Labels.Count == 1 && s.Segment.Labels[0] == name);

                sb.AppendLine($"| {name} | {sections.Select(s => s.Map).Distinct().Count()} | {all.Count} | {sections.Count} | {onlyHere} | {f(percentile(purity, 0.1))} | {f(percentile(purity, 0.5))} | {f(percentile(purity, 0.9))} | "
                              + $"{(sections.Count == 0 ? "-" : f((double)pureOnly / sections.Count, "P0"))} | {f(percentile(lengths, 0.5), "0.0")} | {f(percentile(secStars, 0.5), "0.00")} | {f(percentile(mapStars, 0.5), "0.00")} | {f(percentile(mapRatios, 0.5))} |");
            }

            sb.AppendLine();
            sb.AppendLine("## Purity against the floor (regular sections)");
            sb.AppendLine();
            sb.AppendLine("Mixed sections (for the combo mode only) are under the floor by definition: they are counted apart, and not in the other columns, but they are in the table above.");
            sb.AppendLine("Weighted share: share of the section's difficulty that is in the notes of the skillset.");
            sb.AppendLine();
            sb.AppendLine("| Skillset | Floor | Mixed sections | Regular sections | Maps | Purity median | Under the floor | Sections within 0.05 of the floor | Weighted share p10 | Weighted share median | Object length p10 / median / p90 (s) |");
            sb.AppendLine("|---|---|---|---|---|---|---|---|---|---|---|");

            foreach (var (skillset, sections) in perSkillset)
            {
                double floor = tuning.MinimumShare(skillset);
                var regular = sections.Where(s => !s.Segment.Mixed).ToList();
                var purity = regular.Select(s => s.Segment.Purity).OrderBy(v => v).ToList();
                var weighted = regular.Select(s => s.Segment.WeightedShare).OrderBy(v => v).ToList();
                var lengths = regular.Select(s => (s.Segment.End - s.Segment.FirstObject) / 1000).OrderBy(v => v).ToList();
                // (The purities are rounded to 4 digits.)
                int under = purity.Count(p => p < floor - 1e-4);
                int close = purity.Count(p => p >= floor - 1e-4 && p < floor + 0.05);

                sb.AppendLine($"| {skillset} | {f(floor, "0.00")} | {sections.Count - regular.Count} | {regular.Count} | {regular.Select(s => s.Map).Distinct().Count()} | {f(percentile(purity, 0.5))} | {under} | "
                              + $"{close}{(regular.Count == 0 ? string.Empty : $" ({f((double)close / regular.Count, "P0")})")} | {f(percentile(weighted, 0.1))} | {f(percentile(weighted, 0.5))} | "
                              + $"{f(percentile(lengths, 0.1), "0.0")} / {f(percentile(lengths, 0.5), "0.0")} / {f(percentile(lengths, 0.9), "0.0")} |");
            }

            appendFunnel(sb, reports);

            sb.AppendLine();
            sb.AppendLine("## Section star histogram (0.5 buckets)");
            sb.AppendLine();

            foreach (var (skillset, sections) in perSkillset)
            {
                var buckets = sections.Where(s => s.Segment.StarRating != null)
                                      .GroupBy(s => Math.Floor(s.Segment.StarRating!.Value * 2) / 2)
                                      .OrderBy(g => g.Key)
                                      .Select(g => $"{f(g.Key, "0.0")}:{g.Count()}");

                sb.AppendLine($"- {skillset}: {(sections.Count == 0 ? "-" : string.Join(' ', buckets))}");
            }

            sb.AppendLine();
            sb.AppendLine("## Pattern coverage (mean share of notes per map)");
            sb.AppendLine();

            foreach (var pattern in all_patterns)
                sb.AppendLine($"- {pattern}: {f(reports.Count == 0 ? 0 : reports.Average(m => m.PatternCoverage[pattern.ToString()]), "P1")}");

            appendWorst(sb, "Top 10 regular sections by lowest purity margin (purity - skillset's required purity)",
                reports, s => s.Mixed ? double.PositiveInfinity : s.Purity - s.RequiredPurity);
            appendWorst(sb, "Top 10 sections by lowest own share (share of the section's notes matching its skillset)",
                reports, s => s.OwnShare);
            appendAltExamples(sb, reports, tuning);

            return sb.ToString();
        }

        /// <summary>What each rule of the finder costs each skillset (regular sections only: neither long nor mixed).</summary>
        private static void appendFunnel(StringBuilder sb, List<mapReport> reports)
        {
            var funnels = all_skillsets.Select(s => (Skillset: s, Funnel: funnelOf(reports, s))).ToList();
            string[] stages = Enum.GetNames<FunnelStage>();

            sb.AppendLine();
            sb.AppendLine("## Funnel (regular sections)");
            sb.AppendLine();
            sb.AppendLine("Maps / how many, at each stage, among those that passed the ones before. Notes: notes of the skillset. Matching to NearBest: stretches between two bar lines "
                          + "with enough notes of the skillset, then long enough, over the floor in notes, over it in difficulty, with few enough jumps (alt), without a break, not too easy next to the best one. "
                          + "Picked: sections found. Selected: sections kept once all the skillsets share the map's (from here on a section found for another skillset can count too). "
                          + "Playable alone: those that a session with only this skillset ticked plays (with the game's own limits, whatever the tuning).");
            sb.AppendLine();
            sb.AppendLine($"| Skillset | {string.Join(" | ", stages)} | Playable alone |");
            sb.AppendLine($"|---|{string.Concat(stages.Select(_ => "---|"))}---|");

            foreach (var (skillset, funnel) in funnels)
                sb.AppendLine($"| {skillset} | {string.Join(" | ", stages.Select(s => funnel.Stages[s]))} | {funnel.PlayableAlone} |");

            sb.AppendLine();
            sb.AppendLine("### What keeps maps out");
            sb.AppendLine();
            sb.AppendLine("Maps with enough notes of the skillset in some stretch, but none that passes every rule up to NoBreak. Then in how many of them some stretch only breaks this rule "
                          + "(or these two): the maps that giving up on it would bring back. A map can be in several columns, or in none.");
            sb.AppendLine();
            sb.AppendLine($"| Skillset | Maps without any | {string.Join(" | ", blockers.Select(b => b.Name))} |");
            sb.AppendLine($"|---|---|{string.Concat(blockers.Select(_ => "---|"))}");

            foreach (var (skillset, funnel) in funnels)
                sb.AppendLine($"| {skillset} | {funnel.MapsWithoutAny} | {string.Join(" | ", blockers.Select(b => funnel.MapsLostToOnly[b.Name]))} |");

            appendAltFloors(sb, reports);
            appendAltMisses(sb, reports);
        }

        /// <summary>How many maps would have an alt section with other floors and jump limits, without a run for each.</summary>
        private static void appendAltFloors(StringBuilder sb, List<mapReport> reports)
        {
            double[] floors = { 0.6, 0.55, 0.5, 0.45, 0.4, 0.35, 0.3 };
            double[] limits = { 0.15, 0.2, 0.25, 0.3, 0.35, 0.4, 1 };

            sb.AppendLine();
            sb.AppendLine("### Alt: maps by floor and jump limit");
            sb.AppendLine();
            sb.AppendLine("Maps with at least one stretch that is long enough, without a break, and within the floor (rows) and the jump limit (columns): "
                          + "with the floor on notes and difficulty (alt.share=min) / on notes only (alt.share=count). A few may still be lost when the skillsets share the map's sections.");
            sb.AppendLine();
            sb.AppendLine($"| Floor | {string.Join(" | ", limits.Select(l => $"jumps {f(l, "P0")}"))} |");
            sb.AppendLine($"|---|{string.Concat(limits.Select(_ => "---|"))}");

            foreach (double floor in floors)
                sb.AppendLine($"| {f(floor, "0.00")} | {string.Join(" | ", limits.Select(l => $"{maps(floor, l, false)} / {maps(floor, l, true)}"))} |");

            int maps(double floor, double limit, bool notesOnly) => reports.Count(m => m.Funnel.HighestShare(Skillset.Alt, limit, notesOnly) >= floor);
        }

        /// <summary>The maps that came the closest to having an alt section.</summary>
        private static void appendAltMisses(StringBuilder sb, List<mapReport> reports)
        {
            const int examples = 40;

            var misses = reports.Where(m => m.Funnel.Count(Skillset.Alt, FunnelStage.Selected) == 0)
                                .Select(m => (Map: m, Window: m.Funnel.Closest(Skillset.Alt)))
                                .Where(x => x.Window != null)
                                .OrderByDescending(x => x.Window!.Stage).ThenByDescending(x => x.Window!.CountShare).ThenBy(x => x.Map.Map, StringComparer.Ordinal)
                                .ToList();

            sb.AppendLine();
            sb.AppendLine("### Alt: closest misses");
            sb.AppendLine();
            sb.AppendLine($"{Math.Min(examples, misses.Count)} of {misses.Count} maps with enough alt notes in some stretch and no regular alt section in the end: the stretch that got the furthest. "
                          + "Broken None: found, but lost when the skillsets share the map's sections.");
            sb.AppendLine();
            sb.AppendLine("| Map | Time (s) | Alt notes | Alt difficulty | Jumps | Broken |");
            sb.AppendLine("|---|---|---|---|---|---|");

            foreach (var (map, w) in misses.Take(examples))
                sb.AppendLine($"| {nameOf(map)} | {f(w!.Start / 1000, "0.0")}-{f(w.End / 1000, "0.0")} | {f(w.CountShare, "P0")} | {f(w.DifficultyShare, "P0")} | {f(w.JumpShare, "P0")} | {w.Broken} |");
        }

        private static string nameOf(mapReport map) => $"{map.Title} [{map.Version}]".Replace("|", "\\|");

        /// <summary>Alt sections to go and look at in the game: the scarcest skillset, and the one most easily mistaken (for jumps, or for nothing at all).</summary>
        private static void appendAltExamples(StringBuilder sb, List<mapReport> reports, FinderTuning tuning)
        {
            const int examples = 25;
            const string alt = nameof(Skillset.Alt);
            const string jumps = nameof(Skillset.Jumps);

            // One section per map before a second one of any (the same map may be there several times, as other files), regular ones before the ones for combos.
            var sections = reports.SelectMany(m => m.Segments.Where(s => s.Skillset == alt)
                                                    .OrderBy(s => s.Mixed).ThenByDescending(s => s.StarRating ?? 0).ThenBy(s => s.Start)
                                                    .Select((s, i) => (Map: m, Segment: s, Rank: i)))
                                  .OrderBy(x => x.Segment.Mixed).ThenBy(x => x.Rank).ThenBy(x => x.Map.Map, StringComparer.Ordinal)
                                  .ToList();
            var regular = sections.Where(x => !x.Segment.Mixed).ToList();

            sb.AppendLine();
            sb.AppendLine("## Alt examples");
            sb.AppendLine();
            sb.AppendLine($"{Math.Min(examples, sections.Count)} of {sections.Count} alt sections ({regular.Count} regular on {regular.Select(x => x.Map).Distinct().Count()} maps). Times are those of the first and last notes.");

            if (regular.Count > 0)
            {
                sb.AppendLine($"Jumps in the regular ones: {f(regular.Average(x => x.Segment.Shares[jumps]), "P1")} of the notes on average, {f(regular.Max(x => x.Segment.Shares[jumps]), "P1")} at most "
                              + $"(limit {f(tuning.AltMaximumJumpShare, "P0")}).");
            }

            sb.AppendLine();
            sb.AppendLine("| Map | Time (s) | Alt | Jumps | ★ | Kind |");
            sb.AppendLine("|---|---|---|---|---|---|");

            foreach (var (map, s, _) in sections.Take(examples))
            {
                sb.AppendLine($"| {nameOf(map)} | {f(s.FirstObject / 1000, "0.0")}-{f(s.End / 1000, "0.0")} | {f(s.Shares[alt], "P0")} | {f(s.Shares[jumps], "P0")} | {f(s.StarRating ?? double.NaN, "0.00")} | {(s.Mixed ? "combo" : "regular")} |");
            }
        }

        private static void appendWorst(StringBuilder sb, string title, List<mapReport> reports, Func<segmentReport, double> key)
        {
            sb.AppendLine();
            sb.AppendLine($"## {title}");
            sb.AppendLine();

            var worst = reports.SelectMany(m => m.Segments.Select(s => (Map: m, Segment: s)))
                               .OrderBy(x => key(x.Segment))
                               .ThenBy(x => x.Map.Map, StringComparer.Ordinal)
                               .ThenBy(x => x.Segment.Start)
                               .Take(10);

            foreach (var (map, s) in worst)
            {
                sb.AppendLine($"- {map.Map}: {s.Skillset} {s.Start / 1000:0.0}-{s.End / 1000:0.0}s, {s.ObjectCount} objects, purity {f(s.Purity)} (required {f(s.RequiredPurity)}), own share {f(s.OwnShare)}, "
                              + $"labels [{string.Join(',', s.Labels)}], played for {(s.PlayedFor == null ? "-" : $"{s.PlayedFor} ({f(s.PlayedShare ?? double.NaN)})")}, {(s.StarRating is double sr ? f(sr, "0.00") + "★" : "no ★")}");
            }
        }

        private class mapReport
        {
            public string Map { get; set; } = string.Empty;
            public string Title { get; set; } = string.Empty;
            public string Version { get; set; } = string.Empty;
            public double StarRating { get; set; }
            public int NoteCount { get; set; }
            public Dictionary<string, double> PatternCoverage { get; set; } = new Dictionary<string, double>();
            public List<segmentReport> Segments { get; set; } = new List<segmentReport>();

            [JsonIgnore]
            public FinderFunnel Funnel { get; set; } = new FinderFunnel();
        }

        private record stageReport(int Maps, int Count)
        {
            public override string ToString() => $"{Maps} / {Count}";
        }

        private class funnelReport
        {
            public Dictionary<string, stageReport> Stages { get; set; } = new Dictionary<string, stageReport>();
            public stageReport PlayableAlone { get; set; } = new stageReport(0, 0);
            public int MapsWithoutAny { get; set; }
            public Dictionary<string, int> MapsLostToOnly { get; set; } = new Dictionary<string, int>();
        }

        private class segmentReport
        {
            /// <summary>The skillset it was found for: Purity and OwnShare are this one's.</summary>
            public string Skillset { get; set; } = string.Empty;

            /// <summary>Which physical section of the map it is (the same number for the same first and last object).</summary>
            public int Section { get; set; }

            public string? PlayedFor { get; set; }

            /// <summary>Share of the notes of <see cref="PlayedFor"/>.</summary>
            public double? PlayedShare { get; set; }

            public double? MapRatio { get; set; }
            public double Start { get; set; }
            public double FirstObject { get; set; }
            public double End { get; set; }
            public int ObjectCount { get; set; }
            public double Purity { get; set; }
            public double OwnShare { get; set; }
            public double RequiredPurity { get; set; }

            /// <summary>Share of the difficulty of the section that is in the notes of its skillset.</summary>
            public double WeightedShare { get; set; }

            /// <summary>Whether a session with only <see cref="Skillset"/> ticked plays it.</summary>
            [JsonIgnore]
            public bool PlayableAlone { get; set; }

            public bool Long { get; set; }
            public bool Mixed { get; set; }
            public Dictionary<string, double> Shares { get; set; } = new Dictionary<string, double>();
            public List<string> Labels { get; set; } = new List<string>();
            public double? StarRating { get; set; }
            public Dictionary<string, double>? LabelStars { get; set; }
        }

        protected override DifficultyCalculator CreateDifficultyCalculator(IWorkingBeatmap beatmap) => new OsuDifficultyCalculator(new OsuRuleset().RulesetInfo, beatmap);

        protected override Ruleset CreateRuleset() => new OsuRuleset();
    }
}
