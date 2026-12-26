// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.Linq;
using osu.Framework.Allocation;
using osu.Framework.Bindables;
using osu.Framework.Extensions;
using osu.Framework.Extensions.Color4Extensions;
using osu.Framework.Graphics;
using osu.Framework.Graphics.Containers;
using osu.Framework.Graphics.Cursor;
using osu.Framework.Graphics.Shapes;
using osu.Framework.Graphics.Sprites;
using osu.Framework.Graphics.UserInterface;
using osu.Framework.Platform;
using osu.Game.Extensions;
using osu.Game.Graphics;
using osu.Game.Graphics.Containers;
using osu.Game.Graphics.Sprites;
using osu.Game.Graphics.UserInterface;
using osu.Game.Graphics.UserInterfaceV2;
using osu.Game.Overlays;
using osuTK;
using osuTK.Graphics;

namespace osu.Game.Screens.Edit.Collab
{
    /// <summary>
    /// Native osu!lazer Aquamarine top-bar collaborator avatar stack and Collab popover trigger.
    /// </summary>
    public partial class CollabToolbarControl : CompositeDrawable, IHasPopover
    {
        [Resolved]
        private CollabSessionController collab { get; set; } = null!;

        [Resolved]
        private OverlayColourProvider colourProvider { get; set; } = null!;

        private FillFlowContainer avatarFlow = null!;
        private Box mainButtonBg = null!;
        private OsuSpriteText statusBadge = null!;

        public CollabToolbarControl()
        {
            AutoSizeAxes = Axes.X;
            RelativeSizeAxes = Axes.Y;
        }

        [BackgroundDependencyLoader]
        private void load()
        {
            InternalChild = new FillFlowContainer
            {
                AutoSizeAxes = Axes.X,
                RelativeSizeAxes = Axes.Y,
                Direction = FillDirection.Horizontal,
                Spacing = new Vector2(6, 0),
                Padding = new MarginPadding { Horizontal = 8, Vertical = 5 },
                Children = new Drawable[]
                {
                    avatarFlow = new FillFlowContainer
                    {
                        AutoSizeAxes = Axes.Both,
                        Anchor = Anchor.CentreLeft,
                        Origin = Anchor.CentreLeft,
                        Direction = FillDirection.Horizontal,
                        Spacing = new Vector2(-5, 0),
                    },
                    new OsuClickableContainer
                    {
                        Height = 28,
                        Width = 104,
                        Anchor = Anchor.CentreLeft,
                        Origin = Anchor.CentreLeft,
                        Masking = true,
                        CornerRadius = 6,
                        Action = this.ShowPopover,
                        Children = new Drawable[]
                        {
                            mainButtonBg = new Box
                            {
                                RelativeSizeAxes = Axes.Both,
                                Colour = colourProvider.Highlight1,
                            },
                            statusBadge = new OsuSpriteText
                            {
                                Anchor = Anchor.Centre,
                                Origin = Anchor.Centre,
                                Text = "Collab",
                                Font = OsuFont.TorusAlternate.With(size: 13, weight: FontWeight.Bold),
                                Colour = colourProvider.Background6,
                            }
                        }
                    }
                }
            };
        }

        protected override void LoadComplete()
        {
            base.LoadComplete();
            collab.StateChanged += refreshUi;
            refreshUi();
        }

        private void refreshUi() => Schedule(() =>
        {
            avatarFlow.Clear();

            // Self avatar
            avatarFlow.Add(new AvatarDot(collab.LocalName, CollabColors.Parse(collab.LocalColorHex), false, this.ShowPopover));

            var peers = collab.GetRemotePeers();
            foreach (var peer in peers.Take(4))
            {
                string cid = peer.ClientId;
                bool isFollowing = string.Equals(collab.FollowingClientId, cid, StringComparison.Ordinal);
                avatarFlow.Add(new AvatarDot(peer.Name, CollabColors.Parse(peer.ColorHex), isFollowing, () => collab.SetFollowing(cid)));
            }

            switch (collab.Status)
            {
                case CollabConnectionStatus.Hosting:
                case CollabConnectionStatus.Connected:
                    statusBadge.Text = $"Live ({peers.Count + 1})";
                    mainButtonBg.Colour = colourProvider.Highlight1;
                    break;

                case CollabConnectionStatus.Connecting:
                    statusBadge.Text = "Joining...";
                    mainButtonBg.Colour = new Color4(255, 217, 102, 255);
                    break;

                default:
                    statusBadge.Text = "Collab";
                    mainButtonBg.Colour = colourProvider.Highlight1;
                    break;
            }
        });

