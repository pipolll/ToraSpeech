# Fork exe build (PyInstaller)

How to build the fork's Windows exe distribution, and the decisions behind it.

## Build

```bat
.venv\Scripts\python.exe -m pip install pyinstaller   (build-only; not a runtime requirement)
.venv\Scripts\python.exe tools\build_release_fork.py
```

Output:

- `dist/ToraSpeech-fork/` — the onedir package folder
- `dist/ToraSpeech-fork.zip` — the same folder zipped (arcname root `ToraSpeech-fork/`)

`--skip-build` reuses the previous PyInstaller output (asset copy + zip only);
`--no-zip` skips the ZIP.

## What is in the package

| Entry | Role |
| --- | --- |
| `ToraSpeechWeb.exe` | Web UI host (console). The fork's main face. Serves http://127.0.0.1:8765/ |
| `ToraSpeech.exe` | wx desktop app (windowed), same entry as upstream's exe |
| `ToraSpeech-DownloadModels.exe` | First-run model downloader (console) |
| `_internal/` | Shared Python runtime + libraries for all three exes (PyInstaller onedir) |
| `config/` | `app_settings.example.json` + `preset_messages.csv` only — never the developer's `app_settings.json` |
| `assets/`, `README.md`, `LICENSE`, `NOTICE`, `FIRST_RUN.txt` | External files the app/docs expect next to the exe |
| `vr_overlay/ToraSpeechOverlay.exe` | Upstream's prebuilt SteamVR overlay exe (+ its README / licenses) |
| `models/` | **Empty** subfolders (`tts/`, `chibi-yomi/`, `chibi-asr/`, `chibi-asr-v2/`) |

## Decisions

- **onedir, not onefile.** With torch in the dependency graph, onefile would
  extract ~1 GB to a temp dir on every launch (slow start, AV false positives).
  onedir starts fast and lets config/models live next to the exe, which is how
  `services/paths.py` resolves the app root when frozen.
- **Three exes, one folder.** The two app entry points (`web_main.py`,
  `app_main.py`) plus the downloader share one `_internal` via a single spec
  with `MERGE`, so torch is shipped once. The wx exe is windowed
  (`console=False`, upstream's choice); the Web host and the downloader keep a
  console so users can see the URL / download progress and errors.
- **Models are not baked in.** The maintainer's personal voice model
  (`models/tts/chibi-tts-shitora`) and local config must never be
  redistributed, and the official models are fetchable: the downloader exe
  wraps the existing `services.model_manager` machinery
  (`tools/download_models_fork.py`) and fetches chibi-yomi, chibi-tts,
  chibi-tts-torano, chibi-asr — plus chibi-asr-v2, which has no entry in
  upstream's `MODEL_DOWNLOAD_SPECS` and is fetched with `download_hf_file`
  directly. The package's example config defaults to `asr.engine = "v1"` and
  the `torano` voice, so a first-run user is fully functional with the
  official downloads alone; v2 is an opt-in flip in the config.
- **Spec deltas vs upstream `build/ToraSpeech.spec`:** extra entry points,
  `webui/static` datas, `collect_submodules` for the vendored `chibi_asr_v2`
  package and the first-party packages, and `openvr` (module + DLLs) for the
  fork's SteamVR controller PTT. `services/vr_ptt.py` degrades silently if
  OpenVR is unavailable, but the package ships it so VR PTT works when
  SteamVR is installed.
- PyInstaller is a **build-only** dependency: install it into the venv when
  building; it is not in `requirements.txt`.

## First-run experience (what a new user does)

1. Unzip, open the folder, run `ToraSpeech-DownloadModels.exe` once
   (downloads a few hundred MB of official models).
2. Run `ToraSpeechWeb.exe` and open http://127.0.0.1:8765/ in a browser
   (or run `ToraSpeech.exe` for the desktop window).
3. For VRChat/Discord, install VB-Cable separately and follow the routing
   diagram in the README. Additional voice models can be added from the
   Web UI's model-import controls.

## Distribution

The ZIP is built locally only. Publishing it (GitHub Releases, BOOTH, …) is a
separate step; the maintainer's fork repo tracks only the build assets in
this folder (`ToraSpeechFork.spec`, this file, `FIRST_RUN.txt`) and
`tools/build_release_fork.py` / `tools/download_models_fork.py`.
