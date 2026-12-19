# 性能记录（PERF.md）

每次性能改动都记在这里：前后数据、测量方法、结论。**被回退或没测的想法也要记**，免得下次有人重复尝试。

## 测量方法

```powershell
# 先退出正在运行的 BrimPod（单实例互斥），再分别对两个 exe 采样
powershell -ExecutionPolicy Bypass -File tools\perf-sample.ps1 -Exe <BrimPod.exe> -Label <名字>
```

- 预热 40 秒后连续采 9 个 10 秒窗口，输出 CPU 毫秒/秒（1000 = 占满一个逻辑核）的均值、最小值、最大值，以及最后时刻的工作集、私有内存、线程数和句柄数。
- 对比必须用同一份 `%LOCALAPPDATA%\MyIsland\settings.json`、同样的权限（都非管理员或都管理员）和相同的窗口长度。
- 基线版本用 `git worktree` 检出旧提交单独 publish，两边都从 publish 目录直接运行。
- 默认设置开了「小形象 ⇄ 信息胶囊」自动轮换（pet 30 秒 / combo 15 秒），所以单个 10 秒窗口的波动很大（大约 25–240 ms/s）。**看多轮均值，不看单个窗口。**

## 2026-12-19 · 1.5.8 之后：启动速度、全原生 PDH 采样、分层表面带宽与 CPU/GPU 效率优化（对比 b04c890）

测试环境：本机 Intel Core Ultra 5 225H（14 逻辑核）+ Intel Arc 130T GPU、3072×1920 @ 200% DPI（120Hz）、.NET 8.0，双方均从独立 `dotnet publish -c Release -r win-x64 --self-contained true` 目录直接以非管理员 `--no-task-relaunch` 启动，固定 `AlwaysVisible=true`、`AutoCycleViews=false`，前后原样备份并恢复 `%LOCALAPPDATA%\MyIsland\settings.json`。稳态对比采用 38 秒预热（越过启动 35 秒自瘦身点）+ 连续 4 个 5 秒窗口，正序与逆序两轮交叉采样。

### 1. 启动速度与首帧开销对比（收起态 `combo`，单轮 5 次取后 4 次热启动均值）

| 指标 | 基线 `v1.5.8` (`b04c890`) | 优化后 | 变化 |
|---|---|---|---|
| 首帧胶囊可见耗时（第 1 轮热均 / 第 2 轮均值 / 纯净热启动） | 1,697.1 / 1,570.0 / 1,131.6 ms | **1,306.6 / 1,286.4 / 913.4 ms**（最快 **781.7 ms**） | **−18.1% ~ −23.0%** |
| 启动阶段累计进程 CPU 时间（第 1 / 第 2 轮） | 1,562.5 / 1,117.2 ms（均 1,339.9 ms） | **974.0 / 1,066.4 ms**（均 **1,020.2 ms**） | **−23.9%** |
| 首帧私有内存（第 1 / 第 2 轮） | 49.8 / 50.2 MB | **42.8 / 42.5 MB** | **−14.7%（−7.4 MB）** |
| 首帧分层窗口物理像素尺寸（200% DPI） | `600×440`（264,000 px） | **`442×58`（25,636 px）** | **−90.3% 首帧像素面积** |

### 2. 稳态 CPU / GPU / 内存 / 句柄对比（38 秒预热后连续采样）

| 场景 | 指标 | 基线 `v1.5.8` | 优化后 | 变化 |
|---|---|---|---|---|
| **收起态 `pet` 小形象**<br>（软件渲染，呼吸/眨眼动画） | CPU（ms/s）<br>工作集 / 私有内存（MB）<br>线程 / 句柄数<br>分层窗口物理像素 | 39.1（18.8..65.6）<br>20.1 / 59.8<br>39 / 992<br>`178×104`（18,512 px） | **25.0**（6.2..50.0）<br>**26.6 / 49.1**<br>**33 / 727**<br>**`114×52`**（5,928 px） | **CPU −36.1%**<br>**私有内存 −10.7 MB（−17.9%）**<br>**−6 线程 / −265 句柄（−26.7%）**<br>**像素带宽 −68.0%** |
| **收起态 `combo` 信息胶囊**<br>（CPU/内存/GPU/磁盘/温度/外设） | CPU（ms/s）<br>工作集 / 私有内存（MB）<br>线程 / 句柄数<br>分层窗口物理像素 | 87.5（56.2..112.5）<br>45.1 / 73.8<br>40 / 1,002<br>`635×110`（69,850 px） | **44.5**（21.9..93.8）<br>**30.8 / 61.9**<br>**34 / 766**<br>**`571×58`**（33,118 px） | **CPU −49.1%**<br>**工作集 −31.7% / 私有 −11.9 MB**<br>**−6 线程 / −236 句柄（−23.6%）**<br>**像素带宽 −52.6%** |
| **展开态 `MonitorPage` 监控页**<br>（软件渲染，1Hz 曲线/核心/进程榜） | CPU（ms/s）<br>工作集 / 私有内存（MB）<br>线程 / 句柄数<br>分层窗口物理像素 | 53.9（46.9..62.5）<br>168.4 / 83.1<br>40 / 1,065<br>`668×500`（334,000 px） | **25.0**（21.9..28.1）<br>**154.1 / 72.4**<br>**33 / 865**<br>**`588×448`**（263,424 px） | **CPU −53.6%（腰斩）**<br>**工作集 −14.3 MB / 私有 −10.7 MB**<br>**−7 线程 / −200 句柄**<br>**像素带宽 −21.1%** |
| **展开态 `MonitorPage` 监控页**<br>（**GPU 硬件渲染** `SoftwareRender=false`） | CPU + D3D 回读（ms/s）<br>工作集 / 私有内存（MB）<br>线程 / 句柄数<br>分层窗口物理像素 | 44.5（43.8..46.9）<br>293.7 / 210.1<br>56 / 1,102<br>`668×500`（334,000 px） | **34.4**（25.0..43.8）<br>**277.9 / 190.9**<br>**49 / 893**<br>**`588×448`**（263,424 px） | **CPU/回读 −22.7%**<br>**工作集 −15.8 MB / 私有 −19.2 MB**<br>**−7 线程 / −209 句柄**<br>**GPU 回读像素 −21.1%** |

