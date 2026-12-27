// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using osu.Framework.Allocation;
using osu.Framework.Extensions.Color4Extensions;
using osu.Framework.Graphics;
using osu.Framework.Graphics.Containers;
using osu.Framework.Graphics.Shapes;
using osu.Framework.Input;
using osu.Framework.Input.Bindings;
using osu.Framework.Input.Events;
using osu.Game.Graphics;
using osu.Game.Graphics.Containers;
using osu.Game.Graphics.Sprites;
using osu.Game.Graphics.UserInterface;
using osu.Game.Input.Bindings;
using osu.Game.Overlays;
using osuTK;
using osuTK.Graphics;

namespace osu.Game.Screens.Edit.Collab
{
    /// <summary>
    /// Full-screen modal blocking overlay shown to room joiners while the host is selecting
    /// or transferring a new beatmap. Uses FocusedOverlayContainer so it reliably shows from
    /// hidden state, pauses playback, and blocks all pointer, scroll, and keyboard input.
    /// </summary>
    public partial class CollabFreezeOverlay : FocusedOverlayContainer, IKeyBindingHandler<GlobalAction>, IKeyBindingHandler<PlatformAction>
    {
        [Resolved(canBeNull: true)]
        private CollabSessionController? collab { get; set; }

        [Resolved(canBeNull: true)]
        private EditorClock? editorClock { get; set; }

        [Resolved]
        private OverlayColourProvider colourProvider { get; set; } = null!;

        private Container card = null!;
        private OsuSpriteText titleText = null!;
        private OsuTextFlowContainer subtitleFlow = null!;
        private LoadingSpinner spinner = null!;

        public CollabFreezeOverlay()
        {
            RelativeSizeAxes = Axes.Both;
            Depth = -250;
        }

        protected override bool BlockPositionalInput => State.Value == Visibility.Visible;
        protected override bool BlockNonPositionalInput => State.Value == Visibility.Visible;

        [BackgroundDependencyLoader]
        private void load()
        {
            InternalChildren = new Drawable[]
            {
                new Box
                {
                    RelativeSizeAxes = Axes.Both,
                    Colour = Color4.Black.Opacity(0.78f),
                },
                card = new Container
                {
                    Anchor = Anchor.Centre,
                    Origin = Anchor.Centre,
                    Width = 480,
                    AutoSizeAxes = Axes.Y,
                    Masking = true,
                    CornerRadius = 12,
                    BorderThickness = 1.5f,
                    BorderColour = colourProvider.Highlight1,
                    Children = new Drawable[]
                    {
                        new Box
                        {
                            RelativeSizeAxes = Axes.Both,
                            Colour = colourProvider.Background4,
                        },
                        new FillFlowContainer
                        {
                            RelativeSizeAxes = Axes.X,
                            AutoSizeAxes = Axes.Y,
                            Direction = FillDirection.Vertical,
                            Padding = new MarginPadding { Horizontal = 28, Vertical = 26 },
                            Spacing = new Vector2(0, 12),
                            Children = new Drawable[]
                            {
                                spinner = new LoadingSpinner
                                {
                                    Anchor = Anchor.TopCentre,
                                    Origin = Anchor.TopCentre,
                                    Size = new Vector2(36),
                                },
                                titleText = new OsuSpriteText
                                {
                                    Anchor = Anchor.TopCentre,
                                    Origin = Anchor.TopCentre,
                                    Text = "Host is changing beatmap...",
                                    Font = OsuFont.TorusAlternate.With(size: 20, weight: FontWeight.Bold),
                                    Colour = colourProvider.Highlight1,
                                },
                                subtitleFlow = new OsuTextFlowContainer(t =>
                                {
                                    t.Font = OsuFont.Default.With(size: 13);
                                    t.Colour = colourProvider.Light2;
                                })
                                {
                                    Anchor = Anchor.TopCentre,
                                    Origin = Anchor.TopCentre,
                                    RelativeSizeAxes = Axes.X,
                                    AutoSizeAxes = Axes.Y,
                                    TextAnchor = Anchor.TopCentre,
                                },
                            }
                        }
                    }
                }
            };

            subtitleFlow.Text = "Please wait while the host selects and syncs the new beatmap.";
        }

        protected override void LoadComplete()
        {
            base.LoadComplete();

            if (collab != null)
                collab.FreezeStateChanged += onFreezeStateChanged;

            applyFreezeState();
        }

        private void onFreezeStateChanged()
        {
            // CollabSessionController fires FreezeStateChanged on the update thread.
            // Applying synchronously avoids osu.Framework's hidden-drawable Scheduler skip when Alpha == 0.
            applyFreezeState();
        }

        private void applyFreezeState()
        {
            bool shouldFreeze = collab?.IsFrozenByHostSwitch == true;

            if (shouldFreeze)
            {
                titleText.Text = collab!.FreezeTitle;
                subtitleFlow.Text = collab.FreezeSubtitle;

                if (editorClock?.IsRunning == true)
                    editorClock.Stop();

                if (State.Value != Visibility.Visible)
                    Show();
            }
            else if (State.Value == Visibility.Visible)
            {
                Hide();
            }
        }

        protected override void PopIn()
        {
            spinner.Show();
            this.FadeIn(160, Easing.OutQuint);
            card.ScaleTo(0.95f).ScaleTo(1f, 200, Easing.OutQuint);
        }

        protected override void PopOut()
        {
            spinner.Hide();
            this.FadeOut(150, Easing.OutQuint);
        }

        protected override void Update()
        {
            base.Update();

            if (State.Value == Visibility.Visible && editorClock?.IsRunning == true)
                editorClock.Stop();
        }

        protected override bool OnMouseDown(MouseDownEvent e) => State.Value == Visibility.Visible;
        protected override bool OnClick(ClickEvent e) => State.Value == Visibility.Visible;
        protected override bool OnDoubleClick(DoubleClickEvent e) => State.Value == Visibility.Visible;
        protected override bool OnDragStart(DragStartEvent e) => State.Value == Visibility.Visible;
        protected override bool OnScroll(ScrollEvent e) => State.Value == Visibility.Visible;
        protected override bool OnHover(HoverEvent e) => State.Value == Visibility.Visible;
        protected override bool OnKeyDown(KeyDownEvent e) => State.Value == Visibility.Visible;

        public bool OnPressed(KeyBindingPressEvent<GlobalAction> e) => State.Value == Visibility.Visible;
        public void OnReleased(KeyBindingReleaseEvent<GlobalAction> e) { }

        public bool OnPressed(KeyBindingPressEvent<PlatformAction> e) => State.Value == Visibility.Visible;
        public void OnReleased(KeyBindingReleaseEvent<PlatformAction> e) { }

        protected override void Dispose(bool isDisposing)
        {
            if (collab != null)
                collab.FreezeStateChanged -= onFreezeStateChanged;

            base.Dispose(isDisposing);
        }
    }
}
