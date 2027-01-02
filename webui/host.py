"""Headless host for the ToraSpeech Web UI.

This module hosts the *same* service objects the wx frame drives
(``TTSService`` built by ``app_main.build_tts_service``, a
``SpeechQueueWorker`` and a ``VoiceChangerService``) without any GUI
toolkit, and exposes their state/operations to ``webui.server``.

Behaviour intentionally mirrors ``ui.chat_to_speech_frame.ChatToSpeechFrame``:

- Model / voice changes and the audio-device / ASR-device dialogs update
  the shared config dict, call ``update_config``/``update_settings`` and
  are persisted via the same JSON dump the frame's
  ``_save_config_to_disk`` performs.
- Mode, gain, speed, the output ON/OFF toggle and the OSC toggle are
  runtime-only state in the wx app (they mutate the in-memory config but
  are only written out when a later save happens); the same holds here
  because the same shared config dict is dumped whole on save actions.
- Recognized speech (``on_final_submit``) is enqueued as a ``SpeechJob``
  exactly like the frame's ``send_text``; draft-mode results accumulate
  into a draft text buffer like the frame's text box.
"""
from __future__ import annotations

import copy
import csv
import json
import math
import queue
import threading
import time
from collections import deque
from pathlib import Path
from typing import Any, Callable

import numpy as np
import sounddevice as sd

from app_main import build_tts_service
from queueing.speech_queue import SpeechJob, SpeechQueueWorker
from services.audio_input import (
    list_input_devices,
    resample_mono_float32,
    resolve_wasapi_extra_settings,
)
from services.audio_player import AudioPlayer
from services.chibi_asr_engine import ASRResult
from services.model_manager import (
    EXTRA_VOICE_MODELS,
    download_official_models,
    extra_voice_present,
    official_models_present,
)
from services.osc_service import OSCService
from services.paths import get_config_dir
from services.voice_changer import VoiceChangerService, VoiceChangerSettings
from webui.hotkey import (
    DEFAULT_HOTKEY_SPEC,
    GlobalHotkeyListener,
    parse_hotkey_spec,
)

MAX_LOG_LINES = 200
SPEED_MIN_TENTHS = 5   # 0.5x (same clamp as the wx frame)
SPEED_MAX_TENTHS = 20  # 2.0x

# ----------------------------------------------------------------------
# 高度なオプション tab: tuning parameters exposed to the Web UI.
# Every entry maps to a real config key the services actually consume
# (VoiceChangerSettings.from_config / AudioPlayer / TTSService), and
# "recommended" is the production value decided in phases 3/4/9/13.
# All of them apply live through the same update paths the wx dialogs
# use; none of them needs a host restart.
# ----------------------------------------------------------------------
ADVANCED_PARAM_SPECS: list[dict[str, Any]] = [
    {
        "id": "asr.beam_size", "section": "asr", "key": "beam_size", "kind": "int",
        "min": 1, "max": 8, "recommended": 2,
        "label": "ビーム数（認識の慎重さ）",
        "help": "音声認識が候補をいくつ並べて吟味するか。大きいほど正確になりますが、そのぶん認識が遅くなります。実測では 2 が速度と精度の最適点でした。",
    },
    {
        "id": "asr.torch_threads", "section": "asr", "key": "torch_threads", "kind": "int",
        "min": 1, "max": 16, "recommended": 4,
        "label": "認識スレッド数",
        "help": "認識に使う CPU スレッド数。増やせば速くなるとは限らず、この PC では 4 が実測最速でした。増やしすぎると逆に遅くなります。",
    },
    {
        "id": "asr.kv_cache_decode", "section": "asr", "key": "kv_cache_decode", "kind": "bool",
        "recommended": True,
        "label": "KVキャッシュ（認識の高速化）",
        "help": "認識デコーダの途中計算を再利用して高速化する仕組み。認識結果は ON/OFF で同一になることを検証済みです。通常は ON のままにしてください。",
    },
    {
        "id": "asr.speculative_decode", "section": "asr", "key": "speculative_decode", "kind": "bool",
        "recommended": False,
        "label": "投機デコード",
        "help": "短い無音の時点で先回りして認識を始める実験機能。速くなる場合がありますが、条件が合わないと結果を捨ててやり直します。通常は OFF です。",
    },
    {
        "id": "asr.silence_sec", "section": "asr", "key": "silence_sec", "kind": "float",
        "min": 0.10, "max": 1.00, "step": 0.05, "recommended": 0.30,
        "label": "無音判定の長さ（秒）",
        "help": "話し終わってから「発話終了」と判断するまでの無音の長さ。短くすると応答が速くなりますが、文の途中の息継ぎで切れてしまうことがあります。",
        "note": "内部の都合で 0.15 秒未満は 0.15 秒として扱われます。",
    },
    {
        "id": "asr.streaming_preview", "section": "asr", "key": "streaming_preview", "kind": "bool",
        "recommended": False,
        "label": "ストリーミングプレビュー",
        "help": "話している途中の暫定認識文を画面に表示する機能。変換そのものの速さ・精度には影響しません。",
    },
    {
        "id": "asr.wasapi_auto_convert", "section": "asr", "key": "wasapi_auto_convert", "kind": "bool",
        "recommended": True,
        "label": "WASAPI自動変換（入力）",
        "help": "WASAPI のマイク入力で、サンプリングレートの自動変換を PortAudio に任せる設定。OFF にすると機器によっては入力が開けなくなります。",
        "note": "変更すると、動作中の音声入力は一度再起動します。",
    },
    {
        "id": "audio.wasapi_auto_convert", "section": "audio", "key": "wasapi_auto_convert", "kind": "bool",
        "recommended": True,
        "label": "WASAPI自動変換（出力）",
        "help": "WASAPI の出力で、サンプリングレートの自動変換を PortAudio に任せる設定。OFF にすると CABLE など機器側の形式と合わず無音になる場合があります。次の再生から効きます。",
    },
    {
        "id": "tts.chunked_synthesis", "section": "tts", "key": "chunked_synthesis", "kind": "bool",
        "recommended": True,
        "label": "長文の分割合成",
        "help": "長い文を句読点で区切って合成し、最初の区切りができ次第すぐ再生を始める仕組み。長文の初声が速くなります。短い文には影響しません。",
    },
    {
        "id": "tts.chunk_min_chars", "section": "tts", "key": "chunk_min_chars", "kind": "int",
        "min": 10, "max": 200, "recommended": 40,
        "label": "分割合成の最小文字数",
        "help": "この文字数以上の文だけを分割合成します。小さくすると短めの文でも分割され、つなぎ目が増えます。",
    },
]

# Test tab (waveform / latency) constants. Input chunks and output
# blocks both arrive at a ~40 ms cadence. Phase 15: every peak is
# stored with a time.monotonic() timestamp from the ONE host clock, so
# the page can render both lanes against a single shared time window
# (WAVE_WINDOW_SEC wide) and the conversion delay shows up as a plain
# horizontal shift. The ring keeps extra capacity beyond the window so
# cadence jitter never truncates the visible span.
WAVE_RING_SIZE = 300
WAVE_WINDOW_SEC = 9.6
ONSET_PEAK_THRESHOLD = 0.02   # first output block at/above this peak = speech onset
FINALIZE_EXPIRY_SEC = 10.0    # a finalize with no following playback is discarded


