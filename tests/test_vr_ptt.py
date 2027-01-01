from __future__ import annotations

import threading
import time
import unittest

from services.voice_changer import VoiceChangerService, VoiceChangerSettings
from services.vr_ptt import (
    BUTTON_IDS,
    VrPttMonitor,
    button_mask,
    normalize_vr_ptt_button,
    normalize_vr_ptt_controller,
    state_is_pressed,
)


# ----------------------------------------------------------------------
# Fake openvr module (same surface services.vr_ptt uses)
# ----------------------------------------------------------------------
class _FakeControllerState:
    def __init__(self, pressed_mask: int = 0) -> None:
        self.ulButtonPressed = pressed_mask


class _FakeVRSystem:
    """Tracked devices: index -> (device class, role, pressed mask)."""

    def __init__(self) -> None:
        self.devices: dict[int, tuple[int, int, int]] = {}

    def set_controller(self, idx: int, *, role: int, pressed_mask: int = 0) -> None:
        self.devices[idx] = (2, role, pressed_mask)  # class 2 = controller

    def getTrackedDeviceClass(self, idx: int) -> int:
        return self.devices.get(idx, (0, 0, 0))[0]

    def getControllerRoleForTrackedDeviceIndex(self, idx: int) -> int:
        return self.devices.get(idx, (0, 0, 0))[1]

    def getControllerState(self, idx: int):
        return (True, _FakeControllerState(self.devices.get(idx, (0, 0, 0))[2]))


class _FakeOpenVR:
    VRApplication_Background = 3
    TrackedDeviceClass_Controller = 2
    k_unMaxTrackedDeviceCount = 64

    def __init__(self, system: _FakeVRSystem | None = None, installed: bool = True) -> None:
        self._system = system
        self._installed = installed
        self.init_calls = 0
        self.shutdown_calls = 0

    def isRuntimeInstalled(self) -> bool:
        return self._installed

    def init(self, app_type: int):
        self.init_calls += 1
        if self._system is None:
            raise RuntimeError("SteamVR is not running")
        return self._system

    def shutdown(self) -> None:
        self.shutdown_calls += 1


def _wait_for(predicate, timeout: float = 3.0) -> bool:
    deadline = time.monotonic() + timeout
    while time.monotonic() < deadline:
        if predicate():
            return True
        time.sleep(0.005)
    return predicate()


class VrPttConfigTests(unittest.TestCase):
    def test_button_and_controller_normalization(self) -> None:
        self.assertEqual(normalize_vr_ptt_button("Grip"), "grip")
        self.assertEqual(normalize_vr_ptt_button("nonsense"), "trigger")
        self.assertEqual(normalize_vr_ptt_button(None), "trigger")
        self.assertEqual(normalize_vr_ptt_controller("LEFT"), "left")
        self.assertEqual(normalize_vr_ptt_controller("both"), "either")

    def test_button_mask_matches_openvr_ids(self) -> None:
        self.assertEqual(button_mask("trigger"), 1 << 33)
        self.assertEqual(button_mask("grip"), 1 << 2)
        self.assertTrue(state_is_pressed(1 << BUTTON_IDS["a"], button_mask("a")))
        self.assertFalse(state_is_pressed(1 << BUTTON_IDS["a"], button_mask("grip")))

    def test_settings_parse_vr_ptt_section(self) -> None:
        settings = VoiceChangerSettings.from_config(
            {"vr_ptt": {"enabled": True, "button": "grip", "controller": "left"}}
        )
        self.assertTrue(settings.vr_ptt_enabled)
        self.assertEqual(settings.vr_ptt_button, "grip")
        self.assertEqual(settings.vr_ptt_controller, "left")

    def test_settings_defaults_and_invalid_values(self) -> None:
        settings = VoiceChangerSettings.from_config({})
        self.assertFalse(settings.vr_ptt_enabled)
        self.assertEqual(settings.vr_ptt_button, "trigger")
        self.assertEqual(settings.vr_ptt_controller, "either")
        settings = VoiceChangerSettings.from_config(
            {"vr_ptt": {"enabled": True, "button": "bogus", "controller": "bogus"}}
        )
        self.assertEqual(settings.vr_ptt_button, "trigger")
        self.assertEqual(settings.vr_ptt_controller, "either")


