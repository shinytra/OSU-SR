// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using osu.Framework.Allocation;
using osu.Framework.Audio;
using osu.Framework.Audio.Track;
using osu.Framework.Bindables;
using osu.Framework.Extensions;
using osu.Framework.Graphics;
using osu.Framework.Input.Events;
using osu.Framework.Logging;
using osu.Framework.Screens;
using osu.Game.Beatmaps;
using osu.Game.Configuration;
using osu.Game.Graphics;
using osu.Game.Graphics.Sprites;
using osu.Game.OsuSR.Versus;
using osu.Game.Rulesets.Judgements;
using osu.Game.Rulesets.Objects;
using osu.Game.Rulesets.Objects.Types;
using osu.Game.Rulesets.Scoring;
using osu.Game.Scoring;
using osu.Game.Screens.Play;
using osu.Game.Screens.Play.Leaderboards;
using osu.Game.Screens.Ranking;
using osuTK.Input;

namespace osu.Game.OsuSR.Screens
{
    /// <summary>
    /// Plays a whole series as one continuous gameplay: the parts' hit objects are one after the other on a shared timeline (see <see cref="SeriesTimeline"/>),
    /// so there is no loading or screen between them. The music of each part is started, tempo-ramped and crossfaded here, on the beat of its objects.
    /// </summary>
    /// <remarks>
    /// The selected beatmap must be the <see cref="SeriesWorkingBeatmap"/> of the first part.
    /// The other parts are taken from a <see cref="SeriesFeed"/> as they are ready and added to the running gameplay, a couple of parts ahead,
    /// so the series can start right away and can be endless.
    /// </remarks>
    public partial class SeriesPlayer : Player
    {
        /// <summary>How many parts may be on the timeline beyond the one being played.</summary>
        private const int parts_ahead = 2;

        /// <summary>Most time (ms) per frame spent putting hit objects on the playfield.</summary>
        private const double playfield_budget = 2;

        /// <summary>The music of a late part starts at least this long (ms) after the time it was added.</summary>
        private const double late_part_delay = 500;

        private readonly List<SeriesPart> parts;
        private readonly List<SeriesSlot> slots;
        private readonly ISkillsetSegmentFinder finder;
        private readonly IBeatmap composite;
        private readonly SeriesFeed feed;
        private readonly bool adaptive;
        private readonly VersusSession? versus;
        private double lastScoreSent = double.MinValue;

        private readonly List<Track> tracks = new List<Track>();
        private readonly List<BindableDouble> tempos = new List<BindableDouble>();
        private readonly List<SeriesMusicSync> syncs = new List<SeriesMusicSync>();
        private readonly List<PartStats> stats = new List<PartStats>();

        /// <summary>Hit objects of added parts that are not on the playfield yet: they are put there a few at a time, so no frame is long.</summary>
        private readonly Queue<HitObject> pendingObjects = new Queue<HitObject>();
        private bool started;
        private bool finishing;
        private int adaptedParts;
        private int reportedParts;
        private long reportedScore;
        private bool diedReported;
        private bool naturalEnd;

        private OsuSpriteText partInfoText = null!;

        [Cached(typeof(IGameplayLeaderboardProvider))]
        private readonly EmptyGameplayLeaderboardProvider leaderboardProvider = new EmptyGameplayLeaderboardProvider();

        /// <summary>The parts on the timeline so far.</summary>
        public IReadOnlyList<SeriesPart> Parts => parts;

        public IReadOnlyList<SeriesSlot> Slots => slots;

        // Like the stock player loader does for a play: the global "next / previous / play" music keys must not change the map or start another track during a play.
        public override bool? AllowGlobalTrackControl => false;

        /// <summary>Results of the parts played, in order. Set when the player ends (and also when it is left early, for the parts played).</summary>
        public IReadOnlyList<SegmentResult> Results { get; private set; } = Array.Empty<SegmentResult>();

        /// <summary>The total score at the end (or when the player was left).</summary>
        public long FinalScore { get; private set; }

        /// <summary>Current time of the gameplay clock (ms), on the series timeline.</summary>
        public double CurrentGameplayTime => GameplayClockContainer.CurrentTime;