        public Popover GetPopover() => new CollabPopover(collab);

        protected override void Dispose(bool isDisposing)
        {
            if (collab != null)
                collab.StateChanged -= refreshUi;

            base.Dispose(isDisposing);
        }

        private partial class AvatarDot : OsuClickableContainer
        {
            public AvatarDot(string name, Color4 colour, bool highlighted, Action onClick)
            {
                Size = new Vector2(26);
                Anchor = Anchor.CentreLeft;
                Origin = Anchor.CentreLeft;
                Masking = true;
                CornerRadius = 13;
                BorderThickness = highlighted ? 2.5f : 2f;
                BorderColour = highlighted ? Color4.White : new Color4(34, 42, 40, 255);
                Action = onClick;

                string initials = string.Join("", name.Split(' ', StringSplitOptions.RemoveEmptyEntries).Take(2).Select(p => char.ToUpperInvariant(p[0])));
                if (string.IsNullOrEmpty(initials))
                    initials = "?";

                Children = new Drawable[]
                {
                    new Box
                    {
                        RelativeSizeAxes = Axes.Both,
                        Colour = colour,
                    },
                    new OsuSpriteText
                    {
                        Anchor = Anchor.Centre,
                        Origin = Anchor.Centre,
                        Text = initials,
                        Font = OsuFont.Default.With(size: 10, weight: FontWeight.Bold),
                        Colour = new Color4(23, 28, 26, 255),
                    }
                };
            }
        }
    }

    public partial class CollabPopover : OsuPopover
    {
        private readonly CollabSessionController collab;

        [Resolved]
        private OverlayColourProvider colourProvider { get; set; } = null!;

        [Resolved(canBeNull: true)]
        private Clipboard? clipboard { get; set; }

        private OsuTextBox nameBox = null!;
        private ToggleablePasswordBox hostPasswordBox = null!;
        private IconButton hostPasswordEyeBtn = null!;
        private RoundedButton updatePasswordBtn = null!;
        private OsuTextBox joinUrlBox = null!;
        private ToggleablePasswordBox joinPasswordBox = null!;
        private IconButton joinPasswordEyeBtn = null!;
        private OsuTextBox relayServerBox = null!;
        private OsuSpriteText relayServerToggleLabel = null!;
        private FillFlowContainer relayServerPanel = null!;
        private bool relayServerOpen;
        private OsuSpriteText statusLabel = null!;
        private OsuSpriteText roomUrlLabel = null!;
        private FillFlowContainer collaboratorsSection = null!;
        private FillFlowContainer peersFlow = null!;
        private OsuButton createRoomBtn = null!;
        private OsuButton copyBtn = null!;
        private OsuButton joinBtn = null!;
        private OsuButton disconnectBtn = null!;
        private Box activeColorDot = null!;
        private OsuSpriteText activeColorHexLabel = null!;
        private Container colourPickerWrapper = null!;
        private OsuColourPicker colourPicker = null!;
        private bool colourPickerOpen;
        private bool suppressPickerSync;

        public CollabPopover(CollabSessionController collab)
        {
            this.collab = collab;
        }

