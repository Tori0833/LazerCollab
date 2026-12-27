// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using osu.Framework.Allocation;
using osu.Framework.Bindables;
using osu.Framework.Graphics.Containers;
using osu.Framework.Logging;
using osu.Framework.Platform;
using osu.Game.Beatmaps;
using osu.Game.Beatmaps.Formats;
using osu.Game.Database;
using osu.Game.Extensions;
using osu.Game.Overlays;
using osu.Game.Overlays.Notifications;
using osu.Game.Rulesets.Objects;
using osu.Game.Rulesets.Objects.Types;
using osuTK;

namespace osu.Game.Screens.Edit.Collab
{
    public enum CollabConnectionStatus
    {
        Offline,
        Connecting,
        Hosting,
        Connected,
        Error,
    }

    /// <summary>
    /// Manages live WebSocket room creation/joining, full .osz beatmap package transfer (audio, background,
    /// hitsounds, .osu) on join and beatmap switch, live selection locking, presence streaming, follow camera,
    /// and bidirectional real-time EditorBeatmap synchronization.
    /// </summary>
    public partial class CollabSessionController : CompositeDrawable
    {
        public const string DefaultRelayBaseUrl = "wss://sangnguyen.tech";

        private const long max_package_raw_bytes = 32L * 1024 * 1024;
        private const long max_decompressed_osz_bytes = 80L * 1024 * 1024;
        private const int max_osz_entries = 250;

        private static readonly HashSet<string> allowed_osz_extensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".osu", ".osb",
            ".mp3", ".ogg", ".wav", ".flac",
            ".jpg", ".jpeg", ".png", ".bmp", ".gif", ".webp",
            ".txt",
        };

        private static readonly char[] room_code_alphabet = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789".ToCharArray();

