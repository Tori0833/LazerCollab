// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.Collections.Generic;
using System.Linq;
using osu.Framework.Allocation;
using osu.Framework.Extensions.Color4Extensions;
using osu.Framework.Graphics;
using osu.Framework.Graphics.Colour;
using osu.Framework.Graphics.Containers;
using osu.Framework.Graphics.Shapes;
using osu.Framework.Graphics.Sprites;
using osu.Framework.Input.Events;
using osu.Game.Beatmaps;
using osu.Game.Database;
using osu.Game.Graphics;
using osu.Game.Graphics.Containers;
using osu.Game.Graphics.Sprites;
using osu.Game.Graphics.UserInterface;
using osu.Game.Graphics.UserInterfaceV2;
using osu.Game.Overlays;
using osu.Game.Screens.Select.Filter;
using osuTK;
using osuTK.Graphics;
using osuTK.Input;

namespace osu.Game.Screens.Edit.Collab
{
    /// <summary>
    /// Compact modal listing already-imported osu!standard beatmaps in the local library
    /// with beatmap panel backgrounds, star ratings, difficulty attributes, search, and osu!lazer sorting.
    /// </summary>
    public partial class CollabImportBeatmapOverlay : FocusedOverlayContainer
    {
        private readonly Action<BeatmapInfo> onBeatmapSelected;
        private readonly Action onBrowseWindowsExplorer;
        private readonly Action? onCancelled;
        private bool suppressCancelOnHide;

        [Resolved]
        private BeatmapManager beatmapManager { get; set; } = null!;

        [Resolved]
        private RealmAccess realm { get; set; } = null!;

        [Resolved]
        private OverlayColourProvider colourProvider { get; set; } = null!;

        [Resolved]
        private OsuColour colours { get; set; } = null!;

        private Container panel = null!;
        private OsuTextBox searchBox = null!;
        private SlimEnumDropdown<SortMode> sortDropdown = null!;
        private RoundedButton sortDirButton = null!;
        private FillFlowContainer libraryFlow = null!;

        private List<ImportedBeatmapRow> loadedRows = new List<ImportedBeatmapRow>();
        private SortMode currentSortMode = SortMode.DateAdded;
        private bool sortDescending = true;

        public CollabImportBeatmapOverlay(Action<BeatmapInfo> onBeatmapSelected, Action onBrowseWindowsExplorer, Action? onCancelled = null)
        {
            this.onBeatmapSelected = onBeatmapSelected;
            this.onBrowseWindowsExplorer = onBrowseWindowsExplorer;
            this.onCancelled = onCancelled;
            RelativeSizeAxes = Axes.Both;
            Depth = -100;
        }

        public void HideSilently()
        {
            suppressCancelOnHide = true;
            Hide();
        }

        protected override bool BlockPositionalInput => State.Value == Visibility.Visible;
        protected override bool BlockNonPositionalInput => State.Value == Visibility.Visible;

