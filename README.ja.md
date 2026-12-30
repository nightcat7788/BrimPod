# BrimPod

**🌐 言語切替：[English](README.md) · [简体中文](README.zh-CN.md) · 日本語 · [繁體中文](README.zh-TW.md)**

**BrimPod**（旧称 *MyIsland*）は、**Windows** と **macOS** の両方に対応した軽量ネイティブなデスクトップ・ダイナミックカプセル（Dynamic Capsule）システムモニター、AI 開発ツールのクォータ・トークン追跡、および生産性コントロールデッキです。画面の端にスマートに配置され、CPU / GPU / メモリ / ディスク / 温度、AI コーディングツールの使用枠、同期歌詞付きメディア再生、ワイヤレス機器のバッテリー残量、ミニペットをリアルタイム表示し、ホバー操作で滑らかに Bento パネルへ展開します。

**現在のソースバージョン：1.6.8** · Windows WPF (`.NET 8`) · macOS Avalonia 11 (Apple Silicon ネイティブ) · **4言語リアルタイム切替対応**（`日本語` / `English` / `简体中文` / `繁體中文`）

両プラットフォームともゼロアロケーションのネイティブ描画エンジンを採用し、`src/Island.Core` でセンサー保護機構（`ThermalSensorGuard` / `HardwareProbeGuard`）、2.4GHz HID ワイヤレス周辺機器プロトコル（`HidPeripheralProtocol`）、解析的バネ物理演算（`IslandMotion`）、LRCLIB 同期歌詞エンジン（`LyricsEngine`）、AI クォータ＆ローカルトークン集計（`AiQuotaEngine`）、オンデマンド更新確認（`UpdateChecker`）、4言語ローカライズ基盤（`I18n`）を共有しています。

## プレビュー

### 折りたたみカプセル（複合 / 時計・天気 / 同心円 AI クォータリング / メディア波形 / ミニペット）

![BrimPod Collapsed Capsules](docs/images/capsules.png)

### 展開パネル（Bento コントロールデッキ）

| AI クォータ＆ローカルトークン統計 | システム監視＆リアルタイム推移 |
| :---: | :---: |
| ![AI Quota Panel](docs/images/panel-ai-quota.png) | ![System Monitor Panel](docs/images/panel-monitor.png) |

| メディア操作＆オンライン同期歌詞 | ワイヤレス周辺機器＆バッテリー残量 |
| :---: | :---: |
| ![Media Panel](docs/images/panel-media.png) | ![Devices Panel](docs/images/panel-devices.png) |

<details>
<summary>macOS 外部ディスプレイ DDC/CI 輝度・コントラスト制御</summary>

![macOS Display Control Panel](docs/images/panel-screens.png)

</details>

## ダウンロード

**最新公開リリース v1.6.8（Windows & macOS）**：<https://github.com/nightcat7788/BrimPod/releases/tag/v1.6.8>

| ファイル | 対応環境 | 説明 |
|---|---|---|
| `BrimPod-Setup-1.6.8.exe` | Windows (x64) | 公式単一ファイルインストーラー（約 60 MB・ランタイム同梱、`Program Files` 導入＋UAC なし管理者自動起動、旧 DLL 自動整理） |
| `BrimPod-1.6.8-portable.zip` | Windows (x64) | 軽量ポータブル版（約 60 MB・全7ファイル・ドライブ直下の専用フォルダ `C:\BrimPod` 等への配置で UAC なし管理者自動起動に対応） |
| `BrimPod-1.6.8-macos-arm64.zip` | macOS (Apple Silicon) | 自己完結型ネイティブ `BrimPod.app`（`macOS 13+`・約 41 MB、.NET ランタイム導入不要）、`/Applications` にドラッグして導入（詳細：[README-Mac.md](README-Mac.md)） |
| `SHA256SUMS.txt` | — | 全配布ファイルの SHA-256 チェックサム一覧 |

> **macOS 初回起動時のご案内**：現在ローカル ad-hoc 署名を使用しています。初回起動時に「壊れているため開けません」等が表示された場合は、ターミナルで隔離属性を解除してください：
> ```bash
> xattr -dr com.apple.quarantine /Applications/BrimPod.app
> ```

変更履歴の詳細は [CHANGELOG.md](CHANGELOG.md) をご覧ください。

## 主な機能

- **IME・Caps Lock トースト、AirPods 3部位残量、ブラウザ上部タブ回避、タイマー＆カレンダー（Windows & macOS）**：
  - 入力方式や Caps Lock 切替時のみ 1.5 秒の Live Activity 通知を表示（待機時専有なし）。AirPods 左右＆ケースの BLE 残量解析とカスタム低電アラート閾値（`5%–50%`）、ブラウザ／WPS タブバー自動回避、オンデマンド・ポモドーロタイマー＆月間カレンダーサブビュー、AI クォータのカスタム警告閾値および TRAE / Kiro / GLM / MiMo 対応を追加。

- **フリードラッグ配置・24px 画面端マグネット吸着・スマート内向き展開（Windows & macOS）**：
  - カプセル本体（または展開パネル上部バーの余白）を左ドラッグしてマルチモニター上の任意位置へ自由配置でき、画面端 `24px` 以内やタスクバー空き領域では自動吸着。画面下半分では上向きに展開して画面外はみ出しを防止し、右クリックや設定画面から「位置ロック」「上端中央へリセット」が1クリックで行えます。

