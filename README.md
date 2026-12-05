# MyIsland

MyIsland 是一款 Windows 与 macOS 双端轻量级灵动岛系统监控与效率工具，以悬浮圆角胶囊实时展示硬件指标、媒体播放与时间，并支持悬停展开面板、多主题切换与灵动小形象互动。

**当前版本：1.3.7** · Windows WPF（.NET 8）· macOS Avalonia 11（Apple Silicon 原生）

Windows 与 macOS 各自一套原生自绘实现，共享 `src/Island.Core` 数据模型、读数三态语义、硬件传感器护栏与探测崩溃防护（`ThermalSensorGuard` / `HardwareProbeGuard`）、2.4G HID 无线外设协议引擎（`HidPeripheralProtocol`）、解析阻尼弹簧与耦合曲线（`IslandMotion`）、同步歌词引擎（`LyricsEngine`）、AI 开发工具额度与本地 Token 统计引擎（`AiQuotaEngine`）、按需版本检测（`UpdateChecker`）及安全只读插件引擎（`JsonPluginEngine`），两端功能与视觉高度对齐。开发与目录约定详见 [SOURCE-README.txt](SOURCE-README.txt) 与 [README-Mac.md](README-Mac.md)。

## 界面预览

### 收起态胶囊（复合 / 全新时间 / AI 额度嵌套环 / 媒体律动 / 灵动小形象）

![MyIsland 收起态胶囊总览](docs/images/capsules.png)

### 展开态功能面板

| AI 开发工具额度与本地 Token 统计 | 系统监控与实时走势 |
| :---: | :---: |
| ![AI 额度与 Token 统计面板](docs/images/panel-ai-quota.png) | ![系统监控面板](docs/images/panel-monitor.png) |

| 媒体控制与在线同步歌词 | 无线外设与电池电量 |
| :---: | :---: |
| ![媒体与同步歌词面板](docs/images/panel-media.png) | ![设备电量面板](docs/images/panel-devices.png) |

<details>
<summary>macOS 显示器 DDC/CI 控制面板</summary>

![macOS 显示器控制面板](docs/images/panel-screens.png)

</details>

## 下载

**最新版本 v1.3.7（Windows & macOS）**：<https://github.com/nightcat7788/MyIsland/releases/tag/v1.3.7>

| 产物 | 平台 | 说明 |
|---|---|---|
| `MyIsland-Setup-1.3.7.exe` | Windows (x64) | 官方安装包（默认安装至 Program Files 并支持免 UAC 管理员开机自启） |
| `MyIsland-1.3.7-portable.zip` | Windows (x64) | 便携版，解压即用（独立目录同样支持开启免 UAC 管理员自启） |
| `MyIsland-1.3.7-macos-arm64.zip` | macOS (Apple Silicon) | 原生 `.app` 应用（macOS 13+），解压后拖入 `/Applications` |
| `SHA256SUMS.txt` | — | 校验清单，下载后可核对 SHA256 |

> **macOS 首次打开说明**：macOS 版本目前使用本地 ad-hoc 签名，首次打开若系统提示“已损坏”或“无法验证开发者”，在终端执行以下命令解除隔离属性后再启动即可：
> ```bash
> xattr -dr com.apple.quarantine /Applications/MyIsland.app
> ```

版本变化见 [CHANGELOG.md](CHANGELOG.md)。

## 核心特性

- **免 UAC 弹窗管理员开机自启（Windows，v1.3.7 新增）**：
  - 安装包默认安装至 `C:\Program Files\MyIsland` 并默认配置任务计划程序 XML（`ONLOGON` + `HighestAvailable`），关闭笔记本「电池供电禁止启动 / 拔电源强杀」与「72 小时运行限时」，设为 `Priority=4` 正常进程与 I/O 优先级
  - 启用后每次开机、以及平时手动双击桌面/开始菜单图标均**免 UAC 弹窗直接以管理员身份启动**（直接读取 CPU/GPU/SSD 温度，告别每次手动切换）；便携版置于独立目录开启管理员自启时自动加固仅管理员可写 NTFS ACL，严防本地提权

