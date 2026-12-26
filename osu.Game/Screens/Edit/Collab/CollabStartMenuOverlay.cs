// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.Collections.Generic;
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
using osuTK;
using osuTK.Graphics;
using osuTK.Input;

namespace osu.Game.Screens.Edit.Collab
{
    /// <summary>
    /// Start menu shown on osu!colab launch (and reopenable via File -> Start menu...).
    /// Displays recent beatmap history with backgrounds plus quick actions to start a new map,
    /// browse Songs / osu!lazer, import a beatmap, open imported library, or join a collab room.
    /// </summary>
    public partial class CollabStartMenuOverlay : FocusedOverlayContainer
    {
        private readonly Action onStartNewMap;
        private readonly Action<BeatmapInfo> onOpenRecentBeatmap;
        private readonly Action onBrowseSongsFolder;
        private readonly Action onImportBeatmapFile;
        private readonly Action onOpenImportedLibrary;
        private readonly Action<string, string> onJoinRoom;
        private readonly Action onQuit;

        [Resolved]
        private BeatmapManager beatmapManager { get; set; } = null!;

        [Resolved]
        private RealmAccess realm { get; set; } = null!;

        [Resolved]
        private OverlayColourProvider colourProvider { get; set; } = null!;

        [Resolved]
        private OsuColour colours { get; set; } = null!;

        private Container panel = null!;
        private IconButton closeButton = null!;
        private FillFlowContainer historyFlow = null!;
        private SlimEnumDropdown<RecentSortMode> recentSortDropdown = null!;
        private OsuTextBox roomCodeBox = null!;
        private OsuPasswordTextBox roomPasswordBox = null!;
        private bool isMandatory;
        private RecentSortMode currentRecentSort = RecentSortMode.Recent;

        private enum RecentSortMode
        {
            [System.ComponentModel.Description("Recent")]
            Recent,
            [System.ComponentModel.Description("Title")]
            Title,
            [System.ComponentModel.Description("Artist")]
            Artist,
            [System.ComponentModel.Description("Creator")]
            Author,
            [System.ComponentModel.Description("Difficulty (★)")]
            Difficulty,
            [System.ComponentModel.Description("BPM")]
            BPM,
            [System.ComponentModel.Description("Length")]
            Length,
        }

        public void ShowMandatory()
        {
            isMandatory = true;
            if (closeButton != null)
                closeButton.Alpha = 0;
            Show();
        }

        public void ShowDismissible()
        {
            isMandatory = false;
            if (closeButton != null)
                closeButton.Alpha = 1;
            Show();
        }

        private void dismissIfAllowed()
        {
            if (!isMandatory)
                Hide();
        }

        private void completeWithChoice(Action action)
        {
            isMandatory = false;
            Hide();
            action();
        }

        public CollabStartMenuOverlay(
            Action onStartNewMap,
            Action<BeatmapInfo> onOpenRecentBeatmap,
            Action onBrowseSongsFolder,
            Action onImportBeatmapFile,
            Action onOpenImportedLibrary,
            Action<string, string> onJoinRoom,
            Action onQuit)
        {
            this.onStartNewMap = onStartNewMap;
            this.onOpenRecentBeatmap = onOpenRecentBeatmap;
            this.onBrowseSongsFolder = onBrowseSongsFolder;
            this.onImportBeatmapFile = onImportBeatmapFile;
            this.onOpenImportedLibrary = onOpenImportedLibrary;
            this.onJoinRoom = onJoinRoom;
            this.onQuit = onQuit;

            RelativeSizeAxes = Axes.Both;
            Depth = -120;
        }

        protected override bool BlockPositionalInput => State.Value == Visibility.Visible;
        protected override bool BlockNonPositionalInput => State.Value == Visibility.Visible;

