// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using osu.Framework.Logging;
using osu.Framework.Platform;

namespace osu.Game.OsuSR
{
    /// <summary>
    /// The player's own corrections of the index: sections of a map that were excluded, given another skillset or other bounds, or added by hand.
    /// Kept apart from the segment cache (in <c>osu-sr/segment-overrides.json</c>), so they survive a new indexing: each correction remembers
    /// which automatic section it replaces (skillset and time window), and is applied again to whatever the detection finds there next time.
    /// </summary>
    public class SegmentOverrides
    {
        private const string directory = "osu-sr";
        private const string overrides_file = "segment-overrides.json";

        /// <summary>The share of the shorter of two windows that must be common for them to count as the same section.</summary>
        private const double same_section_overlap = 0.5;

        private static readonly JsonSerializerOptions write_options = new JsonSerializerOptions { WriteIndented = true };

        private readonly Storage storage;
        private readonly object syncRoot = new object();
        private readonly Dictionary<string, List<SectionOverride>> maps = new Dictionary<string, List<SectionOverride>>();

        public SegmentOverrides(Storage storage)
        {
            this.storage = storage.GetStorageForDirectory(directory);
            load();
        }

        /// <summary>One correction. It replaces the automatic section it was made on (when there is one), or adds a section.</summary>
        public class SectionOverride
        {
            /// <summary>The skillset of the automatic section this replaces. Null for a section added by hand.</summary>
            public Skillset? OriginalSkillset { get; set; }

            public double OriginalFirstObjectTime { get; set; }

            public double OriginalEndTime { get; set; }

            /// <summary>What to play instead. Null: the section is excluded.</summary>
            public MapSegment? Segment { get; set; }

            public bool IsManual => OriginalSkillset == null;

            public bool Matches(MapSegment auto)
            {
                if (OriginalSkillset != auto.Skillset)
                    return false;

                double common = Math.Min(OriginalEndTime, auto.EndTime) - Math.Max(OriginalFirstObjectTime, auto.FirstObjectTime);
                double shorter = Math.Max(1, Math.Min(OriginalEndTime - OriginalFirstObjectTime, auto.EndTime - auto.FirstObjectTime));
                return common >= shorter * same_section_overlap;
            }
        }

        /// <summary>
        /// A section as the player sees it: what the detection found (if it found it), and what is played instead (if the player changed it).
        /// </summary>
        /// <param name="Auto">The section found by the detection. Null for a section added by hand.</param>
        /// <param name="Effective">What is played. Null when the section is excluded.</param>
        /// <param name="Override">The correction, or null when the section is as the detection found it.</param>
        public record SectionEntry(MapSegment? Auto, MapSegment? Effective, SectionOverride? Override)
        {
            public bool IsExcluded => Effective == null;

            public bool IsModified => Override != null;
        }

        /// <summary>Number of maps with at least one correction.</summary>
        public int MapCount
        {
            get
            {
                lock (syncRoot)
                    return maps.Count;
            }
        }

        public bool HasOverrides(string mapHash)
        {
            lock (syncRoot)
                return maps.ContainsKey(mapHash);
        }

        /// <summary>
        /// The sections to play for one skillset of a map: the detected ones minus the corrected ones, plus the corrected ones that now belong to this skillset.
        /// </summary>
        /// <param name="mapHash">The hash of the map's file.</param>
        /// <param name="skillset">The skillset the sections are wanted for.</param>
        /// <param name="auto">What the detection found for this skillset.</param>
        public IReadOnlyList<MapSegment> Apply(string mapHash, Skillset skillset, IReadOnlyList<MapSegment> auto)
        {
            lock (syncRoot)
            {
                if (!maps.TryGetValue(mapHash, out var list))
                    return auto;

                var result = auto.Where(a => !list.Any(o => o.Matches(a))).ToList();
                result.AddRange(list.Where(o => o.Segment is { } s && s.Skillset == skillset).Select(o => o.Segment!));
                return result;
            }
        }

