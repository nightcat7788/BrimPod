# 更新日志

格式：每个版本一节，`## [x.y.z]` 开头。发布流程（`.github/workflows/release.yml`）会把对应版本这一节原样作为 GitHub Release 的说明。

## [1.6.8]

### 本地状态持久化、更新完整性与依赖安全修复（Windows & macOS）
- **MCP 关闭竞态与协议健壮性**：状态保存新增启用代次校验，关闭 MCP 后，关闭前已排队的旧后台任务不得重新创建 `mcp-state.json`；重新启用后新代次可正常保存。`Content-Length` 帧在 EOF 提前、声明长度不足或 UTF-16 代理项异常时直接拒绝，不再把截断正文交给 JSON-RPC 层。
- **电量历史时钟回拨保护**：旧时间戳不再驱动破坏性修剪，大幅回拨的乱序样本会被拒绝，且不会清除本机或任何外设的较新有效电量记录。
- **网络流量历史时钟回拨保护**：账本记录运行期已见最新日期作为未来上界，系统时钟回拨再恢复后，原有日期、上下行流量与历史统计仍然保留；新实例加载时仍会清理异常未来日期。
- **应用内更新完整性校验**：下载完成后强制校验非空、响应声明长度与 Release 资产预期大小；无 `Content-Length` 或 SHA-256 时，短包同样会被拒绝并保留旧文件，不会进入退出/重启更新阶段。
- **依赖安全升级**：`Microsoft.Data.Sqlite` 升至 **8.0.34**，原生 SQLite 显式覆盖至 **3.53.3**，`Tmds.DBus.Protocol` 升至 **0.21.3**；直接与传递依赖漏洞复扫全部无发现。
- **回归验证**：新增 MCP 旧代次/重新启用、截断帧、电量与流量时钟回拨、更新短包等 **6 条**回归断言；严格 Release 构建 **0 警告、0 错误**，`Island.Tests` **633 / 633 PASS**。

## [1.6.7]

### 全仓安全加固、7×24 稳定性修复、性能优化与跨端架构收敛（Windows & macOS）
- **安全与权限加固（Windows）**：
  - **管理员态自更新防 TOCTOU 提权**：提权运行时更新包与 `.ps1` 更新脚本直接落盘至管理员独占 ACL 且无重解析点的 `%ProgramData%\BrimPod\updates`（零触碰用户可写 `%LOCALAPPDATA%`）；脚本执行安装/解压前二次强校验更新包 SHA-256，退出前幂等复核 ACL 与脚本 SHA-256。
  - **Inno Setup 安装器加固**：`ShouldHardenAppDir()` 严格限定 `{commonpf}`/`{commonpf32}` 非重解析真实目录，4 条 `icacls` 命令统一加 `/L` 防止穿透符号链接/目录联接；旧版目录清理移除 `cmd.exe /c rmdir`，改由 `ExecAsOriginalUser` 执行跳过重解析点的安全清理与原用户 `HKCU` 卸载项清理。
  - **划词翻译剪贴板防泄密**：`ClipboardService.SuppressRecording()` 嵌套引用计数 + 250ms 恢复宽限期覆盖划词模拟复制与写回，防止密码管理器等排除应用的敏感内容在写回时被录进剪贴板历史。
- **核心缺陷修复（Windows & macOS）**：
  - **Windows 渲染崩溃自愈恢复与异构多屏 DPI**：修正 `TryRecoverFromRenderThreadFailure()` 重启参数与 `ParseRestartPid()` 匹配，确保显卡驱动重置后可靠自愈切入软件渲染；移除 `IslandWindow.OnWndProc` 对 `WM_DPICHANGED` 的吞没，改由 `OnDpiChanged` 正确更新 DPI 缩放与重定位。
  - **macOS 外接屏色温预设（VCP 20）与电池插电检测**：修正 VCP 20 误走百分比模式导致写入错乱的问题（改为绝对值模式），关闭自动色温时不再误重置 RGB 滑块；修正 `ReadBatteryIOKit()` 改查标准 `"Power Source State" == "AC Power"`，消除 MacBook 插电误报低电告警。
  - **AI 额度凭据清理与并发竞态**：删除 AI 工具列时同步清理不再被引用的 `ai.browser.<source>` 凭据；新增 `_configGeneration` 与 `_pendingManualRefresh` 杜绝在途刷新覆盖编辑或复活已删列；本地 SQLite 统一 `NormalizeUnixTimestamp`、修复 `ParseOpenCodeGoUsageJson` 去重、JSONL 改用 `BoundedReadStream` 流式增量读取消除大对象堆（LOH）峰值。
  - **配置损坏恢复与双端重置一致**：`Settings.Save()` 写盘成功后清除 `_readFailed`；彻底移除废弃 `PetAutoCycle` 别名，双端「全部重置」统一恢复 `AutoCycleViews = true`；修复 `WeatherService` 永不过期的 IP 定位缓存（2 小时 TTL）与夏令时 `Age` 漂移。
- **7×24 长期常驻内存、性能与架构精简**：
  - **PID 泄漏与句柄安全**：Windows `ProcessTrafficSampler` 与 macOS `NettopTrafficTracker` 每轮立即回收退出 PID 并归档至有界 256 项已退出应用表，杜绝数周常驻泄漏与 PID 复用串账；Windows `HidPeripheralBatteryService` 超时异步 I/O 补齐 `DangerousAddRef`/`DangerousRelease` 防止 GC 提前关闭内核句柄。
  - **高性能渲染与省电**：`I18n.TryTranslateDynamic` 84 条正则全部提升为静态预编译字段 + O(1) 首字符快筛；macOS 亮度跟随优先 `<1ms` 进程内读取、`osascript` 暂停/仅宠物态退避至 4.5s（桌面宠保持听歌联动）、`nettop`/`ioreg`/`island-thermal` 异步解耦；各静态图像/画刷缓存全部有界裁剪，双端宠物几何缓存冻结。
  - **跨端底座收敛与巨型文件拆解**：将 `Spring.cs`、`Settings.cs`、`WeatherService.cs` 正式迁入 `src/Island.Core/Shared/`，`Island.Avalonia.csproj` 改用通配符链接；新增 `PetFaceCore`、`ThemeAndColorCore`、`ClipboardCore` 统一双端行为并删除冗余 `ClipLogic.cs`、`tools/LogoGen/` 与 18 张闲置中间 PNG；将 5 个 2,600–5,800 行巨型文件按职责拆分为清晰 `partial` 分片。
  - **全量回归门禁**：`UpdateChecker.DownloadAssetAsync` 增加 256 MB 流式上限与原子替换并补齐回归单测；`Island.Tests` 增至 **627 / 627 PASS**，`Island.Avalonia --self-test` 扩至 **21 / 21 PASS**。

## [1.6.6]

### 虚拟宠物互动升级与桌面独立悬浮小宠（Windows & macOS）
- **轻量情绪伙伴、无压力陪伴好感与 7 项系统情境联动（`PetCompanionEngine` + `PetCompanionStore`）**：
  - 本地原子持久化好感度与等级（`Lv.1–Lv.6`，`SemaphoreSlim` 串行写盘 + 单调版本号 + `pet.json.tmp.<pid>.<guid>` 原子替换 + 256 KB 上限 + 退出 `FlushAndSave`），**永不衰减、不扣血、不弹窗打扰**。
  - 保留高温流汗（`hot`）、高盘载晕眩（`dizzy`）与深夜困倦（`sleepy`），新增 7 项矢量微动效情境与互动表情：听歌点头冒音符（`music`）、倒计时专注微光（`focus`）、倒计时完成撒花庆祝（`celebrate`）、低电量虚弱（`low_battery`）、插电充能闪电（`charging`）、复制剪贴板 / 切换输入法好奇探头（`peek`）以及呼噜开心（`purr`）。
- **收起态原位撸宠手势、1.5s 极简情绪气泡与 6 款纯矢量小配饰**：
  - **悬停左右轻抚（`HoverPettingDetector`）**：在收起态小形象上方左右轻抚自动触发呼噜颤动与爱心粒子（不占左键，与自由拖动胶囊和单击展开零冲突）；按下弹性挤压（`Spread`）+ 非拖拽左键戳戳连击链（`surprise → laugh → love → shy → dizzy`）。
  - **1.5s 瞬态情绪气泡**：互动或关键情境变化时弹出极简轻语胶囊，严格让位于全屏隐藏、倒计时到期横幅与输入法轻提示，空闲时 0px 零占位，设置项可一键关闭。
  - **6 款纯矢量头饰（零位图开销）**：`小芽`、`蝴蝶结`、`耳机`、`墨镜`、`皇冠`、`光环` 与 `情境自动`（听歌自动戴耳机、专注自动戴光环/小芽等），全 8 款形象与深浅主题自适应且平静态维持 10fps 省电。
- **监控页内嵌「宠物伙伴」二级子视图（不增加第 7 顶栏页签）**：
  - 双端复用既有监控页二级子视图，内置 2x 实时互动舞台、当前心情与等级进度条、今日陪伴/互动统计、`摸摸头 / 投喂零食 / 逗一逗` 按钮、配饰解锁切换及款式/配色快捷轮换；双端托盘/右键菜单均新增「宠物伙伴」直达项。