        [BackgroundDependencyLoader]
        private void load()
        {
            InternalChildren = new Drawable[]
            {
                new ClickableBackdrop(Hide),
                panel = new Container
                {
                    Anchor = Anchor.Centre,
                    Origin = Anchor.Centre,
                    Size = new Vector2(740, 580),
                    Masking = true,
                    CornerRadius = 10,
                    BorderThickness = 1.5f,
                    BorderColour = colourProvider.Background1,
                    Children = new Drawable[]
                    {
                        new Box
                        {
                            RelativeSizeAxes = Axes.Both,
                            Colour = colourProvider.Background4,
                        },
                        // Beatmap list body
                        new Container
                        {
                            RelativeSizeAxes = Axes.Both,
                            Padding = new MarginPadding { Top = 186, Bottom = 12, Horizontal = 14 },
                            Child = new OsuScrollContainer
                            {
                                RelativeSizeAxes = Axes.Both,
                                Child = libraryFlow = new FillFlowContainer
                                {
                                    RelativeSizeAxes = Axes.X,
                                    AutoSizeAxes = Axes.Y,
                                    Direction = FillDirection.Vertical,
                                    Spacing = new Vector2(0, 7),
                                }
                            }
                        },
                        // Header bar
                        new Container
                        {
                            Anchor = Anchor.TopLeft,
                            Origin = Anchor.TopLeft,
                            RelativeSizeAxes = Axes.X,
                            Height = 58,
                            Children = new Drawable[]
                            {
                                new Box
                                {
                                    RelativeSizeAxes = Axes.Both,
                                    Colour = colourProvider.Background3,
                                },
                                new FillFlowContainer
                                {
                                    Anchor = Anchor.CentreLeft,
                                    Origin = Anchor.CentreLeft,
                                    AutoSizeAxes = Axes.Both,
                                    Direction = FillDirection.Vertical,
                                    Padding = new MarginPadding { Left = 18 },
                                    Spacing = new Vector2(0, 2),
                                    Children = new Drawable[]
                                    {
                                        new OsuSpriteText
                                        {
                                            Text = "Imported Beatmaps (osu!standard)",
                                            Font = OsuFont.TorusAlternate.With(size: 18, weight: FontWeight.Bold),
                                            Colour = colourProvider.Highlight1,
                                        },
                                        new OsuSpriteText
                                        {
                                            Text = "Click any beatmap to open it in the editor.",
                                            Font = OsuFont.Default.With(size: 12),
                                            Colour = colourProvider.Light3,
                                        },
                                    }
                                },
                                new IconButton
                                {
                                    Anchor = Anchor.CentreRight,
                                    Origin = Anchor.CentreRight,
                                    Margin = new MarginPadding { Right = 12 },
                                    Icon = FontAwesome.Solid.Times,
                                    Action = Hide,
                                }
                            }
                        },
                        // Floating Import + Search + Sort toolbar (Depth = -50 so open dropdown menus never clip)
                        new Container
                        {
                            Anchor = Anchor.TopLeft,
                            Origin = Anchor.TopLeft,
                            RelativeSizeAxes = Axes.X,
                            AutoSizeAxes = Axes.Y,
                            Y = 58,
                            Depth = -50,
                            Padding = new MarginPadding { Horizontal = 14, Top = 10, Bottom = 6 },
                            Child = new FillFlowContainer
                            {
                                RelativeSizeAxes = Axes.X,
                                AutoSizeAxes = Axes.Y,
                                Direction = FillDirection.Vertical,
                                Spacing = new Vector2(0, 8),
                                Children = new Drawable[]
                                {
                                    new RoundedButton
                                    {
                                        RelativeSizeAxes = Axes.X,
                                        Width = 1,
                                        Height = 34,
                                        Text = "Import new beatmap (.osz / .olz / .osu)...",
                                        BackgroundColour = colourProvider.Colour3,
                                        Action = () =>
                                        {
                                            suppressCancelOnHide = true;
                                            Hide();
                                            onBrowseWindowsExplorer();
                                        },
                                    },
                                    searchBox = new OsuTextBox
                                    {
                                        RelativeSizeAxes = Axes.X,
                                        Width = 1,
                                        Height = 32,
                                        PlaceholderText = "Search imported beatmaps by title, artist, creator, or difficulty...",
                                        CommitOnFocusLost = false,
                                    },
                                    new FillFlowContainer
                                    {
                                        RelativeSizeAxes = Axes.X,
                                        AutoSizeAxes = Axes.Y,
                                        Direction = FillDirection.Horizontal,
                                        Spacing = new Vector2(8, 0),
                                        Children = new Drawable[]
                                        {
                                            new OsuSpriteText
                                            {
                                                Anchor = Anchor.CentreLeft,
                                                Origin = Anchor.CentreLeft,
                                                Text = "Sort by",
                                                Font = OsuFont.Default.With(size: 12, weight: FontWeight.SemiBold),
                                                Colour = colourProvider.Light2,
                                            },
                                            sortDropdown = new SlimEnumDropdown<SortMode>
                                            {
                                                Width = 165,
                                                Anchor = Anchor.CentreLeft,
                                                Origin = Anchor.CentreLeft,
                                                Current = { Value = SortMode.DateAdded },
                                            },
                                            sortDirButton = new RoundedButton
                                            {
                                                Text = "Desc",
                                                Width = 62,
                                                Height = 25,
                                                Anchor = Anchor.CentreLeft,
                                                Origin = Anchor.CentreLeft,
                                                BackgroundColour = colourProvider.Background2,
                                                Action = () =>
                                                {
                                                    sortDescending = !sortDescending;
                                                    sortDirButton.Text = sortDescending ? "Desc" : "Asc";
                                                    renderLibrary();
                                                },
                                            },
                                        }
                                    }
                                }
                            }
                        },
                    }
                }
            };

            searchBox.Current.BindValueChanged(_ => renderLibrary());
            sortDropdown.Current.BindValueChanged(e =>
            {
                currentSortMode = e.NewValue;
                sortDescending = CollabBeatmapUiHelpers.DefaultSortDescending(currentSortMode);
                sortDirButton.Text = sortDescending ? "Desc" : "Asc";
                renderLibrary();
            });
        }

        protected override void PopIn()
        {
            suppressCancelOnHide = false;
            this.FadeIn(160, Easing.OutQuint);
            panel.ScaleTo(0.96f).ScaleTo(1f, 200, Easing.OutQuint);
            refreshLibrary();
        }

        protected override void PopOut()
        {
            this.FadeOut(140, Easing.OutQuint);

            if (!suppressCancelOnHide)
                onCancelled?.Invoke();

            suppressCancelOnHide = false;
        }

