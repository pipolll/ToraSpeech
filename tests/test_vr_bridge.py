from __future__ import annotations

import base64
import json
import os
import socket
import struct
import subprocess
import threading
import unittest
from pathlib import Path

from services.vr_overlay_bridge import VROverlayBridgeServer, read_ws_frame, resolve_overlay_exe_path


def _connect_ws_client(host: str, port: int) -> socket.socket:
    sock = socket.create_connection((host, port), timeout=5.0)
    key = base64.b64encode(os.urandom(16)).decode("ascii")
    req = (
        "GET / HTTP/1.1\r\n"
        f"Host: {host}:{port}\r\n"
        "Upgrade: websocket\r\n"
        "Connection: Upgrade\r\n"
        f"Sec-WebSocket-Key: {key}\r\n"
        "Sec-WebSocket-Version: 13\r\n"
        "\r\n"
    ).encode("ascii")
    sock.sendall(req)
    buf = bytearray()
    while not buf.endswith(b"\r\n\r\n"):
        chunk = sock.recv(1)
        if not chunk:
            raise RuntimeError("Handshake closed")
        buf.extend(chunk)
    assert b"101 Switching Protocols" in bytes(buf)
    return sock


def _send_masked_text(sock: socket.socket, text: str) -> None:
    payload = text.encode("utf-8")
    mask = os.urandom(4)
    header = bytearray([0x81])
    length = len(payload)
    if length < 126:
        header.append(0x80 | length)
    elif length <= 0xFFFF:
        header.append(0x80 | 126)
        header.extend(struct.pack("!H", length))
    else:
        header.append(0x80 | 127)
        header.extend(struct.pack("!Q", length))
    masked = bytes(b ^ mask[i % 4] for i, b in enumerate(payload))
    sock.sendall(bytes(header) + mask + masked)


