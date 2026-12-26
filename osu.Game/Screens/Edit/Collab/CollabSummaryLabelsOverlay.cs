// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.Collections.Generic;
using osu.Framework.Allocation;
using osu.Framework.Graphics;
using osu.Framework.Graphics.Containers;
using osu.Framework.Graphics.Cursor;
using osu.Framework.Graphics.Shapes;
using osu.Framework.Input.Events;
using osu.Framework.Localisation;
using osu.Game.Extensions;
using osu.Game.Graphics;
using osu.Game.Graphics.Sprites;
using osu.Game.Rulesets.Edit;
using osuTK;
using osuTK.Graphics;
using osuTK.Input;

namespace osu.Game.Screens.Edit.Collab
{
    /// <summary>
    /// Floating label strip positioned directly above the bottom overview <see cref="Components.Timelines.Summary.SummaryTimeline"/>.
    /// Renders each remote collaborator's accent-coloured name pill above their timestamp cursor.
    /// Clicking the name pill snaps the local clock to that collaborator's exact timestamp without blocking
    /// scrubbing on the timeline bar underneath.
    /// </summary>
    public partial class CollabSummaryLabelsOverlay : CompositeDrawable
    {
        // Matches BottomBar.cs column dimensions (150 left, 220 + toolbox right) + BottomBarContainer horizontal padding (15 each side).
        private const float left_offset = 150 + 15;
        private const float right_offset = 220 + HitObjectComposer.TOOLBOX_CONTRACTED_SIZE_RIGHT + 15;

        [Resolved(canBeNull: true)]
        private CollabSessionController? collab { get; set; }

        [Resolved(canBeNull: true)]
        private EditorClock? editorClock { get; set; }

        private readonly Container labelsArea;
        private readonly Dictionary<string, PeerNamePill> pills = new Dictionary<string, PeerNamePill>();

        public CollabSummaryLabelsOverlay()
        {
            Anchor = Anchor.BottomLeft;
            Origin = Anchor.BottomLeft;
            Y = -50;
            RelativeSizeAxes = Axes.X;
            Height = 24;
            Depth = -5;
            Padding = new MarginPadding { Left = left_offset, Right = right_offset };

            InternalChild = labelsArea = new Container
            {
                RelativeSizeAxes = Axes.Both,
            };
        }

        protected override void Update()
        {
            base.Update();

            if (collab == null || editorClock == null)
                return;

            double trackLength = editorClock.TrackLength;
            var remotePeers = collab.GetRemotePeers();
            var seen = new HashSet<string>(StringComparer.Ordinal);

            foreach (var peer in remotePeers)
            {
                seen.Add(peer.ClientId);
                var colour = CollabColors.Parse(peer.ColorHex);

                if (!pills.TryGetValue(peer.ClientId, out var pill))
                {
                    pill = new PeerNamePill(peer.ClientId, (cid, exactTimeMs) => collab?.SnapToPeerTimestamp(cid, exactTimeMs));
                    pills[peer.ClientId] = pill;
                    labelsArea.Add(pill);
                }

                pill.UpdateFromPeer(peer, colour, trackLength);
            }

            List<string>? stale = null;
            foreach (string id in pills.Keys)
            {
                if (!seen.Contains(id))
                {
                    stale ??= new List<string>();
                    stale.Add(id);
                }
            }

            if (stale != null)
            {
                foreach (string id in stale)
                {
                    labelsArea.Remove(pills[id], true);
                    pills.Remove(id);
                }
            }
        }

        private partial class PeerNamePill : CompositeDrawable, IHasTooltip
        {
            private readonly string peerClientId;
            private readonly Action<string, double> onSnapRequested;

            private readonly Container visualContainer;
            private readonly Box pillBg;
            private readonly Triangle pointer;
            private readonly OsuSpriteText nameLabel;

            private float targetX;
            private double exactTimeMs;
            private bool initialized;

            public LocalisableString TooltipText { get; private set; }

            public PeerNamePill(string peerClientId, Action<string, double> onSnapRequested)
            {
                this.peerClientId = peerClientId;
                this.onSnapRequested = onSnapRequested;

                Anchor = Anchor.BottomLeft;
                Origin = Anchor.BottomCentre;
                RelativePositionAxes = Axes.X;
                AutoSizeAxes = Axes.Both;

                InternalChild = visualContainer = new Container
                {
                    AutoSizeAxes = Axes.Both,
                    Anchor = Anchor.BottomCentre,
                    Origin = Anchor.BottomCentre,
                    Children = new Drawable[]
                    {
                        new Container
                        {
                            Anchor = Anchor.BottomCentre,
                            Origin = Anchor.BottomCentre,
                            Y = -4,
                            AutoSizeAxes = Axes.Both,
                            Masking = true,
                            CornerRadius = 4,
                            Children = new Drawable[]
                            {
                                pillBg = new Box
                                {
                                    RelativeSizeAxes = Axes.Both,
                                    Alpha = 0.96f,
                                },
                                nameLabel = new OsuSpriteText
                                {
                                    Anchor = Anchor.Centre,
                                    Origin = Anchor.Centre,
                                    Font = OsuFont.Default.With(size: 11, weight: FontWeight.Bold),
                                    Colour = new Color4(20, 26, 24, 255),
                                    Padding = new MarginPadding { Horizontal = 6, Vertical = 1 },
                                }
                            }
                        },
                        pointer = new Triangle
                        {
                            Anchor = Anchor.BottomCentre,
                            Origin = Anchor.Centre,
                            Size = new Vector2(7, 4),
                            Rotation = 180,
                            Y = -2,
                        }
                    }
                };
            }

            public void UpdateFromPeer(CollabPeerState peer, Color4 colour, double trackLength)
            {
                exactTimeMs = peer.CurrentTimeMs;

                if (trackLength > 0)
                {
                    Alpha = 1;
                    targetX = (float)Math.Clamp(peer.CurrentTimeMs / trackLength, 0, 1);

                    if (!initialized)
                    {
                        X = targetX;
                        initialized = true;
                    }
                }
                else
                {
                    Alpha = 0;
                }

                pillBg.Colour = colour;
                pointer.Colour = colour;

                string displayName = string.IsNullOrWhiteSpace(peer.Name) ? "Peer" : peer.Name.Trim();
                nameLabel.Text = displayName.Length > 12 ? displayName[..11] + "…" : displayName;
                TooltipText = $"{displayName} · {peer.CurrentTimeMs.ToEditorFormattedString()} (Click name to jump)";
            }

            protected override bool OnHover(HoverEvent e)
            {
                visualContainer.ScaleTo(1.08f, 120, Easing.OutQuint);
                return true;
            }

            protected override void OnHoverLost(HoverLostEvent e)
            {
                visualContainer.ScaleTo(1f, 120, Easing.OutQuint);
                base.OnHoverLost(e);
            }

            protected override bool OnMouseDown(MouseDownEvent e) => e.Button == MouseButton.Left;

            protected override bool OnClick(ClickEvent e)
            {
                if (e.Button != MouseButton.Left)
                    return false;

                onSnapRequested(peerClientId, exactTimeMs);
                return true;
            }

            protected override void Update()
            {
                base.Update();

                if (!initialized)
                    return;

                float t = (float)Math.Clamp(Time.Elapsed / 55.0, 0.08, 1.0);
                X += (targetX - X) * t;
            }
        }
    }
}
