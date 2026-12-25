// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.Linq;
using NUnit.Framework;
using osuTK.Input;
using osu.Framework.Extensions;
using osu.Framework.Graphics;
using osu.Framework.Graphics.Audio;
using osu.Framework.Testing;
using osu.Game.Graphics.UserInterface;
using osu.Game.Graphics.UserInterfaceV2;
using osu.Framework.Screens;
using osu.Game.Beatmaps;
using osu.Game.Configuration;
using osu.Game.OsuSR;
using osu.Game.OsuSR.Screens;
using osu.Game.Rulesets.Mods;
using osu.Game.Rulesets.Osu.OsuSR;
using osu.Game.Tests.Beatmaps.IO;

namespace osu.Game.Tests.Visual.OsuSR
{
    public partial class TestSceneTrainingSession : OsuGameTestScene
    {
        private TrainingSession session = null!;

        // Short segments so a full segment plays within the test's timeouts.
        private readonly SkillsetSegmentFinder finder = new SkillsetSegmentFinder
        {
            SegmentLength = (2000, 2000),
            LeadIn = 500,
            MinimumGap = 0,
            SnapToBars = false,
            // Accept any part of the test map, whatever its patterns.
            MinimumPurity = 0,
            MinimumMatchingObjects = 0,

            // The test map has no clear skillsets: don't keep any part out because of the ones it has.
            SignificantShare = 2,
        };

        // Training sessions only use ranked, approved or loved maps.
        private void markRanked() => Game.Realm.Write(r =>
        {
            foreach (var b in r.All<BeatmapInfo>())
                b.Status = BeatmapOnlineStatus.Ranked;
        });

        [Test]
        public void TestSegmentsChain()
        {
            AddStep("import beatmap", () => BeatmapImportHelper.LoadQuickOszIntoOsu(Game).WaitSafely());
            AddStep("mark maps ranked", markRanked);

            AddStep("enter jumps session", () => Game.ScreenStack.Push(session = new TrainingSession(new[] { Skillset.Jumps }, finder)));
            AddUntilStep("wait for session", () => session.IsCurrentScreen());

            AddStep("allow any star rating", () =>
            {
                session.MinimumStars.Value = 0;
                session.MaximumStars.Value = 12;
            });
            AddStep("start", () => session.StartSession());

            SegmentPlayer player = null!;

            AddUntilStep("wait for segment player", () => (player = (Game.ScreenStack.CurrentScreen as SegmentPlayer)!) != null);
            AddAssert("segment and no fail mods applied", () => player.Mods.Value.OfType<OsuModSegment>().Any() && player.Mods.Value.OfType<ModNoFail>().Any());
            AddUntilStep("gameplay starts at segment", () => player.CurrentGameplayTime, () => Is.GreaterThanOrEqualTo(player.Segment.StartTime - 50));
            AddAssert("only segment objects loaded", () => player.Beatmap.Value.GetPlayableBeatmap(player.Ruleset.Value, player.Mods.Value).HitObjects
                                                                 .All(h => h.StartTime >= player.Segment.FirstObjectTime));

            AddUntilStep("wait for return to session", () => session.IsCurrentScreen());
            AddAssert("one result recorded", () => session.Results, () => Has.Count.EqualTo(1));
            AddUntilStep("next segment starts", () => Game.ScreenStack.CurrentScreen is SegmentPlayer next && next != player);

            AddStep("quit segment", () => Game.ScreenStack.CurrentScreen.Exit());
            AddUntilStep("back at session setup", () => session.IsCurrentScreen());

            AddStep("exit session", () => session.Exit());
            AddAssert("segment mod removed from selection", () => Game.SelectedMods.Value.OfType<OsuModSegment>(), () => Is.Empty);
        }

        [Test]
        public void TestReplayAndSkipKeys()
        {
            AddStep("import beatmap", () => BeatmapImportHelper.LoadQuickOszIntoOsu(Game).WaitSafely());
            AddStep("mark maps ranked", markRanked);

            AddStep("enter jumps session", () => Game.ScreenStack.Push(session = new TrainingSession(new[] { Skillset.Jumps }, finder)));
            AddUntilStep("wait for session", () => session.IsCurrentScreen());

            AddStep("allow any star rating", () =>
            {
                session.MinimumStars.Value = 0;
                session.MaximumStars.Value = 12;
            });
            AddStep("start", () => session.StartSession());

            SegmentPlayer first = null!;
            SegmentPlayer second = null!;

            AddUntilStep("wait for segment player", () => (first = (Game.ScreenStack.CurrentScreen as SegmentPlayer)!) != null && first.CurrentGameplayTime > first.Segment.StartTime);

            AddStep("press F4", () => InputManager.Key(Key.F4));
            AddAssert("F4 was requested", () => first.Requested, () => Is.EqualTo(SegmentExit.Retry));
            AddUntilStep("same section again", () => (second = (Game.ScreenStack.CurrentScreen as SegmentPlayer)!) != null && second != first);
            AddAssert("same segment", () => second.Segment, () => Is.EqualTo(first.Segment));
            AddAssert("nothing recorded, session goes on", () => session.Results, () => Is.Empty);

            AddUntilStep("replayed player is running", () => second.CurrentGameplayTime > second.Segment.StartTime);
            AddStep("press F7", () => InputManager.Key(Key.F7));
            AddUntilStep("another player", () => Game.ScreenStack.CurrentScreen is SegmentPlayer next && next != second);
            AddAssert("skipped part not recorded", () => session.Results, () => Is.Empty);

            AddStep("quit segment", () => Game.ScreenStack.CurrentScreen.Exit());
            AddUntilStep("back at session setup", () => session.IsCurrentScreen());
        }

