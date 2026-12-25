// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using osu.Framework.Allocation;
using osu.Framework.Extensions;
using osu.Framework.Graphics;
using osu.Framework.Graphics.Containers;
using osu.Framework.Graphics.Shapes;
using osu.Framework.Logging;
using osu.Framework.Screens;
using osu.Game.Graphics;
using osu.Game.Graphics.Containers;
using osu.Game.Graphics.Sprites;
using osu.Game.Graphics.UserInterface;
using osu.Game.Graphics.UserInterfaceV2;
using osu.Game.Online.API;
using osu.Game.OsuSR.Versus;
using osu.Game.Overlays.Mods;
using osu.Game.Overlays.Settings;
using osu.Game.Rulesets.Mods;
using osuTK;

namespace osu.Game.OsuSR.Screens
{
    public partial class TrainingSession
    {
        [BackgroundDependencyLoader]
        private void load(OsuColour colours)
        {
            osuRuleset = rulesets.GetRuleset("osu") ?? throw new InvalidOperationException("The osu! ruleset is not available.");
            finder = finderOverride ?? ((IHasSkillsetSegments)osuRuleset.CreateInstance()).CreateSkillsetSegmentFinder();

            // The weights that make skillsets' star ratings comparable (editable in osu-sr/skillset-coefficients.json).
            var weights = SkillsetWeights.Load(storage);
            finder.Weights = weights;
            weightsSignature = weights.Signature;
            baseCache = new SegmentCache(storage, shareWithinRun: true);
            finder.Cache = new AnalysisCache(storage);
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
            WarmUpParts.Value = settings.WarmUp;
            TargetWeakSpots.Value = settings.TargetWeakSpots;
            RetryBelowAccuracy.Value = settings.RetryBelowAccuracy;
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
            SelectedMods.Value = settings.ModsFor(ruleset);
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
                                            // OSU SR: named setups, to start a routine in one click.
                                            section("Profils", "réglages nommés, à relancer en un clic", colours, collapsible: true),
                                            profileNameBox = new OsuTextBox
                                            {
                                                RelativeSizeAxes = Axes.X,
                                                Height = 32,
                                                PlaceholderText = "Nom du profil",
                                            },
                                            new RoundedButton
                                            {
                                                RelativeSizeAxes = Axes.X,
                                                Text = "Sauver le réglage actuel sous ce nom",
                                                Action = saveProfile,
                                            },
                                            profilesFlow = new FillFlowContainer
                                            {
                                                RelativeSizeAxes = Axes.X,
                                                AutoSizeAxes = Axes.Y,
                                                Direction = FillDirection.Vertical,
                                                Spacing = new Vector2(0, 5),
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
                                                        LabelText = "Difficulté adaptative (selon ta précision, en série et passage par passage)",
                                                        Current = AdaptiveDifficulty,
                                                        Alpha = versusScreen ? 0 : 1, // both players play the same parts
                                                    },
                                                    new SettingsCheckbox
                                                    {
                                                        LabelText = "Échauffement (les 3 premiers passages sont plus faciles, passage par passage)",
                                                        Current = WarmUpParts,
                                                        Alpha = versusScreen ? 0 : 1,
                                                    },
                                                    new SettingsCheckbox
                                                    {
                                                        LabelText = "Cibler le point faible (avec plusieurs skillsets : ceux où ta précision est la plus basse reviennent plus souvent)",
                                                        Current = TargetWeakSpots,
                                                        Alpha = versusScreen ? 0 : 1,
                                                    },
                                                    new SettingsSlider<double>
                                                    {
                                                        LabelText = "Rejouer un passage sous cette précision, en % (0 = jamais, 2 fois au plus, passage par passage)",
                                                        Current = RetryBelowAccuracy,
                                                        KeyboardStep = 1,
                                                        Alpha = versusScreen ? 0 : 1,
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
                                            // OSU SR: see every indexed map and correct its sections.
                                            new RoundedButton
                                            {
                                                RelativeSizeAxes = Axes.X,
                                                Text = "Index des maps (voir et corriger les sections)",
                                                Action = () => this.Push(new MapIndexScreen(segmentCache, finder, IncludeUnknownStatus.Value, currentRequest)),
                                            },
                                            new RoundedButton
                                            {
                                                RelativeSizeAxes = Axes.X,
                                                Text = "Copier l'historique des passages joués (50 derniers)",
                                                Action = () => clipboard.SetText(string.Join(Environment.NewLine, PlayedLog.Read(storage, 50))),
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
            refreshProfiles();

            MinimumStars.BindValueChanged(_ => saveSettings());
            MaximumStars.BindValueChanged(_ => saveSettings());

            MinimumStars.BindValueChanged(_ => refreshMapCounts());
            MaximumStars.BindValueChanged(_ => refreshMapCounts());
            MinimumDuration.BindValueChanged(_ => refreshMapCounts());
            MaximumDuration.BindValueChanged(_ => refreshMapCounts());
            LongStreams.BindValueChanged(_ => refreshMapCounts());
            MixMode.BindValueChanged(_ => refreshMapCounts());
            IncludeUnknownStatus.BindValueChanged(_ => refreshMapCounts());

            RetryBelowAccuracy.BindValueChanged(_ => saveSettings());

            foreach (var share in SkillsetMinimumShares.Values.Prepend(MinimumSkillsetShare))
            {
                share.BindValueChanged(_ => refreshMapCounts());
                share.BindValueChanged(_ => saveSettings());
            }

            foreach (var enabled in SkillsetEnabled.Values)
                enabled.BindValueChanged(_ => refreshMapCounts());

            SeriesLength.BindValueChanged(_ => saveSettings());
            MinimumDuration.BindValueChanged(_ => saveSettings());
            MaximumDuration.BindValueChanged(_ => saveSettings());
            SessionMinutes.BindValueChanged(_ => saveSettings());

            foreach (var option in new[] { PreferTaggedMaps, MatchBpm, SeriesMode, InfiniteMode, IncludeUnknownStatus, AdaptiveDifficulty, WarmUpParts, TargetWeakSpots, LongStreams, VersusEnabled, VersusSendMissingMaps, VersusDraft })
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
            settings.WarmUp = WarmUpParts.Value;
            settings.TargetWeakSpots = TargetWeakSpots.Value;
            settings.RetryBelowAccuracy = RetryBelowAccuracy.Value;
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

                        (int Maps, int Parts) count(SectionRequest request)
                        {
                            int maps = 0, parts = 0;

                            foreach (var (id, _, _, hash) in pool)
                            {
                                cancellation.Token.ThrowIfCancellationRequested();
                                int found = playableParts(id, hash, request).Count;

                                if (found > 0)
                                {
                                    maps++;
                                    parts += found;
                                }
                            }

                            return (maps, parts);
                        }

                        var perSkillset = SkillsetEnabled.Keys.Select(s => (Skillset: s, Count: count(new SectionRequest(new[] { s }, SkillsetMixMode.Alternate, longStreams, min, max, wantedDuration, shares)))).ToList();
                        (int Maps, int Parts)? selection = selected.Length >= 2 ? count(new SectionRequest(selected, mix, longStreams, min, max, wantedDuration, shares)) : null;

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

        /// <summary>What the player asks for now.</summary>
        private SectionRequest currentRequest => new SectionRequest(SelectedSkillsets, MixMode.Value, LongStreams.Value, MinimumStars.Value, MaximumStars.Value, duration, MinimumShares);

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
    }
}
