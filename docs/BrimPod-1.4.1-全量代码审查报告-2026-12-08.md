# BrimPod v1.4.1 全量代码审查报告

- 审查日期：2026-12-08
- 审查对象：`/Users/nightcat/Downloads/BrimPod`，git `main @ aaeaf9d`（tag v1.4.1）
- 审查范围：全部 C# 源码（4 个产品工程 + 1 个测试工程）、构建配置、CI、打包脚本
- 结论：**无 P0；4 项 P1（2 项凭据安全、1 项崩溃风险、1 项语义错误）；7 项 P2；5 项 P3**

---

## 〇、修复状态总览（2026-12-08 已实施）

| 编号 | 问题 | 状态 | 验证方式 |
|---|---|---|---|
| P1-1 | macOS 密钥经 argv 明文传递 | ✅ 已修（降级方案，见下） | 生产类端到端 8/8，含 argv 泄露采样 |
| P1-2 | macOS 回退凭据未收紧权限 | ✅ 已修 | 真机落盘权限实测 600 |
| P1-3 | DPAPI `out` 结构体崩溃风险 | ✅ 已修 | 模拟 crypt32 失败契约的对照实验 5/5；Windows CI 编译通过 |
| P1-4 | 剪贴板常驻项被淘汰 | ✅ 已修（双端） | MacLogicTests 3 条 + 真实数据验证 |
| P2-1 | 探测防护器并发覆盖 | ✅ 已修 | MacLogicTests 5 条（含并发隔离与崩溃恢复） |
| P2-2 | 配额请求无域名白名单 | ✅ 已修（见 §三） | AiQuotaTests 7 条，含伪装域名 |
| P2-3 | 刷新取消后 IsLoading 残留 | ✅ 已修 | 编译 + 取消态安全核查 |
| P2-4 | 保留策略标签硬编码中文 | ✅ 已修 | MacLogicTests 4 语言断言 |
| P2-5 | 品牌/版本字符串遗留 | ✅ 已修（3 处） | 编译 + 逐处核实 |
| P2-6 | macOS 端零测试覆盖 | ✅ 已修 | 新增 MacLogicTests 37 条，Windows CI 实跑通过 |
| P2-7 | I18n 默认分支返回繁体 | ✅ 已修（含 ForLang） | 探针 4 语言 × 14 用例全通过 |
| P3-1 | 时钟名过滤优先级不明 | ✅ 已修（仅加括号） | MacLogicTests 3 条行为不变 |
| P3-2 | FirstProblem 漏检 3 项 | ✅ 已修 | MacLogicTests 5 条 |
| P3-3 | 启动后台链无兜底 catch | ✅ 已修 | 编译 |
| P3-4 | Screens.Changed 未退订 | ✅ 已修 | 真机退出路径验证：1 秒退出、零残留 |
| N-1 | 繁简字表错位 | ✅ 已修 | MacLogicTests 6 条（见「新发现」） |

**全部 16 项已修复并合入**：提交 `70ef67e`，已推送 `origin/main`。

**验证汇总（最终）**：
- 常规编译 **0 警告 / 0 错误**
- **Windows CI 全绿**（run 48015914503）：`Island.Tests` 全量 **313 条通过 / 0 失败**，
  含 Windows 专属套件与新增的 MacLogicTests、P2-2 白名单断言
- macOS 真机冒烟（构建号 7）：启动链完整、热键就绪、单实例、退出零残留、零异常
- 钥匙串端到端 8/8（含 argv 泄露采样）

**仍需说明的边界**：
- **P1-3 的真实 crypt32 调用未在 Windows 上直接触发**。对照实验验证的是修复模式
  （`ref` + 成功标记）对「失败时不写输出参数」的 API 契约成立；CI 证明代码在 Windows 上
  编译通过、程序集可加载。要闭环需在 Windows 上实际读写一次 AI 配额凭据。
- **P1-1 的 hex 方案是混淆而非加密**，残余风险见下节。

### P1-1 修复方案的重要说明（方案选型实测）

理想方案是改用 Security.framework 的 `SecItemAdd` P/Invoke，彻底绕开 argv。
**实测结论：本机 macOS 27.2.1 上该方案无法验证，不予采用**：

- `NativeLibrary.GetExport` 取 CoreFoundation 数据符号（`kCFBooleanTrue`、`kSecClassGenericPassword` 等）
  地址后解引用即 **SIGBUS**（`retain` 读出 `long.MaxValue` 垃圾值）
- `CFStringCreateWithBytes` 在 UTF-8 编码常量 `0x08000100` 下返回垃圾值；换 ASCII `0x00000100` 才正常
- `CFDataCreate` 正常 → 说明不是签名错误，而是本机 SDK 环境与 .NET 8 运行时不匹配

未经真机验证的 P/Invoke 不应合入主干。最终采用**实测可行**的 `-X <hex>` 方案：

| 候选方案 | 实测结果 |
|---|---|
| SecItem* 原生 P/Invoke | ✗ 本机 SIGBUS，无法验证 |
| `-w` 无值 + stdin 管道 | ✗ security 强制读 tty，stdin 重定向无效 |
| **`-X <hex>`（采用）** | ✓ 写入成功、读回明文一致、**明文不出现在任何进程 argv** |

