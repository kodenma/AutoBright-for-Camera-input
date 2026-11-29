# AutoBright for Camera input

Webカメラの映像から周囲の環境照度を推定し、内蔵ディスプレイおよび外部モニターの画面輝度を自動調整する Windows 向け常駐ユーティリティです。本ソフトウェアは AI（Gemini）を使用して作成しています。  
A lightweight Windows tray utility that estimates ambient light from your webcam feed and automatically adjusts the brightness of built-in and external displays. This software was created using AI (Gemini).

[日本語](#日本語) | [English](#english)

---

<a id="日本語"></a>
## 日本語

### 概要
環境光センサーを搭載していないノートPCやデスクトップPCでも、既存のWebカメラを利用して画面の明るさを自動調整できます。  
**v2.0.0** では、Media Foundation のフレーム単位露出メタデータ（`MFSampleExtension_CaptureMetadata`: 露出時間・ISO感度・ゲイン）を用いた**物理照度（EV100）ベースのハイブリッド推定**と、**Windows ロック画面での自動無効化（Windows Hello 顔認証との競合防止）**に対応しました。メタデータ非対応カメラでも、フォーマット一貫性・エッジ除外を備えた画像ベース推定へ自動フォールバックするため、幅広い PC・Webカメラで安定して動作します。

### 主な機能
- **ハイブリッド環境照度推定（物理露出メタデータ＋画像解析フォールバック）**
  - フレームごとの露出時間（`MF_CAPTURE_METADATA_EXPOSURE_TIME`）と ISO 感度（`MF_CAPTURE_METADATA_ISO_SPEED` / `ISO_GAINS`）からカメラの自動露出（AE/AGC）補正を打ち消した相対 `EV100` を算出し、暗所から直射日光まで広ダイナミックレンジで高精度に推定します。
  - メタデータ非対応カメラでは、空間重み付け（画面上部環境を重視し、モニター光が当たりやすい中央下部の人物領域の重みを低減）・IEC sRGB リニア変換・フォーマット別レンジ正規化（Full/Limited Range）・隣接1pxノイズ解析を用いた画像ベース推定へ自動フォールバックします。
  - 間欠計測モードでは適応型 AE 収束待ちにより、カメラ起動直後の露出未収束フレームによる誤判定を抑制します。
- **Windows ロック画面・スリープ時の自動停止（Windows Hello 共存対応）**
  - Windows のロック画面（`Win+L`）・スリープ・画面オフ・UAC セキュアデスクトップを検知すると即座にカメラを解放し、ロック解除（アンロック）されるまでカメラへアクセスしません。
  - 画面オン復帰時でもロック画面中であれば待機を維持するため、内蔵 RGB/IR 複合カメラを使用する **Windows Hello 顔認証** との競合を防ぎます。
  - ログイン中に他カメラアプリ等から排他制御要求があった場合も、カメラを譲って一定時間バックオフ待機します。
- **内蔵ディスプレイ・外部モニター両対応**
  - 内蔵ディスプレイ（WMI）および外部モニター（DDC/CI）を個別に有効／無効設定でき、モニターごとの輝度オフセット（%）補正が可能です。
- **インタラクティブな輝度カーブ設定 & 履歴グラフ**
  - ドラッグで調整、ダブルクリックで点追加、右クリックで点削除ができる対数軸輝度カーブエディタをカメラごとに保存。
  - 過去5分間の照度スコアと画面輝度の推移グラフをリアルタイム表示。
  - 現在の計測ステータスに推定方式・露出時間（ms）・ISO・EV100 を表示します。
- **手動輝度変更時の自動一時停止 & トレイ状態表示**
  - キーボードや Windows のスライダーから手動で輝度を変更すると自動検知して一時停止し、カメラを解放します。
  - 一時停止中はシステムトレイアイコンの右下に**赤い停止マーク**が表示され、トレイメニューや設定画面からワンクリックで再開できます。
- **低負荷・省電力設計（Windows 11 効率モード対応）**
  - トレイ常駐時は Windows 11 の **EcoQoS（効率モード）** を有効化し、LPEコア / Eコアを優先利用してバックグラウンド負荷を抑えます。
  - `ArrayPool` によるゼロアロケーション画像解析と、ウィンドウ非表示時の UI 更新停止によりメモリ消費を最小化しています。
- **柔軟なカメラ設定**
  - 計測モード切替（間欠計測モード／連続撮影モード）
  - 解像度選択（初期値は最大画角アスペクト比の中で最小解像度を自動選択）
  - フリッカー対策周波数設定（`Auto` ※非対応時は `50Hz` へ自動フォールバック / `50Hz` / `60Hz`）
  - 取得照度・画面輝度それぞれの鈍化フィルター（1〜10段階）
- **その他**
  - 8言語対応（日本語 / English / 中文 / हिन्दी / Español / Français / العربية / Русский）
  - Windows スタートアップ登録（タスクトレイ常駐起動）
  - ポータブル構成（設定ファイル `config.json` は実行ファイルと同じフォルダに保存）
  - デバッグモード（有効時のみ、実行ファイル直下の `log` フォルダへ `.log` と測定フレーム画像を保存）

### 更新履歴
- **v2.0.0**
  - Windows ロック画面・セキュアデスクトップ・スリープ時の自動無効化と即時カメラ解放に対応（Windows Hello 顔認証との競合防止）。
  - 他プロセスによる排他制御要求検知時のカメラ解放＋バックオフ待機を追加。
  - 照度推定アルゴリズムを刷新：`MFSampleExtension_CaptureMetadata`（露出時間・ISO感度）を用いた物理 `EV100` ハイブリッド推定、NV12/YUY2/BGRA8 および Full/Limited Range のフォーマット一貫性修正、エッジ除外ノイズ推定・孤立櫛歯ギャップ判定・適応型 AE 収束待ちを実装。
  - ステータス表示およびデバッグログに推定方式・露出時間・ISO・EV100 を追加（8言語対応）。
- **v1.0.0**
  - 初回リリース。

### 動作環境
- Windows 10 / Windows 11（64-bit）
- PC 内蔵カメラまたは USB Webカメラ
- 外部モニターの輝度制御を行う場合は、モニター本体メニュー（OSD）で **DDC/CI** を有効にしてください。

### ダウンロード・使い方
1. [Releases](https://github.com/kodenma/AutoBright-for-Camera-input/releases) ページから最新版の `AutoBrightnessApp.exe`（または ZIP ファイル）をダウンロードし、任意のフォルダに配置します。
2. `AutoBrightnessApp.exe` を起動します。
   - ※ 個人開発の未署名バイナリのため、初回起動時に Windows SmartScreen の警告が表示される場合があります。内容を確認のうえ「詳細情報」→「実行」で起動してください。
3. 初回起動時の概要・注意事項に同意すると、タスクトレイに常駐して計測を開始します。
4. タスクトレイのアイコンを**左クリック**（または右クリック →「設定画面を開く」）して、使用カメラ・解像度・輝度カーブ・対象モニターを調整し、**「設定を保存して適用」**を押してください。

### ソースからのビルド
.NET 10 SDK（Windows Desktop ワークロード）が必要です。

```powershell
git clone https://github.com/kodenma/AutoBright-for-Camera-input.git
cd AutoBright-for-Camera-input
dotnet publish AutoBrightnessApp/AutoBrightnessApp.csproj -c Release -r win-x64 -o .\Publish
```

### 注意事項・免責事項
- **他のカメラアプリ・Windows Hello への影響**  
  ロック画面およびセキュアデスクトップ中は自動的にカメラを解放するため Windows Hello ロック解除と共存しやすくなっていますが、ログイン後の認証画面や Zoom / Microsoft Teams などの他カメラアプリと同時使用した際（特に連続撮影モード時）は、環境によって動作に影響を与える場合があります。
- **デバッグモードの取り扱い**  
  デバッグモードを有効にすると、測定に使用したカメラ画像が実行ファイルと同じ場所の `log` フォルダに保存されます。ログやフォルダを共有する際は撮影画像の取り扱いにご注意ください。
- **免責事項**  
  本ソフトウェアは現状のまま（AS IS）提供されます。本アプリの使用または使用不能によって生じた PC の誤動作、画面表示や設定の不具合、データの消失・破損その他いかなる損害についても、開発者は一切の責任を負いません。

---

<a id="english"></a>
## English

### Overview
**AutoBright for Camera input** brings automatic ambient brightness control to Windows laptops and desktops without dedicated light sensors by using a standard webcam.  
Starting with **v2.0.0**, it features a **hybrid physical illuminance estimator** using per-frame Media Foundation capture metadata (`MFSampleExtension_CaptureMetadata`: exposure time, ISO speed, and gains) to cancel out camera Auto-Exposure (AE/AGC), along with **automatic suspension on the Windows lock screen** to avoid conflicting with **Windows Hello** facial recognition. On webcams without capture metadata, it seamlessly falls back to a format-consistent image-based estimator.

### Key Features
- **Hybrid Ambient Illuminance Estimation (Physical Exposure+ISO + Image Fallback)**
  - Reads per-frame `MF_CAPTURE_METADATA_EXPOSURE_TIME` and `MF_CAPTURE_METADATA_ISO_SPEED` / `ISO_GAINS` to compute physically grounded relative `EV100`, accurately tracking ambient light from dim rooms to bright sunlight even when camera AE keeps frame luminance flat.
  - Automatically falls back to an improved pixel-statistics engine (environment-weighted trimmed linear luminance with lower-center person suppression, IEC sRGB linearization, Full/Limited nominal-range normalization across NV12/YUY2/BGRA8, and edge-rejected 1px noise estimation) on cameras without capture metadata.
  - Adaptive AE convergence warmup in interval capture mode avoids cold-start exposure glitches.
- **Lock Screen & Sleep Auto-Pause (Windows Hello Friendly)**
  - Automatically pauses and immediately releases the camera upon Windows lock (`Win+L`), sleep/suspend, display-off, or UAC secure desktop, and stays idle on wake until the session is unlocked so **Windows Hello** facial recognition can access the sensor freely.
  - Yields the camera with a backoff cooldown if another app requests exclusive camera control.
- **Built-in & External Monitor Support**
  - Controls laptop internal displays via **WMI** and external monitors via **DDC/CI**, with per-display enable/disable toggles and brightness offset (%) tuning.
- **Interactive Brightness Curve & History Chart**
  - Drag points to adjust, double-click to add, right-click to remove (saved per camera profile on a logarithmic perceptual axis).
  - Real-time 5-minute history graph showing filtered illuminance score and target display brightness.
  - Displays live estimation mode, exposure time (ms), ISO, and EV100 in the status panel.
- **Auto-Pause on Manual Brightness Adjustment**
  - Automatically detects manual brightness changes (via WMI event watcher and DDC/CI polling), pauses auto-adjustment, and releases the camera.
  - Displays a small **red stop badge** on the bottom-right corner of the system tray icon while paused.
- **Low-Overhead Background Operation (Windows 11 EcoQoS)**
  - Enables Windows 11 **Efficiency Mode (EcoQoS)** when minimized to the system tray to prioritize LPE/E-cores.
  - Zero-allocation frame buffer reuse (`ArrayPool<byte>`) and zero UI-thread wakeups while hidden in the tray.
- **Flexible Camera & Filter Controls**
  - Interval capture mode or Continuous capture mode.
  - Resolution selector (defaults to the lowest resolution within the widest sensor aspect ratio).
  - Anti-flicker powerline frequency (`Auto` with automatic `50Hz` fallback / `50Hz` / `60Hz`).
  - Independent smoothing filters (1–10) for input illuminance and output brightness fade.
- **Additional Utilities**
  - 8-language UI (English, Japanese, Chinese, Hindi, Spanish, French, Arabic with RTL support, Russian).
  - Optional Windows startup registration (launches silently in the system tray).
  - Portable configuration (`config.json` stored alongside the executable).
  - Optional Debug Mode saving `.log` files and captured frames to a local `log` folder.

### Changelog
- **v2.0.0**
  - Added automatic camera release and pause on Windows lock screen, secure desktop, and system suspend to prevent conflicts with Windows Hello facial recognition.
  - Added exclusive-control preemption detection with automatic yield and backoff cooldown.
  - Overhauled illuminance estimation with hybrid physical `EV100` (`MF_CAPTURE_METADATA_EXPOSURE_TIME` + `ISO_SPEED`), Full/Limited range & NV12/YUY2/BGRA8 consistency fixes, edge-rejected noise estimation, isolated comb-gap detection, and adaptive AE warmup.
  - Added live mode/exposure/ISO/EV100 telemetry to status UI and debug logs across all 8 languages.
- **v1.0.0**
  - Initial release.

### Requirements
- Windows 10 / Windows 11 (64-bit)
- Built-in webcam or USB webcam
- **DDC/CI** enabled in your external monitor's OSD menu (for external display control)

### Installation & Usage
1. Download the latest release from [Releases](https://github.com/kodenma/AutoBright-for-Camera-input/releases) and extract `AutoBrightnessApp.exe` to any folder.
2. Launch `AutoBrightnessApp.exe`.
   - *Note: Because the binary is unsigned, Windows SmartScreen may show a warning on first launch. Click **More info** → **Run anyway** if you choose to proceed.*
3. Accept the initial overview and disclaimer to start monitoring in the system tray.
4. Left-click the tray icon (or right-click → **Open Settings**) to configure your camera, resolution, brightness curve, and displays, then click **Save & Apply**.

### Build from Source
Requires the **.NET 10 SDK** (Windows Desktop workload).

```powershell
git clone https://github.com/kodenma/AutoBright-for-Camera-input.git
cd AutoBright-for-Camera-input
dotnet publish AutoBrightnessApp/AutoBrightnessApp.csproj -c Release -r win-x64 -o .\Publish
```

### Important Notices & Disclaimer
- **Camera Apps & Windows Hello**: The app automatically releases the camera while the Windows lock screen or secure desktop is active to avoid interfering with Windows Hello sign-in. However, simultaneous use with in-session camera apps (Zoom, Microsoft Teams, etc.) or in-session authentication prompts—especially in Continuous Capture Mode—may still affect camera availability on some devices.
- **Debug Mode Privacy**: When Debug Mode is enabled, captured webcam frames are saved to the `log` folder next to `AutoBrightnessApp.exe`. Be careful not to share unintended images.
- **Disclaimer**: This software is provided "as is", without warranty of any kind. The author assumes no liability for any PC malfunction, unexpected display behavior, data loss, or any other damages arising from the use of this application.

---

## License
MIT License  
Author: [kodenma](https://github.com/kodenma)
