#!/usr/bin/env python3
"""
LazerCollab Dedicated WebSocket Relay Server (Zero-dependency Python 3.8+ stdlib RFC 6455).
Security & Abuse Hardening:
  - Server-authoritative room host (never trusts client-sent host / fromHost flags)
  - Cryptographic per-room hostToken required for action=rejoin_host
  - Anti-brute-force temporary IP ban after repeated failed room/password attempts
  - Strict presence payload sanitization (clamped names, valid hex, finite coords, max 128 selections)
  - Per-IP connection, handshake, and room-creation rate limits + global room/peer/connection caps
  - Per-client token-bucket message rate limiter & slow-client write timeouts
  - Header/control/package size caps + global 256 MB cached-package LRU memory cap
  - Proxy-aware real-IP extraction (CF-Connecting-IP / X-Forwarded-For on loopback proxy)
"""

import asyncio
import base64
from collections import deque
import hashlib
import json
import math
import os
import re
import secrets
import struct
import time
import urllib.parse
import uuid
from typing import Deque, Dict, Optional, Set, Tuple

HOST = os.environ.get("LAZERCOLLAB_HOST", os.environ.get("OSU_COLAB_HOST", "0.0.0.0"))
PORT = int(os.environ.get("LAZERCOLLAB_PORT", os.environ.get("OSU_COLAB_PORT", "7270")))
WS_GUID = "258EAFA5-E914-47DA-95CA-C5AB0DC85B11"

# Abuse / DoS limits (all overridable via environment variables)
MAX_HTTP_HEADER_BYTES = 16 * 1024
MAX_MESSAGE_BYTES = int(os.environ.get("LAZERCOLLAB_MAX_MSG_MB", "45")) * 1024 * 1024
MAX_CONTROL_MSG_BYTES = 4 * 1024 * 1024
MAX_TOTAL_CACHED_PACKAGE_BYTES = int(os.environ.get("LAZERCOLLAB_MAX_CACHE_MB", "256")) * 1024 * 1024

MAX_TOTAL_CONNS = int(os.environ.get("LAZERCOLLAB_MAX_CONNS", "300"))
MAX_CONNS_PER_IP = int(os.environ.get("LAZERCOLLAB_MAX_CONNS_PER_IP", "6"))
MAX_ROOMS = int(os.environ.get("LAZERCOLLAB_MAX_ROOMS", "150"))
MAX_PEERS_PER_ROOM = int(os.environ.get("LAZERCOLLAB_MAX_PEERS_PER_ROOM", "12"))

MAX_HANDSHAKES_PER_IP_PER_MIN = int(os.environ.get("LAZERCOLLAB_MAX_HANDSHAKES_MIN", "25"))
MAX_ROOMS_CREATED_PER_IP_PER_MIN = int(os.environ.get("LAZERCOLLAB_MAX_ROOMS_MIN", "6"))
MAX_FAILED_JOINS_PER_MIN = int(os.environ.get("LAZERCOLLAB_MAX_FAILED_JOINS_MIN", "10"))
BRUTE_FORCE_BAN_SEC = int(os.environ.get("LAZERCOLLAB_BAN_SEC", "300"))

CLIENT_MSG_RATE_PER_SEC = 90.0
CLIENT_MSG_BURST = 180.0
CLIENT_WRITE_TIMEOUT_SEC = 5.0
IDLE_ROOM_TTL_SEC = 2 * 60 * 60  # 2 hours

HEX_COLOR_RE = re.compile(r"^#[0-9a-fA-F]{6}$")
LOOPBACK_IPS = {"127.0.0.1", "::1", "::ffff:127.0.0.1"}


def log(msg: str) -> None:
    ts = time.strftime("%Y-%m-%d %H:%M:%S")
    print(f"[{ts}] [LazerCollab-server] {msg}", flush=True)


def safe_float(val, default: float, lo: float, hi: float) -> float:
    try:
        f = float(val)
        if not math.isfinite(f):
            return default
        return max(lo, min(hi, f))
    except Exception:
        return default


