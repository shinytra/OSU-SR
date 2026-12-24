// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using osu.Framework.Screens;
using osu.Game.Beatmaps;
using osu.Game.Online.API;
using osu.Game.OsuSR.Versus;
using osu.Game.Rulesets.Mods;
using osu.Game.Screens.Backgrounds;

namespace osu.Game.OsuSR.Screens
{
    public partial class TrainingSession
    {
        private void startSeries()
        {
            preparationCancellation?.Cancel();
            var cancellation = preparationCancellation = new CancellationTokenSource();

            var skillsets = draftSkillsets ?? SelectedSkillsets;
            double min = MinimumStars.Value;
            double max = MaximumStars.Value;
            bool preferTagged = PreferTaggedMaps.Value;
            bool matchBpm = MatchBpm.Value;

            // Only the feed's thread touches these.
            var played = new List<Skillset>();
            var history = new PlayHistory();
            double? bpm = null;
            var seriesFinder = finder;
            SeriesFeed? seriesFeed = null;
            var currentVersus = versus;
            bool versusHost = currentVersus is { Role: VersusRole.Host };
            bool versusGuest = currentVersus is { Role: VersusRole.Guest } && versusConfig != null;
            bool sendMissing = versusHost && VersusSendMissingMaps.Value && versusTransfer != null && !currentVersus!.IsRelayed; // OSU SR: maps never go through the relay
            versusPlaying = versusHost || versusGuest;
            versusLastScore = null;

            // Both players have to play the same thing: no adaptive difficulty, which would depend on one player only.
            bool adaptive = AdaptiveDifficulty.Value && !versusPlaying;
            bool includeUnknown = IncludeUnknownStatus.Value;
            var wantedDuration = duration;
            var request = currentRequest with { Skillsets = skillsets };
            seriesFinder.PlayedMinimumShares = SkillsetCombinations.RaisedShares(request.MinimumShares);
            bool infinite = versusGuest ? versusConfig!.Infinite : InfiniteMode.Value;
            int seriesLength = versusGuest ? versusConfig!.SeriesLength : SeriesLength.Value;

            if (versusHost)
            {
                var mode = VersusModeSetting.Value;

                // Survival goes on until someone falls, rounds need enough parts to be decided.
                if (mode == VersusMode.Survival)
                    infinite = true;
                else if (mode == VersusMode.Rounds)
                {
                    infinite = false;
                    seriesLength = Math.Max(seriesLength, VersusRoundsToWin.Value * 2 - 1);
                }

                versusConfig = new VersusConfig
                {
                    Mods = SelectedMods.Value.Select(m => new APIMod(m)).ToList(),
                    Infinite = infinite,
                    SeriesLength = seriesLength,
                    Mode = mode,
                    RoundsToWin = VersusRoundsToWin.Value,
                    RoundMetric = VersusMetric.Value,
                    GuestHandicap = VersusGuestHandicap.Value,
                };

                currentVersus!.StartSeries(versusConfig);
            }

            bool ramp = versusHost && versusConfig!.Mode == VersusMode.Survival;
            bool usesOffset = adaptive || ramp;
            int partsSent = 0;
            (WorkingBeatmap Beatmap, MapSegment Segment)? reserved = null;

            // The candidates are looked up once for the whole series, not for each part.
            List<(Guid ID, double Weight, double BPM, string Hash)>? pool = null;

            (WorkingBeatmap Beatmap, MapSegment Segment)? find(List<(Guid ID, double Weight, double BPM, string Hash)> candidates, CancellationToken token)
            {
                double offset = usesOffset ? seriesFeed?.StarOffset ?? 0 : 0;
                var shifted = request with { MinimumStars = Math.Max(0, min + offset), MaximumStars = max + offset };
                var found = findNextSegment(candidates, shifted, matchBpm ? bpm : null, history, played.ToArray(), token);

                // Nothing in the shifted range: try the range as chosen, and then without keeping the tempo, before giving up.
                if (found == null && offset != 0)
                    found = findNextSegment(candidates, request, matchBpm ? bpm : null, history, played.ToArray(), token);

                if (found == null && matchBpm && bpm != null)
                    found = findNextSegment(candidates, shifted, null, history, played.ToArray(), token);

                return found;
            }

            // Versus guest: the parts are the host's, in the same order, with the same objects.
            SeriesPart? findNextAsGuest(CancellationToken token)
            {
                var part = currentVersus!.WaitForPart(token);

                if (part == null)
                    return null;

                var working = resolveVersusBeatmap(part.Hash, token) ?? throw new InvalidOperationException($"map {part.Hash} is not available");
                return new SeriesPart(working, part.Segment with { BeatmapID = null });
            }

            SeriesPart? findNext(CancellationToken token)
            {
                // The session's time is up: no more parts, the series ends after the one that is playing.
                if (timeIsUp)
                    return null;

                if (versusGuest)
                    return findNextAsGuest(token);

                // With adaptive difficulty the candidates cover the range the offset can reach.
                double reach = ramp ? survival_star_reach : adaptive ? SeriesFeed.MAXIMUM_STAR_OFFSET : 0;
                pool ??= loadPool(skillsets, Math.Max(0, min - reach), max + reach, preferTagged, includeUnknown);

                (WorkingBeatmap Beatmap, MapSegment Segment)? found = null;

                if (versusHost)
                {
                    // Version 1: only the maps both players have. Version 2 (WIP): maps the opponent lacks are sent in the background, one at a time,
                    // and are only played once they arrived; until then the series goes on with the common maps.
                    var theirs = currentVersus!.OpponentLibrary ?? new HashSet<string>();

                    if (sendMissing)
                    {
                        if (reserved is { } waiting && versusTransfer!.IsAcknowledged(waiting.Beatmap.BeatmapInfo.MD5Hash))
                        {
                            found = waiting;
                            reserved = null;
                        }
                        else if (reserved == null && !versusTransfer!.InFlight)
                        {
                            var missing = pool.Where(p => !theirs.Contains(p.Hash)).ToList();
                            reserved = missing.Count > 0 ? find(missing, token) : null;

                            if (reserved is { } sending)
                                sendMapToOpponent(sending.Beatmap);
                        }
                    }

                    if (found == null)
                        found = find(pool.Where(p => theirs.Contains(p.Hash)).ToList(), token);

                    // No common map in range: wait for the map being sent rather than ending the series.
                    for (int waited = 0; found == null && reserved is { } pending && waited < 600 && !token.IsCancellationRequested; waited++)
                    {
                        if (versusTransfer!.IsAcknowledged(pending.Beatmap.BeatmapInfo.MD5Hash))
                        {
                            found = pending;
                            reserved = null;
                            break;
                        }

                        Thread.Sleep(100);
                    }
                }
                else
                    found = find(pool, token);

                if (found == null)
                {
                    if (versusHost)
                        currentVersus!.SendEndOfSeries();

                    return null;
                }

                var (working, segment) = found.Value;
                played.Add(segment.Skillset);

                // Not the same section again, nor the same map for a while (the same logic as single parts, see PlayHistory).
                history.Add(segment.BeatmapID!.Value, segment);
                PlayedLog.Add(storage, working.BeatmapInfo, segment, null);

                bpm = working.BeatmapInfo.BPM;

                var (before, after) = wantedDuration.SeriesExtension(segment, PRE_DROP, POST_DROP);
                var extended = seriesFinder.ExtendSegment(working, segment, before, after, token);

                if (versusHost)
                    currentVersus!.SendPart(new VersusPart { Index = partsSent++, Hash = working.BeatmapInfo.MD5Hash, Segment = extended });

                return new SeriesPart(working, extended);
            }

            var feed = new SeriesFeed(seriesFinder, findNext, infinite ? (SessionMinutes.Value > 0 ? int.MaxValue - 1 : int.MaxValue) : seriesLength);
            seriesFeed = feed;

            if (ramp)
                feed.MaximumOffset = survival_star_reach;

            feed.Start();

            statusText.Text = "Préparation du premier passage…";
            waitForFirstPart(feed, cancellation);
        }

