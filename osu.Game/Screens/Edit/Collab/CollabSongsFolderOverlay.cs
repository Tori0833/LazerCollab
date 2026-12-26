// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using osu.Framework.Allocation;
using osu.Framework.Extensions.Color4Extensions;
using osu.Framework.Graphics;
using osu.Framework.Graphics.Colour;
using osu.Framework.Graphics.Containers;
using osu.Framework.Graphics.Shapes;
using osu.Framework.Graphics.Sprites;
using osu.Framework.Graphics.Textures;
using osu.Framework.Graphics.UserInterface;
using osu.Framework.Input.Events;
using osu.Framework.IO.Stores;
using osu.Framework.Logging;
using osu.Framework.Platform;
using osu.Game.Beatmaps;
using osu.Game.Graphics;
using osu.Game.Graphics.Containers;
using osu.Game.Graphics.Sprites;
using osu.Game.Graphics.UserInterface;
using osu.Game.Graphics.UserInterfaceV2;
using osu.Game.Overlays;
using osu.Game.Overlays.Notifications;
using osu.Game.Screens.Select.Filter;
using osuTK;
using osuTK.Graphics;
using osuTK.Input;

namespace osu.Game.Screens.Edit.Collab
{
    /// <summary>
    /// Native osu!lazer modal overlay that scans an osu!stable Songs folder or osu!lazer library,
    /// detects collections, star ratings, and difficulty attributes, supports osu!lazer sorting and
    /// live search, and opens any selected osu!standard difficulty directly in the editor.
    /// </summary>
    public partial class CollabSongsFolderOverlay : FocusedOverlayContainer
    {
        private const int max_rendered_songs = 120;
        private const int cache_schema_version = 2;
        private const string all_collections_key = "__all__";

        // Shared in-memory cache so reopening the overlay or switching beatmaps never triggers a full rescan.
        private static readonly object cache_lock = new object();
        private static string? cachedFolderPath;
        private static bool cachedIsLazer;
        private static List<SongFolderEntry>? cachedSongs;
        private static List<CollabCollectionInfo>? cachedCollections;
        private static int cachedDetectedBeatmaps;
        private static int cachedLoadedBeatmaps;

        private readonly Action<BeatmapInfo> onBeatmapSelected;
        private readonly Action? onCancelled;
        private bool suppressCancelOnHide;

        [Resolved]
        private BeatmapManager beatmapManager { get; set; } = null!;

        [Resolved]
        private OverlayColourProvider colourProvider { get; set; } = null!;

        [Resolved]
        private OsuColour colours { get; set; } = null!;

        [Resolved]
        private GameHost host { get; set; } = null!;

        [Resolved(canBeNull: true)]
        private INotificationOverlay? notifications { get; set; }

        private LargeTextureStore? localPanelTextures;

        private Container panel = null!;
        private TruncatingSpriteText folderPathLabel = null!;
        private OsuTextBox searchBox = null!;
        private SlimEnumDropdown<SortMode> sortDropdown = null!;
        private RoundedButton sortDirButton = null!;
        private SlimStringDropdown collectionDropdown = null!;
        private FillFlowContainer listFlow = null!;
        private OsuSpriteText statusText = null!;
        private Box progressBar = null!;

        private SortMode currentSortMode = SortMode.Title;
        private bool sortDescending;
        private string selectedCollectionName = all_collections_key;
        private bool suppressDropdownEvents;

        private string? currentFolderPath;
        private bool isLazerSource;
        private List<SongFolderEntry> allSongs = new List<SongFolderEntry>();
        private List<CollabCollectionInfo> allCollections = new List<CollabCollectionInfo>();
        private readonly Dictionary<string, HashSet<string>> collectionHashLookup = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, List<string>> md5ToCollectionNames = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        private int totalDetectedBeatmaps;
        private int totalLoadedBeatmaps;
        private CancellationTokenSource? scanCts;
        private bool isScanning;
        private bool isOpening;

        public CollabSongsFolderOverlay(Action<BeatmapInfo> onBeatmapSelected, Action? onCancelled = null)
        {
            this.onBeatmapSelected = onBeatmapSelected;
            this.onCancelled = onCancelled;
            RelativeSizeAxes = Axes.Both;
            Depth = -100;
        }

        public void HideSilently()
        {
            suppressCancelOnHide = true;
            Hide();
        }

        protected override bool BlockPositionalInput => State.Value == Visibility.Visible;
        protected override bool BlockNonPositionalInput => State.Value == Visibility.Visible;