        [Test]
        public void TestMusicDoesNotPileUpWhenSkippingAndStopsInPause()
        {
            AddStep("import beatmap", () => BeatmapImportHelper.LoadQuickOszIntoOsu(Game).WaitSafely());
            AddStep("mark maps ranked", markRanked);

            AddStep("enter jumps session", () => Game.ScreenStack.Push(session = new TrainingSession(new[] { Skillset.Jumps }, finder)));
            AddUntilStep("wait for session", () => session.IsCurrentScreen());

            AddStep("allow any star rating", () =>
            {
                session.MinimumStars.Value = 0;
                session.MaximumStars.Value = 12;
            });
            AddStep("start", () => session.StartSession());

            SegmentPlayer player = null!;
            AddUntilStep("wait for segment player", () => (player = (Game.ScreenStack.CurrentScreen as SegmentPlayer)!) != null && player.CurrentGameplayTime > player.Segment.StartTime);

            for (int i = 0; i < 3; i++)
            {
                SegmentPlayer previous = player;
                AddStep("skip with F7", () => InputManager.Key(Key.F7));
                AddUntilStep("next part is played", () => (player = (Game.ScreenStack.CurrentScreen as SegmentPlayer)!) != null && player != previous && player.CurrentGameplayTime > player.Segment.StartTime);
            }

            AddWaitStep("let the old tracks fade out", 20);
            AddAssert("exactly one track runs", () => Game.ChildrenOfType<DrawableTrack>().Count(t => t.IsRunning), () => Is.EqualTo(1));

            AddStep("pause", () => player.Pause());
            AddUntilStep("gameplay paused", () => player.ChildrenOfType<Screens.Play.GameplayClockContainer>().First().IsPaused.Value);
            AddWaitStep("wait while paused", 10);
            AddAssert("no music in the pause", () => Game.ChildrenOfType<DrawableTrack>().Count(t => t.IsRunning), () => Is.Zero);

            AddStep("quit segment", () => Game.ScreenStack.CurrentScreen.Exit());
            AddUntilStep("back at session setup", () => session.IsCurrentScreen());
        }

        [Test]
        public void TestSeriesMusicStopsInPauseAndDoesNotPileUp()
        {
            AddStep("import beatmap", () => BeatmapImportHelper.LoadQuickOszIntoOsu(Game).WaitSafely());
            AddStep("mark maps ranked", markRanked);

            AddStep("enter jumps session", () => Game.ScreenStack.Push(session = new TrainingSession(new[] { Skillset.Jumps }, finder)));
            AddUntilStep("wait for session", () => session.IsCurrentScreen());

            AddStep("configure series", () =>
            {
                session.MinimumStars.Value = 0;
                session.MaximumStars.Value = 12;
                session.SeriesMode.Value = true;
                session.SeriesLength.Value = 3;
            });
            AddStep("start", () => session.StartSession());

            SeriesPlayer player = null!;

            AddUntilStep("series player shown", () => (player = (Game.ScreenStack.CurrentScreen as SeriesPlayer)!) != null);
            AddUntilStep("second part's objects in play", () => player.Slots.Count >= 2 && player.CurrentGameplayTime > player.Slots[1].FirstObjectTime + 700);

            AddAssert("music of parts never piles up (at most two while crossfading)", () => runningTracks(player), () => Is.LessThanOrEqualTo(2));

            AddStep("pause", () => player.Pause());
            AddUntilStep("gameplay paused", () => player.ChildrenOfType<Screens.Play.GameplayClockContainer>().First().IsPaused.Value);
            AddWaitStep("wait while paused", 10);
            AddAssert("no music in the pause", () => runningTracks(player), () => Is.Zero);

            AddStep("quit series", () => Game.ScreenStack.CurrentScreen.Exit());
            AddUntilStep("back at session setup", () => session.IsCurrentScreen());
            AddAssert("no music left running", () => Game.ChildrenOfType<DrawableTrack>().Count(t => t.IsRunning), () => Is.LessThanOrEqualTo(1));

            int runningTracks(SeriesPlayer p) => p.Parts.Count(part => part.Beatmap.TrackLoaded && part.Beatmap.Track.IsRunning);
        }

