// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using osu.Framework.Logging;
using osu.Game.Beatmaps;
using osu.Game.Database;
using osu.Game.Skinning;

namespace osu.Game.Screens.Edit.Collab
{
    /// <summary>
    /// Native Windows Explorer file selection dialog (comdlg32 GetOpenFileNameW) and non-destructive
    /// osu!standard beatmap / skin import helpers.
    /// </summary>
    public static class CollabNativeFileDialog
    {
        private const int ofn_explorer = 0x00080000;
        private const int ofn_filemustexist = 0x00001000;
        private const int ofn_pathmustexist = 0x00000800;
        private const int ofn_nochangedir = 0x00000008;

        private static readonly HashSet<string> sibling_asset_extensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".mp3", ".ogg", ".wav", ".jpg", ".jpeg", ".png", ".osb"
        };

        private static string getDefaultInitialDirectory()
        {
            string downloads = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
            return Directory.Exists(downloads) ? downloads : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        }

        public static Task<string?> PickBeatmapFileAsync() =>
            showOpenFileDialogAsync(
                "Import Beatmap (osu!standard)",
                "osu! Beatmaps (*.osz;*.olz;*.osu)\0*.osz;*.olz;*.osu\0All Files (*.*)\0*.*\0\0",
                getDefaultInitialDirectory());

        public static Task<string?> PickSkinFileAsync() =>
            showOpenFileDialogAsync(
                "Import osu! Skin",
                "osu! Skins (*.osk)\0*.osk\0All Files (*.*)\0*.*\0\0",
                getDefaultInitialDirectory());

        public static Task<string?> PickFolderAsync(string title, string? initialDir = null)
        {
            var tcs = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);

            if (!OperatingSystem.IsWindows())
            {
                tcs.TrySetResult(null);
                return tcs.Task;
            }

            var thread = new Thread(() =>
            {
                try
                {
                    var dialog = (IFileOpenDialog)new FileOpenDialogCom();
                    dialog.GetOptions(out uint options);
                    dialog.SetOptions(options | fos_pickfolders | fos_forcefilesystem | fos_pathmustexist);
                    dialog.SetTitle(title);

                    if (!string.IsNullOrEmpty(initialDir) && Directory.Exists(initialDir))
                    {
                        var shellItemGuid = typeof(IShellItem).GUID;
                        if (SHCreateItemFromParsingName(initialDir, IntPtr.Zero, ref shellItemGuid, out IShellItem? folderItem) == 0 && folderItem != null)
                            dialog.SetFolder(folderItem);
                    }

                    int hr = dialog.Show(IntPtr.Zero);
                    if (hr == 0)
                    {
                        dialog.GetResult(out IShellItem item);
                        item.GetDisplayName(sigdn_filesyspath, out string path);
                        tcs.TrySetResult(string.IsNullOrWhiteSpace(path) ? null : path);
                    }
                    else
                    {
                        tcs.TrySetResult(null);
                    }
                }
                catch (Exception ex)
                {
                    Logger.Error(ex, "[osu!colab] Native folder dialog failed");
                    tcs.TrySetResult(null);
                }
            })
            {
                IsBackground = true,
                Name = "CollabNativeFolderDialog",
            };

            if (OperatingSystem.IsWindows())
                thread.SetApartmentState(ApartmentState.STA);

