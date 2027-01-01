# ToraSpeech（pipolll fork）

> **これは非公式フォークです。** 本家は [tlano-z/ToraSpeech](https://github.com/tlano-z/ToraSpeech)（作者：@TlanoAI）で、このフォークは pipolll が個人利用のために改造・メンテナンスしているものです。本家の作者とは関係ありません。

## 本家からの主な変更点

- **音声認識エンジン chibi-asr-v2 対応**：認識エンジンを chibi-asr-v2（Zipformer トランスデューサ）に切り替え可能にしました。発話の途中から部分的な認識テキストが得られるストリーミング認識に対応します。設定 `asr.engine` で従来の chibi-asr（v1）にも戻せます
- **WASAPI auto_convert**：入出力を WASAPI 共有モードのまま 24kHz で開けるようにし、デバイス経路の遅延を短縮（実測：PTT 約0.47秒／VAD 約0.84秒、2026-12-25 測定）
- **KVキャッシュ版ビームデコーダ**：chibi-asr のデコーダを KV キャッシュ化して高速化（出力が標準デコーダと一致することを検証済み）
- **投機デコード**：発話中に先行してデコードし、発話確定後の待ち時間を短縮
- **長文の分割合成**：一定文字数以上の文は分割して合成し、最初の音が出るまでの時間を短縮
- **Web UI**：ブラウザから操作できる画面を追加（後述）。「高度なオプション」タブ（認識・合成の調整項目）と、入力／出力の波形を同じ時間軸で並べて遅延を実測表示する「変換テスト」タブがあります
- **ボイスモデルの GUI インポート**：wx 版・Web UI の両方に「モデルを追加」ボタンを追加しました。フォルダ指定、または Hugging Face のリポジトリID指定で、配布されている chibi-tts モデルを取り込めます（従来どおり `models/tts/` へ手動でフォルダを置く方法も使えます）
- **グローバル PTT ホットキー**：既定は「無変換」キー。複合キーやマウスボタンへの変更も可能
- **VR向けPTT（SteamVRコントローラー）**：SteamVR 実行中、コントローラーのボタンを押している間だけマイクを開く PTT が使えます（設定 `vr_ptt`、既定は無効）。キーボードに触れない VR 中でも PTT 送信ができます
- **wx 版 UI のプレーンテーマとレイアウト変更**（音声まわりを上部に配置）

いずれも設定ファイル（`config/app_settings.json`）で切り替えでき、無効にすれば本家に近い挙動に戻せます。

## Web UI の起動と使い方

```
launch_toraspeech_web.bat
```

起動したらブラウザで http://127.0.0.1:8765/ を開いてください（wx 版アプリとは同時起動できません）。

基本的な使い方は wx 版と同じです。

- **音声入力**：マイクを選んで開始すると、認識した発話が変換されて出力されます。VAD（自動送信）／PTT の切り替えや、PTT ホットキーの設定もこの画面から行えます。
- **音声出力**：「モデル」と「話者」のプルダウンで読み上げの声を切り替えます。出力先デバイスのチェックもここで行います。
- **モデルの追加**：「モデルを追加」から、配布されている chibi-tts モデルを取り込めます。
  - 「フォルダから追加」：モデルのフォルダを選ぶと、中の `config.json` と `model.safetensors` を取り込みます。
  - 「HFから追加」：Hugging Face のリポジトリID（例：`uezo/maid-k2-3481-chibi-tts`）を入力すると、必要なファイルをダウンロードして取り込みます。
  - 取り込んだモデルは、再起動なしで「モデル」の一覧に現れます。従来どおり `models/tts/` へ手動でフォルダを置いて「モデル更新」を押す方法も使えます。
- **変換テスト**：「変換テスト」タブでは、入力／出力の波形を同じ時間軸で表示して、変換の遅延を実測できます。
- **テキスト送信**：入力したテキストをそのまま読み上げさせることもできます（定型文ボタンにも対応しています）。

## フォーク版の設定メモ

フォークで追加した主な設定キー（`config/app_settings.json`）です。

- `asr.engine`：音声認識エンジンの切り替え。`"v2"`＝chibi-asr-v2、`"v1"`＝従来の chibi-asr（このフォークの同梱設定では `"v2"` が選択されています）。変更後はアプリ／Web ホストの再起動が必要です。
- `asr.model_dir_v2`：chibi-asr-v2 のモデルフォルダ（既定：`models/chibi-asr-v2`）。
- `asr.v2_beam_size`：chibi-asr-v2 の探索ビーム数（同梱設定では `1`＝greedy。無音時の誤認が少なく、部分テキストが確定しやすい設定です）。
- `vr_ptt.enabled`：SteamVR コントローラー PTT の有効化（既定：`false`）。有効にすると、SteamVR が動いている間だけ自動で接続してコントローラーを監視します（SteamVR が無い環境では何もしません）。PTT として使うには `asr.mode` を `"ptt"` にしてください。利用には Python パッケージ `openvr` が必要です（`requirements.txt` に含まれます）。
- `vr_ptt.button`：PTT に使うボタン。`"trigger"`（既定）／`"grip"`／`"menu"`／`"a"`／`"touchpad"`／`"stick"` から選べます。
- `vr_ptt.controller`：使うコントローラー。`"either"`（既定）／`"left"`／`"right"`。

## サポートについて

個人の改造版のため、対応はベストエフォートです。Issue への返信や修正対応が遅れる、またはできない場合があります。メンテナンスには AI の支援を使っています。

## ライセンス

本家と同じ **Apache License 2.0** です（`LICENSE` / `NOTICE` を参照）。

---

以下は本家の README です。

# ToraSpeech

軽量ローカル音声合成 **[chibi-tts](https://github.com/simulacra-inc/chibi-tts)** とローカル音声認識 **[chibi-asr](https://github.com/simulacra-inc/chibi-asr)** を内蔵した、VRChat 向けのデスクトップ読み上げ＆疑似ボイスチェンジャーアプリです。

**GPU 不要（CPU のみで高速動作）**・**外部サーバー起動不要（アプリ単体完結）**で、入力テキストやマイク音声を合成音声へ変換し、仮想マイク（VB-Cable 等）とヘッドセットへ同時再生しながら VRChat の Chatbox へ OSC 送信できます。

---

## 主な機能

- **CPU のみで動作する高速ローカル TTS（`chibi-tts` + `chibi-yomi` 内蔵）**
  - 標準同梱の **[chibi-tts-torano](https://huggingface.co/tlano/chibi-tts-torano)**（話者: `torano`・既定）および公式 **[chibi-tts](https://huggingface.co/simulacra-inc/chibi-tts)**（話者: `yamato` / `mio`）により、起動直後から3話者を切替可能
  - `models/tts/` フォルダに自作・配布の `chibi-tts` モデルを追加するだけで、UI からモデル／話者を切替可能（exe 版でも追加可能）
  - 話速（`0.5x`〜`2.0x`）・2段階パイプライン先読みキュー・LRU 音声キャッシュ・再生停止／キュークリア対応
- **音声入力（疑似ボイスチェンジャー / `chibi-asr` 内蔵）**
  - 3モード切替：**自動送信（VAD）** / **PTT（グローバルキーまたはボタン長押し）** / **下書き（入力欄へ流し込み）**
  - 発話中リアルタイムプレビュー・VRChat `/chatbox/typing` 連動・音声出力中のマイクゲート（エコー防止）・読み上げ元（表示テキスト / カタカナ読み）切替・長話自動分割対応
- **複数音声出力デバイスへの同時再生**
  - 例：VB-Cable（VRChat のマイク入力へ）と自分のヘッドセット（モニター用）へ同時出力
  - UI の「デバイス設定...」からチェック選択・テスト再生・自動保存が可能
- **VRChat OSC 連携**
  - Chatbox 送信（`/chatbox/input`）・入力中通知（`/chatbox/typing`）
- **定型文ボタン**（`config/preset_messages.csv` から最大 8 件）
- **SteamVR オーバーレイ仮想キーボード（任意連携）**
  - SteamVR 空間内にひらがな／カタカナ／ローマ字／英数記号／定型文の仮想キーボード（漢字変換なし）と、音声出力・音声入力・OSC 送信・再生停止の操作パネルを表示可能
  - Grab（グリップ）移動＋スティック遠近調整、位置リセット、手首ミニ開閉スイッチ、コントローラーボタン開閉（Quest 左 X 2回押し等）、機種別ポインタ角度補正に対応
  - ToraSpeech 側の「VRオーバーレイ: ON/OFF」トグルで連携を制御（既定 OFF・ローカル `127.0.0.1` 通信のみ・待機時負荷ほぼゼロ）

---

## かんたんな使い方（BOOTH 配布の exe 版）

https://tlano.booth.pm/items/9498137

1. 配布 ZIP を任意のフォルダへ展開します（日本語や深いパスを避けると安心です）。
2. **`ToraSpeech.exe`** をダブルクリックして起動します。
   - ※ コード署名がないため、初回起動時に Windows SmartScreen の警告が出る場合があります。「詳細情報」→「実行」で起動してください。
3. **「音声出力」** 内の **「デバイス設定...」** から音声の出力先（例：VB-Cable Input と自分のイヤホン等）にチェックを入れ、**「保存して適用」** をクリックします。
4. VRChat 側で OSC を有効にします（`Action Menu` → `Options` → `OSC` → `Enabled`）。
5. テキストを入力して **`Ctrl + Enter`** で送信します。疑似ボイチェンを使う場合は **「音声入力: OFF」** ボタンをクリックして ON にします。

---

## VRChat との音声接続（VB-Cable の設定）

ToraSpeech の音声を VRChat のマイクへ届けるには、仮想オーディオデバイス（**[VB-CABLE](https://vb-audio.com/Cable/)** など）を導入して以下のように接続します。

![音声ルーティング全体図](docs/images/audio-routing.svg)

音声ルーティング全体図

### テキスト読み上げ時の経路
```text
[ToraSpeech（音声出力）] ──▶ CABLE Input ══(VB-Cable)══▶ CABLE Output ──▶ [VRChat のマイク]
         └──────────────▶ 自分のイヤホン / ヘッドセット（モニター用・任意）
```

### 疑似ボイチェン（音声入力）を使う場合の経路
```text
[PC マイク] ──▶ [ToraSpeech（音声入力 → 音声出力）] ──▶ CABLE Input ══▶ CABLE Output ──▶ [VRChat のマイク]
                                └──────────────────▶ 自分のイヤホン / ヘッドセット（モニター用・任意）
```

### 設定のポイント
- **ToraSpeech の出力先（「音声出力」→「デバイス設定...」）**: **`CABLE Input`** にチェックを入れます（自分の耳でも確認したい場合は、普段使っているイヤホン／ヘッドセットにも同時にチェックを入れます）。
- **VRChat 側のマイク設定（`Audio` → `Microphone`）**: **`CABLE Output`** を選択します。
- **ToraSpeech のマイク入力（「音声入力」→「音声入力設定...」）**: 普段使っている **自分の PC マイク** を選択します（`CABLE Output` を選ぶと合成音声を拾ってループするためご注意ください）。

---

## ソースコードから実行する場合（GitHub 版）

### 前提環境
- Windows 10 / 11 (64-bit)
- Python 3.11 または 3.12（または [uv](https://docs.astral.sh/uv/)）

### セットアップと起動
1. リポジトリを取得後、`setup.bat` を実行します（仮想環境作成・依存パッケージ導入・`chibi-tts-torano` / `chibi-tts` / `chibi-yomi` / `chibi-asr` のモデル取得を自動で行います）。
   ```powershell
   .\setup.bat
   ```
2. `launch_toraspeech.bat` で起動します。
   ```powershell
   .\launch_toraspeech.bat
   ```

### VR オーバーレイ機能を使う場合（任意・PCVR / SteamVR 向け）
- **前提環境**：SteamVR 経由の PCVR 環境（Meta Quest 系の場合は Virtual Desktop / Steam Link / Quest Link 経由で SteamVR 版 VRChat を起動していること）
- ビルド済みの実行ファイル（`vr_overlay/ToraSpeechOverlay.exe`・自己完結型）を同梱しているため、**利用するだけなら .NET 環境の導入やビルド作業は不要**です。
- ToraSpeech 画面の **「VR オーバーレイ」** 欄にある **「VRオーバーレイ: OFF」** ボタンを **ON** にすると、自動でオーバーレイが起動して双方向連携します（詳細は [vr_overlay/README.md](vr_overlay/README.md) を参照）。
- ソースコードを改造して再ビルドしたい場合のみ、[.NET 9 SDK](https://dotnet.microsoft.com/download/dotnet/9.0) を導入のうえ [vr_overlay/README.md](vr_overlay/README.md) の手順でビルドしてください。

---

## カスタムボイスモデルの追加方法（exe 版 / ソース版 共通）

`chibi-tts` 形式のチェックポイント（`model.safetensors` と `config.json` が入ったフォルダ）を持っていれば、以下の手順で追加できます。

1. `ToraSpeech.exe`（または `app_main.py`）と同じ階層にある **`models\tts\`** フォルダを開きます。
2. 追加したいモデルのフォルダをそのままコピーします。
   ```text
   models/
   ├─ tts/
   │  ├─ chibi-tts-torano/     ← 標準同梱モデル (torano / 既定)
   │  ├─ chibi-tts/            ← 標準同梱・公式モデル (yamato / mio)
   │  └─ my-custom-voice/      ← 追加したいモデルフォルダ
   │     ├─ config.json
   │     └─ model.safetensors
   ├─ chibi-yomi/
   └─ chibi-asr/
   ```
3. アプリの **「モデル更新」** ボタン（またはアプリ再起動）を押すと、**「モデル」**・**「話者」** ドロップダウンから切り替えられるようになります。

---

## ショートカットキー

- `Ctrl + Enter`: 送信（入力欄をクリア）
- `Ctrl + Shift + Enter`: 途中送信（入力欄を残して送信）
- `Ctrl + Shift + Backspace`: 入力欄クリア
- `Ctrl + Shift + X`: 再生停止 / キュークリア

---

## 設定ファイル

初回起動時に `config/app_settings.example.json` から `config/app_settings.json` が自動生成されます。

- `tts.model` / `tts.voice` / `tts.speed` / `tts.pitch_shift` / `tts.pitch_range`: 使用モデル・話者・ピッチ設定
- `asr.*`: マイク入力デバイス・VAD しきい値・PTT キー・先読み設定（UI の「音声入力設定...」からも編集可能）
- `audio.*`: 出力デバイス一覧・前後無音・正規化・出力ゲイン
- `osc.*`: VRChat OSC 送信先・Chatbox アドレス設定
- `vr_overlay.*`: VR オーバーレイの自動起動・ローカル WebSocket ポート・実行ファイルパス設定
- `config/preset_messages.csv`: 定型文ボタンの内容（VR オーバーレイの定型文タブとも共有）

---

## 注意事項

- ToraSpeech を起動したまま VR 機器やヘッドセットを接続・切り替えた場合、Windows 側のオーディオ構成変化を反映するため、メイン画面の **「デバイス再検出」** ボタン（または「デバイス設定...」「音声入力設定...」内の「一覧更新」）を押してください（音声入力が ON の場合は自動で再接続します）。
- 未接続の仮想オーディオデバイス（Oculus 等）にチェックが入っていると再生開始が遅くなる場合があります。使わないデバイスのチェックは外してご利用ください。
- 自家用ツールをベースに公開しているため、すべての PC 環境・オーディオ機器での動作を保証するものではありません。
- グローバル PTT キー検知に Windows 標準 API（`GetAsyncKeyState`）を使用しているため、セキュリティソフトによっては exe 版が誤検知される場合があります。ソースコードはすべて公開しています。

---

## ライセンス・クレジット

- 本ソフトウェアおよび同梱ボイスモデル **[chibi-tts-torano](https://huggingface.co/tlano/chibi-tts-torano)** は **Apache License 2.0** のもとで公開されています（詳細は [LICENSE](LICENSE) および [NOTICE](NOTICE) を参照）。
- 音声合成・読み解析・音声認識エンジンには [simulacra-inc/chibi-tts](https://github.com/simulacra-inc/chibi-tts) / [chibi-yomi](https://github.com/simulacra-inc/chibi-yomi) / [chibi-asr](https://github.com/simulacra-inc/chibi-asr)（Apache-2.0）を利用しています。
- 同梱話者 `torano`・`yamato`・`mio` はいずれも実在の人物の録音ではなく、`Irodori-TTS v4.1-Small`（MIT）でテキストキャプションから生成された合成音声を教師データとして学習されています。
- VR オーバーレイ機能（`vr_overlay/`）では [OpenVR SDK](https://github.com/ValveSoftware/openvr)（BSD-3-Clause）、[OVRSharp](https://github.com/OVRTools/OVRSharp)（MIT）、[Vortice.Windows](https://github.com/amerkoleci/Vortice.Windows)（MIT）、[SharpGen.Runtime](https://github.com/SharpGenTools/SharpGenTools)（MIT）を利用しています（詳細は [NOTICE](NOTICE) および [vr_overlay/THIRD_PARTY_LICENSES.txt](vr_overlay/THIRD_PARTY_LICENSES.txt) を参照）。