        [Test]
        public void TestMusicWithSeveralMapsSkippedEarlyAndInThePause()
        {
            AddStep("import a first map", () => BeatmapImportHelper.LoadQuickOszIntoOsu(Game).WaitSafely());
            AddStep("import a second map (other music)", () => BeatmapImportHelper.LoadOszIntoOsu(Game).WaitSafely());
            AddStep("mark maps ranked", markRanked);

            AddStep("enter jumps and streams session", () => Game.ScreenStack.Push(session = new TrainingSession(new[] { Skillset.Jumps, Skillset.Streams }, finder)));
            AddUntilStep("wait for session", () => session.IsCurrentScreen());
            AddStep("allow any star rating", () =>
            {
                session.MinimumStars.Value = 0;
                session.MaximumStars.Value = 12;
            });
            AddStep("start", () => session.StartSession());

            SegmentPlayer player = null!;

            // Skipped as soon as each part is shown, before its music has even started: the fades of the previous maps must not stay.
            for (int i = 0; i < 5; i++)
            {
                SegmentPlayer previous = player;
                AddUntilStep("a part is shown", () => (player = (Game.ScreenStack.CurrentScreen as SegmentPlayer)!) != null && player != previous);
                AddStep("skip at once with F7", () => InputManager.Key(Key.F7));
            }

            AddUntilStep("a part is played", () => (player = (Game.ScreenStack.CurrentScreen as SegmentPlayer)!) != null && player.CurrentGameplayTime > player.Segment.StartTime);

            // The global "next music" key (F5) must do nothing during a play: it used to change the map under the player and start another track, still running in the pause.
            WorkingBeatmap playedMap = null!;
            AddStep("remember the played map", () => playedMap = Game.Beatmap.Value);
            AddStep("press next music 5 times", () =>
            {
                for (int i = 0; i < 5; i++)
                    InputManager.Key(Key.F5);
            });
            AddAssert("the map did not change", () => Game.Beatmap.Value, () => Is.SameAs(playedMap));

            AddWaitStep("let the old tracks fade out", 20);
            AddAssert("exactly one track runs", () => Game.ChildrenOfType<DrawableTrack>().Count(t => t.IsRunning), () => Is.EqualTo(1));

            AddStep("pause", () => player.Pause());
            AddUntilStep("gameplay paused", () => player.ChildrenOfType<Screens.Play.GameplayClockContainer>().First().IsPaused.Value);
            AddWaitStep("wait while paused", 10);
            AddAssert("no music in the pause", () => Game.ChildrenOfType<DrawableTrack>().Count(t => t.IsRunning), () => Is.Zero);

            AddStep("quit segment", () => Game.ScreenStack.CurrentScreen.Exit());
            AddUntilStep("back at session setup", () => session.IsCurrentScreen());
            AddWaitStep("let the music fade", 10);
            AddAssert("the session left no music running behind", () => Game.ChildrenOfType<DrawableTrack>().Count(t => t.IsRunning), () => Is.LessThanOrEqualTo(1));
        }

        [Test]
        public void TestSeriesWithSeveralMapsPausedDuringACrossfade()
        {
            AddStep("import a first map", () => BeatmapImportHelper.LoadQuickOszIntoOsu(Game).WaitSafely());
            AddStep("import a second map (other music)", () => BeatmapImportHelper.LoadOszIntoOsu(Game).WaitSafely());
            AddStep("mark maps ranked", markRanked);

            AddStep("enter session", () => Game.ScreenStack.Push(session = new TrainingSession(new[] { Skillset.Jumps, Skillset.Streams }, finder)));
            AddUntilStep("wait for session", () => session.IsCurrentScreen());

            AddStep("configure series", () =>
            {
                session.MinimumStars.Value = 0;
                session.MaximumStars.Value = 12;
                session.SeriesMode.Value = true;
                session.SeriesLength.Value = 4;
            });
            AddStep("start", () => session.StartSession());

            SeriesPlayer player = null!;
            AddUntilStep("series player shown", () => (player = (Game.ScreenStack.CurrentScreen as SeriesPlayer)!) != null);

            // Never more tracks running than there are parts audible (two at most: the one fading out and the one fading in).
            AddUntilStep("the series is playing", () => player.CurrentGameplayTime > player.Slots[0].FirstObjectTime);

            WorkingBeatmap playedMap = null!;
            AddStep("remember the played map", () => playedMap = Game.Beatmap.Value);
            AddStep("press next music 5 times", () =>
            {
                for (int i = 0; i < 5; i++)
                    InputManager.Key(Key.F5);
            });
            AddAssert("the map did not change", () => Game.Beatmap.Value, () => Is.SameAs(playedMap));
            // The crossfade is wanted, but if the second part is slow to come (it is prepared in the background) any moment of the play will do.
            var wait = new System.Diagnostics.Stopwatch();
            AddStep("start waiting", () => wait.Restart());
            AddUntilStep("two parts are audible at once (or a few seconds passed)", () =>
            {
                Assert.That(runningTracks(player), Is.LessThanOrEqualTo(Math.Max(1, audibleParts(player))));
                return audibleParts(player) >= 2 || wait.Elapsed.TotalSeconds > 6;
            });

            AddStep("pause in the middle of the crossfade", () => player.Pause());
            AddUntilStep("gameplay paused", () => player.ChildrenOfType<Screens.Play.GameplayClockContainer>().First().IsPaused.Value);
            AddWaitStep("wait while paused", 10);
            AddAssert("no music in the pause", () => runningTracks(player), () => Is.Zero);

            AddStep("quit series", () => Game.ScreenStack.CurrentScreen.Exit());
            AddUntilStep("back at session setup", () => session.IsCurrentScreen());
            AddAssert("no part's music left running", () => player.Parts.Count(part => part.Beatmap.TrackLoaded && part.Beatmap.Track.IsRunning), () => Is.Zero);

            int runningTracks(SeriesPlayer p) => p.Parts.Select(part => part.Beatmap).Distinct().Count(b => b.TrackLoaded && b.Track.IsRunning);
            int audibleParts(SeriesPlayer p) => Enumerable.Range(0, p.Slots.Count).Count(i => SeriesTimeline.IsAudible(p.Slots, i, p.CurrentGameplayTime));
        }

