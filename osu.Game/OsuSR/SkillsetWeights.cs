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
    /// Per-skillset coefficients on star ratings, which make the stars of different skillsets comparable: lazer's star rating undervalues some skills
    /// (tech at 6★ plays like jumps at about 6.7★), so the stars of a skillset are multiplied by its coefficient (<see cref="Adjust(Skillset, double)"/>) whenever they are
    /// compared with another skillset's or with the player's star range:
    /// <list type="bullet">
    /// <item>which skillsets a part really has (see <see cref="SkillsetCombinations.LABEL_STAR_RATIO"/>),</item>
    /// <item>whether the skillsets of a combo are at a similar level (see <see cref="SkillsetCombinations.IsCoherent"/>).</item>
    /// </list>
    /// They are applied after lazer's calculation, never inside it. The coefficients are kept in <c>osu-sr/skillset-coefficients.json</c>
    /// (created with the defaults the first time), where they can be edited; changing them makes the analysis of the library run again.
    /// </summary>
    public class SkillsetWeights
    {
        private const string directory = "osu-sr";

        // The skillset list changed (the old file, skillset-weights.json, has removed skillsets and older estimates): a new file starts from the new defaults.
        private const string file = "skillset-coefficients.json";

        /// <summary>
        /// Bounds of the coefficients read from the file, so that a wrong estimate can't turn the comparisons upside down.
        /// The upper bound is above the [0.90, 1.10] of the first estimates because tech is clearly undervalued (about 1.12, see <see cref="DEFAULTS"/>).
        /// </summary>
        public const double MINIMUM = 0.90;

        public const double MAXIMUM = 1.15;

        /// <summary>
        /// Starting values, relative to jumps (1, the scale of aim in lazer's star rating). They are estimates from the community's view of
        /// lazer's 2025-2026 rating (osu-sr/coefficients-skillsets.md), not measurements; tune them from what feels wrong while playing
        /// (the F7 reports show which parts were misjudged).
        /// </summary>
        public static readonly IReadOnlyDictionary<Skillset, double> DEFAULTS = new Dictionary<Skillset, double>
        {
            [Skillset.Jumps] = 1.00,
            // Farm streams are thought overrated, very fast ones were nerfed: a little under 1.
            [Skillset.Streams] = 0.98,
            // Wide spacing was buffed, but spaced streams still play harder than rated.
            [Skillset.SpacedStreams] = 1.03,
            [Skillset.Bursts] = 1.03,
            // Alt and flowing aim at alt speed are underrated (the old flow aim estimate was 1.05).
            [Skillset.Alt] = 1.04,
            [Skillset.FingerControl] = 1.05,
            // Tech at 6★ plays like jumps at 6.7★ (lucas): 6.7 / 6 ≈ 1.12.
            [Skillset.Tech] = 1.12,
            [Skillset.Sliders] = 1.03,
            [Skillset.LowAr] = 1.03,
            [Skillset.Reading] = 1.00,
        };

        private static readonly JsonSerializerOptions options = new JsonSerializerOptions { WriteIndented = true };

        private readonly Dictionary<Skillset, double> values;

        /// <param name="overrides">Coefficients that replace the defaults. They are not bounded here (tests use extreme ones): <see cref="Load"/> bounds what it reads.</param>
        public SkillsetWeights(IReadOnlyDictionary<Skillset, double>? overrides = null)
        {
            values = new Dictionary<Skillset, double>(DEFAULTS);

            if (overrides == null)
                return;

            foreach (var (skillset, value) in overrides)
            {
                if (value > 0.1 && value < 10)
                    values[skillset] = value;
            }
        }

        public double this[Skillset skillset] => values.GetValueOrDefault(skillset, 1);

        /// <summary>Stars of a skillset, made comparable with other skillsets' (see <see cref="DEFAULTS"/>).</summary>
        public double Adjust(Skillset skillset, double stars) => stars * this[skillset];

        /// <summary>Raw stars of each skillset, adjusted.</summary>
        public Dictionary<Skillset, double> Adjust(IReadOnlyDictionary<Skillset, double> rawStars) => rawStars.ToDictionary(p => p.Key, p => Adjust(p.Key, p.Value));

        /// <summary>
        /// The star rating of a part on the common scale, which the session's star range applies to: its star rating times the coefficient of its main skillset
        /// (its dominant label, see <see cref="SkillsetCombinations.Dominant"/>, or the skillset it was found for). A part of a property skillset
        /// (tech, low AR, reading: see <see cref="SkillsetCombinations.PROPERTY_SKILLSETS"/>) is rated as a whole for that skillset, so its coefficient is that skillset's.
        /// Null if it was not rated yet.
        /// </summary>
        public double? AdjustedStars(MapSegment segment)
        {
            if (segment.StarRating is not double stars)
                return null;

            // OSU SR: property skillsets never dominate a part (their notes are the others'): they don't set its scale either, unless the part was found for them.
            var main = SkillsetCombinations.PROPERTY_SKILLSETS.Contains(segment.Skillset)
                ? segment.Skillset
                : SkillsetCombinations.Dominant(segment) ?? segment.Skillset;

            return Adjust(main, stars);
        }

        /// <summary>
        /// The real difficulty of a part: the osu! star rating of the part alone, with no coefficient. It is what the session's star range applies to
        /// (a skillset's own scale is too abstract once several skillsets are mixed). Null if it was not rated yet.
        /// </summary>
        // OSU SR: the star range follows the played section's own difficulty, not its skillset's adjusted scale (AdjustedStars is kept for comparing skillsets).
        public static double? SectionStars(MapSegment segment) => segment.StarRating;

        /// <summary>Identifies these values, so what was analysed with other weights isn't reused.</summary>
        public string Signature => string.Join(",", values.OrderBy(p => p.Key).Select(p => p.Value.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture)));

        /// <summary>Reads the coefficients file (writing it with the defaults if it doesn't exist). Values are bounded to [<see cref="MINIMUM"/>, <see cref="MAXIMUM"/>].</summary>
        public static SkillsetWeights Load(Storage storage)
        {
            storage = storage.GetStorageForDirectory(directory);

            try
            {
                if (!storage.Exists(file))
                {
                    using var output = storage.CreateFileSafely(file);
                    JsonSerializer.Serialize(output, DEFAULTS.ToDictionary(p => p.Key.ToString(), p => p.Value), options);
                    return new SkillsetWeights();
                }

                using var stream = storage.GetStream(file);
                var loaded = JsonSerializer.Deserialize<Dictionary<string, double>>(stream);
                var parsed = new Dictionary<Skillset, double>();

                // Unknown names (removed skillsets, typos) are left out.
                foreach (var (name, value) in loaded ?? new Dictionary<string, double>())
                {
                    if (Enum.TryParse(name, out Skillset skillset) && Enum.IsDefined(skillset))
                        parsed[skillset] = Math.Clamp(value, MINIMUM, MAXIMUM);
                }

                return new SkillsetWeights(parsed);
            }
            catch (Exception ex)
            {
                Logger.Log($"OSU SR: could not read the skillset coefficients ({ex.Message}), using the defaults");
                return new SkillsetWeights();
            }
        }
    }
}
