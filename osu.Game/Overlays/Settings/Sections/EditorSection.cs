// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using osu.Framework.Allocation;
using osu.Framework.Graphics;
using osu.Framework.Graphics.Sprites;
using osu.Framework.Localisation;
using osu.Game.Configuration;
using osu.Game.Graphics;
using osu.Game.Graphics.UserInterfaceV2;
using osu.Game.Localisation;

namespace osu.Game.Overlays.Settings.Sections
{
    /// <summary>
    /// Dedicated Editor settings section for osu!colab's streamlined Ctrl+O Settings panel.
    /// </summary>
    public partial class EditorSection : SettingsSection
    {
        public override LocalisableString Header => "Editor";

        public override Drawable CreateIcon() => new SpriteIcon
        {
            Icon = OsuIcon.EditCircle
        };

        [BackgroundDependencyLoader]
        private void load(OsuConfigManager config)
        {
            Children = new Drawable[]
            {
                new SettingsItemV2(new FormSliderBar<float>
                {
                    Caption = GameplaySettingsStrings.BackgroundDim,
                    Current = config.GetBindable<float>(OsuSetting.EditorDim),
                    KeyboardStep = 0.05f,
                    DisplayAsPercentage = true,
                }),
                new SettingsItemV2(new FormSliderBar<float>
                {
                    Caption = EditorStrings.WaveformOpacity,
                    Current = config.GetBindable<float>(OsuSetting.EditorWaveformOpacity),
                    KeyboardStep = 0.05f,
                    DisplayAsPercentage = true,
                }),
                new SettingsItemV2(new FormCheckBox
                {
                    Caption = EditorStrings.ShowStoryboard,
                    Current = config.GetBindable<bool>(OsuSetting.EditorShowStoryboard),
                }),
                new SettingsItemV2(new FormCheckBox
                {
                    Caption = EditorStrings.ShowHitMarkers,
                    Current = config.GetBindable<bool>(OsuSetting.EditorShowHitMarkers),
                }),
                new SettingsItemV2(new FormCheckBox
                {
                    Caption = EditorStrings.AutoSeekOnPlacement,
                    Current = config.GetBindable<bool>(OsuSetting.EditorAutoSeekOnPlacement),
                }),
                new SettingsItemV2(new FormCheckBox
                {
                    Caption = EditorStrings.LimitedDistanceSnap,
                    Current = config.GetBindable<bool>(OsuSetting.EditorLimitedDistanceSnap),
                }),
                new SettingsItemV2(new FormCheckBox
                {
                    Caption = EditorStrings.ContractSidebars,
                    Current = config.GetBindable<bool>(OsuSetting.EditorContractSidebars),
                }),
                new SettingsItemV2(new FormCheckBox
                {
                    Caption = EditorStrings.TimelineShowTimingChanges,
                    Current = config.GetBindable<bool>(OsuSetting.EditorTimelineShowTimingChanges),
                }),
                new SettingsItemV2(new FormCheckBox
                {
                    Caption = EditorStrings.TimelineShowTicks,
                    Current = config.GetBindable<bool>(OsuSetting.EditorTimelineShowTicks),
                }),
                new SettingsItemV2(new FormCheckBox
                {
                    Caption = EditorStrings.TimelineShowBreaks,
                    Current = config.GetBindable<bool>(OsuSetting.EditorTimelineShowBreaks),
                }),
                new SettingsItemV2(new FormCheckBox
                {
                    Caption = "Adjust objects on timing changes",
                    Current = config.GetBindable<bool>(OsuSetting.EditorAdjustExistingObjectsOnTimingChanges),
                }),
            };
        }
    }
}
