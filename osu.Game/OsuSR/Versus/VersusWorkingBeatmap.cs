// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System.IO;
using osu.Framework.Audio;
using osu.Framework.Audio.Track;
using osu.Framework.Graphics.Textures;
using osu.Framework.IO.Stores;
using osu.Framework.Platform;
using osu.Game.Beatmaps;
using osu.Game.Beatmaps.Formats;
using osu.Game.IO;
using osu.Game.Rulesets;
using osu.Game.Skinning;

namespace osu.Game.OsuSR.Versus
{
    /// <summary>
    /// A beatmap received from the opponent (see <see cref="VersusMapTransfer"/>): only its .osu file and its audio, kept apart from the player's library.
    /// </summary>
    public class VersusWorkingBeatmap : WorkingBeatmap
    {
        private readonly IBeatmap beatmap;
        private readonly string directory;
        private readonly string audioFile;
        private readonly AudioManager audio;

        private VersusWorkingBeatmap(IBeatmap beatmap, string directory, string audioFile, AudioManager audio)
            : base(beatmap.BeatmapInfo, audio)
        {
            this.beatmap = beatmap;
            this.directory = directory;
            this.audioFile = audioFile;
            this.audio = audio;
        }

        /// <summary>Reads a received map from its folder (see <see cref="VersusMapTransfer.TryGetReceived"/>). Null if it can't be read.</summary>
        public static VersusWorkingBeatmap? TryCreate(string directory, string hash, RulesetInfo osuRuleset, AudioManager audio)
        {
            try
            {
                using var stream = File.OpenRead(Path.Combine(directory, VersusMapTransfer.OSU_FILE));
                using var reader = new LineBufferedReader(stream);
                var decoded = Decoder.GetDecoder<Beatmap>(reader).Decode(reader);

                decoded.BeatmapInfo.Ruleset = osuRuleset;
                decoded.BeatmapInfo.MD5Hash = hash;
                decoded.BeatmapInfo.UpdateStatisticsFromBeatmap(decoded);

                // The audio is stored under a fixed name (the name in the .osu file is the opponent's).
                return new VersusWorkingBeatmap(decoded, directory, VersusMapTransfer.AUDIO_FILE, audio);
            }
            catch
            {
                return null;
            }
        }

        protected override IBeatmap GetBeatmap() => beatmap;

        public override Texture GetBackground() => null!;

        protected override Track GetBeatmapTrack()
        {
            try
            {
                return audio.GetTrackStore(new StorageBackedResourceStore(new NativeStorage(directory))).Get(audioFile);
            }
            catch
            {
                return null!;
            }
        }

        protected internal override ISkin GetSkin() => null!;

        public override Stream GetStream(string storagePath)
        {
            string path = Path.Combine(directory, Path.GetFileName(storagePath));
            return File.Exists(path) ? File.OpenRead(path) : null!;
        }
    }
}
