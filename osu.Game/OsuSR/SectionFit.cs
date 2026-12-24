// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using osu.Framework.Extensions;

namespace osu.Game.OsuSR
{
    /// <summary>What the player asks of the sections of a session.</summary>
    /// <param name="Skillsets">The ticked skillsets.</param>
    /// <param name="Mode">How they are used when there are several.</param>
    /// <param name="LongStreams">Whether streams are played as long streams (and only so).</param>
    /// <param name="MinimumStars">The easiest a section can be.</param>
    /// <param name="MaximumStars">The hardest a section can be.</param>
    /// <param name="Duration">How long a section can be (null: any length).</param>
    /// <param name="MinimumShares">The share of its notes a skillset must have for a section to be played for it (see <see cref="SkillsetCombinations.PlayedMinimumShare"/>);
    /// null or a skillset that isn't there: its own. Only in the alternate mode (a combo has <see cref="SkillsetCombinations.COMBO_MIN_SHARE"/>).</param>
    public record SectionRequest(IReadOnlyList<Skillset> Skillsets, SkillsetMixMode Mode, bool LongStreams, double MinimumStars = 0, double MaximumStars = double.PositiveInfinity,
                                 SegmentDuration? Duration = null, IReadOnlyDictionary<Skillset, double>? MinimumShares = null)
    {
        /// <summary>Whether each section has to hold every ticked skillset. (With a single one there is nothing to combine: it is played alone, whatever the mode.)</summary>
        public bool IsCombo => Mode == SkillsetMixMode.Combo && Skillsets.Count > 1;
    }

    /// <summary>Why a section is played, or isn't (see <see cref="SectionFit"/>).</summary>
    public enum SectionFitReason
    {
        /// <summary>Played: the ticked skillset dominates it (or one of its family does: spaced streams are streams).</summary>
        Dominant,

        /// <summary>Played: it was found for a ticked property skillset (tech, low AR, reading), whatever dominates its notes.</summary>
        Property,

        /// <summary>Played: it holds every ticked skillset, at a similar level.</summary>
        Combo,

        /// <summary>Not played: no skillset is ticked.</summary>
        NothingTicked,

        /// <summary>Not played: it only exists for combos (no skillset has enough of it).</summary>
        ComboOnly,

        /// <summary>Not played: found for a property skillset that isn't ticked, and no note skillset is a real part of it.</summary>
        NoDominant,

        /// <summary>Not played: the skillset that dominates it (<see cref="SectionFit.Subject"/>) isn't ticked.</summary>
        OtherDominant,

        /// <summary>Not played for alt: too many jumps.</summary>
        TooManyJumps,

        /// <summary>Not played: a ticked skillset is of the family that dominates it, but isn't a label of it.</summary>
        MissingLabel,

        /// <summary>Not played: a ticked skillset doesn't have enough of its notes.</summary>
        ShareTooLow,

        /// <summary>Not a combo: it has another skillset that isn't ticked.</summary>
        OtherLabel,

        /// <summary>Not a combo: a ticked skillset is much easier than the hardest one.</summary>
        TooEasyNextToHardest,

        /// <summary>Not played: its stars aren't known yet.</summary>
        NotRated,
        TooEasy,
        TooHard,

        /// <summary>Not played: a long streams section, and those weren't asked for (or not by a streams session).</summary>
        LongStreams,

        /// <summary>Not played: not a long streams section, and only those were asked for.</summary>
        NotLongStreams,

        /// <summary>Not played: longer than the longest wanted.</summary>
        TooLong,
    }

    /// <summary>
    /// Whether a section fits what the player asks for, which skillset it is then played for, and why (or why not).
    /// </summary>
    /// <remarks>
    /// OSU SR: the one place that decides whether a section is good enough, for the finder as well as for sessions:
    /// <list type="bullet">
    /// <item>when a map is analysed, <see cref="IsRegular"/>, <see cref="IsMixed"/> and <see cref="HardestLabels"/>;</item>
    /// <item>when a section is picked, <see cref="Of"/>, made of <see cref="Alternate"/> or <see cref="Combo"/>, then the stars and the length;</item>
    /// <item>when it is extended to be played, <see cref="PlayedMinimumShare"/>.</item>
    /// </list>
    /// The numbers are those of <see cref="SkillsetCombinations"/>, which also has what the skillsets are to each other (families, labels, the dominant one).
    /// Which of the good enough sections of a map are kept (at most <see cref="SkillsetCombinations.MAX_SECTIONS_PER_MAP"/>) is up to the finder: it depends on the others.
    /// What a session does with several sections that fit (alternating, not repeating itself, the player's corrections) isn't decided here.
    /// </remarks>
    public record SectionFit
    {
        public required SectionFitReason Reason { get; init; }

