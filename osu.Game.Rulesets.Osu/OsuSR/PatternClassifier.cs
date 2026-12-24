// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.Collections.Generic;
using System.Linq;
using osu.Game.Beatmaps;
using osu.Game.Beatmaps.ControlPoints;
using osu.Game.Rulesets.Difficulty.Preprocessing;
using osu.Game.Rulesets.Osu.Difficulty.Preprocessing;
using osu.Game.Rulesets.Osu.Objects;
using osuTK;

namespace osu.Game.Rulesets.Osu.OsuSR
{
    /// <summary>
    /// What a single note is, as a pattern. A note can be several of these at once (a spaced stream note is also a stream note, for example).
    /// </summary>
    [Flags]
    public enum NotePattern
    {
        None = 0,

        /// <summary>
        /// A 1/2 to 1/1 move of 2+ radii, slower than stream speed (it may land on the first note of a burst): a snap (angle under <see cref="PatternClassifier.FLOW_ANGLE"/>) at any speed,
        /// a move of <see cref="PatternClassifier.ALT_MAX_DISTANCE"/>+ radii at any speed, or any angle when slow enough to be single-tapped.
        /// A moderate flowing move in an alt run is <see cref="Alt"/> instead (never both).
        /// The cursor speed corrects the rhythm where a map's tempo misleads it: a crawling 1/1 (under <see cref="PatternClassifier.JUMP_MIN_SPEED"/>) is no jump,
        /// a fast move (<see cref="PatternClassifier.JUMP_FAST_SPEED"/>+) is one on any straight snap.
        /// </summary>
        Jump = 1 << 0,

        /// <summary>
        /// Part of a chain of 2 to 8 notes at stream speed (gaps up to <see cref="PatternClassifier.STREAM_MAX_DELTA"/>), or the single close 1/2 note between two such chains
        /// (of <see cref="PatternClassifier.BURST_TRAIN_MIN_CHAIN"/>+ notes). Never together with <see cref="Alt"/>.
        /// </summary>
        Burst = 1 << 1,

        /// <summary>Part of a chain of 9+ notes at stream speed, spaced ones included.</summary>
        Stream = 1 << 2,

        /// <summary>A <see cref="Stream"/> note where the stream is widely spaced (always a stream note too).</summary>
        SpacedStream = 1 << 3,

        /// <summary>Part of a stream of <see cref="PatternClassifier.DEATHSTREAM_LENGTH"/>+ notes (the long streams option).</summary>
        Deathstream = 1 << 4,

        /// <summary>
        /// A note coming after a gap of <see cref="PatternClassifier.STREAM_MAX_DELTA"/> to <see cref="PatternClassifier.ALT_MAX_DELTA"/> ms (too fast to single-tap, slower than a stream),
        /// in a run of at least <see cref="PatternClassifier.ALT_MIN_LENGTH"/> notes without a slower gap or a jump, or the first note of such a run (unless a jump leads to it).
        /// Whatever the snap (1/2, 1/3, slow 1/4).
        /// </summary>
        Alt = 1 << 5,

        /// <summary>
        /// A note whose rhythm, not its spacing or its speed, is the difficulty (never in streams of <see cref="PatternClassifier.STREAM_LENGTH"/>+ notes):
        /// <list type="bullet">
        /// <item>a triplet snap (1/3, 1/6, 2/3), outside stream-speed chains and wide jumps (2+ radii at jump rhythm), or anywhere among straight snaps (1/4, 1/2, 3/4);</item>
        /// <item>a syncopation: a note on a 1/4 or 3/4 of the beat held for 1/2 or more (alone, or ending a double or a triple), not a wide jump;</item>
        /// <item>a rhythm change outside stream-speed chains and wide jumps, among at least <see cref="PatternClassifier.FC_MIN_RHYTHMS"/> different gaps.</item>
        /// </list>
        /// </summary>
        FingerControl = 1 << 6,

        /// <summary>
        /// Structure complexity: a faster note that is further away (spacing going against the rhythm), a slider with a complex shape,
        /// a moderate slider velocity change, or a slider that ends off the beat grid.
        /// </summary>
        Tech = 1 << 7,

        /// <summary>A kickslider, a buzz slider, or a slider with an extreme velocity change.</summary>
        SpecialSlider = 1 << 8,

        /// <summary>Low approach rate for the tempo, with many objects on screen (outside streams, whose notes read themselves).</summary>
        LowAr = 1 << 9,

        /// <summary>
        /// Visible together with objects that sit on or next to it but come a beat or more later (stacks, pile-ups, back-and-forth).
        /// Telling which circle is which is the reading difficulty, whatever the approach rate.
        /// </summary>
        Overlap = 1 << 10,
    }

