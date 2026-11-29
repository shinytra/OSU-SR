// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;

namespace osu.Game.OsuSR.Versus
{
    /// <summary>How a versus game is won.</summary>
    public enum VersusMode
    {
        [Description("Score total (le plus gros score à la fin)")]
        TotalScore,

        [Description("Manches (chaque passage est une manche)")]
        Rounds,

        [Description("Survie (série infinie, la difficulté monte)")]
        Survival,

        [Description("Tir à la corde (jauge entre vous deux)")]
        TugOfWar,
    }

    /// <summary>What decides a round in <see cref="VersusMode.Rounds"/>.</summary>
    public enum VersusRoundMetric
    {
        [Description("Précision")]
        Accuracy,

        [Description("Score")]
        Score,
    }

    /// <summary>How one player did on one part (a round).</summary>
    public class PartResult
    {
        public int Part { get; set; }
        public double Accuracy { get; set; }

        /// <summary>The score gained during the part.</summary>
        public long Score { get; set; }
    }

    /// <summary>The end of a game. <see cref="Winner"/> is "host", "guest" or "draw".</summary>
    public class VersusVerdict
    {
        public string Winner { get; set; } = "draw";
        public string Reason { get; set; } = string.Empty;

        /// <summary>"Victoire", "Défaite" or "Égalité", from the point of view of a player.</summary>
        public string Describe(bool localIsHost) => Winner == "draw" ? "Égalité" : (Winner == "host") == localIsHost ? "Victoire" : "Défaite";
    }

    /// <summary>
    /// Follows how a versus game goes and decides who wins, for the mode picked (see <see cref="VersusMode"/>). Both players run one on the same exchanged data,
    /// but only the host's makes the verdict, which it sends to the guest, so the two can never disagree.
    /// </summary>
    /// <remarks>
    /// The handicap is a multiplier on the guest's score and accuracy when comparing: both players play the same parts, so a difference of level is made up for
    /// in how the result is read, not in the notes.
    /// </remarks>
    public sealed class VersusReferee
    {
        /// <summary>Survival: a part played with less accuracy than this (before the handicap) is failed, and ends the game for that player.</summary>
        public const double SECTION_FAIL_ACCURACY = 0.8;

        /// <summary>Tug of war: how far the gauge moves per second when one player takes all the points (the gauge goes from -1 to 1).</summary>
        public const double TUG_RATE_PER_SECOND = 0.03;

        private const double tug_window_ms = 1000;

        private readonly VersusConfig config;
        private readonly bool localIsHost;
        private readonly Dictionary<int, PartResult> local = new Dictionary<int, PartResult>();
        private readonly Dictionary<int, PartResult> opponent = new Dictionary<int, PartResult>();
        private readonly HashSet<int> settled = new HashSet<int>();
        private double lastTick = double.NaN;
        private long lastLocalScore;
        private long lastOpponentScore;

        public VersusReferee(VersusConfig config, bool localIsHost)
        {
            this.config = config;
            this.localIsHost = localIsHost;
        }

        public VersusMode Mode => config.Mode;

        /// <summary>The verdict, once the game is decided.</summary>
        public VersusVerdict? Verdict { get; private set; }

        /// <summary>Raised once, when the host's referee decides.</summary>
        public event Action<VersusVerdict>? VerdictReached;

        public int LocalWins { get; private set; }
        public int OpponentWins { get; private set; }

        /// <summary>Tug of war, from the local player's point of view: 1 is a win for them, -1 a win for the opponent.</summary>
        public double Gauge { get; private set; }

        public int RoundsToWin => Math.Max(1, config.RoundsToWin);

        private double localFactor => localIsHost ? 1 : config.GuestHandicap;
        private double opponentFactor => localIsHost ? config.GuestHandicap : 1;

        /// <summary>Takes the verdict that the host decided (guest side).</summary>
        public void Accept(VersusVerdict verdict) => Verdict ??= verdict;

        public void LocalPartDone(PartResult result)
        {
            local[result.Part] = result;
            settle(result.Part);
        }

        public void OpponentPartDone(PartResult result)
        {
            opponent[result.Part] = result;
            settle(result.Part);
        }

        /// <summary>Survival: a player's health reached zero.</summary>
        public void Died(bool localPlayer)
        {
            if (config.Mode == VersusMode.Survival)
                decide(localPlayer ? Side.Opponent : Side.Local, localPlayer ? "tes PV sont tombés à zéro" : "ses PV sont tombés à zéro");
        }

        /// <summary>The opponent left before the end.</summary>
        public void OpponentForfeited() => decide(Side.Local, "l'adversaire a abandonné");

        /// <summary>Tug of war: called often with both players' scores so far.</summary>
        public void Tick(double nowMs, long localScore, long opponentScore)
        {
            if (config.Mode != VersusMode.TugOfWar || Verdict != null)
                return;

            if (double.IsNaN(lastTick))
            {
                lastTick = nowMs;
                lastLocalScore = localScore;
                lastOpponentScore = opponentScore;
                return;
            }

            if (nowMs - lastTick < tug_window_ms)
                return;

            double gainLocal = Math.Max(0, localScore - lastLocalScore) * localFactor;
            double gainOpponent = Math.Max(0, opponentScore - lastOpponentScore) * opponentFactor;
            double seconds = (nowMs - lastTick) / 1000;

            if (gainLocal + gainOpponent > 0)
                Gauge = Math.Clamp(Gauge + (gainLocal - gainOpponent) / (gainLocal + gainOpponent) * TUG_RATE_PER_SECOND * seconds, -1, 1);

            lastTick = nowMs;
            lastLocalScore = localScore;
            lastOpponentScore = opponentScore;

            if (Gauge >= 1)
                decide(Side.Local, "la jauge est de ton côté");
            else if (Gauge <= -1)
                decide(Side.Opponent, "la jauge est du côté de l'adversaire");
        }

