using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Threading;
using Island.App.Animation;
using Island.App.Themes;
using Island.Core.Monitoring;

namespace Island.Avalonia;

/// <summary>
/// 灵动岛主窗口（Avalonia 版）：透明置顶无框窗口，贴屏幕顶部中央。
/// 悬停展开监控页（150ms 开 / 350ms 关防抖，与 Windows 版一致），
/// 滚轮切换 dash/clock 收起视图；弹簧驱动形变。
/// 窗口铺满比本体大的区域，本体（胶囊）锚定顶边——与 Windows 版同一坐标约定。
/// </summary>
public sealed partial class IslandWindow : Window
{
    // 窗口画布宽度：必须 ≥ 任何收起视图在最宽数据下的胶囊宽度，否则胶囊两端被裁
    // （之前写死 640，dash 网速改成一行后需要 671 → 左边缘 -15.8，两侧各裁 16px）。
    // 800 = dash 最宽约 720 + 余量；展开面板 560。
    private double WinH = 600;
    /// <summary>
    /// 画布宽度（窗口透明，实际只有胶囊那一块可见）。**随视图需求自适应**：
    /// dash 收起态加了频谱柱 / 剪贴板数 / 设备环后需要 806px，画布不够就会把内容裁掉。
    /// 窗口比胶囊宽没关系 —— 胶囊居中，多余部分是透明的。
    /// </summary>
    private double WinW = 800;
    private const double WinWMax = 1200;
    /// <summary>窗口高度上限（屏幕够高才不会挡住太多内容）。</summary>
    private const double WinHMax = 1400;
    private const double ExpandW = 560;
    /// <summary>展开面板高度：按当前页的内容算，不写死（原来固定 560 导致卡片被截断或大片留白）。</summary>
    private double ExpandHeight => _canvas.Page switch
    {
        "monitor" => 42 + 181 + 12 + 156 + 30 + 34,   // 页签 + 上排(3行×44+间距) + 间距 + 下排 + 状态行 + 边距
        "quota" => 420,                               // AI 额度与统计页（与 Windows 展开面板高度一致）
        "media" => 42 + 210 + 24,                     // 页签 + 媒体封面与频谱控制区 + 边距
        "clips" => Math.Max(54 + 3 * 30 + 38, 54 + Math.Ceiling(Math.Min(SharedClipRetention.DefaultMaxCount, _canvas.Clips.Count) / 2.0) * 30 + 38)
                   + (_canvas.StagedFiles.Count > 0 ? Math.Min(3, _canvas.StagedFiles.Count) * 24 + 28 : 0),
        "screens" => 42 + _canvas.MeasureScreensHeight() + 24,   // 页签 + 实际内容高度 + 边距
        "devices" => 42 + _canvas.MeasureDevicesHeight() + 24,   // 页签 + 设备卡 + 边距
        _ => 560,
    };
    private const int HoverOpenMs = 150, HoverCloseMs = 350;

    private readonly IslandCanvas _canvas = new();
    // 应用图标缓存：探针 app-icon 随包编译，取 .app 包的图标（应用榜用）
    private readonly AppIconCache _appIcons = new(Path.Combine(AppContext.BaseDirectory, "app-icon"));
    private DispatcherTimer? _appIconTimer;
    private DispatcherTimer? _deviceTimer;

    private int _devicesRefreshing;
    private long _lastDevicesReadMs;

    /// <summary>读设备电量（后台线程；探针要起子进程，不能在 UI 线程等）。</summary>
    private void RefreshDevices(bool expandedDevicesPage = false, int backgroundSeconds = 30)
    {
        var interval = TimeSpan.FromSeconds(expandedDevicesPage ? 5 : Math.Max(15, backgroundSeconds));
        if (_deviceTimer is null)
        {
            _deviceTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = interval };
            _deviceTimer.Tick += (_, _) =>
            {
                bool onDev = _expanded && _canvas.Page == "devices";
                bool inCompactDash = !_expanded && _canvas.View is "dash" or "combo";
                RefreshDevices(onDev, inCompactDash ? 30 : 60);
            };
        }
        else if (_deviceTimer.Interval != interval)
        {
            _deviceTimer.Interval = interval;
        }
        if (!_deviceTimer.IsEnabled) _deviceTimer.Start();

        long nowMs = Environment.TickCount64;
        if (!expandedDevicesPage && nowMs - _lastDevicesReadMs < 4000) return;
        if (System.Threading.Interlocked.CompareExchange(ref _devicesRefreshing, 1, 0) != 0) return;
        _lastDevicesReadMs = nowMs;

