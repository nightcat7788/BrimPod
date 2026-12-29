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

    private IntPtr OnWndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        // WM_DPICHANGED / WM_DISPLAYCHANGE(0x007E) 会让显示器矩形与缩放失效 → 清缓存再按新 DPI 重定位（拖拽中同步按物理光标重锚，防跨异构 DPI 瞬移）
        if (msg == WM_DPICHANGED)
        {
            _dpiScale = 0;
            _screenDip = null;
            if (_dockMoving) MoveDockToCurrentCursor();
            else PositionOnEdge();
            handled = true;
        }
        else if (msg == 0x0219 && wParam.ToInt32() == 0x0007) Services.DeviceService.NotifyDevicesChanged();   // WM_DEVICECHANGE / DBT_DEVNODES_CHANGED：外设插拔立即重扫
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

    // ---------- 倒计时 / 番茄钟（Idle 零定时器、零占位） ----------
    public CountdownSnapshot CurrentCountdown => _countdown.GetSnapshot();

    public void StartCountdownMinutes(int minutes)
    {
        int clamped = Math.Clamp(minutes, CountdownTimerEngine.MinPresetMinutes, CountdownTimerEngine.MaxPresetMinutes);
        if (!_countdown.StartMinutes(clamped)) return;
        _settings.LastTimerMinutes = clamped;
        _settings.RequestSave();
        if (islandCanvas.Activity?.Kind == "timer_done")
            islandCanvas.Activity = null;
        if (!_countdownTimer.IsEnabled) _countdownTimer.Start();
        SyncCountdownUi(_countdown.GetSnapshot());
    }

    public void ToggleCountdownPause()
    {
        if (!_countdown.TogglePauseResume()) return;
        var snap = _countdown.GetSnapshot();
        if (snap.IsRunning)
        {
            if (!_countdownTimer.IsEnabled) _countdownTimer.Start();
        }
        else
        {
            _countdownTimer.Stop();
        }
        SyncCountdownUi(snap);
    }

    public void ResetCountdown()
    {
        _countdownTimer.Stop();
        var snap = _countdown.Reset();
        if (islandCanvas.Activity?.Kind == "timer_done")
            islandCanvas.Activity = null;
        SyncCountdownUi(snap);
    }

    public void AcknowledgeCountdown()
    {
        _countdownTimer.Stop();
        var snap = _countdown.Acknowledge();
        if (islandCanvas.Activity?.Kind == "timer_done")
            islandCanvas.Activity = null;
        SyncCountdownUi(snap);
    }

    public void RestartCountdownLast()
    {
        var snap = _countdown.RestartLast();
        if (islandCanvas.Activity?.Kind == "timer_done")
            islandCanvas.Activity = null;
        if (!_countdownTimer.IsEnabled) _countdownTimer.Start();
        SyncCountdownUi(snap);
    }

    public void OpenCalendarAndTimerView()
    {
        var ep = EnsureExpandedPanel();
        ep.SelectPage(ExpandedPanel.MonitorPageIndex);
        _selectedPageIndex = ExpandedPanel.MonitorPageIndex;
        ep.Monitor.EnterCalendarView();
        SetExpanded(true);
        _keepOpenUntilHover = true;
    }

    public void OpenPetCompanionView()
    {
        var ep = EnsureExpandedPanel();
        ep.SelectPage(ExpandedPanel.MonitorPageIndex);
        _selectedPageIndex = ExpandedPanel.MonitorPageIndex;
        ep.Monitor.EnterPetView();
        SetExpanded(true);
        _keepOpenUntilHover = true;
    }

    private void OnCountdownTick(object? sender, EventArgs e)
    {
        var snap = _countdown.PollTick();
        if (!snap.IsRunning)
            _countdownTimer.Stop();
        SyncCountdownUi(snap);

        if (snap.JustFinished)
        {
            ShowLiveActivity(new ActivityView
            {
                Kind = "timer_done",
                BadgeGlyph = "⏱",
                Label = I18n.T("计时结束"),
                Subtitle = $"{I18n.T("知道了")} · {I18n.T("再来一次")}",
                CustomTint = _palette.Accent,
                RequiredWidth = 310,
                Until = DateTime.Now.AddSeconds(12),
            });
            TriggerPetAction(PetActionKind.CountdownDone);
        }
    }

    private void SyncCountdownUi(CountdownSnapshot snap)
    {
        islandCanvas.Countdown = snap;
        islandCanvas.ResetCompactMeasure();
        if (_expandedPanel is { } ep)
        {
            ep.Monitor.Countdown = snap;
            ep.Monitor.CustomTimerMinutes = Math.Clamp((int)Math.Round(snap.LastPresetDuration.TotalMinutes),
                CountdownTimerEngine.MinPresetMinutes, CountdownTimerEngine.MaxPresetMinutes);
            ep.RefreshClockDisplay();
            if (_expanded && ep.CurrentPageIndex == ExpandedPanel.MonitorPageIndex)
                ep.Monitor.InvalidateVisual();
        }
        UpdatePetCompanionContext();
        if (!_expanded)
        {
            _lastAutoW = -1;
            ApplyAutoCollapsedWidth();
            islandCanvas.InvalidateVisual();
        }
    }

    public string? NotificationError => _notifications.LastError;
    public event Action? NotificationFailed;

    private void OnNotificationFailed(string error)
    {
        _settings.NotificationsEnabled = false;
        _settings.RequestSave();
        NotificationFailed?.Invoke();
    }

    private void OnSystemNotificationReceived(Services.ToastDigest toast)
    {
        Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
        {
            if (!_settings.NotificationsEnabled || _expanded || !IsLoaded) return;
            string message = string.IsNullOrEmpty(toast.Body) ? toast.Title : $"{toast.Title} · {toast.Body}";
            ShowLiveActivity(new ActivityView
            {
                Kind = "notification",
                Label = toast.AppName,
                Subtitle = message,
                RequiredWidth = islandCanvas.MeasureActivityWidth(toast.AppName, message, 300),
                Until = DateTime.Now.AddSeconds(4.2),
            });
        }));
    }

    private void OnSelectionTranslated(string sourceText, Island.Core.Monitoring.TranslationResult res)
    {
        Dispatcher.BeginInvoke(DispatcherPriority.Normal, new Action(() =>
        {
            if (!IsLoaded) return;
            string title = I18n.T(res.Success ? $"译文 ({I18n.T(res.SourceLabel)})" : "翻译提示");
            string sub = res.Success ? res.Text : I18n.T(res.Error ?? "翻译失败");
            ShowLiveActivity(new ActivityView
            {
                Kind = "translation",
                Label = title,
                Subtitle = sub,
                RequiredWidth = islandCanvas.MeasureActivityWidth(title, sub, 260),
                Until = DateTime.Now.AddSeconds(6.0),
            });
        }));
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

    // ---------- 数据 ----------
    private void OnMediaUpdated(Services.MediaSnapshot m)
    {
        Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
        {
            islandCanvas.Media = m;
            if (_expandedPanel is { } ep)
            {
                ep.MediaView.Media = m;
                if (_expanded && ep.CurrentPageIndex == ExpandedPanel.MediaPageIndex)
                    ep.MediaView.InvalidateVisual();
            }
            if (!_expanded && islandCanvas.CompactView == "media")
            {
                ApplyAutoCollapsedWidth();
                islandCanvas.InvalidateVisual();
            }
            string trackKey = m.HasMedia ? $"{m.Title}|{m.Artist}" : "";
            if (!string.IsNullOrEmpty(trackKey) && trackKey != _lastActivityTrackKey)
            {
                bool hadPrev = !string.IsNullOrEmpty(_lastActivityTrackKey);
                _lastActivityTrackKey = trackKey;
                if (hadPrev && !_expanded && islandCanvas.CompactView != "media" && m.IsPlaying)
                {
                    ShowLiveActivity(new ActivityView
                    {
                        Kind = "music",
                        Label = m.Title,
                        Subtitle = m.Artist,
                        CustomTint = m.AccentColor,
                        RequiredWidth = 268,
                        Until = DateTime.Now.AddSeconds(2.6),
                    });
                }
            }
            else if (string.IsNullOrEmpty(trackKey))
            {
                _lastActivityTrackKey = "";
            }
            UpdatePetCompanionContext();
        }));
    }

    private void OnDevicesUpdated()
    {
        Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
        {
            if (_expanded && _expandedPanel is { } ep)
            {
                if (ep.CurrentPageIndex == ExpandedPanel.DevicesPageIndex)
                    ep.DevicesView.InvalidateVisual();
                else if (ep.CurrentPageIndex == ExpandedPanel.MonitorPageIndex)
                    ep.Monitor.InvalidateVisual();
            }
            else if (islandCanvas.CompactView is "clock" or "combo" or "dash" or "devices")
            {
                _lastComboVisualHash = 0;
                ApplyAutoCollapsedWidth();
                islandCanvas.InvalidateVisual();
            }

            CheckPeripheralAlerts();
        }));
    }

    private void CheckPeripheralAlerts()
    {
        // 外设按稳定身份独立锁存：阈值 → 10% 严重 → 5% 紧急；
        // 展开时不提前锁存未展示的提醒，充电或恢复至阈值 +10 后重新布防。
        if (!_settings.BatteryAlertEnabled)
        {
            _peripheralAlerts.Reset();
            return;
        }
        if (_expanded) return;

        foreach (var d in Services.DeviceService.Snapshot)
        {
            if (d.Kind == "battery") continue;
            var level = _peripheralAlerts.Evaluate(
                d.HistoryKey, d.Percent, d.Charging || d.PluggedIn,
                threshold: _settings.PeripheralLowBatteryPercent,
                tiered: _settings.BatteryAlertTiered);
            if (level == PeripheralAlertLevel.None) continue;

            string severity = level switch
            {
                PeripheralAlertLevel.Critical => "严重低电",
                PeripheralAlertLevel.Emergency => "紧急低电",
                _ => "电量低",
            };
            ShowLiveActivity(new ActivityView
            {
                Kind = "battery",
                Label = d.Name,
                Subtitle = $"{Island.Core.Monitoring.I18n.T(severity)} · {d.Percent}%",
                Value = Math.Clamp(d.Percent / 100.0, 0.04, 1.0),
                RequiredWidth = 280,
                Until = DateTime.Now.AddSeconds(3.5),
            });
        }
    }

    private void OnClipboardChanged()
    {
        Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
        {
            if (_settings.PetContextReactEnabled)
            {
                _petEngine.TriggerAction(PetActionKind.ClipboardCopy);
                SyncPetCompanionUi(_petEngine.GetSnapshot(_settings.PetBubbleEnabled, _settings.PetAccessory), invalidate: !_expanded && islandCanvas.CompactView == "pet");
            }
            if (_expanded && _expandedPanel?.DataContext is PanelData pd)
                pd.UpdateClipboard(force: true);
            if (!_expanded && islandCanvas.CompactView is "dash" or "clipboard")
            {
                ApplyAutoCollapsedWidth();
                islandCanvas.InvalidateVisual();
            }
        }));
    }

    private long _lastComboVisualHash;

    private static long ComputeComboVisualHash(MonitorSnapshot s, Services.ThermalSnapshot? t)
    {
        var h = new HashCode();
        h.Add((int)Math.Round(s.CpuUsage));
        h.Add((int)Math.Round(s.MemoryUsagePercent));
        h.Add((int)Math.Round(s.GpuUsage));
        h.Add((int)Math.Round(s.DiskUsagePercent));
        h.Add(s.BatteryPercent is { } bp ? (int)Math.Round(bp) : -1);
        h.Add(s.BatteryCharging);
        h.Add(t?.CpuTemp is { } ct ? (int)Math.Round(ct) : -999);
        h.Add(t?.GpuTemp is { } gt ? (int)Math.Round(gt) : -999);
        h.Add(t?.SsdTemp is { } st ? (int)Math.Round(st) : -999);
        h.Add(MonitorSnapshot.FormatSpeedFixed(s.DownloadSpeed));
        h.Add(MonitorSnapshot.FormatSpeedFixed(s.UploadSpeed));
        return ((long)h.ToHashCode() & 0xFFFFFFFFL) | (1L << 32);
    }

    private void OnMonitorSnapshot(MonitorSnapshot s)
    {
        // 采样在 System.Timers.Timer 的线程池线程触发：后台数据推送走 Background 优先级，
        // 绝不抢占 Input 鼠标点击与悬停事件。
        Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
        {
            _snapshot = s;
            string curView = islandCanvas.CompactView;
            bool comboVisualChanged = true;
            if (!_expanded && curView == "combo")
            {
                long sig = ComputeComboVisualHash(s, _thermal.Current);
                comboVisualChanged = sig != _lastComboVisualHash || islandCanvas.Snapshot is null;
                _lastComboVisualHash = sig;
            }
            if (!_expanded && ((curView == "combo" && comboVisualChanged)
                || curView is "dash" or "monitor"
                || (curView == "clock" && (islandCanvas.Snapshot?.BatteryPercent != s.BatteryPercent
                                           || islandCanvas.Snapshot?.BatteryCharging != s.BatteryCharging))))
            {
                islandCanvas.Snapshot = s;
            }

            // 走势历史（复用预分配展开缓冲，每秒零数组分配）
            double net = Math.Max(s.DownloadSpeed, s.UploadSpeed);
            _netMax = Math.Max(_netMax * 0.97, Math.Max(net, 1024)); // 滑动峰值，最小 1KB
            int len = _cpuHist.Length;
            _cpuHist[_histIdx % len] = Easing.Clamp(s.CpuUsage / 100, 0, 1);
            _downHist[_histIdx % len] = Easing.Clamp(s.DownloadSpeed / _netMax, 0, 1);
            _upHist[_histIdx % len] = Easing.Clamp(s.UploadSpeed / _netMax, 0, 1);
            _histIdx++;

            bool showMonitorPage = _expanded && ActivePageIndex == ExpandedPanel.MonitorPageIndex;
            bool showDash = !_expanded && islandCanvas.CompactView == "dash";
            if (showMonitorPage || showDash)
            {
                for (int i = 0; i < len; i++)
                {
                    int src = (_histIdx + i) % len;
                    _cpuSeq[i] = _cpuHist[src];
                    if (showMonitorPage)
                    {
                        _downSeq[i] = _downHist[src];
                        _upSeq[i] = _upHist[src];
                    }
                }
            }

            // 收起态 dash 频谱柱同步 CPU 历史
            islandCanvas.CpuHistory = _cpuSeq;
            islandCanvas.CpuHistoryCount = Math.Min(_histIdx, len);

            // 展开页监控页（自绘，不走绑定；未实例化时零工作）
            if (_expandedPanel is { } monEp)
            {
                var mon = monEp.Monitor;
                mon.Snapshot = s;
                mon.CpuHistory = _cpuSeq;
                mon.DownHistory = _downSeq;
                mon.UpHistory = _upSeq;
                mon.Thermal = _thermal.Current;
                if (showMonitorPage)
                    mon.InvalidateVisual();
            }

            MaybePersistMcpState(s, force: false);

            bool mic = _volume.MicInUse;
            bool micChanged = islandCanvas.MicActive != mic;
            islandCanvas.MicActive = mic;   // 隐私点：麦克风使用中亮绿点（读后台缓存 volatile bool，零 UI COM 阻塞）

            if (!_expanded && ((islandCanvas.CompactView == "combo" && comboVisualChanged)
                || islandCanvas.CompactView is "dash" or "monitor" || micChanged))
            {
                ApplyAutoCollapsedWidth();   // 内容增减（显示项/电池/天气）→ 岛体宽度自动跟随
                if (micChanged) islandCanvas.InvalidateVisual();
            }

            CheckAlerts();
            UpdatePetCompanionContext();

            if (_expanded && _expandedPanel is { } expEp)
            {
                if (expEp.CurrentPageIndex == ExpandedPanel.ShelfPageIndex && expEp.DataContext is PanelData pd)
                {
                    pd.UpdateClipboard();   // 剪贴板（内部 2s 节流）
                    pd.UpdateFiles();       // 文件中转
                }
                else if (expEp.CurrentPageIndex == ExpandedPanel.DevicesPageIndex)
                {
                    expEp.DevicesView.InvalidateVisual();
                }
            }
        }));
    }

    // ---------- 温度 tooltip（懒加载：仅悬停真正弹出时按当前温度重建，且复用冻结画刷） ----------
    private string? _tempTipKey;
    private UIElement? _cachedTempTip;

    private void OnTempToolTipOpening(object sender, System.Windows.Controls.ToolTipEventArgs e)
    {
        var t = _thermal.Current;
        string F(double? v) => v is { } x ? $"{Math.Round(x)}" : "--";
        string key = $"{Island.Core.Monitoring.I18n.Version}|{F(t?.CpuTemp)}|{F(t?.GpuTemp)}|{F(t?.SsdTemp)}|{F(t?.MotherboardTemp)}|{_tempNeedAdmin}|{_palette.GetHashCode()}";
        if (key != _tempTipKey || _cachedTempTip is null)
        {
            _tempTipKey = key;
            _cachedTempTip = BuildTempTip(t);
        }
        if (sender is FrameworkElement fe)
            fe.ToolTip = _cachedTempTip;
    }

    private UIElement BuildTempTip(Services.ThermalSnapshot? t)
    {
        var pal = _palette;
        (Color C, string Word) Grade(double? v) => v switch
        {
            null => (pal.TextTertiary, _tempNeedAdmin ? "需管理员" : "读不到"),
            <= 70 => (Color.FromRgb(0x60, 0xC0, 0x78), "正常"),
            <= 85 => (pal.Warning, "偏高"),
            _ => (pal.Up, "过热"),
        };

        var panel = new System.Windows.Controls.StackPanel();
        panel.Children.Add(new System.Windows.Controls.TextBlock
        {
            Text = "温度监控", FontSize = 12, FontWeight = FontWeights.SemiBold,
            Foreground = RenderKit.BrushOf(pal.Accent), Margin = new Thickness(0, 0, 0, 6),
        });

        void Row(string label, double? v, string? note = null)
        {
            var g = Grade(v);
            var row = new System.Windows.Controls.StackPanel { Orientation = System.Windows.Controls.Orientation.Horizontal, Margin = new Thickness(0, 1, 0, 1) };
            row.Children.Add(new System.Windows.Controls.TextBlock
            {
                Text = I18n.T(label), Width = 52, FontSize = 11,
                Foreground = RenderKit.BrushOf(pal.TextDim),
                VerticalAlignment = System.Windows.VerticalAlignment.Center,
            });
            row.Children.Add(new System.Windows.Controls.TextBlock
            {
                Text = v is { } x ? $"{Math.Round(x)}°  {I18n.T(g.Word)}" : I18n.T(note ?? g.Word),
                FontSize = 11, FontWeight = FontWeights.SemiBold,
                Foreground = RenderKit.BrushOf(v is null && _tempNeedAdmin ? pal.Warning : g.C),
                VerticalAlignment = System.Windows.VerticalAlignment.Center,
            });
            panel.Children.Add(row);
        }

        Row("CPU", t?.CpuTemp);
        Row("GPU", t?.GpuTemp, t?.GpuTemp is null && !_tempNeedAdmin ? "核显无接口" : null);
        Row("SSD", t?.SsdTemp, "传感器已禁用");
        Row("主板", t?.MotherboardTemp);

        if (_tempNeedAdmin)
            panel.Children.Add(new System.Windows.Controls.TextBlock
            {
                Text = "托盘 → 以管理员重启 可读取 CPU/GPU 温度",
                FontSize = 10, Foreground = RenderKit.BrushOf(pal.TextTertiary),
                Margin = new Thickness(0, 6, 0, 0),
            });

        var tipBorder = new System.Windows.Controls.Border
        {
            Background = RenderKit.BrushOf(pal.Surface),
            BorderBrush = RenderKit.BrushOf(pal.Track),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(12, 9, 12, 9),
            Child = panel,
        };
        FluentChrome.LocalizeTree(tipBorder);
        return tipBorder;
    }

    public void ApplyLanguage()
    {
        _tempTipKey = "";
        _cachedTempTip = null;
        islandCanvas.ResetCompactMeasure();
        _lastAutoW = -1;
        _expandedPanel?.ApplyLanguage();
        islandCanvas.InvalidateVisual();
        _desktopPetWindow?.UpdatePalette(_palette);
    }

    // ---------- 高温与低电量告警（BrimDeck compact-alert 同款思路：超阈值在收起态弹 4 秒浮条） ----------
    // 告警判定与防抖状态已抽到 Island.Core.AlertEvaluator（2026-12-08），与 macOS 版共用同一份语义。
    private readonly Island.Core.Monitoring.AlertEvaluator _alerts = new();
    private readonly List<Island.Core.Monitoring.McpAlertRecord> _mcpAlerts = new(Island.Core.Monitoring.McpStateStore.MaxAlerts + 2);
    private readonly Services.NotificationListenerService _notifications = new();
    private Services.SelectionTranslateService? _translator;
    private bool _lastFgNearTop;
    private bool _lastFgBrowserNearTop;
    private string _lastFgProcessName = "";
    private double _lastFgLeftDip;
    private double _lastFgRightDip;
    private double _lastFgTopDip;
    private bool _lastAvoidActive;
    private Window? _taskbarPreviewWin;
    private DateTime _lastMcpSaveUtc = DateTime.MinValue;
    private Island.Core.Monitoring.McpHardwareStatus? _lastMcpHardware;

    /// <summary>设置中心切换 MCP 开关后立即唤醒采样需求评估并落盘最新状态（关闭时立即删除磁盘明文快照）。</summary>
    public void NotifyMcpChanged()
    {
        WakeAnimation();
        if (_settings.McpEnabled)
            MaybePersistMcpState(_snapshot, force: true);
        else
            Island.Core.Monitoring.McpStateStore.DeleteStateFile();
    }

    private void MaybePersistMcpState(MonitorSnapshot? s, bool force)
    {
        if (!_settings.McpEnabled || s is null) return;
        var nowUtc = DateTime.UtcNow;
        if (!force && (nowUtc - _lastMcpSaveUtc).TotalSeconds < 5) return;
        _lastMcpSaveUtc = nowUtc;

        var th = _thermal.Current;
        var hw = Island.Core.Monitoring.McpStateStore.MergeHardware(
            _lastMcpHardware, s, th?.CpuTemp, th?.GpuTemp, th?.SsdTemp);
        _lastMcpHardware = hw;
        var ai = Island.Core.Monitoring.McpStateStore.FromAiQuotas(_aiQuota.GetSnapshots());
        var alertsCopy = new List<Island.Core.Monitoring.McpAlertRecord>(_mcpAlerts);
        long seq = System.Threading.Interlocked.Increment(ref _mcpSaveSeq);
        _ = Task.Run(() => Island.Core.Monitoring.McpStateStore.Save(new Island.Core.Monitoring.McpStateSnapshot
        {
            Hardware = hw,
            AiQuotas = ai,
            RecentAlerts = alertsCopy,
        }, sequence: seq));
    }

    private void CheckAlerts()
    {
        // 展开态不推进冷却计时，否则命中会被静默吞掉且收起后 5 分钟内不再补弹。
        if (_expanded) return;

        // 电量：优先每秒刷新的系统快照；仅在系统读取缺失且 DeviceService 运行中时回落其 WMI 兜底值，避免读到陈旧快照。
        double? bp = _snapshot?.BatteryPercent;
        bool onExternalPower = _snapshot?.BatteryOnExternalPower ?? true;
        if (bp is null && Services.DeviceService.Running
            && Services.DeviceService.Snapshot.FirstOrDefault(d => d.Kind == "battery") is { } bat)
        {
            bp = bat.Percent;
            onExternalPower = bat.Charging || bat.PluggedIn;
        }
        var t = _settings.TempAlertEnabled ? _thermal.Current : null;

        var ev = _alerts.Evaluate(
            cpuTemp: t?.CpuTemp,
            gpuTemp: t?.GpuTemp,
            batteryPercent: bp,
            batteryOnExternalPower: onExternalPower,
            tempEnabled: _settings.TempAlertEnabled,
            tempThreshold: _settings.TempAlertThreshold,
            batteryEnabled: _settings.BatteryAlertEnabled,
            batteryThreshold: _settings.BatteryAlertThreshold,
            now: DateTime.UtcNow);
        if (ev is null) return;

        bool isTemp = ev.Kind == Island.Core.Monitoring.AlertKind.HighTemperature;
        var rec = Island.Core.Monitoring.McpStateStore.FromAlert(
            ev,
            isTemp ? _settings.TempAlertThreshold : _settings.BatteryAlertThreshold,
            _snapshot?.TopProcesses);
        // 连续同类高温/低电告警就地合并更新，防止持续满载每 60s 刷爆 20 条 MCP 告警环形缓冲挤掉外设告警
        if (_mcpAlerts.Count > 0 && string.Equals(_mcpAlerts[^1].Kind, rec.Kind, StringComparison.Ordinal)
            && (rec.TimestampUtc - _mcpAlerts[^1].TimestampUtc).TotalMinutes < 10)
        {
            _mcpAlerts[^1] = rec;
        }
        else
        {
            _mcpAlerts.Add(rec);
            if (_mcpAlerts.Count > Island.Core.Monitoring.McpStateStore.MaxAlerts)
                _mcpAlerts.RemoveAt(0);
        }
        MaybePersistMcpState(_snapshot, force: true);

        ShowLiveActivity(new ActivityView
        {
            Kind = isTemp ? "temp" : "battery",
            Label = Island.Core.Monitoring.I18n.T(isTemp ? "高温告警" : "本机低电"),
            Value = Island.Core.Monitoring.AlertEvaluator.FillRatio(ev.Kind, ev.Value),
            RightText = Island.Core.Monitoring.AlertEvaluator.FormatValue(ev.Kind, ev.Value),
            RequiredWidth = 244,
            Until = DateTime.Now.AddSeconds(4),
        });
        islandCanvas.Pet.React("surprise");
    }

    /// <summary>统一触发收起态灵动瞬态通知，自动将小胶囊弹簧撑开至所需宽度并在到期后回弹。</summary>
    private void ShowLiveActivity(ActivityView act)
    {
        bool critical = act.Kind is "battery" or "temp";
        // 全屏游戏隐藏中：仅低电/高温等严重告警允许穿透浮现，普通音量/通知/切歌不打断全屏
        if (Visibility != Visibility.Visible && !critical)
            return;
        islandCanvas.Activity = act;
        _wasActivityActive = true;
        if (_indicatorMode) SetIndicator(false);
        if (Visibility != Visibility.Visible) Visibility = Visibility.Visible;
        if (!_expanded)
        {
            _lastAutoW = -1;
            ApplyAutoCollapsedWidth();
        }
        WakeAnimation();
        islandCanvas.InvalidateVisual();
    }

    /// <summary>温度/风扇更新（服务在后台线程触发）：回 UI 线程刷新自绘控件。</summary>
    private void OnPowerModeChanged(object? sender, Microsoft.Win32.PowerModeChangedEventArgs e)
    {
        if (e.Mode != Microsoft.Win32.PowerModes.Resume) return;
        _monitor.NotifySystemResume();
        _thermal.NotifySystemResume();
        Dispatcher.BeginInvoke(() =>
        {
            _screenDip = null;
            PositionOnEdge();
        });
    }

    private void OnThermalUpdated(Services.ThermalSnapshot t)
    {
        Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
        {
            islandCanvas.Thermal = t;
            if (_expandedPanel is { } ep)
            {
                ep.Monitor.Thermal = t;
                // 监控刷新周期 ≤1s 时直接搭车下一拍 OnMonitorSnapshot 合并重绘，省掉每 2s 一次额外的 588×448 全窗分层合成与回读
                if (_expanded && ep.CurrentPageIndex == ExpandedPanel.MonitorPageIndex && _settings.MonitorIntervalMs > 1200)
                    ep.Monitor.InvalidateVisual();
            }
            if (!_expanded && islandCanvas.CompactView is "combo" or "dash")
            {
                if (islandCanvas.CompactView == "combo" && _snapshot is { } curSnap)
                {
                    long sig = ComputeComboVisualHash(curSnap, t);
                    if (sig == _lastComboVisualHash) return;
                    _lastComboVisualHash = sig;
                }
                ApplyAutoCollapsedWidth();
                islandCanvas.InvalidateVisual();
            }
            UpdatePetCompanionContext();
        }));
    }

    private void OnVolumeChanged(float vol, bool muted)
    {
        Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
        {
            // 已有音量活动则原地续期（连续调音量不重新入场，参考 wisland）
            if (islandCanvas.Activity is { } act && act.Kind == "volume" && DateTime.Now < act.Until)
            {
                act.Value = vol; act.Muted = muted;
                act.Until = DateTime.Now.AddSeconds(1.8);
                WakeAnimation();
                islandCanvas.InvalidateVisual();
            }
            else
            {
                ShowLiveActivity(new ActivityView { Value = vol, Muted = muted, RequiredWidth = 228 });
            }
            if (_panelData is { } pd) { pd.VolumeValue = vol; pd.IsMuted = muted; }
        }));
    }

    // ---------- 展开面板数据（后台构建，UI 线程赋值） ----------
    private PanelData? _panelData;
    private bool _panelBuilding;
    private bool _panelFailed;
    private DateTime _panelLastTry = DateTime.MinValue;
    private DateTime _panelBuiltAt = DateTime.MinValue;
    private const double PanelReuseSeconds = 30;
    private int _panelGen;

    /// <summary>
    /// 构建/刷新展开面板数据。
    /// 构建放后台线程：PanelData.UpdateControls 会同步起 netsh 子进程（本机实测 126–238ms），
    /// 在 UI 线程做会把展开动画首帧卡住。
    /// 完成后回 UI 线程赋值 DataContext（跨线程改 DataContext 会抛线程亲和异常）。
    /// 30 秒内重复展开直接复用上一份（只刷剪贴板/文件），不再每次悬停都起 netsh / WMI 亮度 / 蓝牙查询；
    /// 音量由 OnVolumeChanged 实时回写，亮度/Wi-Fi/蓝牙外部改动最多滞后 30 秒，控制页按钮操作后仍立即回读。
    /// </summary>
    private void RequestPanelData()
    {
        if (_panelBuilding) return;   // 已有构建在途：它就是要用的那份
        if (_panelData is { } cur && (_expandedPanel is null || ReferenceEquals(_expandedPanel.DataContext, cur))
            && (DateTime.Now - _panelBuiltAt).TotalSeconds < PanelReuseSeconds)
        {
            cur.UpdateClipboard();
            cur.UpdateFiles();
            cur.MicMuted = _volume.MicMuted ?? false;
            if (_volume.Current is { } vc) { cur.VolumeValue = vc.vol; cur.IsMuted = vc.mute; }
            cur.IsLightTheme = Services.ControlService.IsSystemLightTheme();
            if (Services.ControlService.GetNightLightOn() is { } nl) cur.NightLightOn = nl;
            if (_expandedPanel is not null)
            {
                if (!ReferenceEquals(_expandedPanel.DataContext, cur))
                    _expandedPanel.DataContext = cur;
                _expandedPanel.SyncQuickControlsFromData();
            }
            return;
        }
        // 构建失败后别每帧重试（Frame_Tick 在 DataContext 为空时会反复调这里）
        if (_panelFailed && (DateTime.Now - _panelLastTry).TotalSeconds < 5) return;
        _panelLastTry = DateTime.Now;
        _panelBuilding = true;
        int gen = ++_panelGen;
        Task.Run(() =>
        {
            var pd = BuildPanelData();
            // 剪贴板/文件：实例刚建好、还没绑到界面上，这时在后台填好，展开时不会是空列表
            pd.UpdateClipboard();
            pd.UpdateFiles();
            return pd;
        }).ContinueWith(t => Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
        {
            _panelBuilding = false;
            if (gen != _panelGen) return;
            if (t.Status != TaskStatus.RanToCompletion)
            {
                _panelFailed = true;   // 失败：按上面的节流重试
                return;
            }
            _panelFailed = false;
            var pd = t.Result;
            // 已有面板且展开动画还在跑：先挂起，等动画落定再换（见 FrameStepBody）
            if (_expandedPanel?.DataContext is not null && !_open.AtRest)
            {
                _pendingPanelData = pd;
                return;
            }
            ApplyPanelData(pd);
        })));
    }

    /// <summary>后台新建好、等动画结束才挂上去的面板数据。</summary>
    private PanelData? _pendingPanelData;

    private void ApplyPanelData(PanelData pd)
    {
        // 只有新实例**没拿到数据**时才沿用上一轮的集合（防止换 DataContext 时列表闪空）。
        // ⚠️ 不能无条件覆盖：pd 的集合是后台刚取好的新数据，
        //    无条件换成 old 的集合会把新数据整个丢掉 —— 剪贴板/文件中转在首次展开后再也不更新。
        if (_panelData is { } old)
        {
            if (pd.Clipboard.Count == 0 && old.Clipboard.Count > 0)
            {
                pd.Clipboard = old.Clipboard;
                pd.HasClipboard = old.HasClipboard;
            }
            if (pd.Files.Count == 0 && old.Files.Count > 0)
            {
                pd.Files = old.Files;
                pd.HasFiles = old.HasFiles;
            }
        }
        _panelData = pd;
        _panelBuiltAt = DateTime.Now;
        if (_expandedPanel is not null)
            _expandedPanel.DataContext = pd;
    }

    private PanelData BuildPanelData()
    {
        var pd = new PanelData();
        pd.BindControls(
            new RelayCommand(_ => Task.Run(() =>
            {
                var enabled = Services.ControlService.WlanAdapterEnabled;
                if (enabled is null)
                {
                    Dispatcher.BeginInvoke(() => System.Windows.MessageBox.Show(I18n.T("Wi-Fi 状态读取失败，未做改动。"), I18n.BrandName));
                    return;
                }
                var (wlanOk, wlanMsg) = Services.ControlService.SetWlan(!enabled.Value);
                if (!wlanOk) Dispatcher.BeginInvoke(() => System.Windows.MessageBox.Show(I18n.T(wlanMsg), I18n.BrandName));
                pd.UpdateControls();
            })),
            new RelayCommand(_ => Task.Run(() =>
            {
                var (btOk, btMsg) = Services.ControlService.SetBluetooth(!Services.ControlService.BluetoothEnabled);
                if (!btOk) Dispatcher.BeginInvoke(() => System.Windows.MessageBox.Show(I18n.T(btMsg), I18n.BrandName));
                pd.UpdateControls();
            })),
            new RelayCommand(_ => Services.ControlService.OpenBluetoothSettings()),
            new RelayCommand(_ => Services.ControlService.Lock()),
            new RelayCommand(_ => Services.ControlService.Sleep()),
            new RelayCommand(p => Services.ControlService.OpenSettings(p as string ?? "")));
        // 音量 / 深色模式回调与初值
        pd.OnSetVolume = v => _volume.SetVolume((float)v);
        pd.OnToggleMute = () => _volume.SetMute(!_volume.IsMutedNow);
        pd.OnToggleMicMute = () =>
        {
            _volume.ToggleMicMute();
            pd.MicMuted = _volume.MicMuted ?? false;
        };
        pd.MicMuted = _volume.MicMuted ?? false;
        pd.OnSetLightTheme = light => Services.ControlService.SetSystemLightTheme(light);
        pd.OnSetNightLight = on =>
        {
            // 本机从未配置过夜灯（无 Data 值）：带去系统设置先开启一次
            if (!Services.ControlService.SetNightLight(on))
                Services.ControlService.OpenSettings("nightlight");
        };
        // 面板里的开关触发的穿透设置：面板自己会在用户点开关后收起（见 ExpandedPanel.OnClickThroughToggle），
        // 这里不能重复收（那就是"一开就自我收起"）。用标志区分来源。
        pd.OnSetClickThrough = on =>
        {
            _clickThroughFromPanel = true;
            try { SetClickThrough(on); }
            finally { _clickThroughFromPanel = false; }
        };
        if (_volume.Current is { } vc) { pd.VolumeValue = vc.vol; pd.IsMuted = vc.mute; }
        pd.IsLightTheme = Services.ControlService.IsSystemLightTheme();
        pd.ClickThrough = _settings.ClickThrough;
        if (Services.ControlService.GetNightLightOn() is { } nl)
        {
            pd.HasNightLight = true;
            pd.NightLightOn = nl;
        }
        else
        {
            // 从未配置过夜灯也显示卡片（点了会带去系统设置开启）
            pd.HasNightLight = true;
        }
        pd.UpdateControls();
        return pd;
    }

    /// <summary>极简命令。</summary>
    private sealed class RelayCommand(Action<object?> execute) : System.Windows.Input.ICommand
    {
        public event EventHandler? CanExecuteChanged { add { } remove { } }   // ICommand 要求，本实现状态不变
        public bool CanExecute(object? parameter) => true;
        public void Execute(object? parameter) => execute(parameter);
    }

    // ---------- 小形象 ⇄ 信息胶囊 自动轮换（参考 BrimDeck 刘海轮播） ----------

    private void StartPetCycle()
    {
        _cycleTimer.Stop();
        if (_settings.PetDetached || _settings.PetHoverOnly || !_settings.PetAutoCycle) return;
        if (islandCanvas.CompactView is not ("pet" or "combo")) return;
        int sec = islandCanvas.CompactView == "pet"
            ? Math.Clamp(_settings.PetPhaseSeconds, 3, 300)
            : Math.Clamp(_settings.InfoPhaseSeconds, 3, 300);
        _cycleTimer.Interval = TimeSpan.FromSeconds(sec);
        _cycleTimer.Start();
    }

    private void CycleCompact()
    {
        if (_expanded) { StartPetCycle(); return; }   // 展开中不切，收起后重新计时
        if (_settings.PetDetached || _settings.PetHoverOnly || !_settings.PetAutoCycle) { _cycleTimer.Stop(); return; }
        if (islandCanvas.CompactView is not ("pet" or "combo")) { _cycleTimer.Stop(); return; }
        islandCanvas.CompactView = islandCanvas.CompactView == "pet" ? "combo" : "pet";
        if (_snapshot is not null) islandCanvas.Snapshot = _snapshot;
        var s = CurrentCollapsedSize();
        _bodyW.To(s.Width); _bodyH.To(s.Height);
        WakeAnimation();
        StartPetCycle();
    }

    private (double Width, double Height) CollapsedSize(string view) => view switch
    {
        "clock" => (600, 42),   // 时间胶囊：大号时间+秒 │ 日期·星期 │ 矢量天气+温度+城市
        "combo" => (1080, _settings.DecorNotch && _settings.Edge == "top" ? 38 : 36),   // 信息胶囊：精致 36px 悬浮药丸 / 38px 贴顶刘海
        "ai" => (520, 38),      // AI 额度嵌套环胶囊
        "media" => (420, 38),   // 媒体律动胶囊：圆角专辑封面 + 歌名歌手 + 封面主色实时音频律动柱
        "monitor" => (520, 38), // 单排高密度读数带
        "dash" => (1020, 40),   // 单排仪表盘：频谱柱 │ 剪贴板 │ 温度 │ 占用环 │ 电池 │ 网速
        "window" => (380, 38),  // 活动窗口
        "devices" => (360, 38),
        "clipboard" => (360, 38),
        // 小形象：精致迷你灵动岛尺寸（原 110×44 偏大遮挡顶部标签栏 → 80×30 悬浮 / 82×32 刘海）
        _ => (_settings.DecorNotch && _settings.Edge == "top" ? 82 : 80,
              _settings.DecorNotch && _settings.Edge == "top" ? 32 : 30),
    };

    private void OnWinEventCallback(
        IntPtr hWinEventHook, uint eventType, IntPtr hwnd,
        int idObject, int idChild, uint dwEventThread, uint dwmsEventTime)
    {
        if (idObject != 0) return; // OBJID_WINDOW == 0，忽略子控件事件
        if (System.Threading.Interlocked.Exchange(ref _fgCheckPending, 1) != 0) return;
        Dispatcher.BeginInvoke(DispatcherPriority.Normal, new Action(() =>
        {
            System.Threading.Interlocked.Exchange(ref _fgCheckPending, 0);
            if (IsLoaded) UpdateFullscreenHidden();
        }));
    }

    private void UpdateFullscreenHidden()
    {
        // 长期显示：全屏/最大化都不隐藏不缩条；仅在 window 收起视图时才需探测前台窗口（避免每秒空跑 6 次 Win32 调用与强制重绘）
        if (_settings.AlwaysVisible)
        {
            _lastHiddenForFullscreen = false;
            _desktopPetWindow?.SetHiddenByFullscreen(false);
            _translator?.SetEnabled(_settings.TranslateEnabled);
            if (Visibility != Visibility.Visible) Visibility = Visibility.Visible;
            if (_indicatorMode) SetIndicator(false);
            if (_lastFgNearTop || _lastFgBrowserNearTop || _lastAvoidActive)
            {
                _lastFgNearTop = false;
                _lastFgBrowserNearTop = false;
                _lastFgProcessName = "";
                _lastAvoidActive = false;
                PositionOnEdge();
            }
            if (!_expanded && islandCanvas.CompactView == "window")
                InjectActiveWindow();
            return;
        }
        var ctx = ForegroundDetector.Detect();
        bool hideForFullscreen = WindowPolicy.HideForFullscreen(
            _settings.HideFullscreen, ctx.IsDistracting, ctx.ProcessName, _settings.FullscreenWhitelist);
        bool maxWhitelisted = Island.Core.Monitoring.WindowPolicy.MatchesProcessWhitelist(ctx.ProcessName, _settings.MaximizeWhitelist);
        bool activityShowing = islandCanvas.Activity is { } a && DateTime.Now < a.Until;
        bool criticalActivity = activityShowing && islandCanvas.Activity?.Kind is "battery" or "temp";

        // 严重告警临时穿透全屏时，仍不弹出划词按钮。
        _lastHiddenForFullscreen = hideForFullscreen;
        _desktopPetWindow?.SetHiddenByFullscreen(hideForFullscreen);
        _translator?.SetEnabled(_settings.TranslateEnabled && !hideForFullscreen);
        if (hideForFullscreen && !criticalActivity)
        {
            if (_expanded) SetExpanded(false);
            if (Visibility != Visibility.Hidden) Visibility = Visibility.Hidden;
            SetIndicator(false);
            return;
        }
        if (Visibility != Visibility.Visible) Visibility = Visibility.Visible;

        // 更新前景贴顶窗口（通用右上角按钮区 + 浏览器/WPS 顶部标签栏避让），零新增轮询定时器
        bool nearTop = false;
        bool browserNearTop = false;
        string fgProc = "";
        double fgLeftDip = 0, fgRightDip = 0, fgTopDip = 0;
        if (_settings.Edge == "top" && (_settings.AvoidWindowButtons || _settings.AvoidBrowserTabs) && ctx.Handle != IntPtr.Zero
            && ctx.Kind is ForegroundKind.Maximized or ForegroundKind.Other)
        {
            GetWindowThreadProcessId(ctx.Handle, out uint fgPid);
            IntPtr myHwnd = new System.Windows.Interop.WindowInteropHelper(this).Handle;
            IntPtr myMon = _targetMonitor != IntPtr.Zero
                ? _targetMonitor
                : (myHwnd != IntPtr.Zero ? MonitorFromWindow(myHwnd, MONITOR_DEFAULTTONEAREST) : IntPtr.Zero);
            uint style = (uint)GetWindowLongPtr(ctx.Handle, GWL_STYLE).ToInt64();
            uint exStyle = (uint)GetWindowLongPtr(ctx.Handle, GWL_EXSTYLE).ToInt64();
            bool notToolWin = (exStyle & WS_EX_TOOLWINDOW) == 0;
            bool hasCaptionButtons = (style & WS_CAPTION) == WS_CAPTION
                && (style & WS_SYSMENU) != 0
                && notToolWin;
            bool isBrowserOrWps = _settings.AvoidBrowserTabs && notToolWin
                && Island.Core.Monitoring.WindowPolicy.IsBrowserOrWpsProcess(ctx.ProcessName);
            bool sameMonitor = myMon == IntPtr.Zero || MonitorFromWindow(ctx.Handle, MONITOR_DEFAULTTONEAREST) == myMon;
            if (fgPid != (uint)Environment.ProcessId && (hasCaptionButtons || isBrowserOrWps) && sameMonitor)
            {
                bool gotBounds = DwmGetWindowAttribute(ctx.Handle, DWMWA_EXTENDED_FRAME_BOUNDS, out RECT fr,
                    System.Runtime.InteropServices.Marshal.SizeOf<RECT>()) == 0
                    || GetWindowRect(ctx.Handle, out fr);
                if (gotBounds)
                {
                    double scale = Math.Max(0.5, DpiScale);
                    var work = _screenDip?.Work ?? new Rect(0, 0, SystemParameters.PrimaryScreenWidth, SystemParameters.PrimaryScreenHeight);
                    fgLeftDip = fr.Left / scale;
                    fgTopDip = fr.Top / scale;
                    fgRightDip = fr.Right / scale;
                    double fgWidthDip = (fr.Right - fr.Left) / scale;
                    if (hasCaptionButtons && _settings.AvoidWindowButtons)
                    {
                        nearTop = Island.Core.Monitoring.WindowPolicy.IsButtonAvoidCandidate(
                            ctx.Kind == ForegroundKind.Maximized, fgTopDip, fgRightDip, fgWidthDip, work.Top, work.Right);
                    }
                    if (isBrowserOrWps && fgWidthDip > 200 && fgTopDip <= work.Top + 18)
                    {
                        browserNearTop = true;
                        fgProc = ctx.ProcessName;
                    }
                }
            }
        }
        bool anyAvoid = nearTop || browserNearTop;
        bool avoidChanged = nearTop != _lastFgNearTop
            || browserNearTop != _lastFgBrowserNearTop
            || (browserNearTop && !string.Equals(fgProc, _lastFgProcessName, StringComparison.OrdinalIgnoreCase))
            || (anyAvoid && (Math.Abs(fgLeftDip - _lastFgLeftDip) > 4 || Math.Abs(fgRightDip - _lastFgRightDip) > 4 || Math.Abs(fgTopDip - _lastFgTopDip) > 4));
        _lastFgNearTop = nearTop;
        _lastFgBrowserNearTop = browserNearTop;
        _lastFgProcessName = fgProc;
        _lastFgLeftDip = fgLeftDip;
        _lastFgRightDip = fgRightDip;
        _lastFgTopDip = fgTopDip;

        // 前台窗口最大化时缩成指示条（自由悬浮模式下用户主动将胶囊置于工作区上方，不缩成边缘细条；命中白名单或弹出提醒时同样保持胶囊）
        SetIndicator(_settings.IndicatorOnMaximize && _settings.Edge != "free" && !_expanded && ctx.Kind == ForegroundKind.Maximized && !maxWhitelisted && !activityShowing);

        // 任务栏回退态：仅在空隙真的恢复/坐标变化时才重定位，避免每 2.5s 无意义 SetWindowPos 抖动
        bool taskbarSlotMoved = false;
        if (_settings.Edge == "bottom" && _settings.TaskbarDockEnabled && _settings.TaskbarDocked && !_expanded && !_indicatorMode && !_dockMoving)
        {
            var nextBody = ComputeBodyRect(_bodyW.Value, _bodyH.Value);
            taskbarSlotMoved = Math.Abs(nextBody.X - _bodyRect.X) > 1.5 || Math.Abs(nextBody.Y - _bodyRect.Y) > 1.5;
        }
        if (((avoidChanged && !_indicatorMode) || taskbarSlotMoved) && !_expanded && !_dockMoving)
        {
            _lastAvoidActive = anyAvoid;
            PositionOnEdge();
        }
        else if (_lastAvoidActive && !anyAvoid && !_expanded && !_dockMoving)
        {
            _lastAvoidActive = false;
            PositionOnEdge();
        }
        var nextWin = (ctx.ProcessName, ctx.Title);
        if (islandCanvas.ActiveWindow != nextWin)
        {
            islandCanvas.ActiveWindow = nextWin;
            if (!_expanded && islandCanvas.CompactView == "window")
                islandCanvas.InvalidateVisual();
        }
    }

    /// <summary>长期显示模式下仅在 window 视图按需注入前台窗口，内容不变不重绘。</summary>
    private void InjectActiveWindow()
    {
        var ctx = ForegroundDetector.Detect();
        var nextWin = (ctx.ProcessName, ctx.Title);
        if (islandCanvas.ActiveWindow != nextWin)
        {
            islandCanvas.ActiveWindow = nextWin;
            islandCanvas.InvalidateVisual();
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

    // ---------- 定位与动态分层表面尺寸 ----------
    // 紧凑留边按真实绘制外延收紧（耳翼 ≤9px、悬停长大单侧 ≤8px、底影 2px），
    // pet 窗口像素面积由 178×104 缩减 68% 至 114×52，展开静止态由 668×500 缩减 21% 至 588×448，
    // 直接降低 CPU 软件合成与 GPU 硬件回读 + UpdateLayeredWindow 的每帧像素带宽。
    private const double MaxCollapsedW = 1040;
    private const double WindowMargin = 14;
    private const double CompactPadX = 16;
    private const double CompactPadY = 10;

    private double RequiredExpandedWidth()
    {
        double cap = Math.Max(ExpandW, MaxCollapsedW);
        // 动画运动中预留 28px 弹簧过冲余量避免每帧 SetWindowPos；静止落定后立即收紧至 ExpandW (588×448)
        double overshoot = (!_open.AtRest || !_bodyW.AtRest) ? 28 : 0;
        double padGrow = _expanded ? 0 : HoverGrowW;
        double body = Math.Max(Math.Max(_bodyW.Value, _bodyW.Target), _expanded ? ExpandW : _lastAutoW) + padGrow;
        return Math.Min(cap, Math.Max(ExpandW + overshoot, Math.Ceiling(body))) + WindowMargin * 2;
    }

    /// <summary>窗口矩形覆盖最大胶囊宽 + 展开面板（560×420）+ 阴影边距，四边停靠均不裁切圆角。</summary>
    private void PositionOnEdge()
    {
        SyncExpandedWindowBounds();
        if (IsLoaded && !_expanded && _open.AtRest && _bodyW.AtRest && _bodyH.AtRest && !_dragging)
        {
            _bodyRect = ComputeBodyRect(_bodyW.Value, _bodyH.Value);
            SyncCompactWindowBounds();
        }
    }

    /// <summary>单次原子 SetWindowPos 更新窗口位置与尺寸，并同步记录按当前监视器 DpiScale 换算的精确边界（规避多显示器异构 DPI 下 WPF Left/Top 虚拟偏移失真）。</summary>
    private void SetWindowBoundsDip(double left, double top, double width, double height)
    {
        IntPtr hwnd = new System.Windows.Interop.WindowInteropHelper(this).Handle;
        double scale = DpiScale;
        if (hwnd != IntPtr.Zero && scale > 0.1)
        {
            int px = (int)Math.Round(left * scale);
            int py = (int)Math.Round(top * scale);
            int pw = Math.Max(1, (int)Math.Round(width * scale));
            int ph = Math.Max(1, (int)Math.Round(height * scale));
            _winLeftDip = px / scale;
            _winTopDip = py / scale;
            _winWidthDip = pw / scale;
            _winHeightDip = ph / scale;
            if (SetWindowPos(hwnd, IntPtr.Zero, px, py, pw, ph, SWP_NOZORDER | SWP_NOACTIVATE))
                return;
        }
        _winLeftDip = left;
        _winTopDip = top;
        _winWidthDip = width;
        _winHeightDip = height;
        Width = width;
        Height = height;
        Left = left;
        Top = top;
    }

    private void SyncExpandedWindowBounds()
    {
        if (_dockMoving) return;
        var expandRect = ComputeBodyRect(ExpandW, ExpandH);
        GetScreenSizeDip(out double sw, out _, out double ox, out _);
        double maxW, maxH, newLeft, newTop;
        if (_settings.Edge == "free")
        {
            var collapsedSize = CurrentCollapsedSize();
            var collapsedRect = ComputeBodyRect(collapsedSize.Width, collapsedSize.Height);
            Rect unionRect = Rect.Union(collapsedRect, expandRect);
            if (_bodyRect.Width > 0 && _bodyRect.Height > 0)
                unionRect = Rect.Union(unionRect, _bodyRect);
            // 自由悬浮展开/收起（尤其下半屏向上展开）预留弹簧过冲余量，动画静止后回收到标准 WindowMargin
            double overshootX = (!_open.AtRest || !_bodyW.AtRest) ? 20 : 0;
            double overshootY = (!_open.AtRest || !_bodyH.AtRest) ? 20 : 0;
            _expandedBoundsHasOvershoot = overshootX > 0 || overshootY > 0;
            double padX = WindowMargin + overshootX;
            double padY = WindowMargin + overshootY;
            maxW = Math.Max(RequiredExpandedWidth(), Math.Ceiling(unionRect.Width) + padX * 2);
            maxH = Math.Ceiling(unionRect.Height) + padY * 2;
            newLeft = unionRect.X + unionRect.Width / 2.0 - maxW / 2.0;
            newTop = unionRect.Y + unionRect.Height / 2.0 - maxH / 2.0;
        }
        else
        {
            _expandedBoundsHasOvershoot = false;
            maxW = RequiredExpandedWidth();
            maxH = ExpandH + WindowMargin * 2;
            double cy = expandRect.Y + expandRect.Height / 2;
            newTop = cy - maxH / 2;
            newLeft = _settings.Edge switch
            {
                "left" => ox - WindowMargin,
                "right" => ox + sw + WindowMargin - maxW,
                _ => expandRect.X + expandRect.Width / 2 - maxW / 2,
            };
        }

        SetWindowBoundsDip(newLeft, newTop, maxW, maxH);
        _windowExpandedBounds = true;
        if (_bodyRect.Width > 0 && _bodyRect.Height > 0)
            islandCanvas.BodyRect = RenderKit.SafeRect(_bodyRect.X - _winLeftDip, _bodyRect.Y - _winTopDip, _bodyRect.Width, _bodyRect.Height);

        if (_expandedPanel is { } ep)
        {
            ep.HorizontalAlignment = HorizontalAlignment.Left;
            ep.VerticalAlignment = VerticalAlignment.Top;
            ep.Margin = new Thickness(
                expandRect.X - _winLeftDip + (ExpandW - ep.Width) / 2,
                expandRect.Y - _winTopDip + (ExpandH - ep.Height) / 2,
                0, 0);
        }
    }

    /// <summary>
    /// 收起静止态将 AllowsTransparency 分层窗口紧凑包裹当前胶囊本体（带刘海耳翼/悬停长大/阴影安全边距）：
    /// pet 视图下像素面积由 1120×500 降至 ~206×116（缩减 95%），combo 视图缩减 ~86%，
    /// 显著降低 wpfgfx 合成线程 CPU 与 DWM 重定向位图内存占用。
    /// </summary>
    private void SyncCompactWindowBounds(bool includeTargetOvershoot = false)
    {
        if (_dockMoving) return;
        if (_bodyRect.Width <= 0 || _bodyRect.Height <= 0) return;
        double maxW = Math.Max(ExpandW, MaxCollapsedW) + WindowMargin * 2;
        double maxH = ExpandH + WindowMargin * 2;

        Rect box = _bodyRect;
        double extraX = CompactPadX;
        double extraY = CompactPadY;
        if (includeTargetOvershoot)
        {
            var targetRect = ComputeBodyRect(Math.Max(1, _bodyW.Target), Math.Max(1, _bodyH.Target));
            box = Rect.Union(box, targetRect);
            extraX += 14;
            extraY += 6;
        }

        // 收起态宠物情绪气泡仅在激活时临时扩展净空，空闲严格 0 占位
        bool showBubble = Visibility == Visibility.Visible && islandCanvas.ShouldShowPetBubble;
        double bubbleW = showBubble ? islandCanvas.MeasurePetBubbleWidth() + 16 : 0;
        double bubbleTopExtra = showBubble && _settings.Edge == "bottom" ? IslandCanvas.PetBubbleClearanceH : 0;
        double bubbleBotExtra = showBubble && _settings.Edge != "bottom" ? IslandCanvas.PetBubbleClearanceH : 0;

        double w = Math.Min(maxW, Math.Max(Math.Ceiling(box.Width) + extraX * 2, Math.Ceiling(bubbleW)));
        double h = Math.Min(maxH, Math.Ceiling(box.Height) + extraY * 2 + bubbleTopExtra + bubbleBotExtra);
        double newLeft = box.X + box.Width / 2 - w / 2;
        double newTop = box.Y - extraY - bubbleTopExtra;

        if (!_windowExpandedBounds && !includeTargetOvershoot && !showBubble
            && Math.Abs(w - _winWidthDip) <= 16 && Math.Abs(h - _winHeightDip) <= 16
            && Math.Abs(newLeft - _winLeftDip) <= 12 && Math.Abs(newTop - _winTopDip) <= 12)
            return;
        if (!_windowExpandedBounds && !includeTargetOvershoot && showBubble
            && Math.Abs(w - _winWidthDip) <= 4 && Math.Abs(h - _winHeightDip) <= 4
            && Math.Abs(newLeft - _winLeftDip) <= 4 && Math.Abs(newTop - _winTopDip) <= 4)
            return;

        SetWindowBoundsDip(newLeft, newTop, w, h);
        _windowExpandedBounds = false;
        islandCanvas.BodyRect = RenderKit.SafeRect(_bodyRect.X - _winLeftDip, _bodyRect.Y - _winTopDip, _bodyRect.Width, _bodyRect.Height);
    }

    // ---------- 多屏物理矩形持久化 ----------
    private void SaveTargetMonitorBounds(IntPtr hMon)
    {
        if (hMon == IntPtr.Zero)
        {
            _settings.TargetScreenBounds = "";
            return;
        }
        try
        {
            var mi = new MONITORINFO { cbSize = (uint)System.Runtime.InteropServices.Marshal.SizeOf<MONITORINFO>() };
            if (GetMonitorInfo(hMon, ref mi))
            {
                int w = mi.rcMonitor.Right - mi.rcMonitor.Left;
                int h = mi.rcMonitor.Bottom - mi.rcMonitor.Top;
                if (w > 0 && h > 0)
                {
                    _settings.TargetScreenBounds = string.Create(
                        System.Globalization.CultureInfo.InvariantCulture,
                        $"{mi.rcMonitor.Left},{mi.rcMonitor.Top},{w},{h}");
                    return;
                }
            }
        }
        catch { }
    }

    private void RestoreTargetMonitorFromSettings()
    {
        string raw = _settings.TargetScreenBounds;
        if (string.IsNullOrWhiteSpace(raw))
        {
            _targetMonitor = IntPtr.Zero;
            return;
        }
        string[] parts = raw.Split(',');
        if (parts.Length != 4
            || !int.TryParse(parts[0].Trim(), System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out int left)
            || !int.TryParse(parts[1].Trim(), System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out int top)
            || !int.TryParse(parts[2].Trim(), System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out int width)
            || !int.TryParse(parts[3].Trim(), System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out int height)
            || width <= 0 || height <= 0)
        {
            _targetMonitor = IntPtr.Zero;
            return;
        }
        try
        {
            var center = new POINT { X = left + width / 2, Y = top + height / 2 };
            IntPtr mon = MonitorFromPoint(center, MONITOR_DEFAULTTONEAREST);
            if (mon != IntPtr.Zero)
            {
                var mi = new MONITORINFO { cbSize = (uint)System.Runtime.InteropServices.Marshal.SizeOf<MONITORINFO>() };
                if (GetMonitorInfo(mon, ref mi)
                    && mi.rcMonitor.Left == left
                    && mi.rcMonitor.Top == top
                    && (mi.rcMonitor.Right - mi.rcMonitor.Left) == width
                    && (mi.rcMonitor.Bottom - mi.rcMonitor.Top) == height)
                {
                    _targetMonitor = mon;
                    _dpiScale = 0;
                    _screenDip = null;
                    return;
                }
            }
        }
        catch { }
        // 目标显示器已拔出或分辨率变化：回退当前主屏
        _targetMonitor = IntPtr.Zero;
        _dpiScale = 0;
        _screenDip = null;
    }

    // ---------- 鼠标 ----------
    private void OnExpandedHeaderDragStarted()
    {
        if (!_expanded || _settings.PositionLocked) return;
        if (!GetCursorPos(out _dragStartPhys)) return;
        _dockMoveCandidate = true;
        _dockMoving = false;
        _expandedDockDrag = true;
        _rightClickMenuPending = false;
        if (!islandCanvas.CaptureMouse())
        {
            _dockMoveCandidate = false;
            _expandedDockDrag = false;
            return;
        }
        _dragging = true;
        _pointerLeftSince = DateTime.MinValue;
    }

    private void OnMouseLeftDown(object sender, MouseButtonEventArgs e)
    {
        // 展开态不拦截左键做胶囊拖拽/压扁，避免展开过渡或面板边缘点击被吃掉
        if (_expanded) return;
        if (e.ClickCount == 2)
        {
            _lockedClosed = !_lockedClosed;
            if (_lockedClosed) SetExpanded(false);
            return;
        }
        GetCursorPos(out _dragStartPhys);
        bool altHeld = (Keyboard.Modifiers & ModifierKeys.Alt) != 0;
        _petAltDetachCandidate = altHeld && islandCanvas.CompactView == "pet" && !_settings.PetDetached;
        // 未锁定位置时，收起态左键直拖（移动 >= 4 DIP 进入整条拖动，按下期间自动抑制悬停展开）
        // 按住 Alt 拖出宠物时不触发整条胶囊拖动，避免手势冲突
        _dockMoveCandidate = !_settings.PositionLocked && !_petAltDetachCandidate;
        _dockMoving = false;
        _expandedDockDrag = false;
        _rightClickMenuPending = false;
        _petHoverDetector.Reset();
        if (islandCanvas.CompactView == "pet")
            islandCanvas.Pet.Spread = 3.2;
        _squash.To(_dockMoveCandidate ? 1.0 : 0.82, 300, 0.6);
        WakeAnimation();
        // 捕获必须落在绑定 MouseMove/MouseUp 的 islandCanvas 上：若绑在父 Window 上，
        // 松开鼠标时事件直达 Window 而绕过 islandCanvas，导致点击/右键菜单/拖拽松手全部失效。
        if (!islandCanvas.CaptureMouse()) return;
        _dragging = true;
    }

    private bool TryStartDockMove()
    {
        if (!_dockMoveCandidate || _settings.PositionLocked) return false;
        if (_dockMoving) return true;
        if (!GetCursorPos(out var curPhys)) return false;
        double scale = Math.Max(0.1, DpiScale);
        if (!DockDragPolicy.ShouldStart(_dragStartPhys.X / scale, _dragStartPhys.Y / scale, curPhys.X / scale, curPhys.Y / scale))
            return false;

        if (_expandedDockDrag)
        {
            _dockWinGrabOffset = new Point(curPhys.X / scale - _winLeftDip, curPhys.Y / scale - _winTopDip);
            _dockBodyRelInWin = new Point(_bodyRect.X - _winLeftDip, _bodyRect.Y - _winTopDip);
            _dockMoving = true;
            _pointerLeftSince = DateTime.MinValue;
            return true;
        }

        var center = BodyCenter;
        _dockGrabOffset = new Point(curPhys.X / scale - center.X, curPhys.Y / scale - center.Y);
        _dockMoving = true;
        _squash.To(DockDragPolicy.PickupScale, 220, 0.85);
        WakeAnimation();
        return true;
    }

    private void MoveDockToCurrentCursor()
    {
        if (_inDockMovePos) return;
        if (!GetCursorPos(out var curPhys)) return;
        _inDockMovePos = true;
        try
        {
            // 全程在物理像素中定位窗口外框：跨越异构 DPI 屏幕触发 WM_DPICHANGED 时，
            // 新 DpiScale 下胶囊/展开面板依然紧锁光标无瞬移、无窗口内裁切消失。
            double scale = Math.Max(0.1, DpiScale);
            IntPtr hwnd = new System.Windows.Interop.WindowInteropHelper(this).Handle;
            if (_expandedDockDrag)
            {
                double winW = _winWidthDip > 1 ? _winWidthDip : ExpandW + WindowMargin * 2;
                double winH = _winHeightDip > 1 ? _winHeightDip : ExpandH + WindowMargin * 2;
                if (hwnd != IntPtr.Zero)
                {
                    int pw = Math.Max(1, (int)Math.Round(winW * scale));
                    int ph = Math.Max(1, (int)Math.Round(winH * scale));
                    int px = (int)Math.Round(curPhys.X - _dockWinGrabOffset.X * scale);
                    int py = (int)Math.Round(curPhys.Y - _dockWinGrabOffset.Y * scale);
                    SetWindowPos(hwnd, IntPtr.Zero, px, py, pw, ph, SWP_NOZORDER | SWP_NOACTIVATE);
                    scale = Math.Max(0.1, DpiScale);
                    _winLeftDip = px / scale;
                    _winTopDip = py / scale;
                    _winWidthDip = pw / scale;
                    _winHeightDip = ph / scale;
                }
                double ebw = _bodyRect.Width > 0 ? _bodyRect.Width : ExpandW;
                double ebh = _bodyRect.Height > 0 ? _bodyRect.Height : ExpandH;
                _bodyRect = RenderKit.SafeRect(_winLeftDip + _dockBodyRelInWin.X, _winTopDip + _dockBodyRelInWin.Y, ebw, ebh);
                islandCanvas.BodyRect = RenderKit.SafeRect(_dockBodyRelInWin.X, _dockBodyRelInWin.Y, ebw, ebh);
                _pointerLeftSince = DateTime.MinValue;
                return;
            }

            double centerPhysX = curPhys.X - _dockGrabOffset.X * scale;
            double centerPhysY = curPhys.Y - _dockGrabOffset.Y * scale;
            double cWinW = _winWidthDip > 1 ? _winWidthDip : Math.Ceiling(_bodyRect.Width) + CompactPadX * 2;
            double cWinH = _winHeightDip > 1 ? _winHeightDip : Math.Ceiling(_bodyRect.Height) + CompactPadY * 2;

            if (hwnd != IntPtr.Zero)
            {
                int pw = Math.Max(1, (int)Math.Round(cWinW * scale));
                int ph = Math.Max(1, (int)Math.Round(cWinH * scale));
                int px = (int)Math.Round(centerPhysX - pw / 2.0);
                int py = (int)Math.Round(centerPhysY - ph / 2.0);
                SetWindowPos(hwnd, IntPtr.Zero, px, py, pw, ph, SWP_NOZORDER | SWP_NOACTIVATE);
                // SetWindowPos 跨屏可能同步触发了 WM_DPICHANGED 刷新 _dpiScale，重新读取最新缩放换算本地 DIP
                scale = Math.Max(0.1, DpiScale);
                _winLeftDip = px / scale;
                _winTopDip = py / scale;
                _winWidthDip = pw / scale;
                _winHeightDip = ph / scale;
            }

            double bw = _bodyRect.Width > 0 ? _bodyRect.Width : _bodyW.Value;
            double bh = _bodyRect.Height > 0 ? _bodyRect.Height : _bodyH.Value;
            _bodyRect = RenderKit.SafeRect(centerPhysX / scale - bw / 2.0, centerPhysY / scale - bh / 2.0, bw, bh);
            islandCanvas.BodyRect = RenderKit.SafeRect(_bodyRect.X - _winLeftDip, _bodyRect.Y - _winTopDip, bw, bh);

            UpdateTaskbarDropPreview(new Point(curPhys.X / scale, curPhys.Y / scale), scale, bw, bh);
        }
        finally
        {
            _inDockMovePos = false;
        }
    }

    private void UpdateTaskbarDropPreview(Point cursorDip, double scale, double bw, double bh)
    {
        if (!_settings.TaskbarDockEnabled)
        {
            HideTaskbarDropPreview();
            return;
        }
        string? side = Services.TaskbarDockService.HitTestSide(cursorDip, scale, out var gaps, force: true);
        if (side is null || !gaps.HasTaskbar)
        {
            HideTaskbarDropPreview();
            return;
        }
        var gap = side == "left" ? gaps.LeftGap : gaps.RightGap;
        var work = _screenDip?.Work ?? new Rect(0, 0, SystemParameters.PrimaryScreenWidth, gaps.TaskbarRect.Top);
        var slot = Island.Core.Monitoring.WindowPolicy.ComputeTaskbarSlot(
            side, bw, bh,
            gap.IsEmpty ? 0 : gap.Left,
            gap.IsEmpty ? 0 : gap.Right,
            gaps.TaskbarRect.Top, gaps.TaskbarRect.Height,
            work.Left, work.Right, work.Bottom);

        if (_taskbarPreviewWin is null)
        {
            _taskbarPreviewWin = new Window
            {
                WindowStyle = WindowStyle.None,
                AllowsTransparency = true,
                Background = null,
                Topmost = true,
                ShowInTaskbar = false,
                ShowActivated = false,
                IsHitTestVisible = false,
                ResizeMode = ResizeMode.NoResize,
                WindowStartupLocation = WindowStartupLocation.Manual,
                Left = slot.Left,
                Top = slot.Top,
                Width = bw,
                Height = bh,
                Content = new System.Windows.Controls.Border
                {
                    CornerRadius = new CornerRadius(14),
                    BorderThickness = new Thickness(1.5),
                    Background = RenderKit.Faint(_palette.Accent, slot.DockedInTaskbar ? 0.24 : 0.14),
                    BorderBrush = RenderKit.Faint(_palette.Accent, 0.85),
                },
            };
            _taskbarPreviewWin.SourceInitialized += (_, _) =>
            {
                IntPtr ph = new System.Windows.Interop.WindowInteropHelper(_taskbarPreviewWin).Handle;
                if (ph == IntPtr.Zero) return;
                long ex = GetWindowLongPtr(ph, GWL_EXSTYLE).ToInt64()
                    | WS_EX_LAYERED | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE | WS_EX_TRANSPARENT;
                SetWindowLongPtr(ph, GWL_EXSTYLE, new IntPtr(ex));
                if (_settings.HideInScreenshots)
                {
                    try { SetWindowDisplayAffinity(ph, WDA_EXCLUDEFROMCAPTURE); } catch { }
                }
            };
        }
        if (_taskbarPreviewWin.Content is System.Windows.Controls.Border border)
        {
            bool? prevDocked = border.Tag as bool?;
            if (prevDocked != slot.DockedInTaskbar)
            {
                border.Tag = slot.DockedInTaskbar;
                var tint = slot.DockedInTaskbar ? _palette.Accent : _palette.Warning;
                border.Background = RenderKit.Faint(tint, slot.DockedInTaskbar ? 0.24 : 0.16);
                border.BorderBrush = RenderKit.Faint(tint, 0.88);
            }
            double r = Math.Min(16, bh / 2);
            if (Math.Abs(border.CornerRadius.TopLeft - r) > 0.5)
                border.CornerRadius = new CornerRadius(r);
        }
        if (!_taskbarPreviewWin.IsVisible)
        {
            _taskbarPreviewWin.Show();
            IntPtr ph = new System.Windows.Interop.WindowInteropHelper(_taskbarPreviewWin).Handle;
            if (ph != IntPtr.Zero)
            {
                try { SetWindowDisplayAffinity(ph, _settings.HideInScreenshots ? WDA_EXCLUDEFROMCAPTURE : WDA_NONE); } catch { }
            }
        }
        IntPtr prevHwnd = new System.Windows.Interop.WindowInteropHelper(_taskbarPreviewWin).Handle;
        if (prevHwnd != IntPtr.Zero && scale > 0.1)
        {
            int px = (int)Math.Round(slot.Left * scale);
            int py = (int)Math.Round(slot.Top * scale);
            int pw = Math.Max(1, (int)Math.Round(bw * scale));
            int ph = Math.Max(1, (int)Math.Round(bh * scale));
            SetWindowPos(prevHwnd, IntPtr.Zero, px, py, pw, ph, SWP_NOZORDER | SWP_NOACTIVATE);
        }
        else
        {
            _taskbarPreviewWin.Left = slot.Left;
            _taskbarPreviewWin.Top = slot.Top;
            _taskbarPreviewWin.Width = bw;
            _taskbarPreviewWin.Height = bh;
        }
    }

    private void HideTaskbarDropPreview()
    {
        if (_taskbarPreviewWin is { IsVisible: true }) _taskbarPreviewWin.Hide();
    }

    private void ResetMouseGesture()
    {
        _dragging = false;
        _dockMoveCandidate = false;
        _dockMoving = false;
        _expandedDockDrag = false;
        _petAltDetachCandidate = false;
        _rightClickMenuPending = false;
        _dockGrabOffset = default;
        _dockWinGrabOffset = default;
        _dockBodyRelInWin = default;
        HideTaskbarDropPreview();
        if (islandCanvas.IsMouseCaptured) islandCanvas.ReleaseMouseCapture();
    }

    private void CompleteDockMove()
    {
        if (!_dockMoving) { ResetMouseGesture(); return; }
        bool wasExpandedDrag = _expandedDockDrag;
        // 按松手时刻光标的物理坐标选定目标显示器（而非窗口面积过半所在的旧屏幕），确保跨屏刚过边线松手即可准确停靠新屏幕。
        if (!GetCursorPos(out var curPhys)) { CancelDockMove(); return; }
        _targetMonitor = MonitorFromPoint(curPhys, MONITOR_DEFAULTTONEAREST);
        _dpiScale = 0;
        _screenDip = null;
        GetScreenSizeDip(out double sw, out double sh, out double ox, out double oy);
        double scale = Math.Max(0.1, DpiScale);
        var pointerDip = new Point(curPhys.X / scale, curPhys.Y / scale);
        var work = _screenDip?.Work ?? new Rect(ox, oy, sw, sh);

        if (wasExpandedDrag)
        {
            var compact = CurrentCollapsedSize();
            double expandedLeft = pointerDip.X - _dockWinGrabOffset.X + _dockBodyRelInWin.X;
            double expandedTop = pointerDip.Y - _dockWinGrabOffset.Y + _dockBodyRelInWin.Y;
            var placement = DockDragPolicy.ResolveExpandedDropPlacement(
                expandedLeft, expandedTop, ExpandW, ExpandH,
                compact.Width, compact.Height,
                work.Left, work.Top, work.Width, work.Height);
            _settings.Edge = placement.Edge;
            _settings.PosAlongEdge = placement.PosAlongEdge;
            _settings.FreePosX = placement.FreePosX;
            _settings.FreePosY = placement.FreePosY;
            _settings.TaskbarDocked = false;
            SaveTargetMonitorBounds(_targetMonitor);
            islandCanvas.Edge = _settings.Edge;
            _settings.RequestSave();
            ResetMouseGesture();
            _pointerLeftSince = DateTime.MinValue;
            _squash.To(1, 240, 0.6);
            _neckStretch.To(0);
            _bodyRect = ComputeBodyRect(_bodyW.Value, _bodyH.Value);
            SyncExpandedWindowBounds();
            islandCanvas.InvalidateVisual();
            return;
        }

        Services.TaskbarGaps tbGaps = default;
        string? tbSide = _settings.TaskbarDockEnabled
            ? Services.TaskbarDockService.HitTestSide(pointerDip, scale, out tbGaps, force: true)
            : null;
        bool dockedInTaskbar = false;
        if (tbSide is not null && tbGaps.HasTaskbar)
        {
            double bw = _bodyW.Target > 1 ? _bodyW.Target : _bodyRect.Width;
            double bh = _bodyH.Target > 1 ? _bodyH.Target : _bodyRect.Height;
            var gap = tbSide == "left" ? tbGaps.LeftGap : tbGaps.RightGap;
            var tbWork = _screenDip?.Work ?? new Rect(ox, oy, sw, tbGaps.TaskbarRect.Top - oy);
            var slot = Island.Core.Monitoring.WindowPolicy.ComputeTaskbarSlot(
                tbSide, bw, bh,
                gap.IsEmpty ? 0 : gap.Left,
                gap.IsEmpty ? 0 : gap.Right,
                tbGaps.TaskbarRect.Top, tbGaps.TaskbarRect.Height,
                tbWork.Left, tbWork.Right, tbWork.Bottom);
            if (slot.DockedInTaskbar)
            {
                _settings.Edge = "bottom";
                _settings.TaskbarDocked = true;
                _settings.TaskbarSide = tbSide;
                // 同步沿边比例到空隙中心，确保悬停展开面板就在任务栏胶囊正上方而不是跳回屏幕正中
                _settings.PosAlongEdge = Easing.Clamp(((slot.Left + bw / 2.0) - ox) / Math.Max(1.0, sw), 0.05, 0.95);
                dockedInTaskbar = true;
            }
        }
        if (!dockedInTaskbar)
        {
            double bw = _bodyW.Target > 1 ? _bodyW.Target : _bodyRect.Width;
            double bh = _bodyH.Target > 1 ? _bodyH.Target : _bodyRect.Height;
            var placement = DockDragPolicy.ResolveDropPlacement(
                pointerDip.X - _dockGrabOffset.X, pointerDip.Y - _dockGrabOffset.Y,
                bw, bh,
                work.Left, work.Top, work.Width, work.Height);
            _settings.Edge = placement.Edge;
            _settings.PosAlongEdge = placement.PosAlongEdge;
            _settings.FreePosX = placement.FreePosX;
            _settings.FreePosY = placement.FreePosY;
            _settings.TaskbarDocked = false;
        }
        SaveTargetMonitorBounds(_targetMonitor);
        islandCanvas.Edge = _settings.Edge;
        if (_settings.Edge == "free" && _indicatorMode) SetIndicator(false);
        _settings.RequestSave();
        ResetMouseGesture();
        _squash.To(1, 240, 0.6);
        _neckStretch.To(0);
        if (!_expanded) AnimateToCollapsedSize();
        _bodyRect = ComputeBodyRect(_bodyW.Value, _bodyH.Value);
        PositionOnEdge();
        islandCanvas.InvalidateVisual();
    }

    private void CancelDockMove()
    {
        bool restore = _dockMoving;
        ResetMouseGesture();
        _pointerLeftSince = DateTime.MinValue;
        _squash.To(1, 240, 0.6);
        _neckStretch.To(0);
        if (restore)
        {
            _bodyRect = ComputeBodyRect(_bodyW.Value, _bodyH.Value);
            PositionOnEdge();
            islandCanvas.InvalidateVisual();
        }
    }

    /// <summary>
    /// 鼠标捕获被系统夺走（Esc / Alt-Tab / 弹右键菜单）：还原未完成的位置，避免岛体永久压扁。
    /// </summary>
    private void OnLostMouseCapture(object? sender, MouseEventArgs e)
    {
        islandCanvas.Pet.Spread = 0;
        if (_dockMoving) { CancelDockMove(); return; }
        if (!_dragging && !_dockMoveCandidate) return;
        ResetMouseGesture();
        _squash.To(1, 240, 0.6);
        WakeAnimation();
    }

    private void OnMouseLeftUp(object sender, MouseButtonEventArgs e)
    {
        islandCanvas.Pet.Spread = 0;
        if (_dockMoving) { CompleteDockMove(); return; }
        var releasePt = e.GetPosition(islandCanvas);
        double dragDistDip = 0;
        if (GetCursorPos(out var upPhys))
        {
            double scale = Math.Max(0.1, DpiScale);
            dragDistDip = DockDragPolicy.Distance(
                _dragStartPhys.X / scale, _dragStartPhys.Y / scale,
                upPhys.X / scale, upPhys.Y / scale);
        }
        bool validClick = dragDistDip < 4.0 && islandCanvas.BodyRect.Contains(releasePt);
        if (_dragging || _dockMoveCandidate)
        {
            bool wasTimerDone = !_expanded && islandCanvas.Activity is { Kind: "timer_done" } tdAct && DateTime.Now < tdAct.Until;
            bool clickOpen = !_expanded && !_expandedDockDrag && validClick
                && _settings.ExpandMode == "never"
                && (Keyboard.Modifiers & ModifierKeys.Alt) == 0;
            ResetMouseGesture();
            _squash.To(1, 240, 0.6);
            WakeAnimation();
            if (wasTimerDone)
            {
                if (islandCanvas.TimerAckRect.Contains(releasePt))
                {
                    AcknowledgeCountdown();
                    return;
                }
                if (islandCanvas.TimerRestartRect.Contains(releasePt))
                {
                    RestartCountdownLast();
                    return;
                }
            }
            if (clickOpen)
            {
                if (islandCanvas.CompactView == "pet")
                    TriggerPetAction(PetActionKind.Poke);
                SetExpanded(true);
                _keepOpenUntilHover = true;
                return;
            }
        }
        if (!_expanded && validClick)
        {
            if (islandCanvas.CompactView == "pet")
                TriggerPetAction(PetActionKind.Poke);
            else
                islandCanvas.Pet.React("surprise");
        }
    }

    private void OnMouseMove(object sender, MouseEventArgs e)
    {
        // 收起态小形象悬停轻抚（不占左键、零冲突拖拽与单击展开）
        if (!_dragging && !_dockMoving && !_dockMoveCandidate && !_expanded && !_indicatorMode
            && islandCanvas.CompactView == "pet"
            && !(islandCanvas.Activity is { } actMv && DateTime.Now < actMv.Until))
        {
            var pt = e.GetPosition(islandCanvas);
            if (islandCanvas.BodyRect.Contains(pt))
            {
                if (_petHoverDetector.RecordMove(pt.X, pt.Y, _frameClock.Elapsed.TotalSeconds))
                    TriggerPetAction(PetActionKind.PetStroke);
            }
            else
            {
                _petHoverDetector.Reset();
            }
            return;
        }
        if (!_dragging) return;
        if (_expandedDockDrag && e.LeftButton != MouseButtonState.Pressed)
        {
            if (_dockMoving) CompleteDockMove();
            else ResetMouseGesture();
            return;
        }
        if (_petAltDetachCandidate)
        {
            if (GetCursorPos(out var altCurPhys))
            {
                double altScale = Math.Max(0.1, DpiScale);
                double altDist = DockDragPolicy.Distance(
                    _dragStartPhys.X / altScale, _dragStartPhys.Y / altScale,
                    altCurPhys.X / altScale, altCurPhys.Y / altScale);
                bool altNow = (Keyboard.Modifiers & ModifierKeys.Alt) != 0;
                if (DesktopPetPolicy.ShouldDetachFromCollapsed(altNow, islandCanvas.CompactView == "pet", altDist))
                {
                    ResetMouseGesture();
                    islandCanvas.Pet.Spread = 0;
                    _squash.To(1, 240, 0.6);
                    _neckStretch.To(0);
                    DetachPetWithDrag();
                }
            }
            return;
        }
        if (TryStartDockMove())
        {
            MoveDockToCurrentCursor();
            return;
        }
        if (_dockMoveCandidate || _expandedDockDrag) return;

        // 普通左键保留原液态拉伸；整条移动由右键或 Alt+左键触发。
        if (!GetCursorPos(out var curPhys)) return;
        double scale = Math.Max(0.1, DpiScale);
        double dist = DockDragPolicy.Distance(_dragStartPhys.X / scale, _dragStartPhys.Y / scale, curPhys.X / scale, curPhys.Y / scale);
        _neckStretch.To(Easing.Clamp(dist / 80.0, 0, 1), 200, 0.9);
        if (_neckStretch.Value > 0.95 && _drip.Value <= 0.01)
        {
            _drip.Snap(9);
            _drip.To(0, 180, 0.7);
        }
    }

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key is Key.LeftCtrl or Key.RightCtrl && _expanded && _expandedPanel is { CurrentPageIndex: ExpandedPanel.MonitorPageIndex } epDown)
            epDown.Monitor.InvalidateVisual();
        if (e.Key == Key.Escape && (_dockMoving || _dockMoveCandidate || _petAltDetachCandidate))
        {
            islandCanvas.Pet.Spread = 0;
            CancelDockMove();
            e.Handled = true;
            return;
        }
        if (!_expanded) return;
        if (e.Key == Key.Escape)
        {
            if (_expandedPanel is { CurrentPageIndex: ExpandedPanel.MonitorPageIndex } epEsc
                && epEsc.Monitor.ExitAnyDetail())
            {
                e.Handled = true;
                return;
            }
            SetExpanded(false);
            e.Handled = true;
            return;
        }
        // 展开态支持数字键 1–6 直达对应页签（不在输入框中时）
        if (Keyboard.Modifiers == ModifierKeys.None && e.OriginalSource is not System.Windows.Controls.Primitives.TextBoxBase)
        {
            int idx = e.Key switch
            {
                Key.D1 => 0,
                Key.D2 => 1,
                Key.D3 => 2,
                Key.D4 => 3,
                Key.D5 => 4,
                Key.D6 => 5,
                _ => -1,
            };
            if (idx >= 0)
            {
                var epKey = EnsureExpandedPanel();
                if (idx == ExpandedPanel.MonitorPageIndex && _selectedPageIndex == ExpandedPanel.MonitorPageIndex)
                    epKey.Monitor.ExitAnyDetail();
                epKey.SelectPage(idx);
                _selectedPageIndex = idx;
                _settings.LastPage = PageNameFromIndex(idx);
                _settings.RequestSave();
                e.Handled = true;
            }
        }
    }

    private void OnPreviewKeyUp(object sender, KeyEventArgs e)
    {
        if (e.Key is Key.LeftCtrl or Key.RightCtrl && _expanded && _expandedPanel is { CurrentPageIndex: ExpandedPanel.MonitorPageIndex } epUp)
            epUp.Monitor.InvalidateVisual();
    }

    private void OnPreviewMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.XButton1 && _expanded
            && _expandedPanel is { CurrentPageIndex: ExpandedPanel.MonitorPageIndex } ep
            && ep.Monitor.ExitAnyDetail())
        {
            e.Handled = true;
        }
    }

    private void OnFilesDrop(object sender, DragEventArgs e)
    {
        if (e.Data.GetDataPresent(DataFormats.FileDrop))
        {
            string[] files = (string[])e.Data.GetData(DataFormats.FileDrop)!;
            Services.FileTrayService.Add(files);
            if (_expandedPanel?.DataContext is PanelData pd) pd.ForceRefreshShelf();
            _squash.Snap(0.88); _squash.To(1, 260, 0.7);
        }
    }

    private void OnMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (_expanded) return;
        StepCompactView(e.Delta > 0 ? -1 : 1);
    }

    private void OnMouseMiddleDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Middle || _expanded) return;
        StepCompactView(1);
        e.Handled = true;
    }

    private void StepCompactView(int delta)
    {
        string[] views = { "combo", "clock", "media", "dash", "ai", "pet", "monitor", "devices", "clipboard", "window" };
        int i = Array.IndexOf(views, islandCanvas.CompactView);
        if (i < 0) i = 0;
        for (int step = 0; step < views.Length; step++)
        {
            i = (i + delta + views.Length) % views.Length;
            if (!_settings.PetDetached || views[i] != "pet") break;
        }
        _userCompactView = views[i];
        if (!string.Equals(_userCompactView, "pet", StringComparison.OrdinalIgnoreCase))
            _lastNonPetCompactView = _userCompactView;
        if (_userCompactView != "pet" && _settings.PetHoverOnly)
        {
            _settings.PetHoverOnly = false;
            SyncPointerTrackState();
        }
        _settings.CompactView = _userCompactView;
        _settings.CompactViewPinned = !_settings.AutoCycleViews;
        _settings.RequestSave();
        islandCanvas.ResetCompactMeasure();
        islandCanvas.CompactView = ResolveEffectiveCompactView(views[i]);
        if (_snapshot is not null) islandCanvas.Snapshot = _snapshot;
        AnimateToCollapsedSize(bounceSquash: true);
        StartPetCycle();
    }

    private void OpenContextMenu()
    {
        if (ContextMenu is null) return;
        ContextMenu.PlacementTarget = this;
        ContextMenu.Placement = System.Windows.Controls.Primitives.PlacementMode.MousePoint;
        ContextMenu.IsOpen = true;
    }

    private void OnMouseRightDown(object sender, MouseButtonEventArgs e)
    {
        if (_expanded)
        {
            OpenContextMenu();
            e.Handled = true;
            return;
        }
        if (_settings.PositionLocked)
        {
            _dockMoveCandidate = false;
            _dockMoving = false;
            _rightClickMenuPending = true;
            e.Handled = true;
            return;
        }
        GetCursorPos(out _dragStartPhys);
        _dockMoveCandidate = true;
        _dockMoving = false;
        _expandedDockDrag = false;
        _rightClickMenuPending = true;
        if (!islandCanvas.CaptureMouse()) { _dockMoveCandidate = false; _rightClickMenuPending = false; return; }
        _dragging = true;
        e.Handled = true;
    }

    private void OnMouseRightUp(object sender, MouseButtonEventArgs e)
    {
        if (_dockMoving) CompleteDockMove();
        else
        {
            // 右键单击（或位置锁定时）打开原菜单；仅未锁定且达到 4 DIP 才进入移动。
            bool openMenu = (_dockMoveCandidate || _rightClickMenuPending) && ContextMenu is not null;
            ResetMouseGesture();
            if (openMenu) OpenContextMenu();
        }
        e.Handled = true;
    }

    /// <summary>打开设置中心或执行重置时解除双击长关与三击专注半透明临时态，防止用户误触后无法恢复悬停展开。</summary>
    public void ResetTransientLockStates()
    {
        if (_focusFade)
        {
            _focusFade = false;
            Opacity = 1.0;
        }
        if (_settings.ExpandMode != "never" && _lockedClosed)
        {
            _lockedClosed = false;
            SyncPointerTrackState();
        }
    }

    // ---------- 供 App/托盘调用 ----------
    public void ToggleExpand()
    {
        bool willExpand = !_expanded;
        if (willExpand)
        {
            _lockedClosed = false;
            SetExpanded(true);
            _keepOpenUntilHover = true;
        }
        else
        {
            _keepOpenUntilHover = false;
            SetExpanded(false);
        }
    }
    public void ApplyThemeExternal() => ApplyTheme();
    public void RepositionExternal()
    {
        islandCanvas.Edge = _settings.Edge;
        if (_settings.Edge == "free" && _indicatorMode) SetIndicator(false);
        if (!_expanded) AnimateToCollapsedSize();
        _bodyRect = ComputeBodyRect(_bodyW.Value, _bodyH.Value);
        PositionOnEdge();
        islandCanvas.InvalidateVisual();
    }

    /// <summary>锁定或解锁胶囊与展开面板拖动位置，并立即落盘。</summary>
    public void SetPositionLocked(bool locked)
    {
        if (locked && (_dockMoving || _dockMoveCandidate))
            CancelDockMove();
        if (_settings.PositionLocked == locked) return;
        _settings.PositionLocked = locked;
        _settings.RequestSave();
    }

    /// <summary>重置灵动岛位置回主屏顶部正中（清空多屏记忆与任务栏吸附，解除位置锁定）。</summary>
    public void ResetPositionToTopCenter()
    {
        if (_dockMoving || _dockMoveCandidate)
            CancelDockMove();
        _settings.PositionLocked = false;
        _settings.Edge = "top";
        _settings.PosAlongEdge = 0.5;
        _settings.FreePosX = 0.5;
        _settings.FreePosY = 0.08;
        _settings.TaskbarDocked = false;
        _settings.TargetScreenBounds = "";
        _targetMonitor = IntPtr.Zero;
        _dpiScale = 0;
        _screenDip = null;
        islandCanvas.Edge = "top";
        _settings.Save();
        if (!_expanded)
        {
            var s = CurrentCollapsedSize();
            _lastAutoW = s.Width;
            _bodyW.Snap(s.Width);
            _bodyH.Snap(s.Height);
        }
        IntPtr primaryMon = MonitorFromPoint(new POINT { X = 0, Y = 0 }, MONITOR_DEFAULTTONEAREST);
        if (primaryMon != IntPtr.Zero)
            _targetMonitor = primaryMon;
        _dpiScale = 0;
        _screenDip = null;
        _bodyRect = ComputeBodyRect(_bodyW.Value, _bodyH.Value);
        PositionOnEdge();
        _targetMonitor = IntPtr.Zero;
        islandCanvas.InvalidateVisual();
    }
    public void ApplyItemFiltersExternal() => ApplyItemFilters();
    public string GetHardwareSummary() => _thermal.GetHardwareSummary();
    public void RefreshShelfExternal()
    {
        if (_expandedPanel?.DataContext is PanelData pd) pd.ForceRefreshShelf();
        islandCanvas.InvalidateVisual();
    }
    public void SetPetAutoCycle(bool on)
    {
        _settings.PetAutoCycle = on;
        // 开启「小形象 ⇄ 信息胶囊 自动轮换」时，自动关闭互斥的「长期小形象」，避免开关冲突导致永远不轮换
        if (on && _settings.PetHoverOnly)
        {
            _settings.PetHoverOnly = false;
            SyncPointerTrackState();
        }
        if (on && islandCanvas.CompactView is not ("pet" or "combo"))
        {
            _userCompactView = "combo";
            _settings.CompactView = "combo";
            islandCanvas.ResetCompactMeasure();
            islandCanvas.CompactView = "combo";
            if (_snapshot is not null) islandCanvas.Snapshot = _snapshot;
            if (!_expanded) AnimateToCollapsedSize();
        }
        else if (!on && !_settings.PetHoverOnly)
        {
            string targetView = ResolveEffectiveCompactView(_userCompactView);
            if (islandCanvas.CompactView != targetView)
            {
                islandCanvas.ResetCompactMeasure();
                islandCanvas.CompactView = targetView;
                if (!_expanded) AnimateToCollapsedSize();
            }
        }
        StartPetCycle();
    }

    public void SetPetHoverOnly(bool on)
    {
        _settings.PetHoverOnly = on;
        if (on)
        {
            // 开启「长期小形象」与「自动轮换」互斥：同步关闭自动轮换，避免界面显示互相矛盾
            _settings.PetAutoCycle = false;
            _cycleTimer.Stop();
            _lockedClosed = false;
            if (_expanded && _settings.ExpandMode == "always")
            {
                _settings.ExpandMode = "hover";
                SetExpanded(false);
            }
            string targetView = ResolveEffectiveCompactView("pet");
            if (islandCanvas.CompactView != targetView)
            {
                islandCanvas.ResetCompactMeasure();
                islandCanvas.CompactView = targetView;
                if (!_expanded) AnimateToCollapsedSize();
            }
        }
        else
        {
            string targetView = ResolveEffectiveCompactView(_userCompactView);
            if (islandCanvas.CompactView != targetView)
            {
                islandCanvas.ResetCompactMeasure();
                islandCanvas.CompactView = targetView;
                if (!_expanded) AnimateToCollapsedSize();
            }
            StartPetCycle();
        }
        SyncPointerTrackState();
    }

    public void SetPetPhaseSeconds(int seconds)
    {
        _settings.PetPhaseSeconds = Math.Clamp(seconds, 3, 300);
        StartPetCycle();
    }

    public void SetInfoPhaseSeconds(int seconds)
    {
        _settings.InfoPhaseSeconds = Math.Clamp(seconds, 3, 300);
        StartPetCycle();
    }

    /// <summary>切换天气城市（菜单入口）：作废缓存立即重拉。</summary>
    public void SetWeatherCity(string city)
    {
        _settings.City = city;
        _settings.Save();
        _weather.Settings = _settings;
        _weather.Invalidate();
        _weatherPrimed = true;
        islandCanvas.Weather = _weather.Get();
    }

    private static bool HasAnyTempItem(HashSet<string>? items)
        => items is null
           || items.Contains("cputemp")
           || items.Contains("gputemp")
           || items.Contains("ssdtemp")
           || items.Contains("temp");

    // combo 信息胶囊的默认显示项：时间 + 读数表盘(C/M/G 环) + CPU/GPU 温度 + 硬盘占用 + 网速。
    // 环组已经画了 CPU/内存/GPU 的占用率，所以 cpu/gpu/mem 三个纯数字项默认不勾——需要"数字不要环"时再单独开。
    internal static readonly string[] ComboDefaultItems =
        ["clock", "dials", "disk", "cputemp", "gputemp", "ssdtemp", "battery", "net"];

    /// <summary>
    /// 解析 combo 显示项。
    /// 空 = 默认组合；旧版本遗留值里带 "rings"（从来不是有效键的老写法）也按默认组合处理，
    /// 这样升级后用户立刻能看到新增的温度/硬盘读数，而不是"设置没变所以什么都没加"。
    /// </summary>
    private static HashSet<string> ParseComboItems(string? items)
    {
        if (string.IsNullOrWhiteSpace(items)) return new(ComboDefaultItems);
        // "none" = 一个都不显示（哨兵，与 ParseItems 一致）
        if (items.Trim().Equals("none", StringComparison.OrdinalIgnoreCase)) return new HashSet<string>();
        var set = new HashSet<string>(items.Split(',', StringSplitOptions.RemoveEmptyEntries)
            .Select(s => s.Trim()).Where(s => s.Length > 0));
        if (set.Count == 0) return new(ComboDefaultItems);
        if (set.Contains("rings")) return new(ComboDefaultItems);
        return set;
    }

    /// <summary>把 Settings.DashItems 注入自绘控件（空 = 全部显示）。</summary>
    private void ApplyDashItems()
    {
        islandCanvas.DashItems = ParseItems(_settings.DashItems);
        islandCanvas.InvalidateVisual();
    }

    /// <summary>解析显示项集合：空 = 全部；"none" = 一个都不显示。</summary>
    /// <remarks>
    /// "none" 是哨兵：用户把显示项**全部取消勾选**时必须能表达"什么都不显示"。
    /// 以前"取消最后一个"会存成空串，而空串被约定为"全部" ⇒ 取消全部反而变成全部显示（已修）。
    /// </remarks>
    private static HashSet<string>? ParseItems(string? items)
    {
        if (string.IsNullOrWhiteSpace(items)) return null;          // 空 = 全部
        if (items.Trim().Equals("none", StringComparison.OrdinalIgnoreCase))
            return new HashSet<string>();                          // 一个都不显示
        return new HashSet<string>(items.Split(',', StringSplitOptions.RemoveEmptyEntries));
    }

    /// <summary>三处显示项过滤统一注入（dash / combo / 监控页）。</summary>
    private void ApplyItemFilters()
    {
        ApplyDashItems();
        // 旧值里带 "rings"（从来不是有效键）→ 升到新默认组合，并把这个结果落盘（只做一次）
        if (_settings.ComboItems.Contains("rings"))
        {
            _settings.ComboItems = string.Join(',', ComboDefaultItems);
            _settings.Save();
        }
        islandCanvas.ComboItems = ParseComboItems(_settings.ComboItems);
        islandCanvas.ResetCompactMeasure();
        _lastAutoW = -1;
        islandCanvas.InvalidateVisual();
        if (_expandedPanel is { } ep)
        {
            ep.Monitor.Items = ParseItems(_settings.MonitorItems);
            ep.Monitor.InvalidateVisual();
        }
    }

    /// <summary>打开 dash 显示项设置（勾选 + 实时预览）。</summary>
    public void ShowDashSettings()
    {
        var preview = new IslandCanvas
        {
            CompactView = "dash", Palette = _palette, IsHitTestVisible = false,
            Width = 660, Height = 69,
            BodyRect = new Rect(0, 0, 660, 69),
        };
        preview.LayoutTransform = new ScaleTransform(0.78, 0.78);
        OpenModuleSettings(
            "仪表盘显示项",
            new ModuleSettingsWindow.Module[]
            {
                new("cores", "核心柱"), new("cputemp", "CPU 温度"), new("gputemp", "GPU 温度"),
                new("mem", "内存"), new("gpu", "GPU 使用率"), new("disk", "硬盘活动"),
                new("ssd", "SSD 温度"), new("battery", "电池"), new("net", "网速 ↓↑"),
            },
            preview,
            () => _settings.DashItems,
            v => { _settings.DashItems = v; _settings.Save(); },
            h => preview.DashItems = h);
    }

    /// <summary>打开 combo 信息胶囊显示项设置。</summary>
    public void ShowComboSettings()
    {
        var preview = new IslandCanvas
        {
            CompactView = "combo", Palette = _palette, IsHitTestVisible = false,
            Width = 820, Height = 44,
            BodyRect = new Rect(0, 0, 820, 44),
        };
        // 显示项变多，预览按比例缩一点才塞得进设置窗口
        preview.LayoutTransform = new ScaleTransform(0.62, 0.62);
        OpenModuleSettings(
            "信息胶囊显示项",
            new ModuleSettingsWindow.Module[]
            {
                new("clock", "时间"), new("dials", "资源占用(C/M/G)"), new("disk", "硬盘占用"),
                new("cputemp", "CPU 温度"), new("gputemp", "GPU 温度"), new("ssdtemp", "硬盘温度"),
                new("battery", "电池状态"), new("net", "网速"),
            },
            preview,
            () => _settings.ComboItems,
            v => { _settings.ComboItems = v; _settings.Save(); },
            h => preview.ComboItems = h);
    }

    /// <summary>打开监控页显示项设置。</summary>
    public void ShowMonitorSettings()
    {
        var preview = new MonitorPage { Palette = _palette, Width = 500, Height = 320 };
        preview.LayoutTransform = new ScaleTransform(0.9, 0.9);
        OpenModuleSettings(
            "监控页显示项",
            new ModuleSettingsWindow.Module[]
            {
                new("cpu", "CPU 行"), new("cores", "核心柱"), new("mem", "内存行"),
                new("gpu", "GPU 行"), new("disk", "硬盘行"), new("net", "网速行"),
                new("power", "功耗/主板行"), new("topproc", "进程榜"),
            },
            preview,
            () => _settings.MonitorItems,
            v => { _settings.MonitorItems = v; _settings.Save(); },
            h => preview.Items = h);
    }

    private void OpenModuleSettings(
        string title, ModuleSettingsWindow.Module[] modules, FrameworkElement preview,
        Func<string?> getItems, Action<string> saveItems, Action<HashSet<string>?> applyFilter)
    {
        var win = new ModuleSettingsWindow(
            title, modules, _palette, preview,
            () => (_snapshot, _thermal.Current),
            getItems, saveItems, applyFilter, ApplyItemFilters);
        win.ShowDialog();
    }

    public string CurrentCompactView => _userCompactView;

    /// <summary>切换收起态刘海融合造型（对齐 macOS 版收起态装饰）。</summary>
    public void SetDecorNotch(bool on)
    {
        _settings.DecorNotch = on;
        _settings.RequestSave();
        islandCanvas.DecorNotch = on;
        if (!_expanded) AnimateToCollapsedSize();
        islandCanvas.InvalidateVisual();
    }

    /// <summary>切换环内字母标识 C/M/G/D 与矢量图标（对齐 macOS 版收起态装饰）。</summary>
    public void SetDecorLetters(bool on)
    {
        _settings.DecorLetters = on;
        _settings.RequestSave();
        islandCanvas.DecorLetters = on;
        islandCanvas.InvalidateVisual();
    }

    /// <summary>切换液态玻璃反光质感档位（soft / subtle / crystal / off）。</summary>
    public void SetGlassReflection(string mode)
    {
        string norm = LiquidGlassStyle.Normalize(mode);
        _settings.GlassReflection = norm;
        _settings.RequestSave();
        islandCanvas.GlassReflection = norm;
        if (_expandedPanel is { } ep)
            UpdatePanelResources(ep);
        islandCanvas.InvalidateVisual();
    }

    /// <summary>切换信息胶囊数字主角样式与经典同级样式（对齐 macOS 版胶囊样式）。</summary>
    public void SetComboNumericHero(bool on)
    {
        _settings.ComboNumericHero = on;
        _settings.RequestSave();
        islandCanvas.ComboNumericHero = on;
        if (!_expanded) AnimateToCollapsedSize();
        islandCanvas.InvalidateVisual();
    }

    /// <summary>切收起视图（菜单入口），带挤压回弹反馈。</summary>
    public void SetCompactView(string view)
    {
        _userCompactView = view;
        if (!string.Equals(view, "pet", StringComparison.OrdinalIgnoreCase))
            _lastNonPetCompactView = view;
        if (view != "pet" && _settings.PetHoverOnly)
        {
            _settings.PetHoverOnly = false;
            SyncPointerTrackState();
        }
        islandCanvas.ResetCompactMeasure();
        islandCanvas.CompactView = ResolveEffectiveCompactView(view);
        if (_snapshot is not null) islandCanvas.Snapshot = _snapshot;
        _settings.CompactView = view;
        _settings.CompactViewPinned = !_settings.PetAutoCycle;
        _settings.RequestSave();
        if (!_expanded) AnimateToCollapsedSize(bounceSquash: true);
        StartPetCycle();
    }

    private void OnMonitorPetDetachedToggled(bool on) => SetPetDetached(on, showWelcomeFeedback: !on);

    private string ResolveEffectiveCompactView(string requestedView)
        => DesktopPetPolicy.ResolveEffectiveCompactView(requestedView, _lastNonPetCompactView, _settings.PetDetached);

    private DockRect GetCapsuleScreenRectPhys()
    {
        if (Visibility != Visibility.Visible || _bodyRect.Width <= 0 || _bodyRect.Height <= 0)
            return default;
        double scale = Math.Max(0.1, DpiScale);
        return new DockRect(
            _bodyRect.X * scale,
            _bodyRect.Y * scale,
            _bodyRect.Width * scale,
            _bodyRect.Height * scale);
    }

    private DesktopPetWindow EnsureDesktopPetWindow()
    {
        if (_desktopPetWindow is { } existing) return existing;
        var win = new DesktopPetWindow(GetCapsuleScreenRectPhys);
        win.PetActionRequested += TriggerPetAction;
        win.DockBackRequested += () => SetPetDetached(false, showWelcomeFeedback: true);
        win.OpenCompanionRequested += OpenPetCompanionView;
        win.SizeSelected += SetDesktopPetSize;
        win.StrollToggled += SetDesktopPetStroll;
        win.AlwaysOnTopToggled += SetDesktopPetAlwaysOnTop;
        win.StyleSelected += SetPetStyle;
        win.ColorSelected += SetPetColor;
        win.AccessorySelected += SetPetAccessory;
        win.PlacementCommitted += (nx, ny, bounds) =>
        {
            _settings.DesktopPetPosX = nx;
            _settings.DesktopPetPosY = ny;
            _settings.DesktopPetScreenBounds = bounds;
            _settings.RequestSave();
        };
        var snap = _petEngine.GetSnapshot(_settings.PetBubbleEnabled, _settings.PetAccessory);
        win.Configure(
            _palette,
            snap,
            _settings.PetStyle,
            _settings.PetColor,
            _settings.PetAccessory,
            _settings.PetBubbleEnabled,
            _settings.DesktopPetSize,
            _settings.DesktopPetStroll,
            _settings.DesktopPetAlwaysOnTop,
            _settings.HideInScreenshots,
            _settings.DesktopPetPosX,
            _settings.DesktopPetPosY,
            _settings.DesktopPetScreenBounds);
        _desktopPetWindow = win;
        return win;
    }

    private void CloseDesktopPetWindow()
    {
        if (_desktopPetWindow is not { } win) return;
        _desktopPetWindow = null;
        try { win.Close(); } catch { }
    }

    /// <summary>切换桌面独立悬浮宠物（true=拖出到桌面悬浮并切回信息胶囊；false=收回灵动岛并恢复原视图/轮换）。</summary>
    public void SetPetDetached(bool detached, bool showWelcomeFeedback = false)
    {
        bool wasOpen = _desktopPetWindow is not null;
        _settings.PetDetached = detached;
        _settings.RequestSave();

        if (detached)
        {
            _cycleTimer.Stop();
            string effective = ResolveEffectiveCompactView(islandCanvas.CompactView);
            if (!string.Equals(islandCanvas.CompactView, effective, StringComparison.Ordinal))
            {
                islandCanvas.ResetCompactMeasure();
                islandCanvas.CompactView = effective;
                if (_snapshot is not null) islandCanvas.Snapshot = _snapshot;
                if (!_expanded) AnimateToCollapsedSize(bounceSquash: true);
            }
            var win = EnsureDesktopPetWindow();
            win.SetHiddenByFullscreen(_lastHiddenForFullscreen);
            if (!wasOpen || (!win.IsVisible && !_lastHiddenForFullscreen))
                win.ShowAtRestoredPosition();
        }
        else
        {
            CloseDesktopPetWindow();
            bool shouldRestorePet = _settings.PetHoverOnly
                || string.Equals(_userCompactView, "pet", StringComparison.OrdinalIgnoreCase);
            if (shouldRestorePet && !string.Equals(islandCanvas.CompactView, "pet", StringComparison.Ordinal))
            {
                islandCanvas.ResetCompactMeasure();
                islandCanvas.CompactView = "pet";
                if (_snapshot is not null) islandCanvas.Snapshot = _snapshot;
                if (!_expanded) AnimateToCollapsedSize(bounceSquash: true);
            }
            StartPetCycle();
            if (showWelcomeFeedback || wasOpen)
            {
                islandCanvas.Pet.React("celebrate");
                string welcome = I18n.T("欢迎回来 ♥");
                ShowLiveActivity(new ActivityView
                {
                    Kind = "pet_welcome",
                    BadgeGlyph = "♥",
                    Label = welcome,
                    CustomTint = _palette.Accent,
                    RequiredWidth = islandCanvas.MeasureActivityWidth(welcome, "", 160),
                    Until = DateTime.Now.AddSeconds(2.0),
                });
                WakeAnimation();
            }
        }

        if (_expandedPanel is { } ep)
        {
            ep.Monitor.PetDetached = detached;
            if (_expanded && ep.CurrentPageIndex == ExpandedPanel.MonitorPageIndex && ep.Monitor.IsPetViewOpen)
                ep.Monitor.InvalidateVisual();
        }
    }

    private void DetachPetWithDrag()
    {
        _settings.PetDetached = true;
        _settings.RequestSave();
        _cycleTimer.Stop();

        string effective = ResolveEffectiveCompactView(islandCanvas.CompactView);
        if (!string.Equals(islandCanvas.CompactView, effective, StringComparison.Ordinal))
        {
            islandCanvas.ResetCompactMeasure();
            islandCanvas.CompactView = effective;
            if (_snapshot is not null) islandCanvas.Snapshot = _snapshot;
            if (!_expanded) AnimateToCollapsedSize(bounceSquash: true);
        }
        if (_expandedPanel is { } ep)
            ep.Monitor.PetDetached = true;
        if (_expanded)
            SetExpanded(false);

        var win = EnsureDesktopPetWindow();
        win.BeginExternalDrag();
    }

    /// <summary>切换桌面悬浮宠物尺寸（small / medium / large）。</summary>
    public void SetDesktopPetSize(string size)
    {
        string norm = DesktopPetPolicy.NormalizeSize(size);
        _settings.DesktopPetSize = norm;
        _settings.RequestSave();
        _desktopPetWindow?.UpdateSize(norm);
    }

    /// <summary>开关桌面悬浮宠物「偶尔散步」。</summary>
    public void SetDesktopPetStroll(bool enabled)
    {
        _settings.DesktopPetStroll = enabled;
        _settings.RequestSave();
        _desktopPetWindow?.UpdateStroll(enabled);
    }

    /// <summary>开关桌面悬浮宠物「始终置顶」。</summary>
    public void SetDesktopPetAlwaysOnTop(bool alwaysOnTop)
    {
        _settings.DesktopPetAlwaysOnTop = alwaysOnTop;
        _settings.RequestSave();
        _desktopPetWindow?.UpdateAlwaysOnTop(alwaysOnTop);
    }

    /// <summary>切小形象款式（菜单入口）：classic / mono / cat / robot / pixel / alien / ghost / frog。</summary>
    public void SetPetStyle(string style)
    {
        _settings.PetStyle = style;
        _settings.Save();
        islandCanvas.Pet.Style = style;
        islandCanvas.Pet.React("surprise");   // 换款式给个小反应作反馈
        _desktopPetWindow?.UpdateStyle(style);
        if (_expandedPanel is { } ep)
        {
            ep.Monitor.PetStyle = style;
            if (_expanded && ep.CurrentPageIndex == ExpandedPanel.MonitorPageIndex && ep.Monitor.IsPetViewOpen)
                ep.Monitor.InvalidateVisual();
        }
        WakeAnimation();
        islandCanvas.InvalidateVisual();
    }

    /// <summary>切小形象配色：vivid（多彩默认）/ accent / sakura / ice / mint / amber / violet / coral / white。</summary>
    public void SetPetColor(string color)
    {
        _settings.PetColor = color;
        _settings.RequestSave();
        islandCanvas.Pet.ColorTheme = color;
        islandCanvas.Pet.React("surprise");
        _desktopPetWindow?.UpdateColor(color);
        if (_expandedPanel is { } ep)
        {
            ep.Monitor.PetColor = color;
            if (_expanded && ep.CurrentPageIndex == ExpandedPanel.MonitorPageIndex && ep.Monitor.IsPetViewOpen)
                ep.Monitor.InvalidateVisual();
        }
        WakeAnimation();
        islandCanvas.InvalidateVisual();
    }

    /// <summary>切小形象矢量配饰（auto / none / sprout / bow / headphones / sunglasses / crown / halo）。</summary>
    public void SetPetAccessory(string accessory)
    {
        string normalized = Settings.PetAccessoryValues.Contains(accessory) ? accessory : "auto";
        _settings.PetAccessory = normalized;
        _settings.RequestSave();
        if (_expandedPanel is { } ep)
            ep.Monitor.ConfiguredPetAccessory = normalized;
        SyncPetCompanionUi(_petEngine.GetSnapshot(_settings.PetBubbleEnabled, normalized), invalidate: true);
    }

    /// <summary>开关收起态 1.5 秒情绪轻语气泡。</summary>
    public void SetPetBubbleEnabled(bool enabled)
    {
        _settings.PetBubbleEnabled = enabled;
        _settings.RequestSave();
        islandCanvas.PetBubbleEnabled = enabled;
        SyncPetCompanionUi(_petEngine.GetSnapshot(enabled, _settings.PetAccessory), invalidate: true);
    }

    /// <summary>开关小形象系统情境联动（听歌 / 倒计时 / 电量 / 负载）。</summary>
    public void SetPetContextReactEnabled(bool enabled)
    {
        _settings.PetContextReactEnabled = enabled;
        _settings.RequestSave();
        UpdatePetCompanionContext(forceRender: true);
        WakeAnimation();
    }

    private void OnPetEngineStateChanged()
    {
        long gen = System.Threading.Interlocked.Increment(ref _petSaveGeneration);
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(1200).ConfigureAwait(false);
                if (System.Threading.Volatile.Read(ref _petSaveGeneration) != gen) return;
                await _petStore.SaveAsync(_petEngine).ConfigureAwait(false);
            }
            catch { }
        });
    }

    private PetContextInput BuildPetContextInput()
    {
        var cd = _countdown.GetSnapshot();
        int? battPct = _snapshot?.BatteryPercent is { } bp ? (int)Math.Round(bp) : null;
        return new PetContextInput(
            CpuTemp: _thermal.Current?.CpuTemp,
            DiskActive: _snapshot?.DiskUsagePercent ?? 0,
            IsMediaPlaying: _media.Current.IsPlaying,
            IsCountdownRunning: cd.IsRunning,
            IsCountdownFinished: cd.IsFinished,
            BatteryPercent: battPct,
            IsBatteryCharging: _snapshot?.BatteryCharging ?? false,
            HourOfDay: DateTime.Now.Hour);
    }

    private void UpdatePetCompanionContext(bool forceRender = false)
    {
        var input = BuildPetContextInput();
        var snap = _petEngine.UpdateContext(input, _settings.PetContextReactEnabled, _settings.PetBubbleEnabled, _settings.PetAccessory);
        SyncPetCompanionUi(snap, invalidate: forceRender || (!_expanded && islandCanvas.CompactView == "pet"));
    }

    private void TriggerPetAction(PetActionKind kind)
    {
        _petEngine.TriggerAction(kind);
        bool contextOnlyKind = kind is PetActionKind.CountdownDone or PetActionKind.ClipboardCopy or PetActionKind.ImeSwitch or PetActionKind.BatteryPlugged;
        if (!contextOnlyKind || _settings.PetContextReactEnabled)
        {
            string reactKind = kind switch
            {
                PetActionKind.PetStroke => "purr",
                PetActionKind.Feed => "feed",
                PetActionKind.Play => "play",
                PetActionKind.CountdownDone => "celebrate",
                _ => "surprise",
            };
            islandCanvas.Pet.React(reactKind);
            _desktopPetWindow?.React(reactKind);
        }
        SyncPetCompanionUi(_petEngine.GetSnapshot(_settings.PetBubbleEnabled, _settings.PetAccessory), invalidate: true);
        WakeAnimation();
    }

    private void SyncPetCompanionUi(PetStateSnapshot snap, bool invalidate)
    {
        islandCanvas.PetBubbleEnabled = _settings.PetBubbleEnabled;
        islandCanvas.PetState = snap;
        bool bubbleNow = Visibility == Visibility.Visible && islandCanvas.ShouldShowPetBubble;
        if (bubbleNow != _lastPetBubbleVisible)
        {
            _lastPetBubbleVisible = bubbleNow;
            if (!_expanded && !_dockMoving && IsLoaded)
                SyncCompactWindowBounds();
            invalidate = true;
        }
        if (_expandedPanel is { } ep)
        {
            ep.Monitor.PetState = snap;
            ep.Monitor.ConfiguredPetAccessory = _settings.PetAccessory;
            if (_expanded && ep.CurrentPageIndex == ExpandedPanel.MonitorPageIndex && ep.Monitor.IsPetViewOpen)
                ep.Monitor.InvalidateVisual();
        }
        if (invalidate && !_expanded && islandCanvas.CompactView == "pet")
            islandCanvas.InvalidateVisual();
        _desktopPetWindow?.UpdateSnapshot(
            snap, _settings.PetAccessory, _settings.PetBubbleEnabled,
            _thermal.Current?.CpuTemp, _snapshot?.DiskUsagePercent ?? 0);
    }

    /// <summary>穿透设置来自面板内开关（那种情况由面板自己负责收起）。</summary>
    private bool _clickThroughFromPanel;

    /// <summary>
    /// 鼠标穿透模式：WS_EX_TRANSPARENT 动态切换。
    /// 面板里的开关回写也会走到这里，所以这里不能一开就收起面板 ——
    /// 那会让"穿透模式"开出来就没法用（鼠标已穿透，用户也点不到开关）。
    /// 面板内的收起由用户点开关触发（见 ExpandedPanel.OnClickThroughToggle）；
    /// 设置中心等外部入口开穿透时，这里代收一次（鼠标已穿透，面板留着也没法交互）。
    /// </summary>
    public void SetClickThrough(bool on)
    {
        _settings.ClickThrough = on;
        _settings.Save();
        IntPtr hwnd = new System.Windows.Interop.WindowInteropHelper(this).Handle;
        if (hwnd != IntPtr.Zero)
        {
            IntPtr ex = GetWindowLongPtr(hwnd, GWL_EXSTYLE);
            long style = ex.ToInt64();
            style = on ? style | WS_EX_TRANSPARENT : style & ~WS_EX_TRANSPARENT;
            SetWindowLongPtr(hwnd, GWL_EXSTYLE, new IntPtr(style));
        }
        if (on && !_clickThroughFromPanel) SetExpanded(false);
        SyncPointerTrackState();
    }

    // ---------- 专注模式（L4 三击同款）：三击岛体 → 半透明 + 穿透；再三击恢复 ----------

    private bool _focusFade;
    private readonly System.Collections.Generic.List<DateTime> _clicks = new();

    /// <summary>三击检测（700ms 内三击切换专注模式）。由 PreviewMouseLeftButtonDown 调用。</summary>
    private void TrackTripleClick()
    {
        if (_expanded) return;
        var now = DateTime.Now;
        _clicks.RemoveAll(t => (now - t).TotalMilliseconds > 700);
        _clicks.Add(now);
        if (_clicks.Count >= 3)
        {
            _clicks.Clear();
            // 专注模式只淡出半透明（不穿透明——否则无法再点回来；穿透用设置里的开关）
            _focusFade = !_focusFade;
            Opacity = _focusFade ? 0.35 : 1.0;
        }
    }
}