        /// <summary>Whether the section can be played.</summary>
        public bool Fits => Reason is SectionFitReason.Dominant or SectionFitReason.Property or SectionFitReason.Combo;

        /// <summary>The ticked skillset it is played for. Null when it isn't played, and for a combo, which is played for all of them.</summary>
        public Skillset? PlayedFor { get; init; }

        /// <summary>The section as it is played (see <see cref="SkillsetCombinations.PlayedAs"/>). Null when it isn't.</summary>
        public MapSegment? Played { get; init; }

        /// <summary>The skillset that decided: the one it is played for, or the one that keeps it out.</summary>
        public Skillset? Subject { get; init; }

        /// <summary>The share (0 to 1) of the section's notes that <see cref="Subject"/> has (jumps, for <see cref="SectionFitReason.TooManyJumps"/>).</summary>
        public double? Share { get; init; }

        /// <summary>The share it had to have (or not to go over).</summary>
        public double? Limit { get; init; }

        /// <summary>The skillset that dominates the section, when that matters to the reason.</summary>
        public Skillset? Dominant { get; init; }

        /// <summary>The section that was looked at.</summary>
        public required MapSegment Section { get; init; }

        /// <summary>What was asked for, when it was more than skillsets (see <see cref="Of"/>).</summary>
        public SectionRequest? Request { get; init; }

        /// <summary>Whether a section can be played for what the player asks: its skillsets, then its stars, the long streams option and its length.</summary>
        public static SectionFit Of(MapSegment section, SectionRequest request)
        {
            var fit = (request.IsCombo ? Combo(section, request.Skillsets) : Alternate(section, request.Skillsets, request.MinimumShares)) with { Request = request };

            if (fit.Played is not MapSegment played)
                return fit;

            // OSU SR: the star range is the section's real star rating, not a skillset-scaled one.
            if (SkillsetWeights.SectionStars(played) is not double stars)
                return refuse(SectionFitReason.NotRated);

            if (stars < request.MinimumStars)
                return refuse(SectionFitReason.TooEasy);

            if (stars > request.MaximumStars)
                return refuse(SectionFitReason.TooHard);

            bool wantsLong = request.LongStreams && played.Skillset == Skillset.Streams;

            if (played.Long != wantsLong)
                return refuse(wantsLong ? SectionFitReason.NotLongStreams : SectionFitReason.LongStreams);

            if (request.Duration?.Fits(played) == false)
                return refuse(SectionFitReason.TooLong);

            return fit;

            SectionFit refuse(SectionFitReason reason) => fit with { Reason = reason, PlayedFor = null, Played = null };
        }