def sanitize_presence(raw_peer: dict, client_id: str, is_host: bool) -> dict:
    raw_name = str(raw_peer.get("name") or "Mapper")
    clean_name = "".join(ch for ch in raw_name if ch.isprintable()).strip()[:24] or "Mapper"

    raw_color = str(raw_peer.get("color") or "#66ffcc").strip()
    clean_color = raw_color if HEX_COLOR_RE.match(raw_color) else "#66ffcc"

    raw_screen = "".join(ch for ch in str(raw_peer.get("screen") or "Compose") if ch.isprintable()).strip()[:24] or "Compose"
    raw_tool = "".join(ch for ch in str(raw_peer.get("tool") or "Select") if ch.isprintable()).strip()[:24] or "Select"

    clean_sel = []
    raw_sel = raw_peer.get("sel")
    if isinstance(raw_sel, list):
        for item in raw_sel[:128]:
            if not isinstance(item, dict):
                continue
            clean_sel.append({
                "t": safe_float(item.get("t"), 0.0, -60000.0, 86400000.0),
                "et": safe_float(item.get("et"), 0.0, -60000.0, 86400000.0),
                "x": safe_float(item.get("x"), 256.0, -512.0, 1024.0),
                "y": safe_float(item.get("y"), 192.0, -384.0, 768.0),
                "ha": bool(item.get("ha")),
                "at": safe_float(item.get("at"), 0.0, -60000.0, 86400000.0),
                "ax": safe_float(item.get("ax"), 256.0, -512.0, 1024.0),
                "ay": safe_float(item.get("ay"), 192.0, -384.0, 768.0),
            })

    return {
        "clientId": client_id,
        "name": clean_name,
        "color": clean_color,
        "cx": safe_float(raw_peer.get("cx"), 256.0, -512.0, 1024.0),
        "cy": safe_float(raw_peer.get("cy"), 192.0, -384.0, 768.0),
        "cv": bool(raw_peer.get("cv")),
        "time": safe_float(raw_peer.get("time"), 0.0, -60000.0, 86400000.0),
        "playing": bool(raw_peer.get("playing")),
        "rate": safe_float(raw_peer.get("rate"), 1.0, 0.25, 2.0),
        "unsaved": bool(raw_peer.get("unsaved")),
        "host": is_host,  # Server-authoritative ONLY
        "screen": raw_screen,
        "tool": raw_tool,
        "sel": clean_sel,
    }


class ClientConn:
    def __init__(self, client_id: str, peer_ip: str, writer: asyncio.StreamWriter, session_id: str = ""):
        self.client_id = client_id
        self.peer_ip = peer_ip
        self.session_id = session_id
        self.writer = writer
        self.send_lock = asyncio.Lock()
        self.closed = False
        self.replaced = False
        self.last_seen = time.time()
        self.tokens = CLIENT_MSG_BURST
        self.last_token_refill = time.time()
        self.rate_violations = 0

    def allow_message(self) -> bool:
        now = time.time()
        elapsed = max(0.0, now - self.last_token_refill)
        self.last_token_refill = now
        self.tokens = min(CLIENT_MSG_BURST, self.tokens + elapsed * CLIENT_MSG_RATE_PER_SEC)
        if self.tokens >= 1.0:
            self.tokens -= 1.0
            return True
        self.rate_violations += 1
        return False

    async def send_frame(self, opcode: int, payload: bytes) -> None:
        if self.closed:
            return
        header = bytearray()
        header.append(0x80 | (opcode & 0x0F))
        length = len(payload)
        if length < 126:
            header.append(length)
        elif length < 65536:
            header.append(126)
            header.extend(struct.pack("!H", length))
        else:
            header.append(127)
            header.extend(struct.pack("!Q", length))

        async with self.send_lock:
            if self.closed:
                return
            try:
                self.writer.write(bytes(header) + payload)
                await asyncio.wait_for(self.writer.drain(), timeout=CLIENT_WRITE_TIMEOUT_SEC)
            except Exception:
                self.closed = True

    async def send_text(self, text: str) -> None:
        await self.send_frame(0x1, text.encode("utf-8"))

    async def close(self) -> None:
        if self.closed:
            return
        self.closed = True
        try:
            self.writer.close()
            await asyncio.wait_for(self.writer.wait_closed(), timeout=2.0)
        except Exception:
            pass


class RoomState:
    def __init__(self, room_code: str):
        self.room_code = room_code
        self.clients: Dict[str, ClientConn] = {}
        self.peers: Dict[str, dict] = {}
        self.host_id: Optional[str] = None
        self.host_token: str = secrets.token_hex(16)
        self.password: str = ""
        self.latest_beatmap: Optional[dict] = None
        self.latest_package: Optional[dict] = None
        self.package_bytes: int = 0
        self.switch_state: Optional[dict] = None
        self.switch_committing: bool = False
        self.switch_timeout_task: Optional[asyncio.Task] = None
        self.revision: int = 0
        self.last_activity: float = time.time()

    def rotate_host_token(self) -> str:
        self.host_token = secrets.token_hex(16)
        return self.host_token

    def set_package(self, pkg: Optional[dict]) -> None:
        self.latest_package = pkg
        if pkg is None:
            self.package_bytes = 0
        else:
            self.package_bytes = len(str(pkg.get("base64Osz") or ""))

    def cancel_switch_timeout(self) -> None:
        if self.switch_timeout_task is not None and not self.switch_timeout_task.done():
            self.switch_timeout_task.cancel()
        self.switch_timeout_task = None


rooms: Dict[str, RoomState] = {}
active_conns_by_ip: Dict[str, int] = {}
total_active_conns: int = 0
handshake_history: Dict[str, Deque[float]] = {}
room_create_history: Dict[str, Deque[float]] = {}
failed_join_history: Dict[str, Deque[float]] = {}
temp_banned_ips: Dict[str, float] = {}


