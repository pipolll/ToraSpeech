from __future__ import annotations

from contextlib import contextmanager
from dataclasses import dataclass
import threading
import time
from typing import Any, Callable, Iterator

import sounddevice as sd


@dataclass(frozen=True)
class AudioRefreshResult:
    output_device_count: int
    input_device_count: int
    resume_errors: tuple[str, ...] = ()


def _default_reinit_portaudio() -> None:
    """Terminate and re-initialize PortAudio so Windows device changes take effect."""
    terminated = False
    try:
        if getattr(sd, "_initialized", 1) > 0:
            sd._terminate()
            terminated = True
    finally:
        if terminated or getattr(sd, "_initialized", 0) <= 0:
            sd._initialize()


class AudioBackendManager:
    """Coordinates explicit PortAudio re-initialization without per-playback overhead."""

    def __init__(
        self,
        *,
        reinit_fn: Callable[[], None] | None = None,
        query_devices_fn: Callable[[], Any] | None = None,
    ) -> None:
        self._reinit_fn = reinit_fn or _default_reinit_portaudio
        self._query_devices_fn = query_devices_fn or sd.query_devices

        self._reinit_lock = threading.Lock()
        self._stream_cond = threading.Condition()
        self._active_streams = 0
        self._reinit_pending = False

        self._hooks_lock = threading.Lock()
        self._next_hook_id = 1
        self._pause_resume_hooks: dict[int, tuple[Callable[[], bool], Callable[[], str | None]]] = {}
        self._cache_clear_hooks: dict[int, Callable[[], None]] = {}
        self._abort_hooks: dict[int, Callable[[], None]] = {}

    @contextmanager
    def stream_guard(self) -> Iterator[None]:
        """Protect short-lived PortAudio streams (e.g. audio playback) during re-initialization."""
        with self._stream_cond:
            while self._reinit_pending:
                self._stream_cond.wait()
            self._active_streams += 1
        try:
            yield
        finally:
            with self._stream_cond:
                self._active_streams = max(0, self._active_streams - 1)
                if self._active_streams == 0:
                    self._stream_cond.notify_all()

    def register_pause_resume(
        self,
        pause_fn: Callable[[], bool],
        resume_fn: Callable[[], str | None],
    ) -> int:
        with self._hooks_lock:
            token = self._next_hook_id
            self._next_hook_id += 1
            self._pause_resume_hooks[token] = (pause_fn, resume_fn)
            return token

    def unregister_pause_resume(self, token: int | None) -> None:
        if token is None:
            return
        with self._hooks_lock:
            self._pause_resume_hooks.pop(token, None)

    def register_cache_clear(self, clear_fn: Callable[[], None]) -> int:
        with self._hooks_lock:
            token = self._next_hook_id
            self._next_hook_id += 1
            self._cache_clear_hooks[token] = clear_fn
            return token

    def unregister_cache_clear(self, token: int | None) -> None:
        if token is None:
            return
        with self._hooks_lock:
            self._cache_clear_hooks.pop(token, None)

    def register_abort_hook(self, abort_fn: Callable[[], None]) -> int:
        with self._hooks_lock:
            token = self._next_hook_id
            self._next_hook_id += 1
            self._abort_hooks[token] = abort_fn
            return token

    def unregister_abort_hook(self, token: int | None) -> None:
        if token is None:
            return
        with self._hooks_lock:
            self._abort_hooks.pop(token, None)

    def refresh_devices(
        self,
        *,
        wait_timeout_sec: float = 1.5,
        abort_timeout_sec: float = 1.5,
    ) -> AudioRefreshResult:
        """Safely pause active streams, re-initialize PortAudio, clear caches, and resume."""
        with self._reinit_lock:
            with self._hooks_lock:
                pause_resume_items = list(self._pause_resume_hooks.values())
                cache_clear_items = list(self._cache_clear_hooks.values())
                abort_items = list(self._abort_hooks.values())

            paused_resumers: list[Callable[[], str | None]] = []
            resume_errors: list[str] = []

            with self._stream_cond:
                self._reinit_pending = True
                deadline = time.monotonic() + max(0.0, float(wait_timeout_sec))
                while self._active_streams > 0:
                    remaining = deadline - time.monotonic()
                    if remaining <= 0.0:
                        break
                    self._stream_cond.wait(timeout=remaining)
                still_active = self._active_streams > 0

            if still_active:
                for abort_fn in abort_items:
                    try:
                        abort_fn()
                    except Exception:  # noqa: BLE001
                        pass
                with self._stream_cond:
                    abort_deadline = time.monotonic() + max(0.0, float(abort_timeout_sec))
                    while self._active_streams > 0:
                        remaining = abort_deadline - time.monotonic()
                        if remaining <= 0.0:
                            break
                        self._stream_cond.wait(timeout=remaining)

            try:
                for pause_fn, resume_fn in pause_resume_items:
                    try:
                        was_active = bool(pause_fn())
                    except Exception as exc:  # noqa: BLE001
                        resume_errors.append(str(exc))
                        continue
                    if was_active:
                        paused_resumers.append(resume_fn)

                self._reinit_fn()

                for clear_fn in cache_clear_items:
                    try:
                        clear_fn()
                    except Exception:  # noqa: BLE001
                        pass

                out_count, in_count = self._count_devices()
            finally:
                with self._stream_cond:
                    self._reinit_pending = False
                    self._stream_cond.notify_all()

                for resume_fn in paused_resumers:
                    try:
                        err = resume_fn()
                        if err:
                            resume_errors.append(str(err))
                    except Exception as exc:  # noqa: BLE001
                        resume_errors.append(str(exc))

            return AudioRefreshResult(
                output_device_count=out_count,
                input_device_count=in_count,
                resume_errors=tuple(resume_errors),
            )

    def _count_devices(self) -> tuple[int, int]:
        try:
            devices = self._query_devices_fn()
        except Exception:  # noqa: BLE001
            return 0, 0

        out_count = 0
        in_count = 0
        try:
            for dev in devices:
                if int(dev.get("max_output_channels", 0)) > 0:
                    out_count += 1
                if int(dev.get("max_input_channels", 0)) > 0:
                    in_count += 1
        except Exception:  # noqa: BLE001
            return 0, 0
        return out_count, in_count


_DEFAULT_AUDIO_BACKEND = AudioBackendManager()


def get_audio_backend() -> AudioBackendManager:
    return _DEFAULT_AUDIO_BACKEND
