// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using osu.Framework.Logging;
using osu.Framework.Platform;

namespace osu.Game.OsuSR
{
    /// <summary>
    /// Remembers the segments found in each map, kept between sessions, so a map is only analysed once
    /// (until its content, the detection itself changes).
    /// Analysing a map takes a while, which is what made finding the next part of a series slow.
    /// </summary>
    public class SegmentCache
    {
        /// <summary>Changes whenever the detection changes, which makes everything saved before it obsolete.</summary>
        /// <remarks>
        /// OSU SR: for changes to how sections are chosen and labelled only: the maps are not analysed again for it, what that needs is kept in the <see cref="AnalysisCache"/>.
        /// When it is the analysis or the ratings that change, one of its versions has to change as well.
        /// 6: new skillset list (no flow aim, high AR, stamina or mixed skillsets; bursts apart from alt), long and mixed segments, shares per skillset.
        /// 7: more segments per map for the scarce skillsets (see <see cref="SkillsetCombinations.SegmentsPerMap"/>).
        /// 8: tech, low AR and reading detected and rated again (whole-part star rating, looser triggers), skillsets' notes rated with the move into them.
        /// 9: the star rating of a part is always the whole part's (not only the notes of its skillsets).
        /// 10: finger control only on varied rhythms (triplets, syncopation, rhythm changes among 3+ gaps), never on wide jumps or in bursts, more of its parts per map;
        /// alt without jumps (snaps and 3+ radii moves at alt speed are jumps and break alt runs, alt parts have at most a fifth of jumps);
        /// higher minimum purities, edges cut around the skillset's notes, purity of the played part.
        /// 11: the purity adjustments are gone from the key (no more "wrongly classified" reports).
        /// 12: star ratings on the scale of whole maps (a part is rated as if it went on, with warm strains); the purity of a long part is its share of streams.
        /// 13: note labels that one note a bit off doesn't change; parts of 8 to 30 s from bar line to bar line, as long as their pattern lasts, by sustained difficulty;
        /// mostly their skillset in difficulty too.
        /// 14: more alt; at most <see cref="SkillsetCombinations.MAX_SECTIONS_PER_MAP"/> different sections per map, chosen among those of every skillset.
        /// 15: alt sections from 6 s (SkillsetSegmentFinder.ALT_MINIMUM_LENGTH).
        /// </remarks>
        /// 16: tech and reading need 40 % of the part (they were 25 % and 30 %: parts that were mostly jumps came out as tech or reading).
        /// 17: at alt speed only very wide moves are jumps (PatternClassifier.ALT_JUMP_DISTANCE), the others are alt.
        public const int VERSION = 17;

        private const string directory = "osu-sr";
        private const string cache_file = "segment-cache.json";

        private readonly Storage storage;
        private readonly State state;

        private readonly string signature;

        /// <param name="storage">Where the cache file is kept.</param>
        /// <param name="shareWithinRun">Whether every cache of this data folder made with it shares one state while the game runs (the game); tests read the file instead.</param>
        /// <param name="signature">Identifies the skillset weights in force (<see cref="SkillsetWeights.Signature"/>): other weights give other results.</param>
        public SegmentCache(Storage storage, string signature = "", bool shareWithinRun = false)
        {
            this.signature = signature;
            this.storage = storage.GetStorageForDirectory(directory);

            // OSU SR: one state per data folder for the whole run. Leaving the training screen and coming back used to read the file again, and lost what the index
            // had found since the last save (and what the previous screen was still saving).
            if (!shareWithinRun)
            {
                state = new State { Overrides = new SegmentOverrides(storage) };
                load();
                return;
            }

            lock (shared_lock)
            {
                string path = this.storage.GetFullPath(string.Empty);

                if (shared_states.TryGetValue(path, out var existing))
                    state = existing;
                else
                {
                    state = new State { Overrides = new SegmentOverrides(storage) };
                    load();
                    shared_states[path] = state;
                }
            }
        }

        private static readonly object shared_lock = new object();
        private static readonly Dictionary<string, State> shared_states = new Dictionary<string, State>();

        private SegmentCache(SegmentCache other, string signature)
        {
            this.signature = signature;
            storage = other.storage;
            state = other.state;
        }

        /// <summary>
        /// The same cache for other circumstances (other mods, other weights): what is kept for one is not seen by the other.
        /// Both share what is saved and loaded, and can be used at the same time.
        /// </summary>
        public SegmentCache WithSignature(string newSignature) => new SegmentCache(this, newSignature);

        private class State
        {
            public readonly object SyncRoot = new object();

