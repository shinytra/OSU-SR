// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.Collections.Generic;
using System.Linq;
using NUnit.Framework;
using osu.Game.Beatmaps;
using osu.Game.Beatmaps.ControlPoints;
using osu.Game.OsuSR;
using osu.Game.Rulesets.Difficulty;
using osu.Game.Rulesets.Mods;
using osu.Game.Rulesets.Objects;
using osu.Game.Rulesets.Objects.Types;
using osu.Game.Rulesets.Osu.Difficulty;
using osu.Game.Rulesets.Osu.Mods;
using osu.Game.Rulesets.Osu.Objects;
using osu.Game.Rulesets.Osu.OsuSR;
using osu.Game.Tests.Beatmaps;
using osuTK;

namespace osu.Game.Rulesets.Osu.Tests.OsuSR
{
    [TestFixture]
    public class SkillsetSegmentFinderTest : DifficultyCalculatorTest
    {
        protected override string ResourceAssembly => "osu.Game.Rulesets.Osu.Tests";

        private const double bpm = 180;
        private const double beat = 60_000 / bpm;

        /// <summary>A beat at 200 BPM.</summary>
        private const double fast_beat = 60_000 / 200.0;

        private readonly SkillsetSegmentFinder finder = new SkillsetSegmentFinder();

        [TestCase("801165")]
        [TestCase("diffcalc-test")]
        public void TestProfileCoversEveryObjectButTheFirst(string name)
        {
            var beatmap = GetBeatmap(name);
            var profile = finder.Analyse(beatmap);
            int objectCount = beatmap.GetPlayableBeatmap(new OsuRuleset().RulesetInfo).HitObjects.Count;

            Assert.That(profile.Objects, Has.Count.EqualTo(objectCount - 1));
            Assert.That(profile.Notes, Has.Count.EqualTo(profile.Objects.Count));

            foreach (var skillset in Enum.GetValues<Skillset>())
                Assert.That(profile.Difficulties[skillset], Has.Count.EqualTo(profile.Objects.Count));

            foreach (var pattern in Enum.GetValues<NotePattern>().Where(p => p != NotePattern.None))
                TestContext.Out.WriteLine($"{pattern}: {profile.Notes.Count(n => n.Pattern.HasFlag(pattern))} / {profile.Notes.Count}");
        }

        [Test]
        public void TestSegmentsAreValid([Values] Skillset skillset)
        {
            var beatmap = GetBeatmap("801165");
            var profile = finder.Analyse(beatmap);
            var segments = finder.FindSegments(profile, skillset, maxSegments: 3);

            Assert.That(segments, Has.Count.LessThanOrEqualTo(3));
            Assert.That(segments.Select(s => s.Score), Is.Ordered.Descending);

            double mapEnd = profile.Objects.Max(o => o.EndTime);

            foreach (var segment in segments)
            {
                TestContext.Out.WriteLine(segment);

                Assert.That(segment.Skillset, Is.EqualTo(skillset));
                Assert.That(segment.StartTime, Is.GreaterThanOrEqualTo(0));
                Assert.That(segment.StartTime, Is.LessThan(segment.FirstObjectTime).Or.EqualTo(0));
                Assert.That(segment.EndTime, Is.LessThanOrEqualTo(mapEnd));
                Assert.That(segment.FirstObjectTime - segment.StartTime, Is.LessThanOrEqualTo(finder.LeadIn * 2.5));
                Assert.That(segment.ObjectCount, Is.GreaterThanOrEqualTo(finder.MinimumMatchingObjects));
                Assert.That(segment.Purity, Is.GreaterThanOrEqualTo(SkillsetSegmentFinder.DefaultMinimumPurity(skillset)));
            }

            foreach (var a in segments)
            {
                foreach (var b in segments.Where(b => b != a))
                    Assert.That(a.EndTime + finder.MinimumGap <= b.StartTime || b.EndTime + finder.MinimumGap <= a.StartTime, $"{a} overlaps {b}");
            }
        }

        [Test]
        public void TestHardestSegmentBeatsAnyOtherWindow([Values] Skillset skillset)
        {
            var profile = finder.Analyse(GetBeatmap("801165"));
            var all = finder.FindSegments(profile, skillset, maxSegments: int.MaxValue);
            var hardest = finder.FindSegments(profile, skillset, maxSegments: 1);

            if (all.Count == 0)
            {
                Assert.That(hardest, Is.Empty);
                return;
            }

            Assert.That(hardest.Single().Score, Is.EqualTo(all.Max(s => s.Score)));
        }

        [Test]
        public void TestRatingFromTheConvertedMapIsTheSameAsConvertingAgain()
        {
            // Indexing rates every part from one conversion of the map: the numbers must be the ones the regular conversion gives.
            var beatmap = GetBeatmap("801165");
            var refined = finder.FindRefinedSegments(beatmap, Enum.GetValues<Skillset>(), 3).Values.SelectMany(v => v).Where(s => (s.LabelStars?.Count ?? 0) <= 1).ToList();

            Assert.That(refined, Is.Not.Empty);

            foreach (var segment in refined)
                Assert.That(segment.StarRating, Is.EqualTo(finder.CalculateStarRating(beatmap, segment)).Within(1e-9), segment.ToString());
        }

        [Test]
        public void TestSegmentStarRatingIsOfThePlayedPartOnly()
        {
            var beatmap = GetBeatmap("801165");
            double mapStars = new OsuDifficultyCalculator(new OsuRuleset().RulesetInfo, beatmap).Calculate().StarRating;
            // (This map is at 135 BPM: its 1/4 is alt, not streams.)
            var segments = finder.FindSegments(beatmap, Skillset.Alt, maxSegments: 3);

            Assert.That(segments, Is.Not.Empty);

            foreach (var segment in segments)
            {
                double stars = finder.CalculateStarRating(beatmap, segment);
                TestContext.Out.WriteLine($"{segment}: {stars:N2}★ (map {mapStars:N2}★)");

                Assert.That(stars, Is.GreaterThan(0));
                Assert.That(stars, Is.LessThan(mapStars));
            }
        }

        /// <summary>Easy 1/1 notes, a hard stream, easy notes again.</summary>
        private static List<HitObject> easyMapWithAStream(int streamNotes)
        {
            var objects = squareJumps(0, 60, beat).ToList();
            objects.AddRange(stream(60 * beat, streamNotes, 60));
            objects.AddRange(squareJumps(60 * beat + streamNotes * beat / 4, 60, beat));
            return objects;
        }

        private static double mapStarsOf(IWorkingBeatmap beatmap, params Mod[] mods) => new OsuDifficultyCalculator(new OsuRuleset().RulesetInfo, beatmap).Calculate(mods).StarRating;

        [Test]
        public void TestHardestPartIsRatedLikeItsMap([Values(130, 180, 240)] int streamNotes, [Values] bool doubleTime)
        {
            var mods = doubleTime ? new Mod[] { new OsuModDoubleTime() } : Array.Empty<Mod>();
            var beatmap = createBeatmap(easyMapWithAStream(streamNotes));
            var withMods = new SkillsetSegmentFinder { Mods = mods };
            double mapStars = mapStarsOf(beatmap, mods);
            // (With double time, the 1/4 at 270 BPM is a stream all the same.)
            var streams = withMods.FindRefinedSegments(beatmap, new[] { Skillset.Streams }, 1)[Skillset.Streams].Where(p => !p.Mixed).ToList();

            Assert.That(streams, Is.Not.Empty);

            foreach (var segment in streams)
            {
                TestContext.Out.WriteLine($"{segment} (map {mapStars:N2}★)");
                Assert.That(segment.StarRating / mapStars, Is.InRange(0.9, 1.05));
            }
        }

        [Test]
        public void TestLengthOfAPartBarelyChangesItsStars()
        {
            // The same stream for 50 s: 8, 10, 20 and 30 s of it are as hard as the map.
            var beatmap = createBeatmap(stream(0, 600, 60));
            double mapStars = mapStarsOf(beatmap);

            foreach (double length in new[] { 8_000.0, 10_000, 20_000, 30_000 })
            {
                double stars = finder.CalculateStarRating(beatmap, segmentOf(8_000, 10_000, 10_000 + length));
                Assert.That(stars / mapStars, Is.EqualTo(1).Within(0.03), $"{length} ms");
            }
        }

        [Test]
        public void TestAFewNotesAreNotRatedAsALongStream()
        {
            var beatmap = createBeatmap(stream(0, 600, 60));
            double twoSeconds = finder.CalculateStarRating(beatmap, segmentOf(8_000, 10_000, 12_000));
            double tenSeconds = finder.CalculateStarRating(beatmap, segmentOf(8_000, 10_000, 20_000));

            Assert.That(twoSeconds, Is.GreaterThan(0).And.LessThan(tenSeconds * 0.97));
        }

        [Test]
        public void TestStarsDoNotDependOnWhatIsBeforeThePart()
        {
            // The same easy jumps after a hard stream, and after easy jumps, in maps as hard as each other.
            double start = 60 * beat;
            var afterStream = stream(0, 240, 60).Concat(squareJumps(start, 30, beat)).ToList();
            var afterJumps = squareJumps(0, 90, beat).Concat(stream(100 * beat, 240, 60)).ToList();
            var part = segmentOf(start - 1_000, start, start + 29 * beat);

            double first = finder.CalculateStarRating(createBeatmap(afterStream), part);
            double second = finder.CalculateStarRating(createBeatmap(afterJumps), part);

            Assert.That(first, Is.EqualTo(second).Within(second * 0.05));
            Assert.That(first, Is.LessThan(mapStarsOf(createBeatmap(afterStream)) * 0.7));
        }

        [Test]
        public void TestStarsFollowDifficulty()
        {
            // Three streams of a map, each spaced wider than the one before.
            var objects = new List<HitObject>();
            float[] spacings = new[] { 20f, 50f, 80f };

            for (int i = 0; i < 3; i++)
                objects.AddRange(stream(i * 60 * beat, 160, spacings[i]));

            var beatmap = createBeatmap(objects);
            var stars = Enumerable.Range(0, 3).Select(i => finder.CalculateStarRating(beatmap, segmentOf(0, i * 60 * beat + beat, i * 60 * beat + 40 * beat))).ToList();

            Assert.That(stars, Is.Ordered.Ascending);
            Assert.That(stars[0], Is.LessThan(stars[2] * 0.9));
        }

        [Test]
        public void TestStarsAboveTheMapAreSqueezedInOrder()
        {
            Assert.That(SkillsetSegmentFinder.BoundToMap(4, 5), Is.EqualTo(4));
            Assert.That(SkillsetSegmentFinder.BoundToMap(5, 5), Is.EqualTo(5));

            var bounded = new[] { 5, 5.1, 5.3, 5.6, 6 }.Select(s => SkillsetSegmentFinder.BoundToMap(s, 5)).ToList();
            Assert.That(bounded, Is.Ordered.Ascending);
            Assert.That(bounded.Distinct().Count(), Is.EqualTo(bounded.Count));
            Assert.That(bounded.Last(), Is.LessThan(5 * (1 + SkillsetSegmentFinder.MAXIMUM_ABOVE_MAP)));
        }