**残余风险（诚实记录）**：hex 是混淆不是加密。攻击者若能读本机进程列表、且知道 service/account 名
并刻意解码，理论上可还原。彻底消除需 `SecItemAdd`，但须先在真机上验证 P/Invoke 可行性。

---

## 一、基线体检（实测）

| 项目 | 代码行数 | 说明 |
|---|---:|---|
| `Island.App`（Windows WPF） | 21,753 | 服务 + 控件 |
| `Island.Avalonia`（macOS） | 13,160 | 自绘渲染 + 原生互操作 |
| `Island.Core`（跨平台） | 6,866 | 监控模型、配额、i18n |
| `Island.Native`（Windows） | 2,232 | PDH / P/Invoke |
| `Island.Tests` | 1,997 | 24 个文件（23 测试 + 1 入口） |
| **合计** | **46,008** | |

- **常规编译**：`dotnet build Island.sln -c Release` → **0 警告 / 0 错误**（CI 声明准确）
- **全分析器编译**：追加 `-p:AnalysisLevel=latest-all -p:AnalysisMode=AllEnabledByDefault` → **3,349 警告 / 0 错误**
  - CA1031（宽泛 catch）2,134 · CA1307（StringComparison）742 · CA5392（P/Invoke 搜索路径）722 · CA1062（参数校验）314 · CA2000（资源释放）112 · CA5394（非安全随机）48
  - 绝大多数是防御性编码风格告警，不构成缺陷；本报告的发现以源码实证为准，不以告警数量替代判断
- **测试执行**：本机（macOS arm64）无法运行 `Island.Tests.dll` —— 目标框架 `net8.0-windows` 依赖 `Microsoft.WindowsDesktop.App 8.0.0`，本机未安装；CI 在 `windows-latest` 上执行，配置正确
- **测试工程编译**：通过（0 错误）

---

## 二、P1 — 高危（建议尽快修复）

### P1-1 macOS API Key 通过命令行参数明文传递（凭据泄露）

- **位置**：`src/Island.Avalonia/MacSecretStore.cs:48`
- **证据**：`RunSecurity("add-generic-password", "-U", "-s", ServiceName, "-a", key, "-w", value.Trim())`
- **影响**：密钥作为 `/usr/bin/security` 的 argv 出现，同一用户的任意进程用 `ps auxww` 即可读取。钥匙串本身是加密的，但写入瞬间密钥在进程列表中明文暴露。
- **修复**：`SecItemAdd` / `SecItemUpdate` P/Invoke 为理想方案但本机无法验证（详见 §〇）。
  **已采用实测可行的 `-X <hex>`**：密钥 hex 编码后传入 argv，明文不再出现在进程列表。
  残余风险见 §〇。

### P1-2 macOS 回退凭据存储未收紧权限（明文 token）

- **位置**：`src/Island.Avalonia/MacSecretStore.cs:18-23, 52-58`
- **证据**：非 macOS 路径把 token 明文写入 `LocalApplicationData/MyIsland/secrets/<sha256>.sec`，`Directory.CreateDirectory` + `File.WriteAllText` 均未设置 Unix 权限（默认 755/644，受 umask 影响）。
- **影响**：同机其他用户可能读取 API Key。Windows 端 `WinSecretStore` 用 DPAPI 加密，macOS 端正常走钥匙串，但回退路径（开发/交叉编译/钥匙串不可用）没有等价保护。
- **修复（已实施）**：新增 `RestrictToOwner()`，目录 700 / 文件 600；写入改为「临时文件 + 改名」，避免写到一半崩溃留下半截明文 token。

### P1-3 DPAPI P/Invoke 的 `out` 结构体在失败路径可能未初始化（崩溃风险）

- **位置**：`src/Island.App/Services/AiQuotaHostServices.cs:90-153`
- **证据**：
  ```csharp
  [DllImport("crypt32.dll")] static extern bool CryptProtectData(..., out DataBlob pDataOut);
  var output = new DataBlob();
  if (!CryptProtectData(ref input, ..., out output)) return null;
  ...
  finally { if (output.pbData != IntPtr.Zero) LocalFree(output.pbData); }
  ```
  `DataBlob` 是 blittable 结构体，`out` 参数直接传地址；Windows API 在失败路径不保证写 `pDataOut`。`output.pbData` 可能保留栈残留值，`finally` 中 `LocalFree` 一个野指针会直接终止进程。
- **影响**：DPAPI 不可用、凭据文件损坏、低内存等异常路径下可能崩溃；而这段代码正是「读密钥」的入口，触发场景不算罕见。
- **修复（已实施）**：签名改为 `ref DataBlob`（调用方负责初始化），并在 `finally` 中仅当 API 返回成功
  才 `LocalFree(output.pbData)`（`succeeded` 标记双保险）；同时补 `data.Length == 0` 早退与
  `output.cbData <= 0` 校验。DPAPI 描述串同步改为 `BrimPod.AiQuota`。
- **验证状态**：编译通过。**未做真机验证** —— 当前环境是 macOS arm64，无 WindowsDesktop Runtime，
  无法执行 DPAPI 成功/失败两条路径。合入前应在 Windows 上实测。