    /// <summary>
    /// Measurements of a note relative to the previous one.
    /// </summary>
    /// <param name="BeatFraction">Time since the previous note's start, in beats (0.5 = 1/2, 0.25 = 1/4). Does not depend on the clock rate.</param>
    /// <param name="DeltaTime">Time since the previous note's start, in ms as played (with the clock rate of DT/HT applied).</param>
    /// <param name="DistanceRadii">Distance from the previous note (from its end for sliders), in circle radii.</param>
    /// <param name="AngleDegrees">Angle at the previous note between the incoming and outgoing moves. 180 = straight line, 0 = back and forth.</param>
    /// <param name="ChainLength">Number of notes in the stream-speed chain this note belongs to, or 0.</param>
    /// <param name="VisibleObjects">Objects on screen when this note has to be hit.</param>
    /// <param name="OverlapCount">Visible objects close to this note that come at least a beat after it.</param>
    /// <param name="Pattern">What this note is.</param>
    public readonly record struct NoteFeatures(
        double BeatFraction, double DeltaTime, double DistanceRadii, double? AngleDegrees, int ChainLength, int VisibleObjects, int OverlapCount, NotePattern Pattern);

    /// <summary>
    /// Labels every note of a map with the <see cref="NotePattern"/>s it belongs to, using simple rules on rhythm (in beats and in ms), distance (in radii) and angles.
    /// </summary>
    /// <remarks>
    /// Thresholds come from community classifiers (mainly AliKhairy/osu-beatmap-classifier's feature spec) and are meant to be tuned by playing.
    /// Speeds (streams, alt) are in ms as played, so DT and HT change them; rhythms (jumps, finger control, sliders) are in beats, which don't.
    /// </remarks>
    public static class PatternClassifier
    {
        /// <summary>
        /// Gaps up to this (ms, as played) are stream speed: 1/4 at 143 BPM and faster, 1/3 at 190 BPM and faster.
        /// Below about 140 BPM, 1/4 is played like fast 1/2 (alt), and that is where players stop calling it a stream.
        /// </summary>
        public const double STREAM_MAX_DELTA = 105;

        /// <summary>
        /// Gaps up to this (ms, as played) are too fast to single-tap for most players: 1/2 at 200 BPM. Between this and <see cref="STREAM_MAX_DELTA"/> is alt.
        /// 125 ms (1/2 at 240 BPM) is only out of reach for single-tapping of the strongest tappers; 170 ms (1/2 at 176 BPM) is single-tapped by most.
        /// </summary>
        public const double ALT_MAX_DELTA = 150;

        /// <summary>
        /// Notes needed in a run without a gap above <see cref="ALT_MAX_DELTA"/> for its alt-speed notes to be <see cref="NotePattern.Alt"/>:
        /// about 0.5 to 0.6 s of non-stop tapping. Shorter runs can be single-tapped in a burst of effort.
        /// </summary>
        /// <remarks>
        /// OSU SR: was 6, which left the slow version of the most common burst (5 notes from beat to beat, 1/4 at 100 to 142 BPM) without any label:
        /// too slow for a burst, too short for alt. Triples and groups of 4 still aren't alt.
        /// </remarks>
        public const int ALT_MIN_LENGTH = 5;

        /// <summary>
        /// A flowing 1/2 to 1/1 move at alt speed this long (radii) or longer is a jump, not alt: flow aim decides, not the tapping.
        /// </summary>
        /// <remarks>
        /// OSU SR: alt notes of the test maps are 1.3 to 1.5 radii (median), 2.4 to 2.8 at the 90th percentile; with DT, the 1/2 jumps of jump maps
        /// become alt speed at 3 to 5 radii (median), which players call (fast) jumps. 3 radii keeps flowing alt (a big circle at 2.1 radii, spaced alt)
        /// and moves the wide flowing jumps to Jumps.
        /// </remarks>
        public const double ALT_MAX_DISTANCE = 3;

        /// <summary>
        /// A 1/2 to 1/1 snap (angle under <see cref="FLOW_ANGLE"/>) at alt speed this long (radii) or longer is a jump, not alt. On a 1/4, it takes <see cref="ALT_MAX_DISTANCE"/>.
        /// </summary>
        /// <remarks>
        /// OSU SR: was <see cref="JUMP_MIN_DISTANCE"/> for all of them. Notes at 2 radii touch each other: at alt speed, zigzagging between them is a slow stream, tapping, not aim.
        /// As a 1/4 (a stream of a 100 to 142 BPM map) they were alt until any 1/4 could be a jump from its speed (<see cref="JUMP_FAST_SPEED"/>), and one of them
        /// cut the run around it: most of the alt that went missing. Snaps of 3 radii and more, half a circle apart, are jumps on any straight snap.
        /// </remarks>
        public const double ALT_SNAP_DISTANCE = 2.5;

        /// <summary>Jumps are between 1/2 and 1/1 (a bit of tolerance on each side).</summary>
        public const double JUMP_MIN_BEAT_FRACTION = 0.40;

        public const double JUMP_MAX_BEAT_FRACTION = 1.10;

        /// <summary>Minimum distance (radii) of a jump, or of a spaced stream step.</summary>
        public const double JUMP_MIN_DISTANCE = 2;

        /// <summary>
        /// Slowest cursor (radii per second, as played) of a jump: 2 radii in a 1/1 at 180 BPM, 3 in a 1/1 at 120 BPM.
        /// </summary>
        /// <remarks>OSU SR: 1/1 moves of slow maps had time to spare (2 radii in 600 ms at 100 BPM) and were jumps all the same.</remarks>
        public const double JUMP_MIN_SPEED = 6;