- **统一 Bento 视觉、灵动瞬态通知与全屏游戏秒隐**：
  - **收起态灵动瞬态通知（Live Activity）**：音量调节、切歌、无线外设低电量（`≤20%`）、本机低电/高温及 AI 额度触及 `90%` 预警时，胶囊（含迷你小形象态）自动弹簧撑开展示瞬态通知并在到期后平滑回弹
  - **全屏游戏 `<16ms` 瞬时隐藏**：Windows 接入 `SetWinEventHook` 实时捕获前台切换，精准识别独占全屏与带 `SW_MAXIMIZE` 的 DX12 / Unity / Unreal 无边框全屏游戏，切入游戏秒隐且后台零悬停打扰
  - **全界面 Bento & Fluent 主题化**：展开面板（监控 / 额度 / 媒体 24 段频谱与黑胶 / 剪贴板·文件 / 设备电量 / 控制）、设置中心及所有右键菜单、二级对话框统一圆角主题化

- **AI 开发工具额度与本地 Token 统计（Windows & macOS 双端完整支持）**：
  - 覆盖 9 大工具：Claude Code、Codex、Kimi（Kimi Code / Kimi Code API / Kimi 开放平台）、OpenCode（含 OpenCode Go）、Antigravity（桌面/IDE 检测 + 可选 `agy` CLI）、Qoder / Qoder CN、WorkBuddy / WorkBuddy AI、MiniMax Code、ZCode
  - 展开面板提供「额度」页（每页最多 4 列并排、滚轮翻页、按模型拆解今日/7日/30日明细与占比条），收起态提供独立 `AI 额度` 胶囊（单环或 2~3 层同心嵌套环、已用/剩余切换、首字母标识）
  - 严格按需省电模式：仅在查看 `AI 额度` 胶囊或展开「额度」页时刷新（3 分钟冷却），离开零后台轮询；凭据经 Windows DPAPI / macOS Keychain 加密保存，绝不写入 `settings.json`

- **双端统一悬浮胶囊与多彩迷你小形象**：
  - `combo` 复合胶囊与 Mac 视觉 1:1 对齐：`时间 | (C)CPU% (M)MEM% (G)GPU% (D)DISK% | (C)CPU° (G)GPU° (D)SSD° (B)BATT%⚡ | ↓ ↑`
  - 统一三档温度配色：`≤60°C` 绿色（`#2FD06B`）、`60°C–90°C` 黄色（`#F5C242`）、`≥90°C` 红色（`#FF453A`）
  - 支持 10 套收起态视图（时间胶囊 / 信息胶囊 / 仪表盘 / AI 额度 / 媒体律动 / 小形象 / 系统读数 / 设备电量 / 剪贴板 / 活动窗口）滚轮切换与自动轮换
  - **8 款小形象 × 9 套多彩配色**：支持经典双眼、独眼、猫咪、机器人、幽灵、史莱姆、柴犬、兔子及 9 套主题色（含浅色底对比度自适应），支持自定义轮换时长与「长期小形象，鼠标移入展开信息」模式

- **工业级硬件监控与效率组件**：
  - `ThermalSensorGuard` + `HardwareProbeGuard`：异常值过滤、`Distance to TjMax` 自动排除、多核/单核优先级仲裁、历史回退保护、`WriteThrough` 崩溃探测自动拉黑恢复，以及系统休眠唤醒（`PowerModes.Resume`）自动恢复
  - **高刷动效与智能防误触**：`AnalyticSpring` 解析阻尼弹簧与「容器先于内容」`MotionCoupling` 耦合曲线；Windows 活跃态动态挂接 `CompositionTarget.Rendering` 高刷帧循环；macOS 120Hz ProMotion 帧节奏与横向橡皮筋切换
  - **媒体控制与在线同步歌词**：Windows SMTC / macOS Apple Music & Spotify 播放控制、封面氛围光晕、LRCLIB 在线同步歌词、1.5s 切歌防抖与进度条点击/拖拽 Seek
  - **2.4GHz HID 无线外设与只读 JSON 插件**：内置电池 + 原生蓝牙/BLE GATT + `HidPeripheralProtocol` 2.4G/USB 外设电量引擎（Logitech / Razer / Rapoo / ATK / VGN / WOBKEY / MCHOSE / Corsair / SteelSeries / HyperX / DualSense 等）与 `JsonPluginEngine`（`apiVersion: 1`）只读卡片扩展
  - **按需检查更新与低占用**：设置中心支持手动点击查询官方 GitHub 最新版本（平时零后台请求）；收起静止时分层窗口紧包胶囊，实测数据见 [PERF.md](PERF.md)

## 目录结构