### P1-4 剪贴板「常驻」条目仍被 20 条上限淘汰（语义错误）

- **位置**：`src/Island.Avalonia/ClipboardHistory.cs:113-120`；Windows 端 `src/Island.App/Services/ClipboardService.cs:445-450`
- **证据**：
  ```csharp
  for (int idx = _items.Count-1; idx >= 0 && _items.Count > 20; idx--)
      if (!_items[idx].Pinned) _items.RemoveAt(idx);
  while (_items.Count > 20) _items.RemoveAt(_items.Count - 1);  // ← 无条件删末尾，Pinned 也照删
  ```
  Windows 端同构问题：`if (victim < 0) victim = list.Count - 1;`（全是常驻项时回退删末尾）。
- **影响**：UI 文案明确承诺「★ 常驻不淘汰 / 不随上限淘汰」（`ExpandedPanel.xaml.cs:278`、`ClipPreviewWindows.cs:74`），但当用户 pin 超过 20 条时最旧的常驻项会被静默删除。这是用户可感知的信任破坏。
- **修复（已实施，双端统一）**：条数上限只约束非 Pinned 项；全是常驻项时不再删除任何一条。
  即「常驻是用户的显式选择，尊重它」。
- **未修的语义缺口**：若用户 pin 超过 20 条，列表会无限增长且无任何提示。
  建议后续在 UI 增加「常驻项过多」提示——这属于产品决策，本次未擅自加。

---
## 三、P2 — 中危

### P2-1 硬件探测防护器用单个 pending 文件，并发目标会互相覆盖

- **位置**：`src/Island.Core/Monitoring/ThermalSensorGuard.cs:127-164`
- **证据**：`BeginProbe(targetId)` 把所有目标写进同一个 `_pendingFile`；`EndProbe(string targetId)` **完全忽略参数**，直接删除该文件。
- **影响**：若 A、B 两个探测目标并发运行，A 结束时删除文件 → B 崩溃后无法被记录到黑名单，崩溃防护漏记。该防护器的存在意义正是「上次崩在哪就别再碰」，漏记使其失效。
- **修复（已实施）**：pending 文件按目标 ID 的 SHA256 分文件（`pending-<hash>.txt`），`EndProbe` 只删自己那一份；恢复时扫描全部 `pending-*.txt`，残留即判定为上次崩溃目标。
- **验证**：探针 8/8 通过，覆盖「A 结束不影响 B 的登记」「B 崩溃后被拉黑而 A 不受影响」「恢复后 pending 清空」。

### P2-2 配额请求只校验 HTTPS，不限制域名（SSRF / token 外发）

- **位置**：`src/Island.Core/Monitoring/AiQuotaModels.cs:453-465`、`AiQuotaEngine.cs:562-563, 754-756, 1301`
- **证据**：`IsAllowedUrl` 仅判断 `scheme == https && host 非空`；环境变量 `KIMI_BASE_URL` 或本地 `auth.json` 的 `ServerUrl` 只要改成任意 HTTPS 地址，Bearer token 就会发过去。
- **影响**：若本机恶意软件能写用户配置文件或环境变量，可借此把 API token 外带到攻击者域名。攻击者若能写这些文件通常已能直接读 token，属于纵深防御缺口而非直接提权。
- **修复（已实施）**：新增 `QuotaSecurityGuard.IsAllowedKimiCredentialHost`，只作用于真正有外带风险的那一处——`KIMI_CODE_BASE_URL`（它会把 Kimi 本机登录 token / 用户 API Key 发给环境变量指定的任意域名）。现要求落在 Kimi/Moonshot 官方域名（精确或子域）或本机环回；非官方域名**不静默吞掉**，而是记一条只含主机名的日志，否则用户只会看到「自定义站没生效」而不知原因。
- **有意收窄的范围（为何不一刀切）**：
  - `IsAllowedUrl` 语义**未改动**（6 处调用点、3 条既有断言全部不变）。
  - OpenCode 凭据里的 `metadata.server` **保持放行**——它是该凭据自带的服务器地址，自建 OpenCode 服务器的用户依赖它；收窄会直接破坏这类用户。
  - 本机环回（`localhost` / `127.0.0.1`）放行——本地代理是合法用法，且不构成外带。
- **防伪装**：用 `IdnHost` + 精确/`.suffix` 匹配，拒绝 `evilkimi.com`、`kimi.com.evil.net`、`kimi.com@evil.net`（userinfo 伪装，`IdnHost` 解析为 `evil.net`，已实测）、`api-kimi.com` 等。官方域名走明文 HTTP 同样拒绝。
- **验证**：`AiQuotaTests` 新增 7 条断言，Windows CI 实跑通过。

### P2-3 刷新取消时 `IsLoading` 状态残留

