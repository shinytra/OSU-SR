// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using osu.Framework.Allocation;
using osu.Framework.Bindables;
using osu.Framework.Extensions;
using osu.Framework.Graphics;
using osu.Framework.Graphics.Containers;
using osu.Framework.Graphics.Shapes;
using osu.Framework.Logging;
using osu.Framework.Screens;
using osu.Game.Beatmaps;
using osu.Game.Database;
using osu.Game.Graphics;
using osu.Game.Graphics.Containers;
using osu.Game.Graphics.Sprites;
using osu.Game.Graphics.UserInterface;
using osu.Game.Graphics.UserInterfaceV2;
using osu.Game.Overlays.Settings;
using osu.Game.Rulesets;
using osu.Game.Rulesets.Objects;
using osu.Game.Screens;
using osuTK;
using Realms;

namespace osu.Game.OsuSR.Screens
{
    /// <summary>
    /// Shows every map of the library with the sections the index found in it (skillset, bounds, star rating),
    /// and lets the player correct them: another skillset, other bounds, exclude a section, add one.
    /// Corrections are kept apart from the index (see <see cref="SegmentOverrides"/>) and are used by sessions.
    /// </summary>
    public partial class MapIndexScreen : OsuScreen
    {
        private const int page_size = 40;

        private readonly SegmentCache cache;
        private readonly ISkillsetSegmentFinder finder;
        private readonly bool includeUnknown;

        [Resolved]
        private RealmAccess realm { get; set; } = null!;

        [Resolved]
        private BeatmapManager beatmaps { get; set; } = null!;

        [Resolved]
        private RulesetStore rulesets { get; set; } = null!;

        private record LibraryMap(Guid ID, string Hash, string Label, string SearchText, double Stars);

        private List<LibraryMap> library = new List<LibraryMap>();
        private List<LibraryMap> filtered = new List<LibraryMap>();
        private int page;

        private OsuTextBox searchBox = null!;
        private readonly BindableBool onlyIndexed = new BindableBool(true);
        private readonly BindableBool onlyModified = new BindableBool();
        private FillFlowContainer mapList = null!;
        private OsuSpriteText summaryText = null!;
        private OsuSpriteText pageText = null!;
        private OsuSpriteText detailTitle = null!;
        private OsuSpriteText detailMessage = null!;
        private FillFlowContainer sectionList = null!;
        private RoundedButton addButton = null!;
        private RoundedButton resetButton = null!;

        private LibraryMap? selected;
        private int filterVersion;

        /// <summary>What the session asks for: each section shows whether it would be played for it, and why. Every skillset when none is ticked.</summary>
        private readonly SectionRequest request;

        public MapIndexScreen(SegmentCache cache, ISkillsetSegmentFinder finder, bool includeUnknown, SectionRequest? request = null)
        {
            this.request = request?.Skillsets.Count > 0 ? request : new SectionRequest(SkillsetCombinations.MENU_ORDER, SkillsetMixMode.Alternate, false);

            this.cache = cache;
            this.finder = finder;
            this.includeUnknown = includeUnknown;
        }

        [BackgroundDependencyLoader]
        private void load(OsuColour colours)
        {
            InternalChildren = new Drawable[]
            {
                new Box
                {
                    RelativeSizeAxes = Axes.Both,
                    Colour = colours.Gray1,
                    Alpha = 0.9f,
                },
                new GridContainer
                {
                    RelativeSizeAxes = Axes.Both,
                    Padding = new MarginPadding(20),
                    ColumnDimensions = new[] { new Dimension(GridSizeMode.Relative, 0.42f), new Dimension(GridSizeMode.Absolute, 20), new Dimension() },
                    Content = new[]
                    {
                        new Drawable[]
                        {
                            createListColumn(),
                            Empty(),
                            createDetailColumn(colours),
                        }
                    }
                }
            };

            searchBox.Current.BindValueChanged(_ => scheduleFilter());
            onlyIndexed.BindValueChanged(_ => scheduleFilter());
            onlyModified.BindValueChanged(_ => scheduleFilter());

            loadLibrary();
        }

