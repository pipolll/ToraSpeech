"""Plain, tidy UI theme for the ToraSpeech main window (Phase 10).

Applies a restrained, DADS-inspired look to the existing wx layout
without changing the layout structure, the controls, or any behaviour:

- Japanese UI font (Noto Sans JP, falling back to Yu Gothic UI, then
  Meiryo UI) at 12 pt (about 16 px) for body text, per the DADS
  guideline of body text at 16 px or larger.
- Section (wx.StaticBox) labels in bold for heading emphasis.
- Near-black text (#1A1A1A) on a light neutral background (#F7F7F7).
  The pairing is about 16:1, well above the 4.5:1 contrast guideline.
- One accent colour (#0B57D0, about 6.4:1 against white) attempted on
  the primary actions: the 送信 button and the two ON/OFF toggle
  buttons. wxMSW draws standard buttons with the OS theme and may
  ignore these colours; whatever the screenshot shows is the truth.
- Slightly roomier spacing: every sizer item that already carries a
  border gets +2 px, and explicitly sized buttons / labels are widened
  to fit the larger font instead of clipping.

Enabled unless the config value ``ui.plain_theme`` is false. When
disabled, the stock look is left completely untouched.
"""

from __future__ import annotations

import wx

FONT_FACE_CANDIDATES = ("Noto Sans JP", "Yu Gothic UI", "Meiryo UI")
BODY_POINT_SIZE = 12

TEXT_COLOUR = wx.Colour(0x1A, 0x1A, 0x1A)
BACKGROUND_COLOUR = wx.Colour(0xF7, 0xF7, 0xF7)
ACCENT_COLOUR = wx.Colour(0x0B, 0x57, 0xD0)
ACCENT_TEXT_COLOUR = wx.Colour(0xFF, 0xFF, 0xFF)

_SPACING_BONUS = 2


def plain_theme_enabled(config: dict | None) -> bool:
    if not isinstance(config, dict):
        return True
    ui_cfg = config.get("ui", {})
    if not isinstance(ui_cfg, dict):
        return True
    return bool(ui_cfg.get("plain_theme", True))


def _pick_face_name() -> str:
    try:
        available = set(wx.FontEnumerator().GetFacenames())
    except Exception:  # noqa: BLE001
        available = set()
    for candidate in FONT_FACE_CANDIDATES:
        if candidate in available:
            return candidate
    return ""


def _make_font(face: str, *, bold: bool = False) -> wx.Font:
    info = wx.FontInfo(BODY_POINT_SIZE)
    if face:
        info = info.FaceName(face)
    if bold:
        info = info.Bold()
    return wx.Font(info)


def _apply_fonts(window: wx.Window, body_font: wx.Font, heading_font: wx.Font) -> None:
    for child in window.GetChildren():
        if isinstance(child, wx.StaticBox):
            child.SetFont(heading_font)
        else:
            child.SetFont(body_font)
        _apply_fonts(child, body_font, heading_font)


def _iter_windows(window: wx.Window):
    for child in window.GetChildren():
        yield child
        yield from _iter_windows(child)


def _grow_to_fit(window: wx.Window) -> None:
    """Widen explicitly sized controls so the larger font does not clip."""
    if not isinstance(window, (wx.Button, wx.ToggleButton, wx.StaticText)):
        return
    try:
        best = window.GetBestSize()
        size = window.GetSize()
    except Exception:  # noqa: BLE001
        return
    if best.width > size.width:
        min_size = window.GetMinSize()
        window.SetMinSize((best.width, min_size.height))


def _bump_sizer_spacing(sizer: wx.Sizer, seen: set[int]) -> None:
    if id(sizer) in seen:
        return
    seen.add(id(sizer))
    for item in sizer.GetChildren():
        if item is None:
            continue
        border = item.GetBorder()
        if border:
            item.SetBorder(border + _SPACING_BONUS)
        child_sizer = item.GetSizer()
        if child_sizer is not None:
            _bump_sizer_spacing(child_sizer, seen)


def apply_plain_theme(frame: wx.Frame) -> bool:
    """Apply the plain theme to *frame*. Returns True when applied."""
    if not plain_theme_enabled(getattr(frame, "config", None)):
        return False

    face = _pick_face_name()
    body_font = _make_font(face)
    heading_font = _make_font(face, bold=True)

    panel = getattr(frame, "main_panel", None) or frame
    frame.SetBackgroundColour(BACKGROUND_COLOUR)
    frame.SetForegroundColour(TEXT_COLOUR)
    panel.SetBackgroundColour(BACKGROUND_COLOUR)

    _apply_fonts(panel, body_font, heading_font)

    # Primary actions: one restrained accent. wxMSW may keep the themed
    # button look and ignore these colours; that is accepted and the
    # before/after screenshots record what actually changed.
    for window in _iter_windows(panel):
        _grow_to_fit(window)
        if isinstance(window, wx.ToggleButton):
            window.SetBackgroundColour(ACCENT_COLOUR)
            window.SetForegroundColour(ACCENT_TEXT_COLOUR)
        elif isinstance(window, wx.Button) and window.GetLabel() == "送信":
            window.SetBackgroundColour(ACCENT_COLOUR)
            window.SetForegroundColour(ACCENT_TEXT_COLOUR)

    sizer = panel.GetSizer()
    if sizer is not None:
        _bump_sizer_spacing(sizer, set())
        panel.Layout()
        sizer.SetSizeHints(frame)
    frame.Layout()
    best = frame.GetBestSize()
    current = frame.GetSize()
    if current.width < best.width or current.height < best.height:
        frame.SetSize((max(current.width, best.width), max(current.height, best.height)))
    frame.Refresh()
    return True
