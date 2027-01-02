from __future__ import annotations

from dataclasses import dataclass
import json
from pathlib import Path
from typing import Callable

import requests

from services.paths import get_models_dir, resolve_app_path

HF_BASE_URL = "https://huggingface.co"

# Download specs for the official model set. These are only ever used
# by explicit, user-triggered downloads (the DownloadModels tool and
# the Web UI's download button); nothing downloads automatically.
MODEL_DOWNLOAD_SPECS: dict[str, dict[str, object]] = {
    "chibi-yomi": {
        "repo": "simulacra-inc/chibi-yomi",
        "files": ("config.json", "model.safetensors", "words.tsv"),
        "default_subdir": "chibi-yomi",
    },
    "chibi-asr": {
        "repo": "simulacra-inc/chibi-asr",
        "files": ("config.json", "model.safetensors"),
        "default_subdir": "chibi-asr",
    },
    "chibi-tts-torano": {
        "repo": "tlano/chibi-tts-torano",
        "files": ("config.json", "model.safetensors"),
        "default_subdir": "tts/chibi-tts-torano",
    },
    "chibi-tts": {
        "repo": "simulacra-inc/chibi-tts",
        "files": ("config.json", "model.safetensors"),
        "default_subdir": "tts/chibi-tts",
    },
}


# Optional model/speaker icons (display-only convention; not part of the
# chibi-tts checkpoint format). A model folder may carry ``icon.<ext>``
# and per-speaker overrides under ``icons/<speaker_id>.<ext>``.
ICON_EXTENSIONS: tuple[str, ...] = (".png", ".jpg", ".jpeg", ".webp")


def find_icon_file(folder: Path, stem: str) -> Path | None:
    for ext in ICON_EXTENSIONS:
        candidate = folder / f"{stem}{ext}"
        if candidate.is_file():
            return candidate
    return None


def find_model_icon(model_dir: Path) -> Path | None:
    """Return the model icon (``<model_dir>/icon.<ext>``), if one exists."""
    return find_icon_file(model_dir, "icon")


def find_speaker_icon(model_dir: Path, speaker_id: str) -> Path | None:
    """Return a per-speaker icon (``<model_dir>/icons/<speaker_id>.<ext>``)."""
    speaker = str(speaker_id or "").strip()
    if not speaker or "/" in speaker or "\\" in speaker or speaker in (".", ".."):
        return None
    icons_dir = model_dir / "icons"
    if not icons_dir.is_dir():
        return None
    return find_icon_file(icons_dir, speaker)


def resolve_model_icon(model_dir: Path, speaker_id: str | None = None) -> Path | None:
    """Resolve the icon to show: speaker icon -> model icon -> None."""
    if speaker_id:
        found = find_speaker_icon(model_dir, speaker_id)
        if found is not None:
            return found
    return find_model_icon(model_dir)


@dataclass(frozen=True)
class TTSModelEntry:
    model_id: str
    name: str
    path: Path
    voices: tuple[str, ...]
    sample_rate: int = 24000
    license_name: str = ""

    @property
    def display_label(self) -> str:
        if self.name and self.name != self.model_id:
            return f"{self.model_id} ({self.name})"
        return self.model_id

    def icon_path(self, voice: str | None = None) -> Path | None:
        """Resolved icon for this model (optionally for one speaker)."""
        return resolve_model_icon(self.path, voice)

    def icon_version(self, voice: str | None = None) -> int:
        """mtime (seconds) of the resolved icon, 0 when there is none.

        UIs use this as a cache-buster so a replaced icon refreshes.
        """
        found = self.icon_path(voice)
        if found is None:
            return 0
        try:
            return int(found.stat().st_mtime)
        except OSError:
            return 0


def is_valid_tts_model_dir(model_dir: Path) -> bool:
    return (model_dir / "model.safetensors").is_file() and (model_dir / "config.json").is_file()


def is_valid_yomi_dir(yomi_dir: Path) -> bool:
    return (
        (yomi_dir / "model.safetensors").is_file()
        and (yomi_dir / "config.json").is_file()
        and (yomi_dir / "words.tsv").is_file()
    )


def is_valid_asr_dir(asr_dir: Path) -> bool:
    return (asr_dir / "model.safetensors").is_file() and (asr_dir / "config.json").is_file()


def load_tts_model_entry(model_dir: Path, *, model_id: str | None = None) -> TTSModelEntry | None:
    if not is_valid_tts_model_dir(model_dir):
        return None
    try:
        cfg = json.loads((model_dir / "config.json").read_text(encoding="utf-8"))
    except Exception:  # noqa: BLE001
        return None
    if not isinstance(cfg, dict):
        return None
    raw_voices = cfg.get("voices") or []
    voices = tuple(str(v).strip() for v in raw_voices if str(v).strip())
    if not voices:
        return None
    resolved = model_dir.resolve()
    return TTSModelEntry(
        model_id=model_id or resolved.name,
        name=str(cfg.get("name") or resolved.name),
        path=resolved,
        voices=voices,
        sample_rate=int(cfg.get("sample_rate", 24000) or 24000),
        license_name=str(cfg.get("license") or ""),
    )