        /// <summary>Starts the series as soon as its first part is ready: the others are found and added while it plays.</summary>
        private void waitForFirstPart(SeriesFeed feed, CancellationTokenSource cancellation)
        {
            if (cancellation.IsCancellationRequested || !running)
            {
                feed.Dispose();
                return;
            }

            if (feed.NothingFound)
            {
                feed.Dispose();
                statusText.Text = describeEmptyPool();
                stopSession();
                return;
            }

            if (!feed.TryTake(out var first))
            {
                if (feed.Exhausted)
                {
                    feed.Dispose();
                    statusText.Text = "Erreur pendant la préparation de la série (voir les logs).";
                    stopSession();
                    return;
                }

                Scheduler.AddDelayed(() => waitForFirstPart(feed, cancellation), 200);
                return;
            }

            var composite = finder.CreateSeriesBeatmap(first);
            var working = new SeriesWorkingBeatmap(new[] { first.Part }, composite, SeriesTimeline.LIVE_LENGTH, audio);

            Ruleset.Value = osuRuleset;
            Beatmap.Value = working;
            Mods.Value = new[] { osuRuleset.CreateInstance().CreateMod<ModNoFail>()! }.Concat(playedMods).ToArray();

            ApplyToBackground(b => ((BackgroundScreenBeatmap)b).Beatmap = first.Part.Beatmap);

            bool infinite = versus is { Role: VersusRole.Guest } && versusConfig != null ? versusConfig.Infinite : InfiniteMode.Value;
            int length = versus is { Role: VersusRole.Guest } && versusConfig != null ? versusConfig.SeriesLength : SeriesLength.Value;
            statusText.Text = infinite ? "Série infinie (Échap pour quitter)" : $"Série de {length} passage(s)";

            var player = new SeriesPlayer(finder, composite, first.Part, first.Slot, feed, AdaptiveDifficulty.Value && !versusPlaying, versusPlaying ? versus : null);

            LoadComponentAsync(player, _ =>
            {
                if (!running || !this.IsCurrentScreen())
                {
                    feed.Dispose();
                    return;
                }

                currentSeriesPlayer = player;

                void push()
                {
                    if (running && this.IsCurrentScreen())
                        this.Push(player);
                    else
                        feed.Dispose();
                }

                if (versusPlaying && versus is { IsConnected: true } playing)
                {
                    // Both players start at the same moment: the host says when, once both have their first part loaded.
                    statusText.Text = "En attente de l'adversaire…";
                    pendingVersusStart = () => Schedule(push);
                    playing.SignalReady(startVersusPlay);
                }
                else
                    push();
            });
        }
    }
}
