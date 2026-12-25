// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using osu.Framework.Allocation;
using osu.Framework.Audio;
using osu.Framework.Bindables;
using osu.Framework.Graphics;
using osu.Framework.Graphics.Containers;
using osu.Framework.Platform;
using osu.Framework.Screens;
using osu.Framework.Threading;
using osu.Game.Beatmaps;
using osu.Game.Database;
using osu.Game.Graphics.Containers;
using osu.Game.Graphics.Sprites;
using osu.Game.Graphics.UserInterfaceV2;
using osu.Game.OsuSR.Versus;
using osu.Game.Overlays;
using osu.Game.Overlays.Mods;
using osu.Game.Overlays.Settings;
using osu.Game.Rulesets;
using osu.Game.Rulesets.Mods;
using osu.Game.Screens;
using osu.Game.Screens.Backgrounds;

namespace osu.Game.OsuSR.Screens
{
    /// <summary>
    /// A continuous training session: plays the hardest segment for one <see cref="Skillset"/> of random local maps
    /// within a star rating range, one after the other, with a short countdown in between.
    /// </summary>
    public partial class TrainingSession : OsuScreen
    {
        /// <summary>How long the countdown between two segments lasts (ms). The next map's music fades in meanwhile.</summary>
        public const double COUNTDOWN_DURATION = 3000;

        /// <summary>How many maps to try before giving up on finding a playable segment.</summary>
        /// <remarks>Some skillsets only exist in a few maps, so this is generous.</remarks>
        private const int max_attempts = 150;

        /// <summary>Survival: how many stars harder than the chosen range the parts may get.</summary>
        private const double survival_star_reach = 4;

        /// <summary>How much of the build-up before the hard part (the pre-drop) a series part includes at most (ms).</summary>
        public const double PRE_DROP = 12_000;

        /// <summary>How much of what follows the hard part (the post-drop) a series part includes at most (ms).</summary>
        public const double POST_DROP = 5_000;

        /// <summary>A tempo-matched pool needs at least this many maps, otherwise the tolerance is widened.</summary>
        private const int min_bpm_pool_size = 5;

        /// <summary>
        /// The star range applies to the played segment, which is usually easier than its map.
        /// Maps are pre-selected with a wider range, then each candidate segment's own star rating decides.
        /// </summary>
        private const double map_stars_lower_factor = 0.6;

        private const double map_stars_upper_factor = 1.8;

        /// <summary>A star rating no map reaches: the index goes through the whole library, whatever the ratings.</summary>
        private const double no_star_limit = 100_000;

        /// <summary>
        /// Whether each skillset is part of the session. With several, segments alternate between them, or hold all of them (see <see cref="MixMode"/>).
        /// </summary>
        // (A dictionary keeps the order things were added in until something is removed: this is the menu order.)
        public readonly IReadOnlyDictionary<Skillset, BindableBool> SkillsetEnabled = SkillsetCombinations.MENU_ORDER.ToDictionary(s => s, _ => new BindableBool());

        // OSU SR: every skillset has a checkbox: mixes of skillsets are the combo mode, not skillsets of their own.
        private IReadOnlyList<KeyValuePair<Skillset, BindableBool>> pickableSkillsets => SkillsetCombinations.MENU_ORDER.Select(s => new KeyValuePair<Skillset, BindableBool>(s, SkillsetEnabled[s])).ToList();

        /// <summary>With several skillsets: segments alternate between them, or each segment is a combo of all of them.</summary>
        public readonly Bindable<SkillsetMixMode> MixMode = new Bindable<SkillsetMixMode>();

        /// <summary>Streams are played as long segments (endurance: 20 to 30 s of streams of 33+ notes) instead of the usual ones.</summary>
        public readonly BindableBool LongStreams = new BindableBool();

        public Skillset[] SelectedSkillsets => SkillsetEnabled.Where(p => p.Value.Value).Select(p => p.Key).ToArray();

        /// <summary>
        /// Minimum share (%) of a played part that is the skillset it is played for, for every note skillset; 0 keeps each skillset's own.
        /// Applied when a part is picked (see <see cref="SkillsetCombinations.PlayedMinimumShare"/>): changing it doesn't analyse the library again.
        /// </summary>
        public readonly BindableDouble MinimumSkillsetShare = new BindableDouble { MinValue = 0, MaxValue = SkillsetCombinations.MAXIMUM_SHARE_SETTING * 100, Precision = 5 };

        /// <summary>The same per note skillset (%), on top of <see cref="MinimumSkillsetShare"/>; 0 for none.</summary>
        public readonly IReadOnlyDictionary<Skillset, BindableDouble> SkillsetMinimumShares = SkillsetCombinations.SHARE_SETTING_SKILLSETS.ToDictionary(
            s => s, _ => new BindableDouble { MinValue = 0, MaxValue = SkillsetCombinations.MAXIMUM_SHARE_SETTING * 100, Precision = 5 });

