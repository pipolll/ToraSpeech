"""HTTP layer for the ToraSpeech Web UI (stdlib only).

Serves the single-page UI from ``webui/static/index.html`` and a small
JSON API that drives ``ToraSpeechWebHost``. Binds to whatever address
``web_main`` passes in (loopback only, enforced there).
"""
from __future__ import annotations

import json
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path
from typing import Any
from urllib.parse import parse_qs, urlparse

from webui.host import ToraSpeechWebHost

_STATIC_DIR = Path(__file__).resolve().parent / "static"


def _read_index_html() -> bytes:
    return (_STATIC_DIR / "index.html").read_bytes()


class _Handler(BaseHTTPRequestHandler):
    server_version = "ToraSpeechWebUI/1.0"
    host: ToraSpeechWebHost = None  # set by serve()

    # -- plumbing ------------------------------------------------------
    def log_message(self, format: str, *args: Any) -> None:  # noqa: A002 - stdlib name
        pass  # keep the console clean; the host has its own log

    def _send_json(self, payload: dict[str, Any], status: int = 200) -> None:
        body = json.dumps(payload, ensure_ascii=False).encode("utf-8")
        self.send_response(status)
        self.send_header("Content-Type", "application/json; charset=utf-8")
        self.send_header("Content-Length", str(len(body)))
        self.send_header("Cache-Control", "no-store")
        self.end_headers()
        self.wfile.write(body)

    def _send_html(self, body: bytes) -> None:
        self.send_response(200)
        self.send_header("Content-Type", "text/html; charset=utf-8")
        self.send_header("Content-Length", str(len(body)))
        self.send_header("Cache-Control", "no-store")
        self.end_headers()
        self.wfile.write(body)

    def _read_json_body(self) -> dict[str, Any]:
        length = int(self.headers.get("Content-Length") or 0)
        if length <= 0:
            return {}
        raw = self.rfile.read(length)
        try:
            parsed = json.loads(raw.decode("utf-8"))
        except (ValueError, UnicodeDecodeError):
            return {}
        return parsed if isinstance(parsed, dict) else {}

    def _read_multipart_files(self) -> dict[str, tuple[str, bytes]]:
        """Parse a multipart/form-data body into {field: (filename, bytes)}.

        Minimal parser for the model-import upload. Text fields come back
        with an empty filename and their value as bytes.
        """
        ctype = self.headers.get("Content-Type") or ""
        boundary = ""
        for part in ctype.split(";"):
            part = part.strip()
            if part.startswith("boundary="):
                boundary = part[len("boundary="):].strip().strip('"')
        try:
            length = int(self.headers.get("Content-Length") or 0)
        except ValueError:
            length = 0
        if not boundary or length <= 0:
            return {}
        raw = self.rfile.read(length)
        marker = ("--" + boundary).encode("utf-8", "replace")
        fields: dict[str, tuple[str, bytes]] = {}
        for segment in raw.split(marker):
            if segment.startswith(b"\r\n"):
                segment = segment[2:]
            if segment.endswith(b"--"):
                segment = segment[:-2]
            if segment.endswith(b"\r\n"):
                segment = segment[:-2]
            head, sep, content = segment.partition(b"\r\n\r\n")
            if not sep:
                continue
            field_name = ""
            filename = ""
            for line in head.decode("utf-8", "replace").split("\r\n"):
                if ":" not in line:
                    continue
                key, value = line.split(":", 1)
                if key.strip().lower() != "content-disposition":
                    continue
                for item in value.split(";"):
                    item = item.strip()
                    if item.startswith("name="):
                        field_name = item[len("name="):].strip().strip('"')
                    elif item.startswith("filename="):
                        filename = item[len("filename="):].strip().strip('"')
            if field_name:
                fields[field_name] = (filename, content)
        return fields

    def _handle_import_upload(self) -> None:
        fields = self._read_multipart_files()
        files: dict[str, tuple[str, bytes]] = {}
        for key in ("config", "weights", "icon"):
            if key in fields:
                files[key] = fields[key]
        name = ""
        if "name" in fields:
            name = fields["name"][1].decode("utf-8", "replace").strip()
        self._result(self.host.import_model_from_upload(files, name))

    def _result(self, outcome: tuple[bool, str]) -> None:
        ok, message = outcome
        self._send_json({"ok": ok, "result": message}, status=200 if ok else 400)

    # -- routes --------------------------------------------------------
    def _send_image(self, body: bytes, content_type: str) -> None:
        self.send_response(200)
        self.send_header("Content-Type", content_type)
        self.send_header("Content-Length", str(len(body)))
        self.send_header("Cache-Control", "no-store")
        self.end_headers()
        self.wfile.write(body)

    def do_GET(self) -> None:  # noqa: N802 - stdlib name
        parsed = urlparse(self.path)
        route = parsed.path
        if route in ("/", "/index.html"):
            self._send_html(_read_index_html())
            return
        if route == "/api/status":
            self._send_json(self.host.status())
            return
        if route == "/api/devices":
            self._send_json(self.host.list_devices())
            return
        if route == "/api/advanced":
            self._send_json(self.host.get_advanced_settings())
            return
        if route == "/api/hotkey":
            self._send_json(self.host.get_hotkey())
            return
        if route == "/api/test/waveform":
            self._send_json(self.host.test_waveform())
            return
        if route == "/api/output/icon":
            query = parse_qs(parsed.query)
            model = (query.get("model") or [""])[0]
            voice = (query.get("voice") or [""])[0]
            found = self.host.model_icon(model, voice)
            if found is None:
                self._send_json({"ok": False, "result": "no_icon"}, status=404)
                return
            body, content_type = found
            self._send_image(body, content_type)
            return
        self._send_json({"ok": False, "result": "not_found"}, status=404)


    def do_POST(self) -> None:  # noqa: N802 - stdlib name
        if self.path == "/api/output/import_upload":
            self._handle_import_upload()
            return
        body = self._read_json_body()
        host = self.host
        path = self.path

        if path == "/api/input/start":
            self._result(host.start_input())
        elif path == "/api/input/stop":
            self._result(host.stop_input())
        elif path == "/api/input/mode":
            self._result(host.set_input_mode(str(body.get("mode", ""))))
        elif path == "/api/input/device":
            self._result(host.set_input_device(str(body.get("device", ""))))
        elif path == "/api/input/gain":
            self._result(host.set_input_gain(body.get("gain", 1.0)))
        elif path == "/api/input/ptt":
            self._result(host.set_ptt(bool(body.get("pressed", False))))
        elif path == "/api/output/toggle":
            self._result(host.set_output_enabled(bool(body.get("enabled", False))))
        elif path == "/api/output/stop":
            self._result(host.stop_playback())
        elif path == "/api/output/model":
            self._result(host.set_model(str(body.get("model", ""))))
        elif path == "/api/output/voice":
            self._result(host.set_voice(str(body.get("voice", ""))))
        elif path == "/api/output/refresh_models":
            self._result(host.refresh_models())
        elif path == "/api/output/import_hf":
            self._result(host.import_model_from_hf(str(body.get("repo", ""))))
        elif path == "/api/output/download_official":
            self._result(host.start_official_download())
        elif path == "/api/output/download_voice":
            self._result(host.start_extra_voice_download(str(body.get("model", ""))))
        elif path == "/api/output/download_voices_all":
            self._result(host.start_extra_voices_download_all())
        elif path == "/api/output/speed":
            self._result(host.set_speed(body.get("speed", 1.0)))
        elif path == "/api/output/devices":
            names = body.get("device_names", [])
            if not isinstance(names, list):
                names = []
            self._result(host.set_output_devices([str(n) for n in names]))
        elif path == "/api/output/test_tone":
            self._result(host.play_test_tone(str(body.get("device", ""))))
        elif path == "/api/osc/toggle":
            self._result(host.set_send_osc(bool(body.get("enabled", False))))
        elif path == "/api/config/reload":
            self._result(host.reload_config())
        elif path == "/api/hotkey/set":
            self._result(host.set_hotkey(body.get("spec")))
        elif path == "/api/hotkey/reset":
            self._result(host.reset_hotkey())
        elif path == "/api/hotkey/capture":
            self._result(host.start_hotkey_capture())
        elif path == "/api/hotkey/capture_cancel":
            self._result(host.cancel_hotkey_capture())
        elif path == "/api/hotkey/typing":
            host.set_hotkey_typing(bool(body.get("active", False)))
            self._send_json({"ok": True, "result": "ok"})
        elif path == "/api/advanced/set":
            self._result(host.set_advanced_settings(body.get("values")))
        elif path == "/api/advanced/reset":
            self._result(host.reset_advanced_settings())
        elif path == "/api/test/monitor":
            self._result(host.set_monitor(bool(body.get("enabled", False))))
        elif path == "/api/osc/typing":
            host.set_typing_text(bool(body.get("text_present", False)))
            self._send_json({"ok": True, "result": "ok"})
        elif path == "/api/text/send":
            ok, message = host.send_typed_text(str(body.get("text", "")))
            self._send_json({"ok": ok, "result": message}, status=200 if ok else 400)
        elif path == "/api/text/phrase":
            try:
                index = int(body.get("index", -1))
            except (TypeError, ValueError):
                index = -1
            ok, message = host.send_phrase(index)
            self._send_json({"ok": ok, "result": message}, status=200 if ok else 400)
        else:
            self._send_json({"ok": False, "result": "not_found"}, status=404)


def build_server(host: ToraSpeechWebHost, address: str, port: int) -> ThreadingHTTPServer:
    handler = type("BoundHandler", (_Handler,), {"host": host})
    server = ThreadingHTTPServer((address, port), handler)
    server.daemon_threads = True
    return server


def serve(host: ToraSpeechWebHost, address: str, port: int) -> None:
    server = build_server(host, address, port)
    print(f"ToraSpeech Web UI: http://{address}:{port}/", flush=True)
    try:
        server.serve_forever()
    except KeyboardInterrupt:
        pass
    finally:
        server.server_close()