        /// <param name="finder">Creates the hit objects of the parts that are added while playing.</param>
        /// <param name="composite">The beatmap of the <see cref="SeriesWorkingBeatmap"/>, which grows as parts are added.</param>
        /// <param name="first">The part the series starts with, already in the beatmap.</param>
        /// <param name="firstSlot">Its slot on the timeline.</param>
        /// <param name="feed">Where the next parts come from.</param>
        /// <param name="adaptive">Whether the difficulty of the next parts follows how well the player did on the last ones.</param>
        /// <param name="versus">The versus game this series is part of: the score is sent to the opponent and theirs is shown.</param>
        public SeriesPlayer(ISkillsetSegmentFinder finder, IBeatmap composite, SeriesPart first, SeriesSlot firstSlot, SeriesFeed feed, bool adaptive = false,
                            VersusSession? versus = null)
            : base(new PlayerConfiguration
            {
                ShowResults = false,
                AllowRestart = false,
                AllowSkipping = false,
            })
        {
            this.finder = finder;
            this.composite = composite;
            this.feed = feed;
            this.adaptive = adaptive;
            this.versus = versus;

            parts = new List<SeriesPart> { first };
            slots = new List<SeriesSlot> { firstSlot };
            addPartState(first);
        }

        private void addPartState(SeriesPart part)
        {
            var tempo = new BindableDouble(1);
            var track = part.Beatmap.TrackLoaded ? part.Beatmap.Track : part.Beatmap.LoadTrack();
            track.Stop();
            track.Volume.Value = 0;
            track.AddAdjustment(AdjustableProperty.Tempo, tempo);

            tracks.Add(track);
            tempos.Add(tempo);
            syncs.Add(new SeriesMusicSync());
            stats.Add(new PartStats());
        }

        protected override void LoadComplete()
        {
            base.LoadComplete();

            // What the current part is (for checking that the detection is right): its skillset and how much of it really is that skillset.
            AddInternal(partInfoText = new OsuSpriteText
            {
                Anchor = Anchor.TopCentre,
                Origin = Anchor.TopCentre,
                Y = 4,
                Font = OsuFont.Default.With(size: 14),
                Alpha = 0.6f,
            });

            ScoreProcessor.NewJudgement += onJudgement;

            if (versus != null)
                AddInternal(new VersusHud(versus, currentScore));
        }

        private VersusScore currentScore() => new VersusScore
        {
            Score = ScoreProcessor.TotalScore.Value,
            Combo = ScoreProcessor.Combo.Value,
            MaxCombo = ScoreProcessor.HighestCombo.Value,
            Accuracy = ScoreProcessor.Accuracy.Value,
            Part = Math.Max(0, shownPart),
            Health = HealthProcessor.Health.Value,
        };

        /// <summary>Sends the score to the opponent a few times per second.</summary>
        private void reportToOpponent()
        {
            if (versus == null || Time.Current - lastScoreSent < 150)
                return;

            lastScoreSent = Time.Current;
            versus.SendScore(currentScore());
        }

        private void onJudgement(JudgementResult result)
        {
            if (!result.Type.AffectsAccuracy())
                return;

            int index = partOf(result.HitObject.StartTime);
            var part = stats[index];

            // A skipped part is not part of the results, but the score it gained must not be counted for the next one.
            if (skippedParts.Contains(index))
            {
                part.ScoreAtEnd = ScoreProcessor.TotalScore.Value;
                return;
            }

            part.Numeric += ScoreProcessor.GetBaseScoreForResult(result.Type);
            part.Maximum += ScoreProcessor.GetBaseScoreForResult(result.Judgement.MaxResult);
            part.Combo = Math.Max(part.Combo, ScoreProcessor.Combo.Value);
            part.ScoreAtEnd = ScoreProcessor.TotalScore.Value;
        }

        /// <summary>Parts the player skipped with F7 (their results are dropped).</summary>
        private readonly HashSet<int> skippedParts = new HashSet<int>();

        // Keys reach a screen that isn't focused only if it asks for them.
        public override bool HandleNonPositionalInput => true;

        protected override bool OnKeyDown(KeyDownEvent e)
        {
            if (!e.Repeat && e.Key == Key.F7 && SkipCurrentPart())
                return true;

            return base.OnKeyDown(e);
        }

