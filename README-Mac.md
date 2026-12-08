# BrimPod for Mac（Avalonia 版）

桌面灵动胶囊 **BrimPod**（原 *MyIsland*）的 macOS 版本（当前版本：**1.4.6**），基于 Avalonia 11 原生自绘界面，内置四语言（简体中文 / English / 日本語 / 繁體中文）实时切换。与 Windows 版共用数据模型（`Island.Core`）、弹簧动画、AI 额度引擎、设置与天气服务；监控采样、媒体同步与显示器控制为 macOS 原生实现。
菜单栏常驻（`LSUIElement`），不在 Dock 显示，原生支持全屏应用空间自动隐藏与自动显卡切换。

> 完整更新日志见 [CHANGELOG.md](CHANGELOG.md)，性能记录见 [PERF.md](PERF.md)。

## 安装与首次打开

从 [GitHub Releases](https://github.com/nightcat7788/BrimPod/releases/latest) 下载 `BrimPod-1.4.6-macos-arm64.zip`（约 28 MB，解压后完整 `.app`），解压后将 `BrimPod.app` 拖入 `/Applications`。

> **运行前提**：macOS 版自 v1.4.6 起需要系统已安装 **.NET 8 运行时**（约 28 MB，[官方下载](https://dotnet.microsoft.com/download/dotnet/8.0) 或 `brew install dotnet@8`）。未安装时 `BrimPod.app` 会弹出对话框引导安装，不会静默退出。原因见[从源码构建](#从源码构建)一节。

由于目前使用本地 ad-hoc 签名（`codesign --sign -`，未公证），首次打开若提示“已损坏”或“无法验证开发者”，在终端执行一次以下命令解除隔离属性即可：

```bash
xattr -dr com.apple.quarantine /Applications/BrimPod.app
open -a BrimPod
```

## 从源码构建

需要：**Apple Silicon Mac**、macOS 13+、Xcode 命令行工具、.NET 8 SDK。

```bash
cd BrimPod

# 一键发布（framework-dependent，剔除 Windows 依赖）+ 编译全部 7 个原生辅助工具 + 组装与自底向上签名 BrimPod.app
bash packaging/macos/publish.sh publish/osx-arm64
bash packaging/macos/make-app.sh publish/osx-arm64 publish/osx-arm64
# → publish/osx-arm64/BrimPod.app（~28 MB；运行需系统已安装 .NET 8 运行时，见下）

# 安装到本地应用程序并启动
cp -R publish/osx-arm64/BrimPod.app /Applications/ && open -a BrimPod
```

- `publish.sh` 在 `osx-*` 目标下自动定义 `MACOS_ONLY`，剔除 Windows 专属 NuGet 依赖与源码，以 **framework-dependent** 方式发布（`--self-contained false`），单文件主程序约 8 MB，仅携带 4 个必需原生 `.dylib`（`libAvaloniaNative` / `libHarfBuzzSharp` / `libSkiaSharp` / `libe_sqlite3`）。
- **运行前提：系统需安装 .NET 8 运行时**（约 28 MB，[官方下载](https://dotnet.microsoft.com/download/dotnet/8.0)，或 `brew install dotnet@8`）。`.app` 内置启动器 `Contents/MacOS/BrimPod`：它会依次在 `DOTNET_ROOT` → `/etc/dotnet/install_location` → `~/.dotnet` → `/usr/local/share/dotnet` → Homebrew 查找 8.x 运行时，找不到时弹出原生对话框引导安装（不会静默退出），找到后 `exec` 真正的主程序 `BrimPod.Main`。
- **为什么是 framework-dependent 而不是自包含**：自包含单文件发布在 macOS 上有概率启动即崩（.NET 运行时被打进单文件可执行文件后，读子进程管道时 `AccessViolationException`；与应用代码无关，换运行时补丁版只能降低概率）。真实应用实测：自包含 30 次崩 1，framework-dependent 90 次崩 0。代价是多装一个运行时，收益是启动崩溃归零且体积减半。
- `make-app.sh` 会按源码时间戳检查 7 个原生辅助工具，仅在缺失或源码更新时重新调用 `tools/display-tools/build.sh`（避免重复编译），把主程序存为 `BrimPod.Main`、启动器 `packaging/macos/launcher.sh` 安装为 `CFBundleExecutable`，并采用自底向上 `codesign` 签名与 `codesign --verify --deep --strict` 校验。
- **Intel Mac 未适配**：显示器与传感器原生工具的 `build.sh` 目前仅支持 `arm64`。

## 快捷键与交互

| 快捷键 / 手势 | 动作 |
|---|---|
| `⌘ + ⌥ + M` | 展开 / 收起灵动岛 |
| `⌘ + ⌥ + D` | 循环切换 6 套收起胶囊（时钟 / 信息 / 仪表盘 / AI 额度 / 媒体 / 小形象） |
| `⌘ + ⌥ + S` | 循环切换 6 个展开页签（监控 / 额度 / 媒体 / 剪贴板 / 屏幕 / 设备） |
| 展开态 `1–6` / `Esc` | 直达对应页签 / 关闭菜单或收起面板 |
| 胶囊上双指滚动 / 横向拖拽 | 切换收起视图 |
| 拖拽文件到胶囊 | 暂存到「剪贴板」页底部文件中转站，点击在 Finder 定位 |

## 源码地图（`src/Island.Avalonia/`）

| 文件 | 职责 |
|---|---|
| `Program.cs` / `App.axaml.cs` | 入口：单实例锁优先、日志轮转、按需屏幕唤醒（`CGDisplayIsAsleep`） |
| `IslandWindow.cs` | 主窗口：AppKit 原生置顶/全屏自动隐藏/点击穿透、一次到位 `setFrame` 防抖、120Hz `WakeFrame()` 帧循环、全局热键、菜单栏托盘、**实时亮度写入管线** |
| `IslandCanvas.cs` / `IslandCanvas.AiQuota.cs` | 全自绘界面：6 个收起视图 + 监控 / 额度 / 媒体 / 剪贴板 / 屏幕 / 设备 6 页签、按 `Glyph` 单例缓存图标、剪贴板缩略图即时回收 |
| `RenderKit.cs` | 渲染助手：`ConditionalWeakTable` 零哈希位图快路径、360° 进度弧几何缓存、文本/画笔缓存、`Reading<T>` 三态着色 |
| `Samplers.cs` | Mac 采样：CPU（`host_statistics` + `stackalloc`）、内存（`host_statistics64` + 缓存 `hw.memsize`）、磁盘（`DriveInfo`）、网速、GPU（`ioreg`）、电池（IOKit）、温度（一次性 `island-thermal`，每 3 秒 fork） |
| `MacInterop.cs` | AppKit / CoreFoundation 互操作：窗口层级、`HideFullscreen`、`NSPasteboard.changeCount`、`NSRunningApplication` 预检 |
| `DisplayControl.cs` / `AutoFollowEngine.cs` / `LunarSettings.cs` | **显示器控制内核**：DDC/CI 串行读写（`ddc-helper`）、内建屏 `<1ms` DisplayServices 亮度、关闭/恢复内建屏（`screen-guardian` + SkyLight）、自动亮度跟随与 mtime 缓存偏好 |
| `MacMediaService.cs` | Apple Music / Spotify 播放控制、封面提取与 LRCLIB 同步歌词（未运行播放器时零 `osascript` 子进程） |
| `ClipboardHistory.cs` / `MacFileTray.cs` | 剪贴板历史（`changeCount` O(1) 轮询、敏感格式前置过滤、支持持久化与图片大图预览）与文件中转架 |
| `MacSettingsWindow.cs` / `MacSecretStore.cs` | 独立设置中心、macOS Keychain 凭据存储、深浅主题同步二级弹窗 |
| `PetFaceAv.cs` / `Haptics.cs` / `Themes.cs` | 8 款 × 9 配色小形象（待机落定 10fps）/ 触觉反馈 / 11 套单例语义色主题 |

## 随包原生工具（`tools/`，共 7 个）

| 工具 | 源码 | 作用 |
|---|---|---|
| `island-thermal` | `thermal-probe/thermal.m` | CPU / GPU / SSD 温度（IOHID + SMC，无 root）；工具本身仍支持 `--serve` 常驻模式（首次扫描后缓存 SMC 键，单次 `~93 ms`），但 **v1.4.6 起应用改用一次性模式**（每 3 秒 fork 一次，约 110 ms）——常驻进程的双管道读取在自包含发布下是启动崩溃的触发点之一，详见 CHANGELOG 1.4.6 |
| `ddc-helper` | `display-tools/DDCHelper.m` + `m1ddc/` | 外接屏 DDC/CI 读写。**退出码约定**：0 成功 / 2 写入未确认 / 3 显示器不支持 / 1 其它失败 |
| `screen-guardian` | `display-tools/ScreenGuardian.swift` + `BuiltinDisplayEngine.swift` | 关闭内建屏的独立守护进程：信号量唤醒（待机 `0.0% CPU`），主程序崩溃、stdin 断开或拔掉外接屏时自动恢复 |
| `island-screens` | `screen-list/screens.swift` | 屏幕枚举，输出 `ID\|UUID\|名称\|builtin/external\|physical/virtual` |
| `island-devices` | `device-battery/device-battery.swift` | 蓝牙 / USB 外设与内置电池电量探测（IOKit） |
| `island-hotkey` | `hotkey/hotkey.swift` | Carbon 全局快捷键常驻探针（`⌘⌥M` / `⌘⌥D` / `⌘⌥S`） |
| `app-icon` | `app-icon/app-icon.swift` | 批量提取 `.app` 应用图标供监控页应用榜展示（`NSWorkspace`） |

`ddc-helper` 与 `screen-guardian` 移植自开源项目 [LunarCN 0.6.1](https://github.com/fengly78/LunarCN)（MIT），DDC 后端为 [m1ddc](https://github.com/waydabber/m1ddc)（MIT，固定于提交 `7339ceeb`）。许可文本见 `tools/display-tools/NOTICE.txt`。

## 功能状态

| 功能 | 状态 | 说明 |
|---|---|---|
| CPU / 内存 / 磁盘 / 网速 / 进程榜 | ✅ | 差分采样；`Reading<T>` 三态，读不到显示 `--` |
| CPU / GPU / SSD 温度 | ✅ | Apple Silicon 实测可读，一次性采样（每 3 秒约 `110 ms`；`--serve` 常驻模式已于 v1.4.6 退役） |
| GPU 使用率 | ✅ | `ioreg` 通道，按需节流 |
| 电池与蓝牙/USB 外设电量 | ✅ | IOKit + `island-devices` |
| 天气 | ✅ | Open-Meteo，复用 Windows 版 `WeatherService` |
| 剪贴板历史与文件中转 | ✅ | 20 条历史（`changeCount` 零开销轮询 + 敏感内容跳过 + 原图预览/导出）+ 拖拽中转架 |
| **显示器控制** | ✅ | 亮度 / 对比度 / 音量 / 静音 / 预设 / 亮度范围 / 跟随内建屏 / 关闭内建屏 / RGB 色温 |
| 6 个收起视图 + 6 页签面板 | ✅ | 含 `AI 额度` 嵌套环胶囊与「额度」页（支持 9 大 AI 工具与模型明细） |
| 媒体控制、封面与同步歌词 | ✅ | `MacMediaService`（Apple Music / Spotify）+ 24 段频谱 + LRCLIB 歌词 |
| 全屏自动隐藏与点击穿透 | ✅ | `NSWindow.collectionBehavior` 原生在全屏空间隐身，开机自动恢复穿透状态 |
| 四语言实时切换 + 11 套主题 | ✅ | 简中 / EN / 日本語 / 繁體中文零重启热切换；托盘/面板/二级弹窗全覆盖 |
| 音量浮条 / WLAN·蓝牙开关 | 🔲 | 部分系统控制项仍为 Windows 专属 |
| 分辨率 / 刷新率 / 输入源 / HDR / 软件调光 | 🔲 | 未做 |
| Intel Mac | 🔲 | 未适配 |

## 设计原则

与 Windows 版一致：

- 采样失败保留上一帧，绝不让后台线程崩掉进程；
- 读不到的数据显示 `--` 或“不支持”，**绝不伪造**（包括不画假的 0%）；
- 全部监控数据本地采集，零遥测上传。联网仅限：天气（Open-Meteo；未指定城市时先用 IP 定位服务估算城市）、在线歌词（LRCLIB）、按需查看时的 AI 额度与模型公开单价、以及设置中心手动点击「检查更新」时的 GitHub Releases 查询。

显示器控制额外几条（移植 LunarCN 时学到的，改动前务必读）：

- **DDC/CI 必须串行**。同一块屏并发读写会让所有项返回空——这是 I2C 总线的物理限制。所有外接屏 DDC 操作都过 `DisplayControl._ddcGate`；内建屏走独立 `<1ms` DisplayServices 快路径不争抢 I2C 锁。
- **“读取失败” ≠ “显示器不支持”**。只有 `ddc-helper` 退出码 3 才可以永久跳过某项；临时失败必须允许重试，否则亮度会永远调不动。
- **内建屏亮度不能用 CoreDisplay**。它在本机恒返回 `1.0`；要用 DisplayServices。
- **关闭内建屏前只认“可见的实体外接屏”**。虚拟屏 / AirPlay / 睡眠中的屏不算，否则会黑屏。
- 写入后用**设备回读值**更新界面，不显示目标值。
