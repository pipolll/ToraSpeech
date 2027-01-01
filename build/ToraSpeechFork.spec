# -*- mode: python ; coding: utf-8 -*-
"""PyInstaller --onedir spec for the ToraSpeech *fork* distribution.

Builds three executables into ONE onedir folder (shared ``_internal``):

  - ``ToraSpeechWeb.exe``            Web UI host (the fork's main face, console)
  - ``ToraSpeech.exe``               wx desktop app (windowed, as upstream)
  - ``ToraSpeech-DownloadModels.exe``  first-run model downloader (console)

Adapted from upstream's ``build/ToraSpeech.spec`` (single wx exe).
Fork-specific additions vs upstream:
  - extra entry points (Web UI host + fork model downloader)
  - ``webui/static`` data files (the Web UI page)
  - the vendored ``chibi_asr_v2`` package (fork's v2 ASR engine)
  - ``openvr`` (fork's SteamVR controller PTT, ``services/vr_ptt.py``)
  - first-party packages (services / webui / ui / queueing) collected as
    submodules so lazily-imported modules are not missed

See ``build/BUILD_FORK.md`` for the packaging decisions and layout.
"""

import sys
from pathlib import Path

from PyInstaller.utils.hooks import (
    collect_data_files,
    collect_dynamic_libs,
    collect_submodules,
)

ROOT = Path(SPECPATH).resolve().parent
if str(ROOT) not in sys.path:
    sys.path.insert(0, str(ROOT))

hiddenimports = [
    "chibi_tts",
    "chibi_tts.audio",
    "chibi_tts.config",
    "chibi_tts.infer",
    "chibi_tts.model",
    "chibi_tts.text",
    "chibi_yomi",
    "chibi_yomi.config",
    "chibi_yomi.infer",
    "chibi_yomi.model",
    "chibi_yomi.text",
    "chibi_asr",
    "chibi_asr.audio",
    "chibi_asr.config",
    "chibi_asr.infer",
    "chibi_asr.model",
    "chibi_asr.text",
    "sounddevice",
    "soundfile",
    "_soundfile_data",
    "safetensors",
    "safetensors.torch",
    "pythonosc",
    "pythonosc.udp_client",
    "openvr",
]
hiddenimports += collect_submodules("chibi_asr_v2")
hiddenimports += collect_submodules("openvr")
hiddenimports += collect_submodules("services")
hiddenimports += collect_submodules("webui")
hiddenimports += collect_submodules("ui")
hiddenimports += collect_submodules("queueing")

# Keep only inference-time packages; exclude heavy training/compiler/dev modules.
excludes = [
    "tkinter",
    "matplotlib",
    "scipy",
    "pandas",
    "IPython",
    "jupyter",
    "notebook",
    "pytest",
    "networkx",
    "jinja2",
    "huggingface_hub",
    "hf_xet",
    "tqdm",
    "modal",
    "librosa",
    "torchaudio",
    "transformers",
    "torch._inductor",
    "torch._dynamo",
    "torch.onnx",
    "torch.utils.tensorboard",
    "caffe2",
    "chibi_tts.modal",
    "chibi_tts.prepare",
    "chibi_tts.train",
    "chibi_tts.evaluate",
    "chibi_yomi.modal",
    "chibi_yomi.prepare",
    "chibi_yomi.train",
    "chibi_yomi.evaluate",
    "chibi_asr.modal",
    "chibi_asr.prepare",
    "chibi_asr.train",
    "chibi_asr.evaluate",
]


def _datas():
    datas = []
    datas += collect_data_files("_soundfile_data")
    datas += [(str(ROOT / "webui" / "static"), "webui/static")]
    datas += collect_data_files("openvr")
    return datas


def _binaries():
    binaries = []
    binaries += collect_dynamic_libs("_soundfile_data")
    binaries += collect_dynamic_libs("openvr")
    return binaries


def _analysis(script: Path) -> Analysis:
    return Analysis(
        [str(script)],
        pathex=[str(ROOT)],
        binaries=_binaries(),
        datas=_datas(),
        hiddenimports=hiddenimports,
        hookspath=[],
        hooksconfig={},
        runtime_hooks=[],
        excludes=excludes,
        noarchive=False,
        optimize=1,
    )


a_web = _analysis(ROOT / "web_main.py")
a_wx = _analysis(ROOT / "app_main.py")
a_dl = _analysis(ROOT / "tools" / "download_models_fork.py")


# Strip C++ static build libraries (.lib), headers (torch/include), and test artifacts.
def _is_unneeded_entry(dest_name: str, src_path: str) -> bool:
    low_dest = dest_name.replace("\\", "/").lower()
    low_src = (src_path or "").replace("\\", "/").lower()
    if low_dest.endswith((".lib", ".pdb", ".h", ".hpp", ".cuh", ".cmake", ".a")):
        return True
    for marker in (
        "torch/include/",
        "torch/share/",
        "torch/bin/",
        "torch/_inductor/",
        "torch/_dynamo/",
        "wx/locale/",
    ):
        if marker in low_dest or marker in low_src:
            # Keep Japanese locale for wx if present
            if "wx/locale/ja" in low_dest:
                return False
            return True
    return False


for _a in (a_web, a_wx, a_dl):
    _a.binaries = [item for item in _a.binaries if not _is_unneeded_entry(item[0], item[1])]
    _a.datas = [item for item in _a.datas if not _is_unneeded_entry(item[0], item[1])]

MERGE(
    (a_web, "web", "web"),
    (a_wx, "wx", "wx"),
    (a_dl, "dl", "dl"),
)

pyz_web = PYZ(a_web.pure)
pyz_wx = PYZ(a_wx.pure)
pyz_dl = PYZ(a_dl.pure)

_ICON = str(ROOT / "assets" / "icon.ico")

exe_web = EXE(
    pyz_web,
    a_web.scripts,
    [],
    exclude_binaries=True,
    name="ToraSpeechWeb",
    debug=False,
    bootloader_ignore_signals=False,
    strip=False,
    upx=False,
    console=True,
    icon=_ICON,
)

exe_wx = EXE(
    pyz_wx,
    a_wx.scripts,
    [],
    exclude_binaries=True,
    name="ToraSpeech",
    debug=False,
    bootloader_ignore_signals=False,
    strip=False,
    upx=False,
    console=False,
    icon=_ICON,
)

exe_dl = EXE(
    pyz_dl,
    a_dl.scripts,
    [],
    exclude_binaries=True,
    name="ToraSpeech-DownloadModels",
    debug=False,
    bootloader_ignore_signals=False,
    strip=False,
    upx=False,
    console=True,
    icon=_ICON,
)

coll = COLLECT(
    exe_web,
    exe_wx,
    exe_dl,
    a_web.binaries,
    a_web.zipfiles,
    a_web.datas,
    a_wx.binaries,
    a_wx.zipfiles,
    a_wx.datas,
    a_dl.binaries,
    a_dl.zipfiles,
    a_dl.datas,
    strip=False,
    upx=False,
    name="ToraSpeech-fork",
)