        /// <summary>Both players finished the series: decides it from what was played.</summary>
        public void Conclude(long localTotal, long opponentTotal)
        {
            if (Verdict != null)
                return;

            switch (config.Mode)
            {
                case VersusMode.Rounds when LocalWins != OpponentWins:
                    decide(LocalWins > OpponentWins ? Side.Local : Side.Opponent, $"manches {LocalWins}-{OpponentWins}");
                    return;

                case VersusMode.TugOfWar when Math.Abs(Gauge) > 0.001:
                    decide(Gauge > 0 ? Side.Local : Side.Opponent, "la jauge à la fin");
                    return;
            }

            double a = localTotal * localFactor;
            double b = opponentTotal * opponentFactor;
            decide(a > b ? Side.Local : a < b ? Side.Opponent : Side.Draw, "score total" + (config.GuestHandicap != 1 ? " avec handicap" : string.Empty));
        }

        /// <summary>One line for the screen: where the game stands.</summary>
        public string Summary
        {
            get
            {
                switch (config.Mode)
                {
                    case VersusMode.Rounds:
                        return $"Manches : {LocalWins} - {OpponentWins} (premier à {RoundsToWin})";

                    case VersusMode.Survival:
                        return "Survie : le premier à tomber ou à rater un passage perd";

                    case VersusMode.TugOfWar:
                        return $"Corde : {(Gauge >= 0 ? "+" : string.Empty)}{Gauge * 100:N0} %";

                    default:
                        return string.Empty;
                }
            }
        }

        private void settle(int part)
        {
            if (!local.TryGetValue(part, out var mine) || !opponent.TryGetValue(part, out var theirs) || !settled.Add(part))
                return;

            switch (config.Mode)
            {
                case VersusMode.Rounds:
                    double a = metric(mine) * localFactor;
                    double b = metric(theirs) * opponentFactor;

                    if (a > b)
                        LocalWins++;
                    else if (b > a)
                        OpponentWins++;

                    if (LocalWins >= RoundsToWin)
                        decide(Side.Local, $"manches {LocalWins}-{OpponentWins}");
                    else if (OpponentWins >= RoundsToWin)
                        decide(Side.Opponent, $"manches {LocalWins}-{OpponentWins}");

                    break;

                case VersusMode.Survival:
                    bool localFailed = mine.Accuracy * localFactor < SECTION_FAIL_ACCURACY;
                    bool opponentFailed = theirs.Accuracy * opponentFactor < SECTION_FAIL_ACCURACY;

                    if (localFailed && opponentFailed)
                    {
                        double scoreA = mine.Score * localFactor;
                        double scoreB = theirs.Score * opponentFactor;
                        decide(scoreA > scoreB ? Side.Local : scoreA < scoreB ? Side.Opponent : Side.Draw, "passage raté par les deux, le meilleur score gagne");
                    }
                    else if (localFailed)
                        decide(Side.Opponent, "tu as raté le passage " + (part + 1));
                    else if (opponentFailed)
                        decide(Side.Local, "l'adversaire a raté le passage " + (part + 1));

                    break;
            }
        }

        private double metric(PartResult result) => config.RoundMetric == VersusRoundMetric.Accuracy ? result.Accuracy : result.Score;

        private enum Side
        {
            Local,
            Opponent,
            Draw,
        }

        private void decide(Side side, string reason)
        {
            // Only the host decides: the guest waits for the host's verdict, which it takes with Accept.
            if (Verdict != null || !localIsHost)
                return;

            string winner = side == Side.Draw ? "draw" : (side == Side.Local) == localIsHost ? "host" : "guest";
            Verdict = new VersusVerdict { Winner = winner, Reason = reason };
            VerdictReached?.Invoke(Verdict);
        }
    }

    /// <summary>
    /// The skillset draft: before a game, the players take turns banning skillsets (the host first), and the game is played with what is left.
    /// </summary>
    public class VersusDraft
    {
        private readonly List<string> pool;
        private readonly List<string> bans = new List<string>();

        /// <param name="pool">The skillsets the host picked.</param>
        public VersusDraft(IEnumerable<string> pool)
        {
            this.pool = pool.Distinct().ToList();

            // Two bans each at most, and something always left to play.
            BansEach = Math.Clamp((this.pool.Count - 1) / 2, 0, 2);
        }

        public int BansEach { get; }

        public IReadOnlyList<string> Bans => bans;

        public IReadOnlyList<string> Remaining => pool.Where(s => !bans.Contains(s)).ToList();

        public bool IsFinished => bans.Count >= BansEach * 2;

        /// <summary>Whether the host bans next.</summary>
        public bool HostsTurn => bans.Count % 2 == 0;

        /// <summary>Bans a skillset, if it is that player's turn and the skillset is still there.</summary>
        public bool TryBan(string skillset, bool byHost)
        {
            if (IsFinished || byHost != HostsTurn || !Remaining.Contains(skillset))
                return false;

            bans.Add(skillset);
            return true;
        }
    }
}
