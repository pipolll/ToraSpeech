"""ToraSpeech Web UI entry point (headless host, loopback only).

Hosts the same services as the wx desktop app (see ``webui.host``) and
serves a single-page Web UI. The wx app (``app_main.py``) is untouched
and keeps working independently; do not run both against the same audio
devices at the same time.

Usage:
    python web_main.py [--config PATH] [--host 127.0.0.1] [--port 8765]

Host/port default to the ``webui`` section of the config file
(``{"webui": {"enabled": true, "host": "127.0.0.1", "port": 8765}}``).
Only loopback addresses are accepted.
"""
from __future__ import annotations

import argparse
import sys
import threading
from pathlib import Path
from typing import Sequence

from app_main import load_config
from services.paths import get_config_dir
from webui.host import ToraSpeechWebHost
from webui.server import build_server

_LOOPBACK_HOSTS = {"127.0.0.1", "localhost", "::1"}


def parse_args(argv: Sequence[str] | None = None) -> argparse.Namespace:
    parser = argparse.ArgumentParser(description="ToraSpeech Web UI host (loopback only)")
    parser.add_argument(
        "--config",
        default=None,
        help="Path to settings JSON file (default: config/app_settings.json).",
    )
    parser.add_argument("--host", default=None, help="Bind address (loopback only).")
    parser.add_argument("--port", type=int, default=None, help="Bind port.")
    return parser.parse_args(argv)


def main(argv: Sequence[str] | None = None) -> None:
    args = parse_args(argv)
    config = load_config(args.config)
    config_path = (
        Path(args.config).expanduser().resolve()
        if args.config
        else (get_config_dir() / "app_settings.json")
    )

    webui_cfg = config.get("webui", {}) if isinstance(config, dict) else {}
    if not isinstance(webui_cfg, dict):
        webui_cfg = {}
    if not bool(webui_cfg.get("enabled", True)):
        print("[ERROR] webui.enabled is false in the config; not starting.", file=sys.stderr)
        raise SystemExit(2)

    address = str(args.host or webui_cfg.get("host") or "127.0.0.1")
    if address not in _LOOPBACK_HOSTS:
        print(
            f"[ERROR] Refusing to bind non-loopback address: {address}",
            file=sys.stderr,
        )
        raise SystemExit(2)
    try:
        port = int(args.port or webui_cfg.get("port") or 8765)
    except (TypeError, ValueError):
        port = 8765

    host = ToraSpeechWebHost(config, config_path=config_path)
    server = build_server(host, address, port)
    # The HTTP server runs in a background thread; the main thread runs
    # the host's dispatch loop, because PortAudio input streams only
    # start successfully from the main thread on this PC (phase 12
    # probes) — the same reason the wx app's GUI thread works.
    server_thread = threading.Thread(
        target=server.serve_forever, name="webui-http", daemon=True
    )
    server_thread.start()
    print(f"ToraSpeech Web UI: http://{address}:{port}/", flush=True)
    try:
        host.run_main_thread_loop()
    except KeyboardInterrupt:
        pass
    finally:
        host.stop_main_thread_loop()
        server.shutdown()
        server.server_close()
        host.close()


if __name__ == "__main__":
    main()