        private Drawable createListColumn() => new FillFlowContainer
        {
            RelativeSizeAxes = Axes.Both,
            Direction = FillDirection.Vertical,
            Spacing = new Vector2(0, 8),
            Children = new Drawable[]
            {
                new OsuSpriteText
                {
                    Text = "Index des maps",
                    Font = OsuFont.Default.With(size: 32, weight: FontWeight.Bold),
                },
                summaryText = new OsuSpriteText
                {
                    Font = OsuFont.Default.With(size: 14),
                    Alpha = 0.8f,
                },
                searchBox = new OsuTextBox
                {
                    RelativeSizeAxes = Axes.X,
                    Height = 36,
                    PlaceholderText = "Rechercher (titre, artiste, difficulté)",
                },
                new SettingsCheckbox
                {
                    LabelText = "Seulement les maps déjà indexées",
                    Current = onlyIndexed,
                },
                new SettingsCheckbox
                {
                    LabelText = "Seulement les maps que j'ai corrigées",
                    Current = onlyModified,
                },
                new OsuScrollContainer
                {
                    RelativeSizeAxes = Axes.X,
                    Height = 430,
                    Child = mapList = new FillFlowContainer
                    {
                        RelativeSizeAxes = Axes.X,
                        AutoSizeAxes = Axes.Y,
                        Direction = FillDirection.Vertical,
                        Spacing = new Vector2(0, 3),
                    }
                },
                new FillFlowContainer
                {
                    RelativeSizeAxes = Axes.X,
                    AutoSizeAxes = Axes.Y,
                    Direction = FillDirection.Horizontal,
                    Spacing = new Vector2(8, 0),
                    Children = new Drawable[]
                    {
                        new RoundedButton { Width = 90, Height = 30, Text = "Précédent", Action = () => changePage(-1) },
                        new RoundedButton { Width = 90, Height = 30, Text = "Suivant", Action = () => changePage(1) },
                        pageText = new OsuSpriteText
                        {
                            Anchor = Anchor.CentreLeft,
                            Origin = Anchor.CentreLeft,
                            Font = OsuFont.Default.With(size: 14),
                        },
                    }
                },
                new RoundedButton { RelativeSizeAxes = Axes.X, Height = 34, Text = "Retour", Action = this.Exit },
            }
        };

        private Drawable createDetailColumn(OsuColour colours) => new FillFlowContainer
        {
            RelativeSizeAxes = Axes.Both,
            Direction = FillDirection.Vertical,
            Spacing = new Vector2(0, 8),
            Children = new Drawable[]
            {
                detailTitle = new OsuSpriteText
                {
                    Text = "Choisis une map à gauche",
                    Font = OsuFont.Default.With(size: 24, weight: FontWeight.Bold),
                },
                detailMessage = new OsuSpriteText
                {
                    Font = OsuFont.Default.With(size: 14),
                    Colour = colours.Yellow,
                },
                new FillFlowContainer
                {
                    RelativeSizeAxes = Axes.X,
                    AutoSizeAxes = Axes.Y,
                    Direction = FillDirection.Horizontal,
                    Spacing = new Vector2(8, 0),
                    Children = new Drawable[]
                    {
                        addButton = new RoundedButton { Width = 200, Height = 30, Text = "Ajouter une section", Action = addSection, Enabled = { Value = false } },
                        resetButton = new RoundedButton { Width = 260, Height = 30, Text = "Tout remettre comme détecté", Action = resetMap, Enabled = { Value = false } },
                    }
                },
                new OsuScrollContainer
                {
                    RelativeSizeAxes = Axes.X,
                    Height = 520,
                    Child = sectionList = new FillFlowContainer
                    {
                        RelativeSizeAxes = Axes.X,
                        AutoSizeAxes = Axes.Y,
                        Direction = FillDirection.Vertical,
                        Spacing = new Vector2(0, 8),
                    }
                },
            }
        };

