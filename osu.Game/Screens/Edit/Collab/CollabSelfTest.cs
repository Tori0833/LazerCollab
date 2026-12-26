// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.WebSockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace osu.Game.Screens.Edit.Collab
{
    /// <summary>
    /// Headless self-test validating CollabRelayServer WebSocket handshake,
    /// presence relay, beatmap_state broadcast, and disconnect peer_left notification.
    /// </summary>
    public static class CollabSelfTest
    {
        public static async Task<int> RunAsync()
        {
            using var server = new CollabRelayServer();
            server.Start(7275);
            string baseUrl = $"ws://localhost:{server.Port}/room/selftest-room";

            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));

            // Test joining a non-existent room is rejected
            using (var badJoin = new ClientWebSocket())
            {
                await badJoin.ConnectAsync(new Uri($"ws://localhost:{server.Port}/room/does-not-exist?action=join"), cts.Token).ConfigureAwait(false);
                var err = await recvAsync(badJoin, cts.Token).ConfigureAwait(false);
                if (err?.Type != "error" || err.ErrorCode != "room_not_found")
                    throw new InvalidOperationException("Joining nonexistent room was not rejected with room_not_found");
            }

            using var c1 = new ClientWebSocket();
            using var c2 = new ClientWebSocket();

            await c1.ConnectAsync(new Uri($"{baseUrl}?action=host&password=secret123"), cts.Token).ConfigureAwait(false);
            var w1 = await recvAsync(c1, cts.Token).ConfigureAwait(false);
            if (w1?.Type != "welcome" || string.IsNullOrEmpty(w1.ClientId) || !w1.HasPassword || string.IsNullOrEmpty(w1.HostToken))
                throw new InvalidOperationException("Client 1 did not receive welcome with password flag and hostToken");

            // Test spoofing rejoin_host without hostToken is rejected
            using (var hijack = new ClientWebSocket())
            {
                await hijack.ConnectAsync(new Uri($"{baseUrl}?action=rejoin_host&hostToken=fake-token"), cts.Token).ConfigureAwait(false);
                var err = await recvAsync(hijack, cts.Token).ConfigureAwait(false);
                if (err?.Type != "error" || err.ErrorCode != "unauthorized")
                    throw new InvalidOperationException("Spoofed rejoin_host was not rejected with unauthorized");
            }

            // Test joining with wrong password is rejected
            using (var wrongPw = new ClientWebSocket())
            {
                await wrongPw.ConnectAsync(new Uri($"{baseUrl}?action=join&password=wrong"), cts.Token).ConfigureAwait(false);
                var err = await recvAsync(wrongPw, cts.Token).ConfigureAwait(false);
                if (err?.Type != "error" || err.ErrorCode != "invalid_password")
                    throw new InvalidOperationException("Joining with wrong password was not rejected with invalid_password");
            }

            await c2.ConnectAsync(new Uri($"{baseUrl}?action=join&password=secret123"), cts.Token).ConfigureAwait(false);
            var w2 = await recvAsync(c2, cts.Token).ConfigureAwait(false);
            if (w2?.Type != "welcome" || string.IsNullOrEmpty(w2.ClientId) || !string.IsNullOrEmpty(w2.HostToken))
                throw new InvalidOperationException("Client 2 welcome invalid or leaked hostToken");

            // Test non-host trying to spoof host: true in presence is overwritten to host: false by server
            await sendAsync(c2, new CollabMessage
            {
                Type = "presence",
                Peer = new CollabPeerState
                {
                    Name = "Sneaky Joiner",
                    IsHost = true,
                }
            }, cts.Token).ConfigureAwait(false);

            var spoofCheck = await recvAsync(c1, cts.Token).ConfigureAwait(false);
            if (spoofCheck?.Type != "presence" || spoofCheck.Peer?.IsHost != false)
                throw new InvalidOperationException("Server failed to overwrite spoofed peer.host=true");

            // Test presence relay c1 -> c2
            await sendAsync(c1, new CollabMessage
            {
                Type = "presence",
                Peer = new CollabPeerState
                {
                    Name = "Mapper One",
                    ColorHex = "#ff66aa",
                    CursorX = 256,
                    CursorY = 192,
                    CursorVisible = true,
                    CurrentTimeMs = 1234,
                    ActiveTool = "HitCircle",
                }
            }, cts.Token).ConfigureAwait(false);

            var p2 = await recvAsync(c2, cts.Token).ConfigureAwait(false);
            if (p2?.Type != "presence" || p2.Peer?.Name != "Mapper One" || Math.Abs(p2.Peer.CursorX - 256) > 0.1f)
                throw new InvalidOperationException("Client 2 did not receive relayed presence");

            // Test beatmap_state broadcast c1 -> c2
            const string sampleOsu = "osu file format v128\r\n[HitObjects]\r\n256,192,1000,1,0,0:0:0:0:\r\n";
            await sendAsync(c1, new CollabMessage
            {
                Type = "beatmap_state",
                Beatmap = new CollabBeatmapPayload
                {
                    OsuText = sampleOsu,
                    Title = "Collab Test",
                    CS = 4.5f,
                }
            }, cts.Token).ConfigureAwait(false);

            var b2 = await recvAsync(c2, cts.Token).ConfigureAwait(false);
            if (b2?.Type != "beatmap_state" || b2.Beatmap?.OsuText != sampleOsu || b2.Beatmap?.Title != "Collab Test")
                throw new InvalidOperationException("Client 2 did not receive beatmap_state");

            // Test hot-changing room password while hosting
            await sendAsync(c1, new CollabMessage
            {
                Type = "update_password",
                Password = "newpassword456",
            }, cts.Token).ConfigureAwait(false);

            var pw1 = await recvAsync(c1, cts.Token).ConfigureAwait(false);
            var pw2 = await recvAsync(c2, cts.Token).ConfigureAwait(false);
            if (pw1?.Type != "password_changed" || !pw1.HasPassword || pw2?.Type != "password_changed" || !pw2.HasPassword)
                throw new InvalidOperationException("Hot password update did not broadcast password_changed");

            using (var oldPwJoin = new ClientWebSocket())
            {
                await oldPwJoin.ConnectAsync(new Uri($"{baseUrl}?action=join&password=secret123"), cts.Token).ConfigureAwait(false);
                var err = await recvAsync(oldPwJoin, cts.Token).ConfigureAwait(false);
                if (err?.Type != "error" || err.ErrorCode != "invalid_password")
                    throw new InvalidOperationException("Old password was not rejected after hot password change");
            }

            // Test transfer_host c1 -> c2
            await sendAsync(c1, new CollabMessage
            {
                Type = "transfer_host",
                TargetClientId = w2.ClientId,
            }, cts.Token).ConfigureAwait(false);

            var h1 = await recvAsync(c1, cts.Token).ConfigureAwait(false);
            var h2 = await recvAsync(c2, cts.Token).ConfigureAwait(false);
            if (h1?.Type != "host_changed" || h1.ClientId != w2.ClientId || h2?.Type != "host_changed" || h2.ClientId != w2.ClientId)
                throw new InvalidOperationException("Host transfer did not broadcast host_changed to both clients");

            // Test kick_peer: new host c2 kicks c1
            await sendAsync(c2, new CollabMessage
            {
                Type = "kick_peer",
                TargetClientId = w1.ClientId,
            }, cts.Token).ConfigureAwait(false);

            var kickedMsg = await recvAsync(c1, cts.Token).ConfigureAwait(false);
            var left = await recvAsync(c2, cts.Token).ConfigureAwait(false);
            if (kickedMsg?.Type != "kicked")
                throw new InvalidOperationException("Kicked client did not receive kicked message");
            if (left?.Type != "peer_left" || left.ClientId != w1.ClientId)
                throw new InvalidOperationException("Remaining client did not receive peer_left after kick");

            // Test per-user local undo/redo isolation
            const string baseMap = "osu file format v14\n\n[HitObjects]\n100,100,1000,1,0,0:0:0:0:\n";
            const string afterUserAAdd = "osu file format v14\n\n[HitObjects]\n100,100,1000,1,0,0:0:0:0:\n200,200,1500,1,0,0:0:0:0:\n";
            const string afterUserBAdd = "osu file format v14\n\n[HitObjects]\n100,100,1000,1,0,0:0:0:0:\n200,200,1500,1,0,0:0:0:0:\n300,300,2000,1,0,0:0:0:0:\n";

            var undoA = new CollabLocalUndoManager();
            undoA.Reset(baseMap);
            if (!undoA.RecordLocalChange(afterUserAAdd))
                throw new InvalidOperationException("User A local change was not recorded");

            // Remote User B adds a note -> synced to baseline only, NOT pushed to User A's undo stack
            undoA.SyncBaseline(afterUserBAdd);

            if (!undoA.TryUndo(afterUserBAdd, out string afterUndoA))
                throw new InvalidOperationException("User A undo failed");

            if (afterUndoA.Contains("200,200,1500", StringComparison.Ordinal))
                throw new InvalidOperationException("User A undo did not remove User A's note");

            if (!afterUndoA.Contains("300,300,2000", StringComparison.Ordinal))
                throw new InvalidOperationException("User A undo mistakenly removed User B's note");

            if (!undoA.TryRedo(afterUndoA, out string afterRedoA)
                || !afterRedoA.Contains("200,200,1500", StringComparison.Ordinal)
                || !afterRedoA.Contains("300,300,2000", StringComparison.Ordinal))
            {
                throw new InvalidOperationException("User A redo failed to restore User A's note while keeping User B's note");
            }

            // Test A -> B -> A -> B Undo -> B Redo on the SAME slider (must replace in place, NEVER duplicate!)
            const string sliderS0 = "100,100,2000,2,0,B|150:120|200:100,1,120";
            const string sliderS1 = "120,110,2000,2,0,B|170:130|220:110,1,120"; // User A edit 1
            const string sliderS2 = "120,110,2000,2,0,B|180:160|240:140,1,140"; // User B edit 2
            const string sliderS3 = "160,140,2000,2,0,B|210:190|280:170,1,150"; // User A edit 3
            const string otherCircle = "50,50,1000,1,0,0:0:0:0:";

            string mapS0 = $"osu file format v14\n\n[HitObjects]\n{otherCircle}\n{sliderS0}\n";
            string mapS1 = $"osu file format v14\n\n[HitObjects]\n{otherCircle}\n{sliderS1}\n";
            string mapS2 = $"osu file format v14\n\n[HitObjects]\n{otherCircle}\n{sliderS2}\n";
            string mapS3 = $"osu file format v14\n\n[HitObjects]\n{otherCircle}\n{sliderS3}\n";

            var undoB = new CollabLocalUndoManager();
            undoB.Reset(mapS0);
            undoB.SyncBaseline(mapS1); // User A edited S0 -> S1
            if (!undoB.RecordLocalChange(mapS2)) // User B edited S1 -> S2
                throw new InvalidOperationException("User B slider edit was not recorded");
            undoB.SyncBaseline(mapS3); // User A edited S2 -> S3

            if (!undoB.TryUndo(mapS3, out string afterUndoB))
                throw new InvalidOperationException("User B undo after A->B->A failed");

            string[] hitObjectsAfterUndoB = afterUndoB
                .Split(new[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries)
                .SkipWhile(l => !string.Equals(l.Trim(), "[HitObjects]", StringComparison.OrdinalIgnoreCase))
                .Skip(1)
                .TakeWhile(l => !l.Trim().StartsWith('['))
                .ToArray();

            if (hitObjectsAfterUndoB.Length != 2)
                throw new InvalidOperationException($"Expected 2 HitObjects after A->B->A->B undo (no duplicate!), got {hitObjectsAfterUndoB.Length}");

            if (!afterUndoB.Contains(sliderS1, StringComparison.Ordinal) || afterUndoB.Contains(sliderS3, StringComparison.Ordinal))
                throw new InvalidOperationException("User B undo did not replace S3 in-place with S1");

            if (!undoB.TryRedo(afterUndoB, out string afterRedoB))
                throw new InvalidOperationException("User B redo after A->B->A->B undo failed");

            string[] hitObjectsAfterRedoB = afterRedoB
                .Split(new[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries)
                .SkipWhile(l => !string.Equals(l.Trim(), "[HitObjects]", StringComparison.OrdinalIgnoreCase))
                .Skip(1)
                .TakeWhile(l => !l.Trim().StartsWith('['))
                .ToArray();

            if (hitObjectsAfterRedoB.Length != 2 || !afterRedoB.Contains(sliderS3, StringComparison.Ordinal))
                throw new InvalidOperationException($"Expected 2 HitObjects with S3 restored after Redo, got {hitObjectsAfterRedoB.Length}");

            // Test incoming .osz sanitizer strips path traversal & .exe while preserving .osu
            byte[] maliciousOsz;
            using (var rawMs = new MemoryStream())
            {
                using (var z = new ZipArchive(rawMs, ZipArchiveMode.Create, leaveOpen: true))
                {
                    using (var sw = new StreamWriter(z.CreateEntry("../../evil.exe").Open()))
                        sw.Write("MZ_FAKE_EXE");
                    using (var sw = new StreamWriter(z.CreateEntry("payload.bat").Open()))
                        sw.Write("@echo hacked");
                    using (var sw = new StreamWriter(z.CreateEntry("map.osu").Open()))
                        sw.Write("osu file format v14\n[HitObjects]\n256,192,1000,1,0,0:0:0:0:\n");
                }

                maliciousOsz = rawMs.ToArray();
            }

            if (!CollabSessionController.TrySanitizeIncomingOsz(maliciousOsz, out var cleanStream, out string? sanitizeErr) || cleanStream == null)
                throw new InvalidOperationException($"OSZ sanitizer unexpectedly rejected valid map: {sanitizeErr}");

            using (cleanStream)
            using (var verifyZip = new ZipArchive(cleanStream, ZipArchiveMode.Read))
            {
                if (verifyZip.Entries.Count != 1 || verifyZip.Entries[0].FullName != "map.osu")
                    throw new InvalidOperationException($"OSZ sanitizer failed to strip unsafe entries (count={verifyZip.Entries.Count})");
            }

            Console.WriteLine($"[LazerCollab selftest] PASSED (port={server.Port}, c1={w1.ClientId}, c2={w2.ClientId}, localUndo=OK, sliderConflictUndo=OK, security=OK)");
            return 0;
        }

        private static async Task sendAsync(ClientWebSocket ws, CollabMessage msg, CancellationToken token)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(msg.Serialize());
            await ws.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text, true, token).ConfigureAwait(false);
        }

        private static async Task<CollabMessage?> recvAsync(ClientWebSocket ws, CancellationToken token)
        {
            byte[] buf = new byte[16 * 1024];
            using var ms = new MemoryStream();
            WebSocketReceiveResult res;
            do
            {
                res = await ws.ReceiveAsync(new ArraySegment<byte>(buf), token).ConfigureAwait(false);
                ms.Write(buf, 0, res.Count);
            } while (!res.EndOfMessage);

            return CollabMessage.Deserialize(Encoding.UTF8.GetString(ms.ToArray()));
        }
    }
}
