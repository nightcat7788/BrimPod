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
| P1-2 | macOS 回退凭据未收紧权限 | ✅ 已修 | 编译 + 逻辑审查 |
| P1-3 | DPAPI `out` 结构体崩溃风险 | ✅ 已修 | 编译通过；**需 Windows 真机验证** |
| P1-4 | 剪贴板常驻项被淘汰 | ✅ 已修（双端） | 编译 + 语义审查 |
| P2-1 | 探测防护器并发覆盖 | ✅ 已修 | 探针 8/8（含并发隔离与崩溃恢复） |
| P2-3 | 刷新取消后 IsLoading 残留 | ✅ 已修 | 编译 + 取消态安全核查 |
| P2-4 | 保留策略标签硬编码中文 | ✅ 已修 | 编译 + 词条存在性核对 |
| P2-5 | 品牌/版本字符串遗留 | ✅ 已修（3 处） | 编译 + 逐处核实 |
| P2-7 | I18n 默认分支返回繁体 | ✅ 已修（含 ForLang） | 探针 4 语言 × 14 用例全通过 |
| P3-1 | 时钟名过滤优先级不明 | ✅ 已修（仅加括号） | 探针 5/5 行为不变 |
| P3-2 | FirstProblem 漏检 3 项 | ✅ 已修 | 探针 6/6 |
| P3-3 | 启动后台链无兜底 catch | ✅ 已修 | 编译 |
| P2-2 | 配额请求无域名白名单 | ⏸ 未修（需产品决策） | — |
| P2-6 | CI 无 macOS 端测试 | ✅ 已修 | 新增 MacLogicTests 31 条，Mac 实跑全通过 |
| P3-4 | Screens.Changed 未退订 | ⏸ 未修（单窗口常驻，影响有限） | — |

**验证汇总**：常规编译 **0 警告 / 0 错误**；跨平台探针 **31 项断言全通过**；
macOS 真机冒烟通过（构建号 6）：启动链完整、热键注册成功、单实例锁生效、
运行观察零异常、钥匙串端到端 6/6（含 argv 泄露采样）、`clips.json` 落盘权限 600。
Windows 专属路径（DPAPI、剪贴板 Windows 端）**无法在本机验证**，已在下文标注。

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
- **修复（未实施，需产品决策）**：为官方端点维护域名白名单；`KIMI_BASE_URL` 这类自定义地址在 UI 明示「将向该域名发送密钥」并要求用户显式确认。**本次未改** —— 白名单会限制用户的自建/代理端点场景，属功能取舍，应由你决定。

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
- **新增 `tests/Island.Tests/MacLogicTests.cs`（31 条断言）**，锁定本次修复行为：
  - P1-4 常驻淘汰 3 种场景（含「全是常驻项不删任何一条」的关键回归）
  - P2-1 探测防护并发隔离 5 条
  - P2-4 保留策略标签 4 语言
  - P3-1/P3-2 行为不回归
  - 剪贴板分类 6 条
  - PanicWatch 文件名/签名解析 4 条（含非法输入拒绝、时区换算）
- **验证**：在 Mac 上用临时工程链接同批源文件实跑，**31/31 通过**；已接入 `Island.Tests/Program.cs`，Windows CI 将自动执行。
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
| P3-4 | `IslandWindow.cs:179` | `Screens.Changed += ...` 未退订 | ⏸ 未修：单窗口常驻应用，进程生命周期内只有一次注册，实际泄漏风险极低 |
| P3-5 | 全仓 | 全分析器 3,349 警告；常规编译 0 警告 | 不建议全清；优先治理 CA2000（112 条）中真正持有 OS 句柄的位置 |

### 本次审查新发现（不在原清单）

| # | 位置 | 问题 | 建议 |
|---|---|---|---|
| N-1 | `I18n.cs:961-979` | 简繁转换字表错位：繁体界面「不适合」→「不選合」、「锁定」→「鋰定」（`锁→鋰` 映射错位） | 需校对 `SimplifiedChars` / `TraditionalChars` 两表逐位对应关系；繁体界面存在可见错字 |
| N-2 | `I18n.cs` | 「设置失败：」内层错误串未完全本地化（英文/日文下内层仍显示中文） | 内层走 `TranslateCore` 但该串不在词典中，属已知取舍；如需完整本地化须补词条 |

> N-1 是本次探针实测时偶然暴露的**原有缺陷**，非本次改动引入。修复需逐字校对字表，影响所有繁体显示，故未在本次顺手改动。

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

1. **Windows 专属路径未做真机验证**（本机 macOS arm64，无 WindowsDesktop Runtime）：
   - **P1-3 DPAPI 修复** —— 需验证 `CryptProtectData` / `CryptUnprotectData` 成功与失败两条路径，确认 `ref` 改造后 `LocalFree` 不释放野指针。**这是合入前的必要验证**。
   - **P1-4 Windows 端剪贴板修复** —— `TrimList` 改动需在 Windows 上跑 `Island.Tests` 回归。
2. **未执行项目自带单元测试全量套件**：测试程序集目标 `net8.0-windows`，本机无法加载；CI 在 Windows 上执行。新增的 `MacLogicTests` 已用临时工程链接同批源文件在 Mac 实跑 31/31 通过，但**其余 24 个套件本次未在 Mac 上运行**（含 Windows 专属的 PawnIo / GpuPdh / StartupService 等）。
3. **UI 自绘逐像素逻辑**（`IslandCanvas.cs` 3,218 行、`IslandWindow.xaml.cs` 2,746 行）以高风险模式扫描为主，未逐行验证布局算术；这部分依赖真机截图验证。
4. **macOS 原生行为部分未动态触发**：DDC/CI、SkyLight 私有 API 未实测；钥匙串读写已实测通过（含 argv 泄露采样），但 **SecItem\* 原生 P/Invoke 方案在本机验证失败**（详见 §〇），故未采用。

---

## 七、后续建议

1. **合入前必做**：在 Windows 机器上验证 P1-3（DPAPI 双路径）+ 跑 `Island.Tests` 全量 25 个套件（含新增 MacLogicTests）。
2. **待你决策**：P2-2 域名白名单会限制自建/代理端点，是否接受？
3. **独立任务**：N-1（繁简字表校对）；把 `MacSecretStore` / `DisplayControl` 的状态机抽成可测纯函数（需接口注入）。
4. **低优先级**：P3-4 事件退订、P3-5 分析器告警治理。

> 验证顺序建议：常规编译 0 警告（已达成）→ Windows CI 测试全绿 → macOS 真机启动 + 凭据读写 + 剪贴板 pin 回归。