        [BackgroundDependencyLoader]
        private void load()
        {
            currentFolderPath = CollabNativeFileDialog.GetSavedOrDetectedSongsFolder();
            localPanelTextures = new LargeTextureStore(
                host.Renderer,
                new BeatmapPanelBackgroundTextureLoaderStore(host.CreateTextureLoaderStore(new AbsoluteFileResourceStore())));

            InternalChildren = new Drawable[]
            {
                new ClickableBackdrop(Hide),
                panel = new Container
                {
                    Anchor = Anchor.Centre,
                    Origin = Anchor.Centre,
                    Size = new Vector2(960, 640),
                    Masking = true,
                    CornerRadius = 10,
                    BorderThickness = 1.5f,
                    BorderColour = colourProvider.Background1,
                    Children = new Drawable[]
                    {
                        new Box
                        {
                            RelativeSizeAxes = Axes.Both,
                            Colour = colourProvider.Background4,
                        },
                        // Beatmap list body (padded below header + search/sort/collection bar and above status bar)
                        new Container
                        {
                            RelativeSizeAxes = Axes.Both,
                            Padding = new MarginPadding { Top = 148, Bottom = 36, Horizontal = 14 },
                            Child = new OsuScrollContainer
                            {
                                RelativeSizeAxes = Axes.Both,
                                Child = listFlow = new FillFlowContainer
                                {
                                    RelativeSizeAxes = Axes.X,
                                    AutoSizeAxes = Axes.Y,
                                    Direction = FillDirection.Vertical,
                                    Spacing = new Vector2(0, 8),
                                    Padding = new MarginPadding { Bottom = 10 },
                                }
                            }
                        },
                        // Bottom status bar
                        new Container
                        {
                            Anchor = Anchor.BottomLeft,
                            Origin = Anchor.BottomLeft,
                            RelativeSizeAxes = Axes.X,
                            Height = 36,
                            Children = new Drawable[]
                            {
                                new Box
                                {
                                    RelativeSizeAxes = Axes.Both,
                                    Colour = colourProvider.Background5,
                                },
                                progressBar = new Box
                                {
                                    Anchor = Anchor.TopLeft,
                                    Origin = Anchor.TopLeft,
                                    RelativeSizeAxes = Axes.X,
                                    Width = 0,
                                    Height = 2.5f,
                                    Colour = colourProvider.Highlight1,
                                },
                                statusText = new OsuSpriteText
                                {
                                    Anchor = Anchor.CentreLeft,
                                    Origin = Anchor.CentreLeft,
                                    Margin = new MarginPadding { Left = 16 },
                                    Font = OsuFont.Default.With(size: 12),
                                    Colour = colourProvider.Light2,
                                }
                            }
                        },
                        // Header bar
                        new Container
                        {
                            Anchor = Anchor.TopLeft,
                            Origin = Anchor.TopLeft,
                            RelativeSizeAxes = Axes.X,
                            Height = 62,
                            Children = new Drawable[]
                            {
                                new Box
                                {
                                    RelativeSizeAxes = Axes.Both,
                                    Colour = colourProvider.Background3,
                                },
                                new FillFlowContainer
                                {
                                    Anchor = Anchor.CentreLeft,
                                    Origin = Anchor.CentreLeft,
                                    Width = 510,
                                    AutoSizeAxes = Axes.Y,
                                    Direction = FillDirection.Vertical,
                                    Padding = new MarginPadding { Left = 18 },
                                    Spacing = new Vector2(0, 2),
                                    Children = new Drawable[]
                                    {
                                        new OsuSpriteText
                                        {
                                            Text = "Open Beatmap Library (osu!stable & osu!lazer)",
                                            Font = OsuFont.TorusAlternate.With(size: 16, weight: FontWeight.Bold),
                                            Colour = colourProvider.Highlight1,
                                        },
                                        folderPathLabel = new TruncatingSpriteText
                                        {
                                            RelativeSizeAxes = Axes.X,
                                            Width = 1,
                                            Text = currentFolderPath ?? "No osu!stable Songs or osu!lazer folder selected yet",
                                            Font = OsuFont.Default.With(size: 12),
                                            Colour = colourProvider.Light3,
                                        },
                                    }
                                },
                                new FillFlowContainer
                                {
                                    Anchor = Anchor.CentreRight,
                                    Origin = Anchor.CentreRight,
                                    AutoSizeAxes = Axes.Both,
                                    Direction = FillDirection.Horizontal,
                                    Spacing = new Vector2(6, 0),
                                    Padding = new MarginPadding { Right = 14 },
                                    Children = new Drawable[]
                                    {
                                        new RoundedButton
                                        {
                                            Text = "osu!lazer",
                                            Width = 82,
                                            Height = 32,
                                            Anchor = Anchor.CentreLeft,
                                            Origin = Anchor.CentreLeft,
                                            BackgroundColour = colourProvider.Colour3,
                                            Action = switchToLazerLibrary,
                                        },
                                        new RoundedButton
                                        {
                                            Text = "osu!stable",
                                            Width = 86,
                                            Height = 32,
                                            Anchor = Anchor.CentreLeft,
                                            Origin = Anchor.CentreLeft,
                                            BackgroundColour = colourProvider.Background2,
                                            Action = switchToStableLibrary,
                                        },
                                        new RoundedButton
                                        {
                                            Text = "Folder...",
                                            Width = 82,
                                            Height = 32,
                                            Anchor = Anchor.CentreLeft,
                                            Origin = Anchor.CentreLeft,
                                            BackgroundColour = colourProvider.Background2,
                                            Action = pickSongsFolder,
                                        },
                                        new RoundedButton
                                        {
                                            Text = "Refresh",
                                            Width = 68,
                                            Height = 32,
                                            Anchor = Anchor.CentreLeft,
                                            Origin = Anchor.CentreLeft,
                                            BackgroundColour = colourProvider.Background2,
                                            Action = () => startScan(currentFolderPath, forceRescan: true),
                                        },
                                        new IconButton
                                        {
                                            Anchor = Anchor.CentreLeft,
                                            Origin = Anchor.CentreLeft,
                                            Icon = FontAwesome.Solid.Times,
                                            Action = Hide,
                                        }
                                    }
                                }
                            }
                        },
                        // Floating Search + Sort + Collection bar (Depth = -50 so open dropdown menus render cleanly over the list)
                        new Container
                        {
                            Anchor = Anchor.TopLeft,
                            Origin = Anchor.TopLeft,
                            RelativeSizeAxes = Axes.X,
                            AutoSizeAxes = Axes.Y,
                            Y = 62,
                            Depth = -50,
                            Padding = new MarginPadding { Horizontal = 14, Top = 8, Bottom = 6 },
                            Child = new FillFlowContainer
                            {
                                RelativeSizeAxes = Axes.X,
                                AutoSizeAxes = Axes.Y,
                                Direction = FillDirection.Vertical,
                                Spacing = new Vector2(0, 8),
                                Children = new Drawable[]
                                {
                                    searchBox = new OsuTextBox
                                    {
                                        RelativeSizeAxes = Axes.X,
                                        Width = 1,
                                        Height = 32,
                                        PlaceholderText = "Search by title, artist, creator, source, tags, or difficulty...",
                                        CommitOnFocusLost = false,
                                    },
                                    new FillFlowContainer
                                    {
                                        RelativeSizeAxes = Axes.X,
                                        AutoSizeAxes = Axes.Y,
                                        Direction = FillDirection.Horizontal,
                                        Spacing = new Vector2(8, 0),
                                        Children = new Drawable[]
                                        {
                                            new OsuSpriteText
                                            {
                                                Anchor = Anchor.CentreLeft,
                                                Origin = Anchor.CentreLeft,
                                                Text = "Sort by",
                                                Font = OsuFont.Default.With(size: 12, weight: FontWeight.SemiBold),
                                                Colour = colourProvider.Light2,
                                            },
                                            sortDropdown = new SlimEnumDropdown<SortMode>
                                            {
                                                Width = 165,
                                                Anchor = Anchor.CentreLeft,
                                                Origin = Anchor.CentreLeft,
                                                Current = { Value = SortMode.Title },
                                            },
                                            sortDirButton = new RoundedButton
                                            {
                                                Text = "Asc",
                                                Width = 62,
                                                Height = 25,
                                                Anchor = Anchor.CentreLeft,
                                                Origin = Anchor.CentreLeft,
                                                BackgroundColour = colourProvider.Background2,
                                                Action = toggleSortDirection,
                                            },
                                            new OsuSpriteText
                                            {
                                                Anchor = Anchor.CentreLeft,
                                                Origin = Anchor.CentreLeft,
                                                Margin = new MarginPadding { Left = 10 },
                                                Text = "Collection",
                                                Font = OsuFont.Default.With(size: 12, weight: FontWeight.SemiBold),
                                                Colour = colourProvider.Light2,
                                            },
                                            collectionDropdown = new SlimStringDropdown
                                            {
                                                Width = 260,
                                                Anchor = Anchor.CentreLeft,
                                                Origin = Anchor.CentreLeft,
                                            },
                                        }
                                    }
                                }
                            }
                        },
                    }
                }
            };

            searchBox.Current.BindValueChanged(_ =>
            {
                if (!isScanning)
                    renderList();
            });

            sortDropdown.Current.BindValueChanged(e =>
            {
                currentSortMode = e.NewValue;
                sortDescending = CollabBeatmapUiHelpers.DefaultSortDescending(currentSortMode);
                updateSortDirButtonText();

                if (!isScanning)
                    renderList();
            });

            collectionDropdown.Current.BindValueChanged(e =>
            {
                if (suppressDropdownEvents)
                    return;

                selectedCollectionName = string.IsNullOrEmpty(e.NewValue) ? all_collections_key : e.NewValue;
                if (!isScanning)
                    renderList();
            });

            rebuildCollectionDropdown();
        }

        private void toggleSortDirection()
        {
            sortDescending = !sortDescending;
            updateSortDirButtonText();
            if (!isScanning)
                renderList();
        }

        private void updateSortDirButtonText()
        {
            if (sortDirButton != null)
                sortDirButton.Text = sortDescending ? "Desc" : "Asc";
        }

        private void rebuildCollectionIndices()
        {
            collectionHashLookup.Clear();
            md5ToCollectionNames.Clear();

            foreach (var col in allCollections)
            {
                if (string.IsNullOrWhiteSpace(col.Name))
                    continue;

                var set = new HashSet<string>(col.BeatmapMD5Hashes, StringComparer.OrdinalIgnoreCase);
                collectionHashLookup[col.Name] = set;

                foreach (string md5 in set)
                {
                    if (!md5ToCollectionNames.TryGetValue(md5, out var names))
                        md5ToCollectionNames[md5] = names = new List<string>();
                    if (!names.Contains(col.Name))
                        names.Add(col.Name);
                }
            }
        }