        [Test]
        public void TestSeriesPartCanBeSkippedWithF7()
        {
            AddStep("import a first map", () => BeatmapImportHelper.LoadQuickOszIntoOsu(Game).WaitSafely());
            AddStep("import a second map (other music)", () => BeatmapImportHelper.LoadOszIntoOsu(Game).WaitSafely());
            AddStep("mark maps ranked", markRanked);

            AddStep("enter session", () => Game.ScreenStack.Push(session = new TrainingSession(new[] { Skillset.Jumps, Skillset.Streams }, finder)));
            AddUntilStep("wait for session", () => session.IsCurrentScreen());

            AddStep("configure series", () =>
            {
                session.MinimumStars.Value = 0;
                session.MaximumStars.Value = 12;
                session.SeriesMode.Value = true;
                session.SeriesLength.Value = 3;
            });
            AddStep("start", () => session.StartSession());

            SeriesPlayer player = null!;
            SegmentResultLike firstPart = default;

            AddUntilStep("series player shown", () => (player = (Game.ScreenStack.CurrentScreen as SeriesPlayer)!) != null);
            AddUntilStep("the first part is played and the second one is ready", () => player.Slots.Count >= 2 && player.CurrentGameplayTime > player.Slots[0].FirstObjectTime + 300);
            AddStep("remember the first part", () => firstPart = new SegmentResultLike(player.Parts[0].Segment));

            AddAssert("the next part is still far", () => player.Slots[1].MusicStart - player.CurrentGameplayTime, () => Is.GreaterThan(1000));
            AddStep("press F7", () => InputManager.Key(Key.F7));
            AddAssert("jumped to the start of the second part's music", () => player.CurrentGameplayTime, () => Is.GreaterThanOrEqualTo(player.Slots[1].MusicStart - 50));

            AddUntilStep("second part's objects in play", () => player.CurrentGameplayTime > player.Slots[1].FirstObjectTime + 300);
            AddUntilStep("music of the second part runs", () => player.Parts[1].Beatmap.Track.IsRunning);
            AddAssert("not more than one track runs", () => player.Parts.Select(p => p.Beatmap).Distinct().Count(b => b.TrackLoaded && b.Track.IsRunning), () => Is.LessThanOrEqualTo(2));

            AddStep("quit series", () => Game.ScreenStack.CurrentScreen.Exit());
            AddUntilStep("back at session setup", () => session.IsCurrentScreen());
            AddAssert("the skipped part is not in the results", () => player.Results.Any(r => r.Segment == firstPart.Segment), () => Is.False);
        }

        private readonly record struct SegmentResultLike(MapSegment Segment);

        [Test]
        public void TestSeriesSkipEdgeCases()
        {
            AddStep("import a first map", () => BeatmapImportHelper.LoadQuickOszIntoOsu(Game).WaitSafely());
            AddStep("import a second map (other music)", () => BeatmapImportHelper.LoadOszIntoOsu(Game).WaitSafely());
            AddStep("mark maps ranked", markRanked);

            AddStep("enter session", () => Game.ScreenStack.Push(session = new TrainingSession(new[] { Skillset.Jumps, Skillset.Streams }, finder)));
            AddUntilStep("wait for session", () => session.IsCurrentScreen());

            AddStep("configure series", () =>
            {
                session.MinimumStars.Value = 0;
                session.MaximumStars.Value = 12;
                session.SeriesMode.Value = true;
                session.SeriesLength.Value = 4;
            });
            AddStep("start", () => session.StartSession());

            SeriesPlayer player = null!;
            double timeBefore = 0;

            AddUntilStep("series player shown", () => (player = (Game.ScreenStack.CurrentScreen as SeriesPlayer)!) != null);
            AddUntilStep("the first part is played and two more are ready", () => player.Slots.Count >= 3 && player.CurrentGameplayTime > player.Slots[0].FirstObjectTime + 300);

            AddStep("pause", () => player.Pause());
            AddUntilStep("gameplay paused", () => player.ChildrenOfType<Screens.Play.GameplayClockContainer>().First().IsPaused.Value);
            AddStep("remember the time", () => timeBefore = player.CurrentGameplayTime);
            AddStep("press F7 in the pause", () => InputManager.Key(Key.F7));
            AddAssert("nothing was skipped in the pause", () => player.CurrentGameplayTime, () => Is.EqualTo(timeBefore).Within(1));
            AddStep("resume", () => player.ChildrenOfType<Screens.Play.GameplayClockContainer>().First().Start());
            AddUntilStep("playing again", () => !player.ChildrenOfType<Screens.Play.GameplayClockContainer>().First().IsPaused.Value);

            AddStep("press F7 twice at once", () =>
            {
                InputManager.Key(Key.F7);
                InputManager.Key(Key.F7);
            });
            AddAssert("two parts were skipped", () => player.CurrentGameplayTime, () => Is.GreaterThanOrEqualTo(player.Slots[2].MusicStart - 50));

            AddStep("quit series", () => Game.ScreenStack.CurrentScreen.Exit());
            AddUntilStep("back at session setup", () => session.IsCurrentScreen());
            AddAssert("the skipped parts are not in the results", () => player.Results.Any(r => r.Segment == player.Parts[0].Segment || r.Segment == player.Parts[1].Segment), () => Is.False);
        }

