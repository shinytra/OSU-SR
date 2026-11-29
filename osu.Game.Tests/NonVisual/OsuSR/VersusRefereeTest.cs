// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using NUnit.Framework;
using osu.Game.OsuSR.Versus;

namespace osu.Game.Tests.NonVisual.OsuSR
{
    [TestFixture]
    public class VersusRefereeTest
    {
        private static PartResult part(int index, double accuracy, long score = 1000) => new PartResult { Part = index, Accuracy = accuracy, Score = score };

        [Test]
        public void TestRoundsFirstToWinTakesIt()
        {
            var referee = new VersusReferee(new VersusConfig { Mode = VersusMode.Rounds, RoundsToWin = 2 }, true);

            referee.LocalPartDone(part(0, 0.97));
            referee.OpponentPartDone(part(0, 0.95));
            Assert.That(referee.Verdict, Is.Null);
            Assert.That(referee.LocalWins, Is.EqualTo(1));

            // Results can come in any order.
            referee.OpponentPartDone(part(1, 0.99));
            referee.LocalPartDone(part(1, 0.90));
            Assert.That(referee.Verdict, Is.Null);

            referee.LocalPartDone(part(2, 0.96));
            referee.OpponentPartDone(part(2, 0.94));
            Assert.That(referee.Verdict?.Winner, Is.EqualTo("host"));
        }

        [Test]
        public void TestGuestDoesNotDecideAndAcceptsTheHostsVerdict()
        {
            var referee = new VersusReferee(new VersusConfig { Mode = VersusMode.Rounds, RoundsToWin = 1 }, false);

            referee.LocalPartDone(part(0, 0.99));
            referee.OpponentPartDone(part(0, 0.90));
            Assert.That(referee.Verdict, Is.Null);

            referee.Accept(new VersusVerdict { Winner = "guest" });
            Assert.That(referee.Verdict?.Describe(false), Is.EqualTo("Victoire"));
        }

        [Test]
        public void TestHandicapTurnsARoundAround()
        {
            var referee = new VersusReferee(new VersusConfig { Mode = VersusMode.Rounds, RoundsToWin = 1, GuestHandicap = 1.1 }, true);

            // The guest's 90 % counts as 99 %.
            referee.LocalPartDone(part(0, 0.95));
            referee.OpponentPartDone(part(0, 0.90));
            Assert.That(referee.Verdict?.Winner, Is.EqualTo("guest"));
        }

        [Test]
        public void TestSurvivalFirstToFailLoses()
        {
            var referee = new VersusReferee(new VersusConfig { Mode = VersusMode.Survival }, true);

            referee.LocalPartDone(part(0, 0.9));
            referee.OpponentPartDone(part(0, 0.85));
            Assert.That(referee.Verdict, Is.Null);

            referee.LocalPartDone(part(1, 0.9));
            referee.OpponentPartDone(part(1, 0.7));
            Assert.That(referee.Verdict?.Winner, Is.EqualTo("host"));
        }

        [Test]
        public void TestSurvivalDeathEndsItAtOnce()
        {
            var referee = new VersusReferee(new VersusConfig { Mode = VersusMode.Survival }, true);
            referee.Died(true);
            Assert.That(referee.Verdict?.Winner, Is.EqualTo("guest"));
        }

        [Test]
        public void TestTugOfWarGaugeMovesTowardsTheBetterPlayer()
        {
            var referee = new VersusReferee(new VersusConfig { Mode = VersusMode.TugOfWar }, true);
            long mine = 0;
            long theirs = 0;

            for (int second = 0; second <= 40; second++)
            {
                mine += 3000;
                theirs += 1000;
                referee.Tick(second * 1000, mine, theirs);
            }

            Assert.That(referee.Gauge, Is.GreaterThan(0.3));
            Assert.That(referee.Verdict, Is.Null);

            for (int second = 41; second <= 400 && referee.Verdict == null; second++)
            {
                mine += 3000;
                theirs += 1000;
                referee.Tick(second * 1000, mine, theirs);
            }

            Assert.That(referee.Verdict?.Winner, Is.EqualTo("host"));
        }

        [Test]
        public void TestTotalScoreWithHandicap()
        {
            var referee = new VersusReferee(new VersusConfig { Mode = VersusMode.TotalScore, GuestHandicap = 1.2 }, true);
            referee.Conclude(1_000_000, 900_000);
            Assert.That(referee.Verdict?.Winner, Is.EqualTo("guest"));
        }

        [Test]
        public void TestDraftAlternatesAndLeavesSomething()
        {
            var draft = new VersusDraft(new[] { "Jumps", "Streams", "Bursts", "Alt", "Tech" });

            Assert.That(draft.BansEach, Is.EqualTo(2));
            Assert.That(draft.TryBan("Jumps", false), Is.False, "not the guest's turn");
            Assert.That(draft.TryBan("Jumps", true), Is.True);
            Assert.That(draft.TryBan("Jumps", false), Is.False, "already banned");
            Assert.That(draft.TryBan("Streams", false), Is.True);
            Assert.That(draft.TryBan("Bursts", true), Is.True);
            Assert.That(draft.TryBan("Alt", false), Is.True);
            Assert.That(draft.IsFinished, Is.True);
            Assert.That(draft.Remaining, Is.EqualTo(new[] { "Tech" }));
        }
    }
}
