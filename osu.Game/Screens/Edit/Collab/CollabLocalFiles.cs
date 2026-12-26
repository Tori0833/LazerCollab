// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using Newtonsoft.Json;
using osu.Framework.Logging;
using osu.Framework.Platform;
using osu.Game.Beatmaps;
using osu.Game.Beatmaps.Formats;
using osu.Game.Database;
using osu.Game.Extensions;

namespace osu.Game.Screens.Edit.Collab
{
    /// <summary>
    /// Manages osu!colab's local portable files: recent beatmap history (<c>recent-maps.json</c>),
    /// cached song folder scans (<c>songs-cache.json</c>), and human-readable <c>.osu</c> working folders
    /// (<c>beatmaps/&lt;Artist - Title&gt;/</c>) for "Open in Explorer".
    /// </summary>
    public static class CollabLocalFiles
    {
        private const int max_recent_maps = 30;
        private static readonly object history_lock = new object();

        public sealed class RecentMapRecord
        {
            [JsonProperty("beatmapId")]
            public Guid BeatmapId { get; set; }

            [JsonProperty("title")]
            public string Title { get; set; } = string.Empty;

            [JsonProperty("artist")]
            public string Artist { get; set; } = string.Empty;

            [JsonProperty("difficultyName")]
            public string DifficultyName { get; set; } = string.Empty;

            [JsonProperty("creator")]
            public string Creator { get; set; } = string.Empty;

            [JsonProperty("lastOpenedUtc")]
            public DateTimeOffset LastOpenedUtc { get; set; }

            [JsonProperty("wasTransferred")]
            public bool WasTransferred { get; set; }
        }

        public sealed class ResolvedRecentMap
        {
            public required BeatmapInfo Beatmap { get; init; }
            public DateTimeOffset LastOpenedUtc { get; init; }
            public bool WasTransferred { get; init; }
        }

        public static string GetInstallRootDirectory()
        {
            string baseDir = AppContext.BaseDirectory.TrimEnd('\\', '/');
            if (string.Equals(Path.GetFileName(baseDir), "app", StringComparison.OrdinalIgnoreCase))
            {
                string? parent = Directory.GetParent(baseDir)?.FullName;
                if (!string.IsNullOrEmpty(parent))
                    return parent;
            }

            return baseDir;
        }

        public static string GetLocalDataDirectory()
        {
            string dataDir = Path.Combine(GetInstallRootDirectory(), "data");
            try
            {
                Directory.CreateDirectory(dataDir);
                string probe = Path.Combine(dataDir, ".osu-colab-dir-probe.tmp");
                File.WriteAllText(probe, string.Empty);
                File.Delete(probe);
                return dataDir;
            }
            catch
            {
                string fallback = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "LazerCollab");
                Directory.CreateDirectory(fallback);
                return fallback;
            }
        }

        public static string GetBeatmapsDirectory()
        {
            string beatmapsDir = Path.Combine(GetInstallRootDirectory(), "beatmaps");
            try
            {
                Directory.CreateDirectory(beatmapsDir);
                return beatmapsDir;
            }
            catch
            {
                string fallback = Path.Combine(GetLocalDataDirectory(), "beatmaps");
                Directory.CreateDirectory(fallback);
                return fallback;
            }
        }

        public static string SongsCachePath => Path.Combine(GetLocalDataDirectory(), "songs-cache.json");

        private static string profilePath => Path.Combine(GetLocalDataDirectory(), "profile.json");

        private static string recentMapsPath => Path.Combine(GetLocalDataDirectory(), "recent-maps.json");

        public sealed class UserProfileRecord
        {
            [JsonProperty("name")]
            public string Name { get; set; } = string.Empty;

            [JsonProperty("colorHex")]
            public string ColorHex { get; set; } = string.Empty;

            [JsonProperty("hasCustomColor")]
            public bool HasCustomColor { get; set; }

            [JsonProperty("relayServer")]
            public string RelayServer { get; set; } = string.Empty;
        }

