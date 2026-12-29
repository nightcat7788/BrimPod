using System.IO;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Island.App.Animation;
using Island.App.Services;
using Island.App.Themes;
using Island.Core.Monitoring;
using Island.Native;
using static Island.Native.NativeMethods;

namespace Island.App.Controls;

/// <summary>
/// 灵动岛主窗口：透明置顶分层窗口，驱动弹簧动画、悬停展开、边缘停靠、全屏隐藏。
/// 参考 BrimDeck/MainWindow（分层窗口/主动轮询光标）与 wisland/island.py（弹簧+液桥）。
///
/// 坐标约定（重要）：
/// - 窗口铺满一块矩形区域（比本体大一圈，容纳液桥/阴影/展开面板），Left/Top 是屏幕 DIP；
/// - 本体（胶囊）贴着屏幕边缘锚定（edge 侧 v=0），液桥从边缘"长"出来；
/// - 所有屏幕坐标统一用 DIP（WPF 逻辑像素）；光标物理像素按 DPI 换算成 DIP。
/// </summary>
public partial class IslandWindow : Window
{
    private readonly Settings _settings;
    private readonly SystemMonitor _monitor;
    private readonly Services.WeatherService _weather = new();
    private readonly Services.MediaService _media = new();
    private readonly Services.WinSecretStore _aiSecrets = new();
    private readonly Services.SqliteReadOnlyRunner _aiSqlite = new();
    private readonly AiQuotaEngine _aiQuota;
    private readonly CountdownTimerEngine _countdown;
    private readonly DispatcherTimer _countdownTimer;
    private readonly Services.ImeWatcherService _imeWatcher;
    private readonly PetCompanionEngine _petEngine = new();
    private readonly PetCompanionStore _petStore = new();
    private readonly HoverPettingDetector _petHoverDetector = new();
    private DesktopPetWindow? _desktopPetWindow;
    private bool _petAltDetachCandidate;
    private bool _lastHiddenForFullscreen;
    private string _lastNonPetCompactView = "combo";
    private long _petSaveGeneration;
    private bool _lastPetBubbleVisible;
    private int _lastAiQuotaWanted = -1;
    private readonly double[] _audioBars = new double[16];
    public AiQuotaEngine AiQuota => _aiQuota;
    public ISecretStore AiSecrets => _aiSecrets;
    public event Action? OpenSettingsRequested;
    public event Action<string>? OpenSettingsPageRequested;
    private readonly DispatcherTimer _frame;
    // 帧计时：用真实时间差推进弹簧（固定 dt 会让空闲档动画慢 6 倍）
    private readonly System.Diagnostics.Stopwatch _frameClock = System.Diagnostics.Stopwatch.StartNew();
    private double _lastFrameSeconds;
    // 指针跟踪是「用户正在看/正在等」性质的计时：DispatcherTimer 骑在 WM_TIMER 上，
    // 鼠标持续移动时 tick 最迟到 3.5 秒才来，悬停展开/收起会明显迟滞 → 改用 PromptTimer
    private readonly PromptTimer _pointerTrack;
    private readonly DispatcherTimer _fullscreenCheck;
    // WinEvent 前台切换瞬时钩子：必须由实例字段强引用委托，防止 GC 回收引发原生回调崩溃
    private readonly WinEventDelegate _winEventProc;
    private IntPtr _winEventHookFg;
    private IntPtr _winEventHookMove;
    private int _fgCheckPending;
    private bool _wasActivityActive;
    private string _lastActivityTrackKey = "";
    private readonly PeripheralAlertEvaluator _peripheralAlerts = new();
    private readonly HashSet<string> _alertedQuotaKeys = new(StringComparer.Ordinal);
    private readonly DispatcherTimer _cycleTimer;
    private readonly DispatcherTimer _weatherTimer;
    private readonly DispatcherTimer _islandSwitchTimer;
    private readonly DispatcherTimer _displayFollowTimer;
    private readonly DispatcherTimer _selfTrimTimer;
    private bool _weatherPrimed;

    // 弹簧：折叠宽度/高度、展开进度、液桥拉伸、水滴、挤压
    private readonly Spring _bodyW = new(180, 260, 0.82);
    private readonly Spring _bodyH = new(44, 300, 0.8);
    private readonly Spring _open = new(0, 220, 0.85, 0.001);
    private readonly Spring _neckStretch = new(0, 200, 0.9, 0.01);
    private readonly Spring _drip = new(0, 180, 0.75, 0.05);
    private readonly Spring _squash = new(1, 240, 0.6, 0.001);

    private const double ExpandW = 560, ExpandH = 420;
    private const int HoverOpenMs = 110;
    private const int HoverCloseMs = 400;

    private bool _expanded;
    private bool _dragging;
    private bool _hoverGrow;
    private bool _renderingHooked;
    private bool _windowExpandedBounds = true;
    private long _lastPluginPollMs = Environment.TickCount64 - 12_000;
    private long _lastPluginStamp = -1;
    private bool _hadPluginsDir;
    private int _pluginPolling;
    private readonly ScaleTransform _panelScale = new(1, 1);
    private readonly TranslateTransform _panelOffset = new(0, 0);
    private double _lastOpenP = -1;
    private int _lastSecond = -1;
    private int _lastMinute = -1;
    private SamplerDemand _lastDemand = (SamplerDemand)(-1);
    private int _lastThermalWanted = -1, _lastThermalHighFreq = -1;
    private int _lastDevicesWanted = -1, _lastDevicesHighFreq = -1;
    private int _lastMediaWanted = -1, _lastSpectrumWanted = -1;
    private const double HoverGrowW = 12, HoverGrowH = 3, SpringHoverRatio = 0.68;
    private POINT _dragStartPhys;
    private bool _dockMoveCandidate;
    private bool _dockMoving;
    private bool _expandedDockDrag;
    private bool _rightClickMenuPending;
    private bool _inDockMovePos;
    private bool _expandedBoundsHasOvershoot;
    private bool _lastFreeExpandsUpward;
    private Point _dockGrabOffset;
    private Point _dockWinGrabOffset;
    private Point _dockBodyRelInWin;
    private IntPtr _targetMonitor;
    private double _winLeftDip, _winTopDip, _winWidthDip = 180, _winHeightDip = 56;
    private ExpandedPanel? _expandedPanel;
    private int _selectedPageIndex;
    private Dictionary<string, Services.ControlService.DisplayPref> _cachedDisplayPrefs = new(StringComparer.Ordinal);
    private bool _panelWarmupScheduled;
    private long _mcpSaveSeq;
    private DateTime _pointerEnterSince = DateTime.MinValue;
    private DateTime _pointerLeftSince = DateTime.MinValue;
    private bool _lockedClosed;  // 双击"长关"：不再自动展开
    // 二次启动唤起后保持展开，直到鼠标真的移进岛体（否则悬停收起逻辑会把它马上关掉）
    private bool _keepOpenUntilHover;
    private Palette _palette = Palette.Dark;
    private MonitorSnapshot? _snapshot;
    // 用户显式选择的收起视图（与 PetAutoCycle 轮播临时态分离，避免关窗时把用户选的 pet 覆写成 combo）
    private string _userCompactView = "dash";

    // 本体的屏幕矩形（DIP），每帧由弹簧值计算
    private Rect _bodyRect;

    public IslandWindow(Settings settings)
    {
        _settings = settings;
        _monitor = new SystemMonitor(settings.MonitorIntervalMs);
        _monitor.PreferredNicId = settings.PreferredNetwork;   // 恢复手动网卡选择
        _aiQuota = new AiQuotaEngine(_aiSecrets, _aiSqlite);
        _countdown = new CountdownTimerEngine(defaultPreset: TimeSpan.FromMinutes(_settings.LastTimerMinutes));
        _countdownTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(500) };
        _countdownTimer.Tick += OnCountdownTick;
        _imeWatcher = new Services.ImeWatcherService(Dispatcher);
        _imeWatcher.Changed += OnImeOrCapsChanged;
        _petStore.LoadInto(_petEngine);
        _petEngine.StateChanged += OnPetEngineStateChanged;

        InitializeComponent();

        InitAiQuota();

        SourceInitialized += OnSourceInitialized;
        Loaded += OnLoaded;
        Closed += OnClosed;
        PreviewKeyDown += OnPreviewKeyDown;
        PreviewKeyUp += OnPreviewKeyUp;
        PreviewMouseUp += OnPreviewMouseUp;
        // 滚轮只挂一处：XAML 里 IslandCanvas.MouseWheel="OnMouseWheel"（冒泡阶段）已经挂了。
        // 这里再挂 PreviewMouseWheel（隧道阶段）的话，同一次滚轮先隧道再冒泡执行两遍，
        // 视图索引一次跳两格 —— 所以这里不能再挂。
        // 拖拽捕获丢失（Esc / Alt-Tab / 右键菜单）要复位拖拽态，否则岛体永久压扁
        islandCanvas.LostMouseCapture += OnLostMouseCapture;

        _selectedPageIndex = PageIndexFromName(_settings.LastPage);
        _cachedDisplayPrefs = Services.ControlService.ParseDisplayPrefs(_settings.DisplayPreferences);
        Services.ControlService.SyncDisplayRanges(_cachedDisplayPrefs);

        // 果冻物理：悬停微拉伸，按压缩扁回弹（仅收起态；展开面板不动）
        MouseEnter += (_, _) => { if (!_expanded) { _squash.To(1.07, 240, 0.55); WakeAnimation(); } };
        MouseLeave += (_, _) =>
        {
            _petHoverDetector.Reset();
            if (!_expanded) { _squash.To(1, 240, 0.6); WakeAnimation(); }
        };
        PreviewMouseLeftButtonDown += (_, _) =>
        {
            if (_expanded) return;
            _squash.Snap(0.88); _squash.To(1, 300, 0.5);
            WakeAnimation();
            TrackTripleClick();   // 三击 → 专注模式（半透明+穿透）
        };

        // 监控刷新率（设置中心可调，立即生效并持久化）
        // 见 SetMonitorInterval()