        private void rebuildCollectionDropdown()
        {
            if (collectionDropdown == null)
                return;

            suppressDropdownEvents = true;
            try
            {
                var items = new List<string> { all_collections_key };
                var labels = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    [all_collections_key] = allCollections.Count > 0
                        ? $"All Beatmaps ({allCollections.Count} collections)"
                        : "All Beatmaps (no collections)",
                };

                foreach (var col in allCollections)
                {
                    if (string.IsNullOrWhiteSpace(col.Name) || labels.ContainsKey(col.Name))
                        continue;

                    int matchedSets = 0;
                    if (collectionHashLookup.TryGetValue(col.Name, out var hashSet) && hashSet.Count > 0)
                    {
                        foreach (var s in allSongs)
                        {
                            if (s.Difficulties.Any(d => !string.IsNullOrEmpty(d.MD5Hash) && hashSet.Contains(d.MD5Hash)))
                                matchedSets++;
                        }
                    }

                    items.Add(col.Name);
                    labels[col.Name] = $"{col.Name} ({matchedSets})";
                }

                collectionDropdown.SetItemsWithLabels(items, labels);

                if (!items.Contains(selectedCollectionName))
                    selectedCollectionName = all_collections_key;

                collectionDropdown.Current.Value = selectedCollectionName;
            }
            finally
            {
                suppressDropdownEvents = false;
            }
        }

        protected override void PopIn()
        {
            suppressCancelOnHide = false;
            this.FadeIn(160, Easing.OutQuint);
            panel.ScaleTo(0.96f).ScaleTo(1f, 200, Easing.OutQuint);

            if (string.IsNullOrEmpty(currentFolderPath))
                currentFolderPath = CollabNativeFileDialog.GetSavedOrDetectedSongsFolder();

            if (!string.IsNullOrEmpty(currentFolderPath) && allSongs.Count == 0 && !isScanning)
            {
                if (tryApplyCacheForFolder(currentFolderPath))
                {
                    updateFolderPathHeader();
                    rebuildCollectionIndices();
                    rebuildCollectionDropdown();
                    renderList();
                    return;
                }

                updateFolderPathHeader();
                startScan(currentFolderPath, forceRescan: false);
            }
            else if (!isScanning)
            {
                updateFolderPathHeader();
                renderList();
            }
        }

        private bool tryApplyCacheForFolder(string folder)
        {
            string normalizedTarget = normalizeCacheKey(CollabLazerLibraryReader.TryResolveLazerDataFolder(folder) ?? folder);

            lock (cache_lock)
            {
                if (cachedSongs != null
                    && !string.IsNullOrEmpty(cachedFolderPath)
                    && string.Equals(normalizeCacheKey(cachedFolderPath), normalizedTarget, StringComparison.OrdinalIgnoreCase))
                {
                    currentFolderPath = cachedFolderPath;
                    isLazerSource = cachedIsLazer;
                    allSongs = new List<SongFolderEntry>(cachedSongs);
                    allCollections = cachedCollections != null ? new List<CollabCollectionInfo>(cachedCollections) : new List<CollabCollectionInfo>();
                    totalDetectedBeatmaps = cachedDetectedBeatmaps;
                    totalLoadedBeatmaps = cachedLoadedBeatmaps;
                    return true;
                }
            }

            // Try fast disk cache (persists across osu!collab restarts until user clicks Refresh).
            try
            {
                string diskPath = CollabLocalFiles.SongsCachePath;
                if (!File.Exists(diskPath))
                    return false;

                string json = File.ReadAllText(diskPath);
                var disk = JsonConvert.DeserializeObject<SongsScanCachePayload>(json);
                if (disk?.Sets == null || disk.SchemaVersion < cache_schema_version || string.IsNullOrEmpty(disk.FolderPath))
                    return false;

                if (!string.Equals(normalizeCacheKey(disk.FolderPath), normalizedTarget, StringComparison.OrdinalIgnoreCase))
                    return false;

                var cols = disk.Collections ?? new List<CollabCollectionInfo>();
                saveToMemoryCache(disk.FolderPath, disk.IsLazer, disk.Sets, cols, disk.TotalDetected, disk.TotalLoaded);

                currentFolderPath = disk.FolderPath;
                isLazerSource = disk.IsLazer;
                allSongs = new List<SongFolderEntry>(disk.Sets);
                allCollections = new List<CollabCollectionInfo>(cols);
                totalDetectedBeatmaps = disk.TotalDetected;
                totalLoadedBeatmaps = disk.TotalLoaded;
                return true;
            }
            catch
            {
                return false;
            }
        }

        private static void saveToMemoryCache(string folder, bool isLazer, List<SongFolderEntry> sets, List<CollabCollectionInfo> collections, int detected, int loaded)
        {
            lock (cache_lock)
            {
                cachedFolderPath = folder;
                cachedIsLazer = isLazer;
                cachedSongs = new List<SongFolderEntry>(sets);
                cachedCollections = new List<CollabCollectionInfo>(collections);
                cachedDetectedBeatmaps = detected;
                cachedLoadedBeatmaps = loaded;
            }
        }

        private static void saveToDiskCacheAsync(string folder, bool isLazer, List<SongFolderEntry> sets, List<CollabCollectionInfo> collections, int detected, int loaded)
        {
            var payload = new SongsScanCachePayload
            {
                SchemaVersion = cache_schema_version,
                FolderPath = folder,
                IsLazer = isLazer,
                TotalDetected = detected,
                TotalLoaded = loaded,
                Sets = sets,
                Collections = collections,
            };

            _ = Task.Run(() =>
            {
                try
                {
                    File.WriteAllText(CollabLocalFiles.SongsCachePath, JsonConvert.SerializeObject(payload, Formatting.None));
                }
                catch
                {
                }
            });
        }

        private static string normalizeCacheKey(string path)
        {
            try { return Path.GetFullPath(path).TrimEnd('\\', '/'); }
            catch { return path.TrimEnd('\\', '/'); }
        }

        private void updateFolderPathHeader()
        {
            if (string.IsNullOrEmpty(currentFolderPath))
            {
                folderPathLabel.Text = "No folder selected — click osu!lazer, osu!stable, or Folder...";
                return;
            }

            string tag = isLazerSource ? "[osu!lazer]" : "[osu!stable]";
            folderPathLabel.Text = $"{tag}  {currentFolderPath}";
        }

        private void switchToLazerLibrary()
        {
            string? detected = CollabLazerLibraryReader.TryDetectLazerDataFolder();
            if (!string.IsNullOrEmpty(detected))
            {
                CollabNativeFileDialog.SaveSongsFolder(detected);
                currentFolderPath = detected;
                startScan(detected);
                return;
            }

            pickSongsFolder("Select your osu!lazer data folder (contains client.realm & files/)");
        }

        private void switchToStableLibrary()
        {
            string? detected = CollabNativeFileDialog.TryDetectStableSongsFolder();
            if (!string.IsNullOrEmpty(detected))
            {
                CollabNativeFileDialog.SaveSongsFolder(detected);
                currentFolderPath = detected;
                startScan(detected);
                return;
            }

            pickSongsFolder("Select your osu!stable Songs folder");
        }

        protected override void PopOut()
        {
            this.FadeOut(140, Easing.OutQuint);

            if (!suppressCancelOnHide)
                onCancelled?.Invoke();

            suppressCancelOnHide = false;
        }

        protected override bool OnKeyDown(KeyDownEvent e)
        {
            if (e.Key == Key.Escape)
            {
                Hide();
                return true;
            }

            return base.OnKeyDown(e);
        }

        private void pickSongsFolder() => pickSongsFolder("Select your osu!stable Songs folder or osu!lazer data folder");

        private void pickSongsFolder(string dialogTitle)
        {
            Task.Run(async () =>
            {
                string? folder = await CollabNativeFileDialog.PickFolderAsync(dialogTitle, currentFolderPath).ConfigureAwait(false);
                if (string.IsNullOrEmpty(folder) || !Directory.Exists(folder))
                    return;

                CollabNativeFileDialog.SaveSongsFolder(folder);
                Schedule(() =>
                {
                    currentFolderPath = folder;
                    startScan(folder);
                });
            });
        }