        public static UserProfileRecord? LoadUserProfile()
        {
            try
            {
                if (!File.Exists(profilePath))
                    return null;

                return JsonConvert.DeserializeObject<UserProfileRecord>(File.ReadAllText(profilePath, Encoding.UTF8));
            }
            catch
            {
                return null;
            }
        }

        public static void SaveUserProfile(string name, string colorHex, bool hasCustomColor, string? relayServer = null)
        {
            try
            {
                string persistedRelay = relayServer ?? LoadUserProfile()?.RelayServer ?? string.Empty;
                var record = new UserProfileRecord
                {
                    Name = name,
                    ColorHex = hasCustomColor ? colorHex : string.Empty,
                    HasCustomColor = hasCustomColor,
                    RelayServer = persistedRelay,
                };
                File.WriteAllText(profilePath, JsonConvert.SerializeObject(record, Formatting.Indented), Encoding.UTF8);
            }
            catch (Exception ex)
            {
                Logger.Error(ex, "[LazerCollab] Failed to save user profile");
            }
        }

        public static void RecordRecentMap(BeatmapInfo? info, bool wasTransferred = false)
        {
            if (info == null || info.ID == Guid.Empty)
                return;

            // Skip blank default beatmaps that have never been given a real title/set.
            if (info.BeatmapSet == null || info.BeatmapSet.Protected || info.BeatmapSet.DeletePending)
                return;

            string title = string.IsNullOrWhiteSpace(info.Metadata?.Title) ? "Untitled" : info.Metadata.Title.Trim();
            string artist = string.IsNullOrWhiteSpace(info.Metadata?.Artist) ? "Unknown Artist" : info.Metadata.Artist.Trim();
            string diff = string.IsNullOrWhiteSpace(info.DifficultyName) ? "Normal" : info.DifficultyName.Trim();
            string creator = string.IsNullOrWhiteSpace(info.Metadata?.Author?.Username) ? "Mapper" : info.Metadata.Author.Username.Trim();

            lock (history_lock)
            {
                try
                {
                    var list = readRecentRecordsUnsafe();
                    var existing = list.FirstOrDefault(r => r.BeatmapId == info.ID);
                    bool transferred = wasTransferred || (existing?.WasTransferred ?? false);

                    list.RemoveAll(r => r.BeatmapId == info.ID);
                    list.Insert(0, new RecentMapRecord
                    {
                        BeatmapId = info.ID,
                        Title = title,
                        Artist = artist,
                        DifficultyName = diff,
                        Creator = creator,
                        LastOpenedUtc = DateTimeOffset.UtcNow,
                        WasTransferred = transferred,
                    });

                    if (list.Count > max_recent_maps)
                        list.RemoveRange(max_recent_maps, list.Count - max_recent_maps);

                    File.WriteAllText(recentMapsPath, JsonConvert.SerializeObject(list, Formatting.Indented), Encoding.UTF8);
                }
                catch (Exception ex)
                {
                    Logger.Error(ex, "[osu!colab] Failed to record recent beatmap history");
                }
            }
        }

        public static List<ResolvedRecentMap> LoadRecentMaps(RealmAccess realm)
        {
            List<RecentMapRecord> records;
            lock (history_lock)
                records = readRecentRecordsUnsafe();

            return realm.Run(r =>
            {
                var results = new List<ResolvedRecentMap>();
                var seenIds = new HashSet<Guid>();

                // 1) Resolve recorded history in exact most-recently-worked order.
                foreach (var rec in records)
                {
                    var bm = r.Find<BeatmapInfo>(rec.BeatmapId);
                    if (bm == null || bm.Ruleset.OnlineID != 0 || bm.BeatmapSet == null || bm.BeatmapSet.DeletePending || bm.BeatmapSet.Protected)
                        continue;

                    if (seenIds.Add(bm.ID))
                    {
                        results.Add(new ResolvedRecentMap
                        {
                            Beatmap = bm.Detach(),
                            LastOpenedUtc = rec.LastOpenedUtc,
                            WasTransferred = rec.WasTransferred,
                        });
                    }
                }

                // 2) Append any existing imported/saved maps from Realm so older saved maps appear in history immediately.
                foreach (var set in r.All<BeatmapSetInfo>()
                                     .Where(s => !s.DeletePending && !s.Protected)
                                     .OrderByDescending(s => s.DateAdded))
                {
                    foreach (var bm in set.Beatmaps.Where(b => b.Ruleset.OnlineID == 0))
                    {
                        if (!seenIds.Add(bm.ID))
                            continue;

                        results.Add(new ResolvedRecentMap
                        {
                            Beatmap = bm.Detach(),
                            LastOpenedUtc = set.DateAdded,
                            WasTransferred = false,
                        });

                        if (results.Count >= max_recent_maps)
                            return results;
                    }
                }

                return results;
            });
        }