        [Test]
        public void TestLabelStarsAreOnTheScaleOfThePart()
        {
            // The stream is all there is in its part: its label is rated like the part. The rating of one skillset never goes far above the whole part's.
            foreach (var beatmap in new[] { createBeatmap(easyMapWithAStream(180)), GetBeatmap("801165") })
            {
                foreach (var segment in finder.FindRefinedSegments(beatmap, Enum.GetValues<Skillset>(), 3).Values.SelectMany(l => l).Where(p => p.LabelStars != null))
                {
                    foreach (var (skillset, stars) in segment.LabelStars!)
                    {
                        double raw = stars / finder.Weights[skillset];
                        Assert.That(raw, Is.LessThanOrEqualTo(segment.StarRating!.Value * 1.1), $"{segment} {skillset}");

                        if (segment.Shares[skillset] >= 0.999)
                            Assert.That(raw, Is.EqualTo(segment.StarRating).Within(1e-9));
                    }
                }
            }
        }

        [Test]
        public void TestSameSectionForSeveralSkillsets()
        {
            // A wide stream is a streams section and a spaced streams one: the same section, rated the same, each with the purity of its own skillset.
            var found = finder.FindRefinedSegments(createBeatmap(stream(0, 97, 110)), new[] { Skillset.Streams, Skillset.SpacedStreams }, 3);
            var streams = found[Skillset.Streams];
            var same = found[Skillset.SpacedStreams].Where(p => streams.Any(p.IsSameSection)).ToList();

            Assert.That(same, Is.Not.Empty);

            foreach (var spaced in same)
                Assert.That(streams.First(spaced.IsSameSection).StarRating, Is.EqualTo(spaced.StarRating));

            // Long ones too (their purity was the share of their 33+ note streams).
            var longer = finder.FindRefinedSegments(createBeatmap(stream(0, 300, 110)), new[] { Skillset.Streams, Skillset.SpacedStreams }, 3);
            Assert.That(longer[Skillset.Streams].Any(p => p.Long));

            foreach (var segment in found.Values.Concat(longer.Values).SelectMany(l => l))
                Assert.That(segment.Purity, Is.EqualTo(segment.Shares[segment.Skillset]).Within(1e-3), segment.ToString());
        }

        [Test]
        public void TestStreamIsLabelledAsStream()
        {
            var notes = finder.Analyse(createBeatmap(stream(0, 40, spacing: 30))).Notes;

            Assert.That(notes.Count(n => n.Pattern.HasFlag(NotePattern.Stream)), Is.EqualTo(notes.Count));
            Assert.That(notes.Count(n => n.Pattern.HasFlag(NotePattern.Deathstream)), Is.EqualTo(notes.Count));
            Assert.That(notes.Any(n => n.Pattern.HasFlag(NotePattern.SpacedStream)), Is.False);
            Assert.That(notes.Any(n => n.Pattern.HasFlag(NotePattern.Jump)), Is.False);
            Assert.That(notes.All(n => Math.Abs(n.BeatFraction - 0.25) < 0.01));
        }

        [Test]
        public void TestWideStreamIsSpaced()
        {
            var notes = finder.Analyse(createBeatmap(stream(0, 24, spacing: 90))).Notes;

            Assert.That(notes.Count(n => n.Pattern.HasFlag(NotePattern.SpacedStream)), Is.EqualTo(notes.Count));

            // A spaced stream is a stream too, and the part counts for streams.
            Assert.That(notes.Count(n => n.Pattern.HasFlag(NotePattern.Stream)), Is.EqualTo(notes.Count));
        }

        [Test]
        public void TestSpacedStreamsAreAlsoStreams()
        {
            foreach (float spacing in new[] { 30f, 55f, 90f, 150f })
            {
                var notes = finder.Analyse(createBeatmap(stream(0, 40, spacing))).Notes;

                Assert.That(notes.Any(n => n.Pattern.HasFlag(NotePattern.SpacedStream) && !n.Pattern.HasFlag(NotePattern.Stream)), Is.False, $"spacing {spacing}");
                Assert.That(notes.All(n => n.Pattern.HasFlag(NotePattern.Stream)), Is.True, $"spacing {spacing}");
            }

            // The same goes for the parts: a spaced streams part is found for streams too.
            var profile = finder.Analyse(createBeatmap(stream(0, 200, spacing: 90)));
            Assert.That(finder.FindSegments(profile, Skillset.SpacedStreams, 1), Is.Not.Empty);
            Assert.That(finder.FindSegments(profile, Skillset.Streams, 1), Is.Not.Empty);

            // Not the reverse: a close stream is no spaced stream.
            var close = finder.Analyse(createBeatmap(stream(0, 200, spacing: 30)));
            Assert.That(finder.FindSegments(close, Skillset.SpacedStreams), Is.Empty);
        }

        [Test]
        public void TestSpacedStreamDoesNotFlipAtEveryNote()
        {
            // Steps alternating between wide and close: half of them are spaced, all along. The whole stream is one thing, not a flip at every note.
            var alternating = finder.Analyse(createBeatmap(line(0, beat / 4, Enumerable.Range(0, 40).Select(i => i % 2 == 0 ? 90f : 40f)))).Notes;
            Assert.That(alternating.Select(n => n.Pattern.HasFlag(NotePattern.SpacedStream)).Distinct().Count(), Is.EqualTo(1));

            // Close, then wide: the stream becomes spaced once, where it widens.
            var widening = finder.Analyse(createBeatmap(line(0, beat / 4, Enumerable.Range(0, 60).Select(i => i < 30 ? 30f : 100f)))).Notes;
            bool[] spaced = widening.Select(n => n.Pattern.HasFlag(NotePattern.SpacedStream)).ToArray();

            Assert.That(spaced.Take(20).Any(x => x), Is.False);
            Assert.That(spaced.Skip(40).All(x => x), Is.True);
            Assert.That(Enumerable.Range(1, spaced.Length - 1).Count(i => spaced[i] != spaced[i - 1]), Is.EqualTo(1));
        }

        [Test]
        public void TestShortChainsAreBursts()
        {
            var objects = new List<HitObject>();

            // Five 5-note bursts, one beat apart.
            for (int i = 0; i < 5; i++)
                objects.AddRange(stream(i * 2 * beat, 5, spacing: 20));

            var notes = finder.Analyse(createBeatmap(objects)).Notes;

            Assert.That(notes.All(n => n.ChainLength == 5));
            Assert.That(notes.All(n => n.Pattern.HasFlag(NotePattern.Burst)));
            Assert.That(notes.Any(n => n.Pattern.HasFlag(NotePattern.Stream)), Is.False);

            // Bursts are not alt (that is for continuous notes slower than streams).
            Assert.That(notes.Any(n => n.Pattern.HasFlag(NotePattern.Alt)), Is.False);
        }

        [TestCase(230, 0.5, true, TestName = "1/2 at 230 BPM (130 ms) is alt")]
        [TestCase(120, 0.25, true, TestName = "1/4 at 120 BPM (125 ms) is alt, whatever its snap")]
        [TestCase(180, 1.0 / 3, true, TestName = "1/3 at 180 BPM (111 ms) is alt")]
        [TestCase(180, 0.5, false, TestName = "1/2 at 180 BPM (167 ms) can be single-tapped")]
        [TestCase(180, 0.25, false, TestName = "1/4 at 180 BPM (83 ms) is a stream")]
        public void TestAltIsDefinedInMilliseconds(double tempo, double snap, bool expectAlt)
        {
            double beatLength = 60_000 / tempo;
            var notes = finder.Analyse(createBeatmap(line(0, beatLength * snap, Enumerable.Repeat(40f, 40)), beatLength: beatLength)).Notes;

            Assert.That(notes.Count(n => n.Pattern.HasFlag(NotePattern.Alt)), expectAlt ? Is.GreaterThan(notes.Count * 0.9) : Is.Zero);

            if (expectAlt)
            {
                Assert.That(notes.Any(n => n.Pattern.HasFlag(NotePattern.Stream) || n.Pattern.HasFlag(NotePattern.Burst)), Is.False);
                Assert.That(notes.Skip(1).All(n => n.DeltaTime > PatternClassifier.STREAM_MAX_DELTA && n.DeltaTime <= PatternClassifier.ALT_MAX_DELTA));
            }
        }

        [Test]
        public void TestDoubleTimeMakesSingleTappedNotesAlt()
        {
            // 1/2 at 180 BPM is 167 ms, 111 ms with double time.
            var beatmap = createBeatmap(line(0, beat / 2, Enumerable.Repeat(40f, 40)));

            Assert.That(finder.Analyse(beatmap).Notes.Any(n => n.Pattern.HasFlag(NotePattern.Alt)), Is.False);

            var doubleTime = finder.Analyse(beatmap, new Mod[] { new OsuModDoubleTime() }).Notes;
            Assert.That(doubleTime.Count(n => n.Pattern.HasFlag(NotePattern.Alt)), Is.GreaterThan(doubleTime.Count * 0.9));
            Assert.That(doubleTime.Select(n => n.BeatFraction).Skip(1), Is.All.EqualTo(0.5).Within(0.01));
        }

        [Test]
        public void TestShortRunsAtAltSpeedAreNotAlt()
        {
            // Four notes at 130 ms, then a pause: a few notes are single-tapped in one go.
            const double gap = 130;
            var objects = new List<HitObject>();

            for (int group = 0; group < 10; group++)
                objects.AddRange(Enumerable.Range(0, 4).Select(i => circle(group * 1000 + i * gap, new Vector2(100 + i * 40, 200))));

            var notes = finder.Analyse(createBeatmap(objects)).Notes;
            Assert.That(notes.Any(n => n.Pattern.HasFlag(NotePattern.Alt)), Is.False);
        }

        [Test]
        public void TestFastJumpsAreJumpsOrAltNeverBoth()
        {
            const double beat_230 = 60_000 / 230.0;

            // Snapping between corners at 130 ms: aim decides, these are jumps.
            var snaps = finder.Analyse(createBeatmap(squareJumps(0, 40, beat_230 / 2), beatLength: beat_230)).Notes;
            Assert.That(snaps.Count(n => n.Pattern.HasFlag(NotePattern.Jump)), Is.GreaterThan(snaps.Count * 0.9));

            // Going round a big circle at 130 ms: flowing at alt speed, the tapping decides.
            var flow = finder.Analyse(createBeatmap(bigCircle(0, 40, beat_230 / 2), beatLength: beat_230)).Notes;
            Assert.That(flow.Count(n => n.Pattern.HasFlag(NotePattern.Alt)), Is.GreaterThan(flow.Count * 0.9));

            foreach (var note in snaps.Concat(flow))
                Assert.That(note.Pattern.HasFlag(NotePattern.Jump) && note.Pattern.HasFlag(NotePattern.Alt), Is.False);
        }