        /// <summary>The minimum share of every skillset with the current setting (see <see cref="SkillsetCombinations.PlayedMinimumShare"/>).</summary>
        public IReadOnlyDictionary<Skillset, double> MinimumShares
        {
            get
            {
                var overrides = SkillsetMinimumShares.ToDictionary(p => p.Key, p => p.Value.Value / 100);
                return Enum.GetValues<Skillset>().ToDictionary(s => s, s => SkillsetCombinations.PlayedMinimumShare(s, MinimumSkillsetShare.Value / 100, overrides));
            }
        }

        public readonly BindableDouble MinimumStars = new BindableDouble(4) { MinValue = 0, MaxValue = 12, Precision = 0.1 };
        public readonly BindableDouble MaximumStars = new BindableDouble(6) { MinValue = 0, MaxValue = 12, Precision = 0.1 };

        /// <summary>How long a played part is at least / at most (seconds). Shorter parts are lengthened around their hard part, longer ones are not picked.</summary>
        public readonly BindableDouble MinimumDuration = new BindableDouble(0) { MinValue = SegmentDuration.MINIMUM_LIMIT, MaxValue = SegmentDuration.MAXIMUM_LIMIT, Precision = 1 };
        public readonly BindableDouble MaximumDuration = new BindableDouble(SegmentDuration.MAXIMUM_LIMIT) { MinValue = 5, MaxValue = SegmentDuration.MAXIMUM_LIMIT, Precision = 1 };

        /// <summary>How long the whole session lasts (minutes): after that, no new part is started. 0 for no limit.</summary>
        public readonly BindableDouble SessionMinutes = new BindableDouble(0) { MinValue = 0, MaxValue = 120, Precision = 5 };

        private readonly Stopwatch sessionClock = new Stopwatch();

        private bool timeIsUp => SessionMinutes.Value > 0 && sessionClock.Elapsed.TotalMinutes >= SessionMinutes.Value;

        private SegmentDuration duration => new SegmentDuration(MinimumDuration.Value, MaximumDuration.Value);

        /// <summary>Whether maps that the community tagged for the selected skillsets are picked more often (from the local metadata cache, no network).</summary>
        public readonly BindableBool PreferTaggedMaps = new BindableBool(true);

        /// <summary>
        /// Series mode: a fixed number of segments played back to back, with no countdown and no screen in between.
        /// The next segment is found while the current one is played.
        /// </summary>
        public readonly BindableBool SeriesMode = new BindableBool();

        /// <summary>Series mode that never ends (until the player leaves): the next segments are found and loaded in the background while playing.</summary>
        public readonly BindableBool InfiniteMode = new BindableBool();

        /// <summary>
        /// Also plays maps whose online status is unknown (none). Maps imported without an online lookup have no status even if they are ranked,
        /// so with a library like that the ranked/loved filter would find nothing.
        /// </summary>
        public readonly BindableBool IncludeUnknownStatus = new BindableBool();

        /// <summary>In a series: makes the next parts easier when the player struggles and harder when they play them very well.</summary>
        public readonly BindableBool AdaptiveDifficulty = new BindableBool();

        /// <summary>The first parts (passage par passage) are easier than the chosen range, see <see cref="OsuSR.WarmUp"/>.</summary>
        public readonly BindableBool WarmUpParts = new BindableBool();

        /// <summary>With several skillsets, the ones the player did worst at in the past sessions come up more often (see <see cref="OsuSR.WeakSpots"/>).</summary>
        public readonly BindableBool TargetWeakSpots = new BindableBool();

        /// <summary>A part played under this accuracy (%) is played again, at most <see cref="RetryPolicy.MAXIMUM_RETRIES"/> times (0 = never).</summary>
        public readonly BindableDouble RetryBelowAccuracy = new BindableDouble { MinValue = 0, MaxValue = 100, Precision = 1 };

        private int retriesOfThisSection;

        /// <summary>How many segments a series lasts (unless it is infinite).</summary>
        public readonly BindableInt SeriesLength = new BindableInt(5) { MinValue = 1, MaxValue = 30 };

        /// <summary>Whether the next map's tempo has to be close to the current one's, so the beat doesn't jump between segments.</summary>
        public readonly BindableBool MatchBpm = new BindableBool(true);

        /// <summary>Results of the segments played in this session, oldest first.</summary>
        public IReadOnlyList<SegmentResult> Results => results;

        private readonly List<SegmentResult> results = new List<SegmentResult>();

        [Resolved]
        private Storage storage { get; set; } = null!;

