// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.Collections.Generic;
using System.Globalization;
using osu.Game.OsuSR;

namespace osu.Game.Rulesets.Osu.OsuSR
{
    /// <summary>
    /// Other values for the finder's thresholds, to try them on real maps without building again (the measuring bench reads them from <c>OSUSR_TUNE</c>, see <see cref="Parse"/>).
    /// What isn't changed is what the game uses.
    /// </summary>
    /// <remarks>
    /// Only what chooses the sections: nothing that is kept in an <see cref="AnalysisCache"/> depends on it, so the same cache does for every tuning.
    /// (The thresholds of <see cref="PatternClassifier"/> are part of the analysis: they aren't here.)
    /// </remarks>
    public class FinderTuning
    {
        /// <summary>The settings <see cref="Parse"/> knows, for its errors.</summary>
        private const string usage = "expected a comma separated list of: cap=<sections per map>, alt.jump=<share>, and for any skillset (alt, spacedstreams...) "
                                     + "<skillset>.floor=<share>, <skillset>.share=min|count, <skillset>.minofbest=<share>, <skillset>.reserve=<share>, <skillset>.minlength=<seconds>";

        /// <summary>What was changed, by its name in <see cref="Parse"/>, in alphabetical order.</summary>
        private readonly SortedDictionary<string, double> values = new SortedDictionary<string, double>(StringComparer.Ordinal);

        public bool IsDefault => values.Count == 0;

        /// <summary>See <see cref="SkillsetCombinations.MAX_SECTIONS_PER_MAP"/>. Null when it isn't changed.</summary>
        public int? MaximumSections => (int?)valueOf("cap");

        /// <summary>See <see cref="SkillsetCombinations.ALT_MAX_JUMP_SHARE"/>. Only for the finder: a session still has the constant.</summary>
        public double AltMaximumJumpShare => valueOf("alt.jump") ?? SkillsetCombinations.ALT_MAX_JUMP_SHARE;

        /// <summary>See <see cref="SkillsetCombinations.MinimumShare"/>. Only for the finder: a session still has the constant.</summary>
        public double MinimumShare(Skillset skillset) => valueOf(skillset, "floor") ?? SkillsetCombinations.MinimumShare(skillset);

        /// <summary>Whether a section's share of a skillset is its share of the notes alone, rather than the lower of that and its share of the difficulty (see <see cref="SkillsetSums.Share(int, int)"/>).</summary>
        public bool NotesOnly(Skillset skillset) => valueOf(skillset, "share") == 1;

        /// <summary>See <see cref="SkillsetSegmentFinder.MINIMUM_OF_BEST"/>.</summary>
        public double MinimumOfBest(Skillset skillset) => valueOf(skillset, "minofbest") ?? SkillsetSegmentFinder.MINIMUM_OF_BEST;

        /// <summary>See <see cref="SkillsetSegmentFinder.RESERVED_MINIMUM_DIFFICULTY"/>.</summary>
        public double ReservedMinimumDifficulty(Skillset skillset) => valueOf(skillset, "reserve") ?? SkillsetSegmentFinder.RESERVED_MINIMUM_DIFFICULTY;

        /// <summary>The shortest a regular section of a skillset can be (ms), see <see cref="SkillsetSegmentFinder.SegmentLength"/>. Null when it isn't changed.</summary>
        public double? MinimumLength(Skillset skillset) => valueOf(skillset, "minlength") * 1000;

        private double? valueOf(Skillset skillset, string setting) => IsDefault ? null : valueOf($"{skillset.ToString().ToLowerInvariant()}.{setting}");

        private double? valueOf(string key) => values.TryGetValue(key, out double value) ? value : null;

        /// <summary>Reads a tuning such as <c>alt.floor=0.45,alt.jump=0.3,alt.share=count,cap=6</c>. Nothing (or null) is the default one.</summary>
        /// <exception cref="FormatException">A setting or a value isn't known: a sweep must not measure the defaults without saying so.</exception>
        public static FinderTuning Parse(string? text)
        {
            var tuning = new FinderTuning();

            foreach (string item in (text ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                string[] parts = item.ToLowerInvariant().Split('=', StringSplitOptions.TrimEntries);

                if (parts.Length != 2 || !(tryRead(parts[0], parts[1]) is double value))
                    throw new FormatException($"\"{item}\" isn't a tuning: {usage}.");

                if (!tuning.values.TryAdd(parts[0], value))
                    throw new FormatException($"\"{parts[0]}\" is there twice.");
            }

            return tuning;
        }

        /// <summary>The value of a setting, or null if there is no such setting or it can't have that value.</summary>
        private static double? tryRead(string key, string text)
        {
            string[] path = key.Split('.');
            string setting = path[^1];

            if (setting == "share")
                return isSkillset(path) ? text switch { "min" => 0, "count" => 1, _ => null } : null;

            if (!double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out double value))
                return null;

            bool valid = setting switch
            {
                "cap" => path.Length == 1 && value >= 1 && value <= 1000 && value == Math.Floor(value),
                "jump" => key == "alt.jump" && value >= 0 && value <= 1,
                "floor" or "minofbest" or "reserve" => isSkillset(path) && value >= 0 && value <= 1,
                "minlength" => isSkillset(path) && value >= 1 && value <= 30,
                _ => false,
            };

            return valid ? value : null;
        }

        private static bool isSkillset(string[] path)
            => path.Length == 2 && Array.Exists(Enum.GetNames<Skillset>(), n => n.Equals(path[0], StringComparison.OrdinalIgnoreCase));

        /// <summary>What was changed, as <see cref="Parse"/> reads it.</summary>
        public override string ToString()
        {
            var items = new List<string>();

            foreach (var (key, value) in values)
                items.Add($"{key}={(key.EndsWith(".share", StringComparison.Ordinal) ? value == 1 ? "count" : "min" : value.ToString(CultureInfo.InvariantCulture))}");

            return string.Join(',', items);
        }
    }
}
