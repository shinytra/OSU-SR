// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.


using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using osu.Game.Beatmaps;
using osu.Game.Beatmaps.ControlPoints;
using osu.Game.OsuSR;

namespace osu.Game.Rulesets.Osu.OsuSR
{
    public partial class SkillsetSegmentFinder
    {
        /// <summary>
        /// The best segments of a skillset: every stretch between two edges of the map's grid (bar lines, see <see cref="PhraseGrid"/>) that is long enough, not too long,
        /// accepted and without a break, by sustained difficulty (see <see cref="StepRates.Sustained"/>) and length. The best one, then the best one away from it, and so on.
        /// </summary>
        /// <remarks>
        /// OSU SR: this used to try windows of 10, 15 and 20 s from every note, then cut their edges and move them to the bars. What is scored and accepted is now exactly
        /// what is found: nothing moves an edge afterwards.
        /// </remarks>
        private IReadOnlyList<FoundSection> search(SkillsetProfile profile, Skillset skillset, SkillsetSums own, (double Minimum, double Maximum) length, int maxSegments,
                                                 Func<int, int, bool> accepts, bool isLong, bool isMixed)
        {
            var objects = profile.Objects;

            // Most maps have nothing at all of some skillsets.
            if (own.Matching(0, objects.Count - 1) < MinimumMatchingObjects)
                return Array.Empty<FoundSection>();

            // Only the regular sections are counted.
            var funnel = isLong || isMixed ? null : Funnel;
            funnel?.Add(skillset, FunnelStage.Notes, own.Matching(0, objects.Count - 1));

            var grid = gridOf(profile);
            var candidates = new List<(int From, int To, double Sustained, double Score)>();
            var rates = grid.RatesOf(own);
            bool notesOnly = Tuning.NotesOnly(skillset);
            double minimumOfBest = Tuning.MinimumOfBest(skillset);

            if (grid.Edges.Count < 2)
                return Array.Empty<FoundSection>();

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

                    if (last < first || own.Matching(first, last) < MinimumMatchingObjects)
                        continue;

                    bool longEnough = objects[last].StartTime - objects[first].StartTime >= shortest;
                    funnel?.Add(skillset, windowOf(profile, skillset, own, first, last, longEnough, grid.HasBreak(first, last)));

                    if (!longEnough)
                        continue;

                    if (grid.HasBreak(first, last) || !accepts(first, last))
                        continue;

                    double sustained = sustainedOf(grid, rates, from, to);
                    candidates.Add((from, to, sustained, scoreOf(grid, own, notesOnly, sustained, from, to)));
                }
            }

            var picked = new List<FoundSection>();
            double best = 0;

            // (Two stretches can have the same objects, or the same score in a map that repeats itself: the first one of the map.)
            foreach (var (from, to, sustained, score) in candidates.OrderByDescending(c => c.Score).ThenBy(c => grid.ObjectsBetween(c.From, c.To)))
            {
                if (picked.Count >= maxSegments)
                    break;

                if (picked.Count == 0)
                    best = sustained;
                else if (sustained < best * minimumOfBest)
                    continue;

                var (first, last) = grid.ObjectsBetween(from, to);

                if (picked.Any(p => tooClose(p.Segment, startOf(profile, first), objects[last].EndTime)))
                    continue;

                picked.Add(new FoundSection(createSegment(profile, skillset, from, to, score, isLong, isMixed), from, to));
            }

            // (The loop above may stop before it has seen them all.)
            funnel?.Add(skillset, FunnelStage.NearBest, candidates.Count(c => c.Sustained >= best * minimumOfBest));
            funnel?.Add(skillset, FunnelStage.Picked, picked.Count);