        protected override bool OnKeyDown(KeyDownEvent e)
        {
            if (e.Key == Key.Escape)
            {
                Hide();
                return true;
            }

            return base.OnKeyDown(e);
        }

        private void refreshLibrary()
        {
            loadedRows = realm.Run(r =>
            {
                var list = new List<ImportedBeatmapRow>();

                foreach (var set in r.All<BeatmapSetInfo>().Where(s => !s.DeletePending && !s.Protected))
                {
                    foreach (var b in set.Beatmaps.Where(b => b.Ruleset.OnlineID == 0))
                    {
                        var detached = b.Detach();
                        list.Add(new ImportedBeatmapRow
                        {
                            Beatmap = detached,
                            DateAddedUtc = set.DateAdded,
                            DateRankedUtc = set.DateRanked,
                            DateSubmittedUtc = set.DateSubmitted,
                        });
                    }
                }

                return list;
            });

            renderLibrary();
        }

        private void renderLibrary()
        {
            libraryFlow.Clear();

            string query = (searchBox?.Text ?? string.Empty).Trim();
            string[] terms = string.IsNullOrEmpty(query)
                ? Array.Empty<string>()
                : query.Split(' ', StringSplitOptions.RemoveEmptyEntries);

            var filtered = terms.Length == 0
                ? new List<ImportedBeatmapRow>(loadedRows)
                : loadedRows.Where(row =>
                {
                    string blob = $"{row.Title} {row.Artist} {row.Creator} {row.DifficultyName} {row.Source} {row.Tags}";
                    return terms.All(t => blob.Contains(t, StringComparison.OrdinalIgnoreCase));
                }).ToList();

            filtered.Sort((a, b) =>
            {
                int cmp = compareRows(a, b, currentSortMode);
                if (sortDescending)
                    cmp = -cmp;
                return cmp != 0 ? cmp : string.Compare(a.Title, b.Title, StringComparison.OrdinalIgnoreCase);
            });

            if (filtered.Count == 0)
            {
                libraryFlow.Add(new OsuSpriteText
                {
                    Text = loadedRows.Count == 0
                        ? "No osu!standard beatmaps imported yet. Click the button above to import one."
                        : $"No imported beatmaps matching \"{query}\".",
                    Font = OsuFont.Default.With(size: 12),
                    Colour = colourProvider.Light4,
                    Padding = new MarginPadding(8),
                });
                return;
            }

            foreach (var row in filtered)
            {
                var captured = row.Beatmap;
                var diff = captured.Difficulty;
                string attrs = CollabBeatmapUiHelpers.FormatAttributes(
                    diff.CircleSize,
                    diff.ApproachRate,
                    diff.OverallDifficulty,
                    diff.DrainRate,
                    captured.BPM,
                    captured.Length);

                libraryFlow.Add(new OsuClickableContainer
                {
                    RelativeSizeAxes = Axes.X,
                    Height = 76,
                    Masking = true,
                    CornerRadius = 7,
                    Action = () =>
                    {
                        suppressCancelOnHide = true;
                        Hide();
                        onBeatmapSelected(captured);
                    },
                    Children = new Drawable[]
                    {
                        new Box
                        {
                            RelativeSizeAxes = Axes.Both,
                            Colour = colourProvider.Background5,
                        },
                        new DelayedLoadWrapper(
                            () => new ImportedPanelBackgroundSprite(beatmapManager, captured),
                            timeBeforeLoad: 30)
                        {
                            RelativeSizeAxes = Axes.Both,
                        },
                        new Box
                        {
                            RelativeSizeAxes = Axes.Both,
                            Colour = ColourInfo.GradientHorizontal(
                                colourProvider.Background6.Opacity(0.94f),
                                colourProvider.Background6.Opacity(0.45f)),
                        },
                        new FillFlowContainer
                        {
                            RelativeSizeAxes = Axes.Both,
                            Direction = FillDirection.Vertical,
                            Padding = new MarginPadding { Horizontal = 12, Vertical = 9 },
                            Spacing = new Vector2(0, 3),
                            Children = new Drawable[]
                            {
                                new FillFlowContainer
                                {
                                    RelativeSizeAxes = Axes.X,
                                    AutoSizeAxes = Axes.Y,
                                    Direction = FillDirection.Horizontal,
                                    Spacing = new Vector2(8, 0),
                                    Children = new Drawable[]
                                    {
                                        CollabBeatmapUiHelpers.CreateStarBadge(captured.StarRating, colours, height: 20, fontSize: 11),
                                        new TruncatingSpriteText
                                        {
                                            Anchor = Anchor.CentreLeft,
                                            Origin = Anchor.CentreLeft,
                                            Text = row.Title,
                                            Font = OsuFont.Default.With(size: 15, weight: FontWeight.Bold),
                                            Colour = colourProvider.Content1,
                                            MaxWidth = 590,
                                        }
                                    }
                                },
                                new TruncatingSpriteText
                                {
                                    Text = $"{row.Artist}  •  [{row.DifficultyName}]  •  mapped by {row.Creator}",
                                    Font = OsuFont.Default.With(size: 11),
                                    Colour = colourProvider.Highlight1,
                                    RelativeSizeAxes = Axes.X,
                                },
                                new OsuSpriteText
                                {
                                    Text = attrs,
                                    Font = OsuFont.Default.With(size: 11, fixedWidth: true),
                                    Colour = colourProvider.Light2,
                                }
                            }
                        }
                    }
                });
            }
        }

