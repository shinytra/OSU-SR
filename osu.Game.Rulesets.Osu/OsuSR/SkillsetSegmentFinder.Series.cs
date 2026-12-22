// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.


using System.Collections.Generic;
using System.Linq;
using System.Threading;
using osu.Game.Beatmaps;
using osu.Game.Beatmaps.ControlPoints;
using osu.Game.OsuSR;
using osu.Game.Rulesets.Objects;
using osu.Game.Rulesets.Osu.Beatmaps;
using osu.Game.Rulesets.Osu.Mods;
using osu.Game.Rulesets.Osu.Objects;

namespace osu.Game.Rulesets.Osu.OsuSR
{
    public partial class SkillsetSegmentFinder
    {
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
    }
}
