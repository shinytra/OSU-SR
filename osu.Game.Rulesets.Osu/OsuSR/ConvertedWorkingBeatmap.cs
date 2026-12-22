// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System.Collections.Generic;
using System.IO;
using System.Threading;
using osu.Framework.Audio.Track;
using osu.Framework.Graphics.Textures;
using osu.Game.Beatmaps;
using osu.Game.Rulesets.Mods;
using osu.Game.Rulesets.Osu.Objects;
using osu.Game.Skinning;
using osu.Game.Storyboards;

namespace osu.Game.Rulesets.Osu.OsuSR
{
    /// <summary>
    /// OSU SR: some of the hit objects of a map that is already converted, as a map to calculate the difficulty of. Rating the parts of a map (dozens for each, which is most of indexing)
    /// would otherwise convert the whole of it for each of them (slider paths, stacking, mods), to then keep a few seconds of it.
    /// Meant for difficulty calculation on one thread: the hit objects are shared.
    /// </summary>
    internal class ConvertedWorkingBeatmap : IWorkingBeatmap
    {
        private readonly IWorkingBeatmap working;
        private readonly Beatmap<OsuHitObject> converted;
        private readonly List<OsuHitObject> objects;

        /// <param name="working">The map.</param>
        /// <param name="converted">The map converted for osu!standard, with the mods it is rated with applied.</param>
        /// <param name="objects">The hit objects of <paramref name="converted"/> to rate, in order.</param>
        public ConvertedWorkingBeatmap(IWorkingBeatmap working, Beatmap<OsuHitObject> converted, List<OsuHitObject> objects)
        {
            this.working = working;
            this.converted = converted;
            this.objects = objects;
        }

        public IBeatmap GetPlayableBeatmap(IRulesetInfo ruleset, IReadOnlyList<Mod>? mods = null) => GetPlayableBeatmap(ruleset, mods ?? System.Array.Empty<Mod>(), CancellationToken.None);

        // (The mods are already applied.)
        public IBeatmap GetPlayableBeatmap(IRulesetInfo ruleset, IReadOnlyList<Mod> mods, CancellationToken cancellationToken)
        {
            var copy = converted.Clone();
            copy.HitObjects = objects;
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