class VrPttMonitorTests(unittest.TestCase):
    def _make_monitor(self, fake: _FakeOpenVR, events: list, logs: list, **kwargs) -> VrPttMonitor:
        kwargs.setdefault("poll_sec", 0.005)
        kwargs.setdefault("detect_retry_sec", 0.05)
        return VrPttMonitor(
            on_pressed=events.append,
            on_log=logs.append,
            openvr_module=fake,
            **kwargs,
        )

    def test_quiet_when_runtime_absent(self) -> None:
        fake = _FakeOpenVR(system=None, installed=False)
        events: list = []
        logs: list = []
        monitor = self._make_monitor(fake, events, logs)
        monitor.start()
        try:
            time.sleep(0.6)
            self.assertEqual(events, [])
            # At most one "not detected" line, and no init attempts spam.
            self.assertLessEqual(len(logs), 1)
            self.assertEqual(fake.init_calls, 0)
        finally:
            monitor.stop()
        self.assertEqual(events, [])

    def test_quiet_when_runtime_installed_but_not_running(self) -> None:
        fake = _FakeOpenVR(system=None, installed=True)
        events: list = []
        logs: list = []
        monitor = self._make_monitor(fake, events, logs)
        monitor.start()
        try:
            time.sleep(0.6)
            self.assertEqual(events, [])
            self.assertEqual(logs, [])  # init failures stay silent
        finally:
            monitor.stop()

    def test_gate_edges_from_controller_state(self) -> None:
        system = _FakeVRSystem()
        system.set_controller(1, role=2)  # right hand, nothing pressed
        fake = _FakeOpenVR(system=system)
        events: list = []
        logs: list = []
        monitor = self._make_monitor(fake, events, logs, button="trigger", controller="either")
        monitor.start()
        try:
            self.assertTrue(_wait_for(lambda: monitor.connected))
            self.assertEqual(events, [])
            system.set_controller(1, role=2, pressed_mask=button_mask("trigger"))
            self.assertTrue(_wait_for(lambda: events == [True]))
            system.set_controller(1, role=2, pressed_mask=0)
            self.assertTrue(_wait_for(lambda: events == [True, False]))
            gate_logs = [line for line in logs if "gate open" in line or "gate close" in line]
            self.assertEqual(len(gate_logs), 2)
            self.assertIn("source=vr_ptt", gate_logs[0])
        finally:
            monitor.stop()
        self.assertEqual(events, [True, False])  # stop() must not add edges

    def test_controller_role_filter(self) -> None:
        system = _FakeVRSystem()
        system.set_controller(1, role=2, pressed_mask=button_mask("grip"))  # right hand pressed
        system.set_controller(2, role=1)  # left hand idle
        fake = _FakeOpenVR(system=system)
        events: list = []
        logs: list = []
        monitor = self._make_monitor(fake, events, logs, button="grip", controller="left")
        monitor.start()
        try:
            self.assertTrue(_wait_for(lambda: monitor.connected))
            time.sleep(0.3)
            self.assertEqual(events, [])  # right-hand press must not open a left-only gate
            system.set_controller(2, role=1, pressed_mask=button_mask("grip"))
            self.assertTrue(_wait_for(lambda: events == [True]))
        finally:
            monitor.stop()

    def test_stop_forces_release_while_held(self) -> None:
        system = _FakeVRSystem()
        system.set_controller(1, role=1, pressed_mask=button_mask("trigger"))
        fake = _FakeOpenVR(system=system)
        events: list = []
        logs: list = []
        monitor = self._make_monitor(fake, events, logs)
        monitor.start()
        self.assertTrue(_wait_for(lambda: events == [True]))
        monitor.stop()
        self.assertEqual(events, [True, False])
        self.assertGreaterEqual(fake.shutdown_calls, 1)


# ----------------------------------------------------------------------
# Service gate integration (stub capture + stub ASR engine)
# ----------------------------------------------------------------------
class _StubCapture:
    def __init__(self, **kwargs) -> None:
        self.kwargs = kwargs
        self.started = False

    def start(self) -> None:
        self.started = True

    def stop(self) -> None:
        self.started = False


class _StubEngine:
    def ensure_loaded(self) -> None:
        pass

    def health_check(self) -> bool:
        return True

    def close(self) -> None:
        pass


class VrPttServiceGateTests(unittest.TestCase):
    def test_vr_source_ors_into_the_ptt_gate(self) -> None:
        import services.voice_changer as vc_module

        original_capture = vc_module.MicrophoneCapture
        vc_module.MicrophoneCapture = _StubCapture  # type: ignore[misc]
        try:
            ptt_events: list[bool] = []
            settings = VoiceChangerSettings.from_config(
                {"asr": {"mode": "ptt"}, "vr_ptt": {"enabled": False}}
            )
            service = VoiceChangerService(
                settings,
                asr_engine=_StubEngine(),  # type: ignore[arg-type]
                on_ptt_active=ptt_events.append,
            )
            service.start()
            try:
                service.set_vr_ptt(True)
                self.assertEqual(ptt_events, [True])
                service.set_manual_ptt(True)
                service.set_vr_ptt(False)
                self.assertEqual(ptt_events, [True])  # manual source still holds the gate
                service.set_manual_ptt(False)
                self.assertEqual(ptt_events, [True, False])
                # Keyboard hotkey source still works alongside the VR source.
                service.set_ui_hotkey_ptt(True)
                self.assertEqual(ptt_events, [True, False, True])
                service.set_ui_hotkey_ptt(False)
                self.assertEqual(ptt_events, [True, False, True, False])
            finally:
                service.stop()
        finally:
            vc_module.MicrophoneCapture = original_capture  # type: ignore[misc]


if __name__ == "__main__":
    unittest.main()
