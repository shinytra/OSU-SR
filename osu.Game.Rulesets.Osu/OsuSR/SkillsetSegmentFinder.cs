// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using osu.Framework.Bindables;
using osu.Framework.Localisation;
using osu.Game.Beatmaps;
using osu.Game.Beatmaps.ControlPoints;
using osu.Game.Configuration;
using osu.Game.OsuSR;
using osu.Game.Rulesets.Difficulty.Preprocessing;
using osu.Game.Rulesets.Difficulty.Skills;
using osu.Game.Rulesets.Difficulty.Utils;
using osu.Game.Rulesets.Mods;
using osu.Game.Rulesets.Objects;
using osu.Game.Rulesets.Osu.Beatmaps;
using osu.Game.Rulesets.Osu.Difficulty;
using osu.Game.Rulesets.Osu.Difficulty.Evaluators.Aim;
using osu.Game.Rulesets.Osu.Difficulty.Evaluators.Speed;
using osu.Game.Rulesets.Osu.Difficulty.Skills;
using osu.Game.Rulesets.Osu.Mods;
using osu.Game.Rulesets.Osu.Objects;
using osu.Game.Utils;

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
    public class SkillsetSegmentFinder : ISkillsetSegmentFinder
    {
        /// <summary>Shortest and longest (ms, map time) a segment can be. In between, it lasts as long as the pattern does (see <see cref="LENGTH_EXPONENT"/>).</summary>
        public (double Minimum, double Maximum) SegmentLength { get; init; } = (8_000, 30_000);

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

        /// <summary>Overrides every skillset's minimum purity (for tests).</summary>
        public double? MinimumPurity { get; init; }

        /// <summary>Minimum number of matching notes in a segment.</summary>
        public int MinimumMatchingObjects { get; init; } = 8;

        /// <summary>
        /// Minimum share of a segment's notes that must match the skillset. Lower for skillsets whose patterns are naturally mixed with others.
        /// </summary>
        /// <remarks>
        /// OSU SR: raised for the common note skillsets (jumps 0.6, streams 0.65, bursts 0.45 before), whose parts players found to hold too little of them.
        /// Among lucas's maps, the maps with a part of them at 6 to 6.5★ only go from 439 to about 410 (jumps), 263 to about 230 (streams), 164 to 136 (bursts).
        /// Every note skillset but the sprinkled ones (finger control, sliders) needs a majority of the part (<see cref="SkillsetCombinations.PLAYED_MIN_SHARE"/>):
        /// alt goes from 0.5 to 0.55, spaced streams already were. The other scarce ones (sliders, low AR) and the ones that are a few notes among others by nature
        /// (finger control, tech, reading) stay: raising them empties them.
        /// </remarks>
        public static double DefaultMinimumPurity(Skillset skillset) => skillset switch
        {
            Skillset.Jumps => 0.65,
            Skillset.Streams => 0.7,
            Skillset.SpacedStreams => 0.55,
            // Bursts come with the notes between them (1/2, 1/1): a burst every beat with two notes between is 0.6 to 0.7 of bursts.
            Skillset.Bursts => 0.6,
            // OSU SR: was 0.5. A majority of what is played (SkillsetCombinations.PLAYED_MIN_SHARE).
            Skillset.Alt => 0.55,
            Skillset.FingerControl => 0.35,
            // Tech and sliders are a few special notes among regular ones.
            // OSU SR: tech at a quarter of the notes (as many as a label needs): structure is spread over a part, and a tech part is rated as a whole.
            Skillset.Tech => 0.25,
            Skillset.Sliders => 0.25,
            // Low AR is all the notes of a low AR map but its streams and sparse bits: half of a part is enough, the hardest to read wins.
            Skillset.LowAr => 0.5,
            Skillset.Reading => 0.3,
            _ => throw new ArgumentOutOfRangeException(nameof(skillset), skillset, null),
        };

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
        public double SignificantShare { get; init; } = 0.25;

        // OSU SR: the scarce skillsets keep a few more parts per map than asked for (see SkillsetCombinations.SegmentsPerMap), here and in FindRefinedSegments.
        IReadOnlyList<MapSegment> ISkillsetSegmentFinder.FindSegments(IWorkingBeatmap beatmap, Skillset skillset, int maxSegments, CancellationToken cancellationToken)
            => FindAllSegments(profileOf(beatmap, cancellationToken), skillset, SkillsetCombinations.SegmentsPerMap(skillset, maxSegments));

        public IReadOnlyDictionary<Skillset, IReadOnlyList<MapSegment>> FindSegments(IWorkingBeatmap beatmap, IEnumerable<Skillset> skillsets, int maxSegments,
                                                                                     CancellationToken cancellationToken = default)
        {
            var profile = profileOf(beatmap, cancellationToken);

            return skillsets.Distinct()
                            .Select(s => (Skillset: s, Segments: FindAllSegments(profile, s, SkillsetCombinations.SegmentsPerMap(s, maxSegments))))
                            .Where(r => r.Segments.Count > 0)
                            .ToDictionary(r => r.Skillset, r => r.Segments);
        }

        public double CalculateStarRating(IWorkingBeatmap beatmap, MapSegment segment, CancellationToken cancellationToken = default)
        {
            // OSU SR: the same rating as the index's (see SectionRater), which needs the whole map analysed.
            var profile = profileOf(beatmap, cancellationToken);
            var rater = new MapRater(this, profile, beatmap, cancellationToken);
            double stars = rater.For(segment).Whole;
            rater.Save();
            return stars;
        }

        /// <summary>
        /// How long (ms, as played) the notes of a part are taken to go on for when it is rated: a short ranked map.
        /// Never longer than the map itself, so a map that is the same all along has parts as hard as itself.
        /// </summary>
        public const double SUSTAINED_LENGTH = 90_000;

        /// <summary>Parts shorter than this (ms, as played; about the shortest the finder makes) are rated as if they were that long: a few notes don't become a stream by repeating them.</summary>
        public const double MINIMUM_RATED_LENGTH = 8_000;

        /// <summary>How long (ms, as played) before a part its history goes: what lazer's rhythm evaluator looks at.</summary>
        private const double rating_history = 5_000;

        /// <summary>The most a part may be rated above its map (0.05: 5 %).</summary>
        public const double MAXIMUM_ABOVE_MAP = 0.05;

        /// <summary>
        /// A part can't be much harder than its map, but a short spike gone on for a while would be: above the map's stars, the excess is squeezed under
        /// <see cref="MAXIMUM_ABOVE_MAP"/>. Smooth and always increasing, so a harder part keeps higher stars.
        /// </summary>
        internal static double BoundToMap(double stars, double mapStars)
        {
            if (mapStars <= 0 || stars <= mapStars)
                return stars;

            double excess = stars / mapStars - 1;
            return mapStars * (1 + MAXIMUM_ABOVE_MAP * (1 - Math.Exp(-excess / MAXIMUM_ABOVE_MAP)));
        }

        /// <summary>
        /// Rates parts of a map, whole or some of their notes only, on the scale of whole maps (see <see cref="SectionDifficultyCalculator"/>).
        /// What was rated before comes from the <see cref="Cache"/>: the map is only read when something wasn't.
        /// </summary>
        private class MapRater
        {
            private readonly SkillsetSegmentFinder finder;
            private readonly SkillsetProfile profile;
            private readonly IWorkingBeatmap beatmap;
            private readonly CancellationToken cancellationToken;
            private readonly (string Hash, string Mods)? key;
            private readonly Dictionary<(double, double), SectionRating> ratings;

            private IWorkingBeatmap? converted;
            private bool changed;

            public MapRater(SkillsetSegmentFinder finder, SkillsetProfile profile, IWorkingBeatmap beatmap, CancellationToken cancellationToken)
            {
                this.finder = finder;
                this.profile = profile;
                this.beatmap = beatmap;
                this.cancellationToken = cancellationToken;

                key = finder.cacheKeyOf(beatmap, profile.Mods);
                ratings = key is var (hash, mods) ? finder.Cache!.GetRatings(hash, mods) : new Dictionary<(double, double), SectionRating>();
            }

            public SectionRater For(MapSegment segment)
            {
                var bounds = (segment.FirstObjectTime, segment.EndTime);

                if (!ratings.TryGetValue(bounds, out var rating))
                    ratings[bounds] = rating = new SectionRating();

                return new SectionRater(this, segment, rating);
            }

            /// <summary>Keeps what was calculated for the next time.</summary>
            public void Save()
            {
                if (changed && key is var (hash, mods))
                    finder.Cache!.SetRatings(hash, mods, ratings);

                changed = false;
            }

            /// <summary>
            /// OSU SR: every rating would convert the whole map again (slider paths, stacking, mods) just to throw almost all of it away,
            /// which is most of the time indexing takes. The map is converted once, by the analysis when there was one: the ratings cut their part out of that.
            /// </summary>
            private IWorkingBeatmap working
            {
                get
                {
                    if (converted != null)
                        return converted;

                    if (profile.Beatmap == null)
                        loadMap(beatmap);

                    var playable = profile.Beatmap ?? beatmap.GetPlayableBeatmap(new OsuRuleset().RulesetInfo, profile.Mods, cancellationToken);
                    return converted = new ConvertedWorkingBeatmap(beatmap, playable, profile.Mods);
                }
            }

            private double calculate(double? kept, Func<double> calculation, Action<double> keep)
            {
                finder.Cache?.CountRating(kept != null);

                if (kept is double stars)
                    return stars;

                stars = calculation();
                keep(stars);
                changed = true;
                return stars;
            }

            /// <summary>Rates one part.</summary>
            public class SectionRater
            {
                private readonly MapRater map;
                private readonly MapSegment segment;
                private readonly SectionRating rating;
                private double? whole;
                private double? alone;

                public SectionRater(MapRater map, MapSegment segment, SectionRating rating)
                {
                    this.map = map;
                    this.segment = segment;
                    this.rating = rating;
                }

                /// <summary>The star rating of the part, with every note.</summary>
                public double Whole => whole ??= BoundToMap(map.calculate(rating.Whole, rateWhole, stars => rating.Whole = stars), map.profile.StarRating);

                /// <summary>
                /// The star rating of the notes of a skillset in the part alone, on the scale of <see cref="Whole"/>: how they compare with the whole part,
                /// both rated as a map of their own. (Not as if they went on: a few notes of a skillset would count as much as a part full of them,
                /// and most skillsets of a part would come out equal.)
                /// </summary>
                /// <param name="skillset">The skillset, which its rating is kept under.</param>
                /// <param name="timesOf">When the notes to rate are.</param>
                public double Only(Skillset skillset, Func<HashSet<double>> timesOf)
                {
                    double all = alone ??= map.calculate(rating.Alone, () => rateAlone(null), stars => rating.Alone = stars);

                    if (all <= 0)
                        return 0;

                    double? kept = rating.Only.TryGetValue(skillset, out double known) ? known : null;
                    return map.calculate(kept, () => rateAlone(timesOf()), stars => rating.Only[skillset] = stars) * Whole / all;
                }

                private double rateWhole()
                {
                    double rate = ModUtils.CalculateRateWithMods(map.profile.Mods);
                    double historyStart = Math.Max(0, segment.FirstObjectTime - rating_history * rate);

                    double length = Math.Max(MINIMUM_RATED_LENGTH, (segment.EndTime - segment.FirstObjectTime) / rate);
                    double sustain = Math.Min(SUSTAINED_LENGTH, map.profile.PlayedLength / rate) / length;

                    var calculator = new SectionDifficultyCalculator(map.working, segment.FirstObjectTime, sustain);
                    var cut = new OsuModSegment { FirstObjectTime = { Value = historyStart }, EndTime = { Value = segment.EndTime } };
                    return calculator.Calculate(map.profile.Mods.Append(cut), map.cancellationToken).StarRating;
                }

                private double rateAlone(HashSet<double>? only)
                {
                    var calculator = new OsuDifficultyCalculator(new OsuRuleset().RulesetInfo, map.working);
                    var cut = map.profile.Mods.Append(map.finder.CreateSegmentMod(segment));

                    if (only == null)
                        return calculator.Calculate(cut, map.cancellationToken).StarRating;

                    var keep = KeepObjectsMod.Create(only, out var registration);

                    using (registration)
                        return calculator.Calculate(cut.Append(keep), map.cancellationToken).StarRating;
                }
            }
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

        /// <summary>A label counts if its weighted stars are at least this share of the hardest label's (6★ next to 8★ is 0.75: it doesn't count).</summary>
        public const double LABEL_STAR_RATIO = SkillsetCombinations.LABEL_STAR_RATIO;

        /// <summary>The skillsets that describe how a part is read rather than its notes: never labels, but rated for the combo mode when they have a combo's share.</summary>
        private static readonly Skillset[] reading_skillsets = { Skillset.Reading, Skillset.LowAr };

        public IReadOnlyList<MapSegment> RefineSegments(IWorkingBeatmap beatmap, IReadOnlyList<MapSegment> segments, CancellationToken cancellationToken = default)
        {
            if (segments.Count == 0)
                return segments;

            return refineSegments(profileOf(beatmap, cancellationToken), beatmap, segments, cancellationToken);
        }

        public IReadOnlyDictionary<Skillset, IReadOnlyList<MapSegment>> FindRefinedSegments(IWorkingBeatmap beatmap, IReadOnlyCollection<Skillset> skillsets, int maxSegments,
                                                                                            CancellationToken cancellationToken = default)
        {
            var profile = profileOf(beatmap, cancellationToken);
            var found = skillsets.Distinct().ToDictionary(s => s, s => FindAllSegments(profile, s, SkillsetCombinations.SegmentsPerMap(s, maxSegments)));
            var all = found.Values.SelectMany(l => l).ToList();
            var refined = all.Count == 0 ? all : refineSegments(profile, beatmap, all, cancellationToken);

            int index = 0;
            return found.ToDictionary(p => p.Key, p =>
            {
                var part = (IReadOnlyList<MapSegment>)refined.Skip(index).Take(p.Value.Count).ToList();
                index += p.Value.Count;
                return part;
            });
        }

        private IReadOnlyList<MapSegment> refineSegments(SkillsetProfile profile, IWorkingBeatmap beatmap, IReadOnlyList<MapSegment> segments, CancellationToken cancellationToken)
        {
            long refineStart = Stopwatch.GetTimestamp();
            var objects = profile.Objects;
            var sums = sumsOf(profile);

            // The same section is often found for several skillsets (MapSegment.IsSameSection): it is rated once.
            var done = new Dictionary<(double, double), MapSegment>();
            var mapRater = new MapRater(this, profile, beatmap, cancellationToken);

            var result = segments.Select(segment =>
            {
                if (!done.TryGetValue((segment.FirstObjectTime, segment.EndTime), out var refined))
                    done[(segment.FirstObjectTime, segment.EndTime)] = refined = refine(segment);

                return segment with { Labels = refined.Labels, LabelStars = refined.LabelStars, StarRating = refined.StarRating };
            }).ToList();

            mapRater.Save();

            Interlocked.Add(ref RefineTicks, Stopwatch.GetTimestamp() - refineStart);
            return result;

            MapSegment refine(MapSegment segment)
            {
                int first = findFirst(objects, h => h.StartTime >= segment.FirstObjectTime - 0.5);
                int last = findLast(objects, h => h.EndTime <= segment.EndTime + 0.5);

                var rater = mapRater.For(segment);

                if (first < 0 || last < first)
                    return segment with { StarRating = rater.Whole };

                var candidates = SkillsetCombinations.LABEL_SKILLSETS.Where(l => sums[l].Purity(first, last) >= SignificantShare).ToList();

                // Reading skillsets are rated too when a combo could use them (tech + reading...), but they never become labels.
                var rated = candidates.Concat(reading_skillsets.Where(r => sums[r].Purity(first, last) >= SkillsetCombinations.COMBO_MIN_SHARE)).ToList();

                // OSU SR: each note is kept with the one before it. Lazer rates a note by the move into it (distance, rhythm, angle from the previous one):
                // without the previous note, a jump after a stream is rated as a jump from the note before the stream, and a rhythm change or a spacing
                // against the rhythm loses what it changes from. Rating the notes alone made the skillsets of a few notes among others (tech: 1.6★ in a 6.4★ map) collapse.
                HashSet<double> timesOf(Skillset skillset)
                {
                    var patterns = PatternsFor(skillset);
                    var times = new HashSet<double>();

                    for (int i = first; i <= last; i++)
                    {
                        if ((profile.Patterns[i] & patterns) == 0)
                            continue;

                        times.Add(objects[i].StartTime);

                        if (i > first)
                            times.Add(objects[i - 1].StartTime);
                    }

                    return times;
                }

                // One real skillset (or none): the part as it is.
                if (rated.Count <= 1)
                {
                    double whole = rater.Whole;
                    return segment with
                    {
                        Labels = candidates,
                        LabelStars = rated.ToDictionary(l => l, l => Weights.Adjust(l, whole)),
                        StarRating = whole,
                    };
                }

                // Several: how hard is each one alone, compared with the others (weighted, since lazer undervalues some skills)?
                // A skillset that has (almost) all of the notes is the part as it is.
                var rawStars = rated.ToDictionary(l => l, l => sums[l].Purity(first, last) >= 0.999 ? rater.Whole : rater.Only(l, () => timesOf(l)));
                var weighted = Weights.Adjust(rawStars);
                var retained = candidates.Count == 0 ? candidates : candidates.Where(l => weighted[l] >= candidates.Max(c => weighted[c]) * LABEL_STAR_RATIO).ToList();

                // OSU SR: the star rating of a part is the one of the part as it is played (every note), whatever its skillsets: it is what the star range and the HUD show.
                // The notes of one skillset alone (rawStars, LabelStars) only serve to compare skillsets: they leave out the notes between, so they undervalue a hard part.
                return segment with
                {
                    Labels = retained,
                    LabelStars = weighted,
                    StarRating = rater.Whole,
                };
            }
        }

        private static int findFirst(IReadOnlyList<NoteSpan> list, Func<NoteSpan, bool> match)
        {
            for (int i = 0; i < list.Count; i++)
            {
                if (match(list[i]))
                    return i;
            }

            return -1;
        }

        private static int findLast(IReadOnlyList<NoteSpan> list, Func<NoteSpan, bool> match)
        {
            for (int i = list.Count - 1; i >= 0; i--)
            {
                if (match(list[i]))
                    return i;
            }

            return -1;
        }

        /// <summary>
        /// Keeps only the hit objects starting at the given times (to rate some notes of a segment alone).
        /// Mods get cloned by the difficulty calculation, so the times are kept here under a key, which is the mod's only setting.
        /// </summary>
        public class KeepObjectsMod : Mod, IApplicableToBeatmap
        {
            private static readonly ConcurrentDictionary<string, HashSet<double>> registry = new ConcurrentDictionary<string, HashSet<double>>();

            [SettingSource("Key", "Which set of objects to keep.")]
            public Bindable<string> Key { get; } = new Bindable<string>(string.Empty);

            public override string Name => "Keep objects";
            public override string Acronym => "KO";
            public override LocalisableString Description => "Only keeps some hit objects.";
            public override ModType Type => ModType.System;
            public override bool UserPlayable => false;

            public static KeepObjectsMod Create(HashSet<double> times, out IDisposable registration)
            {
                string key = Guid.NewGuid().ToString();
                registry[key] = times;
                registration = new Registration(key);
                return new KeepObjectsMod { Key = { Value = key } };
            }

            public void ApplyToBeatmap(IBeatmap beatmap)
            {
                if (!registry.TryGetValue(Key.Value, out var times))
                    return;

                var osuBeatmap = (Beatmap<OsuHitObject>)beatmap;
                osuBeatmap.HitObjects = osuBeatmap.HitObjects.Where(h => times.Contains(h.StartTime)).ToList();
            }

            private class Registration : IDisposable
            {
                private readonly string key;

                public Registration(string key)
                {
                    this.key = key;
                }

                public void Dispose() => registry.TryRemove(key, out _);
            }
        }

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
        /// </summary>
        public IReadOnlyList<MapSegment> FindSegments(SkillsetProfile profile, Skillset skillset, int maxSegments = 3)
        {
            if (profile.Objects.Count == 0 || maxSegments <= 0)
                return Array.Empty<MapSegment>();

            var sums = sumsOf(profile);
            var own = sums[skillset];
            double minimumPurity = minimumPurityFor(skillset);
            var jumps = sums[Skillset.Jumps];

            // OSU SR: an alt part has few jumps (SkillsetCombinations.ALT_MAX_JUMP_SHARE): a part of alt among jumps is a jumps part, or a combo (mixed parts).
            bool accepts(int first, int last) => own.Share(first, last) >= minimumPurity
                                                 && (skillset != Skillset.Alt || jumps.Purity(first, last) <= SkillsetCombinations.ALT_MAX_JUMP_SHARE);

            return search(profile, skillset, own, SegmentLength, maxSegments, accepts, false, false);
        }

        /// <summary>
        /// Long streams segments (20 to 30 s mostly in streams of <see cref="PatternClassifier.DEATHSTREAM_LENGTH"/>+ notes), hardest first:
        /// what the "long" option of <see cref="Skillset.Streams"/> plays (it used to be the stamina skillset).
        /// </summary>
        public IReadOnlyList<MapSegment> FindLongSegments(SkillsetProfile profile, int maxSegments = 3)
        {
            if (profile.Objects.Count == 0 || maxSegments <= 0)
                return Array.Empty<MapSegment>();

            var own = longSumsOf(profile);
            double minimumPurity = longMinimumPurity;

            return search(profile, Skillset.Streams, own, LongSegmentLength, maxSegments, (first, last) => own.Share(first, last) >= minimumPurity, true, false);
        }

        /// <summary>
        /// Mixed segments for the combo mode, hardest first: windows where the skillset has at least <see cref="SkillsetCombinations.COMBO_MIN_SHARE"/> of the notes
        /// but that aren't a regular segment (not enough of the skillset, or too many jumps for alt), and another skillset (not of its family) has a combo's share too.
        /// Whether they fit a given combo is decided when picking (<see cref="SkillsetCombinations.IsComboMatch"/>), from their shares and stars.
        /// </summary>
        public IReadOnlyList<MapSegment> FindMixedSegments(SkillsetProfile profile, Skillset skillset, int maxSegments = 2)
        {
            if (profile.Objects.Count == 0 || maxSegments <= 0)
                return Array.Empty<MapSegment>();

            var sums = sumsOf(profile);
            var own = sums[skillset];
            double minimumPurity = minimumPurityFor(skillset);

            // OSU SR: a combo's share is a regular part's share for these (tech, sliders, reading): the parts for combos are their regular ones.
            if (minimumPurity <= SkillsetCombinations.COMBO_MIN_SHARE)
                return Array.Empty<MapSegment>();

            var family = SkillsetCombinations.FamilyOf(skillset).ToHashSet();
            var partners = sums.Where(p => !family.Contains(p.Key)).Select(p => p.Value).ToArray();

            var jumps = sums[Skillset.Jumps];

            // OSU SR: alt with too many jumps for an alt part is a part for the combo mode too (alt + jumps), however much alt it has.
            bool mixed(int first, int last)
            {
                double share = own.Purity(first, last);
                bool regular = own.Share(first, last) >= minimumPurity && (skillset != Skillset.Alt || jumps.Purity(first, last) <= SkillsetCombinations.ALT_MAX_JUMP_SHARE);
                return share >= SkillsetCombinations.COMBO_MIN_SHARE && !regular && partners.Any(p => p.Purity(first, last) >= SkillsetCombinations.COMBO_MIN_SHARE);
            }

            return search(profile, skillset, own, SegmentLength, maxSegments, mixed, false, true);
        }

        /// <summary>The regular segments of a skillset, then its long ones (streams only), then its mixed ones (see <see cref="MapSegment.Long"/>, <see cref="MapSegment.Mixed"/>).</summary>
        public IReadOnlyList<MapSegment> FindAllSegments(SkillsetProfile profile, Skillset skillset, int maxSegments = 3)
        {
            var all = FindSegments(profile, skillset, maxSegments).ToList();

            if (skillset == Skillset.Streams)
                all.AddRange(FindLongSegments(profile, maxSegments));

            all.AddRange(FindMixedSegments(profile, skillset, Math.Min(maxSegments, MaximumMixedSegments)));
            return all;
        }

        /// <summary>
        /// The best segments of a skillset: every stretch between two edges of the map's grid (bar lines, see <see cref="PhraseGrid"/>) that is long enough, not too long,
        /// accepted and without a break, by sustained difficulty (see <see cref="StepRates.Sustained"/>) and length. The best one, then the best one away from it, and so on.
        /// </summary>
        /// <remarks>
        /// OSU SR: this used to try windows of 10, 15 and 20 s from every note, then cut their edges and move them to the bars. What is scored and accepted is now exactly
        /// what is found: nothing moves an edge afterwards.
        /// </remarks>
        private IReadOnlyList<MapSegment> search(SkillsetProfile profile, Skillset skillset, SkillsetSums own, (double Minimum, double Maximum) length, int maxSegments,
                                                 Func<int, int, bool> accepts, bool isLong, bool isMixed)
        {
            var objects = profile.Objects;
            var sums = sumsOf(profile);
            var grid = gridOf(profile);
            var candidates = new List<(int First, int Last, double Length, double Sustained, double Score)>();
            var rates = grid.RatesOf(own);

            if (grid.Edges.Count < 2)
                return Array.Empty<MapSegment>();

            // A map shorter than the minimum is a part of its own (not a long one).
            double minimum = isLong ? length.Minimum : Math.Min(length.Minimum, grid.Edges[^1] - grid.Edges[0]);

            // From the first note to the last, a part may be a step short of that (a phrase that stops before its last bar line), not more: a stretch that goes on into a break is no part.
            double shortest = minimum - grid.LongestStep - 1;

            for (int from = 0; from < grid.Edges.Count; from++)
            {
                for (int to = from + 1; to < grid.Edges.Count; to++)
                {
                    double span = grid.Edges[to] - grid.Edges[from];

                    if (span > length.Maximum + 1)
                        break;

                    if (span < minimum - 1)
                        continue;

                    var (first, last) = grid.ObjectsBetween(from, to);

                    if (last < first || own.Matching(first, last) < MinimumMatchingObjects || objects[last].StartTime - objects[first].StartTime < shortest)
                        continue;

                    if (grid.HasBreak(first, last) || !accepts(first, last))
                        continue;

                    double sustained = rates.Sustained(from, to) * (1 - grid.DeadTime(first, last) / span);
                    double score = sustained * own.Share(first, last) * Math.Pow(span / 20_000, LENGTH_EXPONENT);
                    candidates.Add((first, last, span, sustained, score));
                }
            }

            var picked = new List<MapSegment>();
            double best = 0;

            // (Two stretches can have the same objects, or the same score in a map that repeats itself: the first one of the map.)
            foreach (var (first, last, span, sustained, score) in candidates.OrderByDescending(c => c.Score).ThenBy(c => c.First).ThenBy(c => c.Last))
            {
                if (picked.Count >= maxSegments)
                    break;

                if (picked.Count == 0)
                    best = sustained;
                else if (sustained < best * MINIMUM_OF_BEST)
                    continue;

                var segment = createSegment(first, last, span, score);

                if (picked.Any(p => segment.StartTime < p.EndTime + MinimumGap && p.StartTime < segment.EndTime + MinimumGap))
                    continue;

                picked.Add(segment);
            }

            return picked;

            MapSegment createSegment(int first, int last, double span, double score)
            {
                var scores = sums.ToDictionary(p => p.Key, p => p.Value.Score(first, last, span));
                scores[skillset] = score;

                return new MapSegment
                {
                    Skillset = skillset,
                    StartTime = Math.Max(0, startTimeFor(profile.Timing, objects[first].StartTime)),
                    FirstObjectTime = objects[first].StartTime,
                    EndTime = objects[last].EndTime,
                    ObjectCount = last - first + 1,
                    Scores = scores,
                    // OSU SR: always the share of its own skillset, like Shares: a long part had the share of its 33+ note streams only, shown as "x % of streams".
                    Purity = sums[skillset].Purity(first, last),
                    Labels = labelsOf(sums, first, last),
                    Shares = sharesOf(sums, first, last),
                    Long = isLong,
                    Mixed = isMixed,
                };
            }
        }

        // OSU SR: the prefix sums of a map only depend on its profile, not on the skillset asked for: they are made once per map
        // (finding the parts of every skillset used to make them again, for every skillset, each time).
        private static readonly ConditionalWeakTable<SkillsetProfile, Dictionary<Skillset, SkillsetSums>> sums_cache = new ConditionalWeakTable<SkillsetProfile, Dictionary<Skillset, SkillsetSums>>();

        private static readonly ConditionalWeakTable<SkillsetProfile, SkillsetSums> long_sums_cache = new ConditionalWeakTable<SkillsetProfile, SkillsetSums>();

        private static Dictionary<Skillset, SkillsetSums> sumsOf(SkillsetProfile profile)
            => sums_cache.GetValue(profile, p => Enum.GetValues<Skillset>().ToDictionary(s => s, s => new SkillsetSums(p, PatternsFor(s), p.Difficulties[s])));

        /// <summary>Long streams: the deathstream notes, rated like streams.</summary>
        private static SkillsetSums longSumsOf(SkillsetProfile profile)
            => long_sums_cache.GetValue(profile, p => new SkillsetSums(p, NotePattern.Deathstream, p.Difficulties[Skillset.Streams]));

        private IReadOnlyList<Skillset> labelsOf(IReadOnlyDictionary<Skillset, SkillsetSums> sums, int first, int last)
            => SkillsetCombinations.LABEL_SKILLSETS.Where(s => sums[s].Purity(first, last) >= SignificantShare).ToArray();

        private static IReadOnlyDictionary<Skillset, double> sharesOf(IReadOnlyDictionary<Skillset, SkillsetSums> sums, int first, int last)
            => sums.ToDictionary(p => p.Key, p => Math.Round(p.Value.Purity(first, last), 4));

        private double minimumPurityFor(Skillset skillset)
            => MinimumPurity ?? DefaultMinimumPurity(skillset);

        /// <summary>Long streams segments' minimum purity.</summary>
        private double longMinimumPurity
            => MinimumPurity ?? LONG_MINIMUM_PURITY;

        /// <summary>
        /// How much less pure (share of the notes) than the part itself its pre-drop and post-drop may make it, on top of keeping the skillset's minimum purity:
        /// a build-up is mostly other notes, but what is played must still be mostly the skillset that was asked for.
        /// </summary>
        public double ExtensionMaxPurityLoss { get; init; } = 0.1;

        /// <summary>
        /// How much of its margin over the skillset's minimum purity (see <see cref="DefaultMinimumPurity"/>) a part may lose to its pre-drop and post-drop.
        /// A part that is barely pure enough gets almost none; one well over it gets <see cref="ExtensionMaxPurityLoss"/>.
        /// </summary>
        public double ExtensionMaxMarginLoss { get; init; } = 0.5;

        /// <summary>Share of the played notes (with pre-drop and post-drop) that a note skillset keeps, see <see cref="SkillsetCombinations.PLAYED_MIN_SHARE"/>.</summary>
        public double PlayedMinimumShare { get; init; } = SkillsetCombinations.PLAYED_MIN_SHARE;

        /// <summary>A gap between two objects at least this long (ms) is a break: a pre-drop or post-drop doesn't run through it.</summary>
        public const double BREAK_GAP = 3_000;

        public MapSegment ExtendSegment(IWorkingBeatmap beatmap, MapSegment segment, double preDrop, double postDrop, CancellationToken cancellationToken = default)
        {
            var profile = profileOf(beatmap, cancellationToken);
            var objects = profile.Objects;

            int first = findFirst(objects, h => h.StartTime >= segment.FirstObjectTime - 0.5);
            int last = findLast(objects, h => h.EndTime <= segment.EndTime + 0.5);

            if (first < 0 || last < first)
                return segment;

            var sums = sumsOf(profile);
            var own = segment.Long ? longSumsOf(profile) : sums[segment.Skillset];

            // A mixed segment only needs a combo's share of its skillset (it is below a regular segment's purity by definition).
            // OSU SR: a part played for another skillset than the one it was found for (its dominant one) may be less pure than that skillset's own parts:
            // it must not get less pure than it is.
            // OSU SR: nor much less pure than it is (ExtensionMaxPurityLoss): 12 s of build-up took a part of bursts at 0.7 down to the 0.45 a bursts part needed.
            // And what is played stays mostly the skillset (SkillsetCombinations.PLAYED_MIN_SHARE), or doesn't get less pure for the sprinkled ones (finger control, sliders).
            // The property skillsets (tech, low AR, reading) may lose more than that, down to half of their margin: their notes are the other skillsets' notes.
            double current = own.Purity(first, last);
            double floor = Math.Min(segment.Long ? longMinimumPurity : minimumPurityFor(segment.Skillset), current);
            double minimumPurity = segment.Mixed ? SkillsetCombinations.COMBO_MIN_SHARE
                : Math.Max(current - (current - floor) * ExtensionMaxMarginLoss, SkillsetCombinations.PROPERTY_SKILLSETS.Contains(segment.Skillset) ? floor
                    : Math.Max(current - ExtensionMaxPurityLoss, Math.Min(PlayedMinimumShare, current)));

            // OSU SR: nor may what is added be so much harder than the part that the skillset is no longer what is hard in it.
            double minimumWeighted = segment.Mixed ? 0 : Math.Min(floor, own.WeightedShare(first, last));

            // The skillsets that can't become a real part of the segment: extending must not add a skillset the player may not have picked.
            var foreign = SkillsetCombinations.LABEL_SKILLSETS.Where(l => !segment.Labels.Contains(l) && sums[l].Purity(first, last) < SignificantShare).ToList();

            // What a combo needs must stay: every label of a mixed segment keeps a real share.
            var kept = segment.Mixed ? segment.Labels.Where(l => sums[l].Purity(first, last) >= SignificantShare).ToList() : new List<Skillset>();

            // The whole part that is played must still be mostly the skillset, not only its drop: extending stops where it would stop being so.
            // OSU SR: an alt part doesn't take in jumps (no more than it has, when it already has more than an alt part may).
            double maximumJumps = segment.Skillset == Skillset.Alt && !segment.Mixed
                ? Math.Max(SkillsetCombinations.ALT_MAX_JUMP_SHARE, sums[Skillset.Jumps].Purity(first, last))
                : 1;

            bool pureEnough(int from, int to)
                => own.Purity(from, to) >= minimumPurity
                   && own.WeightedShare(from, to) >= minimumWeighted
                   && sums[Skillset.Jumps].Purity(from, to) <= maximumJumps
                   && foreign.All(l => sums[l].Purity(from, to) < SignificantShare)
                   && kept.All(l => sums[l].Purity(from, to) >= SignificantShare);

            while (first > 0 && canJoin(objects[first - 1], objects[first]) && segment.FirstObjectTime - objects[first - 1].StartTime <= preDrop && pureEnough(first - 1, last))
                first--;

            while (last + 1 < objects.Count && canJoin(objects[last], objects[last + 1]) && objects[last + 1].EndTime - segment.EndTime <= postDrop && pureEnough(first, last + 1))
                last++;

            if (SnapToBars)
            {
                const double leniency = 5;
                double barStart = Math.Max(barLine(profile.Timing, objects[first].StartTime, false), objects[first].StartTime - MaximumSnap);

                while (first > 0 && canJoin(objects[first - 1], objects[first]) && objects[first - 1].StartTime >= barStart - leniency && pureEnough(first - 1, last))
                    first--;

                double barEnd = Math.Min(barLine(profile.Timing, objects[last].EndTime, true), objects[last].EndTime + MaximumSnap);

                while (last + 1 < objects.Count && canJoin(objects[last], objects[last + 1]) && objects[last + 1].StartTime <= barEnd + leniency && pureEnough(first, last + 1))
                    last++;
            }

            return segment with
            {
                StartTime = Math.Max(0, startTimeFor(profile.Timing, objects[first].StartTime)),
                FirstObjectTime = objects[first].StartTime,
                EndTime = objects[last].EndTime,
                ObjectCount = last - first + 1,
                Purity = sums[segment.Skillset].Purity(first, last),
                // OSU SR: a skillset that was rated and left out of the labels (too easy next to the hardest one) doesn't come back with the build-up.
                Labels = SkillsetCombinations.LABEL_SKILLSETS.Where(l => sums[l].Purity(first, last) >= SignificantShare
                                                                         && (segment.Labels.Contains(l) || segment.LabelStars?.ContainsKey(l) != true)).ToArray(),
                Shares = sharesOf(sums, first, last),
            };

            static bool canJoin(NoteSpan before, NoteSpan after) => after.StartTime - before.EndTime < BREAK_GAP;
        }

        private static double barLine(ControlPointInfo timing, double time, bool next)
        {
            var timingPoint = timing.TimingPointAt(time);
            double barLength = timingPoint.BeatLength * timingPoint.TimeSignature.Numerator;

            if (barLength <= 0)
                return time;

            double bars = (time - timingPoint.Time) / barLength;
            double index = next ? Math.Ceiling(bars - 1e-6) : Math.Floor(bars + 1e-6);
            return timingPoint.Time + index * barLength;
        }

        public ISeriesPartData PrepareSeriesPart(SeriesPart part, CancellationToken cancellationToken = default)
        {
            var playable = (Beatmap<OsuHitObject>)part.Beatmap.GetPlayableBeatmap(new OsuRuleset().RulesetInfo, Mods.Append(CreateSegmentMod(part.Segment)).ToArray(), cancellationToken);
            var timing = playable.ControlPointInfo.TimingPointAt(part.Segment.FirstObjectTime);
            return new OsuSeriesPartData(part, playable, new TimingControlPoint { BeatLength = timing.BeatLength, TimeSignature = timing.TimeSignature });
        }

        public IReadOnlyList<HitObject> CreateSeriesObjects(ISeriesPartData part, SeriesSlot slot, double timingSwitchTime, SeriesBuildState state)
        {
            var data = (OsuSeriesPartData)part;

            // The tempo of this part applies from the middle of the junction before it, so the last sliders of the previous part keep their own.
            state.ControlPoints.Add(timingSwitchTime, data.Timing);

            var objects = new List<OsuHitObject>();
            int indexInCombo = 0;
            bool hidden = Mods.OfType<OsuModHidden>().Any();

            // The part's objects are consumed: they were made for this one use.
            foreach (var h in data.Beatmap.HitObjects)
            {
                // (The shift is relative to where the objects already are, since the part may be placed again if it is late.)
                h.StartTime += slot.Shift - data.AppliedShift;

                // Each part starts a new combo, and the numbers go on from the previous part.
                if (objects.Count == 0)
                    h.NewCombo = true;

                if (h.NewCombo)
                {
                    state.ComboIndex++;
                    state.ComboIndexWithOffsets += 1 + h.ComboOffset;
                    indexInCombo = 0;
                }

                h.ComboIndex = state.ComboIndex;
                h.ComboIndexWithOffsets = state.ComboIndexWithOffsets;
                h.IndexInCurrentCombo = indexInCombo++;

                // Each part keeps the difficulty settings (approach rate, circle size, overall difficulty, slider speed...) of its own map.
                h.ApplyDefaults(state.ControlPoints, data.Beatmap.Difficulty);

                // ApplyDefaults resets what the mods did to the objects when the part was prepared: Hidden's fade in depends on each part's approach rate.
                if (hidden)
                    OsuModHidden.ApplyFadeInAdjustment(h);

                objects.Add(h);
            }

            data.AppliedShift = slot.Shift;
            return objects;
        }

        public IBeatmap CreateSeriesBeatmap(SeriesPartObjects first)
        {
            var beatmap = new OsuBeatmap { BeatmapInfo = first.Part.Beatmap.BeatmapInfo };
            AppendSeriesPart(beatmap, first);
            return beatmap;
        }

        public void AppendSeriesPart(IBeatmap beatmap, SeriesPartObjects part)
        {
            var composite = (OsuBeatmap)beatmap;
            composite.ControlPointInfo.Add(part.TimingSwitchTime, part.Timing);
            composite.HitObjects.AddRange(part.Objects.Cast<OsuHitObject>());
        }

        private record OsuSeriesPartData(SeriesPart Part, Beatmap<OsuHitObject> Beatmap, TimingControlPoint Timing) : ISeriesPartData
        {
            /// <summary>How far the part's objects have been moved from their own map's times.</summary>
            public double AppliedShift { get; set; }
        }

        /// <summary>
        /// When playback of a segment starts. With <see cref="SnapToBars"/>, that is a bar line (or half bar, or beat, for slow maps) of the map's own timing,
        /// at least <see cref="LeadIn"/> × 0.75 before the first object, so the music's pulse starts in phase with the notes. Otherwise it is <see cref="LeadIn"/> before.
        /// </summary>
        private double startTimeFor(ControlPointInfo timing, double firstObjectTime)
        {
            if (!SnapToBars)
                return firstObjectTime - LeadIn;

            var timingPoint = timing.TimingPointAt(firstObjectTime);
            double beatLength = timingPoint.BeatLength;
            double unit = beatLength * timingPoint.TimeSignature.Numerator;

            if (beatLength <= 0)
                return firstObjectTime - LeadIn;

            // Slow maps have very long bars: use half bars, then beats, to keep the lead-in short.
            while (unit > LeadIn && unit / 2 >= beatLength * 0.99)
                unit /= 2;

            double latest = firstObjectTime - LeadIn * 0.75;
            return timingPoint.Time + Math.Floor((latest - timingPoint.Time) / unit + 1e-6) * unit;
        }

        private static readonly ConditionalWeakTable<SkillsetProfile, PhraseGrid> grid_cache = new ConditionalWeakTable<SkillsetProfile, PhraseGrid>();
        private static readonly ConditionalWeakTable<SkillsetProfile, PhraseGrid> plain_grid_cache = new ConditionalWeakTable<SkillsetProfile, PhraseGrid>();

        private PhraseGrid gridOf(SkillsetProfile profile)
            => SnapToBars
                ? grid_cache.GetValue(profile, p => new PhraseGrid(p, p.Timing))
                : plain_grid_cache.GetValue(profile, p => new PhraseGrid(p, null));

        /// <summary>
        /// The times a map's segments can start and end at: its bar lines, or every second without timing. Made once per map.
        /// </summary>
        private class PhraseGrid
        {
            /// <summary>Bars are doubled, or halved, for the steps of the grid to be about this long (ms) at least, whatever the tempo.</summary>
            private const double minimum_step = 1_000;

            private const double maximum_step = 2_500;

            /// <summary>An object this close (ms) to an edge is on it.</summary>
            private const double leniency = 5;

            private readonly IReadOnlyList<NoteSpan> objects;

            /// <summary>The first object at or after each edge.</summary>
            private readonly int[] firstAt;

            /// <summary>The last object at or before each edge. A segment ends with the note on its last bar line, a downbeat.</summary>
            private readonly int[] lastAt;

            private readonly double[] dead;
            private readonly int[] breaks;

            /// <summary>In ms, in order.</summary>
            public IReadOnlyList<double> Edges { get; }

            public double LongestStep { get; }

            public PhraseGrid(SkillsetProfile profile, ControlPointInfo? timing)
            {
                objects = profile.Objects;
                Edges = objects.Count == 0 ? Array.Empty<double>() : edgesOf(objects[0].StartTime, objects[^1].StartTime, timing);
                LongestStep = Edges.Count < 2 ? 0 : Math.Min(maximum_step, Edges.Zip(Edges.Skip(1), (a, b) => b - a).Max());

                firstAt = new int[Edges.Count];
                lastAt = new int[Edges.Count];

                for (int e = 0, first = 0, last = -1; e < Edges.Count; e++)
                {
                    while (first < objects.Count && objects[first].StartTime < Edges[e] - leniency)
                        first++;

                    while (last + 1 < objects.Count && objects[last + 1].StartTime <= Edges[e] + leniency)
                        last++;

                    firstAt[e] = first;
                    lastAt[e] = last;
                }

                dead = new double[Math.Max(1, objects.Count)];
                breaks = new int[dead.Length];

                for (int i = 1; i < objects.Count; i++)
                {
                    double gap = objects[i].StartTime - objects[i - 1].EndTime;
                    dead[i] = dead[i - 1] + Math.Max(0, gap - DEAD_GAP);
                    breaks[i] = breaks[i - 1] + (gap >= BREAK_GAP ? 1 : 0);
                }
            }

            public (int First, int Last) ObjectsBetween(int from, int to) => (firstAt[from], lastAt[to]);

            /// <summary>How long (ms) nothing happens between two objects, over <see cref="DEAD_GAP"/> each time.</summary>
            public double DeadTime(int first, int last) => dead[last] - dead[first];

            public bool HasBreak(int first, int last) => breaks[last] > breaks[first];

            private static List<double> edgesOf(double start, double end, ControlPointInfo? timing)
            {
                var edges = new List<double>();
                var points = timing?.TimingPoints ?? (IReadOnlyList<TimingControlPoint>)Array.Empty<TimingControlPoint>();

                // The tempo of the first object, then each one until the next. (The first timing point goes for what is before it too.)
                int index = 0;
                while (index + 1 < points.Count && points[index + 1].Time <= start)
                    index++;

                double from = start;

                while (true)
                {
                    double until = index + 1 < points.Count ? Math.Min(points[index + 1].Time, end) : end;
                    double origin = start;
                    double step = minimum_step;

                    if (index < points.Count && points[index].BeatLength > 0)
                    {
                        origin = points[index].Time;
                        step = stepOf(points[index]);
                    }

                    // From the line at or before the first object to the line at or after the last one.
                    for (double line = origin + Math.Floor((from - origin) / step + 1e-6) * step; ; line += step)
                    {
                        bool isLast = until >= end;

                        if (isLast ? line >= until + step - 1e-3 : line >= until - 1e-3)
                            break;

                        // Tempo changes in the middle of a bar start a new one: lines too close to each other don't make a step. The new tempo's line stays.
                        if (edges.Count > 0 && line - edges[^1] < minimum_step / 2)
                        {
                            if (line <= edges[^1] || line != origin)
                                continue;

                            edges.RemoveAt(edges.Count - 1);
                        }

                        edges.Add(line);
                    }

                    if (until >= end)
                        return edges;

                    from = until;
                    index++;
                }
            }

            private static double stepOf(TimingControlPoint point)
            {
                double step = point.BeatLength * point.TimeSignature.Numerator;

                while (step < minimum_step)
                    step *= 2;

                // Slow maps have very long bars: half bars, then beats.
                while (step > maximum_step && step / 2 >= point.BeatLength * 0.99)
                    step /= 2;

                return step;
            }

            /// <summary>The difficulty per second of a skillset's notes in each step of the grid.</summary>
            public StepRates RatesOf(SkillsetSums sums)
            {
                double[] rates = new double[Math.Max(0, Edges.Count - 1)];

                for (int e = 0; e < rates.Length; e++)
                {
                    // (A note on an edge belongs to the step that starts there.)
                    int first = firstAt[e];
                    int last = firstAt[e + 1] - 1;
                    rates[e] = last < first ? 0 : sums.Difficulty(first, last) / ((Edges[e + 1] - Edges[e]) / 1000);
                }

                return new StepRates(Edges, rates);
            }
        }

        /// <summary>Prefix sums of a skillset's difficulty per second along the grid.</summary>
        private class StepRates
        {
            private readonly IReadOnlyList<double> edges;
            private readonly double[] sum;
            private readonly double[] squares;

            public StepRates(IReadOnlyList<double> edges, double[] rates)
            {
                this.edges = edges;
                sum = new double[rates.Length + 1];
                squares = new double[rates.Length + 1];

                for (int i = 0; i < rates.Length; i++)
                {
                    double length = edges[i + 1] - edges[i];
                    sum[i + 1] = sum[i] + rates[i] * length;
                    squares[i + 1] = squares[i] + rates[i] * rates[i] * length;
                }
            }

            /// <summary>
            /// The difficulty per second between two edges, less when it is uneven: the mean, times the mean over the root mean square (1 when every step is as hard,
            /// 0.7 when half of them have nothing). Ten hard seconds beat one very hard bar in ten seconds with as much in all.
            /// </summary>
            public double Sustained(int from, int to)
            {
                double length = edges[to] - edges[from];
                double mean = (sum[to] - sum[from]) / length;
                double square = (squares[to] - squares[from]) / length;
                return square > 1e-12 && mean > 0 ? mean * Math.Min(1, mean / Math.Sqrt(square)) : 0;
            }
        }

        /// <summary>
        /// Share (0 to 1) of the difficulty of a segment's notes (<see cref="SkillsetProfile.NoteDifficulties"/>) that is in the notes of its skillset:
        /// under <see cref="MapSegment.Purity"/>, its notes are the easy ones of the segment.
        /// </summary>
        public static double WeightedShareOf(SkillsetProfile profile, MapSegment segment)
        {
            int first = findFirst(profile.Objects, h => h.StartTime >= segment.FirstObjectTime - 0.5);
            int last = findLast(profile.Objects, h => h.EndTime <= segment.EndTime + 0.5);
            return first < 0 || last < first ? 0 : sumsOf(profile)[segment.Skillset].WeightedShare(first, last);
        }

        /// <summary>
        /// Prefix sums of a skillset's matching notes and their difficulties, to score any window in constant time.
        /// </summary>
        private class SkillsetSums
        {
            private readonly double[] difficulty;
            private readonly double[] matchingLoad;
            private readonly double[] load;
            private readonly int[] matching;
            private readonly IReadOnlyList<NoteSpan> objects;

            public SkillsetSums(SkillsetProfile profile, NotePattern patterns, IReadOnlyList<double> values)
            {
                objects = profile.Objects;

                difficulty = new double[objects.Count + 1];
                matching = new int[objects.Count + 1];
                matchingLoad = new double[objects.Count + 1];
                load = new double[objects.Count + 1];

                for (int i = 0; i < objects.Count; i++)
                {
                    bool matches = (profile.Patterns[i] & patterns) != 0;
                    difficulty[i + 1] = difficulty[i] + (matches ? values[i] : 0);
                    matching[i + 1] = matching[i] + (matches ? 1 : 0);
                    load[i + 1] = load[i] + profile.NoteDifficulties[i];
                    matchingLoad[i + 1] = matchingLoad[i] + (matches ? profile.NoteDifficulties[i] : 0);
                }
            }

            public int Matching(int first, int last) => matching[last + 1] - matching[first];

            public bool Matches(int index) => matching[index + 1] > matching[index];

            public double Purity(int first, int last) => (double)Matching(first, last) / (last - first + 1);

            /// <summary>Share of the difficulty of the notes that is in the matching ones (their count share when nothing has any difficulty).</summary>
            public double WeightedShare(int first, int last)
            {
                double total = load[last + 1] - load[first];
                return total > 1e-9 ? Math.Clamp((matchingLoad[last + 1] - matchingLoad[first]) / total, 0, 1) : Purity(first, last);
            }

            /// <summary>Difficulty of the matching notes.</summary>
            public double Difficulty(int first, int last) => difficulty[last + 1] - difficulty[first];

            /// <summary>
            /// How much of a part is the skillset: the lower of its share of the notes (<see cref="Purity"/>) and of the difficulty (<see cref="WeightedShare"/>).
            /// </summary>
            /// <remarks>
            /// OSU SR: the lower one rather than a mean: with a mean, a part with too few notes of the skillset gets in because they are hard, or one whose hard notes
            /// are something else because it has many easy ones of the skillset. A part has to be mostly the skillset both ways, and Purity (what is shown,
            /// and what the session asks of it) is never under the skillset's minimum.
            /// </remarks>
            public double Share(int first, int last) => Math.Min(Purity(first, last), WeightedShare(first, last));

            /// <summary>Difficulty of the matching notes per second, times their share.</summary>
            public double Score(int first, int last, double length)
            {
                // Divide by the full window length rather than the actual span, so that sparse windows don't get inflated scores.
                double seconds = Math.Max(length, objects[last].StartTime - objects[first].StartTime) / 1000;
                return Difficulty(first, last) / seconds * Share(first, last);
            }
        }

        /// <summary>
        /// Runs the regular osu!standard difficulty calculation, and keeps the skills and the processed objects afterwards.
        /// </summary>
        private class ProfilingDifficultyCalculator : OsuDifficultyCalculator
        {
            private Skill[] skills = Array.Empty<Skill>();
            private ObjectRecorder recorder = null!;
            private IBeatmap? playableBeatmap;

            public ProfilingDifficultyCalculator(IWorkingBeatmap beatmap)
                : base(new OsuRuleset().RulesetInfo, beatmap)
            {
            }

            protected override Skill[] CreateSkills(IBeatmap beatmap, Mod[] mods)
            {
                playableBeatmap = beatmap;
                recorder = new ObjectRecorder(mods);
                skills = base.CreateSkills(beatmap, mods);

                // The recorder is processed alongside the real skills, so it sees objects in exactly the order they do.
                return skills.Append(recorder).ToArray();
            }

            public SkillsetProfile CreateProfile(double starRating, IReadOnlyList<Mod> mods)
            {
                var objects = recorder.Objects;

                if (playableBeatmap == null || objects.Count == 0)
                    return new SkillsetProfile(Array.Empty<NoteSpan>(), Array.Empty<NotePattern>(), NoteValues.EMPTY, new ControlPointInfo(), starRating) { Beatmap = playableBeatmap, Mods = mods };

                var aim = skills.OfType<Aim>().Single(a => a.IncludeSliders).GetObjectDifficulties();
                var aimNoSliders = skills.OfType<Aim>().Single(a => !a.IncludeSliders).GetObjectDifficulties();
                var reading = skills.OfType<Reading>().Single().GetObjectDifficulties();

                var notes = PatternClassifier.Classify(playableBeatmap, objects);

                var values = new NoteValues
                {
                    Snap = floats(recorder.Snap),
                    Flow = floats(recorder.Flow),
                    Agility = floats(recorder.Agility),
                    Rhythm = floats(recorder.Rhythm),
                    Speed = floats(recorder.Speed),
                    Sliders = floats(aim.Select((a, i) => Math.Max(0, a - aimNoSliders[i]))),
                    Reading = floats(reading),
                };

                return new SkillsetProfile(objects.Select(o => new NoteSpan(o.BaseObject.StartTime, o.BaseObject.GetEndTime())).ToArray(), notes.Select(n => n.Pattern).ToArray(), values,
                    playableBeatmap.ControlPointInfo, starRating)
                {
                    Notes = notes,
                    Beatmap = playableBeatmap,
                    Mods = mods,
                };

                static float[] floats(IEnumerable<double> values) => values.Select(v => (float)v).ToArray();
            }
        }

        /// <summary>
        /// Keeps every processed object, and the raw values of the evaluators that the aim and speed skills combine,
        /// so each skillset can use the one that fits it.
        /// </summary>
        private class ObjectRecorder : Skill
        {
            public readonly List<DifficultyHitObject> Objects = new List<DifficultyHitObject>();
            public readonly List<double> Snap = new List<double>();
            public readonly List<double> Flow = new List<double>();
            public readonly List<double> Agility = new List<double>();
            public readonly List<double> Rhythm = new List<double>();

            /// <summary>Tapping difficulty of each note, as the skill has it but without strains (see <see cref="NoteValues.Speed"/>).</summary>
            public readonly List<double> Speed = new List<double>();

            public ObjectRecorder(Mod[] mods)
                : base(mods)
            {
            }

            protected override double ProcessInternal(DifficultyHitObject current)
            {
                Objects.Add(current);

                // Same multipliers as the aim skill, so the values are on the scale lazer uses.
                double snap = SnapAimEvaluator.EvaluateDifficultyOf(current, true) * 70.9;
                double flow = FlowAimEvaluator.EvaluateDifficultyOf(current, true) * 242.0;
                double agility = AgilityEvaluator.EvaluateDifficultyOf(current) * 2.35;
                double rhythm = RhythmEvaluator.EvaluateDifficultyOf(current);

                Snap.Add(snap);
                Flow.Add(flow);
                Agility.Add(agility);
                Rhythm.Add(rhythm);

                Speed.Add(NoteValues.Finite(SpeedEvaluator.EvaluateDifficultyOf(current) * rhythm * 1.16));
                return 0;
            }

            public override double DifficultyValue() => 0;
        }
    }
}