def check_sliding_window(store: Dict[str, Deque[float]], ip: str, limit: int, window_sec: float = 60.0) -> bool:
    now = time.time()
    q = store.get(ip)
    if q is None:
        q = deque()
        store[ip] = q
    cutoff = now - window_sec
    while q and q[0] < cutoff:
        q.popleft()
    if len(q) >= limit:
        return False
    q.append(now)
    return True


def record_failed_join(ip: str) -> None:
    if ip in LOOPBACK_IPS:
        return
    if not check_sliding_window(failed_join_history, ip, MAX_FAILED_JOINS_PER_MIN, 60.0):
        temp_banned_ips[ip] = time.time() + BRUTE_FORCE_BAN_SEC
        log(f"TEMP_BAN ip={ip} duration={BRUTE_FORCE_BAN_SEC}s reason=failed_join_bruteforce")


def is_temp_banned(ip: str) -> bool:
    until = temp_banned_ips.get(ip)
    if until is None:
        return False
    if time.time() >= until:
        temp_banned_ips.pop(ip, None)
        return False
    return True


def extract_client_ip(writer: asyncio.StreamWriter, headers: Dict[str, str]) -> str:
    peer_addr = writer.get_extra_info("peername")
    raw_ip = peer_addr[0] if isinstance(peer_addr, tuple) and peer_addr else "unknown"

    if raw_ip in LOOPBACK_IPS:
        cf_ip = headers.get("cf-connecting-ip", "").strip()
        if cf_ip:
            return cf_ip
        xff = headers.get("x-forwarded-for", "").strip()
        if xff:
            return xff.split(",")[0].strip()

    return raw_ip


def enforce_package_memory_cap(protected_room_key: Optional[str] = None) -> None:
    total = sum(r.package_bytes for r in rooms.values())
    if total <= MAX_TOTAL_CACHED_PACKAGE_BYTES:
        return

    candidates = sorted(
        (r for k, r in rooms.items() if r.package_bytes > 0 and k != protected_room_key),
        key=lambda r: r.last_activity,
    )
    for r in candidates:
        if total <= MAX_TOTAL_CACHED_PACKAGE_BYTES:
            break
        evicted = r.package_bytes
        r.set_package(None)
        total -= evicted
        log(f"CACHE_EVICT room={r.room_code} freed={evicted // 1024}KB")


async def schedule_switch_timeout(room: RoomState, seconds: float = 25.0) -> None:
    try:
        await asyncio.sleep(seconds)
        if room.switch_state is not None and room.switch_committing:
            room.switch_state = None
            room.switch_committing = False
            cancel_msg = json.dumps({
                "type": "beatmap_switch_cancel",
                "switchState": {
                    "hostName": "Host",
                    "reason": "Beatmap change timed out while waiting for the host to finish switching.",
                },
            })
            await broadcast(room, cancel_msg, exclude_id=None)
            log(f"SWITCH_TIMEOUT room={room.room_code}")
    except asyncio.CancelledError:
        pass


def get_or_create_room(room_code: str) -> RoomState:
    key = room_code.lower()
    room = rooms.get(key)
    if room is None:
        room = RoomState(room_code)
        rooms[key] = room
    room.last_activity = time.time()
    return room


async def broadcast(room: RoomState, text: str, exclude_id: Optional[str] = None) -> None:
    targets = [c for cid, c in list(room.clients.items()) if cid != exclude_id and not c.closed]
    if not targets:
        return
    await asyncio.gather(*(c.send_text(text) for c in targets), return_exceptions=True)


async def broadcast_host_changed(room: RoomState, new_host_id: str, message: str) -> None:
    """Sends host_changed to all peers, attaching the secret hostToken ONLY to the new host."""
    new_token = room.rotate_host_token()
    tasks = []
    for cid, c in list(room.clients.items()):
        if c.closed:
            continue
        payload = {
            "type": "host_changed",
            "clientId": new_host_id,
            "message": message,
        }
        if cid == new_host_id:
            payload["hostToken"] = new_token
        tasks.append(c.send_text(json.dumps(payload)))
    if tasks:
        await asyncio.gather(*tasks, return_exceptions=True)


async def read_http_headers(reader: asyncio.StreamReader) -> bytes:
    buf = bytearray()
    while True:
        chunk = await asyncio.wait_for(reader.read(4096), timeout=8.0)
        if not chunk:
            raise asyncio.IncompleteReadError(bytes(buf), None)
        buf.extend(chunk)
        idx = buf.find(b"\r\n\r\n")
        if idx >= 0:
            return bytes(buf[: idx + 4])
        if len(buf) > MAX_HTTP_HEADER_BYTES:
            raise ValueError("HTTP headers exceed maximum allowed size")


