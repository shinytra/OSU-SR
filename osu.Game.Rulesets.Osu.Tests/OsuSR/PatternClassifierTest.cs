// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.Collections.Generic;
using System.Linq;
using NUnit.Framework;
using osu.Game.Beatmaps;
using osu.Game.Beatmaps.ControlPoints;
using osu.Game.Rulesets.Objects;
using osu.Game.Rulesets.Osu.Objects;
using osu.Game.Rulesets.Osu.OsuSR;
using osu.Game.Tests.Beatmaps;
using osuTK;

namespace osu.Game.Rulesets.Osu.Tests.OsuSR
{
    /// <summary>
    /// The borders of <see cref="PatternClassifier"/>'s labels: one note that is a bit off doesn't change what the notes around it are.
    /// (What each pattern is, is in <see cref="SkillsetSegmentFinderTest"/>.)
    /// </summary>
    [TestFixture]
    public class PatternClassifierTest
    {
        /// <summary>The radius of a circle at the circle size of these maps (4).</summary>
        private const float radius = 36.48f;

        [Test]
        public void TestOneLateNoteDoesNotCutAStream()
        {
            // 1/4 at 147 BPM (102 ms), one note 10 ms late: that gap is over the limit of streams (105 ms).
            const double gap = 102;
            var notes = classify(times(gap, 25).Select((t, i) => (i == 12 ? t + 10 : t, flowing(i, 0.8f))), gap * 4);

            Assert.That(notes.All(n => n.Pattern.HasFlag(NotePattern.Stream)));
            Assert.That(notes.Select(n => n.ChainLength).Distinct().Count(), Is.EqualTo(1));
        }

        [Test]
        public void TestAnotherRhythmCutsAStream()
        {
            // 1/4 at 180 BPM (83 ms), with one 1/3 (111 ms): close to the limit too, but it is another rhythm, not a late note.
            const double beat = 60_000 / 180.0;
            var gaps = Enumerable.Repeat(beat / 4, 6).Append(beat / 3).Concat(Enumerable.Repeat(beat / 4, 6));
            var notes = classify(accumulate(gaps).Select((t, i) => (t, flowing(i, 0.8f))), beat);

            Assert.That(notes.Any(n => n.Pattern.HasFlag(NotePattern.Stream)), Is.False);
            Assert.That(notes.Any(n => n.Pattern.HasFlag(NotePattern.Burst)));
        }

        [Test]
        public void TestWholeMillisecondsDoNotCutBursts()
        {
            // 1/4 at 142 BPM is 105.6 ms: 105 or 106 in a file. The notes of a burst are all in it, or none.
            const double beat = 60_000 / 142.0;
            var objects = new List<(double, Vector2)>();

            for (int burst = 0; burst < 8; burst++)
                objects.AddRange(Enumerable.Range(0, 5).Select(i => (Math.Floor((burst * 2 + i / 4.0) * beat), flowing(i, 0.8f))));

            var notes = classify(objects, beat);
            Assert.That(notes.All(n => n.Pattern.HasFlag(NotePattern.Burst) && n.ChainLength == 5));
        }

        [Test]
        public void TestTheNoteBetweenTwoBurstsIsPartOfTheTrain()
        {
            // 5-note bursts with one 1/2 note between: a burst train, all along.
            const double beat = 60_000 / 180.0;
            var gaps = new List<double>();

            for (int i = 0; i < 10; i++)
                gaps.AddRange(new[] { beat / 4, beat / 4, beat / 4, beat / 4, beat / 2, beat / 2 });

            var train = classify(accumulate(gaps).Select((t, i) => (t, new Vector2(200 + i % 2 * radius, 200))), beat);
            Assert.That(train.SkipLast(2).All(n => n.Pattern.HasFlag(NotePattern.Burst)));

            // The same rhythm with the note between far away: a jump, not a burst note.
            var jumps = classify(accumulate(gaps).Select((t, i) => (t, i % 6 == 5 ? new Vector2(400, 300) : new Vector2(200 + i % 2 * radius, 200))), beat);
            Assert.That(jumps.Where(n => n.ChainLength == 0).SkipLast(1).All(n => n.Pattern.HasFlag(NotePattern.Jump) && !n.Pattern.HasFlag(NotePattern.Burst)));

            // Two notes between: they are not on the way of one burst to the next.
            gaps.Clear();

            for (int i = 0; i < 10; i++)
                gaps.AddRange(new[] { beat / 4, beat / 4, beat / 4, beat / 4, beat / 2, beat / 2, beat / 2 });

            var apart = classify(accumulate(gaps).Select((t, i) => (t, new Vector2(200 + i % 2 * radius, 200))), beat);
            Assert.That(apart.Where(n => n.ChainLength == 0).Any(n => n.Pattern.HasFlag(NotePattern.Burst)), Is.False);
        }

