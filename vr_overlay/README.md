# ToraSpeech VR Overlay

[ToraSpeech](../README.md) 向けの SteamVR オーバーレイ仮想キーボード（.NET 9 / DirectX 11 / OpenVR）です。  
SteamVR 空間内でテキスト入力（ひらがな・カタカナ・ローマ字・英数記号・定型文）と、音声出力・音声入力・OSC 送信・再生停止を操作できます。

---

## 前提環境

- Windows 10 / 11 (64-bit)
- SteamVR（PCVR 環境。Meta Quest 系は Virtual Desktop / Steam Link / Quest Link 経由で SteamVR を利用）
- 同梱の `ToraSpeechOverlay.exe` は自己完結型のため、**通常利用に .NET 環境の導入やビルドは不要**です
- ソースコードを改造・再ビルドする場合のみ：[.NET 9 SDK](https://dotnet.microsoft.com/download/dotnet/9.0)

---

## 主な機能

- **4 タブハイブリッド仮想キーボード（漢字変換なし・IME 不要）**
  - **50音（ひらがな／カタカナ切替）**：左から「あ か さ た な…」配列＋ `゛` `゜` `小` `ー` `、` `。` `？` `！` `空白`
  - **ローマ字**：物理キーボード準拠の段差付き QWERTY 配列＋リアルタイムかな／カナ変換
  - **英数記号**：段差付き QWERTY 英字（`z` 左に Shift 切替）・数字・基本記号
  - **定型文**：ToraSpeech 本体の `config/preset_messages.csv` と共有（最大 8 件）
- **誤爆防止ゾーニング**
  - 最上段に `音声出力` / `音声入力` / `OSC送信` / `再生停止` ｜ `≡ Grab で移動` / `位置リセット` を配置し、入力欄を挟んで下のキーボード領域から分離しています。
- **VR 空間内での操作完結**
  - **トリガー**：ボタン押下（左：シアン／右：オレンジの 3D レーザービーム＆ポインタ表示）
  - **Grab（グリップ）**：パネルにレーザーを当てて Grab を握ったまま空間内を自由に移動（つかみ中にスティック上下で遠近調整）
  - **手首ミニ開閉スイッチ**：手首を自分側へ向けた時だけ表示されるスイッチを反対の手のレーザーで押してキーボードを開閉
  - **コントローラーボタン開閉**：Quest `左 X 2回押し` 等、機種に合わせたプリセットで開閉
- **PC 設定画面（管理ウィンドウの「設定...」）**
  - ポインタ角度補正（Quest Touch / Pico 4 / Valve Index / HTC Vive / カスタム＋調整用常時ビーム表示）
  - コントローラー開閉ショートカット、パネル幅・呼び出し距離
  - 手首スイッチの有効化・左右手・配置プリセット・位置オフセット・回転角度（Pitch / Yaw / Roll）・サイズ（すべて即座に VR へ反映＆ `overlay_settings.json` へ自動保存）

---

## 起動方法

### 1. ToraSpeech 本体と連携して起動（推奨）

1. `launch_toraspeech.bat`（または `ToraSpeech.exe`）で ToraSpeech 本体を起動します。
2. 画面の **「VR オーバーレイ」** 欄にある **「VRオーバーレイ: OFF」** ボタンを押して **ON** にします。
3. **「オーバーレイ自動起動」** が ON になっていれば、同梱の `vr_overlay/ToraSpeechOverlay.exe` が自動起動し `ws://127.0.0.1:18765` で双方向同期します（OFF 時は連携ポートを閉じ、自動起動したオーバーレイも終了します）。

### 2. 単独起動（設定調整用）

```powershell
.\vr_overlay\launch_vr_overlay.bat
```

---

## ソースコードからの再ビルド（改造・開発者向け）

同梱の `ToraSpeechOverlay.exe`（自己完結・単一ファイル版）を更新する場合は、[.NET 9 SDK](https://dotnet.microsoft.com/download/dotnet/9.0) 環境で以下を実行します。

```powershell
dotnet publish .\vr_overlay\ToraSpeechOverlay.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true -p:DebugType=none -p:DebugSymbols=false -o .\vr_overlay
```

---

## 検証用コマンド

```powershell
# UI・入力・DirectX11・OpenVR DLL の自己テスト
.\vr_overlay\ToraSpeechOverlay.exe --self-test
```

---

## ライセンス

本モジュールのソースコードは ToraSpeech 本体と同じ **Apache License 2.0**（[../LICENSE](../LICENSE)）のもとで公開されています。  
利用しているサードパーティコンポーネント（OpenVR SDK / OVRSharp / Vortice.Windows / SharpGen.Runtime / .NET）のライセンス全文は [THIRD_PARTY_LICENSES.txt](THIRD_PARTY_LICENSES.txt) および [../NOTICE](../NOTICE) を参照してください。
