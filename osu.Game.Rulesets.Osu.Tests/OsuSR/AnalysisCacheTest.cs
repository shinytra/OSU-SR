// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using NUnit.Framework;
using osu.Framework.Testing;
using osu.Game.Beatmaps;
using osu.Game.OsuSR;
using osu.Game.Rulesets.Difficulty;
using osu.Game.Rulesets.Mods;
using osu.Game.Rulesets.Osu.Difficulty;
using osu.Game.Rulesets.Osu.Mods;
using osu.Game.Rulesets.Osu.OsuSR;
using osu.Game.Tests.Beatmaps;

namespace osu.Game.Rulesets.Osu.Tests.OsuSR
{
    /// <summary>What the finder keeps of a map's analysis, and which changes need the map again.</summary>
    [TestFixture]
    public class AnalysisCacheTest : DifficultyCalculatorTest
    {
        protected override string ResourceAssembly => "osu.Game.Rulesets.Osu.Tests";

        private static readonly Skillset[] everything = Enum.GetValues<Skillset>();

        private TemporaryNativeStorage storage = null!;

        [SetUp]
        public void SetUp() => storage = new TemporaryNativeStorage($"osu-sr-analysis-{Guid.NewGuid()}");

        [TearDown]
        public void TearDown() => storage.Dispose();

        private CountingWorkingBeatmap map(string name = "801165", string hash = "abc")
        {
            var beatmap = GetBeatmap(name).Beatmap;
            beatmap.BeatmapInfo.MD5Hash = hash;
            return new CountingWorkingBeatmap(beatmap);
        }

        private static string describe(IReadOnlyDictionary<Skillset, IReadOnlyList<MapSegment>> found)
            => JsonSerializer.Serialize(found.OrderBy(p => p.Key).ToDictionary(p => p.Key.ToString(), p => p.Value));

        /// <summary>What is found after a restart of the game, by a finder with other rules maybe.</summary>
        private (string Found, AnalysisCache Cache) find(IWorkingBeatmap beatmap, SkillsetSegmentFinder? finder = null, AnalysisCache? cache = null)
        {
            finder ??= new SkillsetSegmentFinder();
            finder.Cache = cache ??= new AnalysisCache(storage);
            return (describe(finder.FindRefinedSegments(beatmap, everything, 3)), cache);
        }

        private static string findWithoutCache(IWorkingBeatmap beatmap, SkillsetSegmentFinder? finder = null)
            => describe((finder ?? new SkillsetSegmentFinder()).FindRefinedSegments(beatmap, everything, 3));

        [Test]
        public void TestProfileRoundTrip([Values("801165", "diffcalc-test")] string name)
        {
            var profile = new SkillsetSegmentFinder().Analyse(GetBeatmap(name));
            byte[] data = profile.Serialize();
            var read = SkillsetProfile.Deserialize(data, Array.Empty<Mod>())!;

            Assert.That(read.Objects, Is.EqualTo(profile.Objects));
            Assert.That(read.Patterns, Is.EqualTo(profile.Patterns));
            Assert.That(read.NoteDifficulties, Is.EqualTo(profile.NoteDifficulties));
            Assert.That(read.StarRating, Is.EqualTo(profile.StarRating));
            Assert.That(read.PlayedLength, Is.EqualTo(profile.PlayedLength));

            foreach (var skillset in everything)
                Assert.That(read.Difficulties[skillset], Is.EqualTo(profile.Difficulties[skillset]), skillset.ToString());

            Assert.That(read.Timing.TimingPoints.Select(p => (p.Time, p.BeatLength, p.TimeSignature)), Is.EqualTo(profile.Timing.TimingPoints.Select(p => (p.Time, p.BeatLength, p.TimeSignature))));

            TestContext.Out.WriteLine($"{data.Length} bytes for {profile.Objects.Count} notes");
            Assert.That(data.Length, Is.LessThan(40 * profile.Objects.Count + 200));

            // Cut short, it isn't a profile.
            Assert.That(SkillsetProfile.Deserialize(data.Take(data.Length / 2).ToArray(), Array.Empty<Mod>()), Is.Null);
        }

