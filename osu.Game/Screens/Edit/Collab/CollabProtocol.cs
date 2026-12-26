// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.Collections.Generic;
using Newtonsoft.Json;
using osu.Framework.Extensions.Color4Extensions;
using osuTK.Graphics;

namespace osu.Game.Screens.Edit.Collab
{
    public static class CollabColors
    {
        /// <summary>
        /// Generates a vibrant, readable random accent color (#RRGGBB) suitable for dark editor UI.
        /// </summary>
        public static string GenerateRandomHex()
        {
            var rng = new Random(Guid.NewGuid().GetHashCode());
            double h = rng.NextDouble() * 360.0;
            double s = 0.62 + rng.NextDouble() * 0.28; // 62% - 90%
            double v = 0.80 + rng.NextDouble() * 0.18; // 80% - 98%

            double c = v * s;
            double x = c * (1.0 - Math.Abs((h / 60.0) % 2.0 - 1.0));
            double m = v - c;

            double r, g, b;
            if (h < 60) { r = c; g = x; b = 0; }
            else if (h < 120) { r = x; g = c; b = 0; }
            else if (h < 180) { r = 0; g = c; b = x; }
            else if (h < 240) { r = 0; g = x; b = c; }
            else if (h < 300) { r = x; g = 0; b = c; }
            else { r = c; g = 0; b = x; }

            int ri = Math.Clamp((int)Math.Round((r + m) * 255.0), 0, 255);
            int gi = Math.Clamp((int)Math.Round((g + m) * 255.0), 0, 255);
            int bi = Math.Clamp((int)Math.Round((b + m) * 255.0), 0, 255);
            return $"#{ri:x2}{gi:x2}{bi:x2}";
        }

        public static Color4 Parse(string? hex)
        {
            if (string.IsNullOrWhiteSpace(hex))
                return Color4Extensions.FromHex("#66ffcc");

            try
            {
                return Color4Extensions.FromHex(hex.TrimStart('#'));
            }
            catch
            {
                return Color4Extensions.FromHex("#66ffcc");
            }
        }
    }

    public class CollabSelectedObjectRef
    {
        [JsonProperty("t")]
        public double StartTime { get; set; }

        [JsonProperty("et")]
        public double EndTime { get; set; }

        [JsonProperty("x")]
        public float X { get; set; }

        [JsonProperty("y")]
        public float Y { get; set; }

        [JsonProperty("ha")]
        public bool HasAnchor { get; set; }

        [JsonProperty("at")]
        public double AnchorStartTime { get; set; }

        [JsonProperty("ax")]
        public float AnchorX { get; set; }

        [JsonProperty("ay")]
        public float AnchorY { get; set; }
    }

    public class CollabPeerState
    {
        [JsonProperty("clientId")]
        public string ClientId { get; set; } = string.Empty;

        [JsonProperty("name")]
        public string Name { get; set; } = "Mapper";

        [JsonProperty("color")]
        public string ColorHex { get; set; } = "#66ffcc";

        [JsonProperty("cx")]
        public float CursorX { get; set; }

        [JsonProperty("cy")]
        public float CursorY { get; set; }

        [JsonProperty("cv")]
        public bool CursorVisible { get; set; }

        [JsonProperty("time")]
        public double CurrentTimeMs { get; set; }

        [JsonProperty("playing")]
        public bool IsPlaying { get; set; }

        [JsonProperty("rate")]
        public double PlaybackRate { get; set; } = 1.0;

        [JsonProperty("unsaved")]
        public bool HasUnsavedChanges { get; set; }

        [JsonProperty("host")]
        public bool IsHost { get; set; }

        [JsonProperty("screen")]
        public string ActiveScreen { get; set; } = "Compose";

        [JsonProperty("tool")]
        public string ActiveTool { get; set; } = "Select";

        [JsonProperty("sel")]
        public List<CollabSelectedObjectRef> SelectedObjects { get; set; } = new List<CollabSelectedObjectRef>();
    }

