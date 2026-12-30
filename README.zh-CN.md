# BrimPod

**🌐 语言切换：[English](README.md) · 简体中文 · [日本語](README.ja.md) · [繁體中文](README.zh-TW.md)**

**BrimPod**（原名 *MyIsland*）是一款面向 **Windows** 与 **macOS** 的轻量级原生桌面灵动胶囊（Dynamic Capsule）系统监控、AI 开发工具额度追踪与效率操控台。支持沿屏幕四边悬浮贴靠，实时展示硬件指标、AI 编程额度、同步歌词媒体与无线外设电量，鼠标悬停丝滑展开 Bento 全能面板。

**当前源码版本：1.6.8** · Windows WPF（`.NET 8`）· macOS Avalonia 11（Apple Silicon 原生）· **内置四语言实时切换**（`简体中文` / `English` / `日本語` / `繁體中文`）

Windows 与 macOS 各自采用零分配原生自绘实现，共享 `src/Island.Core` 数据模型、读数三态语义（`Reading<T>`）、硬件传感器护栏与探测崩溃防护（`ThermalSensorGuard` / `HardwareProbeGuard`）、2.4G HID 无线外设协议引擎（`HidPeripheralProtocol`）、解析阻尼弹簧与耦合曲线（`IslandMotion`）、同步歌词引擎（`LyricsEngine`）、AI 开发工具额度与本地 Token 统计引擎（`AiQuotaEngine`）、按需版本检测（`UpdateChecker`）、四语言本地化引擎（`I18n`）及只读插件引擎（`JsonPluginEngine`）。开发说明详见 [SOURCE-README.txt](SOURCE-README.txt) 与 [README-Mac.md](README-Mac.md)。

## 界面预览

### 收起态胶囊（复合 / 时间天气 / AI 额度嵌套环 / 媒体律动 / 灵动小形象）

![BrimPod 收起态胶囊总览](docs/images/capsules.png)

### 展开态功能面板

| AI 开发工具额度与本地 Token 统计 | 系统监控与实时走势 |
| :---: | :---: |
| ![AI 额度与 Token 统计面板](docs/images/panel-ai-quota.png) | ![系统监控面板](docs/images/panel-monitor.png) |

| 媒体控制与在线同步歌词 | 无线外设与电池电量 |
| :---: | :---: |
| ![媒体与同步歌词面板](docs/images/panel-media.png) | ![设备电量面板](docs/images/panel-devices.png) |

<details>
<summary>macOS 外接显示器 DDC/CI 控制面板</summary>

![macOS 显示器控制面板](docs/images/panel-screens.png)

</details>

## 下载

**最新公开版本 v1.6.7（Windows & macOS）**：<https://github.com/nightcat7788/BrimPod/releases/tag/v1.6.7>

| 产物 | 平台 | 说明 |
|---|---|---|
| `BrimPod-Setup-1.6.7.exe` | Windows (x64) | 官方自包含单文件安装包（约 60 MB；默认装入 `Program Files`、配置免 UAC 管理员自启，覆盖升级自动清理旧版散落 DLL） |
| `BrimPod-1.6.7-portable.zip` | Windows (x64) | 精简自包含便携版（约 60 MB，解压仅 7 个文件；放置于盘符根下独立文件夹如 `C:\BrimPod` 同样支持免 UAC 管理员自启） |
| `BrimPod-1.6.7-macos-arm64.zip` | macOS (Apple Silicon) | 原生自包含 `BrimPod.app` 应用（macOS 13+，约 41 MB，免装 .NET 运行时），解压后拖入 `/Applications`，详见 [README-Mac.md](README-Mac.md) |
| `SHA256SUMS.txt` | — | 全平台产物 SHA256 校验清单 |

> **macOS 首次打开说明**：macOS 版本目前使用本地 ad-hoc 签名，首次打开若提示“已损坏”或“无法验证开发者”，在终端执行以下命令解除隔离属性即可：
> ```bash
> xattr -dr com.apple.quarantine /Applications/BrimPod.app
> ```

完整更新记录见 [CHANGELOG.md](CHANGELOG.md)。

## 核心特性