        private void startScan(string? folder, bool forceRescan = false)
        {
            scanCts?.Cancel();
            scanCts?.Dispose();
            scanCts = null;

            if (string.IsNullOrEmpty(folder) || !Directory.Exists(folder))
            {
                isScanning = false;
                isLazerSource = false;
                allSongs.Clear();
                allCollections.Clear();
                rebuildCollectionIndices();
                rebuildCollectionDropdown();
                totalDetectedBeatmaps = 0;
                totalLoadedBeatmaps = 0;
                setProgress(0);
                updateFolderPathHeader();
                renderList();
                setStatus("Choose your osu!stable Songs folder or osu!lazer data folder.", colourProvider.Light3);
                return;
            }

            if (!forceRescan && tryApplyCacheForFolder(folder))
            {
                isScanning = false;
                setProgress(0);
                updateFolderPathHeader();
                rebuildCollectionIndices();
                rebuildCollectionDropdown();
                renderList();
                return;
            }

            string? resolvedLazerRoot = CollabLazerLibraryReader.TryResolveLazerDataFolder(folder);
            isLazerSource = resolvedLazerRoot != null;
            if (resolvedLazerRoot != null)
                currentFolderPath = resolvedLazerRoot;

            updateFolderPathHeader();

            var cts = new CancellationTokenSource();
            scanCts = cts;
            isScanning = true;
            totalDetectedBeatmaps = 0;
            totalLoadedBeatmaps = 0;
            allSongs.Clear();
            allCollections.Clear();
            selectedCollectionName = all_collections_key;
            listFlow.Clear();
            setProgress(0);
            setStatus(
                isLazerSource
                    ? "Reading osu!lazer client.realm snapshot (read-only)..."
                    : "Reading osu!stable database & detecting beatmaps...",
                new Color4(255, 217, 102, 255));

            if (resolvedLazerRoot != null)
            {
                string lazerDir = resolvedLazerRoot;
                Task.Run(() =>
                {
                    var outcome = CollabLazerLibraryReader.ScanLazerLibrary(lazerDir, cts.Token, (detected, loaded, standardSets) =>
                    {
                        if (cts.IsCancellationRequested)
                            return;

                        Schedule(() =>
                        {
                            if (cts.IsCancellationRequested)
                                return;

                            float fraction = detected > 0 ? Math.Clamp((float)loaded / detected, 0f, 1f) : 0f;
                            setProgress(fraction);
                            setStatus($"Scanning osu!lazer: {loaded:N0} / {detected:N0} beatmaps loaded ({standardSets:N0} osu!standard sets)...", new Color4(255, 217, 102, 255));
                        });
                    });

                    if (cts.IsCancellationRequested)
                        return;

                    var converted = outcome.Sets.Select(s => new SongFolderEntry
                    {
                        Title = s.Title,
                        Artist = s.Artist,
                        Creator = s.Creator,
                        Source = s.Source,
                        Tags = s.Tags,
                        DateAddedUtc = s.DateAddedUtc,
                        DateSubmittedUtc = s.DateSubmittedUtc,
                        DateRankedUtc = s.DateRankedUtc,
                        BackgroundPath = s.BackgroundPath,
                        SearchText = s.SearchText,
                        Difficulties = s.Difficulties.Select(d => new DifficultyEntry
                        {
                            FilePath = d.OsuFileName,
                            Title = d.Title,
                            Artist = d.Artist,
                            Creator = d.Creator,
                            DifficultyName = d.DifficultyName,
                            Source = d.Source,
                            Tags = d.Tags,
                            MD5Hash = d.MD5Hash,
                            StarRating = d.StarRating,
                            CS = d.CS,
                            AR = d.AR,
                            OD = d.OD,
                            HP = d.HP,
                            BPM = d.BPM,
                            LengthMs = d.LengthMs,
                            LastPlayedUtc = d.LastPlayedUtc,
                            BackgroundPath = d.BackgroundPath,
                            LazerEntry = d,
                        }).ToList(),
                    }).ToList();

                    Schedule(() =>
                    {
                        if (cts.IsCancellationRequested)
                            return;

                        isScanning = false;
                        allSongs = converted;
                        allCollections = outcome.Collections;
                        totalDetectedBeatmaps = outcome.TotalDetected;
                        totalLoadedBeatmaps = outcome.TotalLoaded;
                        setProgress(0);
                        rebuildCollectionIndices();
                        rebuildCollectionDropdown();

                        if (string.IsNullOrEmpty(outcome.Error))
                        {
                            saveToMemoryCache(lazerDir, isLazer: true, converted, outcome.Collections, outcome.TotalDetected, outcome.TotalLoaded);
                            saveToDiskCacheAsync(lazerDir, isLazer: true, converted, outcome.Collections, outcome.TotalDetected, outcome.TotalLoaded);
                        }

                        renderList();

                        if (!string.IsNullOrEmpty(outcome.Error))
                            setStatus(outcome.Error, new Color4(255, 110, 120, 255));
                    });
                }, cts.Token);

                return;
            }

            Task.Run(() =>
            {
                var outcome = scanSongsFolder(folder, cts.Token, (detected, loaded, standardSets, phase) =>
                {
                    if (cts.IsCancellationRequested)
                        return;

                    Schedule(() =>
                    {
                        if (cts.IsCancellationRequested)
                            return;

                        if (phase == ScanPhase.Detecting)
                        {
                            setStatus($"Detecting beatmaps... ({detected:N0} beatmaps detected in {standardSets:N0} folders)", new Color4(255, 217, 102, 255));
                        }
                        else
                        {
                            float fraction = detected > 0 ? Math.Clamp((float)loaded / detected, 0f, 1f) : 0f;
                            setProgress(fraction);
                            setStatus($"Scanning osu!stable: {loaded:N0} / {detected:N0} beatmaps loaded ({standardSets:N0} osu!standard sets)...", new Color4(255, 217, 102, 255));
                        }
                    });
                });

                if (cts.IsCancellationRequested)
                    return;

                Schedule(() =>
                {
                    if (cts.IsCancellationRequested)
                        return;

                    isScanning = false;
                    allSongs = outcome.Sets;
                    allCollections = outcome.Collections;
                    totalDetectedBeatmaps = outcome.TotalDetected;
                    totalLoadedBeatmaps = outcome.TotalLoaded;
                    setProgress(0);
                    rebuildCollectionIndices();
                    rebuildCollectionDropdown();
                    saveToMemoryCache(folder, isLazer: false, outcome.Sets, outcome.Collections, outcome.TotalDetected, outcome.TotalLoaded);
                    saveToDiskCacheAsync(folder, isLazer: false, outcome.Sets, outcome.Collections, outcome.TotalDetected, outcome.TotalLoaded);
                    renderList();
                });
            }, cts.Token);
        }

        private List<SongFolderEntry> applyFilterAndSort(List<SongFolderEntry> source, string query, out HashSet<string>? activeCollectionHashes)
        {
            activeCollectionHashes = null;
            IEnumerable<SongFolderEntry> queryable = source;

            if (!string.Equals(selectedCollectionName, all_collections_key, StringComparison.OrdinalIgnoreCase)
                && collectionHashLookup.TryGetValue(selectedCollectionName, out var colHashes))
            {
                activeCollectionHashes = colHashes;
                var captured = colHashes;
                queryable = queryable.Where(s => s.Difficulties.Any(d => !string.IsNullOrEmpty(d.MD5Hash) && captured.Contains(d.MD5Hash)));
            }

            string[] terms = string.IsNullOrEmpty(query)
                ? Array.Empty<string>()
                : query.Split(' ', StringSplitOptions.RemoveEmptyEntries);

            if (terms.Length > 0)
                queryable = queryable.Where(s => terms.All(t => s.SearchText.Contains(t, StringComparison.OrdinalIgnoreCase)));

            var list = queryable.ToList();

            list.Sort((a, b) =>
            {
                int cmp = compareSets(a, b, currentSortMode);
                if (sortDescending)
                    cmp = -cmp;

                return cmp != 0 ? cmp : string.Compare(a.Title, b.Title, StringComparison.OrdinalIgnoreCase);
            });

            return list;
        }