        /// <summary>
        /// F7: drops what is left of the part being played and goes on at the start of the next one (its music included, from its own lead-in).
        /// The objects skipped over are never made, so they are not misses; the part is left out of the results. Not possible in a versus (both players play the same parts),
        /// when the next part is not ready yet, in the pause, on the last part, or once the next part's music has started.
        /// </summary>
        /// <returns>Whether the part was skipped.</returns>
        public bool SkipCurrentPart()
        {
            if (!started || finishing || versus != null || GameplayClockContainer.IsPaused.Value)
                return false;

            double time = GameplayClockContainer.CurrentTime;
            int index = SeriesTimeline.PartAt(slots, time);

            // Pressed again right after a skip: the last notes of the part skipped are still being played (the next music starts before they end), so it is the next part that goes.
            while (skippedParts.Contains(index))
                index++;

            if (index + 1 >= slots.Count)
                return false;

            double target = slots[index + 1].MusicStart;

            if (time >= target - skip_minimum_gain)
                return false;

            skippedParts.Add(index);
            stats[index].Numeric = 0;
            stats[index].Maximum = 0;
            stats[index].Combo = 0;

            GameplayClockContainer.Seek(target);
            return true;
        }

        /// <summary>Skipping is only worth it (and safe) if it gains at least this much (ms).</summary>
        private const double skip_minimum_gain = 500;

        private int partOf(double time)
        {
            for (int i = 0; i < slots.Count; i++)
            {
                if (time <= slots[i].EndTime + 1)
                    return i;
            }

            return slots.Count - 1;
        }

        protected override void StartGameplay()
        {
            GameplayClockContainer.Reset(0, startClock: true);
            started = true;
        }

        protected override void Update()
        {
            base.Update();

            if (!started || finishing)
                return;

            double time = GameplayClockContainer.CurrentTime;

            reportToOpponent();
            updateVersus(time);

            if (finishing)
                return;

            updatePartInfo(time);
            adaptDifficulty(time);
            addNextPart(time);
            fillPlayfield();
            updateMusic(time);

            // A series that ends: finish once the last part is over and the feed has nothing more.
            if (feed.Exhausted && time > slots[^1].EndTime + SeriesTimeline.FINAL_FADE_OUT)
            {
                finishing = true;
                naturalEnd = true;
                finish();
            }
        }

        /// <summary>How much harder each part gets in survival (stars added to the range of the next ones).</summary>
        public const double SURVIVAL_STEP = 0.25;

        /// <summary>
        /// Versus: tells the referee how each part went once it is over, follows health (survival) and the scores (tug of war),
        /// and ends the play as soon as the game is decided.
        /// </summary>
        private void updateVersus(double time)
        {
            if (versus?.Referee is not { } referee)
                return;

            while (reportedParts < parts.Count && time > slots[reportedParts].EndTime + 700)
            {
                var part = stats[reportedParts];

                if (part.Maximum > 0)
                {
                    long gained = Math.Max(0, part.ScoreAtEnd - reportedScore);
                    reportedScore = Math.Max(reportedScore, part.ScoreAtEnd);
                    versus.SendPartResult(new PartResult { Part = reportedParts, Accuracy = part.Numeric / part.Maximum, Score = gained });
                }

                reportedParts++;

                // The longer it lasts, the harder it gets.
                if (referee.Mode == VersusMode.Survival)
                    feed.StarOffset += SURVIVAL_STEP;
            }

            if (referee.Mode == VersusMode.Survival && !diedReported && HealthProcessor.Health.Value <= 0.001)
            {
                diedReported = true;
                versus.SendDied();
            }

            if (referee.Mode == VersusMode.TugOfWar && versus.OpponentScore is { } theirs)
                referee.Tick(Time.Current, ScoreProcessor.TotalScore.Value, theirs.Score);

            // Decided: the game is over for both, whatever is left of the series.
            if (versus.Verdict != null && !finishing)
            {
                finishing = true;
                finish();
            }
        }

        private int shownPart = -1;

        private void updatePartInfo(double time)
        {
            int index = SeriesTimeline.PartAt(slots, time);
            double offset = index >= 0 && index < parts.Count ? audioOffsetOf(index) : GameplayClockContainer.TotalAppliedOffset;

            if ((index == shownPart && offset == shownOffset) || index < 0 || index >= parts.Count)
                return;

            shownPart = index;
            shownOffset = offset;
            var segment = parts[index].Segment;

            // The offset applied to the music is shown too, so it can be checked that the setting reaches the series.
            string offsetText = showOffset.Value ? $" · offset {offset:N0} ms" : string.Empty;
            partInfoText.Text = $"{(segment.Labels.Count > 0 ? string.Join(" + ", segment.Labels.Select(l => l.GetDescription())) : segment.Skillset.GetDescription())} · {segment.Purity:P0} de {segment.Skillset.GetDescription()} · {segment.StarRating:N2}★{offsetText}";
        }

