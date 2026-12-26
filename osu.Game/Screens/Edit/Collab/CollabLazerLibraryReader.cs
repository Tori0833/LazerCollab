// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using osu.Framework.Logging;
using osu.Game.Beatmaps;
using osu.Game.Database;
using Realms;

namespace osu.Game.Screens.Edit.Collab
{
    /// <summary>
    /// Safely reads an external osu!lazer data folder (<c>client.realm</c> + <c>files/</c>) in
    /// read-only dynamic mode using a temporary snapshot so live osu!lazer installations are never
    /// locked, modified, or schema-migrated.
    /// </summary>
    public static class CollabLazerLibraryReader
    {
        private const long max_osz_bytes = 128L * 1024 * 1024;

        public sealed class LazerFileRef
        {
            public string Filename { get; set; } = string.Empty;
            public string DiskPath { get; set; } = string.Empty;
        }

        public sealed class LazerDifficultyEntry
        {
            public string Title { get; set; } = string.Empty;
            public string Artist { get; set; } = string.Empty;
            public string Creator { get; set; } = string.Empty;
            public string DifficultyName { get; set; } = string.Empty;
            public string Source { get; set; } = string.Empty;
            public string Tags { get; set; } = string.Empty;
            public string OsuFileName { get; set; } = string.Empty;
            public string MD5Hash { get; set; } = string.Empty;
            public double StarRating { get; set; } = -1;
            public float CS { get; set; } = 5;
            public float AR { get; set; } = 5;
            public float OD { get; set; } = 5;
            public float HP { get; set; } = 5;
            public double BPM { get; set; }
            public double LengthMs { get; set; }
            public DateTimeOffset? LastPlayedUtc { get; set; }
            public string? BackgroundPath { get; set; }
            public List<LazerFileRef> SetFiles { get; set; } = new List<LazerFileRef>();
        }

        public sealed class LazerSongSetEntry
        {
            public string Title { get; set; } = string.Empty;
            public string Artist { get; set; } = string.Empty;
            public string Creator { get; set; } = string.Empty;
            public string Source { get; set; } = string.Empty;
            public string Tags { get; set; } = string.Empty;
            public DateTimeOffset DateAddedUtc { get; set; }
            public DateTimeOffset? DateSubmittedUtc { get; set; }
            public DateTimeOffset? DateRankedUtc { get; set; }
            public string? BackgroundPath { get; set; }
            public List<LazerDifficultyEntry> Difficulties { get; set; } = new List<LazerDifficultyEntry>();
            public string SearchText { get; set; } = string.Empty;
        }

        /// <summary>
        /// Attempts to auto-detect an installed osu!lazer data folder on Windows (respecting <c>storage.ini</c> redirection).
        /// Never returns osu!colab's own local application directory.
        /// </summary>
        public static string? TryDetectLazerDataFolder()
        {
            string ownDir = normalizePath(AppContext.BaseDirectory);
            string ownDataDir = normalizePath(CollabLocalFiles.GetLocalDataDirectory());

            var candidates = new[]
            {
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "osu"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "osu"),
            };

            foreach (string candidate in candidates)
            {
                string? resolved = TryResolveLazerDataFolder(candidate);
                if (!string.IsNullOrEmpty(resolved)
                    && !string.Equals(normalizePath(resolved), ownDir, StringComparison.OrdinalIgnoreCase)
                    && !string.Equals(normalizePath(resolved), ownDataDir, StringComparison.OrdinalIgnoreCase))
                {
                    return resolved;
                }
            }

            return null;
        }

