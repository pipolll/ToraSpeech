from __future__ import annotations

import base64
import hashlib
import json
import socket
import struct
import subprocess
import threading
from pathlib import Path
from typing import Any, Callable

from services.paths import get_app_root, resolve_app_path

_WS_GUID = "258EAFA5-E914-47DA-95CA-C5AB0DC85B11"
_MAX_HEADER_BYTES = 16384
_MAX_FRAME_PAYLOAD_BYTES = 1024 * 1024


def encode_ws_frame(opcode: int, payload: bytes) -> bytes:
    header = bytearray()
    header.append(0x80 | (opcode & 0x0F))
    length = len(payload)
    if length < 126:
        header.append(length)
    elif length <= 0xFFFF:
        header.append(126)
        header.extend(struct.pack("!H", length))
    else:
        header.append(127)
        header.extend(struct.pack("!Q", length))
    return bytes(header) + payload


def encode_ws_text(text: str) -> bytes:
    return encode_ws_frame(0x1, text.encode("utf-8"))


def _recv_exact(conn: socket.socket, size: int) -> bytes | None:
    chunks: list[bytes] = []
    remaining = size
    while remaining > 0:
        data = conn.recv(remaining)
        if not data:
            return None
        chunks.append(data)
        remaining -= len(data)
    return b"".join(chunks)


def read_ws_frame(conn: socket.socket) -> tuple[int, bytes] | None:
    first_two = _recv_exact(conn, 2)
    if first_two is None:
        return None
    b1, b2 = first_two[0], first_two[1]
    opcode = b1 & 0x0F
    masked = bool(b2 & 0x80)
    length = b2 & 0x7F

    if length == 126:
        ext = _recv_exact(conn, 2)
        if ext is None:
            return None
        length = struct.unpack("!H", ext)[0]
    elif length == 127:
        ext = _recv_exact(conn, 8)
        if ext is None:
            return None
        length = struct.unpack("!Q", ext)[0]

    if length > _MAX_FRAME_PAYLOAD_BYTES:
        return None

    mask_key = b""
    if masked:
        mask_data = _recv_exact(conn, 4)
        if mask_data is None:
            return None
        mask_key = mask_data

    payload = _recv_exact(conn, length) if length > 0 else b""
    if payload is None:
        return None

    if masked and payload:
        payload = bytes(b ^ mask_key[i % 4] for i, b in enumerate(payload))

    return opcode, payload


def perform_ws_handshake(conn: socket.socket) -> bool:
    buf = bytearray()
    while b"\r\n\r\n" not in buf:
        chunk = conn.recv(4096)
        if not chunk:
            return False
        buf.extend(chunk)
        if len(buf) > _MAX_HEADER_BYTES:
            return False

    header_text = bytes(buf).split(b"\r\n\r\n", 1)[0].decode("iso-8859-1", errors="replace")
    headers: dict[str, str] = {}
    for line in header_text.split("\r\n")[1:]:
        if ":" in line:
            key, val = line.split(":", 1)
            headers[key.strip().lower()] = val.strip()

    ws_key = headers.get("sec-websocket-key")
    if not ws_key:
        return False

    accept = base64.b64encode(hashlib.sha1((ws_key + _WS_GUID).encode("ascii")).digest()).decode("ascii")
    response = (
        "HTTP/1.1 101 Switching Protocols\r\n"
        "Upgrade: websocket\r\n"
        "Connection: Upgrade\r\n"
        f"Sec-WebSocket-Accept: {accept}\r\n"
        "\r\n"
    ).encode("ascii")
    conn.sendall(response)
    return True


def resolve_overlay_exe_path(configured_path: str | None = None) -> Path | None:
    candidates: list[Path] = []
    if configured_path:
        candidates.append(resolve_app_path(configured_path))

    root = get_app_root()
    candidates.extend(
        [
            root / "vr_overlay" / "ToraSpeechOverlay.exe",
            root / "vr_overlay" / "bin" / "Release" / "net9.0-windows" / "win-x64" / "ToraSpeechOverlay.exe",
            root / "vr_overlay" / "bin" / "Debug" / "net9.0-windows" / "win-x64" / "ToraSpeechOverlay.exe",
        ]
    )

    seen: set[Path] = set()
    for path in candidates:
        resolved = path.resolve()
        if resolved in seen:
            continue
        seen.add(resolved)
        if resolved.is_file():
            return resolved
    return None


class _ClientSession:
    def __init__(self, conn: socket.socket) -> None:
        self.conn = conn
        self._send_lock = threading.Lock()
        self.closed = False

    def send_frame(self, frame: bytes) -> bool:
        with self._send_lock:
            if self.closed:
                return False
            try:
                self.conn.sendall(frame)
                return True
            except OSError:
                self.closed = True
                return False

    def close(self) -> None:
        with self._send_lock:
            self.closed = True
            try:
                self.conn.shutdown(socket.SHUT_RDWR)
            except OSError:
                pass
            try:
                self.conn.close()
            except OSError:
                pass