        private double shownOffset = double.NaN;

        private readonly BindableBool showOffset = new BindableBool();

        [BackgroundDependencyLoader]
        private void load(OsuConfigManager config)
        {
            config.BindWith(OsuSetting.ShowAppliedOffset, showOffset);
            showOffset.BindValueChanged(_ => shownOffset = double.NaN);
        }

        /// <summary>Accuracy under which the next parts get easier, and over which they get harder (adaptive difficulty).</summary>
        public const double EASIER_BELOW_ACCURACY = 0.85;

        public const double HARDER_ABOVE_ACCURACY = 0.96;

        /// <summary>Stars added to or taken from the range of the next parts after a part.</summary>
        public const double ADAPTIVE_STEP = 0.2;

        /// <summary>Once a part is over, makes the next ones harder or easier depending on how it went.</summary>
        private void adaptDifficulty(double time)
        {
            if (!adaptive)
                return;

            while (adaptedParts < parts.Count && time > slots[adaptedParts].EndTime + 700)
            {
                var part = stats[adaptedParts++];

                if (part.Maximum <= 0)
                    continue;

                double accuracy = part.Numeric / part.Maximum;

                if (accuracy < EASIER_BELOW_ACCURACY)
                    feed.StarOffset -= ADAPTIVE_STEP;
                else if (accuracy > HARDER_ABOVE_ACCURACY)
                    feed.StarOffset += ADAPTIVE_STEP;
            }
        }

        /// <summary>
        /// Adds the next prepared part to the end of the timeline, if there is one and the timeline isn't already far enough ahead.
        /// The feed's thread did the heavy work (the objects exist, are on their slot and have their defaults): this only registers them.
        /// </summary>
        private void addNextPart(double time)
        {
            if (parts.Count - 1 - SeriesTimeline.PartAt(slots, time) >= parts_ahead)
                return;

            if (!feed.TryTake(out var next))
                return;

            // The feed built this part after the end of the part it knew of. If the series has gone another way (the part is late, or a late part was moved), build it again here.
            if (Math.Abs(next.PreviousEndTime - slots[^1].EndTime) > 1 || next.Slot.MusicStart < time + late_part_delay - 1)
                next = rebuild(next, time);
            else if (next.CompletedPreviousSlot != null)
                slots[^1] = next.CompletedPreviousSlot;

            slots.Add(next.Slot);
            finder.AppendSeriesPart(composite, next);

            foreach (var h in next.Objects)
                pendingObjects.Enqueue(h);

            countAsPlayable(next.Objects);

            parts.Add(next.Part);
            addPartState(next.Part);
        }

        /// <summary>Places a part after the real end of the series so far, on the game thread. Rare: it only happens when the feed didn't keep up.</summary>
        private SeriesPartObjects rebuild(SeriesPartObjects next, double time)
        {
            var state = new SeriesBuildState();

            foreach (var timing in composite.ControlPointInfo.TimingPoints)
                state.ControlPoints.Add(timing.Time, timing);

            if (composite.HitObjects.LastOrDefault() is IHasComboInformation last)
            {
                state.ComboIndex = last.ComboIndex;
                state.ComboIndexWithOffsets = last.ComboIndexWithOffsets;
            }

            var newSlots = slots.ToList();
            var slot = SeriesTimeline.Extend(newSlots, next.Part, parts[^1], time + late_part_delay);
            var completedPrevious = newSlots[^2];
            double switchTime = completedPrevious.EndTime + completedPrevious.Gap / 2;
            var objects = finder.CreateSeriesObjects(next.Data, slot, switchTime, state);

            feed.Resync(newSlots, next.Part, state);
            return new SeriesPartObjects(next.Part, next.Data, slot, completedPrevious, completedPrevious.EndTime, switchTime, next.Timing, objects);
        }

        private void fillPlayfield()
        {
            if (pendingObjects.Count == 0)
                return;

            var watch = Stopwatch.StartNew();

            while (pendingObjects.Count > 0 && watch.Elapsed.TotalMilliseconds < playfield_budget)
                DrawableRuleset.Playfield.Add(pendingObjects.Dequeue());
        }