        private static int compareSets(SongFolderEntry a, SongFolderEntry b, SortMode mode) => mode switch
        {
            SortMode.Artist => string.Compare(a.Artist, b.Artist, StringComparison.OrdinalIgnoreCase),
            SortMode.Author => string.Compare(a.Creator, b.Creator, StringComparison.OrdinalIgnoreCase),
            SortMode.Source => string.Compare(a.Source, b.Source, StringComparison.OrdinalIgnoreCase),
            SortMode.BPM => a.MaxBpm.CompareTo(b.MaxBpm),
            SortMode.Length => a.MaxLengthMs.CompareTo(b.MaxLengthMs),
            SortMode.Difficulty => a.MaxStarRating.CompareTo(b.MaxStarRating),
            SortMode.DateAdded => a.DateAddedUtc.CompareTo(b.DateAddedUtc),
            SortMode.DateRanked => (a.DateRankedUtc ?? DateTimeOffset.MinValue).CompareTo(b.DateRankedUtc ?? DateTimeOffset.MinValue),
            SortMode.DateSubmitted => (a.DateSubmittedUtc ?? DateTimeOffset.MinValue).CompareTo(b.DateSubmittedUtc ?? DateTimeOffset.MinValue),
            SortMode.LastPlayed => (a.LastPlayedUtc ?? DateTimeOffset.MinValue).CompareTo(b.LastPlayedUtc ?? DateTimeOffset.MinValue),
            _ => string.Compare(a.Title, b.Title, StringComparison.OrdinalIgnoreCase),
        };

        private void renderList()
        {
            listFlow.Clear();

            if (string.IsNullOrEmpty(currentFolderPath))
            {
                listFlow.Add(new OsuSpriteText
                {
                    Text = "Click \"osu!lazer\", \"osu!stable\", or \"Folder...\" above to select your beatmap library.",
                    Font = OsuFont.Default.With(size: 13),
                    Colour = colourProvider.Light3,
                    Padding = new MarginPadding(12),
                });
                setStatus("No Songs folder selected.", colourProvider.Light3);
                return;
            }

            string query = (searchBox.Text ?? string.Empty).Trim();
            var filtered = applyFilterAndSort(allSongs, query, out var activeCollectionHashes);

            if (filtered.Count == 0)
            {
                listFlow.Add(new OsuSpriteText
                {
                    Text = allSongs.Count == 0
                        ? "No osu!standard beatmaps found in this folder."
                        : "No beatmaps match the current search / collection filter.",
                    Font = OsuFont.Default.With(size: 13),
                    Colour = colourProvider.Light4,
                    Padding = new MarginPadding(12),
                });
                setStatus($"0 / {allSongs.Count:N0} sets ({totalLoadedBeatmaps:N0} / {totalDetectedBeatmaps:N0} beatmaps loaded).", colourProvider.Light3);
                return;
            }

            int count = Math.Min(filtered.Count, max_rendered_songs);
            for (int i = 0; i < count; i++)
            {
                var song = filtered[i];

                // Order difficulties by Star Rating ascending
                var orderedDiffs = song.Difficulties
                    .OrderBy(d => d.StarRating > 0 ? d.StarRating : double.MaxValue)
                    .ThenBy(d => d.DifficultyName, StringComparer.OrdinalIgnoreCase)
                    .ToList();

                // Default displayed difficulty for the attributes strip: highest-star (or first in active collection)
                var defaultDiff = activeCollectionHashes != null
                    ? orderedDiffs.LastOrDefault(d => !string.IsNullOrEmpty(d.MD5Hash) && activeCollectionHashes.Contains(d.MD5Hash)) ?? orderedDiffs[^1]
                    : orderedDiffs[^1];

                OsuSpriteText attrLabel = new OsuSpriteText
                {
                    Font = OsuFont.Default.With(size: 11, fixedWidth: true),
                    Colour = colourProvider.Light1,
                    Text = formatDiffDetailLine(defaultDiff),
                };

                var diffFlow = new FillFlowContainer
                {
                    RelativeSizeAxes = Axes.X,
                    AutoSizeAxes = Axes.Y,
                    Direction = FillDirection.Full,
                    Spacing = new Vector2(6, 5),
                };

                foreach (var diff in orderedDiffs)
                {
                    var capturedDiff = diff;
                    bool inSelectedCollection = activeCollectionHashes != null
                                                && !string.IsNullOrEmpty(capturedDiff.MD5Hash)
                                                && activeCollectionHashes.Contains(capturedDiff.MD5Hash);

                    diffFlow.Add(new DifficultyPillButton(
                        capturedDiff,
                        colours,
                        colourProvider,
                        highlighted: inSelectedCollection,
                        onHover: () => attrLabel.Text = formatDiffDetailLine(capturedDiff),
                        onClick: () => openOsuFile(capturedDiff)));
                }

                // Gather collection tags belonging to this set (up to 3 shown cleanly)
                var setCollections = new List<string>();
                foreach (var d in orderedDiffs)
                {
                    if (!string.IsNullOrEmpty(d.MD5Hash) && md5ToCollectionNames.TryGetValue(d.MD5Hash, out var names))
                    {
                        foreach (string n in names)
                        {
                            if (!setCollections.Contains(n))
                                setCollections.Add(n);
                        }
                    }
                }

                var topRightMeta = new FillFlowContainer
                {
                    Anchor = Anchor.TopRight,
                    Origin = Anchor.TopRight,
                    AutoSizeAxes = Axes.Both,
                    Direction = FillDirection.Horizontal,
                    Spacing = new Vector2(5, 0),
                    Padding = new MarginPadding { Top = 10, Right = 14 },
                };

                foreach (string colName in setCollections.Take(2))
                {
                    topRightMeta.Add(new Container
                    {
                        AutoSizeAxes = Axes.X,
                        Height = 19,
                        Masking = true,
                        CornerRadius = 9.5f,
                        Children = new Drawable[]
                        {
                            new Box
                            {
                                RelativeSizeAxes = Axes.Both,
                                Colour = colourProvider.Colour3.Opacity(0.32f),
                            },
                            new OsuSpriteText
                            {
                                Anchor = Anchor.Centre,
                                Origin = Anchor.Centre,
                                Margin = new MarginPadding { Horizontal = 7 },
                                Text = colName,
                                Font = OsuFont.Default.With(size: 10, weight: FontWeight.SemiBold),
                                Colour = colourProvider.Highlight1,
                            }
                        }
                    });
                }

                if (setCollections.Count > 2)
                {
                    topRightMeta.Add(new OsuSpriteText
                    {
                        Anchor = Anchor.CentreLeft,
                        Origin = Anchor.CentreLeft,
                        Text = $"+{setCollections.Count - 2}",
                        Font = OsuFont.Default.With(size: 10, weight: FontWeight.Bold),
                        Colour = colourProvider.Light3,
                    });
                }

                var cardChildren = new List<Drawable>
                {
                    new Box
                    {
                        RelativeSizeAxes = Axes.Both,
                        Colour = colourProvider.Background5,
                    },
                };

                if (!string.IsNullOrEmpty(song.BackgroundPath) && localPanelTextures != null)
                {
                    string capturedBgPath = song.BackgroundPath;
                    cardChildren.Add(new DelayedLoadWrapper(
                        () => new LocalCardBackgroundSprite(localPanelTextures, capturedBgPath),
                        timeBeforeLoad: 30)
                    {
                        RelativeSizeAxes = Axes.Both,
                    });
                }

                cardChildren.Add(new Box
                {
                    RelativeSizeAxes = Axes.Both,
                    Colour = ColourInfo.GradientHorizontal(
                        colourProvider.Background6.Opacity(0.94f),
                        colourProvider.Background6.Opacity(0.50f)),
                });

                cardChildren.Add(new FillFlowContainer
                {
                    RelativeSizeAxes = Axes.X,
                    AutoSizeAxes = Axes.Y,
                    Direction = FillDirection.Vertical,
                    Padding = new MarginPadding { Horizontal = 14, Vertical = 10 },
                    Spacing = new Vector2(0, 6),
                    Children = new Drawable[]
                    {
                        new FillFlowContainer
                        {
                            RelativeSizeAxes = Axes.X,
                            AutoSizeAxes = Axes.Y,
                            Direction = FillDirection.Vertical,
                            Padding = new MarginPadding { Right = setCollections.Count > 0 ? 220 : 0 },
                            Spacing = new Vector2(0, 2),
                            Children = new Drawable[]
                            {
                                new TruncatingSpriteText
                                {
                                    RelativeSizeAxes = Axes.X,
                                    Width = 1,
                                    Text = song.Title,
                                    Font = OsuFont.Default.With(size: 15, weight: FontWeight.Bold),
                                    Colour = colourProvider.Content1,
                                },
                                new TruncatingSpriteText
                                {
                                    RelativeSizeAxes = Axes.X,
                                    Width = 1,
                                    Text = $"{song.Artist}  •  mapped by {song.Creator}",
                                    Font = OsuFont.Default.With(size: 11),
                                    Colour = colourProvider.Light2,
                                }
                            }
                        },
                        diffFlow,
                        attrLabel,
                    }
                });

                if (setCollections.Count > 0)
                    cardChildren.Add(topRightMeta);

                listFlow.Add(new Container
                {
                    RelativeSizeAxes = Axes.X,
                    AutoSizeAxes = Axes.Y,
                    Masking = true,
                    CornerRadius = 8,
                    Children = cardChildren,
                });
            }

            string colSuffix = allCollections.Count > 0 ? $" • {allCollections.Count} collections" : string.Empty;
            string suffix = filtered.Count > max_rendered_songs ? " — search to filter" : string.Empty;
            setStatus(
                $"Loaded {totalLoadedBeatmaps:N0} / {totalDetectedBeatmaps:N0} beatmaps ({allSongs.Count:N0} osu!standard sets{colSuffix}) • showing {count:N0} of {filtered.Count:N0}{suffix}",
                colourProvider.Light2);
        }

