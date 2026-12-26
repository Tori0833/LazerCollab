// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.Collections.Generic;
using osu.Framework.Allocation;
using osu.Framework.Graphics;
using osu.Framework.Graphics.Containers;
using osu.Framework.Graphics.Shapes;
using osu.Game.Screens.Edit.Components.Timelines.Summary.Parts;
using osuTK;
using osuTK.Graphics;

namespace osu.Game.Screens.Edit.Collab
{
    /// <summary>
    /// Renders remote collaborators' live timestamp cursor lines and triangles in their chosen accent colour
    /// directly on the bottom overview <see cref="Components.Timelines.Summary.SummaryTimeline"/>.
    /// Intentionally click-through so scrubbing on the timeline is never blocked; clickable name pills
    /// sit directly above the bar in <see cref="CollabSummaryLabelsOverlay"/>.
    /// </summary>
    public partial class CollabSummaryTimelinePart : TimelinePart
    {
        [Resolved(canBeNull: true)]
        private CollabSessionController? collab { get; set; }

        [Resolved(canBeNull: true)]
        private EditorClock? editorClock { get; set; }

        private readonly Dictionary<string, PeerSummaryCursor> markers = new Dictionary<string, PeerSummaryCursor>();

        public override bool HandlePositionalInput => false;

        protected override void LoadBeatmap(EditorBeatmap beatmap)
        {
            // Keep active collaborator markers across beatmap reloads (matching MarkerPart).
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
                    marker = new PeerSummaryCursor();
                    markers[peer.ClientId] = marker;
                    Add(marker);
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
                    Remove(markers[id], true);
                    markers.Remove(id);
                }
            }
        }

        private partial class PeerSummaryCursor : CompositeDrawable
        {
            private readonly Box line;
            private readonly Triangle topTriangle;
            private readonly Triangle bottomTriangle;

            private float targetTimeMs;
            private bool initialized;

            public override bool HandlePositionalInput => false;

            public PeerSummaryCursor()
            {
                Anchor = Anchor.CentreLeft;
                Origin = Anchor.Centre;
                RelativeSizeAxes = Axes.Y;
                RelativePositionAxes = Axes.X;
                Width = 10;

                InternalChildren = new Drawable[]
                {
                    line = new Box
                    {
                        Anchor = Anchor.Centre,
                        Origin = Anchor.Centre,
                        RelativeSizeAxes = Axes.Y,
                        Width = 2f,
                        Alpha = 0.92f,
                        EdgeSmoothness = new Vector2(1, 0),
                    },
                    topTriangle = new Triangle
                    {
                        Anchor = Anchor.TopCentre,
                        Origin = Anchor.Centre,
                        Size = new Vector2(8, 5),
                        Rotation = 180,
                        Y = 2.5f,
                    },
                    bottomTriangle = new Triangle
                    {
                        Anchor = Anchor.BottomCentre,
                        Origin = Anchor.BottomCentre,
                        Size = new Vector2(8, 5),
                    },
                };
            }

            public void UpdateFromPeer(CollabPeerState peer, Color4 colour, double trackLength)
            {
                if (trackLength > 0)
                {
                    Alpha = 1;
                    targetTimeMs = (float)Math.Clamp(peer.CurrentTimeMs, 0, trackLength);

                    if (!initialized)
                    {
                        X = targetTimeMs;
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
            }

            protected override void Update()
            {
                base.Update();

                if (!initialized)
                    return;

                float t = (float)Math.Clamp(Time.Elapsed / 55.0, 0.08, 1.0);
                X += (targetTimeMs - X) * t;
            }
        }
    }
}
