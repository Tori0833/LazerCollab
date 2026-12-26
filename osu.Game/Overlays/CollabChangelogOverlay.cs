// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System.Collections.Generic;
using osu.Framework.Allocation;
using osu.Framework.Extensions.Color4Extensions;
using osu.Framework.Graphics;
using osu.Framework.Graphics.Containers;
using osu.Framework.Graphics.Shapes;
using osu.Framework.Graphics.Sprites;
using osu.Framework.Input.Events;
using osu.Game.Graphics;
using osu.Game.Graphics.Containers;
using osu.Game.Graphics.Sprites;
using osu.Game.Graphics.UserInterface;
using osuTK;
using osuTK.Graphics;
using osuTK.Input;

namespace osu.Game.Overlays
{
    /// <summary>
    /// Dedicated osu!colab changelog modal replacing upstream osu!lazer's online changelog overlay.
    /// </summary>
    public partial class CollabChangelogOverlay : FocusedOverlayContainer
    {
        private readonly OverlayColourProvider colourProvider = new OverlayColourProvider(OverlayColourScheme.Aquamarine);

        private Container panel = null!;

        private static readonly List<(string Version, string Title, string[] Notes)> releases = new List<(string, string, string[])>
        {
            (
                "1.4.1",
                "Encrypted WSS Relay via Cloudflare",
                new[]
                {
                    "Switched default relay server to encrypted wss://sangnguyen.tech behind Cloudflare for TLS encryption and DDoS protection.",
                }
            ),
            (
                "1.4.0",
                "Show/Hide Password, Live Password Change & collab! Icon",
                new[]
                {
                    "Added eye toggle buttons to show or hide room passwords when creating or joining rooms.",
                    "Hosts can now hot-change or remove the room password live while hosting without disconnecting collaborators.",
                    "Updated app icon to the pink circle collab! icon.",
                }
            ),
            (
                "1.3.1",
                "Security Hardening Against Modified Clients",
                new[]
                {
                    "Made room host status 100% server-authoritative with secret per-room hostTokens for beatmap-switch reconnects (blocks spoofed host/fromHost/rejoin_host hijacking).",
                    "Upgraded room codes from 4 digits to 8-character cryptographic codes (LC-XXXX-XXXX, 1+ trillion combinations) and added server-side brute-force IP temp bans.",
                    "Added strict server-side presence payload sanitization and client-side .osz archive sanitization (blocks Zip Slip path traversal, zip bombs, and executable files).",
                }
            ),
            (
                "1.3.0",
                "LazerCollab Rebrand, Hardened Relay & Self-Host Server Support",
                new[]
                {
                    "Renamed application, window title, shortcuts, and installer to LazerCollab (unofficial MIT fork of osu!lazer).",
                    "Added configurable Relay Server URL in the Collab popover (supporting ws:// and wss://) so mapping teams can connect to custom or self-hosted relay servers.",
                    "Hardened the relay server with per-IP connection/handshake/room rate limits, global room & peer caps, message rate limiting, header/payload size caps, idle room eviction, and a 256 MB total cached-package memory cap.",
                }
            ),
            (
                "1.2.0",
                "Beatmap Sorting, Collections, Star Ratings & Attributes",
                new[]
                {
                    "Added full osu!lazer sorting (Title, Artist, Creator, Difficulty, BPM, Length, Date Added, Date Ranked, Date Submitted, Last Played, Source) with Asc/Desc toggle across Beatmap Library, Imported Library, and Recent Beatmaps.",
                    "Added automatic collection detection and filtering for both osu!lazer (client.realm BeatmapCollection) and osu!stable (collection.db + osu!.db), with collection badges shown on beatmap cards.",
                    "Added official osu!lazer colored Star Rating badges and full map attributes (CS, AR, OD, HP, BPM, Length) across Beatmap Library (updating live as you hover difficulties), Imported Library, and Start Menu Recent Beatmaps.",
                }
            ),
            (
                "1.1.2",
                "osu!collab Rebrand & Smart Collaborative Undo",
                new[]
                {
                    "Refactored branding, executable, shortcuts, and installer from osu!colab to osu!collab.",
                    "Fixed collaborative Undo duplicating objects when multiple users edit the same slider/note (A -> B -> A -> B Undo now replaces in place without duplicating).",
                    "Fixed Undo recording intermediate drag frames during mouse movement — Undo now records only the final committed edit after releasing left click.",
                }
            ),
            (
                "1.1.1",
                "Strict Startup Start Menu",
                new[]
                {
                    "Closing Open Imported Library, Browse Songs / osu!lazer, or cancelling Windows Explorer import (or a failed room join) from the startup Start Menu now automatically returns you to the Start Menu instead of dropping into a blank editor.",
                }
            ),
            (
                "1.1.0",
                "Essential Settings Restored, Cleaner Collab Panel & No Audio Migration Popup",
                new[]
                {
                    "Restored essential Audio, Graphics, and Input (keybinds/mouse/tablet) sections alongside Editor and Skin in Ctrl+O Settings.",
                    "Disabled upstream osu!lazer date-based version migrations so the 'New audio engine' popup never interrupts the editor or alters your audio offset.",
                    "Cleaned up the Collab popover by hiding the Collaborators section and status clutter when not in a room.",
                    "Removed preset color circles — your accent color is now randomized automatically until you pick a custom color in the color board (with a Random button to re-roll).",
                    "Added a Quit osu!colab button and Esc-to-quit support directly from the Start Menu.",
                }
            ),
            (
                "1.0.13",
                "Custom Color Picker, Mandatory Start Menu & Cleaner Data",
                new[]
                {
                    "Added full 2D HSV color board, hue slider, and hex (#RRGGBB) color picker for your collaborator accent color.",
                    "Saved your collaborator name and custom accent color locally in data/profile.json across restarts.",
                    "Replaced the update notification and version changelog with osu!colab's own changelog.",
                    "Made the startup Start Menu require choosing an option before entering the editor.",
                    "Removed unused osu! files and settings (IMPORTANT READ ME.txt, 91 MB online.db download, and ~95 unused game.ini keys).",
                }
            ),
            (
                "1.0.12",
                "Clean Portable Folder Layout",
                new[]
                {
                    "Reorganized the install directory into clean top-level app/, beatmaps/, data/, and osu!colab.exe.",
                    "Stripped 62 unused satellite locale folders and excluded debug XML/PDB files.",
                    "Added automatic migration and cleanup of legacy root files when updating from older versions.",
                }
            ),
            (
                "1.0.11",
                "Cleaner Notifications",
                new[]
                {
                    "Removed upstream osu!lazer release update checks and unofficial build warning notifications.",
                }
            ),
            (
                "1.0.10",
                "Start Menu, History, Cached Songs & Open in Explorer",
                new[]
                {
                    "Added Start Menu on launch (and via File -> Start menu...) with recent beatmap history and quick room join.",
                    "Added persistent memory + disk caching for Songs / osu!lazer browsing so it no longer rescans on every open.",
                    "Added File -> Open in Explorer and automatic readable .osu working folders for saved and collab-transferred maps.",
                    "Added quit confirmation dialog on Esc / File -> Exit.",
                }
            ),
            (
                "1.0.9",
                "Room Security, Host Transfer, Kick & Scroll Lock",
                new[]
                {
                    "Locked mouse scroll, arrow seek, and timeline scrubbing while following another collaborator.",
                    "Rejected joining non-existent room codes instead of creating empty rooms.",
                    "Added optional room passwords for creating and joining rooms (preserved across beatmap switches).",
                    "Added Transfer Host and Kick buttons for room hosts (plus automatic host promotion if the host leaves).",
                }
            ),
            (
                "1.0.8",
                "One-Click Updates & Visual Upper Timeline",
                new[]
                {
                    "Skipped installer destination and confirmation pages when updating an existing installation.",
                    "Made upper zoomed timeline peer markers purely visual and click-through.",
                }
            ),
            (
                "1.0.7",
                "Live Note Dragging, Above-Bar Labels & Local Undo",
                new[]
                {
                    "Moved collaborator name pills above the bottom timeline cursor; only clicking the name snaps to their timestamp.",
                    "Synced selected hit object movement in real time at 30 Hz while dragging instead of waiting for mouse release.",
                    "Separated Ctrl+Z / Ctrl+Y undo stacks per user so undoing only reverts your own edits.",
                }
            ),
            (
                "1.0.6",
                "osu!lazer Library Reader & Local Storage",
                new[]
                {
                    "Added read-only dynamic client.realm + files/ support for browsing osu!lazer libraries safely alongside osu!stable.",
                    "Kept all osu!colab settings, databases, skins, and logs local inside the install folder.",
                }
            ),
            (
                "1.0.5",
                "Host-Only Saved Beatmap Switching & Joiner Freeze",
                new[]
                {
                    "Restricted beatmap switching to the room host and required all collaborators to save (Ctrl+S) first.",
                    "Added full-screen freeze overlay for joiners while the host selects and transfers a new beatmap.",
                    "Fixed a reconnect race condition that could roll the host back to the previous beatmap.",
                }
            ),
            (
                "1.0.4",
                "Timestamp Proximity, Click-to-Jump & Follower Speed Sync",
                new[]
                {
                    "Scoped remote playfield cursors and selection halos to collaborators near your current timestamp.",
                    "Synced follower playback speed and play/pause state and locked playback controls while following.",
                    "Made collaborator timeline markers clickable to jump to their exact timestamp.",
                }
            ),
            (
                "1.0.3",
                "Accent-Colored Collaborator Timeline Cursors",
                new[]
                {
                    "Added live collaborator timestamp cursors in each user's accent color on both overview and zoomed timelines.",
                }
            ),
            (
                "1.0.2",
                "Full Beatmap Transfer & Exclusive Selection Locking",
                new[]
                {
                    "Added full .osz beatmap package transfer (audio, background, hitsounds, .osu) on join and beatmap switch.",
                    "Added exclusive object selection locking with remote lock halos so collaborators cannot steal selected notes.",
                }
            ),
        };