        /// <summary>
        /// Which of the ticked skillsets a section is played for, when each section is played for one of them (alternate mode, or a single skillset), whatever it was found for:
        /// <list type="bullet">
        /// <item>a section found for a property skillset (<see cref="SkillsetCombinations.PROPERTY_SKILLSETS"/>) is played for it when it is ticked;</item>
        /// <item>otherwise, for the ticked skillset that is its <see cref="SkillsetCombinations.Dominant"/> label, with at least its <see cref="SkillsetCombinations.MinimumShare"/>
        /// of the notes when the section was found for another skillset. Other, weaker labels are tolerated (a jumps section with some finger control is a jumps section).</item>
        /// <item>Alt: never a section with more than <see cref="SkillsetCombinations.ALT_MAX_JUMP_SHARE"/> of jumps.</item>
        /// <item>Families: a section dominated by spaced streams is a streams section too; a spaced streams section needs the spaced streams label, but may be dominated by streams.</item>
        /// </list>
        /// Mixed sections are for combos only.
        /// </summary>
        /// <remarks>
        /// OSU SR: <paramref name="minimumShares"/> is what the player asks of a skillset (<see cref="SectionRequest.MinimumShares"/>): when it is more than the skillset's own minimum share,
        /// it holds for the section found for the skillset too (the index only has its own).
        /// </remarks>
        public static SectionFit Alternate(MapSegment section, IReadOnlyCollection<Skillset> ticked, IReadOnlyDictionary<Skillset, double>? minimumShares = null)
        {
            if (section.Mixed)
                return refusal(section, SectionFitReason.ComboOnly);

            if (ticked.Count == 0)
                return refusal(section, SectionFitReason.NothingTicked);

            if (SkillsetCombinations.PROPERTY_SKILLSETS.Contains(section.Skillset) && ticked.Contains(section.Skillset))
                return accept(section, SectionFitReason.Property, section.Skillset);

            if (SkillsetCombinations.Dominant(section) is not Skillset dominant)
                return refusal(section, SectionFitReason.NoDominant);

            // Why the ticked skillset closest to being played isn't.
            SectionFit? closest = null;

            foreach (var skillset in ticked.OrderByDescending(s => s == dominant).ThenByDescending(s => s == section.Skillset))
            {
                if (SkillsetCombinations.PROPERTY_SKILLSETS.Contains(skillset) || !SkillsetCombinations.FamilyOf(skillset).Contains(dominant))
                    continue;

                double share = SkillsetCombinations.ShareOf(section, skillset);

                // OSU SR: alt with jumps is a jumps part (or a combo), even when alt is its hardest.
                if (skillset == Skillset.Alt && !SkillsetCombinations.FewEnoughJumpsForAlt(section))
                {
                    closest ??= refusal(section, SectionFitReason.TooManyJumps, skillset, SkillsetCombinations.ShareOf(section, Skillset.Jumps), SkillsetCombinations.ALT_MAX_JUMP_SHARE);
                    continue;
                }

                // A child skillset (spaced streams) needs its own label; the parent (streams) takes whatever of its family dominates.
                if (skillset != dominant && !section.Labels.Contains(skillset) && skillset != SkillsetCombinations.ParentOf(dominant))
                {
                    closest ??= refusal(section, SectionFitReason.MissingLabel, skillset, share) with { Dominant = dominant };
                    continue;
                }

                double minimum = SkillsetCombinations.MinimumShare(skillset);
                // (Sections made or changed by the player have no shares: the skillset is the player's choice.)
                double asked = section.Shares.ContainsKey(skillset) ? minimumShares?.GetValueOrDefault(skillset) ?? 0 : 0;

                // (A section found for the skillset already has its own minimum, with the player's adjustments: only what the player raised is checked.
                // Shares are rounded to 4 decimals in the index.)
                bool tooLow = asked > minimum ? share < asked - 1e-4 : skillset != section.Skillset && share < minimum;

                if (tooLow)
                {
                    closest ??= refusal(section, SectionFitReason.ShareTooLow, skillset, share, Math.Max(minimum, asked));
                    continue;
                }

                return accept(section, SectionFitReason.Dominant, skillset) with { Dominant = dominant };
            }

            return closest ?? refusal(section, SectionFitReason.OtherDominant, dominant, SkillsetCombinations.ShareOf(section, dominant));
        }

        /// <summary>
        /// Whether a section is a combo of the ticked skillsets: all of them, nothing else, at a similar level.
        /// <list type="bullet">
        /// <item>Its labels are all ticked (or of the same family as a ticked one).</item>
        /// <item>Every ticked skillset makes up at least <see cref="SkillsetCombinations.COMBO_MIN_SHARE"/> of its notes.</item>
        /// <item>The weighted stars of every ticked skillset (from its own notes, see <see cref="MapSegment.LabelStars"/>) are at least
        /// <see cref="SkillsetCombinations.LABEL_STAR_RATIO"/> of the hardest skillset of the section: otherwise it is just a section of the hardest one.</item>
        /// </list>
        /// Sections made or changed by the player have no shares or stars per skillset: their labels decide.
        /// </summary>
        public static SectionFit Combo(MapSegment section, IReadOnlyCollection<Skillset> ticked)
        {
            if (ticked.Count == 0)
                return refusal(section, SectionFitReason.NothingTicked);

            var allowed = SkillsetCombinations.Allowed(ticked);

            foreach (var label in section.Labels)
            {
                if (!allowed.Contains(label))
                    return refusal(section, SectionFitReason.OtherLabel, label, SkillsetCombinations.ShareOf(section, label));
            }

            foreach (var skillset in ticked)
            {
                double share = section.Shares.TryGetValue(skillset, out double s) ? s : section.Labels.Contains(skillset) ? 1 : 0;

                if (share < SkillsetCombinations.COMBO_MIN_SHARE)
                    return refusal(section, SectionFitReason.ShareTooLow, skillset, share, SkillsetCombinations.COMBO_MIN_SHARE);
            }

            if (section.LabelStars != null && !SkillsetCombinations.IsCoherent(section.LabelStars, ticked))
            {
                var easiest = ticked.OrderBy(s => section.LabelStars.GetValueOrDefault(s)).First();
                return refusal(section, SectionFitReason.TooEasyNextToHardest, easiest, SkillsetCombinations.ShareOf(section, easiest));
            }

            return new SectionFit { Reason = SectionFitReason.Combo, Section = section, Played = section, Request = new SectionRequest(ticked.ToArray(), SkillsetMixMode.Combo, false) };
        }

