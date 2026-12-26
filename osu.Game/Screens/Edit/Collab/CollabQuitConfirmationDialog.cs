// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using osu.Framework.Graphics.Sprites;
using osu.Game.Overlays.Dialog;

namespace osu.Game.Screens.Edit.Collab
{
    /// <summary>
    /// Confirmation popup shown when the user presses Esc or clicks File -> Exit in osu!colab.
    /// </summary>
    public partial class CollabQuitConfirmationDialog : PopupDialog
    {
        public CollabQuitConfirmationDialog(bool inCollabRoom, Action onConfirmQuit, Action onCancel)
        {
            Icon = FontAwesome.Solid.SignOutAlt;
            HeaderText = "Quit LazerCollab?";
            BodyText = inCollabRoom
                ? "You are currently connected to a collab room. Are you sure you want to quit?"
                : "Are you sure you want to exit LazerCollab?";

            Buttons = new PopupDialogButton[]
            {
                new PopupDialogDangerousButton
                {
                    Text = "Yes, quit LazerCollab",
                    Action = onConfirmQuit,
                },
                new PopupDialogCancelButton
                {
                    Text = "Cancel",
                    Action = onCancel,
                },
            };
        }
    }
}