        // The library (ranked, approved and loved maps, plus the ones without a status when the session includes them: the same ones a session picks from).
        private void loadLibrary()
        {
            summaryText.Text = "Chargement de la bibliothèque...";

            Task.Run(() =>
            {
                var maps = realm.Run(r =>
                {
                    string statuses = $"{nameof(BeatmapInfo.Status)} == $1 OR {nameof(BeatmapInfo.Status)} == $2 OR {nameof(BeatmapInfo.Status)} == $3"
                                      + (includeUnknown ? $" OR {nameof(BeatmapInfo.Status)} == $4" : string.Empty);

                    return r.All<BeatmapInfo>()
                            .Filter($"{nameof(BeatmapInfo.Ruleset)}.{nameof(RulesetInfo.ShortName)} == $0 AND ({statuses})"
                                    + $" AND {nameof(BeatmapInfo.Hidden)} == false"
                                    + $" AND {nameof(BeatmapInfo.BeatmapSet)}.{nameof(BeatmapSetInfo.DeletePending)} == false",
                                "osu", (int)BeatmapOnlineStatus.Ranked, (int)BeatmapOnlineStatus.Approved, (int)BeatmapOnlineStatus.Loved, (int)BeatmapOnlineStatus.None)
                            .AsEnumerable()
                            .Select(b =>
                            {
                                string label = $"{b.Metadata.Artist} - {b.Metadata.Title} [{b.DifficultyName}]";
                                return new LibraryMap(b.ID, b.MD5Hash, label, (label + " " + b.Metadata.Author.Username).ToLowerInvariant(), b.StarRating);
                            })
                            .OrderBy(m => m.Label, StringComparer.OrdinalIgnoreCase)
                            .ToList();
                });

                Schedule(() =>
                {
                    library = maps;
                    applyFilter();
                });
            });
        }

        private void scheduleFilter()
        {
            Scheduler.CancelDelayedTasks();
            Scheduler.AddDelayed(() =>
            {
                page = 0;
                applyFilter();
            }, 250);
        }

        private void applyFilter()
        {
            int version = ++filterVersion;
            string[] words = searchBox.Current.Value.ToLowerInvariant().Split(' ', StringSplitOptions.RemoveEmptyEntries);
            bool indexedOnly = onlyIndexed.Value;
            bool modifiedOnly = onlyModified.Value;
            var snapshot = library;

            Task.Run(() =>
            {
                var result = snapshot.Where(m => words.All(w => m.SearchText.Contains(w, StringComparison.Ordinal))
                                                 && (!modifiedOnly || cache.Overrides.HasOverrides(m.Hash))
                                                 && (!indexedOnly || hasIndexedSections(m)))
                                     .ToList();

                Schedule(() =>
                {
                    if (version != filterVersion)
                        return;

                    filtered = result;
                    page = Math.Min(page, Math.Max(0, (filtered.Count - 1) / page_size));
                    showPage();
                });
            });
        }

        private bool hasIndexedSections(LibraryMap map)
            => cache.Overrides.HasOverrides(map.Hash) || Enum.GetValues<Skillset>().Any(s => cache.TryGet(map.Hash, s, out var found) && found.Count > 0);

        private void changePage(int delta)
        {
            int last = Math.Max(0, (filtered.Count - 1) / page_size);
            page = Math.Clamp(page + delta, 0, last);
            showPage();
        }

        private void showPage()
        {
            summaryText.Text = $"{filtered.Count} maps sur {library.Count} · {cache.Overrides.MapCount} map(s) corrigée(s) · seules les maps analysées ont des sections";
            pageText.Text = $"Page {page + 1}/{Math.Max(1, (filtered.Count - 1) / page_size + 1)}";

            mapList.Clear();

            foreach (var map in filtered.Skip(page * page_size).Take(page_size))
            {
                var captured = map;
                int count = loadEntries(map).Count(e => !e.IsExcluded);
                bool modified = cache.Overrides.HasOverrides(map.Hash);

                mapList.Add(new RoundedButton
                {
                    RelativeSizeAxes = Axes.X,
                    Height = 30,
                    Text = $"{(modified ? "✎ " : string.Empty)}{map.Label}  ·  {map.Stars:N1}★  ·  {count} section(s)",
                    Action = () => select(captured),
                });
            }
        }

        private IReadOnlyList<SegmentOverrides.SectionEntry> loadEntries(LibraryMap map)
        {
            var found = new List<MapSegment>();

            foreach (var skillset in Enum.GetValues<Skillset>())
            {
                if (cache.TryGet(map.Hash, skillset, out var segments))
                    found.AddRange(segments);
            }

            return cache.Overrides.Describe(map.Hash, found);
        }

        private void select(LibraryMap map)
        {
            selected = map;
            detailTitle.Text = map.Label;
            addButton.Enabled.Value = true;
            resetButton.Enabled.Value = true;
            detailMessage.Text = string.Empty;
            showSections();
        }

        private void showSections()
        {
            if (selected == null)
                return;

            sectionList.Clear();
            var entries = loadEntries(selected);

            if (entries.Count == 0)
                detailMessage.Text = "Aucune section pour l'instant (la map n'est pas encore indexée, ou elle n'a pas de passage dur).";

            foreach (var entry in entries)
                sectionList.Add(new SectionRow(entry, selected, this));
        }

