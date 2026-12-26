// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.Collections.Generic;
using osu.Framework.Allocation;
using osu.Framework.Graphics;
using osu.Framework.Graphics.Containers;
using osu.Framework.Graphics.Shapes;
using osu.Framework.Graphics.Sprites;
using osu.Framework.Input;
using osu.Game.Graphics;
using osu.Game.Graphics.Sprites;
using osu.Game.Rulesets.UI;
using osuTK;
using osuTK.Graphics;

namespace osu.Game.Screens.Edit.Collab
{
    /// <summary>
    /// Native osu!framework overlay mounted directly over the playfield in HitObjectComposer.
    /// Tracks local playfield cursor coordinates and renders live remote collaborator cursors
    /// and selection halos in exact playfield coordinates when collaborators are at the current timestamp.
    /// </summary>
    public partial class CollabPlayfieldOverlay : CompositeDrawable
    {
        private const double cursor_full_visible_ms = 750.0;
        private const double cursor_fade_end_ms = 2000.0;
        private const double selection_peer_proximity_ms = 1500.0;

        [Resolved(canBeNull: true)]
        private CollabSessionController? collab { get; set; }

        [Resolved(canBeNull: true)]
        private Playfield? playfield { get; set; }

        [Resolved(canBeNull: true)]
        private EditorBeatmap? editorBeatmap { get; set; }

        [Resolved(canBeNull: true)]
        private EditorClock? editorClock { get; set; }

        private InputManager? inputManager;

        private readonly Container<RemoteCursorDrawable> cursorsLayer;
        private readonly Container<RemoteSelectionHalo> selectionsLayer;
        private readonly Dictionary<string, RemoteCursorDrawable> cursorMap = new Dictionary<string, RemoteCursorDrawable>();

        public CollabPlayfieldOverlay()
        {
            RelativeSizeAxes = Axes.Both;
            InternalChildren = new Drawable[]
            {
                selectionsLayer = new Container<RemoteSelectionHalo> { RelativeSizeAxes = Axes.Both },
                cursorsLayer = new Container<RemoteCursorDrawable> { RelativeSizeAxes = Axes.Both },
            };
        }

        protected override void LoadComplete()
        {
            base.LoadComplete();
            inputManager = GetContainingInputManager();
        }

        protected override void Update()
        {
            base.Update();

            if (collab == null || playfield == null)
                return;

            // 1) Report local cursor in playfield local space
            if (inputManager != null)
            {
                var screenPos = inputManager.CurrentState.Mouse.Position;
                var local = playfield.ToLocalSpace(screenPos);
                bool inside = local.X >= -60 && local.X <= playfield.DrawWidth + 60
                              && local.Y >= -60 && local.Y <= playfield.DrawHeight + 60;

                collab.LocalCursorX = local.X;
                collab.LocalCursorY = local.Y;
                collab.LocalCursorVisible = inside;
            }

            // 2) Render remote cursors & selection halos (gated by timestamp proximity)
            double localTime = editorClock?.CurrentTime ?? 0;
            var remotePeers = collab.GetRemotePeers();
            var seenIds = new HashSet<string>(StringComparer.Ordinal);

            selectionsLayer.Clear();

            float radius = 36f;
            double ar = 9.0;
            if (editorBeatmap != null)
            {
                radius = Math.Clamp(54.4f - 4.48f * editorBeatmap.Difficulty.CircleSize, 16f, 64f);
                ar = editorBeatmap.Difficulty.ApproachRate;
            }

            double preempt = ar < 5.0
                ? 1200.0 + 600.0 * (5.0 - ar) / 5.0
                : 1200.0 - 750.0 * (ar - 5.0) / 5.0;
            double visibleBefore = Math.Max(preempt, 600.0);
            double visibleAfter = 500.0;

            foreach (var peer in remotePeers)
            {
                seenIds.Add(peer.ClientId);
                var colour = CollabColors.Parse(peer.ColorHex);

                if (!cursorMap.TryGetValue(peer.ClientId, out var cursor))
                {
                    cursor = new RemoteCursorDrawable();
                    cursorMap[peer.ClientId] = cursor;
                    cursorsLayer.Add(cursor);
                }

                cursor.UpdateFromPeer(peer, colour, localTime);

                // Selection halos: only show when the remote collaborator is at this timestamp
                // and the selected object is actually visible at the current timestamp.
                double peerTimeDiff = Math.Abs(localTime - peer.CurrentTimeMs);
                if (peerTimeDiff <= selection_peer_proximity_ms
                    && peer.SelectedObjects != null
                    && peer.SelectedObjects.Count > 0)
                {
                    int limit = Math.Min(peer.SelectedObjects.Count, 64);
                    bool labelShown = false;

                    for (int i = 0; i < limit; i++)
                    {
                        var sel = peer.SelectedObjects[i];
                        double endTime = sel.EndTime > sel.StartTime ? sel.EndTime : sel.StartTime;

                        bool objectVisibleAtLocalTime = localTime >= sel.StartTime - visibleBefore
                                                        && localTime <= endTime + visibleAfter;
                        bool peerAtObjectTime = peer.CurrentTimeMs >= sel.StartTime - visibleBefore - 500.0
                                                && peer.CurrentTimeMs <= endTime + visibleAfter + 500.0;

                        if (!objectVisibleAtLocalTime || !peerAtObjectTime)
                            continue;

                        selectionsLayer.Add(new RemoteSelectionHalo(peer.Name, colour, radius, showLabel: !labelShown)
                        {
                            Position = new Vector2(sel.X, sel.Y),
                        });
                        labelShown = true;
                    }
                }
            }

            // Remove stale cursors
            List<string>? toRemove = null;
            foreach (string id in cursorMap.Keys)
            {
                if (!seenIds.Contains(id))
                {
                    toRemove ??= new List<string>();
                    toRemove.Add(id);
                }
            }

            if (toRemove != null)
            {
                foreach (string id in toRemove)
                {
                    cursorsLayer.Remove(cursorMap[id], true);
                    cursorMap.Remove(id);
                }
            }
        }