        private static int compareRows(ImportedBeatmapRow a, ImportedBeatmapRow b, SortMode mode) => mode switch
        {
            SortMode.Artist => string.Compare(a.Artist, b.Artist, StringComparison.OrdinalIgnoreCase),
            SortMode.Author => string.Compare(a.Creator, b.Creator, StringComparison.OrdinalIgnoreCase),
            SortMode.Source => string.Compare(a.Source, b.Source, StringComparison.OrdinalIgnoreCase),
            SortMode.BPM => a.Beatmap.BPM.CompareTo(b.Beatmap.BPM),
            SortMode.Length => a.Beatmap.Length.CompareTo(b.Beatmap.Length),
            SortMode.Difficulty => a.Beatmap.StarRating.CompareTo(b.Beatmap.StarRating),
            SortMode.DateAdded => a.DateAddedUtc.CompareTo(b.DateAddedUtc),
            SortMode.DateRanked => (a.DateRankedUtc ?? DateTimeOffset.MinValue).CompareTo(b.DateRankedUtc ?? DateTimeOffset.MinValue),
            SortMode.DateSubmitted => (a.DateSubmittedUtc ?? DateTimeOffset.MinValue).CompareTo(b.DateSubmittedUtc ?? DateTimeOffset.MinValue),
            SortMode.LastPlayed => (a.Beatmap.LastPlayed ?? DateTimeOffset.MinValue).CompareTo(b.Beatmap.LastPlayed ?? DateTimeOffset.MinValue),
            _ => string.Compare(a.Title, b.Title, StringComparison.OrdinalIgnoreCase),
        };

        private sealed class ImportedBeatmapRow
        {
            public required BeatmapInfo Beatmap { get; init; }
            public DateTimeOffset DateAddedUtc { get; init; }
            public DateTimeOffset? DateRankedUtc { get; init; }
            public DateTimeOffset? DateSubmittedUtc { get; init; }

            public string Title => string.IsNullOrWhiteSpace(Beatmap.Metadata.Title) ? "Untitled" : Beatmap.Metadata.Title;
            public string Artist => string.IsNullOrWhiteSpace(Beatmap.Metadata.Artist) ? "Unknown Artist" : Beatmap.Metadata.Artist;
            public string Creator => string.IsNullOrWhiteSpace(Beatmap.Metadata.Author.Username) ? "Unknown Mapper" : Beatmap.Metadata.Author.Username;
            public string DifficultyName => string.IsNullOrWhiteSpace(Beatmap.DifficultyName) ? "Normal" : Beatmap.DifficultyName;
            public string Source => Beatmap.Metadata.Source ?? string.Empty;
            public string Tags => Beatmap.Metadata.Tags ?? string.Empty;
        }

        private partial class ImportedPanelBackgroundSprite : Sprite
        {
            private readonly BeatmapManager beatmapManager;
            private readonly BeatmapInfo beatmapInfo;

            public ImportedPanelBackgroundSprite(BeatmapManager beatmapManager, BeatmapInfo beatmapInfo)
            {
                this.beatmapManager = beatmapManager;
                this.beatmapInfo = beatmapInfo;

                RelativeSizeAxes = Axes.Both;
                FillMode = FillMode.Fill;
                Anchor = Anchor.Centre;
                Origin = Anchor.Centre;
                Alpha = 0;
            }

            [BackgroundDependencyLoader]
            private void load()
            {
                Texture = beatmapManager.GetWorkingBeatmap(beatmapInfo).GetPanelBackground();
            }

            protected override void LoadComplete()
            {
                base.LoadComplete();

                if (Texture != null)
                    this.FadeIn(220, Easing.OutQuint);
            }
        }

        private partial class ClickableBackdrop : OsuClickableContainer
        {
            public ClickableBackdrop(Action onClick)
            {
                RelativeSizeAxes = Axes.Both;
                Action = onClick;
                Child = new Box
                {
                    RelativeSizeAxes = Axes.Both,
                    Colour = Color4.Black.Opacity(0.65f),
                };
            }
        }
    }
}
