"""Global PTT hotkey listener for the Web UI host (Windows, stdlib only).

The wx desktop app already has a global PTT key, but it lives inside
``VoiceChangerService`` with a fixed 17-entry name map (config
``asr.ptt_key``, default ``"LeftCtrl"``, polled via ``GetAsyncKeyState``)
and cannot express modifier combos or arbitrary keys. The Web host adds
its own, freely configurable binding on top:

- one listener thread polls ``GetAsyncKeyState`` for the configured
  spec, so it works no matter which window has focus (Discord, a game,
  or no browser at all);
- the spec is a string like ``"Muhenkan"``, ``"XButton1"``,
  ``"RightCtrl"`` or ``"Ctrl+F13"`` (modifiers: Ctrl / Alt / Shift /
  Win, each also in Left/Right variants; main key: letters, digits,
  F1-F24, named keys, OEM punctuation, numpad, and the mouse buttons
  XButton1 / XButton2 / MiddleMouse);
- press/release edges are reported to the host, which feeds them into
  the exact same path as the on-screen PTT button
  (``host.set_ptt`` -> ``VoiceChangerService.set_manual_ptt``);
- a capture mode records the next physically pressed key/combo/mouse
  button; while capturing, PTT firing is suspended so the captured
  keypress can never start a recording itself;
- because the state is *polled* (not hooked), a release that happens
  while another window is focused is still seen on the next poll —
  the PTT can never stick on. ``stop()`` also forces a release.

Config: ``ptt.hotkey`` in app_settings.json; default ``"Muhenkan"``
(the user's keyboard has a 無変換 key and the mouse has no side
buttons, so XButton1 — though fully supported — is not the default).
"""
from __future__ import annotations

import ctypes
import sys
import threading
import time
from dataclasses import dataclass
from typing import Callable

DEFAULT_HOTKEY_SPEC = "Muhenkan"

# ----------------------------------------------------------------------
# Virtual-Key tables
# ----------------------------------------------------------------------
_MODIFIER_VKS: dict[str, int] = {
    "Ctrl": 0x11,
    "LeftCtrl": 0xA2,
    "RightCtrl": 0xA3,
    "Alt": 0x12,
    "LeftAlt": 0xA4,
    "RightAlt": 0xA5,
    "Shift": 0x10,
    "LeftShift": 0xA0,
    "RightShift": 0xA1,
    "LeftWin": 0x5B,
    "RightWin": 0x5C,
}
# Canonical modifier order in composed specs.
_MODIFIER_ORDER = [
    "LeftCtrl", "RightCtrl", "Ctrl",
    "LeftAlt", "RightAlt", "Alt",
    "LeftShift", "RightShift", "Shift",
    "LeftWin", "RightWin",
]
# Modifier families for capture-time composition: most specific first.
_MODIFIER_FAMILIES: list[tuple[int, ...]] = [
    (0xA2, 0xA3, 0x11),   # Ctrl: Left, Right, generic
    (0xA4, 0xA5, 0x12),   # Alt
    (0xA0, 0xA1, 0x10),   # Shift
    (0x5B, 0x5C),         # Win
]
_ALL_MODIFIER_VKS = frozenset(_MODIFIER_VKS.values())