        private void addSection()
        {
            if (selected == null)
                return;

            // A starting point to edit: the first ten seconds of the map. Bounds snap to the notes inside.
            var map = selected;
            runEdit(map, "Ajout de la section...", () =>
            {
                var (first, end, count, stars) = measure(map, Skillset.Jumps, 0, 10000, null);
                cache.Overrides.Add(map.Hash, SegmentOverrides.CreateManual(Skillset.Jumps, first, end, stars, count));
            });
        }

        private void resetMap()
        {
            if (selected == null)
                return;

            cache.Overrides.ResetMap(selected.Hash);
            detailMessage.Text = "Toutes les corrections de cette map sont supprimées.";
            showSections();
            showPage();
        }

        /// <summary>Gives a section another skillset and/or other bounds (in ms).</summary>
        private void edit(LibraryMap map, SegmentOverrides.SectionEntry entry, Skillset skillset, double start, double end)
        {
            var basis = entry.Effective ?? entry.Auto;

            if (basis == null)
                return;

            runEdit(map, "Recalcul de la section...", () =>
            {
                var (first, last, count, stars) = measure(map, skillset, start, end, basis);
                cache.Overrides.Replace(map.Hash, entry, SegmentOverrides.Retarget(basis, skillset, first, last, stars, count));
            });
        }

        private void runEdit(LibraryMap map, string message, Action work)
        {
            detailMessage.Text = message;

            Task.Run(() =>
            {
                try
                {
                    work();
                    Schedule(() =>
                    {
                        detailMessage.Text = string.Empty;

                        if (selected == map)
                            showSections();

                        showPage();
                    });
                }
                catch (Exception ex)
                {
                    Logger.Log($"OSU SR: could not apply the correction ({ex.Message})");
                    Schedule(() => detailMessage.Text = ex.Message);
                }
            });
        }

        /// <summary>The notes between two times: the first note's time, the last note's end, how many there are, and the star rating of just those notes.</summary>
        private (double First, double End, int Count, double Stars) measure(LibraryMap map, Skillset skillset, double start, double end, MapSegment? basis)
        {
            var info = realm.Run(r => r.Find<BeatmapInfo>(map.ID)?.Detach()) ?? throw new InvalidOperationException("Map introuvable.");
            var working = beatmaps.GetWorkingBeatmap(info);
            var inside = working.Beatmap.HitObjects.Where(h => h.StartTime >= start && h.GetEndTime() <= end).ToList();

            if (inside.Count == 0)
                throw new InvalidOperationException("Aucune note dans cette plage de temps.");

            double first = inside.Min(h => h.StartTime);
            double last = inside.Max(h => h.GetEndTime());

            var probe = SegmentOverrides.Retarget(basis ?? SegmentOverrides.CreateManual(skillset, first, last, 0, inside.Count), skillset, first, last, null, inside.Count);
            return (first, last, inside.Count, finder.CalculateStarRating(working, probe));
        }

        private void exclude(LibraryMap map, SegmentOverrides.SectionEntry entry)
        {
            cache.Overrides.Exclude(map.Hash, entry);
            showSections();
            showPage();
        }

        private void restore(LibraryMap map, SegmentOverrides.SectionEntry entry)
        {
            cache.Overrides.Restore(map.Hash, entry);
            showSections();
            showPage();
        }

        private partial class SectionRow : CompositeDrawable
        {
            private readonly Bindable<Skillset> skillset = new Bindable<Skillset>();