        [BackgroundDependencyLoader]
        private void load()
        {
            // Color picker row (no preset swatches — uses random color until a custom color is chosen)
            var colorControls = new FillFlowContainer
            {
                RelativeSizeAxes = Axes.X,
                AutoSizeAxes = Axes.Y,
                Direction = FillDirection.Horizontal,
                Spacing = new Vector2(8, 0),
                Children = new Drawable[]
                {
                    new OsuClickableContainer
                    {
                        AutoSizeAxes = Axes.X,
                        Height = 28,
                        Masking = true,
                        CornerRadius = 14,
                        BorderThickness = 1.5f,
                        BorderColour = colourProvider.Highlight1.Opacity(0.8f),
                        Action = toggleColourPicker,
                        Children = new Drawable[]
                        {
                            new Box
                            {
                                RelativeSizeAxes = Axes.Both,
                                Colour = colourProvider.Background5,
                            },
                            new FillFlowContainer
                            {
                                AutoSizeAxes = Axes.Both,
                                Anchor = Anchor.Centre,
                                Origin = Anchor.Centre,
                                Direction = FillDirection.Horizontal,
                                Spacing = new Vector2(6, 0),
                                Padding = new MarginPadding { Horizontal = 10 },
                                Children = new Drawable[]
                                {
                                    new CircularContainer
                                    {
                                        Size = new Vector2(14),
                                        Anchor = Anchor.CentreLeft,
                                        Origin = Anchor.CentreLeft,
                                        Masking = true,
                                        Child = activeColorDot = new Box
                                        {
                                            RelativeSizeAxes = Axes.Both,
                                            Colour = CollabColors.Parse(collab.LocalColorHex),
                                        }
                                    },
                                    activeColorHexLabel = new OsuSpriteText
                                    {
                                        Anchor = Anchor.CentreLeft,
                                        Origin = Anchor.CentreLeft,
                                        Text = formatColorLabel(),
                                        Font = OsuFont.Default.With(size: 12, weight: FontWeight.Bold, fixedWidth: true),
                                        Colour = colourProvider.Content1,
                                    }
                                }
                            }
                        }
                    },
                    new OsuClickableContainer
                    {
                        AutoSizeAxes = Axes.X,
                        Height = 28,
                        Masking = true,
                        CornerRadius = 14,
                        Action = resetToRandomColor,
                        Children = new Drawable[]
                        {
                            new Box
                            {
                                RelativeSizeAxes = Axes.Both,
                                Colour = colourProvider.Background2,
                            },
                            new OsuSpriteText
                            {
                                Anchor = Anchor.Centre,
                                Origin = Anchor.Centre,
                                Margin = new MarginPadding { Horizontal = 10 },
                                Text = "Random",
                                Font = OsuFont.Default.With(size: 12, weight: FontWeight.SemiBold),
                                Colour = colourProvider.Content1,
                            }
                        }
                    }
                }
            };

            var mainColumn = new FillFlowContainer
            {
                Width = 410,
                AutoSizeAxes = Axes.Y,
                Direction = FillDirection.Vertical,
                Spacing = new Vector2(0, 10),
                Children = new Drawable[]
                {
                    new OsuSpriteText
                    {
                        Text = "LazerCollab",
                        Font = OsuFont.TorusAlternate.With(size: 18, weight: FontWeight.Bold),
                        Colour = colourProvider.Highlight1,
                    },
                    statusLabel = new OsuSpriteText
                    {
                        Font = OsuFont.Default.With(size: 13),
                        Colour = colourProvider.Light1,
                    },
                    roomUrlLabel = new TruncatingSpriteText
                    {
                        RelativeSizeAxes = Axes.X,
                        Width = 1,
                        Font = OsuFont.Default.With(size: 12, fixedWidth: true),
                        Colour = new Color4(255, 217, 102, 255),
                    },
                    new FillFlowContainer
                    {
                        RelativeSizeAxes = Axes.X,
                        AutoSizeAxes = Axes.Y,
                        Direction = FillDirection.Horizontal,
                        Spacing = new Vector2(6, 0),
                        Children = new Drawable[]
                        {
                            hostPasswordBox = new ToggleablePasswordBox
                            {
                                Width = 372,
                                Height = 32,
                                Text = collab.IsHost ? collab.RoomPassword : string.Empty,
                                PlaceholderText = "Room password (optional)",
                                CommitOnFocusLost = false,
                            },
                            hostPasswordEyeBtn = new IconButton
                            {
                                Size = new Vector2(32),
                                Anchor = Anchor.CentreLeft,
                                Origin = Anchor.CentreLeft,
                                Icon = FontAwesome.Solid.Eye,
                                Action = () =>
                                {
                                    hostPasswordBox.ShowPassword = !hostPasswordBox.ShowPassword;
                                    hostPasswordEyeBtn.Icon = hostPasswordBox.ShowPassword ? FontAwesome.Solid.EyeSlash : FontAwesome.Solid.Eye;
                                },
                            },
                            updatePasswordBtn = new RoundedButton
                            {
                                Text = "Set",
                                Width = 54,
                                Height = 32,
                                Alpha = 0,
                                BackgroundColour = colourProvider.Colour3,
                                Action = () => collab.UpdateRoomPassword(hostPasswordBox.Text),
                            },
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
                            createRoomBtn = new RoundedButton
                            {
                                Text = "Create Room",
                                Width = 201,
                                Height = 34,
                                BackgroundColour = colourProvider.Colour3,
                                Action = () => collab.HostRoom(hostPasswordBox.Text),
                            },
                            copyBtn = new RoundedButton
                            {
                                Text = "Copy Code",
                                Width = 201,
                                Height = 34,
                                BackgroundColour = colourProvider.Background2,
                                Action = () =>
                                {
                                    if (!string.IsNullOrEmpty(collab.RoomCode))
                                    {
                                        clipboard?.SetText(collab.RoomCode);
                                        copyBtn.Text = "Copied!";
                                        Scheduler.AddDelayed(() => copyBtn.Text = "Copy Code", 1400);
                                    }
                                },
                            },
                        }
                    },
                    new OsuSpriteText
                    {
                        Text = "Join room",
                        Font = OsuFont.Default.With(size: 12, weight: FontWeight.SemiBold),
                        Colour = colourProvider.Light3,
                    },
                    new FillFlowContainer
                    {
                        RelativeSizeAxes = Axes.X,
                        AutoSizeAxes = Axes.Y,
                        Direction = FillDirection.Horizontal,
                        Spacing = new Vector2(8, 0),
                        Children = new Drawable[]
                        {
                            joinUrlBox = new OsuTextBox
                            {
                                Width = 326,
                                Height = 34,
                                PlaceholderText = "LC-7K4M-9X2P",
                                CommitOnFocusLost = false,
                            },
                            joinBtn = new RoundedButton
                            {
                                Text = "Join",
                                Width = 76,
                                Height = 34,
                                BackgroundColour = colourProvider.Colour3,
                                Action = () => collab.JoinRoom(joinUrlBox.Text, joinPasswordBox.Text),
                            }
                        }
                    },
                    new FillFlowContainer
                    {
                        RelativeSizeAxes = Axes.X,
                        AutoSizeAxes = Axes.Y,
                        Direction = FillDirection.Horizontal,
                        Spacing = new Vector2(6, 0),
                        Children = new Drawable[]
                        {
                            joinPasswordBox = new ToggleablePasswordBox
                            {
                                Width = 372,
                                Height = 32,
                                PlaceholderText = "Password (optional)",
                                CommitOnFocusLost = false,
                            },
                            joinPasswordEyeBtn = new IconButton
                            {
                                Size = new Vector2(32),
                                Anchor = Anchor.CentreLeft,
                                Origin = Anchor.CentreLeft,
                                Icon = FontAwesome.Solid.Eye,
                                Action = () =>
                                {
                                    joinPasswordBox.ShowPassword = !joinPasswordBox.ShowPassword;
                                    joinPasswordEyeBtn.Icon = joinPasswordBox.ShowPassword ? FontAwesome.Solid.EyeSlash : FontAwesome.Solid.Eye;
                                },
                            },
                        }
                    },
                    new OsuSpriteText
                    {
                        Text = "Profile",
                        Font = OsuFont.Default.With(size: 12, weight: FontWeight.SemiBold),
                        Colour = colourProvider.Light3,
                    },
                    nameBox = new OsuTextBox
                    {
                        RelativeSizeAxes = Axes.X,
                        Width = 1,
                        Height = 34,
                        Text = collab.LocalName,
                        CommitOnFocusLost = true,
                    },
                    colorControls,
                    new OsuClickableContainer
                    {
                        AutoSizeAxes = Axes.Both,
                        Action = toggleRelayServerPanel,
                        Child = relayServerToggleLabel = new OsuSpriteText
                        {
                            Text = $"Relay server: {collab.ActiveRelayDisplayHost} (change)",
                            Font = OsuFont.Default.With(size: 11, weight: FontWeight.SemiBold),
                            Colour = colourProvider.Light3,
                        }
                    },
                    relayServerPanel = new FillFlowContainer
                    {
                        RelativeSizeAxes = Axes.X,
                        AutoSizeAxes = Axes.Y,
                        Direction = FillDirection.Vertical,
                        Spacing = new Vector2(0, 6),
                        Alpha = 0,
                        Children = new Drawable[]
                        {
                            relayServerBox = new OsuTextBox
                            {
                                RelativeSizeAxes = Axes.X,
                                Width = 1,
                                Height = 30,
                                Text = collab.ActiveRelayBaseUrl,
                                PlaceholderText = CollabSessionController.DefaultRelayBaseUrl,
                                CommitOnFocusLost = false,
                            },
                            new FillFlowContainer
                            {
                                RelativeSizeAxes = Axes.X,
                                AutoSizeAxes = Axes.Y,
                                Direction = FillDirection.Horizontal,
                                Spacing = new Vector2(6, 0),
                                Children = new Drawable[]
                                {
                                    new RoundedButton
                                    {
                                        Text = "Use Server",
                                        Width = 104,
                                        Height = 26,
                                        BackgroundColour = colourProvider.Colour3,
                                        Action = applyRelayServer,
                                    },
                                    new RoundedButton
                                    {
                                        Text = "Reset Default",
                                        Width = 114,
                                        Height = 26,
                                        BackgroundColour = colourProvider.Background2,
                                        Action = () =>
                                        {
                                            collab.SetRelayServer(null);
                                            relayServerBox.Text = collab.ActiveRelayBaseUrl;
                                            toggleRelayServerPanel();
                                        },
                                    }
                                }
                            }
                        }
                    },
                    collaboratorsSection = new FillFlowContainer
                    {
                        RelativeSizeAxes = Axes.X,
                        AutoSizeAxes = Axes.Y,
                        Direction = FillDirection.Vertical,
                        Spacing = new Vector2(0, 6),
                        Alpha = 0,
                        Children = new Drawable[]
                        {
                            new OsuSpriteText
                            {
                                Text = "Collaborators",
                                Font = OsuFont.Default.With(size: 12, weight: FontWeight.SemiBold),
                                Colour = colourProvider.Light3,
                            },
                            peersFlow = new FillFlowContainer
                            {
                                RelativeSizeAxes = Axes.X,
                                AutoSizeAxes = Axes.Y,
                                Direction = FillDirection.Vertical,
                                Spacing = new Vector2(0, 4),
                            },
                        }
                    },
                    disconnectBtn = new RoundedButton
                    {
                        Text = "Disconnect",
                        RelativeSizeAxes = Axes.X,
                        Width = 1,
                        Height = 32,
                        BackgroundColour = new Color4(190, 55, 65, 255),
                        Action = () => collab.Disconnect(),
                    }
                }
            };

            colourPicker = new OsuColourPicker
            {
                Anchor = Anchor.TopCentre,
                Origin = Anchor.TopCentre,
            };

            try
            {
                colourPicker.Current.Value = Colour4.FromHex(collab.LocalColorHex);
            }
            catch
            {
                colourPicker.Current.Value = Colour4.FromHex("#66ffcc");
            }

            colourPickerWrapper = new Container
            {
                AutoSizeAxes = Axes.Y,
                Width = 0,
                Alpha = 0,
                Masking = true,
                Child = new FillFlowContainer
                {
                    Width = 300,
                    AutoSizeAxes = Axes.Y,
                    Direction = FillDirection.Vertical,
                    Padding = new MarginPadding { Left = 12 },
                    Spacing = new Vector2(0, 6),
                    Children = new Drawable[]
                    {
                        new OsuSpriteText
                        {
                            Text = "Custom Accent Color",
                            Font = OsuFont.TorusAlternate.With(size: 14, weight: FontWeight.Bold),
                            Colour = colourProvider.Highlight1,
                        },
                        colourPicker,
                    }
                }
            };

            Child = new FillFlowContainer
            {
                AutoSizeAxes = Axes.Both,
                Direction = FillDirection.Horizontal,
                Children = new Drawable[]
                {
                    mainColumn,
                    colourPickerWrapper,
                }
            };

            colourPicker.Current.BindValueChanged(e =>
            {
                if (suppressPickerSync)
                    return;

                string hex = e.NewValue.ToHex();
                if (!hex.StartsWith('#'))
                    hex = "#" + hex;
                if (hex.Length > 7)
                    hex = hex[..7];

                collab.SetProfile(nameBox.Text, hex);
                activeColorDot.Colour = CollabColors.Parse(hex);
                activeColorHexLabel.Text = formatColorLabel();
            });

            nameBox.OnCommit += (tb, _) => collab.SetName(tb.Text);
            hostPasswordBox.OnCommit += (_, _) =>
            {
                if (collab.IsHost)
                    collab.UpdateRoomPassword(hostPasswordBox.Text);
                else
                    collab.HostRoom(hostPasswordBox.Text);
            };
            joinUrlBox.OnCommit += (_, _) => collab.JoinRoom(joinUrlBox.Text, joinPasswordBox.Text);
            joinPasswordBox.OnCommit += (_, _) => collab.JoinRoom(joinUrlBox.Text, joinPasswordBox.Text);
            relayServerBox.OnCommit += (_, _) => applyRelayServer();
        }