            thread.Start();
            return tcs.Task;
        }

        private static string getSongsFolderConfigPath() =>
            Path.Combine(CollabLocalFiles.GetLocalDataDirectory(), "songs-folder.txt");

        public static string? TryDetectStableSongsFolder()
        {
            string localAppDataSongs = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "osu!", "Songs");
            if (Directory.Exists(localAppDataSongs))
                return localAppDataSongs;

            return null;
        }

        public static string? GetSavedOrDetectedSongsFolder()
        {
            try
            {
                string cfgPath = getSongsFolderConfigPath();
                if (File.Exists(cfgPath))
                {
                    string saved = File.ReadAllText(cfgPath).Trim();
                    if (!string.IsNullOrEmpty(saved) && Directory.Exists(saved))
                        return saved;
                }
            }
            catch
            {
            }

            string? stable = TryDetectStableSongsFolder();
            if (!string.IsNullOrEmpty(stable))
                return stable;

            string? lazer = CollabLazerLibraryReader.TryDetectLazerDataFolder();
            if (!string.IsNullOrEmpty(lazer))
                return lazer;

            return null;
        }

        public static void SaveSongsFolder(string folderPath)
        {
            try
            {
                File.WriteAllText(getSongsFolderConfigPath(), folderPath);
            }
            catch (Exception ex)
            {
                Logger.Error(ex, "[osu!colab] Failed to save songs folder preference");
            }
        }

        private static Task<string?> showOpenFileDialogAsync(string title, string filter, string? initialDir)
        {
            var tcs = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);

            if (!OperatingSystem.IsWindows())
            {
                tcs.TrySetResult(null);
                return tcs.Task;
            }

            var thread = new Thread(() =>
            {
                const int max_chars = 4096;
                IntPtr fileBuffer = Marshal.AllocHGlobal(max_chars * sizeof(char));

                try
                {
                    Marshal.WriteInt16(fileBuffer, 0);

                    var ofn = new OpenFileName
                    {
                        lStructSize = Marshal.SizeOf<OpenFileName>(),
                        hwndOwner = IntPtr.Zero,
                        lpstrFilter = filter,
                        nFilterIndex = 1,
                        lpstrFile = fileBuffer,
                        nMaxFile = max_chars,
                        lpstrInitialDir = initialDir,
                        lpstrTitle = title,
                        Flags = ofn_explorer | ofn_filemustexist | ofn_pathmustexist | ofn_nochangedir,
                    };

                    bool ok = GetOpenFileNameW(ref ofn);
                    string? path = ok ? Marshal.PtrToStringUni(fileBuffer) : null;
                    tcs.TrySetResult(string.IsNullOrWhiteSpace(path) ? null : path);
                }
                catch (Exception ex)
                {
                    Logger.Error(ex, "[osu!colab] Native file dialog failed");
                    tcs.TrySetResult(null);
                }
                finally
                {
                    Marshal.FreeHGlobal(fileBuffer);
                }
            })
            {
                IsBackground = true,
                Name = "CollabNativeFileDialog",
            };

            if (OperatingSystem.IsWindows())
                thread.SetApartmentState(ApartmentState.STA);

            thread.Start();
            return tcs.Task;
        }

        /// <summary>
        /// Imports a .osz, .olz, or .osu file non-destructively (original file on disk is never deleted)
        /// and returns the detached osu!standard <see cref="BeatmapInfo"/>, or an error message if unavailable.
        /// </summary>
        public static async Task<(BeatmapInfo? Beatmap, string? Error)> ImportStandardBeatmapAsync(BeatmapManager beatmapManager, string filePath)
        {
            var file = new FileInfo(filePath);
            if (!file.Exists)
                return (null, $"File not found: {file.Name}");

            string ext = file.Extension.ToLowerInvariant();
            if (ext != ".osz" && ext != ".olz" && ext != ".osu")
                return (null, $"Unsupported file type: {ext} (use .osz, .olz, or .osu)");

            MemoryStream stream;
            string archiveName;

            if (ext == ".osu")
            {
                stream = packageSingleOsuAsOsz(file);
                archiveName = $"{Path.GetFileNameWithoutExtension(file.Name)}.osz";
            }
            else
            {
                byte[] bytes = await File.ReadAllBytesAsync(file.FullName).ConfigureAwait(false);
                stream = new MemoryStream(bytes, writable: false);
                archiveName = file.Name;
            }

            // Stream-based ImportTask guarantees osu!lazer never deletes the original file on disk.
            var task = new ImportTask(stream, archiveName);
            var imported = await beatmapManager.Import(task, new ImportParameters { ImportImmediately = true }).ConfigureAwait(false);

            if (imported == null)
                return (null, $"Failed to import {file.Name}. Check that it is a valid osu! beatmap.");

            BeatmapInfo? targetBeatmap = imported.PerformRead(set =>
            {
                var standardDiffs = set.Beatmaps.Where(b => b.Ruleset.OnlineID == 0).ToList();
                if (standardDiffs.Count == 0)
                    return null;

                if (ext == ".osu")
                {
                    var match = standardDiffs.FirstOrDefault(b =>
                        string.Equals(b.File?.Filename, file.Name, StringComparison.OrdinalIgnoreCase));
                    if (match != null)
                        return match.Detach();
                }

                return standardDiffs.OrderBy(b => b.StarRating).First().Detach();
            });

            if (targetBeatmap == null)
                return (null, "No osu!standard difficulties found in that beatmap (osu!colab is osu!standard only).");

            return (targetBeatmap, null);
        }

        /// <summary>
        /// Imports a .osk skin non-destructively (original file on disk is never deleted) and returns it.
        /// </summary>
        public static async Task<(Live<SkinInfo>? Skin, string? Error)> ImportSkinAsync(SkinManager skinManager, string filePath)
        {
            var file = new FileInfo(filePath);
            if (!file.Exists)
                return (null, $"File not found: {file.Name}");

            if (!string.Equals(file.Extension, ".osk", StringComparison.OrdinalIgnoreCase))
                return (null, $"Unsupported skin file: {file.Extension} (use .osk)");

            byte[] bytes = await File.ReadAllBytesAsync(file.FullName).ConfigureAwait(false);
            var stream = new MemoryStream(bytes, writable: false);
            var task = new ImportTask(stream, file.Name);
            var imported = await skinManager.Import(task, new ImportParameters { ImportImmediately = true }).ConfigureAwait(false);

            if (imported == null)
                return (null, $"Failed to import skin {file.Name}.");

            return (imported, null);
        }

        /// <summary>
        /// Parses an osu! [Events] line (event type 0 = Background) and returns the unquoted relative path.
        /// </summary>
        public static string? TryParseBackgroundEventLine(string line)
        {
            if (string.IsNullOrWhiteSpace(line) || line.StartsWith("//", StringComparison.Ordinal))
                return null;

            string[] parts = line.Split(',');
            if (parts.Length < 3)
                return null;

            string eventType = parts[0].Trim();
            if (!string.Equals(eventType, "0", StringComparison.Ordinal) && !string.Equals(eventType, "Background", StringComparison.OrdinalIgnoreCase))
                return null;

            string rawPath = parts[2].Trim().Trim('"');
            return string.IsNullOrWhiteSpace(rawPath) ? null : rawPath;
        }

        private static MemoryStream packageSingleOsuAsOsz(FileInfo osuFile)
        {
            var ms = new MemoryStream();

            using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
            {
                var addedEntries = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                addFileToZip(zip, osuFile, osuFile.Name, addedEntries);

                long totalBytes = osuFile.Length;
                const long max_bytes = 128L * 1024 * 1024;

                if (osuFile.Directory != null)
                {
                    string folderRoot = osuFile.Directory.FullName;

                    // Prioritize referenced audio + background files so they are never omitted or missed in subfolders.
                    foreach (string relPath in extractPrimaryAssetsFromOsu(osuFile.FullName))
                    {
                        string? resolved = resolveSafeRelativePath(folderRoot, relPath);
                        if (resolved == null)
                            continue;

                        var assetFile = new FileInfo(resolved);
                        if (!assetFile.Exists)
                            continue;

                        string entryName = Path.GetRelativePath(folderRoot, assetFile.FullName).Replace('\\', '/');
                        if (addFileToZip(zip, assetFile, entryName, addedEntries))
                            totalBytes += assetFile.Length;
                    }

                    foreach (var sibling in osuFile.Directory.EnumerateFiles("*", SearchOption.AllDirectories))
                    {
                        if (string.Equals(sibling.FullName, osuFile.FullName, StringComparison.OrdinalIgnoreCase))
                            continue;

                        if (!sibling_asset_extensions.Contains(sibling.Extension))
                            continue;

                        if (totalBytes + sibling.Length > max_bytes)
                            continue;

                        string entryName = Path.GetRelativePath(folderRoot, sibling.FullName).Replace('\\', '/');
                        if (addFileToZip(zip, sibling, entryName, addedEntries))
                            totalBytes += sibling.Length;
                    }
                }
            }

            ms.Position = 0;
            return ms;
        }

        private static IEnumerable<string> extractPrimaryAssetsFromOsu(string osuPath)
        {
            var results = new List<string>();

            try
            {
                using var reader = new StreamReader(osuPath);
                string section = string.Empty;
                string? line;

                while ((line = reader.ReadLine()) != null)
                {
                    string trimmed = line.Trim();
                    if (trimmed.Length == 0 || trimmed.StartsWith("//", StringComparison.Ordinal))
                        continue;

                    if (trimmed[0] == '[' && trimmed[^1] == ']')
                    {
                        section = trimmed;
                        if (string.Equals(section, "[TimingPoints]", StringComparison.OrdinalIgnoreCase)
                            || string.Equals(section, "[HitObjects]", StringComparison.OrdinalIgnoreCase))
                        {
                            break;
                        }

                        continue;
                    }

                    if (string.Equals(section, "[General]", StringComparison.OrdinalIgnoreCase))
                    {
                        int colon = trimmed.IndexOf(':');
                        if (colon > 0 && string.Equals(trimmed[..colon].Trim(), "AudioFilename", StringComparison.OrdinalIgnoreCase))
                        {
                            string audio = trimmed[(colon + 1)..].Trim();
                            if (!string.IsNullOrEmpty(audio))
                                results.Add(audio);
                        }
                    }
                    else if (string.Equals(section, "[Events]", StringComparison.OrdinalIgnoreCase))
                    {
                        string? bg = TryParseBackgroundEventLine(trimmed);
                        if (!string.IsNullOrEmpty(bg))
                        {
                            results.Add(bg);
                            break;
                        }
                    }
                }
            }
            catch
            {
            }

            return results;
        }

        private static string? resolveSafeRelativePath(string rootDir, string relativePath)
        {
            try
            {
                string fullRoot = Path.GetFullPath(rootDir);
                string normalized = relativePath.Replace('/', Path.DirectorySeparatorChar).Replace('\\', Path.DirectorySeparatorChar);
                string combined = Path.GetFullPath(Path.Combine(fullRoot, normalized));
                return combined.StartsWith(fullRoot, StringComparison.OrdinalIgnoreCase) ? combined : null;
            }
            catch
            {
                return null;
            }
        }

        private static bool addFileToZip(ZipArchive zip, FileInfo file, string entryName, HashSet<string> addedEntries)
        {
            if (!addedEntries.Add(entryName))
                return false;

            var entry = zip.CreateEntry(entryName, CompressionLevel.NoCompression);
            using var entryStream = entry.Open();
            using var fs = File.OpenRead(file.FullName);
            fs.CopyTo(entryStream);
            return true;
        }

        [DllImport("comdlg32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool GetOpenFileNameW(ref OpenFileName ofn);

        private const uint fos_pickfolders = 0x00000020;
        private const uint fos_forcefilesystem = 0x00000040;
        private const uint fos_pathmustexist = 0x00000800;
        private const uint sigdn_filesyspath = 0x80058000;

        [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
        private static extern int SHCreateItemFromParsingName(
            [MarshalAs(UnmanagedType.LPWStr)] string pszPath,
            IntPtr pbc,
            ref Guid riid,
            [MarshalAs(UnmanagedType.Interface)] out IShellItem? ppv);

        [ComImport]
        [Guid("DC1C5A9C-E88A-4DDE-A5A1-60F82A20AEF7")]
        private class FileOpenDialogCom
        {
        }

        [ComImport]
        [Guid("42F85136-DB7E-439C-85F1-E4075D135FC8")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IFileOpenDialog
        {
            [PreserveSig] int Show(IntPtr hwndOwner);
            void SetFileTypes();
            void SetFileTypeIndex();
            void GetFileTypeIndex();
            void Advise();
            void Unadvise();
            void SetOptions(uint fos);
            void GetOptions(out uint pfos);
            void SetDefaultFolder(IShellItem psi);
            void SetFolder(IShellItem psi);
            void GetFolder(out IShellItem ppsi);
            void GetCurrentSelection(out IShellItem ppsi);
            void SetFileName([MarshalAs(UnmanagedType.LPWStr)] string pszName);
            void GetFileName([MarshalAs(UnmanagedType.LPWStr)] out string pszName);
            void SetTitle([MarshalAs(UnmanagedType.LPWStr)] string pszTitle);
            void SetOkButtonLabel([MarshalAs(UnmanagedType.LPWStr)] string pszText);
            void SetFileNameLabel([MarshalAs(UnmanagedType.LPWStr)] string pszLabel);
            void GetResult(out IShellItem ppsi);
        }

        [ComImport]
        [Guid("43826D1E-E718-42EE-BC55-A1E261C37BFE")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IShellItem
        {
            void BindToHandler();
            void GetParent();
            void GetDisplayName(uint sigdnName, [MarshalAs(UnmanagedType.LPWStr)] out string ppszName);
            void GetAttributes();
            void Compare();
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct OpenFileName
        {
            public int lStructSize;
            public IntPtr hwndOwner;
            public IntPtr hInstance;
            [MarshalAs(UnmanagedType.LPWStr)]
            public string lpstrFilter;
            [MarshalAs(UnmanagedType.LPWStr)]
            public string? lpstrCustomFilter;
            public int nMaxCustFilter;
            public int nFilterIndex;
            public IntPtr lpstrFile;
            public int nMaxFile;
            public IntPtr lpstrFileTitle;
            public int nMaxFileTitle;
            [MarshalAs(UnmanagedType.LPWStr)]
            public string? lpstrInitialDir;
            [MarshalAs(UnmanagedType.LPWStr)]
            public string? lpstrTitle;
            public int Flags;
            public short nFileOffset;
            public short nFileExtension;
            [MarshalAs(UnmanagedType.LPWStr)]
            public string? lpstrDefExt;
            public IntPtr lCustData;
            public IntPtr lpfnHook;
            [MarshalAs(UnmanagedType.LPWStr)]
            public string? lpTemplateName;
            public IntPtr pvReserved;
            public int dwReserved;
            public int FlagsEx;
        }
    }
}