        [Test]
        public void TestOneSharpTurnDoesNotCutAnAltRun()
        {
            // 1/2 at 230 BPM (130 ms) in a line, turning back every 6 notes with a move of 2.8 radii: still alternation.
            const double beat = 60_000 / 230.0;
            var moderate = classify(times(beat / 2, 48).Select((t, i) => (t, backAndForth(i, 6, 1.2f, 2.8f))), beat);
            Assert.That(moderate.Count(n => n.Pattern.HasFlag(NotePattern.Alt)), Is.GreaterThan(moderate.Length * 0.95));
            Assert.That(moderate.Any(n => n.Pattern.HasFlag(NotePattern.Jump)), Is.False);

            // With a very wide snap (8 radii) instead, that is a jump, and the runs between are too short.
            var wide = classify(times(beat / 2, 48).Select((t, i) => (t, backAndForth(i, 4, 1.2f, 8f))), beat);
            Assert.That(wide.Any(n => n.Pattern.HasFlag(NotePattern.Alt)), Is.False);
            Assert.That(wide.Count(n => n.Pattern.HasFlag(NotePattern.Jump)), Is.GreaterThanOrEqualTo(8));
        }

        [Test]
        public void TestOneLateNoteDoesNotCutAnAltRun()
        {
            // 1/2 at 205 BPM (146 ms), one note 10 ms late in a run of 9: 156 ms is over the limit of alt (150 ms).
            const double beat = 60_000 / 205.0;
            var notes = classify(times(beat / 2, 9).Select((t, i) => (i == 4 ? t + 10 : t, flowing(i, 1.2f))), beat);
            Assert.That(notes.All(n => n.Pattern.HasFlag(NotePattern.Alt)));

            // A whole pause does.
            var paused = classify(times(beat / 2, 8).Select((t, i) => (i >= 4 ? t + 100 : t, flowing(i, 1.2f))), beat);
            Assert.That(paused.Any(n => n.Pattern.HasFlag(NotePattern.Alt)), Is.False);
        }

        [TestCase(0.25, 2.8f, true, TestName = "1/4 zigzags of 2.8 radii at alt speed are a slow stream")]
        [TestCase(0.25, 3.5f, true, TestName = "1/4 zigzags of 3.5 radii at alt speed are wide alt")]
        [TestCase(0.25, 6f, false, TestName = "1/4 zigzags of 6 radii at alt speed are jumps")]
        [TestCase(0.5, 2.3f, true, TestName = "1/2 zigzags of 2.3 radii at alt speed are alt")]
        [TestCase(0.5, 2.7f, true, TestName = "1/2 zigzags of 2.7 radii at alt speed are alt")]
        [TestCase(0.5, 6f, false, TestName = "1/2 zigzags of 6 radii at alt speed are jumps")]
        public void TestSpacingDecidesBetweenAltAndSnaps(double snap, float distance, bool alt)
        {
            const double gap = 120;
            var notes = classify(times(gap, 40).Zip(zigzag(40, distance * radius)), gap / snap).Skip(2).ToArray();

            Assert.That(notes.All(n => n.AngleDegrees < PatternClassifier.FLOW_ANGLE));
            Assert.That(notes.Count(n => n.Pattern.HasFlag(NotePattern.Alt)), alt ? Is.EqualTo(notes.Length) : Is.Zero);
            Assert.That(notes.Count(n => n.Pattern.HasFlag(NotePattern.Jump)), alt ? Is.Zero : Is.EqualTo(notes.Length));
        }