        [Test]
        public void TestProfileOfAMapWithoutNotes()
        {
            var beatmap = new Beatmap { BeatmapInfo = { Ruleset = new OsuRuleset().RulesetInfo, MD5Hash = "empty" } };

            for (int i = 0; i < 2; i++)
            {
                var finder = new SkillsetSegmentFinder { Cache = new AnalysisCache(storage) };
                Assert.That(finder.FindRefinedSegments(new TestWorkingBeatmap(beatmap), everything, 3).Values, Is.All.Empty);
                Assert.That(finder.Cache.Statistics.ProfileHits, Is.EqualTo(i));
            }
        }

        /// <summary>Converting a map is one of the longest parts of indexing it: once is enough, however many sections it has.</summary>
        [Test]
        public void TestAMapIsConvertedOnce()
        {
            var first = map();
            var cache = new AnalysisCache(storage);
            find(first, cache: cache);
            Assert.That(cache.Statistics.RatingMisses, Is.GreaterThan(10));
            Assert.That(first.Conversions, Is.EqualTo(1));

            // The profile is kept but not the ratings: once for these.
            var again = map();
            find(again, cache: new AnalysisCache(storage, ratingVersion: AnalysisCache.RATING_VERSION + 1));
            Assert.That(again.Conversions, Is.EqualTo(1));

            var without = map();
            findWithoutCache(without);
            Assert.That(without.Conversions, Is.EqualTo(1));
        }

        [Test]
        public void TestSameSectionsWithoutReadingTheMap()
        {
            var first = map();
            string expected = findWithoutCache(map());

            Assert.That(find(first).Found, Is.EqualTo(expected));
            Assert.That(first.Loads, Is.GreaterThan(0));

            var again = map();
            var (found, cache) = find(again);

            Assert.That(found, Is.EqualTo(expected));
            Assert.That(again.Loads, Is.Zero);
            Assert.That(cache.Statistics.ProfileMisses + cache.Statistics.RatingMisses, Is.Zero);
        }

        [Test]
        public void TestExtendingAndRatingAPartDoNotReadTheMap()
        {
            var fresh = new SkillsetSegmentFinder();
            var finder = new SkillsetSegmentFinder { Cache = new AnalysisCache(storage) };
            var part = finder.FindRefinedSegments(map(), everything, 3).Values.SelectMany(p => p).First();

            var again = map();
            var extended = finder.ExtendSegment(again, part, 6000, 2000);
            Assert.That(JsonSerializer.Serialize(extended), Is.EqualTo(JsonSerializer.Serialize(fresh.ExtendSegment(map(), part, 6000, 2000))));
            Assert.That(finder.CalculateStarRating(again, part), Is.EqualTo(part.StarRating));
            Assert.That(again.Loads, Is.Zero);
        }

        [Test]
        public void TestLabelRulesNeedNoMap()
        {
            find(map());

            // Other weights, and a label needing a larger share of the notes.
            SkillsetSegmentFinder changed() => new SkillsetSegmentFinder
            {
                Weights = new SkillsetWeights(new Dictionary<Skillset, double> { [Skillset.Jumps] = 0.9, [Skillset.Bursts] = 1.15 }),
                SignificantShare = 0.3,
            };

            var again = map();
            var (found, cache) = find(again, changed());

            Assert.That(found, Is.EqualTo(findWithoutCache(map(), changed())));
            Assert.That(found, Is.Not.EqualTo(findWithoutCache(map())));
            Assert.That(again.Loads, Is.Zero);
            Assert.That(cache.Statistics.RatingMisses, Is.Zero);
        }

