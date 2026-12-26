// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using Newtonsoft.Json;
using osu.Framework.Extensions.Color4Extensions;
using osu.Framework.Graphics;
using osu.Framework.Graphics.Containers;
using osu.Framework.Graphics.Shapes;
using osu.Framework.Graphics.Sprites;
using osu.Framework.Logging;
using osu.Game.Graphics;
using osu.Game.Graphics.Sprites;
using osu.Game.IO.Legacy;
using osu.Game.Screens.Select.Filter;
using osuTK;
using osuTK.Graphics;

namespace osu.Game.Screens.Edit.Collab
{
    public sealed class CollabCollectionInfo
    {
        [JsonProperty("name")]
        public string Name { get; set; } = string.Empty;

        [JsonProperty("hashes")]
        public List<string> BeatmapMD5Hashes { get; set; } = new List<string>();
    }

    public sealed class StableDbBeatmapEntry
    {
        public string FolderName { get; set; } = string.Empty;
        public string OsuFileName { get; set; } = string.Empty;
        public string MD5Hash { get; set; } = string.Empty;
        public double StarRating { get; set; } = -1;
        public float CS { get; set; } = 5;
        public float AR { get; set; } = 5;
        public float OD { get; set; } = 5;
        public float HP { get; set; } = 5;
        public double BPM { get; set; }
        public double LengthMs { get; set; }
        public string Source { get; set; } = string.Empty;
        public string Tags { get; set; } = string.Empty;
        public DateTimeOffset DateAddedUtc { get; set; }
        public DateTimeOffset? LastPlayedUtc { get; set; }
    }

    /// <summary>
    /// Shared beatmap formatting, official star rating badge rendering, osu!lazer sort helpers,
    /// and osu!stable <c>collection.db</c> / <c>osu!.db</c> readers used across osu!collab map browsers.
    /// </summary>
    public static class CollabBeatmapUiHelpers
    {
        public static bool DefaultSortDescending(SortMode mode) => mode switch
        {
            SortMode.DateAdded => true,
            SortMode.DateRanked => true,
            SortMode.DateSubmitted => true,
            SortMode.LastPlayed => true,
            SortMode.BPM => true,
            SortMode.Length => true,
            _ => false,
        };

        public static string GetSortDisplayName(SortMode mode) => mode switch
        {
            SortMode.Artist => "Artist",
            SortMode.Author => "Creator",
            SortMode.BPM => "BPM",
            SortMode.DateAdded => "Date Added",
            SortMode.DateRanked => "Date Ranked",
            SortMode.DateSubmitted => "Date Submitted",
            SortMode.Difficulty => "Difficulty (★)",
            SortMode.LastPlayed => "Last Played",
            SortMode.Length => "Length",
            SortMode.Source => "Source",
            SortMode.Title => "Title",
            _ => mode.ToString(),
        };

        public static string FormatLength(double lengthMs)
        {
            if (lengthMs <= 0 || double.IsNaN(lengthMs) || double.IsInfinity(lengthMs))
                return "0:00";

            var ts = TimeSpan.FromMilliseconds(lengthMs);
            return ts.TotalHours >= 1
                ? $"{(int)ts.TotalHours}:{ts.Minutes:D2}:{ts.Seconds:D2}"
                : $"{(int)ts.TotalMinutes}:{ts.Seconds:D2}";
        }

        public static string FormatAttrValue(float v)
            => v.ToString("0.#", CultureInfo.InvariantCulture);

        public static string FormatAttributes(float cs, float ar, float od, float hp, double bpm, double lengthMs)
        {
            string bpmStr = bpm > 0 ? $"{Math.Round(bpm):0} BPM" : "— BPM";
            string lenStr = lengthMs > 0 ? FormatLength(lengthMs) : "—";
            return $"CS {FormatAttrValue(cs)}  AR {FormatAttrValue(ar)}  OD {FormatAttrValue(od)}  HP {FormatAttrValue(hp)}  •  {bpmStr}  •  {lenStr}";
        }