        private static readonly HashSet<string> skipped_video_extensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".mp4", ".avi", ".flv", ".mkv", ".wmv", ".webm", ".mov"
        };

        [Resolved]
        private EditorBeatmap editorBeatmap { get; set; } = null!;

        [Resolved]
        private EditorClock editorClock { get; set; } = null!;

        [Resolved]
        private Editor editor { get; set; } = null!;

        [Resolved]
        private BeatmapManager beatmapManager { get; set; } = null!;

        [Resolved]
        private RealmAccess realm { get; set; } = null!;

        [Resolved]
        private Storage storage { get; set; } = null!;

        [Resolved(canBeNull: true)]
        private INotificationOverlay? notifications { get; set; }

        [Resolved(canBeNull: true)]
        private IEditorChangeHandler? changeHandler { get; set; }

        private ClientWebSocket? socket;
        private CancellationTokenSource? socketCts;
        private readonly SemaphoreSlim sendLock = new SemaphoreSlim(1, 1);

        private readonly ConcurrentDictionary<string, CollabPeerState> peers = new ConcurrentDictionary<string, CollabPeerState>();

        private bool isApplyingRemote;
        private bool isApplyingLocalUndo;
        private bool isEnforcingLock;
        private bool isReceivingPackage;
        private bool isHostSession;
        private bool suppressIncomingWelcomePackage;
        private bool hostSwitchBrowsing;
        private bool dirtyBeatmapBroadcast;
        private bool pendingPackageBroadcast;
        private volatile bool isUploadingPackage;
        private bool hasActiveRemoteDrag;
        private bool lastSentUnsaved;
        private double lastAnyEditTime = -10000;
        private double lastBeatmapBroadcastTime;
        private double lastPresenceSendTime;
        private string lastSyncedOsuText = string.Empty;

        private readonly CollabLocalUndoManager localUndo = new CollabLocalUndoManager();
        private readonly Dictionary<HitObject, (double StartTime, float X, float Y)> localSelectionAnchors = new Dictionary<HitObject, (double, float, float)>();
        private readonly Dictionary<string, Dictionary<string, HitObject>> remoteDragTargets = new Dictionary<string, Dictionary<string, HitObject>>(StringComparer.Ordinal);

        public readonly Bindable<bool> CanUndoLocal = new Bindable<bool>();
        public readonly Bindable<bool> CanRedoLocal = new Bindable<bool>();

        public string LocalClientId { get; private set; } = string.Empty;
        public string LocalName { get; private set; }
        public string LocalColorHex { get; private set; }
        public bool HasCustomColor { get; private set; }
        public string ActiveRelayBaseUrl { get; private set; } = DefaultRelayBaseUrl;
        public bool IsUsingCustomRelay => !string.Equals(ActiveRelayBaseUrl, DefaultRelayBaseUrl, StringComparison.OrdinalIgnoreCase);

        public string ActiveRelayDisplayHost
        {
            get
            {
                try
                {
                    var uri = new Uri(ActiveRelayBaseUrl);
                    return uri.IsDefaultPort ? uri.Host : $"{uri.Host}:{uri.Port}";
                }
                catch
                {
                    return ActiveRelayBaseUrl;
                }
            }
        }

        public CollabConnectionStatus Status { get; private set; } = CollabConnectionStatus.Offline;
        public bool IsInRoom => Status == CollabConnectionStatus.Hosting || Status == CollabConnectionStatus.Connected || Status == CollabConnectionStatus.Connecting;
        public bool IsHost => isHostSession && IsInRoom;

        public bool IsFrozenByHostSwitch { get; private set; }
        public string FreezeTitle { get; private set; } = "Host is changing beatmap...";
        public string FreezeSubtitle { get; private set; } = "Please wait while the host selects and syncs the new beatmap.";

        public string RoomCode { get; private set; } = string.Empty;
        public string RoomUrl { get; private set; } = string.Empty;
        public string RoomPassword { get; private set; } = string.Empty;
        private string roomHostToken = string.Empty;
        public bool RoomHasPassword { get; private set; }
        public string LanUrl { get; private set; } = string.Empty;
        public string StatusMessage { get; private set; } = "Not connected";
        public string? FollowingClientId { get; private set; }
        public bool IsFollowing => FollowingClientId != null && peers.ContainsKey(FollowingClientId);
        public CollabPeerState? FollowedPeer => FollowingClientId != null && peers.TryGetValue(FollowingClientId, out var p) ? p : null;

        // Local cursor reported by CollabPlayfieldOverlay in 512x384 playfield space
        public float LocalCursorX { get; set; }
        public float LocalCursorY { get; set; }
        public bool LocalCursorVisible { get; set; }
        public string LocalActiveTool { get; set; } = "Select";
        public double LocalPlaybackRate { get; set; } = 1.0;

        public event Action? StateChanged;
        public event Action? FreezeStateChanged;
        public event Action<string>? BeatmapSwitchAborted;

        private static readonly string[] adjectives = { "Neon", "Swift", "Pixel", "Crisp", "Nova", "Pulse", "Drift", "Echo" };
        private static readonly string[] nouns = { "Mapper", "Slider", "Stream", "Spinner", "Arc", "Beat", "Chroma", "Rhythm" };

        public CollabSessionController()
        {
            var saved = CollabLocalFiles.LoadUserProfile();
            HasCustomColor = saved != null && saved.HasCustomColor && !string.IsNullOrWhiteSpace(saved.ColorHex);
            ActiveRelayBaseUrl = NormalizeRelayBaseUrl(saved?.RelayServer);

            if (!string.IsNullOrWhiteSpace(CollabLaunchConfig.RejoinName))
            {
                LocalName = CollabLaunchConfig.RejoinName;
                LocalColorHex = !string.IsNullOrWhiteSpace(CollabLaunchConfig.RejoinColorHex)
                    ? CollabLaunchConfig.RejoinColorHex
                    : (HasCustomColor ? saved!.ColorHex.Trim() : CollabColors.GenerateRandomHex());
            }
            else
            {
                if (saved != null && !string.IsNullOrWhiteSpace(saved.Name))
                {
                    LocalName = saved.Name.Trim();
                }
                else
                {
                    var rng = new Random(Guid.NewGuid().GetHashCode());
                    LocalName = $"{adjectives[rng.Next(adjectives.Length)]} {nouns[rng.Next(nouns.Length)]}";
                }

                LocalColorHex = HasCustomColor ? saved!.ColorHex.Trim() : CollabColors.GenerateRandomHex();
            }
        }

        protected override void LoadComplete()
        {
            base.LoadComplete();

            if (changeHandler != null)
            {
                changeHandler.OnStateChange += onLocalCommittedStateChange;
            }
            else
            {
                editorBeatmap.TransactionEnded += onLocalCommittedStateChange;
                editorBeatmap.SaveStateTriggered += onLocalCommittedStateChange;
            }

            editorBeatmap.HitObjectUpdated += onHitObjectUpdated;
            editorBeatmap.SelectedHitObjects.CollectionChanged += onLocalSelectionChanged;
            editor.Saved += onLocalBeatmapSaved;

            lastSyncedOsuText = encodeCurrentBeatmapText();
            localUndo.Reset(lastSyncedOsuText);
            updateLocalUndoBindables();

            if (!string.IsNullOrWhiteSpace(CollabLaunchConfig.RejoinRoomUrl))
            {
                string rejoinUrl = CollabLaunchConfig.RejoinRoomUrl;
                bool wasHost = CollabLaunchConfig.RejoinWasHost;
                bool shouldBroadcastPkg = CollabLaunchConfig.RejoinShouldBroadcastPackage;
                string rejoinPassword = CollabLaunchConfig.RejoinPassword ?? string.Empty;
                string rejoinHostToken = CollabLaunchConfig.RejoinHostToken ?? string.Empty;
                string? switchNotice = CollabLaunchConfig.RejoinSwitchNotice;

                CollabLaunchConfig.RejoinRoomUrl = null;
                CollabLaunchConfig.RejoinShouldBroadcastPackage = false;
                CollabLaunchConfig.RejoinPassword = null;
                CollabLaunchConfig.RejoinHostToken = null;
                CollabLaunchConfig.RejoinSwitchNotice = null;

                Schedule(() =>
                {
                    reconnectAfterBeatmapSwitch(rejoinUrl, wasHost, shouldBroadcastPkg, rejoinPassword, rejoinHostToken);
                    if (!string.IsNullOrWhiteSpace(switchNotice))
                        notifications?.Post(new SimpleNotification { Text = switchNotice });
                });
            }
            else if (!string.IsNullOrWhiteSpace(CollabLaunchConfig.AutoJoinUrl))
            {
                string joinUrl = CollabLaunchConfig.AutoJoinUrl;
                CollabLaunchConfig.AutoJoinUrl = null;
                Schedule(() => JoinRoom(joinUrl));
            }
            else if (CollabLaunchConfig.AutoHost)
            {
                CollabLaunchConfig.AutoHost = false;
                Schedule(() => HostRoom());
            }
        }

        public IReadOnlyList<CollabPeerState> GetRemotePeers() => peers.Values.ToArray();

        public CollabPeerState? GetPeer(string? clientId) =>
            clientId != null && peers.TryGetValue(clientId, out var p) ? p : null;

        /// <summary>
        /// Returns true if any remote collaborator currently has the given hit object selected,
        /// preventing local selection/editing until that peer unselects it.
        /// </summary>
        public bool IsObjectLockedByRemotePeer(HitObject obj, out CollabPeerState? owner)
        {
            owner = null;

            if (!IsInRoom || peers.IsEmpty)
                return false;

            getHitObjectPos(obj, out float x, out float y);

            foreach (var peer in peers.Values)
            {
                var selected = peer.SelectedObjects;
                if (selected == null || selected.Count == 0)
                    continue;

                for (int i = 0; i < selected.Count; i++)
                {
                    var sel = selected[i];
                    bool matchesLive = Math.Abs(sel.StartTime - obj.StartTime) <= 2.0
                                       && Math.Abs(sel.X - x) <= 2.5f
                                       && Math.Abs(sel.Y - y) <= 2.5f;
                    bool matchesAnchor = sel.HasAnchor
                                         && Math.Abs(sel.AnchorStartTime - obj.StartTime) <= 2.0
                                         && Math.Abs(sel.AnchorX - x) <= 2.5f
                                         && Math.Abs(sel.AnchorY - y) <= 2.5f;

                    if (matchesLive || matchesAnchor)
                    {
                        owner = peer;
                        return true;
                    }
                }
            }

            return false;
        }

        public static string NormalizeRelayBaseUrl(string? raw)
        {
            if (string.IsNullOrWhiteSpace(raw))
                return DefaultRelayBaseUrl;

            string trimmed = raw.Trim().TrimEnd('/');

            if (trimmed.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
                trimmed = "ws://" + trimmed[7..];
            else if (trimmed.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                trimmed = "wss://" + trimmed[8..];
            else if (!trimmed.StartsWith("ws://", StringComparison.OrdinalIgnoreCase) && !trimmed.StartsWith("wss://", StringComparison.OrdinalIgnoreCase))
                trimmed = "ws://" + trimmed;

            int roomIdx = trimmed.IndexOf("/room/", StringComparison.OrdinalIgnoreCase);
            if (roomIdx > 0)
                trimmed = trimmed[..roomIdx];

            int qIdx = trimmed.IndexOf('?');
            if (qIdx > 0)
                trimmed = trimmed[..qIdx];

            trimmed = trimmed.TrimEnd('/');
            return Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) && (uri.Scheme == "ws" || uri.Scheme == "wss")
                ? trimmed
                : DefaultRelayBaseUrl;
        }

        public void SetRelayServer(string? rawUrl)
        {
            ActiveRelayBaseUrl = NormalizeRelayBaseUrl(rawUrl);
            string persisted = IsUsingCustomRelay ? ActiveRelayBaseUrl : string.Empty;
            CollabLocalFiles.SaveUserProfile(LocalName, LocalColorHex, HasCustomColor, persisted);
            notifyChanged();
        }

        public void SetName(string name)
        {
            if (!string.IsNullOrWhiteSpace(name))
                LocalName = name.Trim().Length > 24 ? name.Trim()[..24] : name.Trim();

            CollabLaunchConfig.RejoinName = LocalName;
            CollabLaunchConfig.RejoinColorHex = LocalColorHex;
            CollabLocalFiles.SaveUserProfile(LocalName, LocalColorHex, HasCustomColor, IsUsingCustomRelay ? ActiveRelayBaseUrl : string.Empty);

            lastPresenceSendTime = 0;
            notifyChanged();
        }

        public void SetProfile(string name, string colorHex)
        {
            if (!string.IsNullOrWhiteSpace(name))
                LocalName = name.Trim().Length > 24 ? name.Trim()[..24] : name.Trim();

            if (!string.IsNullOrWhiteSpace(colorHex))
            {
                LocalColorHex = colorHex.StartsWith('#') ? colorHex : "#" + colorHex;
                HasCustomColor = true;
            }

            CollabLaunchConfig.RejoinName = LocalName;
            CollabLaunchConfig.RejoinColorHex = LocalColorHex;
            CollabLocalFiles.SaveUserProfile(LocalName, LocalColorHex, HasCustomColor, IsUsingCustomRelay ? ActiveRelayBaseUrl : string.Empty);

            lastPresenceSendTime = 0;
            notifyChanged();
        }

        public string ResetToRandomColor()
        {
            HasCustomColor = false;
            LocalColorHex = CollabColors.GenerateRandomHex();

            CollabLaunchConfig.RejoinName = LocalName;
            CollabLaunchConfig.RejoinColorHex = LocalColorHex;
            CollabLocalFiles.SaveUserProfile(LocalName, string.Empty, hasCustomColor: false, IsUsingCustomRelay ? ActiveRelayBaseUrl : string.Empty);

            lastPresenceSendTime = 0;
            notifyChanged();
            return LocalColorHex;
        }

        public void SetFollowing(string? clientId)
        {
            FollowingClientId = string.Equals(FollowingClientId, clientId, StringComparison.Ordinal) ? null : clientId;

            if (FollowingClientId != null && peers.TryGetValue(FollowingClientId, out var peer))
            {
                editorClock.Seek(peer.CurrentTimeMs);

                if (peer.IsPlaying)
                {
                    if (!editorClock.IsRunning)
                        editorClock.Start();
                }
                else
                {
                    if (editorClock.IsRunning)
                        editorClock.Stop();
                }
            }

            notifyChanged();
        }

        /// <summary>
        /// Immediately jumps the local editor clock to the exact timestamp of a remote collaborator.
        /// If currently following a different collaborator, stops following them so the jump sticks.
        /// </summary>
        public void SnapToPeerTimestamp(string peerClientId, double timeMs)
        {
            if (FollowingClientId != null && !string.Equals(FollowingClientId, peerClientId, StringComparison.Ordinal))
            {
                FollowingClientId = null;
                notifyChanged();
            }

            editorClock.Seek(timeMs);
        }

        public void TransferHost(string targetClientId)
        {
            if (!IsHost || string.IsNullOrWhiteSpace(targetClientId) || !peers.ContainsKey(targetClientId))
                return;

            var msg = new CollabMessage
            {
                Type = "transfer_host",
                TargetClientId = targetClientId,
            };
            _ = sendTextAsync(msg.Serialize());
        }

        public void KickPeer(string targetClientId)
        {
            if (!IsHost || string.IsNullOrWhiteSpace(targetClientId) || !peers.ContainsKey(targetClientId))
                return;

            var msg = new CollabMessage
            {
                Type = "kick_peer",
                TargetClientId = targetClientId,
            };
            _ = sendTextAsync(msg.Serialize());
        }

        public void UpdateRoomPassword(string? newPassword)
        {
            if (!IsHost || Status != CollabConnectionStatus.Hosting)
                return;

            string clean = (newPassword ?? string.Empty).Trim();
            if (clean.Length > 64)
                clean = clean[..64];

            RoomPassword = clean;
            RoomHasPassword = !string.IsNullOrEmpty(clean);

            var msg = new CollabMessage
            {
                Type = "update_password",
                Password = clean,
            };
            _ = sendTextAsync(msg.Serialize());
            notifyChanged();
        }

        public void HostRoom(string? password = null, int preferredPort = 7270)
        {
            if (IsInRoom)
                return;

            Disconnect();

            try
            {
                string code = generateStrongRoomCode();
                RoomCode = code;
                RoomUrl = $"{ActiveRelayBaseUrl}/room/{code}";
                RoomPassword = password?.Trim() ?? string.Empty;
                roomHostToken = string.Empty;
                RoomHasPassword = !string.IsNullOrEmpty(RoomPassword);
                LanUrl = code;
                isHostSession = true;
                suppressIncomingWelcomePackage = true;
                hostSwitchBrowsing = false;
                setFreezeState(false);

                // Ensure the initial beatmap package & .osu text are immediately pushed on connect.
                lastSyncedOsuText = string.Empty;
                localUndo.Reset(encodeCurrentBeatmapText());
                updateLocalUndoBindables();
                localSelectionAnchors.Clear();
                remoteDragTargets.Clear();
                CollabLaunchConfig.LastAppliedPackageHash = null;
                pendingPackageBroadcast = true;

                Status = CollabConnectionStatus.Connecting;
                StatusMessage = $"Creating room {code}...";
                notifyChanged();

                string connectUrl = buildConnectUrl(RoomUrl, "host", RoomPassword);
                _ = Task.Run(() => connectLoopAsync(connectUrl, isHost: true));
            }
            catch (Exception ex)
            {
                Logger.Error(ex, "[osu!colab] Failed to create room");
                isHostSession = false;
                suppressIncomingWelcomePackage = false;
                Status = CollabConnectionStatus.Error;
                StatusMessage = ex.Message;
                notifyChanged();
            }
        }

        public void JoinRoom(string urlOrCode, string? password = null)
        {
            if (string.IsNullOrWhiteSpace(urlOrCode))
                return;

            if (IsInRoom)
                return;

            Disconnect();

            string trimmed = urlOrCode.Trim();
            string baseUrl;

            if (trimmed.StartsWith("ws://", StringComparison.OrdinalIgnoreCase) || trimmed.StartsWith("wss://", StringComparison.OrdinalIgnoreCase))
            {
                baseUrl = stripQuery(trimmed);
            }
            else if (trimmed.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
            {
                baseUrl = stripQuery("ws://" + trimmed[7..]);
            }
            else if (trimmed.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            {
                baseUrl = stripQuery("wss://" + trimmed[8..]);
            }
            else
            {
                baseUrl = $"{ActiveRelayBaseUrl}/room/{Uri.EscapeDataString(trimmed)}";
            }

            CollabLaunchConfig.LastAppliedPackageHash = null;
            isHostSession = false;
            suppressIncomingWelcomePackage = false;
            hostSwitchBrowsing = false;
            pendingPackageBroadcast = false;
            localUndo.Reset(encodeCurrentBeatmapText());
            updateLocalUndoBindables();
            localSelectionAnchors.Clear();
            remoteDragTargets.Clear();
            setFreezeState(false);

            RoomUrl = baseUrl;
            RoomPassword = password?.Trim() ?? string.Empty;
            RoomHasPassword = !string.IsNullOrEmpty(RoomPassword);
            RoomCode = Uri.UnescapeDataString(baseUrl.Split('/').LastOrDefault() ?? trimmed);
            LanUrl = RoomCode;
            Status = CollabConnectionStatus.Connecting;
            StatusMessage = $"Joining {RoomCode}...";
            notifyChanged();

            string connectUrl = buildConnectUrl(baseUrl, "join", RoomPassword);
            _ = Task.Run(() => connectLoopAsync(connectUrl, isHost: false));
        }

        private static string stripQuery(string url)
        {
            int q = url.IndexOf('?');
            return q >= 0 ? url[..q] : url;
        }

        private static string generateStrongRoomCode()
        {
            Span<byte> randomBytes = stackalloc byte[8];
            RandomNumberGenerator.Fill(randomBytes);
            Span<char> chars = stackalloc char[8];
            for (int i = 0; i < 8; i++)
                chars[i] = room_code_alphabet[randomBytes[i] & 31];
            return $"LC-{new string(chars[..4])}-{new string(chars[4..])}";
        }

        private static string buildConnectUrl(string baseUrl, string action, string password, string? hostToken = null)
        {
            string clean = stripQuery(baseUrl);
            var sb = new StringBuilder(clean);
            sb.Append("?action=").Append(Uri.EscapeDataString(action));
            sb.Append("&sid=").Append(Uri.EscapeDataString(CollabLaunchConfig.SessionId));
            if (!string.IsNullOrEmpty(password))
                sb.Append("&password=").Append(Uri.EscapeDataString(password));
            if (!string.IsNullOrEmpty(hostToken))
                sb.Append("&hostToken=").Append(Uri.EscapeDataString(hostToken));
            return sb.ToString();
        }

        /// <summary>
        /// Validates whether the local user is allowed to initiate a beatmap change right now.
        /// Offline editing is always allowed; in a room, only the host may change beatmaps,
        /// and only when every participant (host + all collaborators) has saved and no edit is in progress.
        /// </summary>
        public bool ValidateCanChangeBeatmap(out string? errorReason)
        {
            errorReason = null;

            if (!IsInRoom)
                return true;

            if (!IsHost)
            {
                errorReason = "Only the room host can change the beatmap.";
                return false;
            }

            if (Status == CollabConnectionStatus.Connecting)
            {
                errorReason = "Wait for the room connection to finish before changing beatmaps.";
                return false;
            }

            if (editor.HasUnsavedChangesForCollab)
            {
                errorReason = "Beatmap change cancelled: you have unsaved changes. Save (Ctrl+S) first.";
                return false;
            }

            var unsavedPeers = peers.Values
                .Where(p => p.HasUnsavedChanges)
                .Select(p => string.IsNullOrWhiteSpace(p.Name) ? "Collaborator" : p.Name)
                .ToList();

            if (unsavedPeers.Count > 0)
            {
                string who = string.Join(", ", unsavedPeers);
                errorReason = $"Beatmap change cancelled: {who} has unsaved changes. Everyone must save (Ctrl+S) before changing beatmaps.";
                return false;
            }

            if (dirtyBeatmapBroadcast || (Time.Current - lastAnyEditTime < 750))
            {
                errorReason = "Beatmap change cancelled: an edit just occurred. Make sure everyone has saved before switching.";
                return false;
            }

            return true;
        }

        /// <summary>
        /// Called when the host opens a beatmap picker (Songs folder, Import, or Imported list).
        /// Validates saved state across all users and freezes joiners while the host chooses.
        /// </summary>
        public bool TryBeginHostBeatmapSelection(out string? errorReason)
        {
            if (!ValidateCanChangeBeatmap(out errorReason))
            {
                if (IsInRoom && IsHost && !string.IsNullOrEmpty(errorReason))
                    sendBeatmapSwitchCancel(errorReason);
                return false;
            }

            if (IsInRoom && IsHost)
            {
                hostSwitchBrowsing = true;
                var msg = new CollabMessage
                {
                    Type = "beatmap_switch_start",
                    SwitchState = new CollabBeatmapSwitchPayload
                    {
                        HostName = LocalName,
                        Message = $"{LocalName} is choosing a new beatmap. Please wait...",
                        Committing = false,
                    }
                };
                _ = sendTextAsync(msg.Serialize());
            }

            return true;
        }

        /// <summary>
        /// Called when the host closes a beatmap picker without selecting a map, or when an error cancels the switch.
        /// </summary>
        public void EndHostBeatmapSelectionCancelled(string? reason = null)
        {
            if (!hostSwitchBrowsing && string.IsNullOrEmpty(reason))
                return;

            hostSwitchBrowsing = false;

            if (IsInRoom && IsHost)
                sendBeatmapSwitchCancel(reason);
        }

        /// <summary>
        /// Final validation right before the host switches beatmaps. Re-verifies that everyone is saved
        /// and no edits occurred, notifies joiners and server (clearing old cached map), and prepares rejoin.
        /// </summary>
        public bool TryCommitHostBeatmapSwitch(out string? errorReason)
        {
            if (!ValidateCanChangeBeatmap(out errorReason))
            {
                hostSwitchBrowsing = false;
                if (IsInRoom && IsHost && !string.IsNullOrEmpty(errorReason))
                    sendBeatmapSwitchCancel(errorReason);
                return false;
            }

            if (IsInRoom && IsHost)
            {
                hostSwitchBrowsing = false;
                string commitJson = new CollabMessage
                {
                    Type = "beatmap_switch_start",
                    SwitchState = new CollabBeatmapSwitchPayload
                    {
                        HostName = LocalName,
                        Message = $"{LocalName} is switching beatmaps. Syncing new beatmap, please wait...",
                        Committing = true,
                    }
                }.Serialize();

                PrepareBeatmapSwitchRejoin(broadcastNewPackage: true, appliedPackageHash: null, preDisconnectMessage: commitJson);
                CollabLaunchConfig.RejoinSwitchNotice = "Switched beatmap — syncing to collaborators...";
            }

            return true;
        }

        private void sendBeatmapSwitchCancel(string? reason)
        {
            var msg = new CollabMessage
            {
                Type = "beatmap_switch_cancel",
                SwitchState = new CollabBeatmapSwitchPayload
                {
                    HostName = LocalName,
                    Reason = reason,
                }
            };
            _ = sendTextAsync(msg.Serialize());
        }

        private void setFreezeState(bool frozen, string? title = null, string? subtitle = null)
        {
            bool changed = IsFrozenByHostSwitch != frozen
                           || (title != null && !string.Equals(FreezeTitle, title, StringComparison.Ordinal))
                           || (subtitle != null && !string.Equals(FreezeSubtitle, subtitle, StringComparison.Ordinal));

            IsFrozenByHostSwitch = frozen;
            if (title != null)
                FreezeTitle = title;
            if (subtitle != null)
                FreezeSubtitle = subtitle;

            if (changed)
                FreezeStateChanged?.Invoke();
        }

        /// <summary>
        /// Saves active room info so the newly loaded Editor seamlessly rejoins the same room
        /// after switching beatmaps (and optionally broadcasts the new beatmap package to peers).
        /// </summary>
        public void PrepareBeatmapSwitchRejoin(bool broadcastNewPackage, string? appliedPackageHash = null, string? preDisconnectMessage = null)
        {
            if (string.IsNullOrWhiteSpace(RoomUrl))
                return;

            CollabLaunchConfig.RejoinRoomUrl = RoomUrl;
            CollabLaunchConfig.RejoinWasHost = isHostSession;
            CollabLaunchConfig.RejoinName = LocalName;
            CollabLaunchConfig.RejoinColorHex = LocalColorHex;
            CollabLaunchConfig.RejoinPassword = RoomPassword;
            CollabLaunchConfig.RejoinHostToken = isHostSession ? roomHostToken : null;
            CollabLaunchConfig.RejoinShouldBroadcastPackage = broadcastNewPackage;
            CollabLaunchConfig.LastAppliedPackageHash = broadcastNewPackage ? null : appliedPackageHash;

            disconnectSocketOnly(preDisconnectMessage);
        }

        private void reconnectAfterBeatmapSwitch(string url, bool wasHost, bool shouldBroadcastPackage, string password, string hostToken)
        {
            RoomUrl = stripQuery(url);
            RoomPassword = password;
            roomHostToken = wasHost ? hostToken : string.Empty;
            RoomHasPassword = !string.IsNullOrEmpty(password);
            RoomCode = Uri.UnescapeDataString(RoomUrl.Split('/').LastOrDefault() ?? "room");
            LanUrl = RoomCode;
            isHostSession = wasHost;
            suppressIncomingWelcomePackage = wasHost || shouldBroadcastPackage;
            hostSwitchBrowsing = false;
            pendingPackageBroadcast = shouldBroadcastPackage;
            setFreezeState(false);

            if (shouldBroadcastPackage)
                lastSyncedOsuText = string.Empty;

            Status = CollabConnectionStatus.Connecting;
            StatusMessage = shouldBroadcastPackage
                ? $"Syncing new beatmap to {RoomCode}..."
                : $"Reconnecting to {RoomCode}...";
            notifyChanged();

            string connectUrl = buildConnectUrl(RoomUrl, wasHost ? "rejoin_host" : "rejoin_join", RoomPassword, wasHost ? roomHostToken : null);
            _ = Task.Run(() => connectLoopAsync(connectUrl, isHost: wasHost));
        }

        public void Disconnect()
        {
            string? cancelMsg = null;
            if (IsInRoom && isHostSession && hostSwitchBrowsing)
            {
                cancelMsg = new CollabMessage
                {
                    Type = "beatmap_switch_cancel",
                    SwitchState = new CollabBeatmapSwitchPayload
                    {
                        HostName = LocalName,
                        Reason = "Host disconnected.",
                    }
                }.Serialize();
            }

            CollabLaunchConfig.ClearRejoin();
            disconnectSocketOnly(cancelMsg);

            peers.Clear();
            localSelectionAnchors.Clear();
            remoteDragTargets.Clear();
            hasActiveRemoteDrag = false;
            localUndo.Reset(encodeCurrentBeatmapText());
            updateLocalUndoBindables();
            LocalClientId = string.Empty;
            RoomCode = string.Empty;
            RoomUrl = string.Empty;
            RoomPassword = string.Empty;
            roomHostToken = string.Empty;
            RoomHasPassword = false;
            LanUrl = string.Empty;
            isHostSession = false;
            suppressIncomingWelcomePackage = false;
            hostSwitchBrowsing = false;
            pendingPackageBroadcast = false;
            setFreezeState(false);
            Status = CollabConnectionStatus.Offline;
            StatusMessage = "Not connected";
            notifyChanged();
        }

        private void disconnectSocketOnly(string? finalMessage = null)
        {
            FollowingClientId = null;

            var oldCts = socketCts;
            var oldSocket = socket;
            socketCts = null;
            socket = null;

            if (oldSocket != null)
            {
                _ = Task.Run(async () =>
                {
                    bool acquiredLock = false;
                    try
                    {
                        acquiredLock = await sendLock.WaitAsync(TimeSpan.FromSeconds(1.5)).ConfigureAwait(false);

                        if (!string.IsNullOrEmpty(finalMessage) && oldSocket.State == WebSocketState.Open)
                        {
                            using var sendCts = new CancellationTokenSource(TimeSpan.FromSeconds(1.5));
                            byte[] bytes = Encoding.UTF8.GetBytes(finalMessage);
                            await oldSocket.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text, true, sendCts.Token).ConfigureAwait(false);
                        }

                        if (oldSocket.State == WebSocketState.Open || oldSocket.State == WebSocketState.CloseReceived)
                        {
                            using var closeCts = new CancellationTokenSource(TimeSpan.FromSeconds(1));
                            await oldSocket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "disconnect", closeCts.Token).ConfigureAwait(false);
                        }
                    }
                    catch
                    {
                    }
                    finally
                    {
                        if (acquiredLock)
                        {
                            try { sendLock.Release(); }
                            catch { }
                        }
                        try { oldCts?.Cancel(); }
                        catch { }
                        try { oldSocket.Dispose(); }
                        catch { }
                        try { oldCts?.Dispose(); }
                        catch { }
                    }
                });
            }
            else
            {
                try { oldCts?.Cancel(); }
                catch { }
                try { oldCts?.Dispose(); }
                catch { }
            }
        }

        private async Task connectLoopAsync(string url, bool isHost)
        {
            var cts = new CancellationTokenSource();
            socketCts = cts;
            var ws = new ClientWebSocket();
            socket = ws;
            bool receivedServerError = false;

            try
            {
                await ws.ConnectAsync(new Uri(url), cts.Token).ConfigureAwait(false);

                byte[] buffer = new byte[64 * 1024];

                while (ws.State == WebSocketState.Open && !cts.IsCancellationRequested)
                {
                    using var ms = new MemoryStream();
                    WebSocketReceiveResult result;

                    do
                    {
                        result = await ws.ReceiveAsync(new ArraySegment<byte>(buffer), cts.Token).ConfigureAwait(false);
                        if (result.MessageType == WebSocketMessageType.Close)
                            break;
                        ms.Write(buffer, 0, result.Count);
                    } while (!result.EndOfMessage);

                    if (result.MessageType == WebSocketMessageType.Close)
                        break;

                    if (result.MessageType != WebSocketMessageType.Text)
                        continue;

                    string json = Encoding.UTF8.GetString(ms.ToArray());
                    var msg = CollabMessage.Deserialize(json);
                    if (msg != null)
                    {
                        if (msg.Type == "error" || msg.Type == "kicked")
                        {
                            receivedServerError = true;
                            handleIncomingMessage(msg, isHost, ws);
                            break;
                        }

                        handleIncomingMessage(msg, isHost, ws);
                    }
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                Logger.Log($"[osu!colab] Socket closed: {ex.Message}");
                if (!receivedServerError)
                {
                    Schedule(() =>
                    {
                        if (ReferenceEquals(socket, ws) && Status != CollabConnectionStatus.Offline)
                        {
                            FollowingClientId = null;
                            isHostSession = false;
                            suppressIncomingWelcomePackage = false;
                            hostSwitchBrowsing = false;
                            setFreezeState(false);
                            Status = CollabConnectionStatus.Error;
                            StatusMessage = $"Disconnected: {ex.Message}";
                            peers.Clear();
                            notifyChanged();
                        }
                    });
                }
            }
        }

        private void handleIncomingMessage(CollabMessage msg, bool isHost, ClientWebSocket ws)
        {
            if (!ReferenceEquals(socket, ws))
                return;

            switch (msg.Type)
            {
                case "error":
                case "kicked":
                    {
                        string fallback = msg.Type == "kicked" ? "You were kicked from the room." : "Unable to join room.";
                        string errorText = string.IsNullOrWhiteSpace(msg.ErrorMessage) ? fallback : msg.ErrorMessage;
                        Schedule(() =>
                        {
                            if (!ReferenceEquals(socket, ws))
                                return;

                            FollowingClientId = null;
                            isHostSession = false;
                            suppressIncomingWelcomePackage = false;
                            hostSwitchBrowsing = false;
                            pendingPackageBroadcast = false;
                            RoomCode = string.Empty;
                            RoomUrl = string.Empty;
                            RoomPassword = string.Empty;
                            RoomHasPassword = false;
                            peers.Clear();
                            remoteDragTargets.Clear();
                            setFreezeState(false);
                            Status = CollabConnectionStatus.Error;
                            StatusMessage = errorText;
                            notifications?.Post(new SimpleErrorNotification { Text = errorText });
                            notifyChanged();
                        });
                    }
                    break;

                case "password_changed":
                    {
                        bool locked = msg.HasPassword;
                        string notice = string.IsNullOrWhiteSpace(msg.ErrorMessage)
                            ? (locked ? "Room password updated." : "Room password removed.")
                            : msg.ErrorMessage;

                        Schedule(() =>
                        {
                            if (!ReferenceEquals(socket, ws))
                                return;

                            RoomHasPassword = locked;
                            if (!locked)
                                RoomPassword = string.Empty;
                            notifications?.Post(new SimpleNotification { Text = notice });
                            notifyChanged();
                        });
                    }
                    break;

                case "host_changed":
                    {
                        string newHostId = msg.ClientId ?? string.Empty;
                        bool amNowHost = string.Equals(newHostId, LocalClientId, StringComparison.Ordinal);
                        string notice = amNowHost
                            ? "You are now the room host."
                            : (string.IsNullOrWhiteSpace(msg.ErrorMessage) ? "Room host has changed." : msg.ErrorMessage);

                        foreach (var p in peers.Values)
                            p.IsHost = string.Equals(p.ClientId, newHostId, StringComparison.Ordinal);

                        Schedule(() =>
                        {
                            if (!ReferenceEquals(socket, ws))
                                return;

                            if (!amNowHost && hostSwitchBrowsing)
                            {
                                hostSwitchBrowsing = false;
                                BeatmapSwitchAborted?.Invoke("Host role was transferred.");
                            }

                            isHostSession = amNowHost;
                            roomHostToken = amNowHost ? (msg.HostToken ?? roomHostToken) : string.Empty;
                            suppressIncomingWelcomePackage = amNowHost;
                            Status = amNowHost ? CollabConnectionStatus.Hosting : CollabConnectionStatus.Connected;
                            StatusMessage = amNowHost ? $"Hosting {RoomCode}" : $"Connected to {RoomCode}";
                            lastPresenceSendTime = Time.Current;
                            sendPresence();
                            notifications?.Post(new SimpleNotification { Text = notice });
                            notifyChanged();
                        });
                    }
                    break;

                case "welcome":
                    LocalClientId = msg.ClientId ?? string.Empty;
                    if (!string.IsNullOrWhiteSpace(msg.RoomCode))
                        RoomCode = msg.RoomCode;
                    RoomHasPassword = msg.HasPassword || !string.IsNullOrEmpty(RoomPassword);
                    if (!string.IsNullOrWhiteSpace(msg.HostToken))
                        roomHostToken = msg.HostToken;

                    peers.Clear();
                    if (msg.Peers != null)
                    {
                        foreach (var p in msg.Peers)
                        {
                            if (!string.Equals(p.ClientId, LocalClientId, StringComparison.Ordinal))
                                peers[p.ClientId] = p;
                        }
                    }

                    // Host is authoritative for the beatmap — never roll host back to a stale welcome package!
                    if (!isHost && !suppressIncomingWelcomePackage && !pendingPackageBroadcast)
                    {
                        if (msg.Package != null
                            && !string.IsNullOrWhiteSpace(msg.Package.Base64Osz)
                            && !string.Equals(msg.Package.PackageHash, CollabLaunchConfig.LastAppliedPackageHash, StringComparison.Ordinal))
                        {
                            var pkg = msg.Package;
                            Schedule(() => setFreezeState(true, "Syncing beatmap from host...", $"Downloading {pkg.FileName}..."));
                            _ = Task.Run(() => applyRemoteBeatmapPackageAsync(pkg));
                        }
                        else if (msg.Beatmap != null && !string.IsNullOrWhiteSpace(msg.Beatmap.OsuText))
                        {
                            var payload = msg.Beatmap;
                            Schedule(() => applyRemoteBeatmap(payload));
                        }
                        else if (msg.SwitchState != null)
                        {
                            var sw = msg.SwitchState;
                            string title = string.IsNullOrWhiteSpace(sw.HostName) ? "Host is changing beatmap..." : $"{sw.HostName} is changing beatmap...";
                            string subtitle = string.IsNullOrWhiteSpace(sw.Message) ? "Please wait while the host selects a new beatmap." : sw.Message;
                            Schedule(() => setFreezeState(true, title, subtitle));
                        }
                    }

                    Schedule(() =>
                    {
                        if (!ReferenceEquals(socket, ws))
                            return;

                        Status = isHost ? CollabConnectionStatus.Hosting : CollabConnectionStatus.Connected;
                        StatusMessage = isHost ? $"Hosting {RoomCode}" : $"Connected to {RoomCode}";
                        lastPresenceSendTime = 0;
                        notifyChanged();

                        if (pendingPackageBroadcast)
                        {
                            pendingPackageBroadcast = false;
                            lastSyncedOsuText = string.Empty;
                            broadcastCurrentBeatmapPackage();
                        }
                    });
                    break;

                case "presence":
                    if (msg.Peer != null && !string.Equals(msg.Peer.ClientId, LocalClientId, StringComparison.Ordinal))
                    {
                        bool existed = peers.TryGetValue(msg.Peer.ClientId, out var prev);
                        bool uiMetaChanged = !existed
                                             || prev!.HasUnsavedChanges != msg.Peer.HasUnsavedChanges
                                             || prev.IsHost != msg.Peer.IsHost
                                             || !string.Equals(prev.Name, msg.Peer.Name, StringComparison.Ordinal);
                        peers[msg.Peer.ClientId] = msg.Peer;

                        if (uiMetaChanged)
                            Schedule(notifyChanged);

                        var livePeer = msg.Peer;
                        Schedule(() => applyRemoteLiveDrag(livePeer));

                        if (isHostSession && hostSwitchBrowsing && msg.Peer.HasUnsavedChanges)
                        {
                            string peerName = string.IsNullOrWhiteSpace(msg.Peer.Name) ? "Collaborator" : msg.Peer.Name;
                            string reason = $"Beatmap change cancelled: {peerName} has unsaved changes. Everyone must save (Ctrl+S) first.";
                            Schedule(() =>
                            {
                                if (hostSwitchBrowsing)
                                {
                                    EndHostBeatmapSelectionCancelled(reason);
                                    BeatmapSwitchAborted?.Invoke(reason);
                                }
                            });
                        }
                    }
                    break;

                case "beatmap_switch_start":
                    if (!isHostSession && msg.SwitchState != null)
                    {
                        var sw = msg.SwitchState;
                        string title = string.IsNullOrWhiteSpace(sw.HostName) ? "Host is changing beatmap..." : $"{sw.HostName} is changing beatmap...";
                        string subtitle = string.IsNullOrWhiteSpace(sw.Message) ? "Please wait while the host selects and syncs the new beatmap." : sw.Message;
                        Schedule(() =>
                        {
                            bool wasAlreadyFrozen = IsFrozenByHostSwitch;
                            setFreezeState(true, title, subtitle);
                            if (!wasAlreadyFrozen || sw.Committing)
                                notifications?.Post(new SimpleNotification { Text = subtitle });
                        });
                    }
                    break;

                case "beatmap_switch_cancel":
                    {
                        string? reason = msg.SwitchState?.Reason;
                        Schedule(() =>
                        {
                            hostSwitchBrowsing = false;
                            setFreezeState(false);

                            if (!string.IsNullOrWhiteSpace(reason))
                            {
                                if (isHostSession)
                                    BeatmapSwitchAborted?.Invoke(reason);
                                else
                                    notifications?.Post(new SimpleErrorNotification { Text = reason });
                            }
                        });
                    }
                    break;

                case "beatmap_package":
                    // Only joiners download beatmap packages pushed by the host.
                    if (!isHostSession
                        && msg.Package != null
                        && !string.Equals(msg.Package.SenderId, LocalClientId, StringComparison.Ordinal)
                        && !string.IsNullOrWhiteSpace(msg.Package.Base64Osz)
                        && !string.Equals(msg.Package.PackageHash, CollabLaunchConfig.LastAppliedPackageHash, StringComparison.Ordinal))
                    {
                        var pkg = msg.Package;
                        Schedule(() =>
                        {
                            setFreezeState(true, "Host changed beatmap", $"Downloading & loading {pkg.FileName}...");
                            notifications?.Post(new SimpleNotification { Text = $"Host changed beatmap — loading {pkg.FileName}..." });
                        });
                        _ = Task.Run(() => applyRemoteBeatmapPackageAsync(pkg));
                    }
                    break;

                case "beatmap_state":
                    if (msg.Beatmap != null && !string.Equals(msg.Beatmap.SenderId, LocalClientId, StringComparison.Ordinal))
                    {
                        var payload = msg.Beatmap;
                        Schedule(() => applyRemoteBeatmap(payload));
                    }
                    break;

                case "peer_left":
                    if (!string.IsNullOrEmpty(msg.ClientId))
                    {
                        string leftId = msg.ClientId;
                        peers.TryRemove(leftId, out _);
                        Schedule(() =>
                        {
                            remoteDragTargets.Remove(leftId);
                            if (string.Equals(FollowingClientId, leftId, StringComparison.Ordinal))
                                FollowingClientId = null;
                            notifyChanged();
                        });
                    }
                    break;
            }
        }

        private void onLocalSelectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
        {
            if (isEnforcingLock || !IsInRoom)
                return;

            // Enforce object selection lock across ALL selection paths (click, DragBox, Timeline, Ctrl+A).
            if (e.Action == NotifyCollectionChangedAction.Add && e.NewItems != null)
            {
                List<HitObject>? blocked = null;

                foreach (object? item in e.NewItems)
                {
                    if (item is HitObject ho && IsObjectLockedByRemotePeer(ho, out _))
                    {
                        blocked ??= new List<HitObject>();
                        blocked.Add(ho);
                    }
                }

                if (blocked != null && blocked.Count > 0)
                {
                    isEnforcingLock = true;
                    try
                    {
                        foreach (var obj in blocked)
                            editorBeatmap.SelectedHitObjects.Remove(obj);
                    }
                    finally
                    {
                        isEnforcingLock = false;
                    }
                }
            }

            // Sync local selection anchors so real-time dragging can report exact origin -> live delta.
            var activeSelected = new HashSet<HitObject>(editorBeatmap.SelectedHitObjects);
            foreach (var obj in activeSelected)
            {
                if (!localSelectionAnchors.ContainsKey(obj))
                {
                    getHitObjectPos(obj, out float ax, out float ay);
                    localSelectionAnchors[obj] = (obj.StartTime, ax, ay);
                }
            }

            List<HitObject>? staleAnchors = null;
            foreach (var key in localSelectionAnchors.Keys)
            {
                if (!activeSelected.Contains(key))
                {
                    staleAnchors ??= new List<HitObject>();
                    staleAnchors.Add(key);
                }
            }

            if (staleAnchors != null)
            {
                foreach (var key in staleAnchors)
                    localSelectionAnchors.Remove(key);
            }

            // Broadcast selection lock changes immediately instead of waiting for the 33ms tick.
            if (Status == CollabConnectionStatus.Hosting || Status == CollabConnectionStatus.Connected)
            {
                lastPresenceSendTime = Time.Current;
                sendPresence();
            }
        }

        /// <summary>
        /// Undoes ONLY the local user's most recent collaborative change, preserving all edits made by other collaborators.
        /// </summary>
        public void UndoLocal()
        {
            if (!IsInRoom || isApplyingRemote || isApplyingLocalUndo)
                return;

            string currentText = encodeCurrentBeatmapText();
            if (!localUndo.TryUndo(currentText, out string mergedText))
                return;

            applyLocalUndoOrRedo(currentText, mergedText);
        }

        /// <summary>
        /// Redoes ONLY the local user's most recently undone collaborative change, preserving other collaborators' edits.
        /// </summary>
        public void RedoLocal()
        {
            if (!IsInRoom || isApplyingRemote || isApplyingLocalUndo)
                return;

            string currentText = encodeCurrentBeatmapText();
            if (!localUndo.TryRedo(currentText, out string mergedText))
                return;

            applyLocalUndoOrRedo(currentText, mergedText);
        }

        private void applyLocalUndoOrRedo(string currentText, string mergedText)
        {
            isApplyingLocalUndo = true;
            try
            {
                byte[] currentBytes = Encoding.UTF8.GetBytes(currentText);
                byte[] mergedBytes = Encoding.UTF8.GetBytes(mergedText);

                var patcher = new LegacyEditorBeatmapPatcher(editorBeatmap);
                patcher.Patch(currentBytes, mergedBytes);

                refreshLocalSelectionAnchors();
                remoteDragTargets.Clear();
                hasActiveRemoteDrag = false;
                dirtyBeatmapBroadcast = false;
                lastAnyEditTime = Time.Current;

                updateLocalUndoBindables();
                broadcastCurrentBeatmap();
            }
            catch (Exception ex)
            {
                Logger.Error(ex, "[osu!colab] Failed to apply local undo/redo");
            }
            finally
            {
                isApplyingLocalUndo = false;
            }
        }

        private void updateLocalUndoBindables()
        {
            CanUndoLocal.Value = localUndo.CanUndo;
            CanRedoLocal.Value = localUndo.CanRedo;
        }

        private void refreshLocalSelectionAnchors()
        {
            localSelectionAnchors.Clear();
            foreach (var obj in editorBeatmap.SelectedHitObjects)
            {
                getHitObjectPos(obj, out float x, out float y);
                localSelectionAnchors[obj] = (obj.StartTime, x, y);
            }
        }

        private void applyRemoteLiveDrag(CollabPeerState peer)
        {
            if (isApplyingRemote || isApplyingLocalUndo)
                return;

            if (peer.SelectedObjects == null || peer.SelectedObjects.Count == 0)
            {
                remoteDragTargets.Remove(peer.ClientId);
                return;
            }

            if (!remoteDragTargets.TryGetValue(peer.ClientId, out var targetMap))
                remoteDragTargets[peer.ClientId] = targetMap = new Dictionary<string, HitObject>(StringComparer.Ordinal);

            var activeKeys = new HashSet<string>(StringComparer.Ordinal);
            bool anyMoved = false;

            isApplyingRemote = true;
            try
            {
                int limit = Math.Min(peer.SelectedObjects.Count, 64);

                for (int i = 0; i < limit; i++)
                {
                    var sel = peer.SelectedObjects[i];
                    if (!sel.HasAnchor)
                        continue;

                    bool movedPos = Math.Abs(sel.X - sel.AnchorX) > 0.2f || Math.Abs(sel.Y - sel.AnchorY) > 0.2f;
                    bool movedTime = Math.Abs(sel.StartTime - sel.AnchorStartTime) > 0.5;
                    if (!movedPos && !movedTime)
                        continue;

                    string anchorKey = $"{Math.Round(sel.AnchorStartTime)}:{Math.Round(sel.AnchorX)}:{Math.Round(sel.AnchorY)}";
                    activeKeys.Add(anchorKey);

                    if (!targetMap.TryGetValue(anchorKey, out var ho) || !editorBeatmap.HitObjects.Contains(ho))
                    {
                        ho = findHitObjectNear(sel.AnchorStartTime, sel.AnchorX, sel.AnchorY);
                        if (ho == null)
                            continue;

                        targetMap[anchorKey] = ho;
                    }

                    // Do not live-move an object if the local user somehow holds it selected.
                    if (editorBeatmap.SelectedHitObjects.Contains(ho))
                        continue;

                    if (movedPos && ho is IHasPosition pos)
                    {
                        var nextPos = new Vector2(sel.X, sel.Y);
                        if (Vector2.DistanceSquared(pos.Position, nextPos) > 0.04f)
                        {
                            pos.Position = nextPos;
                            anyMoved = true;
                        }
                    }

                    if (movedTime && Math.Abs(ho.StartTime - sel.StartTime) > 0.5)
                    {
                        ho.StartTime = sel.StartTime;
                        editorBeatmap.Update(ho);
                        anyMoved = true;
                    }
                }
            }
            finally
            {
                isApplyingRemote = false;
            }

            if (anyMoved)
                hasActiveRemoteDrag = true;

            if (targetMap.Count > activeKeys.Count)
            {
                List<string>? staleKeys = null;
                foreach (string k in targetMap.Keys)
                {
                    if (!activeKeys.Contains(k))
                    {
                        staleKeys ??= new List<string>();
                        staleKeys.Add(k);
                    }
                }

                if (staleKeys != null)
                {
                    foreach (string k in staleKeys)
                        targetMap.Remove(k);
                }
            }
        }

        private HitObject? findHitObjectNear(double startTime, float x, float y)
        {
            HitObject? best = null;
            double bestScore = double.MaxValue;

            foreach (var ho in editorBeatmap.HitObjects)
            {
                double dt = Math.Abs(ho.StartTime - startTime);
                if (dt > 3.0)
                    continue;

                getHitObjectPos(ho, out float hx, out float hy);
                double dx = Math.Abs(hx - x);
                double dy = Math.Abs(hy - y);
                if (dx > 3.5 || dy > 3.5)
                    continue;

                double score = dt * 10.0 + dx + dy;
                if (score < bestScore)
                {
                    bestScore = score;
                    best = ho;
                }
            }

            return best;
        }

        private void onLocalBeatmapSaved()
        {
            if (Status == CollabConnectionStatus.Hosting || Status == CollabConnectionStatus.Connected)
            {
                lastPresenceSendTime = Time.Current;
                sendPresence();
                notifyChanged();
            }
        }

        private bool isLocalTransactionActive =>
            editorBeatmap.TransactionActive
            || (changeHandler is TransactionalCommitComponent tcc && tcc.TransactionActive);

        /// <summary>
        /// Fires ONLY when a complete editor transaction finishes (e.g. mouse button released after
        /// dragging a note or slider, or completing an add/delete/property edit).
        /// Records exactly one local undo step and schedules immediate sync to peers.
        /// </summary>
        private void onLocalCommittedStateChange()
        {
            if (isApplyingRemote || isApplyingLocalUndo || isLocalTransactionActive)
                return;

            lastAnyEditTime = Time.Current;

            if (Status != CollabConnectionStatus.Hosting && Status != CollabConnectionStatus.Connected)
                return;

            string osuText = encodeCurrentBeatmapText();
            if (localUndo.RecordLocalChange(osuText))
                updateLocalUndoBindables();

            dirtyBeatmapBroadcast = true;
            lastBeatmapBroadcastTime = 0;

            if (isHostSession && hostSwitchBrowsing)
            {
                const string reason = "Beatmap change cancelled because an edit occurred. Save (Ctrl+S) first.";
                EndHostBeatmapSelectionCancelled(reason);
                BeatmapSwitchAborted?.Invoke(reason);
            }

            if (editor.HasUnsavedChangesForCollab != lastSentUnsaved)
            {
                lastPresenceSendTime = Time.Current;
                sendPresence();
            }
        }

        private void onHitObjectUpdated(HitObject _)
        {
            if (isApplyingRemote || isApplyingLocalUndo)
                return;

            lastAnyEditTime = Time.Current;

            if (Status != CollabConnectionStatus.Hosting && Status != CollabConnectionStatus.Connected)
                return;

            // Never record intermediate drag frames onto local undo; only mark broadcast dirty
            // when no mouse-drag transaction is currently active (live drag moves stream at 30 Hz via presence).
            if (!isLocalTransactionActive)
                dirtyBeatmapBroadcast = true;

            if (isHostSession && hostSwitchBrowsing)
            {
                const string reason = "Beatmap change cancelled because an edit occurred. Save (Ctrl+S) first.";
                EndHostBeatmapSelectionCancelled(reason);
                BeatmapSwitchAborted?.Invoke(reason);
            }

            if (editor.HasUnsavedChangesForCollab != lastSentUnsaved)
            {
                lastPresenceSendTime = Time.Current;
                sendPresence();
            }
        }

        protected override void Update()
        {
            base.Update();

            if (Status != CollabConnectionStatus.Hosting && Status != CollabConnectionStatus.Connected)
                return;

            // Keep editor clock paused while frozen by a host beatmap change (overrides Follow mode).
            if (IsFrozenByHostSwitch)
            {
                if (editorClock.IsRunning)
                    editorClock.Stop();
            }
            else if (FollowingClientId != null && peers.TryGetValue(FollowingClientId, out var followed))
            {
                double rate = followed.PlaybackRate is >= 0.25 and <= 2.0 ? followed.PlaybackRate : 1.0;

                if (followed.IsPlaying)
                {
                    if (!editorClock.IsRunning)
                    {
                        editorClock.Seek(followed.CurrentTimeMs);
                        editorClock.Start();
                    }
                    else if (Math.Abs(editorClock.CurrentTime - followed.CurrentTimeMs) > Math.Max(150.0, 220.0 * rate))
                    {
                        editorClock.Seek(followed.CurrentTimeMs);
                    }
                }
                else
                {
                    if (editorClock.IsRunning)
                        editorClock.Stop();

                    if (Math.Abs(editorClock.CurrentTime - followed.CurrentTimeMs) > 15.0)
                        editorClock.Seek(followed.CurrentTimeMs);
                }
            }

            // Throttled presence broadcast (~30Hz); never pile up behind an active package upload or busy sendLock.
            if (!isUploadingPackage && sendLock.CurrentCount > 0 && Time.Current - lastPresenceSendTime >= 33)
            {
                lastPresenceSendTime = Time.Current;
                sendPresence();
            }

            // Broadcast committed beatmap state once no drag transaction is active
            if (dirtyBeatmapBroadcast && !isLocalTransactionActive && Time.Current - lastBeatmapBroadcastTime >= 120)
            {
                dirtyBeatmapBroadcast = false;
                lastBeatmapBroadcastTime = Time.Current;
                broadcastCurrentBeatmap();
            }
        }

        private static void getHitObjectPos(HitObject obj, out float x, out float y)
        {
            x = 256;
            y = 192;

            if (obj is IHasPosition pos)
            {
                x = pos.X;
                y = pos.Y;
            }
            else if (obj is IHasXPosition xpos)
            {
                x = xpos.X;
            }
        }

        private void sendPresence()
        {
            var selectedRefs = new List<CollabSelectedObjectRef>();

            foreach (var obj in editorBeatmap.SelectedHitObjects.Take(128))
            {
                getHitObjectPos(obj, out float x, out float y);

                if (!localSelectionAnchors.TryGetValue(obj, out var anchor))
                {
                    anchor = (obj.StartTime, x, y);
                    localSelectionAnchors[obj] = anchor;
                }

                selectedRefs.Add(new CollabSelectedObjectRef
                {
                    StartTime = obj.StartTime,
                    EndTime = obj.GetEndTime(),
                    X = x,
                    Y = y,
                    HasAnchor = true,
                    AnchorStartTime = anchor.StartTime,
                    AnchorX = anchor.X,
                    AnchorY = anchor.Y,
                });
            }

            bool unsaved = editor.HasUnsavedChangesForCollab;
            lastSentUnsaved = unsaved;

            var msg = new CollabMessage
            {
                Type = "presence",
                Peer = new CollabPeerState
                {
                    ClientId = LocalClientId,
                    Name = LocalName,
                    ColorHex = LocalColorHex,
                    CursorX = LocalCursorX,
                    CursorY = LocalCursorY,
                    CursorVisible = LocalCursorVisible,
                    CurrentTimeMs = editorClock.CurrentTime,
                    IsPlaying = editorClock.IsRunning,
                    PlaybackRate = LocalPlaybackRate,
                    HasUnsavedChanges = unsaved,
                    IsHost = isHostSession,
                    ActiveScreen = editor.Mode.Value.ToString(),
                    ActiveTool = LocalActiveTool,
                    SelectedObjects = selectedRefs,
                }
            };

            _ = sendTextAsync(msg.Serialize());
        }

        private string encodeCurrentBeatmapText()
        {
            using var ms = new MemoryStream();
            using (var sw = new StreamWriter(ms, Encoding.UTF8, 1024, true))
                new LegacyBeatmapEncoder(editorBeatmap, editorBeatmap.BeatmapSkin, editorBeatmap.Storyboard).Encode(sw);

            return Encoding.UTF8.GetString(ms.ToArray());
        }

        private void broadcastCurrentBeatmapPackage()
        {
            try
            {
                string liveOsuText = encodeCurrentBeatmapText();
                lastSyncedOsuText = liveOsuText;
                var beatmapInfo = editorBeatmap.BeatmapInfo;
                Guid setId = beatmapInfo.BeatmapSet?.ID ?? Guid.Empty;
                string diffFileName = beatmapInfo.File?.Filename ?? "collab.osu";
                string title = string.IsNullOrWhiteSpace(editorBeatmap.Metadata.Title) ? "collab-map" : editorBeatmap.Metadata.Title;
                string safeName = sanitizeFilename(title) + ".osz";

                // Snapshot file list from Realm on the main thread before packaging on a background thread.
                var setFiles = new List<(string Filename, string StoragePath)>();
                if (setId != Guid.Empty)
                {
                    realm.Run(r =>
                    {
                        var set = r.Find<BeatmapSetInfo>(setId);
                        if (set == null)
                            return;

                        foreach (var f in set.Files)
                            setFiles.Add((f.Filename, f.File.GetStoragePath()));
                    });
                }

                var fileStorage = storage.GetStorageForDirectory(@"files");

                _ = Task.Run(async () =>
                {
                    try
                    {
                        byte[] oszBytes = buildOszPackage(liveOsuText, diffFileName, setFiles, fileStorage);
                        string hash = Convert.ToHexString(SHA256.HashData(oszBytes));
                        CollabLaunchConfig.LastAppliedPackageHash = hash;

                        var msg = new CollabMessage
                        {
                            Type = "beatmap_package",
                            Package = new CollabBeatmapPackagePayload
                            {
                                PackageHash = hash,
                                FileName = safeName,
                                DifficultyFileName = diffFileName,
                                Base64Osz = Convert.ToBase64String(oszBytes),
                                SenderId = LocalClientId,
                                FromHost = isHostSession,
                            }
                        };

                        Logger.Log($"[osu!colab] Uploading beatmap package '{safeName}' ({oszBytes.Length / 1024} KB, hash={hash[..8]})");
                        isUploadingPackage = true;
                        try
                        {
                            await sendTextAsync(msg.Serialize()).ConfigureAwait(false);
                        }
                        finally
                        {
                            isUploadingPackage = false;
                        }
                    }
                    catch (Exception ex)
                    {
                        Logger.Error(ex, "[osu!colab] Failed to package/broadcast beatmap archive");
                    }
                });
            }
            catch (Exception ex)
            {
                Logger.Error(ex, "[osu!colab] Failed to initiate beatmap package broadcast");
            }
        }

        private static byte[] buildOszPackage(
            string liveOsuText,
            string activeDiffFilename,
            List<(string Filename, string StoragePath)> setFiles,
            Storage fileStorage)
        {
            using var ms = new MemoryStream();
            using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
            {
                var added = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                // Always include the live in-memory .osu text for the active difficulty.
                string activeEntryName = activeDiffFilename.Replace('\\', '/');
                added.Add(activeEntryName);
                var osuEntry = zip.CreateEntry(activeEntryName, CompressionLevel.Fastest);
                using (var sw = new StreamWriter(osuEntry.Open(), Encoding.UTF8))
                    sw.Write(liveOsuText);

                long totalBytes = Encoding.UTF8.GetByteCount(liveOsuText);

                foreach (var (filename, storagePath) in setFiles)
                {
                    string entryName = filename.Replace('\\', '/');
                    if (added.Contains(entryName))
                        continue;

                    string ext = Path.GetExtension(entryName);
                    if (skipped_video_extensions.Contains(ext))
                        continue;

                    try
                    {
                        using var src = fileStorage.GetStream(storagePath);
                        if (src == null)
                            continue;

                        if (src.CanSeek && totalBytes + src.Length > max_package_raw_bytes)
                            continue;

                        added.Add(entryName);
                        var entry = zip.CreateEntry(entryName, CompressionLevel.NoCompression);
                        using var dst = entry.Open();
                        src.CopyTo(dst);
                        if (src.CanSeek)
                            totalBytes += src.Length;
                    }
                    catch
                    {
                    }
                }
            }

            return ms.ToArray();
        }

        private async Task applyRemoteBeatmapPackageAsync(CollabBeatmapPackagePayload pkg)
        {
            if (isReceivingPackage)
                return;

            isReceivingPackage = true;

            Schedule(() =>
            {
                StatusMessage = $"Downloading {pkg.FileName}...";
                notifyChanged();
            });

            try
            {
                byte[] oszBytes = Convert.FromBase64String(pkg.Base64Osz);
                Logger.Log($"[LazerCollab] Importing remote beatmap package '{pkg.FileName}' ({oszBytes.Length / 1024} KB)");

                if (!TrySanitizeIncomingOsz(oszBytes, out var safeStream, out string? sanitizeError) || safeStream == null)
                {
                    Schedule(() =>
                    {
                        setFreezeState(false);
                        notifications?.Post(new SimpleErrorNotification { Text = $"LazerCollab blocked unsafe beatmap package: {sanitizeError}" });
                    });
                    return;
                }

                using var ms = safeStream;
                var task = new ImportTask(ms, string.IsNullOrWhiteSpace(pkg.FileName) ? "collab-map.osz" : sanitizeFilename(pkg.FileName));
                var imported = await beatmapManager.Import(task, new ImportParameters { ImportImmediately = true }).ConfigureAwait(false);

                if (imported == null)
                {
                    Schedule(() =>
                    {
                        setFreezeState(false);
                        notifications?.Post(new SimpleErrorNotification { Text = $"LazerCollab: Failed to import synced beatmap ({pkg.FileName})." });
                    });
                    return;
                }

                BeatmapInfo? target = imported.PerformRead(set =>
                {
                    var standardDiffs = set.Beatmaps.Where(b => b.Ruleset.OnlineID == 0).ToList();
                    if (standardDiffs.Count == 0)
                        return null;

                    if (!string.IsNullOrWhiteSpace(pkg.DifficultyFileName))
                    {
                        var exact = standardDiffs.FirstOrDefault(b =>
                            string.Equals(b.File?.Filename, pkg.DifficultyFileName, StringComparison.OrdinalIgnoreCase));
                        if (exact != null)
                            return exact.Detach();
                    }

                    return standardDiffs[0].Detach();
                });

                if (target == null)
                {
                    Schedule(() => setFreezeState(false));
                    return;
                }

                // Persist transferred beatmap in recent history and export real .osu + assets to local beatmaps folder.
                CollabLocalFiles.RecordRecentMap(target, wasTransferred: true);
                CollabLocalFiles.SyncBeatmapFilesToExplorerFolder(null, target, realm, storage);

                string mapLabel = string.IsNullOrWhiteSpace(target.Metadata.Title)
                    ? pkg.FileName
                    : $"{target.Metadata.Title} [{target.DifficultyName}]";

                Schedule(() =>
                {
                    PrepareBeatmapSwitchRejoin(broadcastNewPackage: false, appliedPackageHash: pkg.PackageHash);
                    CollabLaunchConfig.RejoinSwitchNotice = $"Switched to {mapLabel}.";
                    editor.SwitchToDifficultyForCollab(target);
                });
            }
            catch (Exception ex)
            {
                Logger.Error(ex, "[osu!colab] Failed to apply remote beatmap package");
                Schedule(() =>
                {
                    setFreezeState(false);
                    notifications?.Post(new SimpleErrorNotification { Text = $"LazerCollab: Beatmap sync failed ({ex.Message})." });
                });
            }
            finally
            {
                isReceivingPackage = false;
            }
        }

        /// <summary>
        /// Validates an incoming remote .osz zip archive against zip bombs, path traversal (Zip Slip),
        /// and disallowed executable file types, repacking only verified safe beatmap entries.
        /// </summary>
        public static bool TrySanitizeIncomingOsz(byte[] rawOszBytes, out MemoryStream? safeStream, out string? error)
        {
            safeStream = null;
            error = null;

            if (rawOszBytes == null || rawOszBytes.Length == 0)
            {
                error = "Empty beatmap archive.";
                return false;
            }

            if (rawOszBytes.Length > max_package_raw_bytes + 4 * 1024 * 1024)
            {
                error = "Beatmap archive exceeds maximum allowed size.";
                return false;
            }

            try
            {
                using var inputMs = new MemoryStream(rawOszBytes, writable: false);
                using var inZip = new ZipArchive(inputMs, ZipArchiveMode.Read);

                if (inZip.Entries.Count == 0 || inZip.Entries.Count > max_osz_entries)
                {
                    error = $"Beatmap archive entry count ({inZip.Entries.Count}) is outside allowed range (1-{max_osz_entries}).";
                    return false;
                }

                var outMs = new MemoryStream();
                long totalDecompressed = 0;
                int osuFileCount = 0;
                byte[] copyBuf = new byte[16 * 1024];

                using (var outZip = new ZipArchive(outMs, ZipArchiveMode.Create, leaveOpen: true))
                {
                    var seenNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                    foreach (var entry in inZip.Entries)
                    {
                        if (string.IsNullOrEmpty(entry.Name))
                            continue;

                        string rawName = entry.FullName.Replace('\\', '/');

                        if (rawName.StartsWith('/')
                            || rawName.Contains('\0')
                            || rawName.Contains(':')
                            || rawName.Split('/').Any(seg => seg == ".." || seg == "."))
                        {
                            continue;
                        }

                        string ext = Path.GetExtension(rawName);
                        if (!allowed_osz_extensions.Contains(ext))
                            continue;

                        if (!seenNames.Add(rawName))
                            continue;

                        var outEntry = outZip.CreateEntry(rawName, CompressionLevel.NoCompression);
                        using var src = entry.Open();
                        using var dst = outEntry.Open();

                        int read;
                        while ((read = src.Read(copyBuf, 0, copyBuf.Length)) > 0)
                        {
                            totalDecompressed += read;
                            if (totalDecompressed > max_decompressed_osz_bytes)
                            {
                                outMs.Dispose();
                                error = "Beatmap archive exceeds maximum decompressed size (zip bomb protection).";
                                return false;
                            }

                            dst.Write(copyBuf, 0, read);
                        }

                        if (ext.Equals(".osu", StringComparison.OrdinalIgnoreCase))
                            osuFileCount++;
                    }
                }

                if (osuFileCount == 0)
                {
                    outMs.Dispose();
                    error = "Beatmap archive contains no valid .osu difficulty files.";
                    return false;
                }

                outMs.Position = 0;
                safeStream = outMs;
                return true;
            }
            catch (Exception ex)
            {
                error = $"Invalid beatmap archive ({ex.Message}).";
                return false;
            }
        }

        private static string sanitizeFilename(string raw)
        {
            var sb = new StringBuilder(raw.Length);
            char[] invalid = Path.GetInvalidFileNameChars();

            foreach (char c in raw)
                sb.Append(Array.IndexOf(invalid, c) >= 0 ? '_' : c);

            string clean = sb.ToString().Trim();
            return string.IsNullOrEmpty(clean) ? "collab-map" : clean;
        }

        private void broadcastCurrentBeatmap()
        {
            try
            {
                string osuText = encodeCurrentBeatmapText();
                if (string.Equals(osuText, lastSyncedOsuText, StringComparison.Ordinal))
                    return;

                lastSyncedOsuText = osuText;

                // Refresh selection anchors after canonical commit so subsequent drags start from the new position.
                refreshLocalSelectionAnchors();

                var meta = editorBeatmap.Metadata;
                var diff = editorBeatmap.Difficulty;

                var msg = new CollabMessage
                {
                    Type = "beatmap_state",
                    Beatmap = new CollabBeatmapPayload
                    {
                        OsuText = osuText,
                        SenderId = LocalClientId,
                        Title = meta.Title ?? string.Empty,
                        Artist = meta.Artist ?? string.Empty,
                        Creator = meta.Author.Username ?? string.Empty,
                        Version = editorBeatmap.BeatmapInfo.DifficultyName ?? string.Empty,
                        Source = meta.Source ?? string.Empty,
                        Tags = meta.Tags ?? string.Empty,
                        HP = diff.DrainRate,
                        CS = diff.CircleSize,
                        OD = diff.OverallDifficulty,
                        AR = diff.ApproachRate,
                        SliderMultiplier = diff.SliderMultiplier,
                        SliderTickRate = diff.SliderTickRate,
                    }
                };

                _ = sendTextAsync(msg.Serialize());
            }
            catch (Exception ex)
            {
                Logger.Error(ex, "[osu!colab] Failed to encode/broadcast beatmap state");
            }
        }

        private void applyRemoteBeatmap(CollabBeatmapPayload payload)
        {
            if (string.IsNullOrWhiteSpace(payload.OsuText))
                return;

            if (string.Equals(payload.OsuText, lastSyncedOsuText, StringComparison.Ordinal))
                return;

            isApplyingRemote = true;

            try
            {
                string localText = encodeCurrentBeatmapText();
                byte[] localBytes = Encoding.UTF8.GetBytes(localText);
                byte[] remoteBytes = Encoding.UTF8.GetBytes(payload.OsuText);

                var patcher = new LegacyEditorBeatmapPatcher(editorBeatmap);
                patcher.Patch(localBytes, remoteBytes);

                // If live drag already moved the HitObject(s) to the exact final position before patcher ran,
                // force a state save so HasUnsavedChanges reflects the remote commit accurately.
                if (hasActiveRemoteDrag)
                {
                    hasActiveRemoteDrag = false;
                    editorBeatmap.SaveState();
                }

                remoteDragTargets.Clear();

                // Sync difficulty & metadata fields
                var diff = editorBeatmap.Difficulty;
                bool diffChanged =
                    Math.Abs(diff.DrainRate - payload.HP) > 0.001f ||
                    Math.Abs(diff.CircleSize - payload.CS) > 0.001f ||
                    Math.Abs(diff.OverallDifficulty - payload.OD) > 0.001f ||
                    Math.Abs(diff.ApproachRate - payload.AR) > 0.001f ||
                    Math.Abs(diff.SliderMultiplier - payload.SliderMultiplier) > 0.001 ||
                    Math.Abs(diff.SliderTickRate - payload.SliderTickRate) > 0.001;

                if (diffChanged)
                {
                    diff.DrainRate = payload.HP;
                    diff.CircleSize = payload.CS;
                    diff.OverallDifficulty = payload.OD;
                    diff.ApproachRate = payload.AR;
                    diff.SliderMultiplier = payload.SliderMultiplier;
                    diff.SliderTickRate = payload.SliderTickRate;
                    editorBeatmap.UpdateAllHitObjects();
                }

                var meta = editorBeatmap.Metadata;
                if (!string.IsNullOrEmpty(payload.Title)) meta.Title = payload.Title;
                if (!string.IsNullOrEmpty(payload.Artist)) meta.Artist = payload.Artist;
                if (!string.IsNullOrEmpty(payload.Version)) editorBeatmap.BeatmapInfo.DifficultyName = payload.Version;
                meta.Source = payload.Source ?? string.Empty;
                meta.Tags = payload.Tags ?? string.Empty;

                lastSyncedOsuText = encodeCurrentBeatmapText();
                localUndo.SyncBaseline(lastSyncedOsuText);
                refreshLocalSelectionAnchors();
                lastAnyEditTime = Time.Current;

                if (isHostSession && hostSwitchBrowsing)
                {
                    const string reason = "Beatmap change cancelled because an edit occurred. Everyone must save (Ctrl+S) first.";
                    EndHostBeatmapSelectionCancelled(reason);
                    BeatmapSwitchAborted?.Invoke(reason);
                }

                if (editor.HasUnsavedChangesForCollab != lastSentUnsaved)
                {
                    lastPresenceSendTime = Time.Current;
                    sendPresence();
                }
            }
            catch (Exception ex)
            {
                Logger.Error(ex, "[osu!colab] Failed to patch remote beatmap");
            }
            finally
            {
                isApplyingRemote = false;
                dirtyBeatmapBroadcast = false;
            }
        }

        private async Task sendTextAsync(string json)
        {
            var ws = socket;
            var cts = socketCts;
            if (ws == null || cts == null || ws.State != WebSocketState.Open)
                return;

            byte[] bytes = Encoding.UTF8.GetBytes(json);

            await sendLock.WaitAsync(cts.Token).ConfigureAwait(false);

            try
            {
                if (ws.State == WebSocketState.Open)
                    await ws.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text, true, cts.Token).ConfigureAwait(false);
            }
            catch
            {
            }
            finally
            {
                sendLock.Release();
            }
        }

        private void notifyChanged() => StateChanged?.Invoke();

        protected override void Dispose(bool isDisposing)
        {
            if (changeHandler != null)
                changeHandler.OnStateChange -= onLocalCommittedStateChange;

            if (editorBeatmap != null)
            {
                editorBeatmap.TransactionEnded -= onLocalCommittedStateChange;
                editorBeatmap.SaveStateTriggered -= onLocalCommittedStateChange;
                editorBeatmap.HitObjectUpdated -= onHitObjectUpdated;
                editorBeatmap.SelectedHitObjects.CollectionChanged -= onLocalSelectionChanged;
            }

            if (editor != null)
                editor.Saved -= onLocalBeatmapSaved;

            // Do not clear Rejoin state here so beatmap switches inside an active room preserve room continuity.
            // Do not dispose sendLock here because disconnectSocketOnly may still be flushing a final message asynchronously.
            disconnectSocketOnly();
            base.Dispose(isDisposing);
        }
    }
}
