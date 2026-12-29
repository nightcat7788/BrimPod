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
public sealed class IslandWindow : Window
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
        "clips" => Math.Max(54 + 3 * 30 + 38, 54 + Math.Ceiling(_canvas.Clips.Count / 2.0) * 30 + 38)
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

        _aiQuota = new AiQuotaEngine(_aiSecrets, _aiSqlite);
        _imeWatcher = new MacImeWatcher(IsImeToastSuppressed);
        _imeWatcher.Changed += ev => Dispatcher.UIThread.Post(() =>
        {
            ShowTransientToast(ev, durationMs: 1500);
            if (_settings.PetContextReactEnabled)
                TriggerPetAction(PetActionKind.ImeSwitch);
        });
        InitMacAiQuota();
        try { _petStore.LoadInto(_petEngine); }
        catch (Exception ex) { Console.Error.WriteLine($"[pet] load failed: {ex.Message}"); }
        _petEngine.StateChanged += SchedulePetSave;
        _canvas.PetActionRequested += kind => TriggerPetAction(kind);
        _canvas.PetAccessorySelected += SetPetAccessory;
        _canvas.PetStyleSelected += SetPetStyle;
        _canvas.PetColorSelected += SetPetColor;
        _canvas.PetSubViewChanged += () => { UpdateDemand(); WakeFrame(); };
        _canvas.PetDetachToggleRequested += detach => SetPetDetached(detach, showWelcomeBack: !detach);
        _canvas.DetachPetDragRequested += canvasPos =>
        {
            var screenCur = new Point(Position.X + canvasPos.X, Position.Y + canvasPos.Y);
            BeginExternalPetDragHandoff(screenCur, _petStagePointer);
        };
        _canvas.CountdownStartMinutesRequested += StartCountdownMinutes;
        _canvas.CountdownTogglePauseRequested += ToggleCountdownPause;
        _canvas.CountdownResetRequested += ResetCountdown;
        _canvas.CountdownAcknowledgeRequested += AcknowledgeCountdown;
        _canvas.CountdownRestartRequested += RestartCountdown;

        // 弹簧初值按初始视图尺寸直接到位（否则从 550 宽慢慢收缩）
        var s0 = ViewSize(_canvas.View);
        _bodyW.Snap(s0.W); _bodyH.Snap(s0.H);
       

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

        _sampler = Samplers.Create(Math.Clamp(_settings.MonitorIntervalMs, 250, 10000));
        _sampler.Snapshot += OnSnapshot;
        _sampler.Start();
        _canvas.ResetTrafficRequested += () => _sampler.ResetTrafficStats();

        _frame = new DispatcherTimer(DispatcherPriority.Render) { Interval = TimeSpan.FromMilliseconds(16) };
        _frame.Tick += Frame_Tick;
        _frame.Start();
        _canvas.Dirtied += WakeFrame;

        // 展开态键盘快捷键（对齐 Windows 版）：Esc 关闭菜单或收起面板，数字键 1–6 直达页签
        KeyDown += (_, e) =>
        {
            UpdateMonitorPause(e.KeyModifiers);
            if (e.Key == Key.Escape && _externalPetDragActive)
            {
                CancelExternalPetDrag();
                e.Handled = true;
                return;
            }
            if (e.Key == Key.Escape && _altDetachCandidate)
            {
                CancelAltDetachCandidate();
                e.Handled = true;
                return;
            }
            if (e.Key == Key.Escape && (_dockMoving || _dockMoveCandidate))
            {
                CancelDockMove();
                e.Handled = true;
                return;
            }
            if (!_expanded) return;
            if (e.Key == Key.Escape)
            {
                if (_canvas.ClipMenuVisible) _canvas.CloseClipMenu();
                else if (_canvas.Page == "monitor" && _canvas.ExitMonitorSubView()) { }
                else SetExpanded(false);
                e.Handled = true;
                return;
            }
            string? keyPage = e.Key switch
            {
                Key.D1 => "monitor",
                Key.D2 => "quota",
                Key.D3 => "media",
                Key.D4 => "clips",
                Key.D5 => "screens",
                Key.D6 => "devices",
                _ => null,
            };
            if (keyPage is not null)
            {
                UserPickedPage(keyPage);
                e.Handled = true;
            }
        };

        KeyUp += (_, e) =>
        {
            var modifiers = e.KeyModifiers;
            // 某些平台在 Ctrl 的 KeyUp 事件里仍带回 Control 标志，显式清除。
            if (e.Key is Key.LeftCtrl or Key.RightCtrl) modifiers &= ~KeyModifiers.Control;
            UpdateMonitorPause(modifiers);
        };

        // 秒级心跳：仅在时钟胶囊（秒进环/秒数跳动）或展开态顶栏分钟变化时标脏，
        // 避免收起态 combo/ai/media/pet 或展开态静态面板每秒无谓重绘。
        int lastClockMinute = -1;
        _tick = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(1) };
        _tick.Tick += (_, _) =>
        {
            int min = DateTime.Now.Minute;
            if (!_expanded && _canvas.View == "clock")
            {
                lastClockMinute = min;
                _canvas.MarkDirty();
            }
            else if (min != lastClockMinute)
            {
                lastClockMinute = min;
                if (_expanded || _canvas.View is "combo" or "dash")
                    _canvas.MarkDirty();
            }

            // 倒计时状态机轮询：Idle / Paused / 已展示到期横幅时零额外渲染与唤醒开销
            var cdState = _countdown.State;
            if (cdState == CountdownState.Running || (cdState == CountdownState.Finished && !_canvas.Countdown.IsFinished))
            {
                var cdSnap = _countdown.PollTick();
                _canvas.Countdown = cdSnap;
                if (cdSnap.JustFinished)
                {
                    Haptics.Alignment();
                    TriggerPetAction(PetActionKind.CountdownDone);
                    RefreshCollapsedWidth();
                    _canvas.MarkDirty();
                    WakeFrame();
                }
                else if (cdSnap.IsRunning)
                {
                    if (!_expanded)
                    {
                        double want = ViewSize(_canvas.View).W;
                        if (Math.Abs(want - _bodyW.Target) > 1.5)
                            _bodyW.To(want + (_hoverGrow ? HoverGrowW : 0), null, SpringHoverRatio);
                        _canvas.MarkDirty();
                    }
                    else if (_canvas.Page == "monitor")
                    {
                        _canvas.MarkDirty();
                    }
                }
            }

            // 宠物伙伴每秒同步陪伴分钟数、情境与气泡状态（复用现有 _tick，零新增计时器）
            SyncPetCompanionState(updateContext: true);
            _desktopPetWindow?.PollFullscreenOcclusion();
        };
        _tick.Start();

        // 悬停开/关防抖（150ms 开 / 350ms 关）：同一个计时器反复复用
        _hoverTimer = new DispatcherTimer(DispatcherPriority.Normal) { Interval = TimeSpan.FromMilliseconds(HoverOpenMs) };
        _hoverTimer.Tick += OnHoverTick;

        // pet 10s → 信息胶囊 30s 轮换（与 Windows 版一致）
        // 注意：必须显式 Normal 优先级——默认 Background 会被 60fps 渲染循环饿死
        _cycleTimer = new DispatcherTimer(DispatcherPriority.Normal) { Interval = TimeSpan.FromSeconds(PetPhaseSec) };
        _cycleTimer.Tick += (_, _) => CycleCompact();
        StartPetCycle();

        _canvas.PointerWheelChanged += OnWheel;
        // 热区 = 本体矩形外扩（窗口本体是 640×500 的透明大区域，不能直接以进入窗口为准）
        _canvas.PointerMoved += (_, e) =>
        {
            var pos = e.GetPosition(_canvas);
            var pointerProps = e.GetCurrentPoint(_canvas).Properties;
            if (_externalPetDragActive)
            {
                var winPos = e.GetPosition(this);
                var screenCur = new Point(Position.X + winPos.X, Position.Y + winPos.Y);
                if (pointerProps.IsLeftButtonPressed)
                    _desktopPetWindow?.UpdateExternalDrag(screenCur);
                else
                    FinishExternalPetDrag(screenCur);
                e.Handled = true;
                return;
            }
            if (_altDetachCandidate)
            {
                if (pointerProps.IsLeftButtonPressed)
                {
                    double dx = pos.X - _altDetachStartCanvasPos.X;
                    double dy = pos.Y - _altDetachStartCanvasPos.Y;
                    double dist = Math.Sqrt(dx * dx + dy * dy);
                    if (DesktopPetPolicy.ShouldDetachFromCollapsed(
                        altHeld: true,
                        isPetView: !_expanded && _canvas.View == "pet",
                        dragDistDip: dist))
                    {
                        var handoffPtr = _altDetachPointer ?? e.Pointer;
                        _altDetachCandidate = false;
                        _altDetachPointer = null;
                        _canvas.Pet.Spread = 0;
                        _canvas.MarkDirty();
                        var winPos = e.GetPosition(this);
                        var screenCur = new Point(Position.X + winPos.X, Position.Y + winPos.Y);
                        BeginExternalPetDragHandoff(screenCur, handoffPtr);
                        e.Handled = true;
                        return;
                    }
                }
                else
                {
                    CancelAltDetachCandidate();
                }
                e.Handled = true;
                return;
            }
            bool overBanner = !_expanded && _canvas.IsOverCollapsedBanner(pos);
            bool over = !overBanner && _canvas.BodyRect.Inflate(new Thickness(24, 18)).Contains(pos);
            ArmHover(over, pos, e.KeyModifiers);
            if (_capsuleDragging && (pointerProps.IsLeftButtonPressed || pointerProps.IsRightButtonPressed))
            {
                // 指针相对窗口的位置（不是相对画布）：整条拖动只用「窗口位置 + 这个」来算
                var windowPos = e.GetPosition(this);
                if (_dockMoveCandidate || _dockMoving)
                {
                    if (TryStartDockMove(pos, windowPos))
                        MoveDockTo(windowPos);
                }
                else if (!_expanded)
                {
                    double dx = pos.X - _capsuleDragStart.X;
                    if (Math.Abs(dx) >= 6) _capsuleDragged = true;
                    if (_capsuleDragged)
                    {
                        _canvas.DragOffsetX = MotionCoupling.RubberBand(dx, 26, 0.55);
                        _canvas.MarkDirty();
                    }
                }
            }
            if (_canvas.DraggingVcp != 0 && e.GetCurrentPoint(_canvas).Properties.IsLeftButtonPressed)
                _canvas.HandleScreenDrag(pos);
            // pet 视线/互动与收起态悬停轻抚（与拖拽、单击展开零冲突）
            var bc = _canvas.BodyRect.Center;
            _canvas.LookPoint = new Point(pos.X - bc.X, pos.Y - bc.Y);
            if (!_expanded && _canvas.View == "pet" && !_dockMoving && !_capsuleDragging && !_dockMoveCandidate
                && _canvas.BodyRect.Inflate(new Thickness(4, 4)).Contains(pos))
            {
                if (_collapsedPetDetector.RecordMove(pos.X, pos.Y, Environment.TickCount64 / 1000.0))
                {
                    TriggerPetAction(PetActionKind.PetStroke);
                    Haptics.Alignment();
                }
            }
            else
            {
                _collapsedPetDetector.Reset();
            }
            // 悬停微长大 + 触觉反馈（NotchBar 同款）：指针进入胶囊附近即触发
            bool near = !_expanded && !_dockMoving && _canvas.BodyRect.Inflate(new Thickness(24, 18)).Contains(pos);
            _canvas.PointerNear = near;
            ApplyHoverGrow(near);
            if (_expanded && !_dockMoving && _canvas.Page == "monitor")
            {
                if (!_canvas.HandleMonitorMove(pos, pointerProps.IsLeftButtonPressed))
                    _canvas.HandleMonitorHover(pos);
            }
            else
                _canvas.ClearMonitorHover();
            UpdateMonitorPause(e.KeyModifiers);
        };
        // 松开/移出不需要强制 flush：实时写入是"合并最新目标 + 写完自动续排"，最后一次一定会落地
        _canvas.PointerReleased += (_, e) =>
        {
            if (_externalPetDragActive)
            {
                var winPos = e.GetPosition(this);
                FinishExternalPetDrag(new Point(Position.X + winPos.X, Position.Y + winPos.Y));
                e.Handled = true;
                return;
            }
            if (_altDetachCandidate)
            {
                var relPos = e.GetPosition(_canvas);
                bool inBody = !_expanded && _canvas.BodyRect.Contains(relPos);
                CancelAltDetachCandidate();
                if (inBody && _canvas.View == "pet")
                    TriggerPetAction(PetActionKind.Poke);
                e.Handled = true;
                return;
            }
            if (_canvas.HandleMonitorRelease(e.GetPosition(_canvas)))
            {
                var stagePtr = _petStagePointer;
                _petStagePointer = null;
                try { stagePtr?.Capture(null); } catch { }
                e.Handled = true;
                return;
            }
            _canvas.EndScreenDrag();
            if (_lockedRightClickPending)
            {
                _lockedRightClickPending = false;
                if (e.InitialPressMouseButton == MouseButton.Right
                    && !_expanded
                    && _canvas.BodyRect.Contains(e.GetPosition(_canvas)))
                {
                    OpenSettingsWindow();
                    e.Handled = true;
                    return;
                }
            }
            if (_dockMoving)
            {
                _canvas.Pet.Spread = 0;
                CompleteDockMove(e.GetPosition(this));
                e.Pointer.Capture(null);
                e.Handled = true;
                return;
            }
            if (_dockMoveCandidate)
            {
                var relPos = e.GetPosition(_canvas);
                bool inBody = _canvas.BodyRect.Contains(relPos);
                bool openSettings = e.InitialPressMouseButton == MouseButton.Right
                    && !_expanded && inBody;
                bool openExpanded = e.InitialPressMouseButton == MouseButton.Left
                    && !e.KeyModifiers.HasFlag(KeyModifiers.Alt)
                    && !_expanded && inBody;
                bool closeNever = e.InitialPressMouseButton == MouseButton.Left
                    && _dockMovingExpanded && _expanded
                    && _expandMode == "never"
                    && _canvas.IsExpandedHeaderBlankArea(relPos);
                ResetCapsuleGesture();
                e.Pointer.Capture(null);
                if (openSettings) OpenSettingsWindow();
                else if (openExpanded)
                {
                    if (_canvas.View == "pet") TriggerPetAction(PetActionKind.Poke);
                    ApplyPartUnderPointer(relPos);
                    SetExpanded(true);
                    _hoverTimer.Stop();
                }
                else if (closeNever)
                {
                    SetExpanded(false);
                    _hoverTimer.Stop();
                }
                e.Handled = true;
                return;
            }
            if (_capsuleDragging)
            {
                var relPos = e.GetPosition(_canvas);
                bool dragged = _capsuleDragged;
                double dx = relPos.X - _capsuleDragStart.X;
                _capsuleDragging = false;
                _capsuleDragged = false;
                _canvas.DragOffsetX = 0;
                _canvas.Pet.Spread = 0;
                _canvas.MarkDirty();
                if (!_expanded)
                {
                    if (Math.Abs(dx) >= 44)
                    {
                        UserPickedView(NextCompactView(_canvas.View, dx < 0 ? 1 : -1));
                        e.Handled = true;
                    }
                    else if (!dragged && _canvas.BodyRect.Contains(relPos))
                    {
                        if (_canvas.View == "pet") TriggerPetAction(PetActionKind.Poke);
                        ApplyPartUnderPointer(relPos);
                        SetExpanded(true);
                        _hoverTimer.Stop();
                        e.Handled = true;
                    }
                }
            }
        };
        _canvas.PointerExited += (_, _) =>
        {
            ArmHover(open: false); _canvas.PointerNear = false;
            _collapsedPetDetector.Reset();
            _canvas.Pet.Spread = 0;
            ApplyHoverGrow(false);
            _canvas.EndScreenDrag();
            ResetMonitorInteraction();
            _lockedRightClickPending = false;
            if (_capsuleDragging && !_dockMoving && !_dockMoveCandidate)
            {
                _capsuleDragging = false;
                _capsuleDragged = false;
                _canvas.DragOffsetX = 0;
                _canvas.MarkDirty();
            }
        };
        _canvas.PointerCaptureLost += (_, _) =>
        {
            if (_externalPetDragActive) CancelExternalPetDrag();
            if (_altDetachCandidate) CancelAltDetachCandidate();
            _petStagePointer = null;
            _canvas.CancelPetStagePress();
            _lockedRightClickPending = false;
            _canvas.Pet.Spread = 0;
            if (_dockMoving) CancelDockMove();
            else if (_capsuleDragging || _dockMoveCandidate) ResetCapsuleGesture();
        };
        _canvas.PointerPressed += (_, e) =>
        {
            var props = e.GetCurrentPoint(_canvas).Properties;
            var pos0 = e.GetPosition(_canvas);
            // 右键菜单开着时：先判菜单项，点到哪项执行哪项；点外面就关掉。
            if (_canvas.ClipMenuVisible)
            {
                var hit = _canvas.HitClipMenu(pos0);
                if (hit is not null && props.IsLeftButtonPressed)
                {
                    _canvas.CloseClipMenu();
                    _canvas.RaiseClipMenuAction(hit);
                    e.Handled = true;
                    return;
                }
                _canvas.CloseClipMenu();
                e.Handled = true;
                return;
            }
            // 收起态下挂横幅（倒计时到期「知道了 / 再来一次」）：优先响应，避免触发拖拽或展开
            if (!_expanded && props.IsLeftButtonPressed && _canvas.HandleCollapsedBannerPress(pos0))
            {
                e.Handled = true;
                return;
            }
            // 收起态：未锁定时左键 / 右键 / Alt+左键均可移动整条胶囊（< 4 DIP 松手保持点击展开或打开设置）；
            // 锁定时屏蔽拖动：右键松手仍打开设置，左键保持点击展开与横向轻扫切视图。
            if (!_expanded && _canvas.BodyRect.Contains(pos0))
            {
                if (props.IsRightButtonPressed)
                {
                    if (_settings.PositionLocked)
                    {
                        _lockedRightClickPending = true;
                        e.Handled = true;
                        return;
                    }
                    BeginDockMoveCandidate(pos0, e.Pointer, expanded: false);
                    e.Handled = true;
                    return;
                }
                if (props.IsLeftButtonPressed)
                {
                    // 收起态 pet 视图：Alt + 左键拖出 > 18 DIP 直接分离到桌面，绝不冲突普通左键自由拖动胶囊
                    if (e.KeyModifiers.HasFlag(KeyModifiers.Alt) && _canvas.View == "pet" && !_petDetached)
                    {
                        _altDetachCandidate = true;
                        _altDetachStartCanvasPos = pos0;
                        _altDetachPointer = e.Pointer;
                        _altDetachPointer.Capture(_canvas);
                        _canvas.Pet.Spread = 3.2;
                        _canvas.MarkDirty();
                        _hoverTimer.Stop();
                        WakeFrame();
                        e.Handled = true;
                        return;
                    }
                    if (_canvas.View == "pet")
                    {
                        _canvas.Pet.Spread = 3.2;
                        _canvas.MarkDirty();
                        WakeFrame();
                    }
                    if (!_settings.PositionLocked)
                    {
                        BeginDockMoveCandidate(pos0, e.Pointer, expanded: false);
                        e.Handled = true;
                        return;
                    }
                    _capsuleDragging = true;
                    _capsuleDragged = false;
                    _dockMoveCandidate = false;
                    _dockMovingExpanded = false;
                    _capsuleDragStart = pos0;
                    _hoverTimer.Stop();
                    e.Handled = true;
                    return;
                }
            }
            if (!props.IsLeftButtonPressed) return;
            if (_canvas.HandleTabClick(pos0))
            {
                e.Handled = true;
                return;
            }
            if (_canvas.HandleQuotaPress(pos0)) { e.Handled = true; return; }
            if (_canvas.HandleMediaPress(pos0)) { e.Handled = true; return; }
            if (_canvas.HandleMonitorPress(pos0))
            {
                if (_canvas.IsPetStagePressing)
                {
                    _petStagePointer = e.Pointer;
                    _petStagePointer.Capture(_canvas);
                }
                e.Handled = true;
                return;
            }
            if (_canvas.HandleScreenPress(pos0)) { e.Handled = true; return; }
            if (_canvas.HandleClipPress(pos0)) { e.Handled = true; return; }

            // 展开态顶栏空白区：未锁定时允许左键移动 >= 4 DIP 整窗拖动展开面板；
            // 仅点击展开模式下原地轻点（< 4 DIP）或锁定状态下点击顶栏则收起面板。
            if (_expanded && _canvas.BodyRect.Contains(pos0))
            {
                if (!_settings.PositionLocked && _canvas.IsExpandedHeaderBlankArea(pos0))
                {
                    BeginDockMoveCandidate(pos0, e.Pointer, expanded: true);
                    e.Handled = true;
                    return;
                }
                if (_expandMode == "never" && pos0.Y < 42)
                {
                    SetExpanded(false);
                    _hoverTimer.Stop();
                    e.Handled = true;
                    return;
                }
            }
        };
        // 右键：在剪贴板条目上弹出自定义菜单（BrimDeck 同款交互）
        _canvas.PointerPressed += (_, e) =>
        {
            if (!e.GetCurrentPoint(_canvas).Properties.IsRightButtonPressed) return;
            if (_canvas.Page != "clips" || !_expanded) return;
            var pos = e.GetPosition(_canvas);
            foreach (var (vis, rect) in _canvas.ClipRows)
            {
                if (!rect.Contains(pos)) continue;
                _canvas.OpenClipMenu(vis, pos);
                e.Handled = true;
                return;
            }
        };
        _canvas.SliderDragged += OnSliderDragged;
        _canvas.FollowToggled += OnFollowToggled;
        _canvas.PresetAction += OnPresetAction;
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
        _canvas.RetryRequested += OnRetryRequested;
        _canvas.MuteToggled += OnMuteToggled;
        _canvas.SettingsRowClicked += _ => UpdateExpandHeight();   // 展开/收起"设置与预设"后面板高度要跟着变
        // 剪贴板条数变了 → 面板高度重算（高度按条数算，不再恒按 20 条满额）。
        // UpdateExpandHeight 内部有 `if (!_expanded) return`，收起态下不会误触发弹簧。
        _canvas.ClipsCountChanged += () => UpdateExpandHeight();
        // ProcessSortButton 左/右半区点击已在 HandleMonitorPress 直接设置 ProcessListByMemory 并标脏
        // 颜色设置：RGB 增益拖动 —— 走与亮度相同的「目标合并 + 串行写入」通道。
        // 不能直接 Task.Run 立即写：DDC/CI over I2C 是单总线，读操作会打断写操作
        // （实测：屏幕页 3 秒轮询时写入被显示器拒绝，返回上一次残留值）。
        // 合并 + 冷却保证同一时刻只有一个写事务在飞，轮询也会因"有待写目标"而暂停。
        _canvas.RgbDragged += (id, vcp, pct) =>
        {
            var scr = _canvas.Screens.FirstOrDefault(s => s.Id == id);
            if (scr is null) return;
            // 乐观更新（拖动要跟手）
            _canvas.Screens = _canvas.Screens.Select(s => s.Id == id ? s with
            {
                Red = vcp == DisplayControl.VcpRed ? pct : s.Red,
                Green = vcp == DisplayControl.VcpGreen ? pct : s.Green,
                Blue = vcp == DisplayControl.VcpBlue ? pct : s.Blue,
            } : s).ToList();
            _canvas.MarkDirty();
            QueueLiveTarget(id, vcp, pct, builtin: false);
        };
        RebuildColorTempOptions();



        // 「自动色温」：开 = 让显示器用自己校准的标准白点（预设回「用户」+ RGB 归 100/100/100）；
        // 关 = 下面的 RGB / 色温档由用户手动调。
        _canvas.AutoColorToggled += (id, on) =>
        {
            var scr = _canvas.Screens.FirstOrDefault(s => s.Id == id);
            if (scr is null) return;
            string u = scr.Uuid; uint sid = id;
            _canvas.ScreenAutoColorState[sid] = on;
            _canvas.MarkDirty();
            RunBg(() =>
            {
                bool ok = true;
                if (on)
                {
                    // 显示器标准白点：色温预设回「用户」，RGB 增益全部回 100
                    ok &= DisplayControl.SetPercentEx(u, sid, DisplayControl.VcpColorTempPreset, DisplayControl.ColorTempUserPreset).Ok;
                    foreach (var vcp in new[] { DisplayControl.VcpRed, DisplayControl.VcpGreen, DisplayControl.VcpBlue })
                        ok &= DisplayControl.SetPercentEx(u, sid, vcp, 100).Ok;
                }
                Dispatcher.UIThread.Post(() =>
                {
                    if (ok)
                    {
                        _canvas.Screens = _canvas.Screens.Select(s => s.Id == sid ? s with
                        {
                            Red = 100, Green = 100, Blue = 100,
                            ColorTempPreset = on ? DisplayControl.ColorTempUserPreset : s.ColorTempPreset,
                            Message = on ? "已切回显示器标准白点（自动色温）" : s.Message,
                        } : s).ToList();
                        UpdateSetting(st => st.AutoColorByScreen = WriteAutoColor(st.AutoColorByScreen, u, on));
                    }
                    else
                    {
                        _canvas.ScreenAutoColorState[sid] = !on;   // 失败就回滚开关
                        UpdateSetting(st => st.AutoColorByScreen = WriteAutoColor(st.AutoColorByScreen, u, !on));
                        _canvas.Screens = _canvas.Screens.Select(s => s.Id == sid ? s with
                        { Message = "切回标准白点失败，请检查显示器的 DDC/CI 设置" } : s).ToList();
                    }
                    _canvas.MarkDirty();
                });
            });
        };

        // 选择显示器的色温档位（VCP 20）
        _canvas.ColorTempPresetSelected += (id, preset) =>
        {
            var scr = _canvas.Screens.FirstOrDefault(s => s.Id == id);
            if (scr is null) return;
            string u = scr.Uuid; uint sid = id;
            RunBg(() =>
            {
                var res = DisplayControl.SetPercentEx(u, sid, DisplayControl.VcpColorTempPreset, preset);
                Dispatcher.UIThread.Post(() =>
                {
                    if (res.Ok)
                    {
                        _canvas.Screens = _canvas.Screens.Select(s => s.Id == sid ? s with
                        {
                            ColorTempPreset = preset,
                            Message = preset == DisplayControl.ColorTempUserPreset
                                ? "已切到「用户」色温（可用下方 RGB 手动微调）"
                                : $"已切到显示器的色温档位（预设 {preset}）",
                        } : s).ToList();
                        // 非「用户」档时，显示器接管白点 → 自动色温关（同步落盘）
                        if (preset != DisplayControl.ColorTempUserPreset)
                        {
                            _canvas.ScreenAutoColorState[sid] = false;
                            UpdateSetting(st => st.AutoColorByScreen = WriteAutoColor(st.AutoColorByScreen, u, false));
                        }
                    }
                    else
                    {
                        _canvas.Screens = _canvas.Screens.Select(s => s.Id == sid ? s with
                        { Message = $"该显示器不支持色温档位 {preset}" } : s).ToList();
                    }
                    _canvas.MarkDirty();
                });
            });
        };

        _canvas.ColorResetClicked += id =>
        {
            var scr = _canvas.Screens.FirstOrDefault(s => s.Id == id);
            if (scr is null) return;
            // 走统一写入通道（与拖动同一条路径）：三个通道各排一个目标，串行写，
            // 避免和屏幕页 DDC 轮询抢总线。
            _canvas.Screens = _canvas.Screens.Select(s => s.Id == id ? s with
            {
                Red = 100, Green = 100, Blue = 100,
                Message = "正在重置颜色…",
            } : s).ToList();
            _canvas.MarkDirty();
            foreach (var vcp in new[] { DisplayControl.VcpRed, DisplayControl.VcpGreen, DisplayControl.VcpBlue })
                QueueLiveTarget(id, vcp, 100, builtin: false);
        };
        _canvas.RangeSelected += (id, lo, hi) =>
        {
            var scr = _canvas.Screens.FirstOrDefault(s => s.Id == id);
            if (scr is null) return;
            string u = scr.Uuid;
            RunBg(() =>
            {
                if (LunarSettings.SetRange(u, lo, hi)) DisplayControl.SetBrightnessRange(u, lo, hi);
                var updated = LunarSettings.Read();
                Dispatcher.UIThread.Post(() =>
                {
                    _canvas.ScreenSettings = updated;
                    SyncSettingsToKernel(_canvas.ScreenSettings);
                    _canvas.MarkDirty();
                });
            });
        };
        _canvas.BuiltinToggleClicked += OnBuiltinToggle;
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
            if (item.Kind == ClipKind.Image && item.Image is { } png)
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
        _canvas.BuiltinKeepClicked += () => { DisplayControl.KeepBuiltinOff(); _canvas.MarkDirty(); };

        // 内建屏关闭后：每秒刷新倒计时（守护进程 15s 超时前需点"保持关闭"）
        _builtinCountdownTimer = new DispatcherTimer(DispatcherPriority.Normal) { Interval = TimeSpan.FromSeconds(1) };
        _builtinCountdownTimer.Tick += (_, _) =>
        {
            if (!DisplayControl.IsBuiltinOff)
            {
                // 守护进程已退出（15s 超时自动恢复 / 崩溃）→ 同步 UI 并停表
                if (_canvas.BuiltinOff) { _canvas.BuiltinOff = false; _canvas.BuiltinOffCountdown = null; _canvas.MarkDirty(); }
                _builtinCountdownTimer.Stop();
                return;
            }
            _canvas.BuiltinOff = true;
            _canvas.BuiltinOffCountdown = DisplayControl.BuiltinOffCountdown;
            _canvas.MarkDirty();
        };
        // 不自动启动：内建屏关闭后才 Start（见 OnBuiltinToggle）

        // 自动跟随引擎（移植月光）：每 2 秒读内建屏亮度，外接屏分步逼近。
        // 用户正在拖或还有待写目标的屏，本轮跳过（手动优先，对齐参考版 pollAutomaticBrightness 的 liveTargets 判断）。
        _autoFollow = new AutoFollowEngine
        {
            IsBusy = uuid =>
            {
                var scr = _canvas.Screens.FirstOrDefault(s => s.Uuid == uuid);
                if (scr is null) return false;
                return (_canvas.DraggingVcp != 0 && _canvas.DraggingScreen == scr.Id)
                    || HasLiveTarget(scr.Id, DisplayControl.VcpBrightness);
            },
        };

        // 屏幕页数据：3 秒刷新（只在展开且在屏幕页时读，DDC 读取较慢）
        _screensTimer = new DispatcherTimer(DispatcherPriority.Normal) { Interval = TimeSpan.FromSeconds(3) };
        _screensTimer.Tick += (_, _) => RefreshScreens();
        // 启停由 UpdateDemand 统一管（只在屏幕页可见时读 DDC）

        // 天气 UI 轮询计时器 —— **必须在这里创建，不能等到下面天气逻辑那段**。
        // UpdateDemand() 会启停它（时钟视图才轮询），而 UpdateDemand 在 LoadAndApplySettings()
        // 里就会被调用（常驻展开模式 → SetExpanded(true)），那要早于后面的天气代码。
        // 之前它创建在 583 行左右 → 构造期那次 UpdateDemand 必然抛 NullReferenceException，
        // 被 SetExpanded 的 catch 静默吞掉：每次启动都错一次，且 UpdateDemand 后半段
        // （屏幕页 / 自动跟随 / 天气的启停）在构造期全部没执行。Tick 订阅见下方天气逻辑。
        _weatherUiTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(4) };

        // 海岛假日·自动日夜：到点重算主题，并排程下一次
        _islandSwitchTimer = new DispatcherTimer(DispatcherPriority.Normal);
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
        _weatherTimer = new DispatcherTimer(DispatcherPriority.Normal) { Interval = TimeSpan.FromMinutes(5) };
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
        _clipsTimer = new DispatcherTimer(DispatcherPriority.Normal) { Interval = TimeSpan.FromSeconds(2) };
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

    private void ResizeCanvas()
    {
        Width = WinW;
        Height = WinH;
        // 直接走 AppKit 改 NSWindow 的 frame：以当前停靠屏与目标锚点换算 AppKit 全局左下角 Y 坐标，
        // 避免写死 Screens.Primary 或 Math.Max(0, ...) 导致副屏/底边停靠时闪跳回主屏顶边。
        try
        {
            if (TryGetNativeWindowHandle(this, out var h))
            {
                var scr = CurrentDockScreen() ?? Screens.Primary;
                if (scr is not null)
                {
                    var pos = _dockMoving ? Position : ComputeAnchoredPosition(_bodyW.Value, _bodyH.Value, scr);
                    var primary = Screens.Primary ?? scr;
                    double appKitY = primary.Bounds.Height - pos.Y - WinH;
                    MacInterop.SetWindowSize(h, pos.X, appKitY, WinW, WinH);
                    if (_alwaysOnTop)
                        MacInterop.SetWindowLevel(h, MacInterop.NsStatusWindowLevel,
                            _hideFullscreen ? MacInterop.CollectionHideInFullscreen : MacInterop.CollectionAlwaysOnTop);
                }
            }
        }
        catch (Exception ex) { Console.Error.WriteLine($"[mac] resize: {ex.GetType().Name}: {ex.Message}"); }
    }

    private PixelPoint ComputeAnchoredPosition(double rawBodyW, double rawBodyH, Screen? scrOverride = null)
    {
        var scr = scrOverride ?? CurrentDockScreen();
        if (scr is null) return Position;
        var work = scr.WorkingArea;
        double t = Math.Clamp(_settings.PosAlongEdge, 0.02, 0.98);
        double left = work.X, workTop = work.Y;
        double right = left + work.Width, bottom = workTop + work.Height;
        double top = scr.Bounds.Y;
        double bodyW = rawBodyW > 0 ? rawBodyW : (_bodyW.Target > 0 ? _bodyW.Target : _canvas.BodyRect.Width);
        double bodyH = rawBodyH > 0 ? rawBodyH : (_bodyH.Target > 0 ? _bodyH.Target : _canvas.BodyRect.Height);
        if (bodyW <= 0) bodyW = 82;
        if (bodyH <= 0) bodyH = 32;
        double bodyOffsetX = (WinW - bodyW) / 2;
        double bodyOffsetY = 0;   // 本体始终位于透明窗口顶部

        if (_settings.Edge == "free")
        {
            double compactRefH = CompactViewHeight(_canvas.View);
            var fb = DockDragPolicy.ComputeFreeBodyBounds(
                _settings.FreePosX, _settings.FreePosY,
                bodyW, bodyH, compactRefH,
                work.X, work.Y, work.Width, work.Height,
                padDip: 6.0);
            return new PixelPoint(
                (int)Math.Round(fb.Left - bodyOffsetX),
                (int)Math.Round(fb.Top - bodyOffsetY));
        }

        double centerX = left + (right - left) * t;
        double centerY = top + bodyH / 2;
        switch (_settings.Edge)
        {
            case "bottom": centerY = bottom - bodyH / 2; break;
            case "left":
                centerX = left + bodyW / 2;
                centerY = workTop + (bottom - workTop) * t;
                break;
            case "right":
                centerX = right - bodyW / 2;
                centerY = workTop + (bottom - workTop) * t;
                break;
        }
        return new PixelPoint(
            (int)Math.Round(centerX - bodyOffsetX - bodyW / 2),
            (int)Math.Round(centerY - bodyOffsetY - bodyH / 2));
    }

    /// <summary>
    /// 按设置里的停靠边和沿边比例摆放窗口（透明窗口比本体大，按本体中心算，不能用窗口外框代替）。
    /// 支持传入实时弹簧尺寸使底边/左右边/自由悬浮在展开动画中平滑内向展开，不会让展开面板伸出屏幕外。
    /// </summary>
    private void PositionTopCenter(double? liveBodyW = null, double? liveBodyH = null)
    {
        var scr = CurrentDockScreen();
        if (scr is null) return;
        double bw = liveBodyW ?? (_bodyW.Value > 0 ? _bodyW.Value : _bodyW.Target);
        double bh = liveBodyH ?? (_bodyH.Value > 0 ? _bodyH.Value : _bodyH.Target);
        var next = ComputeAnchoredPosition(bw, bh, scr);
        if (Position != next) Position = next;
    }

    private static string FormatScreenBounds(PixelRect bounds)
        => FormattableString.Invariant($"{bounds.X},{bounds.Y},{bounds.Width},{bounds.Height}");

    private static bool TryParseScreenBounds(string? spec, out PixelRect bounds)
    {
        bounds = default;
        if (string.IsNullOrWhiteSpace(spec)) return false;
        var parts = spec.Split(',', StringSplitOptions.TrimEntries);
        if (parts.Length != 4) return false;
        if (!int.TryParse(parts[0], System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out int x)
            || !int.TryParse(parts[1], System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out int y)
            || !int.TryParse(parts[2], System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out int w)
            || !int.TryParse(parts[3], System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out int h)
            || w <= 0 || h <= 0)
            return false;
        bounds = new PixelRect(x, y, w, h);
        return true;
    }

    /// <summary>胶囊该摆的那块屏：优先内存已停靠屏，否则按 TargetScreenBounds 匹配重启前副屏（拔掉自动回落主屏）。</summary>
    private Screen? CurrentDockScreen()
    {
        if (_dockScreen is { } docked)
        {
            foreach (var s in Screens.All)
                if (s.Equals(docked)) return s;
            _dockScreen = null;
        }
        if (TryParseScreenBounds(_settings.TargetScreenBounds, out var savedBounds))
        {
            foreach (var s in Screens.All)
            {
                if (s.Bounds == savedBounds)
                {
                    _dockScreen = s;
                    return s;
                }
            }
            var center = new PixelPoint(savedBounds.X + savedBounds.Width / 2, savedBounds.Y + savedBounds.Height / 2);
            foreach (var s in Screens.All)
            {
                if (s.Bounds.Contains(center))
                {
                    _dockScreen = s;
                    return s;
                }
            }
        }
        return Screens.Primary;
    }

    /// <summary>包含或最接近该屏幕坐标（点）的屏幕；无可用屏幕时返回 null。</summary>
    private Screen? ScreenAt(double x, double y)
    {
        if (!double.IsFinite(x) || !double.IsFinite(y)) return null;
        var point = new PixelPoint((int)Math.Round(x), (int)Math.Round(y));
        foreach (var s in Screens.All)
            if (s.Bounds.Contains(point)) return s;
        Screen? nearest = null;
        double bestDistSq = double.MaxValue;
        foreach (var s in Screens.All)
        {
            var b = s.Bounds;
            double cx = Math.Clamp(x, b.X, b.X + b.Width);
            double cy = Math.Clamp(y, b.Y, b.Y + b.Height);
            double dx = x - cx, dy = y - cy;
            double d2 = dx * dx + dy * dy;
            if (d2 < bestDistSq)
            {
                bestDistSq = d2;
                nearest = s;
            }
        }
        return nearest;
    }

    private bool _capsuleDragging;
    private bool _capsuleDragged;
    private Point _capsuleDragStart;
    private bool _dockMoveCandidate;
    private bool _dockMoving;
    private bool _dockMovingExpanded;
    private bool _lockedRightClickPending;
    private Point _dockGrabOffset;            // 指针相对本体中心的偏移（逻辑像素）：松手时本体中心落在指针减去它的地方
    private Point _dockStartWindowPointer;    // 起拖那一刻指针相对窗口的位置
    private Screen? _dockScreen;              // 上次拖动停下的屏幕；null = 主屏
    private IPointer? _dockPointer;
    private Point _lastHoverPos;
    private long _lastPluginPollMs;
    private int _pluginPolling;
    private int _frameTier = -1;

    private void BeginDockMoveCandidate(Point pos0, IPointer pointer, bool expanded)
    {
        _capsuleDragging = true;
        _capsuleDragged = false;
        _dockMoveCandidate = true;
        _dockMoving = false;
        _dockMovingExpanded = expanded;
        _capsuleDragStart = pos0;
        _hoverTimer.Stop();
        _dockPointer = pointer;
        _dockPointer.Capture(_canvas);
    }

    private bool TryStartDockMove(Point pos, Point windowPos)
    {
        if (!_dockMoveCandidate) return false;
        if (_dockMoving) return true;
        if (!DockDragPolicy.ShouldStart(_capsuleDragStart.X, _capsuleDragStart.Y, pos.X, pos.Y)) return false;

        // 拖动全程只用「窗口位置 + 指针相对窗口的位置」，两边都是逻辑像素（macOS 上 1 逻辑像素 = 1 点）。
        // 不用 PointToScreen：它交回来的坐标和 Window.Position 不保证是同一种单位，混用会让 Retina 上胶囊跑丢。
        _dockGrabOffset = pos - _canvas.BodyRect.Center;
        _dockStartWindowPointer = windowPos;
        _dockMoving = true;
        _capsuleDragged = true;
        _hoverTimer.Stop();
        if (!_dockMovingExpanded)
        {
            _bodyW.To(_bodyW.Target * DockDragPolicy.PickupScale, null, 1.0);
            _bodyH.To(_bodyH.Target * DockDragPolicy.PickupScale, null, 1.0);
        }
        Haptics.Alignment();
        WakeFrame();
        return true;
    }

    private void MoveDockTo(Point windowPos)
    {
        // windowPos 相对当前 Position：必须基于当前 Position 累加位移，避免相对起拖原点重复回弹闪动。
        var (nx, ny) = DockDragPolicy.StepWindowPosition(
            Position.X, Position.Y,
            windowPos.X, windowPos.Y,
            _dockStartWindowPointer.X, _dockStartWindowPointer.Y);
        if (nx != Position.X || ny != Position.Y)
            Position = new PixelPoint(nx, ny);
    }

    private void ResetCapsuleGesture()
    {
        bool restoreCollapsedSize = _dockMoving && !_dockMovingExpanded && !_expanded;
        _capsuleDragging = false;
        _capsuleDragged = false;
        _dockMoveCandidate = false;
        _dockMoving = false;
        _dockMovingExpanded = false;
        _lockedRightClickPending = false;
        _dockGrabOffset = default;
        _dockStartWindowPointer = default;
        _canvas.DragOffsetX = 0;
        _canvas.Pet.Spread = 0;
        _canvas.MarkDirty();
        if (restoreCollapsedSize)
        {
            _hoverGrow = false;
            var s = ViewSize(_canvas.View);
            _bodyW.To(s.W, null, SpringCloseRatio);
            _bodyH.To(s.H, null, SpringCloseRatio);
            WakeFrame();
        }
        var pointer = _dockPointer;
        _dockPointer = null;
        pointer?.Capture(null);
    }

    private void CompleteDockMove(Point windowPos)
    {
        if (!_dockMoving) { ResetCapsuleGesture(); return; }
        bool wasExpanded = _dockMovingExpanded;
        // 松手时本体中心在屏幕上的落点（点）。落在哪块屏就按哪块屏判定磁吸或自由坐标，拖到副屏就记住副屏。
        double centerX = Position.X + windowPos.X - _dockGrabOffset.X;
        double centerY = Position.Y + windowPos.Y - _dockGrabOffset.Y;
        _dockScreen = ScreenAt(centerX, centerY) ?? CurrentDockScreen() ?? Screens.Primary;
        var scr = CurrentDockScreen();
        if (scr is not null)
        {
            var work = scr.WorkingArea;   // 不含菜单栏和 Dock
            var compact = ViewSizeRaw(_canvas.View);
            FreeDropPlacement placement;
            if (wasExpanded)
            {
                double expW = _canvas.BodyRect.Width > 40 ? _canvas.BodyRect.Width : ExpandW;
                double expH = _canvas.BodyRect.Height > 40 ? _canvas.BodyRect.Height : ExpandHeight;
                double expLeft = centerX - expW * 0.5;
                double expTop = centerY - expH * 0.5;
                placement = DockDragPolicy.ResolveExpandedDropPlacement(
                    expLeft, expTop, expW, expH,
                    compact.W, compact.H,
                    work.X, work.Y, work.Width, work.Height,
                    snapDistanceDip: DockDragPolicy.EdgeSnapDistanceDip,
                    padDip: 6.0);
            }
            else
            {
                placement = DockDragPolicy.ResolveDropPlacement(
                    centerX, centerY,
                    compact.W, compact.H,
                    work.X, work.Y, work.Width, work.Height,
                    snapDistanceDip: DockDragPolicy.EdgeSnapDistanceDip,
                    padDip: 6.0);
            }
            _settings.Edge = placement.Edge;
            _settings.PosAlongEdge = placement.PosAlongEdge;
            _settings.FreePosX = placement.FreePosX;
            _settings.FreePosY = placement.FreePosY;
            _settings.TargetScreenBounds = FormatScreenBounds(scr.Bounds);
            _canvas.Edge = placement.Edge;
            _settings.RequestSave();
        }
        ResetCapsuleGesture();
        PositionTopCenter();
    }

    private void CancelDockMove()
    {
        bool restore = _dockMoving;
        ResetCapsuleGesture();
        if (restore) PositionTopCenter();
    }

    private void SetPositionLocked(bool locked)
    {
        if (locked && (_dockMoving || _dockMoveCandidate)) CancelDockMove();
        if (_settings.PositionLocked == locked) return;
        UpdateSetting(s => s.PositionLocked = locked);
    }

    private void ResetPositionToTopCenter()
    {
        if (_dockMoving || _dockMoveCandidate) CancelDockMove();
        _dockScreen = null;
        UpdateSetting(s =>
        {
            s.Edge = "top";
            s.PosAlongEdge = 0.5;
            s.FreePosX = 0.5;
            s.FreePosY = 0.08;
            s.PositionLocked = false;
            s.TargetScreenBounds = "";
        });
        _canvas.Edge = "top";
        PositionTopCenter();
        _canvas.MarkDirty();
    }

    private void UpdateMonitorPause(KeyModifiers modifiers)
    {
        bool paused = _expanded && _canvas.Page == "monitor" && modifiers.HasFlag(KeyModifiers.Control);
        if (_canvas.MonitorPaused == paused) return;
        _canvas.MonitorPaused = paused;
        _canvas.MarkDirty();
    }

    private void ResetMonitorInteraction()
    {
        bool dirty = _canvas.MonitorPaused;
        _canvas.ClearMonitorHover();
        _canvas.MonitorPaused = false;
        if (dirty) _canvas.MarkDirty();
    }

    private void ApplyPartUnderPointer(Point pos)
    {
        if (_canvas.IsCollapsedCountdownPoint(pos))
        {
            _canvas.Page = "monitor";
            _canvas.OpenCalendarSubView();
            return;
        }
        var pageId = Island.Core.Monitoring.MotionCoupling.PickExpandedPage(
            _canvas.View, pos.X - _canvas.BodyRect.X, _canvas.BodyRect.Width);
        if (_canvas.View is "media" || (_canvas.View == "combo" && pageId == "devices"))
            _canvas.Page = pageId!;
    }

    // ---------- 悬停展开（开 150ms / 关 350ms 防抖） ----------
    private void ArmHover(bool open, Point? pos = null, KeyModifiers modifiers = KeyModifiers.None)
    {
        if (pos is { } pt) _lastHoverPos = pt;
        // 展开方式分流（设置 › 行为 › 展开方式）：
        //   hover  = 悬停展开（默认）
        //   always = 常驻展开，悬停不参与
        //   never  = 只允许点开，悬停不展开也不收起
        if (_expandMode == "always" && !_petHoverOnly) return;
        // never（仅点击展开）：禁止悬停触发自动展开；若开启「长期小形象（悬停展开信息）」则放行悬停展开
        if (_expandMode == "never" && !_petHoverOnly && (open || !_expanded)) return;
        // 整条拖动或按住拖动键期间，既不悬停展开，也不因展开态拖动瞬时移出热区而误收起面板
        if (_dockMoving || _dockMoveCandidate)
        {
            _hoverOpen = _expanded;
            _hoverTimer.Stop();
            return;
        }
        if (open && DockDragPolicy.SuppressHoverOpen(_dockMoveCandidate, _dockMoving, modifiers.HasFlag(KeyModifiers.Alt)))
        {
            _hoverOpen = false;
            _hoverTimer.Stop();
            return;
        }
        // 若目标态与当前展开态一致，直接停掉防抖计时器（消除展开后每次 PointerMoved 反复重启计时器）
        if (open == _expanded)
        {
            _hoverOpen = open;
            _hoverTimer.Stop();
            return;
        }
        // 鼠标在窗口内每移动一下都会进来；意图没变就别重排定时器
        if (_hoverOpen == open && _hoverTimer.IsEnabled) return;
        _hoverOpen = open;
        _hoverTimer.Stop();
        _hoverTimer.Interval = TimeSpan.FromMilliseconds(open ? HoverOpenMs : HoverCloseMs);
        _hoverTimer.Start();
    }

    private void OnHoverTick(object? sender, EventArgs e)
    {
        _hoverTimer.Stop();
        if (_dockMoving || _dockMoveCandidate) return;
        if (_hoverOpen && !_expanded)
            ApplyPartUnderPointer(_lastHoverPos);
        SetExpanded(_hoverOpen);
    }

    // ---------- 弹簧参数（借鉴 NotchBar 的参数体系：不同动作不同手感） ----------
    // 展开：阻尼 0.76 → 有轻微回弹，"弹开"的感觉
    // 收起：阻尼 0.95 → 几乎不回弹，避免缩回去还在抖
    // 悬停微动：阻尼 0.68 → 明显回弹，"活了一下"
    private const double SpringOpenRatio = 0.76;
    private const double SpringCloseRatio = 0.95;
    private const double SpringHoverRatio = 0.68;
    private const double HoverGrowW = 12, HoverGrowH = 3;

    /// <summary>悬停时胶囊轻微长大（NotchBar 同款：宽 +12 / 高 +3），并给一次触觉反馈。</summary>
    private void ApplyHoverGrow(bool hovering)
    {
        if (_expanded) return;                 // 展开态不参与
        bool was = _hoverGrow;
        if (was == hovering) return;
        _hoverGrow = hovering;
        if (!_canvas.View.Equals("pet", StringComparison.Ordinal))
        {
            var s = ViewSize(_canvas.View);
            _bodyW.To(s.W + (hovering ? HoverGrowW : 0), null, SpringHoverRatio);
            _bodyH.To(s.H + (hovering ? HoverGrowH : 0), null, SpringHoverRatio);
            WakeFrame();
        }
        // 触觉反馈：只在"进入"时给一次，离开不给（NotchBar 同款 .alignment）
        if (hovering) Haptics.Alignment();
    }

    private bool _hoverGrow;

    private void SetExpanded(bool expanded)
    {
        if (_expanded == expanded) return;
        _expanded = expanded;
        _canvas.IsExpanded = expanded;
        if (!expanded) ResetMonitorInteraction();
        // 展开/收起要重新设采样需求：展开监控页才需要进程榜 / GPU / 频率，
        // 收起后就不该继续采（按需采样，省 ioreg 子进程和 DDC 总线占用）。
        // 之前漏了这里 → 展开监控页时需求还是 Collapsed（无 Processes）→ 应用榜永远是空的。
        // 【顺序】UpdateDemand() 放在宽度目标设置**之后**。
        // 历史事故：_weatherUiTimer 原先创建得比这里晚，UpdateDemand 启停它时抛
        // NullReferenceException，把后面的 _bodyW.To(ExpandW) 一起带走 → 弹簧目标停在
        // 收起宽度、面板画成小胶囊（"常驻展开不展开"）。该字段现已挪到 _screensTimer
        // 旁边创建，异常根因已除；下面的 try/catch 作为兜底保留 ——
        // 采样需求切换失败不该连累展开/收起本身。
        if (expanded)
        {
            _collapsedPetDetector.Reset();
            _canvas.Pet.Spread = 0;
            _bodyW.To(ExpandW, null, SpringOpenRatio);
            _bodyH.To(ExpandHeight, null, SpringOpenRatio);
        }
        else
        {
            if (_petHoverOnly && !_petDetached && _canvas.View != "pet")
                _canvas.View = "pet";
            else if (_petDetached && _canvas.View == "pet")
                _canvas.View = DesktopPetPolicy.ResolveEffectiveCompactView("pet", _lastNonPetCompactView, petDetached: true);
            var s = ViewSize(_canvas.View);
            _bodyW.To(s.W + (_hoverGrow ? HoverGrowW : 0), null, SpringCloseRatio);
            _bodyH.To(s.H + (_hoverGrow ? HoverGrowH : 0), null, SpringCloseRatio);
            StartPetCycle();   // 收起后恢复轮换计时
        }
        WakeFrame();
        // 采样需求切换失败不该连累展开/收起本身 —— 记日志继续。
        try { UpdateDemand(); }
        catch (Exception ex) { Console.Error.WriteLine($"[demand] set failed: {ex.GetType().Name}: {ex.Message}"); }
        // 收起面板：取消待写目标（对齐参考版 cancelLiveBrightness；已发出的那一次写入可能完成）
        if (!expanded) CancelLiveWrites();
        // 穿透仅对收起态生效：热键展开面板期间必须可交互（对齐 Windows 版 ClickThroughRule）
        ApplyClickThrough();
    }

    /// <summary>切页后展开高度要跟着变（不同页内容高度不同）。</summary>
    private void UpdateExpandHeight()
    {
        if (!_expanded) return;
        _bodyH.To(ExpandHeight, null, SpringOpenRatio);
        WakeFrame();
    }

    /// <summary>
    /// 按需采样（借鉴 BrimDeck ExpandedDemand + NotchBar 的 CombineLatest 采集开关）：
    /// UI 当前画什么才读什么、什么不可见就完全不采集。
    ///
    /// - 收起态胶囊：CPU/内存/网速/磁盘/温度/电量（Collapsed 集）
    /// - 展开到监控页：+ 进程榜 / GPU / CPU 频率
    /// - 剪贴板页：只监听剪贴板，不读系统监控的进程/GPU
    /// - 屏幕页：只读 DDC，不跑自动跟随引擎（它每 2 秒读一次设置 + 起 DDC 子进程）
    /// - 天气轮询：只在时钟视图时跑
    /// </summary>
    /// <summary>
    /// 重建每屏的色温档位列表。显示器厂商的预设索引不统一（实测 DELL U3225QE 有效的是
    /// 1/4/5/6/8/9/11/12，2/3/7/10 会被拒绝；12 = 用户自定义），所以给一组候选；
    /// 写失败会如实提示「该显示器不支持此档」，不会假装成功。
    /// </summary>
    private void RebuildColorTempOptions()
    {
        _canvas.ScreenColorTempValues.Clear();
        foreach (var sc in _canvas.Screens)
        {
            if (sc.Builtin || sc.ColorTempPreset is null) continue;
            int cur = sc.ColorTempPreset.Value;
            var list = new List<int> { 1, 4, 5, 6, 8, 9, 11, 12 };
            if (!list.Contains(cur)) list.Insert(0, cur);   // 读到的是别的索引时也显示出来
            _canvas.ScreenColorTempValues[sc.Id] = list.ToArray();
        }
    }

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

        // 媒体控制与律动频谱：展开媒体页、收起媒体胶囊或宠物开启情境联动且可见时按需启用
        bool petMediaWanted = _settings.PetContextReactEnabled
            && ((!expanded && view == "pet") || (expanded && page == "monitor" && _canvas.IsPetSubViewOpen));
        _media.SetWanted((expanded && page == "media") || (!expanded && view == "media") || petMediaWanted);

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

    private bool IsImeToastSuppressed()
    {
        if (!IsVisible) return true;
        if (_hideFullscreen && _alwaysOnTop && OperatingSystem.IsMacOS()
            && TryGetNativeWindowHandle(this, out var h)
            && MacImeWatcher.IsWindowOccluded(h))
            return true;
        return false;
    }

    private void ShowTransientToast(TransientToastEvent ev, int durationMs = 1500)
    {
        if (_expanded) return;
        _canvas.TransientToast = ev;
        _canvas.MarkDirty();
        WakeFrame();
        if (_toastClearTimer is null)
        {
            _toastClearTimer = new DispatcherTimer(DispatcherPriority.Normal);
            _toastClearTimer.Tick += (_, _) =>
            {
                _toastClearTimer.Stop();
                _canvas.TransientToast = null;
                _canvas.MarkDirty();
                WakeFrame();
            };
        }
        _toastClearTimer.Stop();
        _toastClearTimer.Interval = TimeSpan.FromMilliseconds(Math.Clamp(durationMs, 800, 6000));
        _toastClearTimer.Start();
    }

    // ---------- 倒计时 / 番茄钟控制 ----------
    private void StartCountdownMinutes(int minutes)
    {
        int clamped = Math.Clamp(minutes, CountdownTimerEngine.MinPresetMinutes, CountdownTimerEngine.MaxPresetMinutes);
        if (!_countdown.StartMinutes(clamped)) return;
        UpdateSetting(s => s.LastTimerMinutes = clamped);
        _canvas.Countdown = _countdown.GetSnapshot();
        SyncPetCompanionState(updateContext: true);
        RefreshCollapsedWidth();
        _canvas.MarkDirty();
        WakeFrame();
    }

    private void ToggleCountdownPause()
    {
        if (!_countdown.TogglePauseResume()) return;
        _canvas.Countdown = _countdown.GetSnapshot();
        SyncPetCompanionState(updateContext: true);
        _canvas.MarkDirty();
        WakeFrame();
    }

    private void ResetCountdown()
    {
        _canvas.Countdown = _countdown.Reset();
        SyncPetCompanionState(updateContext: true);
        RefreshCollapsedWidth();
        _canvas.MarkDirty();
        WakeFrame();
    }

    private void AcknowledgeCountdown()
    {
        _canvas.Countdown = _countdown.Acknowledge();
        SyncPetCompanionState(updateContext: true);
        RefreshCollapsedWidth();
        _canvas.MarkDirty();
        WakeFrame();
    }

    private void RestartCountdown()
    {
        _canvas.Countdown = _countdown.RestartLast();
        SyncPetCompanionState(updateContext: true);
        RefreshCollapsedWidth();
        _canvas.MarkDirty();
        WakeFrame();
    }

    // ---------- 虚拟宠物伙伴情境、互动与持久化 ----------
    private PetContextInput BuildPetContextInput()
    {
        var snap = _lastMonitorSnapshot ?? _canvas.Snapshot;
        int? battPct = snap?.BatteryPercent is double bp ? (int)Math.Round(bp) : null;
        bool battCharging = snap?.BatteryCharging ?? false;
        var cd = _countdown.GetSnapshot();
        return new PetContextInput(
            CpuTemp: snap?.CpuTemp,
            DiskActive: OperatingSystem.IsMacOS() ? 0 : (snap?.DiskUsagePercent ?? 0),
            IsMediaPlaying: _canvas.Media.IsPlaying,
            IsCountdownRunning: cd.IsRunning,
            IsCountdownFinished: cd.IsFinished,
            BatteryPercent: battPct,
            IsBatteryCharging: battCharging,
            HourOfDay: DateTime.Now.Hour);
    }

    private void SyncPetCompanionState(bool updateContext)
    {
        string acc = _settings.PetAccessory;
        bool bubbleOn = _settings.PetBubbleEnabled;
        var state = updateContext
            ? _petEngine.UpdateContext(BuildPetContextInput(), _settings.PetContextReactEnabled, bubbleOn, acc)
            : _petEngine.GetSnapshot(bubbleOn, acc);
        _canvas.ConfiguredPetAccessory = acc;
        _canvas.PetBubbleSuppressed = IsImeToastSuppressed();
        _canvas.PetState = state;
        SyncDesktopPetState(state);
        if (state.Bubble.Active != _petBubbleWasActive)
        {
            _petBubbleWasActive = state.Bubble.Active;
            _canvas.MarkDirty();
            WakeFrame();
        }
    }

    private void TriggerPetAction(PetActionKind kind)
    {
        bool isContextEvent = kind is PetActionKind.ClipboardCopy or PetActionKind.ImeSwitch or PetActionKind.BatteryPlugged;
        if (isContextEvent && !_settings.PetContextReactEnabled) return;

        _petEngine.TriggerAction(kind);
        string? reactKind = kind switch
        {
            PetActionKind.Poke => "surprise",
            PetActionKind.PetStroke => "purr",
            PetActionKind.Feed => "feed",
            PetActionKind.Play => "play",
            PetActionKind.ClipboardCopy or PetActionKind.ImeSwitch when _settings.PetContextReactEnabled => "peek",
            PetActionKind.CountdownDone when _settings.PetContextReactEnabled => "play",
            _ => null,
        };
        if (reactKind is not null)
        {
            _canvas.Pet.React(reactKind);
            _desktopPetWindow?.React(reactKind);
        }
        SyncPetCompanionState(updateContext: false);
        _canvas.MarkDirty();
        WakeFrame();
    }

    private void SchedulePetSave()
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (_petSaveTimer is null)
            {
                _petSaveTimer = new DispatcherTimer(DispatcherPriority.Background)
                {
                    Interval = TimeSpan.FromMilliseconds(1500),
                };
                _petSaveTimer.Tick += (_, _) =>
                {
                    _petSaveTimer.Stop();
                    _ = _petStore.SaveAsync(_petEngine);
                };
            }
            _petSaveTimer.Stop();
            _petSaveTimer.Start();
        });
    }

    private void SetPetStyle(string st)
    {
        _canvas.Pet.Style = st;
        _canvas.MarkDirty();
        UpdateSetting(s => s.PetStyle = st);
        SyncDesktopPetState();
    }

    private void SetPetColor(string c)
    {
        _canvas.Pet.ColorTheme = c;
        _canvas.MarkDirty();
        UpdateSetting(s => s.PetColor = c);
        SyncDesktopPetState();
    }

    private void SetPetAccessory(string accessory)
    {
        string norm = Array.IndexOf(Island.App.Services.Settings.PetAccessoryValues, accessory) >= 0 ? accessory : "auto";
        _settings.PetAccessory = norm;
        UpdateSetting(s => s.PetAccessory = norm);
        SyncPetCompanionState(updateContext: false);
        _canvas.MarkDirty();
        WakeFrame();
    }

    private void SetPetBubbleEnabled(bool enabled)
    {
        _settings.PetBubbleEnabled = enabled;
        UpdateSetting(s => s.PetBubbleEnabled = enabled);
        SyncPetCompanionState(updateContext: false);
        _canvas.MarkDirty();
        WakeFrame();
    }

    private void SetPetContextReactEnabled(bool enabled)
    {
        _settings.PetContextReactEnabled = enabled;
        UpdateSetting(s => s.PetContextReactEnabled = enabled);
        SyncPetCompanionState(updateContext: true);
        UpdateDemand();
        _canvas.MarkDirty();
        WakeFrame();
    }

    // ---------- 桌面独立悬浮宠物生命周期与磁吸收回 ----------

    private DockRect GetCapsuleScreenRect()
    {
        // 展开态或收起弹簧尚未落定时，按收起态目标胶囊尺寸与停靠锚点计算磁吸区，
        // 防止把 560×455 的展开面板当成磁吸收回区而误吸刚拖出的桌面宠。
        if (_expanded || !_bodyW.AtRest || !_bodyH.AtRest)
        {
            string compactView = DesktopPetPolicy.ResolveEffectiveCompactView(_canvas.View, _lastNonPetCompactView, _petDetached);
            var compactSize = ViewSizeRaw(compactView);
            var anchored = ComputeAnchoredPosition(compactSize.W, compactSize.H);
            double cw = Math.Max(40, compactSize.W);
            double ch = Math.Max(24, compactSize.H);
            return new DockRect(anchored.X + (WinW - cw) * 0.5, anchored.Y, cw, ch);
        }
        var body = _canvas.BodyRect;
        if (body.Width > 1 && body.Height > 1)
            return new DockRect(Position.X + body.X, Position.Y + body.Y, body.Width, body.Height);
        double w = Math.Max(40, _bodyW.Value > 1 ? _bodyW.Value : _bodyW.Target);
        double h = Math.Max(24, _bodyH.Value > 1 ? _bodyH.Value : _bodyH.Target);
        return new DockRect(Position.X + (WinW - w) * 0.5, Position.Y, w, h);
    }

    private void SyncDesktopPetState(PetStateSnapshot? stateOverride = null)
    {
        if (_desktopPetWindow is null) return;
        var st = stateOverride ?? _canvas.PetState;
        _desktopPetWindow.SyncState(
            st,
            _canvas.Palette,
            _canvas.Pet.Style,
            _canvas.Pet.ColorTheme,
            _canvas.Snapshot?.CpuTemp,
            OperatingSystem.IsMacOS() ? 0 : (_canvas.Snapshot?.DiskUsagePercent ?? 0),
            _settings.PetBubbleEnabled);
    }

    private void SetPetDetached(bool detached, Point? dragCursorScreen = null, bool showWelcomeBack = false, bool fromSettings = false)
    {
        // 遵守 [ui/shared-settings-early-return]：不因 _settings.PetDetached 已被设置页改写而早退跳过窗口启停
        _settings.PetDetached = detached;
        UpdateSetting(s => s.PetDetached = detached);
        _petDetached = detached;
        _canvas.PetDetached = detached;

        if (detached)
        {
            _preDetachCompactView = _canvas.View;
            _cycleTimer.Stop();
            string eff = DesktopPetPolicy.ResolveEffectiveCompactView(_canvas.View, _lastNonPetCompactView, petDetached: true);
            if (!string.Equals(_canvas.View, eff, StringComparison.Ordinal))
                SetView(eff);

            if (_desktopPetWindow is null)
            {
                _desktopPetWindow = CreateDesktopPetWindow();
                SyncDesktopPetState();
                if (dragCursorScreen is { } cur)
                {
                    // 先预设外部拖拽态与光标落位再 Show()，消除 Opened 读旧坐标闪帧
                    _desktopPetWindow.BeginExternalDrag(cur);
                    _desktopPetWindow.Show();
                }
                else
                {
                    _desktopPetWindow.ApplySavedPlacement(_settings.DesktopPetPosX, _settings.DesktopPetPosY, _settings.DesktopPetScreenBounds);
                    _desktopPetWindow.Show();
                }
            }
            else
            {
                SyncDesktopPetState();
                if (dragCursorScreen is { } cur) _desktopPetWindow.BeginExternalDrag(cur);
                if (!_desktopPetWindow.IsVisible) _desktopPetWindow.Show();
            }

            _desktopPetWindow.PollFullscreenOcclusion();
        }
        else
        {
            ReleaseExternalPetDragPointer();
            _externalPetDragActive = false;
            var old = _desktopPetWindow;
            _desktopPetWindow = null;
            if (old is not null)
            {
                try { old.Close(); } catch { }
            }

            if (_petHoverOnly || showWelcomeBack || string.Equals(_preDetachCompactView, "pet", StringComparison.OrdinalIgnoreCase))
            {
                SetView("pet");
            }
            else
            {
                StartPetCycle();
            }

            if (showWelcomeBack)
            {
                _petEngine.TriggerAction(PetActionKind.PetStroke, customHint: "欢迎回来 ♥");
                _canvas.Pet.React("purr");
                SyncPetCompanionState(updateContext: false);
            }
        }

        _canvas.MarkDirty();
        WakeFrame();
        if (!fromSettings) _settingsWin?.RebuildUi();
    }

    private DesktopPetWindow CreateDesktopPetWindow()
    {
        var host = new DesktopPetWindow.Host
        {
            GetCapsuleScreenRect = GetCapsuleScreenRect,
            TriggerPetAction = TriggerPetAction,
            DockBackRequested = () => SetPetDetached(false, showWelcomeBack: true),
            OpenPetCompanion = () =>
            {
                UserPickedPage("monitor");
                _canvas.OpenPetSubView();
                SetExpanded(true);
                Activate();
            },
            SavePlacement = (nx, ny, bounds) =>
            {
                double cx = double.IsFinite(nx) ? Math.Clamp(nx, 0.0, 1.0) : DesktopPetPolicy.DefaultPosX;
                double cy = double.IsFinite(ny) ? Math.Clamp(ny, 0.0, 1.0) : DesktopPetPolicy.DefaultPosY;
                UpdateSetting(s =>
                {
                    s.DesktopPetPosX = cx;
                    s.DesktopPetPosY = cy;
                    s.DesktopPetScreenBounds = bounds ?? "";
                });
            },
            SetSize = sz => SetDesktopPetSize(sz),
            SetStroll = on => SetDesktopPetStroll(on),
            SetAlwaysOnTop = on => SetDesktopPetAlwaysOnTop(on),
            SetPetStyle = SetPetStyle,
            SetPetColor = SetPetColor,
            SetPetAccessory = SetPetAccessory,
            GetConfiguredAccessory = () => _settings.PetAccessory,
            GetPetBubbleEnabled = () => _settings.PetBubbleEnabled,
        };
        return new DesktopPetWindow(
            host,
            _canvas.Palette,
            _settings.DesktopPetSize,
            _settings.DesktopPetStroll,
            _settings.DesktopPetAlwaysOnTop,
            _hideFullscreen,
            _hideInScreenshots);
    }

    private void SetDesktopPetSize(string size, bool fromSettings = false)
    {
        string norm = DesktopPetPolicy.NormalizeSize(size);
        _settings.DesktopPetSize = norm;
        UpdateSetting(s => s.DesktopPetSize = norm);
        _desktopPetWindow?.ApplyAppearance(norm, _settings.DesktopPetStroll, _settings.DesktopPetAlwaysOnTop, _hideFullscreen, _hideInScreenshots);
        if (!fromSettings) _settingsWin?.RebuildUi();
    }

    private void SetDesktopPetStroll(bool enabled, bool fromSettings = false)
    {
        _settings.DesktopPetStroll = enabled;
        UpdateSetting(s => s.DesktopPetStroll = enabled);
        _desktopPetWindow?.ApplyAppearance(_settings.DesktopPetSize, enabled, _settings.DesktopPetAlwaysOnTop, _hideFullscreen, _hideInScreenshots);
        if (!fromSettings) _settingsWin?.RebuildUi();
    }

    private void SetDesktopPetAlwaysOnTop(bool enabled, bool fromSettings = false)
    {
        _settings.DesktopPetAlwaysOnTop = enabled;
        UpdateSetting(s => s.DesktopPetAlwaysOnTop = enabled);
        _desktopPetWindow?.ApplyAppearance(_settings.DesktopPetSize, _settings.DesktopPetStroll, enabled, _hideFullscreen, _hideInScreenshots);
        if (!fromSettings) _settingsWin?.RebuildUi();
    }

    private void BeginExternalPetDragHandoff(Point screenCursorDip, IPointer? pointer)
    {
        _hoverTimer.Stop();
        _hoverOpen = false;
        _canvas.PointerNear = false;
        ApplyHoverGrow(false);
        if (_expanded)
            SetExpanded(false);

        _externalPetDragActive = true;
        _externalPetDragPointer = pointer;
        try { pointer?.Capture(_canvas); } catch { }
        Haptics.Alignment();
        SetPetDetached(true, dragCursorScreen: screenCursorDip);
    }

    private void FinishExternalPetDrag(Point screenCursorDip)
    {
        _externalPetDragActive = false;
        ReleaseExternalPetDragPointer();
        _petStagePointer = null;
        _desktopPetWindow?.EndExternalDrag(screenCursorDip);
    }

    private void CancelExternalPetDrag()
    {
        _externalPetDragActive = false;
        ReleaseExternalPetDragPointer();
        _petStagePointer = null;
        _desktopPetWindow?.CancelExternalDrag();
    }

    private void ReleaseExternalPetDragPointer()
    {
        var p = _externalPetDragPointer;
        _externalPetDragPointer = null;
        try { p?.Capture(null); } catch { }
    }

    private void CancelAltDetachCandidate()
    {
        _altDetachCandidate = false;
        var p = _altDetachPointer;
        _altDetachPointer = null;
        try { p?.Capture(null); } catch { }
        _canvas.Pet.Spread = 0;
        _canvas.MarkDirty();
    }

    private void SetImeToastEnabled(bool enabled)
    {
        // 遵守 [ui/shared-settings-early-return]：无条件同步监听器与持久化
        _imeWatcher.SetEnabled(enabled);
        if (!enabled)
        {
            _toastClearTimer?.Stop();
            _canvas.TransientToast = null;
        }
        UpdateSetting(s => s.ImeToastEnabled = enabled);
    }

    private void SetPeripheralLowBatteryPercent(int percent)
    {
        int clamped = Math.Clamp(percent, 5, 50);
        _peripheralAlerts.Reset();
        _canvas.PeripheralLowBatteryPercent = clamped;
        UpdateSetting(s => s.PeripheralLowBatteryPercent = clamped);
        _canvas.MarkDirty();
    }

    private void SetQuotaThresholds(int warningPercent, int criticalPercent)
    {
        int warn = Math.Clamp(warningPercent, 30, 95);
        int minCrit = Math.Min(99, Math.Max(50, warn + 5));
        int crit = Math.Clamp(criticalPercent, minCrit, 99);
        _quotaCriticalAlerted.Clear();
        _aiQuota.SetSeverityThresholds(warn, crit);
        UpdateSetting(s =>
        {
            s.QuotaWarningPercent = warn;
            s.QuotaCriticalPercent = crit;
        });
        SyncMacAiQuotaDisplay();
        _canvas.MarkDirty();
    }

    private bool _petHoverOnly;
    private int _petPhaseSec = PetPhaseSec;
    private int _infoPhaseSec = ComboPhaseSec;

    // ---------- 小形象 ⇄ 信息胶囊轮换 ----------
    private void StartPetCycle()
    {
        _cycleTimer.Stop();
        // 宠物已拖出到桌面、长期小形象模式或自动循环关闭 → 不轮换到 pet 相位，防止双份重复宠物
        if (_petDetached || _petHoverOnly || !_autoCycle)
        {
            Console.Error.WriteLine($"[cycle] StartPetCycle skipped: detached={_petDetached} petHoverOnly={_petHoverOnly} autoCycle={_autoCycle} (view={_canvas.View})");
            return;
        }
        if (_canvas.View is not ("pet" or "combo")) return;
        int sec = _canvas.View == "pet" ? Math.Clamp(_petPhaseSec, 3, 300) : Math.Clamp(_infoPhaseSec, 3, 300);
        _cycleTimer.Interval = TimeSpan.FromSeconds(sec);
        _cycleTimer.Start();
        Console.Error.WriteLine($"[cycle] started: view={_canvas.View} interval={sec}s");
    }

    private void CycleCompact()
    {
        if (_expanded) { StartPetCycle(); return; }
        if (_petDetached || _petHoverOnly || !_autoCycle)
        {
            _cycleTimer.Stop();
            return;
        }
        if (_canvas.View is not ("pet" or "combo")) { _cycleTimer.Stop(); return; }
        string autoNext = _canvas.View == "pet" ? "combo" : "pet";
        Console.Error.WriteLine($"[cycle] auto-change {_canvas.View} → {autoNext}");
        SetView(autoNext);
    }

    private void SetPetHoverOnlyMode(bool on)
    {
        _petHoverOnly = on;
        UpdateSetting(s => s.PetHoverOnly = on);
        if (on)
        {
            _cycleTimer.Stop();
            if (_expanded && _expandMode == "always")
            {
                _expandMode = "hover";
                UpdateSetting(s => s.ExpandMode = "hover");
                SetExpanded(false);
            }
            if (!_petDetached) SetView("pet");
        }
        else
        {
            StartPetCycle();
        }
    }

    /// <summary>
    /// 用户主动切换收起视图：落盘 CompactView。
    /// 自动循环**开启**时：只切过去，循环继续（下一拍又切走）——
    /// 用户想「一直停在这个视图」应该去关自动轮换，而不是靠这里的隐式副作用。
    /// 自动循环**关闭**时：钉死（CompactViewPinned=true），不再被自动轮换改动。
    /// 所有入口（滚轮 / 托盘菜单 / 快捷键 D）都走这里，避免只改 UI 不保存。
    /// </summary>
    private void UserPickedView(string view)
    {
        Console.Error.WriteLine($"[cycle] UserPickedView {_canvas.View} → {view}");
        SetView(view);
        if (_autoCycle)
        {
            // 循环继续：重新按新视图的时长起计时（pet 10s / combo 30s）
            StartPetCycle();
            UpdateSetting(s => { s.CompactView = view; s.CompactViewPinned = false; });
        }
        else
        {
            _viewPinned = true;
            _cycleTimer.Stop();           // 用户明确选了，且不开自动轮换 → 钉死
            UpdateSetting(s => { s.CompactView = view; s.CompactViewPinned = true; });
        }
    }

    /// <summary>用户主动切换展开页：落盘 LastPage。</summary>
    private void UserPickedPage(string page)
    {
        _canvas.Page = page;
        if (page != "monitor") ResetMonitorInteraction();
        UpdateDemand();
        UpdateExpandHeight();
        _canvas.MarkDirty();
        UpdateSetting(s => s.LastPage = page);
    }

    // ---------- 温度 / 电量告警（2026-12-08 补齐：此前 macOS 版没有告警能力）----------
    /// <summary>判定与防抖在 Core，与 Windows 版共用同一份语义。</summary>
    private readonly AlertEvaluator _alertEvaluator = new();
    private readonly PeripheralAlertEvaluator _peripheralAlerts = new();
    private readonly List<McpAlertRecord> _mcpAlerts = new(McpStateStore.MaxAlerts + 2);
    private DateTime _lastMcpSaveUtc = DateTime.MinValue;
    private McpHardwareStatus? _lastMcpHardware;
    private MonitorSnapshot? _lastMonitorSnapshot;
    private long _mcpSaveSeq;

    private void MaybePersistMcpState(MonitorSnapshot? s, bool force)
    {
        if (!_settings.McpEnabled || s is null) return;
        var nowUtc = DateTime.UtcNow;
        if (!force && (nowUtc - _lastMcpSaveUtc).TotalSeconds < 5) return;
        _lastMcpSaveUtc = nowUtc;

        var hw = McpStateStore.MergeHardware(_lastMcpHardware, s);
        _lastMcpHardware = hw;
        var ai = McpStateStore.FromAiQuotas(_aiQuota.GetSnapshots());
        var alertsCopy = new List<McpAlertRecord>(_mcpAlerts);
        long seq = System.Threading.Interlocked.Increment(ref _mcpSaveSeq);
        _ = Task.Run(() => McpStateStore.Save(new McpStateSnapshot
        {
            Hardware = hw,
            AiQuotas = ai,
            RecentAlerts = alertsCopy,
        }, sequence: seq));
    }

    private void RecordMcpAlert(McpAlertRecord rec, MonitorSnapshot? snap)
    {
        if (_mcpAlerts.Count > 0 && string.Equals(_mcpAlerts[^1].Kind, rec.Kind, StringComparison.Ordinal)
            && (rec.TimestampUtc - _mcpAlerts[^1].TimestampUtc).TotalMinutes < 10)
        {
            _mcpAlerts[^1] = rec;
        }
        else
        {
            _mcpAlerts.Add(rec);
            if (_mcpAlerts.Count > McpStateStore.MaxAlerts) _mcpAlerts.RemoveAt(0);
        }
        MaybePersistMcpState(snap ?? _lastMonitorSnapshot, force: true);
    }

    /// <summary>告警展示时长：与 Windows 版浮条一致（4 秒）。到期把 <see cref="IslandCanvas.Alert"/> 置 null。</summary>
    private DispatcherTimer? _alertClearTimer;

    private void CheckPeripheralAlerts(IReadOnlyList<DeviceBattery.Device> devices)
    {
        if (!_settings.BatteryAlertEnabled)
        {
            _peripheralAlerts.Reset();
            return;
        }
        if (_expanded) return;
        int periphThreshold = Math.Clamp(_settings.PeripheralLowBatteryPercent, 5, 50);
        foreach (var device in devices)
        {
            if (device.Kind == "内置") continue;   // 本机电池由 OnSnapshot 的 AlertEvaluator 负责
            var level = _peripheralAlerts.Evaluate(
                device.HistoryKey, device.Percent, device.Charging,
                threshold: periphThreshold,
                tiered: _settings.BatteryAlertTiered);
            if (level == PeripheralAlertLevel.None) continue;
            var alertEv = new AlertEvent(AlertKind.LowBattery, device.Percent, DateTime.UtcNow, device.Name);
            RecordMcpAlert(McpStateStore.FromAlert(alertEv, periphThreshold, _lastMonitorSnapshot?.TopProcesses), _lastMonitorSnapshot);
            ShowAlertBadge(alertEv);
            Console.Error.WriteLine($"[alert] peripheral {device.Name} = {device.Percent}% ({level}, threshold={periphThreshold}%)");
        }
    }

    private void ShowAlertBadge(AlertEvent ev)
    {
        _canvas.Alert = ev;
        if (_canvas.View == "pet") _canvas.Pet.React("surprise");
        // 4 秒后清除。独立计时器，不碰 _cycleTimer / View / 弹簧宽度
        if (_alertClearTimer is null)
        {
            _alertClearTimer = new DispatcherTimer(DispatcherPriority.Normal) { Interval = TimeSpan.FromSeconds(4) };
            _alertClearTimer.Tick += (_, _) =>
            {
                _alertClearTimer.Stop();
                _canvas.Alert = null;
            };
        }
        _alertClearTimer.Stop();
        _alertClearTimer.Start();
    }

    /// <summary>评估本次采样并决定是否弹告警。必须在 OnSnapshot 的早退 return 之前调用。</summary>
    private void CheckAlerts(MonitorSnapshot s)
    {
        _lastMonitorSnapshot = s;
        // 展开态不推进冷却计时，否则命中会被静默吞掉且收起后 5 分钟内不再补弹。
        if (_expanded) return;

        var ev = _alertEvaluator.Evaluate(
            cpuTemp: s.CpuTemp,
            gpuTemp: s.GpuTemp,
            batteryPercent: s.BatteryPercent,
            batteryOnExternalPower: s.BatteryOnExternalPower,
            tempEnabled: _settings.TempAlertEnabled,
            tempThreshold: _settings.TempAlertThreshold,
            batteryEnabled: _settings.BatteryAlertEnabled,
            batteryThreshold: _settings.BatteryAlertThreshold,
            now: DateTime.UtcNow);
        if (ev is null) return;

        bool isTemp = ev.Kind == AlertKind.HighTemperature;
        RecordMcpAlert(McpStateStore.FromAlert(ev, isTemp ? _settings.TempAlertThreshold : _settings.BatteryAlertThreshold, s.TopProcesses), s);
        ShowAlertBadge(ev);
        Console.Error.WriteLine($"[alert] {ev.Kind} = {AlertEvaluator.FormatValue(ev.Kind, ev.Value)}（阈值判定命中）");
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
        // 四档帧节奏：弹簧运动 8ms (120Hz ProMotion) / 活跃互动与律动 33ms (30fps) / 小形象慢呼吸 100ms (10fps) / 静止 250ms
        bool busy = springMoving || petVisible || mediaLive || _canvas.Dirty;
        int tier = springMoving ? 3 : (petActive || mediaLive) ? 2 : petVisible ? 1 : 0;
        if (tier != _frameTier)
        {
            _frameTier = tier;
            _frame.Interval = tier == 3 ? TimeSpan.FromMilliseconds(8)
                            : tier == 2 ? TimeSpan.FromMilliseconds(33)
                            : tier == 1 ? TimeSpan.FromMilliseconds(100)
                            : TimeSpan.FromMilliseconds(250);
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
    private void RefreshCollapsedWidth()
    {
        if (_expanded) return;
        var s = ViewSize(_canvas.View);
        _bodyW.To(s.W + (_hoverGrow ? HoverGrowW : 0), null, SpringHoverRatio); 
        _canvas.MarkDirty();
    }

    private static readonly string[] Views = { "clock", "combo", "dash", "ai", "media", "pet" };

    /// <summary>按步进切换下一个收起视图：宠物已分离到桌面时跳过 "pet" 防止从 media 切向 pet 卡死循环。</summary>
    private string NextCompactView(string current, int delta)
    {
        int n = Views.Length;
        int idx = Array.IndexOf(Views, current);
        if (idx < 0) idx = 0;
        int step = delta >= 0 ? 1 : -1;
        for (int tries = 0; tries < n; tries++)
        {
            idx = (idx + step + n) % n;
            if (_petDetached && Views[idx] == "pet") continue;
            return Views[idx];
        }
        return "combo";
    }

    private void OnWheel(object? sender, PointerWheelEventArgs e)
    {
        // 展开态：剪贴板页用滚轮滚动列表，额度页滚轮翻页
        if (_expanded)
        {
            if (_canvas.Page == "clips" && _canvas.ScrollClips(e.Delta.Y * 40))
                e.Handled = true;
            else if (_canvas.Page == "quota" && _canvas.ScrollQuotaPage(e.Delta.Y))
                e.Handled = true;
            return;
        }
        UserPickedView(NextCompactView(_canvas.View, e.Delta.Y > 0 ? -1 : 1));
    }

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
                if (c.Kind == ClipKind.Image && c.Image is { } png)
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

    // ---------- 每屏「自动色温」开关持久化（按 UUID，屏幕 Id 重启后会变） ----------
    /// <summary>某屏自动色温是否开（从 settings 的 "UUID:1,UUID:0" 串里读）。</summary>
    private static bool ReadAutoColor(string spec, string uuid)
    {
        foreach (var part in spec.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            int cut = part.LastIndexOf(':');
            if (cut > 0 && part[..cut] == uuid) return part[(cut + 1)..] == "1";
        }
        return false;
    }

    /// <summary>把某屏自动色温开关写进 settings（保留其它屏）。</summary>
    private static string WriteAutoColor(string spec, string uuid, bool on)
    {
        var pairs = spec.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(p => !p.StartsWith(uuid + ":", StringComparison.Ordinal)).ToList();
        pairs.Add($"{uuid}:{(on ? 1 : 0)}");
        return string.Join(",", pairs);
    }

    /// <summary>刷新屏幕后，按 UUID 把已保存的自动色温开关状态填回画布（屏幕 Id 已变也能对上）。</summary>
    private void RestoreAutoColorState()
    {
        try
        {
            var spec = _settings.AutoColorByScreen;
            _canvas.ScreenAutoColorState.Clear();
            foreach (var s in _canvas.Screens)
                _canvas.ScreenAutoColorState[s.Id] = ReadAutoColor(spec, s.Uuid);
        }
        catch (Exception ex) { Console.Error.WriteLine($"[settings] aut color restore: {ex.Message}"); }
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
    private void ShowClipDetail(ClipItem item)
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

    /// <summary>
    private List<LunarSettings.ScreenSetting> _lunarMenuCache = new();
    private DateTime _lunarMenuReadAt = DateTime.MinValue;

    /// <summary>
    /// 动态重建"屏幕设置"菜单：每块屏幕列出自动跟随开关 + 亮度范围档位。
    /// 菜单 Opening 是同步事件，不能在里面等 plutil 子进程（之前每次右键托盘冻结一下）。
    /// 策略：先用 2 秒内的缓存立即建菜单；过期则后台读、读完再重建一次。
    /// </summary>
    private void RebuildLunarSettingsMenu(NativeMenu menu)
    {
        bool fresh = (DateTime.Now - _lunarMenuReadAt).TotalSeconds < 2;
        if (!fresh)
        {
            RunBg(() =>
            {
                var list = LunarSettings.Read();
                Dispatcher.UIThread.Post(() =>
                {
                    _lunarMenuCache = list; _lunarMenuReadAt = DateTime.Now;
                    if (menu.Parent is not null) BuildLunarSettingsMenu(menu, list);   // 菜单还开着才重建
                });
            });
        }
        BuildLunarSettingsMenu(menu, _lunarMenuCache);
    }

    private void BuildLunarSettingsMenu(NativeMenu menu, List<LunarSettings.ScreenSetting> screens)
    {
        menu.Items.Clear();
        var live = _canvas.Screens;
        if (live.Count == 0)
        {
            menu.Items.Add(new NativeMenuItem(I18n.T("正在检测屏幕（或打开一次屏幕页）…")) { IsEnabled = false });
            RunBg(() =>
            {
                var detected = DisplayControl.ListNames();
                if (detected.Count == 0) return;
                Dispatcher.UIThread.Post(() =>
                {
                    if (_canvas.Screens.Count == 0) _canvas.Screens = detected;
                    if (menu.Parent is not null) BuildLunarSettingsMenu(menu, _lunarMenuCache);
                });
            });
            return;
        }

        foreach (var sc in live)
        {
            var setting = screens.FirstOrDefault(k => k.Uuid == sc.Uuid);
            string uuid = sc.Uuid;
            var sub = new NativeMenu();

            // ---- 直接调亮度：每 10% 一档，勾选当前值 ----
            // 原来这个子菜单只有"亮度范围档位"（写 plist），没有任何能立刻改亮度的入口。
            // 内建屏/外接屏共用一条路：都走 SetPercentEx —— 它内部已经做了
            // 范围钳制、暂停检查、写后回读。旧实现在这里另写了一份"写成功就把 UI 设成目标值"，
            // 没用设备回读值，也没走范围和暂停，和面板两个入口行为不一致。
            {
                var bri = new NativeMenuItem(I18n.T("亮度"));
                var briSub = new NativeMenu();
                bool briPaused = DisplayControl.IsWritePaused(sc.Uuid, DisplayControl.VcpBrightness);
                var (rmin, rmax) = DisplayControl.GetBrightnessRange(sc.Uuid);
                for (int p = 100; p >= 10; p -= 10)
                {
                    int pct = p;
                    bool inRange = pct >= rmin && pct <= rmax;
                    var item = new NativeMenuItem(inRange ? $"{pct}%" : I18n.T($"{pct}%（范围外）"))
                    {
                        ToggleType = NativeMenuItemToggleType.Radio,
                        IsChecked = sc.BrightnessOk && sc.ValuesLoaded && Math.Abs(sc.Brightness - pct) < 6,
                        // 范围外的档位照常可点：内核会钳到边界，点 90% 实际写到上限 ——
                        // 但要让用户看得见"这一档不在范围内"。亮度项被暂停时全部禁用。
                        IsEnabled = !briPaused,
                    };
                    if (briPaused) item.ToolTip = I18n.T("此项写入已暂停，请到屏幕页点\"允许重试\"");
                    string u = sc.Uuid; uint id = sc.Id; bool builtin = sc.Builtin;
                    item.Click += (_, _) => RunBg(() =>
                    {
                        var res = DisplayControl.SetPercentEx(u, id, DisplayControl.VcpBrightness, pct, builtin);
                        int? back = res.Level?.PercentRounded;
                        string msg = res.Status switch
                        {
                            DisplayControl.DdcStatus.Ok => "亮度已调整并读取确认",
                            DisplayControl.DdcStatus.WriteUnconfirmed => "写入已暂停：显示器未确认目标值",
                            DisplayControl.DdcStatus.Paused => "此项写入已暂停",
                            _ => "写入失败：" + (res.Message ?? "请检查连接后重试"),
                        };
                        Dispatcher.UIThread.Post(() =>
                        {
                            // 用设备回读值刷新（而不是目标值），并把结果写进这张卡的状态行
                            _canvas.Screens = _canvas.Screens.Select(x => x.Id == id ? x with
                            {
                                Brightness = res.Ok && back is { } rb ? rb : x.Brightness,
                                Message = msg,
                            } : x).ToList();
                            _canvas.MarkDirty();
                        });
                    });
                    briSub.Items.Add(item);
                }
                if (briPaused)
                    briSub.Items.Add(new NativeMenuItem(I18n.T("写入已暂停 · 到屏幕页点\"允许重试\"")) { IsEnabled = false });
                else if (rmin > 0 || rmax < 100)
                    briSub.Items.Add(new NativeMenuItem(I18n.T($"当前范围 {rmin}–{rmax}%，范围外会写到边界")) { IsEnabled = false });
                bri.Menu = briSub;
                sub.Items.Add(bri);
            }

            // 自动跟随内建屏（只在真有内建屏时才有意义）
            if (live.Any(s => s.Builtin))
            {
                var follow = new NativeMenuItem(I18n.T("自动亮度 · 跟随内建屏"))
                {
                    ToggleType = NativeMenuItemToggleType.CheckBox, IsChecked = setting?.FollowBuiltin ?? false,
                };
                follow.Click += (_, _) =>
                {
                    bool next = !follow.IsChecked;
                    follow.IsChecked = next;
                    RunBg(() =>
                    {
                        LunarSettings.SetFollow(uuid, next);
                        var updated = LunarSettings.Read();
                        Dispatcher.UIThread.Post(() =>
                        {
                            _canvas.ScreenSettings = updated;
                            SyncSettingsToKernel(updated);
                            UpdateDemand();
                        });
                    });
                };
                sub.Items.Add(follow);
            }

            // 静音（VCP 141）。显示器不支持时不显示这一项（不摆假控件）。
            if (sc.Mute is { } mv)
            {
                bool muted = mv == 1;   // 1=静音 2=有声
                var muteItem = new NativeMenuItem(I18n.T(muted ? "取消静音" : "静音"))
                {
                    ToggleType = NativeMenuItemToggleType.CheckBox, IsChecked = muted,
                };
                string mu = sc.Uuid; uint mid = sc.Id;
                muteItem.Click += (_, _) =>
                {
                    bool next = !muteItem.IsChecked;
                    RunBg(() =>
                    {
                        bool ok = DisplayControl.SetMute(mu, mid, next);
                        Dispatcher.UIThread.Post(() =>
                        {
                            muteItem.IsChecked = ok ? next : muted;
                            _canvas.Screens = _canvas.Screens.Select(s => s.Id == mid ? s with
                            {
                                Mute = ok ? (next ? 1 : 2) : s.Mute,
                                Message = ok ? (next ? "已静音" : "已取消静音") : "静音失败，请检查显示器设置",
                            } : s).ToList();
                            _canvas.MarkDirty();
                        });
                    });
                };
                sub.Items.Add(muteItem);
            }

            // 亮度范围档位（写 plist，给自动跟随引擎限定范围）
            foreach (var (name, lo, hi) in new[] { ("全范围 0-100", 0, 100), ("护眼 10-90", 10, 90), ("窄范围 20-80", 20, 80) })
            {
                string n = name;
                var item = new NativeMenuItem(I18n.T(n))
                {
                    ToggleType = NativeMenuItemToggleType.Radio,
                    IsChecked = setting is not null && setting.Min == lo && setting.Max == hi,
                };
                item.Click += (_, _) => RunBg(() =>
                {
                    if (LunarSettings.SetRange(uuid, lo, hi)) DisplayControl.SetBrightnessRange(uuid, lo, hi);
                });
                sub.Items.Add(item);
            }
            sub.Items.Add(new NativeMenuItem(
                setting is null ? I18n.T("当前亮度 ") + (sc.ValuesLoaded ? $"{sc.Brightness}%" : I18n.T("读取中"))
                                : I18n.T($"当前 {setting.Min}-{setting.Max}% · 预设 {setting.Brightness:F0}%")) { IsEnabled = false });

            string name2 = sc.Name.Length > 12 ? sc.Name[..12] : sc.Name;
            menu.Items.Add(new NativeMenuItem($"{I18n.T("屏幕")} {name2}") { Menu = sub });
        }
    }

    // ---------- 屏幕控制页（完整移植 LunarCN） ----------
    /// <summary>只在展开且停在屏幕页时读 DDC（每次读要起子进程，较慢）。</summary>
    private bool _refreshingScreens;

    /// <summary>
    /// 把 plist 里的每屏设置同步进控制内核。**亮度范围只有同步进来才真正约束写入**——
    /// 旧实现只把范围写进 plist，滑块/菜单/自动跟随的写入完全无视它，三档范围是摆设
    /// （对齐参考版：LiveBrightnessRequest / AutomaticBrightnessPolicy 都按 range 钳制目标）。
    /// 每次读完 LunarSettings 都调一次：启动、改档位、恢复预设后都会生效。
    /// </summary>
    private static void SyncSettingsToKernel(IReadOnlyList<LunarSettings.ScreenSetting> settings)
    {
        foreach (var st in settings)
            DisplayControl.SetBrightnessRange(st.Uuid, st.Min, st.Max);
    }

    /// <summary>
    /// 刷新屏幕列表：两阶段加载。
    /// 第一阶段只枚举（58ms）→ 卡片立刻出现；
    /// 第二阶段补 DDC 读数（~2 秒）→ 滑块值随后填上。
    /// 之前是一次性读全部（DDC 串行 4 个 VCP，实测 7 秒），用户切到屏幕页是干等的。
    /// </summary>
    private async void RefreshScreens()
    {
        if (!_expanded || _canvas.Page != "screens") return;
        // 拖动中 / 还有待写目标时不刷新：3 秒轮询的设备读数会把用户刚拖到的位置拽回去
        if (_canvas.DraggingVcp != 0) return;
        lock (_liveTargetsGate)
            if (_liveTargets.Values.Any(m => m.Values.Any(t => !t.Done))) return;
        // 重入保护：切页 + 展开会连着触发两次 RefreshScreens，
        // 两次都去跑 DDC 读取还互相抢锁（实测列表迟迟不出现）。只让一个在跑。
        if (_refreshingScreens) return;
        _refreshingScreens = true;
        try
        {
            // 第一阶段：瞬时列出屏幕（不读 DDC）——卡片立刻出现，高度也按它重算。
            // **只在还没有列表时更新 UI**：_screensTimer 每 3 秒调一次 RefreshScreens，
            // 若每次都覆盖成"未加载版"（值=0），就会和第二阶段（2 秒后才补上真值）打架——
            // 结果滑块永远停在 0%（2026-11-24 真实运行验证才发现，离屏渲染看不出来）。
            var names = await System.Threading.Tasks.Task.Run(() => DisplayControl.ListNames());
            if (names.Count > 0 && _canvas.Screens.Count == 0)
            { _canvas.Screens = names; _canvas.MarkDirty(); UpdateExpandHeight(); }

            // 第二阶段：后台补 DDC 读数（先将已有 RGB / 色温读数带入，防单次总线忙导致颜色区闪烁消失）
            var prevById = _canvas.Screens.ToDictionary(s => s.Id);
            var seed = names.Select(n => prevById.TryGetValue(n.Id, out var old)
                ? n with { Red = old.Red, Green = old.Green, Blue = old.Blue, ColorTempPreset = old.ColorTempPreset }
                : n).ToList();
            var withValues = await System.Threading.Tasks.Task.Run(() => DisplayControl.ReadValues(seed));
            // 已有卡片的"状态消息"（如"亮度已实时调整并读取确认"）保留，不被例行轮询抹掉
            _canvas.Screens = withValues.Select(s => prevById.TryGetValue(s.Id, out var old) && old.Message.Length > 0 ? s with { Message = old.Message } : s).ToList();
            RebuildColorTempOptions();
            // 恢复每屏「自动色温」开关（显示器自己不存这个逻辑状态，按 UUID 从 settings 读回）
            RestoreAutoColorState();
            _canvas.ScreenSettings = await System.Threading.Tasks.Task.Run(() => LunarSettings.Read());
            SyncSettingsToKernel(_canvas.ScreenSettings);
            _canvas.BuiltinOff = DisplayControl.IsBuiltinOff;
            _canvas.BuiltinOffCountdown = DisplayControl.BuiltinOffCountdown;
            _canvas.AutoFollowStatus = _autoFollow?.Status ?? "";
            _canvas.MarkDirty();
        }
        // async void 里未捕获的异常会直接拉崩整个进程 —— 这里是 3 秒一次的轮询，
        // 读 DDC / 读 plist 偶发失败很正常，绝不能让它带走灵动岛。
        catch (Exception ex) { Console.Error.WriteLine($"[screens] refresh: {ex.GetType().Name}: {ex.Message}"); }
        finally { _refreshingScreens = false; }
    }

    // ---- 滑块写入：节流 + 尾沿保证（审查 M-2：中间值可丢，最后一个值必须落地）----
    private DispatcherTimer? _flushTimer;

    // ---------- 实时亮度/对比度/音量：目标合并 + 串行写入 + 回读刷新 ----------
    // 对齐参考版 LiveBrightnessBuffer / scheduleLiveBrightness / writeNextLiveBrightness：
    //   * 每屏每项只保留**最新**一个待写目标（旧实现每次拖动都排一个写入，拖快了排队堆积）；
    //   * 上一次写**完成**后才排下一次（内建屏 ≥50ms、外接屏 ≥150ms），不靠固定节流猜；
    //   * 写完用**设备回读值**更新 UI（旧实现乐观显示目标值，设备没跟上时界面在说谎）；
    //   * 写入未确认 → 该项暂停并丢弃其待写目标，面板出"允许重试"。
    private sealed class PendingTarget
    {
        public int Vcp, Percent; public bool Builtin; public long Seq; public bool InFlight, Done;
    }
    private readonly object _liveTargetsGate = new();
    private readonly Dictionary<uint, Dictionary<int, PendingTarget>> _liveTargets = new();
    private long _lastWriteDoneMs;

    /// <summary>某屏某项是否有待写/在写的目标（面板/自动跟随后台线程共用，加锁保线程安全）。</summary>
    private bool HasLiveTarget(uint id, int vcp)
    {
        lock (_liveTargetsGate)
            return _liveTargets.TryGetValue(id, out var m) && m.TryGetValue(vcp, out var t) && (t.InFlight || !t.Done);
    }

    /// <summary>把一次写入请求合并到该屏该项的待写目标（每项只保留最新），并排一次写入。</summary>
    private void QueueLiveTarget(uint id, int vcp, int pct, bool builtin)
    {
        lock (_liveTargetsGate)
        {
            if (!_liveTargets.TryGetValue(id, out var map)) _liveTargets[id] = map = new Dictionary<int, PendingTarget>();
            if (!map.TryGetValue(vcp, out var t)) map[vcp] = t = new PendingTarget { Vcp = vcp };
            t.Percent = pct; t.Builtin = builtin; t.Seq++; t.Done = false;
        }
        ScheduleLiveWrite();
    }

    /// <summary>滑块拖动：合并到该屏该项的最新目标，然后尝试排一次写入。</summary>
    private void OnSliderDragged(uint id, int vcp, int pct)
    {
        var screen = _canvas.Screens.FirstOrDefault(s => s.Id == id);
        if (screen is null) return;
        // 该项写入已被暂停（未确认）→ 不接受拖动，面板上有"允许重试"
        if (DisplayControl.IsWritePaused(screen.Uuid, vcp)) return;

        // 手动拖亮度 → 关闭该屏自动跟随（对齐参考版：手动接管）。
        // SetFollow 要起 plutil 子进程，后台跑。
        if (vcp == DisplayControl.VcpBrightness && _canvas.ScreenSettings.FirstOrDefault(k => k.Uuid == screen.Uuid) is { FollowBuiltin: true })
        {
            _canvas.ScreenSettings = _canvas.ScreenSettings.Select(k => k.Uuid == screen.Uuid ? k with { FollowBuiltin = false } : k).ToList();
            string u = screen.Uuid;
            System.Threading.Tasks.Task.Run(() => LunarSettings.SetFollow(u, false));
        }

        // 目标按该屏亮度范围钳制（与内核一致，滑块拖到范围外时界面立刻显示真实会写入的值）
        if (vcp == DisplayControl.VcpBrightness)
        {
            var (min, max) = DisplayControl.GetBrightnessRange(screen.Uuid);
            pct = (int)Math.Clamp(pct, min, max);
        }

        lock (_liveTargetsGate)
        {
            if (!_liveTargets.TryGetValue(id, out var map)) _liveTargets[id] = map = new Dictionary<int, PendingTarget>();
            if (!map.TryGetValue(vcp, out var t)) map[vcp] = t = new PendingTarget { Vcp = vcp };
            t.Percent = pct; t.Builtin = screen.Builtin; t.Seq++; t.Done = false;
        }

        _canvas.Screens = _canvas.Screens.Select(s => s.Id == id ? s with
        {
            Brightness = vcp == DisplayControl.VcpBrightness ? pct : s.Brightness,
            Contrast = vcp == DisplayControl.VcpContrast ? pct : s.Contrast,
            Volume = vcp == DisplayControl.VcpVolume ? pct : s.Volume,
        } : s).ToList();
        _canvas.MarkDirty();
        ScheduleLiveWrite();
    }

    /// <summary>如果该屏该项没有在写的任务，且距上次写完已过冷却 → 排一次写入。</summary>
    private void ScheduleLiveWrite()
    {
        uint dispatchId = 0; int dispatchVcp = 0, dispatchPct = 0; bool dispatchBuiltin = false; long dispatchSeq = 0;
        long waitMs = 0;
        lock (_liveTargetsGate)
        {
            foreach (var (id, map) in _liveTargets)
            foreach (var t in map.Values)
            {
                if (t.InFlight || t.Done) continue;
                int cooldown = t.Builtin ? 50 : 150;
                long since = _lastWriteDoneMs == 0 ? cooldown : Environment.TickCount64 - _lastWriteDoneMs;
                if (since < cooldown)
                {
                    waitMs = Math.Max(10, cooldown - since);
                    break;
                }
                t.InFlight = true;
                dispatchId = id; dispatchVcp = t.Vcp; dispatchPct = t.Percent; dispatchBuiltin = t.Builtin; dispatchSeq = t.Seq;
                break;
            }
        }
        if (waitMs > 0)
        {
            _flushTimer?.Stop();
            _flushTimer ??= new DispatcherTimer(DispatcherPriority.Normal);
            _flushTimer.Interval = TimeSpan.FromMilliseconds(waitMs);
            _flushTimer.Tick -= OnFlushTick; _flushTimer.Tick += OnFlushTick;
            _flushTimer.Start();
            return;
        }
        if (dispatchId == 0) return;
        var scr = _canvas.Screens.FirstOrDefault(s => s.Id == dispatchId);
        if (scr is null)
        {
            lock (_liveTargetsGate)
            {
                if (_liveTargets.TryGetValue(dispatchId, out var map) && map.TryGetValue(dispatchVcp, out var t))
                { t.InFlight = false; t.Done = true; }
            }
            return;
        }
        string uuid = scr.Uuid;
        RunBg(() =>
        {
            var res = DisplayControl.SetPercentEx(uuid, dispatchId, dispatchVcp, dispatchPct, dispatchBuiltin);
            Dispatcher.UIThread.Post(() => CompleteLiveWrite(dispatchId, dispatchVcp, dispatchSeq, res));
        });
    }

    /// <summary>一次写入完成：回读值刷新 UI；若期间有更新的目标则继续排。</summary>
    private void CompleteLiveWrite(uint id, int vcp, long seq, DisplayControl.DdcResult res)
    {
        _lastWriteDoneMs = Environment.TickCount64;
        lock (_liveTargetsGate)
        {
            if (_liveTargets.TryGetValue(id, out var map) && map.TryGetValue(vcp, out var t))
            {
                t.InFlight = false;
                // 写的时候用户又拖了（Seq 变了）→ 这个结果已过时，保留最新目标继续写
                bool stale = t.Seq != seq;
                t.Done = !stale;
                if (res.Status == DisplayControl.DdcStatus.WriteUnconfirmed || res.Status == DisplayControl.DdcStatus.Unsupported)
                {
                    // 未确认/不支持：丢弃该屏该项的待写目标（对齐参考版 liveBuffer.remove）
                    t.Done = true;
                }
            }
        }

        int? readBack = res.Level?.PercentRounded;
        string msg = res.Status switch
        {
            DisplayControl.DdcStatus.Ok => vcp == DisplayControl.VcpBrightness ? "亮度已实时调整并读取确认" : "已应用并读取确认",
            DisplayControl.DdcStatus.WriteUnconfirmed => "写入已暂停：显示器未确认目标值",
            DisplayControl.DdcStatus.Unsupported => "显示器不支持此项",
            DisplayControl.DdcStatus.Paused => "此项写入已暂停",
            _ => "写入失败：" + (res.Message ?? "请检查连接后重试"),
        };
        _canvas.Screens = _canvas.Screens.Select(s => s.Id == id ? s with
        {
            Brightness = vcp == DisplayControl.VcpBrightness && readBack is { } rb && res.Ok ? rb : s.Brightness,
            Contrast = vcp == DisplayControl.VcpContrast && readBack is { } rc && res.Ok ? rc : s.Contrast,
            Volume = vcp == DisplayControl.VcpVolume && readBack is { } rv && res.Ok ? rv : s.Volume,
            // RGB 回读值也要写回 UI（拖完可能没真正生效，回读才是真值）
            Red = vcp == DisplayControl.VcpRed && readBack is { } rr && res.Ok ? rr : s.Red,
            Green = vcp == DisplayControl.VcpGreen && readBack is { } gr && res.Ok ? gr : s.Green,
            Blue = vcp == DisplayControl.VcpBlue && readBack is { } br && res.Ok ? br : s.Blue,
            Message = msg,
        } : s).ToList();
        _canvas.MarkDirty();
        UpdateExpandHeight();
        ScheduleLiveWrite();   // 有更新的目标就接着写
    }

    private void OnFlushTick(object? s, EventArgs e) { _flushTimer?.Stop(); ScheduleLiveWrite(); }

    /// <summary>取消所有待写目标（切页/收起/关闭内建屏时调；已发出的那一次写入可能完成）。</summary>
    private void CancelLiveWrites()
    {
        lock (_liveTargetsGate)
            foreach (var map in _liveTargets.Values) foreach (var t in map.Values) t.Done = true;
    }

    private async void OnFollowToggled(uint id)
    {
        // async void：未捕获异常会拉崩进程。落盘失败时把 UI 翻回去，别让开关状态和磁盘对不上。
        var screen = _canvas.Screens.FirstOrDefault(s => s.Id == id);
        if (screen is null) return;
        var st = _canvas.ScreenSettings.FirstOrDefault(k => k.Uuid == screen.Uuid);
        bool next = !(st?.FollowBuiltin ?? false);
        // 乐观更新：先翻转 UI，再后台落盘
        _canvas.ScreenSettings = _canvas.ScreenSettings.Select(k => k.Uuid == screen.Uuid ? k with { FollowBuiltin = next } : k).ToList();
        _canvas.MarkDirty();
        string uuid = screen.Uuid;
        try
        {
            await System.Threading.Tasks.Task.Run(() => LunarSettings.SetFollow(uuid, next));
            _canvas.ScreenSettings = await System.Threading.Tasks.Task.Run(() => LunarSettings.Read());
            SyncSettingsToKernel(_canvas.ScreenSettings);
            UpdateDemand();
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[screens] follow toggle: {ex.GetType().Name}: {ex.Message}");
            // 回滚乐观更新：磁盘上没改成，界面也不能显示成改了
            _canvas.ScreenSettings = _canvas.ScreenSettings.Select(k => k.Uuid == uuid ? k with { FollowBuiltin = !next } : k).ToList();
            _canvas.AutoFollowStatus = "自动跟随设置失败，请重试";
            _canvas.MarkDirty();
        }
    }

    /// <summary>允许重试写入（对齐参考版 allowRetry）：清该屏所有项的暂停，并重读设备值。</summary>
    private void OnRetryRequested(uint id)
    {
        var screen = _canvas.Screens.FirstOrDefault(s => s.Id == id);
        if (screen is null) return;
        DisplayControl.AllowRetry(screen.Uuid);
        _canvas.Screens = _canvas.Screens.Select(s => s.Id == id ? s with { Message = "已允许再次尝试写入，请调整目标值。" } : s).ToList();
        _canvas.MarkDirty();
        UpdateExpandHeight();
        _autoFollow?.PollNow();
    }

    /// <summary>静音开关。</summary>
    private void OnMuteToggled(uint id, bool muted)
    {
        var screen = _canvas.Screens.FirstOrDefault(s => s.Id == id);
        if (screen is null) return;
        // 乐观翻转，后台写；失败回读纠正
        _canvas.Screens = _canvas.Screens.Select(s => s.Id == id ? s with { Mute = muted ? 1 : 2 } : s).ToList();
        _canvas.MarkDirty();
        string uuid = screen.Uuid; uint sid = id;
        RunBg(() =>
        {
            var res = DisplayControl.SetPercentEx(uuid, sid, DisplayControl.VcpMute, muted ? 1 : 2);
            var back = DisplayControl.ReadMuteState(uuid, sid);
            Dispatcher.UIThread.Post(() =>
            {
                _canvas.Screens = _canvas.Screens.Select(s => s.Id == sid ? s with
                {
                    Mute = back.Ok ? back.Level!.Value.Current : s.Mute,
                    Message = res.Ok ? "静音已应用并读取确认" : (res.Status == DisplayControl.DdcStatus.WriteUnconfirmed ? "静音写入未确认" : "静音写入失败"),
                } : s).ToList();
                _canvas.MarkDirty();
            });
        });
    }

    /// <summary>
    /// 保存 / 恢复预设。async void 的异常会拉崩进程 —— 读 plist、写 DDC 偶发失败很常见，
    /// 所以方法体挪到 <see cref="OnPresetActionCore"/>，这里只负责兜住异常并告诉用户。
    /// </summary>
    private async void OnPresetAction(uint id, bool save)
    {
        try { await OnPresetActionCore(id, save); }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[screens] preset: {ex.GetType().Name}: {ex.Message}");
            _canvas.AutoFollowStatus = save ? "预设保存失败，请重试" : "预设恢复失败，请重试";
            _canvas.MarkDirty();
        }
    }

    private async System.Threading.Tasks.Task OnPresetActionCore(uint id, bool save)
    {
        var screen = _canvas.Screens.FirstOrDefault(s => s.Id == id);
        if (screen is null) return;
        if (save)
        {
            // 对齐参考版：保存的是设备确认值；有任何待写目标时不保存
            bool hasPending;
            lock (_liveTargetsGate)
                hasPending = _liveTargets.TryGetValue(id, out var m) && m.Values.Any(t => !t.Done);
            if (hasPending)
            {
                _canvas.Screens = _canvas.Screens.Select(s => s.Id == id ? s with { Message = "亮度调节完成后才能保存预设。" } : s).ToList();
                _canvas.MarkDirty();
                return;
            }
            string su = screen.Uuid; int sb = screen.Brightness, sc = screen.Contrast, sv = screen.Volume;
            bool ok = await System.Threading.Tasks.Task.Run(() => LunarSettings.SavePreset(su, sb, sc, sv));
            _canvas.Screens = _canvas.Screens.Select(s => s.Id == id ? s with { Message = ok ? "当前设备值已保存为此显示器的预设。" : "预设保存失败。" } : s).ToList();
        }
        else
        {
            // 恢复预设：只写"与当前不同且未被暂停"的项（对齐参考版 restorePreset.changed）
            var st = _canvas.ScreenSettings.FirstOrDefault(k => k.Uuid == screen.Uuid);
            string uuid = screen.Uuid;
            bool wasFollowing = st?.FollowBuiltin == true;
            if (wasFollowing)
            {
                _canvas.ScreenSettings = _canvas.ScreenSettings.Select(k => k.Uuid == uuid ? k with { FollowBuiltin = false } : k).ToList();
                _ = System.Threading.Tasks.Task.Run(() => LunarSettings.SetFollow(uuid, false));   // 应用预设关闭跟随
            }
            RunBg(() =>
            {
                var paused = DisplayControl.PausedControls(uuid);
                int failed = 0, total = 0, skipped = 0;
                string msg;
                if (st?.Brightness is { } b && !paused.Contains(DisplayControl.VcpBrightness)) { total++; if (!DisplayControl.SetPercent(uuid, id, DisplayControl.VcpBrightness, (int)b)) failed++; }
                else if (st?.Brightness is not null) skipped++;
                if (st?.Contrast is { } c && !paused.Contains(DisplayControl.VcpContrast)) { total++; if (!DisplayControl.SetPercent(uuid, id, DisplayControl.VcpContrast, (int)c)) failed++; }
                else if (st?.Contrast is not null) skipped++;
                if (st?.Volume is { } v && !paused.Contains(DisplayControl.VcpVolume)) { total++; if (!DisplayControl.SetPercent(uuid, id, DisplayControl.VcpVolume, (int)v)) failed++; }
                else if (st?.Volume is not null) skipped++;
                msg = total == 0 ? "预设的可用项目与当前设置一致；不可用或暂停的项目已跳过。"
                    : failed == 0 ? "预设已恢复并读取确认"
                    : $"{failed}/{total} 项写入未确认（{skipped} 项已跳过）";
                Dispatcher.UIThread.Post(() => { _canvas.AutoFollowStatus = msg; _canvas.MarkDirty(); RefreshScreens(); });
            });
        }
        _canvas.ScreenSettings = await System.Threading.Tasks.Task.Run(() => LunarSettings.Read());
        SyncSettingsToKernel(_canvas.ScreenSettings);
        _canvas.MarkDirty();
    }

    // ---------- 内建屏关闭选择持久化 ----------
    /// <summary>
    /// 关闭内建屏并记住选择（下次启动有外接屏时自动关）。返回错误信息，null=成功。
    /// 阻塞操作，调用方须在后台线程。
    /// </summary>
    private string? CloseBuiltinAndRemember(uint id, string uuid, bool hasExternal)
    {
        string? err = DisplayControl.TurnOffBuiltin(id, uuid, hasExternal);
        if (err is null)
            SaveSettingImmediate(s => s.AutoCloseBuiltin = true);
        return err;
    }

    private void RestoreBuiltinAndForget()
    {
        DisplayControl.RestoreBuiltin();
        SaveSettingImmediate(s => s.AutoCloseBuiltin = false);
    }

    private void SaveSettingImmediate(Action<Island.App.Services.Settings> mutate)
    {
        try
        {
            mutate(_settings);
            _settings.Save();
        }
        catch (Exception ex) { Console.Error.WriteLine($"[settings] builtin save: {ex.Message}"); }
    }

    private void TryAutoCloseBuiltin()
    {
        try
        {
            if (!_settings.AutoCloseBuiltin) return;
            if (DisplayControl.IsBuiltinOff) return;   // 已经在关闭态（守护进程还活着）
            var (b, ext) = DisplayControl.FindBuiltinFast();
            if (b.id == 0 || !ext)
            {
                Console.Error.WriteLine("[display] 启动自动关内建屏跳过：未检测到外接屏（避免黑屏）");
                return;
            }
            string? err = CloseBuiltinAndRemember(b.id, b.uuid, ext);
            if (err is null)
            {
                // 自动关成功 → 自动「保持关闭」：否则守护进程 15 秒后自动恢复，
                // 用户还是看到内建屏回来 = 等于没记住（用户反馈的核心痛点）。
                DisplayControl.KeepBuiltinOff();
                Console.Error.WriteLine("[display] 启动自动关闭内建屏成功并保持（记住的上次选择）");
            }
            else Console.Error.WriteLine($"[display] 启动自动关内建屏失败：{err}");
            Dispatcher.UIThread.Post(() =>
            {
                _canvas.BuiltinOff = DisplayControl.IsBuiltinOff;
                _canvas.BuiltinOffCountdown = DisplayControl.BuiltinOffCountdown;
                _canvas.Screens = _canvas.Screens.Where(s => !s.Builtin).ToList();
                if (_canvas.BuiltinOff) _builtinCountdownTimer.Start();
                _canvas.MarkDirty();
                RefreshScreens();
            });
        }
        catch (Exception ex) { Console.Error.WriteLine($"[display] auto-close builtin: {ex.Message}"); }
    }

    /// <summary>内建屏开关（审查 C-1：Process I/O 必须 offload 到线程池，否则 UI 冻结 1~4 秒）。</summary>
    /// <summary>
    /// 启动 panic 侦测（2026-11-25 事件后加）：上次会话以来的内核 panic 写进 app.log。
    /// 基线 = app.log.1 的最后写入时间（上会话结束时刻）。panic 侦测失败绝不影响启动。
    /// </summary>
    private static void ReportPanicIfAny()
    {
        try
        {
            // 基线：上一个会话日志的 LastWriteTime（那正是上次运行的最后时刻）。
            // 用它而不是「本次启动时间」：从上次退出到这次启动之间发生的 panic 才是
            // 「上次会话之后」的；用启动时间会把这段漏掉。
            string? log1 = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                "Library", "Logs", "MyIsland", "app.log.1");
            var baseline = File.Exists(log1) ? File.GetLastWriteTimeUtc(log1) : DateTime.MinValue.ToUniversalTime();
            var info = PanicWatch.ScanSince(baseline);
            if (info is null) return;   // 干净：不打日志（正常启动不想多一行噪声）

            Console.Error.WriteLine($"[panic] 上次会话后发生内核 panic：{info.At:yyyy-MM-dd HH:mm:ss}");
            Console.Error.WriteLine($"[panic] 签名：{info.Signature}");
            Console.Error.WriteLine($"[panic] 文件：{info.File}");
            // dual_pipe 是「双显示管道」路径 —— 正是我们自动关内建屏所处的拓扑。
            // 同一签名复发 → 基本坐实诱因关联，应移除该功能（见 PanicWatch 类注释）。
            if (info.Signature.Contains("dual_pipe", StringComparison.Ordinal))
                Console.Error.WriteLine("[panic] 注意：dual_pipe 路径与「自动关闭内建屏」的双管道拓扑相关，若反复出现请考虑关闭该功能（托盘 → 行为）");
        }
        catch (Exception ex) { Console.Error.WriteLine($"[panic] report: {ex.GetType().Name}: {ex.Message}"); }
    }

    /// <summary>
    /// 关闭 / 恢复内建屏。这是后果最重的按钮：如果关屏后这里崩了，用户面对的是黑掉的
    /// 笔记本屏且没有应用能恢复它。所以方法体挪到 <see cref="OnBuiltinToggleCore"/>，
    /// 这里兜住一切异常 —— 最多显示一句失败，绝不拉崩进程。
    /// </summary>
    private async void OnBuiltinToggle()
    {
        try { await OnBuiltinToggleCore(); }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[display] builtin toggle: {ex.GetType().Name}: {ex.Message}");
            _canvas.BuiltinOff = DisplayControl.IsBuiltinOff;   // 以真实状态为准，别信乐观值
            _canvas.AutoFollowStatus = "内建屏开关操作失败：" + ex.Message;
            _canvas.MarkDirty();
        }
    }

    private async System.Threading.Tasks.Task OnBuiltinToggleCore()
    {
        if (DisplayControl.IsBuiltinOff)
        {
            await System.Threading.Tasks.Task.Run(RestoreBuiltinAndForget);
            _canvas.BuiltinOff = false;
            _canvas.BuiltinOffCountdown = null;
        }
        else
        {
            // 不依赖 UI 缓存，也不走 DisplayControl.List()（那会读 4 个 VCP 码，DDC 慢时可达 20+ 秒）。
            // 关闭内建屏只需要 id/uuid：用 island-screens 枚举即可（毫秒级）。
            uint id; string uuid; bool hasExternal;
            try
            {
                var (b, ext) = await System.Threading.Tasks.Task.Run(() => DisplayControl.FindBuiltinFast());
                (id, uuid, hasExternal) = (b.id, b.uuid, ext);
            }
            catch (InvalidOperationException ex) { _canvas.AutoFollowStatus = ex.Message; _canvas.MarkDirty(); return; }
            string? err = await System.Threading.Tasks.Task.Run(() => CloseBuiltinAndRemember(id, uuid, hasExternal));
            _canvas.BuiltinOff = DisplayControl.IsBuiltinOff;
            _canvas.BuiltinOffCountdown = DisplayControl.BuiltinOffCountdown;
            if (err is not null) { _canvas.AutoFollowStatus = "关闭失败：" + err; Console.Error.WriteLine($"[display] turn off: {err}"); }
            else
            {
                // 乐观更新：立即剔除内建屏卡片（不等 DDC 重读，避免关闭后卡片残留几秒）
                _canvas.Screens = _canvas.Screens.Where(s => !s.Builtin).ToList();
                _builtinCountdownTimer.Start();
            }
        }
        _canvas.MarkDirty();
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
                    _settings.AutoCycleViews = false;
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
                    _settings.PetAutoCycle = true;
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

    // ---------- 菜单栏托盘（macOS 菜单栏 / Windows 通知区） ----------
    private void SetupTray()
    {
        try
        {
            // 菜单栏专用单色模板图标（黑+alpha）：macOS 自动按深/浅菜单栏反相，
            // 品牌彩色 logo 在深色栏上会糊成一团，不适合当状态栏图标
            using var stream = AssetLoader.Open(new Uri("avares://Island.Avalonia/menubar-44.png"));
            _tray = new TrayIcon { Icon = new WindowIcon(stream), ToolTipText = Island.Core.Monitoring.I18n.BrandName };
            NativeMenuItem Item(string header, Action act)
            {
                var mi = new NativeMenuItem(Island.Core.Monitoring.I18n.T(header));
                mi.Click += (_, _) => act();
                return mi;
            }
            var menu = new NativeMenu();
            menu.Items.Add(Item("设置中心…", OpenSettingsWindow));
            menu.Items.Add(new NativeMenuItemSeparator());
            menu.Items.Add(Item("时间胶囊", () => UserPickedView("clock")));
            menu.Items.Add(Item("信息胶囊", () => UserPickedView("combo")));
            menu.Items.Add(Item("仪表盘", () => UserPickedView("dash")));
            menu.Items.Add(Item("AI 额度", () => UserPickedView("ai")));
            menu.Items.Add(Item("媒体律动", () => UserPickedView("media")));
            menu.Items.Add(Item("小形象", () => UserPickedView("pet")));
            menu.Items.Add(new NativeMenuItemSeparator());

            // 倒计时 / 番茄钟快捷子菜单（含 5/15/25/45m 预设、暂停/继续、再来一次、知道了与月历子视图入口）
            var timerMenu = new NativeMenu();
            foreach (int mins in CountdownTimerEngine.DefaultPresetMinutes)
            {
                int m = mins;
                string label = m == 25
                    ? $"{m} {I18n.T("分钟")} · {I18n.T("番茄钟")}"
                    : $"{m} {I18n.T("分钟")}";
                var mi = new NativeMenuItem(label);
                mi.Click += (_, _) => StartCountdownMinutes(m);
                timerMenu.Items.Add(mi);
            }
            timerMenu.Items.Add(new NativeMenuItemSeparator());
            var pauseResumeItem = new NativeMenuItem(I18n.T("暂停"));
            pauseResumeItem.Click += (_, _) => ToggleCountdownPause();
            timerMenu.Items.Add(pauseResumeItem);
            var restartItem = new NativeMenuItem(I18n.T("再来一次"));
            restartItem.Click += (_, _) => RestartCountdown();
            timerMenu.Items.Add(restartItem);
            var ackResetItem = new NativeMenuItem(I18n.T("重置"));
            ackResetItem.Click += (_, _) =>
            {
                if (_countdown.State == CountdownState.Finished) AcknowledgeCountdown();
                else ResetCountdown();
            };
            timerMenu.Items.Add(ackResetItem);
            timerMenu.Items.Add(new NativeMenuItemSeparator());
            timerMenu.Items.Add(Item("月历与倒计时", () =>
            {
                UserPickedPage("monitor");
                _canvas.OpenCalendarSubView();
                SetExpanded(true);
            }));
            timerMenu.Opening += (_, _) =>
            {
                var st = _countdown.State;
                pauseResumeItem.IsEnabled = st is CountdownState.Running or CountdownState.Paused;
                pauseResumeItem.Header = st == CountdownState.Paused ? I18n.T("继续") : I18n.T("暂停");
                ackResetItem.IsEnabled = st != CountdownState.Idle;
                ackResetItem.Header = st == CountdownState.Finished ? I18n.T("知道了") : I18n.T("重置");
            };
            menu.Items.Add(new NativeMenuItem($"{I18n.T("倒计时")} / {I18n.T("番茄钟")}") { Menu = timerMenu });
            // Mac 功能开关：显示器控制（内置月光功能，无需另装/另启动）
            if (OperatingSystem.IsMacOS())
            {
                var lunarMenu = new NativeMenu();
                lunarMenu.Items.Add(Item("打开屏幕控制面板", () => { UserPickedPage("screens"); SetExpanded(true); RefreshScreens(); }));
                var settingsHost = new NativeMenuItem(Island.Core.Monitoring.I18n.T("屏幕设置")) { Menu = new NativeMenu() };
                lunarMenu.Items.Add(settingsHost);
                lunarMenu.Items.Add(new NativeMenuItemSeparator());
                var builtinActionItem = new NativeMenuItem(Island.Core.Monitoring.I18n.T("关闭内建屏"));
                bool? hasBuiltinKnown = null;
                RunBg(() =>
                {
                    bool hb = DisplayControl.ListNames().Any(s => s.Builtin);
                    Dispatcher.UIThread.Post(() => hasBuiltinKnown = hb);
                });
                builtinActionItem.Click += (_, _) =>
                {
                    if (DisplayControl.IsBuiltinOff)
                    {
                        RunBg(() =>
                        {
                            RestoreBuiltinAndForget();
                            Dispatcher.UIThread.Post(() =>
                            {
                                _canvas.BuiltinOff = false;
                                _canvas.BuiltinOffCountdown = null;
                                _canvas.MarkDirty();
                                RefreshScreens();
                            });
                        });
                    }
                    else
                    {
                        _ = System.Threading.Tasks.Task.Run(async () =>
                        {
                            try
                            {
                                var (b, ext) = DisplayControl.FindBuiltinFast();
                                string? err = CloseBuiltinAndRemember(b.id, b.uuid, ext);
                                await Dispatcher.UIThread.InvokeAsync(() =>
                                {
                                    _canvas.BuiltinOff = DisplayControl.IsBuiltinOff;
                                    _canvas.BuiltinOffCountdown = DisplayControl.BuiltinOffCountdown;
                                    if (err is not null)
                                    {
                                        _canvas.AutoFollowStatus = "关闭失败：" + err;
                                    }
                                    else
                                    {
                                        _canvas.Screens = _canvas.Screens.Where(s => !s.Builtin).ToList();
                                        if (_canvas.BuiltinOff) _builtinCountdownTimer.Start();
                                    }
                                    _canvas.MarkDirty();
                                });
                            }
                            catch (Exception ex)
                            {
                                await Dispatcher.UIThread.InvokeAsync(() =>
                                {
                                    _canvas.AutoFollowStatus = "关闭失败：" + ex.Message;
                                    _canvas.MarkDirty();
                                });
                            }
                        });
                    }
                };
                lunarMenu.Items.Add(builtinActionItem);
                lunarMenu.Opening += (_, _) =>
                {
                    RebuildLunarSettingsMenu(settingsHost.Menu!);
                    bool off = DisplayControl.IsBuiltinOff;
                    bool hb = off || _canvas.Screens.Any(s => s.Builtin) || (hasBuiltinKnown ?? true);
                    builtinActionItem.Header = Island.Core.Monitoring.I18n.T(off ? "恢复内建屏" : "关闭内建屏");
                    builtinActionItem.IsVisible = hb;
                };
                menu.Items.Add(new NativeMenuItem(Island.Core.Monitoring.I18n.T("显示器控制")) { Menu = lunarMenu });
            }
            // 主题子菜单（9 套，与 Windows 版同名；海岛假日拆成日/夜/自动三项）
            var themeMenu = new NativeMenu();
            foreach (var t in new[] { ("Dark", "深色"), ("Light", "浅色"), ("OneDark", "One Dark Pro"),
                     ("GitHubDark", "GitHub Dark"), ("Dracula", "Dracula"), ("NightOwl", "Night Owl"),
                     ("IslandAuto", "海岛假日 · 自动日夜"), ("IslandDay", "海岛假日 · 白天"), ("IslandNight", "海岛假日 · 夜晚"),
                     ("Cyberpunk", "赛博朋克"), ("Pixel", "像素方块") })
            {
                string n = t.Item1;
                var mi = new NativeMenuItem(Island.Core.Monitoring.I18n.T(t.Item2)) { ToggleType = NativeMenuItemToggleType.Radio, IsChecked = _themeName == n };
                mi.Click += (_, _) => SetTheme(n);
                themeMenu.Items.Add(mi);
            }
            var themeHost = new NativeMenuItem(Island.Core.Monitoring.I18n.T("面板主题")) { Menu = themeMenu };
            themeMenu.Opening += (_, _) =>
            {
                int i = 0;
                foreach (var t in new[] { "Dark", "Light", "OneDark", "GitHubDark", "Dracula", "NightOwl", "IslandAuto", "IslandDay", "IslandNight", "Cyberpunk", "Pixel" })
                    if (i < themeMenu.Items.Count) ((NativeMenuItem)themeMenu.Items[i++]).IsChecked = _themeName == t;
            };
            menu.Items.Add(themeHost);

            // ---------- 收起样式（单选）+ 自动轮换 ----------
            var styleMenu = new NativeMenu();
            var styleItems = new List<(string Name, string Label, NativeMenuItem Item)>();
            foreach (var (n, label) in new[] { ("clock", "时间胶囊"), ("combo", "信息胶囊"), ("dash", "仪表盘"), ("ai", "AI 额度"), ("media", "媒体律动"), ("pet", "小形象") })
            {
                var mi = new NativeMenuItem(Island.Core.Monitoring.I18n.T(label)) { ToggleType = NativeMenuItemToggleType.Radio, IsChecked = _canvas.View == n };
                mi.Click += (_, _) => UserPickedView(n);   // 落盘 + 记录手选
                styleItems.Add((n, label, mi));
                styleMenu.Items.Add(mi);
            }
            styleMenu.Items.Add(new NativeMenuItemSeparator());
            // 自动轮换与长期小形象保持强互斥（对齐设置中心与 Windows 端）
            var cycleItem = new NativeMenuItem(Island.Core.Monitoring.I18n.T("自动轮换（小形象 ⇄ 信息胶囊）"))
            { ToggleType = NativeMenuItemToggleType.CheckBox, IsChecked = _autoCycle && !_petHoverOnly };
            var hoverPetItem = new NativeMenuItem(Island.Core.Monitoring.I18n.T("长期小形象（悬停展开信息）"))
            { ToggleType = NativeMenuItemToggleType.CheckBox, IsChecked = _petHoverOnly };
            cycleItem.Click += (_, _) =>
            {
                bool next = !_autoCycle;
                if (next && _petHoverOnly) SetPetHoverOnlyMode(false);
                _autoCycle = next;
                UpdateSetting(s => s.AutoCycleViews = _autoCycle);
                cycleItem.IsChecked = _autoCycle;
                hoverPetItem.IsChecked = _petHoverOnly;
                if (_autoCycle) StartPetCycle();
                else _cycleTimer.Stop();
            };
            styleMenu.Items.Add(cycleItem);
            hoverPetItem.Click += (_, _) =>
            {
                bool next = !_petHoverOnly;
                if (next && _autoCycle)
                {
                    _autoCycle = false;
                    UpdateSetting(s => s.AutoCycleViews = false);
                    _cycleTimer.Stop();
                }
                SetPetHoverOnlyMode(next);
                hoverPetItem.IsChecked = _petHoverOnly;
                cycleItem.IsChecked = _autoCycle;
            };
            styleMenu.Items.Add(hoverPetItem);
            var styleHost = new NativeMenuItem(Island.Core.Monitoring.I18n.T("收起样式")) { Menu = styleMenu };
            styleMenu.Opening += (_, _) =>
            {
                foreach (var it in styleItems) it.Item.IsChecked = _canvas.View == it.Name;
                cycleItem.IsChecked = _autoCycle && !_petHoverOnly;
                hoverPetItem.IsChecked = _petHoverOnly;
            };
            menu.Items.Add(styleHost);

            // ---------- 小形象款式 ----------
            var petStyleMenu = new NativeMenu();
            var petStyleItems = new List<(string Id, NativeMenuItem Item)>();
            foreach (var (id, label) in PetFaceAv.Styles)
            {
                var mi = new NativeMenuItem(Island.Core.Monitoring.I18n.T(label)) { ToggleType = NativeMenuItemToggleType.Radio, IsChecked = _canvas.Pet.Style == id };
                mi.Click += (_, _) => SetPetStyle(id);
                petStyleItems.Add((id, mi));
                petStyleMenu.Items.Add(mi);
            }
            var petStyleHost = new NativeMenuItem(Island.Core.Monitoring.I18n.T("小形象款式")) { Menu = petStyleMenu };
            petStyleMenu.Opening += (_, _) =>
            {
                foreach (var it in petStyleItems) it.Item.IsChecked = _canvas.Pet.Style == it.Id;
            };
            menu.Items.Add(petStyleHost);
            menu.Items.Add(Item("宠物伙伴", () =>
            {
                UserPickedPage("monitor");
                _canvas.OpenPetSubView();
                SetExpanded(true);
            }));
            var detachPetItem = new NativeMenuItem(Island.Core.Monitoring.I18n.T(_petDetached ? "收回灵动岛" : "放到桌面"));
            detachPetItem.Click += (_, _) => SetPetDetached(!_petDetached, showWelcomeBack: _petDetached);
            menu.Items.Add(detachPetItem);
            menu.Opening += (_, _) =>
            {
                detachPetItem.Header = Island.Core.Monitoring.I18n.T(_petDetached ? "收回灵动岛" : "放到桌面");
            };

            // ---------- 收起态装饰 ----------
            var decorMenu = new NativeMenu();
            void AddDecor(string label, Func<bool> get, Action<bool> set, Action<Island.App.Services.Settings, bool> persist)
            {
                var mi = new NativeMenuItem(Island.Core.Monitoring.I18n.T(label)) { ToggleType = NativeMenuItemToggleType.CheckBox, IsChecked = get() };
                mi.Click += (_, _) =>
                {
                    bool next = !get();
                    set(next);
                    UpdateSetting(s => persist(s, next));
                    RefreshCollapsedWidth();
                };
                decorMenu.Items.Add(mi);
            }
            AddDecor("刘海融合造型", () => _canvas.DecorNotch, v => _canvas.DecorNotch = v, (s, v) => s.DecorNotch = v);
            AddDecor("字母标识环 C/M/G/D", () => _canvas.DecorLetters, v => _canvas.DecorLetters = v, (s, v) => s.DecorLetters = v);
            var decorHost = new NativeMenuItem(Island.Core.Monitoring.I18n.T("收起态装饰")) { Menu = decorMenu };
            decorMenu.Opening += (_, _) =>
            {
                var items = decorMenu.Items.OfType<NativeMenuItem>().ToList();
                if (items.Count == 2)
                {
                    items[0].IsChecked = _canvas.DecorNotch;
                    items[1].IsChecked = _canvas.DecorLetters;
                }
            };
            menu.Items.Add(decorHost);

            // ---------- 信息胶囊样式 ----------
            var style2Menu = new NativeMenu();
            var heroItem = new NativeMenuItem(Island.Core.Monitoring.I18n.T("数字主角")) { ToggleType = NativeMenuItemToggleType.CheckBox, IsChecked = _canvas.ComboNumericHero };
            var classicItem = new NativeMenuItem(Island.Core.Monitoring.I18n.T("经典版（时间同级）")) { ToggleType = NativeMenuItemToggleType.CheckBox, IsChecked = !_canvas.ComboNumericHero };
            void SetComboStyle(bool hero)
            {
                _canvas.ComboNumericHero = hero;
                UpdateSetting(s => s.ComboNumericHero = hero);
                RefreshCollapsedWidth();
                heroItem.IsChecked = hero;
                classicItem.IsChecked = !hero;
            }
            heroItem.Click += (_, _) => SetComboStyle(true);
            classicItem.Click += (_, _) => SetComboStyle(false);
            style2Menu.Items.Add(heroItem);
            style2Menu.Items.Add(classicItem);
            var style2Host = new NativeMenuItem(Island.Core.Monitoring.I18n.T("胶囊样式")) { Menu = style2Menu };
            style2Menu.Opening += (_, _) =>
            {
                heroItem.IsChecked = _canvas.ComboNumericHero;
                classicItem.IsChecked = !_canvas.ComboNumericHero;
            };
            menu.Items.Add(style2Host);

            // ---------- 行为设置 ----------
            var behMenu = new NativeMenu();
            var topItem = new NativeMenuItem(Island.Core.Monitoring.I18n.T("常驻置顶")) { ToggleType = NativeMenuItemToggleType.CheckBox, IsChecked = _alwaysOnTop };
            topItem.Click += (_, _) =>
            {
                _alwaysOnTop = !_alwaysOnTop;
                ApplyAlwaysOnTop();
                UpdateSetting(s => s.AlwaysOnTop = _alwaysOnTop);
            };
            behMenu.Items.Add(topItem);
            var hideFsItem = new NativeMenuItem(Island.Core.Monitoring.I18n.T("全屏游戏/视频时自动隐藏")) { ToggleType = NativeMenuItemToggleType.CheckBox, IsChecked = _hideFullscreen };
            hideFsItem.Click += (_, _) =>
            {
                _hideFullscreen = !_hideFullscreen;
                ApplyAlwaysOnTop();
                UpdateSetting(s => s.HideFullscreen = _hideFullscreen);
            };
            behMenu.Items.Add(hideFsItem);
            var thruItem = new NativeMenuItem(Island.Core.Monitoring.I18n.T("鼠标穿透")) { ToggleType = NativeMenuItemToggleType.CheckBox, IsChecked = _clickThrough };
            thruItem.Click += (_, _) =>
            {
                _clickThrough = !_clickThrough;
                ApplyClickThrough();
                UpdateSetting(s => s.ClickThrough = _clickThrough);
            };
            behMenu.Items.Add(thruItem);
            var lockPosItem = new NativeMenuItem(Island.Core.Monitoring.I18n.T("锁定当前位置"))
            {
                ToggleType = NativeMenuItemToggleType.CheckBox,
                IsChecked = _settings.PositionLocked,
            };
            lockPosItem.Click += (_, _) => SetPositionLocked(!_settings.PositionLocked);
            behMenu.Items.Add(lockPosItem);
            behMenu.Items.Add(Item("重置位置（顶部居中）", ResetPositionToTopCenter));
            behMenu.Items.Add(new NativeMenuItemSeparator());
            var expMenu = new NativeMenu();
            var expItems = new List<(string Name, string Label, NativeMenuItem Item)>();
            foreach (var (n, label) in new[] { ("hover", "悬停展开"), ("always", "常驻展开"), ("never", "仅点击展开") })
            {
                var mi = new NativeMenuItem(Island.Core.Monitoring.I18n.T(label)) { ToggleType = NativeMenuItemToggleType.Radio, IsChecked = _expandMode == n };
                mi.Click += (_, _) =>
                {
                    _expandMode = n;
                    ApplyExpandMode();
                    UpdateSetting(s => s.ExpandMode = n);
                };
                expItems.Add((n, label, mi));
                expMenu.Items.Add(mi);
            }
            var expHost = new NativeMenuItem(Island.Core.Monitoring.I18n.T("展开方式")) { Menu = expMenu };
            expMenu.Opening += (_, _) =>
            {
                foreach (var it in expItems) it.Item.IsChecked = _expandMode == it.Name;
            };
            behMenu.Items.Add(expHost);

            var clipRetMenu = new NativeMenu();
            var clipRetItems = new List<(string Name, NativeMenuItem Item)>();
            foreach (var n in ClipboardHistory.RetentionOptions)
            {
                var mi = new NativeMenuItem(Island.Core.Monitoring.I18n.T(ClipboardHistory.RetentionLabel(n))) { ToggleType = NativeMenuItemToggleType.Radio, IsChecked = _clipRetention == n };
                mi.Click += (_, _) =>
                {
                    _clipRetention = n;
                    _clips.SetRetention(n);
                    UpdateSetting(s => s.ClipboardRetention = n);
                    RunBg(() =>
                    {
                        if (ClipboardHistory.RetentionDays(_clips.Retention) > 0) _clips.ApplyRetention();
                        _clips.Save();
                        Dispatcher.UIThread.Post(() =>
                        {
                            _canvas.Clips = _clips.Items;
                            _canvas.MarkDirty();
                        });
                    });
                };
                clipRetItems.Add((n, mi));
                clipRetMenu.Items.Add(mi);
            }
            var clipRetHost = new NativeMenuItem(Island.Core.Monitoring.I18n.T("剪贴板保留")) { Menu = clipRetMenu };
            clipRetMenu.Opening += (_, _) =>
            {
                foreach (var it in clipRetItems) it.Item.IsChecked = _clipRetention == it.Name;
            };
            behMenu.Items.Add(clipRetHost);

            bool autoClose = _settings.AutoCloseBuiltin;
            var autoCloseItem = new NativeMenuItem(Island.Core.Monitoring.I18n.T("启动时关闭内建屏")) { ToggleType = NativeMenuItemToggleType.CheckBox, IsChecked = autoClose };
            autoCloseItem.Click += (_, _) =>
            {
                bool next = !autoCloseItem.IsChecked;
                if (!next && DisplayControl.IsBuiltinOff)
                    RunBg(() => DisplayControl.RestoreBuiltin());
                UpdateSetting(s => s.AutoCloseBuiltin = next);
                autoCloseItem.IsChecked = next;
                Console.Error.WriteLine($"[display] 启动自动关内建屏开关 → {next}");
            };
            behMenu.Items.Add(autoCloseItem);
            behMenu.Opening += (_, _) =>
            {
                topItem.IsChecked = _alwaysOnTop;
                hideFsItem.IsChecked = _hideFullscreen;
                thruItem.IsChecked = _clickThrough;
                lockPosItem.IsChecked = _settings.PositionLocked;
                autoCloseItem.IsChecked = _settings.AutoCloseBuiltin;
            };

            menu.Items.Add(new NativeMenuItem(Island.Core.Monitoring.I18n.T("行为")) { Menu = behMenu });

            var langMenu = new NativeMenu();
            foreach (var (code, label) in Island.Core.Monitoring.I18n.GetLanguageChoices())
            {
                string c = code;
                var lmi = new NativeMenuItem(label)
                {
                    ToggleType = NativeMenuItemToggleType.Radio,
                    IsChecked = Island.Core.Monitoring.I18n.NormalizeSettingCode(_settings.Language) == c,
                };
                lmi.Click += (_, _) => SetMacLanguage(c);
                langMenu.Items.Add(lmi);
            }
            menu.Items.Add(new NativeMenuItem(Island.Core.Monitoring.I18n.T("界面语言")) { Menu = langMenu });

            menu.Items.Add(Item("退出", QuitGracefully));
            _tray.Menu = menu;
            _tray.IsVisible = true;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[tray] init failed: {ex}");
        }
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