            public SectionRow(SegmentOverrides.SectionEntry entry, LibraryMap map, MapIndexScreen screen)
            {
                RelativeSizeAxes = Axes.X;
                AutoSizeAxes = Axes.Y;

                var shown = entry.Effective ?? entry.Auto!;
                skillset.Value = shown.Skillset;

                OsuTextBox startBox, endBox;

                string state = entry.IsExcluded ? "EXCLUE" : entry.IsModified ? (entry.Auto == null ? "ajoutée" : "corrigée") : "détectée";
                // OSU SR: stars on the common scale (the skillset coefficients applied), what the part is made of, and whether it is a long or a combo-only part.
                string details = $"{SkillsetWeights.SectionStars(shown):N2}★ · {shown.ObjectCount} notes · {(shown.EndTime - shown.FirstObjectTime) / 1000:N1} s"
                                 + (shown.Labels.Count > 0 ? $" · {string.Join(" + ", shown.Labels.Select(l => l.GetDescription()))}" : string.Empty)
                                 + (shown.Long ? " · long" : string.Empty)
                                 + (shown.Mixed ? " · combo seulement" : string.Empty)
                                 + (entry.Auto != null && entry.IsModified ? $" · détecté : {entry.Auto.Skillset.GetDescription()} {entry.Auto.FirstObjectTime / 1000:N1}-{entry.Auto.EndTime / 1000:N1} s" : string.Empty)
                                 + (entry.Auto != null && !entry.IsModified ? $" · pureté {entry.Auto.Purity:P0}" : string.Empty);

                InternalChildren = new Drawable[]
                {
                    new Container
                    {
                        RelativeSizeAxes = Axes.Both,
                        Masking = true,
                        CornerRadius = 6,
                        Child = new Box { RelativeSizeAxes = Axes.Both, Colour = Colour4.Black, Alpha = entry.IsExcluded ? 0.25f : 0.5f },
                    },
                    new FillFlowContainer
                    {
                        RelativeSizeAxes = Axes.X,
                        AutoSizeAxes = Axes.Y,
                        Direction = FillDirection.Vertical,
                        Padding = new MarginPadding(8),
                        Spacing = new Vector2(0, 6),
                        Alpha = entry.IsExcluded ? 0.6f : 1,
                        Children = new Drawable[]
                        {
                            new OsuSpriteText
                            {
                                Text = $"{state} · {details}",
                                Font = OsuFont.Default.With(size: 14),
                            },
                            // OSU SR: why this section is played with what is ticked in the session, or why it isn't.
                            new OsuSpriteText
                            {
                                Text = $"Avec tes réglages : {(entry.IsExcluded ? "pas jouée, tu l'as exclue" : SectionFit.Of(shown, screen.request).Describe())}",
                                Font = OsuFont.Default.With(size: 13),
                                Alpha = 0.7f,
                            },
                            new FillFlowContainer
                            {
                                RelativeSizeAxes = Axes.X,
                                AutoSizeAxes = Axes.Y,
                                Direction = FillDirection.Horizontal,
                                Spacing = new Vector2(8, 0),
                                Children = new Drawable[]
                                {
                                    new OsuEnumDropdown<Skillset> { Width = 190, Current = skillset },
                                    startBox = new OsuTextBox { Width = 70, Height = 32, Text = (shown.FirstObjectTime / 1000).ToString("0.0", CultureInfo.InvariantCulture), CommitOnFocusLost = true },
                                    new OsuSpriteText { Text = "→", Anchor = Anchor.CentreLeft, Origin = Anchor.CentreLeft },
                                    endBox = new OsuTextBox { Width = 70, Height = 32, Text = (shown.EndTime / 1000).ToString("0.0", CultureInfo.InvariantCulture), CommitOnFocusLost = true },
                                    new OsuSpriteText { Text = "s", Anchor = Anchor.CentreLeft, Origin = Anchor.CentreLeft },
                                }
                            },
                            new FillFlowContainer
                            {
                                RelativeSizeAxes = Axes.X,
                                AutoSizeAxes = Axes.Y,
                                Direction = FillDirection.Horizontal,
                                Spacing = new Vector2(8, 0),
                                Children = new Drawable[]
                                {
                                    new RoundedButton
                                    {
                                        Width = 110, Height = 28, Text = "Appliquer",
                                        Action = () => screen.edit(map, entry, skillset.Value, parseSeconds(startBox.Text, shown.FirstObjectTime), parseSeconds(endBox.Text, shown.EndTime)),
                                    },
                                    entry.IsExcluded
                                        ? new RoundedButton { Width = 120, Height = 28, Text = "Réactiver", Action = () => screen.restore(map, entry) }
                                        : new RoundedButton { Width = 120, Height = 28, Text = "Exclure", Action = () => screen.exclude(map, entry) },
                                    new RoundedButton
                                    {
                                        Width = 190, Height = 28, Text = entry.Auto == null ? "Supprimer" : "Remettre comme détecté",
                                        Enabled = { Value = entry.IsModified },
                                        Action = () => screen.restore(map, entry),
                                    },
                                }
                            },
                        }
                    }
                };
            }

            /// <summary>Seconds typed by the player (a comma or a point), in ms. The old value when it can't be read.</summary>
            private static double parseSeconds(string text, double fallback)
                => double.TryParse(text.Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out double seconds) ? seconds * 1000 : fallback;
        }
    }
}