        RunBg(() =>
        {
            try
            {
                BatteryHistoryService.Preload();
                var list = DeviceBattery.Read();
                var now = DateTimeOffset.UtcNow;
                foreach (var device in list)
                    BatteryHistoryService.Record(device.HistoryKey, device.Percent, device.Charging, now);
                Dispatcher.UIThread.Post(() =>
                {
                    _canvas.Devices = list;
                    CheckPeripheralAlerts(list);
                    _canvas.MarkDirty();
                    UpdateExpandHeight();
                });
            }
            finally { System.Threading.Volatile.Write(ref _devicesRefreshing, 0); }
        });
    }

    /// <summary>后台批量取应用图标（探针 app-icon），仅当有待取路径且确实取到新图标时才标脏刷新。</summary>
    private void FlushAppIcons()
    {
        if (!_appIcons.HasPending) return;
        var s = _canvas.Snapshot;
        if (s?.TopProcesses is null && s?.TopProcessesByMem is null && s?.TrafficStats?.TopApps is null) return;
        RunBg(() =>
        {
            if (_appIcons.Flush())
                Dispatcher.UIThread.Post(() => _canvas.MarkDirty());
        });
    }
    private readonly ISampler _sampler;
    private readonly DispatcherTimer _frame;
    private readonly DispatcherTimer _tick;
    private TrayIcon? _tray;
    private readonly Spring _bodyW = new(550, 260, 0.82);
    private readonly Spring _bodyH = new(69, 300, 0.8);

    private bool _expanded;
    /// <summary>用户是否手动固定了收起视图（true = 不再 pet⇄combo 自动轮换）。</summary>
    private bool _viewPinned;
    /// <summary>剪贴板保留策略：session / 1d / 7d / 30d（第五十九轮）。</summary>
    private string _clipRetention = "session";
    /// <summary>收起视图自动循环（第六十轮）：小形象 ⇄ 信息胶囊。</summary>
    private bool _autoCycle = true;
    /// <summary>剪贴板定期落盘计时器（60 秒一次，清理过期 + 写盘）。</summary>
    private DispatcherTimer? _clipSaveTimer;
    // 悬停防抖计时器复用一个：原来每次 PointerMoved 都 new 一个 DispatcherTimer（鼠标移动时每秒几十个）
    private readonly DispatcherTimer _hoverTimer;
    private bool _hoverOpen;
    private readonly DispatcherTimer _cycleTimer;
    private readonly DispatcherTimer _weatherTimer;
    private readonly DispatcherTimer _weatherUiTimer;
    private readonly DispatcherTimer _clipsTimer;
    private readonly DispatcherTimer _screensTimer;
    private readonly DispatcherTimer _builtinCountdownTimer;
    private AutoFollowEngine? _autoFollow;
    private readonly Island.App.Services.Settings _settings = Island.App.Services.Settings.Load();
    private readonly Island.App.Services.WeatherService _weather = new();
    private readonly ClipboardHistory _clips = new();
    private readonly MacMediaService _media = new();
    private readonly MacFileTray _fileTray = new();
    private readonly MacSecretStore _aiSecrets = new();
    private readonly Island.App.Services.SqliteReadOnlyRunner _aiSqlite = new();
    private readonly AiQuotaEngine _aiQuota;
    private readonly CountdownTimerEngine _countdown = new();
    private readonly MacImeWatcher _imeWatcher;
    private readonly PetCompanionEngine _petEngine = new();
    private readonly PetCompanionStore _petStore = new();
    private readonly HoverPettingDetector _collapsedPetDetector = new();
    private DesktopPetWindow? _desktopPetWindow;
    private bool _petDetached;
    private string _lastNonPetCompactView = "combo";
    private string _preDetachCompactView = "combo";
    private bool _altDetachCandidate;
    private Point _altDetachStartCanvasPos;
    private IPointer? _altDetachPointer;
    private IPointer? _petStagePointer;
    private bool _externalPetDragActive;
    private IPointer? _externalPetDragPointer;
    private DispatcherTimer? _petSaveTimer;
    private bool _petBubbleWasActive;
    private bool _clipsBaselineReady;
    private DateTime _lastClipCaptureAt = DateTime.MinValue;
    private DispatcherTimer? _toastClearTimer;
    private readonly HashSet<string> _quotaCriticalAlerted = new(StringComparer.Ordinal);
    private readonly double[] _audioBars = new double[16];
    private const int PetPhaseSec = 10, ComboPhaseSec = 30;

    public IslandWindow()
    {
        _aiQuota = new AiQuotaEngine(_aiSecrets, _aiSqlite);
        _imeWatcher = new MacImeWatcher(IsImeToastSuppressed);
        _sampler = Samplers.Create(Math.Clamp(_settings.MonitorIntervalMs, 250, 10000));
        _frame = new DispatcherTimer(DispatcherPriority.Render) { Interval = TimeSpan.FromMilliseconds(16) };
        _tick = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(1) };
        _hoverTimer = new DispatcherTimer(DispatcherPriority.Normal) { Interval = TimeSpan.FromMilliseconds(HoverOpenMs) };
        _cycleTimer = new DispatcherTimer(DispatcherPriority.Normal) { Interval = TimeSpan.FromSeconds(PetPhaseSec) };
        _builtinCountdownTimer = new DispatcherTimer(DispatcherPriority.Normal) { Interval = TimeSpan.FromSeconds(1) };
        _screensTimer = new DispatcherTimer(DispatcherPriority.Normal) { Interval = TimeSpan.FromSeconds(3) };
        _weatherUiTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(4) };
        _islandSwitchTimer = new DispatcherTimer(DispatcherPriority.Normal);
        _weatherTimer = new DispatcherTimer(DispatcherPriority.Normal) { Interval = TimeSpan.FromMinutes(5) };
        _clipsTimer = new DispatcherTimer(DispatcherPriority.Normal) { Interval = TimeSpan.FromSeconds(2) };

        InitWindowChrome();
        InitPetAndCountdown();
        InitWindowLifecycle();
        InitKeyboardAndPointer();
        InitSecondTickAndCycle();
        InitScreensCanvasEvents();
        InitClipsAndMediaEvents();
        InitSettingsWeatherClipboard();
    }

    private void InitWindowChrome()
    {
        BatteryHistoryService.SetEnabled(_settings.BatteryHistoryEnabled);
        SystemDecorations = SystemDecorations.None;
        TransparencyLevelHint = new[] { WindowTransparencyLevel.Transparent, WindowTransparencyLevel.AcrylicBlur, WindowTransparencyLevel.Mica };
        Background = Brushes.Transparent;
        Topmost = true;
        CanResize = false;
        ShowInTaskbar = false;
        Width = WinW; Height = WinH;
        Content = _canvas;
        // macOS 关键：无装饰窗口默认仍带一块不透明的窗口背景（服务器端合成），
        // 看起来就是一整块"方形"底板而不是透明悬浮胶囊。
        // ExtendClientAreaChromeHints=None + ExtendClientAreaTitleBarHeightHint=-1
        // 才能让 NSWindow 进入 full-size content view + 逐像素透明（与 iOS 灵动岛同视觉）。
        ExtendClientAreaChromeHints = ExtendClientAreaChromeHints.NoChrome;
        ExtendClientAreaTitleBarHeightHint = -1;

    }

    private void InitWindowLifecycle()
    {
       

        Opened += (_, _) =>
        {
            Console.Error.WriteLine($"[startup] Opened: expandMode={_expandMode} expanded={_expanded}");
            // always 模式：构造期 LoadAndApplySettings 里的 SetExpanded(true) 早于窗口布局，
            // spring 目标可能被后续的 Snap/ViewSize 覆盖 → 启动后仍是收起态。Opened 后幂等补一次。
            if (_expandMode == "always") SetExpanded(true);
            PositionTopCenter();
            // 置顶层级与点击穿透：构造期拿不到有效 NSWindow 句柄，Opened 后统一补齐
            ApplyAlwaysOnTop();
            ApplyClickThrough();
            if (_settings.PetDetached)
                SetPetDetached(true);
            // 监听显示器插拔/分辨率变化，及时重新居中贴顶
            // 【2026-12-08 审查 P3-4】原用匿名 lambda 注册，OnClosed 无法退订 → 闭包长期持有窗口实例。
            // 改为具名处理器，OnClosed 里成对退订。
            Screens.Changed += OnScreensChanged;
            // 全局快捷键必须等平台初始化完成后再注册：Carbon 的
            // GetApplicationEventTarget() 在 Avalonia 初始化早期返回无效值，
            // InstallEventHandler 会直接崩掉整个进程（实测：注册即启动失败）。
            Dispatcher.UIThread.Post(() => SetupGlobalHotKeys(), DispatcherPriority.Background);
            // 记住的「关闭内建屏」选择：延迟 2 秒后台自动执行（等屏幕枚举就绪）。
            // 退出时程序会安全恢复内建屏，所以下次启动内建屏是开着的，需要按用户上次选择再关一次。
            if (OperatingSystem.IsMacOS())
                Dispatcher.UIThread.Post(async () =>
                {
                    // 【2026-12-08 审查 P3-3】Post(async () => ...) 等价于 async void：任何逃逸的异常
                    // 都会拉崩进程。内部两个方法各自有 try/catch，这里再加一层兜底形成双保险。
                    try
                    {
                        // 内建屏自动关之前，先做 panic 侦测（都是后台 IO，一次跑完）：
                        // 2026-11-25 14:59 那次 DCP 固件 panic（dual_pipe.c:321）后加的取证机制。
                        // 若上次会话以来有内核 panic，把时刻+签名写进 app.log —— 复发时证据自动在手。
                        // 注意顺序：侦测必须在 TryAutoCloseBuiltin 之前，日志里的 [panic] 行
                        // 才能出现在「我们又动了内建屏」之前，读起来因果才顺。
                        await System.Threading.Tasks.Task.Run(ReportPanicIfAny);
                        await System.Threading.Tasks.Task.Delay(2000);
                        await System.Threading.Tasks.Task.Run(TryAutoCloseBuiltin);
                    }
                    catch (Exception ex)
                    {
                        Console.Error.WriteLine($"[startup] 启动后后台链异常: {ex.GetType().Name}: {ex.Message}");
                    }
                }, DispatcherPriority.Background);
        };

        _canvas.AppIcons = _appIcons;   // 应用榜的图标来源

        _sampler.Snapshot += OnSnapshot;
        _sampler.Start();
        _canvas.ResetTrafficRequested += () => _sampler.ResetTrafficStats();

        _frame.Tick += Frame_Tick;
        _frame.Start();
        _canvas.Dirtied += WakeFrame;

    }

    private void InitClipsAndMediaEvents()
    {
        _clips.ItemsChanged += () => Dispatcher.UIThread.Post(() =>
        {
            var items = _clips.Items;
            _canvas.Clips = items;   // 收起态实时显示剪贴板条数
            if (_clipsBaselineReady && items.Count > 0 && items[0].At > _lastClipCaptureAt)
            {
                _lastClipCaptureAt = items[0].At;
                if (_settings.PetContextReactEnabled)
                    TriggerPetAction(PetActionKind.ClipboardCopy);
            }
            _canvas.MarkDirty();
        });
        // 剪贴板条数变了 → 面板高度重算（高度按条数算，不再恒按 20 条满额）。
        // UpdateExpandHeight 内部有 `if (!_expanded) return`，收起态下不会误触发弹簧。
        _canvas.ClipsCountChanged += () => UpdateExpandHeight();
        _canvas.PageChanged += page =>
        {
            CancelLiveWrites(); UpdateDemand(); UpdateExpandHeight();
            UpdateSetting(s => s.LastPage = page);   // 页签点击也落盘，重启后回到同一页
        };
        // 屏幕页高度依赖 Screens 内容，异步补读后再算一次
        // 点一条剪贴板记录：图片 → 弹出大图预览（可直接看/存文件）；文字 → 写回剪贴板供 ⌘V
        _canvas.ClipPicked += async i =>
        {
            var items = _canvas.Clips;
            if (i < 0 || i >= items.Count) return;
            var item = items[i];
            if (item.Kind == SharedClipKind.Image && item.Image is { } png)
            {
                try
                {
                    var preview = new ImagePreviewWindow(png, item.Preview, _canvas.Palette);
                    preview.Show(this);   // 非模态：用户可留着预览继续操作岛
                }
                catch (Exception ex) { Console.Error.WriteLine($"[clipboard] preview open: {ex.Message}"); }
            }
            else await _clips.PickAsync(this, item);
            SetExpanded(false);
        };
        // 删除单条：复制了密码/敏感信息后立刻清掉（安全刚需）
        _canvas.ClipDeleted += i =>
        {
            var items = _canvas.Clips;
            if (i < 0 || i >= items.Count) return;
            var it = items[i];
            _clips.Remove(it.Text, it.At);
            _canvas.Clips = _clips.Items;
            _canvas.MarkDirty();
            UpdateExpandHeight();
        };
        // 右键菜单动作（第五十九轮）：粘贴 / 只复制 / 标记常驻 / 查看详情 / 删除
        _canvas.ClipMenuAction += async act =>
        {
            var items = _canvas.Clips;
            int i = _canvas.ClipMenuTarget;
            if (i < 0 || i >= items.Count) return;
            var it = items[i];
            switch (act)
            {
                case "paste":
                    // 写回系统剪贴板（用户再 ⌘V 到目标应用）——「粘贴到当前窗口」
                    // 在无焦点浮窗里做不到真粘贴，只能写回剪贴板，这是能做到的最接近语义。
                    await _clips.PickAsync(this, it);
                    SetExpanded(false);
                    break;
                case "copy":
                    await _clips.PickAsync(this, it);
                    break;
                case "pin":
                    _clips.TogglePin(it.Text, it.At);
                    _canvas.Clips = _clips.Items;
                    _canvas.MarkDirty();
                    break;
                case "detail":
                    ShowClipDetail(it);
                    break;
                case "delete":
                    _clips.Remove(it.Text, it.At);
                    _canvas.Clips = _clips.Items;
                    _canvas.MarkDirty();
                    UpdateExpandHeight();
                    break;
            }
        };
        _canvas.ClipCleared += () =>
        {
            _clips.ClearAll();
            _canvas.Clips = _clips.Items;
            _canvas.MarkDirty();
            UpdateExpandHeight();
        };
        _canvas.ClipExportAll += ExportClipsToDownloads;
        _canvas.MediaPrevClicked += () => _media.PreviousTrack();
        _canvas.MediaPlayPauseClicked += () => _media.TogglePlayPause();
        _canvas.MediaNextClicked += () => _media.NextTrack();
        _canvas.MediaSeekRequested += sec => _media.SeekTo(sec);
        _canvas.SettingsRequested += () => OpenSettingsWindow(null);
        _canvas.QuotaSettingsRequested += () => OpenSettingsWindow("ai");
        _canvas.FileRevealRequested += MacFileTray.Reveal;
        _canvas.FileRemoveRequested += path => _fileTray.Remove(path);
        _canvas.FilesClearRequested += () => _fileTray.Clear();
        _fileTray.Changed += () => Dispatcher.UIThread.Post(() =>
        {
            _canvas.StagedFiles = _fileTray.Items;
            UpdateExpandHeight();
            _canvas.MarkDirty();
        });
        _media.Updated += m => Dispatcher.UIThread.Post(() =>
        {
            _canvas.Media = m;
            if (!_expanded && _canvas.View == "media")
            {
                var s = ViewSize("media");
                _bodyW.To(s.W);
            }
            SyncPetCompanionState(updateContext: true);
            _canvas.MarkDirty();
        });
        // 拖拽文件中转：接受外部文件拖入灵动岛（对齐 Windows 版 FileTrayService）
        DragDrop.SetAllowDrop(this, true);
        AddHandler(DragDrop.DropEvent, (_, de) =>
        {
            var files = de.Data.GetFiles();
            if (files is null) return;
            var paths = new List<string>();
            foreach (var f in files)
            {
                string? p = f.Path?.LocalPath;
                if (!string.IsNullOrEmpty(p)) paths.Add(p);
            }
            if (paths.Count > 0) _fileTray.Add(paths);
        });
    }

    private void InitSettingsWeatherClipboard()
    {
        // 天气 UI 轮询计时器 —— **必须在这里创建，不能等到下面天气逻辑那段**。
        // UpdateDemand() 会启停它（时钟视图才轮询），而 UpdateDemand 在 LoadAndApplySettings()
        // 里就会被调用（常驻展开模式 → SetExpanded(true)），那要早于后面的天气代码。
        // 之前它创建在 583 行左右 → 构造期那次 UpdateDemand 必然抛 NullReferenceException，
        // 被 SetExpanded 的 catch 静默吞掉：每次启动都错一次，且 UpdateDemand 后半段
        // （屏幕页 / 自动跟随 / 天气的启停）在构造期全部没执行。Tick 订阅见下方天气逻辑。

        // 海岛假日·自动日夜：到点重算主题，并排程下一次
        _islandSwitchTimer.Tick += (_, _) => { _islandSwitchTimer.Stop(); ApplyTheme(); ScheduleIslandSwitch(); };
        // 读回上次保存的主题
        try
        {
            var saved = _settings.Theme;
            if (!string.IsNullOrEmpty(saved) && (saved == "IslandAuto" || Palette.ByName(saved) is not null
                    || saved is "IslandDay" or "IslandNight")) SetTheme(saved);
        }
        catch { /* 读不到用默认 Dark */ }

        // 收起样式：读回上次选的（dash / combo / clock / pet）。
        try
        {
            var cv = _settings.CompactView;
            _viewPinned = _settings.CompactViewPinned;
            _autoCycle = _settings.AutoCycleViews;
            _canvas.Pet.Style = _settings.PetStyle;
            _canvas.Pet.ColorTheme = _settings.PetColor;
            Console.Error.WriteLine($"[startup] view={cv} pinned={_viewPinned} page={_settings.LastPage} cycle={_autoCycle} pet={_canvas.Pet.Style}");
            if (_settings.LastPage is "monitor" or "quota" or "media" or "clips" or "screens" or "devices") _canvas.Page = _settings.LastPage;
            if (cv is "dash" or "combo" or "clock" or "ai" or "media" or "pet") SetView(cv);
        }
        catch { /* 读不到用默认 */ }

        // 其余设置项（置顶 / 穿透 / 展开方式 / 收起样式）
        LoadAndApplySettings();

        // macOS 启动时后台预读一次 LunarSettings，以便已开启「自动亮度·跟随内建屏」的外接屏在收起态也能继续跟随
        if (OperatingSystem.IsMacOS())
        {
            RunBg(() =>
            {
                var ls = LunarSettings.Read();
                SyncSettingsToKernel(ls);
                Dispatcher.UIThread.Post(() =>
                {
                    _canvas.ScreenSettings = ls;
                    UpdateDemand();
                });
            });
        }

        // 天气：Open-Meteo（30 分钟刷新，内部缓存节流；不再周期性重读磁盘覆盖内存防抖中的设置改动）
        _weather.Settings = _settings;
        _canvas.Weather = _weather.Get();   // 立即拉一次（内部后台线程）
        _weatherTimer.Tick += (_, _) =>
        {
            try
            {
                _canvas.Weather = _weather.Get();
            }
            catch (Exception ex) { Console.Error.WriteLine($"[weather] refresh: {ex.Message}"); }
        };
        _weatherTimer.Start();

        // 天气 UI 轮询（30 秒）：首次拉取是异步的，_weather.Get() 立刻返回 null，
        // 不轮询的话时钟胶囊要等满 5 分钟才显示天气。
        // 天气 UI 轮询：首次拉取是异步的（IP 定位 + 天气查询两次请求），_weather.Get() 立刻返回 null，
        // 不轮询的话时钟胶囊要等满 5 分钟才显示天气。
        // 开头 40 秒内每 4 秒查一次（尽快显示），之后每 30 秒一次。
        int weatherPolls = 0;
        // 计时器本身已在上方 _screensTimer 旁边创建（UpdateDemand 需要它早于 LoadAndApplySettings 存在）；
        // 这里只订阅 Tick。开头 40 秒内每 4 秒查一次（尽快显示），之后每 30 秒一次。
        _weatherUiTimer.Tick += (_, _) =>
        {
            var info = _weather.Get();
            if (info is null)
            {
                if (++weatherPolls >= 10) _weatherUiTimer.Interval = TimeSpan.FromSeconds(30);   // 10 次后放慢
                return;
            }
            bool changed = _canvas.Weather is null;
            _canvas.Weather = info;   // setter 自动标脏
            _weatherUiTimer.Interval = TimeSpan.FromSeconds(30);
            // 天气内容变了 → 胶囊宽度要跟着变（时间 + 日期 + 天气，实测宽度）
            if (changed && !_expanded && _canvas.View == "clock")
            {
                var s = ViewSize("clock");
                _bodyW.To(s.W);
            }
        };
        // 启停由 UpdateDemand 统一管（只在时钟视图时轮询天气）

        // 剪贴板历史（跨平台轮询，1.5s；内容变化时刷新面板）
        // 先按保留策略读回历史（保留 N 天时才有档），再开始轮询。
        try
        {
            _clips.SetRetention(_clipRetention);
            _clips.Load(_clipRetention);
            _clips.ApplyRetention(_clipRetention);
            _canvas.Clips = _clips.Items;
            _lastClipCaptureAt = _clips.Items.Count > 0 ? _clips.Items[0].At : DateTime.MinValue;
            _clipsBaselineReady = true;
        }
        catch (Exception ex) { Console.Error.WriteLine($"[clipboard] restore: {ex.Message}"); }
        _clips.Start(this);
        _clipsTimer.Tick += (_, _) =>
        {
            if (_expanded && _canvas.Page == "clips")
            {
                _canvas.Clips = _clips.Items;
                _canvas.MarkDirty();
            }
        };
        // 保留期清理 + 落盘（每 60 秒一次）：统一由 ClipHistoryStore._saveGate 串行执行并读取最新保留策略，杜绝新旧快照竞态回滚。
        var clipSaveTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(60) };
        clipSaveTimer.Tick += (_, _) =>
        {
            if (ClipboardHistory.RetentionDays(_clipRetention) <= 0) return;
            RunBg(() =>
            {
                if (ClipboardHistory.RetentionDays(_clips.Retention) <= 0) return;
                _clips.ApplyRetention();
                _clips.Save();
            });
        };
        clipSaveTimer.Start();
        _clipSaveTimer = clipSaveTimer;
        // 启停由 UpdateDemand 统一管（只在剪贴板页可见时刷新列表）

        UpdateDemand();   // 初始化各采集器的启停状态
        SetupTray();
    }

    /// <summary>主屏顶部中央（Position 是物理像素，Screen.Bounds 是逻辑像素，两者比例由系统处理）。</summary>
    /// <summary>画布宽度变了 → 调整窗口尺寸（透明窗口，只影响居中和热区计算）。</summary>
    /// <summary>
    /// 后台任务的安全包装：异常捕获并记日志，不让未观察的 Task 异常炸掉进程。
    /// 之前 12 处 Task.Run 全裸奔——DDC 子进程失败 / plist 读写异常时进程直接消失，
    /// 用户只看到"应用没了"，现场只在日志里。
    /// </summary>
    private static void RunBg(Action act, [System.Runtime.CompilerServices.CallerMemberName] string from = "")
        => System.Threading.Tasks.Task.Run(() =>
        {
            try { act(); }
            catch (Exception ex) { Console.Error.WriteLine($"[bg:{from}] {ex.GetType().Name}: {ex.Message}"); }
        });


    private void UpdateDemand()
    {
        bool expanded = _expanded;
        string page = _canvas.Page;
        string view = _canvas.View;

        var d = expanded && page == "monitor"
            ? Island.Core.Monitoring.SamplerDemand.MonitorPage
            : expanded
            ? Island.Core.Monitoring.SamplerDemand.None
            // 信息胶囊（combo）和仪表盘（dash）都画 GPU → 需要 GPU 采样（ioreg 子进程，只在该视图时开）
            : view == "combo"
            ? Island.Core.Monitoring.SamplerDemand.Combo
            : view == "dash"
            ? Island.Core.Monitoring.SamplerDemand.Dash
            // 时钟胶囊仅需电池环；小形象仅需低频温度（高温流汗）；媒体与 AI 额度胶囊零硬件采样
            : view == "clock"
            ? Island.Core.Monitoring.SamplerDemand.Battery
            : view == "pet"
            ? Island.Core.Monitoring.SamplerDemand.Temperatures
            : Island.Core.Monitoring.SamplerDemand.None;
        // MCP 是独立消费者：即使用户停留在媒体/AI 页，也要继续采集硬件快照；
        // 否则 None 会让 MacSampler 完全不发 Snapshot，MCP 只能返回旧数据。
        if (_settings.McpEnabled)
            d |= Island.Core.Monitoring.SamplerDemand.Combo;
        _sampler.SetDemand(d);

        // 应用榜图标：监控页可见时后台取一次（app-icon 探针）。
        // 取图标要起子进程（~100ms），绝不能在 UI 线程同步等——放线程池，结果下一帧生效。
        if (expanded && page == "monitor")
        {
            if (_appIconTimer is null)
            {
                _appIconTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(2) };
                // 只在创建时订阅一次；重复进入监控页不能累积 Tick 处理器。
                _appIconTimer.Tick += (_, _) => FlushAppIcons();
            }
            _appIconTimer.Start();
            FlushAppIcons();
        }
        else _appIconTimer?.Stop();

        // 设备电量：设备页可见 5s；收起态 dash/combo 30s；开启低电告警或电量历史时在 clock/pet/ai/media 下保持 60s 低频后台巡检
        bool onDevicesPage = expanded && page == "devices";
        bool inCompactDash = !expanded && view is "dash" or "combo";
        bool wantBgAlertsOrHistory = _settings.BatteryAlertEnabled || _settings.BatteryHistoryEnabled;
        if (onDevicesPage || inCompactDash || wantBgAlertsOrHistory)
            RefreshDevices(onDevicesPage, inCompactDash ? 30 : 60);
        else
            _deviceTimer?.Stop();

        // 剪贴板：**全程监听**。之前只在 clips 页 / dash 视图可见时轮询——
        // 结果在 clock/pet/combo 视图下复制的东西全部丢失（历史不完整，等切回来只剩最后一条）。
        // 轮询本身极便宜（1.5s 一次 GetTextAsync，无子进程），不值得为省它丢数据。
        _clips.Enabled = true;
        _clipsTimer.IsEnabled = expanded && page == "clips";
        { _canvas.Clips = _clips.Items; _canvas.MarkDirty(); }

        // 屏幕页：只在可见时刷 DDC（每次要起 3-4 个子进程读 DDC，很贵）
        _screensTimer.IsEnabled = expanded && page == "screens";
        if (expanded && page == "screens") RefreshScreens();

        // 自动跟随引擎：仅当至少有一块外接屏开启「跟随内建屏」时运行（未开启时在屏幕页也零后台开销）
        bool anyFollow = _canvas.ScreenSettings.Any(s => s.FollowBuiltin);
        if (OperatingSystem.IsMacOS() && anyFollow) _autoFollow?.Start();
        else _autoFollow?.Stop();

        // 天气轮询：只在时钟视图时跑
        _weatherUiTimer.IsEnabled = !expanded && view == "clock";

        // 媒体控制与律动频谱：展开媒体页、收起媒体胶囊，或宠物开启情境联动且（胶囊宠物/宠物子视图/桌面独立宠）可见时按需启用
        // 仅宠物联动需要或暂停态自动退避至 4.5s 轮询，降低 osascript 子进程频率
        bool mediaViewActive = (expanded && page == "media") || (!expanded && view == "media");
        bool petMediaWanted = _settings.PetContextReactEnabled
            && (_petDetached || (!expanded && view == "pet") || (expanded && page == "monitor" && _canvas.IsPetSubViewOpen));
        _media.SetWanted(mediaViewActive || petMediaWanted, activeView: mediaViewActive);

        // AI 额度与统计（严格按需省电模式）：仅当展开「额度」页或收起态查看 ai 胶囊时激活
        _aiQuota.SetActive((expanded && page == "quota") || (!expanded && view == "ai"));
    }

    private void InitMacAiQuota()
    {
        var cols = QuotaColumnConfig.ParseList(_settings.AiQuotaColumnsJson);
        if (cols.Count == 0)
        {
            cols = AiQuotaEngine.DetectDefaultColumns();
            _settings.AiQuotaColumnsJson = QuotaColumnConfig.SerializeList(cols);
        }
        _aiQuota.SetSeverityThresholds(_settings.QuotaWarningPercent, _settings.QuotaCriticalPercent);
        _aiQuota.Configure(cols, _settings.AiQuotaCustomPricesJson);
        _aiQuota.Updated += snaps => Dispatcher.UIThread.Post(() =>
        {
            _canvas.AiQuotaSnapshots = snaps;
            CheckAiQuotaAlerts(snaps);
            if (!_expanded && _canvas.View == "ai") RefreshCollapsedWidth();
        });
        _canvas.QuotaRefreshRequested += () => _ = _aiQuota.RefreshAsync(manual: true);
        SyncMacAiQuotaDisplay();
        _canvas.AiQuotaSnapshots = _aiQuota.GetSnapshots();
    }

    private void ApplyMacAiQuotaConfig()
    {
        _aiQuota.SetSeverityThresholds(_settings.QuotaWarningPercent, _settings.QuotaCriticalPercent);
        var cols = QuotaColumnConfig.ParseList(_settings.AiQuotaColumnsJson);
        _aiQuota.Configure(cols, _settings.AiQuotaCustomPricesJson);
        SyncMacAiQuotaDisplay();
        if (_aiQuota.IsActive)
            _ = _aiQuota.RefreshAsync(manual: true);
        else
            _canvas.AiQuotaSnapshots = _aiQuota.GetSnapshots();
    }

    private void SyncMacAiQuotaDisplay()
    {
        _canvas.AiShowRemaining = _settings.AiQuotaShowRemaining;
        _canvas.AiNestedRings = _settings.AiQuotaNestedRings;
        _canvas.AiRingLetters = _settings.AiQuotaRingLetters;
        _canvas.AiQuotaWarningPercent = _settings.QuotaWarningPercent;
        _canvas.AiQuotaCriticalPercent = _settings.QuotaCriticalPercent;
        if (!_expanded && _canvas.View == "ai") RefreshCollapsedWidth();
    }

    private void CheckAiQuotaAlerts(IReadOnlyList<QuotaColumnSnapshot> snaps)
    {
        int warn = _settings.QuotaWarningPercent;
        int crit = _settings.QuotaCriticalPercent;
        int rearm = Math.Max(0, crit - 5);

        foreach (var snap in snaps)
        {
            foreach (var w in snap.Windows)
            {
                double? used = w.ComputeUsedPercent(snap.Config.TargetAmount);
                if (used is not { } u) continue;
                string key = $"{snap.Config.Id}:{w.Key}";
                var sev = w.ComputeSeverity(snap.Config.TargetAmount, warn, crit);
                if (sev == QuotaSeverity.Critical)
                {
                    if (_quotaCriticalAlerted.Add(key) && !_expanded && !IsImeToastSuppressed())
                    {
                        string toolName = I18n.TryUi(snap.Config.EffectiveName);
                        ShowTransientToast(new TransientToastEvent(
                            Badge: $"{Math.Round(u)}%",
                            Label: $"{toolName} · {I18n.T(w.Title)}",
                            Highlight: true,
                            IsCritical: true), durationMs: 3500);
                    }
                }
                else if (u < rearm)
                {
                    _quotaCriticalAlerted.Remove(key);
                }
            }
        }
    }

    private void OnSnapshot(MonitorSnapshot s)
        => Dispatcher.UIThread.Post(() =>
        {
            if (!_canvas.MonitorPaused)
                _canvas.Snapshot = s;   // setter 自动标脏
            // 告警判定放在下面那个早退 return 之前：否则非 dash/combo 视图或展开态下永远判定不到
            CheckAlerts(s);
            MaybePersistMcpState(s, force: false);
            SyncPetCompanionState(updateContext: true);
            // 宽度实测的视图（dash / combo）：内容随数据变（网速位数、温度有无、表盘有无），
            // 胶囊宽度必须跟着变。之前只在切视图/悬停/展开时设宽度，**新数据到了不重量**——
            // 启动瞬间 Snapshot 还是 null，combo 被量成 192（只有时间+网速），数据到了内容变多，
            // 窗口却还是 192 → 整个右半截画到胶囊外面（2026-11-24 用户截图）。
            // 天气那条路径早就处理了同样的问题（见 _weather_Tick），这里补上监控数据这条。
            if (_expanded || _canvas.View is not ("dash" or "combo")) return;
            double want = ViewSize(_canvas.View).W;
            double cur = _bodyW.Target;
            // 容差 1.5px：避免数据小幅抖动让胶囊不停微动
            if (Math.Abs(want - cur) > 1.5) { _bodyW.To(want + (_hoverGrow ? HoverGrowW : 0)); }
        });

    private DateTime _lastFrame = DateTime.UtcNow;

    /// <summary>
    /// 帧循环：脏标记驱动。只有弹簧在动、面板展开着且有内容变化、或有人显式标脏时才重绘。
    /// 之前每帧无条件 InvalidateVisual：静止的时钟视图也每 100ms 全量重排 50 段文本，
    /// 展开态更是每 16ms 重排 125 段——这是卡顿的主因。
    /// </summary>
    /// <summary>立即把处于低频/待机档位的帧循环唤醒到 120Hz，消除 250ms 首次交互延迟。</summary>
    private void WakeFrame()
    {
        if (_frameTier < 3)
        {
            _frameTier = 3;
            _frame.Interval = TimeSpan.FromMilliseconds(8);
            if (!_frame.IsEnabled) _frame.Start();
            _lastFrame = DateTime.UtcNow;
        }
    }

    private void Frame_Tick(object? sender, EventArgs e)
    {
        var now = DateTime.UtcNow;
        double dt = Math.Clamp((now - _lastFrame).TotalSeconds, 1.0 / 240, 0.1);   // 真实 dt，不写死 1/60
        _lastFrame = now;
        bool wasSpringMoving = !_bodyW.AtRest || !_bodyH.AtRest;
        _bodyW.Step(dt); _bodyH.Step(dt);

        // 窗口尺寸一次到位：扩张时直接按 max(当前, 目标) + 过冲余量 合并单次 setFrame，
        // 彻底消除展开/切换动画期间每 8ms 调 2–4 次 AppKit setFrame 引起的合成卡顿与底边闪跳。
        {
            bool resized = false;
            double overlayExtraH = _canvas.CollapsedOverlayExtraHeight;
            double overlayMinW = _canvas.CollapsedOverlayMinWidth;
            double wantW = Math.Clamp(Math.Max(Math.Max(_bodyW.Value, _bodyW.Target) + 40, overlayMinW), 240, WinWMax);
            double curNeedW = Math.Clamp(Math.Max(_bodyW.Value + 24, overlayMinW), 240, WinWMax);
            if (wantW > WinW)
            {
                WinW = wantW;
                resized = true;
            }
            else if (curNeedW < WinW - 24 && !_expanded && _bodyW.AtRest && _bodyH.AtRest)
            {
                WinW = curNeedW;
                resized = true;
            }

            double wantH = Math.Clamp(Math.Max(_bodyH.Value, _bodyH.Target) + 32 + overlayExtraH, 56, WinHMax);
            double curNeedH = Math.Clamp(_bodyH.Value + 16 + overlayExtraH, 56, WinHMax);
            if (wantH > WinH)
            {
                WinH = wantH;
                resized = true;
            }
            else if (WinH - curNeedH > 40 && curNeedH >= 600 && _bodyH.AtRest)
            {
                WinH = Math.Max(600, curNeedH);
                resized = true;
            }
            else if (WinH - curNeedH > 40 && !_expanded && _bodyW.AtRest && _bodyH.AtRest)
            {
                WinH = curNeedH;
                resized = true;
            }

            bool springSizeMoving = wasSpringMoving || !_bodyW.AtRest || !_bodyH.AtRest;
            if (resized)
            {
                ResizeCanvas();
                if (!_dockMoving) PositionTopCenter(_bodyW.Value, _bodyH.Value);
            }
            else if (!_dockMoving && springSizeMoving && _settings.Edge != "top")
            {
                // 底边 / 左边 / 右边 / 自由悬浮展开或收起时，按实时弹簧尺寸同步锚点，防止面板伸出屏幕边缘外
                PositionTopCenter(_bodyW.Value, _bodyH.Value);
            }
        }

        long tickMs = Environment.TickCount64;
        // 插件徽章仅在展开态顶栏绘制，收起态无需周期性扫描磁盘目录
        if (_expanded && tickMs - _lastPluginPollMs >= 10000 && System.Threading.Interlocked.CompareExchange(ref _pluginPolling, 1, 0) == 0)
        {
            _lastPluginPollMs = tickMs;
            RunBg(() =>
            {
                try
                {
                    string pDir = Island.Core.Monitoring.JsonPluginEngine.DefaultPluginsDirectory();
                    var cards = Directory.Exists(pDir)
                        ? Island.Core.Monitoring.JsonPluginEngine.LoadAll(pDir)
                        : Array.Empty<Island.Core.Monitoring.ResolvedPluginCard>();
                    Dispatcher.UIThread.Post(() =>
                    {
                        bool had = _canvas.PluginCards is { Count: > 0 };
                        bool has = cards.Count > 0;
                        _canvas.PluginCards = cards;
                        if (had || has) _canvas.MarkDirty();
                    });
                }
                finally { System.Threading.Volatile.Write(ref _pluginPolling, 0); }
            });
        }
        bool glassMoving = _canvas.StepGlassAnimations(dt);
        bool springMoving = !_bodyW.AtRest || !_bodyH.AtRest || glassMoving;
        bool pet = !_expanded && _canvas.View == "pet";
        bool petSubView = _expanded && _canvas.Page == "monitor" && _canvas.IsPetSubViewOpen;
        bool petVisible = pet || petSubView;
        if (petVisible || _petBubbleWasActive)
        {
            _canvas.PetBubbleSuppressed = IsImeToastSuppressed();
            var ps = _petEngine.GetSnapshot(_settings.PetBubbleEnabled, _settings.PetAccessory);
            _canvas.PetState = ps;
            if (ps.Bubble.Active != _petBubbleWasActive)
            {
                _petBubbleWasActive = ps.Bubble.Active;
                _canvas.MarkDirty();
            }
        }
        bool petActive = petVisible && _canvas.Pet.IsActiveAnimation(
            petSubView ? _canvas.PetSubViewLookPoint : _canvas.LookPoint,
            petSubView ? _canvas.PetStageHover : _canvas.PointerNear);
        bool mediaLive = ((_expanded && _canvas.Page == "media") || (!_expanded && _canvas.View == "media"))
                         && _canvas.Media.IsPlaying;
        if (mediaLive)
        {
            _media.CopyBars(_audioBars);
            _canvas.AudioBars = _audioBars;
            _canvas.MarkDirty();
        }
        // 帧节奏统一复用 IslandScheduling.FrameIntervalMs（弹簧运动保留 8ms / 120Hz ProMotion）
        bool busy = springMoving || petVisible || mediaLive || _canvas.Dirty;
        int targetMs = springMoving
            ? 8
            : IslandScheduling.FrameIntervalMs(
                busy: false,
                mediaFrames: mediaLive,
                petFrames: petVisible,
                petActive: petActive,
                expanded: _expanded,
                compactView: _canvas.View);
        if (targetMs != _frameTier)
        {
            _frameTier = targetMs;
            _frame.Interval = TimeSpan.FromMilliseconds(targetMs);
        }
        _canvas.BodyRect = IslandCanvas.SafeRect((WinW - _bodyW.Value) / 2, 0, _bodyW.Value, _bodyH.Value);
        if (busy) { _canvas.Dirty = false; _canvas.InvalidateVisual(); }
    }

    private (double W, double H) ViewSize(string view)
    {
        var size = ViewSizeRaw(view);
        // 胶囊不能比画布宽，否则两端被裁。撞到上限说明某个视图的内容超预期——记日志别静默。
        // 画布不够就加宽（而不是夹住）——夹住会把内容裁掉，那正是要避免的。
        // 超出绝对上限才夹（说明某处算错了，宁可裁也不能让窗口超出屏幕）。
        if (size.W > WinW - 8)
        {
            double want = Math.Min(size.W + 8, WinWMax);
            if (want > WinW) { WinW = want; ResizeCanvas(); PositionTopCenter(); }
            if (size.W > WinWMax - 8)
            {
                Console.Error.WriteLine($"[layout] 视图 {view} 需要宽 {size.W:F0}，超过绝对上限 {WinWMax}，已夹住");
                size = (WinWMax - 8, size.H);
            }
        }
        return size;
    }

    private static double CompactViewHeight(string view) => view switch
    {
        "clock" => 46,
        "ai" => 44,
        "media" => 40,
        "pet" => 32,
        "combo" => 38,
        _ => 46,
    };

    private (double W, double H) ViewSizeRaw(string view)
    {
        // 第五十七轮：左右装饰带已移除，胶囊宽度 = 内容实测宽度（不再有额外装饰宽度）
        // 倒计时按需附加宽度：Idle 时严格返回 0，Running / Paused 时平滑并入胶囊右侧。
        double h = CompactViewHeight(view);
        double cdW = _canvas.MeasureCountdownBadgeWidth();
        double baseW = view switch
        {
            // 时钟胶囊：时间 + 日期 + 天气。宽度按实际内容实测，避免固定宽度留大片空白
            // 第五十八轮压缩：combo 高度 44→38（内容实测：22px 环 + 17px 数字，38px 已够用）
            "clock" => _canvas.MeasureClockWidth(),
            "ai" => _canvas.MeasureAiQuotaWidth(),
            "media" => _canvas.MeasureMediaWidth(),
            "pet" => 82,
            // 信息胶囊：时间 + 4 个表盘 + 3 个温度 + 网速。宽度实测（原来固定 440，加了读数会溢出）
            "combo" => _canvas.MeasureComboWidth(),
            _ => _canvas.MeasureDashWidth(),   // dash：核心柱 + 温度 + 占用 + 电池 + 网速（实测宽度）
        };
        return (baseW + cdW, h);
    }

    /// <summary>装饰开关切换后重测收起态宽度（装饰带改变胶囊总宽）。</summary>
    public void SetView(string view)
    {
        string effective = DesktopPetPolicy.ResolveEffectiveCompactView(view, _lastNonPetCompactView, _petDetached);
        if (!string.Equals(effective, "pet", StringComparison.OrdinalIgnoreCase))
            _lastNonPetCompactView = effective;
        _canvas.View = effective;
        if (!_expanded)
        {
            var s = ViewSize(effective);
            _bodyW.To(s.W + (_hoverGrow ? HoverGrowW : 0), null, SpringHoverRatio); 
            _bodyH.To(s.H + (_hoverGrow ? HoverGrowH : 0), null, SpringHoverRatio);
        }
        _canvas.MarkDirty();
        StartPetCycle();
        UpdateDemand();   // 视图变了 → 天气轮询等采集需求要跟着变
    }

    /// <summary>按名称切主题（托盘菜单）。</summary>
    /// <summary>当前主题名（"IslandAuto" = 海岛假日按本地时间日夜自动切换）。</summary>
    private string _themeName = "Dark";

    // ---------- 设置（Mac 端落地：Settings 类里已有、但 Mac 版此前没实现的那些项） ----------
    /// <summary>展开方式：hover=悬停展开 / always=常驻展开 / never=只能点开。</summary>
    private string _expandMode = "hover";
    /// <summary>常驻置顶。</summary>
    private bool _alwaysOnTop = true;
    /// <summary>鼠标穿透（点击穿过面板，只能用快捷键展开）。</summary>
    private bool _clickThrough = false;
    /// <summary>全屏时自动隐藏。</summary>
    private bool _hideFullscreen = true;
    private bool _hideInScreenshots = false;

    private readonly HotKeyClient _hotKeys = new(action => Dispatcher.UIThread.Post(action));

    /// <summary>
    /// 注册全局快捷键（对齐 BrimDeck 的「展开或隐藏面板 / 切换收起样式 / 打开指定页面」）。
    /// 默认：⌘⌥M 展开或隐藏、⌘⌥D 切换收起样式、⌘⌥S 依次切换展开页。
    /// 快捷键被别的应用占用时如实提示到日志，不静默失败。
    /// </summary>
    private void SetupGlobalHotKeys()
    {
        var bindings = new List<(char Key, bool Cmd, bool Shift, bool Alt, Action Act)>();
        void Add(char key, Action act, string desc)
        {
            bindings.Add((key, true, false, true, act));
            Console.Error.WriteLine($"[hotkey] ⌘⌥{key} → {desc}");
        }
        Add('M', () => SetExpanded(!_expanded), "展开/隐藏面板");
        Add('D', () =>
        {
            // 收起样式轮换：时钟 → 信息胶囊 → 仪表盘 → AI 额度 → 媒体律动 → 小形象（桌面分离期自动跳过 pet）
            UserPickedView(NextCompactView(_canvas.View, 1));
        }, "切换收起样式");
        Add('S', () =>
        {
            // 展开页轮换：监控 → AI 额度 → 媒体 → 剪贴板 → 屏幕 → 设备
            var pages = new[] { "monitor", "quota", "media", "clips", "screens", "devices" };
            int i = Array.IndexOf(pages, _canvas.Page);
            UserPickedPage(pages[(i + 1) % pages.Length]);
        }, "切换展开页");

        // 交给 Swift 探针注册（Carbon ABI 在 C# 里极易踩坑，见 HotKeyClient 的说明）
        _hotKeys.Start(Path.Combine(AppContext.BaseDirectory, "island-hotkey"), bindings);

        // 注册失败要**让用户看见**（不只写日志）：3 秒后查一次，失败就发系统通知。
        // 常见原因是组合被别的应用占用（如 ⌘⌥D 与某些词典软件冲突）。
        Dispatcher.UIThread.Post(async () =>
        {
            await System.Threading.Tasks.Task.Delay(3000);
            var err = _hotKeys.LastError;
            if (err.Length > 0)
            {
                Console.Error.WriteLine($"[hotkey] 用户可见提示: {err}");
            try
            {
                using var cts = new System.Threading.CancellationTokenSource(TimeSpan.FromSeconds(3));
                var psi = new System.Diagnostics.ProcessStartInfo("osascript")
                {
                    UseShellExecute = false, CreateNoWindow = true,
                    RedirectStandardOutput = true, RedirectStandardError = true,
                };
                psi.ArgumentList.Add("-e");
                psi.ArgumentList.Add("on run argv\ndisplay notification (item 1 of argv) with title \"BrimPod\"\nend run");
                psi.ArgumentList.Add(err);
                using var proc = System.Diagnostics.Process.Start(psi);
                if (proc is not null)
                {
                    var outTask = proc.StandardOutput.ReadToEndAsync();
                    var errTask = proc.StandardError.ReadToEndAsync();
                    try
                    {
                        await proc.WaitForExitAsync(cts.Token);
                        await System.Threading.Tasks.Task.WhenAll(outTask, errTask);
                    }
                    catch (OperationCanceledException)
                    {
                        try { proc.Kill(true); } catch { }
                    }
                }
            }
            catch { /* 通知失败不影响运行 */ }
            }
        }, DispatcherPriority.Background);
    }

    /// <summary>读取设置并应用（启动时 + 设置变更时）。</summary>
    private void LoadAndApplySettings()
    {
        try
        {
            var st = _settings;
            Island.Core.Monitoring.I18n.SetLanguage(st.Language);
            _expandMode = st.ExpandMode;
            _alwaysOnTop = st.AlwaysOnTop;
            _clickThrough = st.ClickThrough;
            _hideFullscreen = st.HideFullscreen;
            _hideInScreenshots = st.HideInScreenshots;
            _canvas.Edge = st.Edge;
            _canvas.DecorNotch = st.DecorNotch;
            _canvas.DecorLetters = st.DecorLetters;
            _canvas.ComboNumericHero = st.ComboNumericHero;
            _canvas.GlassReflection = st.GlassReflection;
            _clipRetention = st.ClipboardRetention;
            _canvas.Pet.Style = st.PetStyle;
            _canvas.Pet.ColorTheme = st.PetColor;
            _canvas.ConfiguredPetAccessory = st.PetAccessory;
            _petDetached = st.PetDetached;
            _canvas.PetDetached = st.PetDetached;
            _autoCycle = st.AutoCycleViews;
            _petHoverOnly = st.PetHoverOnly;
            _petPhaseSec = Math.Clamp(st.PetPhaseSeconds, 3, 300);
            _infoPhaseSec = Math.Clamp(st.InfoPhaseSeconds, 3, 300);
            _canvas.PeripheralLowBatteryPercent = st.PeripheralLowBatteryPercent;
            _countdown.SetLastPresetMinutes(st.LastTimerMinutes);
            _canvas.Countdown = _countdown.GetSnapshot();
            _imeWatcher.SetEnabled(st.ImeToastEnabled);
            _aiQuota.SetSeverityThresholds(st.QuotaWarningPercent, st.QuotaCriticalPercent);
            SyncMacAiQuotaDisplay();
            SyncPetCompanionState(updateContext: true);
            if (_petDetached)
            {
                _canvas.View = DesktopPetPolicy.ResolveEffectiveCompactView(_canvas.View, _lastNonPetCompactView, petDetached: true);
                _cycleTimer.Stop();
            }
            else if (_petHoverOnly)
            {
                _canvas.View = "pet";
                _cycleTimer.Stop();
            }
            ApplyAlwaysOnTop();
            ApplyClickThrough();
            if (_settings.PetDetached)
                SetPetDetached(true);
            ApplyExpandMode();
        }
        catch (Exception ex) { Console.Error.WriteLine($"[settings] load: {ex.GetType().Name}: {ex.Message}"); }
    }

    /// <summary>改一项设置并防抖落盘（统一操作实例 _settings，避免并发读旧盘覆盖内存新值）。</summary>
    private void UpdateSetting(Action<Island.App.Services.Settings> mutate)
    {
        try
        {
            mutate(_settings);
            _settings.RequestSave();
        }
        catch (Exception ex) { Console.Error.WriteLine($"[settings] save: {ex.GetType().Name}: {ex.Message}"); }
    }

    /// <summary>
    /// 导出全部剪贴板记录到 ~/Downloads/剪贴板导出-yyyyMMdd-HHmmss/：
    /// 图片存 .png，文字按类型存 .txt（链接 .url 风格的纯文本）。文件名带序号+时间，避免覆盖。
    /// 纯本地写盘，不联网；导出后只提示，不自动清历史。
    /// </summary>
    private void ExportClipsToDownloads()
    {
        var items = _canvas.Clips.ToList();
        if (items.Count == 0) return;
        RunBg(() =>
        {
            string dir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                "Downloads", $"BrimPod-Clips-{DateTime.Now:yyyyMMdd-HHmmss}");
            Directory.CreateDirectory(dir);
            int img = 0, txt = 0;
            for (int i = 0; i < items.Count; i++)
            {
                var c = items[i];
                string stamp = c.At.ToString("HHmmss");
                if (c.Kind == SharedClipKind.Image && c.Image is { } png)
                {
                    File.WriteAllBytes(Path.Combine(dir, $"{i + 1:00}-{stamp}-image.png"), png);
                    img++;
                }
                else if (!string.IsNullOrEmpty(c.Text))
                {
                    string safe = string.Concat(c.Preview.Where(ch => !Path.GetInvalidFileNameChars().Contains(ch)));
                    if (safe.Length > 24) safe = safe[..24];
                    File.WriteAllText(Path.Combine(dir, $"{i + 1:00}-{stamp}-{safe}.txt"), c.Text);
                    txt++;
                }
            }
            Console.Error.WriteLine($"[clipboard] exported {items.Count} items ({txt} txt / {img} png) → {dir}");
            if (OperatingSystem.IsMacOS())
            {
                try { using var _ = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("open") { UseShellExecute = false, CreateNoWindow = true, ArgumentList = { dir } }); }
                catch { /* Finder 打不开不影响已导出的文件 */ }
            }
        });
    }


    private void ApplyAlwaysOnTop()
    {
        Topmost = _alwaysOnTop;
        _desktopPetWindow?.ApplyAppearance(
            _settings.DesktopPetSize,
            _settings.DesktopPetStroll,
            _settings.DesktopPetAlwaysOnTop,
            _hideFullscreen,
            _hideInScreenshots);
        if (!OperatingSystem.IsMacOS()) return;
        try
        {
            if (TryGetNativeWindowHandle(this, out var h))
            {
                if (_alwaysOnTop)
                {
                    ulong behavior = _hideFullscreen
                        ? MacInterop.CollectionHideInFullscreen
                        : MacInterop.CollectionAlwaysOnTop;
                    MacInterop.SetWindowLevel(h, MacInterop.NsStatusWindowLevel, behavior);
                    Console.Error.WriteLine($"[mac] window level -> statusBar(25), hideFullscreen={_hideFullscreen}");
                }
                else
                {
                    MacInterop.SetWindowLevel(h, MacInterop.NsNormalWindowLevel, 0);
                    Console.Error.WriteLine("[mac] window level -> normal(0)");
                }
                MacInterop.SetWindowSharingType(h, _hideInScreenshots);
            }
        }
        catch (Exception ex) { Console.Error.WriteLine($"[mac] alwaysOnTop: {ex.Message}"); }
    }

    /// <summary>打开剪贴板条目的详情窗口（右键菜单「查看详情」）。</summary>
    private void ShowClipDetail(SharedClipItem item)
    {
        try
        {
            var w = new ClipDetailWindow(item, _canvas.Palette);
            w.Show(this);   // 非模态：用户可留着详情继续操作岛
        }
        catch (Exception ex) { Console.Error.WriteLine($"[clipboard] detail open: {ex.Message}"); }
    }

    /// <summary>
    /// 鼠标穿透：Avalonia 没有内建，要操作底层 NSWindow 的 ignoresMouseEvents。
    /// 句柄从 TopLevel 的原生句柄取；拿不到就静默跳过（不崩）。
    /// </summary>
    private void ApplyClickThrough()
    {
        try
        {
            if (TryGetNativeWindowHandle(this, out var h))
                MacInterop.SetIgnoresMouseEvents(h, _clickThrough && !_expanded);
        }
        catch (Exception ex) { Console.Error.WriteLine($"[mac] click-through: {ex.GetType().Name}: {ex.Message}"); }
    }

    /// <summary>取窗口的原生句柄（Avalonia 11：TopLevel.TryGetFeature&lt;INativeControlHandle&gt;）。</summary>
    private static bool TryGetNativeWindowHandle(TopLevel top, out IntPtr handle)
    {
        handle = IntPtr.Zero;
        try
        {
            // Avalonia 11 公开 API：TopLevel.TryGetPlatformHandle() → IPlatformHandle
            var ph = top.TryGetPlatformHandle();
            handle = ph?.Handle ?? IntPtr.Zero;
            return handle != IntPtr.Zero;
        }
        catch { return false; }
    }

    /// <summary>展开方式：always=一直展开；never=只允许点开（悬停不展开）；hover=悬停展开。</summary>
    private void ApplyExpandMode()
    {
        if (_expandMode == "always")
        {
            SetExpanded(true);
        }
        else if (_expandMode == "never")
        {
            _hoverOpen = false;
            _hoverTimer.Stop();
            if (!_expanded) SetExpanded(false);
        }
    }
    private readonly DispatcherTimer _islandSwitchTimer;

    public void SetTheme(string name)
    {
        _themeName = name;
        ApplyTheme();
        _islandSwitchTimer.Stop();
        if (name == "IslandAuto") ScheduleIslandSwitch();
        UpdateSetting(s => s.Theme = name);
        _settingsWin?.RebuildUi(_canvas.Palette);
    }

    private void ApplyTheme()
    {
        _canvas.Palette = _themeName switch
        {
            "IslandAuto" => Palette.IslandAt(DateTime.Now),
            "IslandDay" => Palette.IslandDay,
            "IslandNight" => Palette.IslandNight,
            var n => Palette.ByName(n) ?? Palette.Dark,
        };
        _canvas.MarkDirty();
        SyncDesktopPetState();
    }

    /// <summary>海岛自动模式：定时器对齐到下一次日出/日落边界；最长 10 分钟醒一次以应对睡眠/改时钟。</summary>
    private void ScheduleIslandSwitch()
    {
        var next = Palette.NextIslandSwitch(DateTime.Now);
        double sec = Math.Clamp((next - DateTime.Now).TotalSeconds, 1, 600);
        _islandSwitchTimer.Interval = TimeSpan.FromSeconds(sec);
        _islandSwitchTimer.Start();
    }

    private MacSettingsWindow? _settingsWin;

    /// <summary>打开独立设置中心窗口（对齐 Windows 版 SettingsWindow；单例复用并支持直达指定分区）。</summary>
    private void OpenSettingsWindow() => OpenSettingsWindow(null);

    private void OpenSettingsWindow(string? initialSection)
    {
        try
        {
            if (_settingsWin is not null)
            {
                _settingsWin.Activate();
                if (!string.IsNullOrEmpty(initialSection))
                    _settingsWin.ScrollToSection(initialSection);
                return;
            }
            var win = new MacSettingsWindow(_settings, _canvas.Palette, new MacSettingsWindow.Host
            {
                SetTheme = SetTheme,
                SetLanguage = SetMacLanguage,
                SetEdge = edge =>
                {
                    UpdateSetting(s => s.Edge = edge);
                    _canvas.Edge = edge;
                    PositionTopCenter();
                    _canvas.MarkDirty();
                },
                SetPositionLocked = SetPositionLocked,
                ResetPosition = ResetPositionToTopCenter,
                SetMonitorInterval = ms =>
                {
                    int clamped = Math.Clamp(ms, 250, 10000);
                    UpdateSetting(s => s.MonitorIntervalMs = clamped);
                    _sampler.SetInterval(clamped);
                },
                SetView = UserPickedView,
                SetExpandMode = m => { _expandMode = m; ApplyExpandMode(); UpdateSetting(s => s.ExpandMode = m); },
                SetPetStyle = SetPetStyle,
                SetPetColor = SetPetColor,
                SetPetAccessory = SetPetAccessory,
                SetPetBubbleEnabled = SetPetBubbleEnabled,
                SetPetContextReactEnabled = SetPetContextReactEnabled,
                SetPetDetached = on => SetPetDetached(on, showWelcomeBack: !on, fromSettings: true),
                SetDesktopPetSize = sz => SetDesktopPetSize(sz, fromSettings: true),
                SetDesktopPetStroll = on => SetDesktopPetStroll(on, fromSettings: true),
                SetDesktopPetAlwaysOnTop = on => SetDesktopPetAlwaysOnTop(on, fromSettings: true),
                SetAutoCycle = on =>
                {
                    _autoCycle = on;
                    UpdateSetting(s => s.AutoCycleViews = on);
                    if (on) StartPetCycle(); else _cycleTimer.Stop();
                },
                SetPetHoverOnly = SetPetHoverOnlyMode,
                SetPetPhaseSeconds = sec =>
                {
                    _petPhaseSec = Math.Clamp(sec, 3, 300);
                    UpdateSetting(s => s.PetPhaseSeconds = _petPhaseSec);
                    StartPetCycle();
                },
                SetInfoPhaseSeconds = sec =>
                {
                    _infoPhaseSec = Math.Clamp(sec, 3, 300);
                    UpdateSetting(s => s.InfoPhaseSeconds = _infoPhaseSec);
                    StartPetCycle();
                },
                SetDecorNotch = on => { _canvas.DecorNotch = on; UpdateSetting(s => s.DecorNotch = on); RefreshCollapsedWidth(); },
                SetDecorLetters = on => { _canvas.DecorLetters = on; UpdateSetting(s => s.DecorLetters = on); },
                SetComboNumericHero = on => { _canvas.ComboNumericHero = on; UpdateSetting(s => s.ComboNumericHero = on); RefreshCollapsedWidth(); },
                SetGlassReflection = m => { string norm = LiquidGlassStyle.Normalize(m); _canvas.GlassReflection = norm; UpdateSetting(s => s.GlassReflection = norm); },
                SetClipRetention = r =>
                {
                    _clipRetention = r;
                    _clips.SetRetention(r);
                    UpdateSetting(s => s.ClipboardRetention = r);
                    RunBg(() =>
                    {
                        if (ClipboardHistory.RetentionDays(_clips.Retention) > 0) _clips.ApplyRetention();
                        _clips.Save();
                        Dispatcher.UIThread.Post(() => _canvas.Clips = _clips.Items);
                    });
                },
                SetWeatherCity = city =>
                {
                    UpdateSetting(s => s.City = city);
                    _weather.Settings = _settings;
                    _weather.Invalidate();
                    _canvas.Weather = _weather.Get();
                },
                SetAlwaysOnTop = on => { _alwaysOnTop = on; ApplyAlwaysOnTop(); UpdateSetting(s => s.AlwaysOnTop = on); },
                SetHideFullscreen = on => { _hideFullscreen = on; ApplyAlwaysOnTop(); UpdateSetting(s => s.HideFullscreen = on); },
                SetHideInScreenshots = on => { _hideInScreenshots = on; ApplyAlwaysOnTop(); UpdateSetting(s => s.HideInScreenshots = on); },
                SetClickThrough = on => { _clickThrough = on; ApplyClickThrough(); UpdateSetting(s => s.ClickThrough = on); },
                SetImeToastEnabled = SetImeToastEnabled,
                SetPeripheralLowBatteryPercent = SetPeripheralLowBatteryPercent,
                SetQuotaThresholds = SetQuotaThresholds,
                SetAutoCloseBuiltin = on => { UpdateSetting(s => s.AutoCloseBuiltin = on); },
                McpChanged = () =>
                {
                    try
                    {
                        UpdateDemand();
                        if (_settings.McpEnabled && _lastMonitorSnapshot is not null)
                            MaybePersistMcpState(_lastMonitorSnapshot, force: true);
                        else if (!_settings.McpEnabled)
                            McpStateStore.DeleteStateFile();
                    }
                    catch (Exception ex) { Console.Error.WriteLine($"[mcp] demand update: {ex.Message}"); }
                },
                ResetAll = () =>
                {
                    _dockScreen = null;
                    _settings.Theme = "Dark";
                    _settings.Language = "auto";
                    _settings.Edge = "top";
                    _settings.PosAlongEdge = 0.5;
                    _settings.FreePosX = 0.5;
                    _settings.FreePosY = 0.08;
                    _settings.PositionLocked = false;
                    _settings.TargetScreenBounds = "";
                    _settings.AlwaysOnTop = true;
                    _settings.ExpandMode = "hover";
                    _settings.CompactView = "combo";
                    _settings.CompactViewPinned = false;
                    _settings.PetStyle = "classic";
                    _settings.PetColor = "vivid";
                    _settings.PetAccessory = "auto";
                    _settings.PetBubbleEnabled = true;
                    _settings.PetContextReactEnabled = true;
                    _settings.PetDetached = false;
                    _settings.DesktopPetPosX = DesktopPetPolicy.DefaultPosX;
                    _settings.DesktopPetPosY = DesktopPetPolicy.DefaultPosY;
                    _settings.DesktopPetScreenBounds = "";
                    _settings.DesktopPetSize = "medium";
                    _settings.DesktopPetStroll = false;
                    _settings.DesktopPetAlwaysOnTop = true;
                    SetPetDetached(false);
                    _settings.City = "";
                    _settings.ClickThrough = false;
                    _settings.HideFullscreen = true;
                    _settings.AutoCycleViews = true;
                    _settings.PetHoverOnly = false;
                    _settings.PetPhaseSeconds = 10;
                    _settings.InfoPhaseSeconds = 30;
                    _settings.DecorNotch = false;
                    _settings.DecorLetters = true;
                    _settings.ComboNumericHero = true;
                    _settings.GlassReflection = "soft";
                    _settings.AutoCloseBuiltin = false;
                    _settings.TempAlertEnabled = true;
                    _settings.TempAlertThreshold = 90;
                    _settings.BatteryAlertEnabled = true;
                    _settings.BatteryAlertThreshold = 20;
                    _settings.PeripheralLowBatteryPercent = 20;
                    _settings.BatteryAlertTiered = true;
                    _settings.BatteryHistoryEnabled = true;
                    _settings.ImeToastEnabled = true;
                    _settings.AvoidBrowserTabs = true;
                    _settings.McpEnabled = false;
                    _settings.MonitorIntervalMs = 1000;
                    _settings.ClipboardRetention = "session";
                    _settings.AiQuotaColumnsJson = "";
                    _settings.AiQuotaShowRemaining = false;
                    _settings.AiQuotaNestedRings = true;
                    _settings.AiQuotaRingLetters = true;
                    _settings.AiQuotaCustomPricesJson = "";
                    _settings.QuotaWarningPercent = 70;
                    _settings.QuotaCriticalPercent = 90;
                    _settings.LastTimerMinutes = 25;
                    _peripheralAlerts.Reset();
                    _quotaCriticalAlerted.Clear();
                    _countdown.SetLastPresetMinutes(25);
                    _countdown.Reset();
                    _canvas.Countdown = _countdown.GetSnapshot();
                    BatteryHistoryService.SetEnabled(true);
                    McpStateStore.DeleteStateFile();
                    _settings.Save();
                    SetTheme("Dark");
                    SetMacLanguage("auto");
                    LoadAndApplySettings();
                    _sampler.SetInterval(1000);
                    _weather.Settings = _settings;
                    _weather.Invalidate();
                    _canvas.Weather = _weather.Get();
                    ApplyMacAiQuotaConfig();
                    PositionTopCenter();
                    UpdateDemand();
                    _canvas.MarkDirty();
                },
                AiQuota = _aiQuota,
                AiSecrets = _aiSecrets,
                ApplyAiQuotaConfig = () => { _settings.RequestSave(); ApplyMacAiQuotaConfig(); },
                ApplyAiQuotaDisplayOnly = () =>
                {
                    _settings.RequestSave();
                    var cols = QuotaColumnConfig.ParseList(_settings.AiQuotaColumnsJson);
                    _aiQuota.Configure(cols, _settings.AiQuotaCustomPricesJson);
                    SyncMacAiQuotaDisplay();
                    _canvas.AiQuotaSnapshots = _aiQuota.GetSnapshots();
                },
            }, initialSection);
            _settingsWin = win;
            win.Closed += (_, _) => { if (ReferenceEquals(_settingsWin, win)) _settingsWin = null; };
            win.Show(this);
        }
        catch (Exception ex) { Console.Error.WriteLine($"[settings] window open: {ex.Message}"); }
    }


    private void SetMacLanguage(string code)
    {
        string norm = Island.Core.Monitoring.I18n.NormalizeSettingCode(code);
        UpdateSetting(s => s.Language = norm);
        Island.Core.Monitoring.I18n.SetLanguage(norm);
        RefreshCollapsedWidth();
        _canvas.MarkDirty();
        if (_tray is not null)
        {
            try { _tray.IsVisible = false; _tray.Dispose(); _tray = null; } catch { }
            SetupTray();
        }
        _settingsWin?.RebuildUi();
    }

    /// <summary>显示器插拔/分辨率变化时重新居中贴顶（P3-4：具名处理器，便于 OnClosed 成对退订）。</summary>
    private void OnScreensChanged(object? sender, EventArgs e)
        => Dispatcher.UIThread.Post(() =>
        {
            PositionTopCenter();
            _desktopPetWindow?.RepositionForScreenChange();
        });

    /// <summary>
    /// 托盘「退出」的入口：先让渲染彻底停下来，再关窗口。
    ///
    /// 【N-5 兜底】Avalonia 11.2.2 的原生库在进程退出时，若渲染线程还在 present 最后一帧，
    /// 会在已释放的调度器上解引用（上游 Issue #21519 / PR #22926）。主修复是补丁版
    /// libAvaloniaNative.dylib（见 packaging/macos/build-avalonia-patched.sh）；这里再加一层：
    /// 停帧循环、清脏标记，然后让 UI 线程空转几拍——期间 compositor 的 present 回调能正常
    /// 投递并消费掉——再 Close()。即便将来升级 Avalonia 后补丁丢失，也能把竞争窗口压到最小。
    ///
    /// 等待必须是异步的：在 UI 线程上 Sleep 会阻塞回调投递，反而制造竞争。
    /// 150ms ≈ pet 视图 10fps 的 1.5 个帧间隔，足够让在途的那一帧收尾。
    /// </summary>
    private async void QuitGracefully()
    {
        try
        {
            // 停掉一切会触发重绘的源
            _frame.Stop();
            _cycleTimer.Stop();
            _hoverTimer.Stop();
            try { _desktopPetWindow?.Close(); _desktopPetWindow = null; } catch { }
            _canvas.Dirty = false;
            _canvas.Alert = null;
            _canvas.TransientToast = null;
            _imeWatcher.SetEnabled(false);
            // 让弹簧立刻归位，避免 AtRest 为 false 时还有人去动它
            _bodyW.Snap(_bodyW.Target); _bodyH.Snap(_bodyH.Target);
        }
        catch { }
        await Task.Delay(150);
        try { Close(); } catch { }
    }

    protected override void OnClosed(EventArgs e)
    {
        // P3-4：成对退订，避免 Screens 静态事件长期持有本窗口
        try { Screens.Changed -= OnScreensChanged; } catch { }
        try { _desktopPetWindow?.Close(); _desktopPetWindow = null; } catch { }
        _clipSaveTimer?.Stop();
        _clipsTimer.Stop();
        _clips.StopPolling();
        try { _clips.FlushAndSave(_clipRetention, timeoutMs: 3000); }
        catch (Exception ex) { Console.Error.WriteLine($"[clipboard] save on exit: {ex.Message}"); }
        _petEngine.StateChanged -= SchedulePetSave;
        _petSaveTimer?.Stop();
        _petSaveTimer = null;
        try { _petStore.FlushAndSave(_petEngine, timeoutMs: 2000); }
        catch (Exception ex) { Console.Error.WriteLine($"[pet] save on exit: {ex.Message}"); }
        _petStore.Dispose();
        try { _settings.Save(); _settings.Dispose(); }
        catch (Exception ex) { Console.Error.WriteLine($"[settings] save on exit: {ex.Message}"); }
        _frame.Stop();
        _tick.Stop();
        _hoverTimer.Stop();
        _hoverTimer.Tick -= OnHoverTick;
        _cycleTimer.Stop();
        _weatherTimer.Stop();
        _weatherUiTimer.Stop();
        _alertClearTimer?.Stop();
        _alertClearTimer = null;
        _toastClearTimer?.Stop();
        _toastClearTimer = null;
        _imeWatcher.Dispose();
        _screensTimer.Stop();
        _builtinCountdownTimer.Stop();
        _islandSwitchTimer.Stop();
        _appIconTimer?.Stop();
        _deviceTimer?.Stop();
        _flushTimer?.Stop();
        _clips.Dispose();
        _media.Dispose();
        _hotKeys.Dispose();   // 热键探针：发 quit → 等待 → 兜底 Kill（确定性退出，不靠 stdin EOF 偶然生效）
        // 仅当本次会话关闭过内建屏（或开启了自动关屏）时才执行退出恢复，平时零阻塞秒退
        if (OperatingSystem.IsMacOS() && (DisplayControl.IsBuiltinOff || _settings.AutoCloseBuiltin))
        {
            var restore = System.Threading.Tasks.Task.Run(() => DisplayControl.RestoreBuiltin());
            restore.Wait(3000);
        }
        _canvas.DisposeResources();
        _autoFollow?.Dispose();
        _weather.Dispose();
        _aiQuota.Dispose();
        if (_tray is not null)
        {
            _tray.IsVisible = false;
            _tray.Dispose();   // 释放原生菜单栏句柄（菜单项闭包捕获 this）
            _tray = null;
        }
        _sampler.Dispose();
        base.OnClosed(e);
    }
}
