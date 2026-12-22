// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.


using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using osu.Framework.Bindables;
using osu.Framework.Localisation;
using osu.Game.Beatmaps;
using osu.Game.Configuration;
using osu.Game.Rulesets.Mods;
using osu.Game.Rulesets.Osu.Objects;

namespace osu.Game.Rulesets.Osu.OsuSR
{
    public partial class SkillsetSegmentFinder
    {
        /// <summary>
        /// Keeps only the hit objects starting at the given times (to rate some notes of a segment alone).
        /// Mods get cloned by the difficulty calculation, so the times are kept here under a key, which is the mod's only setting.
        /// </summary>
        public class KeepObjectsMod : Mod, IApplicableToBeatmap
        {
            private static readonly ConcurrentDictionary<string, HashSet<double>> registry = new ConcurrentDictionary<string, HashSet<double>>();

            [SettingSource("Key", "Which set of objects to keep.")]
            public Bindable<string> Key { get; } = new Bindable<string>(string.Empty);

            public override string Name => "Keep objects";
            public override string Acronym => "KO";
            public override LocalisableString Description => "Only keeps some hit objects.";
            public override ModType Type => ModType.System;
            public override bool UserPlayable => false;

            public static KeepObjectsMod Create(HashSet<double> times, out IDisposable registration)
            {
                string key = Guid.NewGuid().ToString();
                registry[key] = times;
                registration = new Registration(key);
                return new KeepObjectsMod { Key = { Value = key } };
            }

            public void ApplyToBeatmap(IBeatmap beatmap)
            {
                if (!registry.TryGetValue(Key.Value, out var times))
                    return;

                var osuBeatmap = (Beatmap<OsuHitObject>)beatmap;
                osuBeatmap.HitObjects = osuBeatmap.HitObjects.Where(h => times.Contains(h.StartTime)).ToList();
            }

            private class Registration : IDisposable
            {
                private readonly string key;

                public Registration(string key)
                {
                    this.key = key;
                }

                public void Dispose() => registry.TryRemove(key, out _);
            }
        }
    }
}
