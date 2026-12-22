// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.Collections.Generic;
using System.Linq;
using osu.Game.OsuSR;

namespace osu.Game.Rulesets.Osu.OsuSR
{
    public partial class SkillsetSegmentFinder
    {
        /// <summary>How many different sections of a map are kept, see <see cref="SkillsetCombinations.MAX_SECTIONS_PER_MAP"/>.</summary>
        public int MaximumSections { get; init; } = SkillsetCombinations.MAX_SECTIONS_PER_MAP;

        /// <summary>
        /// A section kept for a skillset is kept for the other skillsets it is a section of too, when it scores at least this share of their best one in the map:
        /// they don't need another one then.
        /// </summary>
        /// <remarks>OSU SR: about 0.75 of the stars (they go with the square root of the difficulty).</remarks>
        public const double SHARED_MINIMUM_SCORE = 0.6;

        /// <summary>
        /// No section is reserved for a skillset whose best one is, all its notes together, less than this share as difficult per second as the hardest section of the map:
        /// half of the stars, about. It can still be kept if there is room.
        /// </summary>
        public const double RESERVED_MINIMUM_DIFFICULTY = 0.25;

        /// <summary>Two sections that share more than this much of the shorter one are the same passage of the map: only one is kept, unless a skillset would be left without any.</summary>
        public const double SAME_PASSAGE_OVERLAP = 0.5;

        /// <summary>What a section is kept for: a skillset, or long streams (an option of streams, with sections of its own).</summary>
        private readonly record struct Purpose(Skillset Skillset, bool Long);

        // (A long streams section comes before the regular ones: it mostly is one too, while the opposite is rare.)
        private static readonly Purpose[] purposes = SkillsetCombinations.RAREST_FIRST
                                                                         .SelectMany(s => s == Skillset.Streams ? new[] { new Purpose(s, true), new Purpose(s, false) } : new[] { new Purpose(s, false) })
                                                                         .ToArray();

