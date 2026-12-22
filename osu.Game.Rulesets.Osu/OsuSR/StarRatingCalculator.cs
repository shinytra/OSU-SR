// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System.Linq;
using osu.Game.Beatmaps;
using osu.Game.Rulesets.Difficulty;
using osu.Game.Rulesets.Difficulty.Skills;
using osu.Game.Rulesets.Mods;
using osu.Game.Rulesets.Osu.Difficulty;
using osu.Game.Rulesets.Osu.Difficulty.Skills;

namespace osu.Game.Rulesets.Osu.OsuSR
{
    /// <summary>
    /// OSU SR: the regular osu!standard difficulty calculation, but for its star rating only, which is all that indexing needs:
    /// the other attributes (for pp: legacy score, counts of difficult notes…) are left at zero, and what only they need isn't calculated.
    /// </summary>
    internal class StarRatingCalculator : OsuDifficultyCalculator
    {
        // (Making one takes reflection, and there are dozens of calculations per map.)
        private static readonly RulesetInfo osu_ruleset = new OsuRuleset().RulesetInfo;

        public StarRatingCalculator(IWorkingBeatmap beatmap)
            : base(osu_ruleset, beatmap)
        {
        }

        // Aim without sliders is only compared with aim with them, for pp.
        protected override Skill[] CreateSkills(IBeatmap beatmap, Mod[] mods) => CreateEverySkill(beatmap, mods).Where(s => s is not Aim { IncludeSliders: false }).ToArray();

        protected Skill[] CreateEverySkill(IBeatmap beatmap, Mod[] mods) => base.CreateSkills(beatmap, mods);

        protected override DifficultyAttributes CreateDifficultyAttributes(IBeatmap beatmap, Mod[] mods, Skill[] skills)
            => new OsuDifficultyAttributes { Mods = mods, StarRating = beatmap.HitObjects.Count == 0 ? 0 : CalculateStarRatingOnly(skills) };
    }
}