        /// <summary>
        /// Writes a human-readable copy of the beatmap (live <c>.osu</c> + audio, background, hitsounds)
        /// into <c>&lt;osu!colab&gt;/beatmaps/&lt;Artist - Title&gt;/</c> and returns the full path to the active <c>.osu</c> file.
        /// </summary>
        public static string? SyncEditorBeatmapToExplorerFolder(
            EditorBeatmap editorBeatmap,
            RealmAccess realm,
            Storage rootStorage)
        {
            try
            {
                using var ms = new MemoryStream();
                using (var sw = new StreamWriter(ms, Encoding.UTF8, 1024, true))
                    new LegacyBeatmapEncoder(editorBeatmap, editorBeatmap.BeatmapSkin, editorBeatmap.Storyboard).Encode(sw);

                string liveOsuText = Encoding.UTF8.GetString(ms.ToArray());
                return SyncBeatmapFilesToExplorerFolder(liveOsuText, editorBeatmap.BeatmapInfo, realm, rootStorage);
            }
            catch (Exception ex)
            {
                Logger.Error(ex, "[osu!colab] Failed to sync editor beatmap to local explorer folder");
                return null;
            }
        }

        /// <summary>
        /// Exports/updates a Realm beatmap set (and optional override live <c>.osu</c> text) into
        /// <c>&lt;osu!colab&gt;/beatmaps/&lt;Artist - Title&gt;/</c> with real filenames and returns the active <c>.osu</c> path.
        /// </summary>
        public static string? SyncBeatmapFilesToExplorerFolder(
            string? liveOsuText,
            BeatmapInfo beatmapInfo,
            RealmAccess realm,
            Storage rootStorage)
        {
            try
            {
                Guid setId = beatmapInfo.BeatmapSet?.ID ?? Guid.Empty;
                string artist = string.IsNullOrWhiteSpace(beatmapInfo.Metadata?.Artist) ? "Unknown Artist" : beatmapInfo.Metadata.Artist.Trim();
                string title = string.IsNullOrWhiteSpace(beatmapInfo.Metadata?.Title) ? "Untitled" : beatmapInfo.Metadata.Title.Trim();
                string creator = string.IsNullOrWhiteSpace(beatmapInfo.Metadata?.Author?.Username) ? "Mapper" : beatmapInfo.Metadata.Author.Username.Trim();
                string diffName = string.IsNullOrWhiteSpace(beatmapInfo.DifficultyName) ? "Normal" : beatmapInfo.DifficultyName.Trim();

                string? activeFileName = beatmapInfo.File?.Filename;
                var setFiles = new List<(string Filename, string StoragePath)>();

                if (setId != Guid.Empty)
                {
                    realm.Run(r =>
                    {
                        var set = r.Find<BeatmapSetInfo>(setId);
                        if (set == null)
                            return;

                        if (string.IsNullOrWhiteSpace(activeFileName))
                        {
                            var liveBm = r.Find<BeatmapInfo>(beatmapInfo.ID);
                            activeFileName = liveBm?.File?.Filename;
                        }

                        foreach (var f in set.Files)
                            setFiles.Add((f.Filename, f.File.GetStoragePath()));
                    });
                }

                if (string.IsNullOrWhiteSpace(activeFileName))
                    activeFileName = $"{sanitizeFileName($"{artist} - {title} ({creator}) [{diffName}]")}.osu";

                string folderName = sanitizeFileName($"{artist} - {title}");
                if (string.IsNullOrWhiteSpace(folderName))
                    folderName = "Untitled";

                string targetDir = Path.Combine(GetBeatmapsDirectory(), folderName);
                Directory.CreateDirectory(targetDir);

                var filesStorage = rootStorage.GetStorageForDirectory("files");

                foreach (var (filename, storagePath) in setFiles)
                {
                    string safeRel = sanitizeRelativePath(filename);
                    if (string.IsNullOrEmpty(safeRel))
                        continue;

                    string dstPath = Path.Combine(targetDir, safeRel);
                    string? dstParent = Path.GetDirectoryName(dstPath);
                    if (!string.IsNullOrEmpty(dstParent))
                        Directory.CreateDirectory(dstParent);

                    // Active .osu will be written below with liveOsuText when provided.
                    if (!string.IsNullOrEmpty(liveOsuText) && string.Equals(filename, activeFileName, StringComparison.OrdinalIgnoreCase))
                        continue;

                    try
                    {
                        using var src = filesStorage.GetStream(storagePath);
                        if (src == null)
                            continue;

                        if (File.Exists(dstPath) && src.CanSeek && new FileInfo(dstPath).Length == src.Length)
                            continue;

                        using var dst = File.Create(dstPath);
                        src.CopyTo(dst);
                    }
                    catch
                    {
                    }
                }

                string activeRel = sanitizeRelativePath(activeFileName);
                if (string.IsNullOrEmpty(activeRel))
                    activeRel = "beatmap.osu";

                string activeFullPath = Path.Combine(targetDir, activeRel);
                string? activeParent = Path.GetDirectoryName(activeFullPath);
                if (!string.IsNullOrEmpty(activeParent))
                    Directory.CreateDirectory(activeParent);

                if (!string.IsNullOrEmpty(liveOsuText))
                    File.WriteAllText(activeFullPath, liveOsuText, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

                return File.Exists(activeFullPath) ? activeFullPath : targetDir;
            }
            catch (Exception ex)
            {
                Logger.Error(ex, "[osu!colab] Failed syncing beatmap files to explorer folder");
                return null;
            }
        }

        public static void RevealInExplorer(string path)
        {
            if (string.IsNullOrWhiteSpace(path))
                return;

            try
            {
                if (OperatingSystem.IsWindows())
                {
                    if (File.Exists(path))
                    {
                        Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"")
                        {
                            UseShellExecute = true,
                        });
                    }
                    else if (Directory.Exists(path))
                    {
                        Process.Start(new ProcessStartInfo("explorer.exe", $"\"{path}\"")
                        {
                            UseShellExecute = true,
                        });
                    }
                }
            }
            catch (Exception ex)
            {
                Logger.Error(ex, $"[osu!colab] Failed to open Explorer for {path}");
            }
        }

        private static List<RecentMapRecord> readRecentRecordsUnsafe()
        {
            try
            {
                if (!File.Exists(recentMapsPath))
                    return new List<RecentMapRecord>();

                string json = File.ReadAllText(recentMapsPath, Encoding.UTF8);
                return JsonConvert.DeserializeObject<List<RecentMapRecord>>(json) ?? new List<RecentMapRecord>();
            }
            catch
            {
                return new List<RecentMapRecord>();
            }
        }

        private static string sanitizeFileName(string raw)
        {
            char[] invalid = Path.GetInvalidFileNameChars();
            var sb = new StringBuilder(raw.Length);

            foreach (char c in raw)
                sb.Append(Array.IndexOf(invalid, c) >= 0 ? '_' : c);

            string clean = sb.ToString().Trim().TrimEnd('.');
            if (clean.Length > 100)
                clean = clean[..100].TrimEnd();

            return string.IsNullOrEmpty(clean) ? "beatmap" : clean;
        }

        private static string sanitizeRelativePath(string relativePath)
        {
            string[] segments = relativePath.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries);
            var cleanSegments = new List<string>(segments.Length);

            foreach (string seg in segments)
            {
                if (seg == "." || seg == "..")
                    continue;
                cleanSegments.Add(sanitizeFileName(seg));
            }

            return cleanSegments.Count == 0 ? string.Empty : Path.Combine(cleanSegments.ToArray());
        }
    }
}