- **位置**：`src/Island.Core/Monitoring/AiQuotaEngine.cs:184-195, 220, 280-283`
- **证据**：先把所有列标记 `IsLoading = true`，随后 `await Task.WhenAll(...)`；若任一 task 被取消，`WhenAll` 抛异常直接跳到 `finally`（只重置 `_refreshing`），不写回快照。
- **影响**：UI 永久显示「刷新中」。当前所有调用点都传默认 `CancellationToken`，触发概率低，但 `RefreshAsync(ct)` 是公开 API，未来接入取消即暴露。
- **修复（已实施）**：`Task.WhenAll` 包进 try/catch，异常只记诊断日志，仍进入下方快照汇总；未完成的列按「读取失败」落库（保留上次成功数据）。
- **安全性核查**：汇总逻辑中两处 `.Result` 均由 `IsCompletedSuccessfully` 守卫，取消态返回 false 不会访问 `.Result`，无 `AggregateException` 风险。

### P2-4 剪贴板保留策略标签硬编码中文

- **位置**：`src/Island.Avalonia/ClipboardHistory.cs:341-347`
- **证据**：`RetentionLabel` 直接返回「保留 1 天 / 退出时清除」等中文串。
- **影响**：项目支持 4 语言实时切换，设置页的剪贴板保留下拉在英文/日文/繁体下仍显示简体中文（词典里有对应词条：`Keep 1 Day / 1日間保持 / 保留 1 天`）。
- **修复（已实施）**：改为调用 `I18n.T(...)`，键名与词典逐条核对一致（`保留 1 天` / `保留 7 天` / `保留 30 天` / `退出时清除（纯内存）`）。调用点 `IslandWindow.cs:2895` 外层已有 `I18n.T`，重复调用安全（`T` 对已译的非中日韩文本直接返回）。

### P2-5 品牌与版本字符串遗留

- **位置与证据**：
  - `src/Island.App/Services/WeatherService.cs:45` — UA `MyIsland/1.1.6`（版本停留在 1.1.6）
  - `src/Island.Core/Monitoring/LyricsEngine.cs:227` — UA `MyIsland/1.2.0` + 旧仓库 URL
  - `src/Island.App/Services/StartupService.cs:453` — 面向用户的错误提示仍写「独立的 MyIsland 文件夹」
  - `src/Island.Avalonia/Program.cs:79` — 启动日志写「MyIsland 启动」
- **修复（已实施 3 处）**：WeatherService 改为 `BrimPod/{Settings.AppVersion}`（版本随程序集自动更新）；LyricsEngine 改为 `BrimPod/1.4` + 新仓库 URL；Program.cs 日志改为 BrimPod。
- **一处经核实无需修改**：`StartupService.cs:453` 的提示会经 `UpdateModeBanner` → `I18n.T($"设置失败：{error}")` 展示，而 `I18n.T` 入口有 `NormalizeBrand()` 自动把「MyIsland」替换为「BrimPod」。该条属于报告初稿的误判，已更正。
- **保留不动**：路径类字符串（`MyIsland` 目录名、mutex、旧任务名 `MyIsland-AutoStart`）承担升级兼容职责，改动会导致用户配置与自启项失效。

### P2-6 macOS 端纯逻辑纳入自动化测试（已实施）

- **原状**：`.github/workflows/ci.yml` 仅 `windows-latest` 跑 `Island.Tests.exe`；`Island.Avalonia` 13,160 行只被编译验证，无任何断言覆盖。
- **障碍**：`ClipboardHistory.cs` 混着 Avalonia 类型（`TopLevel.Clipboard`、`Color`），测试工程是 WPF 无法链接 Avalonia；`PanicWatch` 是 `internal` 且硬编码 `/Library/Logs/DiagnosticReports`，全链路不可测。
- **实施（两步解耦）**：
  1. **抽出 `src/Island.Avalonia/ClipLogic.cs`**（新增）—— 把 `ClipKind` / `ClipItem` / `ClipClassifier` / `ClipRetention`（含 `RetentionDays` / `RetentionLabel` / `TrimExcess` / `ApplyRetention`）搬出，零 Avalonia 依赖；`ParseColor` 因返回 `Color` 留在 `ClipboardHistory.cs` 的 `ClipColorParser`。`ClipboardHistory` 保留同名转发方法，**现有调用点零改动**。
  2. **抽出 `PanicWatch` 纯解析函数** —— `TryParseFileNameUtc` / `ExtractSignature` 从 IO 循环中分离；配合 `<InternalsVisibleTo Include="Island.Tests" />`。
- **新增 `tests/Island.Tests/MacLogicTests.cs`（37 条断言）**，锁定本次修复行为：
  - P1-4 常驻淘汰 3 种场景（含「全是常驻项不删任何一条」的关键回归）
  - P2-1 探测防护并发隔离 5 条
  - P2-4 保留策略标签 4 语言
  - P3-1/P3-2 行为不回归
  - 剪贴板分类 6 条
  - PanicWatch 文件名/签名解析 5 条（含非法输入拒绝、时区换算）
  - N-1 繁简字表 6 条（防回归）
- **验证**：Windows CI（run 48015914503）实跑通过，`Island.Tests` 全量 313 条 / 0 失败。
- **遗留**：`MacSecretStore` / `DisplayControl` 等含 macOS 专属 IO 与子进程调用的类仍未纳入（需抽状态机或用接口注入），属后续独立任务。

### P2-7 `I18n.SelectEntry` 默认分支返回繁体

