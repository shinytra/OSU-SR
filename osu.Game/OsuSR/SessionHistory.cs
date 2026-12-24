// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.Collections.Generic;
using System.Linq;
using JetBrains.Annotations;
using Newtonsoft.Json;
using osu.Framework.Logging;
using osu.Framework.Platform;
using osu.Game.OsuSR.Screens;

namespace osu.Game.OsuSR
{
    /// <summary>One played skillset in a finished session.</summary>
    [UsedImplicitly(ImplicitUseTargetFlags.WithMembers)] // Read and written by the JSON file.
    public record SkillsetProgress(string Skillset, int Parts, double Accuracy, double? Stars);

    /// <summary>A finished session: when, and how each skillset went.</summary>
    [UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
    public record SessionRecord(DateTime Date, List<SkillsetProgress> Skillsets);

    /// <summary>
    /// What past sessions achieved, per skillset, kept in <c>osu-sr/session-history.json</c> (the last <see cref="MAXIMUM_SESSIONS"/>),
    /// to show progress from one session to the next.
    /// </summary>
    public class SessionHistory
    {
        public const int MAXIMUM_SESSIONS = 200;
        private const string directory = "osu-sr";
        private const string file = "session-history.json";

        public List<SessionRecord> Sessions { get; set; } = new List<SessionRecord>();

        public static SessionRecord? Record(IReadOnlyList<SegmentResult> results, DateTime date)
        {
            if (results.Count == 0)
                return null;

            return new SessionRecord(date, results.GroupBy(r => r.Segment.Skillset)
                                                  .Select(g => new SkillsetProgress(g.Key.ToString(), g.Count(), g.Average(r => r.Accuracy), g.Average(r => r.Segment.StarRating)))
                                                  .ToList());
        }

        /// <summary>The accuracy of the skillset the last time it was played, or null when it never was.</summary>
        public SkillsetProgress? LastOf(Skillset skillset)
            => Sessions.AsEnumerable().Reverse().SelectMany(s => s.Skillsets).FirstOrDefault(p => p.Skillset == skillset.ToString());

        public void Add(SessionRecord record)
        {
            Sessions.Add(record);

            if (Sessions.Count > MAXIMUM_SESSIONS)
                Sessions.RemoveRange(0, Sessions.Count - MAXIMUM_SESSIONS);
        }

        public static SessionHistory Load(Storage storage)
        {
            try
            {
                storage = storage.GetStorageForDirectory(directory);

                if (!storage.Exists(file))
                    return new SessionHistory();

                using var stream = storage.GetStream(file);
                using var reader = new System.IO.StreamReader(stream);
                return JsonConvert.DeserializeObject<SessionHistory>(reader.ReadToEnd()) ?? new SessionHistory();
            }
            catch (Exception ex)
            {
                Logger.Log($"OSU SR: could not read the session history ({ex.Message})");
                return new SessionHistory();
            }
        }

        public void Save(Storage storage)
        {
            try
            {
                using var output = storage.GetStorageForDirectory(directory).CreateFileSafely(file);
                using var writer = new System.IO.StreamWriter(output);
                writer.Write(JsonConvert.SerializeObject(this, Formatting.Indented));
            }
            catch (Exception ex)
            {
                Logger.Log($"OSU SR: could not save the session history ({ex.Message})");
            }
        }
    }
}