        private partial class RemoteCursorDrawable : CompositeDrawable
        {
            private readonly Box pointerDot;
            private readonly Container pillBg;
            private readonly Box pillFill;
            private readonly OsuSpriteText label;

            private Vector2 targetPos;
            private float targetAlpha;
            private bool initialized;

            public RemoteCursorDrawable()
            {
                AutoSizeAxes = Axes.Both;
                AlwaysPresent = true;
                Alpha = 0;

                InternalChildren = new Drawable[]
                {
                    new CircularContainer
                    {
                        Size = new Vector2(12),
                        Origin = Anchor.Centre,
                        Masking = true,
                        BorderThickness = 2,
                        BorderColour = Color4.Black,
                        Child = pointerDot = new Box { RelativeSizeAxes = Axes.Both },
                    },
                    pillBg = new Container
                    {
                        Position = new Vector2(10, 8),
                        AutoSizeAxes = Axes.Both,
                        Masking = true,
                        CornerRadius = 9,
                        Children = new Drawable[]
                        {
                            pillFill = new Box { RelativeSizeAxes = Axes.Both },
                            label = new OsuSpriteText
                            {
                                Font = OsuFont.Default.With(size: 12, weight: FontWeight.Bold),
                                Colour = new Color4(20, 26, 24, 255),
                                Padding = new MarginPadding { Horizontal = 7, Vertical = 2 },
                            }
                        }
                    }
                };
            }

            public void UpdateFromPeer(CollabPeerState peer, Color4 colour, double localTimeMs)
            {
                double timeDiff = Math.Abs(localTimeMs - peer.CurrentTimeMs);

                if (!peer.CursorVisible || timeDiff >= cursor_fade_end_ms)
                {
                    targetAlpha = 0f;
                }
                else if (timeDiff <= cursor_full_visible_ms)
                {
                    targetAlpha = 1f;
                }
                else
                {
                    targetAlpha = (float)Math.Clamp(
                        1.0 - (timeDiff - cursor_full_visible_ms) / (cursor_fade_end_ms - cursor_full_visible_ms),
                        0.0,
                        1.0);
                }

                pointerDot.Colour = colour;
                pillFill.Colour = colour;
                label.Text = $"{peer.Name} · {peer.ActiveTool}";
                targetPos = new Vector2(peer.CursorX, peer.CursorY);

                if (!initialized)
                {
                    Position = targetPos;
                    Alpha = targetAlpha;
                    initialized = true;
                }
            }

            protected override void Update()
            {
                base.Update();
                if (!initialized)
                    return;

                // Smooth exponential interpolation in playfield space
                float t = (float)Math.Clamp(Time.Elapsed / 45.0, 0.05, 1.0);
                Position = Vector2.Lerp(Position, targetPos, t);

                float alphaT = (float)Math.Clamp(Time.Elapsed / 90.0, 0.08, 1.0);
                float nextAlpha = Alpha + (targetAlpha - Alpha) * alphaT;
                Alpha = nextAlpha < 0.01f && targetAlpha == 0f ? 0f : nextAlpha;
            }
        }

        private partial class RemoteSelectionHalo : CompositeDrawable
        {
            public RemoteSelectionHalo(string peerName, Color4 colour, float radius, bool showLabel)
            {
                Origin = Anchor.Centre;
                AutoSizeAxes = Axes.Both;

                float diameter = (radius + 7f) * 2f;

                AddInternal(new CircularContainer
                {
                    Size = new Vector2(diameter),
                    Origin = Anchor.Centre,
                    Anchor = Anchor.Centre,
                    Masking = true,
                    BorderThickness = 2.6f,
                    BorderColour = colour,
                    Child = new Box
                    {
                        RelativeSizeAxes = Axes.Both,
                        Colour = colour,
                        Alpha = 0.08f,
                    }
                });

                if (showLabel)
                {
                    AddInternal(new Container
                    {
                        Anchor = Anchor.Centre,
                        Origin = Anchor.BottomCentre,
                        Y = -radius - 11f,
                        AutoSizeAxes = Axes.Both,
                        Masking = true,
                        CornerRadius = 4,
                        Children = new Drawable[]
                        {
                            new Box
                            {
                                RelativeSizeAxes = Axes.Both,
                                Colour = colour,
                            },
                            new FillFlowContainer
                            {
                                AutoSizeAxes = Axes.Both,
                                Direction = FillDirection.Horizontal,
                                Spacing = new Vector2(4, 0),
                                Padding = new MarginPadding { Horizontal = 6, Vertical = 2 },
                                Children = new Drawable[]
                                {
                                    new SpriteIcon
                                    {
                                        Anchor = Anchor.CentreLeft,
                                        Origin = Anchor.CentreLeft,
                                        Size = new Vector2(9),
                                        Icon = FontAwesome.Solid.Lock,
                                        Colour = new Color4(20, 26, 24, 255),
                                    },
                                    new OsuSpriteText
                                    {
                                        Anchor = Anchor.CentreLeft,
                                        Origin = Anchor.CentreLeft,
                                        Text = peerName,
                                        Font = OsuFont.Default.With(size: 11, weight: FontWeight.Bold),
                                        Colour = new Color4(20, 26, 24, 255),
                                    }
                                }
                            }
                        }
                    });
                }
            }
        }
    }
}