async def read_ws_frame(reader: asyncio.StreamReader) -> Tuple[int, bool, bytes]:
    head = await reader.readexactly(2)
    b1, b2 = head[0], head[1]
    fin = (b1 & 0x80) != 0
    opcode = b1 & 0x0F
    masked = (b2 & 0x80) != 0
    length = b2 & 0x7F

    if length == 126:
        length = struct.unpack("!H", await reader.readexactly(2))[0]
    elif length == 127:
        length = struct.unpack("!Q", await reader.readexactly(8))[0]

    if length > MAX_MESSAGE_BYTES:
        raise ValueError(f"Frame exceeds limit ({length} bytes)")

    mask_key = await reader.readexactly(4) if masked else None
    payload = await reader.readexactly(length) if length > 0 else b""

    if mask_key is not None and length > 0:
        unmasked = bytearray(length)
        for i in range(length):
            unmasked[i] = payload[i] ^ mask_key[i & 3]
        payload = bytes(unmasked)

    return opcode, fin, payload


async def read_ws_message(reader: asyncio.StreamReader, conn: ClientConn) -> Optional[str]:
    fragments = []
    total = 0
    msg_opcode = None

    while True:
        opcode, fin, payload = await read_ws_frame(reader)

        if opcode == 0x8:  # Close
            await conn.send_frame(0x8, b"")
            return None
        if opcode == 0x9:  # Ping
            conn.last_seen = time.time()
            await conn.send_frame(0xA, payload)
            continue
        if opcode == 0xA:  # Pong
            conn.last_seen = time.time()
            continue

        if opcode != 0x0:
            msg_opcode = opcode

        total += len(payload)
        if total > MAX_MESSAGE_BYTES:
            raise ValueError("Assembled message exceeds limit")

        fragments.append(payload)
        if fin:
            if msg_opcode == 0x1:
                return b"".join(fragments).decode("utf-8", errors="replace")
            fragments.clear()
            total = 0
            msg_opcode = None


