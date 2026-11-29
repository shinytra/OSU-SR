// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System.ComponentModel;
using System.Text.Json.Serialization;

namespace osu.Game.OsuSR
{
    /// <summary>
    /// A skill that an OSU SR session can train.
    /// Each one is detected from note patterns (see PatternClassifier and SkillsetSegmentFinder in the osu! ruleset).
    /// </summary>
    /// <remarks>
    /// The numbers are saved in the cache and the corrections files: they must never change.
    /// Numbers of removed skillsets (1 flow aim, 9 high AR, 10 stamina, 12 jumps + streams, 13 flow + streams, 14 tech + sliders) are never reused,
    /// so files written before can still be read (see <see cref="SkillsetMigration"/>).
    /// Several skillsets are trained together with the combo mode of a session (see <see cref="SkillsetCombinations"/>), not with mixed skillsets.
    /// </remarks>
    [JsonConverter(typeof(SkillsetJsonConverter))]
    public enum Skillset
    {
        /// <summary>1/2 to 1/1 moves of 2+ radii: snap aim, and wide jumps slow enough to be single-tapped.</summary>
        [Description("Jumps")]
        Jumps = 0,

        /// <summary>Streams of 9+ notes at stream speed, spaced ones included. Long ones (deathstreams) with the session's "long" option.</summary>
        [Description("Streams")]
        Streams = 2,

        /// <summary>Streams with large spacing. Always streams too (a spaced stream part counts for <see cref="Streams"/>, not the reverse).</summary>
        [Description("Spaced streams")]
        SpacedStreams = 3,

        /// <summary>Continuous notes slower than streams but too fast to single-tap (gaps of about 105 to 150 ms, whatever their snap), flowing aim at that speed included.</summary>
        [Description("Alt")]
        Alt = 4,

        /// <summary>Changing rhythms, complex rhythms and odd snaps.</summary>
        [Description("Finger control")]
        FingerControl = 5,

        /// <summary>Rhythm and structure complexity: spacing that goes against the rhythm, complex slider shapes, slider velocity changes, off-grid slider ends.</summary>
        [Description("Tech")]
        Tech = 6,

        /// <summary>Kicksliders, buzz sliders and extreme slider velocity changes.</summary>
        [Description("Sliders")]
        Sliders = 7,

        /// <summary>Hard to read because of an approach rate that is low for the tempo (AR 9 or lower, 1.9+ beats of approach): many objects on screen at once.</summary>
        [Description("Low AR")]
        LowAr = 8,

        /// <summary>Overlaps and pile-ups: telling circles apart (the reading skill, not tied to aim or approach rate).</summary>
        [Description("Reading (overlaps)")]
        Reading = 11,

        /// <summary>Very short chains (2 to 8 notes) at stream speed, one after the other.</summary>
        [Description("Bursts")]
        Bursts = 15,
    }
}