        [TestCase(5, true, TestName = "Groups of 5 notes at alt speed are alt")]
        [TestCase(4, false, TestName = "Groups of 4 notes at alt speed are single-tapped")]
        public void TestSlowBurstsAreAlt(int length, bool alt)
        {
            // 1/4 at 120 BPM (125 ms), each group starting on a beat after a pause of a beat or more: too slow for bursts.
            const double beat = 60_000 / 120.0;
            var objects = Enumerable.Range(0, 10).SelectMany(g => Enumerable.Range(0, length).Select(i => ((g * 3 + i / 4.0) * beat, flowing(g * length + i, 1.2f))));
            var notes = classify(objects, beat);

            // All the notes of the groups, the first ones included, like the notes of a burst.
            Assert.That(notes.Count(n => n.Pattern.HasFlag(NotePattern.Alt)), alt ? Is.EqualTo(notes.Length) : Is.Zero);
            Assert.That(notes.Any(n => n.Pattern.HasFlag(NotePattern.Burst) || n.Pattern.HasFlag(NotePattern.Jump)), Is.False);
        }

        [Test]
        public void TestAJumpToAnAltRunIsAJump()
        {
            // Groups of 6 notes at 125 ms, a beat apart, on opposite sides of the playfield: the move to each group is a jump, the rest is alt.
            const double beat = 60_000 / 120.0;
            var objects = Enumerable.Range(0, 60).Select(i => ((i / 6 * 2.25 + i % 6 / 4.0) * beat, new Vector2(i / 6 % 2 * 350 + 20 + i % 6 * 1.2f * radius / 2, 150)));
            var notes = classify(objects, beat);

            for (int i = 0; i < notes.Length; i++)
            {
                bool first = (i + 1) % 6 == 0;
                Assert.That(notes[i].Pattern.HasFlag(NotePattern.Jump), Is.EqualTo(first), $"note {i + 1}");
                Assert.That(notes[i].Pattern.HasFlag(NotePattern.Alt), Is.EqualTo(!first), $"note {i + 1}");
            }
        }

        [Test]
        public void TestOneShorterMoveAmongJumpsIsAJump()
        {
            const double beat = 60_000 / 180.0;
            var positions = zigzag(31, 4 * radius);

            // Note 15 is 1.7 radii away from the one before.
            var shorter = classify(times(beat / 2, 30).Select((t, i) => (t, i == 15 ? positions[14] + new Vector2(0, 1.7f * radius) : positions[i < 15 ? i : i + 1])), beat);
            Assert.That(shorter[14].DistanceRadii, Is.LessThan(PatternClassifier.JUMP_MIN_DISTANCE));
            Assert.That(shorter.Skip(2).All(n => n.Pattern.HasFlag(NotePattern.Jump)));

            // Right next to it, it isn't.
            var close = classify(times(beat / 2, 30).Select((t, i) => (t, i == 15 ? positions[14] + new Vector2(0.5f * radius, 0) : positions[i < 15 ? i : i + 1])), beat);
            Assert.That(close[14].Pattern.HasFlag(NotePattern.Jump), Is.False);

            // Nor are moves of 1.7 radii all along.
            Assert.That(classify(times(beat / 2, 30).Select((t, i) => (t, zigzag(30, 1.7f * radius)[i])), beat).Any(n => n.Pattern.HasFlag(NotePattern.Jump)), Is.False);
        }

