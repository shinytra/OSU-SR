// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System.IO;
using System.Linq;
using NUnit.Framework;
using osu.Framework.Platform;
using osu.Framework.Testing;
using osu.Game.OsuSR;

namespace osu.Game.Tests.NonVisual.OsuSR
{
    /// <summary>
    /// Files written before the skillset list changed (flow aim, high AR, stamina and the mixed skillsets were removed) must still load.
    /// </summary>
    [TestFixture]
    public class LegacySkillsetsTest
    {
        private static void write(Storage storage, string file, string content)
        {
            using var output = storage.GetStorageForDirectory("osu-sr").CreateFileSafely(file);
            using var writer = new StreamWriter(output);
            writer.Write(content);
        }

        [Test]
        public void TestOldSessionSettingsAreMigrated()
        {
            using var storage = new TemporaryNativeStorage("osu-sr-legacy-settings");
            write(storage, "session-settings.json", "{ \"Skillsets\": [\"Stamina\", \"FlowAim\", \"HighAr\", \"Tech\", \"Nonsense\", \"10\"], \"MinimumStars\": 5, \"MaximumStars\": 7 }");

            var settings = SessionSettings.Load(storage);

            // Stamina is the long option of streams, flow aim became spaced streams, high AR is gone, unknown names are dropped.
            Assert.That(settings.ParsedSkillsets.ToArray(), Is.EqualTo(new[] { Skillset.Streams, Skillset.SpacedStreams, Skillset.Tech }));
            Assert.That(settings.LongStreams, Is.True);
            Assert.That(settings.MixMode, Is.EqualTo(SkillsetMixMode.Alternate));
            Assert.That(settings.MinimumStars, Is.EqualTo(5));
        }

        [Test]
        public void TestOldMixedSkillsetBecomesACombo()
        {
            using var storage = new TemporaryNativeStorage("osu-sr-legacy-settings");
            write(storage, "session-settings.json", "{ \"Skillsets\": [\"JumpsStreams\"] }");

            var settings = SessionSettings.Load(storage);

            Assert.That(settings.ParsedSkillsets.ToArray(), Is.EqualTo(new[] { Skillset.Jumps, Skillset.Streams }));
            Assert.That(settings.MixMode, Is.EqualTo(SkillsetMixMode.Combo));
        }

        [Test]
        public void TestMixModeAndLongStreamsAreSaved()
        {
            using var storage = new TemporaryNativeStorage("osu-sr-legacy-settings");

            new SessionSettings { MixMode = SkillsetMixMode.Combo, LongStreams = true }.Save(storage);
            var settings = SessionSettings.Load(storage);

            Assert.That(settings.MixMode, Is.EqualTo(SkillsetMixMode.Combo));
            Assert.That(settings.LongStreams, Is.True);
        }

        [Test]
        public void TestOldCacheIsIgnoredWithoutFailing()
        {
            using var storage = new TemporaryNativeStorage("osu-sr-legacy-cache");

            // A version 5 entry with removed skillsets (flow aim's name as a key, stamina's number as a value), and a current entry next to it.
            const string old_segment = "{\"Skillset\":10,\"StartTime\":0,\"FirstObjectTime\":1000,\"EndTime\":9000,\"ObjectCount\":40,\"Scores\":{\"FlowAim\":1,\"Stamina\":2}}";
            const string current_segment = "{\"Skillset\":0,\"StartTime\":0,\"FirstObjectTime\":1000,\"EndTime\":9000,\"ObjectCount\":40,\"StarRating\":5.5,\"Scores\":{\"Jumps\":1}}";
            write(storage, "segment-cache.json", $"{{\"5|abc|10|0.00|\":[{old_segment}],\"{SegmentCache.VERSION}|abc|0|0.00|\":[{current_segment}]}}");

            var cache = new SegmentCache(storage);

            Assert.That(cache.Count, Is.EqualTo(1));
            Assert.That(cache.TryGet("abc", Skillset.Jumps, 0, out var jumps), Is.True);
            Assert.That(jumps.Single().StarRating, Is.EqualTo(5.5));
        }

        [Test]
        public void TestUnreadableCacheEntryOnlyLosesThatEntry()
        {
            using var storage = new TemporaryNativeStorage("osu-sr-legacy-cache");

            const string good = "{\"Skillset\":0,\"StartTime\":0,\"FirstObjectTime\":1000,\"EndTime\":9000,\"ObjectCount\":40,\"Scores\":{\"Jumps\":1}}";
            const string bad = "{\"Skillset\":\"NotASkillset\",\"StartTime\":0,\"FirstObjectTime\":1000,\"EndTime\":9000,\"ObjectCount\":40,\"Scores\":{}}";
            write(storage, "segment-cache.json", $"{{\"{SegmentCache.VERSION}|a|0|0.00|\":[{good}],\"{SegmentCache.VERSION}|b|0|0.00|\":[{bad}]}}");

            var cache = new SegmentCache(storage);

            Assert.That(cache.TryGet("a", Skillset.Jumps, 0, out _), Is.True);
            Assert.That(cache.TryGet("b", Skillset.Jumps, 0, out _), Is.False);
        }

        [Test]
        public void TestOldCorrectionsAreReadAsTheirReplacements()
        {
            using var storage = new TemporaryNativeStorage("osu-sr-legacy-overrides");

            // An excluded stamina section (number 10), and a section changed to jumps + streams (number 12) whose scores name removed skillsets.
            write(storage, "segment-overrides.json", "{\"map\":["
                                                     + "{\"OriginalSkillset\":10,\"OriginalFirstObjectTime\":1000,\"OriginalEndTime\":30000,\"Segment\":null},"
                                                     + "{\"OriginalSkillset\":null,\"OriginalFirstObjectTime\":0,\"OriginalEndTime\":0,\"Segment\":"
                                                     + "{\"Skillset\":12,\"StartTime\":40000,\"FirstObjectTime\":41000,\"EndTime\":50000,\"ObjectCount\":50,"
                                                     + "\"Scores\":{\"JumpsStreams\":3,\"Jumps\":2,\"HighAr\":1},\"Labels\":[0,2,12]}}"
                                                     + "]}");

            var overrides = new SegmentOverrides(storage);
            Assert.That(overrides.HasOverrides("map"), Is.True);

            var streams = new MapSegment
            {
                Skillset = Skillset.Streams,
                StartTime = 0,
                FirstObjectTime = 1000,
                EndTime = 30000,
                ObjectCount = 300,
                Scores = new System.Collections.Generic.Dictionary<Skillset, double> { [Skillset.Streams] = 1 },
            };

            // The stamina exclusion now applies to the streams section there; the jumps + streams section is played for jumps.
            Assert.That(overrides.Apply("map", Skillset.Streams, new[] { streams }), Is.Empty);

            var added = overrides.Apply("map", Skillset.Jumps, System.Array.Empty<MapSegment>()).Single();
            Assert.That(added.Skillset, Is.EqualTo(Skillset.Jumps));
            Assert.That(added.Labels, Is.EqualTo(new[] { Skillset.Jumps, Skillset.Streams }));
            Assert.That(added.Scores.Keys, Is.EquivalentTo(new[] { Skillset.Jumps, Skillset.Reading }));

            // And it is written back with current skillsets only.
            overrides.Save();
            Assert.That(new SegmentOverrides(storage).Apply("map", Skillset.Jumps, System.Array.Empty<MapSegment>()).Single().Labels, Is.EqualTo(new[] { Skillset.Jumps, Skillset.Streams }));
        }
    }
}
