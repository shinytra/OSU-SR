// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using osu.Framework.Allocation;
using osu.Framework.Audio;
using osu.Framework.Bindables;
using osu.Framework.Extensions;
using osu.Framework.Graphics;
using osu.Framework.Graphics.Containers;
using osu.Framework.Graphics.Shapes;
using osu.Framework.Logging;
using osu.Framework.Platform;
using osu.Framework.Screens;
using osu.Framework.Threading;
using osu.Game.Beatmaps;
using osu.Game.Database;
using osu.Game.Graphics;
using osu.Game.Graphics.Containers;
using osu.Game.Graphics.Sprites;
using osu.Game.Graphics.UserInterfaceV2;
using osu.Game.Online.API;
using osu.Game.OsuSR.Versus;
using osu.Game.Overlays;
using osu.Game.Overlays.Mods;
using osu.Game.Overlays.Settings;
using osu.Game.Rulesets;
using osu.Game.Rulesets.Mods;
using osu.Game.Scoring;
using osu.Game.Screens;
using osu.Game.Screens.Backgrounds;
using osuTK;
using Realms;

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

        /// <summary>How many segments a series lasts (unless it is infinite).</summary>
        public readonly BindableInt SeriesLength = new BindableInt(5) { MinValue = 1, MaxValue = 30 };

        /// <summary>Whether the next map's tempo has to be close to the current one's, so the beat doesn't jump between segments.</summary>
        public readonly BindableBool MatchBpm = new BindableBool(true);

        /// <summary>Results of the segments played in this session, oldest first.</summary>
        public IReadOnlyList<SegmentResult> Results => results;

        private readonly List<SegmentResult> results = new List<SegmentResult>();

        [Resolved]
        private Storage storage { get; set; } = null!;

        /// <summary>"Wrongly classified" reports and the purity adjustments they cause.</summary>
        public SegmentFeedbackStore Feedback { get; private set; } = null!;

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
        private OsuSpriteText feedbackSummaryText = null!;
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
        private long loadTicks;
        private OsuSpriteText lastResultText = null!;
        private OsuSpriteText countdownText = null!;

        private IReadOnlyList<Mod> previousMods = Array.Empty<Mod>();
        private RulesetInfo osuRuleset = null!;
        private readonly ISkillsetSegmentFinder? finderOverride;
        private ISkillsetSegmentFinder finder = null!;

        private CancellationTokenSource? preparationCancellation;
        private SegmentPlayer? currentPlayer;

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

        [BackgroundDependencyLoader]
        private void load(OsuColour colours)
        {
            osuRuleset = rulesets.GetRuleset("osu") ?? throw new InvalidOperationException("The osu! ruleset is not available.");
            Feedback = new SegmentFeedbackStore(storage);
            finder = finderOverride ?? ((IHasSkillsetSegments)osuRuleset.CreateInstance()).CreateSkillsetSegmentFinder();

            // The weights that make skillsets' star ratings comparable (editable in osu-sr/skillset-coefficients.json).
            var weights = SkillsetWeights.Load(storage);
            finder.Weights = weights;
            weightsSignature = weights.Signature;
            baseCache = new SegmentCache(storage);
            // The setup of the last session (skillsets, range, mods, series options) is restored, and kept whenever something changes.
            settings = SessionSettings.Load(storage, versusScreen ? SessionSettings.VERSUS_FILE : SessionSettings.DEFAULT_FILE);
            MinimumStars.Value = settings.MinimumStars;
            MaximumStars.Value = Math.Max(settings.MinimumStars, settings.MaximumStars);
            MaximumDuration.Value = Math.Max(5, settings.MaximumDuration);
            MinimumDuration.Value = Math.Min(settings.MinimumDuration, MaximumDuration.Value);
            SessionMinutes.Value = settings.SessionMinutes;
            PreferTaggedMaps.Value = settings.PreferTaggedMaps;
            MatchBpm.Value = settings.MatchBpm;
            SeriesMode.Value = settings.SeriesMode;
            InfiniteMode.Value = settings.InfiniteMode;
            IncludeUnknownStatus.Value = settings.IncludeUnknownStatus;
            AdaptiveDifficulty.Value = settings.AdaptiveDifficulty;
            SeriesLength.Value = settings.SeriesLength;
            MixMode.Value = settings.MixMode;
            LongStreams.Value = settings.LongStreams;
            MinimumSkillsetShare.Value = settings.MinimumSkillsetShare * 100;

            foreach (var (skillset, share) in SkillsetMinimumShares)
                share.Value = settings.SkillsetMinimumShares.GetValueOrDefault(skillset.ToString()) * 100;

            VersusEnabled.Value = versusScreen;
            VersusSendMissingMaps.Value = settings.VersusSendMissingMaps;
            VersusModeSetting.Value = settings.VersusMode;
            VersusMetric.Value = settings.VersusRoundMetric;
            VersusRoundsToWin.Value = settings.VersusRoundsToWin;
            VersusGuestHandicap.Value = settings.VersusGuestHandicap;
            VersusDraft.Value = settings.VersusDraft;
            VersusName.Value = settings.VersusName;
            VersusAddress.Value = settings.VersusAddress;
            VersusRelayUrl.Value = string.IsNullOrWhiteSpace(settings.VersusRelayUrl) ? VersusRelay.DEFAULT_URL : settings.VersusRelayUrl;

            var restoredSkillsets = startingSkillsets ?? settings.ParsedSkillsets.ToArray();

            foreach (var skillset in restoredSkillsets.Where(SkillsetEnabled.ContainsKey))
                SkillsetEnabled[skillset].Value = true;

            var ruleset = osuRuleset.CreateInstance();
            SelectedMods.Value = settings.Mods.Select(m => m.ToMod(ruleset)).ToArray();
            applyMods();

            // The mods are chosen with the same selection screen as in the song select.
            modSelect = new UserModSelectOverlay
            {
                IsValidMod = m => m.UserPlayable && m.Type != ModType.System && m.HasImplementation && m is not ModAutoplay && m is not ModNoFail,
            };
            modSelect.Ruleset.Value = osuRuleset;
            modSelect.SelectedMods.BindTo(SelectedMods);
            LoadComponent(modSelect);

            // The setup is taller than a small window: the whole screen scrolls.
            InternalChildren = new Drawable[]
            {
                new OsuScrollContainer
                {
                    RelativeSizeAxes = Axes.Both,
                    Child = new FillFlowContainer
                    {
                        Anchor = Anchor.TopCentre,
                        Origin = Anchor.TopCentre,
                        Padding = new MarginPadding { Vertical = 20 },
                        Width = 560,
                        AutoSizeAxes = Axes.Y,
                        Direction = FillDirection.Vertical,
                        Spacing = new Vector2(0, 15),
                        Children = new Drawable[]
                        {
                            titleText = new OsuSpriteText
                            {
                                Anchor = Anchor.TopCentre,
                                Origin = Anchor.TopCentre,
                                Font = OsuFont.Default.With(size: 36, weight: FontWeight.Bold),
                            },
                            setupPanel = new Container
                            {
                                RelativeSizeAxes = Axes.X,
                                AutoSizeAxes = Axes.Y,
                                Masking = true,
                                CornerRadius = 10,
                                Children = new Drawable[]
                                {
                                    new Box
                                    {
                                        RelativeSizeAxes = Axes.Both,
                                        Colour = colours.Gray3,
                                        Alpha = 0.8f,
                                    },
                                    setupFlow = new FillFlowContainer
                                    {
                                        RelativeSizeAxes = Axes.X,
                                        AutoSizeAxes = Axes.Y,
                                        Direction = FillDirection.Vertical,
                                        Padding = new MarginPadding(15),
                                        Spacing = new Vector2(0, 10),
                                        Children = new[]
                                        {
                                            section("Skillsets", "plusieurs = passages mélangés", colours),
                                            new GridContainer
                                            {
                                                RelativeSizeAxes = Axes.X,
                                                AutoSizeAxes = Axes.Y,
                                                ColumnDimensions = new[] { new Dimension(), new Dimension() },
                                                RowDimensions = Enumerable.Range(0, (pickableSkillsets.Count + 1) / 2).Select(_ => new Dimension(GridSizeMode.AutoSize)).ToArray(),
                                                // Every row needs both cells, so an odd count leaves an empty one.
                                                Content = pickableSkillsets.Chunk(2).Select(row => row.Select(p => (Drawable)new SettingsCheckbox
                                                {
                                                    LabelText = p.Key.GetDescription(),
                                                    Current = p.Value,
                                                }).Append(Empty()).Take(2).ToArray()).ToArray(),
                                            },
                                            mixModeDropdown = new SettingsEnumDropdown<SkillsetMixMode>
                                            {
                                                LabelText = "Plusieurs skillsets",
                                                TooltipText = "Alterner : chaque passage est d'un des skillsets, à tour de rôle. "
                                                              + "Combo : chaque passage contient tous les skillsets cochés (au moins 30 % des notes chacun) à un niveau proche.",
                                                Current = MixMode,
                                            },
                                            section("Difficulté", "étoiles du passage joué", colours),
                                            new SettingsSlider<double>
                                            {
                                                LabelText = "Étoiles minimum",
                                                Current = MinimumStars,
                                                KeyboardStep = 0.1f,
                                            },
                                            new SettingsSlider<double>
                                            {
                                                LabelText = "Étoiles maximum",
                                                Current = MaximumStars,
                                                KeyboardStep = 0.1f,
                                            },
                                            // OSU SR: how many maps can be played for each skillset (and for the selection) with the current star range.
                                            mapCountText = new OsuTextFlowContainer(t => t.Font = OsuFont.GetFont(size: 14))
                                            {
                                                RelativeSizeAxes = Axes.X,
                                                AutoSizeAxes = Axes.Y,
                                                Text = "Maps disponibles : calcul…",
                                            },
                                            startButton = new RoundedButton
                                            {
                                                RelativeSizeAxes = Axes.X,
                                                Text = "Commencer",
                                                Action = startPressed,
                                            },
                                            section("Durée", "d'un passage et de la session", colours, collapsible: true),
                                            new SettingsSlider<double>
                                            {
                                                LabelText = "Durée minimum (plus court = rallongé autour du passage dur)",
                                                Current = MinimumDuration,
                                                KeyboardStep = 1,
                                            },
                                            new SettingsSlider<double>
                                            {
                                                LabelText = "Durée maximum (plus long = pas choisi)",
                                                Current = MaximumDuration,
                                                KeyboardStep = 1,
                                            },
                                            new SettingsSlider<double>
                                            {
                                                LabelText = "Durée de la session en minutes (0 = illimitée)",
                                                Current = SessionMinutes,
                                                KeyboardStep = 5,
                                            },
                                            new SettingsCheckbox
                                            {
                                                LabelText = "Streams : passages longs (endurance, 20-30 s)",
                                                Current = LongStreams,
                                            },
                                            section("Pureté", "part du skillset choisi dans ce qui est joué", colours, collapsible: true),
                                            new SettingsSlider<double>
                                            {
                                                LabelText = "Part minimum du skillset choisi, en % (0 = seuils par défaut)",
                                                Current = MinimumSkillsetShare,
                                                KeyboardStep = 5,
                                            },
                                            new FillFlowContainer
                                            {
                                                RelativeSizeAxes = Axes.X,
                                                AutoSizeAxes = Axes.Y,
                                                Direction = FillDirection.Vertical,
                                                ChildrenEnumerable = SkillsetMinimumShares.Select(p => new SettingsSlider<double>
                                                {
                                                    LabelText = $"{p.Key.GetDescription()} : part minimum en % (0 = défaut, {SkillsetCombinations.MinimumShare(p.Key):P0})",
                                                    Current = p.Value,
                                                    KeyboardStep = 5,
                                                }),
                                            },
                                            section("Mods", null, colours, collapsible: true),
                                            modsButton = new RoundedButton
                                            {
                                                RelativeSizeAxes = Axes.X,
                                                Action = () => modSelect.ToggleVisibility(),
                                            },
                                            section("Choix des maps", "tags, tempo, statut ranked", colours, collapsible: true),
                                            new SettingsCheckbox
                                            {
                                                LabelText = "Préférer les maps taguées par la communauté",
                                                Current = PreferTaggedMaps,
                                            },
                                            new SettingsCheckbox
                                            {
                                                LabelText = "Accorder les BPM entre passages",
                                                Current = MatchBpm,
                                            },
                                            new SettingsCheckbox
                                            {
                                                LabelText = "Inclure les maps sans statut en ligne (si tes maps ne sont pas reconnues ranked/loved)",
                                                Current = IncludeUnknownStatus,
                                            },
                                            new OnlineStatusSection(), // OSU SR: ranked status of the local maps from the osu! API v2
                                            section("Série", "enchaîne les passages sans pause", colours, collapsible: true),
                                            new SettingsCheckbox
                                            {
                                                LabelText = "Mode série (aucune pause entre les passages)",
                                                Current = SeriesMode,
                                                Alpha = versusScreen ? 0 : 1, // the versus is always a series
                                            },
                                            seriesOptions = new FillFlowContainer
                                            {
                                                RelativeSizeAxes = Axes.X,
                                                AutoSizeAxes = Axes.Y,
                                                Direction = FillDirection.Vertical,
                                                Spacing = new Vector2(0, 10),
                                                Children = new Drawable[]
                                                {
                                                    new SettingsCheckbox
                                                    {
                                                        LabelText = "Série infinie (jusqu'à ce que tu quittes)",
                                                        Current = InfiniteMode,
                                                    },
                                                    seriesLengthSlider = new SettingsSlider<int>
                                                    {
                                                        LabelText = "Nombre de passages de la série",
                                                        Current = SeriesLength,
                                                    },
                                                    new SettingsCheckbox
                                                    {
                                                        LabelText = "Difficulté adaptative (selon ta précision)",
                                                        Current = AdaptiveDifficulty,
                                                        Alpha = versusScreen ? 0 : 1, // both players play the same parts
                                                    },
                                                },
                                            },
                                            versusHeader = section("Versus P2P (WIP)", "deux joueurs, même série, scores en direct", colours),
                                            versusPanel = new FillFlowContainer
                                            {
                                                RelativeSizeAxes = Axes.X,
                                                AutoSizeAxes = Axes.Y,
                                                Direction = FillDirection.Vertical,
                                                Spacing = new Vector2(0, 10),
                                                Children = new Drawable[]
                                                {
                                                    new SettingsTextBox
                                                    {
                                                        LabelText = "Ton pseudo",
                                                        Current = VersusName,
                                                    },
                                                    new SettingsTextBox
                                                    {
                                                        LabelText = "Code du salon de l'hôte (l'hôte y colle le code de l'invité si besoin)",
                                                        Current = VersusAddress,
                                                    },
                                                    new SettingsTextBox
                                                    {
                                                        LabelText = "Relais de secours (wss://…, le même chez les deux joueurs ; vide = pas de relais)",
                                                        Current = VersusRelayUrl,
                                                    },
                                                    versusHostButton = new RoundedButton
                                                    {
                                                        RelativeSizeAxes = Axes.X,
                                                        Text = "Héberger une partie",
                                                        Action = startHosting,
                                                    },
                                                    versusJoinButton = new RoundedButton
                                                    {
                                                        RelativeSizeAxes = Axes.X,
                                                        Text = "Rejoindre le salon",
                                                        Action = joinGame,
                                                    },
                                                    versusCopyButton = new RoundedButton
                                                    {
                                                        RelativeSizeAxes = Axes.X,
                                                        Text = "Copier le code du salon",
                                                        Alpha = 0,
                                                        Action = () =>
                                                        {
                                                            if (versus?.RoomCode is string code)
                                                                clipboard.SetText(code);
                                                        },
                                                    },
                                                    versusGuestCodeBox = new SettingsTextBox
                                                    {
                                                        LabelText = "Code de l'invité (s'il n'arrive pas à te rejoindre, il t'envoie son code)",
                                                        Current = VersusGuestCode,
                                                        Alpha = 0,
                                                    },
                                                    versusGuestCodeButton = new RoundedButton
                                                    {
                                                        RelativeSizeAxes = Axes.X,
                                                        Text = "Connecter avec le code de l'invité",
                                                        Alpha = 0,
                                                        Action = () => versus?.ConnectWithGuestCode(VersusGuestCode.Value),
                                                    },
                                                    versusDisconnectButton = new RoundedButton
                                                    {
                                                        RelativeSizeAxes = Axes.X,
                                                        Text = "Se déconnecter",
                                                        Alpha = 0,
                                                        Action = closeVersus,
                                                    },
                                                    draftPanel = new FillFlowContainer
                                                    {
                                                        RelativeSizeAxes = Axes.X,
                                                        AutoSizeAxes = Axes.Y,
                                                        Direction = FillDirection.Vertical,
                                                        Spacing = new Vector2(0, 6),
                                                        Alpha = 0,
                                                        Child = draftText = new OsuSpriteText
                                                        {
                                                            Font = OsuFont.Default.With(size: 16, weight: FontWeight.SemiBold),
                                                            Colour = colours.Yellow,
                                                        },
                                                    },
                                                    // The status can be long (it explains what to do), so it wraps.
                                                    versusStatusText = new OsuTextFlowContainer(t =>
                                                    {
                                                        t.Font = OsuFont.Default.With(size: 14);
                                                        t.Colour = colours.Yellow;
                                                    })
                                                    {
                                                        RelativeSizeAxes = Axes.X,
                                                        AutoSizeAxes = Axes.Y,
                                                    },
                                                    section("Options de la partie", "victoire, handicap, draft", colours, collapsible: true),
                                                    new SettingsEnumDropdown<VersusMode>
                                                    {
                                                        LabelText = "Mode de victoire (choisi par l'hôte)",
                                                        Current = VersusModeSetting,
                                                    },
                                                    versusRoundsOptions = new FillFlowContainer
                                                    {
                                                        RelativeSizeAxes = Axes.X,
                                                        AutoSizeAxes = Axes.Y,
                                                        Direction = FillDirection.Vertical,
                                                        Spacing = new Vector2(0, 10),
                                                        Children = new Drawable[]
                                                        {
                                                            new SettingsSlider<int>
                                                            {
                                                                LabelText = "Manches pour gagner (2 = meilleur des 3, 3 = des 5…)",
                                                                Current = VersusRoundsToWin,
                                                            },
                                                            new SettingsEnumDropdown<VersusRoundMetric>
                                                            {
                                                                LabelText = "Une manche se gagne à la",
                                                                Current = VersusMetric,
                                                            },
                                                        }
                                                    },
                                                    new SettingsSlider<double>
                                                    {
                                                        LabelText = "Handicap : multiplicateur du score et de la précision de l'invité",
                                                        Current = VersusGuestHandicap,
                                                        KeyboardStep = 0.05f,
                                                    },
                                                    new SettingsCheckbox
                                                    {
                                                        LabelText = "Draft : bannir des skillsets à tour de rôle avant de jouer",
                                                        Current = VersusDraft,
                                                    },
                                                    new SettingsCheckbox
                                                    {
                                                        LabelText = "Hôte : envoyer les maps manquantes à l'adversaire (WIP)",
                                                        Current = VersusSendMissingMaps,
                                                    },
                                                }
                                            },
                                            section("Classification et index", "corriger les passages mal classés", colours, collapsible: true),
                                            feedbackSummaryText = new OsuSpriteText
                                            {
                                                Font = OsuFont.Default.With(size: 14),
                                                Colour = colours.Yellow,
                                            },
                                            new RoundedButton
                                            {
                                                RelativeSizeAxes = Axes.X,
                                                Text = "Réinitialiser les seuils",
                                                Action = () =>
                                                {
                                                    Feedback.ResetAdjustments();
                                                    updateFeedbackSummary();
                                                },
                                            },
                                            // OSU SR: see every indexed map and correct its sections.
                                            new RoundedButton
                                            {
                                                RelativeSizeAxes = Axes.X,
                                                Text = "Index des maps (voir et corriger les sections)",
                                                Action = () => this.Push(new MapIndexScreen(segmentCache, finder, Feedback.PurityAdjustments, IncludeUnknownStatus.Value)),
                                            },
                                        }
                                    },
                                }
                            },
                            countdownText = new OsuSpriteText
                            {
                                Anchor = Anchor.TopCentre,
                                Origin = Anchor.TopCentre,
                                Font = OsuFont.Default.With(size: 72, weight: FontWeight.Bold),
                                Alpha = 0,
                            },
                            statusText = new OsuSpriteText
                            {
                                Anchor = Anchor.TopCentre,
                                Origin = Anchor.TopCentre,
                                Font = OsuFont.Default.With(size: 18),
                            },
                            indexText = new OsuSpriteText
                            {
                                Anchor = Anchor.TopCentre,
                                Origin = Anchor.TopCentre,
                                Font = OsuFont.Default.With(size: 14),
                                Alpha = 0.7f,
                            },
                            lastResultText = new OsuSpriteText
                            {
                                Anchor = Anchor.TopCentre,
                                Origin = Anchor.TopCentre,
                                Font = OsuFont.Default.With(size: 18),
                                Colour = colours.Yellow,
                            },
                        }
                    }
                },
            };

            collapseSections(setupFlow);
            collapseSections(versusPanel);

            // A series that never ends has no number of parts.
            InfiniteMode.BindValueChanged(v => seriesLengthSlider.Alpha = v.NewValue ? 0 : 1, true);
            // The options of a series only matter in series mode.
            SeriesMode.BindValueChanged(v => seriesOptions.Alpha = v.NewValue ? 1 : 0.4f, true);
            SelectedMods.BindValueChanged(_ => modsChanged(), true);

            MinimumStars.BindValueChanged(_ => saveSettings());
            MaximumStars.BindValueChanged(_ => saveSettings());

            MinimumStars.BindValueChanged(_ => refreshMapCounts());
            MaximumStars.BindValueChanged(_ => refreshMapCounts());
            MinimumDuration.BindValueChanged(_ => refreshMapCounts());
            MaximumDuration.BindValueChanged(_ => refreshMapCounts());
            LongStreams.BindValueChanged(_ => refreshMapCounts());
            MixMode.BindValueChanged(_ => refreshMapCounts());

            foreach (var share in SkillsetMinimumShares.Values.Prepend(MinimumSkillsetShare))
            {
                share.BindValueChanged(_ => refreshMapCounts());
                share.BindValueChanged(_ => saveSettings());
            }

            IncludeUnknownStatus.BindValueChanged(_ => refreshMapCounts());

            foreach (var enabled in SkillsetEnabled.Values)
                enabled.BindValueChanged(_ => refreshMapCounts());

            SeriesLength.BindValueChanged(_ => saveSettings());
            MinimumDuration.BindValueChanged(_ => saveSettings());
            MaximumDuration.BindValueChanged(_ => saveSettings());
            SessionMinutes.BindValueChanged(_ => saveSettings());

            foreach (var option in new[] { PreferTaggedMaps, MatchBpm, SeriesMode, InfiniteMode, IncludeUnknownStatus, AdaptiveDifficulty, LongStreams, VersusEnabled, VersusSendMissingMaps, VersusDraft })
                option.BindValueChanged(_ => saveSettings());

            VersusModeSetting.BindValueChanged(v =>
            {
                versusRoundsOptions.Alpha = v.NewValue == VersusMode.Rounds ? 1 : 0;
                saveSettings();
            }, true);

            VersusMetric.BindValueChanged(_ => saveSettings());
            VersusRoundsToWin.BindValueChanged(_ => saveSettings());
            VersusGuestHandicap.BindValueChanged(_ => saveSettings());

            MixMode.BindValueChanged(_ => updateSkillsets());
            VersusName.BindValueChanged(_ => saveSettings());
            VersusAddress.BindValueChanged(_ => saveSettings());
            VersusRelayUrl.BindValueChanged(_ => saveSettings());

            VersusEnabled.BindValueChanged(v =>
            {
                versusPanel.Alpha = v.NewValue ? 1 : 0;
                versusHeader.Alpha = v.NewValue ? 1 : 0;

                if (!v.NewValue)
                    closeVersus();
            }, true);

            foreach (var enabled in SkillsetEnabled.Values)
                enabled.BindValueChanged(_ => updateSkillsets());
            updateSkillsets();
            updateFeedbackSummary();
            refreshMapCounts();

            // Keep the range valid whichever slider is moved.
            MinimumStars.BindValueChanged(v =>
            {
                if (MaximumStars.Value < v.NewValue) MaximumStars.Value = v.NewValue;
            });
            MaximumStars.BindValueChanged(v =>
            {
                if (MinimumStars.Value > v.NewValue) MinimumStars.Value = v.NewValue;
            });
            MinimumDuration.BindValueChanged(v =>
            {
                if (MaximumDuration.Value < v.NewValue) MaximumDuration.Value = Math.Max(v.NewValue, MaximumDuration.MinValue);
            });
            MaximumDuration.BindValueChanged(v =>
            {
                if (MinimumDuration.Value > v.NewValue) MinimumDuration.Value = v.NewValue;
            });
        }

        /// <summary>
        /// A heading that groups the options below it. A collapsible one (see <see cref="collapseSections"/>) hides them behind a click, so the screen shows only what is used every time.
        /// </summary>
        private static Drawable section(string title, string? hint, OsuColour colours, bool collapsible = false) => new SectionHeader(title, hint, colours, collapsible);

        /// <summary>Puts the options that follow each collapsible heading into a body that the heading shows and hides (closed to begin with).</summary>
        private static void collapseSections(FillFlowContainer flow)
        {
            var children = flow.Children.ToList();
            flow.Clear(false);
            FillFlowContainer? body = null;

            foreach (var child in children)
            {
                if (child is SectionHeader header)
                {
                    flow.Add(header);
                    body = null;

                    if (header.Collapsible)
                    {
                        body = new FillFlowContainer
                        {
                            RelativeSizeAxes = Axes.X,
                            AutoSizeAxes = Axes.Y,
                            Direction = FillDirection.Vertical,
                            Spacing = new Vector2(0, 10),
                            Alpha = 0,
                        };
                        header.Body = body;
                        flow.Add(body);
                    }
                }
                else if (body != null)
                    body.Add(child);
                else
                    flow.Add(child);
            }
        }

        private partial class SectionHeader : OsuClickableContainer
        {
            public readonly bool Collapsible;

            /// <summary>The options the heading shows and hides.</summary>
            public Drawable? Body;

            private readonly OsuSpriteText marker;
            private readonly string title;

            public SectionHeader(string title, string? hint, OsuColour colours, bool collapsible)
            {
                this.title = title;
                Collapsible = collapsible;
                RelativeSizeAxes = Axes.X;
                AutoSizeAxes = Axes.Y;
                Margin = new MarginPadding { Top = 10, Horizontal = 20 };

                Child = new FillFlowContainer
                {
                    RelativeSizeAxes = Axes.X,
                    AutoSizeAxes = Axes.Y,
                    Direction = FillDirection.Horizontal,
                    Spacing = new Vector2(8, 0),
                    Children = new Drawable[]
                    {
                        marker = new OsuSpriteText
                        {
                            Text = title,
                            Font = OsuFont.Default.With(size: 18, weight: FontWeight.Bold),
                            Colour = collapsible ? colours.Yellow : colours.Blue,
                        },
                        new OsuSpriteText
                        {
                            Text = hint ?? string.Empty,
                            Font = OsuFont.Default.With(size: 13),
                            Alpha = 0.6f,
                        },
                    },
                };

                if (collapsible)
                {
                    Action = () =>
                    {
                        if (Body != null)
                            Body.Alpha = Body.Alpha > 0 ? 0 : 1;

                        updateMarker();
                    };
                    updateMarker();
                }
            }

            private void updateMarker() => marker.Text = (Body?.Alpha > 0 ? "− " : "+ ") + title;
        }
        private void updateFeedbackSummary()
        {
            var adjustments = Feedback.PurityAdjustments.Where(p => p.Value > 0).ToList();

            feedbackSummaryText.Text = $"Pendant un passage, {SegmentPlayer.MISCLASSIFIED_KEY} = « mal classé » ({Feedback.ReportCount} retour(s))"
                                       + (adjustments.Count == 0 ? string.Empty : "\nSeuils plus stricts : " + string.Join(", ", adjustments.Select(p => $"{p.Key.GetDescription()} +{p.Value:P0}")));
        }

        private void saveSettings()
        {
            if (!IsLoaded)
                return;

            settings.Skillsets = SelectedSkillsets.Select(s => s.ToString()).ToList();
            settings.MinimumStars = MinimumStars.Value;
            settings.MaximumStars = MaximumStars.Value;
            settings.Mods = SelectedMods.Value.Select(m => new APIMod(m)).ToList();
            settings.MinimumDuration = MinimumDuration.Value;
            settings.MaximumDuration = MaximumDuration.Value;
            settings.SessionMinutes = SessionMinutes.Value;
            settings.PreferTaggedMaps = PreferTaggedMaps.Value;
            settings.MatchBpm = MatchBpm.Value;
            settings.SeriesMode = SeriesMode.Value;
            settings.InfiniteMode = InfiniteMode.Value;
            settings.IncludeUnknownStatus = IncludeUnknownStatus.Value;
            settings.AdaptiveDifficulty = AdaptiveDifficulty.Value;
            settings.SeriesLength = SeriesLength.Value;
            settings.MixMode = MixMode.Value;
            settings.LongStreams = LongStreams.Value;
            settings.MinimumSkillsetShare = MinimumSkillsetShare.Value / 100;
            settings.SkillsetMinimumShares = SkillsetMinimumShares.Where(p => p.Value.Value > 0).ToDictionary(p => p.Key.ToString(), p => p.Value.Value / 100);
            settings.VersusEnabled = VersusEnabled.Value;
            settings.VersusSendMissingMaps = VersusSendMissingMaps.Value;
            settings.VersusMode = VersusModeSetting.Value;
            settings.VersusRoundMetric = VersusMetric.Value;
            settings.VersusRoundsToWin = VersusRoundsToWin.Value;
            settings.VersusGuestHandicap = VersusGuestHandicap.Value;
            settings.VersusDraft = VersusDraft.Value;
            settings.VersusName = VersusName.Value;
            settings.VersusAddress = VersusAddress.Value;
            settings.VersusRelayUrl = VersusRelayUrl.Value;
            settings.Save(storage);
        }

        private void modsChanged()
        {
            saveSettings();

            modsButton.Text = SelectedMods.Value.Count == 0 ? "Mods : aucun (cliquer pour choisir)" : "Mods : " + string.Join(" ", SelectedMods.Value.Select(m => m.Acronym)) + " (cliquer pour changer)";

            if (!IsLoaded)
                return;

            // A moment after the last click: the parts are rated again for these mods (once, then kept).
            reindexSchedule?.Cancel();
            reindexSchedule = Scheduler.AddDelayed(() =>
            {
                applyMods();
                startIndexing();
                refreshMapCounts();
            }, 1500);
        }

        /// <summary>
        /// A moment after the last change, counts on a background thread how many (analysed) maps can be played for each skillset and for the selection,
        /// with the current star range, duration and mix mode: the same rules a session uses to pick a part (see <see cref="playableParts"/>).
        /// </summary>
        private void refreshMapCounts()
        {
            mapCountSchedule?.Cancel();
            mapCountSchedule = Scheduler.AddDelayed(() =>
            {
                mapCountCancellation?.Cancel();
                var cancellation = mapCountCancellation = new CancellationTokenSource();
                double min = MinimumStars.Value;
                double max = MaximumStars.Value;
                var selected = SelectedSkillsets;
                var mix = MixMode.Value;
                bool longStreams = LongStreams.Value;
                var shares = MinimumShares;
                bool includeUnknown = IncludeUnknownStatus.Value;
                var wantedDuration = duration;

                Task.Run(() =>
                {
                    try
                    {
                        var pool = loadPool(selected, min, max, false, includeUnknown, log: false);

                        (int Maps, int Parts) count(SegmentChoice choice)
                        {
                            int maps = 0, parts = 0;

                            foreach (var (id, _, _, hash) in pool)
                            {
                                cancellation.Token.ThrowIfCancellationRequested();
                                int found = playableParts(id, hash, choice, min, max, wantedDuration).Count;

                                if (found > 0)
                                {
                                    maps++;
                                    parts += found;
                                }
                            }

                            return (maps, parts);
                        }

                        var perSkillset = SkillsetEnabled.Keys.Select(s => (Skillset: s, Count: count(new SegmentChoice(new[] { s }, SkillsetMixMode.Alternate, longStreams, shares)))).ToList();
                        (int Maps, int Parts)? selection = selected.Length >= 2 ? count(new SegmentChoice(selected, mix, longStreams, shares)) : null;

                        string text = $"Maps jouables ({min:N1}-{max:N1}★, déjà analysées) : " + string.Join(" · ", perSkillset.Select(p => $"{p.Skillset.GetDescription()} {p.Count.Maps}"));

                        if (selection is var (maps, parts))
                            text += $"\nSélection ({string.Join(mix == SkillsetMixMode.Combo ? " + " : " / ", selected.Select(s => s.GetDescription()))}) : {maps} maps, {parts} passages";

                        Schedule(() =>
                        {
                            if (!cancellation.IsCancellationRequested)
                                mapCountText.Text = text;
                        });
                    }
                    catch (OperationCanceledException)
                    {
                    }
                    catch (Exception ex)
                    {
                        Logger.Error(ex, "OSU SR: counting the playable maps failed");
                    }
                });
            }, 400);
        }

        /// <summary>
        /// Applies the picked mods to how parts are found and rated: what was analysed with other mods is kept apart (under another signature).
        /// </summary>
        private void applyMods()
        {
            var mods = playedMods;
            finder.Mods = mods;

            segmentCache = baseCache.WithSignature(weightsSignature + "|" + SegmentCache.ModsSignature(mods));
        }

        private void updateSkillsets()
        {
            var selected = SelectedSkillsets;

            saveSettings();

            // Nothing is analysed again here: every skillset is indexed once, picking skillsets only filters what was found.

            string separator = MixMode.Value == SkillsetMixMode.Combo ? " + " : " / ";
            string title = versusScreen ? "Versus P2P (WIP)" : "Session continue";
            titleText.Text = selected.Length == 0 ? title : $"{title} : {string.Join(separator, selected.Select(s => s.GetDescription()))}";
            mixModeDropdown.Alpha = selected.Length >= 2 ? 1 : 0;
            refreshStartButton();
        }

        private void refreshStartButton()
        {
            bool hasSkillsets = SelectedSkillsets.Length > 0;

            switch (versus)
            {
                case { Role: VersusRole.Guest }:
                    startButton.Text = "L'hôte lance la partie";
                    startButton.Enabled.Value = false;
                    break;

                case { Role: VersusRole.Host } when !versus.IsConnected:
                    startButton.Text = "En attente de l'adversaire…";
                    startButton.Enabled.Value = false;
                    break;

                case { Role: VersusRole.Host }:
                    startButton.Text = "Commencer le versus";
                    startButton.Enabled.Value = hasSkillsets;
                    break;

                case null when versusScreen:
                    startButton.Text = "Héberge ou rejoins une partie d'abord";
                    startButton.Enabled.Value = false;
                    break;

                default:
                    startButton.Text = "Commencer";
                    startButton.Enabled.Value = hasSkillsets;
                    break;
            }
        }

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
                updateFeedbackSummary();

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

            if (player.Result == null)
            {
                // The player quit the segment: end the session and show the setup again.
                stopSession();
                return;
            }

            updateFeedbackSummary();
            results.Add(player.Result);
            lastResultText.Text = $"Dernier passage : {player.Result.Accuracy:P2}, combo {player.Result.MaxCombo}x, score {player.Result.TotalScore:N0}  ·  {results.Count} passage(s), précision moyenne {results.Average(r => r.Accuracy):P2}";

            if (timeIsUp)
            {
                stopSession("Temps écoulé : session terminée.");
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

        /// <summary>
        /// Starts the session with the current star range (same as pressing the start button).
        /// </summary>
        public void StartSession() => startSession();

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
            startedSkillsets.Clear();
            playHistory.Clear();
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
            updateFeedbackSummary();
            statusText.Text = string.Join("\n", new[] { summary ?? (results.Count > 0 ? "Session terminée." : string.Empty) }.Concat(SessionSummary.Build(results)).Where(l => l.Length > 0));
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
            var skillsets = SelectedSkillsets;
            bool preferTagged = PreferTaggedMaps.Value;
            double? previousBpm = MatchBpm.Value ? currentBpm : null;
            var recent = startedSkillsets.ToArray();
            var choice = new SegmentChoice(skillsets, MixMode.Value, LongStreams.Value, MinimumShares);
            finder.PurityAdjustments = Feedback.PurityAdjustments;
            finder.PlayedMinimumShares = choice.MinimumShares;

            var history = playHistory.Snapshot();
            var wantedDuration = duration;

            return Task.Run(() =>
            {
                var found = findNextSegment(loadPool(skillsets, min, max, preferTagged, IncludeUnknownStatus.Value), choice, min, max, previousBpm, history, recent, wantedDuration, cancellationToken);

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

        /// <summary>The maps a session may pick from: ranked, approved or loved osu! maps whose star rating can have a segment in range.</summary>
        private List<(Guid ID, double Weight, double BPM, string Hash)> loadPool(Skillset[] skillsets, double minStars, double maxStars, bool preferTagged, bool includeUnknown, bool log = true)
        {
            string statuses = $"{nameof(BeatmapInfo.Status)} == $3 OR {nameof(BeatmapInfo.Status)} == $4 OR {nameof(BeatmapInfo.Status)} == $5"
                              + (includeUnknown ? $" OR {nameof(BeatmapInfo.Status)} == $6" : string.Empty);

            var pool = realm.Run(r => r.All<BeatmapInfo>()
                                       .Filter($"{nameof(BeatmapInfo.Ruleset)}.{nameof(RulesetInfo.ShortName)} == $0"
                                               + $" AND {nameof(BeatmapInfo.StarRating)} >= $1 AND {nameof(BeatmapInfo.StarRating)} <= $2"
                                               + $" AND ({statuses})"
                                               + $" AND {nameof(BeatmapInfo.Hidden)} == false"
                                               + $" AND {nameof(BeatmapInfo.BeatmapSet)}.{nameof(BeatmapSetInfo.DeletePending)} == false",
                                           osuRuleset.ShortName, minStars * map_stars_lower_factor, maxStars * map_stars_upper_factor,
                                           (int)BeatmapOnlineStatus.Ranked, (int)BeatmapOnlineStatus.Approved, (int)BeatmapOnlineStatus.Loved, (int)BeatmapOnlineStatus.None)
                                       .AsEnumerable()
                                       .Select(b => (b.ID, Weight: preferTagged ? SkillsetTags.Weight(skillsets, b.Metadata.UserTags.ToList()) : 1, b.BPM, b.MD5Hash))
                                       .ToList());

            if (log)
                Logger.Log($"OSU SR: {pool.Count} candidate maps for {minStars:N1}-{maxStars:N1}★ (unknown status {(includeUnknown ? "included" : "excluded")})");
            return pool;
        }

        /// <summary>Why no map can be used, in words: how many osu! maps are in range, and how many of them have no online status.</summary>
        private string describeEmptyPool()
        {
            double min = MinimumStars.Value * map_stars_lower_factor;
            double max = MaximumStars.Value * map_stars_upper_factor;

            var (inRange, unknown) = realm.Run(r =>
            {
                var all = r.All<BeatmapInfo>()
                           .Filter($"{nameof(BeatmapInfo.Ruleset)}.{nameof(RulesetInfo.ShortName)} == $0"
                                   + $" AND {nameof(BeatmapInfo.StarRating)} >= $1 AND {nameof(BeatmapInfo.StarRating)} <= $2"
                                   + $" AND {nameof(BeatmapInfo.Hidden)} == false",
                               osuRuleset.ShortName, min, max);

                return (all.Count(), all.Filter($"{nameof(BeatmapInfo.Status)} == $0", (int)BeatmapOnlineStatus.None).Count());
            });

            string skillsets = string.Join(" / ", SelectedSkillsets.Select(s => s.GetDescription()));

            if (inRange > 0 && !IncludeUnknownStatus.Value)
                return $"Aucun passage {skillsets} trouvé : {inRange} maps dans {MinimumStars.Value:N1}-{MaximumStars.Value:N1}★, dont {unknown} sans statut en ligne. Coche « Inclure les maps sans statut » pour les jouer.";

            return $"Aucun passage {skillsets} trouvé dans les maps entre {MinimumStars.Value:N1} et {MaximumStars.Value:N1} étoiles ({inRange} maps dans cette plage).";
        }

        /// <summary>What the player asks for: the skillsets, how they mix, the long streams option and the share of the skillset in what is played.</summary>
        private record SegmentChoice(Skillset[] Skillsets, SkillsetMixMode Mode, bool LongStreams, IReadOnlyDictionary<Skillset, double> MinimumShares)
        {
            public bool IsCombo => Mode == SkillsetMixMode.Combo && Skillsets.Length > 1;
        }

        /// <summary>
        /// A part as it is played for what the player asks, or null if it can't be: with several skillsets, the picked one it is played for
        /// (alternate, see <see cref="SkillsetCombinations.PlayableAs"/>: its dominant skillset, whatever it was found for), or a part that holds all of them
        /// at a similar level (combo, see <see cref="SkillsetCombinations.IsComboMatch"/>); its own star rating (see <see cref="SkillsetWeights.SectionStars"/>) in range;
        /// long streams only with the long option (and only then).
        /// </summary>
        private MapSegment? playable(MapSegment segment, SegmentChoice choice, double minStars, double maxStars)
        {
            MapSegment played;

            if (choice.IsCombo)
            {
                if (!SkillsetCombinations.IsComboMatch(segment, choice.Skillsets))
                    return null;

                played = segment;
            }
            else
            {
                if (SkillsetCombinations.PlayableAs(segment, choice.Skillsets) is not Skillset skillset)
                    return null;

                played = SkillsetCombinations.PlayedAs(segment, skillset);

                // OSU SR: the share of the skillset the player asks for (it can only be more than what the index holds).
                if (!SkillsetCombinations.HasPlayedShare(played, choice.MinimumShares))
                    return null;
            }

            // OSU SR: the star range is the section's real star rating, not a skillset-scaled one.
            if (SkillsetWeights.SectionStars(played) is not double stars || stars < minStars || stars > maxStars)
                return null;

            if (played.Long != (choice.LongStreams && played.Skillset == Skillset.Streams))
                return null;

            return played;
        }

        /// <summary>
        /// The parts of an analysed map that can be played for what the player asks (see <see cref="playable"/>), each window once, with the player's corrections applied.
        /// In the alternate mode, the parts found for every skillset are looked at (a finger control part dominated by jumps is a jumps part);
        /// a part played for another skillset than the one it was found for is skipped when the player corrected the same window (under any skillset).
        /// </summary>
        private List<MapSegment> playableParts(Guid id, string hash, SegmentChoice choice, double minStars, double maxStars, SegmentDuration wantedDuration)
        {
            var adjustments = finder.PurityAdjustments;
            var parts = new Dictionary<(double, double), (MapSegment Segment, bool Own)>();
            var sources = choice.IsCombo ? choice.Skillsets : Enum.GetValues<Skillset>();

            foreach (var skillset in sources)
            {
                if (!segmentCache.TryGet(hash, skillset, adjustments.GetValueOrDefault(skillset), out var found))
                    continue;

                var detected = new HashSet<MapSegment>(found, ReferenceEqualityComparer.Instance);

                // OSU SR: the player's corrections (excluded sections, other skillsets or bounds) apply to what is played, not to the index.
                foreach (var segment in segmentCache.WithOverrides(hash, skillset, found))
                {
                    if (playable(segment with { BeatmapID = id }, choice, minStars, maxStars) is not MapSegment played || !wantedDuration.Fits(played))
                        continue;

                    bool own = played.Skillset == segment.Skillset;

                    if (!own && detected.Contains(segment) && segmentCache.Overrides.Covers(hash, segment))
                        continue;

                    // (The same window can be found for several skillsets: it is a candidate once, preferably as found for the skillset it is played for.)
                    var window = (played.FirstObjectTime, played.EndTime);

                    if (!parts.TryGetValue(window, out var existing) || (own && !existing.Own))
                        parts[window] = (played, own);
                }
            }

            return parts.Values.Select(p => p.Segment).ToList();
        }

        // candidates: the maps to pick from (see loadPool). history: what was played, whose maps and sections are skipped as long as there are others.
        private (WorkingBeatmap Beatmap, MapSegment Segment)? findNextSegment(
            List<(Guid ID, double Weight, double BPM, string Hash)> candidates, SegmentChoice choice, double minStars, double maxStars, double? previousBpm, PlayHistory history,
            Skillset[] recentSkillsets, SegmentDuration wantedDuration, CancellationToken cancellationToken)
        {
            var pool = candidates;
            var skillsets = choice.Skillsets;

            if (pool.Count == 0)
                return null;

            // Keep the tempo: first maps within a few percent of the previous one, then a wider range, then any (the session must never stall).
            if (previousBpm is double bpm)
            {
                foreach (double tolerance in new[] { BpmMatcher.STRICT_TOLERANCE, BpmMatcher.RELAXED_TOLERANCE })
                {
                    var close = pool.Where(p => BpmMatcher.IsClose(bpm, p.BPM, tolerance)).ToList();

                    if (close.Count >= Math.Min(min_bpm_pool_size, pool.Count))
                    {
                        pool = close;
                        break;
                    }
                }
            }

            // With several skillsets, prefer the ones played least recently, so segments alternate between them.
            var preference = skillsets.OrderBy(s => Array.LastIndexOf(recentSkillsets, s)).ThenBy(_ => Random.Shared.Next()).ToArray();

            // Parts already analysed (see startIndexing) are looked up instead of tried: filter all of them, then pick one at random.
            var indexed = pickFromIndex(pool, choice, minStars, maxStars, history, recentSkillsets, wantedDuration);

            if (indexed != null)
                return indexed;

            // Every map is tried at most once, in a random order (the favoured ones first); the ones played lately come last, so a small library never runs dry.
            // (Only the last few maps go to the end: the pool is every map in range, and a memory sized from it would push a scarce skillset's few maps
            // beyond the attempts. Which sections were played is checked on each map, below.)
            foreach (var id in tryOrder(pool, history.RecentMaps(PlayHistory.MINIMUM_MEMORY)).Take(max_attempts))
            {
                cancellationToken.ThrowIfCancellationRequested();

                var info = realm.Run(r => r.Find<BeatmapInfo>(id)?.Detach());

                if (info == null)
                    continue;

                var working = beatmaps.GetWorkingBeatmap(info);

                try
                {
                    var adjustments = finder.PurityAdjustments;
                    string hash = info.MD5Hash;

                    // Maps analysed before (in this or an earlier session) are not analysed again.
                    var missing = skillsets.Where(s => !segmentCache.TryGet(hash, s, adjustments.GetValueOrDefault(s), out _)).ToArray();

                    if (missing.Length > 0)
                    {
                        var found = finder.FindSegments(working, missing, 3, cancellationToken);

                        foreach (var skillset in missing)
                            segmentCache.Set(hash, skillset, adjustments.GetValueOrDefault(skillset), found.TryGetValue(skillset, out var s) ? s : Array.Empty<MapSegment>());
                    }

                    // The star rating of a segment is calculated once, then remembered with it.
                    foreach (var skillset in preference)
                    {
                        double adjustment = adjustments.GetValueOrDefault(skillset);

                        if (segmentCache.TryGet(hash, skillset, adjustment, out var segments) && segments.Any(s => s.StarRating == null))
                            segmentCache.Set(hash, skillset, adjustment, finder.RefineSegments(working, segments, cancellationToken));
                    }

                    // OSU SR: the first skillset in preference order that has a part in range (found for it, or for another skillset it dominates), not one played already.
                    var parts = history.Filter(playableParts(id, hash, choice, minStars, maxStars, wantedDuration), _ => id, p => p);

                    foreach (var skillset in preference)
                    {
                        var inRange = choice.IsCombo ? parts : parts.Where(p => p.Skillset == skillset).ToList();

                        if (inRange.Count == 0)
                            continue;

                        // Mostly the hardest part, sometimes one of the next ones, for variety.
                        return (working, inRange[Random.Shared.Next(inRange.Count)]);
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    Logger.Log($"OSU SR: skipping {info} ({ex.Message})");
                }
            }

            return null;
        }

        /// <summary>
        /// Picks a part among all the analysed ones that fit (skillsets, star range, tempo): sections not played yet, maps not played lately
        /// (see <see cref="PlayHistory"/>) and skillsets played least recently first. Null if the analysed maps hold none, so the caller analyses more.
        /// </summary>
        private (WorkingBeatmap Beatmap, MapSegment Segment)? pickFromIndex(
            List<(Guid ID, double Weight, double BPM, string Hash)> pool, SegmentChoice choice, double minStars, double maxStars,
            PlayHistory history, Skillset[] recentSkillsets, SegmentDuration wantedDuration)
        {
            var candidates = new List<(Guid ID, double Weight, MapSegment Segment)>();

            foreach (var (id, weight, _, hash) in pool)
            {
                foreach (var segment in playableParts(id, hash, choice, minStars, maxStars, wantedDuration))
                    candidates.Add((id, weight, segment));
            }

            if (candidates.Count == 0)
                return null;

            // With several skillsets, the one played least recently comes first, so parts alternate between them (a combo part has all of them: nothing to alternate).
            // Its maps played lately are avoided as long as its own pool allows (see PlayHistory.FilterForAlternation).
            candidates = choice.IsCombo
                ? history.Filter(candidates, c => c.ID, c => c.Segment)
                : history.FilterForAlternation(candidates, c => c.ID, c => c.Segment, recentSkillsets);

            double roll = Random.Shared.NextDouble() * candidates.Sum(c => c.Weight);
            var picked = candidates[^1];

            foreach (var candidate in candidates)
            {
                roll -= candidate.Weight;

                if (roll < 0)
                {
                    picked = candidate;
                    break;
                }
            }

            var info = realm.Run(r => r.Find<BeatmapInfo>(picked.ID)?.Detach());
            return info == null ? null : (beatmaps.GetWorkingBeatmap(info), picked.Segment);
        }

        /// <summary>
        /// Analyses the whole library in the background (once: the results are kept on disk), so that picking a part is a lookup, not a search.
        /// Maps in the chosen star range come first. Parts are also found on demand meanwhile, so playing never waits for it.
        /// </summary>
        private void startIndexing()
        {
            indexCancellation?.Cancel();
            var cancellation = indexCancellation = new CancellationTokenSource();
            bool includeUnknown = IncludeUnknownStatus.Value;
            double min = MinimumStars.Value * map_stars_lower_factor;
            double max = MaximumStars.Value * map_stars_upper_factor;

            // The previous run (other mods, other range) is told to stop and has to be over before this one starts: they share the finder.
            var previous = indexThread;
            var view = segmentCache;

            indexThread = new Thread(() =>
            {
                previous?.Join();
                runIndexing(view, includeUnknown, min, max, cancellation.Token);
            })
            {
                Name = "OSU SR library index",
                IsBackground = true,
                Priority = ThreadPriority.BelowNormal,
            };

            indexThread.Start();
        }

        /// <summary>The workers of the index: one per core. Speed matters more than the game's frame rate while the library is being analysed (the first time only).</summary>
        private const int playing_workers = 2;

        private static bool sessionRunning;

        private static int indexWorkers => Math.Max(1, Environment.ProcessorCount);

        private void runIndexing(SegmentCache cache, bool includeUnknown, double min, double max, CancellationToken token)
        {
            try
            {
                // OSU SR: no upper bound (it used to be 30★ × 1.8, which left out the few joke maps above 54★ for good).
                var library = loadPool(Array.Empty<Skillset>(), 0, no_star_limit, false, includeUnknown);

                // The pool's star filter is by map, so this uses the map's own rating.
                var stars = realm.Run(r => library.ToDictionary(p => p.ID, p => r.Find<BeatmapInfo>(p.ID)?.StarRating ?? 0));
                var inRange = library.Where(p => stars[p.ID] >= min && stars[p.ID] <= max).OrderBy(_ => Random.Shared.Next()).ToList();
                var outside = library.Where(p => stars[p.ID] < min || stars[p.ID] > max).OrderBy(_ => Random.Shared.Next()).ToList();
                var everything = Enum.GetValues<Skillset>();

                // Every skillset is analysed and rated in one go for each map, once (per mods): picking other skillsets later only filters what is already there.
                // The maps in the session's star range come first, so playing is possible as early as possible.
                var passes = new List<(List<(Guid ID, double Weight, double BPM, string Hash)> Maps, Skillset[] Skillsets, bool Rate)>
                {
                    (inRange, everything, true),
                    (outside, everything, true),
                };

                var clock = Stopwatch.StartNew();
                int indexed = 0;

                int passNumber = 0;

                foreach (var (maps, skillsets, rate) in passes)
                {
                    passNumber++;
                    token.ThrowIfCancellationRequested();
                    indexed += runPass(cache, maps, skillsets, rate, $"étape {passNumber}/{passes.Count}", token);
                }

                cache.Save();
                logDistribution(cache, inRange.Concat(outside));
                Logger.Log($"OSU SR: indexed {indexed} map passes in {clock.Elapsed.TotalSeconds:N0} s ({indexed / Math.Max(1, clock.Elapsed.TotalSeconds):N1} per second, {indexWorkers} workers)");
            }
            catch (OperationCanceledException)
            {
                // The session screen was left (or the mods changed): what was analysed is kept.
            }
            catch (Exception ex)
            {
                Logger.Error(ex, "OSU SR: indexing the library failed");
            }
        }

        /// <summary>Writes to the log how many parts each skillset has, and how many of them are only that skillset (to check that each one can exist alone).</summary>
        private void logDistribution(SegmentCache cache, IEnumerable<(Guid ID, double Weight, double BPM, string Hash)> maps)
        {
            var hashes = maps.Select(m => m.Hash).Distinct().ToList();

            foreach (var skillset in Enum.GetValues<Skillset>())
            {
                var segments = hashes.SelectMany(h => cache.TryGet(h, skillset, finder.PurityAdjustments.GetValueOrDefault(skillset), out var found) ? found : Array.Empty<MapSegment>()).ToList();
                int alone = segments.Count(x => x.Labels.All(l => l == skillset));
                Logger.Log($"OSU SR distribution: {skillset.GetDescription()}: {segments.Count} parts, {alone} only of this skillset, {segments.Count(x => x.Labels.Contains(Skillset.Streams) && skillset == Skillset.Reading)} with streams (Reading only)");
            }
        }

        /// <summary>Analyses the given maps for the given skillsets on all the cores. Returns how many maps were gone through.</summary>
        private int runPass(SegmentCache cache, List<(Guid ID, double Weight, double BPM, string Hash)> maps, Skillset[] skillsets, bool rate, string label, CancellationToken token)
        {
            var queue = new ConcurrentQueue<(Guid ID, double Weight, double BPM, string Hash)>(maps);
            int done = 0;
            var lastSave = Stopwatch.StartNew();
            object saveLock = new object();

            void work(int worker)
            {
                while (!token.IsCancellationRequested)
                {
                    // While parts are being found, loaded and played, most workers wait: loading a map must not compete with the whole library being analysed.
                    if (worker >= playing_workers && Volatile.Read(ref sessionRunning))
                    {
                        Thread.Sleep(200);
                        continue;
                    }

                    if (!queue.TryDequeue(out var entry))
                        break;

                    var adjustments = finder.PurityAdjustments;
                    var missing = skillsets.Where(s => !cache.TryGet(entry.Hash, s, adjustments.GetValueOrDefault(s), out _)).ToArray();

                    if (missing.Length > 0 || (rate && needsStars(cache, entry.Hash, skillsets, adjustments)))
                    {
                        try
                        {
                            long realmStart = Stopwatch.GetTimestamp();
                            var info = realm.Run(r => r.Find<BeatmapInfo>(entry.ID)?.Detach());
                            Interlocked.Add(ref realmTicks, Stopwatch.GetTimestamp() - realmStart);

                            if (info != null)
                                indexMap(cache, info, skillsets, missing, rate, adjustments, token);
                        }
                        catch (OperationCanceledException)
                        {
                            return;
                        }
                        catch (Exception ex)
                        {
                            Logger.Log($"OSU SR: could not index a map ({ex.Message})");
                        }
                    }

                    int count = Interlocked.Increment(ref done);

                    if (count % 20 == 0)
                        Schedule(() => indexText.Text = $"Indexation de la bibliothèque, {label} : {count}/{maps.Count} maps (une seule fois, tu peux jouer pendant ce temps)");

                    // OSU SR: the cache is written on another thread, and one worker at a time: writing it all takes seconds once the library is big,
                    // and every worker used to wait for it at the lock.
                    bool saveDue;

                    lock (saveLock)
                    {
                        saveDue = lastSave.Elapsed.TotalSeconds > 60;

                        if (saveDue)
                            lastSave.Restart();
                    }

                    if (saveDue)
                        Task.Run(cache.Save);
                }
            }

            var workers = Enumerable.Range(0, indexWorkers).Select(i => new Thread(() => work(i)) { Name = $"OSU SR library index {i}", IsBackground = true, Priority = ThreadPriority.BelowNormal }).ToList();
            workers.ForEach(w => w.Start());

            // Every few seconds: the speed, how busy the cores are, and where the time goes (to find what holds indexing back).
            var process = Process.GetCurrentProcess();
            var wall = Stopwatch.StartNew();
            var lastCpu = process.TotalProcessorTime;
            var lastWall = TimeSpan.Zero;
            int lastDone = 0;

            while (!workers.All(w => w.Join(10_000)))
            {
                process.Refresh();
                var cpu = process.TotalProcessorTime;
                double seconds = (wall.Elapsed - lastWall).TotalSeconds;
                var (analysing, rating) = finder.TimeSpent;
                int now = Volatile.Read(ref done);

                Logger.Log($"OSU SR index: {(now - lastDone) / seconds:N1} maps/s, cpu {(cpu - lastCpu).TotalSeconds / seconds / Environment.ProcessorCount:P0} of {Environment.ProcessorCount} cores, "
                           + $"totals over {now} maps: realm {(double)Interlocked.Read(ref realmTicks) / Stopwatch.Frequency:N0} s, loading files {(double)Interlocked.Read(ref loadTicks) / Stopwatch.Frequency:N0} s, "
                           + $"analysing {analysing:N0} s, rating {rating:N0} s (thread-seconds), gc pauses {GC.GetTotalPauseDuration().TotalSeconds:N0} s");

                lastCpu = cpu;
                lastWall = wall.Elapsed;
                lastDone = now;
            }

            if (!token.IsCancellationRequested && label.StartsWith("étape 2", StringComparison.Ordinal))
                Schedule(() =>
                {
                    indexText.Text = "Bibliothèque indexée";
                    refreshMapCounts();
                });

            return done;
        }

        private static bool needsStars(SegmentCache cache, string hash, Skillset[] all, IReadOnlyDictionary<Skillset, double> adjustments)
            => all.Any(s => cache.TryGet(hash, s, adjustments.GetValueOrDefault(s), out var segments) && segments.Any(x => x.StarRating == null));

        private void indexMap(SegmentCache cache, BeatmapInfo info, Skillset[] all, Skillset[] missing, bool rate, IReadOnlyDictionary<Skillset, double> adjustments, CancellationToken token)
        {
            long loadStart = Stopwatch.GetTimestamp();
            var working = beatmaps.GetWorkingBeatmap(info);

            // Reading and parsing the map's file happens here, so it is timed on its own.
            _ = working.Beatmap;
            Interlocked.Add(ref loadTicks, Stopwatch.GetTimestamp() - loadStart);

            if (missing.Length > 0)
            {
                // Analysed and rated in one go: one analysis of the map for all of its parts.
                var found = rate
                    ? finder.FindRefinedSegments(working, missing, 3, token)
                    : finder.FindSegments(working, missing, 3, token);

                // Cancelled while analysing (other mods now): these results would be for the wrong ones.
                token.ThrowIfCancellationRequested();

                foreach (var skillset in missing)
                    cache.Set(info.MD5Hash, skillset, adjustments.GetValueOrDefault(skillset), found.TryGetValue(skillset, out var s) ? s : Array.Empty<MapSegment>());
            }

            if (!rate)
                return;

            // Rate everything that isn't yet in one go: the map is analysed once for all of its parts.
            var pending = all.Select(s => (Skillset: s, Segments: cache.TryGet(info.MD5Hash, s, adjustments.GetValueOrDefault(s), out var found) ? found : Array.Empty<MapSegment>()))
                             .Where(p => p.Segments.Any(x => x.StarRating == null))
                             .ToList();

            if (pending.Count == 0)
                return;

            token.ThrowIfCancellationRequested();
            var refined = finder.RefineSegments(working, pending.SelectMany(p => p.Segments).ToList(), token);
            token.ThrowIfCancellationRequested();
            int index = 0;

            foreach (var (skillset, segments) in pending)
            {
                cache.Set(info.MD5Hash, skillset, adjustments.GetValueOrDefault(skillset), refined.Skip(index).Take(segments.Count).ToList());
                index += segments.Count;
            }
        }

        /// <summary>The maps in a random order where heavier weights tend to come first, and the recently played ones at the end.</summary>
        private static IEnumerable<Guid> tryOrder(IReadOnlyList<(Guid ID, double Weight, double BPM, string Hash)> pool, IReadOnlySet<Guid> recentMaps)
        {
            var keyed = pool.Select(p => (p.ID, Key: -Math.Log(1 - Random.Shared.NextDouble()) / Math.Max(p.Weight, 1e-6), Recent: recentMaps.Contains(p.ID)));
            return keyed.OrderBy(k => k.Recent).ThenBy(k => k.Key).Select(k => k.ID);
        }

        /// <param name="working">The map to play.</param>
        /// <param name="segment">The segment to play.</param>
        private void startSegment(WorkingBeatmap working, MapSegment segment)
        {
            currentBeatmapId = segment.BeatmapID;
            currentBpm = working.BeatmapInfo.BPM;
            startedSkillsets.Add(segment.Skillset);

            if (segment.BeatmapID is Guid played)
                playHistory.Add(played, segment);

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
                              + $"  ·  {formatTime(segment.FirstObjectTime)} – {formatTime(segment.EndTime)}";

            // Fade the next map's music in from just before the segment, so the transition is continuous.
            double previewStart = Math.Max(0, segment.StartTime - COUNTDOWN_DURATION);
            musicController.SeekTo(previewStart);
            musicController.Play();
            musicController.CurrentTrack.VolumeTo(0).Then().VolumeTo(1, COUNTDOWN_DURATION, Easing.OutQuad);

            var player = new SegmentPlayer(segment, Feedback);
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

        private void startSeries()
        {
            preparationCancellation?.Cancel();
            var cancellation = preparationCancellation = new CancellationTokenSource();

            var skillsets = draftSkillsets ?? SelectedSkillsets;
            var choice = new SegmentChoice(skillsets, MixMode.Value, LongStreams.Value, MinimumShares);
            double min = MinimumStars.Value;
            double max = MaximumStars.Value;
            bool preferTagged = PreferTaggedMaps.Value;
            bool matchBpm = MatchBpm.Value;
            finder.PurityAdjustments = Feedback.PurityAdjustments;
            finder.PlayedMinimumShares = choice.MinimumShares;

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
                var found = findNextSegment(candidates, choice, Math.Max(0, min + offset), max + offset, matchBpm ? bpm : null, history, played.ToArray(), wantedDuration, token);

                // Nothing in the shifted range: try the range as chosen, and then without keeping the tempo, before giving up.
                if (found == null && offset != 0)
                    found = findNextSegment(candidates, choice, min, max, matchBpm ? bpm : null, history, played.ToArray(), wantedDuration, token);

                if (found == null && matchBpm && bpm != null)
                    found = findNextSegment(candidates, choice, Math.Max(0, min + offset), max + offset, null, history, played.ToArray(), wantedDuration, token);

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

            var player = new SeriesPlayer(finder, composite, first.Part, first.Slot, feed, Feedback, AdaptiveDifficulty.Value && !versusPlaying, versusPlaying ? versus : null);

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

        private static string tagsText(Skillset skillset, BeatmapInfo info)
        {
            var tags = SkillsetTags.MatchingTags(skillset, info.Metadata.UserTags).ToList();
            return tags.Count == 0 ? string.Empty : $"  ·  tags osu! : {string.Join(", ", tags)}";
        }

        private static string formatTime(double ms) => TimeSpan.FromMilliseconds(ms).ToString(@"m\:ss");
    }
}
