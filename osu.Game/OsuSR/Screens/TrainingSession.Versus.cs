// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using osu.Framework.Extensions;
using osu.Framework.Graphics;
using osu.Framework.Logging;
using osu.Framework.Screens;
using osu.Game.Beatmaps;
using osu.Game.Database;
using osu.Game.Graphics.UserInterfaceV2;
using osu.Game.OsuSR.Versus;
using osu.Game.Rulesets;
using osu.Game.Rulesets.Mods;
using osu.Game.Scoring;
using Realms;

namespace osu.Game.OsuSR.Screens
{
    public partial class TrainingSession
    {
        #region Versus (WIP)

        private VersusSession createVersus()
        {
            closeVersus();

            var created = versus = new VersusSession(VersusName.Value);

            // The opponent compares libraries by the hash of each map, nothing else about the player's library is sent.
            created.SetLocalLibrary(realm.Run(r => r.All<BeatmapInfo>()
                                                    .Filter($"{nameof(BeatmapInfo.Ruleset)}.{nameof(RulesetInfo.ShortName)} == $0 AND {nameof(BeatmapInfo.Hidden)} == false", osuRuleset.ShortName)
                                                    .AsEnumerable().Select(b => b.MD5Hash).Where(h => !string.IsNullOrEmpty(h)).Distinct().ToList()));

            created.RelayUrl = VersusRelayUrl.Value;
            created.StateChanged += () => Schedule(onVersusStateChanged);
            created.ConfigReceived += config => Schedule(() => startVersusAsGuest(config));
            created.OpponentFinished += () => Schedule(() =>
            {
                if (!running && versusLastScore is long mine)
                {
                    created.TryConclude(mine);
                    lastResultText.Text = versusResultText() ?? string.Empty;
                }
            });

            created.VerdictChanged += () => Schedule(() =>
            {
                if (!running)
                    lastResultText.Text = versusResultText() ?? string.Empty;
            });

            created.DraftChanged += () => Schedule(onDraftChanged);

            versusTransfer = new VersusMapTransfer(created, storage.GetFullPath(Path.Combine("osu-sr", "versus-maps"), true));
            return created;
        }

        private void startHosting()
        {
            if (running)
                return;

            var session = createVersus();
            session.Host(VersusSession.DEFAULT_PORT);
            onVersusStateChanged();
        }

        private void joinGame()
        {
            if (running || string.IsNullOrWhiteSpace(VersusAddress.Value))
                return;

            if (!VersusRoomCode.TryDecode(VersusAddress.Value, VersusSession.DEFAULT_PORT, out string host, out int tcpPort, out int udpPort, out string? roomSecret))
                return;

            createVersus().Join(host, tcpPort, udpPort, roomSecret);
            onVersusStateChanged();
        }

        private void closeVersus()
        {
            versusTransfer?.Dispose();
            versusTransfer = null;
            versus?.Dispose();
            versus = null;
            versusConfig = null;
            pendingVersusStart = null;

            if (IsLoaded)
                onVersusStateChanged();
        }

        private void onVersusStateChanged()
        {
            if (!IsLoaded)
                return;

            bool active = versus is { Role: not VersusRole.None };

            // A connection that failed, or ended, leaves nothing to keep.
            if (versus is { Role: VersusRole.None } && !versus.IsConnected)
            {
                versusStatusText.Text = versus.Status;
                versusTransfer?.Dispose();
                versusTransfer = null;
                versus = null;
            }
            else
                versusStatusText.Text = versus?.Status ?? string.Empty;

            versusHostButton.Enabled.Value = !active && !running;
            versusJoinButton.Enabled.Value = !active && !running;
            versusDisconnectButton.Alpha = active ? 1 : 0;
            versusGuestCodeButton.Alpha = versusGuestCodeBox.Alpha = versus is { Role: VersusRole.Host, IsConnected: false } ? 1 : 0;
            versusCopyButton.Alpha = versus?.RoomCode != null && !versus.IsConnected ? 1 : 0;
            refreshStartButton();
            onDraftChanged();

            // The opponent left before the start: nobody to wait for.
            if (versus is { IsConnected: false })
                startVersusPlay();
        }

        /// <summary>Starts the series for real (once the opponent is ready too, or is gone).</summary>
        private void startVersusPlay() => Interlocked.Exchange(ref pendingVersusStart, null)?.Invoke();

        /// <summary>The host started a series: the guest plays the same one, with the host's mods.</summary>
        private void startVersusAsGuest(VersusConfig config)
        {
            if (running || !this.IsCurrentScreen() || versus is not { Role: VersusRole.Guest })
                return;

            versusConfig = config;
            var ruleset = osuRuleset.CreateInstance();

            try
            {
                versusMods = config.Mods.Select(m => m.ToMod(ruleset)).ToArray();
            }
            catch (Exception ex)
            {
                Logger.Log($"OSU SR: could not use the host's mods ({ex.Message})");
                versusMods = Array.Empty<Mod>();
            }

            applyMods();

            running = true;
            Volatile.Write(ref sessionRunning, true);
            results.Clear();
            startedSkillsets.Clear();
            playHistory.Clear();
            currentBeatmapId = null;
            currentBpm = null;
            lastResultText.Text = string.Empty;
            setupPanel.FadeOut(200);

            startSeries();
        }

