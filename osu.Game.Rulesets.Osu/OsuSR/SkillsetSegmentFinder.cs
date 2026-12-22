// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using osu.Game.Beatmaps;
using osu.Game.OsuSR;
using osu.Game.Rulesets.Mods;

namespace osu.Game.Rulesets.Osu.OsuSR
{
    /// <summary>
    /// Finds the hardest parts of a beatmap for each <see cref="Skillset"/>.
    /// </summary>
    /// <remarks>
    /// Every note is first labelled with the patterns it belongs to (<see cref="PatternClassifier"/>).
    /// A segment goes from a bar line to another, 8 to 30 s later: as long as the pattern lasts (<see cref="LENGTH_EXPONENT"/>).
    /// It scores, for a skillset, the difficulty of its matching notes per second (from the lazer evaluator that fits the skillset), when it is sustained,
    /// times how much of it is the skillset: the share of its notes that match, or of its difficulty when that is lower.
    /// Segments that don't have enough of it are skipped, so a very hard mixed part doesn't win every skillset.
    /// Besides those, streams have long segments (the "long" option) and every skillset has mixed segments, for the combo mode
    /// (see <see cref="MapSegment.Long"/>, <see cref="MapSegment.Mixed"/>).
    /// </remarks>
    public partial class SkillsetSegmentFinder : ISkillsetSegmentFinder
    {
        /// <summary>Shortest and longest (ms, map time) a segment can be. In between, it lasts as long as the pattern does (see <see cref="LENGTH_EXPONENT"/>).</summary>
        public (double Minimum, double Maximum) SegmentLength { get; init; } = (8_000, 30_000);

        /// <summary>Shortest regular alt section (ms).</summary>
        public const double ALT_MINIMUM_LENGTH = 6_000;

        /// <summary>Shortest and longest (ms, map time) a long streams segment can be (the endurance option of <see cref="Skillset.Streams"/>).</summary>
        public (double Minimum, double Maximum) LongSegmentLength { get; init; } = (20_000, 30_000);

        /// <summary>
        /// How much a segment's length counts in its score, next to its sustained difficulty: (length)^this × difficulty per second.
        /// </summary>
        /// <remarks>
        /// OSU SR: this is what makes a segment last as long as its pattern. One more bar raises the score when it is at least 1 - this (60 %) as hard as the segment is on average,
        /// so a segment grows over all of a hard passage, through a short dip, and stops where it stays easier; cutting an edge bar raises it when the bar is under that.
        /// </remarks>
        public const double LENGTH_EXPONENT = 0.4;

        /// <summary>
        /// The other segments of a skillset in a map are at least this share of the best one's sustained difficulty: what is left of a map with one hard passage isn't a training for it.
        /// </summary>
        /// <remarks>OSU SR: star ratings go about with the square root of the difficulty: 0.4 is about 0.63 of the stars.</remarks>
        public const double MINIMUM_OF_BEST = 0.4;

        /// <summary>A gap between two objects over this (ms) is dead time: there is nothing to train in what is over it.</summary>
        public const double DEAD_GAP = 1_000;

        /// <summary>Minimum share of a long streams segment's notes that are in streams of <see cref="PatternClassifier.DEATHSTREAM_LENGTH"/>+ notes.</summary>
        public const double LONG_MINIMUM_PURITY = 0.65;

        /// <summary>How many mixed segments (for the combo mode) are kept per skillset and map, on top of the regular ones.</summary>
        public int MaximumMixedSegments { get; init; } = 2;

        /// <summary>How long (ms) playback starts before the first object of a segment.</summary>
        public double LeadIn { get; init; } = 2_000;

        /// <summary>Minimum gap (ms) between two segments picked from the same map.</summary>
        public double MinimumGap { get; init; } = 2_000;

        /// <summary>Whether segments start and end on bar lines, with the music's phrases (at any second otherwise).</summary>
        public bool SnapToBars { get; init; } = true;

        /// <summary>How far (ms) an edge may move when snapping to a bar line, once extended (see <see cref="ExtendSegment"/>).</summary>
        public double MaximumSnap { get; init; } = 4_000;

        /// <summary>Other values for the thresholds that choose the sections (for the measuring bench).</summary>
        public FinderTuning Tuning { get; init; } = new FinderTuning();

        /// <summary>Counts what the regular sections are lost to, when there is one (for the measuring bench, one per map). None in the game.</summary>
        public FinderFunnel? Funnel { get; set; }