        private static string formatDiffDetailLine(DifficultyEntry d)
        {
            string sr = d.StarRating > 0 ? $"★ {d.StarRating:0.00}  •  " : string.Empty;
            return $"[{d.DifficultyName}]  {sr}{CollabBeatmapUiHelpers.FormatAttributes(d.CS, d.AR, d.OD, d.HP, d.BPM, d.LengthMs)}";
        }

        private void openOsuFile(DifficultyEntry diff)
        {
            if (isOpening)
                return;

            isOpening = true;
            setStatus($"Loading {diff.Title} [{diff.DifficultyName}]...", new Color4(255, 217, 102, 255));

            Task.Run(async () =>
            {
                try
                {
                    var (beatmap, error) = diff.LazerEntry != null
                        ? await CollabLazerLibraryReader.ImportLazerDifficultyAsync(beatmapManager, diff.LazerEntry).ConfigureAwait(false)
                        : await CollabNativeFileDialog.ImportStandardBeatmapAsync(beatmapManager, diff.FilePath).ConfigureAwait(false);
                    if (beatmap != null)
                    {
                        Schedule(() =>
                        {
                            suppressCancelOnHide = true;
                            Hide();
                            onBeatmapSelected(beatmap);
                        });
                    }
                    else if (!string.IsNullOrEmpty(error))
                    {
                        setStatus(error, new Color4(255, 110, 120, 255));
                        Schedule(() => notifications?.Post(new SimpleErrorNotification { Text = error }));
                    }
                }
                catch (Exception ex)
                {
                    Logger.Error(ex, $"[osu!collab] Failed to open beatmap {diff.FilePath}");
                    setStatus($"Open failed: {ex.Message}", new Color4(255, 110, 120, 255));
                }
                finally
                {
                    Schedule(() => isOpening = false);
                }
            });
        }

        private void setStatus(string message, Color4 colour) => Schedule(() =>
        {
            statusText.Text = message;
            statusText.Colour = colour;
        });

        private void setProgress(float fraction) => Schedule(() =>
        {
            progressBar.Width = Math.Clamp(fraction, 0f, 1f);
            progressBar.Alpha = fraction > 0f && fraction < 1f ? 1f : 0f;
        });

        private enum ScanPhase
        {
            Detecting,
            Loading,
        }

        private static (List<SongFolderEntry> Sets, List<CollabCollectionInfo> Collections, int TotalDetected, int TotalLoaded) scanSongsFolder(
            string rootFolder,
            CancellationToken token,
            Action<int, int, int, ScanPhase> onProgress)
        {
            var results = new List<SongFolderEntry>();
            var collections = CollabBeatmapUiHelpers.ReadStableCollections(rootFolder);
            var stableDb = CollabBeatmapUiHelpers.ReadStableOsuDb(rootFolder);
            bool needMd5ForCollections = collections.Count > 0;
            int totalDetected = 0;
            int totalLoaded = 0;

            try
            {
                // Phase 1: detect all folders containing .osu files so we know exact total beatmap count.
                var folders = new List<string> { rootFolder };
                folders.AddRange(Directory.EnumerateDirectories(rootFolder));

                var detectedSets = new List<(string Folder, string[] OsuFiles)>();
                long lastReportTicks = Environment.TickCount64;

                foreach (string folder in folders)
                {
                    if (token.IsCancellationRequested)
                        break;

                    string[] osuFiles;
                    try
                    {
                        osuFiles = Directory.GetFiles(folder, "*.osu", SearchOption.TopDirectoryOnly);
                    }
                    catch
                    {
                        continue;
                    }

                    if (osuFiles.Length == 0)
                        continue;

                    detectedSets.Add((folder, osuFiles));
                    totalDetected += osuFiles.Length;

                    long now = Environment.TickCount64;
                    if (now - lastReportTicks >= 50)
                    {
                        lastReportTicks = now;
                        onProgress(totalDetected, 0, detectedSets.Count, ScanPhase.Detecting);
                    }
                }

                onProgress(totalDetected, 0, detectedSets.Count, ScanPhase.Loading);
                lastReportTicks = Environment.TickCount64;

                // Phase 2: parse headers, attributes, BPM, length & merge osu!.db star ratings/MD5 hashes.
                foreach (var (folder, osuFiles) in detectedSets)
                {
                    if (token.IsCancellationRequested)
                        break;

                    string folderName = Path.GetFileName(folder.TrimEnd('\\', '/'));
                    DateTimeOffset folderDateAdded = DateTimeOffset.MinValue;
                    try { folderDateAdded = new DateTimeOffset(Directory.GetCreationTimeUtc(folder), TimeSpan.Zero); }
                    catch { }

                    var diffs = new List<DifficultyEntry>();
                    string? setBackgroundPath = null;

                    foreach (string osuFile in osuFiles)
                    {
                        if (token.IsCancellationRequested)
                            break;

                        totalLoaded++;

                        string fileName = Path.GetFileName(osuFile);
                        stableDb.TryGetValue($"{folderName}/{fileName}", out var dbEntry);

                        var parsed = tryReadOsuHeader(folder, osuFile, dbEntry, needMd5ForCollections);
                        if (parsed != null)
                        {
                            diffs.Add(parsed);
                            if (string.IsNullOrEmpty(setBackgroundPath) && !string.IsNullOrEmpty(parsed.BackgroundPath))
                                setBackgroundPath = parsed.BackgroundPath;
                        }
                    }

                    if (diffs.Count > 0)
                    {
                        diffs.Sort((a, b) =>
                        {
                            int cmp = a.StarRating.CompareTo(b.StarRating);
                            return cmp != 0 ? cmp : string.Compare(a.DifficultyName, b.DifficultyName, StringComparison.OrdinalIgnoreCase);
                        });

                        var first = diffs[0];
                        DateTimeOffset bestDateAdded = diffs.Max(d => d.DateAddedUtc);
                        if (bestDateAdded == DateTimeOffset.MinValue)
                            bestDateAdded = folderDateAdded;

                        string searchBlob = $"{first.Title} {first.Artist} {first.Creator} {first.Source} {first.Tags} {string.Join(' ', diffs.Select(d => d.DifficultyName))}";

                        results.Add(new SongFolderEntry
                        {
                            Title = first.Title,
                            Artist = first.Artist,
                            Creator = first.Creator,
                            Source = first.Source,
                            Tags = first.Tags,
                            DateAddedUtc = bestDateAdded,
                            BackgroundPath = setBackgroundPath,
                            Difficulties = diffs,
                            SearchText = searchBlob,
                        });
                    }

                    long now = Environment.TickCount64;
                    if (now - lastReportTicks >= 50)
                    {
                        lastReportTicks = now;
                        onProgress(totalDetected, totalLoaded, results.Count, ScanPhase.Loading);
                    }
                }

                onProgress(totalDetected, totalLoaded, results.Count, ScanPhase.Loading);
            }
            catch (Exception ex)
            {
                Logger.Error(ex, $"[osu!collab] Error scanning Songs folder {rootFolder}");
            }

            results.Sort((a, b) => string.Compare(a.Title, b.Title, StringComparison.OrdinalIgnoreCase));
            return (results, collections, totalDetected, totalLoaded);
        }

