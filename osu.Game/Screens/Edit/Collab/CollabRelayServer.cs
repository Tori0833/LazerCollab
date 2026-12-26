// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using osu.Framework.Logging;

namespace osu.Game.Screens.Edit.Collab
{
    /// <summary>
    /// Embedded in-process WebSocket relay server for osu!colab rooms.
    /// Requires no external runtime or admin privileges.
    /// </summary>
    public sealed class CollabRelayServer : IDisposable
    {
        private sealed class RoomClient
        {
            public required string ClientId { get; init; }
            public required WebSocket Socket { get; init; }
            public SemaphoreSlim SendLock { get; } = new SemaphoreSlim(1, 1);
        }

        private sealed class RoomState
        {
            public required string RoomCode { get; init; }
            public string Password { get; set; } = string.Empty;
            public string? HostId { get; set; }
            public string HostToken { get; set; } = string.Empty;
            public ConcurrentDictionary<string, RoomClient> Clients { get; } = new ConcurrentDictionary<string, RoomClient>();
            public ConcurrentDictionary<string, CollabPeerState> Peers { get; } = new ConcurrentDictionary<string, CollabPeerState>();
            public CollabBeatmapPayload? LatestBeatmap { get; set; }
            public CollabBeatmapPackagePayload? LatestPackage { get; set; }
            public long Revision;
        }

        private HttpListener? listener;
        private CancellationTokenSource? cts;
        private readonly ConcurrentDictionary<string, RoomState> rooms = new ConcurrentDictionary<string, RoomState>(StringComparer.OrdinalIgnoreCase);

        public int Port { get; private set; }
        public bool BoundAllInterfaces { get; private set; }
        public bool IsRunning => listener?.IsListening == true;

        public void Start(int preferredPort = 7270)
        {
            if (IsRunning)
                return;

            Exception? lastError = null;

            for (int port = preferredPort; port < preferredPort + 15; port++)
            {
                // Try wildcard first for LAN access, then fall back to localhost (works without Admin ACL)
                if (tryBind($"http://+:{port}/", port, true, out lastError))
                    break;

                if (tryBind($"http://localhost:{port}/", port, false, out lastError))
                    break;
            }

            if (!IsRunning)
                throw new InvalidOperationException($"Failed to start collab server: {lastError?.Message}", lastError);

            cts = new CancellationTokenSource();
            _ = Task.Run(() => acceptLoopAsync(cts.Token));
        }

        private bool tryBind(string prefix, int port, bool wildcard, out Exception? error)
        {
            error = null;
            var candidate = new HttpListener();
            candidate.Prefixes.Add(prefix);

            try
            {
                candidate.Start();
                listener = candidate;
                Port = port;
                BoundAllInterfaces = wildcard;
                Logger.Log($"[osu!colab] Relay server listening on {prefix}");
                return true;
            }
            catch (Exception ex)
            {
                error = ex;
                try { candidate.Close(); }
                catch { }
                return false;
            }
        }

        public static string? GetLocalLanAddress()
        {
            try
            {
                foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (ni.OperationalStatus != OperationalStatus.Up || ni.NetworkInterfaceType == NetworkInterfaceType.Loopback)
                        continue;

                    foreach (var ua in ni.GetIPProperties().UnicastAddresses)
                    {
                        if (ua.Address.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(ua.Address))
                            return ua.Address.ToString();
                    }
                }
            }
            catch
            {
            }

            return null;
        }

        private async Task acceptLoopAsync(CancellationToken token)
        {
            while (!token.IsCancellationRequested && listener != null && listener.IsListening)
            {
                HttpListenerContext ctx;

                try
                {
                    ctx = await listener.GetContextAsync().ConfigureAwait(false);
                }
                catch
                {
                    break;
                }

                if (!ctx.Request.IsWebSocketRequest)
                {
                    byte[] body = Encoding.UTF8.GetBytes("{\"ok\":true,\"app\":\"osu!colab\"}");
                    ctx.Response.ContentType = "application/json";
                    ctx.Response.StatusCode = 200;
                    ctx.Response.ContentLength64 = body.Length;
                    await ctx.Response.OutputStream.WriteAsync(body, token).ConfigureAwait(false);
                    ctx.Response.Close();
                    continue;
                }

                _ = Task.Run(() => handleClientAsync(ctx, token), token);
            }
        }

