// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;

namespace osu.Game.OsuSR
{
    /// <summary>How the segments of a session use the skillsets picked, when several are picked.</summary>
    public enum SkillsetMixMode
    {
        /// <summary>Each segment is a section of one of the picked skillsets, and segments alternate between them.</summary>
        [Description("Alterner (un skillset par passage)")]
        Alternate,

        /// <summary>Each segment holds all of the picked skillsets at once, at a similar difficulty (see <see cref="SkillsetCombinations.IsComboMatch"/>).</summary>
        [Description("Combo (tous dans chaque passage)")]
        Combo,
    }

    /// <summary>
    /// How skillsets combine. A part can have several skillsets at once (see <see cref="MapSegment.Labels"/>).
    /// In the alternate mode, a part is played for the picked skillset that dominates it (see <see cref="PlayableAs"/>): weaker skillsets in it are tolerated.
    /// With the combo mode, a part must hold every picked skillset, at a similar (weighted) difficulty, and nothing else.
    /// These are the numbers and what skillsets are to each other; <see cref="SectionFit"/> decides with them.
    /// </summary>
    public static class SkillsetCombinations
    {
        /// <summary>Every skillset, in the order of the session menu.</summary>
        public static readonly IReadOnlyList<Skillset> MENU_ORDER = new[]
        {
            Skillset.Jumps, Skillset.Streams, Skillset.SpacedStreams, Skillset.Bursts, Skillset.Alt,
            Skillset.FingerControl, Skillset.Tech, Skillset.Sliders, Skillset.Reading, Skillset.LowAr,
        };

        /// <summary>
        /// The skillsets that can be labels of a part: note patterns that can sit next to each other in one part.
        /// The others (approach rate, reading) describe how a part is played, not what its notes are, so they never keep a part out.
        /// </summary>
        public static readonly IReadOnlyList<Skillset> LABEL_SKILLSETS = new[]
        {
            Skillset.Jumps, Skillset.Streams, Skillset.SpacedStreams, Skillset.Bursts, Skillset.Alt, Skillset.FingerControl, Skillset.Tech, Skillset.Sliders,
        };

        /// <summary>
        /// Skillsets that are a property of a whole part rather than a kind of note: how it is built (tech: spacing against the rhythm, slider shapes and speeds)
        /// and how hard it is to read (low AR, overlaps). Their notes are the very jumps, alt or bursts of the part (a note going against the rhythm is a jump too),
        /// and rating them alone means little (what makes them hard is the notes around them), so:
        /// <list type="bullet">
        /// <item>they never compete with the note skillsets for a part (see <see cref="Dominant"/>): a part found for one of them is played for it whatever the stars of its notes;</item>
        /// <item>a part found for one of them is rated as a whole (the finder's StarRating is the whole part's).</item>
        /// </list>
        /// </summary>
        public static readonly IReadOnlyList<Skillset> PROPERTY_SKILLSETS = new[] { Skillset.Tech, Skillset.LowAr, Skillset.Reading };

        /// <summary>
        /// A skillset counts as one of a part's labels if its weighted stars are at least this share of the hardest label's
        /// (6★ next to 8★ is 0.75: it doesn't count). The combo mode uses the same ratio: alt at 5★ in a part of streams at 8★ is a streams part, not a combo.
        /// 0.85 is about the gap between two neighbouring star ratings that players feel as "the same level" (6.0 and 7.0 are not, 6.0 and 6.7 are).
        /// </summary>
        public const double LABEL_STAR_RATIO = 0.85;

        /// <summary>
        /// Share of a part's notes that each skillset of a combo must have. Below a third, a skillset is a few notes sprinkled in the part, not something it trains.
        /// </summary>
        public const double COMBO_MIN_SHARE = 0.30;

        /// <summary>
        /// Share of the notes actually played (the part with its pre-drop and post-drop) that the skillset it is played for keeps: a majority, with a margin.
        /// The minimum purity of every note skillset is at least this, but finger control and sliders, which are a few notes among others by nature
        /// (a part of theirs doesn't get less pure when it is extended); the property skillsets (tech, low AR, reading) have their own.
        /// </summary>
        public const double PLAYED_MIN_SHARE = 0.55;

        /// <summary>
        /// Share of a part's notes a skillset needs to count as one of the part's labels (see <see cref="MapSegment.Labels"/>), if it is also hard enough (<see cref="LABEL_STAR_RATIO"/>).
        /// </summary>
        public const double SIGNIFICANT_SHARE = 0.25;