        private static SectionFit accept(MapSegment section, SectionFitReason reason, Skillset skillset) => new SectionFit
        {
            Reason = reason,
            Section = section,
            PlayedFor = skillset,
            Played = SkillsetCombinations.PlayedAs(section, skillset),
            Subject = skillset,
            Share = SkillsetCombinations.ShareOf(section, skillset),
        };

        private static SectionFit refusal(MapSegment section, SectionFitReason reason, Skillset? subject = null, double? share = null, double? limit = null) => new SectionFit
        {
            Reason = reason,
            Section = section,
            Subject = subject,
            Share = share,
            Limit = limit,
        };

        #region Rules of the finder

        /// <summary>Whether a stretch of a map has enough of a skillset to be a section of it, on its own.</summary>
        /// <param name="skillset">The skillset.</param>
        /// <param name="share">How much of the stretch is the skillset, in notes and in difficulty (the lower of the two).</param>
        /// <param name="jumpShare">The share of its notes that are jumps: alt has few (<see cref="SkillsetCombinations.ALT_MAX_JUMP_SHARE"/>), alt among jumps is a jumps section, or a combo.</param>
        /// <param name="minimumShare">What the skillset needs (<see cref="SkillsetCombinations.MinimumShare"/>, but in tests).</param>
        /// <param name="maximumJumpShare">The most jumps alt can have (<see cref="SkillsetCombinations.ALT_MAX_JUMP_SHARE"/>, but in tests).</param>
        public static bool IsRegular(Skillset skillset, double share, double jumpShare, double minimumShare, double maximumJumpShare = SkillsetCombinations.ALT_MAX_JUMP_SHARE)
            => share >= minimumShare && (skillset != Skillset.Alt || jumpShare <= maximumJumpShare);

        /// <summary>Whether a stretch of a map is a section for combos only: a combo's share of the skillset and of another one, but not a section of the skillset alone.</summary>
        /// <param name="share">The share of its notes that are the skillset's.</param>
        /// <param name="isRegular">Whether it is a section of the skillset alone (<see cref="IsRegular"/>).</param>
        /// <param name="partnerShares">The shares of the skillsets of other families.</param>
        public static bool IsMixed(double share, bool isRegular, IEnumerable<double> partnerShares)
            => share >= SkillsetCombinations.COMBO_MIN_SHARE && !isRegular && partnerShares.Any(p => p >= SkillsetCombinations.COMBO_MIN_SHARE);

        /// <summary>The skillsets of a section that are hard enough next to the hardest of them to be its labels (see <see cref="SkillsetCombinations.LABEL_STAR_RATIO"/>).</summary>
        public static IReadOnlyList<Skillset> HardestLabels(IReadOnlyList<Skillset> candidates, IReadOnlyDictionary<Skillset, double> weightedStars)
        {
            if (candidates.Count == 0)
                return candidates;

            double hardest = candidates.Max(c => weightedStars[c]);
            return candidates.Where(l => weightedStars[l] >= hardest * SkillsetCombinations.LABEL_STAR_RATIO).ToList();
        }

        /// <summary>
        /// The share of its skillset that a section keeps once its pre-drop and post-drop are added (at least; it never has to have more than it has without them).
        /// </summary>
        /// <remarks>
        /// OSU SR: a mixed section only needs a combo's share of its skillset (it is below a regular section's by definition).
        /// The others lose at most a part of their margin over the skillset's minimum: 12 s of build-up took a part of bursts at 0.7 down to the 0.45 a bursts part needed.
        /// And what is played stays mostly the skillset (<see cref="SkillsetCombinations.PLAYED_MIN_SHARE"/>), or doesn't get less pure for the sprinkled ones (finger control, sliders).
        /// The property skillsets (tech, low AR, reading) may lose more than that, down to half of their margin: their notes are the other skillsets' notes.
        /// </remarks>
        /// <param name="section">The section.</param>
        /// <param name="current">The share it has.</param>
        /// <param name="floor">The least its skillset needs, or what it has if that is less (a section played for another skillset than the one it was found for).</param>
        /// <param name="maximumMarginLoss">How much of what it has over the floor it can lose (0 to 1).</param>
        /// <param name="maximumLoss">How much it can lose in all.</param>
        /// <param name="playedMinimum">The share of what is played that is the skillset (<see cref="SkillsetCombinations.PLAYED_MIN_SHARE"/>).</param>
        public static double PlayedMinimumShare(MapSegment section, double current, double floor, double maximumMarginLoss, double maximumLoss, double playedMinimum)
        {
            if (section.Mixed)
                return SkillsetCombinations.COMBO_MIN_SHARE;

            double leastForAny = SkillsetCombinations.PROPERTY_SKILLSETS.Contains(section.Skillset) ? floor : Math.Max(current - maximumLoss, Math.Min(playedMinimum, current));
            return Math.Max(current - (current - floor) * maximumMarginLoss, leastForAny);
        }