_MAIN_KEY_VKS: dict[str, int] = {
    "Muhenkan": 0x1D,     # VK_NONCONVERT (無変換)
    "Henkan": 0x1C,       # VK_CONVERT (変換)
    "Kana": 0x15,         # VK_KANA (かな)
    "Space": 0x20,
    "Tab": 0x09,
    "Enter": 0x0D,
    "Backspace": 0x08,
    "CapsLock": 0x14,
    "NumLock": 0x90,
    "ScrollLock": 0x91,
    "Pause": 0x13,
    "Insert": 0x2D,
    "Delete": 0x2E,
    "Home": 0x24,
    "End": 0x23,
    "PageUp": 0x21,
    "PageDown": 0x22,
    "Up": 0x26,
    "Down": 0x28,
    "Left": 0x25,
    "Right": 0x27,
    # Mouse buttons (polled via GetAsyncKeyState like keys).
    "XButton1": 0x05,     # VK_XBUTTON1 (wx map calls this "Mouse4")
    "XButton2": 0x06,     # VK_XBUTTON2 (wx: "Mouse5")
    "MiddleMouse": 0x04,  # VK_MBUTTON  (wx: "MiddleMouse")
    # OEM punctuation (names follow the usual VK_OEM_* naming).
    "OemColon": 0xBA,
    "OemPlus": 0xBB,
    "OemComma": 0xBC,
    "OemMinus": 0xBD,
    "OemPeriod": 0xBE,
    "OemQuestion": 0xBF,
    "OemAtmark": 0xC0,
    "OemOpenBracket": 0xDB,
    "OemPipe": 0xDC,
    "OemCloseBracket": 0xDD,
    "OemQuotes": 0xDE,
    "OemBackslash": 0xE2,
}
for _i in range(26):  # A-Z
    _MAIN_KEY_VKS[chr(ord("A") + _i)] = 0x41 + _i
for _i in range(10):  # 0-9
    _MAIN_KEY_VKS[str(_i)] = 0x30 + _i
for _i in range(1, 25):  # F1-F24
    _MAIN_KEY_VKS[f"F{_i}"] = 0x70 + (_i - 1)
for _i in range(10):  # numpad digits
    _MAIN_KEY_VKS[f"Num{_i}"] = 0x60 + _i
_MAIN_KEY_VKS.update({
    "NumMultiply": 0x6A,
    "NumAdd": 0x6B,
    "NumSubtract": 0x6D,
    "NumDecimal": 0x6E,
    "NumDivide": 0x6F,
})

# Spelling aliases accepted on input (canonical name wins in specs).
_ALIASES = {
    "Mouse4": "XButton1",   # wx PTT_KEY_VK_MAP naming
    "Mouse5": "XButton2",
    "Mouse3": "MiddleMouse",
    "Win": "LeftWin",
    "Esc": "Escape",
}

_VK_TO_NAME: dict[int, str] = {}
for _name, _vk in list(_MAIN_KEY_VKS.items()) + list(_MODIFIER_VKS.items()):
    _VK_TO_NAME.setdefault(_vk, _name)

_NAME_LOOKUP: dict[str, str] = {}
for _name in list(_MAIN_KEY_VKS) + list(_MODIFIER_VKS):
    _NAME_LOOKUP[_name.lower()] = _name
for _alias, _target in _ALIASES.items():
    _NAME_LOOKUP[_alias.lower()] = _target

# Keys whose presses are ordinary text entry: when the Web page reports
# a focused text field, a *plain* (modifier-less) binding on one of
# these must not fire PTT from typing (see GlobalHotkeyListener).
_TEXT_ENTRY_VKS = frozenset(
    [vk for name, vk in _MAIN_KEY_VKS.items()
     if len(name) == 1 or name.startswith("Oem") or name.startswith("Num")]
    + [0x20, 0x09, 0x0D, 0x08]  # Space, Tab, Enter, Backspace
)

_VK_ESCAPE = 0x1B
_VK_LBUTTON = 0x01
_VK_RBUTTON = 0x02
# VKs scanned while capturing. Left/right mouse buttons are excluded as
# main-key candidates: they operate the UI itself (the capture button's
# own click must never become the binding).
_CAPTURE_SCAN_VKS = frozenset(
    set(_MAIN_KEY_VKS.values()) | set(_ALL_MODIFIER_VKS) | {_VK_ESCAPE}
) - {_VK_LBUTTON, _VK_RBUTTON}


@dataclass(frozen=True)
class HotkeyBinding:
    spec: str                          # canonical spec string
    main_vk: int
    main_name: str
    modifier_vks: tuple[int, ...] = ()
    modifier_names: tuple[str, ...] = ()

    @property
    def is_plain_text_key(self) -> bool:
        """True for a modifier-less binding on a text-entry key."""
        return not self.modifier_vks and self.main_vk in _TEXT_ENTRY_VKS


