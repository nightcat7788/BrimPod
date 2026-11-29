# 更新日志

格式：每个版本一节，`## [x.y.z]` 开头。发布流程（`.github/workflows/release.yml`）会把对应版本这一节原样作为 GitHub Release 的说明。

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
