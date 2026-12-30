# BrimPod

**🌐 語言切換：[English](README.md) · [简体中文](README.zh-CN.md) · [日本語](README.ja.md) · 繁體中文**

**BrimPod**（原名 *MyIsland*）是一款支援 **Windows** 與 **macOS** 的輕量級原生桌面靈動膠囊（Dynamic Capsule）系統監控、AI 開發工具額度追蹤與效率操控台。支援沿螢幕四邊懸浮貼靠，即時呈現硬體指標、AI 編程配額、同步歌詞媒體與無線周邊電量，滑鼠懸停絲滑展開 Bento 全能面板。

**目前原始碼版本：1.6.8** · Windows WPF（`.NET 8`）· macOS Avalonia 11（Apple Silicon 原生）· **內建四語言即時切換**（`繁體中文` / `简体中文` / `English` / `日本語`）

Windows 與 macOS 各自採用零配置（Zero-Allocation）原生自繪架構，共享 `src/Island.Core` 資料模型、讀數三態語意（`Reading<T>`）、硬體感測器護欄與崩潰防護（`ThermalSensorGuard` / `HardwareProbeGuard`）、2.4G HID 無線周邊協定引擎（`HidPeripheralProtocol`）、解析阻尼彈簧物理（`IslandMotion`）、同步歌詞引擎（`LyricsEngine`）、AI 開發工具額度與本機 Token 統計引擎（`AiQuotaEngine`）、按需版本檢測（`UpdateChecker`）、四語言本地化引擎（`I18n`）及唯讀外掛引擎（`JsonPluginEngine`）。

## 介面預覽

### 收起態膠囊（複合 / 時間天氣 / AI 額度巢狀環 / 媒體律動 / 靈動小形象）

![BrimPod 收起態膠囊總覽](docs/images/capsules.png)

### 展開態功能面板

| AI 開發工具額度與本機 Token 統計 | 系統監控與即時走勢 |
| :---: | :---: |
| ![AI 額度與 Token 統計面板](docs/images/panel-ai-quota.png) | ![系統監控面板](docs/images/panel-monitor.png) |

| 媒體控制與線上同步歌詞 | 無線周邊與電池電量 |
| :---: | :---: |
| ![媒體與同步歌詞面板](docs/images/panel-media.png) | ![裝置電量面板](docs/images/panel-devices.png) |

<details>
<summary>macOS 外接螢幕 DDC/CI 控制面板</summary>

![macOS 螢幕控制面板](docs/images/panel-screens.png)

</details>

## 下載

**最新公開版本 v1.6.7（Windows & macOS）**：<https://github.com/nightcat7788/BrimPod/releases/tag/v1.6.7>

| 產物 | 平台 | 說明 |
|---|---|---|
| `BrimPod-Setup-1.6.7.exe` | Windows (x64) | 官方自包含單檔安裝程式（約 60 MB；預設裝入 `Program Files`、設定免 UAC 管理員開機自啟，升級自動清理舊版散落 DLL） |
| `BrimPod-1.6.7-portable.zip` | Windows (x64) | 精簡自包含可攜版（約 60 MB，解壓僅 7 個檔案；放置於磁碟機根目錄下的獨立資料夾如 `C:\BrimPod` 同樣支援免 UAC 管理員自啟） |
| `BrimPod-1.6.7-macos-arm64.zip` | macOS (Apple Silicon) | 原生自包含 `BrimPod.app` 應用（macOS 13+，約 41 MB，免裝 .NET 執行階段），解壓後拖入 `/Applications`，詳見 [README-Mac.md](README-Mac.md) |
| `SHA256SUMS.txt` | — | 全平台產物 SHA256 校驗清單 |

> **macOS 首次開啟說明**：macOS 版本目前使用本機 ad-hoc 簽章，首次開啟若系統提示「已損毀」或「無法驗證開發者」，請在終端機執行以下指令解除隔離屬性：
> ```bash
> xattr -dr com.apple.quarantine /Applications/BrimPod.app
> ```

完整更新記錄請見 [CHANGELOG.md](CHANGELOG.md)。

## 核心特性

- **輸入法/大寫鎖瞬態提示、AirPods 三電量、瀏覽器頂欄避讓與倒數計時/農曆月曆（Windows & macOS）**：
  - 僅在中/英輸入法或 Caps Lock 切換時彈出 1.5 秒輕提示（收起態零常駐佔位）；支援 AirPods 左/右耳與充電盒 BLE 三電量與自訂低電告警門檻（`5%–50%`）、瀏覽器/WPS 標籤欄事件驅動避讓、按需倒數番茄鐘與監控頁下鑽陰陽雙曆節假日倒數，以及 AI 額度自訂預警/告警門檻與 TRAE / Kiro / GLM / MiMo 方案。

- **全螢幕自由拖曳定位、24px 邊緣智慧磁吸與智慧內向展開（Windows & macOS）**：
  - 收起態直接按住滑鼠左鍵（或展開態按住頂欄空白區）即可在多螢幕任意座標自由拖放懸浮，靠近螢幕四邊 `24px` 內或 Windows 工作列空隙時自動磁吸對齊；位於上半螢幕自動向下展開、下半螢幕自動向上展開永不出界，右鍵選單與設定中心支援一鍵「鎖定目前位置」與「重設位置（頂部置中）」。