def _resolve_name(raw: str) -> str | None:
    return _NAME_LOOKUP.get(raw.strip().lower())


def parse_hotkey_spec(spec: Any) -> HotkeyBinding | None:
    """Parse a spec string ("Ctrl+F13", "Muhenkan", "LeftCtrl", ...).

    Returns None for anything unparseable. A lone modifier name is a
    valid binding (the modifier itself is the PTT key, like the wx
    app's LeftCtrl); a modifier in the main position combined with
    other modifiers is rejected.
    """
    if not isinstance(spec, str):
        return None
    parts = [p.strip() for p in spec.split("+")]
    if not parts or any(not p for p in parts):
        return None
    names = [_resolve_name(p) for p in parts]
    if any(n is None for n in names):
        return None
    main_name = names[-1]
    mod_names = names[:-1]
    if any(m not in _MODIFIER_VKS for m in mod_names):
        return None
    if main_name in _MODIFIER_VKS:
        if mod_names:
            return None
        main_vk = _MODIFIER_VKS[main_name]
        return HotkeyBinding(spec=main_name, main_vk=main_vk, main_name=main_name)
    if main_name not in _MAIN_KEY_VKS:
        return None
    ordered_mods = sorted(
        set(mod_names), key=lambda n: _MODIFIER_ORDER.index(n)
    )
    canonical = "+".join(ordered_mods + [main_name])
    return HotkeyBinding(
        spec=canonical,
        main_vk=_MAIN_KEY_VKS[main_name],
        main_name=main_name,
        modifier_vks=tuple(_MODIFIER_VKS[m] for m in ordered_mods),
        modifier_names=tuple(ordered_mods),
    )


# ----------------------------------------------------------------------
# Polling primitives
# ----------------------------------------------------------------------
_USER32 = None
if sys.platform == "win32":
    _USER32 = ctypes.windll.user32  # noqa: F811
    _USER32.GetAsyncKeyState.argtypes = [ctypes.c_int]
    _USER32.GetAsyncKeyState.restype = ctypes.c_short


def _is_down(vk: int) -> bool:
    if _USER32 is None:
        return False
    return int(_USER32.GetAsyncKeyState(int(vk))) < 0