- **可拖出到桌面的纯透明独立悬浮小宠（`DesktopPetWindow` + `DesktopPetPolicy`）**：
  - **双入口拖出、磁吸收回胶囊**：可从监控页「宠物伙伴」舞台直接拖出宠物（或点击「放到桌面」），或在收起态 `pet` 视图按住 `Alt + 左键` 直接拖出到桌面；拖动桌面小宠回到灵动岛胶囊附近（32 DIP 吸附区）即浮现「松手收回灵动岛」提示，松手收回并触发 `欢迎回来 ♥` 反馈。
  - **纯透明无遮罩渲染与自由定位**：采用 `TransparentBackdrop` 透明无色块眼睑与柔和暗色羽化光晕，适配纯白/深色/照片壁纸；支持异构 DPI 多屏物理像素精确拖移、任务栏/底边 24 DIP 轻柔坐靠、重启记忆显示器与大小（`小号` / `中号` / `大号`）、可选开启「偶尔散步」（默认关不打扰工作）以及右键快捷互动菜单。
  - **无重复双宠与全屏省电**：桌面悬浮时主胶囊自动切回信息/时间视图并跳过 `pet` 自动轮换相位；默认置顶、全屏自动隐藏并停表 **0fps**、支持 `HideInScreenshots` 防截屏隐私保护。
- **四语词典扩充与全量验证**：
  - 四语言词典 `I18n.cs` 扩充至 **1107 词条**（0 重复键）；全量零依赖单元测试增至 **620 条**全部通过，`Island.Avalonia --self-test` 扩充至 **16/16 PASS**。

## [1.6.5]

### 输入法/大写锁瞬态提示、AirPods 三电量、浏览器顶栏避让与 AI 额度/倒计时/农历月历增强（Windows & macOS）
- **输入法与大小写 1.5s 瞬态轻提示（零常驻占位，Windows & macOS）**：
  - 仅在切换中/英输入法或 `Caps Lock` 状态真实变化时弹出 1.5 秒 Live Activity 瞬态轻提示，收起态绝不常驻占位；首次基线、普通切窗与全屏隐藏期间自动静默，设置项 `ImeToastEnabled` 关闭后立即停监听归零开销。
  - Windows 基于纯 Win32 `IMM32` + `SendMessageTimeoutW`（防挂死窗口阻塞）+ `VK_CAPITAL` + `SetWinEventHook`；macOS 基于 Carbon `TIS` + `CGEventSourceFlagsState`。
- **AirPods 三电量 BLE 广播解析与外设低电阈值自定义**：
  - 新增共享 `AirPodsBleParser` 解析 Apple `0x004C` / `0x07` Proximity Pairing 广播（左耳 / 右耳 / 充电盒三电量、充电态、flipped bit 与无效槽过滤）；Windows `DeviceService` 按需启停 WinRT `BluetoothLEAdvertisementWatcher` 并按 `ModelId` 对 BLE 随机私有地址（RPA）轮换去重。
  - 双端支持在设置中自定义外设低电提醒阈值（默认 `20%`，可调 `5%–50%`），设备页充电态展示闪电标识与三部件电量副标题。
- **顶部胶囊智能避让浏览器 / WPS 标签栏（Windows）**：
  - 扩展 `WindowPolicy.ComputeTopBarAvoidOffset` 与事件驱动前台窗口避让（零新增后台轮询定时器），`Edge = "top"` 收起态且开启「避让浏览器/WPS 标签栏」时自动避让贴顶 Chrome / Edge / Brave / Firefox / 360 / WPS 标签栏与控制按钮，窗口切走即归位。
- **AI 额度增强 + 倒计时/番茄钟 + 农历月历二级子视图（零顶栏第 7 页签膨胀）**：
  - **AI 额度增强**：全链路支持自定义预警阈值（`30%–95%`，默认 `70%`）与告警阈值（`50%–99%`，默认 `90%`）；Codex 系统代理请求失败时自动无代理直连重试一次（禁用重定向 + 严格 HTTPS 白名单）；新增 **TRAE CN、TRAE、Kiro、GLM 套餐、MiMo 套餐** 5 项工具支持（凭据全走 `ISecretStore` 加密）。
  - **倒计时 / 番茄钟**：新增跨平台 `CountdownTimerEngine`，空闲零占位零定时器；运行/暂停态在收起胶囊按需显示 `⏱ mm:ss` 与细进度条；到期弹出可点击的 Live Activity 横幅（「知道了」复位 /「再来一次」按原预设重开），并加入托盘/菜单栏快捷菜单。
  - **月历、农历与法定节假日倒计时**：新增纯 .NET `ChineseLunisolarCalendar` 引擎 `LunarCalendarEngine`（支持闰月、节气、传统节日与 2026–2027 中国法定节假日/调休倒计时），双端复用监控页二级下钻视图（点击顶栏时钟或监控页徽标切入，`Esc` / `← 返回` 退回）。
- **四语词典扩充与全量验证**：
  - 四语言词典 `I18n.cs` 扩充至 `1025+` 词条与严格锚定动态模板（0 重复键）；全套零依赖单元测试增至 **583 条**全部通过，`Island.Avalonia --self-test` 扩充至 **14/14 PASS**。

## [1.6.4]

### 安全与持久化审计加固：凭据零明文、剪贴板并发互斥与硬上限、单实例 Fail-Closed 及 macOS 本体自检（Windows & macOS）
- **凭据存储跨平台零明文落盘加固（`MacSecretStore`）**：
  - 彻底移除 Avalonia 非 macOS 分支的明文 `*.sec` 文件回退：macOS 继续走 `/usr/bin/security -i` 登录钥匙串；Windows 分支直接调用原生 `crypt32.dll!CryptProtectData`（DPAPI 当前用户加密落盘 `*.dpapi`，发现历史遗留 `*.sec` 时自动迁移加密并物理删除明文文件）；其余无系统密钥服务的平台仅保留在当前进程会话内存，绝不向磁盘写入任何明文凭据。
- **剪贴板历史串行落盘、唯一临时文件与退出排空（`ClipHistoryStore`）**：
  - 抽离零 UI 依赖的 `ClipHistoryStore` 持久化内核，以 `SemaphoreSlim` 串行化全部定时保存、保留策略切换、历史加载与 `"session"` 清目录流程，采用单调变更版本号与 `*.tmp.<pid>.<guid>` 唯一临时文件原子替换（自动清理孤儿图片与残留临时文件），杜绝新旧快照并发覆盖回滚；窗口退出前先停轮询再执行 `FlushAndSave` 同步等待在途保存完成。
- **双端剪贴板持久化与常驻项（Pinned）硬上限**：
  - 双端 `Load` 解析前强制校验非重解析点与文件体积上限（macOS `clips.json <= 8 MB`、Windows `clipboard-history.json <= 24 MB`）、最大加载行数（`<= 120` 行）、单条文本长度（`<= 256K` 字符）及单张图片体积上限（macOS `<= 16 MB`、Windows 缩略图 `<= 2 MB`，超限在 `ReadAllBytes` 前直接跳过）。
  - 为 `Pinned`（常驻）条目增设独立硬预算（最多 `50` 条、macOS `64 MB` / Windows `16 MB`），并在切换置顶时即时裁剪最旧超限常驻项（保护最新复制项），防止长期运行内存或磁盘无限增长。
- **单实例锁 Fail-Closed 守卫与 macOS 本体 `--self-test` CI 门禁**：
  - 新增 `SingleInstanceGuard`：区分运行中实例锁冲突（退出码 `0`）与权限/路径建锁异常（Fail-Closed 安全退出，退出码 `1`），不再放行多 GUI 实例。
  - `Island.Avalonia` 新增 `--self-test` 隔离自检模式并接入 GitHub Actions `ci.yml` 与 `release.yml`（直接校验签名后的 `BrimPod.app` 本体启动与 9 项核心自检）；全量零依赖单元测试扩充至 **536 条**全部通过。

## [1.6.3]

### 双端四语言全量补齐、设置中心免重开实时热刷新与用户数据原文保护（Windows & macOS）
- **四语言词典全量补齐与严格锚定动态模板（`939` 个唯一词条）**：
  - 完整补齐 `v1.6.0`～`v1.6.2` 全部新增功能的简体中文 / English / 日本語 / 繁體中文译文：截图中隐藏、顶部胶囊避让窗口按钮、任务栏空隙吸附、全屏/最大化进程白名单、系统通知监听与过滤、划词翻译配置及错误提示、应用内更新下载进度与 SHA-256 校验状态、收起态标准英文日期（`Dec 26`）/时段/天气、AI 模型明细子页与重置倒计时、24h 外设电量及 macOS 屏控状态。
  - 全部动态匹配正则采用 `^...$` 行首行尾严格锚定，内置工具名前缀独立走静态翻译，确保用户剪贴板文本、歌名与进程名经 `I18n.TryUi` 渲染时 100% 不被误译或篡改。
- **Windows WPF 动态文本热刷新与收起态原文保护**：
  - 划词翻译悬浮圆钮每次弹出实时刷新本地化标签（`译` / `Tr` / `訳` / `譯`），翻译浮条在测宽前本地化标题与失败提示并原样保留译文正文。
  - 修复设置中心系统页异步状态（开机自启横幅、PawnIO 与硬件摘要、系统通知报错、AI 额度列头）切换界面语言后被 `OrigTextProperty` 锁死在旧译文的问题；收起态歌名、实时歌词、剪贴板短预览与活动窗口标题改为免翻译直排，防止 `zh-TW` 下被简繁字表改写。
- **macOS 设置中心免关窗原地热刷新与快捷键文案同步**：
  - 新增 `MacSettingsWindow.RebuildUi(Palette?)`，在设置窗口内切换语言或配色主题时免关窗原地重绘并保留当前滚动位置；补齐检查更新结果标签与外接显示器设置菜单的 `I18n.T` 绑定，并同步更新双端 `v1.6.2+` 左键直拖快捷键速查说明。