- **位置**：`src/Island.Core/Monitoring/I18n.cs:207-213`；同文件 `ForLang` L444-450 有完全相同的问题
- **证据**：`_ => e.ZhTw` —— 当 `lang == ZhCn` 时返回繁体词条。当前 `T()` / `TryUi()` 都在入口对 ZhCn 提前返回，该分支不可达；但新增语言枚举值时会自动 fallback 到繁体而非简体。
- **修复（已实施）**：两处默认分支均改为 `throw new ArgumentOutOfRangeException`，让「新增语言漏改」在第一次调用时暴露，而不是静默给简体用户显示繁体。
- **可达性验证**：确认 `TranslateCore` 的全部调用点（L133 `T`、L155 `TryUi`、L393 动态模板递归）都位于 ZhCn 提前返回之后。
- **实测**：探针覆盖 4 语言 × 14 个用例（精确词条、复合词条、动态模板、「设置失败：」前缀、用户歌名不被改写），**全部通过，零异常抛出**。

---

## 四、P3 — 低危 / 工程改进

| # | 位置 | 问题 | 状态与建议 |
|---|---|---|---|
| P3-1 | `ThermalSensorGuard.cs:25-30` | 表达式依赖 `&&`/`\|\|` 隐式优先级 | ✅ 已修：仅加显式括号，**行为完全不变**。经核实 `Effective` 是要保留的有效主频，简化会改变语义，故未简化 |
| P3-2 | `Reading.cs:86-99` | `FirstProblem` 只检查到 `CpuTemp`，漏掉 `GpuTemp / SsdTemp / Battery` | ✅ 已修：补齐全部 10 项，探针 6/6 |
| P3-3 | `IslandWindow.cs:187-197` | `Post(async () => ...)` 等价 async void，外层无 try/catch | ✅ 已修：外层补兜底 catch，形成双保险 |
| P3-4 | `IslandWindow.cs:179` | `Screens.Changed += ...` 未退订 | ✅ 已修：改具名处理器，`OnClosed` 中成对退订；真机退出路径验证 1 秒退出、零残留 |
| P3-5 | 全仓 | 全分析器 3,349 警告；常规编译 0 警告 | 不建议全清；优先治理 CA2000（112 条）中真正持有 OS 句柄的位置 |

### 本次审查新发现（不在原清单）

| # | 位置 | 问题 | 状态 |
|---|---|---|---|
| N-1 | `I18n.cs:961-979` | 简繁转换字表错位：繁体界面「不适合」→「不選合」、「锁定」→「鋰定」 | ✅ 已修，见下 |
| N-2 | `I18n.cs` | 「设置失败：」内层错误串未完全本地化（英文/日文下内层仍显示中文） | 未修：内层走 `TranslateCore` 但该串不在词典中，属已知取舍；如需完整本地化须补词条 |

#### N-1 根因与修复

- **根因**：`TraditionalChars` 比 `SimplifiedChars` **少 2 字**，且从位置 1804 起**整体错位**——而 `BuildCharMap` 完全依赖两表逐位对应，长度不等即必然错位。错位不是单点，新旧表逐位比较有 1437 处不同，手工修补风险过高。
- **修复**：以简体表为唯一基准，用 **OpenCC (s2t)** 逐字重新生成繁体表，保证两表**等长（2581）、逐位对齐**。未改动简体表。
- **验证**：`MacLogicTests` 6 条断言（含「不适合→不適合」「锁定→鎖定」「辫边辽达迁过迈运还→辮邊遼達遷過邁運還」及简繁同形字不变），Windows CI 实跑通过。
- N-1 是本次探针实测时偶然暴露的**原有缺陷**，非审查改动引入。

---

## 五、各模块覆盖情况

| 模块 | 审查深度 | 主要发现 |
|---|---|---|
| `Island.Core`（6,866 行） | 逐文件读 + 分析器 | P2-1、P2-2、P2-3、P2-5、P2-7、P3-1/2、N-1/N-2 |
| `Island.Native`（2,232 行） | 关键路径 + 警告筛选 | 未发现新缺陷；CA1508 死代码告警经核实为误报 |
| `Island.App`（21,753 行） | 服务层全读 + UI 层模式扫描 | P1-3（DPAPI）、P1-4（Windows 端同构缺陷）、P2-5 |
| `Island.Avalonia`（13,160 行） | 启动/互操作/剪贴板/屏幕控制全读，画布自绘部分模式扫描 | P1-1、P1-2、P1-4、P2-4、P2-6、P3-3/4 |
| 测试 / CI / 打包 | 配置 + 入口 + 依赖链审查 | P2-6 |

---

## 六、限制与未验证项

> 以下为**最终状态**（提交 `70ef67e` 之后）。早先版本列出的「Windows 套件未运行」「P2-2 待决策」等
> 已由 Windows CI 与后续修复闭环，不再适用。

1. **P1-3 的真实 crypt32 调用未在 Windows 上直接触发**（本机 macOS arm64）：
   - 已做的验证：用 clang 编了一个**模拟 crypt32 失败契约**的 C 动态库（失败时返回 0 且不写 `pDataOut`），
     对新旧写法做对照实验——旧写法在失败路径释放了栈残留值，新写法不释放，成功路径两者一致（5/5）。
     这证明的是修复模式（`ref` + 成功标记）对该类 API 契约成立。
   - Windows CI 证明代码在 Windows 上编译通过、程序集可加载、测试全绿。
   - **尚未做的**：在 Windows 上实际读写一次 AI 配额凭据，走通真实的 `CryptProtectData` / `CryptUnprotectData`。