- **输入法/大写锁瞬态提示、AirPods 三电量、浏览器顶栏避让与倒计时/农历月历（Windows & macOS）**：
  - **1.5s 输入法与大写锁瞬态轻提示**：收起态零常驻占位，仅在中/英输入法或 Caps Lock 真实切换时浮出 1.5 秒轻提示（全屏自动静默）。
  - **AirPods 三电量与低电阈值自定义**：解析 Apple BLE Continuity 广播呈现左耳/右耳/充电盒独立电量与充电态，支持自定义 `5%–50%` 外设低电告警阈值。
  - **顶部胶囊智能避让浏览器/WPS 标签栏**：事件驱动（零后台轮询）自动避开贴顶 Chrome / Edge / Brave / Firefox / 360 / WPS 标签区与窗口控制按钮。
  - **倒计时/番茄钟与农历月历二级子视图**：空闲零占位，运行态在胶囊按需显示 `⏱ mm:ss`，到期横幅支持一键「知道了 / 再来一次」；监控页内置下钻阴阳双历与法定节假日倒计时（不增第 7 页签），AI 额度同步支持自定义预警/告警阈值与 TRAE / Kiro / GLM / MiMo 套餐。

- **全屏自由拖动定位、24px 边缘智能磁吸与智能内向展开（Windows & macOS）**：
  - 收起态直接按住鼠标左键（或展开态按住顶栏空白区）即可在多显示器任意位置自由拖放悬浮，靠近屏幕四边 `24px` 内或 Windows 任务栏空隙时自动磁吸对齐；位于上半屏自动向下展开、下半屏自动向上展开永不出屏，右键菜单与设置中心支持一键「锁定当前位置」防误碰与「重置位置（顶部居中）」。

- **双端网络流量统计（历史趋势 + 网卡分项 + 应用流量榜）**：
  - 点击监控页流量盒（`统计 ›`）或网速区即可下钻进入二级 Bento 统计视图（支持 `Esc` / 侧键一键返回与两步防误触清零）：提供 **今日 / 近 7 日 / 近 30 日** 每日上下行双色柱状趋势图（悬停查看单日明细）、Wi-Fi / 有线物理网卡分项占比、会话累计与今日峰值网速，以及按需采样的 **`实时 | 累计` 应用流量榜**（收起态 `0%` 额外开销；Windows 基于原生 `iphlpapi` EStats / 非管理员自动回退活跃连接数，macOS 基于 `nettop` 差分）。

- **双端分层液态玻璃 UI、全原生 `pdh.dll` 低占用与 67% 体积瘦身**：
  - **分层液态玻璃交互**：预冻结 `145°` 双峰折光胶囊倒角、顶栏 6 页签连续弹性拉伸滑块（支持滚轮打断与按住横滑）、媒体页吸收专辑封面主色的可微拖回弹播控镜片与水滴拉伸滑杆/开关（内置 `自然融合` / `低调微光` / `晶莹通透` / `关闭` 四档可调，静止态 `0%` 额外 CPU）。
  - **极速低占与精简单文件**：Windows 采用纯原生 `pdh.dll` 批量采样（稳态 CPU 直降约 `50%`）与单文件压缩裁剪，安装目录由 `215 MB`（`285` 文件）缩减至 **`70.8 MB`（仅 `7` 个文件）**。

- **双端四语言免重启实时切换（`简体中文` / `English` / `日本語` / `繁體中文`）**：
  - 默认自动跟随系统语言，涵盖 939+ 条全功能词条，支持在双端设置中心「外观 → 界面语言」或托盘/菜单栏子菜单免关窗原地实时热切换，严格保护用户剪贴板、歌词、曲目与窗口标题原文不被改写。

- **免 UAC 弹窗管理员开机自启（Windows）**：
  - 安装包默认装入 `C:\Program Files\BrimPod` 并注册任务计划程序 XML（`ONLOGON` + `HighestAvailable`），关闭笔记本「电池供电禁启 / 拔电源强杀」与「72 小时限时」，设为 `Priority=4` 正常进程与 I/O 优先级。
  - 开启后每次开机及平时手动双击桌面/开始菜单图标均**免 UAC 弹窗直接以管理员身份启动**（直接读取 CPU/GPU/SSD 温度，告别每次手动切换）；便携版支持对盘符根下独立目录（如 `C:\BrimPod`）自动加固仅管理员可写 NTFS ACL 并校验全祖先链无重解析点与调包权限，杜绝本地提权风险。