> 注：未越过 15 秒初始化期的早窗采样中，GPU 硬件渲染展开监控页由基线 `143.0 ms/s` 降至 `36.7 ms/s`（**−74.3%**），主要来自免除启动期冗余 LHM 二次预热与 WMI 查询。

### 3. 关键微基准拆解

- **`SystemMonitor` 全原生 `pdh.dll` 替代 `System.Diagnostics.PerformanceCounter`**：新增 `PdhCounterGroup`（单查询批量读取物理盘与主频计数器）与 `PdhWildcardQuery.EnumerateInstances`，彻底移除 `System.Diagnostics.PerformanceCounter` NuGet 包与全部实例。实测 `SampleCore(Dash)` 单轮仅 **0.83 ms**（CPU ~0.00 ms），`SampleCore(MonitorPage)` 含逐核/GPU/分卷/进程榜仅 **9.72 ms**，常驻句柄减少 **200–265 个**、私有内存减少 **10–19 MB**（不再加载 `HKEY_PERFORMANCE_DATA` Perflib 注册表字符串表）。
- **`ThermalService` 与双显卡 GPU 省电优化**：删除 `IslandWindow` 启动 5 秒无条件 `_primeTimer`（省去 `pet`/`clock` 等无温度视图下 `LHM Computer.Open()` 的 **625 ms CPU / 1.99 s 墙钟 / ~11 MB 私有内存**）；非提权态直接跳过必败且每次耗时 **335 ms** 的 `root\WMI\MSAcpi_ThermalZoneTemperature` 探测；对当前会话已通过 `HardwareProbeGuard` 验证的存储温度 IOCTL 路径建立直读缓存（免除每 10 秒一次 `FileOptions.WriteThrough` + `FlushFileBuffers` 物理刷盘）；双显卡笔记本收起态下对零功耗/零负载的次级休眠独显降频至 `1/6`（~30 秒），避免每 5 秒调用 NVAPI/ADL 阻止独显进入 `D3cold` 休眠。
- **`DeviceService` 无线外设扫描与无锁快照**：`HidPeripheralBatteryService` 对 `SetupDiGetClassDevsW` 枚举到的受支持厂商接口元数据做 3 分钟热插拔感知缓存（收到 `WM_DEVICECHANGE` 立即作废），`SamplePnpBluetoothBatteries` 对非蓝牙内部 `HID\` 无电量节点建立负缓存并复用 `[ThreadStatic]` 属性缓冲，消除无 2.4GHz 接收器机器上每轮 **~41.7 ms CPU** 的 SetupAPI / PnP 枚举开销；`DeviceService.Snapshot` 改为原子引用直读（零锁、零 `.ToList()` 拷贝）。
- **分层表面像素带宽与 GPU/DUCE 资源防抖**：
  - `IslandWindow` 启动移除 `ExpandedPanel` 683 行 XAML 预实例化（改为指针靠近 60 DIP 或首次展开时按需构建），并在 `OnSourceInitialized` 直接按紧凑胶囊定位窗口，首帧分层表面由 `600×440` 降至 `442×58`（**−90.3%**）。
  - 收紧 `CompactPadX/Y`（`48/36 → 16/10`）与 `WindowMargin`（`40 → 14`），并修复收起态弹簧动画误扩至 `600×448` 全尺寸窗口的问题（改为 `Rect.Union(当前胶囊, 目标胶囊)` 紧凑包裹），同时将 `combo` 网速最小槽宽由 `"99.9K"` 扩至 `"999.9K"` 并引入 `ComputeComboVisualHash` 跳过无视觉变化的重排重绘。
  - `RenderKit`（Windows WPF 与 macOS Avalonia 双端）统一量化动态半透明画刷/画笔 Alpha（`& 0xF8`）与 Opacity（`2%` 步进），`MonitorPage` 缓存与快照绑定的 `StreamGeometry` 波形，macOS `SkiaOptions.MaxGpuResourceSizeBytes` 封顶 `32 MB` 并仅在 `DEBUG` 启用 `LogToTrace()`。
  - 延迟重型冷路径：`AiQuotaEngine` 推迟 **950 KB** `model-prices.json` 解析与 `HttpClient` 创建至首次激活配额视图；`I18n.Tables` 静态内部类使简中启动词典零构造；`WeatherService` 推迟至首次进入 `clock` 视图再发起 HTTPS 请求；`StartupService` 通过 `TaskCache\Tree` 注册表 `0.03 ms` 短路免除未建计划任务时的目录 DLL ACL 扫描。

### 4. 已验证并调整/回退的尝试（防止重复踩坑）

- **开启 `.NET 8` 默认 `TieredCompilation=true`（含 `TieredPGO=true`）**：实测可将热启动首帧可见耗时压到 `913 ms`，但动态 PGO 会在启动后 10–30 秒对高频渲染/采样函数注入计数并触发后台 Tier-1 PGO 重编译突刺。**调整结论**：采用 `TieredCompilation=true` + `TieredCompilationQuickJit=true` + `TieredCompilationQuickJitForLoops=false` + `TieredPGO=false` + `PublishReadyToRun=true`，兼顾冷方法 QuickJIT 快速启动与稳态零 PGO 重编译突刺。
- **后台 35 秒定时自瘦身调 `TrimSelfWorkingSet()`**：原逻辑每轮执行两次阻塞式 `GC.Collect(2, Aggressive, blocking: true, compacting: true)` + LOH 压缩并清空 `RenderKit` 在用冻结画刷缓存，导致 35–42 秒窗口出现单窗 `~130 ms/s` CPU 毛刺与画刷重建。**调整结论**：保留深度 `TrimSelfWorkingSet()` 供用户手动点击「清理内存」按钮使用，后台定时自瘦身改为轻量非阻塞 `TrimSelfIdle()`（保留画刷缓存、不做阻塞式 LOH 压缩，仍调用 `EmptyWorkingSet` 将收起态工作集压在 `26–31 MB`）。

### 5. 代码精简与程序体积瘦身（`285` 文件 → `7` 文件）

| 指标 | 基线 `v1.5.8` (`b04c890`) | 优化后 | 变化 |
|---|---|---|---|
| **发布 / 安装目录 (`publish\win-x64`)** | `214.95 MB`（`285` 个文件） | **`70.75 MB`（`7` 个文件）** | **−144.20 MB（−67.1%），散落文件 −97.5%** |
| **绿色便携压缩包 (`Portable .zip`, Optimal)** | `82.62 MB` | **`60.20 MB`** | **−22.42 MB（−27.1%）** |
| **Inno Setup 安装包 (`lzma2/max .exe`)** | `60.98 MB` | **`59.59 MB`** | **−1.39 MB**（覆盖升级自动清理旧版 ~144 MB 散落 DLL） |
| **单文件包热启动首帧可见耗时** | `1,570.0 ~ 1,697.1 ms` | **`1,065.0 ms` 均值**（最快 `998.1 ms`） | **−32.2% ~ −37.2%** |

关键改动与避坑记录：

- **裁剪重型与跨平台冗余 NuGet 依赖**：
  - `NAudio` 元包收窄为 `NAudio.Wasapi`（直引 `MEDIASUBTYPE_IEEE_FLOAT` GUID，移除 `NAudio.WinForms` / `Midi` / `Asio` / `WinMM` 等 5 个无用程序集）。
  - 移除 `System.Text.Encoding.CodePages`（`842 KB`，改用 `ProcessRunner` 内 `kernel32.dll!MultiByteToWideChar` 原生 `CP_ACP` / `CP_OEMCP` 解码）、`System.ServiceProcess.ServiceController`（改用 `advapi32.dll` SCM 原生调用控制 `bthserv`）与 `System.Diagnostics.PerformanceCounter`。
  - 排除 `LibreHardwareMonitorLib` 传递引入的 Linux 专用 `Mono.Posix.NETStandard`（`ExcludeAssets="all"`，省去 `libMonoPosixHelper.dll` 等约 `2.0 MB`）。
- **单文件压缩发布与 WindowsDesktop 运行时包定向瘦身**：
  - 启用 `PublishSingleFile=true` + `EnableCompressionInSingleFile=true` + `SatelliteResourceLanguages=en`（界面多语言由内置 `I18n.cs` 承载，省去 17 个 `zh-Hans\*.resources.dll`）+ `DebugType=none`，并对冷路径重库配置 `PublishReadyToRunExclude`，仅保留高频启动核心程序集的 R2R 原生码。
  - 在 `AfterTargets="ResolveRuntimePackAssets"` 同时从 `@(RuntimePackAsset)` 与 `@(ReferenceCopyLocalPaths)` 剔除未使用的 `System.Windows.Forms*`、`WindowsFormsIntegration*`、`Microsoft.VisualBasic*`、`System.Design*` 与调试符号组件（`Microsoft.DiaSymReader.Native*`、`mscordaccore*`、`mscordbi`、`createdump`），最终目录仅剩 `BrimPod.exe`（`61.30 MB`）+ 6 个 WPF / VC / SQLite 原生 DLL。
  - **已踩坑回退项（严禁剔除 `System.Windows.Controls.Ribbon.dll`）**：WPF 在 `Ribbon` 程序集上注册了默认 XAML 命名空间 `[XmlnsDefinition("http://schemas.microsoft.com/winfx/2006/xaml/presentation", ...)]`。当 `ScrollViewer` 加载默认 BAML 模板触发 `CommandConverter` 时，`Baml2006SchemaContext.EnsureXmlnsAssembliesLoaded` 会强行加载该命名空间下的全部程序集；若剔除 `Ribbon` 会抛出 `XamlParseException -> FileNotFoundException`（已由 6 页面实机 `crash.log` 零字节门禁捕获并保留该组件，压缩后仅占 `0.51 MB`）。
- **跨模块代码合并与死代码清理**：统一双端外部命令执行器 `ProcessRunner`、合并 `NativeMethods` 重复 Win32 P/Invoke（进程路径、内存状态、电池状态、图标句柄销毁与 PE 图标自提取）、抽取 `DpiAwareElement` 消除 5 个自绘页面的重复 DPI 缓存样板、复用 `FluentChrome.ThinScrollBarStyle` 替代 `XamlReader.Parse` 字符串解析，并清理单显示器旧亮度接口与未引用的 `RenderKit` 仪表盘/折线方法。

## 2026-12-15 · 1.5.3 之后：代码精简、GPU 计数器查询收窄、软件渲染整机对比（对比 8964dd8）

测试环境：本机 14 逻辑核、200% DPI、.NET 8。整机对比按「测量方法」一节的流程做（预热 40 秒、9 个 10 秒窗口、两轮且第二轮逆序），三个版本都以**非管理员**运行，共用同一份用户的 `settings.json`（长期小形象模式、Cyberpunk 主题、贴顶）。

### 整机对比（收起态）

| 指标 | 基线 `8964dd8` | 清理后 | 清理后 + 软件渲染 |
|---|---|---|---|
| CPU 第 1 / 第 2 轮（ms/s） | 58.3 / 47.0 | 58.9 / 42.4 | **37.3 / 34.7** |
| CPU 两轮均值（ms/s） | 52.7 | 50.7 | **36.0（−32%）** |
| 私有内存 第 1 / 第 2 轮（MB） | 138.3 / 117.2 | 126.1 / 118.3 | **53.7 / 53.2** |
| 工作集 第 1 / 第 2 轮（MB） | 68.5 / 47.1 | 55.2 / 50.2 | **33.7 / 33.8** |
| 线程数 | 50 | 50 | **33** |
| 句柄数 第 1 / 第 2 轮 | 1046 / 972 | 973 / 966 | 931 / 927 |

怎么做的：

- 「基线」是改动前的发布版本，「清理后」是当前工作区的发布版本，都从 publish 目录直接运行。
- 「清理后 + 软件渲染」和「清理后」是**同一个 exe**，只多一个启动钩子（环境变量 `DOTNET_STARTUP_HOOKS`）在 Main 之前设 `RenderOptions.ProcessRenderMode = SoftwareOnly`。钩子里写了标记文件，证明它确实执行了。所以后两组只差渲染模式这一个变量。
- 非管理员运行必须带 `--no-task-relaunch`，否则程序会借管理员自启计划任务把自己换成管理员实例（而且换成安装目录那个 exe），被采样的进程就没了。

结论：

- **清理后 vs 基线：测不出差别。** CPU 两轮均值只差 2 ms/s，而同一个版本两轮之间就差 11–17 ms/s；私有内存均值 127.8 → 122.2 MB，也在两轮波动范围之内。删掉的 640 行本来就不在运行路径上，这个结果符合预期。
- **软件渲染：两轮都明显更低，和先后顺序无关。** CPU 比同轮的「清理后」低 37% / 18%，就算拿硬件渲染里最好的那一轮（42.4）来比也低 12%。私有内存两轮都在 53 MB 左右，比「清理后」少 65–72 MB（约 −58%）；工作集稳定在 34 MB，少 36–42%；线程少 17 个。
- 幅度比空窗口对照大得多（对照里私有内存只差约 40 MB）。多出来的部分推测是硬件渲染时加载进进程的显卡驱动及其线程，没有单独验证。
- **只测了收起态。** 展开面板（文字、列表、展开动画、切页）在软件渲染下的占用没测；观感由维护者在装好 1.5.4 的本机上确认过（2026-12-16），显示和操作正常。空窗口对照里展开尺寸下软件渲染每帧也更便宜（7.9 ms 对 10.3 ms），但那是个空胶囊；展开窗口的像素数取决于系统缩放（这次是 200%），300% 下是这次的 2.25 倍，软件合成的成本会跟着涨。

状态：**软件渲染已进正式代码，默认开启。** 启动时在创建任何窗口之前应用（`RenderModeSetting.Apply`）。退路是设置中心「行为开关」里的「软件渲染」开关（即 `settings.json` 的 `SoftwareRender`，重启生效），「全部重置」会把它恢复为开。

正式代码这条路没有再做两轮对比。它和对比时用的启动钩子做的是同一件事——在创建任何窗口之前给同一个静态属性赋值——由单测 `RenderModeTests` 覆盖。

1.5.4 装到本机后的第一次真机运行（2026-12-16，管理员权限，启动后第 2–8 分钟）：GPU Engine 计数器里该进程 0 个实例，确认没走显卡；CPU 均值 33.6 ms/s、私有内存 106 MB、线程 43，此前 1.5.3 的管理员实例是 69–78 ms/s、167 MB、55 个线程。这只是同一台机器上管理员实例之间的参照，时间短、条件不对等，不能代替上面那张两轮对比表。

### 两项微基准

| 项目 | 前 | 后 | 变化 | 怎么测的 |
|---|---|---|---|---|
| GPU 引擎计数器一轮读取 | 0.67 ms（541 个实例） | 0.36 ms（148 个实例） | **−46%** | 独立微基准链接同一份 `PdhWildcardQuery.cs`，同一进程内两种查询交替各跑 8 轮 × 60 次 |
| 代码量 | — | 删除无引用代码约 640 行，涉及 31 个文件 | — | 引用扫描（src + tests + tools + 打包脚本）确认无引用后删除；371 条测试、0 警告不变 |

结论：**GPU PDH 查询不是 combo 视图高占用的原因**。11-29 那张分视图表把 combo 比 clock 多出的约 110 ms/s 归到「GPU PDH 通配查询」等采样上，这次量了：一轮读取不到 1 ms，每秒一次，最多占 1 ms/s。收窄后每秒省 0.3 ms，在整机 CPU 上看不出来。combo 多出来的开销还得从别处找（LHM 温度、磁盘计数器、设备电量都还没单独量）。

参照：用户当时的管理员实例只读采样是 CPU 69.4 ms/s、工作集 62–66 MB、私有内存 215 MB。它跑了很久、展开过面板，和上面每次 130 秒的短跑不能直接比。

### 背景：裸 WPF 分层窗口对照（硬件渲染 vs 软件渲染）

这段对照是在整机对比之前做的，用来判断值不值得做整机对比。结论：收起态的动画渲染成本主要是 WPF 分层窗口自身的，不是 BrimPod 的绘制代码。

方法：独立的最小 WPF 程序，只画一个带两只眼睛的圆角胶囊，窗口样式与 BrimPod 相同（`AllowsTransparency` + `WS_EX_LAYERED|TOOLWINDOW|NOACTIVATE`，200% DPI）。关掉分层编译，预热 8 秒后测 20 秒。`静止` 是完全不重绘。

| 窗口尺寸 | 帧率 | 硬件渲染 CPU | 软件渲染 CPU | 硬件渲染 工作集 / 私有 | 软件渲染 工作集 / 私有 |
|---|---|---|---|---|---|
| 82×32 DIP（小形象胶囊） | 静止 | 0 | 0 | 120.1 / 74.4 MB | 77.4 / 35.3 MB |
| 82×32 DIP | 10 fps | 32.8 ms/s（3.65 ms/帧） | 14.1 ms/s（1.55 ms/帧） | 147.9 / 102.4 MB | 78.0 / 35.8 MB |
| 82×32 DIP | 30 fps | 62.5 ms/s（2.96 ms/帧） | 19.5 ms/s（0.93 ms/帧） | 158.0 / 113.2 MB | 79.5 / 37.4 MB |
| 300×44 DIP | 1 fps | 3.1 ms/s | 1.6 ms/s | 140.0 / 94.4 MB | 77.6 / 35.5 MB |
| 770×500 DIP（展开时的窗口） | 静止 | 0 | 0 | 159.0 / 98.4 MB | 89.3 / 41.4 MB |
| 770×500 DIP | 30 fps | 217.9 ms/s（10.33 ms/帧） | 157.1 ms/s（7.93 ms/帧） | 189.5 / 138.7 MB | 90.7 / 42.8 MB |

怎么读：

- 小窗口下硬件渲染每帧固定要 3 ms 左右，和画的东西多少无关（1 fps 和 30 fps 的每帧成本一样）。这是「渲染 → 从显卡回读 → `UpdateLayeredWindow`」的固定开销。软件渲染没有回读，每帧约 1 ms。
- 11-29 测到 pet 视图约 100 ms/s，并判断「基本是 30/20fps 的动画渲染开销」。这张表对得上：光是 30 fps 的空窗口就要 62 ms/s。
- 硬件渲染常驻多占约 40 MB 工作集 / 私有内存，窗口越大差得越多（展开尺寸下差 70 / 57 MB）。
- 展开尺寸下两种模式都贵（每帧 8–10 ms），软件只便宜约 28%。大窗口的成本主要在合成整张分层位图，不在回读。

按这张表推算，收起态 30 fps 时约省 40 ms/s、10 fps 时约省 19 ms/s，常驻内存约省 40 MB。整机对比的实测结果见本节开头。

## 2026-12-07 · 1.4.1 macOS 专项性能、体积与功耗优化（Apple Silicon，对比 0f3bb85）

测试环境：Apple Silicon（`arm64`）、macOS 27.2.1、`.NET 8.0.100`，对比 `publish.sh` + `make-app.sh` 产物与实机运行指标：

| 指标 | 优化前（`0f3bb85`） | 优化后（`1.4.1`） | 变化 |
|---|---|---|---|
| `BrimPod.app` 应用包总体积 | ~102 MB | **56 MB** | **−45%** |
| `Island.Avalonia` 主程序体积 | 81.0 MB | **36 MB** | **−55.5%** |
| 随包 `.dylib` 数量 | 6 个（含 2 个无用 Windows 传递库） | **4 个** | 移除 2 个冗余库 |
| `island-thermal` 单次采样耗时 | 1,075 ms + 每次 fork/exec | **93 ms**（`--serve` 缓存 SMC 键） | **−91%（11.6×）** |
| 随包原生辅助工具待机 CPU（`island-thermal` / `island-hotkey` / `screen-guardian`） | 持续轮询（`ScreenGuardian` 250ms 忙轮询） | **0.0% / 0.0% / 0.0%** | 信号量 + 常驻待机 |
| 启动冷等待（屏幕已唤醒） | 同步 `Thread.Sleep(350)` | **0 ms**（`CGDisplayIsAsleep` 检测） | **−350 ms** |
| 发布构建原生工具重复编译次数 | 3 次 | **1 次**（增量跳过） | 构建耗时大幅缩短 |

### 改动清单（全部保留）

| 改动 | 说明 |
|---|---|
| `Island.Avalonia.csproj` 条件剔除 Windows 专属依赖与源码 + `EnableCompressionInSingleFile` + 低占用并发 GC | 去掉 `LibreHardwareMonitorLib` / `System.Management` / `PerformanceCounter` 与 6 份 Windows 采样源码，包体直降 45% |
| `island-thermal --serve` 常驻模式 + 首次发现缓存 SMC 浮点键 | 消除每 3–6s 的 fork/exec 与 2,000+ 次 SMC 键遍历（`1,075 ms → 93 ms`） |
| `ClipboardHistory` 接入 `NSPasteboard.changeCount` O(1) 变更检测 + 敏感格式前置跳过 | 消除截图滞留剪贴板时每 1.5s 在 UI 线程重复拷贝高达 50 MB 的 LOH 分配 |
| `MacMediaService` 通过 `NSRunningApplication` 预检播放器运行态 | 未运行 Apple Music / Spotify 时零 `osascript` 子进程 |
| `ResizeCanvas` 修复 AppKit 左下角 Y 坐标 + 动画前一次性预分配过冲窗口尺寸 + `WakeFrame()` | 消除展开期间 120Hz `setFrame` 抖动、底边闪跳与待机 250ms 首次交互延迟 |
| `RenderKit.Bitmap` `ConditionalWeakTable` 快路径 + 360° 弧缓存 + `Glyph` 单例图标 + 缩略图/预览大图即时释放 | 消除监控页每帧 SHA-256 与截图原生内存/隐私滞留 |
| `LunarSettings` mtime 内存缓存 + `ScreenGuardian` 信号量唤醒 + `DisplayControl` 内建屏 `<1ms` 快路径 | 消除每 2s `defaults export` 与 250ms WindowServer/IOKit 忙轮询 |

## 2026-12-02 · 1.3.1 切页、设置中心与高频渲染优化（对比 dff1d07）

测试环境：14 逻辑核、200% DPI（3072×1920）、同一份用户 `settings.json`，用独立 WPF 计时探针实测展开面板 6 页签切换及设置中心打开/切页（`ui` = UI 线程同步耗时，`toIdle` = 渲染落定至 `ApplicationIdle` 耗时）：

| 交互操作 | 优化前（`dff1d07`） | 优化后（`1.3.1`） | 变化 |
|---|---|---|---|
| 切到「额度」页（`SelectPage Quota`） | 1,391 ms | **30 ms** | **−97.8%（46×）** |
| 切到「剪贴板」页（`SelectPage Shelf`） | 73 ms | **15 ms** | **−79.5%** |
| 切到「控制」页（`SelectPage Control`） | 66 ms（5 + 61） | **28 ms**（3 + 25） | **−57.6%** |
| `new SettingsWindow(appearance)` | 166 ms | **34 ms** | **−79.5%（5×）** |
| `SettingsWindow.Show()`（含落定） | 289 ms（246 + 43） | **95 ms**（94 + 1） | **−67.1%（3×）** |
| 打开设置中心总耗时 | 455 ms | **129 ms** | **−71.6%（3.5×）** |

### 改动清单（全部保留）

| 改动 | 说明 |
|---|---|
| `AiQuotaEngine.RefreshAsync` 整体转入 `Task.Run` 并并发调用各配额源 | 修复此前 `SetActive(true)` 在 UI 线程同步执行 SQLite / 进程枚举 / 文件读取导致切「额度」页卡死 1.39 秒的问题 |
| `SettingsWindow` 去掉整窗与 20+ 开关的 `DropShadowEffect`、5 个分页按需懒构建、缓存按钮模板并冻结开关画刷 | 消除 1520×1240 物理像素整树软件模糊重绘；系统页 `StartupService`（`schtasks`）、`NicCombo`、`PawnIoDetector` 全部异步化 |
| `RenderKit.AppIcon` 改为非阻塞后台加载；`RenderKit.Ring/Dial` 复用冻结 `TranslateTransform` 缓存 | 消除监控页进程榜 UI 线程 `SHGetFileInfo` 磁盘阻塞与每帧 `TranslateTransform` 分配 |
| `MonitorPage` / `AiQuotaPage` / `DevicesPage` / `MediaPage` 缓存 DPI；`MediaPage` 缓存封面裁切几何；`DevicesPage` 复用 `RenderKit.Ring`；`PetFace` 30fps 视线跟踪限定在岛体附近 | 降低收起待机与媒体/设备页持续重绘的 GC 与合成开销 |

## 2026-12-01 · 1.3.0 冷启动与首次展开可点击延迟优化（对比 500f9cd）

测试环境：14 逻辑核、200% DPI（3072×1920）、同一份用户 `settings.json`，用独立 WPF 计时探针逐阶段测量 `App` 启动、UI 线程 `DispatcherPriority.Input` 阻塞、展开可点击耗时及二次展开过冲停顿：

| 指标 | 优化前（`500f9cd`） | 优化后 | 变化 |
|---|---|---|---|
| `new IslandWindow(settings)` | 408 ms | **236 ms** | **−42.2%** |
| `OnLoaded`（`SourceInitialized → Loaded`） | 288 – 305 ms | **28 ms** | **−90.5%** |
| 启动到首帧呈现（`ContentRendered`） | 858 – 1826 ms | **582 ms** | **−32% ～ −68%** |
| 首次展开 → 面板可点击 | 354 – 974 ms | **132 ms** | **−63% ～ −86%** |
| 展开过渡期最大输入阻塞 | 129 ms + 82 ms（过冲） | **0 ms**（仅落定后偶发 24 ms） | **−81% ～ −100%** |
| 二次展开末端过冲停顿（`openP ≈ 1.003`） | 100 ms（52 + 34 ms） | **0 ms** | **彻底消除** |
| 退出时 `ThermalService.Dispose()` | 2747 ms（后台 LHM 持锁） | **46 ms** | **−98.3%** |

### 改动清单（保留）

| 改动 | 说明 |
|---|---|
| `VolumeService` 延迟创建 `MMDeviceEnumerator` 并将首次端点订阅/麦克风初读迁至线程池 | 消除启动期 UI 线程同步 CoreAudio COM 阻塞（实测省 ~112 ms） |
| `TrayIcon` 改用轻量 `HwndSource` 替代隐藏 WPF `Window`，与右键菜单一并延后至 `DispatcherPriority.Background` | 岛体首帧呈现与首次点击不再被托盘创建及 20+ `MenuItem` 构造挡住 |
| `ClipboardService.Attach` 仅同步挂监听，历史加载转 `Task.Run`；`OnLoaded` 心跳日志转后台；非紧急预热（设备/天气/面板数据/模板）延后 600ms | `OnLoaded` 从 ~300 ms 降至 28 ms |
| 收起态启动直接用单次原子 Win32 `SetWindowPos`（`SetWindowBoundsDip`）定位紧凑窗口 | 消除启动期先扩 `1120×500` 再缩回的 12 次分层表面重排，并替代 4 次顺序属性写 |
| `RequiredExpandedWidth()` 预留 `28px` 弹簧过冲余量 | 消除 `_bodyW` 阻尼 0.82 过冲 560→574px 时每帧触发 `SetWindowPos` 重建分层表面引起的 82ms+52ms 卡顿 |
| 新增 `WakeAnimation()` 并在 `CompositionTarget.Rendering` 活跃时暂停 `_frame`；`_frame` 与后台数据回调降至 `DispatcherPriority.Background` | 避免待机 500ms 档下展开要干等低频 tick、避免动画期间每帧双跑 `FrameStep()`，并保证鼠标点击（`Input` 优先级）恒优于后台数据刷新 |
| 展开可点击阈值由 `openP > 0.9` 调整为 `_expanded && openP > 0.50`，展开态左键不再被 `islandCanvas` 捕获拖拽 | 面板半开约 130 ms 即响应点击，收起瞬间立刻禁点 |
| 开启 `ConcurrentGarbageCollection=true`；`ExpandedPanel.SelectPage(Control)` 隐藏态不跑 WMI/`powercfg`；画刷全冻结；`ThermalService.Dispose` 不在 UI 线程死等 LHM 锁 | 消除启动/展开 Gen2 全停顿与退出卡死 |

### 被回退的改动

- **移除 `500f9cd` 中对 `expandedPanel` 临时挂/卸 `BitmapCache` 的做法**：实测 `openP > 0.001` 首次挂 `BitmapCache` 会触发 90–126 ms UI 渲染停顿，`openP >= 0.995` 卸缓存时又在用户刚要点按钮的瞬间触发 52–72 ms 二次重绘停顿；去掉后配合 `RequiredExpandedWidth` 过冲余量与空闲模板预热，展开过渡输入阻塞降为 0 ms。

## 2026-12-01 · 1.3.0 流畅度与采样二次优化（对比 7644d41）

测试环境：14 逻辑核、200% DPI（3072×1920）、非管理员运行、同一份用户 `settings.json`（`PetHoverOnly=True`、`LastPage=quota`），预热 25 秒后采 6 个 8 秒窗口（`tools\perf-sample.ps1`）：

| 指标 | 优化前（`7644d41`） | 优化后 | 变化 |
|---|---|---|---|
| CPU 均值（ms/s） | 133.8 | **59.2** | **−55.8%** |
| CPU 区间（ms/s） | 62.5 – 267.6 | **3.9 – 134.8** | 峰值减半 |
| 私有内存（MB） | 148.7 | **141.8** | −4.6% |
| 工作集（MB） | 54.2 | **52.2** | −3.7% |
| 句柄数 | 1031 | **946** | −85 |

### 改动清单（全部保留）

| 改动 | 说明 |
|---|---|
| 展开/动画分层窗口按实际所需宽度开启（`RequiredExpandedWidth`） | 200% DPI 下不再固定开 `2240×1000` 物理像素，降至 `1280×1000`（单帧回读面积 −43%） |
| 展开/收起过渡期间给 `expandedPanel` 挂 `BitmapCache` | 过渡动画 60fps 不再逐帧重绘 60+ WPF 矢量控件，落定后清空以保持静止文字锐利 |
| 后台面板数据构建完成时延迟至展开动画落定再绑定（`_pendingPanelData`） | 消除展开中途整面板 XAML 重绑引起的掉帧卡顿 |
| 小形象 `IsActiveAnimation` 仅在光标实际移动时保持 30fps，平静慢呼吸降至 10fps（100ms） | 原来鼠标停在屏幕中间 ±420 DIP 区域就常驻 30fps |
| GPU PDH 600+ 实例通配查询节流至 2 秒一轮；收起态 LHM 温度采样降至 5 秒一轮 | 采样端 CPU 峰值减半（展开监控页仍保持 2 秒温度刷新） |
| `ModelPricingCatalog` 解析结果缓存 + `model-prices.json` 异步加载 | 消除启动主线程同步解析 917 KB JSON 与每条记录线性扫描 |

## 2026-11-29 · 1.2.0 渲染/采样优化（对比 10e7bac）

测试环境：14 逻辑核，非管理员运行，收起态 combo + 自动轮换，开启穿透模式。两轮测试交换了运行顺序。

| 指标 | 基线 第 1 轮 | 基线 第 2 轮 | 优化后 第 1 轮 | 优化后 第 2 轮 | 均值变化 |
|---|---|---|---|---|---|
| CPU（ms/s） | 185.6 | 137.3 | 116.8 | 98.8 | 161.5 → 107.8（**−33%**） |
| 私有内存（MB） | 212.7 | 210.4 | 176.3 | 161.8 | 211.6 → 169.1（**−20%**） |
| 工作集（MB） | 127.2 | 122.8 | 119.1 | 95.6 | 125.0 → 107.4（−14%，波动大） |
| 线程数 | 52 | 51 | 50 | 49 | −2 |
| 句柄数 | 1026 | 1047 | 1013 | 952 | 1037 → 983 |

结论：两种运行顺序下优化版都更低，保留。但要注意，两轮基线之间本身就差了 48 ms/s，所以 CPU 降幅是"明显但有噪声"，不是精确数字。

### 改动清单（保留）

| 改动 | 说明 |
|---|---|
| 收起静止时把分层窗口缩到刚好包住胶囊 | `AllowsTransparency` 窗口原来常驻 1120×500 DIP |
| 收起态展开面板设为 `Collapsed`，跳过隐藏页面的重绘和计时器 | 原来只设 `Opacity=0`，仍在视觉树里 |
| 帧率分档抽成纯函数 `IslandScheduling` 并加单测 | combo 只在跨分钟时重绘；静止态 500ms；pet 平静时 50ms |
| 穿透模式下停掉 30ms 指针跟踪计时器 | 原来每秒向 UI 线程投递 33 次 |
| 刘海几何 / 圆环弧 / 省略文本做缓存；去掉热路径上的 LINQ 和数组分配 | |
| 总 CPU 改用 `GetSystemTimes`；进程数/线程数改用 `GetPerformanceInfo` | 去掉 3 个 PerformanceCounter |
| 逐核、GPU、频率、分盘计数器改成按需懒创建（`SamplerDemand.Cores` / `Light`） | |
| 网卡列表缓存 30 秒 | 原来每秒调 `GetAllNetworkInterfaces` |
| 音量改为事件驱动，轮询从 500ms 降到 3s；`MicInUse` 改为后台缓存 | 原来每秒在 UI 线程做 COM 枚举 |
| 温度采样收起态改为 3 秒，跳过主板 SuperIO；连续 5 分钟不需要温度就关闭 LHM `Computer` | |
| 媒体 SMTC 只在媒体视图可见时轮询 | |
| GC：`ConserveMemory=9`，`RetainVM=false` | |
| 剪贴板缩略图按（序号, 时间）缓存 | 原来每次强制刷新都要重新解码全部图片 |
| 30 秒内再次展开面板时复用已有数据 | 不再每次悬停展开都起 netsh / WMI 查询 |
| 无线外设扫描改为插拔通知（`WM_DEVICECHANGE`）+ 放宽兜底周期 | 已知有外设时 30s，没有外设时 2 分钟 |
| 监控页进程榜改用 `NtQuerySystemInformation` 一次取快照 | 原来每 3 秒创建几百个 `Process` 对象 |

> 后面这 5 项（剪贴板缩略图、面板复用、外设扫描、温度空闲关闭、进程快照）只在展开面板、长时间待机或插拔设备时才起作用，上面的收起态基准测不到它们，**它们的效果还没有单独测过**。

## 2026-11-29 · 各收起视图单独占用（优化后版本）

方法：临时固定收起视图、关闭自动轮换（测完已恢复原设置），预热 30 秒后采 6 个 10 秒窗口。

| 视图 | CPU（ms/s） | 波动范围 | 工作集 | 私有内存 |
|---|---|---|---|---|
| clock 时间胶囊 | **14.6** | 4.7–25 | 50.5 MB | 134.3 MB |
| pet 小形象 | 99.7 | 40.6–225 | 69.6 MB | 147.3 MB |
| combo 信息胶囊 | **124.5** | 57.8–168.8 | 103.4 MB | 173.5 MB |

结论：之前猜测"CPU 主要耗在小形象动画上"是**错的**。

- combo 比 clock 高约 110 ms/s。combo 是 500ms 静止帧、按分钟重绘，渲染量很小，多出来的开销来自它额外要求的采样：GPU 引擎 PDH 通配查询（本机约 600 个实例，每秒一次）、磁盘计数器、LHM 温度（每 3 秒一次）、设备电量。**这是下一步最值得优化的地方。**
- pet 比 clock 高约 85 ms/s，pet 不采 GPU 和温度，所以这部分基本是 30/20fps 的动画渲染开销。

## 2026-11-29 · 定时内存修剪 开 / 关 对比

方法：同一份优化后代码，一份保留 `_selfTrimTimer`（启动 35 秒后修剪一次，此后每 15 分钟一次），另一份去掉它。各连续运行 18 分钟，每 30 秒记录 CPU、工作集、私有内存和缺页次数。设置为默认的 combo + 自动轮换。

| 指标 | 开启修剪 | 关闭修剪 |
|---|---|---|
| CPU（ms/s，18 分钟整体） | 98.6 | 93.4 |
| 缺页（次/秒） | 949 | 895 |
| 平均工作集 | **119.8 MB** | **258.1 MB** |
| 平均私有内存 | 184.3 MB | 177.9 MB |
| 第 15 分 35 秒那次修剪的前 / 后 2 分钟 CPU | 101.6 / 114.4 | 114.5 / 102.5（无修剪，作对照） |

结论：**保留**。修剪让平均工作集从 258 MB 降到 120 MB（−54%）；CPU 和缺页的差异（约 5%）比同一个版本自身的波动还小，测不出代价。私有内存基本不变，说明修剪只是把不常用的页交还给系统，没有真正减少分配。

## 待验证 / 未采纳

| 想法 | 状态 | 原因 |
|---|---|---|
| GPU PDH 通配查询 | 已量，不是主因 | 12-15 实测一轮读取 0.67 ms（已收窄到 0.36 ms），每秒最多占 1 ms/s。combo 比 clock 多出的约 110 ms/s 另有来源，LHM 温度 / 磁盘计数器 / 设备电量还没单独量 |
| 软件渲染（`RenderMode.SoftwareOnly`） | 已采纳，默认开 | 收起态 CPU −32%、私有内存约 −58%、线程 −17，两轮一致，见 12-15 一节。还没做的：展开面板在软件渲染下的占用没单独测，换更高缩放的屏幕前建议先实测；观感已由维护者实机确认（2026-12-16） |
| 缺页约 900 次/秒 | 待查 | 修剪开关两边都这么高，与修剪无关。怀疑 `GC.RetainVM=false` 让 GC 频繁把内存还给系统再重新申请，需要对比 `RetainVM` 开 / 关 |
| pet 视图动画 | 暂不改 | 约 85 ms/s，降帧率会直接影响观感，先处理 combo。12-15 补充：成本主要在 WPF 分层窗口自身（空窗口 30 fps 就要 62 ms/s），除了降帧率还可以试软件渲染 |
