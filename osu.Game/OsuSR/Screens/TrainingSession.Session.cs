// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using osu.Framework.Audio;
using osu.Framework.Extensions;
using osu.Framework.Graphics;
using osu.Framework.Logging;
using osu.Framework.Screens;
using osu.Game.Beatmaps;
using osu.Game.OsuSR.Versus;
using osu.Game.Rulesets.Mods;
using osu.Game.Screens.Backgrounds;

namespace osu.Game.OsuSR.Screens
{
    public partial class TrainingSession
    {
        /// <summary>
        /// Starts the session with the current star range (same as pressing the start button).
        /// </summary>
        public void StartSession() => startSession();

        /// <summary>This session was added to the history already (stopping can happen more than once).</summary>
        private bool historyRecorded;

        private readonly AdaptiveStars adaptiveStars = new AdaptiveStars();

        private void startSession()
        {
            if (running || SelectedSkillsets.Length == 0)
                return;

            // Mods changed a moment ago are only applied to the search (and the index) after a delay: starting now must not use the old ones.
            if (reindexSchedule is { Completed: false, Cancelled: false })
            {
                reindexSchedule.Cancel();
                applyMods();
                startIndexing();
            }

            running = true;
            Volatile.Write(ref sessionRunning, true);
            results.Clear();
            historyRecorded = false;
            startedSkillsets.Clear();
            playHistory.Clear();
            adaptiveStars.Reset();
            currentBeatmapId = null;
            currentBpm = null;
            lastResultText.Text = string.Empty;
            sessionClock.Restart();
            setupPanel.FadeOut(200);

            if (SeriesMode.Value || versus is { Role: VersusRole.Host })
                startSeries();
            else
                prepareNextSegment();
        }

        private void saveSegmentCache() => Task.Run(segmentCache.Save);

        private void stopSession(string? summary = null)
        {
            saveSegmentCache();
            running = false;
            Volatile.Write(ref sessionRunning, false);
            preparationCancellation?.Cancel();
            pendingVersusStart = null;
            versusPlaying = false;

            if (versusMods != null)
            {
                versusMods = null;
                applyMods();
            }

            versusConfig = null;
            draftSkillsets = null;
            restoreMods();
            restoreVolume();
            countdownText.FadeOut(200);
            setupPanel.FadeIn(200);
            // The past sessions are read before this one is added, so the lines compare with the last time.
            var history = results.Count > 0 ? SessionHistory.Load(storage) : null;
            var summaryLines = SessionSummary.Build(results, history);

            if (history != null && !historyRecorded && SessionHistory.Record(results, DateTime.Now) is { } record)
            {
                historyRecorded = true;
                history.Add(record);
                history.Save(storage);
            }

            statusText.Text = string.Join("\n", new[] { summary ?? (results.Count > 0 ? "Session terminée." : string.Empty) }.Concat(summaryLines).Where(l => l.Length > 0));
        }

        /// <summary>Series fade the music out and in, so the volume has to be put back for the menus.</summary>
        private void restoreVolume() => musicController.CurrentTrack.VolumeTo(1);

        private void restoreMods()
        {
            if (!Mods.Disabled)
                Mods.Value = previousMods;
        }

        private void prepareNextSegment()
        {
            preparationCancellation?.Cancel();
            var cancellation = preparationCancellation = new CancellationTokenSource();

            statusText.Text = "Recherche du prochain passage…";

            var search = searchNextSegment(cancellation.Token);
            search.ContinueWith(_ => Schedule(() => handleSearchResult(search, cancellation)), TaskContinuationOptions.None);
        }

        /// <summary>
        /// Starts looking for the segment that follows the one being started, on a background thread.
        /// </summary>
        private Task<(WorkingBeatmap Beatmap, MapSegment Segment)?> searchNextSegment(CancellationToken cancellationToken)
        {
            double min = MinimumStars.Value;
            double max = MaximumStars.Value;
            double wantedMin = min, wantedMax = max;

            // Adaptive difficulty: the range follows how the last parts went (see AdaptiveStars). The range as chosen is the fallback if nothing is in the moved one.
            if (AdaptiveDifficulty.Value)
                (min, max) = adaptiveStars.Shift(min, max);

            // Warm-up: the first parts of the session are easier (single parts only, a series has its own start).
            if (WarmUpParts.Value && !SeriesMode.Value)
            {
                (min, max) = OsuSR.WarmUp.Shift(min, max, startedSkillsets.Count);
                (wantedMin, wantedMax) = OsuSR.WarmUp.Shift(wantedMin, wantedMax, startedSkillsets.Count);
            }

            var skillsets = SelectedSkillsets;
            bool preferTagged = PreferTaggedMaps.Value;
            double? previousBpm = MatchBpm.Value ? currentBpm : null;
            var recent = startedSkillsets.ToArray();

            // Train the weak spot: the order the skillsets are looked at is the one of their weakness (the pool takes the first of "recent" as the least recently played).
            if (TargetWeakSpots.Value && skillsets.Length > 1 && !versusPlaying && !SeriesMode.Value)
            {
                var sessionHistory = SessionHistory.Load(storage);
                recent = WeakSpots.Order(skillsets, recent, s => sessionHistory.LastOf(s)?.Accuracy);
            }
            var history = playHistory.Snapshot();
            var wantedDuration = duration;
            var request = currentRequest;
            finder.PlayedMinimumShares = SkillsetCombinations.RaisedShares(request.MinimumShares);

            return Task.Run(() =>
            {
                var found = findNextSegment(loadPool(skillsets, min, max, preferTagged, IncludeUnknownStatus.Value), request with { MinimumStars = min, MaximumStars = max }, previousBpm, history, recent, cancellationToken);

                if (found == null && (min != wantedMin || max != wantedMax))
                    found = findNextSegment(loadPool(skillsets, wantedMin, wantedMax, preferTagged, IncludeUnknownStatus.Value), request, previousBpm, history, recent, cancellationToken);

                if (found is not { } part)
                    return found;

                // A part shorter than the wanted minimum gets more of its build-up and of what follows.
                double missing = wantedDuration.Missing(part.Segment);

                if (missing <= 0)
                    return found;

                return (part.Beatmap, finder.ExtendSegment(part.Beatmap, part.Segment, missing * 0.6, missing * 0.4, cancellationToken));
            }, cancellationToken);
        }