        [Test]
        public void TestLeavingAndReopeningTrainingKeepsTheIndexAndSettings()
        {
            AddStep("import beatmap", () => BeatmapImportHelper.LoadQuickOszIntoOsu(Game).WaitSafely());
            AddStep("mark maps ranked", markRanked);

            AddStep("enter session", () => Game.ScreenStack.Push(session = new TrainingSession(new[] { Skillset.Jumps }, finder)));
            AddUntilStep("wait for session", () => session.IsCurrentScreen());
            AddStep("set 0-11 stars", () =>
            {
                session.MinimumStars.Value = 0;
                session.MaximumStars.Value = 11;
            });

            // Out and back in, quickly, while the index may still be running.
            AddStep("leave", () => session.Exit());
            AddUntilStep("back on the menu", () => !(Game.ScreenStack.CurrentScreen is TrainingSession));
            AddStep("enter again", () => Game.ScreenStack.Push(session = new TrainingSession(new[] { Skillset.Jumps }, finder)));
            AddUntilStep("wait for session", () => session.IsCurrentScreen() && session.IsLoaded);

            AddAssert("settings kept", () => (session.MinimumStars.Value, session.MaximumStars.Value), () => Is.EqualTo((0.0, 11.0)));

            AddStep("start", () => session.StartSession());
            AddUntilStep("a part is played", () => Game.ScreenStack.CurrentScreen is SegmentPlayer);
            AddStep("quit", () => Game.ScreenStack.CurrentScreen.Exit());
            AddUntilStep("back at session setup", () => session.IsCurrentScreen());
            AddStep("exit session", () => session.Exit());
        }

        [Test]
        public void TestChangingThePurityDuringASessionKeepsItGoing()
        {
            AddStep("import beatmap", () => BeatmapImportHelper.LoadQuickOszIntoOsu(Game).WaitSafely());
            AddStep("mark maps ranked", markRanked);

            AddStep("enter jumps session", () => Game.ScreenStack.Push(session = new TrainingSession(new[] { Skillset.Jumps }, finder)));
            AddUntilStep("wait for session", () => session.IsCurrentScreen());
            AddStep("allow any star rating", () =>
            {
                session.MinimumStars.Value = 0;
                session.MaximumStars.Value = 12;
            });
            AddStep("start", () => session.StartSession());
            AddUntilStep("a part is played", () => Game.ScreenStack.CurrentScreen is SegmentPlayer);

            AddStep("raise the purity while playing", () => session.MinimumSkillsetShare.Value = 90);
            AddAssert("every note skillset asks for at least 90%", () => SkillsetCombinations.SHARE_SETTING_SKILLSETS.All(k => session.MinimumShares[k] >= 0.9 - 1e-9));
            AddStep("back to each skillset's own", () => session.MinimumSkillsetShare.Value = 0);
            AddAssert("defaults again", () => session.MinimumShares[Skillset.Jumps], () => Is.EqualTo(SkillsetCombinations.MinimumShare(Skillset.Jumps)));

            AddUntilStep("session goes on", () => session.Results.Count >= 1 || Game.ScreenStack.CurrentScreen is SegmentPlayer);
            AddStep("quit", () => Game.ScreenStack.CurrentScreen.Exit());
            AddUntilStep("back at session setup", () => session.IsCurrentScreen());
            AddStep("exit session", () => session.Exit());
        }