        [TestCase(90, 0.25, 4f, true, TestName = "1/4 snaps of 4 radii at 90 BPM (1/2 at 180) are jumps")]
        [TestCase(90, 0.25, 2.2f, false, TestName = "1/4 moves of 2.2 radii at 90 BPM are too slow to be jumps whatever their snap")]
        [TestCase(120, 0.25, 6f, true, TestName = "1/4 snaps of 6 radii at 120 BPM (1/2 at 240) are jumps")]
        [TestCase(120, 1.0 / 3, 4f, false, TestName = "1/3 snaps of 4 radii at 120 BPM are triplets, not jumps")]
        [TestCase(180, 0.5, 2.2f, true, TestName = "1/2 snaps of 2.2 radii at 180 BPM are jumps")]
        [TestCase(180, 1, 2.2f, true, TestName = "1/1 moves of 2.2 radii at 180 BPM are jumps")]
        [TestCase(80, 1, 2.2f, false, TestName = "1/1 moves of 2.2 radii at 80 BPM crawl")]
        [TestCase(80, 1, 6f, true, TestName = "1/1 moves of 6 radii at 80 BPM are jumps")]
        public void TestCursorSpeedDecidesWhereTheRhythmMisleads(double bpm, double snap, float distance, bool jumps)
        {
            double beat = 60_000 / bpm;
            var notes = classify(times(beat * snap, 30).Zip(zigzag(30, distance * radius)), beat);

            Assert.That(notes.Count(n => n.Pattern.HasFlag(NotePattern.Jump)), jumps ? Is.GreaterThanOrEqualTo(27) : Is.Zero);
            Assert.That(notes.Any(n => n.Pattern.HasFlag(NotePattern.Alt)), Is.False);
        }

        [Test]
        public void TestWideSlowStreamIsAlt()
        {
            // 1/4 at 125 BPM (120 ms) going straight, 3.5 radii apart: a slow spaced stream. It is alt, and not jumps because it is fast.
            const double beat = 60_000 / 125.0;
            var notes = classify(times(beat / 4, 60).Select((t, i) => (t, new Vector2(256 + 190 * MathF.Cos(i * 0.68f), 192 + 190 * MathF.Sin(i * 0.68f)))), beat);

            Assert.That(notes.Skip(2).All(n => n.DistanceRadii > PatternClassifier.ALT_MAX_DISTANCE && n.AngleDegrees > PatternClassifier.FLOW_ANGLE));
            Assert.That(notes.Skip(2).All(n => n.Pattern.HasFlag(NotePattern.Alt) && !n.Pattern.HasFlag(NotePattern.Jump)));
        }

        [Test]
        public void TestJitterIsNoRhythm()
        {
            // 1/2 notes, 4 ms early or late: one rhythm, not several (finger control needs three).
            const double beat = 60_000 / 180.0;
            int[] jitter = { 0, 2, -2, 1, -1, 2, 0, -2 };
            var notes = classify(times(beat / 2, 40).Select((t, i) => (t + jitter[i % jitter.Length], new Vector2(200 + i % 2 * radius, 200))), beat);

            Assert.That(notes.Select(n => n.BeatFraction), Is.All.EqualTo(0.5).Within(1e-9));
            Assert.That(notes.Any(n => n.Pattern.HasFlag(NotePattern.FingerControl)), Is.False);

            // Real snaps are kept apart, even close ones: 1/3 and 3/8, 1/8 and 1/6.
            double[] snaps = { 1 / 3.0, 3 / 8.0, 1 / 8.0, 1 / 6.0, 1 / 4.0, 3 / 4.0, 2 / 3.0, 1 };
            var varied = classify(accumulate(snaps.Select(s => s * beat)).Select((t, i) => (Math.Round(t), new Vector2(200 + i % 2 * radius, 200))), beat);
            Assert.That(varied.Select(n => n.BeatFraction), Is.EqualTo(snaps).Within(1e-9));

            // And what is on no snap stays as it is.
            var odd = classify(accumulate(Enumerable.Repeat(beat * 0.43, 10)).Select((t, i) => (t, new Vector2(200 + i % 2 * radius, 200))), beat);
            Assert.That(odd.Select(n => n.BeatFraction), Is.All.EqualTo(0.43).Within(1e-6));
        }

        [Test]
        public void TestGapAcrossATempoChangeIsMeasuredInBothTempos()
        {
            // 1/2 jumps at 180 BPM, then at 90 BPM from the note at 20 beats: the gap up to that note is a 1/2 of the first tempo.
            const double beat = 60_000 / 180.0;
            double[] gaps = Enumerable.Repeat(beat / 2, 40).Concat(Enumerable.Repeat(beat, 10)).ToArray();
            var positions = zigzag(gaps.Length + 1, 4 * radius);
            var beatmap = createBeatmap(accumulate(gaps).Select((t, i) => (t, positions[i])), beat);
            beatmap.Beatmap.ControlPointInfo.Add(20 * beat, new TimingControlPoint { BeatLength = beat * 2 });

            var notes = new SkillsetSegmentFinder().Analyse(beatmap).Notes;
            Assert.That(notes.Select(n => n.BeatFraction), Is.All.EqualTo(0.5).Within(1e-9));
        }

