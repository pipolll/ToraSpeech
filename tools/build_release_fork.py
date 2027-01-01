"""Build the ToraSpeech *fork* exe distribution (PyInstaller --onedir).

Fork counterpart of upstream's ``tools/build_release.py``. Differences:

  - Uses ``build/ToraSpeechFork.spec`` (three exes in one folder:
    Web UI host + wx app + model downloader).
  - Output folder is ``dist/ToraSpeech-fork`` and the ZIP is
    ``dist/ToraSpeech-fork.zip``.
  - Models are NEVER bundled: the package ships with empty ``models/``
    directories and the first-run downloader
    (``ToraSpeech-DownloadModels.exe``) fetches the official models.
    In particular the maintainer's personal voice model and the local
    ``config/app_settings.json`` are never copied into the package;
    only ``config/app_settings.example.json`` is.
  - ``build/FIRST_RUN.txt`` is copied into the package root.

Usage:
    python tools/build_release_fork.py [--skip-build] [--no-zip]
"""
from __future__ import annotations

import argparse
from pathlib import Path
import shutil
import subprocess
import sys
import zipfile

ROOT = Path(__file__).resolve().parent.parent
SPEC_PATH = ROOT / "build" / "ToraSpeechFork.spec"
WORK_DIR = ROOT / "build" / "work-fork"
DIST_DIR = ROOT / "dist"
PACKAGE_DIR = DIST_DIR / "ToraSpeech-fork"
ZIP_PATH = DIST_DIR / "ToraSpeech-fork.zip"

EMPTY_MODEL_DIRS = (
    "models/tts",
    "models/chibi-yomi",
    "models/chibi-asr",
    "models/chibi-asr-v2",
)


def _copy_external_assets(target_dir: Path) -> None:
    # User-editable config & assets live NEXT TO the exes (services.paths
    # resolves the app root to the exe folder when frozen).
    cfg_dst = target_dir / "config"
    cfg_dst.mkdir(parents=True, exist_ok=True)
    shutil.copy2(ROOT / "config" / "app_settings.example.json", cfg_dst / "app_settings.example.json")
    shutil.copy2(ROOT / "config" / "preset_messages.csv", cfg_dst / "preset_messages.csv")

    assets_dst = target_dir / "assets"
    assets_dst.mkdir(parents=True, exist_ok=True)
    shutil.copy2(ROOT / "assets" / "icon.ico", assets_dst / "icon.ico")

    for doc_name in ("README.md", "LICENSE", "NOTICE"):
        src = ROOT / doc_name
        if src.is_file():
            shutil.copy2(src, target_dir / doc_name)

    first_run = ROOT / "build" / "FIRST_RUN.txt"
    if first_run.is_file():
        shutil.copy2(first_run, target_dir / "FIRST_RUN.txt")

    overlay_exe = ROOT / "vr_overlay" / "ToraSpeechOverlay.exe"
    if overlay_exe.is_file():
        overlay_dst = target_dir / "vr_overlay"
        overlay_dst.mkdir(parents=True, exist_ok=True)
        shutil.copy2(overlay_exe, overlay_dst / "ToraSpeechOverlay.exe")
        for extra_name in ("THIRD_PARTY_LICENSES.txt", "README.md"):
            extra_src = ROOT / "vr_overlay" / extra_name
            if extra_src.is_file():
                shutil.copy2(extra_src, overlay_dst / extra_name)

    # Empty model directories: weights are fetched on first run by
    # ToraSpeech-DownloadModels.exe (official models) or added through
    # the GUI model import. Never copy the developer's models/ tree.
    for rel in EMPTY_MODEL_DIRS:
        (target_dir / rel).mkdir(parents=True, exist_ok=True)


def _dir_size_mb(path: Path) -> float:
    total = sum(p.stat().st_size for p in path.rglob("*") if p.is_file())
    return total / (1024 * 1024)


def _create_zip(source_dir: Path, zip_path: Path) -> None:
    if zip_path.exists():
        zip_path.unlink()
    with zipfile.ZipFile(zip_path, "w", compression=zipfile.ZIP_DEFLATED, compresslevel=6) as zf:
        for file_path in sorted(source_dir.rglob("*")):
            if file_path.is_file():
                arcname = Path(source_dir.name) / file_path.relative_to(source_dir)
                zf.write(file_path, arcname.as_posix())


def main() -> int:
    parser = argparse.ArgumentParser(description="Build ToraSpeech fork --onedir exe distribution")
    parser.add_argument("--skip-build", action="store_true", help="Reuse the existing PyInstaller output")
    parser.add_argument("--no-zip", action="store_true", help="Skip creating the ZIP archive")
    args = parser.parse_args()

    if not args.skip_build:
        if PACKAGE_DIR.exists():
            shutil.rmtree(PACKAGE_DIR)
        cmd = [
            sys.executable,
            "-m",
            "PyInstaller",
            "--noconfirm",
            "--clean",
            "--workpath",
            str(WORK_DIR),
            "--distpath",
            str(DIST_DIR),
            str(SPEC_PATH),
        ]
        print(f"[INFO] Running: {' '.join(cmd)}", flush=True)
        proc = subprocess.run(cmd, cwd=str(ROOT), check=False)
        if proc.returncode != 0:
            print(f"[ERROR] PyInstaller failed with exit code {proc.returncode}", file=sys.stderr)
            return proc.returncode

    if not PACKAGE_DIR.is_dir():
        print(f"[ERROR] Package folder not found: {PACKAGE_DIR}", file=sys.stderr)
        return 1

    _copy_external_assets(PACKAGE_DIR)
    raw_mb = _dir_size_mb(PACKAGE_DIR)
    print(f"[INFO] Built folder: {PACKAGE_DIR} ({raw_mb:.1f} MB uncompressed)", flush=True)

    if not args.no_zip:
        print(f"[INFO] Creating ZIP archive: {ZIP_PATH} ...", flush=True)
        _create_zip(PACKAGE_DIR, ZIP_PATH)
        zip_mb = ZIP_PATH.stat().st_size / (1024 * 1024)
        print(f"[INFO] Created ZIP: {ZIP_PATH} ({zip_mb:.1f} MB)", flush=True)

    return 0


if __name__ == "__main__":
    raise SystemExit(main())