        // 空闲/低频节拍走 Background 优先级（绝不抢占 Input 鼠标点击）；真实弹簧动画由 CompositionTarget.Rendering 即时驱动
        _frame = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(100) };
        _frame.Tick += Frame_Tick;

        _pointerTrack = new PromptTimer(Dispatcher, TimeSpan.FromMilliseconds(30));
        _pointerTrack.Tick += PointerTrack_Tick;

        _winEventProc = OnWinEventCallback;
        // 前台切换已由 SetWinEventHook (<16ms) 实时驱动，定时器退居 2.5s 低频兜底（覆盖同句柄内 D3D 独占状态切换）
        _fullscreenCheck = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(2.5) };
        _fullscreenCheck.Tick += (_, _) => UpdateFullscreenHidden();

        // 天气：按需在首次进入 clock 视图时触发拉取，之后每 30 分钟刷新（非 clock 视图零 HTTPS/TLS 启动开销）
        _weather.Settings = settings;
        _weatherTimer = new DispatcherTimer { Interval = TimeSpan.FromMinutes(30) };
        _weatherTimer.Tick += (_, _) => { if (_weatherPrimed) islandCanvas.Weather = _weather.Get(); };
        _weatherTimer.Start();

        _cycleTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(30) };
        _cycleTimer.Tick += (_, _) => CycleCompact();

        _islandSwitchTimer = new DispatcherTimer();
        _islandSwitchTimer.Tick += (_, _) => { _islandSwitchTimer.Stop(); ApplyTheme(); };

        _displayFollowTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        _displayFollowTimer.Tick += (_, _) =>
        {
            var prefs = _expandedPanel?.CurrentDisplayPreferences ?? _cachedDisplayPrefs;
            if (prefs.Values.Any(p => p.FollowBuiltin))
                Task.Run(() => Services.ControlService.SyncExternalFollowBrightness(prefs));
        };
        UpdateDisplayFollowTimer();

        // 轻量自瘦身定时：启动 35s 后温和回收冷启动空闲页，此后收起待机每 15 分钟温和修剪一次工作集（不清空在用画刷缓存、不做阻塞式 LOH 压缩）
        _selfTrimTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(35) };
        _selfTrimTimer.Tick += (_, _) =>
        {
            _selfTrimTimer.Interval = TimeSpan.FromMinutes(15);
            if (!_expanded) Task.Run(Services.ControlService.TrimSelfIdle);
        };
        _selfTrimTimer.Start();

        ApplyTheme();
    }

    private int ActivePageIndex => _expandedPanel?.CurrentPageIndex ?? _selectedPageIndex;

    private void SelectActivePage(int idx)
    {
        _selectedPageIndex = idx;
        _expandedPanel?.SelectPage(idx);
    }

    private ExpandedPanel EnsureExpandedPanel()
    {
        if (_expandedPanel is not null) return _expandedPanel;

        var ep = new ExpandedPanel
        {
            Opacity = 0,
            Visibility = Visibility.Collapsed,
            IsHitTestVisible = false,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
            Width = 540,
            Height = 380,
            RenderTransformOrigin = new Point(0.5, 0.0),
        };
        var panelTx = new TransformGroup();
        panelTx.Children.Add(_panelScale);
        panelTx.Children.Add(_panelOffset);
        ep.RenderTransform = panelTx;

        ep.CloseRequested += () => SetExpanded(false);
        ep.SettingsRequested += () => OpenSettingsRequested?.Invoke();
        ep.AiQuotaSettingsRequested += () => OpenSettingsPageRequested?.Invoke("aiquota");
        ep.HeaderDragStarted += OnExpandedHeaderDragStarted;
        ep.PageSelected += idx =>
        {
            if (idx == ExpandedPanel.MonitorPageIndex && _selectedPageIndex == ExpandedPanel.MonitorPageIndex)
                ep.Monitor.ExitAnyDetail();
            _selectedPageIndex = idx;
            _settings.LastPage = PageNameFromIndex(idx);
            _settings.RequestSave();
        };
        ep.LoadDisplayPreferences(_settings.DisplayPreferences);
        ep.DisplayPreferencesChanged += json =>
        {
            _settings.DisplayPreferences = json;
            _cachedDisplayPrefs = Services.ControlService.ParseDisplayPrefs(json);
            _settings.RequestSave();
            UpdateDisplayFollowTimer();
        };
        ep.MediaView.OnPrev = () => _media.PreviousTrack();
        ep.MediaView.OnPlayPause = () => _media.TogglePlayPause();
        ep.MediaView.OnNext = () => _media.NextTrack();
        ep.MediaView.OnSeek = sec => _media.SeekTo(sec);
        ep.AiQuotaView.RefreshRequested += () => _ = _aiQuota.RefreshAsync(manual: true);

        ep.Monitor.TempNeedAdmin = _tempNeedAdmin;
        ep.Monitor.Items = ParseItems(_settings.MonitorItems);
        ep.Monitor.ToolTip = "";
        ep.Monitor.ToolTipOpening += OnTempToolTipOpening;
        ep.Monitor.ResetTrafficRequested += () => _monitor.ResetTrafficStats();
        ep.Monitor.Countdown = _countdown.GetSnapshot();
        ep.Monitor.CustomTimerMinutes = _settings.LastTimerMinutes;
        ep.Monitor.CountdownStartRequested += StartCountdownMinutes;
        ep.Monitor.CountdownTogglePauseRequested += ToggleCountdownPause;
        ep.Monitor.CountdownResetRequested += ResetCountdown;
        ep.Monitor.CountdownAcknowledgeRequested += AcknowledgeCountdown;
        ep.Monitor.CountdownRestartLastRequested += RestartCountdownLast;
        ep.Monitor.PetStyle = _settings.PetStyle;
        ep.Monitor.PetColor = _settings.PetColor;
        ep.Monitor.ConfiguredPetAccessory = _settings.PetAccessory;
        ep.Monitor.PetDetached = _settings.PetDetached;
        ep.Monitor.PetState = _petEngine.GetSnapshot(_settings.PetBubbleEnabled, _settings.PetAccessory);
        ep.Monitor.PetActionRequested += TriggerPetAction;
        ep.Monitor.PetAccessorySelected += SetPetAccessory;
        ep.Monitor.PetStyleSelected += SetPetStyle;
        ep.Monitor.PetColorSelected += SetPetColor;
        ep.Monitor.PetDetachedToggled += OnMonitorPetDetachedToggled;
        ep.Monitor.DetachPetDragRequested += DetachPetWithDrag;
        ep.Monitor.Snapshot = _snapshot;
        ep.Monitor.Thermal = _thermal.Current;
        ep.Monitor.CpuHistory = _cpuSeq;
        ep.Monitor.DownHistory = _downSeq;
        ep.Monitor.UpHistory = _upSeq;
        ep.MediaView.Media = islandCanvas.Media;
        ep.DevicesView.LowBatteryThreshold = _settings.PeripheralLowBatteryPercent;
        ep.AiQuotaView.ShowRemaining = _settings.AiQuotaShowRemaining;
        ep.AiQuotaView.WarningPercent = _settings.QuotaWarningPercent;
        ep.AiQuotaView.CriticalPercent = _settings.QuotaCriticalPercent;
        ep.AiQuotaView.Snapshots = _aiQuota.GetSnapshots();
        if (_panelData is not null)
            ep.DataContext = _panelData;

        ep.SelectPage(_selectedPageIndex);
        _expandedPanel = ep;
        Root.Children.Add(ep);
        ApplyPaletteToPanel(ep);

        if (_windowExpandedBounds)
        {
            var expandRect = ComputeBodyRect(ExpandW, ExpandH);
            ep.Margin = new Thickness(
                expandRect.X - _winLeftDip + (ExpandW - ep.Width) / 2,
                expandRect.Y - _winTopDip + (ExpandH - ep.Height) / 2,
                0, 0);
        }
        return ep;
    }

    private void ScheduleExpandedPanelWarmup()
    {
        if (_expandedPanel is not null || _panelWarmupScheduled) return;
        _panelWarmupScheduled = true;
        Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
        {
            if (!IsLoaded) return;
            EnsureExpandedPanel();
            if (_panelData is null) RequestPanelData();
        }));
    }

    private void UpdateDisplayFollowTimer()
    {
        var prefs = _expandedPanel?.CurrentDisplayPreferences ?? _cachedDisplayPrefs;
        bool anyFollow = prefs.Values.Any(p => p.FollowBuiltin);
        if (anyFollow) _displayFollowTimer.Start();
        else _displayFollowTimer.Stop();
    }

    private const int HotkeyToggleId = 0xB001;
    private const int HotkeyViewId = 0xB002;
    private const int HotkeyPageId = 0xB003;

    private static string PageNameFromIndex(int idx) => idx switch
    {
        ExpandedPanel.QuotaPageIndex => "quota",
        ExpandedPanel.MediaPageIndex => "media",
        ExpandedPanel.ShelfPageIndex => "clips",
        ExpandedPanel.DevicesPageIndex => "devices",
        ExpandedPanel.ControlPageIndex => "control",
        _ => "monitor",
    };

    private static int PageIndexFromName(string? name) => name switch
    {
        "quota" => ExpandedPanel.QuotaPageIndex,
        "media" => ExpandedPanel.MediaPageIndex,
        "clips" => ExpandedPanel.ShelfPageIndex,
        "devices" => ExpandedPanel.DevicesPageIndex,
        "control" => ExpandedPanel.ControlPageIndex,
        _ => ExpandedPanel.MonitorPageIndex,
    };

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        IntPtr hwnd = new System.Windows.Interop.WindowInteropHelper(this).Handle;
        IntPtr ex = GetWindowLongPtr(hwnd, GWL_EXSTYLE);
        long style = ex.ToInt64() | WS_EX_LAYERED | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE;
        SetWindowLongPtr(hwnd, GWL_EXSTYLE, new IntPtr(style));
        Topmost = _settings.AlwaysOnTop;
        ApplyScreenshotAffinity();
        System.Windows.Interop.HwndSource.FromHwnd(hwnd)?.AddHook(OnWndProc);
        RegisterHotKey(hwnd, HotkeyToggleId, MOD_CTRL | MOD_ALT, 0x20 /* VK_SPACE：展开/收起 */);
        RegisterHotKey(hwnd, HotkeyViewId, MOD_CTRL | MOD_ALT, 0x44 /* VK_D：切换收起样式 */);
        RegisterHotKey(hwnd, HotkeyPageId, MOD_CTRL | MOD_ALT, 0x53 /* VK_S：切换展开页签 */);
        _winEventHookFg = SetWinEventHook(
            EVENT_SYSTEM_FOREGROUND, EVENT_SYSTEM_FOREGROUND, IntPtr.Zero,
            _winEventProc, 0, 0, WINEVENT_OUTOFCONTEXT | WINEVENT_SKIPOWNPROCESS);
        _winEventHookMove = SetWinEventHook(
            EVENT_SYSTEM_MOVESIZEEND, EVENT_SYSTEM_MOVESIZEEND, IntPtr.Zero,
            _winEventProc, 0, 0, WINEVENT_OUTOFCONTEXT | WINEVENT_SKIPOWNPROCESS);
        // 首帧映射前直接一步定位：常驻展开用展开尺寸，默认收起态直接定位到紧凑胶囊表面，彻底消除首帧 600×440 分层位图分配
        islandCanvas.Pet.Style = _settings.PetStyle;
        islandCanvas.Pet.ColorTheme = _settings.PetColor;
        islandCanvas.PetBubbleEnabled = _settings.PetBubbleEnabled;
        SyncPetCompanionUi(_petEngine.GetSnapshot(_settings.PetBubbleEnabled, _settings.PetAccessory), invalidate: false);
        islandCanvas.DecorNotch = _settings.DecorNotch;
        islandCanvas.DecorLetters = _settings.DecorLetters;
        islandCanvas.ComboNumericHero = _settings.ComboNumericHero;
        islandCanvas.GlassReflection = _settings.GlassReflection;
        islandCanvas.Edge = _settings.Edge;
        _userCompactView = _settings.CompactView;
        if (!string.Equals(_userCompactView, "pet", StringComparison.OrdinalIgnoreCase))
            _lastNonPetCompactView = _userCompactView;
        islandCanvas.CompactView = ResolveEffectiveCompactView(_settings.PetHoverOnly ? "pet" : _userCompactView);
        islandCanvas.ComboItems = ParseComboItems(_settings.ComboItems);
        ApplyDashItems();
        islandCanvas.Palette = _palette;
        RestoreTargetMonitorFromSettings();

        if (_settings.ExpandMode == "always")
        {
            EnsureExpandedPanel();
            PositionOnEdge();
        }
        else
        {
            var s = CurrentCollapsedSize();
            _lastAutoW = s.Width;
            _bodyW.Snap(s.Width); _bodyH.Snap(s.Height);
            _bodyRect = ComputeBodyRect(_bodyW.Value, _bodyH.Value);
            SyncCompactWindowBounds();
        }
    }

    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        _dpiScale = double.IsFinite(newDpi.DpiScaleX) && newDpi.DpiScaleX > 0.1 ? newDpi.DpiScaleX : 0;
        _screenDip = null;
        if (_dockMoving) MoveDockToCurrentCursor();
        else PositionOnEdge();
    }

    private IntPtr OnWndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        // 不拦截 WM_DPICHANGED，交由 WPF HwndTarget 更新 Per-Monitor V2 DPI 并触发 OnDpiChanged
        if (msg == 0x0219 && wParam.ToInt32() == 0x0007) Services.DeviceService.NotifyDevicesChanged();   // WM_DEVICECHANGE / DBT_DEVNODES_CHANGED：外设插拔立即重扫
        else if (msg == 0x007E) { RestoreTargetMonitorFromSettings(); _dpiScale = 0; _screenDip = null; PositionOnEdge(); }   // 显示器拓扑变化后重定位（匹配原屏或回退主屏）
        else if (msg == WM_SETTINGCHANGE && _settings.Theme == "Auto") ApplyTheme();   // 壁纸/深浅切换跟随
        else if (msg == WM_HOTKEY)
        {
            int id = wParam.ToInt32();
            if (id == HotkeyToggleId)
            {
                if (_focusFade) { _focusFade = false; Opacity = 1.0; }
                ToggleExpand();
                handled = true;
            }
            else if (id == HotkeyViewId)
            {
                if (_focusFade) { _focusFade = false; Opacity = 1.0; }
                string[] coreViews = { "clock", "combo", "dash", "ai", "media", "pet" };
                int cur = Array.IndexOf(coreViews, _userCompactView);
                if (cur < 0) cur = 0;
                for (int step = 0; step < coreViews.Length; step++)
                {
                    cur = (cur + 1) % coreViews.Length;
                    if (!_settings.PetDetached || coreViews[cur] != "pet") break;
                }
                SetCompactView(coreViews[cur]);
                handled = true;
            }
            else if (id == HotkeyPageId)
            {
                if (_focusFade) { _focusFade = false; Opacity = 1.0; }
                var ep = EnsureExpandedPanel();
                if (!_expanded) { _lockedClosed = false; SetExpanded(true); _keepOpenUntilHover = true; }
                else ep.CycleNextPage();
                _selectedPageIndex = ep.CurrentPageIndex;
                _settings.LastPage = PageNameFromIndex(_selectedPageIndex);
                _settings.RequestSave();
                handled = true;
            }
        }
        return IntPtr.Zero;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        // 心跳日志放后台写盘，避免启动期在 UI 线程同步建目录/写文件
        string edgeForLog = _settings.Edge;
        _ = Task.Run(() =>
        {
            try
            {
                SystemMonitor.AppendRunLog(
                    $"[{DateTime.Now:HH:mm:ss}] island-up pid={Environment.ProcessId} edge={edgeForLog}\n");
            }
            catch { }
        });

        // 1. 先恢复外观与视图状态（纯内存属性，不触发多次窗口重排与页面重复加载）
        if (_settings.ClickThrough) SetClickThrough(true);   // 恢复上次的穿透状态
        islandCanvas.Pet.Style = _settings.PetStyle;
        islandCanvas.Pet.ColorTheme = _settings.PetColor;
        islandCanvas.DecorNotch = _settings.DecorNotch;
        islandCanvas.DecorLetters = _settings.DecorLetters;
        islandCanvas.ComboNumericHero = _settings.ComboNumericHero;
        islandCanvas.GlassReflection = _settings.GlassReflection;
        islandCanvas.Edge = _settings.Edge;
        _userCompactView = _settings.CompactView;
        if (!string.Equals(_userCompactView, "pet", StringComparison.OrdinalIgnoreCase))
            _lastNonPetCompactView = _userCompactView;
        islandCanvas.CompactView = ResolveEffectiveCompactView(_settings.PetHoverOnly ? "pet" : _userCompactView);
        ApplyItemFilters();                          // dash/combo/监控页 显示项注入
        SelectActivePage(PageIndexFromName(_settings.LastPage));
        ApplyPalette(_palette);                      // 冻结画刷并同步配色与页签高亮（不再重复调 SelectPage）

        // 2. 一步定位窗口：收起态直接用紧凑尺寸单次 SetWindowPos，省去先扩 1120×500 再缩回的双重分层表面分配
        var s = CurrentCollapsedSize();
        _lastAutoW = s.Width;
        _bodyW.Snap(s.Width); _bodyH.Snap(s.Height);
        _bodyRect = ComputeBodyRect(_bodyW.Value, _bodyH.Value);
        ApplyExpandMode();
        if (!_expanded)
            SyncCompactWindowBounds();
        else
            SyncExpandedWindowBounds();
        islandCanvas.BodyRect = RenderKit.SafeRect(
            _bodyRect.X - _winLeftDip, _bodyRect.Y - _winTopDip, _bodyRect.Width, _bodyRect.Height);
        islandCanvas.InvalidateVisual();

        // 3. 挂接事件；采样器与 CoreAudio 放到首帧渲染后的 Background 队列启动，避免在首帧 UpdateLayeredWindow 前抢占线程池与内核锁
        _monitor.Snapshot += OnMonitorSnapshot;
        Services.DeviceService.Updated += OnDevicesUpdated;

        // 剪贴板监听立即挂钩（<0.1ms），持久化历史恢复已在 Attach 内转后台线程
        Services.ClipboardService.Attach(
            new System.Windows.Interop.WindowInteropHelper(this).Handle, _settings.ClipboardRetention);
        Services.ClipboardService.Changed += OnClipboardChanged;

        // 文件中转：岛体接受拖放
        AllowDrop = true;
        Drop += OnFilesDrop;

        _media.Updated += OnMediaUpdated;

        _volume.Changed += OnVolumeChanged;
        _thermal.Updated += OnThermalUpdated;
        Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
        {
            if (!IsLoaded) return;
            _monitor.Start();
            _volume.Start();
        }));
        try { Microsoft.Win32.SystemEvents.PowerModeChanged += OnPowerModeChanged; } catch { }

        // 懒加载温度 Tooltip：仅在实际悬停弹出时构建可视化树
        islandCanvas.ToolTip = "";
        islandCanvas.ToolTipOpening += OnTempToolTipOpening;

        if (_settings.MigratedOnLoad)
            _settings.RequestSave();
        StartPetCycle();   // 必须在恢复视图之后：仅 pet/combo 视图才会启动轮换

        _frame.Start();
        SyncPointerTrackState();
        _fullscreenCheck.Start();
        InitOptionalAssistantServices();
        if (_settings.PetDetached)
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() => { if (IsLoaded && _settings.PetDetached) SetPetDetached(true); }));
    }

    private void InitOptionalAssistantServices()
    {
        _notifications.NotificationReceived += OnSystemNotificationReceived;
        _notifications.Failed += OnNotificationFailed;
        _notifications.Configure(_settings.NotificationsEnabled, _settings.NotificationsAppFilter);
        _translator = new Services.SelectionTranslateService(
            Dispatcher,
            () => _settings,
            () => _aiSecrets.Get("translate_api_key"));
        _translator.Translated += OnSelectionTranslated;
        _imeWatcher.SetEnabled(_settings.ImeToastEnabled);
        UpdateFullscreenHidden();
    }

    private void OnImeOrCapsChanged(Services.ImeToastEvent ev)
    {
        if (IsLoaded && _settings.PetContextReactEnabled)
        {
            _petEngine.TriggerAction(PetActionKind.ImeSwitch);
            SyncPetCompanionUi(_petEngine.GetSnapshot(_settings.PetBubbleEnabled, _settings.PetAccessory), invalidate: !_expanded && islandCanvas.CompactView == "pet");
        }
        if (!_settings.ImeToastEnabled || _expanded || Visibility != Visibility.Visible || !IsLoaded)
            return;
        ShowLiveActivity(new ActivityView
        {
            Kind = ev.Kind,
            BadgeGlyph = ev.BadgeGlyph,
            Label = ev.Label,
            Subtitle = ev.Subtitle,
            CustomTint = ev.Highlight
                ? (ev.Kind == "caps" ? _palette.Warning : _palette.Accent)
                : _palette.TextDim,
            RequiredWidth = islandCanvas.MeasureActivityWidth(ev.Label, ev.Subtitle, 168),
            Until = DateTime.Now.AddMilliseconds(1500),
        });
    }

    /// <summary>应用截图/录屏隐藏亲和性（Windows WDA_EXCLUDEFROMCAPTURE）。</summary>
    public void ApplyScreenshotAffinity()
    {
        IntPtr hwnd = new System.Windows.Interop.WindowInteropHelper(this).Handle;
        if (hwnd != IntPtr.Zero)
        {
            try
            {
                SetWindowDisplayAffinity(hwnd, _settings.HideInScreenshots ? WDA_EXCLUDEFROMCAPTURE : WDA_NONE);
            }
            catch { }
        }
        _desktopPetWindow?.UpdateHideInScreenshots(_settings.HideInScreenshots);
    }

    /// <summary>设置中心修改行为选项（避让按钮、浏览器避让、输入法提示、外设阈值、白名单、通知、翻译、任务栏吸附、截图中隐藏）后立即生效。</summary>
    public void NotifyBehaviorOptionsChanged()
    {
        ApplyScreenshotAffinity();
        _imeWatcher.SetEnabled(_settings.ImeToastEnabled);
        _notifications.Configure(_settings.NotificationsEnabled, _settings.NotificationsAppFilter);
        if (!_settings.TaskbarDockEnabled && _settings.TaskbarDocked)
        {
            _settings.TaskbarDocked = false;
            _settings.RequestSave();
        }
        if (_expandedPanel is { } ep)
        {
            ep.DevicesView.LowBatteryThreshold = _settings.PeripheralLowBatteryPercent;
            if (_expanded && ep.CurrentPageIndex == ExpandedPanel.DevicesPageIndex)
                ep.DevicesView.InvalidateVisual();
        }
        CheckPeripheralAlerts();
        UpdateFullscreenHidden();
        PositionOnEdge();
    }

    /// <summary>供 --self-test 验收：是否处于完全静止零帧状态。</summary>
    public bool IsIdleZeroFrame => !_renderingHooked && _open.AtRest && _bodyW.AtRest && _bodyH.AtRest;

    private void OnClosed(object? sender, EventArgs e)
    {
        IntPtr hwnd = new System.Windows.Interop.WindowInteropHelper(this).Handle;
        if (hwnd != IntPtr.Zero)
        {
            UnregisterHotKey(hwnd, HotkeyToggleId);
            UnregisterHotKey(hwnd, HotkeyViewId);
            UnregisterHotKey(hwnd, HotkeyPageId);
        }
        if (_winEventHookFg != IntPtr.Zero) { UnhookWinEvent(_winEventHookFg); _winEventHookFg = IntPtr.Zero; }
        if (_winEventHookMove != IntPtr.Zero) { UnhookWinEvent(_winEventHookMove); _winEventHookMove = IntPtr.Zero; }
        _frame.Stop(); _fullscreenCheck.Stop(); _countdownTimer.Stop();
        _cycleTimer.Stop(); _weatherTimer.Stop();
        _islandSwitchTimer.Stop(); _displayFollowTimer.Stop(); _selfTrimTimer.Stop();
        _expandedPanel?.StopTimers();
        _pointerTrack.Stop(); _pointerTrack.Dispose();
        _imeWatcher.Changed -= OnImeOrCapsChanged;
        _imeWatcher.Dispose();
        _petEngine.StateChanged -= OnPetEngineStateChanged;
        try { _petStore.FlushAndSave(_petEngine); } catch { }
        _petStore.Dispose();
        // 服务是长驻的：不解绑的话，它们会一直持有这个已关闭的窗口
        _monitor.Snapshot -= OnMonitorSnapshot;
        _media.Updated -= OnMediaUpdated;
        Services.ClipboardService.Changed -= OnClipboardChanged;
        Services.DeviceService.Updated -= OnDevicesUpdated;
        _volume.Changed -= OnVolumeChanged;
        _thermal.Updated -= OnThermalUpdated;
        _aiQuota.Updated -= OnAiQuotaUpdated;
        try { Microsoft.Win32.SystemEvents.PowerModeChanged -= OnPowerModeChanged; } catch { }   // 解绑温度回调（服务长驻，不解绑会一直持有已关闭的窗口）
        islandCanvas.LostMouseCapture -= OnLostMouseCapture;
        PreviewKeyDown -= OnPreviewKeyDown;
        PreviewKeyUp -= OnPreviewKeyUp;
        PreviewMouseUp -= OnPreviewMouseUp;
        islandCanvas.ToolTipOpening -= OnTempToolTipOpening;
        if (_expandedPanel is not null)
        {
            _expandedPanel.Monitor.ToolTipOpening -= OnTempToolTipOpening;
            _expandedPanel.Monitor.PetActionRequested -= TriggerPetAction;
            _expandedPanel.Monitor.PetAccessorySelected -= SetPetAccessory;
            _expandedPanel.Monitor.PetStyleSelected -= SetPetStyle;
            _expandedPanel.Monitor.PetColorSelected -= SetPetColor;
            _expandedPanel.Monitor.PetDetachedToggled -= OnMonitorPetDetachedToggled;
            _expandedPanel.Monitor.DetachPetDragRequested -= DetachPetWithDrag;
            _expandedPanel.HeaderDragStarted -= OnExpandedHeaderDragStarted;
        }
        CloseDesktopPetWindow();
        if (_renderingHooked)
        {
            CompositionTarget.Rendering -= OnCompositionRendering;
            _renderingHooked = false;
        }
        _notifications.NotificationReceived -= OnSystemNotificationReceived;
        _notifications.Failed -= OnNotificationFailed;
        _notifications.Dispose();
        if (_translator is not null)
        {
            _translator.Translated -= OnSelectionTranslated;
            _translator.Dispose();
            _translator = null;
        }
        _taskbarPreviewWin?.Close();
        _taskbarPreviewWin = null;
        Services.ClipboardService.Detach();   // 摘掉剪贴板监听（窗口关了就不该再记录）
        Services.DeviceService.Stop();        // 停掉设备电量轮询（不随窗口常驻）
        StopMonitor();
        _volume.Dispose();
        _thermal.Dispose();
        _media.Dispose();
        _weather.Dispose();
        _aiQuota.Dispose();
        _settings.CompactView = _userCompactView;
        _settings.Save();
    }

    /// <summary>
    /// 停掉监控采样：StopAndWait = 停表 + 等在途采样结束。
    /// 直接 Dispose 不会等在途 tick，那一轮采样会在已释放的计数器上抛
    /// ObjectDisposedException，被采样线程记进 run.log —— 写出误导性的 "sample-failed"。
    /// </summary>
    private void StopMonitor()
    {
        _monitor.StopAndWait(500);
        // Dispose 走同一条路径且幂等，负责释放 PDH 句柄等资源
        _monitor.Dispose();
    }

    // ---------- 主循环 ----------
    private readonly Services.VolumeService _volume = new();
    private readonly Services.ThermalService _thermal = new();

    // 历史环形缓冲（走势图）：36 点 + 预分配复用展开缓冲（每秒零数组分配）
    private readonly double[] _cpuHist = new double[36];
    private readonly double[] _downHist = new double[36];
    private readonly double[] _upHist = new double[36];
    private readonly double[] _cpuSeq = new double[36];
    private readonly double[] _downSeq = new double[36];
    private readonly double[] _upSeq = new double[36];
    private int _histIdx;
    private double _netMax = 1; // 网速自归一化的滑动峰值

    private void OnCompositionRendering(object? sender, EventArgs e) => FrameStep();

    private void Frame_Tick(object? sender, EventArgs e) => FrameStep();

    /// <summary>
    /// 立即唤醒高刷动画渲染：避免待机期 _frame 处于 500ms–3000ms 低频档时，
    /// 展开/悬停/切视图要干等下一次低频 tick 才开始动。
    /// </summary>
    private void WakeAnimation()
    {
        if (!IsLoaded) return;
        if (!_renderingHooked)
        {
            _renderingHooked = true;
            _lastFrameSeconds = _frameClock.Elapsed.TotalSeconds;
            if (_frame.IsEnabled) _frame.Stop();
            CompositionTarget.Rendering += OnCompositionRendering;
        }
    }

    private void FrameStep()
    {
        // 真实帧间隔：动画活跃时挂接 CompositionTarget.Rendering 实现 120Hz/144Hz+ 高刷平滑渲染，
        // 静止后自动解绑以保持极低待机功耗。
        double now = _frameClock.Elapsed.TotalSeconds;
        double dt = Math.Clamp(now - _lastFrameSeconds, 0.0, 0.05);
        _lastFrameSeconds = now;
        _bodyW.Step(dt); _bodyH.Step(dt); _open.Step(dt);
        _neckStretch.Step(dt); _drip.Step(dt); _squash.Step(dt);

        FrameStepBody(dt);
    }

    private void FrameStepBody(double dt)
    {

        // 动态帧率（参考 BrimDeck/wisland 的省电做法），三档：
        //   弹簧在动 / 有临时活动 → 60fps
        //   小形象视图（连续帧动画）→ 30fps
        //   其它静止态 → 10fps
        // ⚠️ 之前把 "dash" 也算进 busy：仪表盘的数据全是 1Hz 快照、���面里没有时钟，
        // 却常年 60fps 重建 640×500 的分层表面（实测单核 28%）。
        bool moving = !_bodyW.AtRest || !_bodyH.AtRest || !_open.AtRest ||
                      !_squash.AtRest || !_drip.AtRest;
        bool activity = islandCanvas.Activity is { } a && DateTime.Now < a.Until;
        if (activity != _wasActivityActive)
        {
            _wasActivityActive = activity;
            if (!_expanded)
            {
                _lastAutoW = -1;
                ApplyAutoCollapsedWidth();
                moving = !_bodyW.AtRest || !_bodyH.AtRest;
            }
        }
        string compactView = islandCanvas.CompactView;
        bool petFrames = !_expanded && compactView == "pet";
        bool petViewOpen = _expanded && ActivePageIndex == ExpandedPanel.MonitorPageIndex
                        && _expandedPanel?.Monitor.IsPetViewOpen == true;
        bool wantMedia = (_expanded && ActivePageIndex == ExpandedPanel.MediaPageIndex)
                      || (!_expanded && compactView == "media");
        bool wantMediaSession = wantMedia || ((petFrames || petViewOpen) && _settings.PetContextReactEnabled);
        if (_lastMediaWanted != (wantMediaSession ? 1 : 0))
        {
            _lastMediaWanted = wantMediaSession ? 1 : 0;
            _media.SetWanted(wantMediaSession);
        }
        if (_lastSpectrumWanted != (wantMedia ? 1 : 0))
        {
            _lastSpectrumWanted = wantMedia ? 1 : 0;
            _media.SetSpectrumWanted(wantMedia);
        }
        bool mediaFrames = wantMedia && _media.Current.IsPlaying;
        if (mediaFrames)
        {
            _media.CopyBars(_audioBars);
            islandCanvas.AudioBars = _audioBars;
            if (_expanded && _expandedPanel is { } mediaEp)
            {
                mediaEp.MediaView.SetAudioBars(_audioBars);
                mediaEp.MediaView.InvalidateVisual();
            }
        }
        bool busy = moving || activity;
        if (busy && !_renderingHooked)
        {
            _renderingHooked = true;
            if (_frame.IsEnabled) _frame.Stop();   // 动画期间停掉 _frame，避免每帧双跑 FrameStep() 抢占输入
            CompositionTarget.Rendering += OnCompositionRendering;
        }
        else if (!busy && _renderingHooked)
        {
            _renderingHooked = false;
            CompositionTarget.Rendering -= OnCompositionRendering;
            if (!_frame.IsEnabled) _frame.Start();
        }

        // 整条移动期间保留手动屏幕坐标，不能被基于旧设置的自动布局拉回。
        if (!_dockMoving) _bodyRect = ComputeBodyRect(_bodyW.Value, _bodyH.Value);

        // 动态收放分层窗口表面：展开/动画目标超出当前窗口时立扩，收起静止后紧凑包裹胶囊
        // （收起态像素面积可降低 86%–96%，大幅压低 wpfgfx 合成 CPU 与分层位图显存/内存占用）
        if (_expanded || _open.Target > 0 || !_open.AtRest || (_dragging && !_dockMoveCandidate && !_dockMoving))
        {
            double reqW = RequiredExpandedWidth();
            bool freeNeedsSync = _settings.Edge == "free" && _windowExpandedBounds && !_dockMoving && (
                _bodyRect.X - WindowMargin < _winLeftDip - 0.5
                || _bodyRect.Right + WindowMargin > _winLeftDip + _winWidthDip + 0.5
                || _bodyRect.Y - WindowMargin < _winTopDip - 0.5
                || _bodyRect.Bottom + WindowMargin > _winTopDip + _winHeightDip + 0.5
                || (_expanded && _open.AtRest && _bodyW.AtRest && _bodyH.AtRest && _expandedBoundsHasOvershoot));
            if (!_windowExpandedBounds || reqW > _winWidthDip + 0.5
                || (_expanded && _open.AtRest && _bodyW.AtRest && _winWidthDip - reqW > 12)
                || freeNeedsSync)
                SyncExpandedWindowBounds();
        }
        else if (moving)
        {
            if (_windowExpandedBounds)
            {
                if (RequiredExpandedWidth() > _winWidthDip + 0.5)
                    SyncExpandedWindowBounds();
            }
            else
            {
                double needLeft = _bodyRect.X - CompactPadX;
                double needRight = _bodyRect.Right + CompactPadX;
                double needTop = _bodyRect.Y - CompactPadY;
                double needBottom = _bodyRect.Bottom + CompactPadY;
                if (needLeft < _winLeftDip || needRight > _winLeftDip + _winWidthDip
                    || needTop < _winTopDip || needBottom > _winTopDip + _winHeightDip
                    || _bodyW.Target + CompactPadX * 2 > _winWidthDip + 0.5
                    || _bodyH.Target + CompactPadY * 2 > _winHeightDip + 0.5)
                {
                    SyncCompactWindowBounds(includeTargetOvershoot: true);
                }
            }
        }
        else
        {
            SyncCompactWindowBounds();
        }

        // 展开动画结束后再换上后台新建的面板数据：动画中途整面板重绑会让展开掉帧
        if (_pendingPanelData is { } pendingPd && _open.AtRest)
        {
            _pendingPanelData = null;
            ApplyPanelData(pendingPd);
        }

        // 本体矩形（窗口相对 DIP）注入自绘控件；位置或尺寸跳变（如重定位/Snap）时也强制重绘
        var nextBody = RenderKit.SafeRect(
            _bodyRect.X - _winLeftDip, _bodyRect.Y - _winTopDip, _bodyRect.Width, _bodyRect.Height);
        bool bodyChanged = nextBody != islandCanvas.BodyRect;
        islandCanvas.BodyRect = nextBody;

        islandCanvas.DripRadius = _drip.Value;
        islandCanvas.Squash = _squash.Value;
        islandCanvas.IsExpanded = _open.Value > 0.5;
        islandCanvas.Edge = _settings.Edge;

        // 仅在需要光标追踪时才调 Win32 GetCursorPos（ClickThrough 且非 pet 时跳过，零系统调用）
        if (petFrames || (!_expanded && !_settings.ClickThrough))
        {
            var cursor = CursorDip();
            var bc = BodyCenter;
            islandCanvas.LookPoint = new Point(cursor.X - bc.X, cursor.Y - bc.Y);
            bool near = !_expanded && System.Windows.Rect.Inflate(_bodyRect, 24, 18).Contains(cursor);
            islandCanvas.PointerNear = !_expanded && System.Windows.Rect.Inflate(_bodyRect, 60, 60).Contains(cursor);
            if (islandCanvas.PointerNear && !_settings.ClickThrough)
                ScheduleExpandedPanelWarmup();
            if (!_settings.ClickThrough) ApplyHoverGrow(near);
        }
        else if (_hoverGrow)
        {
            ApplyHoverGrow(false);
        }

        bool petBubbleNow = false;
        if (petFrames || petViewOpen || _lastPetBubbleVisible)
        {
            var petSnap = _petEngine.GetSnapshot(_settings.PetBubbleEnabled, _settings.PetAccessory);
            islandCanvas.PetState = petSnap;
            if (_expandedPanel is { } petSyncEp)
                petSyncEp.Monitor.PetState = petSnap;
            petBubbleNow = Visibility == Visibility.Visible && islandCanvas.ShouldShowPetBubble;
            if (petBubbleNow != _lastPetBubbleVisible)
            {
                _lastPetBubbleVisible = petBubbleNow;
                if (!_expanded && !_dockMoving) SyncCompactWindowBounds();
                islandCanvas.InvalidateVisual();
            }
        }

        bool petActiveAnim = (petFrames && (islandCanvas.Pet.IsActiveAnimation(islandCanvas.LookPoint, islandCanvas.PointerNear) || petBubbleNow))
                          || (petViewOpen && _expandedPanel?.Monitor.IsPetPreviewAnimating == true);

        var nextFrameInterval = TimeSpan.FromMilliseconds(IslandScheduling.FrameIntervalMs(
            busy, mediaFrames, petFrames || petViewOpen,
            petActiveAnim,
            _expanded, compactView));
        if (_frame.Interval != nextFrameInterval)
            _frame.Interval = nextFrameInterval;

        if (petViewOpen && _expandedPanel is { } petViewEp)
            petViewEp.Monitor.InvalidateVisual();

        // 小形象情境（拓麻歌子式：温度/磁盘状态直接读现有快照，零新增采集）
        if (petFrames)
        {
            islandCanvas.Pet.CpuTemp = _thermal.Current?.CpuTemp;
            islandCanvas.Pet.DiskActive = _snapshot?.DiskUsagePercent ?? 0;
        }

        // JSON 只读积木插件后台轮询（按目录存在与修改时间变更触发，无插件零 Dispatcher 唤醒）
        long tickMs = Environment.TickCount64;
        long pluginInterval = _hadPluginsDir ? 5000 : 15000;
        if (tickMs - _lastPluginPollMs >= pluginInterval && System.Threading.Interlocked.CompareExchange(ref _pluginPolling, 1, 0) == 0)
        {
            _lastPluginPollMs = tickMs;
            _ = Task.Run(() =>
            {
                try
                {
                    string pDir = JsonPluginEngine.DefaultPluginsDirectory();
                    bool exists = Directory.Exists(pDir);
                    _hadPluginsDir = exists;
                    if (!exists)
                    {
                        if (_lastPluginStamp != 0)
                        {
                            _lastPluginStamp = 0;
                            Dispatcher.BeginInvoke(() =>
                            {
                                bool had = islandCanvas.PluginCards is { Count: > 0 };
                                islandCanvas.PluginCards = Array.Empty<ResolvedPluginCard>();
                                if (had) { ApplyAutoCollapsedWidth(); islandCanvas.InvalidateVisual(); }
                            });
                        }
                        return;
                    }
                    long stamp = ComputePluginDirStamp(pDir);
                    if (stamp == _lastPluginStamp) return;
                    _lastPluginStamp = stamp;
                    var cards = JsonPluginEngine.LoadAll(pDir);
                    Dispatcher.BeginInvoke(() =>
                    {
                        bool had = islandCanvas.PluginCards is { Count: > 0 };
                        bool has = cards.Count > 0;
                        islandCanvas.PluginCards = cards;
                        if (had || has)
                        {
                            ApplyAutoCollapsedWidth();
                            islandCanvas.InvalidateVisual();
                        }
                    });
                }
                catch { }
                finally { System.Threading.Volatile.Write(ref _pluginPolling, 0); }
            });
        }

        // 天气：仅 clock 视图需要展示，首次进入 clock 时异步拉取，同步给画布并重测宽度
        if (!_expanded && compactView == "clock" && !_weatherPrimed)
        {
            _weatherPrimed = true;
            islandCanvas.Weather = _weather.Get();
        }
        var latestWeather = _weather.Current;
        if (!ReferenceEquals(islandCanvas.Weather, latestWeather))
        {
            islandCanvas.Weather = latestWeather;
            if (!_expanded && compactView == "clock")
            {
                ApplyAutoCollapsedWidth();
                islandCanvas.InvalidateVisual();
            }
        }

        // 时钟跳动：clock 视图按秒重绘；combo 仅显示 HH:mm，仅在跨分钟时重绘（杜绝 combo 每秒重复排版与重绘）
        var nowDt = DateTime.Now;
        bool needClockRedraw = false;
        if (!_expanded)
        {
            if (compactView == "clock")
            {
                int sec = nowDt.Second;
                if (sec != _lastSecond)
                {
                    _lastSecond = sec;
                    _lastMinute = nowDt.Minute;
                    ApplyAutoCollapsedWidth();
                    needClockRedraw = true;
                }
            }
            else if (compactView == "combo")
            {
                int min = nowDt.Minute;
                if (min != _lastMinute)
                {
                    _lastMinute = min;
                    ApplyAutoCollapsedWidth();
                    needClockRedraw = true;
                }
            }
        }

        if (busy || bodyChanged || petFrames || (!_expanded && mediaFrames) || needClockRedraw)
            islandCanvas.InvalidateVisual();

        // 「容器先于内容」动效耦合：仅在 openP 实际变化时写 WPF DP，收起完全静止后 Collapsed 退出视觉树
        double openP = Math.Clamp(_open.Value, 0.0, 1.0);
        if (Math.Abs(openP - _lastOpenP) > 0.0005)
        {
            _lastOpenP = openP;
            if (openP <= 0.001)
            {
                if (_expandedPanel is { } epHide)
                {
                    epHide.Opacity = 0;
                    epHide.IsHitTestVisible = false;
                    epHide.Visibility = Visibility.Collapsed;
                }
            }
            else
            {
                var epShow = EnsureExpandedPanel();
                bool wasCollapsed = epShow.Visibility != Visibility.Visible;
                if (wasCollapsed)
                {
                    epShow.Visibility = Visibility.Visible;
                    InvalidateActiveExpandedPage();
                }
                epShow.Opacity = MotionCoupling.ContentOpacity(openP);
                double panelScale = MotionCoupling.ContentScale(openP);
                _panelScale.ScaleX = panelScale;
                _panelScale.ScaleY = panelScale;
                bool expandsUpward = _settings.Edge == "free" && _lastFreeExpandsUpward;
                epShow.RenderTransformOrigin = new Point(0.5, expandsUpward ? 1.0 : 0.0);
                double offsetY = MotionCoupling.ContentOffsetY(openP);
                _panelOffset.Y = expandsUpward ? -offsetY : offsetY;
                // 展开过半即可立即响应点击（约 110ms），无需干等弹簧收敛到 0.9；收起时立刻禁点防误触
                epShow.IsHitTestVisible = _expanded && openP > 0.50;
            }
        }
        if (openP > 0.05 && (_expandedPanel is null || _expandedPanel.DataContext is null))
            RequestPanelData();

        // 按需采样配额（仅在状态变化时下发，避免每帧跨线程锁竞争）
        var demand = IslandScheduling.SelectDemand(_expanded, _open.Value,
            ActivePageIndex == ExpandedPanel.MonitorPageIndex, compactView);
        // MCP 是独立消费者：不能因当前胶囊/页签不显示 GPU、磁盘等读数，
        // 就把这些字段以默认值写进共享快照。
        if (_settings.McpEnabled) demand |= SamplerDemand.Combo;
        if (demand != _lastDemand)
        {
            _lastDemand = demand;
            _monitor.SetDemand(demand);
        }

        bool compactShowsTemp = compactView == "combo"
            ? HasAnyTempItem(islandCanvas.ComboItems)
            : (compactView == "dash" && HasAnyTempItem(islandCanvas.DashItems));
        bool thermalWanted = _settings.McpEnabled
            || _settings.TempAlertEnabled
            || (_open.Value > 0.3 && ActivePageIndex == ExpandedPanel.MonitorPageIndex)
            || (!_expanded && compactShowsTemp);
        if (_lastThermalWanted != (thermalWanted ? 1 : 0))
        {
            _lastThermalWanted = thermalWanted ? 1 : 0;
            _thermal.SetWanted(thermalWanted);
        }
        int thHigh = _expanded ? 1 : 0;
        if (_lastThermalHighFreq != thHigh)
        {
            _lastThermalHighFreq = thHigh;
            _thermal.SetHighFrequency(_expanded);
        }
        if (thermalWanted && !ReferenceEquals(islandCanvas.Thermal, _thermal.Current))
            islandCanvas.Thermal = _thermal.Current;

        // 设备电量：展开监控页/设备页，或收起态 clock/combo/dash/devices 视图下保持轻量原生采样；
        // 开启低电告警或电量历史时后台同样保持低频巡检（与 macOS 端对齐），避免 pet/ai/media 下漏报外设低电。
        bool wantDevices = (_expanded && ActivePageIndex is ExpandedPanel.DevicesPageIndex or ExpandedPanel.MonitorPageIndex)
            || (!_expanded && compactView is "clock" or "combo" or "dash" or "devices")
            || _settings.BatteryAlertEnabled
            || _settings.BatteryHistoryEnabled;
        int devHigh = (_expanded && ActivePageIndex == ExpandedPanel.DevicesPageIndex) ? 1 : 0;
        if (_lastDevicesHighFreq != devHigh)
        {
            _lastDevicesHighFreq = devHigh;
            Services.DeviceService.SetHighFrequency(devHigh == 1);
        }
        if (_lastDevicesWanted != (wantDevices ? 1 : 0))
        {
            _lastDevicesWanted = wantDevices ? 1 : 0;
            Services.DeviceService.SetWanted(wantDevices);
        }

        // AI 额度与统计（严格按需省电模式）：仅当展开「额度」页或收起态查看 ai 胶囊时才激活，离开零后台消耗
        bool wantAiQuota = (_expanded && ActivePageIndex == ExpandedPanel.QuotaPageIndex)
            || (!_expanded && compactView == "ai");
        if (_lastAiQuotaWanted != (wantAiQuota ? 1 : 0))
        {
            _lastAiQuotaWanted = wantAiQuota ? 1 : 0;
            _aiQuota.SetActive(wantAiQuota);
        }
    }

    private void InitAiQuota()
    {
        _aiQuota.Updated += OnAiQuotaUpdated;
        SyncAiQuotaDisplayPrefs();
        var cols = QuotaColumnConfig.ParseList(_settings.AiQuotaColumnsJson);
        if (cols.Count > 0)
        {
            _aiQuota.Configure(cols, _settings.AiQuotaCustomPricesJson);
            OnAiQuotaUpdated(_aiQuota.GetSnapshots());
        }
        else
        {
            string customPrices = _settings.AiQuotaCustomPricesJson;
            _ = Task.Run(() =>
            {
                var detected = AiQuotaEngine.DetectDefaultColumns();
                string serialized = QuotaColumnConfig.SerializeList(detected);
                Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
                {
                    if (string.IsNullOrEmpty(_settings.AiQuotaColumnsJson))
                        _settings.AiQuotaColumnsJson = serialized;
                    _aiQuota.Configure(detected, customPrices);
                    OnAiQuotaUpdated(_aiQuota.GetSnapshots());
                }));
            });
        }
    }

    public void ApplyAiQuotaConfig()
    {
        var cols = QuotaColumnConfig.ParseList(_settings.AiQuotaColumnsJson);
        _aiQuota.Configure(cols, _settings.AiQuotaCustomPricesJson);
        SyncAiQuotaDisplayPrefs();
        if (_lastAiQuotaWanted == 1)
            _ = _aiQuota.RefreshAsync(manual: true);
        else
            OnAiQuotaUpdated(_aiQuota.GetSnapshots());
    }

    private void SyncAiQuotaDisplayPrefs()
    {
        _aiQuota.SetSeverityThresholds(_settings.QuotaWarningPercent, _settings.QuotaCriticalPercent);
        islandCanvas.AiShowRemaining = _settings.AiQuotaShowRemaining;
        islandCanvas.AiNestedRings = _settings.AiQuotaNestedRings;
        islandCanvas.AiRingLetters = _settings.AiQuotaRingLetters;
        islandCanvas.AiQuotaWarningPercent = _settings.QuotaWarningPercent;
        islandCanvas.AiQuotaCriticalPercent = _settings.QuotaCriticalPercent;
        islandCanvas.ResetCompactMeasure();
        islandCanvas.InvalidateVisual();
        if (_expandedPanel is { } ep)
        {
            ep.AiQuotaView.ShowRemaining = _settings.AiQuotaShowRemaining;
            ep.AiQuotaView.WarningPercent = _settings.QuotaWarningPercent;
            ep.AiQuotaView.CriticalPercent = _settings.QuotaCriticalPercent;
            ep.AiQuotaView.InvalidateVisual();
        }
    }

    private void OnAiQuotaUpdated(IReadOnlyList<QuotaColumnSnapshot> snaps)
    {
        Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
        {
            islandCanvas.AiQuotaSnapshots = snaps;
            if (_expandedPanel is { } ep)
            {
                ep.AiQuotaView.Snapshots = snaps;
                if (_expanded && ep.CurrentPageIndex == ExpandedPanel.QuotaPageIndex)
                    ep.AiQuotaView.InvalidateVisual();
            }
            if (islandCanvas.CompactView == "ai")
            {
                islandCanvas.ResetCompactMeasure();
                islandCanvas.InvalidateVisual();
            }

            // 首次触及自定义 AI 额度告警阈值时在收起态弹出一次 3.5 秒灵动瞬态提示
            if (!_expanded)
            {
                int warnPct = _settings.QuotaWarningPercent;
                int critPct = _settings.QuotaCriticalPercent;
                double resetBelow = Math.Max(0.0, critPct - 5.0);
                foreach (var snap in snaps)
                {
                    foreach (var w in snap.Windows)
                    {
                        double? used = w.ComputeUsedPercent(snap.Config.TargetAmount);
                        string key = $"{snap.Config.Id}|{w.Key}";
                        if (used is { } u && w.ComputeSeverity(snap.Config.TargetAmount, warnPct, critPct) == QuotaSeverity.Critical)
                        {
                            if (_alertedQuotaKeys.Add(key))
                            {
                                ShowLiveActivity(new ActivityView
                                {
                                    Kind = "quota",
                                    Label = $"{I18n.TryUi(snap.Config.EffectiveName)} {I18n.T(w.Title)}",
                                    Value = Math.Clamp(u / 100.0, 0.05, 1.0),
                                    RightText = $"{u:0}%",
                                    RequiredWidth = 264,
                                    Until = DateTime.Now.AddSeconds(3.5),
                                });
                            }
                        }
                        else if (used is { } u2 && u2 < resetBelow)
                        {
                            _alertedQuotaKeys.Remove(key);
                        }
                    }
                }
            }
        }));
    }

    private static long ComputePluginDirStamp(string dir)
        => Island.Core.Monitoring.JsonPluginEngine.ComputeDirectoryStamp(dir);

    private void InvalidateActiveExpandedPage()
    {
        if (_expandedPanel is not { } ep) return;
        switch (ep.CurrentPageIndex)
        {
            case ExpandedPanel.MonitorPageIndex:
                ep.Monitor.InvalidateVisual();
                break;
            case ExpandedPanel.QuotaPageIndex:
                ep.AiQuotaView.InvalidateVisual();
                break;
            case ExpandedPanel.MediaPageIndex:
                ep.MediaView.InvalidateVisual();
                break;
            case ExpandedPanel.DevicesPageIndex:
                ep.DevicesView.InvalidateVisual();
                break;
            case ExpandedPanel.ShelfPageIndex:
                if (ep.DataContext is PanelData pd)
                {
                    pd.UpdateClipboard();
                    pd.UpdateFiles();
                }
                break;
        }
    }

    /// <summary>本体的屏幕矩形（DIP）。默认圆角时间胶囊与展开面板悬浮留 6px 呼吸间距；仅贴顶刘海收起态贴住顶边（y=0）。</summary>
    private Rect ComputeBodyRect(double bodyW, double bodyH)
    {
        double t = Easing.Clamp(_settings.PosAlongEdge, 0.02, 0.98);
        // 屏宽用监视器物理像素 ÷ DpiScale：SystemParameters 在本机（200% 缩放）实测
        // 返回物理像素 3072，导致岛心被放到可见区右缘（2 倍未换算）
        GetScreenSizeDip(out double sw, out double sh, out double ox, out double oy);
        if (_settings.Edge == "free")
        {
            var work = _screenDip?.Work ?? new Rect(ox, oy, sw, sh);
            double compactRefH = CurrentCollapsedSize().Height;
            var fb = DockDragPolicy.ComputeFreeBodyBounds(
                _settings.FreePosX, _settings.FreePosY,
                bodyW, bodyH, compactRefH,
                work.Left, work.Top, work.Width, work.Height);
            _lastFreeExpandsUpward = fb.ExpandsUpward;
            return RenderKit.SafeRect(fb.Left, fb.Top, bodyW, bodyH);
        }
        _lastFreeExpandsUpward = false;
        double topPad = !_indicatorMode && (!_settings.DecorNotch || _expanded) ? 6 : 0;
        // ox/oy：副屏在主屏左侧/上方时，虚拟桌面原点不是 (0,0)；不带上就会贴到主屏那一侧
        // 底部任务栏左右空隙停靠：空间不足自动退回同侧工作区，空隙恢复后自动回填
        if (!_expanded && !_indicatorMode && _settings.Edge == "bottom" && _settings.TaskbarDockEnabled && _settings.TaskbarDocked)
        {
            var gaps = Services.TaskbarDockService.DetectPrimaryGaps(DpiScale);
            if (gaps.HasTaskbar && _screenDip is { } scr)
            {
                var gap = string.Equals(_settings.TaskbarSide, "left", StringComparison.OrdinalIgnoreCase)
                    ? gaps.LeftGap
                    : gaps.RightGap;
                var slot = Island.Core.Monitoring.WindowPolicy.ComputeTaskbarSlot(
                    _settings.TaskbarSide,
                    bodyW, bodyH,
                    gap.IsEmpty ? 0 : gap.Left,
                    gap.IsEmpty ? 0 : gap.Right,
                    gaps.TaskbarRect.Top, gaps.TaskbarRect.Height,
                    scr.Work.Left, scr.Work.Right, scr.Work.Bottom);
                return RenderKit.SafeRect(slot.Left, slot.Top, bodyW, bodyH);
            }
        }

        Rect rect = _settings.Edge switch
        {
            "bottom" => RenderKit.SafeRect(ox + sw * t - bodyW / 2, oy + sh - bodyH - topPad, bodyW, bodyH),
            "left"   => RenderKit.SafeRect(ox + topPad, oy + sh * t - bodyH / 2, bodyW, bodyH),
            "right"  => RenderKit.SafeRect(ox + sw - bodyW - topPad, oy + sh * t - bodyH / 2, bodyW, bodyH),
            _        => RenderKit.SafeRect(ox + sw * t - bodyW / 2, oy + topPad, bodyW, bodyH),
        };
        rect = KeepOutOfTaskbar(rect, topPad);

        // 顶部收起态智能避让：优先避让贴顶浏览器/WPS 标签栏与窗口控制按钮，其次保留通用右上角按钮避让
        if (!_expanded && !_indicatorMode && _settings.Edge == "top")
        {
            var work = _screenDip?.Work ?? new Rect(ox, oy, sw, sh);
            if (_settings.AvoidBrowserTabs && _lastFgBrowserNearTop)
            {
                var topAvoid = Island.Core.Monitoring.WindowPolicy.ComputeTopBarAvoidOffset(
                    _lastFgProcessName,
                    rect.X, rect.Width, rect.Y, rect.Height,
                    work.Left, work.Right,
                    _lastFgLeftDip, _lastFgRightDip, _lastFgTopDip, true);
                if (topAvoid.Shifted && (Math.Abs(topAvoid.OffsetX) > 0.5 || Math.Abs(topAvoid.OffsetY) > 0.5))
                    rect = RenderKit.SafeRect(rect.X + topAvoid.OffsetX, rect.Y + topAvoid.OffsetY, rect.Width, rect.Height);
            }
            else if (_settings.AvoidWindowButtons && _lastFgNearTop)
            {
                var avoid = Island.Core.Monitoring.WindowPolicy.ComputeButtonAvoidOffset(
                    rect.X, rect.Width, rect.Y, rect.Height,
                    work.Left, work.Right, _lastFgRightDip, _lastFgTopDip, true);
                if (Math.Abs(avoid.OffsetX) > 0.5 || Math.Abs(avoid.OffsetY) > 0.5)
                    rect = RenderKit.SafeRect(rect.X + avoid.OffsetX, rect.Y + avoid.OffsetY, rect.Width, rect.Height);
            }
        }
        return rect;
    }

    /// <summary>
    /// 任务栏在左 / 右 / 下时，把本体挪到任务栏旁边（工作区内）。任务栏在顶部时不往下推：
    /// 贴顶是既定的刘海观感。任务栏自动隐藏时工作区等于整个屏幕，这里等于什么都不做。
    /// </summary>
    private Rect KeepOutOfTaskbar(Rect rect, double pad)
    {
        if (_screenDip is not { } screen) return rect;
        Rect work = screen.Work;
        double x = rect.X < work.Left ? work.Left + pad
                 : rect.Right > work.Right ? work.Right - rect.Width - pad
                 : rect.X;
        double y = rect.Bottom > work.Bottom ? work.Bottom - rect.Height - pad : rect.Y;
        return RenderKit.SafeRect(x, y, rect.Width, rect.Height);
    }

    /// <summary>
    /// 屏幕 DIP 尺寸与原点：监视器物理矩形 ÷ 窗口 DPI 缩放（任何感知模式下都正确）。
    /// 显示器信息做缓存：原来每帧都要 MonitorFromWindow + GetMonitorInfo + 结构体编组。
    /// 缓存只在 DPI 变化（WM_DPICHANGED）或显示器拓扑变化（WM_DISPLAYCHANGE）时失效。
    /// </summary>
    private void GetScreenSizeDip(out double sw, out double sh, out double ox, out double oy)
    {
        try
        {
            Rect cached = _screenDip?.Monitor ?? ReadMonitorDip();
            sw = cached.Width; sh = cached.Height;
            ox = cached.X; oy = cached.Y;
            return;
        }
        catch { }
        sw = SystemParameters.PrimaryScreenWidth;
        sh = SystemParameters.PrimaryScreenHeight;
        ox = 0; oy = 0;
    }

    /// <summary>读目标显示器的 DIP 矩形（含原点）并缓存；优先使用跨屏吸附锁定的 _targetMonitor，失效时回落当前窗口所在屏。</summary>
    private Rect ReadMonitorDip()
    {
        try
        {
            var mi = new MONITORINFO { cbSize = (uint)System.Runtime.InteropServices.Marshal.SizeOf<MONITORINFO>() };
            IntPtr mon = _targetMonitor;
            bool ok = mon != IntPtr.Zero && GetMonitorInfo(mon, ref mi);
            if (!ok)
            {
                _targetMonitor = IntPtr.Zero;
                IntPtr hwnd = new System.Windows.Interop.WindowInteropHelper(this).Handle;
                mon = MonitorFromWindow(hwnd, MONITOR_DEFAULTTONEAREST);
                ok = mon != IntPtr.Zero && GetMonitorInfo(mon, ref mi);
            }
            double scale = DpiScale;
            if (ok && scale > 0.1)
            {
                var rect = RenderKit.SafeRect(
                    mi.rcMonitor.Left / scale,
                    mi.rcMonitor.Top / scale,
                    (mi.rcMonitor.Right - mi.rcMonitor.Left) / scale,
                    (mi.rcMonitor.Bottom - mi.rcMonitor.Top) / scale);
                // 工作区 = 整个屏幕去掉任务栏；任务栏自动隐藏时两者一样大
                _screenDip = new ScreenDip(rect, RenderKit.SafeRect(
                    mi.rcWork.Left / scale,
                    mi.rcWork.Top / scale,
                    (mi.rcWork.Right - mi.rcWork.Left) / scale,
                    (mi.rcWork.Bottom - mi.rcWork.Top) / scale));
                return rect;
            }
        }
        catch { }
        var fallback = RenderKit.SafeRect(0, 0, SystemParameters.PrimaryScreenWidth, SystemParameters.PrimaryScreenHeight);
        _screenDip = new ScreenDip(fallback, fallback);
        return fallback;
    }

    // 当前显示器的 DIP 矩形缓存（DPI / 显示器拓扑变化时失效）：Monitor 是整个屏幕，Work 是去掉任务栏的工作区
    private sealed record ScreenDip(Rect Monitor, Rect Work);
    private ScreenDip? _screenDip;

    private Point BodyCenter => new(_bodyRect.X + _bodyRect.Width / 2, _bodyRect.Y + _bodyRect.Height / 2);

    /// <summary>光标位置（屏幕 DIP）。GetCursorPos 是物理像素，按监视器 DPI 换算。</summary>
    private Point CursorDip()
    {
        if (!GetCursorPos(out var p)) return new Point(0, 0);
        double scale = DpiScale;
        return new Point(p.X / scale, p.Y / scale);
    }

    private double _dpiScale;
    private double DpiScale
    {
        get
        {
            if (_dpiScale > 0) return _dpiScale;
            try
            {
                var src = System.Windows.Interop.HwndSource.FromVisual(this);
                if (src?.CompositionTarget is not null)
                {
                    _dpiScale = src.CompositionTarget.TransformToDevice.M11;
                    return _dpiScale;
                }
            }
            catch { }
            _dpiScale = 1.0;
            return 1.0;
        }
    }

    // ---------- 悬停展开 / 收起 ----------
    /// <summary>监控刷新率（设置中心调用）：立即生效并持久化。</summary>
    public void SetMonitorInterval(int ms)
    {
        _settings.MonitorIntervalMs = ms;
        _settings.Save();
        _monitor.SetInterval(ms);
    }

    /// <summary>手动选择网卡（设置中心调用）：立即生效并持久化。</summary>
    public void SetPreferredNic(string nicId)
    {
        _settings.PreferredNetwork = nicId;
        _settings.Save();
        _monitor.PreferredNicId = nicId;
    }

    /// <summary>非管理员运行时为 true：监控页温度位显示"需管理员"提示。</summary>
    private bool _tempNeedAdmin;
    public bool MonitorTempNeedAdmin
    {
        get => _expandedPanel?.Monitor.TempNeedAdmin ?? _tempNeedAdmin;
        set { _tempNeedAdmin = value; if (_expandedPanel is not null) _expandedPanel.Monitor.TempNeedAdmin = value; }
    }

    /// <summary>展开方式：hover=悬停展开 always=常驻展开 never=长关（不自动展开）。</summary>
    public string ExpandMode => _settings.ExpandMode;

    private void ApplyExpandMode()
    {
        switch (_settings.ExpandMode)
        {
            case "always":
                _lockedClosed = false;
                SetExpanded(true);
                break;
            case "never":
                _lockedClosed = true;
                SetExpanded(false);
                break;
            default: // hover
                _lockedClosed = false;
                break;
        }
        SyncPointerTrackState();
    }

    /// <summary>穿透或无需悬停展开时彻底停掉 30ms 光标追踪计时器（零线程池→UI 投递）。</summary>
    private void SyncPointerTrackState()
    {
        bool needTrack = !_settings.ClickThrough
            && (_settings.PetHoverOnly || (_settings.ExpandMode != "always" && _settings.ExpandMode != "never"));
        if (needTrack && !_pointerTrack.IsEnabled) _pointerTrack.Start();
        else if (!needTrack && _pointerTrack.IsEnabled) _pointerTrack.Stop();
    }

    public void SetExpandMode(string mode)
    {
        _settings.ExpandMode = mode;
        _settings.Save();
        ApplyExpandMode();
    }

    /// <summary>
    /// 二次启动唤起用：把岛体叫出来并展开到展开态。
    /// 与 ToggleExpand 的区别是"展开到"而不是"切换"——已经是展开态时不会被收起
    /// （BrimDeck 的二次启动也是"唤起到展开"，不是切换）。
    /// </summary>
    public void ShowAndExpand()
    {
        if (!IsVisible) Show();
        if (_expanded) return;
        // never 是用户明确要求"不自动展开"，这里只把岛体叫出来，不替他展开
        if (_settings.ExpandMode == "never") return;
        SetExpanded(true);
        // 唤起时鼠标多半不在岛体上：不锁住的话，悬停收起逻辑 350ms 后又把它关回去，等于白唤起。
        // 锁到"鼠标真的移进岛体"为止——那时用户已经在用面板了，再按正常悬停规则走。
        _keepOpenUntilHover = true;
    }

    private void PointerTrack_Tick(object? sender, EventArgs e)
    {
        if (Visibility != Visibility.Visible) return;   // 全屏游戏/视频隐藏期间不响应悬停展开
        if (_settings.ClickThrough) return;   // 穿透模式：悬停不展开（BrimDeck 兼容模式）
        if (_settings.ExpandMode == "always" && !_settings.PetHoverOnly)
        {
            if (!_expanded) SetExpanded(true);
            return; // 常驻展开：不跟踪悬停
        }
        if (_settings.ExpandMode == "never" && !_settings.PetHoverOnly) return; // 长关：不自动展开（长期小形象模式除外）

        var cursor = CursorDip();
        // 热区随已测算视图宽度自适应（直接复用 _lastAutoW，避免 33Hz 反复重跑完整版式测宽）
        double targetW = _lastAutoW > 0 ? _lastAutoW : _bodyRect.Width;
        double hotX = Math.Max(24, (targetW - _bodyRect.Width) / 2 + 24);
        bool over = System.Windows.Rect.Inflate(_bodyRect, hotX, 18).Contains(cursor);

        // 指针距岛体距离自适应降频（离开顶边 120px 外时从 30ms 降至 150ms，仅在档位变化时重设）
        double verticalDist = Math.Abs(cursor.Y - (_bodyRect.Top + _bodyRect.Height * 0.5));
        var nextPtrInterval = (over || verticalDist <= 120)
            ? TimeSpan.FromMilliseconds(30)
            : TimeSpan.FromMilliseconds(150);
        if (_pointerTrack.Interval != nextPtrInterval)
            _pointerTrack.Interval = nextPtrInterval;

        // 外部拖窗口经过屏顶防误触：左键按下拖动外部窗口时禁止悬停自动展开
        bool externalDrag = !_expanded && !_dragging && (GetAsyncKeyState(VK_LBUTTON) & 0x8000) != 0;
        if (over && externalDrag)
        {
            _pointerEnterSince = DateTime.MinValue;
            return;
        }

        // 右键 / Alt+左键移动整条胶囊时指针一直压在岛体上，同样不算悬停：
        // 否则默认的「悬停展开」模式下拖到一半，面板会自己弹出来。
        // 按住 Alt 也不展开：指针一停 110ms 面板就开了，来不及按下拖动键；按住 Alt 移过来才留得起拖的窗口。
        bool altHeld = (Keyboard.Modifiers & ModifierKeys.Alt) != 0;
        if (over && DockDragPolicy.SuppressHoverOpen(_dockMoveCandidate, _dockMoving, altHeld))
        {
            _pointerEnterSince = DateTime.MinValue;
            return;
        }

        // 展开面板顶栏拖动期间抑制悬停离开自动收起
        if (_expanded && (_dockMoving || (_expandedDockDrag && _dockMoveCandidate)))
        {
            _pointerLeftSince = DateTime.MinValue;
            return;
        }

        if (over)
        {
            _pointerLeftSince = DateTime.MinValue;
            _keepOpenUntilHover = false;   // 鼠标已移进岛体：恢复正常的悬停规则
            if (!_expanded && !_lockedClosed)
            {
                bool timerDoneShowing = islandCanvas.Activity is { Kind: "timer_done" } tdAct && DateTime.Now < tdAct.Until;
                if (timerDoneShowing)
                {
                    var localPt = new Point(cursor.X - _winLeftDip, cursor.Y - _winTopDip);
                    if (islandCanvas.TimerAckRect.Contains(localPt) || islandCanvas.TimerRestartRect.Contains(localPt))
                    {
                        _pointerEnterSince = DateTime.MinValue;
                        return;
                    }
                }
                if (_pointerEnterSince == DateTime.MinValue)
                    _pointerEnterSince = DateTime.Now;   // 先记录进入时刻，下一轮再比较（修复永不触发 bug）
                else if ((DateTime.Now - _pointerEnterSince).TotalMilliseconds >= HoverOpenMs)
                {
                    if (timerDoneShowing)
                    {
                        var ep = EnsureExpandedPanel();
                        SelectActivePage(ExpandedPanel.MonitorPageIndex);
                        ep.Monitor.EnterCalendarView();
                    }
                    else
                    {
                        var pageId = MotionCoupling.PickExpandedPage(
                            islandCanvas.CompactView, cursor.X - _bodyRect.X, _bodyRect.Width);
                        if (islandCanvas.CompactView is "media" or "devices" or "clipboard"
                            || (islandCanvas.CompactView == "combo" && pageId == "devices"))
                        {
                            SelectActivePage(PageIndexFromName(pageId));
                        }
                    }
                    SetExpanded(true);
                }
            }
        }
        else
        {
            _pointerEnterSince = DateTime.MinValue;
            if (_expanded)
            {
                // 二次启动唤起后：鼠标还没移进来，先保持展开，别让它 350ms 后自己关掉
                if (_keepOpenUntilHover) return;
                if (_pointerLeftSince == DateTime.MinValue)
                    _pointerLeftSince = DateTime.Now;
                else if ((DateTime.Now - _pointerLeftSince).TotalMilliseconds >= HoverCloseMs)
                    SetExpanded(false);
            }
        }
    }

    /// <summary>悬停时胶囊轻微长大（对齐 macOS 版 NotchBar 手感：宽 +12 / 高 +3，阻尼 0.68）。</summary>
    private void ApplyHoverGrow(bool hovering)
    {
        if (_expanded || _indicatorMode) { _hoverGrow = false; return; }
        if (_hoverGrow == hovering) return;
        _hoverGrow = hovering;
        if (islandCanvas.CompactView != "pet")
        {
            var s = CurrentCollapsedSize();
            _lastAutoW = s.Width;
            _bodyW.To(s.Width + (hovering ? HoverGrowW : 0), null, SpringHoverRatio);
            _bodyH.To(s.Height + (hovering ? HoverGrowH : 0), null, SpringHoverRatio);
            WakeAnimation();
        }
    }

    private void SetExpanded(bool expanded)
    {
        if (_expanded == expanded) return;
        _expanded = expanded;
        _pointerEnterSince = DateTime.MinValue;
        _pointerLeftSince = DateTime.MinValue;

        if (expanded)
        {
            _petHoverDetector.Reset();
            islandCanvas.Pet.Spread = 0;
            EnsureExpandedPanel();
            _hoverGrow = false;
            // 指示条态下展开：先退出指示条。否则下一次前台检查（≤2.5s）调 SetIndicator(false) 时会把岛体
            // 改回收起态尺寸 —— 而面板自己不画背景，全靠 560×420 的岛体当底板，后面的窗口会直接透出来。
            if (_indicatorMode) SetIndicator(false);
            _bodyW.To(ExpandW); _bodyH.To(ExpandH); _open.To(1);
            if (!_windowExpandedBounds) SyncExpandedWindowBounds();
            WakeAnimation();
            // 每次展开都重新拉一遍面板数据（后台构建）：读数不会停在上一轮的旧值
            RequestPanelData();
        }
        else
        {
            if (_expandedPanel is not null) _expandedPanel.IsHitTestVisible = false;
            if (_settings.PetHoverOnly && !_settings.PetDetached && islandCanvas.CompactView != "pet")
            {
                islandCanvas.ResetCompactMeasure();
                islandCanvas.CompactView = "pet";
            }
            else if (_settings.PetDetached && islandCanvas.CompactView == "pet")
            {
                islandCanvas.ResetCompactMeasure();
                islandCanvas.CompactView = ResolveEffectiveCompactView("pet");
            }
            _open.To(0);
            AnimateToCollapsedSize();
            StartPetCycle();   // 收起后恢复小形象轮换计时
            CheckPeripheralAlerts();   // 补弹展开期间跌破阈值且未再变化的无线外设低电提醒
        }
    }

    // ---------- 指示条模式（最大化时：本体缩成 44×6 小条，只留呼吸底） ----------
    private bool _indicatorMode;

    private void SetIndicator(bool on)
    {
        if (_indicatorMode == on) return;
        _indicatorMode = on;
        islandCanvas.IsIndicator = on;
        var s = CurrentCollapsedSize();
        _bodyW.To(s.Width); _bodyH.To(s.Height);
        WakeAnimation();
        islandCanvas.InvalidateVisual();
    }

    /// <summary>当前收起态尺寸（指示条模式下固定 44×6；clock/combo/dash 直接由版式精确测宽，其余视图按渲染回报调节）。</summary>
    private (double Width, double Height) CurrentCollapsedSize()
    {
        if (_indicatorMode) return (44, 6);
        var view = islandCanvas.CompactView;
        var fix = CollapsedSize(view);
        double direct = islandCanvas.MeasureCompactWidth(view);
        double cdW = islandCanvas.MeasureCountdownBadgeWidth();
        double maxW = fix.Width + cdW;
        double minW = (view == "pet" ? 72 : 104) + cdW;
        double w = direct > 0
            ? Math.Clamp(direct, minW, maxW)
            : islandCanvas.HasMeasuredCompact
                ? Math.Clamp(islandCanvas.CompactContentWidth, minW, maxW)
                : maxW;
        if (islandCanvas.Activity is { } act && DateTime.Now < act.Until)
            return (Math.Max(w, act.RequiredWidth), Math.Max(fix.Height, 38));
        return (w, fix.Height);
    }

    /// <summary>内容宽度变化时重新设定岛体目标宽度（容差 1.5px 防微抖，弹簧动画平滑过渡）。</summary>
    private double _lastAutoW = -1;
    private void ApplyAutoCollapsedWidth()
    {
        if (_expanded || _indicatorMode) return;
        var s = CurrentCollapsedSize();
        if (Math.Abs(s.Width - _lastAutoW) > 1.5)
        {
            _lastAutoW = s.Width;
            double growW = _hoverGrow && islandCanvas.CompactView != "pet" ? HoverGrowW : 0;
            double growH = _hoverGrow && islandCanvas.CompactView != "pet" ? HoverGrowH : 0;
            _bodyW.To(s.Width + growW);
            _bodyH.To(s.Height + growH);
            WakeAnimation();
        }
    }

    private void ApplyTheme()
    {
        _islandSwitchTimer.Stop();
        if (_settings.Theme == "Auto")
        {
            // Auto 主题要读注册表（系统深浅）+ 解码壁纸位图（实测 30–150ms）——
            // 放后台线程算，UI 线程只负责应用结果（原来在 UI 线程同步做，启动和每次
            // WM_SETTINGCHANGE 都会卡一下）。
            int gen = ++_autoThemeGen;
            Task.Run(AutoPalette).ContinueWith(t =>
            {
                if (t.Status != TaskStatus.RanToCompletion) return;
                Dispatcher.BeginInvoke(() =>
                {
                    if (gen != _autoThemeGen) return;   // 已有更新的请求：丢弃过期结果
                    ApplyPalette(t.Result);
                });
            });
            return;
        }
        if (_settings.Theme is "IslandAuto" or "Island")
        {
            ApplyPalette(Palette.IslandAt(DateTime.Now));
            var next = Palette.NextIslandSwitch(DateTime.Now);
            double sec = Math.Clamp((next - DateTime.Now).TotalSeconds, 1, 600);
            _islandSwitchTimer.Interval = TimeSpan.FromSeconds(sec);
            _islandSwitchTimer.Start();
            return;
        }
        ApplyPalette(_settings.Theme switch
        {
            "Light" => Palette.Light,
            "IslandDay" => Palette.IslandDay,
            "IslandNight" => Palette.IslandNight,
            _ => Themes.Palette.ByName(_settings.Theme) ?? Palette.Dark,
        });
    }

    /// <summary>Auto 主题的异步代次：只有最后一次请求的结果会被应用。</summary>
    private int _autoThemeGen;

    /// <summary>应用配色（必须在 UI 线程调用）。</summary>
    private void ApplyPalette(Palette pal)
    {
        _palette = pal;
        if (IsLoaded)
        {
            islandCanvas.Palette = _palette;
            islandCanvas.InvalidateVisual();
        }
        if (_expandedPanel is { } ep)
            ApplyPaletteToPanel(ep);
        _desktopPetWindow?.UpdatePalette(pal);
    }

    private void ApplyPaletteToPanel(ExpandedPanel ep)
    {
        if (_palette is null) return;
        ep.CurrentPalette = _palette;
        ep.Monitor.Palette = _palette;
        ep.AiQuotaView.Palette = _palette;
        ep.MediaView.Palette = _palette;
        ep.DevicesView.Palette = _palette;
        if (IsLoaded)
        {
            ep.Monitor.InvalidateVisual();
            ep.AiQuotaView.InvalidateVisual();
            ep.MediaView.InvalidateVisual();
            ep.DevicesView.InvalidateVisual();
        }
        UpdatePanelResources(ep);
    }

    /// <summary>把当前主题刷进展开面板的 DynamicResource，全部冻结降低 WPF 开销。</summary>
    private void UpdatePanelResources(ExpandedPanel ep)
    {
        if (_palette is null) return;
        static SolidColorBrush Frozen(Color c, double opacity = 1.0)
        {
            var b = opacity < 0.999 ? new SolidColorBrush(c) { Opacity = opacity } : new SolidColorBrush(c);
            b.Freeze();
            return b;
        }
        var res = ep.Resources;
        double glassGain = LiquidGlassStyle.GainOf(_settings.GlassReflection, _palette.SquareCorners);
        res["CardBg"] = Frozen(_palette.SurfaceAlt);
        res["CardBorder"] = Frozen(_palette.Track, _palette.IsDark ? 0.58 : 0.72);
        res["GlassBorder"] = glassGain > 0.02
            ? RenderKit.GlassRimBrush(_palette, _palette.Accent, glassGain * 0.78)
            : Frozen(_palette.Track, _palette.IsDark ? 0.58 : 0.72);
        res["GlassThumbBorder"] = glassGain > 0.02
            ? RenderKit.GlassRimBrush(_palette, _palette.Accent, Math.Max(0.42, glassGain))
            : Frozen(_palette.IsDark ? Colors.White : Colors.Black, 0.24);
        if (glassGain > 0.02)
        {
            var thumbFill = new LinearGradientBrush { StartPoint = new Point(0.15, 0.0), EndPoint = new Point(0.85, 1.0) };
            thumbFill.GradientStops.Add(new GradientStop(Color.FromArgb(248, 255, 255, 255), 0.0));
            thumbFill.GradientStops.Add(new GradientStop(
                Color.FromArgb(
                    (byte)(_palette.IsDark ? 218 : 238),
                    (byte)Math.Min(255, 232 + _palette.Accent.R / 12),
                    (byte)Math.Min(255, 236 + _palette.Accent.G / 14),
                    (byte)Math.Min(255, 242 + _palette.Accent.B / 18)), 1.0));
            thumbFill.Freeze();
            res["GlassThumbFill"] = thumbFill;
        }
        else
        {
            res["GlassThumbFill"] = Frozen(Colors.White);
        }
        res["SubtleBg"] = Frozen(_palette.IsDark ? Colors.White : Colors.Black, _palette.IsDark ? 0.06 : 0.045);
        res["HoverBg"] = Frozen(_palette.IsDark ? Colors.White : Colors.Black, _palette.IsDark ? 0.12 : 0.085);
        res["PressBg"] = Frozen(_palette.IsDark ? Colors.White : Colors.Black, _palette.IsDark ? 0.20 : 0.14);
        res["ScrollThumb"] = Frozen(_palette.IsDark ? Colors.White : Colors.Black, _palette.IsDark ? 0.35 : 0.28);
        res["Fg"] = Frozen(_palette.Text);
        res["FgDim"] = Frozen(_palette.TextDim);
        res["FgTertiary"] = Frozen(_palette.TextTertiary);
        res["Accent"] = Frozen(_palette.Accent);
        res["Track"] = Frozen(_palette.Track);
        res["Down"] = Frozen(_palette.Down);
        ep.GlassReflection = _settings.GlassReflection;
        ep.MediaView.GlassReflection = _settings.GlassReflection;
        ep.RefreshTabStyles();
    }

    /// <summary>Auto 主题：系统深浅 + 壁纸主色作为 Accent（macOS 壁纸取色）。</summary>
    private static Palette AutoPalette()
    {
        var basePal = Services.ControlService.IsSystemLightTheme() ? Palette.Light : Palette.Dark;
        var c = RenderKit.WallpaperAccent(basePal.IsDark);
        return c is { } ac ? basePal with { Accent = ac } : basePal;
    }

    private void AnimateToCollapsedSize(bool bounceSquash = false)
    {
        var s = CurrentCollapsedSize();
        _lastAutoW = s.Width;
        _bodyW.To(s.Width);
        _bodyH.To(s.Height);
        if (bounceSquash) { _squash.Snap(0.9); _squash.To(1, 260, 0.7); }
        WakeAnimation();
    }
}
