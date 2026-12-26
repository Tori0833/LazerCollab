// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using osu.Framework.Screens;
using osu.Game.Screens.Menu;

namespace osu.Game.Screens.Edit.Collab
{
    /// <summary>
    /// Replaces osu!lazer's default Intro/MainMenu boot flow so osu!colab launches
    /// straight into the real osu!lazer Beatmap Editor.
    /// </summary>
    public partial class CollabEditorBootLoader : Loader
    {
        protected override OsuScreen CreateLoadableScreen() => new CollabEditorLaunchScreen();

        /// <summary>
        /// Lightweight transition screen that can be preloaded by <see cref="Loader"/> and immediately
        /// pushes <see cref="EditorLoader"/> onto the screen stack (satisfying <c>DisallowExternalBeatmapRulesetChanges</c>).
        /// </summary>
        private partial class CollabEditorLaunchScreen : OsuScreen
        {
            public override bool HideOverlaysOnEnter => true;

            public CollabEditorLaunchScreen()
            {
                ValidForResume = false;
            }

            protected override void LogoArriving(OsuLogo logo, bool resuming)
            {
                base.LogoArriving(logo, resuming);

                if (!resuming)
                    this.Push(new EditorLoader());
            }
        }
    }
}