async def handle_connection(reader: asyncio.StreamReader, writer: asyncio.StreamWriter) -> None:
    global total_active_conns

    conn: Optional[ClientConn] = None
    room: Optional[RoomState] = None
    client_id = uuid.uuid4().hex[:8]
    tracked_ip: Optional[str] = None

    try:
        raw_req = await read_http_headers(reader)
        lines = raw_req.decode("utf-8", errors="replace").split("\r\n")
        if not lines:
            return

        req_parts = lines[0].split(" ")
        if len(req_parts) < 2:
            return

        parsed_req = urllib.parse.urlsplit(req_parts[1])
        raw_path = parsed_req.path
        query_params = urllib.parse.parse_qs(parsed_req.query)
        action = (query_params.get("action", ["join"])[0] or "join").strip().lower()
        provided_password = (query_params.get("password", [""])[0] or "").strip()[:64]
        provided_host_token = (query_params.get("hostToken", [""])[0] or "").strip()[:64]
        provided_session_id = (query_params.get("sid", [""])[0] or "").strip()[:32]

        headers: Dict[str, str] = {}
        for line in lines[1:]:
            if ":" in line:
                k, v = line.split(":", 1)
                headers[k.strip().lower()] = v.strip()

        peer_ip = extract_client_ip(writer, headers)
        upgrade = headers.get("upgrade", "").lower()
        ws_key = headers.get("sec-websocket-key")

        if upgrade != "websocket" or not ws_key:
            cached_mb = round(sum(r.package_bytes for r in rooms.values()) / (1024 * 1024), 2)
            body = json.dumps({
                "ok": True,
                "app": "LazerCollab",
                "rooms": len(rooms),
                "clients": total_active_conns,
                "cachedPackageMB": cached_mb,
            }).encode("utf-8")
            resp = (
                b"HTTP/1.1 200 OK\r\n"
                b"Content-Type: application/json\r\n"
                + f"Content-Length: {len(body)}\r\n".encode("ascii")
                + b"Connection: close\r\n\r\n"
                + body
            )
            writer.write(resp)
            await asyncio.wait_for(writer.drain(), timeout=CLIENT_WRITE_TIMEOUT_SEC)
            return

        if not check_sliding_window(handshake_history, peer_ip, MAX_HANDSHAKES_PER_IP_PER_MIN, 60.0):
            log(f"RATE_LIMIT_HANDSHAKE ip={peer_ip}")
            writer.write(b"HTTP/1.1 429 Too Many Requests\r\nConnection: close\r\n\r\n")
            await asyncio.wait_for(writer.drain(), timeout=CLIENT_WRITE_TIMEOUT_SEC)
            return

        accept_val = base64.b64encode(
            hashlib.sha1((ws_key + WS_GUID).encode("ascii")).digest()
        ).decode("ascii")

        handshake = (
            "HTTP/1.1 101 Switching Protocols\r\n"
            "Upgrade: websocket\r\n"
            "Connection: Upgrade\r\n"
            f"Sec-WebSocket-Accept: {accept_val}\r\n\r\n"
        ).encode("ascii")
        writer.write(handshake)
        await asyncio.wait_for(writer.drain(), timeout=CLIENT_WRITE_TIMEOUT_SEC)

        conn = ClientConn(client_id, peer_ip, writer, session_id=provided_session_id)

        if is_temp_banned(peer_ip):
            await conn.send_text(json.dumps({
                "type": "error",
                "code": "rate_limited",
                "message": "Temporarily blocked after too many failed join attempts. Try again in a few minutes.",
            }))
            await conn.close()
            return

        if total_active_conns >= MAX_TOTAL_CONNS:
            log(f"DENY  client={client_id} ip={peer_ip} reason=server_full")
            await conn.send_text(json.dumps({
                "type": "error",
                "code": "server_full",
                "message": "Relay server is currently at capacity. Try again later or use a self-hosted relay.",
            }))
            await conn.close()
            return

        if active_conns_by_ip.get(peer_ip, 0) >= MAX_CONNS_PER_IP:
            log(f"DENY  client={client_id} ip={peer_ip} reason=too_many_connections")
            await conn.send_text(json.dumps({
                "type": "error",
                "code": "rate_limited",
                "message": f"Too many simultaneous connections from your IP (max {MAX_CONNS_PER_IP}).",
            }))
            await conn.close()
            return

        total_active_conns += 1
        active_conns_by_ip[peer_ip] = active_conns_by_ip.get(peer_ip, 0) + 1
        tracked_ip = peer_ip

        clean_path = raw_path.strip("/")
        if clean_path.lower().startswith("room/"):
            room_code = urllib.parse.unquote(clean_path[5:]) or ""
        else:
            room_code = urllib.parse.unquote(clean_path) or ""

        room_code = room_code.strip()

        if not room_code or len(room_code) > 48 or any(ch.isspace() for ch in room_code):
            await conn.send_text(json.dumps({
                "type": "error",
                "code": "invalid_room",
                "message": "Please enter a valid room code (1-48 characters, no spaces).",
            }))
            await conn.close()
            return

        room_key = room_code.lower()

        if action == "host":
            existing = rooms.get(room_key)
            if existing is not None and len(existing.clients) > 0:
                await conn.send_text(json.dumps({
                    "type": "error",
                    "code": "room_exists",
                    "message": f"Room '{room_code}' already exists. Try creating a room again.",
                }))
                await conn.close()
                return

            if len(rooms) >= MAX_ROOMS and existing is None:
                log(f"DENY  client={client_id} ip={peer_ip} reason=max_rooms")
                await conn.send_text(json.dumps({
                    "type": "error",
                    "code": "server_full",
                    "message": "Server room limit reached. Try again later or use a self-hosted relay.",
                }))
                await conn.close()
                return

            if not check_sliding_window(room_create_history, peer_ip, MAX_ROOMS_CREATED_PER_IP_PER_MIN, 60.0):
                log(f"DENY  client={client_id} ip={peer_ip} reason=room_create_rate_limit")
                await conn.send_text(json.dumps({
                    "type": "error",
                    "code": "rate_limited",
                    "message": "You are creating rooms too quickly. Please wait a minute and try again.",
                }))
                await conn.close()
                return

            room = get_or_create_room(room_code)
            room.password = provided_password
            room.host_id = client_id
            room.rotate_host_token()

        elif action == "rejoin_host":
            existing = rooms.get(room_key)
            if existing is not None:
                # Require valid cryptographic hostToken so nobody can hijack an existing room via rejoin_host!
                if not provided_host_token or not secrets.compare_digest(provided_host_token, existing.host_token):
                    record_failed_join(peer_ip)
                    log(f"DENY_HIJACK client={client_id} room={room_code} ip={peer_ip} reason=invalid_host_token")
                    await conn.send_text(json.dumps({
                        "type": "error",
                        "code": "unauthorized",
                        "message": "Invalid host authentication token.",
                    }))
                    await conn.close()
                    return
                room = existing
                room.host_id = client_id
            else:
                if len(rooms) >= MAX_ROOMS:
                    await conn.send_text(json.dumps({
                        "type": "error",
                        "code": "server_full",
                        "message": "Server room limit reached.",
                    }))
                    await conn.close()
                    return
                room = get_or_create_room(room_code)
                room.password = provided_password
                room.host_id = client_id
                room.rotate_host_token()

        else:
            existing = rooms.get(room_key)
            if existing is None or (len(existing.clients) == 0 and not existing.switch_committing):
                record_failed_join(peer_ip)
                log(f"DENY  client={client_id} room={room_code} reason=room_not_found from={peer_ip}")
                await conn.send_text(json.dumps({
                    "type": "error",
                    "code": "room_not_found",
                    "message": f"Room '{room_code}' does not exist.",
                }))
                await conn.close()
                return

            if len(existing.clients) >= MAX_PEERS_PER_ROOM:
                log(f"DENY  client={client_id} room={room_code} reason=room_full from={peer_ip}")
                await conn.send_text(json.dumps({
                    "type": "error",
                    "code": "room_full",
                    "message": f"Room '{room_code}' is full (max {MAX_PEERS_PER_ROOM} collaborators).",
                }))
                await conn.close()
                return

            if existing.password and not secrets.compare_digest(provided_password, existing.password):
                record_failed_join(peer_ip)
                err_msg = "This room requires a password." if not provided_password else "Incorrect room password."
                log(f"DENY  client={client_id} room={room_code} reason=invalid_password from={peer_ip}")
                await conn.send_text(json.dumps({
                    "type": "error",
                    "code": "invalid_password",
                    "message": err_msg,
                }))
                await conn.close()
                return

            room = existing

        # Deduplicate reconnects/beatmap-switches from the same app instance (sid) immediately
        # so half-closed sockets behind Cloudflare/NAT never leave ghost duplicate users in the room.
        if provided_session_id:
            stale_ids = [
                cid for cid, existing_conn in list(room.clients.items())
                if cid != client_id and existing_conn.session_id and existing_conn.session_id == provided_session_id
            ]
            for old_cid in stale_ids:
                old_conn = room.clients.pop(old_cid, None)
                room.peers.pop(old_cid, None)
                if old_conn is not None:
                    old_conn.replaced = True
                    try:
                        await old_conn.close()
                    except Exception:
                        pass
                if room.host_id == old_cid:
                    room.host_id = client_id
                await broadcast(room, json.dumps({"type": "peer_left", "clientId": old_cid}), exclude_id=client_id)
                log(f"DEDUP old={old_cid} new={client_id} sid={provided_session_id} room={room.room_code}")

        room.clients[client_id] = conn
        log(f"JOIN  client={client_id} room={room.room_code} action={action} sid={provided_session_id or '-'} locked={bool(room.password)} from={peer_ip} (room_clients={len(room.clients)}, total_rooms={len(rooms)}, total_conns={total_active_conns})")

        welcome = {
            "type": "welcome",
            "clientId": client_id,
            "roomCode": room.room_code,
            "hasPassword": bool(room.password),
            "peers": list(room.peers.values()),
            "beatmap": room.latest_beatmap,
            "package": room.latest_package,
            "switchState": room.switch_state,
        }
        if room.host_id == client_id:
            welcome["hostToken"] = room.host_token
        await conn.send_text(json.dumps(welcome))

        while not conn.closed:
            text = await read_ws_message(reader, conn)
            if text is None:
                break

            if not conn.allow_message():
                if conn.rate_violations >= 25:
                    log(f"KICK_FLOOD client={client_id} ip={peer_ip} room={room.room_code}")
                    await conn.send_text(json.dumps({
                        "type": "error",
                        "code": "rate_limited",
                        "message": "Disconnected for exceeding message rate limit.",
                    }))
                    break
                continue

            try:
                msg = json.loads(text)
            except Exception:
                continue

            if not isinstance(msg, dict):
                continue

            msg_type = msg.get("type")
            if msg_type != "beatmap_package" and len(text) > MAX_CONTROL_MSG_BYTES:
                log(f"DROP_OVERSIZED client={client_id} type={msg_type} bytes={len(text)}")
                continue

            conn.last_seen = time.time()
            room.last_activity = time.time()

            if msg_type == "presence" and isinstance(msg.get("peer"), dict):
                # Sanitize every field and enforce server-authoritative host status
                clean_peer = sanitize_presence(msg["peer"], client_id, is_host=(room.host_id == client_id))
                room.peers[client_id] = clean_peer
                out = json.dumps({
                    "type": "presence",
                    "clientId": client_id,
                    "peer": clean_peer,
                })
                await broadcast(room, out, exclude_id=client_id)

            elif msg_type == "update_password":
                if room.host_id != client_id:
                    log(f"REJECT_PW_CHANGE non-host client={client_id} room={room.room_code}")
                    continue
                new_pw = str(msg.get("password") or "").strip()[:64]
                room.password = new_pw
                host_name = (room.peers.get(client_id) or {}).get("name") or "Host"
                notice = f"{host_name} updated the room password." if new_pw else f"{host_name} removed the room password."
                out = json.dumps({
                    "type": "password_changed",
                    "clientId": client_id,
                    "hasPassword": bool(new_pw),
                    "message": notice,
                })
                log(f"PW_UPDATE room={room.room_code} by={client_id} locked={bool(new_pw)}")
                await broadcast(room, out, exclude_id=None)

            elif msg_type == "transfer_host":
                target_id = str(msg.get("targetClientId") or "").strip()
                if room.host_id != client_id:
                    log(f"REJECT_TRANSFER non-host client={client_id} room={room.room_code}")
                    continue
                if target_id and target_id != client_id and target_id in room.clients:
                    old_host_id = room.host_id
                    room.host_id = target_id
                    if old_host_id in room.peers:
                        room.peers[old_host_id]["host"] = False
                    if target_id in room.peers:
                        room.peers[target_id]["host"] = True
                    new_host_name = (room.peers.get(target_id) or {}).get("name") or "Collaborator"
                    log(f"HOST_TRANSFER room={room.room_code} from={client_id} to={target_id}")
                    await broadcast_host_changed(room, target_id, f"{new_host_name} is now the room host.")

            elif msg_type == "kick_peer":
                target_id = str(msg.get("targetClientId") or "").strip()
                if room.host_id != client_id:
                    log(f"REJECT_KICK non-host client={client_id} room={room.room_code}")
                    continue
                if target_id and target_id != client_id and target_id in room.clients:
                    target_conn = room.clients.pop(target_id, None)
                    room.peers.pop(target_id, None)
                    host_name = (room.peers.get(client_id) or {}).get("name") or "Host"
                    if target_conn is not None:
                        try:
                            await target_conn.send_text(json.dumps({
                                "type": "kicked",
                                "message": f"You were kicked from the room by {host_name}.",
                            }))
                        except Exception:
                            pass
                        await target_conn.close()
                    left_out = json.dumps({"type": "peer_left", "clientId": target_id})
                    await broadcast(room, left_out, exclude_id=target_id)
                    log(f"KICK  room={room.room_code} by={client_id} target={target_id}")

            elif msg_type == "beatmap_switch_start" and isinstance(msg.get("switchState"), dict):
                if room.host_id != client_id:
                    log(f"REJECT_SWITCH_START non-host client={client_id} room={room.room_code}")
                    continue
                sw = msg["switchState"]
                room.switch_state = {
                    "hostName": str(sw.get("hostName") or "Host")[:32],
                    "message": str(sw.get("message") or "Host is changing beatmap...")[:160],
                    "committing": bool(sw.get("committing")),
                }
                room.switch_committing = room.switch_state["committing"]
                room.cancel_switch_timeout()
                if room.switch_committing:
                    room.set_package(None)
                    room.latest_beatmap = None
                out = json.dumps({
                    "type": "beatmap_switch_start",
                    "clientId": client_id,
                    "switchState": room.switch_state,
                })
                log(f"SWITCH_START client={client_id} room={room.room_code} committing={room.switch_committing}")
                await broadcast(room, out, exclude_id=client_id)

            elif msg_type == "beatmap_switch_cancel":
                if room.host_id != client_id:
                    log(f"REJECT_SWITCH_CANCEL non-host client={client_id} room={room.room_code}")
                    continue
                sw = msg.get("switchState") if isinstance(msg.get("switchState"), dict) else {}
                room.switch_state = None
                room.switch_committing = False
                room.cancel_switch_timeout()
                out = json.dumps({
                    "type": "beatmap_switch_cancel",
                    "clientId": client_id,
                    "switchState": {
                        "hostName": str(sw.get("hostName") or "Host")[:32],
                        "reason": str(sw.get("reason") or "")[:200] or None,
                    },
                })
                log(f"SWITCH_CANCEL client={client_id} room={room.room_code} reason={sw.get('reason')}")
                await broadcast(room, out, exclude_id=client_id)

            elif msg_type == "beatmap_package" and isinstance(msg.get("package"), dict):
                # STRICT host-only: NEVER trust client-supplied fromHost flag
                if room.host_id != client_id:
                    log(f"REJECT_PKG non-host client={client_id} room={room.room_code}")
                    continue

                pkg = msg["package"]
                # Refill rate-limit bucket after a legitimate large .osz upload so normal traffic
                # immediately following upload completion never triggers a false KICK_FLOOD.
                conn.tokens = CLIENT_MSG_BURST
                conn.rate_violations = 0
                room.switch_state = None
                room.switch_committing = False
                room.cancel_switch_timeout()
                room.revision += 1
                pkg["rev"] = room.revision
                pkg["senderId"] = client_id
                pkg["fromHost"] = True
                room.set_package(pkg)
                room.latest_beatmap = None
                enforce_package_memory_cap(protected_room_key=room.room_code.lower())
                out = json.dumps({
                    "type": "beatmap_package",
                    "clientId": client_id,
                    "package": pkg,
                })
                log(f"PKG   client={client_id} room={room.room_code} file={pkg.get('fileName')} ({room.package_bytes // 1024} KB b64)")
                await broadcast(room, out, exclude_id=client_id)

            elif msg_type == "beatmap_state" and isinstance(msg.get("beatmap"), dict):
                room.revision += 1
                bm = msg["beatmap"]
                bm["revision"] = room.revision
                bm["senderId"] = client_id
                room.latest_beatmap = bm
                out = json.dumps({
                    "type": "beatmap_state",
                    "clientId": client_id,
                    "beatmap": bm,
                })
                await broadcast(room, out, exclude_id=client_id)

                if room.switch_state is not None and not room.switch_committing:
                    room.switch_state = None
                    room.cancel_switch_timeout()
                    cancel_out = json.dumps({
                        "type": "beatmap_switch_cancel",
                        "clientId": client_id,
                        "switchState": {
                            "reason": "Beatmap change cancelled because an edit occurred. Everyone must save (Ctrl+S) first.",
                        },
                    })
                    await broadcast(room, cancel_out, exclude_id=None)

    except (asyncio.IncompleteReadError, ConnectionResetError, BrokenPipeError, asyncio.TimeoutError):
        pass
    except Exception as ex:
        log(f"WARN  client={client_id} error={ex}")
    finally:
        if tracked_ip is not None:
            total_active_conns = max(0, total_active_conns - 1)
            remaining_ip = active_conns_by_ip.get(tracked_ip, 1) - 1
            if remaining_ip <= 0:
                active_conns_by_ip.pop(tracked_ip, None)
            else:
                active_conns_by_ip[tracked_ip] = remaining_ip

        if room is not None and not (conn is not None and conn.replaced):
            room.clients.pop(client_id, None)
            room.peers.pop(client_id, None)
            left_msg = json.dumps({"type": "peer_left", "clientId": client_id})
            try:
                await broadcast(room, left_msg, exclude_id=client_id)
            except Exception:
                pass

            if room.host_id == client_id:
                if room.switch_state is not None:
                    if room.switch_committing:
                        room.cancel_switch_timeout()
                        room.switch_timeout_task = asyncio.create_task(schedule_switch_timeout(room, 25.0))
                    else:
                        room.switch_state = None
                        room.switch_committing = False
                        cancel_msg = json.dumps({
                            "type": "beatmap_switch_cancel",
                            "switchState": {"reason": "Host disconnected."},
                        })
                        try:
                            await broadcast(room, cancel_msg, exclude_id=client_id)
                        except Exception:
                            pass

                if not room.switch_committing and room.clients:
                    next_host_id = next(iter(room.clients.keys()))
                    room.host_id = next_host_id
                    if next_host_id in room.peers:
                        room.peers[next_host_id]["host"] = True
                    next_name = (room.peers.get(next_host_id) or {}).get("name") or "Collaborator"
                    try:
                        await broadcast_host_changed(room, next_host_id, f"Previous host left. {next_name} is now the room host.")
                    except Exception:
                        pass
                    log(f"HOST_AUTO_PROMOTE room={room.room_code} new_host={next_host_id}")

            log(f"LEAVE client={client_id} room={room.room_code} (room_clients={len(room.clients)})")
            if not room.clients and not room.switch_committing:
                room.cancel_switch_timeout()
                room.set_package(None)
                rooms.pop(room.room_code.lower(), None)
                log(f"CLOSE room={room.room_code} (empty, remaining_rooms={len(rooms)})")

        if conn is not None:
            await conn.close()
        else:
            try:
                writer.close()
                await asyncio.wait_for(writer.wait_closed(), timeout=2.0)
            except Exception:
                pass