        /// <summary>
        /// Resolves a user-selected directory to an osu!lazer data folder containing <c>client.realm</c> and <c>files/</c>,
        /// following <c>storage.ini</c> redirection or walking up one level if the user picked the <c>files</c> subfolder.
        /// Returns null if the folder is not an osu!lazer library (e.g. an osu!stable Songs folder).
        /// </summary>
        public static string? TryResolveLazerDataFolder(string? folderPath)
        {
            if (string.IsNullOrWhiteSpace(folderPath) || !Directory.Exists(folderPath))
                return null;

            // 1) Follow osu!lazer storage.ini custom FullPath if present.
            string? redirected = tryReadStorageIniFullPath(folderPath);
            if (!string.IsNullOrEmpty(redirected) && isValidLazerDataFolder(redirected))
                return redirected;

            // 2) Direct osu!lazer data folder.
            if (isValidLazerDataFolder(folderPath))
                return folderPath;

            // 3) User picked the inner "files" folder directly.
            if (string.Equals(Path.GetFileName(folderPath.TrimEnd('\\', '/')), "files", StringComparison.OrdinalIgnoreCase))
            {
                string? parent = Directory.GetParent(folderPath)?.FullName;
                if (!string.IsNullOrEmpty(parent) && isValidLazerDataFolder(parent))
                    return parent;
            }

            return null;
        }