        private void toggleRelayServerPanel()
        {
            relayServerOpen = !relayServerOpen;
            relayServerPanel.Alpha = relayServerOpen ? 1 : 0;
            if (relayServerOpen)
                relayServerBox.Text = collab.ActiveRelayBaseUrl;
        }

        private void applyRelayServer()
        {
            collab.SetRelayServer(relayServerBox.Text);
            relayServerBox.Text = collab.ActiveRelayBaseUrl;
            relayServerOpen = false;
            relayServerPanel.Alpha = 0;
        }

        private string formatColorLabel()
            => collab.HasCustomColor
                ? $"Color ({collab.LocalColorHex.ToUpperInvariant()})"
                : $"Color ({collab.LocalColorHex.ToUpperInvariant()} • Random)";

        private void resetToRandomColor()
        {
            string randomHex = collab.ResetToRandomColor();
            suppressPickerSync = true;
            try
            {
                colourPicker.Current.Value = Colour4.FromHex(randomHex);
            }
            catch
            {
            }
            finally
            {
                suppressPickerSync = false;
            }

            activeColorDot.Colour = CollabColors.Parse(randomHex);
            activeColorHexLabel.Text = formatColorLabel();
        }

        private void toggleColourPicker()
        {
            colourPickerOpen = !colourPickerOpen;
            if (colourPickerOpen)
            {
                colourPickerWrapper.ResizeWidthTo(312, 220, Easing.OutQuint);
                colourPickerWrapper.FadeIn(180, Easing.OutQuint);
            }
            else
            {
                colourPickerWrapper.ResizeWidthTo(0, 200, Easing.OutQuint);
                colourPickerWrapper.FadeOut(150, Easing.OutQuint);
            }
        }