        [Test]
        public void TestWideFlowAtAltSpeedIsAltButVeryWideIsJumps()
        {
            const double beat_230 = 60_000 / 230.0;
            var objects = new List<HitObject>();

            // Going round a very big circle at 130 ms: flowing, 4 radii per move: wide, but alt (only very large gaps are jumps at that speed).
            for (int i = 0; i < 40; i++)
            {
                double a = i * Math.PI / 4;
                objects.Add(circle(i * beat_230 / 2, new Vector2(256 + 200 * (float)Math.Cos(a), 192 + 200 * (float)Math.Sin(a))));
            }

            var notes = finder.Analyse(createBeatmap(objects, beatLength: beat_230)).Notes;

            Assert.That(notes.Skip(2).All(n => n.AngleDegrees >= PatternClassifier.FLOW_ANGLE && n.DistanceRadii >= PatternClassifier.ALT_MAX_DISTANCE && n.DistanceRadii < PatternClassifier.ALT_JUMP_DISTANCE));
            Assert.That(notes.Count(n => n.Pattern.HasFlag(NotePattern.Alt)), Is.GreaterThan(notes.Count * 0.9));
            Assert.That(notes.Any(n => n.Pattern.HasFlag(NotePattern.Jump)), Is.False);

            // From corner to corner of the playfield instead (9 radii or more per move): jumps.
            var far = Enumerable.Range(0, 40).Select(i => (HitObject)circle(i * beat_230 / 2, i % 2 == 0 ? new Vector2(40, 40) : new Vector2(470, 340))).ToList();
            var farNotes = finder.Analyse(createBeatmap(far, beatLength: beat_230)).Notes;

            Assert.That(farNotes.Skip(2).All(n => n.DistanceRadii >= PatternClassifier.ALT_JUMP_DISTANCE));
            Assert.That(farNotes.Count(n => n.Pattern.HasFlag(NotePattern.Jump)), Is.GreaterThan(farNotes.Count * 0.9));
            Assert.That(farNotes.Any(n => n.Pattern.HasFlag(NotePattern.Alt)), Is.False);
        }

        [Test]
        public void TestJumpsBreakAltRuns()
        {
            // At 130 ms, two close moves then a snap jump away and back, over and over: the close moves are never 6 notes in a row without a jump.
            const double beat_230 = 60_000 / 230.0;
            var spots = new[] { new Vector2(100, 100), new Vector2(140, 100), new Vector2(180, 100), new Vector2(420, 320) };
            var objects = Enumerable.Range(0, 80).Select(i => (HitObject)circle(i * beat_230 / 2, spots[i % 4])).ToList();

            var profile = finder.Analyse(createBeatmap(objects, beatLength: beat_230));

            Assert.That(profile.Notes.Any(n => n.Pattern.HasFlag(NotePattern.Alt)), Is.False);
            Assert.That(profile.Notes.Count(n => n.Pattern.HasFlag(NotePattern.Jump)), Is.GreaterThan(profile.Notes.Count * 0.4));
            Assert.That(finder.FindSegments(profile, Skillset.Alt), Is.Empty);
        }

        [Test]
        public void TestAltPartsHaveFewJumps()
        {
            // Alt runs of 8 notes at 130 ms, each followed by 4 slow wide jumps: alt has enough notes for an alt part, but a third of the part is jumps.
            const double beat_230 = 60_000 / 230.0;
            var corners = new[] { new Vector2(60, 60), new Vector2(450, 60), new Vector2(450, 330), new Vector2(60, 330) };
            var objects = new List<HitObject>();
            double time = 0;

            for (int group = 0; group < 12; group++)
            {
                for (int i = 0; i < 8; i++, time += beat_230 / 2)
                    objects.Add(circle(time, new Vector2(200 + i % 2 * 40, 192)));

                time += beat_230 / 2;

                for (int i = 0; i < 4; i++, time += beat_230)
                    objects.Add(circle(time, corners[i]));
            }

            var beatmap = createBeatmap(objects, beatLength: beat_230);
            var profile = finder.Analyse(beatmap);

            Assert.That(profile.Notes.Count(n => n.Pattern.HasFlag(NotePattern.Alt)), Is.GreaterThan(profile.Notes.Count * 0.5));
            Assert.That(finder.FindSegments(profile, Skillset.Alt), Is.Empty);

            // Still a part of jumps with alt, for the combo mode.
            Assert.That(finder.FindMixedSegments(profile, Skillset.Alt), Is.Not.Empty);
        }

        [Test]
        public void TestBurstsAndAltNeverOverlap()
        {
            // 1/2 at 230 BPM with a 4-note 1/4 burst every 2 beats: both kinds of notes, but no note is both.
            const double beat_230 = 60_000 / 230.0;
            var objects = new List<HitObject>();
            double time = 0;

            for (int bar = 0; bar < 12; bar++)
            {
                for (int i = 0; i < 4; i++, time += beat_230 / 2)
                    objects.Add(circle(time, new Vector2(100 + i * 50, 150)));

                // (Right after the 1/2 notes: a 3-radii move to the burst would be a jump, which breaks the alt run.)
                for (int i = 0; i < 4; i++, time += beat_230 / 4)
                    objects.Add(circle(time, new Vector2(300 + i * 20, 150)));

                time += beat_230 / 4;
            }

            var notes = finder.Analyse(createBeatmap(objects, beatLength: beat_230)).Notes;

            Assert.That(notes.Any(n => n.Pattern.HasFlag(NotePattern.Alt)));
            Assert.That(notes.Any(n => n.Pattern.HasFlag(NotePattern.Burst)));
            Assert.That(notes.Any(n => n.Pattern.HasFlag(NotePattern.Alt) && n.Pattern.HasFlag(NotePattern.Burst)), Is.False);
        }

        [Test]
        public void TestSquareJumpsAreSnapAim()
        {
            var notes = finder.Analyse(createBeatmap(squareJumps(0, 40))).Notes;

            Assert.That(notes.Count(n => n.Pattern.HasFlag(NotePattern.Jump)), Is.GreaterThan(notes.Count * 0.9));
            Assert.That(notes.Any(n => n.Pattern.HasFlag(NotePattern.Alt)), Is.False);
            Assert.That(notes.Any(n => n.Pattern.HasFlag(NotePattern.Stream)), Is.False);

            // Corners of a rectangle: right angles, and moves much longer than a circle (the first notes have no angle yet).
            foreach (var note in notes.Skip(2))
            {
                Assert.That(note.AngleDegrees, Is.EqualTo(90).Within(2));
                Assert.That(note.DistanceRadii, Is.GreaterThan(5));
            }
        }

        [Test]
        public void TestWideJumpsWithVariedRhythmAreNotFingerControl()
        {
            // Jumps between the corners, with 1/2, 3/4 and 1/1 gaps: every rhythm change is on a wide jump, where aim is the difficulty.
            double[] gaps = { beat / 2, beat / 2, beat, beat / 2, beat * 3 / 4, beat / 2, beat };
            var corners = new[] { new Vector2(100, 80), new Vector2(400, 80), new Vector2(400, 300), new Vector2(100, 300) };
            var objects = new List<HitObject>();
            double time = 0;

            for (int i = 0; i < 120; i++, time += gaps[i % gaps.Length])
                objects.Add(circle(time, corners[i % 4]));

            var profile = finder.Analyse(createBeatmap(objects));

            Assert.That(profile.Notes.Count(n => n.Pattern.HasFlag(NotePattern.FingerControl)), Is.Zero);
            Assert.That(profile.Notes.Count(n => n.Pattern.HasFlag(NotePattern.Jump)), Is.GreaterThan(profile.Notes.Count * 0.9));
            Assert.That(finder.FindSegments(profile, Skillset.FingerControl), Is.Empty);
            Assert.That(finder.FindSegments(profile, Skillset.Jumps), Is.Not.Empty);
        }

        [Test]
        public void TestBurstsAreNotFingerControl()
        {
            // 5-note bursts a beat apart: the rhythm goes from 1/4 to 1/1 at every burst, which is what a burst part is, not a rhythm to control.
            var objects = new List<HitObject>();

            for (int i = 0; i < 20; i++)
                objects.AddRange(stream(i * 2 * beat, 5, spacing: 20));

            var profile = finder.Analyse(createBeatmap(objects));

            Assert.That(profile.Notes.Any(n => n.Pattern.HasFlag(NotePattern.FingerControl)), Is.False);
            Assert.That(finder.FindSegments(profile, Skillset.FingerControl), Is.Empty);
        }

        [TestCase("1124896")]
        [TestCase("2593923")]
        public void TestJumpMapsHaveNoFingerControlParts(string name)
        {
            // Jump maps (1/2 jumps, 1/1 at phrase ends, a few bursts): every rhythm change used to be finger control, and their jump parts were found for it.
            var profile = finder.Analyse(GetBeatmap(name));

            Assert.That(profile.Notes.Count(n => n.Pattern.HasFlag(NotePattern.FingerControl)), Is.LessThan(profile.Notes.Count * 0.05));
            Assert.That(profile.Notes.Any(n => n.Pattern.HasFlag(NotePattern.FingerControl) && n.Pattern.HasFlag(NotePattern.Jump)), Is.False);
            Assert.That(finder.FindSegments(profile, Skillset.FingerControl), Is.Empty);
            Assert.That(finder.FindSegments(profile, Skillset.Jumps), Is.Not.Empty);
        }

        [Test]
        public void TestVariedRhythmAtLowSpacingIsFingerControl()
        {
            // Close notes with 1/2, 3/4 and 1/1 gaps (notes landing between beats): the rhythm is the difficulty.
            double[] gaps = { beat / 2, beat * 3 / 4, beat / 2, beat * 3 / 4, beat, beat / 2 };
            var objects = new List<HitObject>();
            double time = 0;

            for (int i = 0; i < 120; i++, time += gaps[i % gaps.Length])
                objects.Add(circle(time, new Vector2(200 + i % 2 * 45, 192)));

            var beatmap = createBeatmap(objects);
            var notes = finder.Analyse(beatmap).Notes;

            Assert.That(notes.Count(n => n.Pattern.HasFlag(NotePattern.FingerControl)), Is.GreaterThan(notes.Count * 0.5));
            Assert.That(notes.Any(n => n.Pattern.HasFlag(NotePattern.Jump)), Is.False);

            var segments = finder.FindRefinedSegments(beatmap, new[] { Skillset.FingerControl, Skillset.Jumps }, 3);
            Assert.That(segments[Skillset.FingerControl], Is.Not.Empty);

            foreach (var segment in segments[Skillset.FingerControl].Where(s => !s.Mixed))
                Assert.That(SkillsetCombinations.PlayableAs(segment, new[] { Skillset.FingerControl }), Is.EqualTo(Skillset.FingerControl), segment.ToString());
        }

        [Test]
        public void TestTripletsAreFingerControl()
        {
            // 1/2 notes with 1/3 triplets in between (111 ms at 180 BPM: slower than a stream), close together.
            var objects = new List<HitObject>();
            double time = 0;

            for (int bar = 0; bar < 24; bar++)
            {
                for (int i = 0; i < 2; i++, time += beat / 2)
                    objects.Add(circle(time, new Vector2(200, 150 + i * 40)));

                for (int i = 0; i < 3; i++, time += beat / 3)
                    objects.Add(circle(time, new Vector2(260 + i * 30, 192)));

                time += beat / 3;
            }

            var notes = finder.Analyse(createBeatmap(objects)).Notes;
            var triplets = notes.Where(n => Math.Abs(n.BeatFraction - 1.0 / 3) < 0.01).ToList();

            Assert.That(triplets, Is.Not.Empty);
            Assert.That(triplets.All(n => n.Pattern.HasFlag(NotePattern.FingerControl)));
        }

        [Test]
        public void TestSlowFlowingJumpsAreJumps()
        {
            // 1/2 notes going around a big circle at 180 BPM: flowing, but slow enough to single-tap: jumps (flow aim is no skillset any more).
            var notes = finder.Analyse(createBeatmap(bigCircle(0, 40, beat / 2))).Notes;

            Assert.That(notes.Count(n => n.Pattern.HasFlag(NotePattern.Jump)), Is.GreaterThan(notes.Count * 0.9));
            Assert.That(notes.Any(n => n.Pattern.HasFlag(NotePattern.Alt)), Is.False);
        }

