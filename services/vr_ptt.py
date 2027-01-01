"""SteamVR controller push-to-talk monitor (fork addition).

Polls SteamVR controller state through the ``openvr`` (pyopenvr)
package and reports hold-to-talk edges to a callback. The host wires
that callback into ``VoiceChangerService.set_vr_ptt`` — the same
OR-gate fed by the on-screen PTT button, the service's own
``asr.ptt_key`` polling and the Web UI hotkey (``ptt.hotkey``) — so a
VR controller button can open the microphone gate without touching a
keyboard. The gate itself only takes effect while ``asr.mode`` is
``"ptt"``, exactly like the other PTT sources.

Design notes:

- The monitor exists only when the service runs with
  ``vr_ptt.enabled`` true (config section ``vr_ptt``; default false).
- OpenVR is initialised as a *background* application
  (``VRApplication_Background``): it never renders, never takes focus,
  and coexists with the game / VRChat and with the ToraSpeech VR
  overlay (which is a separate overlay application).
- When SteamVR is not running, detection retries on a slow timer and
  logs at most one line per state change — no error spam. If SteamVR
  exits mid-session, the gate is force-released and detection resumes,
  so the PTT can never stick on.
- ``openvr`` is imported lazily, and a module can be injected
  (``openvr_module=``) so the polling/gate logic is testable without a
  SteamVR runtime (see ``tests/test_vr_ptt.py``).

Config (``config/app_settings.json``)::

    "vr_ptt": {
      "enabled": false,       // opt-in
      "button": "trigger",    // trigger | grip | menu | a | touchpad | stick
      "controller": "either"  // left | right | either
    }
"""
from __future__ import annotations

import threading
from typing import Any, Callable

# OpenVR EVRButtonId values (openvr.h). A button's bit in
# VRControllerState_t.ulButtonPressed is ``1 << id``.
BUTTON_IDS: dict[str, int] = {
    "trigger": 33,   # k_EButton_SteamVR_Trigger
    "grip": 2,       # k_EButton_Grip
    "menu": 1,       # k_EButton_ApplicationMenu
    "a": 7,          # k_EButton_A (face button)
    "touchpad": 32,  # k_EButton_SteamVR_Touchpad
    "stick": 34,     # k_EButton_Axis2 (thumbstick click on most SteamVR bindings)
}
DEFAULT_BUTTON = "trigger"
CONTROLLER_CHOICES = ("left", "right", "either")
DEFAULT_CONTROLLER = "either"

# ETrackedControllerRole values (openvr.h): LeftHand = 1, RightHand = 2.
_ROLE_IDS = {"left": 1, "right": 2}
# ETrackedDeviceClass value for controllers.
_TRACKED_DEVICE_CLASS_CONTROLLER = 2
_MAX_TRACKED_DEVICES_FALLBACK = 64


def normalize_vr_ptt_button(value: Any) -> str:
    name = str(value or "").strip().lower()
    return name if name in BUTTON_IDS else DEFAULT_BUTTON


def normalize_vr_ptt_controller(value: Any) -> str:
    name = str(value or "").strip().lower()
    return name if name in CONTROLLER_CHOICES else DEFAULT_CONTROLLER


def button_mask(button: str) -> int:
    return 1 << BUTTON_IDS[normalize_vr_ptt_button(button)]


def state_is_pressed(ul_button_pressed: int, mask: int) -> bool:
    return bool(int(ul_button_pressed) & int(mask))


