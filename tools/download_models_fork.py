"""Fork variant of ``tools/download_models.py`` for the exe distribution.

Downloads the same four official models as the upstream tool, plus the
``chibi-asr-v2`` weights (``simulacra-inc/chibi-asr-v2``) that the fork's
v2 ASR engine needs. The v2 model has no entry in
``services.model_manager.MODEL_DOWNLOAD_SPECS`` (that table is upstream's),
so its two files are fetched with ``download_hf_file`` directly.

This file is the entry point of ``ToraSpeech-DownloadModels.exe`` in the
PyInstaller fork package (see ``build/ToraSpeechFork.spec``). When frozen,
``services.paths.get_models_dir()`` resolves next to the exe, so the models
land inside the distribution folder. It also works from the source tree:

    python tools/download_models_fork.py [--force] [--skip-asr-v2]
"""
from __future__ import annotations

import argparse
from pathlib import Path
import sys

ROOT_DIR = Path(__file__).resolve().parent.parent
if str(ROOT_DIR) not in sys.path:
    sys.path.insert(0, str(ROOT_DIR))

from services.model_manager import (  # noqa: E402
    discover_tts_models,
    download_hf_file,
    ensure_hf_model,
)
from services.paths import get_models_dir  # noqa: E402

V2_REPO_ID = "simulacra-inc/chibi-asr-v2"
V2_FILES = ("config.json", "model.safetensors")


def _print_progress(filename: str, downloaded: int, total: int) -> None:
    if total > 0:
        pct = (downloaded / total) * 100.0
        mb_done = downloaded / (1024 * 1024)
        mb_total = total / (1024 * 1024)
        print(f"\r  {filename}: {mb_done:.1f} / {mb_total:.1f} MB ({pct:5.1f}%)", end="", flush=True)
        if downloaded >= total:
            print("", flush=True)


def _ensure_asr_v2(models_dir: Path, *, force: bool) -> Path:
    target_dir = (models_dir / "chibi-asr-v2").resolve()
    target_dir.mkdir(parents=True, exist_ok=True)
    for filename in V2_FILES:
        dest = target_dir / filename
        if dest.is_file() and dest.stat().st_size > 0 and not force:
            print(f"[SKIP] chibi-asr-v2/{filename} already exists")
            continue
        print(f"[DL] {V2_REPO_ID}/{filename} -> {dest}")
        download_hf_file(V2_REPO_ID, filename, dest, on_progress=_print_progress)
    return target_dir


def main() -> int:
    parser = argparse.ArgumentParser(
        description="Download chibi models (official + chibi-asr-v2) from Hugging Face"
    )
    parser.add_argument("--force", action="store_true", help="Re-download existing files")
    parser.add_argument("--skip-asr", action="store_true", help="Skip chibi-asr (v1) download")
    parser.add_argument("--skip-asr-v2", action="store_true", help="Skip chibi-asr-v2 download")
    parser.add_argument(
        "--skip-official-tts",
        action="store_true",
        help="Skip official simulacra-inc/chibi-tts download",
    )
    args = parser.parse_args()

    models_dir = get_models_dir()
    print(f"[INFO] Models directory: {models_dir}")

    ensure_hf_model(
        "chibi-yomi",
        models_dir / "chibi-yomi",
        force=args.force,
        on_log=print,
        on_progress=_print_progress,
    )

    ensure_hf_model(
        "chibi-tts-torano",
        models_dir / "tts" / "chibi-tts-torano",
        force=args.force,
        on_log=print,
        on_progress=_print_progress,
    )

    if not args.skip_official_tts:
        ensure_hf_model(
            "chibi-tts",
            models_dir / "tts" / "chibi-tts",
            force=args.force,
            on_log=print,
            on_progress=_print_progress,
        )

    if not args.skip_asr:
        ensure_hf_model(
            "chibi-asr",
            models_dir / "chibi-asr",
            force=args.force,
            on_log=print,
            on_progress=_print_progress,
        )

    if not args.skip_asr_v2:
        _ensure_asr_v2(models_dir, force=args.force)

    existing_tts = discover_tts_models(models_dir / "tts")
    print(f"[INFO] Detected TTS models: {[m.model_id for m in existing_tts]}")
    print("[INFO] Model check / download finished.")
    return 0


if __name__ == "__main__":
    exit_code = 0
    try:
        exit_code = main()
    except Exception as exc:  # keep the console open long enough to read the error
        print(f"[ERROR] {exc}", file=sys.stderr)
        exit_code = 1
    if getattr(sys, "frozen", False):
        input("Press Enter to close...")
    raise SystemExit(exit_code)