        public CollabChangelogOverlay()
        {
            RelativeSizeAxes = Axes.Both;
            Depth = -140;
        }

        protected override bool BlockPositionalInput => State.Value == Visibility.Visible;
        protected override bool BlockNonPositionalInput => State.Value == Visibility.Visible;

        [BackgroundDependencyLoader]
        private void load()
        {
            var entriesFlow = new FillFlowContainer
            {
                RelativeSizeAxes = Axes.X,
                AutoSizeAxes = Axes.Y,
                Direction = FillDirection.Vertical,
                Spacing = new Vector2(0, 14),
                Padding = new MarginPadding { Horizontal = 22, Vertical = 18 },
            };

            foreach (var (version, title, notes) in releases)
            {
                var bulletFlow = new FillFlowContainer
                {
                    RelativeSizeAxes = Axes.X,
                    AutoSizeAxes = Axes.Y,
                    Direction = FillDirection.Vertical,
                    Spacing = new Vector2(0, 5),
                };

                foreach (string note in notes)
                {
                    bulletFlow.Add(new OsuTextFlowContainer(t =>
                    {
                        t.Font = OsuFont.Default.With(size: 13);
                        t.Colour = colourProvider.Light2;
                    })
                    {
                        RelativeSizeAxes = Axes.X,
                        AutoSizeAxes = Axes.Y,
                        Text = $"•  {note}",
                    });
                }

                entriesFlow.Add(new Container
                {
                    RelativeSizeAxes = Axes.X,
                    AutoSizeAxes = Axes.Y,
                    Masking = true,
                    CornerRadius = 8,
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
                            Padding = new MarginPadding(14),
                            Spacing = new Vector2(0, 8),
                            Children = new Drawable[]
                            {
                                new FillFlowContainer
                                {
                                    RelativeSizeAxes = Axes.X,
                                    AutoSizeAxes = Axes.Y,
                                    Direction = FillDirection.Horizontal,
                                    Spacing = new Vector2(10, 0),
                                    Children = new Drawable[]
                                    {
                                        new Container
                                        {
                                            AutoSizeAxes = Axes.Both,
                                            Masking = true,
                                            CornerRadius = 4,
                                            Anchor = Anchor.CentreLeft,
                                            Origin = Anchor.CentreLeft,
                                            Children = new Drawable[]
                                            {
                                                new Box
                                                {
                                                    RelativeSizeAxes = Axes.Both,
                                                    Colour = colourProvider.Highlight1,
                                                },
                                                new OsuSpriteText
                                                {
                                                    Text = $"v{version}",
                                                    Font = OsuFont.Default.With(size: 12, weight: FontWeight.Bold),
                                                    Colour = new Color4(20, 26, 24, 255),
                                                    Padding = new MarginPadding { Horizontal = 7, Vertical = 2 },
                                                }
                                            }
                                        },
                                        new OsuSpriteText
                                        {
                                            Anchor = Anchor.CentreLeft,
                                            Origin = Anchor.CentreLeft,
                                            Text = title,
                                            Font = OsuFont.TorusAlternate.With(size: 15, weight: FontWeight.Bold),
                                            Colour = colourProvider.Content1,
                                        }
                                    }
                                },
                                bulletFlow,
                            }
                        }
                    }
                });
            }