        /// <summary>
        /// From this cursor speed (radii per second, as played), a move of jump distance is a jump whatever its (straight) snap: 3 radii (<see cref="ALT_MAX_DISTANCE"/>) in a 1/2 at 180 BPM.
        /// </summary>
        /// <remarks>
        /// OSU SR: maps timed at half their tempo have their jumps on 1/4 (167 ms at 90 BPM), and 1/2 jumps at 240 BPM are 1/4 at 120: they were nothing, or alt.
        /// Alt is about ms, so what takes a move out of it can't be about beats only.
        /// </remarks>
        public const double JUMP_FAST_SPEED = 18;

        /// <summary>Moves slower than this (ms, as played: a 1/1 at 120 BPM) are only jumps from their rhythm: <see cref="JUMP_FAST_SPEED"/> doesn't make one of the first move after a pause.</summary>
        public const double JUMP_FAST_MAX_DELTA = 500;

        /// <summary>A single move of at least this distance (radii) between jumps is one of them: a run of jumps with one a bit shorter is a run of jumps.</summary>
        public const double JUMP_HOLD_DISTANCE = 1.5;

        /// <summary>
        /// A single gap at most this many times over the limit of a speed (stream, alt), between gaps within it, doesn't break the run: 115 ms in a stream, 165 ms in alt.
        /// </summary>
        public const double SPEED_HOLD = 1.1;

        /// <summary>...as long as it is at most this many times the gap before or after it: a late note is, a 1/3 in 1/4 (1.33) is another rhythm.</summary>
        public const double SPEED_HOLD_NEIGHBOUR = 1.25;

        /// <summary>
        /// A gap within this (ms, in map time) of a usual snap is that snap. Files keep whole ms (up to 1 ms off for a gap), and hand-placed or converted notes a few more.
        /// It is under half of what separates 1/3 from 3/8 up to 250 BPM, and the nearest snap is taken.
        /// </summary>
        public const double SNAP_TOLERANCE = 5;

        /// <summary>Shortest burst that takes in the single 1/2 note between it and the next one. (Two notes are a double: doubles among 1/2 are not a train of bursts.)</summary>
        public const int BURST_TRAIN_MIN_CHAIN = 3;

        /// <summary>Moves at least this open (degrees) flow, tighter ones are snaps. Only decides between <see cref="NotePattern.Jump"/> and <see cref="NotePattern.Alt"/> at alt speed.</summary>
        public const double FLOW_ANGLE = 110;

        public const int STREAM_LENGTH = 9;

        public const int DEATHSTREAM_LENGTH = 33;

        /// <summary>
        /// A stream becomes spaced where at least this share of its last steps (over <see cref="SPACED_WINDOW"/> steps) are 2+ radii,
        /// and stops being spaced under <see cref="SPACED_EXIT"/>: a stream whose spacing hovers around half doesn't flip at every note.
        /// </summary>
        public const double SPACED_ENTER = 0.6;

        public const double SPACED_EXIT = 0.4;

        public const int SPACED_WINDOW = 8;

        /// <summary>
        /// Preempt (ms, as played) at or above which a note can be low AR (AR 9). Above AR 9, nobody calls it low, whatever the tempo.
        /// </summary>
        /// <remarks>OSU SR: was AR 8.5 (675 ms) for every tempo, which only easy maps use: the hard maps' low AR is AR 9 at a high tempo.</remarks>
        public const double LOW_AR_PREEMPT = 600;

        /// <summary>
        /// The approach time must also be at least this many beats: low AR is low for the tempo. AR 9 at 180 BPM (1.8 beats) is what most hard maps use,
        /// AR 9 from 190 BPM, AR 8.5 from 170 BPM and AR 8 from 152 BPM show more of what comes than usual. In beats, so DT and HT don't change it
        /// (they change the preempt in ms, which <see cref="LOW_AR_PREEMPT"/> is about).
        /// </summary>
        public const double LOW_AR_MIN_BEATS = 1.9;

        /// <summary>
        /// Objects on screen (the note itself included) needed for a low AR note to be a reading challenge: 1/2 at 180 BPM with AR 8 shows 5.
        /// A low AR on a sparse part is not hard to read.
        /// </summary>
        public const int LOW_AR_MIN_VISIBLE = 5;

        /// <summary>Visible objects within this many radii of a note, and a beat or more later, overlap it.</summary>
        public const double OVERLAP_DISTANCE = 2.5;

        /// <summary>An overlapping object comes at least this fraction of a beat after the note (a bit under a full beat, for rounding).</summary>
        public const double OVERLAP_MIN_BEAT_FRACTION = 0.95;

        /// <summary>Overlapping objects needed for a note to count as <see cref="NotePattern.Overlap"/>.</summary>
        /// <remarks>
        /// OSU SR: was 2. At the approach rates of hard maps (about 1.6 beats of approach time), at most one or two objects a beat or more later are on screen at all,
        /// so two of them on the note only happened with low approach rates, in easy maps. One object a beat or more later sitting on the note is already
        /// two circles to tell apart.
        /// </remarks>
        public const int OVERLAP_MIN_COUNT = 1;