        /// <summary>
        /// Whether the player corrected (excluded, retargeted or moved) a detected section of the map that is the same window as <paramref name="auto"/>, whatever skillset it was found for.
        /// A session that plays a section for another skillset than the one it was found for (see <see cref="SkillsetCombinations.PlayableAs"/>) skips these:
        /// the same window found for another skillset must not bring back what the player took out.
        /// </summary>
        public bool Covers(string mapHash, MapSegment auto)
        {
            lock (syncRoot)
            {
                if (!maps.TryGetValue(mapHash, out var list))
                    return false;

                return list.Any(o => !o.IsManual && o.Matches(auto with { Skillset = o.OriginalSkillset!.Value }));
            }
        }

        /// <summary>All the sections of a map, from every skillset the detection found them for, with the corrections applied. In time order.</summary>
        public IReadOnlyList<SectionEntry> Describe(string mapHash, IEnumerable<MapSegment> autoSegments)
        {
            var entries = new List<SectionEntry>();

            lock (syncRoot)
            {
                maps.TryGetValue(mapHash, out var list);
                var used = new HashSet<SectionOverride>();

                foreach (var auto in autoSegments)
                {
                    var match = list?.FirstOrDefault(o => o.Matches(auto));

                    if (match == null)
                        entries.Add(new SectionEntry(auto, auto, null));
                    else
                    {
                        used.Add(match);
                        entries.Add(new SectionEntry(auto, match.Segment, match));
                    }
                }

                // Sections added by hand, and corrections whose automatic section the detection doesn't find any more.
                if (list != null)
                    entries.AddRange(list.Where(o => !used.Contains(o)).Select(o => new SectionEntry(null, o.Segment, o)));
            }

            return entries.OrderBy(e => (e.Effective ?? e.Auto)!.FirstObjectTime).ToList();
        }

        /// <summary>Leaves a section out of sessions.</summary>
        public void Exclude(string mapHash, SectionEntry entry)
        {
            lock (syncRoot)
            {
                if (entry.Override is { } existing)
                {
                    // A section that only exists because the player added it: excluding it is the same as deleting it.
                    if (existing.IsManual)
                        remove(mapHash, existing);
                    else
                        existing.Segment = null;
                }
                else if (entry.Auto is { } auto)
                    getList(mapHash).Add(forAuto(auto, null));
            }

            Save();
        }

        /// <summary>Plays <paramref name="replacement"/> instead of the section (other skillset, other bounds).</summary>
        public void Replace(string mapHash, SectionEntry entry, MapSegment replacement)
        {
            lock (syncRoot)
            {
                if (entry.Override is { } existing)
                    existing.Segment = replacement;
                else if (entry.Auto is { } auto)
                    getList(mapHash).Add(forAuto(auto, replacement));
            }

            Save();
        }

        /// <summary>Adds a section that the detection didn't find.</summary>
        public void Add(string mapHash, MapSegment segment)
        {
            lock (syncRoot)
                getList(mapHash).Add(new SectionOverride { Segment = segment });

            Save();
        }

        /// <summary>Goes back to what the detection found for a section (a section added by hand is deleted).</summary>
        public void Restore(string mapHash, SectionEntry entry)
        {
            lock (syncRoot)
            {
                if (entry.Override != null)
                    remove(mapHash, entry.Override);
            }

            Save();
        }

        /// <summary>Removes every correction of a map.</summary>
        public void ResetMap(string mapHash)
        {
            lock (syncRoot)
                maps.Remove(mapHash);

            Save();
        }