class VROverlayBridgeTests(unittest.TestCase):
    def test_handshake_initial_state_command_and_broadcast(self) -> None:
        received_commands: list[dict] = []
        counts: list[int] = []
        cmd_event = threading.Event()
        disconnect_event = threading.Event()

        def _on_count(count: int) -> None:
            counts.append(count)
            if count == 0:
                disconnect_event.set()

        def _on_cmd(cmd: dict) -> None:
            received_commands.append(cmd)
            cmd_event.set()

        server = VROverlayBridgeServer(
            host="127.0.0.1",
            port=0,
            state_provider=lambda: {
                "type": "state",
                "speak_audio": True,
                "voice_input": False,
                "send_osc": True,
                "presets": ["こんにちは！"],
            },
            on_command=_on_cmd,
            on_client_count=_on_count,
        )
        port = server.start()
        try:
            self.assertTrue(server.is_running)
            client = _connect_ws_client("127.0.0.1", port)
            try:
                frame = read_ws_frame(client)
                self.assertIsNotNone(frame)
                opcode, payload = frame  # type: ignore[misc]
                self.assertEqual(opcode, 0x1)
                initial = json.loads(payload.decode("utf-8"))
                self.assertEqual(initial["type"], "state")
                self.assertEqual(initial["presets"], ["こんにちは！"])

                _send_masked_text(client, json.dumps({"type": "send_text", "text": "テスト", "partial": False}))
                self.assertTrue(cmd_event.wait(timeout=3.0))
                self.assertEqual(received_commands[0]["text"], "テスト")

                server.broadcast({"type": "state", "speak_audio": False})
                frame2 = read_ws_frame(client)
                self.assertIsNotNone(frame2)
                updated = json.loads(frame2[1].decode("utf-8"))  # type: ignore[index]
                self.assertFalse(updated["speak_audio"])
            finally:
                client.close()

            self.assertTrue(disconnect_event.wait(timeout=3.0))
            self.assertEqual(counts[0], 1)
            self.assertEqual(counts[-1], 0)
        finally:
            server.stop()
            self.assertFalse(server.is_running)

    def test_e2e_csharp_overlay_websocket_roundtrip(self) -> None:
        exe_path = resolve_overlay_exe_path()
        if exe_path is None:
            self.skipTest("Built ToraSpeechOverlay.exe not found")

        received: list[dict] = []
        done_event = threading.Event()

        def _on_cmd(cmd: dict) -> None:
            received.append(cmd)
            if len(received) >= 5:
                done_event.set()

        server = VROverlayBridgeServer(
            host="127.0.0.1",
            port=0,
            state_provider=lambda: {
                "type": "state",
                "speak_audio": True,
                "voice_input": False,
                "voice_input_loading": False,
                "send_osc": True,
                "playback_status": "待機中",
                "queue_size": 0,
                "asr_partial": "",
                "text_limit": 120,
                "presets": ["おはよー！", "ありがとう！"],
            },
            on_command=_on_cmd,
        )
        server.start()
        try:
            proc = subprocess.run(
                [str(exe_path), "--ws-self-test", server.ws_url],
                capture_output=True,
                text=True,
                encoding="utf-8",
                timeout=15.0,
                check=False,
            )
            self.assertEqual(proc.returncode, 0, msg=f"stdout={proc.stdout}\nstderr={proc.stderr}")
            client_report = json.loads(proc.stdout)
            self.assertTrue(client_report["ok"])
            self.assertEqual(client_report["received_presets"], ["おはよー！", "ありがとう！"])
            self.assertEqual(client_report["model_text_limit"], 120)

            self.assertTrue(done_event.wait(timeout=3.0))
            types = [c.get("type") for c in received]
            self.assertEqual(types, ["typing", "send_text", "set_speak_audio", "stop", "typing"])
            self.assertEqual(received[1]["text"], "こんにちはVR")
            self.assertFalse(received[2]["enabled"])
        finally:
            server.stop()

    def test_vr_overlay_starts_off_and_does_not_persist_enabled_state(self) -> None:
        from ui.chat_to_speech_frame import ChatToSpeechFrame

        class DummyToggle:
            def __init__(self) -> None:
                self.value = True
                self.label = ""

            def SetValue(self, value: bool) -> None:
                self.value = bool(value)

            def GetValue(self) -> bool:
                return self.value

            def SetLabel(self, label: str) -> None:
                self.label = label

        class DummyBridge:
            def __init__(self) -> None:
                self.started = False
                self.launched = False

            def start(self, *, host: str, port: int) -> int:
                self.started = True
                return port

            def stop(self, *, terminate_overlay: bool = True) -> None:
                self.started = False

            def launch_overlay(self, _exe_path: str) -> bool:
                self.launched = True
                return True

        saved_calls = 0

        class DummyFrame:
            def __init__(self) -> None:
                self.config = {"vr_overlay": {"enabled": True, "auto_launch": False, "host": "127.0.0.1", "port": 18765}}
                self.vr_auto_launch_checkbox = DummyToggle()
                self.vr_overlay_toggle_btn = DummyToggle()
                self.vr_bridge = DummyBridge()
                self._vr_typing = False
                self.logs: list[str] = []

            def _get_vr_overlay_config(self) -> dict:
                return ChatToSpeechFrame._get_vr_overlay_config(self)  # type: ignore[arg-type]

            def _update_vr_overlay_status_ui(self) -> None:
                pass

            def _refresh_vr_state_cache(self, *, broadcast: bool) -> None:
                pass

            def _sync_typing_signal(self) -> None:
                pass

            def append_log(self, msg: str) -> None:
                self.logs.append(msg)

            def _save_config_to_disk(self) -> bool:
                nonlocal saved_calls
                saved_calls += 1
                return True

        frame = DummyFrame()
        ChatToSpeechFrame._apply_vr_overlay_startup_config(frame)  # type: ignore[arg-type]
        self.assertFalse(frame.vr_overlay_toggle_btn.GetValue())
        self.assertEqual(frame.vr_overlay_toggle_btn.label, "VRオーバーレイ: OFF")
        self.assertFalse(frame.vr_bridge.started)
        self.assertFalse(frame.config["vr_overlay"]["enabled"])
        self.assertFalse(frame.vr_auto_launch_checkbox.GetValue())

        ChatToSpeechFrame._enable_vr_overlay(frame)  # type: ignore[arg-type]
        self.assertTrue(frame.vr_overlay_toggle_btn.GetValue())
        self.assertTrue(frame.vr_bridge.started)
        self.assertFalse(frame.config["vr_overlay"]["enabled"])
        self.assertEqual(saved_calls, 0)

        ChatToSpeechFrame._disable_vr_overlay(frame)  # type: ignore[arg-type]
        self.assertFalse(frame.vr_overlay_toggle_btn.GetValue())
        self.assertFalse(frame.vr_bridge.started)
        self.assertEqual(saved_calls, 0)


if __name__ == "__main__":
    unittest.main()