        /// <summary>Overrides every skillset's minimum purity (for tests).</summary>
        public double? MinimumPurity { get; init; }

        /// <summary>Minimum number of matching notes in a segment.</summary>
        public int MinimumMatchingObjects { get; init; } = 8;

        /// <summary>Minimum share of a segment's notes that must match the skillset (see <see cref="SkillsetCombinations.MinimumShare"/>).</summary>
        public static double DefaultMinimumPurity(Skillset skillset) => SkillsetCombinations.MinimumShare(skillset);

        /// <summary>The note patterns that count for a skillset.</summary>
        public static NotePattern PatternsFor(Skillset skillset) => skillset switch
        {
            Skillset.Jumps => NotePattern.Jump,
            // Spaced stream notes are stream notes too.
            Skillset.Streams => NotePattern.Stream,
            Skillset.SpacedStreams => NotePattern.SpacedStream,
            Skillset.Bursts => NotePattern.Burst,
            Skillset.Alt => NotePattern.Alt,
            Skillset.FingerControl => NotePattern.FingerControl,
            Skillset.Tech => NotePattern.Tech,
            Skillset.Sliders => NotePattern.SpecialSlider,
            Skillset.LowAr => NotePattern.LowAr,
            Skillset.Reading => NotePattern.Overlap,
            _ => throw new ArgumentOutOfRangeException(nameof(skillset), skillset, null),
        };

        /// <summary>Share of a segment's notes a skillset needs to count as one of the segment's labels (see <see cref="MapSegment.Labels"/>).</summary>
        public double SignificantShare { get; init; } = SkillsetCombinations.SIGNIFICANT_SHARE;

        // OSU SR: whatever is asked for, the segments of a map are chosen among those of every skillset (see SelectSegments), here and in FindRefinedSegments.
        IReadOnlyList<MapSegment> ISkillsetSegmentFinder.FindSegments(IWorkingBeatmap beatmap, Skillset skillset, int maxSegments, CancellationToken cancellationToken)
            => SelectSegments(profileOf(beatmap, cancellationToken), maxSegments)[skillset];

        public IReadOnlyDictionary<Skillset, IReadOnlyList<MapSegment>> FindSegments(IWorkingBeatmap beatmap, IEnumerable<Skillset> skillsets, int maxSegments,
                                                                                     CancellationToken cancellationToken = default)
        {
            var selected = SelectSegments(profileOf(beatmap, cancellationToken), maxSegments);

            return skillsets.Distinct()
                            .Select(s => (Skillset: s, Segments: selected[s]))
                            .Where(r => r.Segments.Count > 0)
                            .ToDictionary(r => r.Skillset, r => r.Segments);
        }

        public AnalysisCache? Cache { get; set; }

        /// <summary>What a map's analysis is kept under, or null when it isn't kept (no cache, or a map without a file).</summary>
        private (string Hash, string Mods)? cacheKeyOf(IWorkingBeatmap beatmap, IEnumerable<Mod> mods)
            => Cache != null && !string.IsNullOrEmpty(beatmap.BeatmapInfo.MD5Hash) ? (beatmap.BeatmapInfo.MD5Hash, SegmentCache.ModsSignature(mods)) : null;

        /// <summary>The map's profile with the mods of the index: the one kept from a previous analysis, without reading the map, or a new one.</summary>
        private SkillsetProfile profileOf(IWorkingBeatmap beatmap, CancellationToken cancellationToken)
        {
            // OSU SR: a copy, so that the analysis, its ratings and what they are kept under have the same mods even if the player changes them meanwhile.
            var mods = AnalysisMods.Select(m => m.DeepClone()).ToArray();
            var key = cacheKeyOf(beatmap, mods);

            if (key is var (hash, signature) && Cache!.GetProfile(hash, signature) is byte[] data && SkillsetProfile.Deserialize(data, mods) is SkillsetProfile kept)
                return kept;

            var profile = Analyse(beatmap, mods, cancellationToken);

            if (key is var (newHash, newSignature))
                Cache!.SetProfile(newHash, newSignature, profile.Serialize());

            return profile;
        }

        /// <summary>Reads the map's file, if it wasn't yet (on its own, to time it).</summary>
        private static void loadMap(IWorkingBeatmap beatmap)
        {
            long start = Stopwatch.GetTimestamp();
            _ = beatmap.Beatmap;
            Interlocked.Add(ref LoadTicks, Stopwatch.GetTimestamp() - start);
        }

        public SkillsetWeights Weights { get; set; } = new SkillsetWeights();