        public static (List<LazerSongSetEntry> Sets, List<CollabCollectionInfo> Collections, int TotalDetected, int TotalLoaded, string? Error) ScanLazerLibrary(
            string lazerRoot,
            CancellationToken token,
            Action<int, int, int> onProgress)
        {
            var results = new List<LazerSongSetEntry>();
            var collections = new List<CollabCollectionInfo>();
            int totalDetected = 0;
            int totalLoaded = 0;

            string sourceRealmPath = Path.Combine(lazerRoot, "client.realm");
            string filesRoot = Path.Combine(lazerRoot, "files");

            if (!File.Exists(sourceRealmPath) || !Directory.Exists(filesRoot))
                return (results, collections, 0, 0, "Selected folder does not contain client.realm and files/.");

            string tempDir = Path.Combine(Path.GetTempPath(), $"osu-collab-lazer-{Guid.NewGuid():N}");
            string tempRealmPath = Path.Combine(tempDir, "client.realm");

            try
            {
                Directory.CreateDirectory(tempDir);

                // Copy client.realm with ReadWrite|Delete sharing so scanning works even while osu!lazer is open.
                using (var src = new FileStream(sourceRealmPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                using (var dst = new FileStream(tempRealmPath, FileMode.Create, FileAccess.Write, FileShare.None))
                {
                    src.CopyTo(dst);
                }

                if (token.IsCancellationRequested)
                    return (results, collections, 0, 0, null);

                var config = new RealmConfiguration(tempRealmPath)
                {
                    IsReadOnly = true,
                    IsDynamic = true,
                };

                using var realm = Realm.GetInstance(config);

                // Read osu!lazer BeatmapCollection records
                try
                {
                    foreach (var colObj in realm.DynamicApi.All("BeatmapCollection"))
                    {
                        string name = (tryGetString(colObj, "Name") ?? string.Empty).Trim();
                        if (string.IsNullOrEmpty(name))
                            continue;

                        var hashes = tryGetStringList(colObj, "BeatmapMD5Hashes");
                        collections.Add(new CollabCollectionInfo
                        {
                            Name = name,
                            BeatmapMD5Hashes = hashes
                                .Where(h => !string.IsNullOrWhiteSpace(h))
                                .Select(h => h.Trim().ToLowerInvariant())
                                .Distinct(StringComparer.OrdinalIgnoreCase)
                                .ToList(),
                        });
                    }

                    collections.Sort((a, b) => string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase));
                }
                catch
                {
                }

                var allSets = realm.DynamicApi.All("BeatmapSet").ToList();

                // First pass: count total beatmaps across active sets for accurate loaded/detected progress.
                foreach (var setObj in allSets)
                {
                    if (token.IsCancellationRequested)
                        return (results, collections, totalDetected, totalLoaded, null);

                    if (tryGetBool(setObj, "DeletePending") || tryGetBool(setObj, "Protected"))
                        continue;

                    var beatmapsList = tryGetList(setObj, "Beatmaps");
                    if (beatmapsList != null)
                        totalDetected += beatmapsList.Count;
                }

                onProgress(totalDetected, 0, 0);

                long lastReportTicks = Environment.TickCount64;

                foreach (var setObj in allSets)
                {
                    if (token.IsCancellationRequested)
                        break;

                    if (tryGetBool(setObj, "DeletePending") || tryGetBool(setObj, "Protected"))
                        continue;

                    var beatmapsList = tryGetList(setObj, "Beatmaps");
                    if (beatmapsList == null || beatmapsList.Count == 0)
                        continue;

                    DateTimeOffset dateAdded = tryGetDateTimeOffset(setObj, "DateAdded") ?? DateTimeOffset.MinValue;
                    DateTimeOffset? dateSubmitted = tryGetDateTimeOffset(setObj, "DateSubmitted");
                    DateTimeOffset? dateRanked = tryGetDateTimeOffset(setObj, "DateRanked");

                    var filesList = tryGetList(setObj, "Files");
                    var setFiles = new List<LazerFileRef>();
                    var hashToFilename = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    var filenameToDiskPath = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

                    if (filesList != null)
                    {
                        foreach (var usage in filesList)
                        {
                            string? filename = tryGetString(usage, "Filename");
                            var fileObj = tryGetObject(usage, "File");
                            string? hash = fileObj != null ? tryGetString(fileObj, "Hash") : null;

                            if (string.IsNullOrWhiteSpace(filename) || string.IsNullOrWhiteSpace(hash) || hash.Length < 2)
                                continue;

                            string diskPath = Path.Combine(filesRoot, hash[..1], hash[..2], hash);
                            if (!File.Exists(diskPath))
                                continue;

                            setFiles.Add(new LazerFileRef
                            {
                                Filename = filename,
                                DiskPath = diskPath,
                            });

                            if (!hashToFilename.ContainsKey(hash))
                                hashToFilename[hash] = filename;

                            string normName = filename.Replace('\\', '/');
                            if (!filenameToDiskPath.ContainsKey(normName))
                                filenameToDiskPath[normName] = diskPath;
                        }
                    }

                    var diffs = new List<LazerDifficultyEntry>();
                    string? setBackgroundPath = null;

                    foreach (var bmObj in beatmapsList)
                    {
                        if (token.IsCancellationRequested)
                            break;

                        totalLoaded++;

                        var rulesetObj = tryGetObject(bmObj, "Ruleset");
                        if (!isStandardRuleset(rulesetObj))
                            continue;

                        var metaObj = tryGetObject(bmObj, "Metadata");
                        string title = tryGetString(metaObj, "Title") ?? string.Empty;
                        string artist = tryGetString(metaObj, "Artist") ?? string.Empty;
                        string source = tryGetString(metaObj, "Source") ?? string.Empty;
                        string tags = tryGetString(metaObj, "Tags") ?? string.Empty;
                        string? bgFile = tryGetString(metaObj, "BackgroundFile");

                        var authorObj = metaObj != null ? tryGetObject(metaObj, "Author") : null;
                        string creator = tryGetString(authorObj, "Username") ?? string.Empty;

                        string diffName = tryGetString(bmObj, "DifficultyName") ?? "Normal";
                        string? bmHash = tryGetString(bmObj, "Hash");
                        string md5Hash = (tryGetString(bmObj, "MD5Hash") ?? string.Empty).Trim().ToLowerInvariant();
                        double starRating = tryGetDouble(bmObj, "StarRating", -1);
                        double bpm = tryGetDouble(bmObj, "BPM", 0);
                        double lengthMs = tryGetDouble(bmObj, "Length", 0);
                        DateTimeOffset? lastPlayed = tryGetDateTimeOffset(bmObj, "LastPlayed");

                        var diffObj = tryGetObject(bmObj, "Difficulty");
                        float cs = tryGetFloat(diffObj, "CircleSize", 5);
                        float ar = tryGetFloat(diffObj, "ApproachRate", 5);
                        float od = tryGetFloat(diffObj, "OverallDifficulty", 5);
                        float hp = tryGetFloat(diffObj, "DrainRate", 5);

                        string osuFileName = string.Empty;
                        if (!string.IsNullOrEmpty(bmHash) && hashToFilename.TryGetValue(bmHash, out string? exactName))
                            osuFileName = exactName;

                        string? bgDiskPath = null;
                        if (!string.IsNullOrWhiteSpace(bgFile))
                        {
                            string normBg = bgFile.Replace('\\', '/');
                            filenameToDiskPath.TryGetValue(normBg, out bgDiskPath);
                        }

                        if (string.IsNullOrEmpty(setBackgroundPath) && !string.IsNullOrEmpty(bgDiskPath))
                            setBackgroundPath = bgDiskPath;

                        diffs.Add(new LazerDifficultyEntry
                        {
                            Title = string.IsNullOrWhiteSpace(title) ? "Untitled" : title,
                            Artist = string.IsNullOrWhiteSpace(artist) ? "Unknown Artist" : artist,
                            Creator = string.IsNullOrWhiteSpace(creator) ? "Unknown Mapper" : creator,
                            DifficultyName = string.IsNullOrWhiteSpace(diffName) ? "Normal" : diffName,
                            Source = source,
                            Tags = tags,
                            OsuFileName = osuFileName,
                            MD5Hash = md5Hash,
                            StarRating = starRating,
                            CS = cs,
                            AR = ar,
                            OD = od,
                            HP = hp,
                            BPM = bpm,
                            LengthMs = lengthMs,
                            LastPlayedUtc = lastPlayed,
                            BackgroundPath = bgDiskPath,
                            SetFiles = setFiles,
                        });
                    }

                    if (diffs.Count > 0)
                    {
                        diffs.Sort((a, b) =>
                        {
                            int cmp = a.StarRating.CompareTo(b.StarRating);
                            return cmp != 0 ? cmp : string.Compare(a.DifficultyName, b.DifficultyName, StringComparison.OrdinalIgnoreCase);
                        });

                        var first = diffs[0];
                        string searchBlob = $"{first.Title} {first.Artist} {first.Creator} {first.Source} {first.Tags} {string.Join(' ', diffs.Select(d => d.DifficultyName))}";

                        results.Add(new LazerSongSetEntry
                        {
                            Title = first.Title,
                            Artist = first.Artist,
                            Creator = first.Creator,
                            Source = first.Source,
                            Tags = first.Tags,
                            DateAddedUtc = dateAdded,
                            DateSubmittedUtc = dateSubmitted,
                            DateRankedUtc = dateRanked,
                            BackgroundPath = setBackgroundPath,
                            Difficulties = diffs,
                            SearchText = searchBlob,
                        });
                    }

                    long now = Environment.TickCount64;
                    if (now - lastReportTicks >= 40)
                    {
                        lastReportTicks = now;
                        onProgress(totalDetected, totalLoaded, results.Count);
                    }
                }

                onProgress(totalDetected, totalLoaded, results.Count);
                results.Sort((a, b) => string.Compare(a.Title, b.Title, StringComparison.OrdinalIgnoreCase));
                return (results, collections, totalDetected, totalLoaded, null);
            }
            catch (Exception ex)
            {
                Logger.Error(ex, $"[osu!collab] Failed reading osu!lazer library at {lazerRoot}");
                return (results, collections, totalDetected, totalLoaded, $"Failed to read osu!lazer database: {ex.Message}");
            }
            finally
            {
                try
                {
                    if (Directory.Exists(tempDir))
                        Directory.Delete(tempDir, true);
                }
                catch
                {
                }
            }
        }

        /// <summary>
        /// Reassembles an osu!lazer beatmap set from its hash-stored files into an in-memory .osz archive
        /// and imports it cleanly into osu!colab's local library without modifying the source osu!lazer install.
        /// </summary>
        public static async Task<(BeatmapInfo? Beatmap, string? Error)> ImportLazerDifficultyAsync(
            BeatmapManager beatmapManager,
            LazerDifficultyEntry diff)
        {
            if (diff.SetFiles.Count == 0)
                return (null, "No beatmap files found for this osu!lazer beatmap.");

            var ms = new MemoryStream();

            try
            {
                using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
                {
                    var added = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    long totalBytes = 0;

                    // Prioritize .osu files first so difficulties are never dropped if the set has a huge video.
                    var orderedFiles = diff.SetFiles
                        .OrderBy(f => f.Filename.EndsWith(".osu", StringComparison.OrdinalIgnoreCase) ? 0
                            : isVideoFile(f.Filename) ? 2 : 1)
                        .ToList();

                    foreach (var fileRef in orderedFiles)
                    {
                        string entryName = fileRef.Filename.Replace('\\', '/').TrimStart('/');
                        if (string.IsNullOrWhiteSpace(entryName) || !added.Add(entryName))
                            continue;

                        if (!File.Exists(fileRef.DiskPath))
                            continue;

                        var fi = new FileInfo(fileRef.DiskPath);
                        if (isVideoFile(entryName) && totalBytes + fi.Length > max_osz_bytes)
                            continue;

                        if (totalBytes + fi.Length > max_osz_bytes && !entryName.EndsWith(".osu", StringComparison.OrdinalIgnoreCase))
                            continue;

                        var entry = zip.CreateEntry(entryName, CompressionLevel.NoCompression);
                        using var dst = entry.Open();
                        using var src = File.OpenRead(fileRef.DiskPath);
                        await src.CopyToAsync(dst).ConfigureAwait(false);
                        totalBytes += fi.Length;
                    }
                }

                ms.Position = 0;

                string safeTitle = sanitizeFilename($"{diff.Artist} - {diff.Title}");
                var task = new ImportTask(ms, $"{safeTitle}.osz");
                var imported = await beatmapManager.Import(task, new ImportParameters { ImportImmediately = true }).ConfigureAwait(false);

                if (imported == null)
                    return (null, $"Failed to import osu!lazer beatmap \"{diff.Title}\".");

                BeatmapInfo? target = imported.PerformRead(set =>
                {
                    var standardDiffs = set.Beatmaps.Where(b => b.Ruleset.OnlineID == 0).ToList();
                    if (standardDiffs.Count == 0)
                        return null;

                    if (!string.IsNullOrWhiteSpace(diff.OsuFileName))
                    {
                        var byFile = standardDiffs.FirstOrDefault(b =>
                            string.Equals(b.File?.Filename, diff.OsuFileName, StringComparison.OrdinalIgnoreCase));
                        if (byFile != null)
                            return byFile.Detach();
                    }

                    var byName = standardDiffs.FirstOrDefault(b =>
                        string.Equals(b.DifficultyName, diff.DifficultyName, StringComparison.OrdinalIgnoreCase));
                    if (byName != null)
                        return byName.Detach();

                    return standardDiffs.OrderBy(b => b.StarRating).First().Detach();
                });

                if (target == null)
                    return (null, "No osu!standard difficulty found in that osu!lazer beatmap.");

                return (target, null);
            }
            catch (Exception ex)
            {
                Logger.Error(ex, $"[osu!colab] Failed to import osu!lazer beatmap {diff.Title}");
                return (null, $"Import failed: {ex.Message}");
            }
        }

        private static bool isValidLazerDataFolder(string path)
            => Directory.Exists(path)
               && File.Exists(Path.Combine(path, "client.realm"))
               && Directory.Exists(Path.Combine(path, "files"));

        private static string? tryReadStorageIniFullPath(string folderPath)
        {
            try
            {
                string iniPath = Path.Combine(folderPath, "storage.ini");
                if (!File.Exists(iniPath))
                    return null;

                foreach (string line in File.ReadLines(iniPath))
                {
                    string trimmed = line.Trim();
                    int eq = trimmed.IndexOf('=');
                    if (eq <= 0)
                        continue;

                    string key = trimmed[..eq].Trim();
                    if (string.Equals(key, "FullPath", StringComparison.OrdinalIgnoreCase))
                    {
                        string value = trimmed[(eq + 1)..].Trim();
                        if (!string.IsNullOrEmpty(value) && Directory.Exists(value))
                            return value;
                    }
                }
            }
            catch
            {
            }

            return null;
        }

        private static bool isStandardRuleset(IRealmObjectBase? rulesetObj)
        {
            if (rulesetObj == null)
                return false;

            try
            {
                int onlineId = rulesetObj.DynamicApi.Get<int>("OnlineID");
                if (onlineId == 0)
                    return true;
            }
            catch
            {
            }

            string? shortName = tryGetString(rulesetObj, "ShortName");
            return string.Equals(shortName, "osu", StringComparison.OrdinalIgnoreCase);
        }

        private static bool tryGetBool(IRealmObjectBase obj, string prop)
        {
            try { return obj.DynamicApi.Get<bool>(prop); }
            catch { return false; }
        }

        private static string? tryGetString(IRealmObjectBase? obj, string prop)
        {
            if (obj == null)
                return null;

            try { return obj.DynamicApi.Get<string?>(prop); }
            catch { return null; }
        }

        private static IRealmObjectBase? tryGetObject(IRealmObjectBase obj, string prop)
        {
            try { return obj.DynamicApi.Get<IRealmObjectBase?>(prop); }
            catch { return null; }
        }

        private static IList<IRealmObjectBase>? tryGetList(IRealmObjectBase obj, string prop)
        {
            try { return obj.DynamicApi.GetList<IRealmObjectBase>(prop); }
            catch { return null; }
        }

        private static IList<string> tryGetStringList(IRealmObjectBase obj, string prop)
        {
            try { return obj.DynamicApi.GetList<string>(prop); }
            catch { return Array.Empty<string>(); }
        }

        private static double tryGetDouble(IRealmObjectBase? obj, string prop, double fallback)
        {
            if (obj == null)
                return fallback;

            try { return obj.DynamicApi.Get<double>(prop); }
            catch { return fallback; }
        }

        private static float tryGetFloat(IRealmObjectBase? obj, string prop, float fallback)
        {
            if (obj == null)
                return fallback;

            try { return obj.DynamicApi.Get<float>(prop); }
            catch { return fallback; }
        }

        private static DateTimeOffset? tryGetDateTimeOffset(IRealmObjectBase? obj, string prop)
        {
            if (obj == null)
                return null;

            try { return obj.DynamicApi.Get<DateTimeOffset?>(prop); }
            catch
            {
                try { return obj.DynamicApi.Get<DateTimeOffset>(prop); }
                catch { return null; }
            }
        }

        private static bool isVideoFile(string name)
        {
            string ext = Path.GetExtension(name);
            return ext.Equals(".mp4", StringComparison.OrdinalIgnoreCase)
                   || ext.Equals(".avi", StringComparison.OrdinalIgnoreCase)
                   || ext.Equals(".flv", StringComparison.OrdinalIgnoreCase)
                   || ext.Equals(".mkv", StringComparison.OrdinalIgnoreCase)
                   || ext.Equals(".wmv", StringComparison.OrdinalIgnoreCase)
                   || ext.Equals(".webm", StringComparison.OrdinalIgnoreCase)
                   || ext.Equals(".mov", StringComparison.OrdinalIgnoreCase);
        }

        private static string normalizePath(string path)
        {
            try { return Path.GetFullPath(path).TrimEnd('\\', '/'); }
            catch { return path; }
        }

        private static string sanitizeFilename(string raw)
        {
            char[] invalid = Path.GetInvalidFileNameChars();
            var chars = raw.Select(c => Array.IndexOf(invalid, c) >= 0 ? '_' : c).ToArray();
            string clean = new string(chars).Trim();
            return string.IsNullOrEmpty(clean) ? "lazer-beatmap" : clean;
        }
    }
}
