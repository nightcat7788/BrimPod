BrimPod 源码包说明（原 MyIsland）
================================

【版本】1.6.7 · 版本号集中定义在 Directory.Build.props。
        改版本号需同步：Directory.Build.props / installer/MyIsland.iss / packaging/macos/Info.plist / README*.md / CHANGELOG.md
        第三方开源许可声明集中维护于 THIRD-PARTY-NOTICES.txt。

【结构】
BrimPod/
├── Island.sln                     解决方案（VS 2022 / dotnet build）
├── Directory.Build.props          全解决方案共享属性：版本号（Version / AssemblyVersion）在此定义一次
├── dev.ps1                        开发脚本（build+publish+重启；自动回落用户目录 SDK）
├── sign.ps1 / start-admin.ps1     签名 / 管理员启动辅助
├── src/
│   ├── Island.App/                WPF 主应用（.NET 8, Windows）
│   │   ├── Controls/              IslandCanvas(液态岛自绘) IslandWindow(宿主弹簧)
│   │   │                          DesktopPetWindow(桌面独立悬浮小宠) ExpandedPanel(展开面板)
│   │   │                          MonitorPage / AiQuotaPage / MediaPage / DevicesPage / SettingsWindow
│   │   │                          FluentChrome(分层液态玻璃) RenderKit(共享渲染) ModuleSettingsWindow
│   │   ├── Services/              ThermalService(LHM+PawnIO / NVMe IOCTL / WMI) PawnIoDetector
│   │   │                          MediaService(SMTC) WeatherService(Open-Meteo) ControlService
│   │   │                          DeviceService / HidPeripheralBatteryService / ClipboardService / FileTrayService
│   │   │                          AiQuotaHostServices / ImeWatcherService / NotificationListenerService
│   │   │                          SelectionTranslateService / StartupService / TaskbarDockService / VolumeService
│   │   ├── Animation/             Spring(阻尼弹簧) PetFace(8款式+6配饰+情境反应) LiquidGeometry(液桥/水滴)
│   │   ├── Themes/Theme.cs        Palette 语义色 + 9套预设主题
│   │   └── app.ico                产品图标
│   ├── Island.Core/               共享核心（纯 .NET，跨平台）
│   │   └── Monitoring/            MonitorModels / ThermalSensorGuard / AiQuotaEngine / NetworkTrafficLedger
│   │                              HidPeripheralProtocol / AirPodsBleParser / PetCompanionEngine / I18n
│   │                              LyricsEngine / CountdownTimerEngine / LunarCalendarEngine / JsonPluginEngine
│   │                              IslandMotion / UpdateChecker / McpReadOnlyServer
│   ├── Island.Native/             Windows 原生采样（SystemMonitor / ProcessTrafficSampler / PdhWildcardQuery
│   │                              NativeProcessSnapshot / NativeMethods / ScreenContext / GpuUsageReader）
│   └── Island.Avalonia/           Mac 版（Avalonia 11 自绘；含独立悬浮小宠与显示器控制内核）。详见 README-Mac.md
├── installer/                     Windows 安装包脚本（MyIsland.iss，Inno Setup 6 构建）
├── packaging/macos/               Mac 打包：publish.sh（干净发布 + 产物校验）、make-app.sh（组装 .app + 签名）、Info.plist
├── packaging/win/                 Windows 打包：build-win.sh（macOS 交叉构建便携版 zip + 单文件版 exe）
├── packaging/win-portable/        便携版附加文件（README.txt / Start BrimPod.bat / BrimPod-icon.png）
├── tests/Island.Tests/            单元测试门禁（面向 Windows；SettingsTests 等跨平台核心用例可在 mac 上运行）
├── tools/
│   ├── thermal-probe/             Mac：IOHID + SMC 硬件温度探针 island-thermal（thermal.m）
│   ├── display-tools/             Mac：显示器控制与原生工具统一构建入口 build.sh（ddc-helper / screen-guardian）
│   ├── screen-list/               Mac：屏幕枚举工具 island-screens（screens.swift）
│   ├── app-icon/                  Mac：应用榜图标探针 app-icon（app-icon.swift）
│   ├── device-battery/            Mac：蓝牙/USB 外设电量探针 island-devices（device-battery.swift）
│   ├── hotkey/                    Mac：全局快捷键探针 island-hotkey（hotkey.swift）
│   ├── IconGen/                   Mac：CoreGraphics 矢量图标生成脚本（icongen.swift + build.sh）
│   └── perf-sample.ps1            Windows 性能采样脚本
└── branding/                      品牌资产（island-logo.ico / island-logo-32.png / island.icns / menubar / README.md）

【构建】
系统装有 .NET SDK 时：
  dotnet build Island.sln -c Release
  dotnet publish src/Island.App/Island.App.csproj -c Release -r win-x64 --self-contained true
本机系统目录只装了运行时：dev.ps1 会自动回落到 %USERPROFILE%\dotnet-sdk
（dotnet-install.ps1 装的用户级 SDK）。
注意：某些精简 shell 缺 ProgramFiles/ProgramData 等标准环境变量，NuGet 还原会报
"Value cannot be null (path1)" —— dev.ps1 已内置补齐。

【运行】
普通：直接运行 publish 输出或安装目录下的 BrimPod.exe
要温度与免 UAC 自启：使用 BrimPod-Setup 安装至 Program Files（默认勾选免弹窗管理员计划任务自启），
或将便携版放在盘符根目录下的独立 BrimPod 文件夹（如 C:\BrimPod）并在设置中心「系统」页开启管理员权限自启。

【温度链路说明（ThermalService）】
- 常规路径：LibreHardwareMonitor + PawnIO 驱动（微软签名，需管理员）→ 读不到再退 WMI 热区 → 都没有显示 "--"
- 严禁捆绑未签名内核驱动（已于 v1.1.7 彻底移除 `inpoutx64` / AMD SMN 直读路径，避免蓝屏与内核驱动风险）。
- 温度护栏（ThermalSensorGuard）：自动排除 `Distance to TjMax`、过滤异常跳变、支持系统休眠唤醒恢复（`NotifySystemResume`）。
- SSD 温度：优先 LHM 存储传感器，支持用户态 NVMe `IOCTL_STORAGE_QUERY_PROPERTY` 兜底。
- 全部读数读不到时显示 "--"，绝不伪造。

【Mac 版】
src/Island.Avalonia/ —— Mac 版（Avalonia 11，Apple Silicon 原生）。
构建：bash packaging/macos/publish.sh → bash packaging/macos/make-app.sh。逐步命令与注意事项见 README-Mac.md。
