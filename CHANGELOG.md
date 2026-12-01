# 更新日志

格式：每个版本一节，`## [x.y.z]` 开头。发布流程（`.github/workflows/release.yml`）会把对应版本这一节原样作为 GitHub Release 的说明。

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