        /// <summary>
        /// The share of a part (in notes, and in difficulty when it is found) that a skillset needs for the part to be one of that skillset:
        /// what the finder asks of the parts it looks for, and what a session asks of a part found for another skillset (see <see cref="PlayableAs"/>).
        /// A part found for a skillset already has it: a session doesn't check it again. Lower for skillsets whose patterns are naturally mixed with others.
        /// </summary>
        /// <remarks>
        /// OSU SR: raised for the common note skillsets (jumps 0.6, streams 0.65, bursts 0.45 before), whose parts players found to hold too little of them.
        /// Among lucas's maps, the maps with a part of them at 6 to 6.5★ only go from 439 to about 410 (jumps), 263 to about 230 (streams), 164 to 136 (bursts).
        /// Every note skillset but the sprinkled ones (finger control, sliders) needs a majority of the part (<see cref="PLAYED_MIN_SHARE"/>):
        /// alt goes from 0.5 to 0.55, spaced streams already were. The other scarce ones (sliders, low AR) and the ones that are a few notes among others by nature
        /// (finger control, tech, reading) stay: raising them empties them.
        /// For sessions, it was 40 % for the note skillsets: a jumps part with 40 % of bursts was played as a bursts part, with fewer bursts than any part found for bursts.
        /// </remarks>
        public static double MinimumShare(Skillset skillset) => skillset switch
        {
            Skillset.Jumps => 0.65,
            Skillset.Streams => 0.7,
            Skillset.SpacedStreams => 0.55,
            // Bursts come with the notes between them (1/2, 1/1): a burst every beat with two notes between is 0.6 to 0.7 of bursts.
            Skillset.Bursts => 0.6,
            // OSU SR: was 0.5. A majority of what is played.
            Skillset.Alt => 0.55,
            Skillset.FingerControl => 0.35,
            // Tech and sliders are a few special notes among regular ones.
            // OSU SR: tech and reading at 40 % of the notes: at a quarter, parts that were mostly jumps came out as tech (on 400 maps, the 10 weakest were all 42-95 % jumps).
            Skillset.Tech => 0.4,
            Skillset.Sliders => 0.25,
            // Low AR is all the notes of a low AR map but its streams and sparse bits: half of a part is enough, the hardest to read wins.
            Skillset.LowAr => 0.5,
            Skillset.Reading => 0.4,
            _ => 1,
        };

        /// <summary>
        /// The skillsets whose minimum share the player can raise in the session setup (<see cref="PlayedMinimumShare"/>): the note skillsets.
        /// Tech, low AR and reading are properties of a whole part whose notes are other skillsets' notes: a share of them means little.
        /// </summary>
        public static readonly IReadOnlyList<Skillset> SHARE_SETTING_SKILLSETS = LABEL_SKILLSETS.Except(PROPERTY_SKILLSETS).ToArray();

        /// <summary>Highest minimum share the player can ask for.</summary>
        public const double MAXIMUM_SHARE_SETTING = 0.9;

        /// <summary>
        /// The share of the notes a skillset must have for a part to be played for it, with the player's setting:
        /// the highest of its own minimum share (<see cref="MinimumShare"/>), the global setting and its own setting (0 for none), up to <see cref="MAXIMUM_SHARE_SETTING"/>.
        /// The setting can only raise it: parts under the minimum share aren't in the index, and asking for less would need to analyse the whole library again.
        /// It doesn't change the index, so changing it needs no analysis. The property skillsets keep their own.
        /// </summary>
        public static double PlayedMinimumShare(Skillset skillset, double global, IReadOnlyDictionary<Skillset, double>? overrides)
        {
            double share = MinimumShare(skillset);

            if (!SHARE_SETTING_SKILLSETS.Contains(skillset))
                return share;

            return Math.Min(MAXIMUM_SHARE_SETTING, Math.Max(share, Math.Max(global, overrides?.GetValueOrDefault(skillset) ?? 0)));
        }

        /// <summary>The skillsets whose share the player raised over their own (see <see cref="PlayedMinimumShare"/>), with it: what a pre-drop and a post-drop must keep too.</summary>
        public static IReadOnlyDictionary<Skillset, double> RaisedShares(IReadOnlyDictionary<Skillset, double>? minimumShares)
            => minimumShares?.Where(p => p.Value > MinimumShare(p.Key)).ToDictionary(p => p.Key, p => p.Value) ?? new Dictionary<Skillset, double>();