class ToraSpeechWebHost:
    def __init__(self, config: dict, *, config_path: Path) -> None:
        self.config = config
        self.config_path = config_path
        self._lock = threading.Lock()
        self._log_lines: deque[str] = deque(maxlen=MAX_LOG_LINES)

        # --- Main-thread dispatcher -------------------------------------
        # Measured on this PC (phase 12 probes): PortAudio input streams
        # only START successfully from the process main thread; starting
        # one from any worker thread fails with a WDM-KS -9999 error.
        # The wx app is unaffected because its GUI thread IS the main
        # thread. The web host therefore routes every operation that can
        # open/close an audio stream through this dispatcher, and
        # web_main runs run_main_thread_loop() on the main thread.
        self._owner_thread_id = threading.get_ident()
        self._main_queue: queue.Queue = queue.Queue()
        self._main_loop_stop = threading.Event()

        # --- Frame-equivalent UI state (runtime only, like the wx toggles) ---
        self.output_enabled = True
        self.send_osc = bool(config.get("osc", {}).get("enabled_by_default", True))
        self._speed_tenths = self._resolve_default_speed_tenths()
        self.text_limit = self._resolve_text_limit()

        # --- Live state fed by service callbacks ---
        self._level = 0
        self._rms = 0.0
        self._speaking = False
        self._partial_text = ""
        self._asr_state = "停止"
        self._ptt_active = False
        self._playback_status = "待機中"
        self._queue_size = 0
        self._last_text = ""
        self._last_speech_text = ""
        self._last_asr_elapsed_ms: float | None = None
        self._last_job_errors: list[str] = []
        self._draft_text = ""
        self._draft_version = 0
        self._input_starting = False
        self._tts_loading = False
        self._tts_load_generation = 0
        # Explicit TTS load state for /api/status (REPORT40, must-fix 3):
        # "idle" | "loading" | "ready" | "failed", plus the failure
        # message when failed. Before this, a failed load was only
        # written to the log and status() could not tell it apart from
        # a load still in progress.
        self._tts_tracked_state = "idle"
        self._tts_tracked_error: str | None = None

        # --- OSC typing indicator state (mirrors the frame's typing logic) ---
        self._typing_text = False
        self._asr_speaking = False
        self._typing_effective = False
        self._typing_stop = threading.Event()
        self._typing_thread = threading.Thread(
            target=self._typing_keepalive_loop, name="webui-typing-keepalive", daemon=True
        )

        # --- Test-tab taps (waveforms / latency / input monitor) ---
        self._wave_lock = threading.Lock()
        self._in_peaks: deque[tuple[float, float]] = deque(maxlen=WAVE_RING_SIZE)
        self._out_peaks: deque[tuple[float, float]] = deque(maxlen=WAVE_RING_SIZE)
        self._pending_finalize: deque[float] = deque()
        self._latency_history: deque[dict[str, Any]] = deque(maxlen=8)
        self._monitor_on = False
        self._monitor_error: str | None = None
        self._monitor_queue: queue.Queue = queue.Queue(maxsize=64)
        self._monitor_stop = threading.Event()
        self._monitor_thread: threading.Thread | None = None

        # --- Official model download (Web UI button; REPORT39) ---
        # Nothing downloads on startup or first use. The download runs
        # only when the user presses the Web UI's download button and
        # confirms; this state is what /api/status reports as progress.
        self._download_lock = threading.Lock()
        self._download_state: dict[str, Any] = {
            "state": "idle",  # idle | running | done | error
            "file": "",
            "downloaded": 0,
            "total": 0,
            "message": "",
        }

        # --- Extra published voices download (Web UI; REPORT41) ---
        # Per-model state for the one-click "追加ボイス" downloads.
        # Downloads run on worker threads through the existing HF
        # import machinery; /api/status reports each model's state.
        self._voices_lock = threading.Lock()
        self._voices_state: dict[str, dict[str, str]] = {}

        # --- Services (same construction as app_main + the wx frame) ---
        self.tts_service = build_tts_service(config)
        self.voice_changer = VoiceChangerService(
            VoiceChangerSettings.from_config(config),
            on_level=self._on_asr_level,
            on_partial=self._on_asr_partial,
            on_speech_activity=self._on_asr_speech_activity,
            on_final_submit=self._on_asr_final_submit,
            on_final_draft=self._on_asr_final_draft,
            on_state=self._on_asr_state,
            on_ptt_active=self._on_ptt_active,
            on_log=self.append_log,
            on_input_chunk=self._on_input_chunk_tap,
            on_utterance_finalized=self._on_utterance_finalized_tap,
        )
        self.speech_queue = SpeechQueueWorker(
            self.tts_service,
            on_status=self._on_playback_status,
            on_queue_size=self._on_queue_size,
            on_error=self._on_queue_error,
            on_playback_active=self.voice_changer.set_playback_active,
        )
        self.tts_service.audio_player.on_playback_block = self._on_output_block_tap
        self.speech_queue.start()
        self._typing_thread.start()

        # --- Global PTT hotkey (Web host only; phase 16) ---
        # The service itself polls the wx app's fixed-map key
        # (asr.ptt_key, default LeftCtrl) in PTT mode; the Web host adds
        # a freely configurable binding (modifier combos and mouse
        # buttons included, config ptt.hotkey, default Muhenkan) whose
        # edges drive the exact same path as the on-screen PTT button:
        # host.set_ptt -> VoiceChangerService.set_manual_ptt. The
        # listener polls GetAsyncKeyState, so it works while Discord or
        # a game has focus, and a release can never be missed.
        self._hotkey_typing = False
        self._hotkey_capture_state = "idle"
        self._hotkey_captured: str | None = None
        self._hotkey_listener = GlobalHotkeyListener(
            on_ptt=self._on_global_hotkey_ptt,
            on_capture=self._on_global_hotkey_capture,
            is_suppressed=self._global_hotkey_suppressed,
        )
        self._hotkey_listener.set_binding(self._hotkey_spec_from_config())
        self._hotkey_listener.start()

        # Mirror the frame's startup: load the TTS model (with warmup) and
        # preload ASR only when configured to do so.
        self._load_tts_model_async(warmup=True)
        if self.voice_changer.settings.preload_on_startup:
            threading.Thread(target=self._preload_asr, name="webui-asr-preload", daemon=True).start()

    # ------------------------------------------------------------------
    # Logging
    # ------------------------------------------------------------------
    def append_log(self, message: str) -> None:
        if not message:
            return
        line = str(message)
        with self._lock:
            self._log_lines.append(line)
        print(line, flush=True)

    def log_tail(self, count: int = 60) -> list[str]:
        with self._lock:
            lines = list(self._log_lines)
        return lines[-count:]

    # ------------------------------------------------------------------
    # Main-thread dispatch (see the note in __init__)
    # ------------------------------------------------------------------
    def call_on_main_thread(
        self, fn: Callable[[], Any], *, timeout: float = 120.0
    ) -> Any:
        """Run fn on the owner (main) thread and return its result.

        Called from the owner thread itself, fn runs inline. Exceptions
        raised by fn are re-raised in the calling thread.
        """
        if threading.get_ident() == self._owner_thread_id:
            return fn()
        done = threading.Event()
        box: dict[str, Any] = {}

        def _job() -> None:
            try:
                box["result"] = fn()
            except Exception as exc:  # noqa: BLE001
                box["error"] = exc
            finally:
                done.set()

        self._main_queue.put(_job)
        if not done.wait(timeout):
            raise TimeoutError("main-thread dispatch timed out")
        if "error" in box:
            raise box["error"]
        return box.get("result")

    def submit_to_main_thread(self, fn: Callable[[], Any]) -> None:
        """Queue fn for execution on the main thread without waiting."""
        if threading.get_ident() == self._owner_thread_id:
            fn()
            return
        self._main_queue.put(fn)

    def run_main_thread_loop(self) -> None:
        """Process dispatched jobs; run this on the process main thread."""
        while not self._main_loop_stop.is_set():
            try:
                job = self._main_queue.get(timeout=0.25)
            except queue.Empty:
                continue
            try:
                job()
            except Exception as exc:  # noqa: BLE001
                self.append_log(f"main-thread job error: {exc}")

    def stop_main_thread_loop(self) -> None:
        self._main_loop_stop.set()

    # ------------------------------------------------------------------
    # Config helpers (mirror the wx frame)
    # ------------------------------------------------------------------
    def _save_config_to_disk(self) -> bool:
        try:
            self.config_path.parent.mkdir(parents=True, exist_ok=True)
            with self.config_path.open("w", encoding="utf-8") as handle:
                json.dump(self.config, handle, ensure_ascii=False, indent=2)
                handle.write("\n")
            return True
        except Exception as exc:  # noqa: BLE001
            self.append_log(f"設定の保存に失敗しました: {exc}")
            return False

    def _resolve_text_limit(self) -> int | None:
        tts_cfg = self.config.get("tts", {})
        raw = tts_cfg.get("text_limit", 100) if isinstance(tts_cfg, dict) else 100
        try:
            limit = int(raw)
        except (TypeError, ValueError):
            return 100
        return None if limit < 1 else limit

    @staticmethod
    def _clamp_speed_tenths(tenths: int) -> int:
        return max(SPEED_MIN_TENTHS, min(SPEED_MAX_TENTHS, int(tenths)))

    def _resolve_default_speed_tenths(self) -> int:
        try:
            raw = self.config.get("tts", {}).get("speed", 1.0)
            return self._clamp_speed_tenths(int(round(float(raw if raw is not None else 1.0) * 10)))
        except (TypeError, ValueError):
            return 10

    @property
    def speech_speed(self) -> float:
        return round(self._speed_tenths / 10.0, 1)

    # ------------------------------------------------------------------
    # Fixed phrases (same CSV the wx frame reads)
    # ------------------------------------------------------------------
    def load_fixed_phrases(self) -> list[str]:
        phrases: list[str] = []
        csv_path = get_config_dir() / "preset_messages.csv"
        try:
            max_phrases = int(self.config.get("ui", {}).get("max_fixed_phrases", 8))
        except (TypeError, ValueError):
            max_phrases = 8
        try:
            with csv_path.open("r", encoding="utf-8-sig", newline="") as handle:
                reader = csv.reader(handle)
                for row in reader:
                    for value in row:
                        phrase = value.strip()
                        if phrase:
                            phrases.append(phrase)
                            if len(phrases) >= max_phrases:
                                return phrases
        except FileNotFoundError:
            self.append_log(f"preset csv not found: {csv_path}")
        except Exception as exc:  # noqa: BLE001
            self.append_log(f"preset csv read error: {exc}")
        return phrases

    # ------------------------------------------------------------------
    # Service callbacks
    # ------------------------------------------------------------------
    def _on_asr_level(self, rms: float, is_speaking: bool) -> None:
        if rms <= 1e-5:
            level = 0
        else:
            db = 20.0 * math.log10(rms)
            level = min(100, max(0, int(round(((db + 55.0) / 49.0) * 100.0))))
        with self._lock:
            self._level = level
            self._rms = float(rms)
            self._speaking = bool(is_speaking)

    def _on_asr_partial(self, text: str) -> None:
        with self._lock:
            self._partial_text = text

    def _on_asr_state(self, state: str) -> None:
        with self._lock:
            self._asr_state = state

    def _on_ptt_active(self, active: bool) -> None:
        with self._lock:
            self._ptt_active = bool(active)

    def _on_asr_speech_activity(self, active: bool) -> None:
        self._asr_speaking = bool(active)
        self._sync_typing_signal()

    def _on_playback_status(self, status_text: str) -> None:
        with self._lock:
            self._playback_status = status_text

    def _on_queue_size(self, size: int) -> None:
        with self._lock:
            self._queue_size = int(size)

    def _on_queue_error(self, message: str) -> None:
        with self._lock:
            self._last_job_errors.append(str(message))
        self.append_log(message)

    def _on_asr_final_submit(self, speech_text: str, display_text: str, result: ASRResult) -> None:
        with self._lock:
            self._last_job_errors = []
            self._last_text = display_text
            self._last_speech_text = speech_text
            self._last_asr_elapsed_ms = float(result.elapsed_ms)
        self._enqueue_speech(speech_text, display_text=display_text)
        suffix = f" -> 読み:{speech_text}" if speech_text != display_text else ""
        self.append_log(f"[音声入力 {result.elapsed_ms:.0f}ms] {display_text}{suffix}")

    def _on_asr_final_draft(self, _speech_text: str, display_text: str, result: ASRResult) -> None:
        with self._lock:
            existing = self._draft_text.strip()
            combined = f"{existing}\n{display_text}" if existing else display_text
            if self.text_limit is not None and len(combined) > self.text_limit:
                combined = combined[: self.text_limit]
            self._draft_text = combined
            self._draft_version += 1
        self.append_log(f"[音声入力 下書き {result.elapsed_ms:.0f}ms] {display_text}")

    # ------------------------------------------------------------------
    # OSC typing indicator (mirrors the frame's _sync_typing_signal)
    # ------------------------------------------------------------------
    def _sync_typing_signal(self) -> None:
        should_send = (self._typing_text or self._asr_speaking) and self.send_osc
        if should_send == self._typing_effective:
            return
        self._typing_effective = should_send
        osc_service = self.tts_service.osc_service
        if osc_service is not None:
            try:
                osc_service.set_typing(should_send)
            except Exception as exc:  # noqa: BLE001
                self.append_log(f"typing osc error: {exc}")

    def _typing_keepalive_loop(self) -> None:
        try:
            resend_sec = float(self.config.get("osc", {}).get("typing_resend_interval_sec", 3.0))
        except (TypeError, ValueError):
            resend_sec = 3.0
        interval = max(0.25, resend_sec)
        while not self._typing_stop.wait(interval):
            if not self._typing_effective:
                continue
            osc_service = self.tts_service.osc_service
            if osc_service is not None:
                try:
                    osc_service.set_typing(True)
                except Exception as exc:  # noqa: BLE001
                    self.append_log(f"typing keepalive error: {exc}")

    def set_typing_text(self, present: bool) -> None:
        self._typing_text = bool(present)
        self._sync_typing_signal()

    def _stop_typing_signal(self) -> None:
        self._asr_speaking = False
        self._typing_text = False
        if not self._typing_effective:
            return
        self._typing_effective = False
        osc_service = self.tts_service.osc_service
        if osc_service is not None:
            try:
                osc_service.set_typing(False)
            except Exception as exc:  # noqa: BLE001
                self.append_log(f"typing stop error: {exc}")

    # ------------------------------------------------------------------
    # TTS model loading (mirrors the frame's async loader)
    # ------------------------------------------------------------------
    def _load_tts_model_async(self, *, warmup: bool) -> None:
        with self._lock:
            self._tts_load_generation += 1
            generation = self._tts_load_generation
            self._tts_loading = True
            self._tts_tracked_state = "loading"
            self._tts_tracked_error = None

        def _worker() -> None:
            try:
                entry = self.tts_service.engine.ensure_loaded()
                if warmup:
                    self.tts_service.warmup()
                with self._lock:
                    if generation == self._tts_load_generation:
                        self._tts_loading = False
                        self._tts_tracked_state = "ready"
                        self._tts_tracked_error = None
                self.append_log(
                    f"音声出力 準備完了: {entry.model_id} / 話者={self.tts_service.engine.active_voice} "
                    f"({self.tts_service.engine.load_time_sec:.2f}s)"
                )
            except Exception as exc:  # noqa: BLE001
                with self._lock:
                    if generation == self._tts_load_generation:
                        self._tts_loading = False
                        self._tts_tracked_state = "failed"
                        self._tts_tracked_error = str(exc)
                self.append_log(f"音声出力モデル読込エラー: {exc}")

        threading.Thread(target=_worker, name="webui-tts-loader", daemon=True).start()

    def _preload_asr(self) -> None:
        try:
            self.voice_changer.ensure_model_loaded()
            self.append_log(
                f"音声入力 準備完了 ({self.voice_changer.asr_engine.load_time_sec:.2f}s)"
            )
        except Exception as exc:  # noqa: BLE001
            self.append_log(f"音声入力モデルの先読みに失敗しました: {exc}")

    # ------------------------------------------------------------------
    # Speech enqueue (mirrors the frame's send_text)
    # ------------------------------------------------------------------
    def _enqueue_speech(self, text: str, *, display_text: str | None = None) -> None:
        if self.text_limit is not None:
            if len(text) > self.text_limit:
                text = text[: self.text_limit]
            if display_text is not None and len(display_text) > self.text_limit:
                display_text = display_text[: self.text_limit]
        tts_cfg = self.config.get("tts", {})
        job = SpeechJob(
            text=text,
            send_osc=self.send_osc,
            tts_enabled=self.output_enabled,
            tts_options={
                "model": tts_cfg.get("model"),
                "voice": tts_cfg.get("voice"),
                "speed": self.speech_speed,
            },
            display_text=display_text,
        )
        self.speech_queue.enqueue(job)

    def send_typed_text(self, raw_text: str) -> tuple[bool, str]:
        """Mirror of the frame's typed-text send (strip, reject over-limit)."""
        text = (raw_text or "").strip()
        if not text:
            return False, "empty"
        if self.text_limit is not None and len(text) > self.text_limit:
            self.append_log(f"text too long: {len(text)}/{self.text_limit}")
            return False, "too_long"
        self._enqueue_speech(text)
        return True, "ok"

    def send_phrase(self, index: int) -> tuple[bool, str]:
        phrases = self.load_fixed_phrases()
        if index < 0 or index >= len(phrases):
            return False, "bad_index"
        phrase = phrases[index]
        if not phrase:
            return False, "empty"
        self._enqueue_speech(phrase)
        return True, "ok"

    # ------------------------------------------------------------------
    # 音声入力 operations
    # ------------------------------------------------------------------
    def start_input(self) -> tuple[bool, str]:
        if self.voice_changer.is_running:
            return True, "already_running"
        with self._lock:
            if self._input_starting:
                return True, "starting"
            self._input_starting = True

        def _worker() -> None:
            try:
                self.voice_changer.start()
                dev = self.voice_changer.settings.input_device or "(既定のマイク)"
                self.append_log(
                    f"音声入力を開始しました: {dev} [{self.voice_changer.settings.mode}]"
                )
            except Exception as exc:  # noqa: BLE001
                self.append_log(f"マイク開始失敗: {exc}")
            finally:
                with self._lock:
                    self._input_starting = False

        # vc.start() opens the capture stream: it must run on the main
        # thread (see the dispatcher note in __init__), so queue the
        # worker body there instead of spawning a thread.
        self.submit_to_main_thread(_worker)
        return True, "starting"

    def stop_input(self) -> tuple[bool, str]:
        def _impl() -> tuple[bool, str]:
            self.voice_changer.stop()
            self.append_log("音声入力を停止しました")
            return True, "ok"

        return self.call_on_main_thread(_impl)

    def set_input_mode(self, mode: str) -> tuple[bool, str]:
        if mode not in ("auto", "ptt", "draft"):
            return False, "bad_mode"

        def _impl() -> tuple[bool, str]:
            self.config.setdefault("asr", {})["mode"] = mode
            self.voice_changer.update_settings(VoiceChangerSettings.from_config(self.config))
            return True, "ok"

        return self.call_on_main_thread(_impl)

    def set_input_device(self, spec: str) -> tuple[bool, str]:
        # Equivalent of the frame's ASR settings dialog (applies + saves).
        # update_settings may stop/restart the capture stream when the
        # input is running, so the whole body runs on the main thread.
        def _impl() -> tuple[bool, str]:
            self.config.setdefault("asr", {})["input_device"] = str(spec or "")
            try:
                self.voice_changer.update_settings(VoiceChangerSettings.from_config(self.config))
            except Exception as exc:  # noqa: BLE001
                self.append_log(f"音声入力設定の適用に失敗しました: {exc}")
                if self.voice_changer.is_running:
                    self.voice_changer.stop()
                return False, str(exc)
            if self._save_config_to_disk():
                self.append_log("音声入力設定を保存して適用しました")
            return True, "ok"

        return self.call_on_main_thread(_impl)

    def set_input_gain(self, gain: float) -> tuple[bool, str]:
        try:
            value = round(float(gain), 2)
        except (TypeError, ValueError):
            return False, "bad_gain"

        def _impl() -> tuple[bool, str]:
            self.config.setdefault("asr", {})["input_gain"] = value
            self.voice_changer.update_settings(VoiceChangerSettings.from_config(self.config))
            return True, "ok"

        return self.call_on_main_thread(_impl)

    def set_ptt(self, pressed: bool) -> tuple[bool, str]:
        self.voice_changer.set_manual_ptt(bool(pressed))
        return True, "ok"

    # ------------------------------------------------------------------
    # Global PTT hotkey (Web host only; see webui/hotkey.py)
    # ------------------------------------------------------------------
    def _hotkey_spec_from_config(self) -> str:
        ptt_cfg = self.config.get("ptt", {})
        raw = ptt_cfg.get("hotkey") if isinstance(ptt_cfg, dict) else None
        binding = parse_hotkey_spec(raw)
        return binding.spec if binding is not None else DEFAULT_HOTKEY_SPEC

    def _on_global_hotkey_ptt(self, pressed: bool) -> None:
        # The exact same path as the on-screen PTT button.
        self.set_ptt(pressed)

    def _global_hotkey_suppressed(self) -> bool:
        # Typing guard: while the page reports a focused text field,
        # the listener suppresses a plain character-key binding so
        # ordinary typing in this page cannot fire PTT. Combos,
        # function keys and mouse buttons are never suppressed (the
        # listener applies the plain-key condition itself).
        return bool(self._hotkey_typing)

    def _on_global_hotkey_capture(self, spec: str | None) -> None:
        if spec is None:
            self._hotkey_capture_state = "cancelled"
            self.append_log("ホットキーの設定をキャンセルしました")
            return
        ok, message = self.set_hotkey(spec)
        if ok:
            self._hotkey_capture_state = "done"
            self._hotkey_captured = spec
        else:
            self._hotkey_capture_state = "cancelled"
            self.append_log(f"ホットキーの適用に失敗しました: {message}")

    def get_hotkey(self) -> dict[str, Any]:
        return {
            "binding": self._hotkey_listener.binding_spec,
            "default": DEFAULT_HOTKEY_SPEC,
            "active": bool(self._hotkey_listener.pressed),
            "capturing": bool(self._hotkey_listener.capturing),
            "capture_state": self._hotkey_capture_state,
            "captured": self._hotkey_captured,
            "available": bool(self._hotkey_listener.available),
        }

    def set_hotkey(self, spec: Any) -> tuple[bool, str]:
        binding = parse_hotkey_spec(spec)
        if binding is None:
            return False, "bad_hotkey"
        self._hotkey_listener.set_binding(binding.spec)
        self.config.setdefault("ptt", {})["hotkey"] = binding.spec
        if not self._save_config_to_disk():
            return False, "save_failed"
        self.append_log(f"PTTホットキーを設定しました: {binding.spec}")
        return True, "ok"

    def reset_hotkey(self) -> tuple[bool, str]:
        return self.set_hotkey(DEFAULT_HOTKEY_SPEC)

    def start_hotkey_capture(self) -> tuple[bool, str]:
        if not self._hotkey_listener.available:
            return False, "hotkey_unavailable"
        self._hotkey_capture_state = "capturing"
        self._hotkey_captured = None
        self._hotkey_listener.start_capture()
        return True, "ok"

    def cancel_hotkey_capture(self) -> tuple[bool, str]:
        self._hotkey_listener.cancel_capture()
        self._hotkey_capture_state = "cancelled"
        return True, "ok"

    def set_hotkey_typing(self, active: bool) -> None:
        self._hotkey_typing = bool(active)

    # ------------------------------------------------------------------
    # 音声出力 operations
    # ------------------------------------------------------------------
    def set_output_enabled(self, enabled: bool) -> tuple[bool, str]:
        self.output_enabled = bool(enabled)
        self.append_log("音声出力を ON にしました" if enabled else "音声出力を OFF にしました")
        return True, "ok"

    def stop_playback(self) -> tuple[bool, str]:
        self.speech_queue.cancel_all()
        self.append_log("再生停止 / キューをクリアしました")
        return True, "ok"

    def set_model(self, model_id: str) -> tuple[bool, str]:
        entries = self.tts_service.engine.list_models()
        entry = next((e for e in entries if e.model_id == model_id), None)
        if entry is None:
            return False, "unknown_model"
        prev_voice = str(self.config.get("tts", {}).get("voice") or "")
        next_voice = (
            prev_voice
            if prev_voice in entry.voices
            else ("torano" if "torano" in entry.voices else entry.voices[0])
        )
        tts_cfg = self.config.setdefault("tts", {})
        tts_cfg["model"] = entry.model_id
        tts_cfg["voice"] = next_voice
        self.tts_service.update_config(self.config, clear_cache=True)
        self._save_config_to_disk()
        self.append_log(f"モデルを切替中: {entry.model_id} / 話者: {next_voice}")
        self._load_tts_model_async(warmup=False)
        return True, "ok"

    def set_voice(self, voice: str) -> tuple[bool, str]:
        entry, _current = self.tts_service.engine.get_selected_model_and_voice()
        if entry is None or voice not in entry.voices:
            return False, "unknown_voice"
        self.config.setdefault("tts", {})["voice"] = voice
        self.tts_service.update_config(self.config, clear_cache=False)
        self._save_config_to_disk()
        self.append_log(f"話者を変更しました: {voice}")
        return True, "ok"

    # ------------------------------------------------------------------
    # Official model download (explicit, confirmation-gated in the UI)
    # ------------------------------------------------------------------
    def official_download_status(self) -> dict[str, Any]:
        with self._download_lock:
            snapshot = dict(self._download_state)
        try:
            present = official_models_present()
        except Exception:  # noqa: BLE001 - status must never fail on this
            present = False
        return {"present": present, **snapshot}

    def start_official_download(self) -> tuple[bool, str]:
        with self._download_lock:
            if self._download_state["state"] == "running":
                return False, "ダウンロードは既に進行中です。"
        if official_models_present():
            return True, "公式モデル一式は既にダウンロード済みです。"
        with self._download_lock:
            self._download_state = {
                "state": "running", "file": "", "downloaded": 0, "total": 0, "message": "",
            }
        threading.Thread(
            target=self._official_download_worker,
            name="webui-official-download",
            daemon=True,
        ).start()
        self.append_log("公式モデル一式のダウンロードを開始しました")
        return True, "ダウンロードを開始しました。進み具合はこの画面に表示されます。"

    def _official_download_worker(self) -> None:
        def _progress(filename: str, downloaded: int, total: int) -> None:
            with self._download_lock:
                self._download_state.update(
                    file=filename, downloaded=downloaded, total=total
                )

        try:
            download_official_models(on_log=self.append_log, on_progress=_progress)
        except Exception as exc:  # noqa: BLE001
            with self._download_lock:
                self._download_state = {
                    "state": "error", "file": "", "downloaded": 0, "total": 0,
                    "message": str(exc),
                }
            self.append_log(f"公式モデルのダウンロードに失敗しました: {exc}")
            return
        with self._download_lock:
            self._download_state = {
                "state": "done", "file": "", "downloaded": 0, "total": 0, "message": "",
            }
        self.append_log("公式モデル一式のダウンロードが完了しました")
        self.refresh_models()

    # ------------------------------------------------------------------
    # Extra published voices (one-click download from the Web UI)
    # ------------------------------------------------------------------
    def extra_voices_status(self) -> list[dict[str, Any]]:
        with self._voices_lock:
            states = {key: dict(value) for key, value in self._voices_state.items()}
        result: list[dict[str, Any]] = []
        for spec in EXTRA_VOICE_MODELS:
            model_id = spec["model_id"]
            try:
                present = extra_voice_present(model_id)
            except Exception:  # noqa: BLE001 - status must never fail on this
                present = False
            state = states.get(model_id, {"state": "idle", "message": ""})
            result.append(
                {
                    "id": model_id,
                    "repo": spec["repo"],
                    "label": spec["label"],
                    "present": present,
                    "state": "done" if present else state["state"],
                    "message": state["message"],
                }
            )
        return result

    def _set_voice_state(self, model_id: str, state: str, message: str = "") -> None:
        with self._voices_lock:
            self._voices_state[model_id] = {"state": state, "message": message}

    def start_extra_voice_download(self, model_id: str) -> tuple[bool, str]:
        spec = next(
            (s for s in EXTRA_VOICE_MODELS if s["model_id"] == model_id), None
        )
        if spec is None:
            return False, "unknown_voice_model"
        if extra_voice_present(model_id):
            return True, f"「{spec['label']}」は既にダウンロード済みです。"
        with self._voices_lock:
            if self._voices_state.get(model_id, {}).get("state") == "running":
                return False, "そのボイスは既にダウンロード中です。"
            self._voices_state[model_id] = {"state": "running", "message": ""}
        threading.Thread(
            target=self._download_extra_voice,
            args=(spec,),
            name=f"webui-voice-dl-{model_id}",
            daemon=True,
        ).start()
        self.append_log(f"追加ボイスのダウンロードを開始しました: {spec['repo']}")
        return True, "ダウンロードを開始しました。進み具合はこの画面に表示されます。"

    def start_extra_voices_download_all(self) -> tuple[bool, str]:
        pending: list[dict[str, str]] = []
        with self._voices_lock:
            for spec in EXTRA_VOICE_MODELS:
                model_id = spec["model_id"]
                if extra_voice_present(model_id):
                    continue
                if self._voices_state.get(model_id, {}).get("state") == "running":
                    continue
                self._voices_state[model_id] = {"state": "running", "message": ""}
                pending.append(spec)
        if not pending:
            return True, "追加ボイスは全てダウンロード済みです。"
        threading.Thread(
            target=self._extra_voices_all_worker,
            args=(pending,),
            name="webui-voices-dl-all",
            daemon=True,
        ).start()
        self.append_log(f"追加ボイスの一括ダウンロードを開始しました（{len(pending)} 件）")
        return True, f"{len(pending)} 件のダウンロードを開始しました。進み具合はこの画面に表示されます。"

    def _extra_voices_all_worker(self, specs: list[dict[str, str]]) -> None:
        for spec in specs:
            self._download_extra_voice(spec)

    def _download_extra_voice(self, spec: dict[str, str]) -> None:
        from services.model_import import ModelImportError, import_hf_model

        model_id = spec["model_id"]
        try:
            import_hf_model(spec["repo"])
        except ModelImportError as exc:
            self._set_voice_state(model_id, "error", str(exc))
            self.append_log(f"追加ボイスのダウンロードに失敗しました ({spec['repo']}): {exc}")
            return
        except Exception as exc:  # noqa: BLE001
            self._set_voice_state(model_id, "error", str(exc))
            self.append_log(f"追加ボイスのダウンロードに失敗しました ({spec['repo']}): {exc}")
            return
        self._set_voice_state(model_id, "done", "")
        self.append_log(f"追加ボイスを追加しました: {model_id} ({spec['repo']})")
        self.refresh_models()

    def import_model_from_hf(self, repo_id: str) -> tuple[bool, str]:
        from services.model_import import ModelImportError, import_hf_model

        try:
            entry = import_hf_model(repo_id)
        except ModelImportError as exc:
            return False, str(exc)
        except Exception as exc:  # noqa: BLE001
            return False, f"モデルの追加に失敗しました: {exc}"
        self.refresh_models()
        self.append_log(f"モデルを追加しました: {entry.model_id} (Hugging Face: {repo_id.strip()})")
        return True, f"モデル「{entry.model_id}」を追加しました。「モデル」の一覧から選べます。"

    _ICON_CONTENT_TYPES = {
        ".png": "image/png",
        ".jpg": "image/jpeg",
        ".jpeg": "image/jpeg",
        ".webp": "image/webp",
    }

    def model_icon(self, model_id: str, voice: str) -> tuple[bytes, str] | None:
        """Resolved icon image bytes + content type for a model/speaker."""
        entries = self.tts_service.engine.list_models()
        entry = next((e for e in entries if e.model_id == model_id), None)
        if entry is None:
            return None
        icon = entry.icon_path(voice or None)
        if icon is None:
            return None
        try:
            data = icon.read_bytes()
        except OSError:
            return None
        return data, self._ICON_CONTENT_TYPES.get(icon.suffix.lower(), "application/octet-stream")

    def import_model_from_upload(
        self, files: dict[str, tuple[str, bytes]], name: str
    ) -> tuple[bool, str]:
        import shutil
        import tempfile

        from services.model_import import ModelImportError, import_local_model

        config_item = files.get("config")
        weights_item = files.get("weights")
        if config_item is None or weights_item is None:
            return False, "config.json と model.safetensors の両方を選んでください。"
        if Path(config_item[0]).name != "config.json" or Path(weights_item[0]).name != "model.safetensors":
            return False, "ファイル名は config.json と model.safetensors でなければいけません。"
        icon_item = files.get("icon")
        icon_ext = ""
        if icon_item is not None:
            icon_ext = Path(icon_item[0]).suffix.lower()
            if icon_ext not in self._ICON_CONTENT_TYPES:
                return False, "アイコン画像は PNG / JPEG / WebP のいずれかにしてください。"
            if len(icon_item[1]) > 10 * 1024 * 1024:
                return False, "アイコン画像が大きすぎます（10MBまで）。"
        staging = Path(tempfile.mkdtemp(prefix="toraspeech-import-"))
        try:
            (staging / "config.json").write_bytes(config_item[1])
            (staging / "model.safetensors").write_bytes(weights_item[1])
            if icon_item is not None:
                (staging / f"icon{icon_ext}").write_bytes(icon_item[1])

            try:
                entry = import_local_model(staging, name=name or None)
            except ModelImportError as exc:
                return False, str(exc)
            except Exception as exc:  # noqa: BLE001
                return False, f"モデルの追加に失敗しました: {exc}"
        finally:
            shutil.rmtree(staging, ignore_errors=True)
        self.refresh_models()
        self.append_log(f"モデルを追加しました: {entry.model_id} (フォルダから追加)")
        return True, f"モデル「{entry.model_id}」を追加しました。「モデル」の一覧から選べます。"

    def refresh_models(self) -> tuple[bool, str]:
        entries = self.tts_service.engine.refresh_models()
        self.tts_service.update_config(self.config, clear_cache=True)
        self.append_log(f"モデル一覧を更新しました ({len(entries)} 件)")
        self._load_tts_model_async(warmup=False)
        return True, "ok"

    def set_speed(self, speed: float) -> tuple[bool, str]:
        try:
            tenths = int(round(float(speed) * 10))
        except (TypeError, ValueError):
            return False, "bad_speed"
        self._speed_tenths = self._clamp_speed_tenths(tenths)
        return True, "ok"

    def set_output_devices(self, device_names: list[str]) -> tuple[bool, str]:
        # Equivalent of the frame's audio-device dialog OK flow (apply + save).
        known = {entry.spec for entry in AudioPlayer.list_output_devices()}
        selected: list[str] = []
        dropped: list[str] = []
        for name in device_names:
            spec = str(name)
            if spec in known:
                if spec not in selected:
                    selected.append(spec)
            else:
                dropped.append(spec)
        if dropped:
            self.append_log(f"出力デバイス一覧に無いものを除外しました: {', '.join(dropped)}")
        self.config.setdefault("audio", {})["device_names"] = selected
        self.tts_service.audio_player.clear_device_cache()
        self.tts_service.audio_player.device_names = selected
        if self._save_config_to_disk():
            self.append_log(f"音声出力デバイス設定を保存しました ({len(selected)} 台)")
        with self._wave_lock:
            monitor_was_on = self._monitor_on
        if monitor_was_on:
            # The monitor follows the first configured output device.
            self._stop_monitor()
            self._start_monitor()
        return True, "ok"

    def play_test_tone(self, device_spec: str) -> tuple[bool, str]:
        # Opens an output stream: run it on the main thread as well.
        def _impl() -> tuple[bool, str]:
            error = AudioPlayer.play_test_tone(str(device_spec))
            if error is not None:
                self.append_log(f"テスト再生エラー ({device_spec}): {error}")
                return False, error
            self.append_log(f"テスト再生: {device_spec}")
            return True, "ok"

        return self.call_on_main_thread(_impl)

    def set_send_osc(self, enabled: bool) -> tuple[bool, str]:
        self.send_osc = bool(enabled)
        self._sync_typing_signal()
        return True, "ok"

    def reload_config(self) -> tuple[bool, str]:
        """Mirror of the frame's on_reload_config -> apply_runtime_config.

        Dispatched to the main thread: applying settings can restart the
        capture stream via VoiceChangerService.update_settings.
        """
        return self.call_on_main_thread(self._reload_config_impl)

    def _reload_config_impl(self) -> tuple[bool, str]:
        try:
            with self.config_path.open("r", encoding="utf-8") as handle:
                new_config = json.load(handle)
        except Exception as exc:  # noqa: BLE001
            self.append_log(f"config reload error: {exc}")
            return False, str(exc)
        try:
            self.config = new_config
            self._hotkey_listener.set_binding(self._hotkey_spec_from_config())
            audio = self.config.get("audio", {})
            self.tts_service.audio_player.update_settings(
                device_names=[
                    str(name) for name in audio.get("device_names", []) if name
                ],
                pre_silence_sec=float(audio.get("pre_silence_sec", 0.1)),
                post_silence_sec=float(audio.get("post_silence_sec", 0.1)),
                normalize_audio=bool(audio.get("normalize_audio", True)),
                output_gain=float(audio.get("output_gain", 1.0)),
                wasapi_auto_convert=bool(audio.get("wasapi_auto_convert", True)),
                clear_cache=True,
            )
            self.tts_service.update_config(
                self.config,
                osc_service=OSCService(self.config.get("osc", {})),
                clear_cache=True,
            )
            self._load_tts_model_async(warmup=False)
            self.voice_changer.update_settings(VoiceChangerSettings.from_config(self.config))
            self.text_limit = self._resolve_text_limit()
            self.send_osc = bool(self.config.get("osc", {}).get("enabled_by_default", True))
            self._speed_tenths = self._resolve_default_speed_tenths()
            self._sync_typing_signal()
        except Exception as exc:  # noqa: BLE001
            self.append_log(f"config apply error: {exc}")
            return False, str(exc)
        self.append_log("設定を再読込しました")
        return True, "ok"

    # ------------------------------------------------------------------
    # Test tab: waveform taps, latency measurement, input monitor
    # ------------------------------------------------------------------
    def _on_input_chunk_tap(self, chunk: np.ndarray) -> None:
        arr = np.asarray(chunk)
        peak = float(np.max(np.abs(arr))) if arr.size else 0.0
        with self._wave_lock:
            self._in_peaks.append((time.monotonic(), round(peak, 4)))
            monitor = self._monitor_on
        if monitor:
            try:
                self._monitor_queue.put_nowait(
                    np.array(arr, dtype=np.float32, copy=True)
                )
            except queue.Full:
                pass  # drop: the monitor must never slow down capture

    def _on_utterance_finalized_tap(self) -> None:
        with self._wave_lock:
            self._pending_finalize.append(time.monotonic())

    def _on_output_block_tap(self, block: np.ndarray, _sample_rate: int) -> None:
        arr = np.asarray(block)
        peak = float(np.max(np.abs(arr))) if arr.size else 0.0
        now = time.monotonic()
        with self._lock:
            last_text = self._last_text
        with self._wave_lock:
            self._out_peaks.append((now, round(peak, 4)))
            if peak >= ONSET_PEAK_THRESHOLD and self._pending_finalize:
                while (
                    self._pending_finalize
                    and (now - self._pending_finalize[0]) > FINALIZE_EXPIRY_SEC
                ):
                    self._pending_finalize.popleft()
                if self._pending_finalize:
                    started = self._pending_finalize.popleft()
                    self._latency_history.append(
                        {
                            "ms": round((now - started) * 1000.0, 1),
                            "text": last_text,
                            "at": time.strftime("%H:%M:%S"),
                            # Phase 15: real timestamps so the page can
                            # place the latency markers on the shared
                            # time axis (t0 on the input lane, t1 on the
                            # output lane, bracket between them).
                            "t0": round(started, 3),
                            "t1": round(now, 3),
                        }
                    )

    def test_waveform(self) -> dict[str, Any]:
        now = time.monotonic()
        cutoff = now - WAVE_WINDOW_SEC
        with self._wave_lock:
            history = list(self._latency_history)
            payload: dict[str, Any] = {
                # Phase 15: timestamped series on the shared host
                # monotonic clock. "now" anchors the right edge of the
                # window; both lanes cover [now - window_sec, now], so
                # the page renders them against the same time axis.
                "now": round(now, 3),
                "window_sec": WAVE_WINDOW_SEC,
                "input": [
                    [round(t, 3), p] for t, p in self._in_peaks if t >= cutoff
                ],
                "output": [
                    [round(t, 3), p] for t, p in self._out_peaks if t >= cutoff
                ],
                "monitor": self._monitor_on,
                "monitor_error": self._monitor_error,
            }
        payload["latency_latest_ms"] = history[-1]["ms"] if history else None
        payload["latency_history"] = history
        payload["input_running"] = self.voice_changer.is_running
        return payload

    # --- Input monitor: route the raw (pre-conversion) input audio to
    # the first configured output device as well. Default OFF: with OFF
    # the output device carries only the converted voice, which is what
    # screen recordings of a test session should capture.
    def set_monitor(self, enabled: bool) -> tuple[bool, str]:
        if enabled:
            return self._start_monitor()
        return self._stop_monitor()

    def _start_monitor(self) -> tuple[bool, str]:
        with self._wave_lock:
            if self._monitor_on:
                return True, "already_on"
        devices = [
            str(name) for name in self.config.get("audio", {}).get("device_names", []) if name
        ]
        if not devices:
            return False, "no_output_device"
        spec = devices[0]
        while True:
            try:
                self._monitor_queue.get_nowait()
            except queue.Empty:
                break
        self._monitor_stop.clear()
        with self._wave_lock:
            self._monitor_error = None
            self._monitor_on = True
        self._monitor_thread = threading.Thread(
            target=self._monitor_loop, args=(spec,),
            name="webui-input-monitor", daemon=True,
        )
        self._monitor_thread.start()
        self.append_log(f"入力モニターを ON にしました（出力: {spec}）")
        return True, "ok"

    def _stop_monitor(self) -> tuple[bool, str]:
        with self._wave_lock:
            was_on = self._monitor_on
            self._monitor_on = False
        self._monitor_stop.set()
        thread = self._monitor_thread
        if thread is not None and thread is not threading.current_thread():
            thread.join(timeout=2.0)
        self._monitor_thread = None
        if was_on:
            self.append_log("入力モニターを OFF にしました")
        return True, "ok"

    def _open_monitor_stream(self, device_spec: str, channels: int):
        wasapi = bool(self.config.get("audio", {}).get("wasapi_auto_convert", True))
        extra = resolve_wasapi_extra_settings(device_spec, "output", enabled=wasapi)
        attempts: list[tuple[int, Any]] = [(16000, extra)]
        try:
            info = sd.query_devices(device_spec, "output")
            default_sr = int(round(float(info.get("default_samplerate", 0.0) or 0.0)))
        except Exception:  # noqa: BLE001
            default_sr = 0
        if default_sr > 0 and default_sr != 16000:
            attempts.append((default_sr, extra))
        last_exc: Exception | None = None
        for rate, extra_settings in attempts:
            try:
                kwargs: dict[str, Any] = {}
                if extra_settings is not None:
                    kwargs["extra_settings"] = extra_settings
                stream = sd.OutputStream(
                    samplerate=rate, device=device_spec, channels=channels,
                    dtype="float32", **kwargs,
                )
                stream.start()
                return stream, rate
            except Exception as exc:  # noqa: BLE001
                last_exc = exc
        raise RuntimeError(f"monitor stream open failed: {last_exc}")

    def _monitor_loop(self, device_spec: str) -> None:
        stream = None
        try:
            channels = 1
            try:
                info = sd.query_devices(device_spec, "output")
                channels = 2 if int(info.get("max_output_channels", 1)) >= 2 else 1
            except Exception:  # noqa: BLE001
                channels = 1
            stream, rate = self._open_monitor_stream(device_spec, channels)
            while not self._monitor_stop.is_set():
                try:
                    chunk = self._monitor_queue.get(timeout=0.2)
                except queue.Empty:
                    continue
                mono = np.asarray(chunk, dtype=np.float32).reshape(-1)
                if rate != 16000:
                    mono = resample_mono_float32(mono, 16000, rate)
                if channels == 2:
                    out = np.repeat(mono.reshape(-1, 1), 2, axis=1)
                else:
                    out = mono.reshape(-1, 1)
                stream.write(np.ascontiguousarray(out, dtype=np.float32))
        except Exception as exc:  # noqa: BLE001
            with self._wave_lock:
                self._monitor_error = str(exc)
                self._monitor_on = False
            self.append_log(f"入力モニターエラー: {exc}")
        finally:
            if stream is not None:
                try:
                    stream.stop()
                except Exception:  # noqa: BLE001
                    pass
                try:
                    stream.close()
                except Exception:  # noqa: BLE001
                    pass

    # ------------------------------------------------------------------
    # 高度なオプション (advanced settings tab)
    # ------------------------------------------------------------------
    @staticmethod
    def _coerce_param_value(spec: dict[str, Any], raw: Any, fallback: Any) -> Any:
        kind = spec["kind"]
        if raw is None:
            return fallback
        try:
            if kind == "bool":
                return bool(raw)
            if kind == "int":
                return int(raw)
            if kind == "float":
                return float(raw)
        except (TypeError, ValueError):
            return fallback
        return fallback

    def get_advanced_settings(self) -> dict[str, Any]:
        params: list[dict[str, Any]] = []
        for spec in ADVANCED_PARAM_SPECS:
            section = self.config.get(spec["section"], {})
            raw = section.get(spec["key"]) if isinstance(section, dict) else None
            item: dict[str, Any] = {
                "id": spec["id"],
                "section": spec["section"],
                "key": spec["key"],
                "kind": spec["kind"],
                "label": spec["label"],
                "help": spec["help"],
                "value": self._coerce_param_value(spec, raw, spec["recommended"]),
                "recommended": spec["recommended"],
            }
            for opt in ("min", "max", "step", "note"):
                if opt in spec:
                    item[opt] = spec[opt]
            params.append(item)
        return {"params": params}

    def set_advanced_settings(self, values: Any) -> tuple[bool, str]:
        specs = {spec["id"]: spec for spec in ADVANCED_PARAM_SPECS}
        if not isinstance(values, dict) or not values:
            return False, "empty"
        coerced: dict[str, Any] = {}
        for pid, raw in values.items():
            spec = specs.get(str(pid))
            if spec is None:
                return False, f"unknown_param: {pid}"
            kind = spec["kind"]
            if kind == "bool":
                if not isinstance(raw, bool):
                    return False, f"bad_type: {pid}"
                coerced[spec["id"]] = raw
            elif kind == "int":
                if isinstance(raw, bool) or not isinstance(raw, (int, float)) or int(raw) != raw:
                    return False, f"bad_type: {pid}"
                value = int(raw)
                if value < spec["min"] or value > spec["max"]:
                    return False, f"out_of_range: {pid}"
                coerced[spec["id"]] = value
            else:  # float
                if isinstance(raw, bool) or not isinstance(raw, (int, float)):
                    return False, f"bad_type: {pid}"
                value = float(raw)
                if value < spec["min"] or value > spec["max"]:
                    return False, f"out_of_range: {pid}"
                coerced[spec["id"]] = value
        # Applying settings can restart the capture stream (device /
        # WASAPI change), so the apply runs on the main thread like the
        # other stream-touching operations.
        return self.call_on_main_thread(lambda: self._apply_advanced_settings(coerced))

    def reset_advanced_settings(self) -> tuple[bool, str]:
        values = {spec["id"]: spec["recommended"] for spec in ADVANCED_PARAM_SPECS}
        return self.set_advanced_settings(values)

    def _apply_advanced_settings(self, coerced: dict[str, Any]) -> tuple[bool, str]:
        specs = {spec["id"]: spec for spec in ADVANCED_PARAM_SPECS}
        # Build the candidate first: if the services reject it, the live
        # config is left untouched.
        candidate = copy.deepcopy(self.config)
        for pid, value in coerced.items():
            spec = specs[pid]
            candidate.setdefault(spec["section"], {})[spec["key"]] = value
        try:
            self.voice_changer.update_settings(VoiceChangerSettings.from_config(candidate))
        except Exception as exc:  # noqa: BLE001
            self.append_log(f"高度なオプションの適用に失敗しました: {exc}")
            return False, str(exc)
        for pid, value in coerced.items():
            spec = specs[pid]
            self.config.setdefault(spec["section"], {})[spec["key"]] = value
        audio_cfg = self.config.get("audio", {})
        self.tts_service.audio_player.update_settings(
            wasapi_auto_convert=bool(audio_cfg.get("wasapi_auto_convert", True)),
        )
        self.tts_service.update_config(self.config, clear_cache=False)
        if not self._save_config_to_disk():
            return False, "save_failed"
        changed = ", ".join(f"{pid}={coerced[pid]}" for pid in sorted(coerced))
        self.append_log(f"高度なオプションを保存して適用しました: {changed}")
        return True, "ok"

    # ------------------------------------------------------------------
    # Status / device snapshots for the API
    # ------------------------------------------------------------------
    def list_devices(self) -> dict[str, Any]:
        inputs = [
            {"spec": entry.spec, "label": entry.display_label, "hostapi": entry.hostapi_name}
            for entry in list_input_devices()
        ]
        outputs = [
            {"spec": entry.spec, "label": entry.display_label, "hostapi": entry.hostapi_name}
            for entry in AudioPlayer.list_output_devices()
        ]
        return {"inputs": inputs, "outputs": outputs}

    def _tts_load_state(self) -> tuple[str, str | None]:
        """Reconciled TTS load state for status() (REPORT40, must-fix 3).

        The tracked state wins, except that a ready engine always
        reports "ready" (a model can also become ready through paths
        that bypass this loader) and a tracked failure stays visible
        until the next load attempt starts.
        """
        engine = self.tts_service.engine
        with self._lock:
            state = self._tts_tracked_state
            error = self._tts_tracked_error
        if engine.is_ready:
            return "ready", None
        if state == "failed":
            return "failed", error
        if state == "loading" or engine.is_loading or self._tts_loading:
            return "loading", None
        return state, error

    def _tts_status_text(self) -> str:
        engine = self.tts_service.engine
        if engine.is_ready:
            return f"準備完了 ({engine.active_voice})"
        state, error = self._tts_load_state()
        if state == "failed":
            return f"読込失敗: {error}" if error else "読込失敗"
        if state == "loading" or engine.is_loading or self._tts_loading:
            return "読込中..."
        return "未読込"

    def _asr_status_text(self) -> str:
        engine = self.voice_changer.asr_engine
        if engine.is_loading:
            return "読込中..."
        if engine.is_loaded:
            return "準備完了"
        if engine.has_model_files():
            return "待機中"
        return "モデル未検出"

    def status(self) -> dict[str, Any]:
        engine = self.tts_service.engine
        tts_load_state, tts_load_error = self._tts_load_state()
        asr_engine = self.voice_changer.asr_engine
        settings = self.voice_changer.settings
        models = [
            {
                "id": entry.model_id,
                "label": entry.display_label,
                "voices": list(entry.voices),
                "icon_v": entry.icon_version(),
                "voice_icon_v": {v: entry.icon_version(v) for v in entry.voices},
            }
            for entry in engine.list_models()
        ]
        with self._lock:
            snapshot = {
                "level": self._level,
                "rms": round(self._rms, 4),
                "speaking": self._speaking,
                "partial": self._partial_text,
                "asr_state": self._asr_state,
                "ptt_active": self._ptt_active,
                "playback_status": self._playback_status,
                "queue_size": self._queue_size,
                "last_text": self._last_text,
                "last_speech_text": self._last_speech_text,
                "last_asr_elapsed_ms": self._last_asr_elapsed_ms,
                "last_job_errors": list(self._last_job_errors),
                "draft_text": self._draft_text,
                "draft_version": self._draft_version,
                "input_starting": self._input_starting,
            }
        return {
            "output": {
                "enabled": self.output_enabled,
                "status": self._tts_status_text(),
                "ready": bool(engine.is_ready),
                "loading": bool(engine.is_loading or self._tts_loading),
                "load_state": tts_load_state,
                "load_error": tts_load_error,
                "model": str(self.config.get("tts", {}).get("model") or ""),
                "voice": str(self.config.get("tts", {}).get("voice") or ""),
                "models": models,
                "speed": self.speech_speed,
                "devices": list(self.tts_service.audio_player.device_names),
                "devices_configured": [
                    str(name) for name in self.config.get("audio", {}).get("device_names", []) if name
                ],
            },
            "input": {
                "running": self.voice_changer.is_running,
                "starting": snapshot["input_starting"],
                "status": self._asr_status_text(),
                "state": snapshot["asr_state"],
                "mode": settings.mode,
                "device": settings.input_device,
                "gain": settings.input_gain,
                "level": snapshot["level"],
                "rms": snapshot["rms"],
                "speaking": snapshot["speaking"],
                "ptt_active": snapshot["ptt_active"],
                "partial": snapshot["partial"],
                "last_text": snapshot["last_text"],
                "last_speech_text": snapshot["last_speech_text"],
                "last_asr_elapsed_ms": snapshot["last_asr_elapsed_ms"],
                "last_job_errors": snapshot["last_job_errors"],
                "kv_fallback_count": asr_engine.kv_fallback_count,
                "kv_last_fallback_error": asr_engine.kv_last_fallback_error,
            },
            "playback": {
                "status": snapshot["playback_status"],
                "queue": snapshot["queue_size"],
            },
            "osc": {"send": self.send_osc},
            "download": self.official_download_status(),
            "extra_voices": self.extra_voices_status(),
            "hotkey": self.get_hotkey(),
            "text": {
                "limit": self.text_limit,
                "draft": snapshot["draft_text"],
                "draft_version": snapshot["draft_version"],
            },
            "phrases": self.load_fixed_phrases(),
            "log": self.log_tail(60),
        }

    # ------------------------------------------------------------------
    def close(self) -> None:
        try:
            # Stopping the listener releases a hotkey-held PTT first, so
            # the host never leaves the segmenter stuck in "pressed".
            self._hotkey_listener.stop()
        except Exception:  # noqa: BLE001
            pass
        try:
            self._stop_monitor()
        except Exception:  # noqa: BLE001
            pass
        self._typing_stop.set()
        try:
            self.voice_changer.close()
        except Exception:  # noqa: BLE001
            pass
        self._stop_typing_signal()
        try:
            self.speech_queue.stop()
        except Exception:  # noqa: BLE001
            pass
        try:
            self.tts_service.close()
        except Exception:  # noqa: BLE001
            pass