class VROverlayBridgeServer:
    """Zero-dependency local RFC 6455 WebSocket server for ToraSpeech VR Overlay."""

    def __init__(
        self,
        *,
        host: str = "127.0.0.1",
        port: int = 18765,
        state_provider: Callable[[], dict[str, Any]] | None = None,
        on_command: Callable[[dict[str, Any]], None] | None = None,
        on_client_count: Callable[[int], None] | None = None,
        on_log: Callable[[str], None] | None = None,
    ) -> None:
        self.host = host
        self.port = int(port)
        self._state_provider = state_provider
        self._on_command = on_command
        self._on_client_count = on_client_count
        self._on_log = on_log

        self._lock = threading.Lock()
        self._server_sock: socket.socket | None = None
        self._accept_thread: threading.Thread | None = None
        self._clients: list[_ClientSession] = []
        self._running = False
        self._bound_port: int = self.port
        self._overlay_process: subprocess.Popen[Any] | None = None

    @property
    def is_running(self) -> bool:
        with self._lock:
            return self._running

    @property
    def bound_port(self) -> int:
        with self._lock:
            return self._bound_port

    @property
    def client_count(self) -> int:
        with self._lock:
            return len(self._clients)

    @property
    def ws_url(self) -> str:
        return f"ws://{self.host}:{self.bound_port}"

    def start(self, *, host: str | None = None, port: int | None = None) -> int:
        with self._lock:
            if self._running:
                return self._bound_port
            if host is not None:
                self.host = host
            if port is not None:
                self.port = int(port)

            srv = socket.socket(socket.AF_INET, socket.SOCK_STREAM)
            srv.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEADDR, 1)
            srv.bind((self.host, self.port))
            srv.listen(8)
            self._server_sock = srv
            self._bound_port = int(srv.getsockname()[1])
            self._running = True
            self._accept_thread = threading.Thread(
                target=self._accept_loop,
                args=(srv,),
                name="vr-overlay-ws-accept",
                daemon=True,
            )
            self._accept_thread.start()
            return self._bound_port

    def stop(self, *, terminate_overlay: bool = True) -> None:
        with self._lock:
            self._running = False
            srv = self._server_sock
            self._server_sock = None
            clients = list(self._clients)
            self._clients.clear()

        if srv is not None:
            try:
                srv.close()
            except OSError:
                pass

        for client in clients:
            client.send_frame(encode_ws_frame(0x8, b""))
            client.close()

        if clients and self._on_client_count is not None:
            self._on_client_count(0)

        if terminate_overlay:
            self.stop_launched_overlay()

    def launch_overlay(self, configured_exe_path: str | None = None) -> bool:
        with self._lock:
            if self._overlay_process is not None and self._overlay_process.poll() is None:
                return True
            if len(self._clients) > 0:
                return True

        exe_path = resolve_overlay_exe_path(configured_exe_path)
        if exe_path is None:
            self._emit_log("VR オーバーレイ実行ファイルが見つかりませんでした (vr_overlay/ToraSpeechOverlay.exe)")
            return False

        try:
            proc = subprocess.Popen(
                [str(exe_path), "--ws-url", self.ws_url],
                cwd=str(exe_path.parent),
            )
            with self._lock:
                self._overlay_process = proc
            return True
        except Exception as exc:  # noqa: BLE001
            self._emit_log(f"VR オーバーレイの起動に失敗しました: {exc}")
            return False

    def stop_launched_overlay(self) -> None:
        with self._lock:
            proc = self._overlay_process
            self._overlay_process = None
        if proc is None or proc.poll() is not None:
            return
        try:
            proc.terminate()
            proc.wait(timeout=3.0)
        except Exception:  # noqa: BLE001
            try:
                proc.kill()
            except Exception:  # noqa: BLE001
                pass

    def broadcast(self, message: dict[str, Any]) -> None:
        frame = encode_ws_text(json.dumps(message, ensure_ascii=False))
        with self._lock:
            clients = list(self._clients)
        if not clients:
            return

        dead: list[_ClientSession] = []
        for client in clients:
            if not client.send_frame(frame):
                dead.append(client)

        if dead:
            for client in dead:
                self._remove_client(client)

    def _accept_loop(self, srv: socket.socket) -> None:
        while True:
            try:
                conn, _addr = srv.accept()
            except OSError:
                break

            if not self.is_running:
                try:
                    conn.close()
                except OSError:
                    pass
                break

            threading.Thread(
                target=self._handle_client,
                args=(conn,),
                name="vr-overlay-ws-client",
                daemon=True,
            ).start()

    def _handle_client(self, conn: socket.socket) -> None:
        session = _ClientSession(conn)
        added = False
        try:
            conn.settimeout(5.0)
            if not perform_ws_handshake(conn):
                session.close()
                return
            conn.settimeout(None)

            with self._lock:
                if not self._running:
                    session.close()
                    return
                self._clients.append(session)
                added = True
                count = len(self._clients)

            if self._on_client_count is not None:
                self._on_client_count(count)

            if self._state_provider is not None:
                try:
                    initial_state = self._state_provider()
                    session.send_frame(encode_ws_text(json.dumps(initial_state, ensure_ascii=False)))
                except Exception as exc:  # noqa: BLE001
                    self._emit_log(f"VR オーバーレイ初期状態送信エラー: {exc}")

            while self.is_running:
                frame = read_ws_frame(conn)
                if frame is None:
                    break
                opcode, payload = frame
                if opcode == 0x8:  # Close
                    session.send_frame(encode_ws_frame(0x8, b""))
                    break
                if opcode == 0x9:  # Ping
                    session.send_frame(encode_ws_frame(0xA, payload))
                    continue
                if opcode == 0xA:  # Pong
                    continue
                if opcode == 0x1:  # Text
                    try:
                        parsed = json.loads(payload.decode("utf-8"))
                    except (UnicodeDecodeError, json.JSONDecodeError):
                        continue
                    if isinstance(parsed, dict) and self._on_command is not None:
                        self._on_command(parsed)
        except OSError:
            pass
        finally:
            session.close()
            if added:
                self._remove_client(session)

    def _remove_client(self, session: _ClientSession) -> None:
        changed = False
        count = 0
        with self._lock:
            if session in self._clients:
                self._clients.remove(session)
                changed = True
                count = len(self._clients)
        if changed and self._on_client_count is not None:
            self._on_client_count(count)

    def _emit_log(self, msg: str) -> None:
        if self._on_log is not None:
            self._on_log(msg)