```text
├── src/
│   ├── Island.Core/       跨平台监控模型、三态 Reading<T>、ThermalSensorGuard、帧调度决策
│   ├── Island.Native/     Windows PDH / NVMe / powrprof / 进程快照 / 全屏检测底层采样
│   ├── Island.App/        Windows WPF 主应用（.NET 8）
│   └── Island.Avalonia/   macOS Avalonia 11 主应用（含显示器控制与原生工具桥接）
├── tests/Island.Tests/    零依赖单元测试套件（262 项断言）
├── packaging/             Windows 便携包 / 交叉构建脚本与 macOS .app 打包脚本
├── installer/             Windows Inno Setup 安装包脚本（MyIsland.iss）
├── tools/                 macOS 原生辅助工具源码、图标生成工具、性能采样脚本 perf-sample.ps1
└── branding/              产品图标与品牌资源
```

## 快速构建与测试

需要 **.NET 8 SDK**。

### Windows

```powershell
# 编译完整解决方案（0 警告 0 错误）
dotnet build Island.sln -c Release

# 运行单元测试（262 项断言）
dotnet run --project tests/Island.Tests -c Release

# 发布 Windows 自包含产物
dotnet publish src/Island.App/Island.App.csproj -c Release -r win-x64 --self-contained true

# 性能采样（先退出正在运行的 MyIsland）
powershell -ExecutionPolicy Bypass -File tools\perf-sample.ps1 -Exe publish\win-x64\Island.App.exe
```

### macOS（Apple Silicon）

详细步骤与原生工具编译说明见 [README-Mac.md](README-Mac.md)：

```bash
bash packaging/macos/publish.sh
bash packaging/macos/make-app.sh
```

## 安全与许可

- 本项目**不包含也不分发**任何未签名内核驱动（如 `inpoutx64.dll`），Windows 传感器底层依赖微软签名的 [PawnIO](https://pawnio.eu/) 驱动。
- 全部监控数据本地采集，不上传任何本机数据。会联网的只有以下五处：
  - 天气：Open-Meteo 天气与地理编码；未指定城市时，先用 IP 定位服务（freeipapi.com / ipapi.co / ipinfo.io / ipwho.is，依次回退）估算所在城市。在设置中指定城市即可不走 IP 定位；
  - 在线歌词：LRCLIB，按当前播放的曲目查询；
  - 网络延迟：展开监控页期间每 3 秒 ping 一次 `223.5.5.5`；
  - AI 额度与公开单价（仅在查看「AI 额度」胶囊或展开「额度」页时按需触发，离开零请求）：仅向对应工具官方 HTTPS 域名查询配额，并每日最多静默同步一次 OpenRouter 公开模型价格目录（`openrouter.ai/api/v1/models`）。API 密钥与浏览器登录凭据仅经 Windows DPAPI / macOS Keychain 本机加密保存，绝不写入 `settings.json`；
  - 按需检查更新：仅在设置中心手动点击「检查更新」时请求 GitHub 官方 Releases 接口（`api.github.com/repos/nightcat7788/MyIsland/releases/latest`），平时零后台请求。
- 第三方开源组件许可声明见 [THIRD-PARTY-NOTICES.txt](THIRD-PARTY-NOTICES.txt)。
- 本项目基于 [MIT License](LICENSE) 开源。

## Code Signing Policy

Free code signing provided by [SignPath.io](https://signpath.io/), certificate by [SignPath Foundation](https://signpath.org/).

- **Committers & Reviewers**: Repository maintainers of `nightcat7788/MyIsland`.
- **Approvers**: Project owners approving release tags (`v*`) built reproducibly via GitHub Actions (`.github/workflows/release.yml`).
- **Privacy**: MyIsland does not collect, transmit, or share any personal data or telemetry. All hardware monitoring, peripheral battery readings, and local AI session token accounting run strictly locally on the user's machine. The only network requests are weather (Open-Meteo forecast/geocoding, plus IP-based city lookup via freeipapi.com / ipapi.co / ipinfo.io / ipwho.is when no city is configured), synced lyrics lookups for the currently playing track (LRCLIB), a latency ping to `223.5.5.5` while the monitor page is open, strictly on-demand HTTPS quota queries to each configured AI tool's official domain plus a daily public model pricing catalog sync (`openrouter.ai/api/v1/models`) when viewing the AI Quota capsule or tab, and a manual on-demand version check against GitHub Releases (`api.github.com/repos/nightcat7788/MyIsland/releases/latest`) only when clicking "Check for Updates". Credentials are stored encrypted locally via Windows DPAPI or macOS Keychain and never saved in plaintext.