            return picked;
        }

        /// <summary>A stretch for the <see cref="Funnel"/>: every rule is checked, those of <see cref="regularTest"/> one by one.</summary>
        private FunnelWindow windowOf(SkillsetProfile profile, Skillset skillset, SkillsetSums own, int first, int last, bool longEnough, bool hasBreak)
        {
            double minimumPurity = minimumPurityFor(skillset);
            double count = own.Purity(first, last);
            double difficulty = own.WeightedShare(first, last);
            double jumps = sumsOf(profile)[Skillset.Jumps].Purity(first, last);

            var broken = FunnelRules.None;

            if (!longEnough)
                broken |= FunnelRules.Length;
            if (count < minimumPurity)
                broken |= FunnelRules.CountShare;
            if (!Tuning.NotesOnly(skillset) && difficulty < minimumPurity)
                broken |= FunnelRules.DifficultyShare;
            if (!SectionFit.IsRegular(skillset, minimumPurity, jumps, minimumPurity, Tuning.AltMaximumJumpShare))
                broken |= FunnelRules.JumpLimit;
            if (hasBreak)
                broken |= FunnelRules.Break;

            return new FunnelWindow(profile.Objects[first].StartTime, profile.Objects[last].StartTime, count, difficulty, jumps, broken);
        }

        /// <summary>A segment, with the edges of the map's grid (see <see cref="PhraseGrid"/>) it goes from and to.</summary>
        private record FoundSection(MapSegment Segment, int From, int To);

        /// <summary>Whether a segment is over, or within <see cref="MinimumGap"/> of, what goes from a time to another.</summary>
        private bool tooClose(MapSegment segment, double start, double end) => start < segment.EndTime + MinimumGap && segment.StartTime < end + MinimumGap;

        private static double sustainedOf(PhraseGrid grid, StepRates rates, int from, int to)
        {
            var (first, last) = grid.ObjectsBetween(from, to);
            return rates.Sustained(from, to) * (1 - grid.DeadTime(first, last) / (grid.Edges[to] - grid.Edges[from]));
        }

        private static double scoreOf(PhraseGrid grid, SkillsetSums own, bool notesOnly, double sustained, int from, int to)
        {
            var (first, last) = grid.ObjectsBetween(from, to);
            return sustained * own.Share(first, last, notesOnly) * Math.Pow((grid.Edges[to] - grid.Edges[from]) / 20_000, LENGTH_EXPONENT);
        }

        private double startOf(SkillsetProfile profile, int first) => Math.Max(0, startTimeFor(profile.Timing, profile.Objects[first].StartTime));

        private MapSegment createSegment(SkillsetProfile profile, Skillset skillset, int from, int to, double score, bool isLong, bool isMixed)
        {
            var sums = sumsOf(profile);
            var grid = gridOf(profile);
            var (first, last) = grid.ObjectsBetween(from, to);

            var scores = sums.ToDictionary(p => p.Key, p => p.Value.Score(first, last, grid.Edges[to] - grid.Edges[from]));
            scores[skillset] = score;

            return new MapSegment
            {
                Skillset = skillset,
                StartTime = startOf(profile, first),
                FirstObjectTime = profile.Objects[first].StartTime,
                EndTime = profile.Objects[last].EndTime,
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
            => MinimumPurity ?? Tuning.MinimumShare(skillset);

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

        /// <summary>
        /// OSU SR: what the player asks of a skillset over its own minimum share: the played range keeps at least that share of the skillset (or what the part has, if it has less).
        /// </summary>
        public IReadOnlyDictionary<Skillset, double> PlayedMinimumShares { get; set; } = new Dictionary<Skillset, double>();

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

            // What is played must still be mostly the skillset that was asked for (see SectionFit.PlayedMinimumShare).
            // OSU SR: a part played for another skillset than the one it was found for (its dominant one) may be less pure than that skillset's own parts:
            // it must not get less pure than it is.
            double current = own.Purity(first, last);
            double floor = Math.Min(segment.Long ? longMinimumPurity : minimumPurityFor(segment.Skillset), current);
            double minimumPurity = SectionFit.PlayedMinimumShare(segment, current, floor, ExtensionMaxMarginLoss, ExtensionMaxPurityLoss,
                Math.Max(PlayedMinimumShare, PlayedMinimumShares.GetValueOrDefault(segment.Skillset))); // OSU SR: the player's setting

            // OSU SR: nor may what is added be so much harder than the part that the skillset is no longer what is hard in it.
            double minimumWeighted = segment.Mixed ? 0 : Math.Min(floor, own.WeightedShare(first, last));

            // The skillsets that can't become a real part of the segment: extending must not add a skillset the player may not have picked.
            var foreign = SkillsetCombinations.LABEL_SKILLSETS.Where(l => !segment.Labels.Contains(l) && sums[l].Purity(first, last) < SignificantShare).ToList();

            // What a combo needs must stay: every label of a mixed segment keeps a real share.
            var kept = segment.Mixed ? segment.Labels.Where(l => sums[l].Purity(first, last) >= SignificantShare).ToList() : new List<Skillset>();

            // The whole part that is played must still be mostly the skillset, not only its drop: extending stops where it would stop being so.
            // OSU SR: an alt part doesn't take in jumps (no more than it has, when it already has more than an alt part may).
            double maximumJumps = segment.Skillset == Skillset.Alt && !segment.Mixed
                ? Math.Max(Tuning.AltMaximumJumpShare, sums[Skillset.Jumps].Purity(first, last))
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
    }
}