        public static Drawable CreateStarBadge(double starRating, OsuColour colours, float height = 20, float fontSize = 11)
        {
            bool valid = starRating > 0 && !double.IsNaN(starRating) && !double.IsInfinity(starRating);
            Color4 bg = valid ? colours.ForStarDifficulty(starRating) : new Color4(65, 72, 70, 255);
            Color4 fg = valid ? colours.ForStarDifficultyText(starRating) : Color4.White.Opacity(0.75f);
            string text = valid ? starRating.ToString("0.00", CultureInfo.InvariantCulture) : "—";

            return new Container
            {
                AutoSizeAxes = Axes.X,
                Height = height,
                Anchor = Anchor.CentreLeft,
                Origin = Anchor.CentreLeft,
                Masking = true,
                CornerRadius = height / 2f,
                Children = new Drawable[]
                {
                    new Box
                    {
                        RelativeSizeAxes = Axes.Both,
                        Colour = bg,
                    },
                    new FillFlowContainer
                    {
                        AutoSizeAxes = Axes.Both,
                        Anchor = Anchor.Centre,
                        Origin = Anchor.Centre,
                        Direction = FillDirection.Horizontal,
                        Spacing = new Vector2(3, 0),
                        Padding = new MarginPadding { Horizontal = 7 },
                        Children = new Drawable[]
                        {
                            new SpriteIcon
                            {
                                Size = new Vector2(fontSize - 1),
                                Anchor = Anchor.CentreLeft,
                                Origin = Anchor.CentreLeft,
                                Icon = FontAwesome.Solid.Star,
                                Colour = fg,
                            },
                            new OsuSpriteText
                            {
                                Anchor = Anchor.CentreLeft,
                                Origin = Anchor.CentreLeft,
                                Text = text,
                                Font = OsuFont.Default.With(size: fontSize, weight: FontWeight.Bold, fixedWidth: true),
                                Colour = fg,
                            }
                        }
                    }
                }
            };
        }

        public static string ComputeFileMd5Hex(string filePath)
        {
            try
            {
                using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                byte[] hash = MD5.HashData(stream);
                return Convert.ToHexString(hash).ToLowerInvariant();
            }
            catch
            {
                return string.Empty;
            }
        }