2. **P1-1 的 hex 方案是混淆而非加密**：攻击者若能读本机进程列表并刻意解码，理论上可还原。彻底消除需 `SecItemAdd`，但须先在真机验证 P/Invoke 可行性（本机验证失败，详见 §〇）。
3. **UI 自绘逐像素逻辑**（`IslandCanvas.cs` 3,218 行、`IslandWindow.xaml.cs` 2,746 行）以高风险模式扫描为主，未逐行验证布局算术；这部分依赖真机截图验证。
4. **macOS 原生行为部分未动态触发**：DDC/CI、SkyLight 私有 API 未实测。
5. **提交身份为仓库既有惯例** `Nightcat <nightcat@NightcatdeMBP.lan>`（本地未配置 `user.name`，本次仅用 `-c` 临时指定，未改全局配置）。如需更正可 `git commit --amend` 后强推。

---

## 七、后续建议

本次审查的 16 项发现已全部修复、验证并合入（`70ef67e` → `origin/main`，Windows CI 313 条全绿）。剩余可选项：

1. **Windows 真机走一遍 AI 配额凭据读写**，把 P1-3 的最后一环闭环（低风险：修复模式已对照验证）。
2. **N-2**：「设置失败：」内层错误串补词条，实现完整本地化。
3. **测试覆盖延伸**：把 `MacSecretStore` / `DisplayControl` 的状态机抽成可测纯函数（需接口注入）。
4. **低优先级**：P3-5 分析器告警治理（全分析器 3,392 条，无新增规则类别）。
5. **可选**：若想彻底消除 P1-1 残余风险，在一台标准 macOS 环境上重新验证 `SecItemAdd` 的 P/Invoke（本机 SDK 与 .NET 8 运行时不匹配，结论不代表其他机器）。

---

## 八、审查后追记（2026-12-08 下午）

审查合入后继续做了功能补齐，过程中发现了两个审查时**没有覆盖到**的重要问题。它们不在原清单里，性质上也不同——一个是运行时层面的启动崩溃，一个是功能缺失。如实记录。

### N-3 macOS 启动即崩（自包含单文件发布的运行时缺陷）— 已通过切换发布形态解决

- **症状**：本机 `publish.sh` 打出的 `BrimPod.app`，启动后约 1/3 概率直接 abort。崩溃栈均为 `System.AccessViolationException`，位置在 .NET 运行时内部（`SafePipeHandle.CreatePipeSocket` / `SocketAsyncContext.ReceiveFromAsync`），发生在读子进程（`island-thermal` / `island-devices` 等）管道的那一刻。`catch (Exception)` 接不住，进程直接终止。崩溃报告目录里有 12-07 的同栈记录——**早于本次审查的所有改动**。
- **为什么审查没发现**：这是运行时层的问题，静态审查看不到；且 CI 发布的正式包正常（CI 用 `8.0.x` 浮动到最新补丁），只有本机打的包出问题。
- **排查过程中被实测否定的假设**（按时间顺序，共 5 次）：

  | 尝试 | 假设 | 真实应用实测 |
  |---|---|---|
  | 同步读替代异步读 | 异步 socket 引擎有 bug | 无效（12 次崩 3） |
  | 全局锁串行化 | 并发构造 socket 上下文 | 探针证伪，已撤销 |
  | **钉运行时 8.0.34** | 8.0.0 运行时版本 bug | **有效但未归零**（12 次崩 2） |
  | 移除 `Process.Dispose` | Dispose 关掉了在用的句柄 | 无效（20 次崩 3） |
  | 温度采样改一次性进程 | 常驻双管道模式特有 | 部分有效（30 次崩 1） |

- **一个重要的自我纠正**：排查中我曾用合成探针得到「8.0.0 必崩 10/10、8.0.34 零崩 0/10」的对比表，并据此下了「钉版本是真正修复」的结论。后来重测发现**同一探针结果不一致**（8.0.0 也变成 0/10）——合成负载无法稳定复现此问题。那张表作废，所有结论以真实应用的连续实测为准。
- **真正的根因**：触发条件是「运行时被**打包进单文件可执行文件**」这个形态，而不是某个具体版本。决定性证据是 framework-dependent 发布**在 8.0.0 运行时上也零崩溃**——同一份 8.0.0 代码独立安装时完全正常。钉补丁版只是降低触发概率。
- **最终方案：macOS 改为 framework-dependent 发布**

  | 发布形态 | 崩溃率（真实应用） |
  |---|---|
  | 自包含 · 8.0.0（原始） | 33%（6 次崩 2） |
  | 自包含 · 8.0.34 | 17%（12 次崩 2） |
  | 自包含 · 8.0.34 + 温度改一次性进程 | 3.3%（30 次崩 1） |
  | **framework-dependent · 8.0.34 运行时** | **0%（60 次）** |
  | **framework-dependent · 8.0.0 运行时** | **0%（30 次）** |
  | framework-dependent · `open -a` 走完整 launchd 路径 | **0%（30 次）** |