        [Test]
        public void TestLowArNeedsManyObjectsOnScreen()
        {
            // 1/2 notes at 180 BPM: AR 8 shows 5 objects at once. AR 9 shows almost as many, but its approach time (1.8 beats) is what hard maps use at that tempo.
            var low = finder.Analyse(createBeatmap(squareJumps(0, 60), approachRate: 8)).Notes;
            var normal = finder.Analyse(createBeatmap(squareJumps(0, 60), approachRate: 9)).Notes;

            // Stop before the end of the map, where fewer objects are left to show.
            Assert.That(low.Skip(2).Take(40).All(n => n.VisibleObjects >= PatternClassifier.LOW_AR_MIN_VISIBLE && n.Pattern.HasFlag(NotePattern.LowAr)));
            Assert.That(normal.Any(n => n.Pattern.HasFlag(NotePattern.LowAr)), Is.False);

            // 1/1 notes at AR 8 show only 3 objects: a low approach rate, but nothing to read.
            var sparse = finder.Analyse(createBeatmap(squareJumps(0, 60, beat), approachRate: 8)).Notes;
            Assert.That(sparse.Any(n => n.Pattern.HasFlag(NotePattern.LowAr)), Is.False);

            // Streams show many objects, but in an order that reads itself.
            var streamNotes = finder.Analyse(createBeatmap(stream(0, 60, 30), approachRate: 8)).Notes;
            Assert.That(streamNotes.Any(n => n.Pattern.HasFlag(NotePattern.LowAr)), Is.False);
        }

        [Test]
        public void TestLowArPartIsTheHardestToRead()
        {
            // Low AR all along: square jumps (the same turn every time, easy to read), then jumps all over the place, as many and as fast (hard to read).
            // Both are low AR with many objects on screen: the part is the one that is hard to read.
            const double scattered_start = 60 * beat / 2 + 2500;
            var objects = squareJumps(0, 60).Concat(scattered(scattered_start, 60, beat / 2)).ToList();
            var profile = finder.Analyse(createBeatmap(objects, approachRate: 7));

            Assert.That(profile.Notes.Count(n => n.Pattern.HasFlag(NotePattern.LowAr)), Is.GreaterThan(profile.Notes.Count * 0.8));

            var segment = new SkillsetSegmentFinder { MinimumPurity = 0.5, SnapToBars = false }.FindSegments(profile, Skillset.LowAr, 1).Single();

            TestContext.Out.WriteLine(segment);
            Assert.That(segment.FirstObjectTime, Is.GreaterThanOrEqualTo(scattered_start - 1));
        }

        [Test]
        public void TestLowArIsLowForTheTempo()
        {
            // AR 9 (600 ms) at 200 BPM: 2 beats of approach, 5 objects on screen with 1/2 notes: low AR (at 180 BPM it isn't, see above).
            var fast = finder.Analyse(createBeatmap(scattered(0, 120, fast_beat / 2), approachRate: 9, beatLength: fast_beat)).Notes;
            Assert.That(fast.Skip(2).Take(100).Count(n => n.Pattern.HasFlag(NotePattern.LowAr)), Is.GreaterThan(90));

            // AR 9.3 is never low, whatever the tempo.
            var high = finder.Analyse(createBeatmap(scattered(0, 120, fast_beat / 2), approachRate: 9.3f, beatLength: 60_000 / 240.0)).Notes;
            Assert.That(high.Any(n => n.Pattern.HasFlag(NotePattern.LowAr)), Is.False);

            // Double time makes AR 8 at 180 BPM a 500 ms approach: not low AR, however many beats it shows.
            var doubleTime = finder.Analyse(createBeatmap(squareJumps(0, 60), approachRate: 8), new Mod[] { new OsuModDoubleTime() }).Notes;
            Assert.That(doubleTime.Any(n => n.Pattern.HasFlag(NotePattern.LowAr)), Is.False);
        }

        [Test]
        public void TestLowArPartIsRatedAsTheWholePart()
        {
            // A hard low AR map: jumps all over the place at 200 BPM with AR 9, and bursts between them (low AR too: a burst is not a stream).
            var objects = new List<HitObject>();

            for (int i = 0; i < 6; i++)
            {
                double start = i * 16 * fast_beat;
                objects.AddRange(scattered(start, 16, fast_beat / 2));
                objects.AddRange(line(start + 8 * fast_beat, fast_beat / 4, Enumerable.Repeat(20f, 7)));
                objects.AddRange(scattered(start + 10 * fast_beat, 12, fast_beat / 2));
            }

            var beatmap = createBeatmap(objects, approachRate: 9, beatLength: fast_beat);
            var refined = finder.FindRefinedSegments(beatmap, new[] { Skillset.LowAr, Skillset.Jumps }, 3);

            Assert.That(refined[Skillset.LowAr], Is.Not.Empty);
            Assert.That(refined[Skillset.Jumps], Is.Not.Empty);

            foreach (var segment in refined[Skillset.LowAr])
            {
                TestContext.Out.WriteLine($"{segment}: {string.Join(", ", segment.LabelStars!.Select(p => $"{p.Key} {p.Value:N2}"))}");

                // What is played is the whole part: that is what it is rated.
                Assert.That(segment.StarRating, Is.EqualTo(finder.CalculateStarRating(beatmap, segment)).Within(1e-9));
                Assert.That(finder.Weights.AdjustedStars(segment), Is.EqualTo(segment.StarRating * finder.Weights[Skillset.LowAr]).Within(1e-9));
                Assert.That(SkillsetCombinations.PlayableAs(segment, new[] { Skillset.LowAr }), segment.Mixed ? Is.Null : Is.EqualTo(Skillset.LowAr));
            }

            // As hard as the jumps parts of the same map, not a fraction of them.
            Assert.That(refined[Skillset.LowAr].Max(s => s.StarRating!.Value), Is.GreaterThan(refined[Skillset.Jumps].Max(s => s.StarRating!.Value) * 0.9));
        }

        [Test]
        public void TestOverlapsAtAHighApproachRate()
        {
            // Back and forth 1/2 jumps at 180 BPM with AR 9.5 (525 ms): each note is under the one a beat later, the only object a beat or more later on screen.
            // (A few pixels apart, so they are not stacked.)
            var objects = Enumerable.Range(0, 120).Select(i => circle(i * beat / 2, new Vector2((i % 2 == 0 ? 100 : 400) + i / 2 % 4 * 5, 192))).ToList();
            var beatmap = createBeatmap(objects, approachRate: 9.5f);
            var notes = finder.Analyse(beatmap).Notes;

            Assert.That(notes.Skip(2).Take(100).All(n => n.OverlapCount == 1 && n.Pattern.HasFlag(NotePattern.Overlap)));

            var reading = finder.FindRefinedSegments(beatmap, new[] { Skillset.Reading }, 1)[Skillset.Reading];
            Assert.That(reading, Is.Not.Empty);
            Assert.That(reading[0].StarRating, Is.EqualTo(finder.CalculateStarRating(beatmap, reading[0])).Within(1e-9));
        }

        [Test]
        public void TestTechPartsOfAHardMapAreRatedAsTheWholePart()
        {
            // A 6.4★ map: its tech parts used to be rated from their tech notes alone (about 3★, the jumps parts 5.3★).
            var beatmap = GetBeatmap("2593923");

            // (This is about how tech parts are rated, so the tech floor is the old, lower one: this map's tech notes are about a third of its parts.)
            var lenient = new SkillsetSegmentFinder { Tuning = FinderTuning.Parse("tech.floor=0.25") };
            var refined = lenient.FindRefinedSegments(beatmap, new[] { Skillset.Tech, Skillset.Jumps }, 3);
            var tech = refined[Skillset.Tech];

            Assert.That(tech, Is.Not.Empty);

            foreach (var segment in tech)
            {
                TestContext.Out.WriteLine($"{segment}: {string.Join(", ", segment.LabelStars!.Select(p => $"{p.Key} {p.Value:N2}"))}");

                Assert.That(segment.StarRating, Is.EqualTo(lenient.CalculateStarRating(beatmap, segment)).Within(1e-9));
                Assert.That(lenient.Weights.AdjustedStars(segment), Is.EqualTo(segment.StarRating * lenient.Weights[Skillset.Tech]).Within(1e-9));
                Assert.That(SkillsetCombinations.PlayableAs(segment, new[] { Skillset.Tech }), segment.Mixed ? Is.Null : Is.EqualTo(Skillset.Tech));

                // Tech notes rated with the move into each of them are rated as part of this map, not as a much easier map of scattered notes.
                if (segment.LabelStars!.TryGetValue(Skillset.Tech, out double techStars))
                    Assert.That(techStars, Is.GreaterThan(finder.Weights.Adjust(Skillset.Tech, segment.StarRating!.Value) * 0.6));
            }

            Assert.That(tech.Max(s => s.StarRating!.Value), Is.GreaterThan(refined[Skillset.Jumps].Max(s => s.StarRating!.Value) * 0.8));
        }

        [Test]
        public void TestTechTriggersAreNotOnlyExtremeOnes()
        {
            // Sliders 2 beats long (on the grid), one every 3 beats, of the same speed.
            HitObject shaped(int i, Vector2[] points) => new Slider
            {
                StartTime = i * beat * 3,
                Position = new Vector2(150, 100),
                Path = new SliderPath(PathType.LINEAR, points, 280),
                SliderVelocityMultiplier = 1,
            };

            // A zigzag with three corners of 80° (240° in all): more than an S-curve, much less than the 270° it used to need.
            var corner = new Vector2(70 * MathF.Cos(MathF.PI * 80 / 180), 70 * MathF.Sin(MathF.PI * 80 / 180));
            var zigzag = new[] { Vector2.Zero, new Vector2(70, 0), new Vector2(70, 0) + corner, new Vector2(140, 0) + corner, new Vector2(140, 0) + corner * 2 };
            var zigzags = finder.Analyse(createBeatmap(Enumerable.Range(0, 20).Select(i => shaped(i, zigzag)))).Notes;
            Assert.That(zigzags.Count(n => n.Pattern.HasFlag(NotePattern.Tech)), Is.GreaterThan(zigzags.Count * 0.8));

            // One corner (80°) is a plain slider.
            var bent = new[] { Vector2.Zero, new Vector2(140, 0), new Vector2(140, 0) + corner * 2 };
            Assert.That(finder.Analyse(createBeatmap(Enumerable.Range(0, 20).Select(i => shaped(i, bent)))).Notes.Any(n => n.Pattern.HasFlag(NotePattern.Tech)), Is.False);

            // A quarter faster from one slider to the next is a velocity change to follow (it used to need 1.3 times); a tenth is not.
            IEnumerable<HitObject> alternating(double ratio) => Enumerable.Range(0, 30).Select(i => slider(i * beat * 2, i % 2 == 0 ? 70 : 70 * ratio, 0, i % 2 == 0 ? 1 : ratio));

            var quarter = finder.Analyse(createBeatmap(alternating(1.25))).Notes;
            Assert.That(quarter.Count(n => n.Pattern.HasFlag(NotePattern.Tech)), Is.GreaterThan(quarter.Count * 0.8));
            Assert.That(finder.Analyse(createBeatmap(alternating(1.1))).Notes.Any(n => n.Pattern.HasFlag(NotePattern.Tech)), Is.False);
        }

