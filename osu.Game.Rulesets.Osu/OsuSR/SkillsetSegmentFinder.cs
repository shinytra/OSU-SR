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
    /// A segment then scores, for a skillset, the difficulty of its matching notes per second (from the lazer evaluator that fits the skillset),
    /// times how much of it is the skillset: the share of its notes that match, or of its difficulty when that is lower.
    /// Segments that don't have enough of it are skipped, so a very hard mixed part doesn't win every skillset.
    /// Besides those, streams have long segments (the "long" option) and every skillset has mixed segments, for the combo mode
    /// (see <see cref="MapSegment.Long"/>, <see cref="MapSegment.Mixed"/>).
    /// </remarks>
    public class SkillsetSegmentFinder : ISkillsetSegmentFinder
    {
        /// <summary>Candidate lengths (ms) of a segment's hit object window. The best scoring one wins.</summary>
        public IReadOnlyList<double> SegmentLengths { get; init; } = new[] { 10_000.0, 15_000, 20_000 };

        /// <summary>Candidate lengths (ms) of the long streams segments (the endurance option of <see cref="Skillset.Streams"/>).</summary>
        public IReadOnlyList<double> LongSegmentLengths { get; init; } = new[] { 20_000.0, 30_000 };

        /// <summary>Minimum share of a long streams segment's notes that are in streams of <see cref="PatternClassifier.DEATHSTREAM_LENGTH"/>+ notes.</summary>
        public const double LONG_MINIMUM_PURITY = 0.65;

        /// <summary>How many mixed segments (for the combo mode) are kept per skillset and map, on top of the regular ones.</summary>
        public int MaximumMixedSegments { get; init; } = 2;

        /// <summary>How long (ms) playback starts before the first object of a segment.</summary>
        public double LeadIn { get; init; } = 2_000;

        /// <summary>Minimum gap (ms) between two segments picked from the same map.</summary>
        public double MinimumGap { get; init; } = 2_000;

        /// <summary>Whether segment edges move to the nearest bar lines, so segments start and end with the music's phrases.</summary>
        public bool SnapToBars { get; init; } = true;

        /// <summary>How far (ms) an edge may move when snapping to a bar line.</summary>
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
            => FindAllSegments(Analyse(beatmap, null, cancellationToken), skillset, SkillsetCombinations.SegmentsPerMap(skillset, maxSegments));

        public IReadOnlyDictionary<Skillset, IReadOnlyList<MapSegment>> FindSegments(IWorkingBeatmap beatmap, IEnumerable<Skillset> skillsets, int maxSegments,
                                                                                     CancellationToken cancellationToken = default)
        {
            var profile = Analyse(beatmap, null, cancellationToken);

            return skillsets.Distinct()
                            .Select(s => (Skillset: s, Segments: FindAllSegments(profile, s, SkillsetCombinations.SegmentsPerMap(s, maxSegments))))
                            .Where(r => r.Segments.Count > 0)
                            .ToDictionary(r => r.Skillset, r => r.Segments);
        }

        public double CalculateStarRating(IWorkingBeatmap beatmap, MapSegment segment, CancellationToken cancellationToken = default)
        {
            // OSU SR: the same rating as the index's (see SectionRater), which needs the whole map analysed.
            var profile = Analyse(beatmap, null, cancellationToken);
            return new SectionRater(this, profile, beatmap, segment, cancellationToken).Whole;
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

        /// <summary>Rates one part of a map, whole or some of its notes only, on the scale of whole maps (see <see cref="SectionDifficultyCalculator"/>).</summary>
        private class SectionRater
        {
            private readonly SkillsetSegmentFinder finder;
            private readonly IWorkingBeatmap working;
            private readonly MapSegment segment;
            private readonly CancellationToken cancellationToken;
            private double? alone;

            /// <summary>The star rating of the part, with every note.</summary>
            public double Whole { get; }

            public SectionRater(SkillsetSegmentFinder finder, SkillsetProfile profile, IWorkingBeatmap beatmap, MapSegment segment, CancellationToken cancellationToken)
            {
                this.finder = finder;
                this.segment = segment;
                this.cancellationToken = cancellationToken;

                // OSU SR: every rating would convert the whole map again (slider paths, stacking, mods) just to throw almost all of it away,
                // which is most of the time indexing takes. The map is converted once, by the analysis: the ratings cut their part out of that.
                working = profile.Beatmap == null ? beatmap : new ConvertedWorkingBeatmap(beatmap, profile.Beatmap, finder.AnalysisMods);

                double rate = ModUtils.CalculateRateWithMods(finder.AnalysisMods);
                double historyStart = Math.Max(0, segment.FirstObjectTime - rating_history * rate);

                double length = Math.Max(MINIMUM_RATED_LENGTH, (segment.EndTime - segment.FirstObjectTime) / rate);
                double sustain = Math.Min(SUSTAINED_LENGTH, profile.PlayedLength / rate) / length;

                var calculator = new SectionDifficultyCalculator(working, segment.FirstObjectTime, sustain);
                var cut = new OsuModSegment { FirstObjectTime = { Value = historyStart }, EndTime = { Value = segment.EndTime } };
                Whole = BoundToMap(calculator.Calculate(finder.AnalysisMods.Append(cut), cancellationToken).StarRating, profile.StarRating);
            }

            /// <summary>
            /// The star rating of the notes of the part at these times alone, on the scale of <see cref="Whole"/>: how they compare with the whole part,
            /// both rated as a map of their own. (Not as if they went on: a few notes of a skillset would count as much as a part full of them,
            /// and most skillsets of a part would come out equal.)
            /// </summary>
            public double Only(HashSet<double> times)
            {
                double all = alone ??= rateAlone(null);
                return all > 0 ? rateAlone(times) * Whole / all : 0;
            }

            private double rateAlone(HashSet<double>? only)
            {
                var calculator = new OsuDifficultyCalculator(new OsuRuleset().RulesetInfo, working);
                var cut = finder.AnalysisMods.Append(finder.CreateSegmentMod(segment));

                if (only == null)
                    return calculator.Calculate(cut, cancellationToken).StarRating;

                var keep = KeepObjectsMod.Create(only, out var registration);

                using (registration)
                    return calculator.Calculate(cut.Append(keep), cancellationToken).StarRating;
            }
        }

        public SkillsetWeights Weights { get; set; } = new SkillsetWeights();

        /// <summary>Time spent analysing maps and rating segments, in stopwatch ticks, all threads together (to see where indexing spends its time).</summary>
        public static long AnalyseTicks;

        public static long RefineTicks;

        public (double Analysing, double Rating) TimeSpent => ((double)Interlocked.Read(ref AnalyseTicks) / Stopwatch.Frequency, (double)Interlocked.Read(ref RefineTicks) / Stopwatch.Frequency);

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

            return refineSegments(Analyse(beatmap, null, cancellationToken), beatmap, segments, cancellationToken);
        }

        public IReadOnlyDictionary<Skillset, IReadOnlyList<MapSegment>> FindRefinedSegments(IWorkingBeatmap beatmap, IReadOnlyCollection<Skillset> skillsets, int maxSegments,
                                                                                            CancellationToken cancellationToken = default)
        {
            var profile = Analyse(beatmap, null, cancellationToken);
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

            var result = segments.Select(segment =>
            {
                if (!done.TryGetValue((segment.FirstObjectTime, segment.EndTime), out var refined))
                    done[(segment.FirstObjectTime, segment.EndTime)] = refined = refine(segment);

                return segment with { Labels = refined.Labels, LabelStars = refined.LabelStars, StarRating = refined.StarRating };
            }).ToList();

            Interlocked.Add(ref RefineTicks, Stopwatch.GetTimestamp() - refineStart);
            return result;

            MapSegment refine(MapSegment segment)
            {
                int first = findFirst(objects, h => h.StartTime >= segment.FirstObjectTime - 0.5);
                int last = findLast(objects, h => h.GetEndTime() <= segment.EndTime + 0.5);

                var rater = new SectionRater(this, profile, beatmap, segment, cancellationToken);

                if (first < 0 || last < first)
                    return segment with { StarRating = rater.Whole };

                var candidates = SkillsetCombinations.LABEL_SKILLSETS.Where(l => sums[l].Purity(first, last) >= SignificantShare).ToList();

                // Reading skillsets are rated too when a combo could use them (tech + reading...), but they never become labels.
                var rated = candidates.Concat(reading_skillsets.Where(r => sums[r].Purity(first, last) >= SkillsetCombinations.COMBO_MIN_SHARE)).ToList();

                // OSU SR: each note is kept with the one before it. Lazer rates a note by the move into it (distance, rhythm, angle from the previous one):
                // without the previous note, a jump after a stream is rated as a jump from the note before the stream, and a rhythm change or a spacing
                // against the rhythm loses what it changes from. Rating the notes alone made the skillsets of a few notes among others (tech: 1.6★ in a 6.4★ map) collapse.
                HashSet<double> timesOf(IEnumerable<Skillset> skillsets)
                {
                    var patterns = skillsets.Aggregate(NotePattern.None, (all, s) => all | PatternsFor(s));
                    var times = new HashSet<double>();

                    for (int i = first; i <= last; i++)
                    {
                        if ((profile.Notes[i].Pattern & patterns) == 0)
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
                var rawStars = rated.ToDictionary(l => l, l => sums[l].Purity(first, last) >= 0.999 ? rater.Whole : rater.Only(timesOf(new[] { l })));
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

        private static int findFirst(IReadOnlyList<HitObject> list, Func<HitObject, bool> match)
        {
            for (int i = 0; i < list.Count; i++)
            {
                if (match(list[i]))
                    return i;
            }

            return -1;
        }

        private static int findLast(IReadOnlyList<HitObject> list, Func<HitObject, bool> match)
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
        /// Labels every note and computes its difficulty for every skillset.
        /// </summary>
        public SkillsetProfile Analyse(IWorkingBeatmap beatmap, IEnumerable<Mod>? mods = null, CancellationToken cancellationToken = default)
        {
            long start = Stopwatch.GetTimestamp();
            var calculator = new ProfilingDifficultyCalculator(beatmap);
            double stars = calculator.Calculate(mods ?? AnalysisMods, cancellationToken).StarRating;
            var profile = calculator.CreateProfile() with { StarRating = stars };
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

            // (The property skillsets are what all of their part's notes make together: their edges aren't cut.)
            double? trimFloor = SkillsetCombinations.PROPERTY_SKILLSETS.Contains(skillset) ? null : minimumPurity;

            return search(profile, skillset, own, SegmentLengths, maxSegments, accepts, false, false, trimFloor);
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

            return search(profile, Skillset.Streams, own, LongSegmentLengths, maxSegments, (first, last) => own.Share(first, last) >= minimumPurity, true, false, minimumPurity);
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

            return search(profile, skillset, own, SegmentLengths, maxSegments, mixed, false, true, null);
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
        /// A part's edges are trimmed (see <see cref="trimEdges"/>) down to this share of the shortest candidate length, no shorter:
        /// 8 s of a 10 s window. Shorter parts are lengthened when played (with their build-up, see <see cref="ExtendSegment"/>).
        /// </summary>
        public const double MINIMUM_TRIMMED_SHARE = 0.8;

        // OSU SR: trimFloor is the skillset's minimum purity, to trim edges that are below it (see trimEdges), or null to keep the window's edges (mixed parts).
        private IReadOnlyList<MapSegment> search(SkillsetProfile profile, Skillset skillset, SkillsetSums own, IReadOnlyList<double> lengths, int maxSegments,
                                                 Func<int, int, bool> accepts, bool isLong, bool isMixed, double? trimFloor)
        {
            var objects = profile.Objects;
            var sums = sumsOf(profile);
            var candidates = new List<(int First, int Last, double Length, double Score)>();

            foreach (double length in lengths)
            {
                int last = 0;

                for (int first = 0; first < objects.Count; first++)
                {
                    last = Math.Max(last, first);

                    while (last + 1 < objects.Count && objects[last + 1].StartTime - objects[first].StartTime <= length)
                        last++;

                    if (own.Matching(first, last) < MinimumMatchingObjects || !accepts(first, last))
                        continue;

                    // Slightly favour longer windows, so a long pure part isn't cut into its densest 10 seconds.
                    double score = own.Score(first, last, length) * Math.Pow(length / 20_000, 0.3);
                    candidates.Add((first, last, length, score));
                }
            }

            var picked = new List<MapSegment>();

            foreach (var (first, last, length, score) in candidates.OrderByDescending(c => c.Score))
            {
                if (picked.Count >= maxSegments)
                    break;

                var segment = createSegment(first, last, length, score);

                if (picked.Any(p => segment.StartTime < p.EndTime + MinimumGap && p.StartTime < segment.EndTime + MinimumGap))
                    continue;

                picked.Add(segment);
            }

            return picked;

            MapSegment createSegment(int first, int last, double length, double score)
            {
                var scores = sums.ToDictionary(p => p.Key, p => p.Value.Score(first, last, length));
                scores[skillset] = score;

                // OSU SR: the window is cut around the skillset's notes (a burst part starts and ends with bursts), then snapped to the bars as far as it stays pure enough.
                // Its purity is the one of what is played: it used to be the window's, before snapping added notes around it.
                if (trimFloor is double floor)
                    (first, last) = trimEdges(own, first, last, floor, lengths.Min() * MINIMUM_TRIMMED_SHARE);

                if (SnapToBars && profile.Beatmap != null)
                    (first, last) = snapToBars(profile, first, last, accepts);

                return new MapSegment
                {
                    Skillset = skillset,
                    StartTime = Math.Max(0, startTimeFor(profile.Beatmap, objects[first].StartTime)),
                    FirstObjectTime = objects[first].StartTime,
                    EndTime = objects[last].GetEndTime(),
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
            var profile = Analyse(beatmap, null, cancellationToken);
            var objects = profile.Objects;

            int first = findFirst(objects, h => h.StartTime >= segment.FirstObjectTime - 0.5);
            int last = findLast(objects, h => h.GetEndTime() <= segment.EndTime + 0.5);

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

            while (last + 1 < objects.Count && canJoin(objects[last], objects[last + 1]) && objects[last + 1].GetEndTime() - segment.EndTime <= postDrop && pureEnough(first, last + 1))
                last++;

            var playable = profile.Beatmap ?? beatmap.GetPlayableBeatmap(new OsuRuleset().RulesetInfo, Array.Empty<Mod>(), cancellationToken);

            if (SnapToBars)
            {
                const double leniency = 5;
                double barStart = Math.Max(barLine(playable, objects[first].StartTime, false), objects[first].StartTime - MaximumSnap);

                while (first > 0 && canJoin(objects[first - 1], objects[first]) && objects[first - 1].StartTime >= barStart - leniency && pureEnough(first - 1, last))
                    first--;

                double barEnd = Math.Min(barLine(playable, objects[last].GetEndTime(), true), objects[last].GetEndTime() + MaximumSnap);

                while (last + 1 < objects.Count && canJoin(objects[last], objects[last + 1]) && objects[last + 1].StartTime <= barEnd + leniency && pureEnough(first, last + 1))
                    last++;
            }

            return segment with
            {
                StartTime = Math.Max(0, startTimeFor(playable, objects[first].StartTime)),
                FirstObjectTime = objects[first].StartTime,
                EndTime = objects[last].GetEndTime(),
                ObjectCount = last - first + 1,
                Purity = sums[segment.Skillset].Purity(first, last),
                // OSU SR: a skillset that was rated and left out of the labels (too easy next to the hardest one) doesn't come back with the build-up.
                Labels = SkillsetCombinations.LABEL_SKILLSETS.Where(l => sums[l].Purity(first, last) >= SignificantShare
                                                                         && (segment.Labels.Contains(l) || segment.LabelStars?.ContainsKey(l) != true)).ToArray(),
                Shares = sharesOf(sums, first, last),
            };

            static bool canJoin(HitObject before, HitObject after) => after.StartTime - before.GetEndTime() < BREAK_GAP;
        }
        private static double barLine(IBeatmap beatmap, double time, bool next)
        {
            var timingPoint = beatmap.ControlPointInfo.TimingPointAt(time);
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
        private double startTimeFor(IBeatmap? beatmap, double firstObjectTime)
        {
            if (!SnapToBars || beatmap == null)
                return firstObjectTime - LeadIn;

            var timingPoint = beatmap.ControlPointInfo.TimingPointAt(firstObjectTime);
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

        /// <summary>
        /// Cuts the edges of a window that hold little of its skillset: notes that don't match it, then, while that leaves at least <paramref name="minimumLength"/> ms
        /// and the window's matching notes, edge blocks (a run of matching notes and the non-matching ones after it, towards the inside) whose own share is under
        /// <paramref name="floor"/>. A lone burst at the edge of a part of bursts, after seconds of jumps, goes; a part as pure all along stays as it is.
        /// </summary>
        private (int First, int Last) trimEdges(SkillsetSums own, int first, int last, double floor, double minimumLength)
        {
            var objects = own.Objects;
            bool changed = true;

            while (changed)
            {
                changed = false;

                while (first < last && !own.Matches(first) && longEnough(first + 1, last))
                {
                    first++;
                    changed = true;
                }

                while (last > first && !own.Matches(last) && longEnough(first, last - 1))
                {
                    last--;
                    changed = true;
                }

                // The leading block: matching notes, then the non-matching ones up to the next matching note.
                int blockEnd = first;
                while (blockEnd < last && own.Matches(blockEnd))
                    blockEnd++;
                while (blockEnd < last && !own.Matches(blockEnd))
                    blockEnd++;

                if (blockEnd < last && own.Purity(first, blockEnd - 1) < floor && keeps(blockEnd, last))
                {
                    first = blockEnd;
                    changed = true;
                }

                int blockStart = last;
                while (blockStart > first && own.Matches(blockStart))
                    blockStart--;
                while (blockStart > first && !own.Matches(blockStart))
                    blockStart--;

                if (blockStart > first && own.Purity(blockStart + 1, last) < floor && keeps(first, blockStart))
                {
                    last = blockStart;
                    changed = true;
                }
            }

            return (first, last);

            bool longEnough(int from, int to) => objects[to].GetEndTime() - objects[from].StartTime >= minimumLength;

            bool keeps(int from, int to) => longEnough(from, to) && own.Matching(from, to) >= MinimumMatchingObjects;
        }

        /// <summary>
        /// Moves the first object back to the start of its bar, and the last object forward to the next bar line (included, so the segment ends on a downbeat),
        /// one object at a time while the part is still accepted.
        /// </summary>
        private (int First, int Last) snapToBars(SkillsetProfile profile, int first, int last, Func<int, int, bool> accepts)
        {
            const double leniency = 5;
            var objects = profile.Objects;
            var controlPoints = profile.Beatmap!.ControlPointInfo;

            double firstStart = objects[first].StartTime;
            double barStart = Math.Max(barLine(firstStart, false), firstStart - MaximumSnap);

            while (first > 0 && objects[first - 1].StartTime >= barStart - leniency && accepts(first - 1, last))
                first--;

            double lastEnd = objects[last].GetEndTime();
            double barEnd = Math.Min(barLine(lastEnd, true), lastEnd + MaximumSnap);

            while (last + 1 < objects.Count && objects[last + 1].StartTime <= barEnd + leniency && accepts(first, last + 1))
                last++;

            return (first, last);

            double barLine(double time, bool next)
            {
                var timingPoint = controlPoints.TimingPointAt(time);
                double barLength = timingPoint.BeatLength * timingPoint.TimeSignature.Numerator;

                if (barLength <= 0)
                    return time;

                double bars = (time - timingPoint.Time) / barLength;
                double index = next ? Math.Ceiling(bars - 1e-6) : Math.Floor(bars + 1e-6);
                return timingPoint.Time + index * barLength;
            }
        }

        /// <summary>
        /// Share (0 to 1) of the difficulty of a segment's notes (<see cref="SkillsetProfile.NoteDifficulties"/>) that is in the notes of its skillset:
        /// under <see cref="MapSegment.Purity"/>, its notes are the easy ones of the segment.
        /// </summary>
        public static double WeightedShareOf(SkillsetProfile profile, MapSegment segment)
        {
            int first = findFirst(profile.Objects, h => h.StartTime >= segment.FirstObjectTime - 0.5);
            int last = findLast(profile.Objects, h => h.GetEndTime() <= segment.EndTime + 0.5);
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
            private readonly IReadOnlyList<HitObject> objects;

            public IReadOnlyList<HitObject> Objects => objects;

            public SkillsetSums(SkillsetProfile profile, NotePattern patterns, IReadOnlyList<double> values)
            {
                objects = profile.Objects;

                difficulty = new double[objects.Count + 1];
                matching = new int[objects.Count + 1];
                matchingLoad = new double[objects.Count + 1];
                load = new double[objects.Count + 1];

                for (int i = 0; i < objects.Count; i++)
                {
                    bool matches = (profile.Notes[i].Pattern & patterns) != 0;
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
                return (difficulty[last + 1] - difficulty[first]) / seconds * Share(first, last);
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

            public SkillsetProfile CreateProfile()
            {
                var objects = recorder.Objects;

                if (playableBeatmap == null || objects.Count == 0)
                {
                    var empty = Enum.GetValues<Skillset>().ToDictionary(s => s, _ => (IReadOnlyList<double>)Array.Empty<double>());
                    return new SkillsetProfile(Array.Empty<HitObject>(), empty, Array.Empty<NoteFeatures>(), playableBeatmap);
                }

                var aim = skills.OfType<Aim>().Single(a => a.IncludeSliders).GetObjectDifficulties();
                var aimNoSliders = skills.OfType<Aim>().Single(a => !a.IncludeSliders).GetObjectDifficulties();
                var speed = skills.OfType<Speed>().Single().GetObjectDifficulties();
                var reading = skills.OfType<Reading>().Single().GetObjectDifficulties();

                var notes = PatternClassifier.Classify(playableBeatmap, objects);

                double[] snapOrFlow = recorder.Snap.Select((snap, i) => Math.Max(snap, recorder.Flow[i])).ToArray();

                return new SkillsetProfile(objects.Select(o => o.BaseObject).ToArray(), new Dictionary<Skillset, IReadOnlyList<double>>
                {
                    // Jumps are snaps, and wide moves at any angle when slow: the harder of the two evaluators.
                    [Skillset.Jumps] = snapOrFlow,
                    [Skillset.Streams] = speed,
                    [Skillset.SpacedStreams] = recorder.Agility,
                    [Skillset.Bursts] = speed,
                    // Alt is tapping, and flowing aim at that speed.
                    [Skillset.Alt] = speed.Select((s, i) => s + recorder.Flow[i]).ToArray(),
                    [Skillset.FingerControl] = speed.Select((s, i) => s * recorder.Rhythm[i]).ToArray(),
                    [Skillset.Tech] = aim.Select((a, i) => a * recorder.Rhythm[i]).ToArray(),
                    [Skillset.Sliders] = aim.Select((a, i) => Math.Max(0, a - aimNoSliders[i])).ToArray(),
                    // Low AR is chosen by how hard it is to read, not by how hard its notes are.
                    [Skillset.LowAr] = reading,
                    [Skillset.Reading] = reading,
                }, notes, playableBeatmap) { NoteDifficulties = recorder.Overall };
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
            public readonly List<double> Overall = new List<double>();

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

                // The whole note, whatever its skillset: aimed the easier way (snapped or flowed, as the aim skill has it), plus tapped. Without the strains,
                // which would give an easy note the difficulty of the hard ones before it.
                double aim = Math.Min(DiffUtils.Norm(1.2, snap, agility), flow) * 1.12;
                double speed = SpeedEvaluator.EvaluateDifficultyOf(current) * rhythm * 1.16;
                Overall.Add(DiffUtils.Norm(1.1, finite(aim), finite(speed)));
                return 0;
            }

            public override double DifficultyValue() => 0;

            private static double finite(double value) => double.IsFinite(value) && value > 0 ? value : 0;
        }
    }

    /// <summary>
    /// Per-object data of a beatmap for every <see cref="Skillset"/>.
    /// <see cref="Difficulties"/>[skillset][i] is the difficulty of <see cref="Objects"/>[i] for that skillset, and <see cref="Notes"/>[i] its patterns.
    /// </summary>
    /// <remarks>The first hit object of a map has no difficulty value, so it is not included.</remarks>
    public record SkillsetProfile(
        IReadOnlyList<HitObject> Objects,
        IReadOnlyDictionary<Skillset, IReadOnlyList<double>> Difficulties,
        IReadOnlyList<NoteFeatures> Notes,
        IBeatmap? Beatmap)
    {
        /// <summary>
        /// How hard each of <see cref="Objects"/> is, whatever its skillset (aim and tapping together): the one scale on which notes of different skillsets compare.
        /// </summary>
        public IReadOnlyList<double> NoteDifficulties { get; init; } = Array.Empty<double>();

        /// <summary>Star rating of the whole map, with the mods it was analysed with.</summary>
        public double StarRating { get; init; }

        /// <summary>How long (ms, map time) the map has notes to play, breaks left out.</summary>
        public double PlayedLength { get; } = Objects.Zip(Objects.Skip(1), (a, b) => b.StartTime - a.StartTime).Where(gap => gap < SkillsetSegmentFinder.BREAK_GAP).Sum();
    }
}