def discover_tts_models(tts_models_dir: Path | None = None) -> list[TTSModelEntry]:
    """Scan models/tts/* for valid chibi-tts checkpoints (config.json + model.safetensors)."""
    root = tts_models_dir.resolve() if tts_models_dir is not None else (get_models_dir() / "tts").resolve()
    if not root.is_dir():
        return []

    entries: list[TTSModelEntry] = []
    # Also allow root itself to be a direct checkpoint folder if user points directly to one.
    direct = load_tts_model_entry(root)
    if direct is not None:
        return [direct]

    for child in sorted(root.iterdir(), key=lambda p: p.name.lower()):
        if not child.is_dir() or child.name.startswith("."):
            continue
        entry = load_tts_model_entry(child)
        if entry is not None:
            entries.append(entry)

    # Put bundled torano model first if present so it becomes the natural default.
    entries.sort(key=lambda e: (0 if "torano" in e.model_id.lower() else 1, e.model_id.lower()))
    return entries


def resolve_tts_selection(
    models: list[TTSModelEntry],
    preferred_model: str | None = None,
    preferred_voice: str | None = None,
) -> tuple[TTSModelEntry | None, str | None]:
    if not models:
        return None, None

    selected_model: TTSModelEntry | None = None
    if preferred_model:
        key = preferred_model.strip().lower()
        for entry in models:
            if entry.model_id.lower() == key or entry.name.lower() == key or str(entry.path).lower() == key:
                selected_model = entry
                break
        if selected_model is None:
            candidate_path = resolve_app_path(preferred_model)
            direct = load_tts_model_entry(candidate_path)
            if direct is not None:
                selected_model = direct

    if selected_model is None:
        selected_model = models[0]

    selected_voice: str | None = None
    if preferred_voice and preferred_voice in selected_model.voices:
        selected_voice = preferred_voice
    elif "torano" in selected_model.voices:
        selected_voice = "torano"
    elif selected_model.voices:
        selected_voice = selected_model.voices[0]

    return selected_model, selected_voice


def download_hf_file(
    repo_id: str,
    filename: str,
    dest_path: Path,
    *,
    timeout_sec: float = 60.0,
    on_progress: Callable[[str, int, int], None] | None = None,
) -> Path:
    """Download a single file from Hugging Face Hub using streaming HTTP and atomic rename."""
    dest_path.parent.mkdir(parents=True, exist_ok=True)
    url = f"{HF_BASE_URL}/{repo_id}/resolve/main/{filename}"
    part_path = dest_path.with_suffix(dest_path.suffix + ".part")

    with requests.get(url, stream=True, timeout=timeout_sec) as resp:
        resp.raise_for_status()
        total = int(resp.headers.get("Content-Length") or 0)
        downloaded = 0
        with part_path.open("wb") as handle:
            for chunk in resp.iter_content(chunk_size=1024 * 256):
                if not chunk:
                    continue
                handle.write(chunk)
                downloaded += len(chunk)
                if on_progress is not None:
                    on_progress(filename, downloaded, total)

    part_path.replace(dest_path)
    return dest_path


def ensure_hf_model(
    spec_key: str,
    target_dir: Path,
    *,
    force: bool = False,
    on_log: Callable[[str], None] | None = None,
    on_progress: Callable[[str, int, int], None] | None = None,
) -> Path:
    spec = MODEL_DOWNLOAD_SPECS[spec_key]
    repo_id = str(spec["repo"])
    files = tuple(spec["files"])  # type: ignore[arg-type]
    target_dir = target_dir.resolve()
    target_dir.mkdir(parents=True, exist_ok=True)

    for filename in files:
        dest = target_dir / filename
        if dest.is_file() and dest.stat().st_size > 0 and not force:
            if on_log is not None:
                on_log(f"[SKIP] {spec_key}/{filename} は既に存在します")
            continue
        if on_log is not None:
            on_log(f"[DL] {repo_id}/{filename} -> {dest}")
        download_hf_file(repo_id, filename, dest, on_progress=on_progress)

    return target_dir


