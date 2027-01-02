# ToraSpeech（pipolll フォーク）

[TlanoAI さんの ToraSpeech](https://github.com/tlano-z/ToraSpeech) の**非公式フォーク**です。マイクの声を認識してテキスト化し、別の声で読み上げ直すことで疑似ボイスチェンジャーとして使うアプリで、このフォークでは音声認識エンジンの差し替えと、VRChat 利用者向けの使い勝手の改善を行っています。

- 本家リポジトリ： https://github.com/tlano-z/ToraSpeech
- このフォーク： https://github.com/pipolll/ToraSpeech

## 本家との違い（このフォークの変更点）

- **音声認識に chibi-asr-v2 を追加**：[simulacra-inc/chibi-asr-v2](https://huggingface.co/simulacra-inc/chibi-asr-v2)（Zipformer トランスデューサ）を選べるようにしました。話している途中から文字が流れるストリーミング認識に対応し、設定 `asr.engine` で従来エンジン（v1）と切り替えられます
- **GUI から TTS モデルを追加可能**：モデルの選択プルダウンの近くから、フォルダの取り込みと Hugging Face リポジトリ指定の2通りで、その場でモデルを追加できます（従来はコマンドラインでのダウンロードか手動配置が必要でした）
- **VR コントローラーで PTT**：SteamVR のコントローラーボタンを押している間だけマイクを開く push-to-talk に対応しました（キーボードが触れない VR 中でも使えます）
- **音声ルーティング全体図**：マイクから VRChat／Discord までの配線を1枚の図で README に追加しました（下記）
- **Windows exe パッケージ**：Releases で配布しています（下記）

## 遅延について（実測）

- 発話を終えてから変換音声が出るまで：**約0.55秒**（chibi-asr-v2 使用時、本番構成での実測 0.5516秒）
- 変換テスト画面の遅延表示では約219ミリ秒（エンジン内部の処理区間の表示）
- 本方式は「音声認識 → テキスト → 音声合成」の再合成型です。変換が始まるのは一文が確定してからなので、相手に届くまでの時間は **「その文を話す時間 ＋ 約0.55秒」** になります

## 使い方のコツ

- **文は短めに区切って話す** のがおすすめです。一文が長いと、言い終わるまで変換が始まらないため、短い文の積み重ねのほうが応答が速く感じられます
- 文と文の間に短い間（0.3秒ほど）を置くと、文の区切りが判定されやすくなります
- PTT（プッシュ・トゥ・トーク）を使うと、話し終わりの無音判定を待たずに区切れるため、その分だけ短くなります

## 入手方法

### exe 版（おすすめ）

[Releases（2027.01.01-fork）](https://github.com/pipolll/ToraSpeech/releases/tag/2027.01.01-fork) から `ToraSpeech-fork.zip` をダウンロードして解凍してください。

1. `ToraSpeech-DownloadModels.exe` を1回実行すると、公式モデル（chibi-asr-v2 を含む）が自動で取得されます
2. `ToraSpeechWeb.exe` を起動し、ブラウザで http://127.0.0.1:8765/ を開きます（wx 版は `ToraSpeech.exe`）

※ 署名のない exe のため、初回起動時に Windows SmartScreen の警告が出る場合があります。

### ソースから

```
git clone https://github.com/pipolll/ToraSpeech.git
```

セットアップの手順は本家に準拠します（本家 README のセットアップ節を参照）。Web UI は `launch_toraspeech_web.bat` からも起動できます。

## 使い方

### モデルの追加

Web UI／wx 版のどちらでも、話者・モデルの選択まわりから追加できます。

- **フォルダから取り込む**：「モデルの追加」で、モデルフォルダを選んで取り込みます
- **Hugging Face から**：リポジトリ ID（例：`作者名/モデル名`）を指定するとダウンロードして取り込みます
- **手動配置**：`models/tts/` の下にモデルフォルダを置くと、再スキャンで選択肢に現れます

取り込んだモデルは再起動なしで選択できます。

### 音声ルーティング（VRChat／Discord）

![音声ルーティング全体図](docs/images/audio-routing.svg)

- ToraSpeech の入力デバイスに**実マイク**、出力デバイスに **CABLE Input (VB-Audio Virtual Cable)** を選びます
- VRChat／Discord 側のマイクには **CABLE Output** を選びます（VB-Cable のインストールが別途必要です）
- Discord 側のノイズ抑制・エコー除去・自動ゲインは OFF にし、ゲート（PTT／VAD）はどちらか片方だけにすると安定します
- 自分の変換声を聴きたい場合は、出力デバイスにヘッドホンを追加する方法があります

### VR コントローラー PTT

設定で以下を有効にすると、SteamVR のコントローラーボタン（既定はトリガー）を押している間だけマイクが開きます。

- `vr_ptt.enabled` を `true` にする
- **`asr.mode` を `"ptt"` にする**（PTT は mode が ptt のときだけ効きます）

ボタンは `vr_ptt.button`（trigger／grip／menu／a／touchpad／stick）、持ち手は `vr_ptt.controller`（left／right／either）で選べます。SteamVR が起動していないときは何もしません。

## 設定メモ（フォークで追加したキー）

| キー | 既定値 | 説明 |
|---|---|---|
| `asr.engine` | `"v1"` | 音声認識エンジン。`"v2"` で chibi-asr-v2 になります |
| `asr.model_dir_v2` | （自動） | chibi-asr-v2 のモデルフォルダ |
| `asr.v2_beam_size` | `1` | v2 のビーム幅。1 は greedy 動作で、無音時の幻覚が出にくい推奨値です |
| `vr_ptt.enabled` | `false` | VR コントローラー PTT の有効化 |
| `vr_ptt.button` | `"trigger"` | PTT に使うコントローラーボタン |
| `vr_ptt.controller` | `"either"` | 対象の持ち手（left／right／either） |

その他の設定キーについては、本家 README の設定リファレンスを参照してください。

## 本家について

原作者は TlanoAI さんです。アプリ本体の詳細なドキュメント（対応機能、OSC 連携、VR オーバーレイなど）は本家リポジトリにあります。

- 本家： https://github.com/tlano-z/ToraSpeech

## ライセンス

Apache License 2.0（本家に準拠します）。使用するモデルや音声素材のライセンスは、それぞれの配布元の条件に従ってください。