        [Test]
        public void TestSlidersAreKickBuzzOrExtremeVelocityOnly()
        {
            double time = 0;
            var objects = new List<HitObject>();

            HitObject add(HitObject h)
            {
                objects.Add(h);
                time += beat;
                return h;
            }

            // (The first object of a map has no difficulty object.)
            add(circle(time, new Vector2(300, 300)));

            // A plain 1-beat slider of 3 radii (it used to count as a fast slider), and a 1/2 one with a repeat (it used to count as tech).
            var plain = add(slider(time, 140, 0, 1));
            var repeat = add(slider(time, 70, 1, 1));
            // A kickslider: 1/4 long.
            var kick = add(slider(time, 0.25 * 100 * 1.4 * 2, 0, 2));
            // A buzz slider: 1/8 spans, repeating.
            var buzz = add(slider(time, 0.125 * 100 * 1.4, 4, 1));
            // Much faster than the others.
            var extreme = add(slider(time, 200, 0, 2.5 * 1));

            for (int i = 0; i < 8; i++)
                add(slider(time, 110, 0, 1));

            var profile = finder.Analyse(createBeatmap(objects));
            NotePattern patternOf(HitObject h) => profile.Notes[profile.Objects.ToList().FindIndex(o => o.StartTime == h.StartTime)].Pattern;

            Assert.That(patternOf(plain).HasFlag(NotePattern.SpecialSlider), Is.False);
            Assert.That(patternOf(repeat).HasFlag(NotePattern.SpecialSlider), Is.False);
            Assert.That(patternOf(repeat).HasFlag(NotePattern.Tech), Is.False);
            Assert.That(patternOf(kick).HasFlag(NotePattern.SpecialSlider), Is.True);
            Assert.That(patternOf(buzz).HasFlag(NotePattern.SpecialSlider), Is.True);
            Assert.That(patternOf(extreme).HasFlag(NotePattern.SpecialSlider), Is.True);
        }

        [Test]
        public void TestTechIsStructureNotEverySlider()
        {
            // Regular sliders with repeats at the same speed: no tech.
            var plain = finder.Analyse(createBeatmap(Enumerable.Range(0, 30).Select(i => slider(i * beat * 2, 70, 1, 1)))).Notes;
            Assert.That(plain.Any(n => n.Pattern.HasFlag(NotePattern.Tech)), Is.False);

            // A moderate velocity change from one slider to the next is tech (an extreme one is the sliders skillset).
            // (Lengths keep every slider 1/2 long: only the velocity changes.)
            var changing = finder.Analyse(createBeatmap(Enumerable.Range(0, 30).Select(i => slider(i * beat * 2, i % 2 == 0 ? 70 : 105, 0, i % 2 == 0 ? 1 : 1.5)))).Notes;
            Assert.That(changing.Count(n => n.Pattern.HasFlag(NotePattern.Tech)), Is.GreaterThan(changing.Count * 0.8));
            Assert.That(changing.Any(n => n.Pattern.HasFlag(NotePattern.SpecialSlider)), Is.False);

            // Spacing against the rhythm: close 1/2 notes, then a far 1/4 one.
            var objects = new List<HitObject>();

            for (int i = 0; i < 20; i++)
            {
                double start = i * beat * 2;
                objects.Add(circle(start, new Vector2(200, 200)));
                objects.Add(circle(start + beat / 2, new Vector2(230, 200)));
                objects.Add(circle(start + beat, new Vector2(260, 200)));
                objects.Add(circle(start + beat * 1.25, new Vector2(420, 320)));
            }

            var against = finder.Analyse(createBeatmap(objects)).Notes;
            Assert.That(against.Count(n => n.Pattern.HasFlag(NotePattern.Tech)), Is.GreaterThanOrEqualTo(19));

            // ... which is not the case of square jumps (same spacing, same rhythm).
            Assert.That(finder.Analyse(createBeatmap(squareJumps(0, 40))).Notes.Any(n => n.Pattern.HasFlag(NotePattern.Tech)), Is.False);
        }

        [Test]
        public void TestSkillsetsPickTheirOwnPart()
        {
            // 20 s of square jumps, a 3 s break, then 20 s of streams.
            const double stream_start = 20_000 + 3_000;
            var objects = squareJumps(0, (int)(20_000 / (beat / 2))).Concat(stream(stream_start, (int)(20_000 / (beat / 4)), spacing: 30)).ToList();

            var profile = finder.Analyse(createBeatmap(objects));

            var jumps = finder.FindSegments(profile, Skillset.Jumps, maxSegments: 1).Single();
            var streams = finder.FindSegments(profile, Skillset.Streams, maxSegments: 1).Single();

            TestContext.Out.WriteLine(jumps);
            TestContext.Out.WriteLine(streams);

            Assert.That(jumps.EndTime, Is.LessThan(stream_start));
            Assert.That(streams.FirstObjectTime, Is.GreaterThanOrEqualTo(stream_start));
            Assert.That(jumps.Purity, Is.GreaterThan(0.9));
            Assert.That(streams.Purity, Is.GreaterThan(0.9));
        }

        [Test]
        public void TestStackedNotesOverlap()
        {
            var notes = finder.Analyse(createBeatmap(stackedNotes(0, 60))).Notes;

            Assert.That(notes.Skip(2).Take(40).All(n => n.Pattern.HasFlag(NotePattern.Overlap) && n.OverlapCount >= PatternClassifier.OVERLAP_MIN_COUNT));

            // Square jumps are far apart: nothing overlaps.
            var jumps = finder.Analyse(createBeatmap(squareJumps(0, 60))).Notes;
            Assert.That(jumps.Any(n => n.Pattern.HasFlag(NotePattern.Overlap)), Is.False);
            Assert.That(jumps.All(n => n.OverlapCount == 0));
        }

        [Test]
        public void TestReadingFindsOverlapsAndNotJumps()
        {
            var overlaps = finder.Analyse(createBeatmap(stackedNotes(0, 300)));
            var segment = finder.FindSegments(overlaps, Skillset.Reading, maxSegments: 1).Single();

            Assert.That(segment.Purity, Is.GreaterThan(0.9));

            var jumps = finder.Analyse(createBeatmap(squareJumps(0, 300)));
            Assert.That(finder.FindSegments(jumps, Skillset.Reading), Is.Empty);
        }

        [Test]
        public void TestMixedSegmentsAreFoundForCombos()
        {
            // 4 s of square jumps, then 4 s of stream, four times over: no part is pure jumps, but jumps + streams parts are everywhere.
            var objects = new List<HitObject>();

            for (int i = 0; i < 4; i++)
            {
                objects.AddRange(squareJumps(i * 8000, 24));
                objects.AddRange(stream(i * 8000 + 4000, 48, spacing: 30));
            }

            var profile = finder.Analyse(createBeatmap(objects));
            var mixed = finder.FindMixedSegments(profile, Skillset.Jumps);

            Assert.That(mixed, Is.Not.Empty);

            foreach (var segment in mixed)
            {
                TestContext.Out.WriteLine(segment);
                Assert.That(segment.Mixed, Is.True);
                Assert.That(segment.Shares[Skillset.Jumps], Is.GreaterThanOrEqualTo(SkillsetCombinations.COMBO_MIN_SHARE));
                Assert.That(segment.Shares[Skillset.Streams], Is.GreaterThanOrEqualTo(SkillsetCombinations.COMBO_MIN_SHARE));
                Assert.That(SkillsetCombinations.IsComboMatch(segment, new[] { Skillset.Jumps, Skillset.Streams }), Is.True);
            }

            Assert.That(finder.FindAllSegments(profile, Skillset.Jumps).Count(s => s.Mixed), Is.EqualTo(mixed.Count));

            // A part of one skillset alone is not mixed.
            Assert.That(finder.FindMixedSegments(finder.Analyse(createBeatmap(squareJumps(0, 300))), Skillset.Jumps), Is.Empty);
            Assert.That(finder.FindMixedSegments(finder.Analyse(createBeatmap(stream(0, 600, spacing: 30))), Skillset.Streams), Is.Empty);
        }

        [Test]
        public void TestComboRatingRejectsAPartOfOneHardSkillset()
        {
            // Hard square jumps with a few slow, easy streams: both have a real share, but the streams are much easier: it is a jumps part.
            var objects = new List<HitObject>();
            const double slow_beat = 60_000 / 150.0;

            for (int i = 0; i < 4; i++)
            {
                objects.AddRange(squareJumps(i * 8000, 18, beat / 2));
                objects.AddRange(line(i * 8000 + 3400, slow_beat / 4, Enumerable.Repeat(8f, 19)));
            }

            var beatmap = createBeatmap(objects);
            var plain = new SkillsetSegmentFinder();
            var mixed = plain.FindMixedSegments(plain.Analyse(beatmap), Skillset.Jumps);

            Assert.That(mixed, Is.Not.Empty);

            var refined = plain.RefineSegments(beatmap, mixed);

            foreach (var segment in refined)
            {
                TestContext.Out.WriteLine($"{segment}: {string.Join(", ", segment.LabelStars!.Select(p => $"{p.Key} {p.Value:N2}"))}");
                Assert.That(segment.LabelStars![Skillset.Streams], Is.LessThan(segment.LabelStars[Skillset.Jumps] * SkillsetCombinations.LABEL_STAR_RATIO));
                Assert.That(SkillsetCombinations.IsComboMatch(segment, new[] { Skillset.Jumps, Skillset.Streams }), Is.False);
            }
        }

        [Test]
        public void TestLongStreamsSegments()
        {
            // 50 s of 1/4 at 180 BPM: long streams parts, besides the regular ones.
            var profile = finder.Analyse(createBeatmap(stream(0, 600, spacing: 30)));
            var longSegments = finder.FindLongSegments(profile);

            Assert.That(longSegments, Is.Not.Empty);
            Assert.That(longSegments.All(s => s.Long && s.Skillset == Skillset.Streams));
            Assert.That(longSegments.All(s => s.EndTime - s.FirstObjectTime >= 19_000));
            Assert.That(finder.FindSegments(profile, Skillset.Streams).Any(s => s.Long), Is.False);

            var all = finder.FindAllSegments(profile, Skillset.Streams);
            Assert.That(all.Count(s => s.Long), Is.EqualTo(longSegments.Count));
            Assert.That(all.Count(s => !s.Long), Is.GreaterThan(0));

            // Short streams (bursts of 20 notes) have no long part.
            var shortStreams = new List<HitObject>();

            for (int i = 0; i < 20; i++)
                shortStreams.AddRange(stream(i * 3000, 20, 30));

            Assert.That(finder.FindLongSegments(finder.Analyse(createBeatmap(shortStreams))), Is.Empty);
        }

        [Test]
        public void TestNoSegmentWithoutMatchingPatterns()
        {
            var profile = finder.Analyse(createBeatmap(squareJumps(0, 80)));

            Assert.That(finder.FindSegments(profile, Skillset.Streams), Is.Empty);
            Assert.That(finder.FindLongSegments(profile), Is.Empty);
            Assert.That(finder.FindSegments(profile, Skillset.Jumps), Is.Not.Empty);
        }

        [Test]
        public void TestSegmentsSnapToBars()
        {
            var profile = finder.Analyse(createBeatmap(squareJumps(0, 400)));
            var segments = finder.FindSegments(profile, Skillset.Jumps, maxSegments: 3);
            const double bar = beat * 4;

            Assert.That(segments, Is.Not.Empty);

            foreach (var segment in segments)
            {
                TestContext.Out.WriteLine(segment);

                // Edges are on bar lines, unless the map itself starts or ends there.
                if (segment.FirstObjectTime > profile.Objects[0].StartTime)
                    Assert.That(offBar(segment.FirstObjectTime), Is.EqualTo(0).Within(1));

                if (segment.EndTime < profile.Objects[^1].EndTime)
                    Assert.That(offBar(segment.EndTime), Is.EqualTo(0).Within(1));

                // Playback starts on a bar line too, with a lead-in of at least 1.5 s, so the music is in phase with the notes.
                if (segment.StartTime > 0)
                {
                    Assert.That(offBar(segment.StartTime), Is.EqualTo(0).Within(1));
                    Assert.That(segment.FirstObjectTime - segment.StartTime, Is.GreaterThanOrEqualTo(finder.LeadIn * 0.75 - 1));
                }
            }

            double offBar(double time) => Math.Abs(time / bar - Math.Round(time / bar)) * bar;
        }