        /// <summary>Finds a part's map on the guest's side: in the library, else among the maps received from the host.</summary>
        private WorkingBeatmap? resolveVersusBeatmap(string hash, CancellationToken token)
        {
            var info = realm.Run(r => r.All<BeatmapInfo>().Filter($"{nameof(BeatmapInfo.MD5Hash)} == $0 AND {nameof(BeatmapInfo.Ruleset)}.{nameof(RulesetInfo.ShortName)} == $1", hash, osuRuleset.ShortName)
                                       .FirstOrDefault()?.Detach());

            if (info != null)
                return beatmaps.GetWorkingBeatmap(info);

            if (versusTransfer == null || !versusTransfer.WaitForReceived(hash, TimeSpan.FromSeconds(90), token) || !versusTransfer.TryGetReceived(hash, out string folder))
                return null;

            return VersusWorkingBeatmap.TryCreate(folder, hash, osuRuleset, audio);
        }

        /// <summary>Host (WIP): sends a map's .osu file and audio to the opponent in the background.</summary>
        private void sendMapToOpponent(WorkingBeatmap working)
        {
            var info = working.BeatmapInfo;

            Stream? open(string? name) => string.IsNullOrEmpty(name) ? null : working.GetStream(working.BeatmapSetInfo.GetPathForFile(name));

            versusTransfer?.Send(info.MD5Hash, () => open(info.Path), () => open(info.Metadata.AudioFile));
        }

        /// <summary>The start button: for a host with the draft on, the first press starts the draft, and the series starts when it is over.</summary>
        private void startPressed()
        {
            if (versus is { Role: VersusRole.Host, IsConnected: true } host && versusScreen && VersusDraft.Value)
            {
                if (host.Draft is { IsFinished: false })
                    return;

                var pool = SelectedSkillsets.Select(s => s.ToString()).ToList();
                draftSkillsets = null;

                if (pool.Count >= 3)
                {
                    host.StartDraft(pool);
                    return;
                }
            }

            startSession();
        }

        private void onDraftChanged()
        {
            if (versus?.Draft is not { } draft)
            {
                draftPanel.Alpha = 0;
                return;
            }

            bool myTurn = !draft.IsFinished && draft.HostsTurn == (versus.Role == VersusRole.Host);

            draftPanel.Alpha = 1;
            draftPanel.RemoveAll(d => d is RoundedButton, true);

            draftText.Text = draft.IsFinished
                ? "Draft terminé. Skillsets joués : " + string.Join(", ", draft.Remaining.Select(describeSkillset))
                : myTurn ? "À toi de bannir un skillset :" : "L'adversaire choisit un skillset à bannir…";

            if (!draft.IsFinished)
            {
                foreach (string name in draft.Remaining)
                {
                    string captured = name;

                    draftPanel.Add(new RoundedButton
                    {
                        RelativeSizeAxes = Axes.X,
                        Text = "Bannir " + describeSkillset(name),
                        Enabled = { Value = myTurn },
                        Action = () => versus?.Ban(captured),
                    });
                }
            }

            if (draft.Bans.Count > 0)
                draftText.Text += "\nBannis : " + string.Join(", ", draft.Bans.Select(describeSkillset));

            // The host starts the series with what is left.
            if (draft.IsFinished && versus.Role == VersusRole.Host && !running)
            {
                draftSkillsets = draft.Remaining.Select(n => Enum.TryParse<Skillset>(n, out var skillset) ? skillset : (Skillset?)null).OfType<Skillset>().ToArray();
                startSession();
            }
        }

        private static string describeSkillset(string name) => Enum.TryParse<Skillset>(name, out var skillset) ? skillset.GetDescription() : name;

        private string? versusResultText()
        {
            if (versus == null)
                return null;

            var lines = new List<string>();
            bool isHost = versus.Role == VersusRole.Host;
            var opponent = versus.OpponentFinal ?? versus.OpponentScore;

            if (versus.Referee?.Summary is { Length: > 0 } summary)
                lines.Add(summary);

            if (versusLastScore is long mine)
            {
                lines.Add(opponent == null
                    ? $"Versus : ton score {mine:N0}."
                    : $"Versus : {mine:N0} contre {versus.OpponentName} {opponent.Score:N0}"
                      + (versus.Config is { GuestHandicap: not 1 } handicap ? $" (handicap de l'invité ×{handicap.GuestHandicap:0.##})" : string.Empty));
            }

            if (versus.Verdict is { } verdict)
                lines.Add($"{verdict.Describe(isHost)}{(verdict.Reason.Length > 0 ? " : " + verdict.Reason : string.Empty)}");
            else if (versusLastScore != null)
                lines.Add("En attente du résultat (l'adversaire joue encore)…");

            return lines.Count == 0 ? null : string.Join("\n", lines);
        }

        #endregion
    }
}