        [Test]
        public void TestLowArDoesNotFlickerWithTheNumberOfObjectsOnScreen()
        {
            // Dense 1/2 jumps at AR 8.2, with a note a 1/4 late now and then: one object less on screen for the one note that sees up to it.
            const double beat = 60_000 / 180.0;
            var gaps = Enumerable.Range(0, 80).Select(i => i % 10 == 8 ? beat * 0.75 : i % 10 == 9 ? beat * 0.25 : beat / 2);
            var positions = zigzag(81, 4 * radius);
            var beatmap = createBeatmap(accumulate(gaps).Select((t, i) => (t, positions[i])), beat, 8.2f);
            var notes = new SkillsetSegmentFinder().Analyse(beatmap).Notes.Skip(2).SkipLast(8).ToArray();

            Assert.That(notes.Any(n => n.VisibleObjects < PatternClassifier.LOW_AR_MIN_VISIBLE));
            Assert.That(notes.All(n => n.Pattern.HasFlag(NotePattern.LowAr)));
        }

        private static IEnumerable<double> times(double gap, int count) => Enumerable.Range(0, count).Select(i => i * gap);

        private static IEnumerable<double> accumulate(IEnumerable<double> gaps)
        {
            double time = 0;
            yield return time;

            foreach (double gap in gaps)
                yield return time += gap;
        }

        /// <summary>Notes this many radii apart, going round a big circle: they flow.</summary>
        private static Vector2 flowing(int i, float radii)
        {
            const float size = 150;
            float turn = 2 * MathF.Asin(radii * radius / 2 / size);
            return new Vector2(256 + size * MathF.Cos(i * turn), 192 + size * MathF.Sin(i * turn));
        }

        /// <summary>Lines of <paramref name="length"/> notes, each going back the way the one before came, <paramref name="turn"/> radii after its last note.</summary>
        private static Vector2 backAndForth(int i, int length, float step, float turn)
        {
            int line = i / length;
            int along = i % length;
            float width = (length - 1) * step * radius;

            // Each line starts at an acute angle from the end of the one before.
            float across = turn * radius * MathF.Cos(MathF.PI / 6);
            float back = turn * radius * MathF.Sin(MathF.PI / 6);
            float x = line % 2 == 0 ? along * step * radius : width - back - along * step * radius;
            return new Vector2(150 + x, 60 + (line % 4 < 2 ? line % 4 : 4 - line % 4) * across);
        }

        /// <summary>Back and forth moves of the same length, slowly drifting for notes not to be stacked.</summary>
        private static List<Vector2> zigzag(int count, float distance)
            => Enumerable.Range(0, count).Select(i => new Vector2(100 + i % 2 * distance, 100 + i * 2)).ToList();

        private static NoteFeatures[] classify(IEnumerable<(double Time, Vector2 Position)> objects, double beatLength)
            => new SkillsetSegmentFinder().Analyse(createBeatmap(objects, beatLength)).Notes.ToArray();

        private static TestWorkingBeatmap createBeatmap(IEnumerable<(double Time, Vector2 Position)> objects, double beatLength, float approachRate = 9)
        {
            var beatmap = new Beatmap
            {
                BeatmapInfo =
                {
                    Ruleset = new OsuRuleset().RulesetInfo,
                    Difficulty = { CircleSize = 4, ApproachRate = approachRate, OverallDifficulty = 8 },
                },
                HitObjects = objects.Select(o => (HitObject)new HitCircle { StartTime = o.Time, Position = o.Position }).ToList(),
            };

            beatmap.ControlPointInfo.Add(0, new TimingControlPoint { BeatLength = beatLength });
            return new TestWorkingBeatmap(beatmap);
        }
    }
}