        /// <summary>
        /// Highest share of a part's notes that may be jumps for the part to be played for alt (whatever it was found for): alt is tapping, not aim.
        /// </summary>
        /// <remarks>
        /// OSU SR: one note in five, about one jump per bar of 1/2 around the alt runs. Below the share a label needs (0.25), so an alt part never has a jumps label;
        /// alt parts with jumps at a third of their notes and more were what players felt as "jumps in alt".
        /// </remarks>
        public const double ALT_MAX_JUMP_SHARE = 0.20;

        /// <summary>Whether a part has few enough jumps to be played for alt (see <see cref="ALT_MAX_JUMP_SHARE"/>). Parts made by the player: no jumps label.</summary>
        public static bool FewEnoughJumpsForAlt(MapSegment segment) => ShareOf(segment, Skillset.Jumps) <= ALT_MAX_JUMP_SHARE;

        /// <summary>
        /// The skillset a skillset is a kind of, or itself: a spaced stream is a stream.
        /// </summary>
        public static Skillset ParentOf(Skillset skillset) => skillset == Skillset.SpacedStreams ? Skillset.Streams : skillset;

        /// <summary>
        /// The skillsets a skillset belongs to, itself included: a spaced stream is a stream, so a spaced streams part is also a streams part.
        /// </summary>
        public static IEnumerable<Skillset> FamilyOf(Skillset skillset)
        {
            var parent = ParentOf(skillset);
            return MENU_ORDER.Where(s => ParentOf(s) == parent);
        }

        /// <summary>
        /// The skillsets that parts may have: the picked ones, and the ones of the same family (a streams session plays spaced streams parts,
        /// and a spaced streams part is always labelled streams too).
        /// </summary>
        public static HashSet<Skillset> Allowed(IEnumerable<Skillset> picked) => picked.SelectMany(FamilyOf).ToHashSet();

        /// <summary>Share (0 to 1) of a part's notes that are of a skillset. Parts made or changed by the player have no shares: their labels decide.</summary>
        public static double ShareOf(MapSegment segment, Skillset skillset)
        {
            if (segment.Shares.TryGetValue(skillset, out double share))
                return share;

            if (skillset == segment.Skillset)
                return segment.Purity;

            return segment.Labels.Contains(skillset) ? 1 : 0;
        }

        /// <summary>
        /// The label that dominates a part: its hardest label by weighted stars (see <see cref="MapSegment.LabelStars"/>), the skillset it was found for on a tie.
        /// <see cref="PROPERTY_SKILLSETS"/> never dominate. Parts without stars per skillset (made by the player) are dominated by their own skillset, when it is a label.
        /// A part without any label (no pattern is a real share of it) is its own skillset's, or nobody's for a reading skillset.
        /// </summary>
        public static Skillset? Dominant(MapSegment segment)
        {
            var labels = segment.Labels.Where(l => !PROPERTY_SKILLSETS.Contains(l)).ToList();

            if (labels.Count == 0)
                return PROPERTY_SKILLSETS.Contains(segment.Skillset) ? null : segment.Skillset;

            if (segment.LabelStars == null)
                return labels.Contains(segment.Skillset) ? segment.Skillset : labels[0];

            return labels.OrderByDescending(l => segment.LabelStars.GetValueOrDefault(l)).ThenByDescending(l => l == segment.Skillset).First();
        }

        /// <summary>Which of the picked skillsets a part is played for, in the alternate mode, or null if none (see <see cref="SectionFit.Alternate"/>, which also says why).</summary>
        public static Skillset? PlayableAs(MapSegment segment, IReadOnlyCollection<Skillset> picked) => SectionFit.Alternate(segment, picked).PlayedFor;

        /// <summary>
        /// A part as it is played for <paramref name="skillset"/> (see <see cref="PlayableAs"/>), which may not be the skillset it was found for:
        /// its <see cref="MapSegment.Skillset"/> and <see cref="MapSegment.Purity"/> are that skillset's, and <see cref="MapSegment.FoundFor"/> keeps the one it was found for.
        /// </summary>
        public static MapSegment PlayedAs(MapSegment segment, Skillset skillset)
        {
            if (segment.Skillset == skillset)
                return segment;

            var scores = segment.Scores;

            if (!scores.ContainsKey(skillset))
                scores = new Dictionary<Skillset, double>(scores) { [skillset] = scores.Values.DefaultIfEmpty(0).Max() };

            return segment with { Skillset = skillset, Purity = ShareOf(segment, skillset), Scores = scores, FoundFor = segment.FoundSkillset };
        }