        /// <summary>The section with another skillset and/or other bounds, as it is played. Everything else (tempo, scores) stays as it was.</summary>
        /// <param name="skillset">The skillset it now belongs to.</param>
        /// <param name="firstObjectTime">Time (ms) of its first note.</param>
        /// <param name="endTime">Time (ms) at which its last note ends.</param>
        /// <param name="basis">The section it comes from (the detected one, or the already corrected one).</param>
        /// <param name="starRating">The star rating of the new bounds (null keeps the one of <paramref name="basis"/>).</param>
        /// <param name="objectCount">The number of hit objects between the new bounds.</param>
        public static MapSegment Retarget(MapSegment basis, Skillset skillset, double firstObjectTime, double endTime, double? starRating, int objectCount)
        {
            // Keeps the lead-in before the first object that the section had.
            double leadIn = basis.FirstObjectTime - basis.StartTime;

            var scores = new Dictionary<Skillset, double>(basis.Scores);

            if (!scores.ContainsKey(skillset))
                scores[skillset] = basis.Scores.Values.DefaultIfEmpty(0).Max();

            return basis with
            {
                Skillset = skillset,
                // The player says what the section is: that is its only label, and what it is found for in a combo (no shares, no stars per skillset).
                Labels = new[] { skillset },
                LabelStars = null,
                Shares = new Dictionary<Skillset, double>(),
                Mixed = false,
                Purity = 1,
                StartTime = Math.Max(0, firstObjectTime - leadIn),
                FirstObjectTime = firstObjectTime,
                EndTime = endTime,
                ObjectCount = objectCount,
                Scores = scores,
                StarRating = starRating ?? basis.StarRating,
            };
        }

        /// <summary>A section made from scratch (for <see cref="Add"/>): the star rating and object count are the caller's to work out.</summary>
        public static MapSegment CreateManual(Skillset skillset, double firstObjectTime, double endTime, double starRating, int objectCount)
        {
            return new MapSegment
            {
                Skillset = skillset,
                StartTime = Math.Max(0, firstObjectTime - 1000),
                FirstObjectTime = firstObjectTime,
                EndTime = endTime,
                ObjectCount = objectCount,
                StarRating = starRating,
                Scores = new Dictionary<Skillset, double> { [skillset] = 1 },
                Labels = new[] { skillset },
            };
        }

        private static SectionOverride forAuto(MapSegment auto, MapSegment? replacement) => new SectionOverride
        {
            OriginalSkillset = auto.Skillset,
            OriginalFirstObjectTime = auto.FirstObjectTime,
            OriginalEndTime = auto.EndTime,
            Segment = replacement,
        };

        private List<SectionOverride> getList(string mapHash)
        {
            if (!maps.TryGetValue(mapHash, out var list))
                maps[mapHash] = list = new List<SectionOverride>();

            return list;
        }

        private void remove(string mapHash, SectionOverride item)
        {
            if (!maps.TryGetValue(mapHash, out var list))
                return;

            list.Remove(item);

            if (list.Count == 0)
                maps.Remove(mapHash);
        }

        public void Save()
        {
            lock (syncRoot)
            {
                try
                {
                    using var stream = storage.CreateFileSafely(overrides_file);
                    JsonSerializer.Serialize(stream, maps, write_options);
                }
                catch (Exception ex)
                {
                    Logger.Log($"OSU SR: could not save the segment corrections ({ex.Message})");
                }
            }
        }

        private void load()
        {
            try
            {
                if (!storage.Exists(overrides_file))
                    return;

                using var stream = storage.GetStream(overrides_file);
                var loaded = JsonSerializer.Deserialize<Dictionary<string, List<SectionOverride>>>(stream);

                if (loaded == null)
                    return;

                // (Skillsets that were removed are read as what replaces them, see SkillsetJsonConverter: a label may then appear twice.)
                foreach (var item in loaded.Values.SelectMany(l => l).Where(o => o.Segment != null))
                    item.Segment = item.Segment! with { Labels = item.Segment.Labels.Distinct().ToArray() };

                foreach (var entry in loaded.Where(e => e.Value.Count > 0))
                    maps[entry.Key] = entry.Value;
            }
            catch (Exception ex)
            {
                Logger.Log($"OSU SR: could not read the segment corrections ({ex.Message})");
            }
        }
    }
}
