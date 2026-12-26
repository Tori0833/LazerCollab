// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.Linq;
using osuTK;
using osuTK.Graphics;
using osu.Framework.Allocation;
using osu.Framework.Audio;
using osu.Framework.Bindables;
using osu.Framework.Extensions.IEnumerableExtensions;
using osu.Framework.Extensions.ObjectExtensions;
using osu.Framework.Graphics;
using osu.Framework.Graphics.Containers;
using osu.Framework.Graphics.Cursor;
using osu.Framework.Graphics.Sprites;
using osu.Framework.Graphics.UserInterface;
using osu.Framework.Input.Events;
using osu.Framework.Localisation;
using osu.Game.Graphics;
using osu.Game.Graphics.Sprites;
using osu.Game.Graphics.UserInterface;
using osu.Game.Localisation;
using osu.Game.Overlays;
using osu.Game.Screens.Edit.Collab;

namespace osu.Game.Screens.Edit.Components
{
    public partial class PlaybackControl : BottomBarContainer
    {
        private IconButton playButton = null!;
        private PlaybackSpeedControl playbackSpeedControl = null!;

        [Resolved]
        private EditorClock editorClock { get; set; } = null!;

        [Resolved(canBeNull: true)]
        private CollabSessionController? collab { get; set; }

        private readonly Bindable<EditorScreenMode> currentScreenMode = new Bindable<EditorScreenMode>();
        private readonly BindableNumber<double> tempoAdjustment = new BindableDouble(1);

        private double preFollowTempo = 1.0;
        private bool wasFollowing;
        private bool isSyncingFollowedTempo;
        private string? lastFollowedPeerName;

        [BackgroundDependencyLoader]
        private void load(OverlayColourProvider colourProvider, Editor? editor)
        {
            Background.Colour = colourProvider.Background4;

            Children = new Drawable[]
            {
                playButton = new IconButton
                {
                    Anchor = Anchor.CentreLeft,
                    Origin = Anchor.CentreLeft,
                    Scale = new Vector2(1.2f),
                    IconScale = new Vector2(1.2f),
                    Icon = FontAwesome.Regular.PlayCircle,
                    Action = togglePause,
                },
                playbackSpeedControl = new PlaybackSpeedControl
                {
                    AutoSizeAxes = Axes.Y,
                    RelativeSizeAxes = Axes.X,
                    Padding = new MarginPadding { Left = 45, },
                    Anchor = Anchor.CentreRight,
                    Origin = Anchor.CentreRight,
                    Direction = FillDirection.Vertical,
                    Children = new Drawable[]
                    {
                        new OsuSpriteText
                        {
                            Text = EditorStrings.PlaybackSpeed,
                        },
                        new PlaybackTabControl
                        {
                            Current = tempoAdjustment,
                            RelativeSizeAxes = Axes.X,
                            Height = 16,
                        },
                    }
                }
            };

            editorClock.AudioAdjustments.AddAdjustment(AdjustableProperty.Tempo, tempoAdjustment);

            if (editor != null)
                currentScreenMode.BindTo(editor.Mode);
        }

        protected override void LoadComplete()
        {
            base.LoadComplete();

            tempoAdjustment.BindValueChanged(e =>
            {
                if (!isSyncingFollowedTempo && collab != null)
                    collab.LocalPlaybackRate = e.NewValue;
            }, true);

            currentScreenMode.BindValueChanged(_ =>
            {
                if (collab?.IsFollowing == true)
                    return;

                applyScreenModeTempoState();
            });
        }

        private void applyScreenModeTempoState()
        {
            if (currentScreenMode.Value == EditorScreenMode.Timing)
            {
                tempoAdjustment.Disabled = false;
                tempoAdjustment.Value = 1;
                tempoAdjustment.Disabled = true;
                playbackSpeedControl.FadeTo(0.5f, 400, Easing.OutQuint);
                playbackSpeedControl.TooltipText = "Speed adjustment is unavailable in timing mode. Timing at slower speeds is inaccurate due to resampling artifacts.";
            }
            else
            {
                tempoAdjustment.Disabled = false;
                playbackSpeedControl.FadeTo(1, 400, Easing.OutQuint);
                playbackSpeedControl.TooltipText = default;
            }
        }

        protected override void Dispose(bool isDisposing)
        {
            if (editorClock.IsNotNull())
                editorClock.AudioAdjustments.RemoveAdjustment(AdjustableProperty.Tempo, tempoAdjustment);

            base.Dispose(isDisposing);
        }

        private void togglePause()
        {
            if (collab?.IsFollowing == true)
                return;

            if (editorClock.IsRunning)
                editorClock.Stop();
            else
                editorClock.Start();
        }

        private static readonly IconUsage play_icon = FontAwesome.Regular.PlayCircle;
        private static readonly IconUsage pause_icon = FontAwesome.Regular.PauseCircle;
        private static readonly double[] supported_tempos = { 0.25, 0.5, 0.75, 1.0 };