            /// <summary>Writes to the file one at a time (the index saves from the background while the screen may save as it is left).</summary>
            public readonly object SaveLock = new object();
            public readonly Dictionary<string, MapSegment[]> Entries = new Dictionary<string, MapSegment[]>();
            public bool Dirty;
            public SegmentOverrides Overrides = null!;
        }

        /// <summary>The player's corrections of the index (kept apart from what was found, so a new indexing doesn't lose them).</summary>
        public SegmentOverrides Overrides => state.Overrides;

        /// <summary>
        /// What a session may play from the segments found for a skillset of a map: the player's corrections applied.
        /// <see cref="TryGet"/> returns what was found, which is what the index works on and must stay as it is.
        /// </summary>
        public IReadOnlyList<MapSegment> WithOverrides(string mapHash, Skillset skillset, IReadOnlyList<MapSegment> found) => state.Overrides.Apply(mapHash, skillset, found);

        /// <summary>
        /// Whether a mod changes what the index finds: the speed (DT, NC, HT, DC) or the map's settings (HR, EZ, DA), which change the rhythm, distances and ratings.
        /// The others (HD, FL, NF, SD…) give the same segments, so picking them doesn't analyse the library again.
        /// </summary>
        public static bool AffectsIndex(osu.Game.Rulesets.Mods.Mod mod) => mod is osu.Game.Rulesets.Mods.IApplicableToRate or osu.Game.Rulesets.Mods.IApplicableToDifficulty;

        /// <summary>The part of the signature that stands for the mods (only those that give other segments, see <see cref="AffectsIndex"/>).</summary>
        public static string ModsSignature(IEnumerable<osu.Game.Rulesets.Mods.Mod> mods)
            => string.Join("+", mods.Where(AffectsIndex).Select(m => m.Acronym + "(" + string.Join(",", m.SettingDescription.Select(d => $"{d.setting}={d.value}")) + ")").OrderBy(a => a, StringComparer.Ordinal));

        public int Count
        {
            get
            {
                lock (state.SyncRoot)
                    return state.Entries.Count;
            }
        }

        /// <param name="mapHash">The hash of the map's file, which changes with its content.</param>
        /// <param name="skillset">The skillset the segments were found for.</param>
        /// <param name="segments">What was remembered, if anything.</param>
        public bool TryGet(string mapHash, Skillset skillset, out IReadOnlyList<MapSegment> segments)
        {
            lock (state.SyncRoot)
            {
                if (state.Entries.TryGetValue(key(mapHash, skillset), out var found))
                {
                    segments = found;
                    return true;
                }
            }

            segments = Array.Empty<MapSegment>();
            return false;
        }

        /// <summary>Remembers the segments of a map for a skillset (none is a result too).</summary>
        public void Set(string mapHash, Skillset skillset, IEnumerable<MapSegment> segments)
        {
            lock (state.SyncRoot)
            {
                state.Entries[key(mapHash, skillset)] = segments.ToArray();
                state.Dirty = true;
            }
        }

        /// <summary>Writes what was added since the last time to disk.</summary>
        public void Save()
        {
            lock (state.SaveLock)
            {
                Dictionary<string, MapSegment[]> snapshot;

                lock (state.SyncRoot)
                {
                    if (!state.Dirty)
                        return;

                    snapshot = new Dictionary<string, MapSegment[]>(state.Entries);
                    state.Dirty = false;
                }

                try
                {
                    using var stream = storage.CreateFileSafely(cache_file);
                    JsonSerializer.Serialize(stream, snapshot);
                }
                catch (Exception ex)
                {
                    Logger.Log($"OSU SR: could not save the segment cache ({ex.Message})");
                }
            }
        }

        private string key(string mapHash, Skillset skillset) => $"{VERSION}|{mapHash}|{(int)skillset}|{signature}";

        private void load()
        {
            try
            {
                if (!storage.Exists(cache_file))
                    return;

                using var stream = storage.GetStream(cache_file);
                using var document = JsonDocument.Parse(stream);

                if (document.RootElement.ValueKind != JsonValueKind.Object)
                    return;

                // Entries of older versions are left behind, not carried over (nor even read: they may hold skillsets that no longer exist).
                string prefix = $"{VERSION}|";

                foreach (var entry in document.RootElement.EnumerateObject().Where(e => e.Name.StartsWith(prefix, StringComparison.Ordinal)))
                {
                    try
                    {
                        if (entry.Value.Deserialize<MapSegment[]>() is { } segments)
                            state.Entries[entry.Name] = segments;
                    }
                    catch (JsonException)
                    {
                        // One unreadable entry only means that map is analysed again.
                    }
                }
            }
            catch (Exception ex)
            {
                Logger.Log($"OSU SR: could not read the segment cache ({ex.Message})");
            }
        }
    }
}