        [Test]
        public void TestPauseThenQuitEndsTheSession()
        {
            // Longer parts than the other tests, so there is time to pause in the middle of one.
            var longFinder = new SkillsetSegmentFinder
            {
                SegmentLength = (12000, 12000),
                LeadIn = 500,
                MinimumGap = 0,
                SnapToBars = false,
                MinimumPurity = 0,
                MinimumMatchingObjects = 0,
                SignificantShare = 2,
            };

            AddStep("import beatmap", () => BeatmapImportHelper.LoadQuickOszIntoOsu(Game).WaitSafely());
            AddStep("mark maps ranked", markRanked);

            AddStep("enter jumps session", () => Game.ScreenStack.Push(session = new TrainingSession(new[] { Skillset.Jumps }, longFinder)));
            AddUntilStep("wait for session", () => session.IsCurrentScreen());
            AddStep("allow any star rating", () =>
            {
                session.MinimumStars.Value = 0;
                session.MaximumStars.Value = 12;
            });
            AddStep("start", () => session.StartSession());

            SegmentPlayer player = null!;

            AddUntilStep("segment running", () => (player = (Game.ScreenStack.CurrentScreen as SegmentPlayer)!) != null && player.CurrentGameplayTime > player.Segment.FirstObjectTime - 200);
            AddStep("pause", () => player.Pause());
            AddUntilStep("gameplay paused", () => player.ChildrenOfType<Screens.Play.GameplayClockContainer>().First().IsPaused.Value);

            double pausedAt = 0;
            AddStep("remember the time", () => pausedAt = player.CurrentGameplayTime);
            AddWaitStep("wait while paused", 10);
            AddAssert("time did not move", () => player.CurrentGameplayTime, () => Is.EqualTo(pausedAt).Within(1));
            AddAssert("nothing recorded while paused", () => session.Results, () => Is.Empty);

            AddStep("quit from the pause menu", () => player.Exit());
            AddUntilStep("back at session setup", () => session.IsCurrentScreen());
            AddAssert("no part counted", () => session.Results, () => Is.Empty);
            AddStep("exit session", () => session.Exit());
            AddAssert("segment mod removed from selection", () => Game.SelectedMods.Value.OfType<OsuModSegment>(), () => Is.Empty);
        }

        [Test]
        public void TestSeriesIsOneContinuousGameplay()
        {
            AddStep("import beatmap", () => BeatmapImportHelper.LoadQuickOszIntoOsu(Game).WaitSafely());
            AddStep("mark maps ranked", markRanked);

            AddStep("enter jumps session", () => Game.ScreenStack.Push(session = new TrainingSession(new[] { Skillset.Jumps }, finder)));
            AddUntilStep("wait for session", () => session.IsCurrentScreen());

            AddStep("configure series of 2", () =>
            {
                session.MinimumStars.Value = 0;
                session.MaximumStars.Value = 12;
                session.SeriesMode.Value = true;
                session.SeriesLength.Value = 3;
            });
            AddStep("start", () => session.StartSession());

            SeriesPlayer player = null!;

            AddUntilStep("series player shown", () => (player = (Game.ScreenStack.CurrentScreen as SeriesPlayer)!) != null);
            AddAssert("one beatmap for the whole series", () => Game.Beatmap.Value is SeriesWorkingBeatmap);
            AddUntilStep("next parts are added while playing", () => player.Parts.Count >= 2);
            AddAssert("parts on an increasing timeline", () => player.Slots.Zip(player.Slots.Skip(1), (a, b) => b.FirstObjectTime > a.EndTime).All(x => x));
            AddAssert("all hit objects after the start", () => player.Beatmap.Value.GetPlayableBeatmap(player.Ruleset.Value, player.Mods.Value).HitObjects.All(h => h.StartTime >= 0));
            AddUntilStep("gameplay clock runs", () => player.CurrentGameplayTime, () => Is.GreaterThan(0));
            AddStep("quit series", () => Game.ScreenStack.CurrentScreen.Exit());
            AddUntilStep("back at session setup", () => session.IsCurrentScreen());
            AddStep("exit session", () => session.Exit());
        }

        [Test]
        public void TestAdaptiveDifficultyKeepsSinglePartsGoing()
        {
            AddStep("import beatmap", () => BeatmapImportHelper.LoadQuickOszIntoOsu(Game).WaitSafely());
            AddStep("mark maps ranked", markRanked);

            AddStep("enter jumps session", () => Game.ScreenStack.Push(session = new TrainingSession(new[] { Skillset.Jumps }, finder)));
            AddUntilStep("wait for session", () => session.IsCurrentScreen());
            AddStep("adaptive, any star rating", () =>
            {
                session.AdaptiveDifficulty.Value = true;
                session.MinimumStars.Value = 0;
                session.MaximumStars.Value = 12;
            });
            AddStep("start", () => session.StartSession());

            // Nothing is played perfectly here, so the range moves down; it must still find parts in it (or fall back to the chosen range).
            AddUntilStep("two parts recorded", () => session.Results.Count >= 2);
            AddUntilStep("a third part starts", () => Game.ScreenStack.CurrentScreen is SegmentPlayer);
            AddStep("quit", () => Game.ScreenStack.CurrentScreen.Exit());
            AddUntilStep("back at session setup", () => session.IsCurrentScreen());
            AddStep("exit session", () => session.Exit());
        }