- **GitHub 仓库语言统计修正与回归测试扩充**：
  - 在 `.gitattributes` 中为 `tools/**/*.m` 与 `tools/**/*.h` 显式声明 `linguist-language=Objective-C`，消除 `m1ddc` 头文件被 GitHub Linguist 误识别为 `Wolfram Language` 的问题；新增全覆盖四语回归单测，全量零依赖单元测试增至 **521 条**全部通过。

## [1.6.2]

### 双端自由拖动定位、24px 边缘智能磁吸与智能内向展开（Windows & macOS）
- **鼠标左键直拖（收起态胶囊 + 展开态顶栏空白区）**：
  - **收起态直接左键拖动**：无需记忆快捷键，按住胶囊鼠标左键移动 `>= 4 DIP` 即可在全屏与多显示器间丝滑拖动（按下期间自动抑制悬停展开，`< 4 DIP` 松开保留单击展开/双击锁定交互，同时兼容原有右键拖动与 `Alt + 左键`拖动）。
  - **展开态顶栏空白区拖动**：按住展开面板顶部导航栏空白区（自动避开 6 个页签滑轨、设置齿轮、收起按钮与插件徽章）即可整窗拖动面板位置，拖动期间抑制悬停离开误收起，松手后自动对齐紧凑胶囊锚点，后续收起与再展开零跳变。
- **任意位置自由悬浮 + 24px 外边缘磁吸 + 多屏坐标记忆**：
  - 松手时优先检测 Windows 底部任务栏空隙吸附，其次当本体**外边缘**距目标显示器工作区任一边界 `<= 24 DIP` 时自动磁吸贴边，其余任意位置原地自由悬浮（`Edge = "free"`，自由悬浮态不因背景最大化窗口缩成 `44×6` 细条）。
  - 持久化归一化自由坐标与目标显示器物理矩形指纹（`TargetScreenBounds`），跨重启精确恢复所在副屏；副屏拔出或分辨率缩放变化时自动按归一化比例安全落回可见区，绝不出屏丢失。
- **智能向屏幕内侧展开 + 锁定位置 / 一键归位**：
  - 胶囊位于上半屏时锁住顶边向下展开，位于下半屏时锁住底边向上展开（Windows 分层窗口动态包裹联合过渡边界零裁切），四角自动向工作区内侧夹紧。
  - 双端右键菜单、系统托盘/菜单栏与设置中心同步新增「锁定当前位置 / 锁定胶囊位置」防误触开关、「停靠边缘：自由悬浮」选项与「重置位置（顶部居中）」一键归位（全量单元测试增至 **517 条**全部通过）。

## [1.6.1]

### 双端网络流量统计（历史趋势 + 网卡分项 + 应用流量榜）与桌面辅助功能精修（Windows & macOS）
- **监控页二级下钻「网络流量统计」视图（Windows WPF & macOS Avalonia 双端对齐）**：
  - **零顶栏膨胀下钻交互**：保持顶栏 6 个页签紧凑布局，点击监控页底部流量盒（新增 `统计 ›` 悬停胶囊）或网速区即可下钻进入 Bento 流量统计视图；支持 `← 返回监控`、展开态按 `Esc` 或鼠标侧键优先退回监控主视图，以及 3 秒自动复位的两步防误触清零（`重置 → 确认清零?`）。
  - **60 天持久化账本与今日 / 7日 / 30日趋势图**：统一跨平台 `NetworkTrafficLedger`（平滑迁移旧版单日 `traffic.json`，采用 `*.tmp.<pid>` 原子写盘），展示周期累计上下行、本次会话累计与今日峰值网速；`7日` / `30日` 档绘制按连续自然日补零对齐的双色柱状趋势图（悬停单日柱高亮并显示 `MM-dd ↓... ↑...`），`今日` 档展示实时上下行双曲线与比例条。
  - **物理网卡分项统计**：自动过滤虚拟 / TUN / 回环网卡，按 Wi-Fi、有线以太网等物理网卡统计各周期上下行流量与占比进度条。
  - **按需应用流量榜（收起态零额外开销）**：严格受 `SamplerDemand.Processes` 门控（胶囊收起时 0 系统调用 / 0 子进程）；Windows 基于原生 `iphlpapi.dll` `GetExtendedTcpTable` / `GetExtendedUdpTable` 与 `GetPerTcpConnectionEStats`（管理员模式统计各应用实时速率与累计字节，普通权限首次 `ERROR_ACCESS_DENIED` 即熔断并自动降级展示活跃连接数排行），macOS 按需差分 `nettop`；支持 `实时 | 累计` 切换、真实应用图标与 `AppTrafficOrderFreezer` 悬停行序冻结，四语言（简/英/日/繁）全量适配。
- **划词翻译、系统通知监听与应用内更新体验加固**：
  - 划词翻译改为低开销边缘输入检测与安全剪贴板快照（`SelectionClipboard` 全格式流独立备份，若期间用户或外部进程改动剪贴板则绝不覆盖回写），并结合当前键盘输入语言智能匹配目标语种（`WindowsLanguageDetector`）。
  - 通知监听重构为独立会话状态机（`NotificationSession`）消除授权与轮询竞态；更新检查器强化下载校验与取消恢复；窗口策略精细化避让与全屏判定；全量零依赖单元测试扩充至 **501 条**全部通过。

## [1.6.0]

### 8 项新功能、深度安全/并发审计修复与低开销打磨（Windows & macOS）
- **新增 8 项桌面交互与实用能力（独立 C# 实现）**：
  - **截图中隐藏**（Windows `WDA_EXCLUDEFROMCAPTURE` + macOS `NSWindowSharingNone`），截图、录屏与屏幕共享时不入镜。
  - **顶部胶囊避让窗口关闭按钮**：前景窗口贴顶/最大化时自动避开右上角控制按钮区，离开后自动归位。
  - **全屏/最大化分开隐藏与 `.exe` 白名单**：支持按进程名白名单免隐藏/免缩条，收到告警或通知自动临时浮现胶囊。
  - **应用内更新**：解析 Release 资产与 SHA-256，校验官方域名与重定向终址，支持下载进度、速度、取消以及立即重启/退出时更新（兼容 `Setup.exe` 与便携 ZIP）。
  - **Windows 通知监听汇总**：基于 WinRT `UserNotificationListener`，支持按应用过滤、差集去重防重弹且不拦截系统横幅。
  - **自动化自检 `--self-test`**：验证核心策略、任务栏检测安全与翻译解析，输出 `self-test.log` 与退出码。
  - **划词翻译（默认关闭）**：拖选文字后光标旁浮出轻触发「译」按钮，默认走免费 MyMemory 接口，可选自定义 HTTPS OpenAI 兼容接口（API Key 加密存储）。
  - **任务栏空隙吸附（零注入）**：纯 Win32 探测任务栏左右空隙，拖拽时显示实时高亮预览框，松手嵌入，空间不足自动退回同侧工作区。