        private SegmentCache segmentCache = null!;
        private SegmentCache baseCache = null!;
        private string weightsSignature = string.Empty;

        private SessionSettings settings = new SessionSettings();
        private readonly IReadOnlyCollection<Skillset>? startingSkillsets;

        /// <summary>The mods picked with the standard mod selection (the same one as in the song select). Parts are found and rated with them, and played with them.</summary>
        public readonly Bindable<IReadOnlyList<Mod>> SelectedMods = new Bindable<IReadOnlyList<Mod>>(Array.Empty<Mod>());

        /// <summary>The mods picked, as new instances (a mod is cloned for every use, as it holds its own settings). In a versus game as guest, the host's mods.</summary>
        private Mod[] playedMods => (versusMods ?? SelectedMods.Value).Select(m => m.DeepClone()).ToArray();

        /// <summary>WIP: the versus (P2P) section of the setup.</summary>
        public readonly BindableBool VersusEnabled = new BindableBool();

        /// <summary>WIP: the host sends the maps the guest doesn't have, during the series.</summary>
        public readonly BindableBool VersusSendMissingMaps = new BindableBool();

        public readonly Bindable<VersusMode> VersusModeSetting = new Bindable<VersusMode>();
        public readonly Bindable<VersusRoundMetric> VersusMetric = new Bindable<VersusRoundMetric>();
        public readonly BindableInt VersusRoundsToWin = new BindableInt(2) { MinValue = 1, MaxValue = 5 };
        public readonly BindableDouble VersusGuestHandicap = new BindableDouble(1) { MinValue = 0.5, MaxValue = 1.5, Precision = 0.05 };
        public readonly BindableBool VersusDraft = new BindableBool();

        private Skillset[]? draftSkillsets;
        private FillFlowContainer versusRoundsOptions = null!;
        private FillFlowContainer draftPanel = null!;
        private OsuSpriteText draftText = null!;

        public readonly Bindable<string> VersusName = new Bindable<string>("Joueur");
        public readonly Bindable<string> VersusAddress = new Bindable<string>(string.Empty);
        public readonly Bindable<string> VersusRelayUrl = new Bindable<string>(string.Empty);

        private VersusSession? versus;
        private VersusMapTransfer? versusTransfer;
        private VersusConfig? versusConfig;
        private Mod[]? versusMods;
        private bool versusPlaying;
        private long? versusLastScore;
        private Action? pendingVersusStart;
        private FillFlowContainer versusPanel = null!;
        private Drawable versusHeader = null!;
        private RoundedButton versusCopyButton = null!;
        private RoundedButton versusGuestCodeButton = null!;

        [Resolved]
        private Clipboard clipboard { get; set; } = null!;
        private OsuTextFlowContainer versusStatusText = null!;
        private Drawable versusGuestCodeBox = null!;
        public readonly Bindable<string> VersusGuestCode = new Bindable<string>(string.Empty);
        private RoundedButton versusHostButton = null!;
        private RoundedButton versusJoinButton = null!;
        private RoundedButton versusDisconnectButton = null!;

        private UserModSelectOverlay modSelect = null!;
        private IDisposable? modSelectRegistration;
        private RoundedButton modsButton = null!;
        private SettingsSlider<int> seriesLengthSlider = null!;
        private FillFlowContainer seriesOptions = null!;

        [Resolved]
        private IOverlayManager? overlayManager { get; set; }

        [Resolved]
        private RealmAccess realm { get; set; } = null!;

        [Resolved]
        private BeatmapManager beatmaps { get; set; } = null!;

        [Resolved]
        private RulesetStore rulesets { get; set; } = null!;

        [Resolved]
        private AudioManager audio { get; set; } = null!;

        [Resolved]
        private MusicController musicController { get; set; } = null!;

        private Container setupPanel = null!;
        private OsuSpriteText titleText = null!;
        private RoundedButton startButton = null!;
        private FillFlowContainer setupFlow = null!;
        private Drawable mixModeDropdown = null!;
        private OsuSpriteText statusText = null!;
        private OsuSpriteText indexText = null!;
        private OsuTextFlowContainer mapCountText = null!;
        private CancellationTokenSource? mapCountCancellation;
        private ScheduledDelegate? mapCountSchedule;
        private CancellationTokenSource? indexCancellation;
        private Thread? indexThread;
        private ScheduledDelegate? reindexSchedule;
        private long realmTicks;
        private OsuSpriteText lastResultText = null!;
        private OsuSpriteText countdownText = null!;

        private IReadOnlyList<Mod> previousMods = Array.Empty<Mod>();
        private RulesetInfo osuRuleset = null!;
        private readonly ISkillsetSegmentFinder? finderOverride;
        private ISkillsetSegmentFinder finder = null!;

