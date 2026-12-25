// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json;
using Newtonsoft.Json.Converters;
using osu.Framework.Logging;
using osu.Framework.Platform;
using osu.Game.Online.API;
using osu.Game.OsuSR.Versus;
using osu.Game.Rulesets;
using osu.Game.Rulesets.Mods;
using osu.Game.Scoring;

namespace osu.Game.OsuSR
{
    /// <summary>
    /// The setup of a training session (skillsets and how they mix, star range, mods, series options...), kept in <c>osu-sr/session-settings.json</c>
    /// so the next session, and the next time the game starts, begins with the same.
    /// </summary>
    public class SessionSettings
    {
        private const string directory = "osu-sr";
        public const string DEFAULT_FILE = "session-settings.json";
        public const string VERSUS_FILE = "versus-settings.json";

        /// <summary>The file in <c>osu-sr</c> these settings are kept in: the versus screen has its own, so it doesn't change the training setup.</summary>
        [JsonIgnore]
        public string FileName { get; set; } = DEFAULT_FILE;

        public List<string> Skillsets { get; set; } = new List<string> { nameof(Skillset.Jumps) };
        public double MinimumStars { get; set; } = 4;
        public double MaximumStars { get; set; } = 6;

        /// <summary>Shortest and longest a played part may be (seconds, from its first to its last note). The defaults leave every part as found.</summary>
        public double MinimumDuration { get; set; }
        public double MaximumDuration { get; set; } = SegmentDuration.MAXIMUM_LIMIT;

        /// <summary>How long the whole session lasts (minutes), 0 for no limit.</summary>
        public double SessionMinutes { get; set; }

        public List<APIMod> Mods { get; set; } = new List<APIMod>();
        public bool PreferTaggedMaps { get; set; } = true;
        public bool MatchBpm { get; set; } = true;
        public bool SeriesMode { get; set; }
        public bool InfiniteMode { get; set; }
        public bool IncludeUnknownStatus { get; set; }
        public bool AdaptiveDifficulty { get; set; }
        public bool WarmUp { get; set; }
        public bool TargetWeakSpots { get; set; }
        public double RetryBelowAccuracy { get; set; }
        public int SeriesLength { get; set; } = 5;

        /// <summary>WIP: the versus (P2P) section of the setup. Off by default.</summary>
        public bool VersusEnabled { get; set; }

        /// <summary>WIP of the WIP: the host also sends the maps the guest doesn't have.</summary>
        public bool VersusSendMissingMaps { get; set; }

        public string VersusName { get; set; } = "Joueur";
        public VersusMode VersusMode { get; set; }
        public int VersusRoundsToWin { get; set; } = 2;
        public VersusRoundMetric VersusRoundMetric { get; set; }
        public double VersusGuestHandicap { get; set; } = 1;
        public bool VersusDraft { get; set; }
        public string VersusAddress { get; set; } = string.Empty;
        public string VersusRelayUrl { get; set; } = string.Empty;

        /// <summary>With several skillsets: alternate between them, or play parts that hold all of them (see <see cref="SkillsetMixMode"/>).</summary>
        [JsonConverter(typeof(StringEnumConverter))]
        public SkillsetMixMode MixMode { get; set; } = SkillsetMixMode.Alternate;

        /// <summary>Streams are played as long segments (endurance, 20 to 30 s), instead of the usual ones.</summary>
        public bool LongStreams { get; set; }

        /// <summary>
        /// Minimum share (0 to 1) of the played part that is the skillset it is played for, for every note skillset; 0 keeps each skillset's own
        /// (see <see cref="SkillsetCombinations.PlayedMinimumShare"/>). Files from before it have none: the defaults.
        /// </summary>
        public double MinimumSkillsetShare { get; set; }

        /// <summary>The same, per skillset (by name), on top of <see cref="MinimumSkillsetShare"/>. A skillset that isn't there has none.</summary>
        public Dictionary<string, double> SkillsetMinimumShares { get; set; } = new Dictionary<string, double>();

