# BrimPod

**🌐 Language: English · [简体中文](README.zh-CN.md) · [日本語](README.ja.md) · [繁體中文](README.zh-TW.md)**

**BrimPod** *(formerly MyIsland)* is a lightweight, native Dynamic Island hardware monitor, AI developer quota tracker, and productivity capsule for **Windows** and **macOS**. Docked along your screen edge, it renders live CPU/GPU/RAM/Disk/Temp telemetry, AI coding tool quotas, media playback with synced lyrics, wireless peripheral battery levels, and an interactive mini pet—expanding smoothly on hover into a full Bento control deck.

**Current Source Version: 1.6.8** · Windows WPF (`.NET 8`) · macOS Avalonia 11 (Apple Silicon Native) · **4 UI Languages** (`English` / `简体中文` / `日本語` / `繁體中文`)

Both platforms feature zero-allocation custom vector rendering while sharing `src/Island.Core` for tri-state sensor models (`Reading<T>`), crash-safe thermal guardrails (`ThermalSensorGuard` / `HardwareProbeGuard`), 2.4GHz HID wireless battery protocols (`HidPeripheralProtocol`), analytic damped spring physics (`IslandMotion`), LRCLIB synced lyrics (`LyricsEngine`), AI tool quota & local session token accounting (`AiQuotaEngine`), on-demand release checking (`UpdateChecker`), 4-language live localization (`I18n`), and read-only JSON card plugins (`JsonPluginEngine`).

## Preview

### Collapsed Capsules (Combo / Time & Weather / Nested AI Quota Rings / Media Wave / Mini Pet)

![BrimPod Collapsed Capsules](docs/images/capsules.png)

### Expanded Bento Panels

| AI Quota & Local Token Accounting | System Monitor & Live Sparklines |
| :---: | :---: |
| ![AI Quota & Token Panel](docs/images/panel-ai-quota.png) | ![System Monitor Panel](docs/images/panel-monitor.png) |

| Studio Media Player & Synced Lyrics | Wireless Peripherals & Battery |
| :---: | :---: |
| ![Media & Lyrics Panel](docs/images/panel-media.png) | ![Device Battery Panel](docs/images/panel-devices.png) |

<details>
<summary>macOS External Display DDC/CI Control Panel</summary>

![macOS Display Control Panel](docs/images/panel-screens.png)

</details>

## Download

**Latest Published Release v1.6.8 (Windows & macOS)**: <https://github.com/nightcat7788/BrimPod/releases/tag/v1.6.8>

| Asset | Platform | Notes |
|---|---|---|
| `BrimPod-Setup-1.6.8.exe` | Windows (x64) | Official self-contained single-file installer (~60 MB; installs to `Program Files`, configures UAC-free Admin startup, and cleans up legacy loose DLLs on upgrade) |
| `BrimPod-1.6.8-portable.zip` | Windows (x64) | Compact self-contained portable archive (~60 MB, 7 files; supports UAC-free Admin startup when placed in a dedicated top-level folder such as `C:\BrimPod`) |
| `BrimPod-1.6.8-macos-arm64.zip` | macOS (Apple Silicon) | Self-contained native `BrimPod.app` bundle (`macOS 13+`, ~41 MB, no .NET runtime install required), drag into `/Applications` — see [README-Mac.md](README-Mac.md) |
| `SHA256SUMS.txt` | — | SHA-256 checksums for all release artifacts |

> **macOS First Launch Note**: `BrimPod.app` currently uses local ad-hoc code signing. If Gatekeeper reports the app as "damaged" or from an "unidentified developer", strip the quarantine attribute once in Terminal:
> ```bash
> xattr -dr com.apple.quarantine /Applications/BrimPod.app
> ```

See [CHANGELOG.md](CHANGELOG.md) for full release notes.

## Key Features

- **IME / Caps Lock Toasts, AirPods 3-Part Battery, Smart Browser Tab Avoidance, Countdown & Lunar Calendar (Windows & macOS)**:
  - **1.5s Transient IME & Caps Lock Toasts**: Zero collapsed-capsule footprint—briefly pops a Live Activity badge only on real IME or Caps Lock changes (silent during fullscreen).
  - **AirPods BLE 3-Part Battery & Custom Alert Thresholds**: Parses Apple Continuity BLE broadcasts for Left / Right / Case battery & charging states with customizable low-battery thresholds (`5%–50%`).
  - **Smart Browser/WPS Tab-Bar Avoidance**: Event-driven top-capsule offset around Chrome / Edge / Brave / Firefox / 360 / WPS top tab strips (zero background polling).
  - **Pomodoro Countdown & Lunar Calendar Sub-View**: Zero-idle-footprint on-demand countdown (`⏱ mm:ss` + clickable `Dismiss` / `Restart` finish banner) and a zero-dependency monthly lunar/holiday countdown sub-view nested under Monitor (no 7th tab).