class VrPttMonitor:
    """Background thread that mirrors a SteamVR controller button
    into ``on_pressed(bool)`` edges.

    Callbacks:
    - ``on_pressed(pressed)``: fired on hold/release edges only.
    - ``on_log(message)``: one line per state change (SteamVR
      connected / lost, gate open / close). Never fires per poll.
    """

    POLL_SEC = 0.02
    DETECT_RETRY_SEC = 5.0

    def __init__(
        self,
        *,
        button: str = DEFAULT_BUTTON,
        controller: str = DEFAULT_CONTROLLER,
        on_pressed: Callable[[bool], None],
        on_log: Callable[[str], None] | None = None,
        openvr_module: Any | None = None,
        poll_sec: float = POLL_SEC,
        detect_retry_sec: float = DETECT_RETRY_SEC,
    ) -> None:
        self._button = normalize_vr_ptt_button(button)
        self._controller = normalize_vr_ptt_controller(controller)
        self._mask = button_mask(self._button)
        self._on_pressed = on_pressed
        self._on_log = on_log
        self._injected_module = openvr_module
        self._poll_sec = max(0.005, float(poll_sec))
        self._detect_retry_sec = max(0.05, float(detect_retry_sec))

        self._ovr: Any | None = None
        self._vrsystem: Any | None = None
        self._pressed = False
        self._announced_waiting = False
        self._stop = threading.Event()
        self._thread: threading.Thread | None = None

    # -- introspection -------------------------------------------------
    @property
    def button(self) -> str:
        return self._button

    @property
    def controller(self) -> str:
        return self._controller

    @property
    def pressed(self) -> bool:
        return self._pressed

    @property
    def connected(self) -> bool:
        return self._vrsystem is not None

    # -- lifecycle -------------------------------------------------------
    def start(self) -> None:
        if self._thread is not None:
            return
        self._stop.clear()
        self._thread = threading.Thread(
            target=self._run, name="vr-ptt-monitor", daemon=True
        )
        self._thread.start()

    def stop(self) -> None:
        """Stop polling and force-release the gate (never sticks on)."""
        self._stop.set()
        thread = self._thread
        self._thread = None
        if thread is not None and thread is not threading.current_thread():
            thread.join(timeout=2.0)
        self._shutdown_openvr()
        self._set_pressed(False)

    # -- main loop ---------------------------------------------------------
    def _run(self) -> None:
        ovr = self._load_openvr()
        if ovr is None:
            self._log(
                "[vr_ptt] openvr package is not available; VR PTT is disabled "
                "(install the 'openvr' package to use it)"
            )
            return
        self._ovr = ovr
        while not self._stop.is_set():
            if self._vrsystem is None:
                if not self._try_connect(ovr):
                    self._stop.wait(self._detect_retry_sec)
                    continue
            try:
                pressed = self._poll_pressed(ovr)
            except Exception:  # noqa: BLE001 - runtime went away mid-poll
                self._log(
                    "[vr_ptt] SteamVR connection lost; releasing the gate "
                    "and resuming detection"
                )
                self._set_pressed(False)
                self._shutdown_openvr()
                continue
            self._set_pressed(pressed)
            self._stop.wait(self._poll_sec)

    def _load_openvr(self) -> Any | None:
        if self._injected_module is not None:
            return self._injected_module
        try:
            import openvr
        except Exception:  # noqa: BLE001
            return None
        return openvr

    def _try_connect(self, ovr: Any) -> bool:
        try:
            installed = bool(ovr.isRuntimeInstalled())
        except Exception:  # noqa: BLE001
            installed = False
        if not installed:
            if not self._announced_waiting:
                self._announced_waiting = True
                self._log(
                    "[vr_ptt] SteamVR runtime not detected; VR PTT will "
                    "start automatically when SteamVR launches"
                )
            return False
        try:
            system = ovr.init(ovr.VRApplication_Background)
            if system is None and hasattr(ovr, "VRSystem"):
                system = ovr.VRSystem()
        except Exception:  # noqa: BLE001 - installed but not running: stay quiet
            return False
        if system is None:
            return False
        self._vrsystem = system
        self._announced_waiting = False
        self._log(
            f"[vr_ptt] SteamVR connected; polling controller={self._controller} "
            f"button={self._button} (source=vr_ptt)"
        )
        return True

    def _poll_pressed(self, ovr: Any) -> bool:
        vrsystem = self._vrsystem
        if vrsystem is None:
            return False
        max_devices = int(getattr(ovr, "k_unMaxTrackedDeviceCount", _MAX_TRACKED_DEVICES_FALLBACK))
        wanted_role = _ROLE_IDS.get(self._controller)  # None = either hand
        for idx in range(max_devices):
            if int(vrsystem.getTrackedDeviceClass(idx)) != _TRACKED_DEVICE_CLASS_CONTROLLER:
                continue
            if wanted_role is not None:
                if int(vrsystem.getControllerRoleForTrackedDeviceIndex(idx)) != wanted_role:
                    continue
            result = vrsystem.getControllerState(idx)
            state = result[1] if isinstance(result, tuple) else result
            if state is None:
                continue
            if state_is_pressed(getattr(state, "ulButtonPressed", 0), self._mask):
                return True
        return False

    # -- helpers ---------------------------------------------------------
    def _set_pressed(self, pressed: bool) -> None:
        pressed = bool(pressed)
        if pressed == self._pressed:
            return
        self._pressed = pressed
        self._log(
            f"[vr_ptt] gate {'open' if pressed else 'close'} "
            f"(source=vr_ptt, button={self._button}, controller={self._controller})"
        )
        try:
            self._on_pressed(pressed)
        except Exception:  # noqa: BLE001 - a bad consumer must not kill the monitor
            pass

    def _shutdown_openvr(self) -> None:
        if self._vrsystem is not None and self._ovr is not None:
            try:
                self._ovr.shutdown()
            except Exception:  # noqa: BLE001
                pass
        self._vrsystem = None

    def _log(self, message: str) -> None:
        if self._on_log is not None and message:
            try:
                self._on_log(message)
            except Exception:  # noqa: BLE001
                pass
