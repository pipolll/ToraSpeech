from __future__ import annotations

import threading
import time
from pathlib import Path
from typing import Any, Callable

import numpy as np

from services.audio_input import resample_mono_float32
from services.chibi_asr_engine import ASRResult, ASRStreamResult
from services.model_manager import is_valid_asr_dir
from services.paths import resolve_app_path

_STREAM_BLOCK = 5120  # 320 ms at 16 kHz: chibi-asr-v2's streaming chunk


class ChibiASRV2Engine:
    """chibi-asr-v2 (Zipformer transducer) behind the ChibiASREngine surface.

    Trial adapter (see REPORT22). The differences from the v1 engine are
    inherent to the model and are kept explicit rather than hidden:

    - Output is display text only: ``kana`` / ``ctc`` are always "".
      (The production pipeline already consumes ``text`` only:
      ``tts_text_source`` is "text" and ``is_valid_transcript`` discards
      the kana argument.)
    - Greedy search (beam=1) is the default search mode. In the REPORT21
      measurements greedy matched beam-8 accuracy on the GT set, never
      hallucinated on silence/noise (beam-8 did), and its cost is about
      1/8 of beam search. ``beam_size`` here is the *v2* search width.
    - Fillers are dropped (``fillers=False``) so the TTS never reads
      "えー" / "あの" aloud. Caveat from the v2 Stream docstring: with
      fillers dropped, a filler *spelled in characters* can still vanish
      from a partial text once its following punctuation arrives, so a
      partial is not guaranteed append-only at filler boundaries. In
      this app partials are display-only, so that stays cosmetic.
    - No KV-cache decoder and no speculative decode: the transducer has
      no autoregressive text decoder to cache, and streaming partials
      replace the speculative mechanism. ``kv_cache_decode`` is accepted
      for signature parity and ignored. ``recognize_if_idle`` keeps the
      v1 non-blocking contract, so the speculative worker remains safe
      (if wasteful) when enabled against this engine.
    - ``stream()`` feeds a persistent v2 Stream incrementally: the app
      hands over the utterance-so-far snapshot each time, so the adapter
      verifies the snapshot extends what was already fed and only sends
      the new tail (in 320 ms blocks). A non-extending snapshot starts a
      fresh stream. The returned partial is the stream's current text,
      reported in the ``ctc`` field exactly where the v1 engine reports
      its streaming preview text.
    """

    def __init__(
        self,
        model_dir: str | Path = "models/chibi-asr-v2",
        *,
        device: str = "cpu",
        beam_size: int | None = None,
        torch_threads: int | None = None,
        kv_cache_decode: bool = False,
        loader: Callable[[Path, str], Any] | None = None,
        fillers: bool = False,
    ) -> None:
        self._state_lock = threading.Lock()
        self._infer_lock = threading.Lock()
        self._loader = loader

        self._model_dir = resolve_app_path(model_dir)
        self._device = str(device or "cpu").strip() or "cpu"
        self._beam_size = max(1, int(beam_size)) if beam_size else 1
        self._torch_threads = int(torch_threads) if torch_threads else None
        self._fillers = bool(fillers)
        self._recognizer: Any = None
        self._loaded_model_dir: Path | None = None
        self._sample_rate = 16000
        self._loading = False
        self._load_time_sec = 0.0
        self._last_error: str | None = None
        # Incremental partial-stream state (guarded by _infer_lock).
        self._partial_stream: Any = None
        self._partial_owner: Any = None
        self._partial_fed: np.ndarray | None = None
        self._partial_text: str = ""

    # -- settings properties (same surface as ChibiASREngine) ----------

    @property
    def model_dir(self) -> Path:
        with self._state_lock:
            return self._model_dir

    @model_dir.setter
    def model_dir(self, value: str | Path) -> None:
        resolved = resolve_app_path(value)
        with self._state_lock:
            if resolved != self._model_dir:
                self._model_dir = resolved

    @property
    def device(self) -> str:
        with self._state_lock:
            return self._device

    @device.setter
    def device(self, value: str) -> None:
        normalized = str(value or "cpu").strip() or "cpu"
        with self._state_lock:
            self._device = normalized

    @property
    def beam_size(self) -> int:
        with self._state_lock:
            return self._beam_size

    @beam_size.setter
    def beam_size(self, value: int | None) -> None:
        with self._state_lock:
            self._beam_size = max(1, int(value)) if value else 1

    @property
    def torch_threads(self) -> int | None:
        with self._state_lock:
            return self._torch_threads

    @torch_threads.setter
    def torch_threads(self, value: int | None) -> None:
        with self._state_lock:
            self._torch_threads = int(value) if value else None
            rec = self._recognizer
        if rec is not None:
            self._apply_runtime_settings(rec)

    @property
    def kv_cache_decode(self) -> bool:
        # The transducer has no autoregressive decoder to cache; the v1
        # flag is accepted for interface parity and always reads False.
        return False

    @kv_cache_decode.setter
    def kv_cache_decode(self, value: bool) -> None:
        pass  # no-op by design (see class docstring)

    @property
    def kv_fallback_count(self) -> int:
        return 0

    @property
    def kv_last_fallback_error(self) -> str | None:
        return None

    @property
    def is_loaded(self) -> bool:
        with self._state_lock:
            return self._recognizer is not None and self._loaded_model_dir == self._model_dir

    @property
    def is_loading(self) -> bool:
        with self._state_lock:
            return self._loading

    @property
    def last_error(self) -> str | None:
        with self._state_lock:
            return self._last_error

    @property
    def load_time_sec(self) -> float:
        with self._state_lock:
            return self._load_time_sec

    # -- loading --------------------------------------------------------

    def _apply_runtime_settings(self, rec: Any) -> None:
        """Apply torch_threads to the process (v2 takes beam per call)."""
        if self._torch_threads:
            import torch

            torch.set_num_threads(int(self._torch_threads))
            try:
                torch.set_num_interop_threads(max(1, int(self._torch_threads) // 2))
            except RuntimeError:
                pass

    def has_model_files(self) -> bool:
        if self._loader is not None:
            return True
        # The v2 checkpoint layout (model.safetensors + config.json) is
        # exactly what is_valid_asr_dir checks.
        return is_valid_asr_dir(self.model_dir)

    def health_check(self) -> bool:
        return self.is_loaded or self.has_model_files()

    def _default_load(self, model_dir: Path, device: str) -> Any:
        import chibi_asr_v2

        return chibi_asr_v2.load(str(model_dir), device=device)

    def ensure_loaded(self) -> Any:
        with self._infer_lock:
            with self._state_lock:
                model_dir = self._model_dir
                device = self._device
                if self._recognizer is not None and self._loaded_model_dir == model_dir:
                    cached = self._recognizer
                    self._apply_runtime_settings(cached)
                    return cached
                self._loading = True
                self._last_error = None

            if self._loader is None and not is_valid_asr_dir(model_dir):
                msg = f"chibi-asr-v2 model files not found: {model_dir}"
                with self._state_lock:
                    self._loading = False
                    self._last_error = msg
                raise FileNotFoundError(msg)

            t0 = time.perf_counter()
            try:
                load_fn = self._loader or self._default_load
                rec = load_fn(model_dir, device)
                elapsed = time.perf_counter() - t0
                with self._state_lock:
                    self._recognizer = rec
                    self._loaded_model_dir = model_dir
                    self._sample_rate = 16000  # v2 is fixed at 16 kHz
                    self._load_time_sec = elapsed
                    self._last_error = None
                    self._partial_stream = None
                    self._partial_owner = None
                    self._partial_fed = None
                    self._partial_text = ""
                self._apply_runtime_settings(rec)
                return rec
            except Exception as exc:  # noqa: BLE001
                with self._state_lock:
                    self._last_error = str(exc)
                raise
            finally:
                with self._state_lock:
                    self._loading = False

    # -- inference ------------------------------------------------------

    def _decode_locked(self, rec: Any, arr: np.ndarray, target_sr: int) -> ASRResult:
        """Run one whole-utterance recognition. Caller holds _infer_lock."""
        audio_sec = float(arr.size) / float(target_sr) if target_sr > 0 else 0.0
        t0 = time.perf_counter()
        res = rec.recognize(arr, beam=int(self._beam_size), fillers=bool(self._fillers))
        elapsed_ms = (time.perf_counter() - t0) * 1000.0
        tokens = getattr(res, "tokens", None)
        return ASRResult(
            text=str(getattr(res, "text", "") or ""),
            kana="",
            ctc="",
            frames=len(tokens) if tokens is not None else 0,
            audio_sec=round(audio_sec, 3),
            elapsed_ms=round(elapsed_ms, 2),
        )

    def recognize(self, samples: np.ndarray, sample_rate: int = 16000) -> ASRResult:
        arr = np.asarray(samples, dtype=np.float32).reshape(-1)
        if arr.size == 0:
            return ASRResult(text="", kana="")

        rec = self.ensure_loaded()
        target_sr = self._sample_rate
        if sample_rate != target_sr:
            arr = resample_mono_float32(arr, int(sample_rate), target_sr)

        with self._infer_lock:
            return self._decode_locked(rec, arr, target_sr)

    def recognize_if_idle(self, samples: np.ndarray, sample_rate: int = 16000) -> ASRResult | None:
        """Same non-blocking contract as the v1 engine's speculative path.

        Returns None without ever blocking when the recognizer is not
        loaded yet or another inference is in progress.
        """
        arr = np.asarray(samples, dtype=np.float32).reshape(-1)
        if arr.size == 0:
            return None
        if not self.is_loaded:
            return None
        if not self._infer_lock.acquire(blocking=False):
            return None
        try:
            with self._state_lock:
                rec = self._recognizer
            if rec is None:
                return None
            target_sr = self._sample_rate
            if sample_rate != target_sr:
                arr = resample_mono_float32(arr, int(sample_rate), target_sr)
            return self._decode_locked(rec, arr, target_sr)
        finally:
            self._infer_lock.release()

    def _reset_partial_locked(self, rec: Any) -> None:
        self._partial_stream = rec.stream(beam=int(self._beam_size), fillers=bool(self._fillers))
        self._partial_owner = rec
        self._partial_fed = np.zeros(0, dtype=np.float32)
        self._partial_text = ""

    def stream(self, samples: np.ndarray, sample_rate: int = 16000) -> ASRStreamResult:
        arr = np.asarray(samples, dtype=np.float32).reshape(-1)
        if arr.size == 0:
            return ASRStreamResult(ctc="")

        rec = self.ensure_loaded()
        target_sr = self._sample_rate
        if sample_rate != target_sr:
            arr = resample_mono_float32(arr, int(sample_rate), target_sr)

        audio_sec = float(arr.size) / float(target_sr) if target_sr > 0 else 0.0
        t0 = time.perf_counter()
        with self._infer_lock:
            fed = self._partial_fed
            extends = (
                self._partial_stream is not None
                and self._partial_owner is rec
                and fed is not None
                and arr.size >= fed.size
                and (fed.size == 0 or bool(np.array_equal(arr[: fed.size], fed)))
            )
            if not extends:
                self._reset_partial_locked(rec)
                fed = self._partial_fed
            tail = arr[fed.size :]
            for off in range(0, tail.size, _STREAM_BLOCK):
                texts = self._partial_stream.accept(tail[off : off + _STREAM_BLOCK])
                if texts:
                    self._partial_text = str(texts[-1])
            self._partial_fed = arr.copy()
            text = self._partial_text
        elapsed_ms = (time.perf_counter() - t0) * 1000.0
        return ASRStreamResult(
            ctc=text,
            kana="",
            frames=0,
            audio_sec=round(audio_sec, 3),
            elapsed_ms=round(elapsed_ms, 2),
        )

    def close(self) -> None:
        with self._infer_lock:
            with self._state_lock:
                self._recognizer = None
                self._loaded_model_dir = None
                self._partial_stream = None
                self._partial_owner = None
                self._partial_fed = None
                self._partial_text = ""
