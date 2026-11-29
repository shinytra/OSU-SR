// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using osu.Framework.Audio.Track;
using osu.Framework.Graphics.Textures;
using osu.Framework.Lists;
using osu.Game.Beatmaps;
using osu.Game.Beatmaps.Timing;
using osu.Game.Rulesets.Mods;
using osu.Game.Rulesets.Objects;
using osu.Game.Rulesets.Osu.Objects;
using osu.Game.Skinning;
using osu.Game.Storyboards;

namespace osu.Game.Rulesets.Osu.OsuSR
{
    /// <summary>
    /// OSU SR: a working beatmap whose playable beatmap is already made. Rating many parts of one map (what indexing does) would otherwise
    /// convert the whole map for each of them (slider paths, stacking, mods), to then keep a few seconds of it.
    /// Here the converted map is made once, and each request only cuts its part (<see cref="OsuModSegment"/>, <see cref="SkillsetSegmentFinder.KeepObjectsMod"/>) out of a copy of it.
    /// Meant for difficulty calculation on one thread: the hit objects are shared between the copies.
    /// </summary>
    internal class ConvertedWorkingBeatmap : IWorkingBeatmap
    {
        private readonly IWorkingBeatmap working;
        private readonly IBeatmap converted;
        private readonly Mod[] baseMods;

        /// <param name="working">The map the playable beatmap is of.</param>
        /// <param name="converted">The map converted for osu!standard with <paramref name="mods"/> applied (and nothing else).</param>
        /// <param name="mods">The mods <paramref name="converted"/> was made with.</param>
        public ConvertedWorkingBeatmap(IWorkingBeatmap working, IBeatmap converted, IEnumerable<Mod> mods)
        {
            this.working = working;
            this.converted = converted;
            baseMods = mods.ToArray();
        }

        private static bool isCutting(Mod mod) => mod is OsuModSegment || mod is SkillsetSegmentFinder.KeepObjectsMod;

        public IBeatmap GetPlayableBeatmap(IRulesetInfo ruleset, IReadOnlyList<Mod>? mods = null)
            => GetPlayableBeatmap(ruleset, mods ?? System.Array.Empty<Mod>(), CancellationToken.None);

        public IBeatmap GetPlayableBeatmap(IRulesetInfo ruleset, IReadOnlyList<Mod> mods, CancellationToken cancellationToken)
        {
            mods ??= System.Array.Empty<Mod>();

            // Anything else than the mods the map was converted with, plus cuts: converted the regular way.
            if (!(converted is Beatmap<OsuHitObject> osu) || !mods.Where(m => !isCutting(m)).SequenceEqual(baseMods))
                return working.GetPlayableBeatmap(ruleset, mods, cancellationToken);

            var copy = osu.Clone();
            copy.Breaks = new SortedList<BreakPeriod>(Comparer<BreakPeriod>.Default);

            foreach (var b in osu.Breaks)
                copy.Breaks.Add(b);

            foreach (var mod in mods.OfType<IApplicableToBeatmap>().Where(m => isCutting((Mod)m)))
                mod.ApplyToBeatmap(copy);

            return copy;
        }

        IBeatmapInfo IWorkingBeatmap.BeatmapInfo => working.BeatmapInfo;
        bool IWorkingBeatmap.BeatmapLoaded => working.BeatmapLoaded;
        bool IWorkingBeatmap.TrackLoaded => working.TrackLoaded;
        IBeatmap IWorkingBeatmap.Beatmap => working.Beatmap;
        Texture IWorkingBeatmap.GetBackground() => working.GetBackground();
        Texture IWorkingBeatmap.GetPanelBackground() => working.GetPanelBackground();
        Waveform IWorkingBeatmap.Waveform => working.Waveform;
        Storyboard IWorkingBeatmap.Storyboard => working.Storyboard;
        ISkin IWorkingBeatmap.Skin => working.Skin;
        Track IWorkingBeatmap.Track => working.Track;
        Track IWorkingBeatmap.LoadTrack() => working.LoadTrack();
        Stream IWorkingBeatmap.GetStream(string storagePath) => working.GetStream(storagePath);
        void IWorkingBeatmap.BeginAsyncLoad() => working.BeginAsyncLoad();
        void IWorkingBeatmap.CancelAsyncLoad() => working.CancelAsyncLoad();
        void IWorkingBeatmap.PrepareTrackForPreview(bool looping, double? offsetFromPreviewPoint) => working.PrepareTrackForPreview(looping, offsetFromPreviewPoint);
    }
}