- **Free-Drag Positioning, 24px Magnetic Edge Snap & Smart Inward Expansion (Windows & macOS)**:
  - Left-drag the collapsed capsule directly (or drag any blank area on the expanded panel's top bar) to float freely anywhere across multi-DPI monitors (`Edge = "free"`), automatically snapping when within `24 DIP` of a screen edge or Windows taskbar gap; expands downward in the upper half of the screen and upward in the lower half without clipping, with 1-click **Lock Position** and **Reset to Top Center**.

- **Network Traffic Statistics & Per-App Leaderboard (Windows & macOS)**:
  - Drill down directly from the Monitor tab's traffic card (`Stats ›`) into a Bento analytics view with `Today / 7d / 30d` period switching, 60-day atomic persistence, hoverable daily download/upload bar charts, physical Wi-Fi / Ethernet NIC breakdown, peak speed tracking, two-step accidental-reset protection, and an on-demand (`0%` collapsed overhead) `Live | Total` application traffic leaderboard (`iphlpapi` TCP EStats / connection fallback on Windows, `nettop` delta tracking on macOS).

- **Layered Liquid Glass Optics & Ultra-Low Footprint (Windows & macOS)**:
  - **Layered Liquid Glass UI**: Pre-frozen `145°` dual-lobe specular bevels, interruptible velocity-stretching tab rail pill (`GlassTabRail`), album-tinted micro-draggable media lenses (`GlassPress`), and droplet-stretching sliders/switches with 4 reflection presets (`Soft` / `Subtle` / `Crystal` / `Off`) and `0%` idle CPU overhead.
  - **Native `pdh.dll` & 67% Smaller Install**: Pure native `pdh.dll` telemetry (`<1 ms` collapsed sample, `−50%` steady-state CPU) packaged as a compressed `.NET 8` single-file build (`~70.8 MB` installed across 7 files, down from `215 MB` / `285` files).

- **4-Language Live UI (`English` / `简体中文` / `日本語` / `繁體中文`)**:
  - Automatically follows your OS language (`auto`) across 939+ localized UI entries and supports instant, zero-reopen hot-switching in Settings and tray/menu bar menus on both Windows and macOS, while strictly preserving raw user clipboard, lyrics, media, and window titles.

- **UAC-Free Administrator Auto-Start (Windows)**:
  - Registers a Task Scheduler XML task (`ONLOGON` + `HighestAvailable`) with laptop battery restrictions disabled, 72-hour execution cap removed, and `Priority=4` normal CPU/I/O priority.
  - Launches elevated automatically both at Windows login and when double-clicking the desktop/Start Menu shortcut—no UAC prompts, no manual switching, and protected by strict Admin-only NTFS ACL, ancestor-rename, and reparse-point verification.

- **Live Activity Morphing & `<16ms` Fullscreen Game Auto-Hide**:
  - **Live Activity Notifications**: Smoothly springs open from any collapsed view (including Mini Pet) on volume changes, track switches, low peripheral battery (`≤20%`), host thermal/battery alerts, and AI quota `≥90%` warnings.
  - **Instant Fullscreen Auto-Hide**: Driven by `SetWinEventHook` on Windows (`<16ms` borderless `SW_MAXIMIZE` DX12/Unity/Unreal game detection), and natively via `NSWindow.collectionBehavior` on macOS fullscreen Spaces.
  - **Apple Silicon Native Optimizations (macOS)**: Self-contained multi-file `~41 MB` `.zip` bundle (no .NET runtime install required, zero single-file host startup crashes, native menu bar tray icon), `island-thermal` one-shot sampling (~110 ms every 3 s; the persistent `--serve` mode was retired in v1.4.6 for stability — see CHANGELOG), O(1) `NSPasteboard.changeCount` clipboard polling, zero-spawn media pre-checking, 120Hz zero-thrash spring animations, and full `⌘⌥M` / `⌘⌥D` / `⌘⌥S` + `1–6` / `Esc` shortcuts (details in [README-Mac.md](README-Mac.md)).

- **AI Coding Tool Quota & Local Token Accounting (Windows & macOS)**:
  - Covers **9 AI tools**: Claude Code, Codex, Kimi (Kimi Code / API / Open Platform), OpenCode (incl. OpenCode Go), Antigravity (IDE + local `transcript.jsonl` token stats + optional `agy` CLI), Qoder / Qoder CN, WorkBuddy, MiniMax Code, and ZCode.
  - Up to 4 side-by-side Bento columns per page with per-model Today / 7d / 30d token & USD cost breakdowns, plus a dedicated collapsed `AI Quota` capsule with up to 3 nested concentric rings.
  - Strictly on-demand polling (only refreshes when viewing the AI capsule or tab, 3-minute cooldown, zero background traffic); credentials encrypted via Windows DPAPI or macOS Keychain.

- **Unified Capsules, Hardware Telemetry & Studio Efficiency Deck**:
  - **10 Collapsed Views** (Time, Info Combo, Dashboard, AI Quota, Media Wave, Mini Pet, System Stats, Battery, Clipboard, Active Window) + **8 Mini Pet Styles × 9 Color Themes**.
  - **Hardware Guardrails**: Microsoft-signed [PawnIO](https://pawnio.eu/) driver integration on Windows (Win11 Core Isolation compatible), `ThermalSensorGuard` outlier/TjMax filtering, crash-proof probe guard, and sleep/resume recovery.
  - **Studio Media & 2.4GHz HID Battery**: Windows SMTC / macOS Apple Music & Spotify controls, radial artwork aura, 24-bar audio spectrum, LRCLIB synced lyrics, clipboard workbench + file drop tray, macOS external monitor DDC/CI brightness/contrast control, and wireless battery reporting for Logitech, Razer, Rapoo, ATK/VGN, WOBKEY, MCHOSE, Corsair, SteelSeries, HyperX, DualSense, and Bluetooth LE devices.

## Repository Layout

```text
├── src/
│   ├── Island.Core/       Shared models, Reading<T>, ThermalSensorGuard, AiQuotaEngine, I18n, UpdateChecker
│   ├── Island.Native/     Windows PDH, NVMe IOCTL, powrprof, WinEvent & fullscreen classification
│   ├── Island.App/        Windows WPF application (.NET 8)
│   └── Island.Avalonia/   macOS Avalonia 11 application + DDC/CI display engine
├── tests/Island.Tests/    Zero-dependency unit test suite (633 assertions)
├── packaging/             Windows portable scripts & macOS BrimPod.app packaging scripts
├── installer/             Windows Inno Setup script
├── tools/                 macOS native Swift/ObjC probes & performance sampling script
└── branding/              Vector logos & icons
```

## Build & Test

Requires **.NET 8 SDK**.

```powershell
# Build entire solution (0 warnings, 0 errors)
dotnet build Island.sln -c Release

# Run unit test suite
dotnet run --project tests/Island.Tests -c Release

# Publish self-contained Windows x64 binaries
dotnet publish src/Island.App/Island.App.csproj -c Release -r win-x64 --self-contained true
```

For macOS (`Apple Silicon`):

```bash
bash packaging/macos/publish.sh publish/osx-arm64
bash packaging/macos/make-app.sh publish/osx-arm64 publish/osx-arm64
```

## Security, Privacy & License

- **No Unsigned Kernel Drivers**: BrimPod never bundles unsigned kernel drivers (such as `inpoutx64.dll`). Windows CPU thermal sensors rely on the Microsoft-signed [PawnIO](https://pawnio.eu/) driver.
- **Zero Telemetry**: All hardware metrics, clipboard history, peripheral battery levels, and local AI session logs stay strictly on your machine. Network access occurs in only five places:
  1. **Weather**: Open-Meteo weather/geocoding (with IP city fallback via `freeipapi.com` / `ipapi.co` / `ipinfo.io` / `ipwho.is` only when no city is configured);
  2. **Synced Lyrics**: LRCLIB lookup for the currently playing track;
  3. **Latency Ping**: ICMP/ping to `223.5.5.5` every 3s only while the Monitor tab is open;
  4. **AI Quota & Pricing** *(strictly on-demand when viewing the AI Quota capsule or tab)*: HTTPS requests to each configured tool's official domain plus at most once-daily public pricing sync from `openrouter.ai/api/v1/models`;
  5. **Update Check** *(manual click only)*: `api.github.com/repos/nightcat7788/BrimPod/releases/latest`.
- Third-party open-source notices: [THIRD-PARTY-NOTICES.txt](THIRD-PARTY-NOTICES.txt). Licensed under the [MIT License](LICENSE).

## Code Signing Policy

Free code signing provided by [SignPath.io](https://signpath.io/), certificate by [SignPath Foundation](https://signpath.org/).

- **Committers & Reviewers**: Repository maintainers of `nightcat7788/BrimPod`.
- **Approvers**: Project owners approving release tags (`v*`) built reproducibly via GitHub Actions (`.github/workflows/release.yml`).
- **Privacy**: BrimPod does not collect, transmit, or share any personal data or telemetry. All hardware monitoring, peripheral battery readings, and local AI session token accounting run strictly locally on the user's machine. The only network requests are weather (Open-Meteo forecast/geocoding, plus IP-based city lookup when no city is configured), synced lyrics lookups for the currently playing track (LRCLIB), a latency ping to `223.5.5.5` while the monitor page is open, strictly on-demand HTTPS quota queries to each configured AI tool's official domain plus a daily public model pricing catalog sync (`openrouter.ai/api/v1/models`) when viewing the AI Quota capsule or tab, and a manual on-demand version check against GitHub Releases when clicking "Check for Updates". Credentials are stored encrypted locally via Windows DPAPI or macOS Keychain and never saved in plaintext.