        protected override void Update()
        {
            base.Update();

            playButton.Icon = editorClock.IsRunning ? pause_icon : play_icon;

            var followed = collab?.FollowedPeer;
            bool isFollowing = followed != null;

            if (isFollowing)
            {
                if (!wasFollowing)
                {
                    wasFollowing = true;
                    preFollowTempo = tempoAdjustment.Value;
                    playButton.Enabled.Value = false;
                    playButton.FadeTo(0.45f, 200, Easing.OutQuint);
                    playbackSpeedControl.FadeTo(0.5f, 200, Easing.OutQuint);
                    tempoAdjustment.Disabled = true;
                }

                if (!string.Equals(lastFollowedPeerName, followed!.Name, StringComparison.Ordinal))
                {
                    lastFollowedPeerName = followed.Name;
                    playButton.TooltipText = $"Playback locked while following {followed.Name}";
                    playbackSpeedControl.TooltipText = $"Playback speed synced to {followed.Name}";
                }

                double rawRate = followed.PlaybackRate is >= 0.25 and <= 2.0 ? followed.PlaybackRate : 1.0;
                double snappedRate = rawRate;
                foreach (double candidate in supported_tempos)
                {
                    if (Math.Abs(candidate - rawRate) < 0.02)
                    {
                        snappedRate = candidate;
                        break;
                    }
                }

                if (Math.Abs(tempoAdjustment.Value - snappedRate) > 0.001)
                {
                    isSyncingFollowedTempo = true;
                    try
                    {
                        tempoAdjustment.Disabled = false;
                        tempoAdjustment.Value = snappedRate;
                        tempoAdjustment.Disabled = true;
                    }
                    finally
                    {
                        isSyncingFollowedTempo = false;
                    }
                }
            }
            else if (wasFollowing)
            {
                wasFollowing = false;
                lastFollowedPeerName = null;
                playButton.Enabled.Value = true;
                playButton.FadeTo(1, 200, Easing.OutQuint);
                playButton.TooltipText = default;

                applyScreenModeTempoState();

                if (currentScreenMode.Value != EditorScreenMode.Timing)
                {
                    tempoAdjustment.Value = preFollowTempo;
                    if (collab != null)
                        collab.LocalPlaybackRate = preFollowTempo;
                }
            }
        }

        private partial class PlaybackSpeedControl : FillFlowContainer, IHasTooltip
        {
            public LocalisableString TooltipText { get; set; }
        }

        public partial class PlaybackTabControl : OsuTabControl<double>
        {
            private static readonly double[] tempo_values = { 0.25, 0.5, 0.75, 1 };

            protected override TabItem<double> CreateTabItem(double value) => new PlaybackTabItem(value);

            protected override Dropdown<double> CreateDropdown() => null!;

            public PlaybackTabControl()
            {
                RelativeSizeAxes = Axes.Both;
                TabContainer.Spacing = Vector2.Zero;

                tempo_values.ForEach(AddItem);

                Current.Value = tempo_values.Last();
            }

            public partial class PlaybackTabItem : TabItem<double>
            {
                private const float fade_duration = 200;

                private readonly OsuSpriteText text;
                private readonly OsuSpriteText textBold;

                public PlaybackTabItem(double value)
                    : base(value)
                {
                    RelativeSizeAxes = Axes.Both;

                    Width = 1f / tempo_values.Length;

                    Children = new Drawable[]
                    {
                        text = new OsuSpriteText
                        {
                            Origin = Anchor.TopCentre,
                            Anchor = Anchor.TopCentre,
                            Text = $"{value:0%}",
                            Font = OsuFont.GetFont(size: 14)
                        },
                        textBold = new OsuSpriteText
                        {
                            Origin = Anchor.TopCentre,
                            Anchor = Anchor.TopCentre,
                            Text = $"{value:0%}",
                            Font = OsuFont.GetFont(size: 14, weight: FontWeight.Bold),
                            Alpha = 0,
                        },
                    };
                }

                private Color4 hoveredColour;
                private Color4 normalColour;

                [BackgroundDependencyLoader]
                private void load(OverlayColourProvider colourProvider)
                {
                    text.Colour = normalColour = colourProvider.Light3;
                    textBold.Colour = hoveredColour = colourProvider.Content1;
                }

                protected override bool OnHover(HoverEvent e)
                {
                    updateState();
                    return false;
                }

                protected override void OnHoverLost(HoverLostEvent e) => updateState();
                protected override void OnActivated() => updateState();
                protected override void OnDeactivated() => updateState();

                private void updateState()
                {
                    text.FadeColour(Active.Value || IsHovered ? hoveredColour : normalColour, fade_duration, Easing.OutQuint);
                    text.FadeTo(Active.Value ? 0 : 1, fade_duration, Easing.OutQuint);
                    textBold.FadeTo(Active.Value ? 1 : 0, fade_duration, Easing.OutQuint);
                }
            }
        }
    }
}
