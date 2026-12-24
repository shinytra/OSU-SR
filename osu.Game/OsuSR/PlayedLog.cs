// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using osu.Framework.Extensions;
using osu.Framework.Logging;
using osu.Framework.Platform;
using osu.Game.Beatmaps;

namespace osu.Game.OsuSR
{
    /// <summary>
    /// What the sessions played, one line each in <c>osu-sr/played-sections.txt</c>: the map, the section and why it was put in its skillset
    /// (shares of every label, stars, the rule that accepted it). The player copies it to share it, to understand or correct the sorting.
    /// </summary>
    public static class PlayedLog
    {
        private const string file = "osu-sr/played-sections.txt";
        private const int maximum_lines = 500;
        private static readonly object log_lock = new object();

        /// <summary>One readable line for the section, with its map's name and the reason it was played.</summary>
        public static string Format(BeatmapInfo map, MapSegment segment, SectionRequest? request, DateTime time)
        {
            string shares = string.Join(" ", segment.Shares.Where(p => p.Value >= 0.05).OrderByDescending(p => p.Value).Select(p => $"{p.Key.GetDescription()} {p.Value:P0}"));
            string stars = segment.LabelStars == null ? string.Empty : " | étoiles par label : " + string.Join(" ", segment.LabelStars.OrderByDescending(p => p.Value).Select(p => $"{p.Key.GetDescription()} {p.Value:N2}"));
            string why = request == null ? string.Empty : " | " + SectionFit.Of(segment, request).Describe();
            string found = segment.FoundFor is Skillset f && f != segment.Skillset ? $", trouvée pour {f.GetDescription()}" : string.Empty;

            return $"{time:yyyy-MM-dd HH:mm} | {map.Metadata.Artist} - {map.Metadata.Title} [{map.DifficultyName}] (set {map.BeatmapSet?.OnlineID}, map {map.OnlineID}, hash {map.MD5Hash}) "
                   + $"| {segment.Skillset.GetDescription()}{found} | {segment.StartTime / 1000:N1}-{segment.EndTime / 1000:N1} s, {segment.ObjectCount} notes, {SkillsetWeights.SectionStars(segment):N2}★ (map {map.StarRating:N2}★) "
                   + $"| notes : {shares}{stars}{why}";
        }

        public static void Add(Storage storage, BeatmapInfo map, MapSegment segment, SectionRequest? request)
        {
            try
            {
                string line = Format(map, segment, request, DateTime.Now);

                lock (log_lock)
                {
                    var lines = Read(storage, maximum_lines - 1);
                    lines.Add(line);
                    storage.GetStorageForDirectory("osu-sr");
                    File.WriteAllLines(storage.GetFullPath(file), lines);
                }
            }
            catch (Exception ex)
            {
                Logger.Log($"OSU SR: could not write the played sections log ({ex.Message})");
            }
        }

        /// <summary>The last lines, oldest first.</summary>
        public static List<string> Read(Storage storage, int count = maximum_lines)
        {
            lock (log_lock)
            {
                if (!storage.Exists(file))
                    return new List<string>();

                return File.ReadAllLines(storage.GetFullPath(file)).TakeLast(count).ToList();
            }
        }
    }
}
