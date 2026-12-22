// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.


using System;
using System.Collections.Generic;
using System.Linq;
using osu.Game.Beatmaps;
using osu.Game.Beatmaps.ControlPoints;
using osu.Game.Rulesets.Difficulty.Skills;
using osu.Game.Rulesets.Mods;
using osu.Game.Rulesets.Objects;
using osu.Game.Rulesets.Osu.Difficulty;
using osu.Game.Rulesets.Osu.Difficulty.Skills;

namespace osu.Game.Rulesets.Osu.OsuSR
{
    /// <summary>
    /// Runs the regular osu!standard difficulty calculation, and keeps the skills and the processed objects afterwards.
    /// </summary>
    internal class ProfilingDifficultyCalculator : OsuDifficultyCalculator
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
}
