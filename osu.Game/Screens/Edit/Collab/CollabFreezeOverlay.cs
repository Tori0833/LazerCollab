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
using osu.Game.Graphics.Sprites;
using osu.Game.Graphics.UserInterface;
using osu.Game.Input.Bindings;
using osu.Game.Overlays;
using osuTK;
using osuTK.Graphics;

namespace osu.Game.Screens.Edit.Collab
{
    /// <summary>
    /// Full-screen blocking overlay shown to room joiners while the host is selecting
    /// or transferring a new beatmap, preventing edits and clearly explaining why the screen is paused.
    /// </summary>
    public partial class CollabFreezeOverlay : CompositeDrawable, IKeyBindingHandler<GlobalAction>, IKeyBindingHandler<PlatformAction>
    {
        [Resolved(canBeNull: true)]
        private CollabSessionController? collab { get; set; }

        [Resolved(canBeNull: true)]
        private EditorClock? editorClock { get; set; }

        [Resolved]
        private OverlayColourProvider colourProvider { get; set; } = null!;

        private Container card = null!;
        private OsuSpriteText titleText = null!;
        private OsuSpriteText subtitleText = null!;
        private LoadingSpinner spinner = null!;
        private bool isFrozen;

        public CollabFreezeOverlay()
        {
            RelativeSizeAxes = Axes.Both;
            Depth = -250;
            Alpha = 0;
        }

        [BackgroundDependencyLoader]
        private void load()
        {
            InternalChildren = new Drawable[]
            {
                new Box
                {
                    RelativeSizeAxes = Axes.Both,
                    Colour = Color4.Black.Opacity(0.76f),
                },
                card = new Container
                {
                    Anchor = Anchor.Centre,
                    Origin = Anchor.Centre,
                    Width = 460,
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
                                subtitleText = new OsuSpriteText
                                {
                                    Anchor = Anchor.TopCentre,
                                    Origin = Anchor.TopCentre,
                                    Text = "Please wait while the host selects and syncs the new beatmap.",
                                    Font = OsuFont.Default.With(size: 13),
                                    Colour = colourProvider.Light2,
                                },
                            }
                        }
                    }
                }
            };
        }

        protected override void LoadComplete()
        {
            base.LoadComplete();

            if (collab != null)
                collab.FreezeStateChanged += refreshState;

            refreshState();
        }

        private void refreshState() => Schedule(() =>
        {
            bool shouldFreeze = collab?.IsFrozenByHostSwitch == true;

            if (shouldFreeze)
            {
                titleText.Text = collab!.FreezeTitle;
                subtitleText.Text = collab.FreezeSubtitle;
                spinner.Show();

                if (editorClock?.IsRunning == true)
                    editorClock.Stop();

                if (!isFrozen)
                {
                    isFrozen = true;
                    this.FadeIn(160, Easing.OutQuint);
                    card.ScaleTo(0.95f).ScaleTo(1f, 200, Easing.OutQuint);
                }
            }
            else if (isFrozen)
            {
                isFrozen = false;
                spinner.Hide();
                this.FadeOut(150, Easing.OutQuint);
            }
        });

        public override bool HandlePositionalInput => isFrozen;
        public override bool HandleNonPositionalInput => isFrozen;

        protected override bool OnMouseDown(MouseDownEvent e) => isFrozen;
        protected override bool OnClick(ClickEvent e) => isFrozen;
        protected override bool OnDoubleClick(DoubleClickEvent e) => isFrozen;
        protected override bool OnDragStart(DragStartEvent e) => isFrozen;
        protected override bool OnScroll(ScrollEvent e) => isFrozen;
        protected override bool OnHover(HoverEvent e) => isFrozen;
        protected override bool OnKeyDown(KeyDownEvent e) => isFrozen;

        public bool OnPressed(KeyBindingPressEvent<GlobalAction> e) => isFrozen;
        public void OnReleased(KeyBindingReleaseEvent<GlobalAction> e) { }

        public bool OnPressed(KeyBindingPressEvent<PlatformAction> e) => isFrozen;
        public void OnReleased(KeyBindingReleaseEvent<PlatformAction> e) { }

        protected override void Dispose(bool isDisposing)
        {
            if (collab != null)
                collab.FreezeStateChanged -= refreshState;

            base.Dispose(isDisposing);
        }
    }
}