        [BackgroundDependencyLoader]
        private void load()
        {
            InternalChildren = new Drawable[]
            {
                new ClickableBackdrop(dismissIfAllowed),
                panel = new Container
                {
                    Anchor = Anchor.Centre,
                    Origin = Anchor.Centre,
                    Size = new Vector2(860, 560),
                    Masking = true,
                    CornerRadius = 12,
                    BorderThickness = 1.5f,
                    BorderColour = colourProvider.Background1,
                    Children = new Drawable[]
                    {
                        new Box
                        {
                            RelativeSizeAxes = Axes.Both,
                            Colour = colourProvider.Background4,
                        },
                        new GridContainer
                        {
                            RelativeSizeAxes = Axes.Both,
                            RowDimensions = new[]
                            {
                                new Dimension(GridSizeMode.Absolute, 68),
                                new Dimension(),
                            },
                            Content = new[]
                            {
                                new Drawable[]
                                {
                                    new Container
                                    {
                                        RelativeSizeAxes = Axes.Both,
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
                                                Padding = new MarginPadding { Left = 22 },
                                                Spacing = new Vector2(0, 2),
                                                Children = new Drawable[]
                                                {
                                                    new OsuSpriteText
                                                    {
                                                        Text = "LazerCollab",
                                                        Font = OsuFont.TorusAlternate.With(size: 24, weight: FontWeight.Bold),
                                                        Colour = colourProvider.Highlight1,
                                                    },
                                                    new OsuSpriteText
                                                    {
                                                        Text = "Collaborative osu!standard Beatmap Editor",
                                                        Font = OsuFont.Default.With(size: 12),
                                                        Colour = colourProvider.Light3,
                                                    },
                                                }
                                            },
                                            closeButton = new IconButton
                                            {
                                                Anchor = Anchor.CentreRight,
                                                Origin = Anchor.CentreRight,
                                                Margin = new MarginPadding { Right = 14 },
                                                Icon = FontAwesome.Solid.Times,
                                                Alpha = isMandatory ? 0 : 1,
                                                Action = dismissIfAllowed,
                                            }
                                        }
                                    }
                                },
                                new Drawable[]
                                {
                                    new GridContainer
                                    {
                                        RelativeSizeAxes = Axes.Both,
                                        ColumnDimensions = new[]
                                        {
                                            new Dimension(GridSizeMode.Absolute, 270),
                                            new Dimension(),
                                        },
                                        Content = new[]
                                        {
                                            new Drawable[]
                                            {
                                                new Container
                                                {
                                                    RelativeSizeAxes = Axes.Both,
                                                    Children = new Drawable[]
                                                    {
                                                        new Box
                                                        {
                                                            RelativeSizeAxes = Axes.Both,
                                                            Colour = colourProvider.Background5,
                                                        },
                                                        new FillFlowContainer
                                                        {
                                                            RelativeSizeAxes = Axes.X,
                                                            AutoSizeAxes = Axes.Y,
                                                            Direction = FillDirection.Vertical,
                                                            Padding = new MarginPadding(18),
                                                            Spacing = new Vector2(0, 10),
                                                            Children = new Drawable[]
                                                            {
                                                                new OsuSpriteText
                                                                {
                                                                    Text = "START",
                                                                    Font = OsuFont.Default.With(size: 11, weight: FontWeight.Bold),
                                                                    Colour = colourProvider.Light3,
                                                                },
                                                                new RoundedButton
                                                                {
                                                                    RelativeSizeAxes = Axes.X,
                                                                    Width = 1,
                                                                    Height = 38,
                                                                    Text = "Start New Beatmap",
                                                                    BackgroundColour = colourProvider.Colour3,
                                                                    Action = () => completeWithChoice(onStartNewMap),
                                                                },
                                                                new RoundedButton
                                                                {
                                                                    RelativeSizeAxes = Axes.X,
                                                                    Width = 1,
                                                                    Height = 36,
                                                                    Text = "Browse Songs / osu!lazer...",
                                                                    BackgroundColour = colourProvider.Background2,
                                                                    Action = () => completeWithChoice(onBrowseSongsFolder),
                                                                },
                                                                new RoundedButton
                                                                {
                                                                    RelativeSizeAxes = Axes.X,
                                                                    Width = 1,
                                                                    Height = 36,
                                                                    Text = "Import Beatmap (.osz / .osu)...",
                                                                    BackgroundColour = colourProvider.Background2,
                                                                    Action = () => completeWithChoice(onImportBeatmapFile),
                                                                },
                                                                new RoundedButton
                                                                {
                                                                    RelativeSizeAxes = Axes.X,
                                                                    Width = 1,
                                                                    Height = 36,
                                                                    Text = "Open Imported Library...",
                                                                    BackgroundColour = colourProvider.Background2,
                                                                    Action = () => completeWithChoice(onOpenImportedLibrary),
                                                                },
                                                                new Box
                                                                {
                                                                    RelativeSizeAxes = Axes.X,
                                                                    Height = 1,
                                                                    Margin = new MarginPadding { Vertical = 6 },
                                                                    Colour = colourProvider.Background2,
                                                                },
                                                                new OsuSpriteText
                                                                {
                                                                    Text = "JOIN COLLAB ROOM",
                                                                    Font = OsuFont.Default.With(size: 11, weight: FontWeight.Bold),
                                                                    Colour = colourProvider.Light3,
                                                                },
                                                                roomCodeBox = new OsuTextBox
                                                                {
                                                                    RelativeSizeAxes = Axes.X,
                                                                    Width = 1,
                                                                    Height = 32,
                                                                    PlaceholderText = "Room code (e.g. LC-7K4M-9X2P)",
                                                                    CommitOnFocusLost = false,
                                                                },
                                                                roomPasswordBox = new OsuPasswordTextBox
                                                                {
                                                                    RelativeSizeAxes = Axes.X,
                                                                    Width = 1,
                                                                    Height = 32,
                                                                    PlaceholderText = "Password (optional)",
                                                                    CommitOnFocusLost = false,
                                                                },
                                                                new RoundedButton
                                                                {
                                                                    RelativeSizeAxes = Axes.X,
                                                                    Width = 1,
                                                                    Height = 34,
                                                                    Text = "Join Room",
                                                                    BackgroundColour = colourProvider.Colour3,
                                                                    Action = submitJoinRoom,
                                                                },
                                                            }
                                                        },
                                                        new Container
                                                        {
                                                            Anchor = Anchor.BottomLeft,
                                                            Origin = Anchor.BottomLeft,
                                                            RelativeSizeAxes = Axes.X,
                                                            AutoSizeAxes = Axes.Y,
                                                            Padding = new MarginPadding(18),
                                                            Child = new RoundedButton
                                                            {
                                                                RelativeSizeAxes = Axes.X,
                                                                Width = 1,
                                                                Height = 34,
                                                                Text = "Quit LazerCollab",
                                                                BackgroundColour = new Color4(175, 52, 62, 255),
                                                                Action = () => onQuit(),
                                                            }
                                                        }
                                                    }
                                                },
                                                new Container
                                                {
                                                    RelativeSizeAxes = Axes.Both,
                                                    Padding = new MarginPadding(18),
                                                    Children = new Drawable[]
                                                    {
                                                        new Container
                                                        {
                                                            RelativeSizeAxes = Axes.Both,
                                                            Padding = new MarginPadding { Top = 34 },
                                                            Child = new OsuScrollContainer
                                                            {
                                                                RelativeSizeAxes = Axes.Both,
                                                                Child = historyFlow = new FillFlowContainer
                                                                {
                                                                    RelativeSizeAxes = Axes.X,
                                                                    AutoSizeAxes = Axes.Y,
                                                                    Direction = FillDirection.Vertical,
                                                                    Spacing = new Vector2(0, 8),
                                                                }
                                                            }
                                                        },
                                                        new Container
                                                        {
                                                            RelativeSizeAxes = Axes.X,
                                                            AutoSizeAxes = Axes.Y,
                                                            Depth = -50,
                                                            Children = new Drawable[]
                                                            {
                                                                new OsuSpriteText
                                                                {
                                                                    Anchor = Anchor.CentreLeft,
                                                                    Origin = Anchor.CentreLeft,
                                                                    Text = "RECENT BEATMAPS",
                                                                    Font = OsuFont.Default.With(size: 12, weight: FontWeight.Bold),
                                                                    Colour = colourProvider.Light2,
                                                                },
                                                                recentSortDropdown = new SlimEnumDropdown<RecentSortMode>
                                                                {
                                                                    Anchor = Anchor.TopRight,
                                                                    Origin = Anchor.TopRight,
                                                                    Width = 148,
                                                                    Current = { Value = RecentSortMode.Recent },
                                                                }
                                                            }
                                                        }
                                                    }
                                                }
                                            }
                                        }
                                    }
                                }
                            }
                        }
                    }
                }
            };