- **收起态灵动瞬态通知与全屏游戏 `<16ms` 秒隐**：
  - **Live Activity 瞬态通知**：音量调节、切歌、无线外设低电（`≤20%`）、本机低电/高温及 AI 额度触及 `90%` 红线时，胶囊自动弹簧撑开并在到期后平滑回弹。
  - **全屏自动隐藏**：Windows 接入 `SetWinEventHook` 实时捕获前台窗口（`<16ms` 识别独占与无边框全屏游戏）；macOS 通过 `NSWindow.collectionBehavior` 在全屏空间原生自动隐身。
  - **Apple Silicon 深度优化（macOS）**：约 `41 MB` 自包含非单文件应用包（免装 .NET 运行时，避开单文件宿主启动崩溃且完整保留原生菜单栏图标）、`island-thermal` 一次性采样（每 3 秒约 110 ms；原 `--serve` 常驻模式为稳定性已于 v1.4.6 退役，见 CHANGELOG）、`NSPasteboard.changeCount` O(1) 剪贴板轮询、媒体未运行零 `osascript` 子进程、120Hz 零抖动动画与完整快捷键（`⌘⌥M`/`D`/`S`、`1–6`/`Esc`），详见 [README-Mac.md](README-Mac.md)。

- **AI 开发工具额度与本地 Token 统计（Windows & macOS）**：
  - 覆盖 9 大工具：Claude Code、Codex、Kimi（Kimi Code / API / 开放平台）、OpenCode（含 OpenCode Go）、Antigravity（桌面检测 + 本地 `transcript.jsonl` Token 统计 + 可选 `agy` CLI）、Qoder / Qoder CN、WorkBuddy、MiniMax Code、ZCode。
  - 支持最多 4 列并排卡片、按模型拆解今日/7日/30日明细与占比条，以及最多 3 层同心嵌套环的收起态 `AI 额度` 胶囊；严格按需查询（离开零后台请求），凭据经 Windows DPAPI / macOS Keychain 本机加密保存。

- **10 套收起胶囊、8×9 多彩迷你小形象与全能效率台**：
  - 支持 10 套收起视图与 8 款小形象 × 9 套多彩主题（含浅色底对比度自适应），集成在线同步歌词（LRCLIB）、24 段实时音频频谱、剪贴板工作台、文件中转站、macOS 外接屏 DDC/CI 亮度控制，以及主流 2.4GHz HID / 蓝牙无线键鼠耳机电量读取。

## 快速构建与测试

需要 **.NET 8 SDK**。

```powershell
# 编译完整解决方案（0 警告 0 错误）
dotnet build Island.sln -c Release

# 运行单元测试套件
dotnet run --project tests/Island.Tests -c Release

# 发布 Windows 自包含产物
dotnet publish src/Island.App/Island.App.csproj -c Release -r win-x64 --self-contained true
```

macOS（Apple Silicon）：

```bash
bash packaging/macos/publish.sh publish/osx-arm64
bash packaging/macos/make-app.sh publish/osx-arm64 publish/osx-arm64
```

## 安全与许可

- 本项目**不包含也不分发**任何未签名内核驱动（如 `inpoutx64.dll`），Windows 温度传感器依赖微软签名的 [PawnIO](https://pawnio.eu/) 驱动（兼容 Win11 内存完整性）。
- 全部监控数据本地采集，零遥测上传。仅在以下五处按需联网：天气（Open-Meteo 及未设城市时的 IP 城市定位）、当前播放曲目在线歌词（LRCLIB）、展开监控页期间每 3 秒对 `223.5.5.5` 的延迟测试、查看 AI 额度页/胶囊时的官方配额与每日一次 OpenRouter 公开单价表同步、以及手动点击「检查更新」时请求官方 GitHub Releases 接口。
- 第三方开源许可声明见 [THIRD-PARTY-NOTICES.txt](THIRD-PARTY-NOTICES.txt)，本项目基于 [MIT License](LICENSE) 开源。