- **ネットワーク通信量統計（日別推移・NIC 内訳・アプリ別ランキング）**：
  - モニター画面の通信量ボックス（`統計 ›`）または速度エリアをクリックしてドリルダウン表示（`Esc` で復帰・2段階誤操作防止リセット対応）。**今日 / 7日 / 30日** の日別送受信バーチャート（ホバーで日別詳細表示）、Wi-Fi / 有線 NIC 別シェア、ピーク速度、および展開時のみオンデマンド計測する **`リアルタイム | 累計` アプリ別通信量ランキング**（折りたたみ時の追加負荷 `0%`）を搭載。

- **リキッドガラス光学 UI・超低負荷ネイティブ PDH・導入サイズ 67% 削減**：
  - `145°` 凍結スペキュラベベル、速度に応じて伸縮する連続タブスライダー、アルバムアート色を反映するマイクロドラッグ対応メディアボタン、水滴伸縮スライダー／スイッチ（4段階の質感プリセット、待機時追加 CPU `0%`）を搭載。Windows 導入サイズは `215 MB`（285ファイル）から **`70.8 MB`（全7ファイル）** へ大幅軽量化。

- **4言語リアルタイム切替（`日本語` / `English` / `简体中文` / `繁體中文`）**：
  - OS の表示言語に自動追従し（939以上の全UI項目を網羅）、Windows / macOS 両方の設定画面やトレイ／メニューバーからウィンドウを閉じずに即座にホット切替可能（クリップボード履歴・歌詞・曲名・ウィンドウタイトル等のユーザーデータは一切変更しません）。

- **UAC ダイアログなしの管理者自動起動（Windows）**：
  - タスクスケジューラ XML（`ONLOGON` + `HighestAvailable`）により、ノート PC のバッテリー駆動制限や72時間強制終了を解除し、通常優先度（`Priority=4`）で起動。
  - ログイン時だけでなく、デスクトップ／スタートメニューのアイコンをダブルクリックした際も UAC なしで自動的に管理者起動し、CPU / GPU / SSD 温度をすぐ取得できます（管理者専用書き込み NTFS ACL・親フォルダ改ざん防止・再解析ポイント検証済み）。

- **Live Activity 通知＆フルスクリーンゲーム `<16ms` 即時非表示**：
  - **Live Activity**：音量変更、曲送り、周辺機器の低バッテリー（`≤20%`）、高温警告、AI クォータ `≥90%` 到達時にカプセルがバネアニメーションで展開・自動復帰。
  - **フルスクリーン自動回避**：Windows では `SetWinEventHook` により `<16ms` でフルスクリーン／ボーダレスゲームを検知して非表示化し、macOS では `NSWindow.collectionBehavior` によりフルスクリーン空間でネイティブに自動非表示となります。
  - **Apple Silicon 向け軽量・省電力最適化（macOS）**：約 `41 MB` の自己完結・非単一ファイルバンドル（.NET ランタイム導入不要、単一ファイルホスト由来の起動クラッシュを回避しつつメニューバーアイコンを正常表示）、`island-thermal` は都度起動サンプリング（3 秒ごとに約 110 ms。従来の `--serve` 常駐モードは安定性のため v1.4.6 で廃止、CHANGELOG 参照）、`NSPasteboard.changeCount` による O(1) クリップボード監視、120Hz スムーズ展開アニメーション、`⌘⌥M`/`D`/`S`・`1–6`・`Esc` ショートカットに対応（詳細：[README-Mac.md](README-Mac.md)）。

- **AI 開発ツールのクォータ＆トークン集計（Windows & macOS）**：
  - **9大ツール対応**：Claude Code、Codex、Kimi、OpenCode（OpenCode Go 含む）、Antigravity、Qoder、WorkBuddy、MiniMax Code、ZCode。
  - 最大4列の Bento カードとモデル別の今日 / 7日間 / 30日間トークン・コスト内訳、3重同心円リング表示に対応。完全オンデマンド通信＆認証情報は Windows DPAPI / macOS キーチェーンで暗号化保護。

- **10種のカプセル表示・8×9 ミニペット・オールインワン効率ツール**：
  - 24バンド波形＆LRCLIB 同期歌詞対応メディアプレーヤー、クリップボード履歴＋ファイルドロップトレイ、macOS 外部ディスプレイ DDC/CI 制御、2.4GHz HID / Bluetooth ワイヤレスマウス・キーボード・ヘッドセット残量取得を統合。

## ビルドとテスト

**.NET 8 SDK** が必要です。

```powershell
dotnet build Island.sln -c Release
dotnet run --project tests/Island.Tests -c Release
dotnet publish src/Island.App/Island.App.csproj -c Release -r win-x64 --self-contained true
```

macOS（Apple Silicon）：

```bash
bash packaging/macos/publish.sh publish/osx-arm64
bash packaging/macos/make-app.sh publish/osx-arm64 publish/osx-arm64
```

## セキュリティ・プライバシー・ライセンス

- 未署名のカーネルドライバ（`inpoutx64.dll` 等）は一切同梱せず、Windows の温度取得には Microsoft 署名済み [PawnIO](https://pawnio.eu/) ドライバを使用します。
- テレメトリ送信はゼロです。外部通信は天気（Open-Meteo）、同期歌詞（LRCLIB）、モニター画面表示中の `223.5.5.5` 遅延計測、AI クォータ画面表示時の公式 API 照会（および1日1回の OpenRouter 公開価格表同期）、手動クリック時の GitHub Releases 更新確認の5箇所のみに限定されています。
- サードパーティライセンスは [THIRD-PARTY-NOTICES.txt](THIRD-PARTY-NOTICES.txt)、本プロジェクトは [MIT License](LICENSE) の下で公開されています。
