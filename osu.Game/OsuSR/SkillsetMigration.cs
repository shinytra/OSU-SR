// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace osu.Game.OsuSR
{
    /// <summary>
    /// What became of the skillsets that were removed, so files written by older versions (session settings, corrections, cache) still load.
    /// </summary>
    public static class SkillsetMigration
    {
        /// <summary>
        /// The skillsets that replace a removed one, by its old name (empty: nothing replaces it), or null when the name is not one of a removed skillset.
        /// </summary>
        public static IReadOnlyList<Skillset>? ReplacementsOf(string name) => name switch
        {
            // Flowing aim is covered by spaced streams (at stream speed) and alt (slower).
            "FlowAim" => new[] { Skillset.SpacedStreams },
            // Approach rate alone is not a skill to train: high AR parts are not looked for any more.
            "HighAr" => Array.Empty<Skillset>(),
            // Stamina is now the "long" option of streams.
            "Stamina" => new[] { Skillset.Streams },
            // Mixed skillsets are now combos of their parts.
            "JumpsStreams" => new[] { Skillset.Jumps, Skillset.Streams },
            "FlowStreams" => new[] { Skillset.SpacedStreams, Skillset.Streams },
            "TechSliders" => new[] { Skillset.Tech, Skillset.Sliders },
            _ => null,
        };

        /// <summary>The old name of a removed skillset from its number, or null.</summary>
        public static string? LegacyName(int value) => value switch
        {
            1 => "FlowAim",
            9 => "HighAr",
            10 => "Stamina",
            12 => "JumpsStreams",
            13 => "FlowStreams",
            14 => "TechSliders",
            _ => null,
        };

        /// <summary>Whether a removed skillset was a mix of two skillsets (picking it now means a combo of its parts).</summary>
        public static bool WasMixed(string name) => name is "JumpsStreams" or "FlowStreams" or "TechSliders";

        /// <summary>
        /// The skillset a saved value stands for (a current name or number, or the main replacement of a removed one).
        /// Removed skillsets without a replacement (high AR) become <see cref="Skillset.Reading"/>, the closest skill, so a saved correction is kept rather than lost.
        /// </summary>
        public static bool TryRead(string name, out Skillset skillset)
        {
            if (Enum.TryParse(name, out skillset) && Enum.IsDefined(skillset))
                return true;

            if (int.TryParse(name, out int number) && LegacyName(number) is string legacy)
                name = legacy;

            if (ReplacementsOf(name) is { } replacements)
            {
                skillset = replacements.Count > 0 ? replacements[0] : Skillset.Reading;
                return true;
            }

            return false;
        }

        public static bool TryRead(int value, out Skillset skillset)
        {
            skillset = (Skillset)value;

            if (Enum.IsDefined(skillset))
                return true;

            return LegacyName(value) is string legacy && TryRead(legacy, out skillset);
        }
    }

    /// <summary>
    /// Reads skillsets as numbers or names, including the ones that were removed (see <see cref="SkillsetMigration"/>), and writes them as before
    /// (numbers, and names as dictionary keys), so files stay readable both ways.
    /// </summary>
    public class SkillsetJsonConverter : JsonConverter<Skillset>
    {
        public override Skillset Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            switch (reader.TokenType)
            {
                case JsonTokenType.Number when reader.TryGetInt32(out int number) && SkillsetMigration.TryRead(number, out var fromNumber):
                    return fromNumber;

                case JsonTokenType.String when SkillsetMigration.TryRead(reader.GetString() ?? string.Empty, out var fromName):
                    return fromName;

                default:
                    throw new JsonException("Unknown skillset.");
            }
        }

        public override void Write(Utf8JsonWriter writer, Skillset value, JsonSerializerOptions options) => writer.WriteNumberValue((int)value);

        public override Skillset ReadAsPropertyName(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
            => SkillsetMigration.TryRead(reader.GetString() ?? string.Empty, out var skillset) ? skillset : throw new JsonException("Unknown skillset.");

        public override void WriteAsPropertyName(Utf8JsonWriter writer, Skillset value, JsonSerializerOptions options) => writer.WritePropertyName(value.ToString());
    }
}
