// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.


using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using osu.Game.Beatmaps;
using osu.Game.OsuSR;
using osu.Game.Rulesets.Objects;
using osu.Game.Rulesets.Osu.Objects;
using osu.Game.Utils;

namespace osu.Game.Rulesets.Osu.OsuSR
{
    public partial class SkillsetSegmentFinder
    {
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

            private Beatmap<OsuHitObject>? converted;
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
            private Beatmap<OsuHitObject> playable
            {
                get
                {
                    if (converted != null)
                        return converted;

                    if (profile.Beatmap == null)
                        loadMap(beatmap);

                    return converted = (Beatmap<OsuHitObject>)(profile.Beatmap ?? beatmap.GetPlayableBeatmap(new OsuRuleset().RulesetInfo, profile.Mods, cancellationToken));
                }
            }

            /// <summary>The objects that are in a part of the map from start to end, like <see cref="OsuModSegment"/> (which has no negative times).</summary>
            private List<OsuHitObject> cut(double start, double end)
            {
                start = Math.Max(0, start);
                end = Math.Max(0, end);

                var objects = new List<OsuHitObject>();

                foreach (var h in playable.HitObjects)
                {
                    // (The start time is checked against the end too because it is known, while a slider's end time is calculated.)
                    if (h.StartTime >= start && h.StartTime <= end && h.GetEndTime() <= end)
                        objects.Add(h);
                }

                return objects;
            }

            private IWorkingBeatmap only(List<OsuHitObject> objects) => new ConvertedWorkingBeatmap(beatmap, playable, objects);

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

                /// <summary>The notes of the part, and the selections of them that were rated: skillsets often have the very same notes (all of them, or streams and spaced streams).</summary>
                private List<OsuHitObject>? objects;

                private readonly List<(List<OsuHitObject> Objects, double Stars)> rated = new List<(List<OsuHitObject>, double)>();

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
                    double all = alone ??= map.calculate(rating.Alone, () => rateAlone(notes), stars => rating.Alone = stars);

                    if (all <= 0)
                        return 0;

                    double? kept = rating.Only.TryGetValue(skillset, out double known) ? known : null;
                    return map.calculate(kept, () => rateOnly(timesOf(), all), stars => rating.Only[skillset] = stars) * Whole / all;
                }

                private double rateWhole()
                {
                    double rate = ModUtils.CalculateRateWithMods(map.profile.Mods);
                    double historyStart = Math.Max(0, segment.FirstObjectTime - rating_history * rate);

                    double length = Math.Max(MINIMUM_RATED_LENGTH, (segment.EndTime - segment.FirstObjectTime) / rate);
                    double sustain = Math.Min(SUSTAINED_LENGTH, map.profile.PlayedLength / rate) / length;

                    var calculator = new SectionDifficultyCalculator(map.only(map.cut(historyStart, segment.EndTime)), segment.FirstObjectTime, sustain);
                    return calculator.Calculate(map.profile.Mods, map.cancellationToken).StarRating;
                }

                private List<OsuHitObject> notes => objects ??= map.cut(segment.FirstObjectTime, segment.EndTime);

                /// <param name="times">When the notes to rate start.</param>
                /// <param name="all">What all the notes of the part are rated.</param>
                private double rateOnly(HashSet<double> times, double all)
                {
                    var selected = notes.Where(h => times.Contains(h.StartTime)).ToList();

                    if (selected.Count == notes.Count)
                        return all;

                    foreach (var (other, stars) in rated)
                    {
                        if (other.SequenceEqual(selected))
                            return stars;
                    }

                    double result = rateAlone(selected);
                    rated.Add((selected, result));
                    return result;
                }

                private double rateAlone(List<OsuHitObject> selected)
                    => new StarRatingCalculator(map.only(selected)).Calculate(map.profile.Mods, map.cancellationToken).StarRating;
            }
        }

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
            // (Chosen before anything is rated, which is what takes time.)
            var selected = SelectSegments(profile, maxSegments);
            var found = skillsets.Distinct().ToDictionary(s => s, s => selected[s]);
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
                var retained = SectionFit.HardestLabels(candidates, weighted);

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
        /// Share (0 to 1) of the difficulty of a segment's notes (<see cref="SkillsetProfile.NoteDifficulties"/>) that is in the notes of its skillset:
        /// under <see cref="MapSegment.Purity"/>, its notes are the easy ones of the segment.
        /// </summary>
        public static double WeightedShareOf(SkillsetProfile profile, MapSegment segment)
        {
            int first = findFirst(profile.Objects, h => h.StartTime >= segment.FirstObjectTime - 0.5);
            int last = findLast(profile.Objects, h => h.EndTime <= segment.EndTime + 0.5);
            return first < 0 || last < first ? 0 : sumsOf(profile)[segment.Skillset].WeightedShare(first, last);
        }
    }
}
