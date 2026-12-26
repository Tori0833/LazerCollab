// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

namespace osu.Game.Screens.Edit.Collab
{
    /// <summary>
    /// Startup CLI options and cross-Editor beatmap-switch room persistence for osu!colab.
    /// </summary>
    public static class CollabLaunchConfig
    {
        public static string? AutoJoinUrl { get; set; }

        public static bool AutoHost { get; set; }

        public static string? InstanceId { get; set; }

        public static bool IsCollabApp { get; set; } = true;

        public static bool HasShownStartMenu { get; set; }

        // Preserved across Editor reloads when switching beatmaps inside an active collab room
        public static string? RejoinRoomUrl { get; set; }

        public static bool RejoinWasHost { get; set; }

        public static string? RejoinName { get; set; }

        public static string? RejoinColorHex { get; set; }

        public static string? RejoinPassword { get; set; }

        public static string? RejoinHostToken { get; set; }

        public static bool RejoinShouldBroadcastPackage { get; set; }

        public static string? LastAppliedPackageHash { get; set; }

        public static void ClearRejoin()
        {
            RejoinRoomUrl = null;
            RejoinWasHost = false;
            RejoinPassword = null;
            RejoinHostToken = null;
            RejoinShouldBroadcastPackage = false;
            LastAppliedPackageHash = null;
        }
    }
}