        protected override void LoadComplete()
        {
            base.LoadComplete();
            collab.StateChanged += refresh;
            refresh();
        }

        private void refresh() => Schedule(() =>
        {
            bool connected = collab.Status == CollabConnectionStatus.Hosting || collab.Status == CollabConnectionStatus.Connected;
            bool busy = connected || collab.Status == CollabConnectionStatus.Connecting;
            bool showStatus = busy || collab.Status == CollabConnectionStatus.Error;
            statusLabel.Text = showStatus ? collab.StatusMessage : string.Empty;
            statusLabel.Alpha = showStatus ? 1 : 0;
            statusLabel.Colour = collab.Status == CollabConnectionStatus.Error
                ? new Color4(255, 115, 125, 255)
                : colourProvider.Light1;
            string lockTag = collab.RoomHasPassword ? "  [Locked]" : string.Empty;
            roomUrlLabel.Text = connected ? $"Room code: {collab.RoomCode}{lockTag}  •  {collab.ActiveRelayDisplayHost}" : string.Empty;
            roomUrlLabel.Alpha = connected ? 1 : 0;
            relayServerToggleLabel.Text = $"Relay server: {collab.ActiveRelayDisplayHost}{(collab.IsUsingCustomRelay ? " [Custom]" : string.Empty)} (change)";
            relayServerBox.ReadOnly = busy;

            createRoomBtn.Enabled.Value = !busy;
            joinBtn.Enabled.Value = !busy;
            copyBtn.Enabled.Value = connected;

            bool canHotChangePassword = connected && collab.IsHost;
            hostPasswordBox.ReadOnly = busy && !canHotChangePassword;
            hostPasswordBox.Width = canHotChangePassword ? 312 : 372;
            hostPasswordBox.PlaceholderText = canHotChangePassword
                ? "New password (leave empty to remove)"
                : "Room password (optional)";
            updatePasswordBtn.Alpha = canHotChangePassword ? 1 : 0;

            joinUrlBox.ReadOnly = busy;
            joinPasswordBox.ReadOnly = busy;
            disconnectBtn.Alpha = busy ? 1 : 0;
            collaboratorsSection.Alpha = connected ? 1 : 0;

            peersFlow.Clear();

            if (!connected)
                return;

            var peers = collab.GetRemotePeers();
            if (peers.Count == 0)
            {
                peersFlow.Add(new OsuSpriteText
                {
                    Text = "Waiting for collaborators...",
                    Font = OsuFont.Default.With(size: 12),
                    Colour = colourProvider.Light4,
                });
            }
            else
            {
                foreach (var peer in peers)
                {
                    string cid = peer.ClientId;
                    bool isFollowing = string.Equals(collab.FollowingClientId, cid, StringComparison.Ordinal);
                    bool canManagePeers = collab.IsHost;

                    var rowButtons = new FillFlowContainer
                    {
                        Anchor = Anchor.CentreRight,
                        Origin = Anchor.CentreRight,
                        Margin = new MarginPadding { Right = 4 },
                        AutoSizeAxes = Axes.Both,
                        Direction = FillDirection.Horizontal,
                        Spacing = new Vector2(4, 0),
                        Children = new Drawable[]
                        {
                            new RoundedButton
                            {
                                Width = 54,
                                Height = 22,
                                Text = isFollowing ? "Stop" : "Follow",
                                BackgroundColour = isFollowing ? colourProvider.Highlight1 : colourProvider.Background2,
                                Action = () => collab.SetFollowing(cid),
                            },
                        }
                    };

                    if (canManagePeers)
                    {
                        rowButtons.Add(new RoundedButton
                        {
                            Width = 48,
                            Height = 22,
                            Text = "Host",
                            BackgroundColour = new Color4(195, 145, 45, 255),
                            Action = () => collab.TransferHost(cid),
                        });
                        rowButtons.Add(new RoundedButton
                        {
                            Width = 44,
                            Height = 22,
                            Text = "Kick",
                            BackgroundColour = new Color4(190, 55, 65, 255),
                            Action = () => collab.KickPeer(cid),
                        });
                    }

                    peersFlow.Add(new Container
                    {
                        RelativeSizeAxes = Axes.X,
                        Height = 32,
                        Masking = true,
                        CornerRadius = 4,
                        Children = new Drawable[]
                        {
                            new Box
                            {
                                RelativeSizeAxes = Axes.Both,
                                Colour = colourProvider.Background5,
                            },
                            new Container
                            {
                                RelativeSizeAxes = Axes.Both,
                                Padding = new MarginPadding { Left = 8, Right = canManagePeers ? 162 : 66 },
                                Child = new FillFlowContainer
                                {
                                    Anchor = Anchor.CentreLeft,
                                    Origin = Anchor.CentreLeft,
                                    RelativeSizeAxes = Axes.X,
                                    AutoSizeAxes = Axes.Y,
                                    Direction = FillDirection.Horizontal,
                                    Spacing = new Vector2(6, 0),
                                    Children = new Drawable[]
                                    {
                                        new Circle
                                        {
                                            Size = new Vector2(10),
                                            Anchor = Anchor.CentreLeft,
                                            Origin = Anchor.CentreLeft,
                                            Colour = CollabColors.Parse(peer.ColorHex),
                                        },
                                        new TruncatingSpriteText
                                        {
                                            Anchor = Anchor.CentreLeft,
                                            Origin = Anchor.CentreLeft,
                                            RelativeSizeAxes = Axes.X,
                                            Width = 0.9f,
                                            Text = $"{peer.Name}{(peer.IsHost ? " [Host]" : string.Empty)} ({peer.CurrentTimeMs.ToEditorFormattedString()}){(peer.HasUnsavedChanges ? " • unsaved" : string.Empty)}",
                                            Font = OsuFont.Default.With(size: 12),
                                            Colour = peer.HasUnsavedChanges ? new Color4(255, 200, 110, 255) : Color4.White,
                                        }
                                    }
                                }
                            },
                            rowButtons,
                        }
                    });
                }
            }
        });

        protected override void Dispose(bool isDisposing)
        {
            if (collab != null)
                collab.StateChanged -= refresh;

            base.Dispose(isDisposing);
        }

        private partial class ToggleablePasswordBox : OsuTextBox
        {
            private bool showPassword;

            public bool ShowPassword
            {
                get => showPassword;
                set
                {
                    if (showPassword == value)
                        return;

                    showPassword = value;
                    string current = Text;
                    Text = string.Empty;
                    Text = current;
                }
            }

            protected override bool AllowUniqueCharacterSamples => showPassword;

            protected override Drawable GetDrawableCharacter(char c)
            {
                if (showPassword)
                    return base.GetDrawableCharacter(c);

                return new FallingDownContainer
                {
                    AutoSizeAxes = Axes.Both,
                    Child = new OsuPasswordTextBox.PasswordMaskChar(FontSize),
                };
            }
        }
    }
}
