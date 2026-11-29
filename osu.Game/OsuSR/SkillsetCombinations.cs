// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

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
    /// How skillsets combine. A part can have several skillsets at once (see <see cref="MapSegment.Labels"/>);
    /// a session plays a part only if all of the part's skillsets are among the ones the player picked.
    /// With the combo mode, a part must also hold every picked skillset, at a similar (weighted) difficulty.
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
        /// The skillsets a skillset belongs to, itself included: a spaced stream is a stream, so a spaced streams part is also a streams part.
        /// </summary>
        public static IEnumerable<Skillset> FamilyOf(Skillset skillset) => skillset switch
        {
            Skillset.Streams or Skillset.SpacedStreams => new[] { Skillset.Streams, Skillset.SpacedStreams },
            _ => new[] { skillset },
        };

        /// <summary>
        /// The skillsets that parts may have: the picked ones, and the ones of the same family (a streams session plays spaced streams parts,
        /// and a spaced streams part is always labelled streams too).
        /// </summary>
        public static HashSet<Skillset> Allowed(IEnumerable<Skillset> picked) => picked.SelectMany(FamilyOf).ToHashSet();

        /// <summary>Whether a part can be played when the player picked <paramref name="allowed"/> (see <see cref="Allowed"/>), in the alternate mode.</summary>
        public static bool IsEligible(MapSegment segment, IReadOnlySet<Skillset> allowed)
            => !LABEL_SKILLSETS.Contains(segment.Skillset) || segment.Labels.All(allowed.Contains);

        /// <summary>
        /// Whether a part is a combo of the picked skillsets: all of them, nothing else, at a similar level.
        /// <list type="bullet">
        /// <item>Its labels are all picked (or of the same family as a picked one).</item>
        /// <item>Every picked skillset makes up at least <see cref="COMBO_MIN_SHARE"/> of its notes.</item>
        /// <item>The weighted stars of every picked skillset (from its own notes, see <see cref="MapSegment.LabelStars"/>) are at least
        /// <see cref="LABEL_STAR_RATIO"/> of the hardest skillset of the part: otherwise the part is just a part of the hardest one.</item>
        /// </list>
        /// Parts made or changed by the player have no shares or stars per skillset: their labels decide.
        /// </summary>
        public static bool IsComboMatch(MapSegment segment, IReadOnlyCollection<Skillset> picked)
        {
            if (picked.Count == 0)
                return false;

            var allowed = Allowed(picked);

            if (!segment.Labels.All(allowed.Contains))
                return false;

            foreach (var skillset in picked)
            {
                double share = segment.Shares.TryGetValue(skillset, out double s) ? s : segment.Labels.Contains(skillset) ? 1 : 0;

                if (share < COMBO_MIN_SHARE)
                    return false;
            }

            return segment.LabelStars == null || IsCoherent(segment.LabelStars, picked);
        }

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