        [Test]
        public void TestSelectionRulesOnlyRateNewSections()
        {
            var (_, before) = find(map());

            SkillsetSegmentFinder changed() => new SkillsetSegmentFinder { SegmentLength = (8_000, 15_000) };

            var again = map();
            var (found, cache) = find(again, changed());

            // The map is read to rate the sections with other bounds, but it is not analysed again, and the others keep their ratings.
            Assert.That(found, Is.EqualTo(findWithoutCache(map(), changed())));
            Assert.That(cache.Statistics.ProfileMisses, Is.Zero);
            Assert.That(cache.Statistics.RatingMisses, Is.GreaterThan(0));
            Assert.That(cache.Statistics.RatingHits, Is.GreaterThan(0));
            Assert.That(before.Statistics.RatingHits, Is.Zero);

            // Back to the first rules: both sets of ratings were kept.
            var back = map();
            Assert.That(find(back).Found, Is.EqualTo(findWithoutCache(map())));
            Assert.That(back.Loads, Is.Zero);
        }

        [Test]
        public void TestOtherContentModsAndVersionsAreOtherEntries()
        {
            find(map());

            long profileMisses(CountingWorkingBeatmap beatmap, SkillsetSegmentFinder? finder = null, AnalysisCache? cache = null) => find(beatmap, finder, cache).Cache.Statistics.ProfileMisses;

            Assert.That(profileMisses(map(hash: "changed")), Is.EqualTo(1));

            // The mods that change the map, with their settings. The others are the same entry.
            SkillsetSegmentFinder doubleTime(double speed) => new SkillsetSegmentFinder { Mods = new Mod[] { new OsuModDoubleTime { SpeedChange = { Value = speed } } } };
            Assert.That(profileMisses(map(), doubleTime(1.5)), Is.EqualTo(1));
            Assert.That(profileMisses(map(), doubleTime(1.3)), Is.EqualTo(1));
            Assert.That(profileMisses(map(), new SkillsetSegmentFinder { Mods = new Mod[] { new OsuModHidden() } }), Is.Zero);

            var again = map();
            Assert.That(find(again, doubleTime(1.5)).Found, Is.EqualTo(findWithoutCache(map(), doubleTime(1.5))));
            Assert.That(again.Loads, Is.Zero);

            // Another way to rate sections keeps the profiles; another analysis keeps nothing.
            var rated = find(map(), cache: new AnalysisCache(storage, ratingVersion: AnalysisCache.RATING_VERSION + 1)).Cache.Statistics;
            Assert.That(rated.ProfileMisses, Is.Zero);
            Assert.That(rated.RatingHits, Is.Zero);

            var analysed = find(map(), cache: new AnalysisCache(storage, AnalysisCache.PROFILE_VERSION + 1)).Cache.Statistics;
            Assert.That(analysed.ProfileHits, Is.Zero);
            Assert.That(analysed.RatingHits, Is.Zero);
        }

        [Test]
        public void TestMapsWithoutAHashAreNotKept()
        {
            var (_, cache) = find(map(hash: string.Empty));
            Assert.That(find(map(hash: string.Empty), cache: cache).Cache.Statistics.ProfileHits, Is.Zero);
        }

        /// <summary>Counts how many times the map itself is asked for (its file is only read then).</summary>
        private class CountingWorkingBeatmap : TestWorkingBeatmap
        {
            public int Loads { get; private set; }

            /// <summary>How many times the map was converted.</summary>
            public int Conversions { get; private set; }

            public CountingWorkingBeatmap(IBeatmap beatmap)
                : base(beatmap)
            {
            }

            protected override IBeatmap GetBeatmap()
            {
                Loads++;
                return base.GetBeatmap();
            }

            public override IBeatmap GetPlayableBeatmap(IRulesetInfo ruleset, IReadOnlyList<Mod> mods, CancellationToken token)
            {
                Loads++;
                Conversions++;
                return base.GetPlayableBeatmap(ruleset, mods, token);
            }
        }

        protected override DifficultyCalculator CreateDifficultyCalculator(IWorkingBeatmap beatmap) => new OsuDifficultyCalculator(new OsuRuleset().RulesetInfo, beatmap);

        protected override Ruleset CreateRuleset() => new OsuRuleset();
    }
}