        [Test]
        public void TestPartPlayedBelowTheAccuracyIsPlayedAgain()
        {
            AddStep("import beatmap", () => BeatmapImportHelper.LoadQuickOszIntoOsu(Game).WaitSafely());
            AddStep("mark maps ranked", markRanked);

            AddStep("enter jumps session", () => Game.ScreenStack.Push(session = new TrainingSession(new[] { Skillset.Jumps }, finder)));
            AddUntilStep("wait for session", () => session.IsCurrentScreen());
            AddStep("play again under 100%, any star rating", () =>
            {
                session.RetryBelowAccuracy.Value = 100;
                session.MinimumStars.Value = 0;
                session.MaximumStars.Value = 12;
            });
            AddStep("start", () => session.StartSession());

            SegmentPlayer first = null!;
            MapSegment firstSegment = null!;

            AddUntilStep("first part is played", () => (first = (Game.ScreenStack.CurrentScreen as SegmentPlayer)!) != null);
            AddStep("remember its section", () => firstSegment = first.Segment);

            // Nothing is hit here: the part is far from 100%, so the same section comes back.
            AddUntilStep("the first part is recorded", () => session.Results.Count >= 1);
            AddUntilStep("the same section is played again", () => Game.ScreenStack.CurrentScreen is SegmentPlayer again && again != first && again.Segment == firstSegment);

            AddStep("quit", () => Game.ScreenStack.CurrentScreen.Exit());
            AddUntilStep("back at session setup", () => session.IsCurrentScreen());
            AddStep("exit session", () => session.Exit());
        }

        [Test]
        public void TestSeriesMusicFollowsAudioOffset()
        {
            AddStep("import beatmap", () => BeatmapImportHelper.LoadQuickOszIntoOsu(Game).WaitSafely());
            AddStep("mark maps ranked", markRanked);
            AddStep("set global audio offset to 100 ms", () => Game.LocalConfig.SetValue(OsuSetting.AudioOffset, 100.0));

            // Each beatmap has its own offset, on top of the global one. The music may be up to 80 ms off before it is moved, hence the margin.
            AddStep("set a different offset on each beatmap", () => Game.Realm.Write(r =>
            {
                int i = 0;

                foreach (var b in r.All<BeatmapInfo>())
                    b.UserSettings.Offset = 200 * (i++ % 3);
            }));

            AddStep("enter jumps session", () => Game.ScreenStack.Push(session = new TrainingSession(new[] { Skillset.Jumps }, finder)));
            AddUntilStep("wait for session", () => session.IsCurrentScreen());

            AddStep("configure series", () =>
            {
                session.MinimumStars.Value = 0;
                session.MaximumStars.Value = 12;
                session.SeriesMode.Value = true;
                session.SeriesLength.Value = 3;
            });
            AddStep("start", () => session.StartSession());

            SeriesPlayer player = null!;

            AddUntilStep("series player shown", () => (player = (Game.ScreenStack.CurrentScreen as SeriesPlayer)!) != null);
            AddUntilStep("first part's objects in play", () => player.CurrentGameplayTime, () => Is.GreaterThan(player.Slots[0].FirstObjectTime + 700));

            // Like in a normal play, the gameplay clock runs ahead of the music by the offset.
            AddAssert("music is behind the gameplay clock by the global + beatmap offset", () => player.CurrentGameplayTime - player.Slots[0].Shift - player.Parts[0].Beatmap.Track.CurrentTime, () => Is.EqualTo(100 + player.Parts[0].Beatmap.BeatmapInfo.UserSettings.Offset).Within(100));

            // The parts that follow (the series goes on without any pause) are shifted the same way.
            AddUntilStep("second part's objects in play", () => player.Slots.Count >= 2 && player.CurrentGameplayTime > player.Slots[1].FirstObjectTime + 700);
            AddAssert("second part's music is behind by the global + its own beatmap offset", () => player.CurrentGameplayTime - player.Slots[1].Shift - player.Parts[1].Beatmap.Track.CurrentTime, () => Is.EqualTo(100 + player.Parts[1].Beatmap.BeatmapInfo.UserSettings.Offset).Within(100));

            AddStep("quit series", () => Game.ScreenStack.CurrentScreen.Exit());
            AddUntilStep("back at session setup", () => session.IsCurrentScreen());
            AddStep("exit session", () => session.Exit());
            AddStep("reset audio offset", () => Game.LocalConfig.SetValue(OsuSetting.AudioOffset, 0.0));
        }

