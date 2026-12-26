// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.Collections.Generic;
using osu.Framework.Allocation;
using osu.Framework.Graphics;
using osu.Framework.Graphics.Containers;
using osu.Framework.Graphics.Shapes;
using osu.Game.Extensions;
using osu.Game.Graphics;
using osu.Game.Graphics.Sprites;
using osuTK;
using osuTK.Graphics;

namespace osu.Game.Screens.Edit.Collab
{
    /// <summary>
    /// Renders remote collaborator timestamp cursors and accent-coloured badges on osu!lazer's upper zoomed Timeline.
    /// Purely visual and click-through so it never interferes with clicking or scrubbing on the upper timeline.
    /// </summary>
    public partial class CollabTimelineOverlay : CompositeDrawable
    {
        [Resolved(canBeNull: true)]
        private CollabSessionController? collab { get; set; }

        [Resolved(canBeNull: true)]
        private EditorClock? editorClock { get; set; }

        private readonly Dictionary<string, PeerTimelineMarker> markers = new Dictionary<string, PeerTimelineMarker>();

        public override bool HandlePositionalInput => false;

        public CollabTimelineOverlay()
        {
            RelativeSizeAxes = Axes.Both;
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

                if (!markers.TryGetValue(peer.ClientId, out var marker))
                {
                    marker = new PeerTimelineMarker();
                    markers[peer.ClientId] = marker;
                    AddInternal(marker);
                }

                marker.UpdateFromPeer(peer, colour, trackLength);
            }

            List<string>? stale = null;
            foreach (string id in markers.Keys)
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
                    RemoveInternal(markers[id], true);
                    markers.Remove(id);
                }
            }
        }

        private partial class PeerTimelineMarker : CompositeDrawable
        {
            private readonly Box line;
            private readonly Triangle topTriangle;
            private readonly Triangle bottomTriangle;
            private readonly Box badgeBg;
            private readonly OsuSpriteText label;

            private float targetX;
            private bool initialized;

            public override bool HandlePositionalInput => false;

            public PeerTimelineMarker()
            {
                RelativeSizeAxes = Axes.Y;
                RelativePositionAxes = Axes.X;
                AutoSizeAxes = Axes.X;
                Origin = Anchor.TopCentre;

                InternalChildren = new Drawable[]
                {
                    line = new Box
                    {
                        Anchor = Anchor.TopCentre,
                        Origin = Anchor.TopCentre,
                        RelativeSizeAxes = Axes.Y,
                        Width = 2f,
                        Alpha = 0.92f,
                        EdgeSmoothness = new Vector2(1, 0),
                    },
                    topTriangle = new Triangle
                    {
                        Anchor = Anchor.TopCentre,
                        Origin = Anchor.Centre,
                        Size = new Vector2(9, 5),
                        Rotation = 180,
                        Y = 18.5f,
                    },
                    bottomTriangle = new Triangle
                    {
                        Anchor = Anchor.BottomCentre,
                        Origin = Anchor.BottomCentre,
                        Size = new Vector2(9, 5),
                    },
                    new Container
                    {
                        Anchor = Anchor.TopCentre,
                        Origin = Anchor.TopCentre,
                        Y = 1,
                        AutoSizeAxes = Axes.Both,
                        Masking = true,
                        CornerRadius = 4,
                        Children = new Drawable[]
                        {
                            badgeBg = new Box
                            {
                                RelativeSizeAxes = Axes.Both,
                                Alpha = 0.92f,
                            },
                            label = new OsuSpriteText
                            {
                                Anchor = Anchor.Centre,
                                Origin = Anchor.Centre,
                                Font = OsuFont.Default.With(size: 10, weight: FontWeight.Bold),
                                Colour = new Color4(20, 26, 24, 255),
                                Padding = new MarginPadding { Horizontal = 5, Vertical = 1 },
                            }
                        }
                    }
                };
            }

            public void UpdateFromPeer(CollabPeerState peer, Color4 colour, double trackLength)
            {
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

                line.Colour = colour;
                topTriangle.Colour = colour;
                bottomTriangle.Colour = colour;
                badgeBg.Colour = colour;

                string displayName = string.IsNullOrWhiteSpace(peer.Name) ? "Peer" : peer.Name.Trim();
                string shortName = displayName.Length > 12 ? displayName[..11] + "…" : displayName;
                string timeText = peer.CurrentTimeMs.ToEditorFormattedString();
                label.Text = $"{shortName} · {timeText}";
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