        /// <summary>Time spent analysing maps and rating segments, in stopwatch ticks, all threads together (to see where indexing spends its time).</summary>
        public static long AnalyseTicks;

        public static long RefineTicks;

        public static long LoadTicks;

        public (double Loading, double Analysing, double Rating) TimeSpent => (seconds(ref LoadTicks), seconds(ref AnalyseTicks), seconds(ref RefineTicks));

        private static double seconds(ref long ticks) => (double)Interlocked.Read(ref ticks) / Stopwatch.Frequency;

        public IReadOnlyList<Mod> Mods { get; set; } = Array.Empty<Mod>();

        /// <summary>
        /// OSU SR: the mods the index is analysed and rated with: only those that change the map itself (see <see cref="SegmentCache.AffectsIndex"/>).
        /// The others (HD, FL…) are still played with <see cref="Mods"/>, but picking them doesn't analyse the whole library again.
        /// </summary>
        public IEnumerable<Mod> AnalysisMods => Mods.Where(SegmentCache.AffectsIndex);

        public Mod CreateSegmentMod(MapSegment segment) => new OsuModSegment
        {
            FirstObjectTime = { Value = segment.FirstObjectTime },
            EndTime = { Value = segment.EndTime },
        };

        /// <summary>
        /// Labels every note and computes its difficulty for every skillset. Always from the map, never from the <see cref="Cache"/>.
        /// </summary>
        public SkillsetProfile Analyse(IWorkingBeatmap beatmap, IEnumerable<Mod>? mods = null, CancellationToken cancellationToken = default)
        {
            loadMap(beatmap);

            long start = Stopwatch.GetTimestamp();
            var used = (mods ?? AnalysisMods).ToArray();
            var calculator = new ProfilingDifficultyCalculator(beatmap);
            double stars = calculator.Calculate(used, cancellationToken).StarRating;
            var profile = calculator.CreateProfile(stars, used);
            Interlocked.Add(ref AnalyseTicks, Stopwatch.GetTimestamp() - start);
            return profile;
        }

        /// <summary>
        /// Returns up to <paramref name="maxSegments"/> non-overlapping segments, hardest first, for the given skillset.
        /// Maps without a part that is pure enough for the skillset return no segment.
        /// </summary>
        public IReadOnlyList<MapSegment> FindSegments(IWorkingBeatmap beatmap, Skillset skillset, int maxSegments = 3, IEnumerable<Mod>? mods = null,
                                                      CancellationToken cancellationToken = default)
            => FindSegments(Analyse(beatmap, mods, cancellationToken), skillset, maxSegments);

        /// <summary>
        /// Returns up to <paramref name="maxSegments"/> non-overlapping segments, hardest first, for the given skillset.
        /// These are the regular segments: <see cref="FindAllSegments"/> adds the long and mixed ones.
        /// What is kept of a map also depends on its other skillsets (see <see cref="SelectSegments"/>).
        /// </summary>
        public IReadOnlyList<MapSegment> FindSegments(SkillsetProfile profile, Skillset skillset, int maxSegments = 3)
            => segmentsOf(findRegular(profile, skillset, maxSegments));

        private static IReadOnlyList<MapSegment> segmentsOf(IReadOnlyList<FoundSection> found) => found.Select(f => f.Segment).ToArray();

        private IReadOnlyList<FoundSection> findRegular(SkillsetProfile profile, Skillset skillset, int maxSegments)
        {
            if (profile.Objects.Count == 0 || maxSegments <= 0)
                return Array.Empty<FoundSection>();

            var length = SegmentLength;

            // OSU SR: alt passages are short (a few bars of slow stream between other patterns): 8 s left maps out (15 maps with regular alt at 6 s, 10 at 8 s, on lucas's library).
            if (skillset == Skillset.Alt)
                length.Minimum = ALT_MINIMUM_LENGTH;

            if (Tuning.MinimumLength(skillset) is double minimum)
                length.Minimum = minimum;

            return search(profile, skillset, sumsOf(profile)[skillset], length, maxSegments, regularTest(profile, skillset), false, false);
        }

        /// <summary>Whether the objects from one to another are a regular segment of a skillset.</summary>
        private Func<int, int, bool> regularTest(SkillsetProfile profile, Skillset skillset)
        {
            var sums = sumsOf(profile);
            var own = sums[skillset];
            double minimumPurity = minimumPurityFor(skillset);
            double maximumJumps = Tuning.AltMaximumJumpShare;
            bool notesOnly = Tuning.NotesOnly(skillset);
            var jumps = sums[Skillset.Jumps];

            return (first, last) => SectionFit.IsRegular(skillset, own.Share(first, last, notesOnly), jumps.Purity(first, last), minimumPurity, maximumJumps);
        }