            InternalChildren = new Drawable[]
            {
                new ClickableBackdrop(Hide),
                panel = new Container
                {
                    Anchor = Anchor.Centre,
                    Origin = Anchor.Centre,
                    Size = new Vector2(720, 560),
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
                                new Dimension(GridSizeMode.Absolute, 62),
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
                                                        Text = "LazerCollab Changelog",
                                                        Font = OsuFont.TorusAlternate.With(size: 20, weight: FontWeight.Bold),
                                                        Colour = colourProvider.Highlight1,
                                                    },
                                                    new OsuSpriteText
                                                    {
                                                        Text = "Release history for LazerCollab (collaborative osu!standard beatmap editor)",
                                                        Font = OsuFont.Default.With(size: 12),
                                                        Colour = colourProvider.Light3,
                                                    },
                                                }
                                            },
                                            new IconButton
                                            {
                                                Anchor = Anchor.CentreRight,
                                                Origin = Anchor.CentreRight,
                                                Margin = new MarginPadding { Right = 14 },
                                                Icon = FontAwesome.Solid.Times,
                                                Action = Hide,
                                            }
                                        }
                                    }
                                },
                                new Drawable[]
                                {
                                    new OsuScrollContainer
                                    {
                                        RelativeSizeAxes = Axes.Both,
                                        Child = entriesFlow,
                                    }
                                }
                            }
                        }
                    }
                }
            };
        }

        protected override void PopIn()
        {
            this.FadeIn(160, Easing.OutQuint);
            panel.ScaleTo(0.96f).ScaleTo(1f, 200, Easing.OutQuint);
        }

        protected override void PopOut()
        {
            this.FadeOut(140, Easing.OutQuint);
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

        private partial class ClickableBackdrop : OsuClickableContainer
        {
            public ClickableBackdrop(System.Action onClick)
            {
                RelativeSizeAxes = Axes.Both;
                Action = onClick;
                Child = new Box
                {
                    RelativeSizeAxes = Axes.Both,
                    Colour = Color4.Black.Opacity(0.7f),
                };
            }
        }
    }
}