- **落地的改动**：
  - `packaging/macos/publish.sh`：`--self-contained false` + 关闭单文件压缩（framework-dependent 不支持压缩，NETSDK1176）
  - `packaging/macos/launcher.sh`（新增）：`.app` 的入口。依次在 `DOTNET_ROOT` → `/etc/dotnet/install_location` → `~/.dotnet` → `/usr/local/share/dotnet` → Homebrew 查找 8.x 运行时；找不到或版本过旧时用 `osascript` 弹原生对话框、一键打开官方下载页；找到则 `exec` 主程序。**不替用户自动安装**（装 pkg 需要管理员密码，应用主动请求提权是恶意软件的典型行为）。纯 POSIX sh，只用 macOS 自带工具，`dash -n` 严格检查通过。4 个场景（无运行时 / 版本过旧 / 点退出 / 正常启动）已逐个实测。
  - `packaging/macos/make-app.sh`：主程序存为 `BrimPod.Main`，启动器装为 `CFBundleExecutable`
  - `Directory.Build.props`：运行时钉版收紧为**仅 `SelfContained=true` 生效**（否则会抬高 framework-dependent 的最低运行时要求，装了旧补丁版的用户会被拒绝启动）
- **代价**：用户需自装 .NET 8 运行时（约 28 MB）。体积 56 MB → **28 MB**（减半）。
- **保留的附带改动**：`Samplers.cs` 温度采样从「常驻 `--serve` + stdin 问答」改为每 3 秒 fork 一次性进程。这在自包含形态下把崩溃率从 15% 降到 3.3%；切到 framework-dependent 后已非必需，但保留了——它让代码与其它探针的调用模式一致，去掉了一整套常驻进程生命周期管理。性能代价是每 3 秒一次 fork（约 110 ms），相对原来的 <2 ms 有回退。

### N-4 macOS 端没有温度 / 电量告警 — 已补齐

- **缺口**：Windows 端有完整的高温 / 低电告警链路（浮条 + 小形象表情，带 60 秒 / 5 分钟防抖），macOS 端**一行都没有**——只在监控页把过热的数字变个颜色。而 MacBook 长期高负载很常见，温度数据也已经由 `island-thermal` 采到了。
- **做法**：
  - 判定逻辑抽到 `Island.Core/Monitoring/AlertEvaluator.cs`，两端共用同一份语义，Windows 端改为调用它（**行为逐条对齐**，包括 CPU 优先于 GPU、低电优先于高温、冷却期内被挡掉的那次不重置计时）。`AlertEvaluatorTests` 25 条断言锁定。
  - macOS 端：`IslandCanvas` 新增 `Alert` 属性与 `DrawAlertBadge` 叠加层；`IslandWindow.CheckAlerts` 在 `OnSnapshot` 的早退 `return` **之前**判定（否则非 dash/combo 视图下永远判定不到），命中后挂 4 秒，独立计时器清除。
  - **不走视图切换**（`SetView("alert")`）：那会重置 pet⇄combo 轮播计时，还可能覆盖用户钉死的视图。叠加层方案完全不碰 `View` / 轮播 / 弹簧宽度。
  - **徽标位置的两次纠错**：最初画在胶囊「右上角外沿」——实测发现收起态 `BodyRect.Y = 0` 且窗口贴屏幕顶边，上方零空间，画了也在屏幕外；改画在内部——各视图高仅 32–46 px 且内容实测撑满，任何叠加都会遮住网速 / 波形。最终挂在**胶囊正下方外侧**：窗口高 600，下方全是透明区，可见、不遮挡、不改宽度。真机截图确认：红色圆角标签 `51°`，居中挂在胶囊底边外侧，与内容零重叠。
  - 文案补了 `高温告警` / `本机低电` 两个精确词条（此前 Windows 端写的是这两个键，词典里只有相近的「高温预警」，实际走的是繁体字表兜底而非精确词条）。
- **顺带发现并修复的一个 bug**：macOS 采样器的充电判定只看 IOKit 的 `Is Charging`，不看 `External Connected`。MacBook 接电源充到 80% 后优化充电会暂停——此时 `IsCharging=No` 但 `ExternalConnected=Yes`（本机实测正是这个状态），原逻辑会把它当成「放电中」。若直接拿它做低电告警，**接着电源的机器也会被误报**。修法：`MonitorSnapshot` 新增 `BatteryOnExternalPower` 字段供告警判定；`BatteryCharging` 语义不动（它有 5 个显示用途的消费方：「充电中」文字、颜色选择）。Windows 端的 `battCharging` 已含「接电源且未满」语义，显式赋给新字段，避免落到默认值把低电告警静默禁用。
- **真机验证**：临时把阈值调到 1°C，日志出现 `[alert] HighTemperature = 51°（阈值判定命中）`，截图确认徽标渲染正确。验证后已恢复阈值 88。

### 本次追记仍未解决的