        /// <summary>
        /// Long streams segments (20 to 30 s mostly in streams of <see cref="PatternClassifier.DEATHSTREAM_LENGTH"/>+ notes), hardest first:
        /// what the "long" option of <see cref="Skillset.Streams"/> plays (it used to be the stamina skillset).
        /// </summary>
        public IReadOnlyList<MapSegment> FindLongSegments(SkillsetProfile profile, int maxSegments = 3) => segmentsOf(findLong(profile, maxSegments));

        private IReadOnlyList<FoundSection> findLong(SkillsetProfile profile, int maxSegments)
        {
            if (profile.Objects.Count == 0 || maxSegments <= 0)
                return Array.Empty<FoundSection>();

            return search(profile, Skillset.Streams, longSumsOf(profile), LongSegmentLength, maxSegments, longTest(profile), true, false);
        }

        private Func<int, int, bool> longTest(SkillsetProfile profile)
        {
            var own = longSumsOf(profile);
            double minimumPurity = longMinimumPurity;
            bool notesOnly = Tuning.NotesOnly(Skillset.Streams);

            return (first, last) => own.Share(first, last, notesOnly) >= minimumPurity;
        }

        /// <summary>
        /// Mixed segments for the combo mode, hardest first: windows where the skillset has at least <see cref="SkillsetCombinations.COMBO_MIN_SHARE"/> of the notes
        /// but that aren't a regular segment (not enough of the skillset, or too many jumps for alt), and another skillset (not of its family) has a combo's share too.
        /// Whether they fit a given combo is decided when picking (<see cref="SkillsetCombinations.IsComboMatch"/>), from their shares and stars.
        /// </summary>
        public IReadOnlyList<MapSegment> FindMixedSegments(SkillsetProfile profile, Skillset skillset, int maxSegments = 2)
            => segmentsOf(findMixed(profile, skillset, maxSegments));

        private IReadOnlyList<FoundSection> findMixed(SkillsetProfile profile, Skillset skillset, int maxSegments)
        {
            if (profile.Objects.Count == 0 || maxSegments <= 0)
                return Array.Empty<FoundSection>();

            var sums = sumsOf(profile);
            var own = sums[skillset];
            double minimumPurity = minimumPurityFor(skillset);

            // OSU SR: a combo's share is a regular part's share for these (tech, sliders, reading): the parts for combos are their regular ones.
            if (minimumPurity <= SkillsetCombinations.COMBO_MIN_SHARE)
                return Array.Empty<FoundSection>();

            var family = SkillsetCombinations.FamilyOf(skillset).ToHashSet();
            var partners = sums.Where(p => !family.Contains(p.Key)).Select(p => p.Value).ToArray();
            var isRegular = regularTest(profile, skillset);

            // OSU SR: alt with too many jumps for an alt part is a part for the combo mode too (alt + jumps), however much alt it has.
            bool mixed(int first, int last)
            {
                // (What IsMixed asks for first, before the shares of all the others are worked out.)
                if (own.Purity(first, last) < SkillsetCombinations.COMBO_MIN_SHARE)
                    return false;

                return SectionFit.IsMixed(own.Purity(first, last), isRegular(first, last), partners.Select(p => p.Purity(first, last)));
            }

            return search(profile, skillset, own, SegmentLength, maxSegments, mixed, false, true);
        }

        /// <summary>The regular segments of a skillset, then its long ones (streams only), then its mixed ones (see <see cref="MapSegment.Long"/>, <see cref="MapSegment.Mixed"/>).</summary>
        public IReadOnlyList<MapSegment> FindAllSegments(SkillsetProfile profile, Skillset skillset, int maxSegments = 3) => segmentsOf(findAll(profile, skillset, maxSegments));

        private IReadOnlyList<FoundSection> findAll(SkillsetProfile profile, Skillset skillset, int maxSegments)
        {
            var all = findRegular(profile, skillset, maxSegments).ToList();

            if (skillset == Skillset.Streams)
                all.AddRange(findLong(profile, maxSegments));

            all.AddRange(findMixed(profile, skillset, Math.Min(maxSegments, MaximumMixedSegments)));
            return all;
        }
    }
}