    public class CollabBeatmapPayload
    {
        [JsonProperty("osuText")]
        public string OsuText { get; set; } = string.Empty;

        [JsonProperty("rev")]
        public long Revision { get; set; }

        [JsonProperty("senderId")]
        public string SenderId { get; set; } = string.Empty;

        [JsonProperty("title")]
        public string Title { get; set; } = string.Empty;

        [JsonProperty("artist")]
        public string Artist { get; set; } = string.Empty;

        [JsonProperty("creator")]
        public string Creator { get; set; } = string.Empty;

        [JsonProperty("version")]
        public string Version { get; set; } = string.Empty;

        [JsonProperty("source")]
        public string Source { get; set; } = string.Empty;

        [JsonProperty("tags")]
        public string Tags { get; set; } = string.Empty;

        [JsonProperty("hp")]
        public float HP { get; set; } = 5;

        [JsonProperty("cs")]
        public float CS { get; set; } = 4;

        [JsonProperty("od")]
        public float OD { get; set; } = 8;

        [JsonProperty("ar")]
        public float AR { get; set; } = 9;

        [JsonProperty("sm")]
        public double SliderMultiplier { get; set; } = 1.4;

        [JsonProperty("str")]
        public double SliderTickRate { get; set; } = 1;
    }

    public class CollabBeatmapPackagePayload
    {
        [JsonProperty("packageHash")]
        public string PackageHash { get; set; } = string.Empty;

        [JsonProperty("fileName")]
        public string FileName { get; set; } = "collab-map.osz";

        [JsonProperty("difficultyFileName")]
        public string DifficultyFileName { get; set; } = string.Empty;

        [JsonProperty("base64Osz")]
        public string Base64Osz { get; set; } = string.Empty;

        [JsonProperty("rev")]
        public long Revision { get; set; }

        [JsonProperty("senderId")]
        public string SenderId { get; set; } = string.Empty;

        [JsonProperty("fromHost")]
        public bool FromHost { get; set; }
    }

    public class CollabBeatmapSwitchPayload
    {
        [JsonProperty("hostName")]
        public string HostName { get; set; } = string.Empty;

        [JsonProperty("message")]
        public string Message { get; set; } = string.Empty;

        [JsonProperty("reason")]
        public string? Reason { get; set; }

        [JsonProperty("committing")]
        public bool Committing { get; set; }
    }

    public class CollabMessage
    {
        [JsonProperty("type")]
        public string Type { get; set; } = string.Empty;

        [JsonProperty("clientId")]
        public string? ClientId { get; set; }

        [JsonProperty("roomCode")]
        public string? RoomCode { get; set; }

        [JsonProperty("peer")]
        public CollabPeerState? Peer { get; set; }

        [JsonProperty("peers")]
        public List<CollabPeerState>? Peers { get; set; }

        [JsonProperty("beatmap")]
        public CollabBeatmapPayload? Beatmap { get; set; }

        [JsonProperty("package")]
        public CollabBeatmapPackagePayload? Package { get; set; }

        [JsonProperty("switchState")]
        public CollabBeatmapSwitchPayload? SwitchState { get; set; }

        [JsonProperty("code")]
        public string? ErrorCode { get; set; }

        [JsonProperty("message")]
        public string? ErrorMessage { get; set; }

        [JsonProperty("hasPassword")]
        public bool HasPassword { get; set; }

        [JsonProperty("targetClientId")]
        public string? TargetClientId { get; set; }

        [JsonProperty("hostToken")]
        public string? HostToken { get; set; }

        [JsonProperty("password")]
        public string? Password { get; set; }

        public string Serialize() => JsonConvert.SerializeObject(this, Formatting.None);

        public static CollabMessage? Deserialize(string json)
        {
            try
            {
                return JsonConvert.DeserializeObject<CollabMessage>(json);
            }
            catch (Exception)
            {
                return null;
            }
        }
    }
}
