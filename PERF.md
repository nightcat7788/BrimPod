# 性能记录（PERF.md）

每次性能改动都记在这里：前后数据、测量方法、结论。**被回退或没测的想法也要记**，免得下次有人重复尝试。

## 测量方法

```powershell
# 先退出正在运行的 MyIsland（单实例互斥），再分别对两个 exe 采样
powershell -ExecutionPolicy Bypass -File tools\perf-sample.ps1 -Exe <Island.App.exe> -Label <名字>
```

- 预热 40 秒后连续采 9 个 10 秒窗口，输出 CPU 毫秒/秒（1000 = 占满一个逻辑核）的均值、最小值、最大值，以及最后时刻的工作集、私有内存、线程数和句柄数。
- 对比必须用同一份 `%LOCALAPPDATA%\MyIsland\settings.json`、同样的权限（都非管理员或都管理员）和相同的窗口长度。
- 基线版本用 `git worktree` 检出旧提交单独 publish，两边都从 publish 目录直接运行。
- 默认设置开了「小形象 ⇄ 信息胶囊」自动轮换（pet 30 秒 / combo 15 秒），所以单个 10 秒窗口的波动很大（大约 25–240 ms/s）。**看多轮均值，不看单个窗口。**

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
| combo 的采样开销（GPU PDH 通配查询、LHM 温度） | 下一步 | 见上面的分视图数据，约 110 ms/s。可以考虑：GPU 占用降到 2 秒一次、缓存 PDH 实例过滤结果、温度只在数值会显示时采样 |
| 缺页约 900 次/秒 | 待查 | 修剪开关两边都这么高，与修剪无关。怀疑 `GC.RetainVM=false` 让 GC 频繁把内存还给系统再重新申请，需要对比 `RetainVM` 开 / 关 |
| pet 视图动画 | 暂不改 | 约 85 ms/s，降帧率会直接影响观感，先处理 combo |