        private static DifficultyEntry? tryReadOsuHeader(string folder, string osuFilePath, StableDbBeatmapEntry? dbEntry, bool needMd5)
        {
            int mode = 0;
            string title = string.Empty;
            string artist = string.Empty;
            string creator = string.Empty;
            string version = string.Empty;
            string source = dbEntry?.Source ?? string.Empty;
            string tags = dbEntry?.Tags ?? string.Empty;
            float hp = dbEntry?.HP ?? 5;
            float cs = dbEntry?.CS ?? 5;
            float od = dbEntry?.OD ?? 5;
            float ar = dbEntry?.AR ?? -1;
            double bpm = dbEntry?.BPM ?? 0;
            double lengthMs = dbEntry?.LengthMs ?? 0;
            string? backgroundPath = null;

            bool needTimingAndLength = bpm <= 0 || lengthMs <= 0;

            try
            {
                using var reader = new StreamReader(osuFilePath);
                string section = string.Empty;
                double firstObjTime = -1;
                double lastObjTime = -1;

                while (true)
                {
                    string? rawLine = reader.ReadLine();
                    if (rawLine == null)
                        break;

                    string line = rawLine.Trim();
                    if (line.Length == 0 || line.StartsWith("//", StringComparison.Ordinal))
                        continue;

                    if (line[0] == '[' && line[^1] == ']')
                    {
                        section = line;
                        if (!needTimingAndLength && (string.Equals(section, "[TimingPoints]", StringComparison.OrdinalIgnoreCase)
                                                     || string.Equals(section, "[HitObjects]", StringComparison.OrdinalIgnoreCase)
                                                     || string.Equals(section, "[Colours]", StringComparison.OrdinalIgnoreCase)))
                        {
                            break;
                        }

                        continue;
                    }

                    if (string.Equals(section, "[Events]", StringComparison.OrdinalIgnoreCase))
                    {
                        if (backgroundPath == null)
                        {
                            string? rawBg = CollabNativeFileDialog.TryParseBackgroundEventLine(line);
                            if (!string.IsNullOrEmpty(rawBg))
                                backgroundPath = resolveExistingBackground(folder, rawBg);
                        }

                        continue;
                    }

                    if (string.Equals(section, "[TimingPoints]", StringComparison.OrdinalIgnoreCase))
                    {
                        if (bpm <= 0)
                        {
                            string[] tp = line.Split(',');
                            if (tp.Length >= 2
                                && double.TryParse(tp[1], NumberStyles.Float, CultureInfo.InvariantCulture, out double periodMs)
                                && periodMs > 0)
                            {
                                bool uninherited = tp.Length < 7 || tp[6].Trim() != "0";
                                if (uninherited)
                                    bpm = 60000.0 / periodMs;
                            }
                        }

                        continue;
                    }

                    if (string.Equals(section, "[HitObjects]", StringComparison.OrdinalIgnoreCase))
                    {
                        if (lengthMs <= 0)
                        {
                            string[] ho = line.Split(',');
                            if (ho.Length >= 3 && double.TryParse(ho[2], NumberStyles.Float, CultureInfo.InvariantCulture, out double t))
                            {
                                if (firstObjTime < 0)
                                    firstObjTime = t;
                                lastObjTime = t;
                            }
                        }

                        continue;
                    }

                    int colon = line.IndexOf(':');
                    if (colon <= 0)
                        continue;

                    string key = line[..colon].Trim();
                    string val = line[(colon + 1)..].Trim();

                    if (string.Equals(section, "[General]", StringComparison.OrdinalIgnoreCase))
                    {
                        if (string.Equals(key, "Mode", StringComparison.OrdinalIgnoreCase) && int.TryParse(val, out int parsedMode))
                            mode = parsedMode;
                    }
                    else if (string.Equals(section, "[Metadata]", StringComparison.OrdinalIgnoreCase))
                    {
                        if (string.Equals(key, "Title", StringComparison.OrdinalIgnoreCase))
                            title = val;
                        else if (string.Equals(key, "Artist", StringComparison.OrdinalIgnoreCase))
                            artist = val;
                        else if (string.Equals(key, "Creator", StringComparison.OrdinalIgnoreCase))
                            creator = val;
                        else if (string.Equals(key, "Version", StringComparison.OrdinalIgnoreCase))
                            version = val;
                        else if (string.Equals(key, "Source", StringComparison.OrdinalIgnoreCase) && string.IsNullOrEmpty(source))
                            source = val;
                        else if (string.Equals(key, "Tags", StringComparison.OrdinalIgnoreCase) && string.IsNullOrEmpty(tags))
                            tags = val;
                    }
                    else if (string.Equals(section, "[Difficulty]", StringComparison.OrdinalIgnoreCase))
                    {
                        if (dbEntry == null)
                        {
                            if (string.Equals(key, "HPDrainRate", StringComparison.OrdinalIgnoreCase) && float.TryParse(val, NumberStyles.Float, CultureInfo.InvariantCulture, out float parsedHp))
                                hp = parsedHp;
                            else if (string.Equals(key, "CircleSize", StringComparison.OrdinalIgnoreCase) && float.TryParse(val, NumberStyles.Float, CultureInfo.InvariantCulture, out float parsedCs))
                                cs = parsedCs;
                            else if (string.Equals(key, "OverallDifficulty", StringComparison.OrdinalIgnoreCase) && float.TryParse(val, NumberStyles.Float, CultureInfo.InvariantCulture, out float parsedOd))
                                od = parsedOd;
                            else if (string.Equals(key, "ApproachRate", StringComparison.OrdinalIgnoreCase) && float.TryParse(val, NumberStyles.Float, CultureInfo.InvariantCulture, out float parsedAr))
                                ar = parsedAr;
                        }
                    }
                }

                if (lengthMs <= 0 && lastObjTime > 0)
                    lengthMs = lastObjTime;
            }
            catch
            {
                return null;
            }

            // Exclusive to osu!standard (Mode 0).
            if (mode != 0)
                return null;

            if (ar < 0)
                ar = od;

            string md5 = dbEntry?.MD5Hash ?? string.Empty;
            if (string.IsNullOrEmpty(md5) && needMd5)
                md5 = CollabBeatmapUiHelpers.ComputeFileMd5Hex(osuFilePath);

            DateTimeOffset dateAdded = dbEntry?.DateAddedUtc ?? DateTimeOffset.MinValue;
            if (dateAdded == DateTimeOffset.MinValue)
            {
                try { dateAdded = new DateTimeOffset(File.GetLastWriteTimeUtc(osuFilePath), TimeSpan.Zero); }
                catch { }
            }

            return new DifficultyEntry
            {
                FilePath = osuFilePath,
                Title = string.IsNullOrWhiteSpace(title) ? Path.GetFileNameWithoutExtension(osuFilePath) : title,
                Artist = string.IsNullOrWhiteSpace(artist) ? "Unknown Artist" : artist,
                Creator = string.IsNullOrWhiteSpace(creator) ? "Unknown Mapper" : creator,
                DifficultyName = string.IsNullOrWhiteSpace(version) ? "Normal" : version,
                Source = source,
                Tags = tags,
                MD5Hash = md5,
                StarRating = dbEntry?.StarRating ?? -1,
                CS = cs,
                AR = ar,
                OD = od,
                HP = hp,
                BPM = bpm,
                LengthMs = lengthMs,
                DateAddedUtc = dateAdded,
                LastPlayedUtc = dbEntry?.LastPlayedUtc,
                BackgroundPath = backgroundPath,
            };
        }