        /// <summary>A kickslider lasts at most this (beats): 1/4, with tolerance. It has no repeat and moves at least a radius.</summary>
        public const double KICKSLIDER_MAX_BEATS = 0.30;

        /// <summary>A buzz slider repeats at least twice, each span lasting at most this (beats): 1/8, with tolerance.</summary>
        public const double BUZZ_SPAN_MAX_BEATS = 0.13;

        /// <summary>A slider velocity this many times the map's usual one (or the previous slider's), or as many times slower, is extreme.</summary>
        public const double EXTREME_VELOCITY_RATIO = 2;

        /// <summary>A slider velocity this many times the previous slider's (but not extreme) is a tech velocity change.</summary>
        /// <remarks>OSU SR: was 1.3. A fifth faster or slower is already felt (and has to be followed) from one slider to the next.</remarks>
        public const double TECH_VELOCITY_RATIO = 1.2;

        /// <summary>A slider whose path turns this much in total (degrees) has a complex shape (a plain curve turns 180 or less, an S-curve about 180).</summary>
        /// <remarks>OSU SR: was 270 (only very wiggly sliders). A bit more than an S (a hook at its end, a curve that comes back) already has to be followed.</remarks>
        public const double TECH_SLIDER_TURN = 225;

        /// <summary>A note at least this much faster than the previous one (share of the previous gap)...</summary>
        public const double TECH_FASTER = 0.85;

        /// <summary>...and this many times further away than the previous move (and a jump) goes against the rhythm.</summary>
        /// <remarks>OSU SR: was 1.3. A fifth further while faster already goes against the rhythm (the move should be shorter, not longer).</remarks>
        public const double TECH_FURTHER = 1.2;

        /// <summary>A gap this much longer or shorter than the previous one (share of the shorter) is a rhythm change.</summary>
        public const double FC_RHYTHM_CHANGE = 0.15;

        /// <summary>Notes looked at around a note (before it, and after it for triplets) to tell whether its rhythm is varied.</summary>
        /// <remarks>OSU SR: 8 notes is two beats of 1/4, four of 1/2: a phrase.</remarks>
        public const int FC_WINDOW = 8;

        /// <summary>
        /// Different gaps the last <see cref="FC_WINDOW"/> notes must have for a rhythm change to be finger control.
        /// </summary>
        /// <remarks>
        /// OSU SR: 3, because 2 is what every jump map has (1/2 jumps and a 1/1 at the end of each phrase) and every burst map too (1/4 bursts between 1/2 notes):
        /// a rhythm change between the two is what the map always does, not a rhythm to control. 1/2, 3/4 and 1/1 (or 1/4 doubles among 1/2 and 1/1) is.
        /// </remarks>
        public const int FC_MIN_RHYTHMS = 3;

        /// <summary>
        /// Longest stream-speed chain (a double, a triple) whose off-beat last note is a syncopation. Longer bursts are bursts: their tapping is the difficulty.
        /// </summary>
        public const int FC_MAX_SYNCOPATED_CHAIN = 3;

        /// <summary>Notes further apart than this (ms) don't form any pattern together.</summary>
        private const double max_active_delta = 2000;