        /// <summary>The minimum share of every skillset with these settings (see <see cref="SkillsetCombinations.PlayedMinimumShare"/>).</summary>
        public IReadOnlyDictionary<Skillset, double> MinimumShares()
        {
            var overrides = SkillsetMinimumShares.Select(p => (Ok: Enum.TryParse<Skillset>(p.Key, out var parsed) && Enum.IsDefined(parsed), Skillset: parsed, p.Value))
                                                 .Where(p => p.Ok)
                                                 .GroupBy(p => p.Skillset)
                                                 .ToDictionary(g => g.Key, g => g.Last().Value);

            return Enum.GetValues<Skillset>().ToDictionary(s => s, s => SkillsetCombinations.PlayedMinimumShare(s, MinimumSkillsetShare, overrides));
        }

        /// <summary>The skillsets, without the names that are not (or no longer) skillsets.</summary>
        public IEnumerable<Skillset> ParsedSkillsets => Skillsets.Select(s => (Ok: Enum.TryParse<Skillset>(s, out var parsed) && Enum.IsDefined(parsed), Skillset: parsed))
                                                                 .Where(p => p.Ok)
                                                                 .Select(p => p.Skillset)
                                                                 .Distinct();

        /// <summary>
        /// Replaces removed skillsets by what became of them (see <see cref="SkillsetMigration"/>): stamina becomes streams with the long option,
        /// a mixed skillset becomes a combo of its parts, flow aim becomes spaced streams, high AR is dropped.
        /// </summary>
        public void Migrate()
        {
            var migrated = new List<string>();
            bool onlyMixed = Skillsets.Count > 0 && Skillsets.All(n => SkillsetMigration.WasMixed(n));

            foreach (string name in Skillsets)
            {
                if (Enum.TryParse<Skillset>(name, out var current) && Enum.IsDefined(current))
                {
                    migrated.Add(current.ToString());
                    continue;
                }

                if (SkillsetMigration.ReplacementsOf(name) is not { } replacements)
                    continue;

                migrated.AddRange(replacements.Select(r => r.ToString()));

                if (name == "Stamina")
                    LongStreams = true;

                // Only when every pick was a mixed skillset: otherwise "Jumps + Flow+streams" would become a combo of three, which almost never exists.
                if (onlyMixed)
                    MixMode = SkillsetMixMode.Combo;
            }

            Skillsets = migrated.Distinct().ToList();
        }

        /// <summary>
        /// The saved mods for <paramref name="ruleset"/>, without the ones it doesn't know (a mod removed or renamed since the setup was saved),
        /// which would otherwise reach the session as unusable mods.
        /// </summary>
        public Mod[] ModsFor(Ruleset ruleset) => Mods.Select(m => m.ToMod(ruleset)).Where(m => m is not UnknownMod).ToArray();

        public static SessionSettings Load(Storage storage, string file = DEFAULT_FILE)
        {
            try
            {
                storage = storage.GetStorageForDirectory(directory);

                if (!storage.Exists(file))
                    return new SessionSettings { FileName = file };

                using var stream = storage.GetStream(file);
                using var reader = new System.IO.StreamReader(stream);
                // Replace, not add to, the lists that have a default: otherwise the default skillset (Jumps) would come back every time the settings are loaded.
                var settings = JsonConvert.DeserializeObject<SessionSettings>(reader.ReadToEnd(), new JsonSerializerSettings { ObjectCreationHandling = ObjectCreationHandling.Replace, NullValueHandling = NullValueHandling.Ignore }) ?? new SessionSettings();
                settings.Migrate();
                settings.FileName = file;
                return settings;
            }
            catch (Exception ex)
            {
                Logger.Log($"OSU SR: could not read the session settings ({ex.Message}), using the defaults");
                return new SessionSettings { FileName = file };
            }
        }

        public void Save(Storage storage)
        {
            try
            {
                storage = storage.GetStorageForDirectory(directory);

                using var output = storage.CreateFileSafely(FileName);
                using var writer = new System.IO.StreamWriter(output);
                writer.Write(JsonConvert.SerializeObject(this, Formatting.Indented));
            }
            catch (Exception ex)
            {
                Logger.Log($"OSU SR: could not save the session settings ({ex.Message})");
            }
        }
    }
}