        private async Task handleClientAsync(HttpListenerContext ctx, CancellationToken token)
        {
            WebSocket? socket = null;
            RoomState? room = null;
            string clientId = Guid.NewGuid().ToString("N")[..8];

            try
            {
                var wsCtx = await ctx.AcceptWebSocketAsync(null).ConfigureAwait(false);
                socket = wsCtx.WebSocket;

                string path = (ctx.Request.Url?.AbsolutePath ?? string.Empty).Trim('/');
                string roomCode = path.StartsWith("room/", StringComparison.OrdinalIgnoreCase)
                    ? Uri.UnescapeDataString(path[5..])
                    : Uri.UnescapeDataString(path);
                roomCode = roomCode.Trim();

                string action = (ctx.Request.QueryString["action"] ?? "join").Trim().ToLowerInvariant();
                string providedPassword = (ctx.Request.QueryString["password"] ?? string.Empty).Trim();
                string providedHostToken = (ctx.Request.QueryString["hostToken"] ?? string.Empty).Trim();

                var client = new RoomClient { ClientId = clientId, Socket = socket };

                if (string.IsNullOrEmpty(roomCode))
                {
                    await sendAsync(client, new CollabMessage
                    {
                        Type = "error",
                        ErrorCode = "invalid_room",
                        ErrorMessage = "Please enter a valid room code.",
                    }.Serialize(), token).ConfigureAwait(false);
                    return;
                }

                string roomKey = roomCode.ToLowerInvariant();

                if (action == "host")
                {
                    if (rooms.TryGetValue(roomKey, out var existing) && !existing.Clients.IsEmpty)
                    {
                        await sendAsync(client, new CollabMessage
                        {
                            Type = "error",
                            ErrorCode = "room_exists",
                            ErrorMessage = $"Room '{roomCode}' already exists.",
                        }.Serialize(), token).ConfigureAwait(false);
                        return;
                    }

                    room = rooms.GetOrAdd(roomKey, _ => new RoomState { RoomCode = roomCode });
                    room.Password = providedPassword;
                    room.HostId = clientId;
                    room.HostToken = Guid.NewGuid().ToString("N");
                }
                else if (action == "rejoin_host")
                {
                    if (rooms.TryGetValue(roomKey, out var existing))
                    {
                        if (string.IsNullOrEmpty(providedHostToken) || !string.Equals(providedHostToken, existing.HostToken, StringComparison.Ordinal))
                        {
                            await sendAsync(client, new CollabMessage
                            {
                                Type = "error",
                                ErrorCode = "unauthorized",
                                ErrorMessage = "Invalid host authentication token.",
                            }.Serialize(), token).ConfigureAwait(false);
                            return;
                        }

                        room = existing;
                        room.HostId = clientId;
                    }
                    else
                    {
                        room = rooms.GetOrAdd(roomKey, _ => new RoomState { RoomCode = roomCode, Password = providedPassword });
                        room.HostId = clientId;
                        room.HostToken = Guid.NewGuid().ToString("N");
                    }
                }
                else
                {
                    if (!rooms.TryGetValue(roomKey, out var existing) || existing.Clients.IsEmpty)
                    {
                        await sendAsync(client, new CollabMessage
                        {
                            Type = "error",
                            ErrorCode = "room_not_found",
                            ErrorMessage = $"Room '{roomCode}' does not exist.",
                        }.Serialize(), token).ConfigureAwait(false);
                        return;
                    }

                    if (!string.IsNullOrEmpty(existing.Password) && !string.Equals(providedPassword, existing.Password, StringComparison.Ordinal))
                    {
                        await sendAsync(client, new CollabMessage
                        {
                            Type = "error",
                            ErrorCode = "invalid_password",
                            ErrorMessage = string.IsNullOrEmpty(providedPassword) ? "This room requires a password." : "Incorrect room password.",
                        }.Serialize(), token).ConfigureAwait(false);
                        return;
                    }

                    room = existing;
                }

                room.Clients[clientId] = client;

                // Send welcome with assigned ID, active peers, and latest canonical beatmap
                var welcome = new CollabMessage
                {
                    Type = "welcome",
                    ClientId = clientId,
                    RoomCode = room.RoomCode,
                    HasPassword = !string.IsNullOrEmpty(room.Password),
                    HostToken = string.Equals(room.HostId, clientId, StringComparison.Ordinal) ? room.HostToken : null,
                    Peers = room.Peers.Values.ToList(),
                    Beatmap = room.LatestBeatmap,
                    Package = room.LatestPackage,
                };
                await sendAsync(client, welcome.Serialize(), token).ConfigureAwait(false);

                // Receive loop
                byte[] buffer = new byte[16 * 1024];

                while (socket.State == WebSocketState.Open && !token.IsCancellationRequested)
                {
                    using var ms = new MemoryStream();
                    WebSocketReceiveResult result;

                    do
                    {
                        result = await socket.ReceiveAsync(new ArraySegment<byte>(buffer), token).ConfigureAwait(false);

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
                    if (msg == null)
                        continue;

                    if (msg.Type == "presence" && msg.Peer != null)
                    {
                        msg.Peer.ClientId = clientId;
                        msg.Peer.IsHost = string.Equals(room.HostId, clientId, StringComparison.Ordinal);
                        room.Peers[clientId] = msg.Peer;
                        string broadcastJson = new CollabMessage
                        {
                            Type = "presence",
                            ClientId = clientId,
                            Peer = msg.Peer,
                        }.Serialize();
                        await broadcastAsync(room, broadcastJson, clientId, token).ConfigureAwait(false);
                    }
                    else if (msg.Type == "update_password")
                    {
                        if (string.Equals(room.HostId, clientId, StringComparison.Ordinal))
                        {
                            room.Password = (msg.Password ?? string.Empty).Trim();
                            string notice = string.IsNullOrEmpty(room.Password)
                                ? "Host removed the room password."
                                : "Host updated the room password.";
                            string broadcastJson = new CollabMessage
                            {
                                Type = "password_changed",
                                ClientId = clientId,
                                HasPassword = !string.IsNullOrEmpty(room.Password),
                                ErrorMessage = notice,
                            }.Serialize();
                            await broadcastAsync(room, broadcastJson, string.Empty, token).ConfigureAwait(false);
                        }
                    }
                    else if (msg.Type == "transfer_host" && !string.IsNullOrWhiteSpace(msg.TargetClientId))
                    {
                        if (string.Equals(room.HostId, clientId, StringComparison.Ordinal)
                            && !string.Equals(msg.TargetClientId, clientId, StringComparison.Ordinal)
                            && room.Clients.ContainsKey(msg.TargetClientId))
                        {
                            room.HostId = msg.TargetClientId;
                            room.HostToken = Guid.NewGuid().ToString("N");
                            string targetName = room.Peers.TryGetValue(msg.TargetClientId, out var tp) ? tp.Name : "Collaborator";
                            foreach (var peerClient in room.Clients.Values)
                            {
                                string msgJson = new CollabMessage
                                {
                                    Type = "host_changed",
                                    ClientId = msg.TargetClientId,
                                    HostToken = string.Equals(peerClient.ClientId, msg.TargetClientId, StringComparison.Ordinal) ? room.HostToken : null,
                                    ErrorMessage = $"{targetName} is now the room host.",
                                }.Serialize();
                                await sendAsync(peerClient, msgJson, token).ConfigureAwait(false);
                            }
                        }
                    }
                    else if (msg.Type == "kick_peer" && !string.IsNullOrWhiteSpace(msg.TargetClientId))
                    {
                        if (string.Equals(room.HostId, clientId, StringComparison.Ordinal)
                            && !string.Equals(msg.TargetClientId, clientId, StringComparison.Ordinal)
                            && room.Clients.TryRemove(msg.TargetClientId, out var targetClient))
                        {
                            room.Peers.TryRemove(msg.TargetClientId, out _);
                            await sendAsync(targetClient, new CollabMessage
                            {
                                Type = "kicked",
                                ErrorMessage = "You were kicked from the room by the host.",
                            }.Serialize(), token).ConfigureAwait(false);

                            try
                            {
                                using var closeCts = new CancellationTokenSource(TimeSpan.FromSeconds(1));
                                await targetClient.Socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "kicked", closeCts.Token).ConfigureAwait(false);
                            }
                            catch
                            {
                            }

                            string leftJson = new CollabMessage
                            {
                                Type = "peer_left",
                                ClientId = msg.TargetClientId,
                            }.Serialize();
                            await broadcastAsync(room, leftJson, msg.TargetClientId, token).ConfigureAwait(false);
                        }
                    }
                    else if (msg.Type == "beatmap_switch_start" && msg.SwitchState != null)
                    {
                        if (!string.Equals(room.HostId, clientId, StringComparison.Ordinal))
                            continue;

                        if (msg.SwitchState.Committing)
                        {
                            room.LatestPackage = null;
                            room.LatestBeatmap = null;
                        }

                        string broadcastJson = new CollabMessage
                        {
                            Type = "beatmap_switch_start",
                            ClientId = clientId,
                            SwitchState = msg.SwitchState,
                        }.Serialize();
                        await broadcastAsync(room, broadcastJson, clientId, token).ConfigureAwait(false);
                    }
                    else if (msg.Type == "beatmap_switch_cancel")
                    {
                        if (!string.Equals(room.HostId, clientId, StringComparison.Ordinal))
                            continue;

                        string broadcastJson = new CollabMessage
                        {
                            Type = "beatmap_switch_cancel",
                            ClientId = clientId,
                            SwitchState = msg.SwitchState,
                        }.Serialize();
                        await broadcastAsync(room, broadcastJson, clientId, token).ConfigureAwait(false);
                    }
                    else if (msg.Type == "beatmap_package" && msg.Package != null)
                    {
                        if (!string.Equals(room.HostId, clientId, StringComparison.Ordinal))
                            continue;

                        long rev = Interlocked.Increment(ref room.Revision);
                        msg.Package.Revision = rev;
                        msg.Package.SenderId = clientId;
                        msg.Package.FromHost = true;
                        room.LatestPackage = msg.Package;
                        room.LatestBeatmap = null;

                        string broadcastJson = new CollabMessage
                        {
                            Type = "beatmap_package",
                            ClientId = clientId,
                            Package = msg.Package,
                        }.Serialize();
                        await broadcastAsync(room, broadcastJson, clientId, token).ConfigureAwait(false);
                    }
                    else if (msg.Type == "beatmap_state" && msg.Beatmap != null)
                    {
                        long rev = Interlocked.Increment(ref room.Revision);
                        msg.Beatmap.Revision = rev;
                        msg.Beatmap.SenderId = clientId;
                        room.LatestBeatmap = msg.Beatmap;

                        string broadcastJson = new CollabMessage
                        {
                            Type = "beatmap_state",
                            ClientId = clientId,
                            Beatmap = msg.Beatmap,
                        }.Serialize();
                        await broadcastAsync(room, broadcastJson, clientId, token).ConfigureAwait(false);
                    }
                }
            }
            catch
            {
                // Client disconnected
            }
            finally
            {
                if (room != null)
                {
                    room.Clients.TryRemove(clientId, out _);
                    room.Peers.TryRemove(clientId, out _);

                    string leftJson = new CollabMessage
                    {
                        Type = "peer_left",
                        ClientId = clientId,
                    }.Serialize();

                    try
                    {
                        await broadcastAsync(room, leftJson, clientId, CancellationToken.None).ConfigureAwait(false);
                    }
                    catch
                    {
                    }
                }

                if (socket != null)
                {
                    try
                    {
                        if (socket.State == WebSocketState.Open || socket.State == WebSocketState.CloseReceived)
                            await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "bye", CancellationToken.None).ConfigureAwait(false);
                    }
                    catch
                    {
                    }

                    socket.Dispose();
                }
            }
        }

        private static async Task broadcastAsync(RoomState room, string json, string excludeClientId, CancellationToken token)
        {
            foreach (var kv in room.Clients)
            {
                if (string.Equals(kv.Key, excludeClientId, StringComparison.Ordinal))
                    continue;

                await sendAsync(kv.Value, json, token).ConfigureAwait(false);
            }
        }

        private static async Task sendAsync(RoomClient client, string json, CancellationToken token)
        {
            if (client.Socket.State != WebSocketState.Open)
                return;

            byte[] bytes = Encoding.UTF8.GetBytes(json);

            await client.SendLock.WaitAsync(token).ConfigureAwait(false);

            try
            {
                if (client.Socket.State == WebSocketState.Open)
                    await client.Socket.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text, true, token).ConfigureAwait(false);
            }
            catch
            {
            }
            finally
            {
                client.SendLock.Release();
            }
        }

        public void Dispose()
        {
            try { cts?.Cancel(); }
            catch { }

            try { listener?.Stop(); }
            catch { }

            try { listener?.Close(); }
            catch { }

            listener = null;
            cts?.Dispose();
            cts = null;
        }
    }
}