        /// <param name="beatmap">The playable beatmap the objects come from (for timing points).</param>
        /// <param name="objects">Difficulty objects in order, as processed by the difficulty calculator.</param>
        public static NoteFeatures[] Classify(IBeatmap beatmap, IReadOnlyList<DifficultyHitObject> objects)
        {
            int count = objects.Count;
            var result = new NoteFeatures[count];

            if (count == 0)
                return result;

            var notes = objects.Cast<OsuDifficultyHitObject>().ToArray();
            var bases = notes.Select(n => (OsuHitObject)n.BaseObject).ToArray();

            double[] beatFraction = new double[count];
            double[] delta = new double[count];
            // The gap as played (ms) its snap stands for: the same as delta but for a few ms, without the jitter. What speeds are decided on.
            double[] pace = new double[count];
            double[] distance = new double[count];
            double?[] angle = new double?[count];
            bool[] active = new bool[count];

            for (int i = 0; i < count; i++)
            {
                var previous = (OsuHitObject)notes[i].LastObject;
                double beatLength = beatmap.ControlPointInfo.TimingPointAt(bases[i].StartTime).BeatLength;

                delta[i] = notes[i].DeltaTime;
                pace[i] = delta[i];
                beatFraction[i] = double.PositiveInfinity;

                if (beatLength > 0)
                {
                    double beats = beatsBetween(beatmap.ControlPointInfo, previous.StartTime, bases[i].StartTime);
                    beatFraction[i] = snapped(beats, beatLength);

                    if (beats > 0)
                        pace[i] = delta[i] * beatFraction[i] / beats;
                }

                distance[i] = notes[i].LazyJumpDistance / OsuDifficultyHitObject.NORMALISED_RADIUS;
                angle[i] = notes[i].Angle * 180 / Math.PI;
                active[i] = bases[i] is not Spinner && previous is not Spinner && notes[i].DeltaTime * notes[i].ClockRate <= max_active_delta;
            }

            // Stream-speed chains. A chain of N notes has N-1 fast transitions; the note before the first fast transition starts the chain.
            int[] chainLength = new int[count];
            bool[] spaced = new bool[count];
            // OSU SR: (a ms more for 1/4 and 1/3: at 142 BPM, 1/4 is 105 or 106 ms in a file, and every other note of a burst used to be out of it.)
            bool[] streamStep = held(i => active[i] && pace[i] <= STREAM_MAX_DELTA + (jumpRhythm(i) ? 0 : 1), i => active[i] && heldSpeed(i, STREAM_MAX_DELTA), 1);

            foreach (var (start, end) in runs(i => streamStep[i]))
            {
                int transitions = end - start;

                // Spaced or not along the chain, from its last steps (the first ones: its first steps), with hysteresis.
                int firstWindowEnd = start + Math.Min(SPACED_WINDOW, transitions) - 1;
                bool isSpaced = spacedShare(start, firstWindowEnd) >= 0.5;

                for (int t = start; t < end; t++)
                {
                    double local = spacedShare(Math.Max(start, t - SPACED_WINDOW + 1), Math.Max(t, firstWindowEnd));

                    if (isSpaced ? local < SPACED_EXIT : local >= SPACED_ENTER)
                        isSpaced = !isSpaced;

                    spaced[t] = isSpaced;
                }

                // The note before the first fast transition, when it is in the list, belongs to the chain (and is spaced like the first step).
                if (start > 0)
                    spaced[start - 1] = spaced[start];

                for (int j = Math.Max(0, start - 1); j < end; j++)
                    chainLength[j] = transitions + 1;
            }

            // Runs too fast to single-tap: no gap above the alt limit, long enough to need alternating.
            // OSU SR: a jump at alt speed (see altSpeedJump) breaks the run: jumps aren't alternation, and a run cut by jumps must be long enough without them.
            // OSU SR: but not a single one among flowing notes, unless it is wide: one sharper turn is still alternation. Nor does a single gap a bit too long.
            bool[] inAltRun = new bool[count];
            bool[] altStep = held(i => active[i] && within(pace[i], ALT_MAX_DELTA) && !altSpeedJump(i),
                i => active[i] && (altSpeedJump(i) ? distance[i] < ALT_MAX_DISTANCE : distance[i] < JUMP_MIN_DISTANCE && heldSpeed(i, ALT_MAX_DELTA)), 2);

            // (Like a stream, a run starts with the note before its first alt-speed gap, however long it took to get there.)
            foreach (var (start, end) in runs(i => altStep[i]))
            {
                if (end - start + 1 < ALT_MIN_LENGTH)
                    continue;

                for (int j = Math.Max(0, start - 1); j < end; j++)
                    inAltRun[j] = true;
            }

            double medianVelocity = median(bases.OfType<Slider>().Select(s => s.Velocity));
            double? previousSliderVelocity = null;

            int visibleEnd = 0;

            for (int i = 0; i < count; i++)
            {
                var pattern = NotePattern.None;
                var current = bases[i];
                double beatLength = beatmap.ControlPointInfo.TimingPointAt(current.StartTime).BeatLength;
                int chain = chainLength[i];

                // Objects on screen when this one is hit: the ones that started fading in, not yet hit.
                visibleEnd = Math.Max(visibleEnd, i);
                while (visibleEnd + 1 < count && bases[visibleEnd + 1].StartTime - bases[visibleEnd + 1].TimePreempt <= current.StartTime)
                    visibleEnd++;
                int visible = visibleEnd - i + 1;

                int overlaps = 0;

                if (beatLength > 0)
                {
                    for (int j = i + 1; j <= visibleEnd; j++)
                    {
                        if (bases[j].StartTime - current.StartTime >= beatLength * OVERLAP_MIN_BEAT_FRACTION && (bases[j].StackedPosition - current.StackedPosition).Length <= OVERLAP_DISTANCE * current.Radius)
                            overlaps++;
                    }
                }

                // A stream sits on top of its own notes all the time: that is not a reading challenge, so streams never count as overlaps.
                if (overlaps >= OVERLAP_MIN_COUNT && chain < STREAM_LENGTH)
                    pattern |= NotePattern.Overlap;

                if (chain >= 2)
                {
                    if (chain < STREAM_LENGTH)
                        pattern |= NotePattern.Burst;
                    else
                    {
                        // Every stream note is a stream, the widely spaced ones are spaced streams too (a spaced stream part is a streams part).
                        pattern |= NotePattern.Stream;

                        if (spaced[i])
                            pattern |= NotePattern.SpacedStream;

                        if (chain >= DEATHSTREAM_LENGTH)
                            pattern |= NotePattern.Deathstream;
                    }
                }

                // Without an angle (first moves, after spinners) a move can't be told snap or flow, so it is no jump.
                // At alt speed, a wide move is a jump (aim decides) and a moderate one is alt (the tapping decides): never both.
                // (The jumps that a run of alt holds are alt: altStep leaves the others out. The first note of a run is alt too, unless the move to it is a jump.)
                bool jump = jumpMove(i) && angle[i] != null;

                if (inAltRun[i] && chain == 0 && (altStep[i] || !jump))
                    pattern |= NotePattern.Alt;
                else if (jump)
                    pattern |= NotePattern.Jump;

                if (active[i])
                {
                    double fraction = beatFraction[i];

                    if (isFingerControl(i))
                        pattern |= NotePattern.FingerControl;

                    // Spacing against the rhythm: faster than the previous note, and a jump clearly further than the previous move.
                    bool againstRhythm = i > 0 && active[i - 1] && fraction <= JUMP_MAX_BEAT_FRACTION
                                         && pace[i] <= pace[i - 1] * TECH_FASTER
                                         && distance[i] >= JUMP_MIN_DISTANCE && distance[i] >= Math.Max(distance[i - 1], 0.5) * TECH_FURTHER;

                    if (againstRhythm && chain < STREAM_LENGTH)
                        pattern |= NotePattern.Tech;

                    // (The preempt in beats doesn't depend on the clock rate: both are from the map's own times.)
                    bool longApproach = notes[i].Preempt >= LOW_AR_PREEMPT && beatLength > 0 && current.TimePreempt / beatLength >= LOW_AR_MIN_BEATS;

                    if (longApproach && visible >= LOW_AR_MIN_VISIBLE && chain < STREAM_LENGTH)
                        pattern |= NotePattern.LowAr;
                }

                if (current is Slider slider && beatLength > 0)
                {
                    double pathRadii = slider.Path.Distance / slider.Radius;
                    double spanBeats = slider.SpanDuration / beatLength;

                    bool buzz = slider.RepeatCount >= 2 && spanBeats <= BUZZ_SPAN_MAX_BEATS;
                    bool kick = slider.RepeatCount == 0 && spanBeats <= KICKSLIDER_MAX_BEATS && pathRadii >= 1;

                    double velocityChange = previousSliderVelocity is double before && before > 0 && slider.Velocity > 0 ? Math.Max(slider.Velocity / before, before / slider.Velocity) : 1;
                    double velocityOffMedian = medianVelocity > 0 && slider.Velocity > 0 ? Math.Max(slider.Velocity / medianVelocity, medianVelocity / slider.Velocity) : 1;
                    bool extremeVelocity = pathRadii >= 1 && (velocityChange >= EXTREME_VELOCITY_RATIO || velocityOffMedian >= EXTREME_VELOCITY_RATIO);

                    if (buzz || kick || extremeVelocity)
                        pattern |= NotePattern.SpecialSlider;

                    if (!buzz && !extremeVelocity && pathRadii >= 1)
                    {
                        bool velocityStep = velocityChange >= TECH_VELOCITY_RATIO;
                        bool complexShape = pathRadii >= JUMP_MIN_DISTANCE && totalTurn(slider) >= TECH_SLIDER_TURN;
                        bool offGrid = spanBeats >= 0.25 && !onGrid(spanBeats);

                        if (velocityStep || complexShape || offGrid)
                            pattern |= NotePattern.Tech;
                    }

                    previousSliderVelocity = slider.Velocity;
                }

                result[i] = new NoteFeatures(beatFraction[i], delta[i], distance[i], angle[i], chain, visible, overlaps, pattern);
            }

            holdSingleNotes();
            return result;

            // OSU SR: one note doesn't change what a run is. A note that misses its neighbours' pattern by a little, between notes that have it, has it too.
            // (From the labels before any of this, so nothing spreads from note to note.)
            void holdSingleNotes()
            {
                var patterns = result.Select(n => n.Pattern).ToArray();

                bool has(int k, NotePattern pattern) => k >= 0 && k < count && patterns[k].HasFlag(pattern);
                bool between(int k, NotePattern pattern) => has(k - 1, pattern) && has(k + 1, pattern) && (has(k - 2, pattern) || has(k + 2, pattern));
                bool inBurst(int k) => k >= 0 && k < count && chainLength[k] >= BURST_TRAIN_MIN_CHAIN && chainLength[k] < STREAM_LENGTH;

                for (int i = 0; i < count; i++)
                {
                    const NotePattern notes_of_their_own = NotePattern.Jump | NotePattern.Burst | NotePattern.Stream | NotePattern.Alt;
                    var added = NotePattern.None;

                    if (!active[i])
                        continue;

                    if ((patterns[i] & notes_of_their_own) == 0)
                    {
                        // A jump a bit short among jumps.
                        if (between(i, NotePattern.Jump) && angle[i] != null && distance[i] >= JUMP_HOLD_DISTANCE && jumpRhythm(i) && cursorSpeed(i) >= JUMP_MIN_SPEED)
                            added |= NotePattern.Jump;
                        // The one 1/2 note between two bursts, on the way from one to the other: the train goes on.
                        else if (inBurst(i - 1) && inBurst(i + 1) && active[i + 1] && beatFraction[i] <= 0.55 && beatFraction[i + 1] <= 0.55
                                 && distance[i] < JUMP_MIN_DISTANCE && distance[i + 1] < JUMP_MIN_DISTANCE)
                            added |= NotePattern.Burst;
                    }

                    // The number of objects on screen goes up and down by one with the rhythm.
                    if (has(i - 1, NotePattern.LowAr) && has(i + 1, NotePattern.LowAr) && !has(i, NotePattern.LowAr)
                        && result[i].VisibleObjects >= LOW_AR_MIN_VISIBLE - 1 && chainLength[i] < STREAM_LENGTH)
                        added |= NotePattern.LowAr;

                    if (added != NotePattern.None)
                        result[i] = result[i] with { Pattern = patterns[i] | added };
                }
            }

            double spacedShare(int from, int to) => (double)Enumerable.Range(from, to - from + 1).Count(k => distance[k] >= JUMP_MIN_DISTANCE) / (to - from + 1);

            // A move at alt speed that aim decides: a wide snap (under FLOW_ANGLE, see ALT_SNAP_DISTANCE), or any move of ALT_MAX_DISTANCE or more at jump rhythm.
            // (Flowing 1/4 at that speed is a slow stream, however wide: that is alt.)
            bool altSpeedJump(int k) => jumpMove(k) && within(pace[k], ALT_MAX_DELTA) && angle[k] != null && (jumpRhythm(k)
                ? distance[k] >= (angle[k] < FLOW_ANGLE ? ALT_SNAP_DISTANCE : ALT_MAX_DISTANCE)
                : angle[k] < FLOW_ANGLE && distance[k] >= ALT_MAX_DISTANCE);

            // A move that aim decides: jump spacing at jump rhythm (snap or flow, at any speed slower than streams).
            bool wideMove(int k) => active[k] && !streamStep[k] && distance[k] >= JUMP_MIN_DISTANCE && jumpRhythm(k);

            bool jumpRhythm(int k) => beatFraction[k] >= JUMP_MIN_BEAT_FRACTION && beatFraction[k] <= JUMP_MAX_BEAT_FRACTION;

            // A move of jump spacing, slower than streams, that has the rhythm of a jump and isn't too slow for one, or is fast whatever its rhythm
            // (but a triplet: a map timed at half or twice its tempo has straight snaps, and a triplet is a rhythm to control).
            bool jumpMove(int k) => active[k] && !streamStep[k] && distance[k] >= JUMP_MIN_DISTANCE
                                    && (jumpRhythm(k) ? cursorSpeed(k) >= JUMP_MIN_SPEED : !isOddSnap(beatFraction[k]) && pace[k] <= JUMP_FAST_MAX_DELTA && cursorSpeed(k) >= JUMP_FAST_SPEED);

            // Radii per second, as played.
            double cursorSpeed(int k) => pace[k] > 0 ? distance[k] * 1000 / pace[k] : 0;

            // Whether a gap over a speed's limit is close enough to it, and to the gaps around it, to be a late note rather than a pause.
            bool heldSpeed(int k, double limit) => pace[k] <= limit * SPEED_HOLD && pace[k] <= Math.Max(pace[k - 1], pace[k + 1]) * SPEED_HOLD_NEIGHBOUR;

            // The notes that match, and the single ones that nearly do between notes that match (this many on each side).
            bool[] held(Func<int, bool> matches, Func<int, bool> nearly, int neighbours)
            {
                bool[] plain = Enumerable.Range(0, count).Select(matches).ToArray();
                bool[] all = (bool[])plain.Clone();

                for (int i = neighbours; i < count - neighbours; i++)
                {
                    if (!plain[i] && Enumerable.Range(1, neighbours).All(n => plain[i - n] && plain[i + n]) && nearly(i))
                        all[i] = true;
                }

                return all;
            }

            // OSU SR: finger control is what is left when the rhythm, not the spacing or the stream speed, is the difficulty.
            // It used to be any rhythm change (1/2 then 1/1) or odd snap outside streams: almost every note of a jump map or of a burst map got it.
            bool isFingerControl(int k)
            {
                double fraction = beatFraction[k];
                int chain = chainLength[k];

                if (!active[k] || fraction > JUMP_MAX_BEAT_FRACTION || chain >= STREAM_LENGTH)
                    return false;

                bool wide = wideMove(k);

                // Triplets (1/3, 1/6, 2/3) on their own. In a burst or on a wide jump, only among straight snaps (1/4, 1/2, 3/4): a 1/3 burst in a 1/3 part is a burst,
                // a 2/3 jump among 1/3 notes a jump, but a triplet among straight snaps is a rhythm to control whatever carries it.
                if (isOddSnap(fraction) && ((!wide && chain == 0) || straightSnapNear(k)))
                    return true;

                if (wide)
                    return false;

                // Syncopation: a note on a 1/4 or 3/4 of the beat, held for at least 1/2 (the end of a double or a triple, a note between beats).
                if (chain <= FC_MAX_SYNCOPATED_CHAIN && isSyncopated(k))
                    return true;

                // A rhythm change outside stream-speed chains, among varied rhythms: one 1/2 to 1/1 change (or the note after a burst) isn't finger control.
                bool rhythmChanged = k > 0 && active[k - 1] && Math.Abs(fraction - beatFraction[k - 1]) > FC_RHYTHM_CHANGE * Math.Min(fraction, beatFraction[k - 1]);
                return rhythmChanged && chain == 0 && distinctRhythms(k) >= FC_MIN_RHYTHMS;
            }

            bool straightSnapNear(int k)
            {
                for (int j = Math.Max(0, k - FC_WINDOW); j <= Math.Min(count - 1, k + FC_WINDOW); j++)
                {
                    if (active[j] && beatFraction[j] <= JUMP_MAX_BEAT_FRACTION && near(beatFraction[j], 4) && !near(beatFraction[j], 3))
                        return true;
                }

                return false;
            }

            bool isSyncopated(int k)
            {
                if (k + 1 >= count || !active[k + 1] || beatFraction[k + 1] < 0.45)
                    return false;

                var timingPoint = beatmap.ControlPointInfo.TimingPointAt(bases[k].StartTime);

                if (timingPoint.BeatLength <= 0)
                    return false;

                double phase = (bases[k].StartTime - timingPoint.Time) / timingPoint.BeatLength;
                phase -= Math.Floor(phase);
                return near(phase, 4) && !near(phase, 2);
            }

            // How many different gaps (in 1/24 of a beat) the last few notes have, up to 1/1.
            int distinctRhythms(int k)
            {
                var seen = new HashSet<long>();

                for (int j = Math.Max(1, k - FC_WINDOW + 1); j <= k; j++)
                {
                    if (active[j] && beatFraction[j] <= JUMP_MAX_BEAT_FRACTION)
                        seen.Add((long)Math.Round(beatFraction[j] * 24));
                }

                return seen.Count;
            }

            // Maximal runs of consecutive notes whose transition (from the previous note) matches, as [start, end) of transition indices.
            IEnumerable<(int Start, int End)> runs(Func<int, bool> matches)
            {
                for (int i = 0; i < count;)
                {
                    if (!matches(i))
                    {
                        i++;
                        continue;
                    }

                    int start = i;
                    while (i < count && matches(i))
                        i++;

                    yield return (start, i);
                }
            }
        }