        private CancellationTokenSource? preparationCancellation;
        private SegmentPlayer? currentPlayer;
        private WorkingBeatmap? currentWorking;
        private MapSegment? currentSegment;

        /// <summary>Skillsets of the segments started so far this session, oldest first (the one playing included).</summary>
        private readonly List<Skillset> startedSkillsets = new List<Skillset>();

        /// <summary>
        /// OSU SR: the maps and sections played so far this session (the one playing included), so the next ones come from other maps for a while
        /// (how long depends on how many maps have a fitting part, see <see cref="PlayHistory.MemoryFor"/>). A series keeps its own, on its feed's thread.
        /// </summary>
        private readonly PlayHistory playHistory = new PlayHistory();

        private Guid? currentBeatmapId;
        private double? currentBpm;

        private SeriesPlayer? currentSeriesPlayer;
        private bool running;
        private readonly bool versusScreen;

        /// <param name="skillsets">The skillsets to train. Defaults to the ones picked last. They can be changed on the setup panel.</param>
        /// <param name="finder">Overrides how segments are found (for tests). Defaults to the osu! ruleset's finder.</param>
        /// <param name="versusScreen">Shows the versus (P2P) setup instead of the training one, with settings of its own. Both play the same series.</param>
        public TrainingSession(IEnumerable<Skillset>? skillsets = null, ISkillsetSegmentFinder? finder = null, bool versusScreen = false)
        {
            this.versusScreen = versusScreen;
            startingSkillsets = skillsets?.ToArray();

            finderOverride = finder;
        }

        protected override BackgroundScreen CreateBackground() => new BackgroundScreenBeatmap(Beatmap.Value);

        protected override void LoadComplete()
        {
            base.LoadComplete();

            if (overlayManager != null)
                modSelectRegistration = overlayManager.RegisterBlockingOverlay(modSelect);
            else
                AddInternal(modSelect);
        }

        protected override void Dispose(bool isDisposing)
        {
            modSelectRegistration?.Dispose();
            versusTransfer?.Dispose();
            versus?.Dispose();
            base.Dispose(isDisposing);
        }

        public override void OnEntering(ScreenTransitionEvent e)
        {
            base.OnEntering(e);
            previousMods = Mods.Value;
            startIndexing();
        }

        public override void OnResuming(ScreenTransitionEvent e)
        {
            base.OnResuming(e);

            var seriesPlayer = currentSeriesPlayer;
            currentSeriesPlayer = null;

            if (seriesPlayer != null)
            {
                results.AddRange(seriesPlayer.Results);

                bool wasVersus = versusPlaying;

                stopSession(seriesPlayer.Results.Count > 0
                    ? $"Série terminée : {results.Count} passage(s) joué(s)."
                    : null);

                if (wasVersus)
                {
                    versusLastScore = seriesPlayer.FinalScore;
                    versus?.TryConclude(seriesPlayer.FinalScore);
                    lastResultText.Text = versusResultText() ?? string.Empty;
                }

                return;
            }

            var player = currentPlayer;
            currentPlayer = null;

            if (!running || player == null)
                return;

            if (player.Result == null && player.Requested != SegmentExit.None && currentWorking != null && currentSegment != null)
            {
                if (player.Requested == SegmentExit.Retry)
                    startSegment(currentWorking, currentSegment, true);
                else
                    prepareNextSegment();

                return;
            }

            if (player.Result == null)
            {
                // The player quit the segment: end the session and show the setup again.
                stopSession();
                return;
            }

            results.Add(player.Result);

            if (AdaptiveDifficulty.Value)
                adaptiveStars.Update(player.Result.Accuracy);
            lastResultText.Text = $"Dernier passage : {player.Result.Accuracy:P2}, combo {player.Result.MaxCombo}x, score {player.Result.TotalScore:N0}  ·  {results.Count} passage(s), précision moyenne {results.Average(r => r.Accuracy):P2}";

            if (timeIsUp)
            {
                stopSession("Temps écoulé : session terminée.");
                return;
            }

            // Play it again until it is clean (off by default): the same section, a couple of times at most.
            if (currentWorking != null && currentSegment != null && RetryPolicy.ShouldRetry(player.Result.Accuracy, RetryBelowAccuracy.Value, retriesOfThisSection))
            {
                retriesOfThisSection++;
                startSegment(currentWorking, currentSegment, true);
                return;
            }

            prepareNextSegment();
        }

        public override bool OnExiting(ScreenExitEvent e)
        {
            modSelect.Hide();
            closeVersus();
            Volatile.Write(ref sessionRunning, false);
            saveSegmentCache();
            indexCancellation?.Cancel();
            preparationCancellation?.Cancel();
            restoreVolume();
            restoreMods();
            return base.OnExiting(e);
        }
    }
}