        /// <summary>
        /// The score processor counts the objects of the beatmap when the gameplay starts, and considers the play over when all of them are judged.
        /// Objects added later are counted too, or the play would look finished at the end of the first parts.
        /// </summary>
        private void countAsPlayable(IEnumerable<HitObject> added)
        {
            try
            {
                var property = typeof(JudgementProcessor).GetProperty("MaxHits", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)!;
                int extra = added.Sum(countRecursively);
                property.SetValue(ScoreProcessor, (int)property.GetValue(ScoreProcessor)! + extra);
            }
            catch (Exception ex)
            {
                Logger.Log($"OSU SR: could not extend the score processor ({ex.Message})");
            }

            static int countRecursively(HitObject h) => 1 + h.NestedHitObjects.Sum(countRecursively);
        }

        /// <summary>
        /// The offset between the objects and the music of a part: the global offsets plus that part's own beatmap offset.
        /// The gameplay clock only carries the beatmap offset of the first part, so the others are not taken from it.
        /// </summary>
        private double audioOffsetOf(int part) => GameplayClockContainer.GlobalAppliedOffset + parts[part].Beatmap.BeatmapInfo.UserSettings.Offset;

        private void updateMusic(double time)
        {
            bool paused = GameplayClockContainer.IsPaused.Value;

            for (int i = 0; i < tracks.Count; i++)
            {
                var track = tracks[i];

                if (paused || !SeriesTimeline.IsAudible(slots, i, time))
                {
                    if (track.IsRunning)
                        track.Stop();

                    if (paused)
                        syncs[i].Reset();

                    continue;
                }

                // The gameplay itself may be sped up or slowed down by a mod (double time, half time): the music of each part follows.
                tempos[i].Value = SeriesTimeline.TempoAt(slots, i, time) * Beatmap.Value.Track.Rate;
                track.Volume.Value = SeriesTimeline.VolumeAt(slots, i, time);

                // While its objects are in play the music is kept in time with them. After its last object it just runs on, ramping its tempo.
                if (SeriesTimeline.TrackPositionAt(slots, i, time) is double position)
                {
                    // The audio offset (settings) shifts the music against the objects, like in a normal play.
                    position = Math.Max(0, position - audioOffsetOf(i));

                    // OSU SR: corrections back off when they repeat, since seeking a stretched track over and over sounds like stuttering.
                    if (syncs[i].ShouldSeek(Clock.CurrentTime, track.IsRunning, track.CurrentTime, position, tempos[i].Value != Beatmap.Value.Track.Rate))
                        track.Seek(position);
                }

                if (!track.IsRunning && !track.HasCompleted)
                    track.Start();
            }
        }

        public override bool OnExiting(ScreenExitEvent e)
        {
            feed.Dispose();
            stopMusic();

            FinalScore = ScoreProcessor.TotalScore.Value;

            if (versus != null)
            {
                var final = currentScore();
                final.Completed = naturalEnd || versus.Verdict != null;
                versus.SendFinal(final);
            }


            // Leaving early still gives the results of the parts played so far.
            if (Results.Count == 0)
                Results = collectResults();

            return base.OnExiting(e);
        }

        private void stopMusic()
        {
            for (int i = 0; i < tracks.Count; i++)
            {
                tracks[i].Stop();
                tracks[i].RemoveAdjustment(AdjustableProperty.Tempo, tempos[i]);
                tracks[i].Volume.Value = 1;
            }

            tracks.Clear();
            tempos.Clear();
            syncs.Clear();
        }

        // Results are never shown (ShowResults = false); the training session shows its own summary instead.
        protected override ResultsScreen CreateResults(ScoreInfo score) => throw new NotSupportedException();

        private void finish()
        {
            if (!this.IsCurrentScreen())
                return;

            Results = collectResults();
            this.Exit();
        }

        /// <summary>Results of the parts that were played at least partly (a part that was never reached has nothing judged).</summary>
        private IReadOnlyList<SegmentResult> collectResults()
        {
            var results = new List<SegmentResult>();
            long previousScore = 0;

            for (int i = 0; i < parts.Count; i++)
            {
                var part = stats[i];

                if (part.Maximum <= 0)
                {
                    if (skippedParts.Contains(i))
                        previousScore = Math.Max(previousScore, part.ScoreAtEnd);

                    continue;
                }

                long score = Math.Max(0, Math.Max(part.ScoreAtEnd, previousScore) - previousScore);
                previousScore = Math.Max(part.ScoreAtEnd, previousScore);
                results.Add(new SegmentResult(parts[i].Segment, part.Numeric / part.Maximum, part.Combo, score));
            }

            return results;
        }

        private class PartStats
        {
            public double Numeric;
            public double Maximum;
            public int Combo;
            public long ScoreAtEnd;
        }
    }
}
