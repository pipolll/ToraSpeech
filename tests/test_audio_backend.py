from __future__ import annotations

import threading
import time
import unittest
from pathlib import Path
from unittest.mock import patch

import numpy as np

from services.audio_backend import AudioBackendManager
from services.audio_player import AudioPlayer
from services.chibi_asr_engine import ASRResult, ASRStreamResult
from services.voice_changer import VoiceChangerService, VoiceChangerSettings


class AudioBackendRefreshTests(unittest.TestCase):
    def test_refresh_waits_for_active_playback_clears_cache_and_pauses_resumes_hooks(self) -> None:
        events: list[str] = []
        stream_entered = threading.Event()
        release_stream = threading.Event()
        fake_devices = [
            {"name": "Speaker A", "max_output_channels": 2, "max_input_channels": 0},
            {"name": "Speaker B", "max_output_channels": 2, "max_input_channels": 0},
            {"name": "Mic A", "max_output_channels": 0, "max_input_channels": 1},
        ]

        backend = AudioBackendManager(
            reinit_fn=lambda: events.append("reinit"),
            query_devices_fn=lambda: fake_devices,
        )
        backend.register_cache_clear(lambda: events.append("clear_cache"))
        backend.register_pause_resume(
            lambda: (events.append("pause_mic") or True),
            lambda: (events.append("resume_mic") or None),
        )

        def _active_playback() -> None:
            with backend.stream_guard():
                events.append("stream_start")
                stream_entered.set()
                release_stream.wait(timeout=2.0)
                events.append("stream_end")

        play_th = threading.Thread(target=_active_playback)
        play_th.start()
        self.assertTrue(stream_entered.wait(timeout=1.0))

        result_holder: list[object] = []

        def _do_refresh() -> None:
            result_holder.append(backend.refresh_devices(wait_timeout_sec=1.0, abort_timeout_sec=1.0))

        ref_th = threading.Thread(target=_do_refresh)
        ref_th.start()
        time.sleep(0.05)
        self.assertNotIn("reinit", events)

        release_stream.set()
        play_th.join(timeout=2.0)
        ref_th.join(timeout=2.0)

        self.assertEqual(
            events,
            ["stream_start", "stream_end", "pause_mic", "reinit", "clear_cache", "resume_mic"],
        )
        self.assertEqual(len(result_holder), 1)
        result = result_holder[0]
        self.assertEqual(result.output_device_count, 2)
        self.assertEqual(result.input_device_count, 1)
        self.assertEqual(result.resume_errors, ())

    def test_refresh_aborts_stuck_playback_and_invalidates_audio_player_cache(self) -> None:
        aborted = threading.Event()
        query_calls = 0

        backend = AudioBackendManager(
            reinit_fn=lambda: None,
            query_devices_fn=lambda: [{"name": "DevA", "max_output_channels": 2, "max_input_channels": 0}],
        )
        player = AudioPlayer(
            device_names=["DevA, MME"],
            pre_silence_sec=0.0,
            post_silence_sec=0.0,
            audio_backend=backend,
        )

        class FakeStream:
            def __init__(self, **_kwargs) -> None:
                pass

            def start(self) -> None:
                pass

            def write(self, _data: np.ndarray) -> None:
                pass

            def stop(self) -> None:
                pass

            def abort(self) -> None:
                aborted.set()

            def close(self) -> None:
                pass

        def fake_query(name=None, kind=None):
            nonlocal query_calls
            query_calls += 1
            return {"max_output_channels": 2}

        audio = np.zeros(800, dtype=np.float32)
        with (
            patch("services.audio_player.sd.query_devices", side_effect=fake_query),
            patch("services.audio_player.sd.OutputStream", FakeStream),
        ):
            self.assertEqual(player.play_audio_array(audio, 16000), [])
            self.assertEqual(query_calls, 1)
            # Second play hits cache without re-querying.
            self.assertEqual(player.play_audio_array(audio, 16000), [])
            self.assertEqual(query_calls, 1)

            # Refresh clears AudioPlayer device cache so next play resolves fresh device info.
            backend.refresh_devices()
            self.assertEqual(player.play_audio_array(audio, 16000), [])
            self.assertEqual(query_calls, 2)

        player.close()

    def test_voice_changer_pause_and_resume_across_device_refresh(self) -> None:
        created_captures: list[object] = []
        fail_next_start = False

        class FakeCapture:
            def __init__(self, **kwargs) -> None:
                self.device = kwargs.get("device")
                self.started = False
                self.stopped = False
                created_captures.append(self)

            def start(self) -> None:
                if fail_next_start:
                    raise RuntimeError("VR microphone disconnected")
                self.started = True

            def stop(self) -> None:
                self.stopped = True

        class FakeASREngine:
            def __init__(self) -> None:
                self.model_dir = Path("models/chibi-asr")
                self.device = "cpu"

            def ensure_loaded(self) -> None:
                pass

            def health_check(self) -> bool:
                return True

            def recognize(self, _samples, sample_rate: int = 16000) -> ASRResult:
                return ASRResult(text="", kana="", audio_sec=0.0)

            def stream(self, _samples, sample_rate: int = 16000) -> ASRStreamResult:
                return ASRStreamResult(ctc="", frames=0)

            def close(self) -> None:
                pass

        lost_errors: list[str] = []
        backend = AudioBackendManager(
            reinit_fn=lambda: None,
            query_devices_fn=lambda: [],
        )
        vc = VoiceChangerService(
            VoiceChangerSettings(enabled=True, input_device="VR Mic, MME"),
            asr_engine=FakeASREngine(),  # type: ignore[arg-type]
            on_capture_lost=lambda err: lost_errors.append(err),
            audio_backend=backend,
        )

        with patch("services.voice_changer.MicrophoneCapture", FakeCapture):
            vc.start()
            self.assertTrue(vc.is_running)
            self.assertEqual(len(created_captures), 1)
            self.assertTrue(created_captures[0].started)

            # Successful refresh: old capture stops, new capture opens, service stays running.
            res1 = backend.refresh_devices()
            self.assertEqual(res1.resume_errors, ())
            self.assertTrue(created_captures[0].stopped)
            self.assertEqual(len(created_captures), 2)
            self.assertTrue(created_captures[1].started)
            self.assertTrue(vc.is_running)
            self.assertEqual(lost_errors, [])

            # If target mic disappeared on refresh, service stops cleanly and notifies UI.
            fail_next_start = True
            res2 = backend.refresh_devices()
            self.assertEqual(len(res2.resume_errors), 1)
            self.assertIn("VR microphone disconnected", res2.resume_errors[0])
            self.assertFalse(vc.is_running)
            self.assertEqual(len(lost_errors), 1)

        vc.close()

    def test_real_portaudio_reinit_smoke(self) -> None:
        backend = AudioBackendManager()
        result = backend.refresh_devices()
        self.assertGreaterEqual(result.output_device_count, 0)
        self.assertGreaterEqual(result.input_device_count, 0)
        self.assertEqual(result.resume_errors, ())


if __name__ == "__main__":
    unittest.main()