- **深度审计修复（安全、并发、单调时钟与资源泄漏）**：
  - `StartupService` 补祖先目录 `Owner` 校验、`.deps.json`/`.runtimeconfig.json` ACL 校验与 `ReparsePoint` 栈遍历；`installer/MyIsland.iss` 全量改用 `{sys}\` 绝对路径、安全目录门禁与 `ExecAsOriginalUser` 降权清理。
  - `ControlService` 与 `StartupService` 调用系统 `netsh.exe`/`schtasks.exe` 全路径；`AiQuotaEngine` 修复字典并发读取、秒/毫秒 SQL 筛选与 CLI 无界输出；`McpReadOnlyServer` 超大 `Content-Length` 立即中止防挂起；`SessionFileCache` 改为按完整换行字节偏移增量读取。
  - macOS `Samplers` 全线改用单调 `Environment.TickCount64` 并扩大温度保持窗口至 `7.5s`；修复 `MediaService` 失败泄漏、`ThermalService` 唤醒误开与防重入、`WeatherService` `NaN` 坐标、`ClipboardService` 启动清空竞态与 WPF 混合 DPI 重置。
- **性能与泄漏优化**：
  - `PetFace` / `PetFaceAv` 冻结缓存心形/星芒与 Avalonia 嘴型几何体；`SettingsWindow` 复用 `_flashTimer` 并在关窗取消下载令牌；`ExpandedPanel` 复用冻结画刷；`TaskbarDockService` 新增 500ms 缓存并消除回退态每 2.5s `SetWindowPos` 抖动；全量单元测试增至 **459 条**全部通过。

## [1.5.9]

### 双端分层液态玻璃 UI、启动/CPU/GPU 深度提速与 67% 体积瘦身（Windows & macOS）
- **分层液态玻璃光学质感与可中断弹簧手感（Windows & macOS）**：
  - **顶栏 6 页签连续液态玻璃滑块**：展开面板顶栏新增 `GlassTabRail` 连续滑轨镜片，点击、滚轮切页或直接按住顶栏横向拖拽时，液态胶囊滑块随速度自动横向拉伸滑行，支持中途任意方向打断折返，到位后定时器立即停转（静止态 `0%` 额外开销）。
  - **媒体播放页封面环境色液态镜片**：上一曲 / 播放暂停 / 下一曲升级为吸收当前专辑封面主色的 `GlassPress` 液态玻璃圆钮，支持鼠标悬停触点追光、极短轻点鼓起回弹（`0.71` 峰值波形）、按住微拖非线性跟手（`0.19 * tanh`）与拖出边界取消；时间轴滑块悬停/拖动时展开为中央透光看清轨道的胶囊镜片。
  - **145° 预冻结双峰折光胶囊倒角与弹性控制组件**：悬浮胶囊、展开面板与二级按钮升级零每帧分配的 `145°` 五段双峰折光描边与中央全透明留清光泽层（贴顶刘海模式与像素直角主题自动跳过）；控制页音量及多显示器 DDC 滑杆支持水滴速度拉伸，胶囊开关升级 `180ms` 水滴拉丝过渡；设置中心外观页新增四语四档「液态玻璃折光质感」（`自然融合` / `低调微光` / `晶莹通透` / `关闭`）。
- **启动提速、全原生 `pdh.dll` 采样与 CPU / GPU / 表面带宽优化**：
  - `SystemMonitor` 以原生 `pdh.dll`（`PdhCounterGroup` / `PdhGetRawCounterArrayW`）全面替代 `System.Diagnostics.PerformanceCounter`，单轮收起态核心采样降至 `<1 ms`，常驻句柄减少 `200~265` 个、私有内存降低 `10~19 MB`。
  - 推迟 `ExpandedPanel` XAML 树、AI 价格目录（`950 KB`）与非中文词典至首次按需加载；首帧直接按紧凑胶囊尺寸定位分层窗口（首帧像素面积 `−90.3%`，热启动首帧耗时降至 `~1.0s` 级，`−23% ~ −33%`）；收起态 `combo` 稳态 CPU 下降 `49.1%`，展开监控页稳态 CPU 下降 `53.6%`（GPU 硬渲模式下降 `22.7%`）。
  - 移除启动期无条件 LHM 预热与非提权必败 WMI 温度探测，双显卡笔记本收起态对零负载休眠独显自动降频防唤醒 `D3cold`，无线外设 HID 接口增加热插拔感知缓存，双端画刷 Alpha / Opacity 量化复用杜绝呼吸动画冲刷 GPU/DUCE 资源。
- **安装体积缩减 67.1%（`285` 文件 → `7` 文件）与跨模块代码精简**：
  - 启用压缩单文件发布与冷路径 R2R 定向裁剪，收窄 `NAudio.Wasapi`、以原生 `MultiByteToWideChar` / `advapi32` SCM 替代 `CodePages` / `ServiceController`、剔除未使用的 `WinForms` / `VisualBasic` / 调试库与 Linux 传递依赖：Windows 发布目录由 **`214.95 MB`（`285` 文件）降至 `70.78 MB`（仅 `BrimPod.exe` + 6 个原生 DLL）**，绿色便携包 `.zip` 由 **`82.62 MB` 降至 `~60.2 MB`（`−27.1%`）**，安装包覆盖升级时自动清理旧版约 `144 MB` 散落文件。
  - 统一双端 `ProcessRunner`、合并 `NativeMethods` 重复 Win32 P/Invoke、抽取 `DpiAwareElement` 公共 DPI 基类并清理废弃接口，全量单元测试扩充至 **447 条**全部通过。

## [1.5.8]

### 全仓深度代码审查 20 项修复与双端稳定性加固（Windows & macOS）
- **提权自启、安装器、CI 与凭据安全加固**：
  - `StartupService` 对自启目录与可执行文件/依赖库递归校验重解析点（拒绝符号链接/目录联接）及受信任管理员 `Owner` SID；便携目录加固时递归夺回子项所有权并把临时计划任务 XML 改写至受保护应用目录内。
  - Windows 安装器不再于提权态执行 `%LOCALAPPDATA%` 下的旧卸载程序（改为校验真实目录后直接清理文件与注册表项），补充 `*.sys` 过滤，并兼容普通账户提权（Over-the-Shoulder UAC）下的语言写入与非提权启动。
  - `.github/workflows/release.yml` 消除 `inputs.tag` 模板脚本注入并增加语义化版本标签校验；`MacSecretStore` 改经 `security -i` 标准输入写入钥匙串（不再暴露于进程命令行）；OpenCode 自建服务器地址不再回退公网 `opencode.ai`；Windows DPAPI 明文缓冲用毕即清零；双端隔离登录浏览器统一使用 `ArgumentList` + `"--"` 参数隔离并清理超期临时目录。
- **CoreAudio 死锁消除、启动期数据保护与系统控制修复**：
  - `VolumeService` 将全部 CoreAudio COM 调用收敛至单一后台 MTA 线程，退订通知与释放端点移出状态锁外，根除 `AudioSes.dll` 跨线程死锁与 `E_NOINTERFACE` 崩溃。
  - `ClipboardService` 在注册系统剪贴板监听前同步设定保留策略并先行排队加载历史，防止启动瞬间剪贴板变动清空 `clipboard-history.json`；双端常驻（`Pinned`）条目达上限时仍保证保留刚复制的最新项。
  - `SystemMonitor` 在 `traffic.json` 完成加载前退出不回写 `0/0`，拆分 `"0 C: D:"` 多分区磁盘实例并限制 `run.log` 体积；`ControlService` 修正夜间模式 7-bit Varint 字节进位、最小化内存清理进程句柄权限并为 DDC 亮度读写加互斥门控；修复 65 字节 ATK Bytech HID 校验位偏移与多接口电量去重时机。
- **Windows 混合 DPI 多屏定位与 macOS 贴边/位图/DDC 修复**：
  - Windows `IslandWindow` 基于物理像素与目标显示器 DPI 维护胶囊位置与拖拽位移，修复不同缩放比副屏上悬停展开、换边吸附及跨屏拖拽的坐标跳变，并补全「全部重置」遗漏设置项。
  - macOS 修复底/左/右边缘停靠在弹簧伸缩时的重锚定偏移与副屏 AppKit Y 坐标换算；修复 `RenderKit` 位图缓存满 256 张淘汰时的 `ObjectDisposedException`；外接屏 DDC 探测改为单次超时 + 失败退避并向亮度调节操作主动让锁；修正 Spotify `<=36s` 曲目时长缩放、内存采样计入 `compressor_page_count`；`.github/workflows/ci.yml` 新增 macOS 编译与 `ddc-helper --self-test` 门禁。
- **会话增量解析、MCP、插件、告警与精简清理**：
  - 修复 Claude Code 流式同 `message.id` 多内容块日志漏计 `output_tokens` 的问题；`SessionFileCache` 支持按文件末尾偏移增量扫描追加日志；`McpReadOnlyServer` 支持多字节 UTF-8 `Content-Length` 帧与快照落盘序号防乱序；`ThermalService` 防抖窗口上调至 `6.5s` 以覆盖收起态 `5s` 轮询；修复时钟回拨与外设分段短充后的告警重布防；清理无引用死代码并新增回归单测（全量 **430 条**断言全部通过）。

## [1.5.7]

### 全仓代码审计修复与双端体验精修（Windows & macOS）
- **macOS 拖动坐标修正**：`DockDragPolicy.StepWindowPosition` 改为相对当前窗口位置 `Position` 累加指针位移，彻底修复 macOS 上拖动整条胶囊时每帧向起拖原点回弹闪动的缺陷；同时收起态原地右键单击胶囊不再静默吞掉事件，直接打开设置中心。
- **WPF 渲染线程自愈熔断与软渲回退**：`TryRecoverFromRenderThreadFailure` 自愈重启时附加 `--render-recovered` 参数强制该实例回退软件渲染（`RenderMode.SoftwareOnly`），若仍再触发 `0x88980406` 则熔断停止重启，杜绝显卡驱动异常环境下的无限重启循环。
- **电源状态、电量历史与 MCP 采样精度修复**：
  - Windows `SystemMonitor.ReadSystemBattery` 独立输出 `onExternalPower`（`ACLineStatus == 1`），插电满电（99%–100%）或开启电池养护上限时不再误判为放电中。
  - `DeviceService` 仅在真实无线扫描周期记录无线外设电量历史，不再将 `_cachedWireless` 旧缓存伪造成新时间点落盘。
  - Windows 设置页切换「本地 AI 访问（MCP 只读）」开关及恢复默认设置时立即唤醒后台采样并刷新 `mcp-state.json`；补齐 `"快捷接入"` 四语译文与双端复制按钮 `已复制 ✓` 反馈。
- **监控细节与回归测试**：`ThermalService.NotifySystemResume()` 同步重置 4 路 3 秒温度防抖缓存；Windows 监控页监听左右 `Ctrl` 按下/松开即时刷新「已暂停」状态；新增拖动连续帧、软件渲染自愈与 `BrimPod.exe` 主路径回归断言（全量 **411 条**断言通过）。

## [1.5.6]

### Windows 右键菜单修复、渲染线程崩溃自愈与进程名统一为 `BrimPod.exe`
- **修复 Windows 胶囊右键菜单失效（v1.5.5 回归）**：`IslandWindow` 将 `MouseRightButtonDown` / `MouseRightButtonUp` / `MouseMove` 绑定在 `islandCanvas` 上，但此前 `CaptureMouse()` 错落在父窗口上导致松开右键时事件绕过 `islandCanvas.OnMouseRightUp`；现已统一改为 `islandCanvas.CaptureMouse()` / `ReleaseMouseCapture()` / `LostMouseCapture`，并显式以 `PlacementMode.MousePoint` 弹出右键菜单，收起态单击右键与拖动换边互不干扰。
- **WPF 渲染线程故障自愈重启**：在 `DispatcherUnhandledException` 中精准识别 `UCEERR_RENDERTHREADFAILURE (0x88980406)`，当显卡驱动重置或休眠唤醒导致 WPF 渲染线程不可逆死亡时，通过 `--restart-pid` 自动重启新实例恢复界面与右键菜单，不再陷入后台僵死循环。
- **Windows 可执行文件与进程名统一为 `BrimPod.exe`**：`Island.App.csproj` 新增 `<AssemblyName>BrimPod</AssemblyName>`，任务管理器与安装目录均统一显示为 `BrimPod.exe`；升级安装自动清理旧 `Island.App.exe` 残留并无缝保留 `%LOCALAPPDATA%\MyIsland` 用户配置与单实例互斥锁。

## [1.5.5]

### 外设电量历史、分级低电提醒与胶囊拖动吸附（Windows & macOS）
- **外设电量历史**：真实读数按设备独立记录，普通读数 30 分钟节流、充电状态变化最快 60 秒记一点；本地保留 30 天并原子落盘，设备卡片显示 24 小时首末电量与最低点。
- **分级低电提醒**：沿用可配置阈值，并支持 10% 严重、5% 紧急提醒；每台设备独立锁存，充电或恢复至阈值上方 10 个百分点后重新布防，缺测/休眠/断连不触发伪提醒。
- **整条胶囊拖动**：右键或 Alt+左键按 4 DIP 欧氏阈值起拖，保留抓取偏移并提供拾起反馈；松手吸附最近边并持久化位置，Esc 或失去捕获时恢复原位。普通左键点击、macOS 滑动切视图与 Windows 右键菜单保持不变。
  - 拖动期间不触发「悬停展开」。悬停展开模式下**按住 Alt（macOS 为 Option）再把指针移到胶囊上，不会自动展开**：否则指针一停面板就开了，来不及按下拖动键。
  - 吸附按胶囊半宽 / 半高留边，拖到屏幕角上松手整条胶囊仍在屏幕内。
  - **Windows 停靠不再压进任务栏**：任务栏在左 / 右 / 下时，本体让到任务栏旁边（底边停靠、左右停靠的下端都算）；任务栏在顶部时保持贴顶，和以前一样。
  - **macOS**：拖动只用同一种坐标单位计算（此前两种坐标混用，Retina 屏上有跟丢指针的风险）；松手落在哪块屏就停在那块屏上；左右和下方停靠按工作区算，不压到菜单栏和 Dock 下面。
- **设置里的快捷键说明**：macOS 这段说明丢了英 / 日 / 繁中译文，已补回；Windows 的同一段说明首次带上三种译文。
- **「全部重置」覆盖新设置**：「外设分级低电提醒」「记录电量历史」两个开关随全部重置恢复为开。
- **自动化验证**：Release 编译 **0 警告、0 错误**，全量 **408 条**断言全部通过；拖动的起拖、跟手、吸附、取消和任务栏让位另用离屏探针在真实 `IslandWindow` 上验证过（15 项）。macOS 的改动只做了编译和代码核对，没有在 Mac 上运行过。

## [1.5.4]

### 默认软件渲染、展开面板失去底板的修复与代码精简（Windows）
- **默认改用软件渲染（`PERF.md` 2026-12-15 整机对比）**：
  - 硬件渲染下 WPF 分层窗口每帧要先从显卡回读再 `UpdateLayeredWindow`，小窗口固定约 3 ms/帧，还会把显卡驱动整套加载进进程。收起态（长期小形象模式）两轮对比一致：CPU 52.7 → 36.0 ms/s（**−32%**），私有内存约 122 → 53 MB，线程 50 → 33。
  - 设置中心「行为开关」新增**「软件渲染」**开关（四语言，重启后生效）：个别机器上展开面板不够流畅时可关闭，退回硬件渲染。
  - 只实测了收起态；展开面板在软件渲染下的占用尚未单独测量。
- **修复展开面板透出后面窗口的问题**：前台窗口最大化、岛体处于「指示条」状态时悬停展开，没有退出指示条状态；之后 2.5 秒一次的前台检查会把岛体尺寸改回收起态胶囊。面板自身不画背景、全靠 560×420 的岛体当底板，于是后面的窗口直接透出来，并且一直保持到收起再展开。现在展开时先退出指示条状态。
- **代码精简**：删除全仓库无引用的代码约 640 行（含从未接线的 `GlassBackdrop`）；GPU 占用查询先只查 3D 引擎计数器（失败时回落全量通配符），一轮读取 0.67 ms → 0.36 ms，取值口径不变。
- **旧产品名残留清理**：WLAN / 蓝牙切换失败时的弹窗标题、剪贴板导出目录前缀、macOS 电源断言名改为 BrimPod；互斥体名、旧计划任务名、用户数据目录 `%LOCALAPPDATA%\MyIsland` 等兼容标识保持不变。
- **MCP 与监控交互加固**（v1.5.3 之后、本版之前的修复提交，随本版首次发出）：按界面需求采样不再把未采集字段写成 0；进程冻结淘汰消失行并稳定新增行；非法 JSON-RPC 请求不再终止 MCP 会话；macOS 的 Ctrl 暂停与悬停冻结可正确复位。
- **自动化测试补强**：新增 `RenderModeTests`（渲染模式开关两种取值）、设置往返与四语言译文断言，全量 **374 条**断言全部通过。

## [1.5.3]

### 监控交互精修、传感器 3 秒防抖与只读本地 MCP（Windows & macOS）
- **监控交互体验升级（双端）**：
  - **进程榜悬停冻结行序**：鼠标停留在进程榜/应用榜卡片时锁定各行位置不跳动、同时继续实时刷新 CPU/内存数值；移开鼠标或切换排序维度立即恢复排序（`ProcessOrderFreezer`）。
  - **按住 `Ctrl` 临时暂停刷新**：在监控页按住 `Ctrl` 即时冻结画面并显示轻量「已暂停」徽标，方便观察瞬时峰值或截图，松开自动恢复实时更新。
  - **传感器短暂缺测 3 秒保持**：新增跨平台 `ThermalHoldFilter`，当 CPU/GPU/SSD 温度读数偶发单次抖动或短暂缺测时，在 3 秒窗口内沿用上次有效值，超时才回落 `—`，消除闪烁与误归零。
- **只读本地 MCP 服务端（`--mcp`，默认关闭）**：
  - 零外部依赖 JSON-RPC 2.0 Stdio 服务端（`McpReadOnlyServer`），在设置中心新增**「本地 AI 访问（MCP 只读）」**开关以及**「复制 MCP 配置」**、**「复制 AI 配置指令」**一键按钮（支持四语言）。
  - 仅在用户显式开启开关后响应 3 个严格只读脱敏工具：`get_hardware_status`（硬件状态快照）、`get_ai_quota_summary`（各 AI 工具额度与本地 Token/费用汇总）、`get_recent_alerts`（最近 20 条高温/低电告警与 Top 3 进程名）；严禁暴露任何凭据、Cookie、Token、剪贴板或命令行。
- **自动化测试补强**：新增 `McpAndUxTests`（15 条断言覆盖 3 秒温度保持、悬停行序冻结、MCP 协议握手/权限拒访/脱敏响应与告警环形缓冲上限），全量 **363 条**断言全部通过。

## [1.5.2]

### Windows 安装包四语种支持与旧版 MyIsland 升级修复
- **Windows 安装向导补齐简繁中文**：内置完整 UTF-8 BOM 的 `ChineseSimplified.isl`（`$0804`）与 `ChineseTraditional.isl`（`$0404`）语言文件，安装程序现原生支持 **简体中文 / 繁體中文 / English / 日本語** 四语种并按系统区域自动预选；新增 `--init-language` 首次语言联动，使交互安装所选语言与首次启动语言保持一致。
- **修复旧版 MyIsland 1.3.x 升级报错（`unins000.exe 拒绝访问`）**：在 `MyIsland.iss` 中设置 `UsePreviousPrivileges=no` 与 `DisableDirPage=no`，阻止 Inno Setup 因旧版 `HKCU` 卸载记录静默降级为非管理员模式并覆写旧版管理员锁定的 `%LOCALAPPDATA%\Programs\MyIsland`；同时补齐管理员与非管理员双模式下的旧目录自动迁移逻辑（分别迁至 `C:\Program Files\BrimPod` 与 `%LOCALAPPDATA%\Programs\BrimPod`，保留 `%LOCALAPPDATA%\MyIsland\settings.json` 配置）。
- **回归测试补强**：`I18nTests` 新增四语种安装包完整性、下划线语言码归一与旧版升级防降级配置断言（全量 **348 条**断言通过）。

## [1.5.1]

### 安全加固、常驻资源优化与本地统计修复（Windows & macOS）
- **安全与权限边界加固**：
  - **祖先路径防劫持校验（Windows）**：`StartupService` 对免 UAC 管理员自启路径新增逐级至盘符根的祖先目录删除/重命名权限与 `ReparsePoint`（目录联接/符号链接）校验，阻止普通用户子目录被重命名调包提权（便携版推荐置于 `Program Files` 或盘符根独立目录如 `C:\BrimPod`），并修复计划任务提权助手超时误报“已取消 UAC”的问题。
  - **配额请求防重定向泄露**：`AiQuotaEngine` 禁用自动跟随 HTTP 301/302/307 重定向并限制响应缓冲上限（8 MB），防止异常网关重定向绕过 HTTPS 守卫或带出自定义请求头；全链路 User-Agent 改为自动读取程序集版本。
  - **移除旧反射内存加载器**：彻底清理早期用于绕过 WDAC 的 `run.ps1` / `App.Bootstrap` 反射字节流加载代码，消除杀软启发式误报与开源代码签名合规风险。
- **常驻内存、子进程与本地统计修复**：
  - **Antigravity 本地 Token 统计修复**：对接真实的 `~/.gemini/antigravity/brain/*/transcript.jsonl` 结构（精确区分增量输入与缓存命中 Token，跳过巨型 `transcript_full.jsonl`），并支持自动回收 `SessionFileCache` 过期/已删文件键。
  - **CLI 子进程防泄漏**：`RunShortCliAsync` 并发排空 `stderr` 并在超时/取消时显式终止整棵子进程树，消除管道死锁与后台孤儿进程累积。
  - **macOS 常驻瘦身与脚本防呆**：剪贴板新增 `32 MB` 总内存字节淘汰预算与按需脏写（空闲零写盘）；`app.log` 收紧为 `700/600` 属主权限并新增运行期 `2 MB` 自动滚动截断；媒体播控改用 ASCII `\u001f` 分隔符与私有封面临时文件；修正 `build-avalonia-patched.sh` 补丁路径并在 `publish.sh` 增加 Avalonia 版本 ABI 一致性断言。
- **工程精简与测试补强**：移除 `Island.Avalonia` 中未发布的 `WinSampler` 重复 Windows 采样栈与仓库冗余过程文档，修复 `dev.ps1` 启动路径；补齐 Windows DPAPI 真实加解密/损坏密文兜底、父目录防劫持、Antigravity 会话解析与剪贴板字节预算单测（全量 **346 条**断言通过）。

## [1.5.0]

### macOS 启动崩溃归零 + 菜单栏托盘图标修复 + 免装 .NET 运行时（Apple Silicon）
- **根治「启动崩溃 vs 托盘图标消失」二难问题**：
  - 经对照实验定位两个问题的真正根因：
    1. **托盘图标消失（v1.4.6 回归）**：并非 `framework-dependent` 本身导致，而是 `launcher.sh` + 改名 `exec BrimPod.Main` 让实际运行的 Mach-O 进程 ≠ `CFBundleExecutable`（且 `Info.plist=not bound`），导致 macOS 菜单栏管理机制拒绝为该进程的 `NSStatusItem` 分配高度（`NSStatusBarWindow` 被压成 `(0, 0, 38, 0)`，即使 AppKit 层仍报告 `isVisible=true`）。
    2. **自包含单文件启动崩溃（N-3）**：由 `.NET 8` 单文件宿主 `singlefilehost`（`--self-contained true` + `PublishSingleFile=true`）触发，而非自包含本身。
- **全面切换为「自包含非单文件」发布（`--self-contained true -p:PublishSingleFile=false`）**：
  - `BrimPod.app` 入口直接恢复为 102 KB 标准 `apphost`（`CFBundleExecutable = Island.Avalonia`，`Info.plist` 直接绑定在主程序签名内），动态加载同目录 `libcoreclr.dylib` / `libhostfxr.dylib` / `libSystem.Native.dylib` 及补丁版 `libAvaloniaNative.dylib`（N-5 退出段错误修复）。
  - **真机实测**：30 次连续启动压测（15 次直接启动 + 15 次 `open` 路径）**30/30 零启动崩溃、零退出崩溃**（`.ips` 新增 0 份），菜单栏托盘图标恢复显示。
  - **免装 .NET 8 运行时**：移除 `launcher.sh` 与运行时安装前置要求，拖入 `/Applications` 双击即用；`.zip` 发布包约 **41 MB**，全量 `Contents/MacOS/*` 自底向上 `codesign` 并通过 `codesign --verify --deep --strict` 及压缩解压闭环校验。

## [1.4.6]

### macOS 启动崩溃归零与退出崩溃修复（Apple Silicon）
- **修复 macOS 启动即崩**：此前 `BrimPod.app` 有一定概率在启动后 1 秒内直接退出（崩溃栈为 .NET 运行时内部读子进程管道时的 `AccessViolationException`，与应用代码无关）。根因是「.NET 运行时被打包进单文件可执行文件」这一发布形态——用真实应用连续实测，自包含单文件包 30 次启动崩 1 次；改为 **framework-dependent 发布**后 **120 次启动零崩溃**（含 30 次走完整 `open -a` 路径）。代价是用户需自装 .NET 8 运行时，收益是启动崩溃归零且**应用包体积由 56 MB 降至 28 MB**。
- **新增启动器，运行时缺失不再静默退出**：`.app` 内置启动器，依次在 `DOTNET_ROOT` → `/etc/dotnet/install_location` → `~/.dotnet` → `/usr/local/share/dotnet` → Homebrew 查找 .NET 8 运行时；找不到或版本过旧时弹出**原生对话框**说明原因并一键打开官方下载页（不替用户自动安装——那需要管理员密码，应用主动请求提权是恶意软件的典型行为）；找到则直接启动主程序。
- **修复退出时段错误**：进程退出时若渲染线程还在提交最后一帧，会在已释放的调度器上解引用导致 `SIGSEGV`（Avalonia 11.2.2 原生库缺陷，上游 Issue #21519 / PR #22926 截至 2026-12-08 未合并）。本版自带**补丁版 `libAvaloniaNative.dylib`**（应用上游修法，ABI 与原版完全一致），并在托盘「退出」前先停止一切渲染再关窗口作为兜底。实测在持续渲染状态下退出：修复前 32 次崩 2，修复后 **48 次零崩溃**。

### macOS 补齐温度 / 电量告警
- **与 Windows 对齐的告警能力**：macOS 此前完全没有温度/电量告警。现已接入——CPU 或 GPU 达到阈值、或电池放电至阈值时，收起胶囊正下方弹出红色徽标（如 `95°` / `18%`）并让小形象做出表情，4 秒后自动消失；高温每 60 秒、低电每 5 分钟最多提醒一次。判定逻辑抽到共享的 `Island.Core`，**两端行为逐条对齐**（CPU 优先于 GPU、低电优先于高温、冷却期内被挡掉的那次不重置计时）。
- **修复充电状态误判**：macOS 此前只看「正在充电」判断是否在用电池。MacBook 接电源充到 80% 后优化充电会暂停——此时「正在充电」为否但机器确实在用外接电，若直接用于低电告警会**误报**。现已区分「正在充电」与「接着外部电源」两个语义。

### 全量代码审查修复合入（Windows & macOS）
对 v1.4.1 做了一次全量代码审查（46k 行 C#），无 P0 级问题；修复 4 项 P1、7 项 P2、4 项 P3 及审查中新发现的 1 项缺陷。
- **凭据与安全（P1）**：macOS 钥匙串写入改用 `security -X <hex>`，明文不再出现在进程列表；回退凭据目录收紧为目录 `700` / 文件 `600`，写入改为临时文件 + 改名；修复 DPAPI 失败路径可能释放栈残留值的崩溃风险（`out DataBlob` 改 `ref`，仅成功后才 `LocalFree`）；剪贴板「常驻」项不再被 20 条上限淘汰（双端统一，与界面文案一致）。
- **自定义站凭据外带防护（P2）**：`KIMI_CODE_BASE_URL` 现要求落在 Kimi/Moonshot 官方域名或本机环回，含子域与 userinfo 伪装防护；非官方域名记日志而非静默吞掉。自建服务器依赖的 `IsAllowedUrl` 语义未改动。
- **正确性与健壮性（P2/P3）**：修复繁简转换字表错位（此前繁体界面会出现「不選合」「鋰定」等错字，用 OpenCC 按简体表逐字重建）；修复 `I18n` 默认分支静默返回繁体（改为显式抛出，新增语言漏改时立即暴露）；修复配额请求取消后 `IsLoading` 状态残留；修复 `Screens.Changed` 事件未退订；`HardwareProbeGuard` 并发目标不再互相覆盖；剪贴板保留策略标签改走 I18n；补齐 `ReadingStatus.FirstProblem` 对 GPU/SSD 温度与电池的漏检；启动后台链加兜底 catch。
- **测试覆盖（P2）**：macOS 端纯逻辑首次纳入自动化测试，新增 `MacLogicTests`（37 条）；加上本版告警判定断言，CI 现为 **338 条**。

## [1.4.1]

### macOS 专项性能优化、交互精修与轻量打包（Apple Silicon）
- **应用包减重 45% 与单次高速构建**：`osx-*` 发布自动剔除 Windows 专属 NuGet 依赖与原生源码，开启单文件压缩与低占用并发 Workstation GC，移除冗余运行库，`BrimPod.app` 体积由 ~102 MB 降至 **56 MB**（主程序 `81 MB → 36 MB`）；`publish.sh` + `make-app.sh` 去重 7 个原生辅助工具的 3 次重复编译，改为按源码时间戳增量编译与自底向上 `codesign` 签名，完善 `Info.plist`（自动显卡切换、AppleEvents 权限说明、应用分类）。
- **温度探针 11.6× 提速与待机零冗余子进程**：`island-thermal` 新增 `--serve` 常驻模式，首次扫描缓存 SMC 浮点键后单次采样耗时从 `1,075 ms` 降至 **`93 ms`**（待机 `0.0% CPU`，零 fork/exec）；剪贴板轮询接入 `NSPasteboard.changeCount` O(1) 变更检测（消除截图留存剪贴板时每 1.5s 重复拷贝 50 MB 内存的抖动）并先验敏感格式；媒体轮询通过 `NSRunningApplication` 预检 Music/Spotify 运行态，未运行时零 `osascript` 派生；`LunarSettings` 新增 mtime 内存缓存；`ScreenGuardian` 由 250ms 忙轮询升级为信号量即时唤醒（待机 `0.0% CPU`）；内建屏亮度写入直走 `<1ms` DisplayServices 快路径。
- **120Hz 零抖动动画与热路径渲染优化**：修复 `ResizeCanvas` AppKit 左下角 Y 坐标并在动画前一次性预分配过冲窗口尺寸，彻底消除展开/切换期间每 8ms 触发 `setFrame` 导致的卡顿与底边闪跳；新增 `WakeFrame()` 消除待机 250ms 首次交互延迟；修复 `Spring.To(target, null, ratio)` 阻尼失效与小形象待机 30fps 无法落定 10fps 的问题；`RenderKit.Bitmap` 新增引用快路径消除每帧 SHA-256，缓存 360° 进度弧与 `Glyph` 单例几何，释放截图预览窗与已删剪贴板缩略图原生内存。
- **原生全屏隐藏、交互补全与多语言收官**：macOS 正式支持「全屏游戏/视频时自动隐藏」（通过 `NSWindow.collectionBehavior` 原生在全屏空间隐身），开机恢复点击穿透，监听显示器插拔重居中；修复设备页/内建屏卡/剪贴板高度裁切、`+N 行` 与时间重叠、右刘海高光不对称、`CPU | 内存` 分段点击与热键错误码截断；新增展开态 `Esc` / `1–6` 快捷键与 `⌘⌥D`/`⌘⌥S` 全视图/全页签覆盖；补齐 50+ macOS 托盘/二级弹窗/设置中心四语言词条，统一二级弹窗深浅主题并消除子进程管道死锁与启动无条件 350ms 休眠。

## [1.4.0]

### 品牌升级 `BrimPod` 与四语言实时国际化（Windows & macOS）
- **正式更名为 `BrimPod`**：告别 GitHub 上的 `MyIsland` 重名冲突，双端窗口、托盘提示、macOS `BrimPod.app` 应用包、Windows 安装包（`BrimPod-Setup-1.4.0.exe` / `C:\Program Files\BrimPod`）与自动发布产物全面统一为 `BrimPod`；升级时自动静默迁移并清理旧版 `MyIsland` 安装副本、旧桌面快捷方式与旧自启项，**100% 保留原有用户设置与加密 AI 凭据**。
- **双端四语言界面支持（简体中文 / English / 日本語 / 繁體中文）**：在 `Island.Core` 新增零外部依赖的 `I18n` 本地化引擎，默认跟随系统语言（`auto`），并支持在设置中心「外观 → 界面语言」或托盘/菜单栏「界面语言」子菜单**免重启实时热切换**（全自绘监控/媒体/AI 额度/设备卡片、WPF 控制中心与剪贴板工作台、右键菜单、二级对话框与设置中心同步即时刷新，且绝不触碰用户剪贴板/歌名原文）。
- **四语言 README 体系**：提供英文主文档 [README.md](README.md) 与 [README.zh-CN.md](README.zh-CN.md)（简体中文）、[README.ja.md](README.ja.md)（日本語）、[README.zh-TW.md](README.zh-TW.md)（繁體中文）完整互链文档。
- **平滑过渡的按需更新检查**：`UpdateChecker` 主查 `nightcat7788/BrimPod` 并在仓库改名过渡期内自动兼容回退 `nightcat7788/MyIsland`。

## [1.3.7]

### 免 UAC 弹窗管理员开机自启升级（Windows）
- **根治开机自启丢失管理员权限**：修复此前安装包默认装入 `%LOCALAPPDATA%\Programs\MyIsland` 被自启安全策略静默降级为普通 `HKCU\Run` 注册表自启、导致每次开机均需手动切换管理员的问题。
- **工业级计划任务 XML 自启引擎**：重构 `StartupService` 为基于任务计划程序 XML 的 `ONLOGON + HighestAvailable` 方案，显式关闭笔记本「电池供电禁止启动 / 拔电源强杀」与「运行满 72 小时强杀」，并将进程优先级设为 `Priority=4`（正常 CPU/IO/内存优先级，杜绝默认后台低优导致动画掉帧）。
- **一键免弹窗提权与双击自动复用**：设置中心「系统」页拆分「开机自动启动」与「管理员权限自启（免 UAC 弹窗）」双开关并实时展示真实生效模式；在非管理员态下支持一键提权重启并自动完成计划任务注册；启用管理员自启后，即使手动关闭再双击桌面/开始菜单图标也会自动经计划任务免 UAC 拉起管理员实例；同时支持跨完整性级别二次启动唤起已运行的管理员实例。
- **安装包默认管理员安装与旧版平滑迁移**：`MyIsland-Setup` 默认以管理员权限安装至 `C:\Program Files\MyIsland`、默认勾选「免 UAC 弹窗管理员开机自启」并在安装完成后直接以管理员身份启动；升级时自动检测并静默清理旧版 `%LOCALAPPDATA%\Programs\MyIsland` 副本（完整保留 `%LOCALAPPDATA%\MyIsland` 用户配置与凭据）；独立目录便携版开启管理员自启时自动加固目录仅管理员可写 ACL，兼顾零手动切换体验与防本地提权安全。
- **双端发布流水线修复**：将 macOS Apple Silicon 构建环境从已下线的 `macos-14` 升级至 `macos-latest`，并加固原生工具脚本相对输出路径处理。

## [1.3.6]

### 视觉收官与交互进阶（Windows）
- **右键菜单与全二级弹窗主题化**：新增共享 `FluentChrome` 组件，将托盘/岛体右键菜单与剪贴板右键菜单全面升级为随主题动态切换的 Fluent 圆角悬浮菜单（带勾选标与子菜单）；将「显示项设置窗」（胶囊模块芯片 + 全选/清空）、剪贴板「查看详情 / 图片大图预览窗」（可缩放无边框外壳 + 6px 细滚动条）及「自定义天气城市」对话框统一重构为 Bento 无边框卡片窗口，彻底消除原生灰白标题栏割裂感。
- **全屏游戏 `<16ms` 瞬时隐藏**：接入 `SetWinEventHook(EVENT_SYSTEM_FOREGROUND / EVENT_SYSTEM_MOVESIZEEND)` 实时事件驱动前台全屏避让，并将轮询兜底放宽至 `2.5s`，切入游戏秒隐且桌面待机更省电。
- **收起态灵动瞬态通知（Live Activity）**：调节音量、切歌、无线外设电量 `≤20%`、本机低电/高温及 AI 额度触及 `90%` 红线时，收起胶囊（含迷你小形象态）自动弹簧撑开展示瞬态提示卡片并在到期后平滑回弹。

### 功能闭环与双端自动发布（Windows & macOS）
- **按需「检查更新」**：Windows 与 macOS 设置中心新增「版本与更新」卡片，仅在手动点击时查询官方 GitHub 最新版本并校验安全下载域名，平时零后台联网。
- **macOS 展开页 UI 同步**：`Island.Avalonia` 同步升级媒体页（Studio 卡片 + 24 段全宽频谱 + 歌词微卡）、设备页（汇总胶囊 + Bento 卡片）与 AI 额度页（结构化汇总胶囊 + 套餐徽章 + 嵌入式统计盒 + 模型占比条）。
- **双端全自动 Release 流水线**：`release.yml` 新增 Apple Silicon (`macos-14`) 并行构建与签名打包任务，每次发版自动生成 Windows 安装包、便携版、`MyIsland-x.y.z-macos-arm64.zip` 与统一 `SHA256SUMS.txt`。

## [1.3.5]

### 全项目 UI 视觉统一升级（Windows）
- **媒体播放页 Studio 重构**：新增封面主色径向柔光氛围底晕（冻结缓存零分配）、封面右下角播放状态微标与高质感深炭黑同心纹路黑胶（消除浅色发灰）；新增独立同步歌词微卡片（带左侧主色竖条）；音频频谱升级为全宽 24 段平滑插值律动柱并与进度条对齐，底部播控区布局防碰撞，补全空态副标题与平台胶囊。
- **AI 额度页精细化升级**：顶栏改为结构化去重总计胶囊，所有列卡片与顶栏按钮新增实时悬停高亮反馈；每列新增顶部品牌柔光洗色、套餐徽章胶囊、浅色底面品牌色对比度自适应；底部「今日 / 7日」重构为嵌入式统计微盒，彻底消除与「模型明细 ›」贴边拥挤；模型明细子页新增逐模型占比迷你条与行悬停高亮。
- **设备电量页 Bento 卡片化**：新增顶部连接/最低电量/充电汇总胶囊；每台设备独立装入垂直居中的 Bento 圆角卡片，配柔光底晕、零分配冻结闪电角标、底部语义状态胶囊与悬停描边高亮，同步升级空态引导卡片。
- **设置中心 Fluent 精修**：用 5px 圆角主题细滚动条替换系统 17px 灰色粗滚动条；左侧导航新增独立微底侧栏、细分割线与主题色选中底晕；所有卡片补齐 `1px` 细描边与 `0.75px` 行分割线；修复底部「完成」按钮居中错位问题，紧贴右下对齐。

## [1.3.4]

### 全屏游戏防打扰修复（Windows）
- **无边框全屏游戏精准识别**：`ForegroundDetector.ClassifyWindow` 新增无标题栏（`WS_CAPTION`）与覆盖可见任务栏（`coversTaskbar`）判定，彻底修复 Windows 11 下 DX12 / Unity / Unreal 等带 `SW_MAXIMIZE` 的无边框全屏游戏被误判为普通最大化窗口而不隐藏的问题。
- **避让开关互斥联动**：设置中心将「长期显示灵动岛（全屏/最大化也不隐藏）」与「全屏游戏/视频时自动隐藏」「最大化时缩成指示条」改为强互斥联动，杜绝两者同时勾选导致全屏不隐藏的困惑。
- **全屏隐藏态零干扰**：进入全屏隐藏前自动收起展开面板，并在隐藏态跳过 `PointerTrack_Tick` 悬停检测，避免游戏中鼠标划过屏顶在后台唤醒面板。

### 双端同步（macOS）
- **小形象 9 套配色与互斥同步**：macOS 端同步上线 8 款小形象专属多彩配色、8 种自定义配色预设、浅色主题高对比度自适应，以及「长期小形象 / 自动轮换」互斥联动。

## [1.3.3]

### 灵动小形象升级（Windows & macOS）
- **精致缩微胶囊尺寸**：收起态小形象胶囊由 `110×44` 精炼至 `80×30`（悬浮圆角）/ `82×32`（贴顶刘海，macOS 同步），并按胶囊高度动态缩放表情与头饰（猫耳 / 天线 / 蛙眉），桌面占位更克制、无顶边裁切。
- **多彩小形象与 8 种配色预设（Windows）**：新增「多彩默认（款式专属）」，8 款小形象自带高辨识度配色（猫咪暖奶油眼与粉内耳、机器人电光青 LED、像素青紫刘海、外星人薄荷绿触角、幽灵薰衣草微光、青蛙春绿眉拱等），支持「设置中心 → 外观 → 小形象配色」自由切换主题色 / 樱花粉 / 冰晶蓝 / 薄荷绿 / 琥珀金 / 霓虹紫 / 珊瑚橙 / 极简纯白，并自动适配深/浅色主题底面对比度与配置持久化。

### 产品 UI / UE 深度打磨与问题修复（Windows）
- **展开面板交互与视觉升级**：全面自定义 Apple 控制中心风格音量滑块、iOS 胶囊开关、4px 细滚动条与次级按钮（`PillBtn`）；控制页重构为双列 Bento 卡片，中转站/剪贴板新增引导空态；悬停展开延迟优化至 `110ms`、收起宽限提升至 `400ms`；新增展开态数字键 `1–6` 直达页签与顶部导航栏滚轮切页。
- **修复「长期小形象」与「自动轮换」冲突**：设置中心、托盘菜单与滚轮/手动切换收起视图全面实现互斥联动，开启「自动轮换」或切换至非小形象视图时自动退出「长期小形象」，彻底解决旧配置下小形象与信息胶囊不轮换的问题；同步修复「全部重置」后收起视图未回到默认 `combo` 的问题。

## [1.3.2]

### 界面优化（Windows）
- **监控页 Bento 双栏卡片重构**：左栏改为三张高内聚圆角卡片（处理器与显卡 / 内存与磁盘 / 网络与能耗），随显示项开关自适应分配高度并彻底消除元素重叠；CPU 走势曲线与 GPU 进度条右对齐，支持 C/D 双盘紧凑行与容量渐变条，下行/上行双曲线固定起点零抖动，底部状态条依次展示功耗、`ping` 延迟微胶囊、主板温度、开机时长与矢量充电电池。
- **进程榜卡片升级**：实心主题色 `CPU | 内存` 分段胶囊、自动截断进程/线程数与悬停高亮「任务管理器 ›」入口，列表新增迷你占比条与行悬停高亮，底部内嵌今日/会话双列流量统计盒；12 套深浅主题均完成 WCAG 对比度校准。

### 性能与体验（macOS）
- **4 档自适应帧循环与按需采样优化**：降低收起待机帧率与子进程采样频率，新增刘海几何缓存，减少待机 CPU 与重绘开销。
- **设置中心 AI 额度直达**：支持从展开面板「额度」页一键跳转到设置中心 AI 额度配置区。

## [1.3.1]

### 性能与流畅度（Windows 专项优化）
- **冷启动与首帧秒开**：`VolumeService` 延迟创建 CoreAudio COM 枚举器并将首次端点/麦克风读取迁至线程池；`TrayIcon` 改用轻量 `HwndSource` 替代隐藏 WPF 窗口并与右键菜单延后至 `Background`；`ClipboardService.Attach` 历史恢复转后台；收起态启动一步原子 `SetWindowPos` 定位紧凑窗口。实测 `OnLoaded` 由 `288–305 ms` 降至 **`28 ms`（−90.5%）**，冷启动首帧呈现 `858–1826 ms → 582 ms`。
- **展开即点与零过冲卡顿**：展开可点击阈值由 `openP > 0.9` 降为 `_expanded && openP > 0.50`，首次展开可点击延迟 `354–974 ms → 132 ms`；`RequiredExpandedWidth` 预留 `28px` 弹簧过冲余量，彻底消除展开末端反复 `SetWindowPos` 引发的 `82ms + 52ms` 渲染停顿；新增 `WakeAnimation()` 即时唤醒高刷渲染且与低频 `_frame` 互斥；后台数据推送降至 `Background` 优先级不抢占鼠标输入；开启 `ConcurrentGarbageCollection=true` 消除 Gen2 全停顿。
- **切页与「额度」页 46× 提速**：`AiQuotaEngine.RefreshAsync` 完整移入线程池并并发拉取各配额源，消除切换到「额度」页时 SQLite / 进程枚举 / 凭据读取阻塞 UI 线程的问题，实测切换「额度」页由 **`1,391 ms` 降至 `30 ms`（−97.8%）**，剪贴板页 `73 → 15 ms`，控制页 `66 → 28 ms`。
- **设置中心 3.5× 提速**：移除整窗及 20+ 开关的软件光栅化 `DropShadowEffect`，改用双层轻量描边；5 个设置分页改为按需懒构建；系统页开机自启（`schtasks`）、网卡枚举与 PawnIO 探测全部异步化。实测打开设置中心总耗时由 **`455 ms` 降至 `129 ms`（−71.6%）**。
- **日常待机与高频绘制零分配**：`RenderKit.AppIcon` 图标提取改为后台异步缓存（零 UI 磁盘阻塞）；`RenderKit.Ring/Dial` 复用冻结 `TranslateTransform`；各监控/媒体/设备/额度页缓存 DPI 与封面裁切几何；小形象 30fps 视线追踪限定在岛体附近区域；待机 CPU 均值降至 `59.2 ms/s`（较 1.3.0 初版 **−55.8%**）；退出时 `ThermalService.Dispose` 不再在 UI 线程死等 LHM 锁（`2747 → 46 ms`）。

详细前后实测数据与回退记录见 [PERF.md](PERF.md)。

## [1.3.0]

### 新功能：AI 开发工具额度与本地用量监控（Windows & macOS 双端同步上线）
- **覆盖 9 大 AI 开发工具**：Claude Code、Codex、Kimi（Kimi Code / Kimi Code API / Kimi 开放平台）、OpenCode（含 OpenCode Go）、Antigravity（桌面/IDE 检测 + 可选 `agy` CLI 探测）、Qoder / Qoder CN、WorkBuddy / WorkBuddy AI、MiniMax Code、ZCode。
- **展开面板「额度」页**：位于「监控」旁，BrimDeck 风格多列卡片（每页最多并排 4 列，超 4 列支持翻页与滚轮切换）；上半区展示套餐、多窗口进度条（70% 黄 / 90% 红分级）与重置倒计时，下半区展示今日 / 7 日 Token 总量与估算费用；点击任意列可进入按模型拆解的「模型明细」子页（今日 / 7 日 / 30 日）。
- **独立 `AI 额度` 收起胶囊**：支持单环与 2~3 层同心嵌套环（外→内按短→长周期排列）、已用 / 剩余比例切换、环内首字母标识。
- **配额来源与统计应用解耦**：每列独立选择配额来源与本地统计应用，支持余额型「目标金额」百分比换算、自定义模型单价覆盖、每日静默同步 OpenRouter 公开模型价格目录，多列复用同一来源自动请求与合计去重。
- **按需省电模式**：仅在查看 `AI 额度` 胶囊或展开「额度」页时按需刷新（3 分钟冷却 + 手动刷新），离开后零后台轮询、零额外 CPU 与网络消耗。
- **凭据与网络安全**：API 密钥与隔离浏览器登录凭据通过 Windows DPAPI / macOS Keychain 加密保存，绝不写入 `settings.json`；删除列自动清理凭据；强制 HTTPS（仅允许本机环回 HTTP）；429 严格指数退避（2→4→8→16→30 分钟或遵循 `Retry-After`，手动刷新不绕过）且失败保留上次成功快照。

## [1.2.0]

### 新功能
- 解析阻尼弹簧（`AnalyticSpring`）与「容器先于内容」耦合曲线，活跃时挂接高刷帧循环；可按悬停位置直接展开到对应页面。
- 媒体：LRCLIB 在线同步歌词、1.5 秒切歌防抖，进度条支持点击和拖动跳转。
- 2.4G / USB HID 无线外设电量支持扩展到 Razer、Rapoo、ATK/VGN、WOBKEY、MCHOSE、PlayStation 手柄等。
- 硬件探测崩溃自愈（`HardwareProbeGuard`）；只读 JSON 积木插件引擎（`JsonPluginEngine`，`apiVersion: 1`）。
- 小形象 / 信息胶囊可分别设置展示时长；新增「长期小形象，悬停展开」模式。
- 时间胶囊 UI 升级：秒进度环、呼吸冒号、秒数微胶囊、双行日期与天气、环形电池。

### 性能（Windows）
与 1.2.0 首个提交 `10e7bac` 对比，非管理员运行、信息胶囊 + 自动轮换，两轮实测均值：
- CPU 161.5 → 107.8 ms/s（−33%）；私有内存 211.6 → 169.1 MB（−20%）。
- 收起静止时分层窗口缩到刚好包住胶囊；展开面板收起后退出视觉树；按视图自适应帧率。
- 采样改为按需：总 CPU 用 `GetSystemTimes`，进程榜用 `NtQuerySystemInformation`，逐核/GPU/磁盘计数器在需要时才创建。
- 音量改为事件驱动；温度采样收起态降频，空闲 5 分钟释放；媒体只在媒体视图可见时轮询；外设扫描改为插拔通知触发。

详细数据与测量方法见 [PERF.md](PERF.md)。

### 修复
- JSON 插件模板插值、HID Overlapped 非托管内存安全、macOS 胶囊拖拽 / 三档帧率 / Seek 竞态。
- 发布流程：`publish` 去掉 `--no-restore`（NETSDK1047，导致 v1.2.0 前三次发布失败）；SignPath 签名步骤的条件判断不再永远跳过。