        /// <summary>
        /// The segments of a map for every skillset, in at most <see cref="MaximumSections"/> different sections, all skillsets together.
        /// </summary>
        /// <remarks>
        /// From what <see cref="FindAllSegments"/> finds for each skillset:
        /// <list type="number">
        /// <item>each skillset gets a section, from the rarest to the most common (<see cref="SkillsetCombinations.RAREST_FIRST"/>), while there is room,
        /// unless a section kept already does for it (<see cref="SHARED_MINIMUM_SCORE"/>) or it has nothing but easy ones (<see cref="RESERVED_MINIMUM_DIFFICULTY"/>);</item>
        /// <item>what is left goes to the best of the others, each compared with the best one of its own skillset, as the scores of two skillsets can't be:
        /// first the good ones of the skillsets that hardly any map has (<see cref="SkillsetCombinations.RAREST_SKILLSETS"/>), then the good ones of the others,
        /// then the rest and the mixed ones;</item>
        /// <item>each section is then listed for every skillset it is a section of.</item>
        /// </list>
        /// Always for every skillset, and the ones asked for are taken from the result: what is kept of a map can't depend on what was asked for first.
        /// </remarks>
        public IReadOnlyDictionary<Skillset, IReadOnlyList<MapSegment>> SelectSegments(SkillsetProfile profile, int maxSegments = 3)
        {
            var found = SkillsetCombinations.RAREST_FIRST.ToDictionary(s => s, s => findAll(profile, s, SkillsetCombinations.SegmentsPerMap(s, maxSegments)));
            var all = SkillsetCombinations.RAREST_FIRST.SelectMany(s => found[s]).ToList();
            var kept = new List<FoundSection>();
            int maximumSections = Tuning.MaximumSections ?? MaximumSections;

            if (all.Count == 0)
                return found.ToDictionary(p => p.Key, p => segmentsOf(p.Value));

            var grid = gridOf(profile);
            var anySums = sumsOf(profile)[Skillset.Jumps];
            double hardest = all.Max(difficultyOf);

            // The sections of each purpose, and its best score. (Mixed ones are only for combos: no skillset needs one.)
            var own = purposes.ToDictionary(p => p, p => found[p.Skillset].Where(f => !f.Segment.Mixed && f.Segment.Long == p.Long).ToList());
            var rates = purposes.Where(p => own[p].Count > 0).ToDictionary(p => p, p => grid.RatesOf(sumsFor(p)));

            foreach (var purpose in purposes)
            {
                if (kept.Count >= maximumSections)
                    break;

                if (own[purpose].Count == 0 || kept.Any(k => shared(k, purpose) != null))
                    continue;

                double best = own[purpose][0].Segment.Score;
                var section = own[purpose].FirstOrDefault(f => f.Segment.Score >= best * SHARED_MINIMUM_SCORE && !kept.Any(k => samePassage(k, f))) ?? own[purpose][0];

                if (difficultyOf(section) >= hardest * Tuning.ReservedMinimumDifficulty(purpose.Skillset))
                    kept.Add(section);
            }

            // (OrderBy keeps the order of what is equal: the rarest skillset first.)
            foreach (var section in all.OrderBy(turnOf).ThenByDescending(relativeScore))
            {
                if (kept.Count >= maximumSections)
                    break;

                if (!kept.Any(k => samePassage(k, section)))
                    kept.Add(section);
            }

            var selected = found.ToDictionary(p => p.Key, p => listOf(p.Key, p.Value, maxSegments));

            if (Funnel != null)
            {
                foreach (var (skillset, segments) in selected)
                    Funnel.Add(skillset, FunnelStage.Selected, segments.Count(s => !s.Mixed && !s.Long));
            }

            return selected;

            IReadOnlyList<MapSegment> listOf(Skillset skillset, IReadOnlyList<FoundSection> sections, int common)
            {
                var list = sections.Where(f => kept.Any(k => k.Segment.IsSameSection(f.Segment))).Select(f => f.Segment).ToList();

                foreach (var purpose in purposes.Where(p => p.Skillset == skillset))
                {
                    foreach (var segment in kept.Select(k => shared(k, purpose)).OfType<MapSegment>().OrderByDescending(s => s.Score))
                    {
                        // As when they are found: a limited number per skillset, away from each other.
                        var others = list.Where(s => !s.Mixed && s.Long == purpose.Long).ToList();

                        if (others.Count < SkillsetCombinations.SegmentsPerMap(skillset, common) && !others.Any(o => tooClose(o, segment.StartTime, segment.EndTime)))
                        {
                            // It is a real section of the skillset: no need to have it as a mixed one too.
                            list.RemoveAll(s => s.Mixed && s.IsSameSection(segment));
                            list.Add(segment);
                        }
                    }
                }

                // The regular ones, the long ones, then the mixed ones, hardest first.
                return list.OrderBy(s => s.Mixed).ThenBy(s => s.Long).ThenByDescending(s => s.Score).ToArray();
            }

            // A section as one of another purpose, or null if it isn't a (good enough) one.
            MapSegment? shared(FoundSection section, Purpose purpose)
            {
                // (Nothing of its own: no stretch of the map is one, so this one isn't.)
                if (own[purpose].Count == 0)
                    return null;

                var (first, last) = grid.ObjectsBetween(section.From, section.To);
                var length = purpose.Long ? LongSegmentLength : SegmentLength;
                double span = grid.Edges[section.To] - grid.Edges[section.From];
                var sums = sumsFor(purpose);

                if (span > length.Maximum + 1 || (purpose.Long && span < length.Minimum - 1) || sums.Matching(first, last) < MinimumMatchingObjects)
                    return null;

                if (!(purpose.Long ? longTest(profile) : regularTest(profile, purpose.Skillset))(first, last))
                    return null;

                double score = scoreOf(grid, sums, Tuning.NotesOnly(purpose.Skillset), sustainedOf(grid, rates[purpose], section.From, section.To), section.From, section.To);

                return score >= own[purpose][0].Segment.Score * SHARED_MINIMUM_SCORE
                    ? createSegment(profile, purpose.Skillset, section.From, section.To, score, purpose.Long, false)
                    : null;
            }

            SkillsetSums sumsFor(Purpose purpose) => purpose.Long ? longSumsOf(profile) : sumsOf(profile)[purpose.Skillset];

            // When a section gets its chance at the room that is left.
            int turnOf(FoundSection section)
            {
                if (section.Segment.Mixed || relativeScore(section) < SHARED_MINIMUM_SCORE)
                    return 2;

                return SkillsetCombinations.RAREST_SKILLSETS.Contains(section.Segment.Skillset) ? 0 : 1;
            }

            // How good a section is next to the best one of its skillset in the map. A mixed one has less of the skillset than a section of it needs: it counts for as much less.
            double relativeScore(FoundSection section)
            {
                var segment = section.Segment;
                double best = found[segment.Skillset].Where(f => f.Segment.Long == segment.Long).Max(f => f.Segment.Score);
                double relative = best > 0 ? segment.Score / best : 0;
                return segment.Mixed ? relative * Math.Min(1, segment.Purity / minimumPurityFor(segment.Skillset)) : relative;
            }

            // The difficulty of all the notes of a section, per second.
            double difficultyOf(FoundSection section)
            {
                var (first, last) = grid.ObjectsBetween(section.From, section.To);
                return anySums.Load(first, last) / (grid.Edges[section.To] - grid.Edges[section.From]);
            }

            static bool samePassage(FoundSection a, FoundSection b)
            {
                double overlap = Math.Min(a.Segment.EndTime, b.Segment.EndTime) - Math.Max(a.Segment.FirstObjectTime, b.Segment.FirstObjectTime);
                double shorter = Math.Min(a.Segment.EndTime - a.Segment.FirstObjectTime, b.Segment.EndTime - b.Segment.FirstObjectTime);
                return overlap > shorter * SAME_PASSAGE_OVERLAP;
            }
        }
    }
}
