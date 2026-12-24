// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.Collections.Generic;
using osu.Game.OsuSR;

namespace osu.Game.Rulesets.Osu.OsuSR
{
    /// <summary>What the finder asks of a regular section of a skillset, in order.</summary>
    public enum FunnelStage
    {
        /// <summary>Notes of the skillset in the map, when it has enough of them for a section (<see cref="SkillsetSegmentFinder.MinimumMatchingObjects"/>).</summary>
        Notes,

        /// <summary>Stretches of the grid of a section's length with enough notes of the skillset.</summary>
        Matching,

        /// <summary>...whose notes go on for (about) that length.</summary>
        LongEnough,

        /// <summary>...with the skillset's minimum share of the notes.</summary>
        CountShare,

        /// <summary>...and of the difficulty (unless <see cref="FinderTuning.NotesOnly"/>).</summary>
        DifficultyShare,

        /// <summary>...and, for alt, few enough jumps.</summary>
        JumpLimit,

        /// <summary>...and no break: the ones the finder picks from.</summary>
        NoBreak,

        /// <summary>...and not much easier than the best one (<see cref="SkillsetSegmentFinder.MINIMUM_OF_BEST"/>).</summary>
        NearBest,

        /// <summary>The sections picked, away from each other, as many as a skillset can have in a map.</summary>
        Picked,

        /// <summary>The sections kept once all the skillsets of the map share its few sections (see <see cref="SkillsetSegmentFinder.SelectSegments"/>), those found for another skillset included.</summary>
        Selected,
    }

    /// <summary>The rules a stretch can break.</summary>
    [Flags]
    public enum FunnelRules
    {
        None = 0,
        Length = 1 << 0,
        CountShare = 1 << 1,
        DifficultyShare = 1 << 2,
        JumpLimit = 1 << 3,
        Break = 1 << 4,
    }

    /// <summary>
    /// Counts, for one map, how far the stretches of each skillset get on the way to being a regular section, to see which rule leaves a skillset without any.
    /// For the measuring bench: the finder fills it when it is given one (<see cref="SkillsetSegmentFinder.Funnel"/>). Not thread safe.
    /// </summary>
    public class FinderFunnel
    {
        private static readonly FunnelRules[] rules_in_order = { FunnelRules.Length, FunnelRules.CountShare, FunnelRules.DifficultyShare, FunnelRules.JumpLimit, FunnelRules.Break };

        private readonly Dictionary<(Skillset, FunnelStage), int> counts = new Dictionary<(Skillset, FunnelStage), int>();
        private readonly Dictionary<(Skillset, FunnelRules), int> broken = new Dictionary<(Skillset, FunnelRules), int>();
        private readonly Dictionary<Skillset, FunnelWindow> closest = new Dictionary<Skillset, FunnelWindow>();

        /// <summary>The highest shares (of the notes, and the lower one of notes and difficulty) of long enough stretches without a break, by their jumps (in <see cref="JUMP_STEP"/>s, rounded up).</summary>
        private readonly Dictionary<(Skillset, int), (double Count, double Lower)> highest = new Dictionary<(Skillset, int), (double, double)>();

        /// <summary>What the jump limits of <see cref="HighestShare"/> are multiples of.</summary>
        public const double JUMP_STEP = 0.05;

        /// <summary>How many stretches (notes for <see cref="FunnelStage.Notes"/>, sections for the last two) got to a stage.</summary>
        public int Count(Skillset skillset, FunnelStage stage) => counts.GetValueOrDefault((skillset, stage));

        /// <summary>How many stretches with enough notes break these rules, and no other: what giving up on them would let in.</summary>
        public int CountBreaking(Skillset skillset, FunnelRules rules) => broken.GetValueOrDefault((skillset, rules));

        /// <summary>The stretch that got the furthest, the closest to the next stage among those that got as far (see <see cref="FunnelWindow.Stage"/>).</summary>
        public FunnelWindow? Closest(Skillset skillset) => closest.GetValueOrDefault(skillset);

        /// <summary>
        /// The highest share of a skillset among the long enough stretches without a break that have at most some jumps: a floor up to that finds something in the map.
        /// 0 when there is no such stretch.
        /// </summary>
        /// <param name="skillset">The skillset.</param>
        /// <param name="maximumJumpShare">The jump limit, a multiple of <see cref="JUMP_STEP"/>.</param>
        /// <param name="notesOnly">The share of the notes alone, or the lower of that and of the difficulty (see <see cref="FinderTuning.NotesOnly"/>).</param>
        public double HighestShare(Skillset skillset, double maximumJumpShare, bool notesOnly)
        {
            double share = 0;

            foreach (var ((s, jumps), (count, lower)) in highest)
            {
                if (s == skillset && jumps <= (int)Math.Round(maximumJumpShare / JUMP_STEP))
                    share = Math.Max(share, notesOnly ? count : lower);
            }

            return share;
        }

        internal void Add(Skillset skillset, FunnelStage stage, int count) => counts[(skillset, stage)] = Count(skillset, stage) + count;

        internal void Add(Skillset skillset, FunnelWindow window)
        {
            broken[(skillset, window.Broken)] = CountBreaking(skillset, window.Broken) + 1;

            if ((window.Broken & (FunnelRules.Length | FunnelRules.Break)) == 0)
            {
                var key = (skillset, (int)Math.Ceiling(window.JumpShare / JUMP_STEP - 1e-9));
                var (count, lower) = highest.GetValueOrDefault(key);
                highest[key] = (Math.Max(count, window.CountShare), Math.Max(lower, Math.Min(window.CountShare, window.DifficultyShare)));
            }

            for (var stage = FunnelStage.Matching; stage <= window.Stage; stage++)
                Add(skillset, stage, 1);

            if (Closest(skillset) is not FunnelWindow best || window.Stage > best.Stage || (window.Stage == best.Stage && closeness(window) > closeness(best)))
                closest[skillset] = window;
        }

        /// <summary>The last stage a stretch that breaks some rules gets to.</summary>
        internal static FunnelStage StageOf(FunnelRules broken)
        {
            var stage = FunnelStage.Matching;

            foreach (var rule in rules_in_order)
            {
                if ((broken & rule) != 0)
                    break;

                stage++;
            }

            return stage;
        }

        /// <summary>How close a stretch is to meeting the first rule it breaks.</summary>
        private static double closeness(FunnelWindow window) => window.Stage switch
        {
            FunnelStage.CountShare => window.DifficultyShare,
            FunnelStage.DifficultyShare => -window.JumpShare,
            _ => window.CountShare,
        };
    }

    /// <summary>A stretch of a map, as the finder saw it for a skillset.</summary>
    /// <param name="Start">When its first note is (ms).</param>
    /// <param name="End">When its last note is (ms).</param>
    /// <param name="CountShare">The skillset's share of the notes.</param>
    /// <param name="DifficultyShare">The skillset's share of the difficulty of the notes.</param>
    /// <param name="JumpShare">The jumps' share of the notes.</param>
    /// <param name="Broken">The rules it breaks.</param>
    public record FunnelWindow(double Start, double End, double CountShare, double DifficultyShare, double JumpShare, FunnelRules Broken)
    {
        /// <summary>The last stage it got to.</summary>
        public FunnelStage Stage => FinderFunnel.StageOf(Broken);
    }
}