        [Test]
        public void TestFinishedSessionIsRecordedInTheHistory()
        {
            AddStep("import beatmap", () => BeatmapImportHelper.LoadQuickOszIntoOsu(Game).WaitSafely());
            AddStep("mark maps ranked", markRanked);

            AddStep("enter jumps session", () => Game.ScreenStack.Push(session = new TrainingSession(new[] { Skillset.Jumps }, finder)));
            AddUntilStep("wait for session", () => session.IsCurrentScreen());
            AddAssert("no history yet", () => SessionHistory.Load(Game.Storage).Sessions, () => Is.Empty);

            AddStep("allow any star rating", () =>
            {
                session.MinimumStars.Value = 0;
                session.MaximumStars.Value = 12;
            });
            AddStep("start", () => session.StartSession());

            AddUntilStep("one part played", () => session.Results.Count == 1);
            AddUntilStep("second part starts", () => Game.ScreenStack.CurrentScreen is SegmentPlayer);
            AddStep("quit", () => Game.ScreenStack.CurrentScreen.Exit());
            AddUntilStep("back at session setup", () => session.IsCurrentScreen());

            AddAssert("session recorded once", () => SessionHistory.Load(Game.Storage).Sessions, () => Has.Count.EqualTo(1));
            AddAssert("with jumps", () => SessionHistory.Load(Game.Storage).LastOf(Skillset.Jumps)?.Parts, () => Is.EqualTo(1));
        }

        [Test]
        public void TestMixedSkillsetsAlternate()
        {
            AddStep("import beatmap", () => BeatmapImportHelper.LoadQuickOszIntoOsu(Game).WaitSafely());
            AddStep("mark maps ranked", markRanked);

            AddStep("enter mixed session", () => Game.ScreenStack.Push(session = new TrainingSession(new[] { Skillset.Jumps, Skillset.Streams }, finder)));
            AddUntilStep("wait for session", () => session.IsCurrentScreen());
            AddAssert("both skillsets selected", () => session.SelectedSkillsets, () => Is.EquivalentTo(new[] { Skillset.Jumps, Skillset.Streams }));

            AddStep("allow any star rating", () =>
            {
                session.MinimumStars.Value = 0;
                session.MaximumStars.Value = 12;
            });
            AddStep("start", () => session.StartSession());

            SegmentPlayer first = null!;

            AddUntilStep("wait for first segment", () => (first = (Game.ScreenStack.CurrentScreen as SegmentPlayer)!) != null);
            AddUntilStep("wait for return to session", () => session.IsCurrentScreen());
            AddUntilStep("second segment uses the other skillset", () => Game.ScreenStack.CurrentScreen is SegmentPlayer second && second != first && second.Segment.Skillset != first.Segment.Skillset);

            AddStep("quit segment", () => Game.ScreenStack.CurrentScreen.Exit());
            AddUntilStep("back at session setup", () => session.IsCurrentScreen());
            AddStep("exit session", () => session.Exit());
        }

        [Test]
        public void TestNoMapsInRange()
        {
            AddStep("enter jumps session", () => Game.ScreenStack.Push(session = new TrainingSession(new[] { Skillset.Jumps }, finder)));
            AddUntilStep("wait for session", () => session.IsCurrentScreen());

            AddStep("start", () => session.StartSession());
            AddWaitStep("wait a bit", 5);
            AddAssert("still at session", () => session.IsCurrentScreen());
            AddAssert("no player", () => Game.ScreenStack.CurrentScreen, () => Is.Not.InstanceOf<SegmentPlayer>());
        }

        [Test]
        public void TestProfileIsSavedAndRestored()
        {
            AddStep("enter session", () => Game.ScreenStack.Push(session = new TrainingSession(new[] { Skillset.Jumps }, finder)));
            AddUntilStep("wait for session", () => session.IsCurrentScreen() && session.IsLoaded);

            AddStep("set 5-7 stars", () =>
            {
                session.MinimumStars.Value = 5;
                session.MaximumStars.Value = 7;
            });
            AddStep("name the profile", () => session.ChildrenOfType<OsuTextBox>().First(t => t.PlaceholderText == "Nom du profil").Text = "routine test");
            AddStep("save it", () => session.ChildrenOfType<RoundedButton>().First(b => b.Text.ToString().StartsWith("Sauver le réglage", StringComparison.Ordinal)).TriggerClick());
            AddAssert("profile listed", () => SessionProfiles.List(Game.Storage), () => Has.Member("routine test"));
            AddUntilStep("profile button shown", () => session.ChildrenOfType<RoundedButton>().Any(b => b.Text.ToString() == "routine test"));

            AddStep("change the range", () =>
            {
                session.MinimumStars.Value = 1;
                session.MaximumStars.Value = 2;
            });
            AddStep("load the profile", () => session.ChildrenOfType<RoundedButton>().First(b => b.Text.ToString() == "routine test").TriggerClick());
            AddAssert("range restored", () => (session.MinimumStars.Value, session.MaximumStars.Value), () => Is.EqualTo((5.0, 7.0)));

            AddStep("delete it", () =>
            {
                var load = session.ChildrenOfType<RoundedButton>().First(b => b.Text.ToString() == "routine test");
                var row = load.FindClosestParent<osu.Framework.Graphics.Containers.GridContainer>()!;
                row.ChildrenOfType<RoundedButton>().First(b => b.Text.ToString() == "×").TriggerClick();
            });
            AddAssert("profile gone", () => SessionProfiles.List(Game.Storage), () => Has.No.Member("routine test"));

            AddStep("exit session", () => session.Exit());
        }
    }
}