        private void handleSearchResult(Task<(WorkingBeatmap Beatmap, MapSegment Segment)?> search, CancellationTokenSource cancellation)
        {
            if (cancellation.IsCancellationRequested || !running)
                return;

            if (search.IsFaulted)
            {
                Logger.Error(search.Exception, "OSU SR: failed to prepare the next segment");
                statusText.Text = "Erreur pendant la recherche d'un passage (voir les logs).";
                stopSession();
                return;
            }

            if (search.GetResultSafely() == null)
            {
                statusText.Text = describeEmptyPool();
                stopSession();
                return;
            }

            var next = search.GetResultSafely()!.Value;
            startSegment(next.Beatmap, next.Segment);
        }

        /// <param name="working">The map to play.</param>
        /// <param name="segment">The segment to play.</param>
        /// <param name="isRetry">The same section again (F4): it doesn't count as a new part for the history.</param>
        private void startSegment(WorkingBeatmap working, MapSegment segment, bool isRetry = false)
        {
            currentWorking = working;
            currentSegment = segment;
            currentBeatmapId = segment.BeatmapID;
            currentBpm = working.BeatmapInfo.BPM;

            if (!isRetry)
            {
                startedSkillsets.Add(segment.Skillset);
                retriesOfThisSection = 0;
            }

            if (!isRetry && segment.BeatmapID is Guid played)
                playHistory.Add(played, segment);

            PlayedLog.Add(storage, working.BeatmapInfo, segment, currentRequest);

            Ruleset.Value = osuRuleset;
            Beatmap.Value = working;
            Mods.Value = new[]
            {
                finder.CreateSegmentMod(segment),
                osuRuleset.CreateInstance().CreateMod<ModNoFail>()!,
            }.Concat(playedMods).ToArray();

            ApplyToBackground(b => ((BackgroundScreenBeatmap)b).Beatmap = working);

            var info = working.BeatmapInfo;
            statusText.Text = $"{segment.Skillset.GetDescription()}  ·  {info.Metadata.Artist} - {info.Metadata.Title} [{info.DifficultyName}] (passage {SkillsetWeights.SectionStars(segment):N2}★, map {info.StarRating:N2}★)"
                              + tagsText(segment.Skillset, info)
                              + $"  ·  {formatTime(segment.FirstObjectTime)} – {formatTime(segment.EndTime)}  ·  F4 rejouer, F7 passer";

            // Fade the next map's music in from just before the segment, so the transition is continuous.
            double previewStart = Math.Max(0, segment.StartTime - COUNTDOWN_DURATION);
            musicController.SeekTo(previewStart);
            musicController.Play();
            musicController.CurrentTrack.VolumeTo(0).Then().VolumeTo(1, COUNTDOWN_DURATION, Easing.OutQuad);

            var player = new SegmentPlayer(segment);
            bool loaded = false;
            bool countdownDone = false;

            LoadComponentAsync(player, _ =>
            {
                loaded = true;
                pushWhenReady();
            });

            countdownText.FadeIn(100);

            for (int i = 0; i < 3; i++)
            {
                int number = 3 - i;
                Scheduler.AddDelayed(() => countdownText.Text = number.ToString(), i * COUNTDOWN_DURATION / 3);
            }

            Scheduler.AddDelayed(() =>
            {
                countdownDone = true;
                pushWhenReady();
            }, COUNTDOWN_DURATION);

            void pushWhenReady()
            {
                if (!loaded || !countdownDone || !running || !this.IsCurrentScreen())
                    return;

                countdownText.FadeOut(100);
                currentPlayer = player;
                this.Push(player);
            }
        }

        private static string tagsText(Skillset skillset, BeatmapInfo info)
        {
            var tags = SkillsetTags.MatchingTags(skillset, info.Metadata.UserTags).ToList();
            return tags.Count == 0 ? string.Empty : $"  ·  tags osu! : {string.Join(", ", tags)}";
        }

        private static string formatTime(double ms) => TimeSpan.FromMilliseconds(ms).ToString(@"m\:ss");
    }
}