        [Test]
        public void TestExtendSegmentAddsPreAndPostDropButStopsAtBreaks()
        {
            double hardStart = 20_000 + 16 * beat / 2;
            double hardEnd = hardStart + 39 * beat / 4;

            var objects = squareJumps(0, 10)
                          .Concat(squareJumps(20_000, 16))
                          .Concat(stream(hardStart, 40, 55))
                          .Concat(squareJumps(hardStart + 40 * beat / 4, 60))
                          .ToList();

            var beatmap = createBeatmap(objects);

            var hard = new MapSegment
            {
                Skillset = Skillset.Streams,
                StartTime = hardStart - 2000,
                FirstObjectTime = hardStart,
                EndTime = hardEnd,
                ObjectCount = 40,
                Scores = new Dictionary<Skillset, double> { [Skillset.Streams] = 1 },
            };

            // (Purity is not what this checks: let any build-up and follow-up through.)
            var extended = new SkillsetSegmentFinder { MinimumPurity = 0, ExtensionMaxPurityLoss = 1, ExtensionMaxMarginLoss = 1, PlayedMinimumShare = 0, SignificantShare = 2 }.ExtendSegment(beatmap, hard, 12_000, 5_000);

            // The build-up right before the hard part is included, the notes before the break are not.
            Assert.That(extended.FirstObjectTime, Is.EqualTo(20_000).Within(1));
            Assert.That(extended.StartTime, Is.LessThan(extended.FirstObjectTime));

            // A little of what follows is included, but not all of it.
            Assert.That(extended.EndTime, Is.GreaterThan(hardEnd + 3000));
            Assert.That(extended.EndTime, Is.LessThanOrEqualTo(hardEnd + 5000 + finder.MaximumSnap + 1));
            Assert.That(extended.ObjectCount, Is.GreaterThan(56).And.LessThan(56 + 60));
        }

        [Test]
        public void TestExtendSegmentStopsWhereTheSkillsetIsNoLongerTheMajority()
        {
            double hardStart = 20_000 + 16 * beat / 2;
            double hardEnd = hardStart + 39 * beat / 4;

            var objects = squareJumps(20_000, 16)
                          .Concat(stream(hardStart, 40, 55))
                          .Concat(squareJumps(hardStart + 40 * beat / 4, 60))
                          .ToList();

            var beatmap = createBeatmap(objects);

            var hard = new MapSegment
            {
                Skillset = Skillset.Streams,
                StartTime = hardStart - 2000,
                FirstObjectTime = hardStart,
                EndTime = hardEnd,
                ObjectCount = 40,
                Scores = new Dictionary<Skillset, double> { [Skillset.Streams] = 1 },
            };

            var strict = new SkillsetSegmentFinder { MinimumPurity = 0.8, SignificantShare = 2 }.ExtendSegment(beatmap, hard, 12_000, 5_000);
            var loose = new SkillsetSegmentFinder { MinimumPurity = 0, ExtensionMaxPurityLoss = 1, ExtensionMaxMarginLoss = 1, PlayedMinimumShare = 0, SignificantShare = 2 }.ExtendSegment(beatmap, hard, 12_000, 5_000);

            Assert.That(strict.Purity, Is.GreaterThanOrEqualTo(0.8));
            Assert.That(strict.ObjectCount, Is.LessThan(loose.ObjectCount));
            Assert.That(strict.ObjectCount, Is.GreaterThanOrEqualTo(40));
        }

        [Test]
        public void TestExtendSegmentKeepsMostOfThePurity()
        {
            // A pure stream after 12 s of jumps: the build-up may only take the part down by ExtensionMaxPurityLoss, not to the skillset's minimum purity.
            double hardStart = 20_000 + 72 * beat / 2;
            var objects = squareJumps(20_000, 72).Concat(stream(hardStart, 40, 55)).Concat(squareJumps(hardStart + 40 * beat / 4, 20)).ToList();
            var beatmap = createBeatmap(objects);

            var hard = new MapSegment
            {
                Skillset = Skillset.Streams,
                StartTime = hardStart - 2000,
                FirstObjectTime = hardStart,
                EndTime = hardStart + 39 * beat / 4,
                ObjectCount = 40,
                Scores = new Dictionary<Skillset, double> { [Skillset.Streams] = 1 },
                // (Jumps may be taken in: they are one of its skillsets.)
                Labels = new[] { Skillset.Streams, Skillset.Jumps },
            };

            var extended = finder.ExtendSegment(beatmap, hard, 12_000, 5_000);

            Assert.That(extended.ObjectCount, Is.GreaterThan(40));
            // Whatever the skillset's minimum purity and the loss allowed, what is played stays mostly the skillset.
            var majority = new SkillsetSegmentFinder { MinimumPurity = 0, ExtensionMaxPurityLoss = 1, ExtensionMaxMarginLoss = 1 }.ExtendSegment(beatmap, hard, 12_000, 5_000);
            Assert.That(majority.ObjectCount, Is.GreaterThan(extended.ObjectCount));
            Assert.That(majority.Purity, Is.GreaterThanOrEqualTo(SkillsetCombinations.PLAYED_MIN_SHARE));

            // The share the player asks for in the session setup holds over the extended part too.
            var asked = new SkillsetSegmentFinder { PlayedMinimumShares = new Dictionary<Skillset, double> { [Skillset.Streams] = 0.95 } }.ExtendSegment(beatmap, hard, 12_000, 5_000);
            Assert.That(asked.Purity, Is.GreaterThanOrEqualTo(0.95));

            // (It used to go down to the minimum purity of streams: 0.65.)
            Assert.That(finder.ExtensionMaxPurityLoss, Is.EqualTo(0.1));
            Assert.That(extended.Purity, Is.GreaterThanOrEqualTo(0.9));
        }

        [Test]
        public void TestEasyNotesOfASkillsetDoNotMakeAPartOfIt()
        {
            // 22 small jumps, then 10 stream notes: more than two notes out of three are jumps.
            IWorkingBeatmap withStreams(float spacing)
            {
                var objects = new List<HitObject>();

                for (int i = 0; i < 12; i++)
                {
                    double start = i * 14 * beat;
                    objects.AddRange(Enumerable.Range(0, 22).Select(k => circle(start + k * beat / 2, new Vector2(100 + k % 2 * 80, 100 + k * 3))));
                    objects.AddRange(stream(start + 11 * beat, 10, spacing));
                }

                return createBeatmap(objects);
            }

            // The streams are easy: jumps parts.
            var easy = finder.Analyse(withStreams(10));
            var parts = finder.FindSegments(easy, Skillset.Jumps);
            Assert.That(parts, Is.Not.Empty);

            foreach (var part in parts)
                Assert.That(Math.Min(part.Purity, SkillsetSegmentFinder.WeightedShareOf(easy, part)), Is.GreaterThanOrEqualTo(SkillsetSegmentFinder.DefaultMinimumPurity(Skillset.Jumps)));

            // They are widely spaced and much harder than the jumps: as many jumps, but they are not what is hard.
            var hard = finder.Analyse(withStreams(130));
            Assert.That((double)hard.Notes.Count(n => n.Pattern.HasFlag(NotePattern.Jump)) / hard.Notes.Count, Is.GreaterThan(SkillsetSegmentFinder.DefaultMinimumPurity(Skillset.Jumps)));
            Assert.That(finder.FindSegments(hard, Skillset.Jumps), Is.Empty);
        }

        [TestCase("801165")]
        [TestCase("1124896")]
        [TestCase("2593923")]
        [TestCase("1341554")]
        public void TestWhatIsPlayedKeepsTheMinimumPurity(string name)
        {
            // As found (edges on bar lines), and with a build-up and a follow-up.
            var beatmap = GetBeatmap(name);
            var profile = finder.Analyse(beatmap);

            foreach (var skillset in Enum.GetValues<Skillset>())
            {
                double floor = SkillsetSegmentFinder.DefaultMinimumPurity(skillset);

                foreach (var segment in finder.FindSegments(profile, skillset))
                {
                    Assert.That(segment.Purity, Is.GreaterThanOrEqualTo(floor), segment.ToString());
                    Assert.That(SkillsetSegmentFinder.WeightedShareOf(profile, segment), Is.GreaterThanOrEqualTo(floor), segment.ToString());

                    // A part loses at most half of its margin to them.
                    var extended = finder.ExtendSegment(beatmap, segment, 8_000, 3_000);
                    Assert.That(extended.Purity, Is.GreaterThanOrEqualTo((segment.Purity + floor) / 2 - 1e-9), $"{segment} -> {extended}");
                    Assert.That(SkillsetSegmentFinder.WeightedShareOf(profile, extended), Is.GreaterThanOrEqualTo(floor), $"{segment} -> {extended}");
                }
            }
        }

        [Test]
        public void TestSegmentStartsAndEndsWhereItsPatternDoes()
        {
            // 5-note bursts a beat and a half apart, with a lone burst far before them, among 1/2 notes: the part goes from the first bar of bursts to the last one.
            var objects = new List<HitObject>();
            objects.AddRange(squareJumps(0, 4, beat));
            objects.AddRange(stream(4 * beat, 3, spacing: 20));
            objects.AddRange(line(5 * beat, beat / 2, Enumerable.Repeat(40f, 21)));

            for (int i = 0; i < 12; i++)
                objects.AddRange(stream(16 * beat + i * 2.5 * beat, 5, spacing: 20).Concat(new[] { circle(16 * beat + i * 2.5 * beat + 1.75 * beat, new Vector2(300, 300)) }));

            objects.AddRange(line(16 * beat + 30 * beat, beat / 2, Enumerable.Repeat(40f, 30)));

            var profile = finder.Analyse(createBeatmap(objects));
            var segment = finder.FindSegments(profile, Skillset.Bursts, 1).Single();

            Assert.That(segment.FirstObjectTime, Is.EqualTo(16 * beat).Within(1), segment.ToString());
            // (The bursts stop in the middle of a bar.)
            Assert.That(segment.EndTime, Is.InRange(42 * beat, 48 * beat), segment.ToString());
            Assert.That(segment.Purity, Is.EqualTo(segment.Shares[Skillset.Bursts]).Within(1e-3), "the purity is the played part's");
        }

        [Test]
        public void TestSegmentLastsAsLongAsItsPattern([Values(32, 48, 64)] int beats)
        {
            // Easy 1/1 notes, a stream, easy notes again: the part is the stream, whatever its length (11, 16 and 21 s).
            var objects = squareJumps(0, 32, beat).Concat(stream(32 * beat, beats * 4, 60)).Concat(squareJumps((32 + beats) * beat, 32, beat)).ToList();
            var segment = finder.FindSegments(finder.Analyse(createBeatmap(objects)), Skillset.Streams, 1).Single();

            Assert.That(segment.FirstObjectTime, Is.EqualTo(32 * beat).Within(1), segment.ToString());
            Assert.That(segment.EndTime, Is.EqualTo((32 + beats) * beat).Within(beat), segment.ToString());
        }