- **雙端網路流量統計（歷史趨勢 + 網卡分項 + 應用流量榜）**：
  - 點擊監控頁流量盒（`統計 ›`）或網速區即可下鑽進入二級 Bento 統計視圖（支援 `Esc` / 滑鼠側鍵一鍵返回與兩步防誤觸清零）：提供 **今日 / 近 7 日 / 近 30 日** 每日上下行雙色柱狀趨勢圖（懸停檢視單日明細）、Wi-Fi / 有線實體網卡分項佔比、工作階段累計與今日峰值網速，以及按需取樣的 **`即時 | 累計` 應用流量榜**（收起態 `0%` 額外開銷；Windows 基於原生 `iphlpapi` EStats / 非管理員自動回退活躍連線數，macOS 基於 `nettop` 差分）。

- **雙端分層液態玻璃 UI、全原生 `pdh.dll` 低耗能與 67% 體積瘦身**：
  - 預凍結 `145°` 雙峰折光膠囊倒角、頂欄 6 頁籤連續彈性拉伸滑塊（支援滾輪打斷與按住橫滑）、媒體頁融合專輯封面主色的可微拖回彈播控鏡片與水滴拉伸滑桿/開關（內建四檔折光質感，靜止態 `0%` 額外 CPU）；Windows 安裝目錄由 `215 MB`（`285` 檔）縮減至 **`70.8 MB`（僅 `7` 個檔案）**。

- **雙端四語言免重啟即時切換（`繁體中文` / `简体中文` / `English` / `日本語`）**：
  - 預設自動跟隨系統語言，涵蓋 939+ 條全功能詞條，支援在雙端設定中心「外觀 → 介面語言」或系統匣／選單列子選單免關窗原地即時熱切換，嚴格保護使用者剪貼簿、歌詞、曲目與視窗標題原文不被改寫。

- **免 UAC 彈窗管理員開機自啟（Windows）**：
  - 安裝程式預設裝入 `C:\Program Files\BrimPod` 並註冊工作排程器 XML（`ONLOGON` + `HighestAvailable`），關閉筆電「電池供電禁啟 / 拔電源強殺」與「72 小時限時」，設為 `Priority=4` 正常行程與 I/O 優先順序。
  - 開啟後每次開機及平時手動雙擊桌面／開始功能表圖示均**免 UAC 彈窗直接以管理員身分啟動**（直接讀取 CPU/GPU/SSD 溫度，告別每次手動切換）；磁碟機根目錄獨立資料夾可攜版自動加固僅管理員可寫 NTFS ACL 並校驗完整祖先路徑無重解析點，杜絕本機提權風險。

- **收起態靈動瞬態通知與全螢幕遊戲 `<16ms` 秒隱**：
  - **Live Activity 瞬態通知**：音量調節、切歌、無線周邊低電（`≤20%`）、本機低電/高溫及 AI 額度觸及 `90%` 紅線時，膠囊自動彈簧撐開並在到期後平滑回彈。
  - **全螢幕自動隱藏**：Windows 接入 `SetWinEventHook` 即時捕捉前景視窗（`<16ms` 辨識獨佔與無邊框全螢幕遊戲）；macOS 透過 `NSWindow.collectionBehavior` 於全螢幕空間原生隱身。
  - **Apple Silicon 深度最佳化（macOS）**：約 `41 MB` 自包含非單檔應用包（免裝 .NET 執行階段，避開單檔宿主啟動崩潰並完整保留原生選單列圖示）、`island-thermal` 單次取樣（每 3 秒約 110 ms；原 `--serve` 常駐模式為穩定性已於 v1.4.6 退役，詳見 CHANGELOG）、`NSPasteboard.changeCount` O(1) 剪貼簿輪詢、120Hz 零抖動展開動畫與完整快速鍵（`⌘⌥M`/`D`/`S`、`1–6`/`Esc`），詳見 [README-Mac.md](README-Mac.md)。

- **AI 開發工具額度與本機 Token 統計（Windows & macOS）**：
  - 涵蓋 9 大工具：Claude Code、Codex、Kimi、OpenCode（含 OpenCode Go）、Antigravity（桌面偵測 + 本機 `transcript.jsonl` Token 統計 + 可選 `agy` CLI）、Qoder、WorkBuddy、MiniMax Code、ZCode。
  - 支援最多 4 欄並排卡片、依模型拆解今日/7日/30日明細與佔比條，以及最多 3 層同心巢狀環的收起態 `AI 額度` 膠囊；嚴格按需查詢（離開零背景請求），憑據經 Windows DPAPI / macOS Keychain 本機加密儲存。

- **10 套收起膠囊、8×9 多彩迷你小形象與全能效率台**：
  - 支援 10 套收起視圖與 8 款小形象 × 9 套多彩主題（含淺色底對比度自適應），整合線上同步歌詞（LRCLIB）、24 段即時音訊頻譜、剪貼簿工作台、檔案中轉站、macOS 外接螢幕 DDC/CI 亮度控制，以及主流 2.4GHz HID / 藍牙無線鍵鼠耳機電量讀取。

## 快速建置與測試

需要 **.NET 8 SDK**。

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

## 安全與授權

- 本專案**不包含也不散佈**任何未簽章核心驅動（如 `inpoutx64.dll`），Windows 溫度感測器依賴微軟簽章的 [PawnIO](https://pawnio.eu/) 驅動（相容 Win11 記憶體完整性）。
- 全部監控資料本機擷取，零遙測上傳。僅在以下五處按需連線：天氣（Open-Meteo 及未設城市時的 IP 城市定位）、目前播放曲目線上歌詞（LRCLIB）、展開監控頁期間每 3 秒對 `223.5.5.5` 的延遲測試、檢視 AI 額度頁/膠囊時的官方配額與每日一次 OpenRouter 公開單價表同步、以及手動點擊「檢查更新」時請求官方 GitHub Releases 介面。
- 第三方開源元件授權聲明見 [THIRD-PARTY-NOTICES.txt](THIRD-PARTY-NOTICES.txt)，本專案基於 [MIT License](LICENSE) 開源。