            roomCodeBox.OnCommit += (_, _) => submitJoinRoom();
            roomPasswordBox.OnCommit += (_, _) => submitJoinRoom();
            recentSortDropdown.Current.BindValueChanged(e =>
            {
                currentRecentSort = e.NewValue;
                refreshHistory();
            });
        }

        private void submitJoinRoom()
        {
            string code = (roomCodeBox.Text ?? string.Empty).Trim();
            if (string.IsNullOrEmpty(code))
                return;

            string pw = roomPasswordBox.Text ?? string.Empty;
            completeWithChoice(() => onJoinRoom(code, pw));
        }

        protected override void PopIn()
        {
            if (closeButton != null)
                closeButton.Alpha = isMandatory ? 0 : 1;
            this.FadeIn(160, Easing.OutQuint);
            panel.ScaleTo(0.96f).ScaleTo(1f, 200, Easing.OutQuint);
            refreshHistory();
        }

        protected override void PopOut()
        {
            this.FadeOut(140, Easing.OutQuint);
        }

        protected override bool OnKeyDown(KeyDownEvent e)
        {
            if (e.Key == Key.Escape)
            {
                if (isMandatory)
                    onQuit();
                else
                    Hide();
                return true;
            }

            return base.OnKeyDown(e);
        }

        private void refreshHistory()
        {
            historyFlow.Clear();

            List<CollabLocalFiles.ResolvedRecentMap> recent = CollabLocalFiles.LoadRecentMaps(realm);

            recent.Sort((a, b) => currentRecentSort switch
            {
                RecentSortMode.Title => string.Compare(a.Beatmap.Metadata.Title, b.Beatmap.Metadata.Title, StringComparison.OrdinalIgnoreCase),
                RecentSortMode.Artist => string.Compare(a.Beatmap.Metadata.Artist, b.Beatmap.Metadata.Artist, StringComparison.OrdinalIgnoreCase),
                RecentSortMode.Author => string.Compare(a.Beatmap.Metadata.Author.Username, b.Beatmap.Metadata.Author.Username, StringComparison.OrdinalIgnoreCase),
                RecentSortMode.Difficulty => b.Beatmap.StarRating.CompareTo(a.Beatmap.StarRating),
                RecentSortMode.BPM => b.Beatmap.BPM.CompareTo(a.Beatmap.BPM),
                RecentSortMode.Length => b.Beatmap.Length.CompareTo(a.Beatmap.Length),
                _ => b.LastOpenedUtc.CompareTo(a.LastOpenedUtc),
            });

            if (recent.Count == 0)
            {
                historyFlow.Add(new OsuSpriteText
                {
                    Text = "No recent beatmaps yet. Start a new beatmap, browse your Songs / osu!lazer folder, or import a .osz file.",
                    Font = OsuFont.Default.With(size: 13),
                    Colour = colourProvider.Light4,
                    Padding = new MarginPadding { Top = 8 },
                });
                return;
            }

            foreach (var entry in recent)
            {
                var captured = entry.Beatmap;
                string title = string.IsNullOrWhiteSpace(captured.Metadata.Title) ? "Untitled" : captured.Metadata.Title;
                string artist = string.IsNullOrWhiteSpace(captured.Metadata.Artist) ? "Unknown Artist" : captured.Metadata.Artist;
                string diff = string.IsNullOrWhiteSpace(captured.DifficultyName) ? "Normal" : captured.DifficultyName;
                string timeAgo = formatRelativeTime(entry.LastOpenedUtc);
                string tag = entry.WasTransferred ? "  •  Collab" : string.Empty;
                var d = captured.Difficulty;
                string attrs = CollabBeatmapUiHelpers.FormatAttributes(d.CircleSize, d.ApproachRate, d.OverallDifficulty, d.DrainRate, captured.BPM, captured.Length);

                historyFlow.Add(new OsuClickableContainer
                {
                    RelativeSizeAxes = Axes.X,
                    Height = 80,
                    Masking = true,
                    CornerRadius = 8,
                    Action = () => completeWithChoice(() => onOpenRecentBeatmap(captured)),
                    Children = new Drawable[]
                    {
                        new Box
                        {
                            RelativeSizeAxes = Axes.Both,
                            Colour = colourProvider.Background5,
                        },
                        new DelayedLoadWrapper(
                            () => new RecentPanelBackgroundSprite(beatmapManager, captured),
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
                            Padding = new MarginPadding { Horizontal = 14, Vertical = 9 },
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
                                        CollabBeatmapUiHelpers.CreateStarBadge(captured.StarRating, colours, height: 19, fontSize: 10),
                                        new TruncatingSpriteText
                                        {
                                            Anchor = Anchor.CentreLeft,
                                            Origin = Anchor.CentreLeft,
                                            Text = title,
                                            Font = OsuFont.Default.With(size: 14, weight: FontWeight.Bold),
                                            Colour = colourProvider.Content1,
                                            MaxWidth = 440,
                                        }
                                    }
                                },
                                new TruncatingSpriteText
                                {
                                    Text = $"{artist}  •  [{diff}]  •  {timeAgo}{tag}",
                                    Font = OsuFont.Default.With(size: 11),
                                    Colour = colourProvider.Highlight1,
                                    RelativeSizeAxes = Axes.X,
                                },
                                new OsuSpriteText
                                {
                                    Text = attrs,
                                    Font = OsuFont.Default.With(size: 10.5f, fixedWidth: true),
                                    Colour = colourProvider.Light2,
                                }
                            }
                        }
                    }
                });
            }
        }

        private static string formatRelativeTime(DateTimeOffset utcTime)
        {
            if (utcTime == default)
                return "Saved locally";

            var delta = DateTimeOffset.UtcNow - utcTime;
            if (delta.TotalMinutes < 1)
                return "Just now";
            if (delta.TotalMinutes < 60)
                return $"{(int)delta.TotalMinutes}m ago";
            if (delta.TotalHours < 24)
                return $"{(int)delta.TotalHours}h ago";
            if (delta.TotalDays < 7)
                return $"{(int)delta.TotalDays}d ago";

            return utcTime.ToLocalTime().ToString("MMM d, yyyy");
        }

        private partial class RecentPanelBackgroundSprite : Sprite
        {
            private readonly BeatmapManager beatmapManager;
            private readonly BeatmapInfo beatmapInfo;

            public RecentPanelBackgroundSprite(BeatmapManager beatmapManager, BeatmapInfo beatmapInfo)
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
                    Colour = Color4.Black.Opacity(0.72f),
                };
            }
        }
    }
}
