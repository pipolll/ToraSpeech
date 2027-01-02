"""Import chibi-tts voice models into the local library (``models/tts/``).

Two entry points, shared by the wx UI and the Web UI:

- :func:`import_local_model` copies a checkpoint folder the user already
  has on disk (config.json + model.safetensors) into ``models/tts/``.
- :func:`import_hf_model` downloads those two files from a Hugging Face
  repo id (``user/model``) into ``models/tts/<repo tail>``.

Both validate the checkpoint *before* anything becomes visible to
:meth:`services.model_manager.discover_tts_models`, refuse to overwrite
an existing model folder, and raise :class:`ModelImportError` with a
user-readable (Japanese) message on any problem.
"""
from __future__ import annotations

import json
import re
import shutil
from pathlib import Path

import requests

from services.model_manager import TTSModelEntry, download_hf_file, load_tts_model_entry
from services.paths import get_models_dir

# A real chibi-tts checkpoint is ~18 MB (fp32) / ~5 MB (int8 safetensors);
# anything far below 1 MB is a placeholder or a broken download.
MIN_WEIGHT_BYTES = 1_000_000

_NAME_RE = re.compile(r"^[A-Za-z0-9][A-Za-z0-9._-]*$")
_REPO_RE = re.compile(r"^[A-Za-z0-9][A-Za-z0-9._-]*/[A-Za-z0-9][A-Za-z0-9._-]*$")

_CHECKPOINT_FILES = ("config.json", "model.safetensors")


class ModelImportError(Exception):
    """Import failure whose message is shown to the user as-is."""


def _tts_root() -> Path:
    return (get_models_dir() / "tts").resolve()


def sanitize_model_name(raw: str) -> str:
    """Return ``raw`` if it is a safe single folder name, else raise."""
    name = str(raw or "").strip()
    if not name or ".." in name or not _NAME_RE.match(name):
        raise ModelImportError(
            "モデル名に使えるのは英数字と「.」「_」「-」だけです。別の名前を指定してください。"
        )
    return name


def _validate_checkpoint_dir(model_dir: Path) -> None:
    config_path = model_dir / "config.json"
    weights_path = model_dir / "model.safetensors"
    if not config_path.is_file():
        raise ModelImportError(
            "config.json が見つかりません。chibi-tts モデルのフォルダ（config.json と model.safetensors が入ったもの）を選んでください。"
        )
    if not weights_path.is_file():
        raise ModelImportError(
            "model.safetensors が見つかりません。chibi-tts モデルのフォルダ（config.json と model.safetensors が入ったもの）を選んでください。"
        )
    try:
        cfg = json.loads(config_path.read_text(encoding="utf-8"))
    except Exception:  # noqa: BLE001
        raise ModelImportError("config.json を読み取れませんでした。ファイルが壊れている可能性があります。")
    if not isinstance(cfg, dict):
        raise ModelImportError("config.json の形式が正しくありません。")
    voices = [str(v).strip() for v in (cfg.get("voices") or []) if str(v).strip()]
    if not voices:
        raise ModelImportError("config.json に話者（voices）が定義されていないため、このモデルは追加できません。")
    if weights_path.stat().st_size < MIN_WEIGHT_BYTES:
        raise ModelImportError(
            "model.safetensors が小さすぎます。ダウンロードが途中で止まったなど、ファイルが壊れている可能性があります。"
        )


def _register_copied_model(dest: Path, name: str) -> TTSModelEntry:
    entry = load_tts_model_entry(dest)
    if entry is None:
        shutil.rmtree(dest, ignore_errors=True)
        raise ModelImportError("取り込んだモデルを読み込めませんでした。chibi-tts 形式のモデルか確認してください。")
    return entry


def _fetch_optional_icon(repo: str, staging: Path) -> None:
    """Best-effort icon fetch for an HF import (never fails the import).

    The repo may carry the icon under its final name (``icon.<ext>``) or
    as the model card's illustration (``illustration.<ext>``). The fork
    author's published voices use the latter, so it is saved under the
    ``icon`` name the UIs resolve (REPORT37 sidecar convention).
    Absence is perfectly fine.
    """
    from services.model_manager import ICON_EXTENSIONS

    for stem in ("icon", "illustration"):
        for ext in ICON_EXTENSIONS:
            icon_dest = staging / f"icon{ext}"
            try:
                download_hf_file(repo, f"{stem}{ext}", icon_dest, timeout_sec=30.0)
                return
            except Exception:  # noqa: BLE001 - icon is optional
                icon_dest.unlink(missing_ok=True)
                (staging / f"icon{ext}.part").unlink(missing_ok=True)


def import_local_model(src_dir: str | Path, name: str | None = None) -> TTSModelEntry:
    """Copy a local checkpoint folder into ``models/tts/<name>``."""
    src = Path(src_dir).expanduser().resolve()
    if not src.is_dir():
        raise ModelImportError("指定されたフォルダが見つかりません。")
    _validate_checkpoint_dir(src)

    model_name = sanitize_model_name(name) if name else sanitize_model_name(src.name)
    root = _tts_root()
    root.mkdir(parents=True, exist_ok=True)
    dest = root / model_name
    if dest.exists():
        raise ModelImportError(
            f"「{model_name}」という名前のモデルは既にあります。別の名前を指定してください。"
        )
    if src == dest:
        # Already inside the library (e.g. the user picked a models/tts folder).
        entry = load_tts_model_entry(dest)
        if entry is None:
            raise ModelImportError("選択されたフォルダは有効なモデルとして読み込めませんでした。")
        return entry
    try:
        shutil.copytree(src, dest)
    except Exception as exc:  # noqa: BLE001
        shutil.rmtree(dest, ignore_errors=True)
        raise ModelImportError(f"モデルのコピーに失敗しました: {exc}") from exc
    return _register_copied_model(dest, model_name)


def import_hf_model(repo_id: str, name: str | None = None) -> TTSModelEntry:
    """Download a checkpoint from Hugging Face into ``models/tts/<name>``."""
    repo = str(repo_id or "").strip()
    if not _REPO_RE.match(repo):
        raise ModelImportError(
            "Hugging Face のリポジトリIDは「ユーザー名/モデル名」の形で入力してください（例: simulacra-inc/chibi-tts）。"
        )
    model_name = sanitize_model_name(name) if name else sanitize_model_name(repo.split("/")[-1])

    root = _tts_root()
    root.mkdir(parents=True, exist_ok=True)
    dest = root / model_name
    if dest.exists():
        raise ModelImportError(
            f"「{model_name}」という名前のモデルは既にあります。別の名前を指定してください。"
        )

    staging = root / f".import-{model_name}"
    shutil.rmtree(staging, ignore_errors=True)
    staging.mkdir(parents=True)
    try:
        for filename in _CHECKPOINT_FILES:
            try:
                download_hf_file(repo, filename, staging / filename, timeout_sec=120.0)
            except requests.HTTPError as exc:
                status = exc.response.status_code if exc.response is not None else "?"
                raise ModelImportError(
                    f"Hugging Face から {filename} をダウンロードできませんでした（HTTP {status}）。"
                    "リポジトリIDが正しいか、モデルが公開されているか確認してください。"
                ) from exc
            except Exception as exc:  # noqa: BLE001
                raise ModelImportError(
                    f"Hugging Face から {filename} をダウンロードできませんでした: {exc}"
                ) from exc
        _validate_checkpoint_dir(staging)
        _fetch_optional_icon(repo, staging)
        staging.rename(dest)
    except Exception:
        shutil.rmtree(staging, ignore_errors=True)
        raise
    return _register_copied_model(dest, model_name)