async def reaper_loop() -> None:
    """Periodically ping clients, reap stale connections/idle rooms, and prune rate-limit history."""
    while True:
        await asyncio.sleep(10.0)
        now = time.time()

        for key, room in list(rooms.items()):
            for cid, conn in list(room.clients.items()):
                if conn.closed or (now - conn.last_seen > 25.0):
                    room.clients.pop(cid, None)
                    room.peers.pop(cid, None)
                    await conn.close()
                    await broadcast(room, json.dumps({"type": "peer_left", "clientId": cid}), exclude_id=cid)
                    log(f"REAP  client={cid} room={room.room_code} (timeout)")
                else:
                    await conn.send_frame(0x9, b"ping")

            if (not room.clients and not room.switch_committing) or (now - room.last_activity > IDLE_ROOM_TTL_SEC):
                for conn in list(room.clients.values()):
                    await conn.close()
                room.clients.clear()
                room.peers.clear()
                room.cancel_switch_timeout()
                room.set_package(None)
                rooms.pop(key, None)
                log(f"CLOSE room={room.room_code} (reaped, remaining_rooms={len(rooms)})")

        cutoff = now - 60.0
        for store in (handshake_history, room_create_history, failed_join_history):
            for ip, q in list(store.items()):
                while q and q[0] < cutoff:
                    q.popleft()
                if not q:
                    store.pop(ip, None)

        for ip, until in list(temp_banned_ips.items()):
            if now >= until:
                temp_banned_ips.pop(ip, None)


async def main() -> None:
    server = await asyncio.start_server(handle_connection, HOST, PORT, limit=MAX_MESSAGE_BYTES)
    reaper = asyncio.create_task(reaper_loop())
    log(
        f"Listening on ws://{HOST}:{PORT} "
        f"(max_conns={MAX_TOTAL_CONNS}, per_ip={MAX_CONNS_PER_IP}, max_rooms={MAX_ROOMS}, "
        f"max_peers={MAX_PEERS_PER_ROOM}, max_msg={MAX_MESSAGE_BYTES // (1024 * 1024)}MB, "
        f"cache_cap={MAX_TOTAL_CACHED_PACKAGE_BYTES // (1024 * 1024)}MB, auth=hostToken)"
    )
    try:
        async with server:
            await server.serve_forever()
    finally:
        reaper.cancel()


if __name__ == "__main__":
    try:
        asyncio.run(main())
    except KeyboardInterrupt:
        log("Shutting down.")