class GlobalHotkeyListener:
    """Polls the configured global PTT binding and reports edges.

    Callbacks:
    - ``on_ptt(pressed)``: combo press/release edges (suppressed while
      capturing, and while ``is_suppressed()`` reports the typing guard
      for a plain text-key binding).
    - ``on_capture(spec_or_none)``: a capture finished with a spec, or
      was cancelled (Escape / timeout) with None.
    """

    POLL_SEC = 0.01
    CAPTURE_TIMEOUT_SEC = 30.0

    def __init__(
        self,
        on_ptt: Callable[[bool], None],
        on_capture: Callable[[str | None], None],
        is_suppressed: Callable[[], bool] | None = None,
    ) -> None:
        self._on_ptt = on_ptt
        self._on_capture = on_capture
        self._is_suppressed = is_suppressed or (lambda: False)
        self._lock = threading.Lock()
        binding = parse_hotkey_spec(DEFAULT_HOTKEY_SPEC)
        assert binding is not None  # the built-in default always parses
        self._binding: HotkeyBinding = binding
        self._pressed = False
        self._capturing = False
        self._capture_deadline = 0.0
        self._capture_prev: set[int] = set()
        self._capture_mod_candidate: int | None = None
        self._stop = threading.Event()
        self._thread: threading.Thread | None = None

    # -- state ---------------------------------------------------------
    @property
    def available(self) -> bool:
        return _USER32 is not None

    @property
    def binding_spec(self) -> str:
        with self._lock:
            return self._binding.spec

    @property
    def pressed(self) -> bool:
        return self._pressed

    @property
    def capturing(self) -> bool:
        return self._capturing

    def set_binding(self, spec: str) -> bool:
        binding = parse_hotkey_spec(spec)
        if binding is None:
            return False
        with self._lock:
            self._binding = binding
        return True

    # -- capture ---------------------------------------------------------
    def start_capture(self) -> None:
        """Arm capture: the next fresh key/combo/mouse press is recorded.

        PTT firing is suspended for the whole capture. Keys already held
        down at arm time are ignored until released and pressed again.
        """
        with self._lock:
            self._capturing = True
            self._capture_deadline = time.monotonic() + self.CAPTURE_TIMEOUT_SEC
            self._capture_prev = {vk for vk in _CAPTURE_SCAN_VKS if _is_down(vk)}
            self._capture_mod_candidate = None

    def cancel_capture(self) -> None:
        """Abort capture silently (the caller already knows)."""
        with self._lock:
            self._capturing = False
            self._capture_mod_candidate = None

    # -- lifecycle -------------------------------------------------------
    def start(self) -> None:
        if not self.available or self._thread is not None:
            return
        self._stop.clear()
        self._thread = threading.Thread(
            target=self._loop, name="webui-ptt-hotkey", daemon=True
        )
        self._thread.start()

    def stop(self) -> None:
        """Stop polling; a held PTT is released so it can never stick."""
        self._stop.set()
        thread = self._thread
        self._thread = None
        if thread is not None:
            thread.join(timeout=1.0)
        with self._lock:
            self._capturing = False
        if self._pressed:
            self._pressed = False
            self._on_ptt(False)

    # -- poll loop ---------------------------------------------------------
    def _loop(self) -> None:
        while not self._stop.is_set():
            try:
                if self._capturing:
                    self._poll_capture()
                else:
                    self._poll_ptt()
            except Exception:  # noqa: BLE001 - a bad poll must not kill the listener
                pass
            time.sleep(self.POLL_SEC)

    def _poll_ptt(self) -> None:
        with self._lock:
            binding = self._binding
        active = _is_down(binding.main_vk) and all(
            _is_down(vk) for vk in binding.modifier_vks
        )
        if active and binding.is_plain_text_key and self._is_suppressed():
            active = False
        if active != self._pressed:
            self._pressed = active
            self._on_ptt(active)

    def _poll_capture(self) -> None:
        if time.monotonic() > self._capture_deadline:
            self._finish_capture(None)
            return
        down_now = {vk for vk in _CAPTURE_SCAN_VKS if _is_down(vk)}
        with self._lock:
            prev = self._capture_prev
            self._capture_prev = down_now
        fresh = down_now - prev
        if _VK_ESCAPE in fresh:
            self._finish_capture(None)
            return
        # A fresh non-modifier key (or mouse button) completes the
        # capture, combined with whatever modifiers are currently held.
        for vk in sorted(fresh):
            if vk in _ALL_MODIFIER_VKS:
                if self._capture_mod_candidate is None:
                    self._capture_mod_candidate = vk
                continue
            name = _VK_TO_NAME.get(vk)
            if name is None:
                continue
            mods = self._held_modifier_names(down_now)
            self._finish_capture("+".join(mods + [name]))
            return
        # A modifier pressed alone and released again, with no main key
        # in between, is itself the captured key (e.g. LeftCtrl).
        candidate = self._capture_mod_candidate
        if candidate is not None and candidate not in down_now:
            name = _VK_TO_NAME.get(candidate)
            self._capture_mod_candidate = None
            if name is not None:
                self._finish_capture(name)

    @staticmethod
    def _held_modifier_names(down_now: set[int]) -> list[str]:
        names: list[str] = []
        for family in _MODIFIER_FAMILIES:
            for vk in family:
                if vk in down_now:
                    name = _VK_TO_NAME.get(vk)
                    if name is not None:
                        names.append(name)
                    break
        order = {name: i for i, name in enumerate(_MODIFIER_ORDER)}
        names.sort(key=lambda n: order.get(n, 99))
        return names

    def _finish_capture(self, spec: str | None) -> None:
        with self._lock:
            self._capturing = False
            self._capture_mod_candidate = None
        if spec is not None:
            binding = parse_hotkey_spec(spec)
            spec = binding.spec if binding is not None else None
        self._on_capture(spec)