        /// <summary>Whether a gap (ms) is within a speed's limit, rounding aside.</summary>
        private static bool within(double gap, double limit) => gap <= limit + 0.05;

        /// <summary>The beats between two times, each tempo counted for the time it lasts (a note right after a tempo change is not a gap in the new tempo).</summary>
        private static double beatsBetween(ControlPointInfo controlPoints, double from, double to)
        {
            var timingPoint = controlPoints.TimingPointAt(from);

            if (ReferenceEquals(timingPoint, controlPoints.TimingPointAt(to)) || timingPoint.BeatLength <= 0)
                return (to - from) / controlPoints.TimingPointAt(to).BeatLength;

            double beats = 0;

            foreach (var next in controlPoints.TimingPoints)
            {
                if (next.Time <= from || next.BeatLength <= 0)
                    continue;

                if (next.Time >= to)
                    break;

                beats += (next.Time - from) / timingPoint.BeatLength;
                from = next.Time;
                timingPoint = next;
            }

            return beats + (to - from) / timingPoint.BeatLength;
        }

        /// <summary>The usual snap (multiples of 1/8 and 1/6 of a beat) a gap in beats stands for, within <see cref="SNAP_TOLERANCE"/>, or the gap as it is.</summary>
        private static double snapped(double beats, double beatLength)
        {
            // In 1/24 of a beat, 1/8 is 3 and 1/6 is 4.
            double units = beats * 24;
            double nearest = Math.Round(units / 3) * 3;

            if (Math.Abs(Math.Round(units / 4) * 4 - units) < Math.Abs(nearest - units))
                nearest = Math.Round(units / 4) * 4;

            return nearest > 0 && Math.Abs(nearest - units) / 24 * beatLength <= SNAP_TOLERANCE ? nearest / 24 : beats;
        }