        private static string? resolveExistingBackground(string folder, string relativePath)
        {
            try
            {
                string fullRoot = Path.GetFullPath(folder);
                string normalized = relativePath.Replace('/', Path.DirectorySeparatorChar).Replace('\\', Path.DirectorySeparatorChar);
                string combined = Path.GetFullPath(Path.Combine(fullRoot, normalized));
                if (combined.StartsWith(fullRoot, StringComparison.OrdinalIgnoreCase) && File.Exists(combined))
                    return combined;
            }
            catch
            {
            }

            return null;
        }

        protected override void Dispose(bool isDisposing)
        {
            scanCts?.Cancel();
            scanCts?.Dispose();
            localPanelTextures?.Dispose();
            base.Dispose(isDisposing);
        }

        private partial class DifficultyPillButton : OsuClickableContainer
        {
            private readonly Action onHover;

            public DifficultyPillButton(
                DifficultyEntry diff,
                OsuColour colours,
                OverlayColourProvider colourProvider,
                bool highlighted,
                Action onHover,
                Action onClick)
            {
                this.onHover = onHover;
                AutoSizeAxes = Axes.X;
                Height = 26;
                Masking = true;
                CornerRadius = 6;
                BorderThickness = highlighted ? 1.5f : 0f;
                BorderColour = colourProvider.Highlight1;
                Action = onClick;

                Children = new Drawable[]
                {
                    new Box
                    {
                        RelativeSizeAxes = Axes.Both,
                        Colour = colourProvider.Background3.Opacity(0.94f),
                    },
                    new FillFlowContainer
                    {
                        AutoSizeAxes = Axes.Both,
                        Anchor = Anchor.CentreLeft,
                        Origin = Anchor.CentreLeft,
                        Direction = FillDirection.Horizontal,
                        Spacing = new Vector2(6, 0),
                        Padding = new MarginPadding { Left = 4, Right = 9 },
                        Children = new Drawable[]
                        {
                            CollabBeatmapUiHelpers.CreateStarBadge(diff.StarRating, colours, height: 18, fontSize: 10),
                            new OsuSpriteText
                            {
                                Anchor = Anchor.CentreLeft,
                                Origin = Anchor.CentreLeft,
                                Text = diff.DifficultyName,
                                Font = OsuFont.Default.With(size: 11, weight: FontWeight.SemiBold),
                                Colour = colourProvider.Content1,
                            }
                        }
                    }
                };
            }

            protected override bool OnHover(HoverEvent e)
            {
                onHover();
                return base.OnHover(e);
            }
        }

        private partial class SlimStringDropdown : OsuDropdown<string>
        {
            private Dictionary<string, string> labelMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            public void SetItemsWithLabels(IEnumerable<string> items, Dictionary<string, string> labels)
            {
                labelMap = labels;
                Items = items;
            }

            protected override osu.Framework.Localisation.LocalisableString GenerateItemText(string item)
            {
                if (item != null && labelMap.TryGetValue(item, out string? label))
                    return label;
                return base.GenerateItemText(item);
            }

            protected override DropdownHeader CreateHeader() => new SlimHeader();

            private partial class SlimHeader : OsuDropdownHeader
            {
                public SlimHeader()
                {
                    Height = 25;
                    Foreground.Padding = new MarginPadding { Top = 4, Bottom = 4, Left = 8, Right = 4 };
                }
            }
        }

        private sealed class AbsoluteFileResourceStore : IResourceStore<byte[]>
        {
            public byte[] Get(string name)
            {
                if (string.IsNullOrEmpty(name) || !File.Exists(name))
                    return null!;

                return File.ReadAllBytes(name);
            }

            public async Task<byte[]> GetAsync(string name, CancellationToken cancellationToken = default)
            {
                if (string.IsNullOrEmpty(name) || !File.Exists(name))
                    return null!;

                return await File.ReadAllBytesAsync(name, cancellationToken).ConfigureAwait(false);
            }

            public Stream? GetStream(string name)
            {
                if (string.IsNullOrEmpty(name) || !File.Exists(name))
                    return null;

                return File.OpenRead(name);
            }

            public IEnumerable<string> GetAvailableResources() => Array.Empty<string>();

            public void Dispose()
            {
            }
        }

        private partial class LocalCardBackgroundSprite : Sprite
        {
            private readonly LargeTextureStore textureStore;
            private readonly string path;

            public LocalCardBackgroundSprite(LargeTextureStore textureStore, string path)
            {
                this.textureStore = textureStore;
                this.path = path;

                RelativeSizeAxes = Axes.Both;
                FillMode = FillMode.Fill;
                Anchor = Anchor.Centre;
                Origin = Anchor.Centre;
                Alpha = 0;
            }

            [BackgroundDependencyLoader]
            private void load()
            {
                Texture = textureStore.Get(path);
            }

            protected override void LoadComplete()
            {
                base.LoadComplete();

                if (Texture != null)
                    this.FadeIn(220, Easing.OutQuint);
            }
        }

        private sealed class SongsScanCachePayload
        {
            public int SchemaVersion { get; set; }
            public string FolderPath { get; set; } = string.Empty;
            public bool IsLazer { get; set; }
            public int TotalDetected { get; set; }
            public int TotalLoaded { get; set; }
            public List<SongFolderEntry> Sets { get; set; } = new List<SongFolderEntry>();
            public List<CollabCollectionInfo> Collections { get; set; } = new List<CollabCollectionInfo>();
        }

        private sealed class SongFolderEntry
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
            public List<DifficultyEntry> Difficulties { get; set; } = new List<DifficultyEntry>();
            public string SearchText { get; set; } = string.Empty;

            [JsonIgnore]
            public double MaxStarRating => Difficulties.Count == 0 ? -1 : Difficulties.Max(d => d.StarRating);

            [JsonIgnore]
            public double MaxBpm => Difficulties.Count == 0 ? 0 : Difficulties.Max(d => d.BPM);

            [JsonIgnore]
            public double MaxLengthMs => Difficulties.Count == 0 ? 0 : Difficulties.Max(d => d.LengthMs);

            [JsonIgnore]
            public DateTimeOffset? LastPlayedUtc => Difficulties.Select(d => d.LastPlayedUtc).Max();
        }

        private sealed class DifficultyEntry
        {
            public string FilePath { get; set; } = string.Empty;
            public string Title { get; set; } = string.Empty;
            public string Artist { get; set; } = string.Empty;
            public string Creator { get; set; } = string.Empty;
            public string DifficultyName { get; set; } = string.Empty;
            public string Source { get; set; } = string.Empty;
            public string Tags { get; set; } = string.Empty;
            public string MD5Hash { get; set; } = string.Empty;
            public double StarRating { get; set; } = -1;
            public float CS { get; set; } = 5;
            public float AR { get; set; } = 5;
            public float OD { get; set; } = 5;
            public float HP { get; set; } = 5;
            public double BPM { get; set; }
            public double LengthMs { get; set; }
            public DateTimeOffset DateAddedUtc { get; set; }
            public DateTimeOffset? LastPlayedUtc { get; set; }
            public string? BackgroundPath { get; set; }
            public CollabLazerLibraryReader.LazerDifficultyEntry? LazerEntry { get; set; }
        }

        private partial class ClickableBackdrop : OsuClickableContainer
        {
            public ClickableBackdrop(Action onClick)
            {
                RelativeSizeAxes = Axes.Both;
                Action = onClick;
                Child = new Box
                {
                    RelativeSizeAxes = Axes.Both,
                    Colour = Color4.Black.Opacity(0.65f),
                };
            }
        }
    }
}