        /// <summary>
        /// How many different parts of a map the finder keeps, all skillsets together: the same first and last objects are one part (see <see cref="MapSegment.IsSameSection"/>),
        /// however many skillsets it is kept for. Long and mixed ones count too. What the player adds or changes (<see cref="SegmentOverrides"/>) doesn't.
        /// </summary>
        /// <remarks>OSU SR: there was no limit but the ones per skillset: a long map with a bit of everything was cut into 20 parts and more, mostly over each other.</remarks>
        public const int MAX_SECTIONS_PER_MAP = 5;

        /// <summary>
        /// The skillsets from the one that the fewest maps have parts of to the most common one: who goes first when a map has more parts than <see cref="MAX_SECTIONS_PER_MAP"/>.
        /// </summary>
        public static readonly IReadOnlyList<Skillset> RAREST_FIRST = new[]
        {
            Skillset.Alt, Skillset.SpacedStreams, Skillset.Streams, Skillset.Sliders, Skillset.FingerControl,
            Skillset.Tech, Skillset.LowAr, Skillset.Reading, Skillset.Bursts, Skillset.Jumps,
        };

        /// <summary>
        /// The skillsets that hardly any map has parts of (a few maps in a hundred, where most have jumps): all the good parts of them that a map has are kept
        /// before second parts of the others.
        /// </summary>
        public static readonly IReadOnlyList<Skillset> RAREST_SKILLSETS = new[] { Skillset.Alt, Skillset.SpacedStreams };

        /// <summary>
        /// Skillsets that few maps have parts of: the finder keeps more parts of them per map (see <see cref="SegmentsPerMap"/>), so a session has more than a handful to pick from.
        /// </summary>
        public static readonly IReadOnlyList<Skillset> SCARCE_SKILLSETS = new[]
        {
            // OSU SR: finger control is scarce since it only labels varied rhythms, not every rhythm change of jump and burst maps (cache version 9).
            Skillset.SpacedStreams, Skillset.Alt, Skillset.FingerControl, Skillset.Tech, Skillset.Sliders, Skillset.LowAr, Skillset.Reading,
        };

        /// <summary>How many more parts per map the <see cref="SCARCE_SKILLSETS"/> get. Each part of a map is analysed and rated, so this stays small.</summary>
        public const int SCARCE_EXTRA_SEGMENTS = 2;

        /// <summary>
        /// How many regular parts of a skillset the finder keeps per map at most, when <paramref name="common"/> is what the common skillsets get.
        /// All the skillsets of a map share <see cref="MAX_SECTIONS_PER_MAP"/> parts, so a skillset only gets that many when the others leave them.
        /// </summary>
        public static int SegmentsPerMap(Skillset skillset, int common) => SCARCE_SKILLSETS.Contains(skillset) && common < int.MaxValue - SCARCE_EXTRA_SEGMENTS ? common + SCARCE_EXTRA_SEGMENTS : common;

        /// <summary>Whether a part is a combo of the picked skillsets (see <see cref="SectionFit.Combo"/>, which also says why).</summary>
        public static bool IsComboMatch(MapSegment segment, IReadOnlyCollection<Skillset> picked) => SectionFit.Combo(segment, picked).Fits;

        /// <summary>
        /// Whether the picked skillsets are at a similar level in a part: each one's weighted stars are at least <see cref="LABEL_STAR_RATIO"/>
        /// of the hardest among the part's note skillsets (<see cref="LABEL_SKILLSETS"/>) and the picked ones.
        /// </summary>
        /// <param name="weightedStars">Weighted stars of each skillset of the part, from its own notes (see <see cref="SkillsetWeights.Adjust(Skillset, double)"/>).</param>
        /// <param name="picked">The skillsets of the combo.</param>
        public static bool IsCoherent(IReadOnlyDictionary<Skillset, double> weightedStars, IReadOnlyCollection<Skillset> picked)
        {
            if (!picked.All(weightedStars.ContainsKey))
                return false;

            double hardest = weightedStars.Where(p => LABEL_SKILLSETS.Contains(p.Key) || picked.Contains(p.Key)).Max(p => p.Value);
            return picked.All(s => weightedStars[s] >= hardest * LABEL_STAR_RATIO);
        }
    }
}