- **退出时的渲染会话段错误（N-5）— Avalonia 上游 bug，已用补丁版原生库修复**

  栈：`AvnGlRenderingSession::~AvnGlRenderingSession → presentSurface → PostDispatcherCallback`。与发布形态无关（自包含版当天 16:30 就有同栈崩溃）。

  **根因**（读 Avalonia 11.2.2 源码确认）：`native/Avalonia.Native/src/OSX/main.mm` 里
  ```objc
  extern void PostDispatcherCallback(IAvnActionCallback* cb) { _dispatcher->Post(cb); }  // 无空检查
  virtual ~AvaloniaNative() { _dispatcher = nullptr; }                                    // 进程退出释放工厂时置空
  ```
  完整链条：进程退出 → .NET 触发 `AppDomain.ProcessExit` → Avalonia 释放原生工厂、`_dispatcher = nullptr` → **渲染线程此时还在 present 最后一帧** → `~AvnGlRenderingSession()` → `presentSurface` → `_dispatcher->Post()` 空指针解引用。

  **正常退出也会触发**（之前的判断「仅 SIGTERM」是错的）：触发点是 `ProcessExit`，这是 .NET 进程退出的必经之路，托盘「退出」/ Cmd+Q / 信号最终都走这里。上游 PR #22926 作者的复现代码用的就是普通的 `Environment.Exit(0)`。

  **决定性实验**：触发条件是「退出时恰好有帧在 present」。

  | 退出时机 | 次数 | 崩溃 |
  |---|---|---|
  | 静止状态（combo 阶段，无帧在渲染） | 110 | 0 |
  | 持续渲染中（pet 视图呼吸动画，10fps） | 20 | 1 |

  真实风险：用户的 combo⇄pet 自动轮播下，**pet 阶段是持续渲染的**，在该阶段点退出约 5% 概率崩。崩在退出流程里——设置已保存、子进程已清理，**不丢数据，只多一份崩溃报告**。

  **上游状态**：Issue #21519（open）、PR #22926（open，**未合并**，11 行修复：`os_unfair_lock` + 空检查，标签 `backport-candidate-12.2.x`）。最新 11.x 发布版 11.3.23 **不含修复**。修复只在原生库，应用层碰不到 `_dispatcher`。

  **已修复（提交 `6254c69`），两层**：

  *1. 补丁版原生库（主修复）* —— 把 PR #22926 的修法应用到 11.2.2 源码并本地编译：
  - `packaging/macos/patches/avl-dispatcher-lock.patch`：`os_unfair_lock` + 空检查，按 11.2.2 实际签名适配，16 行
  - `packaging/macos/build-avalonia-patched.sh`：稀疏克隆 11.2.2 → MicroCom 从 `avn.idl` 生成 `avalonia-native.h`（它是 `.gitignore` 掉的生成物，xcodeproj 需要）→ apply 补丁 → `xcodebuild`（arm64 / Release / macOS 13）→ **校验产物引用了 `_os_unfair_lock` 才输出**。幂等。
  - `packaging/macos/patched/libAvaloniaNative.dylib`：产物随仓库提交（672 KB），CI 和无 Xcode 的机器不需要跑脚本
  - `publish.sh`：publish 后用补丁版覆盖 NuGet 原版；校验阶段确认锁引用存在，**防止 `patched/` 缺失时悄悄退回有 bug 的版本**
  - **ABI 与原版一致**：导出符号 467 个相同、install name 相同，托管侧零改动。补丁版只有 arm64（本项目即 `osx-arm64`），原版是 universal。

  *2. 退出前先停渲染（兜底）* —— `QuitGracefully`：停帧循环 / 轮播 / 悬停计时器，清脏标记，弹簧归位，然后让 UI 线程**异步**空转 150 ms 再 `Close()`（同步 Sleep 会阻塞回调投递，反而制造竞争）。托盘「退出」改绑它。即便将来升级 Avalonia 后补丁丢失，也能把竞争窗口压到最小。

  **验证**（pet 阶段持续渲染 + `SIGTERM`，绕过兜底只测原生补丁）：

  | 版本 | 次数 | 崩溃 |
  |---|---|---|
  | 未打补丁 | 32 | 2 |
  | 补丁版（临时 .app） | 24 | 0 |
  | 补丁版（最终构建，`/Applications`） | 24 | 0 |
  | **补丁版累计** | **48** | **0** |

  对照崩溃确认为同一栈。补丁版启动 15/15 存活，真机运行正常（窗口 / 渲染 / 子进程 / 显示控制）。

  **未能验证的一项**：`QuitGracefully` 的唯一入口是托盘菜单点击，AppleScript 被 macOS 自动化权限拦截（-10004），无法模拟。已确认接到托盘菜单且编译通过，**需人工点一次「退出」确认**。

  **上游合并后**：升级 Avalonia 到含 PR #22926 的版本，删除 `build-avalonia-patched.sh`、`patches/`、`patched/`，去掉 `publish.sh` 里替换 dylib 的段落。`QuitGracefully` 可保留。
- **合成的探针无法稳定复现 N-3**，因此无法给 .NET 上游提一个最小复现。若要彻底根治（而非绕开），需升级 .NET 大版本——实测 net8.0 应用跑在 .NET 9/10 运行时上会因 SQLite 依赖解析失败而无法启动，所以那需要整个项目升级 TargetFramework 与全部 NuGet 包，是独立的大任务。