        #endregion

        #region In words

        private static readonly CultureInfo culture = CultureInfo.GetCultureInfo("fr-FR");

        /// <summary>
        /// Why the section is played, or isn't, for the player to read ("pourquoi cette section").
        /// </summary>
        /// <remarks>OSU SR: shown in the map index. For a session's HUD, it is <c>SectionFit.Of(segment, request).Describe()</c> with the session's own request.</remarks>
        public string Describe()
        {
            string subject = Subject?.GetDescription() ?? string.Empty;
            string share = percent(Share);

            switch (Reason)
            {
                case SectionFitReason.Dominant:
                    return Dominant is Skillset dominant && dominant != PlayedFor
                        ? $"jouée en {subject} : {share} des notes (dominée par {dominant.GetDescription()}, de la même famille)"
                        : $"jouée en {subject} : son skillset dominant, {share} des notes";

                case SectionFitReason.Property:
                    return $"jouée en {subject} : trouvée pour ça, {share} des notes";

                case SectionFitReason.Combo:
                    return $"jouée en combo : {string.Join(" + ", Request!.Skillsets.Select(s => $"{s.GetDescription()} {percent(SkillsetCombinations.ShareOf(Section, s))}"))}, à un niveau proche";

                case SectionFitReason.NothingTicked:
                    return "aucun skillset n'est coché";

                case SectionFitReason.ComboOnly:
                    return "seulement pour le mode combo : aucun skillset n'y est assez présent seul";

                case SectionFitReason.NoDominant:
                    return $"pas jouée : trouvée pour {Section.Skillset.GetDescription()}, qui n'est pas coché, et rien d'autre n'y domine";

                case SectionFitReason.OtherDominant:
                    return $"pas jouée : dominée par {subject} ({share} des notes), qui n'est pas coché";

                case SectionFitReason.TooManyJumps:
                    return $"pas jouée en {subject} : trop de jumps, {share} des notes (maximum {percent(Limit)})";

                case SectionFitReason.MissingLabel:
                    return $"pas jouée en {subject} : trop peu ({share} des notes) ou trop facile à côté de {Dominant?.GetDescription()}";

                case SectionFitReason.ShareTooLow:
                    return $"pas jouée : pas assez de {subject}, {share} des notes (minimum {percent(Limit)})";

                case SectionFitReason.OtherLabel:
                    return $"pas jouée en combo : contient aussi {subject} ({share} des notes), qui n'est pas coché";

                case SectionFitReason.TooEasyNextToHardest:
                    return $"pas jouée en combo : {subject} y est trop facile à côté du plus dur";

                case SectionFitReason.NotRated:
                    return "pas jouée : étoiles pas encore calculées";

                case SectionFitReason.TooEasy:
                    return $"pas jouée : trop facile pour la plage choisie ({stars(SkillsetWeights.SectionStars(Section))}, minimum {stars(Request?.MinimumStars)})";

                case SectionFitReason.TooHard:
                    return $"pas jouée : trop dure pour la plage choisie ({stars(SkillsetWeights.SectionStars(Section))}, maximum {stars(Request?.MaximumStars)})";

                case SectionFitReason.LongStreams:
                    return "pas jouée : passage de longs streams, seulement avec l'option longs streams";

                case SectionFitReason.NotLongStreams:
                    return "pas jouée : pas un passage de longs streams (l'option est cochée)";

                case SectionFitReason.TooLong:
                    return string.Create(culture, $"pas jouée : trop longue ({SegmentDuration.LengthOf(Section) / 1000:0.0} s, maximum {Request?.Duration?.Maximum:0.#} s)");

                default:
                    throw new ArgumentOutOfRangeException(nameof(Reason), Reason, null);
            }
        }

        private static string percent(double? share) => string.Create(culture, $"{(share ?? 0) * 100:0} %");

        private static string stars(double? stars) => string.Create(culture, $"{stars:0.00}★");

        #endregion
    }
}