        [Test]
        public void TestAShortDipDoesNotCutASegment()
        {
            // Two streams of 6 bars with a bar of 1/1 between: one part. With 6 bars between, two.
            List<HitObject> streams(int between)
                => stream(0, 96, 60).Concat(squareJumps(24 * beat, between, beat)).Concat(stream((24 + between) * beat, 96, 60)).ToList();

            var close = finder.FindSegments(finder.Analyse(createBeatmap(streams(4))), Skillset.Streams, 3);
            Assert.That(close, Has.Count.EqualTo(1));
            Assert.That(close[0].EndTime - close[0].FirstObjectTime, Is.EqualTo(52 * beat).Within(beat));

            var apart = finder.FindSegments(finder.Analyse(createBeatmap(streams(24))), Skillset.Streams, 3);
            Assert.That(apart, Has.Count.EqualTo(2));
            Assert.That(apart.All(s => s.EndTime - s.FirstObjectTime < 26 * beat));
        }

        [Test]
        public void TestSegmentsNeverRunThroughABreak()
        {
            // 10 s of jumps, a 4 s break, 10 s of jumps.
            const double second_start = 10_000 + 4_000;
            var profile = finder.Analyse(createBeatmap(squareJumps(0, 60).Concat(squareJumps(second_start, 60)).ToList()));

            foreach (var skillset in new[] { Skillset.Jumps, Skillset.Reading, Skillset.LowAr })
            {
                foreach (var segment in finder.FindAllSegments(profile, skillset))
                    Assert.That(segment.EndTime < second_start || segment.FirstObjectTime >= second_start - 1, segment.ToString());
            }

            Assert.That(finder.FindSegments(profile, Skillset.Jumps), Has.Count.EqualTo(2));
        }

        [Test]
        public void TestSustainedDifficultyBeatsASpike()
        {
            // 16 s of jumps, and later one bar of screen-wide jumps among easy notes: the part is what is hard for long.
            var objects = squareJumps(0, 97).ToList();
            objects.AddRange(Enumerable.Range(0, 48).Select(i => circle(60 * beat + i * beat / 2, i >= 20 && i < 28 ? new Vector2(i % 2 * 500, i % 2 * 380) : new Vector2(200 + i % 2 * 80, 150))));

            var segments = finder.FindSegments(finder.Analyse(createBeatmap(objects)), Skillset.Jumps, 1);
            Assert.That(segments.Single().EndTime, Is.LessThan(50 * beat), segments[0].ToString());
        }

        [Test]
        public void TestSegmentsOfOddTimings()
        {
            // Tempos from very slow to very fast, changing in the middle of bars and many times: segments are found, in bounds and apart.
            foreach (double beatLength in new[] { 60_000 / 30.0, 60_000 / 60.0, beat, 60_000 / 400.0, 20 })
            {
                var beatmap = createBeatmap(squareJumps(0, 400), beatLength: beatLength);

                for (int i = 1; i < 40; i++)
                    beatmap.Beatmap.ControlPointInfo.Add(i * 777, new TimingControlPoint { BeatLength = beatLength * (i % 2 == 0 ? 1 : 1.1) });

                var profile = finder.Analyse(beatmap);

                foreach (var skillset in Enum.GetValues<Skillset>())
                {
                    foreach (var segment in finder.FindSegments(profile, skillset))
                    {
                        Assert.That(segment.EndTime - segment.FirstObjectTime, Is.InRange(5_000, 30_500), $"{beatLength} {segment}");
                        Assert.That(segment.StartTime, Is.LessThanOrEqualTo(segment.FirstObjectTime));
                    }
                }
            }
        }

        [Test]
        public void TestSegmentsListEverySkillsetThatIsARealPartOfThem()
        {
            // Jumps with a stream in the middle: both are a real part (a quarter of the notes or more).
            var objects = squareJumps(0, 24).Concat(stream(24 * beat / 2, 24, 55)).ToList();
            var segments = new SkillsetSegmentFinder { MinimumPurity = 0.4 }.FindSegments(createBeatmap(objects), Skillset.Jumps, 3);

            Assert.That(segments, Is.Not.Empty);
            Assert.That(segments[0].Labels, Does.Contain(Skillset.Jumps).And.Contain(Skillset.Streams));

            var jumpsOnly = finder.FindSegments(createBeatmap(squareJumps(0, 40)), Skillset.Jumps, 3);
            Assert.That(jumpsOnly, Is.Not.Empty);
            Assert.That(jumpsOnly[0].Labels, Is.EqualTo(new[] { Skillset.Jumps }));
        }

        [Test]
        public void TestPartsArePlayedForTheirDominantSkillset()
        {
            var mixed = new MapSegment
            {
                Skillset = Skillset.Jumps,
                StartTime = 0,
                FirstObjectTime = 2000,
                EndTime = 10_000,
                ObjectCount = 30,
                Scores = new Dictionary<Skillset, double> { [Skillset.Jumps] = 1 },
                Labels = new[] { Skillset.Jumps, Skillset.Streams },
                Shares = new Dictionary<Skillset, double> { [Skillset.Jumps] = 0.6, [Skillset.Streams] = 0.4 },
                LabelStars = new Dictionary<Skillset, double> { [Skillset.Jumps] = 6.5, [Skillset.Streams] = 6 },
            };

            // Jumps are the hardest: a jumps part (its streams are tolerated), not a streams one.
            Assert.That(SkillsetCombinations.PlayableAs(mixed, new[] { Skillset.Jumps }), Is.EqualTo(Skillset.Jumps));
            Assert.That(SkillsetCombinations.PlayableAs(mixed, new[] { Skillset.Streams }), Is.Null);
            Assert.That(SkillsetCombinations.PlayableAs(mixed, new[] { Skillset.Jumps, Skillset.Streams }), Is.EqualTo(Skillset.Jumps));

            // A part found for how it is read (reading...) isn't kept out by the skillsets of its notes.
            Assert.That(SkillsetCombinations.PlayableAs(mixed with { Skillset = Skillset.Reading, Shares = new Dictionary<Skillset, double> { [Skillset.Reading] = 0.5 } },
                new[] { Skillset.Reading }), Is.EqualTo(Skillset.Reading));
        }

        [Test]
        public void TestMinimumSharesAreTheFinderPurities()
        {
            // A part found for a skillset always has the share it needs to be played for it.
            // OSU SR: and a part found for another skillset needs as much of it (it used to need only 40 %, less than the skillset's own parts).
            foreach (var skillset in Enum.GetValues<Skillset>())
                Assert.That(SkillsetCombinations.MinimumShare(skillset), Is.EqualTo(SkillsetSegmentFinder.DefaultMinimumPurity(skillset)), skillset.ToString());
        }

        [Test]
        public void TestScarceSkillsetsKeepMorePartsPerMap()
        {
            // 100 s of 1/2 jumps at AR 8 (low AR all along) and 4 s breaks every 12 s: many separate parts of both skillsets.
            var objects = new List<HitObject>();

            for (int i = 0; i < 8; i++)
                objects.AddRange(scattered(i * 16_000, 72, beat / 2));

            var found = new SkillsetSegmentFinder { MinimumPurity = 0.3 }.FindSegments(createBeatmap(objects, approachRate: 8), new[] { Skillset.Jumps, Skillset.LowAr }, 3);

            Assert.That(found[Skillset.Jumps].Count(s => !s.Mixed), Is.EqualTo(3));
            Assert.That(found[Skillset.LowAr].Count(s => !s.Mixed), Is.EqualTo(3 + SkillsetCombinations.SCARCE_EXTRA_SEGMENTS));
        }

        /// <summary>14 s passages of jumps, streams, slow streams (alt), stacks, kicksliders and bursts, with a break after each, over and over.</summary>
        private static TestWorkingBeatmap mapWithABitOfEverything(int rounds)
        {
            var objects = new List<HitObject>();
            double time = 0;

            void add(IEnumerable<HitObject> passage)
            {
                objects.AddRange(passage);
                time += 18_000;
            }

            for (int round = 0; round < rounds; round++)
            {
                add(squareJumps(time, 84));
                add(stream(time, 168, 30));
                add(bigCircle(time, 110, beat * 3 / 8));
                add(stackedNotes(time, 84));
                add(Enumerable.Range(0, 42).Select(i => (HitObject)slider(time + i * beat, 60, 0, 2)));
                add(Enumerable.Range(0, 14).SelectMany(i => stream(time + i * beat * 3, 5, 30)));
            }

            return createBeatmap(objects, approachRate: 8);
        }

        private static List<MapSegment> sectionsOf(IEnumerable<IReadOnlyList<MapSegment>> found)
        {
            var sections = new List<MapSegment>();

            foreach (var segment in found.SelectMany(l => l))
            {
                if (!sections.Any(segment.IsSameSection))
                    sections.Add(segment);
            }

            return sections;
        }

        [Test]
        public void TestAMapIsNotCutIntoMoreThanFiveSections([Values(1, 3)] int rounds)
        {
            var beatmap = mapWithABitOfEverything(rounds);
            var profile = finder.Analyse(beatmap);
            var everything = Enum.GetValues<Skillset>();

            // Without the limit there are many more.
            Assert.That(sectionsOf(everything.Select(s => finder.FindAllSegments(profile, s))), Has.Count.GreaterThan(SkillsetCombinations.MAX_SECTIONS_PER_MAP));

            var found = finder.FindRefinedSegments(beatmap, everything, 3);
            Assert.That(sectionsOf(found.Values), Has.Count.EqualTo(SkillsetCombinations.MAX_SECTIONS_PER_MAP));

            foreach (var (skillset, segments) in found)
            {
                Assert.That(segments.All(s => s.Skillset == skillset && s.StarRating != null));
                Assert.That(segments.Where(s => !s.Mixed).All(s => s.Purity >= SkillsetCombinations.MinimumShare(skillset)));
            }

            // The same ones whatever is asked for, in whatever order: the index and a session may ask for some of the skillsets only.
            foreach (var skillset in everything)
            {
                var alone = ((ISkillsetSegmentFinder)finder).FindSegments(beatmap, skillset, 3);
                var some = finder.FindRefinedSegments(beatmap, new[] { skillset }, 3)[skillset];

                Assert.That(alone.Select(s => s.ToString()), Is.EqualTo(finder.SelectSegments(profile)[skillset].Select(s => s.ToString())));
                Assert.That(some.Select(s => s.ToString()), Is.EqualTo(found[skillset].Select(s => s.ToString())));
            }
        }

        [Test]
        public void TestARareSkillsetKeepsItsSectionAmongJumps()
        {
            // Six passages of jumps, much harder than the only one of alt.
            var objects = new List<HitObject>();

            for (int i = 0; i < 6; i++)
                objects.AddRange(squareJumps(i * 18_000, 84));

            objects.AddRange(bigCircle(6 * 18_000, 110, beat * 3 / 8));

            var many = new SkillsetSegmentFinder();
            var profile = many.Analyse(createBeatmap(objects));
            var selected = many.SelectSegments(profile, 10);

            Assert.That(many.FindSegments(profile, Skillset.Jumps, 10), Has.Count.EqualTo(6));
            Assert.That(selected[Skillset.Alt].Count(s => !s.Mixed), Is.EqualTo(1));
            Assert.That(selected[Skillset.Jumps].Count(s => !s.Mixed), Is.EqualTo(SkillsetCombinations.MAX_SECTIONS_PER_MAP - 1));
            Assert.That(sectionsOf(selected.Values), Has.Count.EqualTo(SkillsetCombinations.MAX_SECTIONS_PER_MAP));
        }