        /// <summary>
        /// Reads osu!stable's <c>collection.db</c> from the parent osu! directory of a Songs folder (or the folder itself).
        /// </summary>
        public static List<CollabCollectionInfo> ReadStableCollections(string songsFolder)
        {
            var result = new List<CollabCollectionInfo>();
            string? dbPath = findStableSiblingFile(songsFolder, "collection.db");
            if (string.IsNullOrEmpty(dbPath))
                return result;

            try
            {
                using var stream = new FileStream(dbPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var sr = new SerializationReader(stream);

                sr.ReadInt32(); // version
                int count = sr.ReadInt32();
                if (count < 0 || count > 10000)
                    return result;

                for (int i = 0; i < count; i++)
                {
                    string name = sr.ReadString() ?? string.Empty;
                    int mapCount = sr.ReadInt32();
                    if (mapCount < 0 || mapCount > 500000)
                        break;

                    var hashes = new List<string>(Math.Min(mapCount, 1024));
                    for (int j = 0; j < mapCount; j++)
                    {
                        string? md5 = sr.ReadString();
                        if (!string.IsNullOrWhiteSpace(md5))
                            hashes.Add(md5.Trim().ToLowerInvariant());
                    }

                    if (!string.IsNullOrWhiteSpace(name))
                    {
                        result.Add(new CollabCollectionInfo
                        {
                            Name = name.Trim(),
                            BeatmapMD5Hashes = hashes,
                        });
                    }
                }
            }
            catch (Exception ex)
            {
                Logger.Error(ex, $"[osu!collab] Failed reading osu!stable collection.db at {dbPath}");
            }

            return result;
        }

        /// <summary>
        /// Reads osu!stable's <c>osu!.db</c> to obtain instant Star Ratings, MD5 hashes (for collections),
        /// CS/AR/OD/HP, BPM, Length, and timestamps for osu!standard beatmaps.
        /// Keyed by <c>"FolderName/OsuFileName"</c> (case-insensitive).
        /// </summary>
        public static Dictionary<string, StableDbBeatmapEntry> ReadStableOsuDb(string songsFolder)
        {
            var map = new Dictionary<string, StableDbBeatmapEntry>(StringComparer.OrdinalIgnoreCase);
            string? dbPath = findStableSiblingFile(songsFolder, "osu!.db");
            if (string.IsNullOrEmpty(dbPath))
                return map;

            try
            {
                using var stream = new FileStream(dbPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var sr = new SerializationReader(stream);

                int version = sr.ReadInt32();
                sr.ReadInt32(); // folder count
                sr.ReadBoolean(); // account unlocked
                sr.ReadInt64(); // unlock date
                sr.ReadString(); // player name
                int beatmapCount = sr.ReadInt32();

                if (beatmapCount < 0 || beatmapCount > 1000000)
                    return map;

                for (int i = 0; i < beatmapCount; i++)
                {
                    if (version < 20191106)
                        sr.ReadInt32(); // entry byte size

                    sr.ReadString(); // artist
                    sr.ReadString(); // artist unicode
                    sr.ReadString(); // title
                    sr.ReadString(); // title unicode
                    sr.ReadString(); // creator
                    sr.ReadString(); // difficulty
                    sr.ReadString(); // audio filename
                    string md5 = (sr.ReadString() ?? string.Empty).Trim().ToLowerInvariant();
                    string osuFileName = sr.ReadString() ?? string.Empty;

                    sr.ReadByte(); // ranked status
                    sr.ReadInt16(); // circles
                    sr.ReadInt16(); // sliders
                    sr.ReadInt16(); // spinners
                    long lastModTicks = sr.ReadInt64();

                    float ar, cs, hp, od;
                    if (version < 20140609)
                    {
                        ar = sr.ReadByte();
                        cs = sr.ReadByte();
                        hp = sr.ReadByte();
                        od = sr.ReadByte();
                    }
                    else
                    {
                        ar = sr.ReadSingle();
                        cs = sr.ReadSingle();
                        hp = sr.ReadSingle();
                        od = sr.ReadSingle();
                    }

                    sr.ReadDouble(); // slider velocity

                    double stdStarRating = -1;
                    if (version >= 20140609)
                    {
                        for (int modeIdx = 0; modeIdx < 4; modeIdx++)
                        {
                            int pairCount = sr.ReadInt32();
                            if (pairCount < 0 || pairCount > 10000)
                                return map;

                            for (int p = 0; p < pairCount; p++)
                            {
                                byte keyTag = sr.ReadByte();
                                int mods = keyTag == 0x08 ? sr.ReadInt32() : Convert.ToInt32(readTaggedPrimitive(sr, keyTag), CultureInfo.InvariantCulture);

                                byte valTag = sr.ReadByte();
                                double stars = valTag switch
                                {
                                    0x0c => sr.ReadSingle(),
                                    0x0d => sr.ReadDouble(),
                                    _ => Convert.ToDouble(readTaggedPrimitive(sr, valTag), CultureInfo.InvariantCulture),
                                };

                                if (modeIdx == 0 && mods == 0)
                                    stdStarRating = stars;
                            }
                        }
                    }

                    sr.ReadInt32(); // drain time (s)
                    int totalTimeMs = sr.ReadInt32();
                    sr.ReadInt32(); // preview time (ms)

                    int tpCount = sr.ReadInt32();
                    if (tpCount < 0 || tpCount > 200000)
                        return map;

                    double bpm = 0;
                    for (int t = 0; t < tpCount; t++)
                    {
                        double periodMs = sr.ReadDouble();
                        sr.ReadDouble(); // offset
                        bool uninherited = sr.ReadBoolean();
                        if (uninherited && bpm <= 0 && periodMs > 0)
                            bpm = 60000.0 / periodMs;
                    }

                    sr.ReadInt32(); // diff online id
                    sr.ReadInt32(); // set online id
                    sr.ReadInt32(); // thread id
                    sr.ReadByte(); // grade std
                    sr.ReadByte(); // grade taiko
                    sr.ReadByte(); // grade catch
                    sr.ReadByte(); // grade mania
                    sr.ReadInt16(); // local offset
                    sr.ReadSingle(); // stack leniency
                    byte mode = sr.ReadByte();
                    string source = sr.ReadString() ?? string.Empty;
                    string tags = sr.ReadString() ?? string.Empty;
                    sr.ReadInt16(); // online offset
                    sr.ReadString(); // title font
                    bool unplayed = sr.ReadBoolean();
                    long lastPlayedTicks = sr.ReadInt64();
                    sr.ReadBoolean(); // isOsz2
                    string folderName = sr.ReadString() ?? string.Empty;
                    sr.ReadInt64(); // last checked
                    sr.ReadBoolean(); // ignore sound
                    sr.ReadBoolean(); // ignore skin
                    sr.ReadBoolean(); // disable storyboard
                    sr.ReadBoolean(); // disable video
                    sr.ReadBoolean(); // visual override
                    if (version < 20140609)
                        sr.ReadInt16();
                    sr.ReadInt32(); // last mod time int
                    sr.ReadByte(); // mania scroll speed

                    if (mode != 0 || string.IsNullOrWhiteSpace(folderName) || string.IsNullOrWhiteSpace(osuFileName))
                        continue;

                    string key = $"{folderName.Trim().TrimEnd('\\', '/')}/{osuFileName.Trim()}";
                    map[key] = new StableDbBeatmapEntry
                    {
                        FolderName = folderName.Trim(),
                        OsuFileName = osuFileName.Trim(),
                        MD5Hash = md5,
                        StarRating = stdStarRating,
                        CS = cs,
                        AR = ar,
                        OD = od,
                        HP = hp,
                        BPM = bpm,
                        LengthMs = totalTimeMs > 0 ? totalTimeMs : 0,
                        Source = source,
                        Tags = tags,
                        DateAddedUtc = safeTicksToUtc(lastModTicks) ?? DateTimeOffset.MinValue,
                        LastPlayedUtc = !unplayed ? safeTicksToUtc(lastPlayedTicks) : null,
                    };
                }
            }
            catch (Exception ex)
            {
                Logger.Error(ex, $"[osu!collab] Failed reading osu!stable osu!.db at {dbPath}");
            }

            return map;
        }

        private static object readTaggedPrimitive(SerializationReader sr, byte tag) => tag switch
        {
            0x01 => sr.ReadBoolean(),
            0x02 => sr.ReadByte(),
            0x03 => sr.ReadUInt16(),
            0x04 => sr.ReadUInt32(),
            0x05 => sr.ReadUInt64(),
            0x06 => sr.ReadSByte(),
            0x07 => sr.ReadInt16(),
            0x08 => sr.ReadInt32(),
            0x09 => sr.ReadInt64(),
            0x0c => sr.ReadSingle(),
            0x0d => sr.ReadDouble(),
            _ => 0,
        };

        private static DateTimeOffset? safeTicksToUtc(long ticks)
        {
            if (ticks <= 0 || ticks < DateTime.MinValue.Ticks || ticks > DateTime.MaxValue.Ticks)
                return null;

            try
            {
                return new DateTimeOffset(new DateTime(ticks, DateTimeKind.Utc));
            }
            catch
            {
                return null;
            }
        }

        private static string? findStableSiblingFile(string songsFolder, string fileName)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(songsFolder))
                    return null;

                string trimmed = songsFolder.TrimEnd('\\', '/');
                string direct = Path.Combine(trimmed, fileName);
                if (File.Exists(direct))
                    return direct;

                string? parent = Directory.GetParent(trimmed)?.FullName;
                if (!string.IsNullOrEmpty(parent))
                {
                    string inParent = Path.Combine(parent, fileName);
                    if (File.Exists(inParent))
                        return inParent;
                }
            }
            catch
            {
            }

            return null;
        }
    }
}