        /// <summary>
        /// Whether a beat fraction is a "triplet" snap (1/3, 2/3, 1/6...) rather than a straight one (1/1, 1/2, 1/4, 3/4, 1/8).
        /// </summary>
        private static bool isOddSnap(double fraction) => !near(fraction, 4) && !near(fraction, 8) && (near(fraction, 3) || near(fraction, 6));

        /// <summary>Whether a duration in beats is on the usual grid (1/4 or 1/3 of a beat).</summary>
        private static bool onGrid(double beats) => near(beats, 4) || near(beats, 3);

        private static bool near(double value, int divisor) => Math.Abs(value * divisor - Math.Round(value * divisor)) <= 0.08;

        /// <summary>How much a slider's path turns in total (degrees), from points along it.</summary>
        private static double totalTurn(Slider slider)
        {
            const int samples = 24;
            var points = Enumerable.Range(0, samples + 1).Select(k => slider.Path.PositionAt((double)k / samples)).ToArray();
            double minimumStep = slider.Path.Distance / samples / 4;
            double turn = 0;
            Vector2? previousDirection = null;

            for (int k = 1; k < points.Length; k++)
            {
                var step = points[k] - points[k - 1];

                // Points that hardly moved (path ends, sharp corners) have no direction of their own.
                if (step.Length < minimumStep || step.Length < 1e-3)
                    continue;

                var direction = step.Normalized();

                if (previousDirection is Vector2 before)
                    turn += Math.Acos(Math.Clamp(Vector2.Dot(before, direction), -1, 1)) * 180 / Math.PI;

                previousDirection = direction;
            }

            return turn;
        }

        private static double median(IEnumerable<double> values)
        {
            double[] sorted = values.OrderBy(v => v).ToArray();
            return sorted.Length == 0 ? 0 : sorted[sorted.Length / 2];
        }
    }
}