# ----------------------------------------------------------------------
# The fork author's published extra voices (Hugging Face, REPORT41).
# Each repo is a standard chibi-tts checkpoint (config.json +
# model.safetensors) plus the model card's illustration.png, which the
# import route saves as the model's icon.png (REPORT37 convention).
# Labels are descriptive only -- no character names.
# ----------------------------------------------------------------------
EXTRA_VOICE_MODELS: tuple[dict[str, str], ...] = (
    {"model_id": "chibi-tts-shitora", "repo": "pipolll/chibi-tts-shitora", "label": "明るく元気な女性ボイス（作者ボイス）"},
    {"model_id": "chibi-tts-low-husky-f", "repo": "pipolll/chibi-tts-low-husky-f", "label": "低め・少しハスキーな女性ボイス"},
    {"model_id": "chibi-tts-high-bright-f", "repo": "pipolll/chibi-tts-high-bright-f", "label": "明るく元気な高めの女性ボイス"},
    {"model_id": "chibi-tts-high-boyish-f", "repo": "pipolll/chibi-tts-high-boyish-f", "label": "高めでボーイッシュな女性ボイス"},
    {"model_id": "chibi-tts-soft-calm-f", "repo": "pipolll/chibi-tts-soft-calm-f", "label": "柔らかく穏やかな女性ボイス"},
    {"model_id": "chibi-tts-clear-sweet-f", "repo": "pipolll/chibi-tts-clear-sweet-f", "label": "澄んだ響きと甘さのある高めの女性ボイス"},
    {"model_id": "chibi-tts-high-bouncy-f", "repo": "pipolll/chibi-tts-high-bouncy-f", "label": "かなり高めで弾むような女性ボイス"},
)


def extra_voice_present(model_id: str, models_dir: Path | None = None) -> bool:
    """True when an extra voice's checkpoint folder is on disk and valid."""
    root = models_dir.resolve() if models_dir is not None else get_models_dir().resolve()
    return is_valid_tts_model_dir(root / "tts" / model_id)


# The fork's v2 ASR engine model. It has no MODEL_DOWNLOAD_SPECS entry
# (that table is upstream's), so it is fetched with download_hf_file
# directly -- the same split tools/download_models_fork.py uses.
ASR_V2_REPO_ID = "simulacra-inc/chibi-asr-v2"
ASR_V2_FILES: tuple[str, ...] = ("config.json", "model.safetensors")

# Total size of the official model set in MB (measured when the fork exe
# package was built: chibi-asr 105.8 + chibi-asr-v2 95.4 + chibi-yomi
# 39.2 + chibi-tts 17.3 + chibi-tts-torano 17.3). The Web UI shows this
# in its download confirmation so users know what they are fetching.
OFFICIAL_MODELS_TOTAL_MB = 275


def ensure_asr_v2_model(
    models_dir: Path | None = None,
    *,
    force: bool = False,
    on_log: Callable[[str], None] | None = None,
    on_progress: Callable[[str, int, int], None] | None = None,
) -> Path:
    """Fetch the chibi-asr-v2 weights into ``<models_dir>/chibi-asr-v2``."""
    root = models_dir.resolve() if models_dir is not None else get_models_dir().resolve()
    target_dir = root / "chibi-asr-v2"
    target_dir.mkdir(parents=True, exist_ok=True)
    for filename in ASR_V2_FILES:
        dest = target_dir / filename
        if dest.is_file() and dest.stat().st_size > 0 and not force:
            if on_log is not None:
                on_log(f"[SKIP] chibi-asr-v2/{filename} は既に存在します")
            continue
        if on_log is not None:
            on_log(f"[DL] {ASR_V2_REPO_ID}/{filename} -> {dest}")
        download_hf_file(ASR_V2_REPO_ID, filename, dest, on_progress=on_progress)
    return target_dir


def official_models_present(models_dir: Path | None = None) -> bool:
    """True when every model of the official set is on disk and valid."""
    root = models_dir.resolve() if models_dir is not None else get_models_dir().resolve()
    if not is_valid_yomi_dir(root / "chibi-yomi"):
        return False
    if not is_valid_asr_dir(root / "chibi-asr"):
        return False
    if not is_valid_asr_dir(root / "chibi-asr-v2"):
        return False
    tts_ids = {entry.model_id for entry in discover_tts_models(root / "tts")}
    return "chibi-tts" in tts_ids and "chibi-tts-torano" in tts_ids


def download_official_models(
    models_dir: Path | None = None,
    *,
    force: bool = False,
    on_log: Callable[[str], None] | None = None,
    on_progress: Callable[[str, int, int], None] | None = None,
) -> Path:
    """Download the full official model set (the DownloadModels set).

    This is the one explicit, user-triggered download route shared by
    ``tools/download_models_fork.py`` (same members, same order) and the
    Web UI's download button. Nothing calls it implicitly: files that
    already exist are skipped, so it also repairs a partial set.
    """
    root = models_dir.resolve() if models_dir is not None else get_models_dir().resolve()
    ensure_hf_model(
        "chibi-yomi", root / "chibi-yomi",
        force=force, on_log=on_log, on_progress=on_progress,
    )
    ensure_hf_model(
        "chibi-tts-torano", root / "tts" / "chibi-tts-torano",
        force=force, on_log=on_log, on_progress=on_progress,
    )
    ensure_hf_model(
        "chibi-tts", root / "tts" / "chibi-tts",
        force=force, on_log=on_log, on_progress=on_progress,
    )
    ensure_hf_model(
        "chibi-asr", root / "chibi-asr",
        force=force, on_log=on_log, on_progress=on_progress,
    )
    ensure_asr_v2_model(root, force=force, on_log=on_log, on_progress=on_progress)
    return root