        [Test]
        public void TestASectionOfTwoSkillsetsCountsOnce()
        {
            // Six passages of wide streams: each is a section of streams and of spaced streams.
            var objects = Enumerable.Range(0, 6).SelectMany(i => stream(i * 18_000, 168, 110)).ToList();
            var selected = finder.SelectSegments(finder.Analyse(createBeatmap(objects)));

            Assert.That(sectionsOf(selected.Values), Has.Count.EqualTo(SkillsetCombinations.MAX_SECTIONS_PER_MAP));

            var streams = selected[Skillset.Streams].Where(s => !s.Mixed).ToList();
            var spaced = selected[Skillset.SpacedStreams].Where(s => !s.Mixed).ToList();
            Assert.That(streams.Count(s => spaced.Any(s.IsSameSection)), Is.GreaterThanOrEqualTo(3));
            Assert.That(spaced.All(s => s.Skillset == Skillset.SpacedStreams));
        }

        [Test]
        public void TestRarestFirstHasEverySkillset()
        {
            Assert.That(SkillsetCombinations.RAREST_FIRST, Is.EquivalentTo(Enum.GetValues<Skillset>()));
        }

        [Test]
        public void TestRefiningRatesTheNotesOfEachSkillsetAndAppliesTheWeights()
        {
            var beatmap = createBeatmap(squareJumps(0, 24).Concat(stream(24 * beat / 2, 24, 55)).ToList());
            var plain = new SkillsetSegmentFinder { MinimumPurity = 0.4 };
            var segments = plain.FindSegments(beatmap, Skillset.Jumps, 1);
            Assert.That(segments, Is.Not.Empty);

            var refined = plain.RefineSegments(beatmap, segments)[0];
            Assert.That(refined.StarRating, Is.GreaterThan(0));
            Assert.That(refined.LabelStars, Does.ContainKey(Skillset.Jumps).And.ContainKey(Skillset.Streams));

            // Whichever of the two is made much harder by its weight is the one that stays.
            var jumpsHeavy = new SkillsetSegmentFinder { Weights = new SkillsetWeights(new Dictionary<Skillset, double> { [Skillset.Jumps] = 5, [Skillset.Streams] = 0.2 }) };
            var streamsHeavy = new SkillsetSegmentFinder { Weights = new SkillsetWeights(new Dictionary<Skillset, double> { [Skillset.Jumps] = 0.2, [Skillset.Streams] = 5 }) };

            Assert.That(jumpsHeavy.RefineSegments(beatmap, segments)[0].Labels, Is.EqualTo(new[] { Skillset.Jumps }));
            Assert.That(streamsHeavy.RefineSegments(beatmap, segments)[0].Labels, Is.EqualTo(new[] { Skillset.Streams }));
        }

        [Test]
        public void TestSeriesBeatmapPutsPartsOneAfterTheOther()
        {
            var first = createBeatmap(squareJumps(0, 40));
            var second = createBeatmap(stream(1000, 40, 55), approachRate: 7);

            var parts = new[]
            {
                new SeriesPart(first, segmentOf(0, 0, 39 * beat / 2)),
                new SeriesPart(second, segmentOf(0, 1000, 1000 + 39 * beat / 4)),
            };

            var slots = SeriesTimeline.Build(parts);

            // The first part creates the beatmap, the others are added to it (as they are while a series plays).
            var state = new SeriesBuildState();
            var firstData = finder.PrepareSeriesPart(parts[0]);
            var firstObjects = new SeriesPartObjects(parts[0], firstData, slots[0], null, 0, 0, firstData.Timing, finder.CreateSeriesObjects(firstData, slots[0], 0, state));
            var series = finder.CreateSeriesBeatmap(firstObjects);

            var secondData = finder.PrepareSeriesPart(parts[1]);
            double switchTime = slots[0].EndTime + slots[0].Gap / 2;
            var added = finder.CreateSeriesObjects(secondData, slots[1], switchTime, state);
            finder.AppendSeriesPart(series, new SeriesPartObjects(parts[1], secondData, slots[1], slots[0], slots[0].EndTime, switchTime, secondData.Timing, added));

            Assert.That(added, Has.Count.EqualTo(40));

            Assert.That(series.HitObjects, Has.Count.EqualTo(80));
            Assert.That(series.HitObjects.Select(h => h.StartTime), Is.Ordered.Ascending);
            Assert.That(series.HitObjects[0].StartTime, Is.EqualTo(slots[0].FirstObjectTime).Within(1));
            Assert.That(series.HitObjects[40].StartTime, Is.EqualTo(slots[1].FirstObjectTime).Within(1));
            Assert.That(slots[1].FirstObjectTime - series.HitObjects[39].GetEndTime(), Is.EqualTo(slots[0].Gap).Within(1));

            // Combo numbers go on across parts.
            Assert.That(((OsuHitObject)series.HitObjects[40]).ComboIndex, Is.GreaterThan(((OsuHitObject)series.HitObjects[39]).ComboIndex));
            Assert.That(((OsuHitObject)series.HitObjects[40]).IndexInCurrentCombo, Is.EqualTo(0));

            // Each part keeps its own map's approach rate (7 is slower than 9).
            Assert.That(((OsuHitObject)series.HitObjects[0]).TimePreempt, Is.EqualTo(600).Within(1));
            Assert.That(((OsuHitObject)series.HitObjects[40]).TimePreempt, Is.EqualTo(900).Within(1));
            Assert.That(series.Difficulty.ApproachRate, Is.EqualTo(9));

            // Each part starts a new combo.
            Assert.That(((OsuHitObject)series.HitObjects[40]).NewCombo, Is.True);
        }

        [Test]
        public void TestSeriesPartCanBePlacedAgainWhenLate()
        {
            var part = new SeriesPart(createBeatmap(squareJumps(0, 40)), segmentOf(0, 0, 39 * beat / 2));
            var data = finder.PrepareSeriesPart(part);

            var early = new SeriesSlot(1000, 1000, 1000, 1000 + 39 * beat / 2, 0);
            var late = early with { Shift = 5000 };

            var objects = finder.CreateSeriesObjects(data, early, 1000, new SeriesBuildState());
            Assert.That(objects[0].StartTime, Is.EqualTo(1000).Within(1));

            // Placing it again moves the same objects to the new slot instead of adding the shift twice.
            objects = finder.CreateSeriesObjects(data, late, 5000, new SeriesBuildState());
            Assert.That(objects[0].StartTime, Is.EqualTo(5000).Within(1));
            Assert.That(objects[39].StartTime, Is.EqualTo(5000 + 39 * beat / 2).Within(1));
        }

        private static MapSegment segmentOf(double start, double first, double end) => new MapSegment
        {
            Skillset = Skillset.Jumps,
            StartTime = start,
            FirstObjectTime = first,
            EndTime = end,
            ObjectCount = 40,
            Scores = new Dictionary<Skillset, double> { [Skillset.Jumps] = 1 },
        };

        [Test]
        public void TestEmptyBeatmap()
        {
            var beatmap = new TestWorkingBeatmap(new Beatmap { BeatmapInfo = { Ruleset = new OsuRuleset().RulesetInfo } });
            Assert.That(finder.FindSegments(beatmap, Skillset.Jumps), Is.Empty);
        }

        private static IEnumerable<HitObject> stream(double startTime, int count, float spacing)
        {
            for (int i = 0; i < count; i++)
            {
                // Zigzag along the playfield so the stream stays on screen.
                float x = 50 + (i * spacing) % 400;
                float y = (i * spacing) / 400 % 2 == 0 ? 150 : 250;
                yield return circle(startTime + i * beat / 4, new Vector2(x, y));
            }
        }

        private static IEnumerable<HitObject> squareJumps(double startTime, int count, double gap = beat / 2)
        {
            var corners = new[] { new Vector2(100, 80), new Vector2(400, 80), new Vector2(400, 300), new Vector2(100, 300) };

            for (int i = 0; i < count; i++)
                yield return circle(startTime + i * gap, corners[i % 4]);
        }

        /// <summary>1/2 jumps to positions all over the playfield (always the same ones, for the test to be repeatable).</summary>
        private static IEnumerable<HitObject> scattered(double startTime, int count, double gap)
        {
            var random = new Random(1234);

            for (int i = 0; i < count; i++)
                yield return circle(startTime + i * gap, new Vector2(40 + (float)random.NextDouble() * 430, 40 + (float)random.NextDouble() * 300));
        }

        /// <summary>Notes going around a big circle: each turn is small, so the movement flows.</summary>
        private static IEnumerable<HitObject> bigCircle(double startTime, int count, double gap)
        {
            for (int i = 0; i < count; i++)
            {
                double a = i * Math.PI / 6;
                yield return circle(startTime + i * gap, new Vector2(256 + 150 * (float)Math.Cos(a), 192 + 150 * (float)Math.Sin(a)));
            }
        }

        /// <summary>Notes every <paramref name="gap"/> ms, going back and forth along a line with the given steps (in osu! pixels).</summary>
        private static IEnumerable<HitObject> line(double startTime, double gap, IEnumerable<float> steps)
        {
            float x = 60;
            float direction = 1;
            int i = 0;

            yield return circle(startTime, new Vector2(x, 192));

            foreach (float step in steps)
            {
                if (x + direction * step > 450 || x + direction * step < 60)
                    direction = -direction;

                x += direction * step;
                yield return circle(startTime + ++i * gap, new Vector2(x, 192));
            }
        }

        /// <summary>A straight slider of the given length (osu! pixels), with repeats and a slider velocity multiplier.</summary>
        private static Slider slider(double time, double length, int repeats, double velocity) => new Slider
        {
            StartTime = time,
            Position = new Vector2(150, 150),
            Path = new SliderPath(PathType.LINEAR, new[] { Vector2.Zero, new Vector2((float)length, 0) }, length),
            RepeatCount = repeats,
            SliderVelocityMultiplier = velocity,
        };

        /// <summary>Notes cycling between three spots that are right next to each other: each one sits under the next ones.</summary>
        private static IEnumerable<HitObject> stackedNotes(double startTime, int count)
        {
            var spots = new[] { new Vector2(240, 192), new Vector2(280, 192), new Vector2(260, 226) };

            for (int i = 0; i < count; i++)
                yield return circle(startTime + i * beat / 2, spots[i % 3]);
        }

        private static HitCircle circle(double time, Vector2 position) => new HitCircle { StartTime = time, Position = position };

        private static TestWorkingBeatmap createBeatmap(IEnumerable<HitObject> objects, float approachRate = 9, double beatLength = beat)
        {
            var beatmap = new Beatmap
            {
                BeatmapInfo =
                {
                    Ruleset = new OsuRuleset().RulesetInfo,
                    Difficulty = { CircleSize = 4, ApproachRate = approachRate, OverallDifficulty = 8 },
                },
                HitObjects = objects.ToList(),
            };

            beatmap.ControlPointInfo.Add(0, new TimingControlPoint { BeatLength = beatLength });
            return new TestWorkingBeatmap(beatmap);
        }

        protected override DifficultyCalculator CreateDifficultyCalculator(IWorkingBeatmap beatmap) => new OsuDifficultyCalculator(new OsuRuleset().RulesetInfo, beatmap);

        protected override Ruleset CreateRuleset() => new OsuRuleset();
    }
}
