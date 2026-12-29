using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using Avalonia.Threading;
using Island.App.Animation;
using Island.App.Themes;
using Island.Core.Monitoring;

namespace Island.Avalonia;

/// <summary>
/// 岛体自绘（Avalonia 版，与 Windows 版 IslandCanvas/MonitorPage 同源）：
/// 收起态 = dash 仪表盘 / clock 时钟；展开态 = ftop 式系统监控页
/// （CPU 表盘行 → 核心柱 → MEM 进度条 → GPU/硬盘行 → 网速行 → 右栏 Top 进程）。
/// </summary>
public sealed partial class IslandCanvas : Control
{
    /// <summary>矩形夹紧：非有限值→0，负宽高→0。
    /// Avalonia 的 Rect 构造器对负宽高直接抛 ArgumentException，
    /// 而渲染链路上任何一处坏值（弹簧值、快照值、窗口尺寸）都会让整窗崩掉。
    /// 与 Windows 端 RenderKit.SafeRect 同款。</summary>
    internal static Rect SafeRect(double x, double y, double w, double h)
        => new(Fin(x), Fin(y), Size(w), Size(h));

    private static double Fin(double v) => double.IsFinite(v) ? v : 0;

    private static double Size(double v) => double.IsFinite(v) ? (v < 0 ? 0 : v) : 0;

    public Rect BodyRect { get; set; }          // 窗口 DIP 坐标
    public Point LookPoint { get; set; }        // 光标相对本体中心（pet 视线）
    public bool PointerNear { get; set; }
    public PetFaceAv Pet { get; } = new();

    // ---- 内容属性：setter 自动标脏（Dirty=true），Frame_Tick 据此决定是否重绘 ----
    // 静止时零重绘是这次性能优化的核心；把标脏收进 setter，新增UI状态不用记得手动调 InvalidateVisual。
    private bool _isExpanded; public bool IsExpanded { get => _isExpanded; set { if (_isExpanded != value) Dirty = true; _isExpanded = value; } }
    private string _view = "clock"; public string View { get => _view; set { if (_view != value) Dirty = true; _view = value; } }   // 默认时间胶囊；dash/clock/pet/combo 可滚轮切换
    private string _page = "monitor"; public string Page { get => _page; set { if (_page != value) Dirty = true; _page = value; } }   // monitor / clips / screens / devices
    private Core.Monitoring.MonitorSnapshot? _snapshot; public Core.Monitoring.MonitorSnapshot? Snapshot { get => _snapshot; set { if (!ReferenceEquals(_snapshot, value)) { Dirty = true; if (value is not null) _history.Push(value); } _snapshot = value; } }

    /// <summary>
    /// 当前要展示的告警浮条（高温 / 低电）。null = 无。
    ///
    /// 【设计取舍】macOS 版没有 Windows 那套 ActivityView（临时撑开胶囊再回弹）的机制。
    /// 这里**不**走视图切换（<c>SetView("alert")</c>）——那会重置 pet⇄combo 轮播计时，
    /// 还可能覆盖用户钉死的视图。改为「叠加层」：在当前视图之上画一个小徽标，
    /// 由独立计时器到期清除，<see cref="View"/> / 轮播 / 宽度弹簧全都不受影响。
    /// </summary>
    private Core.Monitoring.AlertEvent? _alert; public Core.Monitoring.AlertEvent? Alert { get => _alert; set { if (!ReferenceEquals(_alert, value)) Dirty = true; _alert = value; } }

    /// <summary>1.5s Live Activity 瞬态轻提示（输入法 / Caps Lock / AI 额度告警）。null = 无；收起态零常驻占位。</summary>
    private TransientToastEvent? _transientToast;
    public TransientToastEvent? TransientToast
    {
        get => _transientToast;
        set { if (_transientToast != value) { _transientToast = value; Dirty = true; } }
    }

    /// <summary>倒计时 / 番茄钟最新只读快照（Idle 时收起态零占位）。</summary>
    private CountdownSnapshot _countdown;
    public CountdownSnapshot Countdown
    {
        get => _countdown;
        set { if (_countdown != value) { _countdown = value; Dirty = true; } }
    }

    /// <summary>外设低电提醒阈值（百分比 5..50，设备页配色与状态判定与告警同步）。</summary>
    private int _peripheralLowBatteryPercent = 20;
    public int PeripheralLowBatteryPercent
    {
        get => _peripheralLowBatteryPercent;
        set { int v = Math.Clamp(value, 5, 50); if (_peripheralLowBatteryPercent != v) { _peripheralLowBatteryPercent = v; Dirty = true; } }
    }

    /// <summary>可选的多部件 AirPods 读数映射（键为设备名或设备 ID），用于在设备页展示 L/R/盒副标题。</summary>
    private IReadOnlyDictionary<string, AirPodsReading>? _airPodsReadings;
    public IReadOnlyDictionary<string, AirPodsReading>? AirPodsReadings
    {
        get => _airPodsReadings;
        set { _airPodsReadings = value; Dirty = true; }
    }

    /// <summary>宠物伙伴引擎最新不可变状态快照（零堆分配同步到 PetFaceAv 与子视图）。</summary>
    private PetStateSnapshot _petState;
    public PetStateSnapshot PetState
    {
        get => _petState;
        set
        {
            if (_petState == value) return;
            _petState = value;
            Pet.CompanionMood = value.EffectiveMood;
            Pet.EffectiveAccessory = value.EffectiveAccessory;
            Pet.PurrIntensity = value.PurrIntensity;
            Pet.CelebrateIntensity = value.CelebrateIntensity;
            Pet.PeekIntensity = value.PeekIntensity;
            Dirty = true;
        }
    }

    /// <summary>当前用户配置的宠物配饰 ID（用于子视图高亮选中胶囊）。</summary>
    public string ConfiguredPetAccessory { get; set; } = "auto";

    /// <summary>宠物当前是否已拖出到桌面独立悬浮（用于宠物伙伴子视图按钮/徽标联动）。</summary>
    private bool _petDetached;
    public bool PetDetached
    {
        get => _petDetached;
        set { if (_petDetached != value) { _petDetached = value; Dirty = true; } }
    }

    /// <summary>宿主全屏隐藏或遮挡时为 true，严格抑制收起态情绪气泡。</summary>
    public bool PetBubbleSuppressed { get; set; }

    /// <summary>收起态情绪气泡是否允许显示（严格避让全屏隐藏、非 pet 视图、倒计时完成横幅、IME 轻提示与告警徽标）。</summary>
    public bool ShouldShowCollapsedPetBubble =>
        !_isExpanded
        && View == "pet"
        && !PetBubbleSuppressed
        && _petState.Bubble.Active
        && !string.IsNullOrWhiteSpace(_petState.Bubble.Text)
        && !_countdown.IsFinished
        && _transientToast is null
        && _alert is null;

    /// <summary>收起态是否存在下挂浮条（告警 / 输入法轻提示 / 倒计时到期横幅 / 宠物情绪气泡）。</summary>
    public bool HasCollapsedOverlay => !_isExpanded
        && (_alert is not null || _transientToast is not null || _countdown.IsFinished || ShouldShowCollapsedPetBubble);

    /// <summary>收起态下挂浮条额外所需画布高度（无浮条时严格为 0）。</summary>
    public double CollapsedOverlayExtraHeight => _isExpanded
        ? 0
        : (_countdown.IsFinished ? 46 : 0)
          + (_transientToast is not null ? 32 : 0)
          + (_alert is not null ? 30 : 0)
          + (ShouldShowCollapsedPetBubble ? 30 : 0);

    /// <summary>收起态下挂浮条所需的最小画布宽度（防止 pet 等窄胶囊裁掉横幅按钮或情绪气泡）。</summary>
    public double CollapsedOverlayMinWidth => _isExpanded
        ? 0
        : (_countdown.IsFinished ? 340 : (_transientToast is not null ? 240 : (ShouldShowCollapsedPetBubble ? 210 : 0)));

    public event Action<int>? CountdownStartMinutesRequested;
    public event Action? CountdownTogglePauseRequested;
    public event Action? CountdownResetRequested;
    public event Action? CountdownAcknowledgeRequested;
    public event Action? CountdownRestartRequested;
    public event Action<PetActionKind>? PetActionRequested;
    public event Action<string>? PetAccessorySelected;
    public event Action<string>? PetStyleSelected;
    public event Action<string>? PetColorSelected;
    public event Action? PetSubViewChanged;
    /// <summary>点击监控宠物伙伴子视图的「放到桌面 / 收回灵动岛」按钮（true=放到桌面，false=收回灵动岛）。</summary>
    public event Action<bool>? PetDetachToggleRequested;
    /// <summary>在宠物伙伴互动舞台拖出宠物达到分离阈值时触发（参数为当前画布坐标）。</summary>
    public event Action<Point>? DetachPetDragRequested;

    /// <summary>
    /// 历史曲线缓冲（对齐 BrimDeck 监控页的曲线）。纯 UI 侧：每来一个快照追加一个点，
    /// 不碰采样器。固定容量环形缓冲，CPU / GPU / 内存 / 下行 / 上行 / 磁盘读写各一条。
    /// </summary>
    private readonly HistoryBuffer _history = new(capacity: 90);   // 1s 一个点 ≈ 90 秒
    private Island.App.Services.WeatherInfo? _weather; public Island.App.Services.WeatherInfo? Weather { get => _weather; set { Dirty = true; _weather = value; } }
    private IReadOnlyList<SharedClipItem> _clips = Array.Empty<SharedClipItem>();
    /// <summary>
    /// 剪贴板列表。setter 只在**条数变化**时触发 <see cref="ClipsCountChanged"/> ——
    /// 展开面板的高度按条数算（两列，行数 = ceil(条数/2)），条数变了高度必须跟着重算，
    /// 否则新条目会被裁掉、删到最后几条时下方留大片空白。
    /// 在 setter 里联动而不是在 9 个赋值点各调一次：以后谁再赋值都不会漏。
    /// 内容变但条数不变（如相对时间刷新）不触发，避免每 2 秒的无谓重算。
    /// </summary>
    public IReadOnlyList<SharedClipItem> Clips
    {
        get => _clips;
        set
        {
            Dirty = true;
            bool countChanged = _clips.Count != value.Count;
            _clips = value;
            PruneClipThumbs(value);
            if (countChanged) ClipsCountChanged?.Invoke();
            Dirtied?.Invoke();
        }
    }
    /// <summary>剪贴板条数变化（宿主据此重算展开面板高度）。</summary>
    public event Action? ClipsCountChanged;
    private IReadOnlyList<DdcScreen> _screens = Array.Empty<DdcScreen>(); public IReadOnlyList<DdcScreen> Screens { get => _screens; set { Dirty = true; _screens = value; } }
    /// <summary>每屏的跟随/范围/预设状态（来自 LunarSettings）。</summary>
    private IReadOnlyList<LunarSettings.ScreenSetting> _screenSettings = Array.Empty<LunarSettings.ScreenSetting>();
    public IReadOnlyList<LunarSettings.ScreenSetting> ScreenSettings { get => _screenSettings; set { Dirty = true; _screenSettings = value; } }
    private string _autoFollowStatus = ""; public string AutoFollowStatus { get => _autoFollowStatus; set { if (_autoFollowStatus != value) Dirty = true; _autoFollowStatus = value; } }
    private bool _builtinOff; public bool BuiltinOff { get => _builtinOff; set { if (_builtinOff != value) Dirty = true; _builtinOff = value; } }

    /// <summary>脏标记：内容变了需要重绘。Frame_Tick 据此决定是否 InvalidateVisual（静止时零重绘）。</summary>
    public bool Dirty { get; set; } = true;
    /// <summary>有新内容或交互标脏时触发，供宿主即时唤醒低频帧循环。</summary>
    public event Action? Dirtied;
    /// <summary>标脏（替代散落各处的 InvalidateVisual 直调）。</summary>
    public void MarkDirty() { Dirty = true; Dirtied?.Invoke(); }

    /// <summary>释放窗口关闭时持有的全部原生位图资源。</summary>
    public void DisposeResources()
    {
        foreach (var img in _clipThumbs.Values)
        {
            if (img is IDisposable disp) { try { disp.Dispose(); } catch { } }
        }
        _clipThumbs.Clear();
        try { _mediaArtBmp?.Dispose(); } catch { }
        _mediaArtBmp = null;
        _mediaArtBytes = null;
        RenderKit.DisposeBitmaps();
    }

    /// <summary>屏幕页热区（绘制时记录）。键：屏幕Id。</summary>
    public Dictionary<uint, Rect> ScreenBrightnessBars { get; } = new();
    public Dictionary<uint, Rect> ScreenContrastBars { get; } = new();
    public Dictionary<uint, Rect> ScreenVolumeBars { get; } = new();
    public Dictionary<uint, Rect> ScreenFollowToggles { get; } = new();
    public Dictionary<uint, Rect> ScreenPresetSaveButtons { get; } = new();
    public Dictionary<uint, Rect> ScreenPresetRestoreButtons { get; } = new();
    // ---- 设备电量页（对齐 BrimDeck「设备电量」页）：大电量环 + 设备名 + 状态 ----
    /// <summary>设备电量列表（读不到就是空，绝不编造）。</summary>
    public IReadOnlyList<DeviceBattery.Device> Devices { get; set; } = Array.Empty<DeviceBattery.Device>();

    // ---- 应用榜（BrimDeck 监控页右区）：真实应用图标 + CPU/内存切换 ----
    /// <summary>应用榜切到「内存」模式。</summary>
    public bool ProcessListByMemory { get; set; }
    /// <summary>「CPU / 内存」切换按钮热区（点击切换榜单排序依据）。</summary>
    public Rect ProcessSortButton;
    public Rect ProcessCardRect;
    public bool HoverProcessCard { get; set; }
    public bool MonitorPaused { get; set; }
    private readonly ProcessOrderFreezer _procFreezer = new();
    public event Action? ProcessSortToggled;
    /// <summary>二级「网络流量统计」子视图确认清零回调。</summary>
    public event Action? ResetTrafficRequested;
    /// <summary>应用图标缓存（PNG 字节 → 位图）。</summary>
    public AppIconCache? AppIcons { get; set; }

    // ---- 监控页二级下钻：统一子视图模式（主视图 / 网络流量统计 / 月历与倒计时 / 宠物伙伴）----
    public enum MonitorSubView { Main = 0, Traffic = 1, Calendar = 2, Pet = 3 }
    private static readonly Cursor HandCursor = new(StandardCursorType.Hand);
    private static readonly Dictionary<(uint From, uint To), ImmutableLinearGradientBrush> _trafficGradients = new();
    private MonitorSubView _monitorSubView = MonitorSubView.Main;
    public bool IsTrafficDetailOpen => _monitorSubView == MonitorSubView.Traffic;
    public bool IsCalendarSubViewOpen => _monitorSubView == MonitorSubView.Calendar;
    public bool IsPetSubViewOpen => _monitorSubView == MonitorSubView.Pet;
    private int _trafficRange; // 0=今日, 1=7日, 2=30日
    private bool _trafficAppCumulative; // false=实时, true=累计
    private readonly AppTrafficOrderFreezer _appTrafficFreezer = new();
    private DateTime _trafficResetConfirmUntilUtc = DateTime.MinValue;
    private DispatcherTimer? _trafficResetTimer;
    private Rect _trafficEntryPillRect;
    private Rect _trafficFooterRect;
    private bool _hoverTrafficEntry;
    private Rect _trafficBackBtn;
    private readonly Rect[] _trafficRangeBtns = new Rect[3];
    private Rect _trafficResetBtn;
    private Rect _trafficAppSortBtn;
    private Rect _trafficAppCardRect;
    private readonly List<Rect> _trafficDayBarRects = new(30);
    private readonly List<Rect> _trafficAppRowRects = new(10);
    private string? _hoverTrafficBtn;
    private int _hoverTrafficDayIdx = -1;
    private int _hoverTrafficAppIdx = -1;
    private bool _hoverTrafficAppCard;

    // ---- 月历 / 农历 + 倒计时子视图状态与热区 ----
    private int _calYear = DateTime.Today.Year;
    private int _calMonth = DateTime.Today.Month;
    private CalendarMonthGrid? _calGridCache;
    private int _calCacheYear, _calCacheMonth;
    private DateTime _calCacheToday;
    private Rect _calEntryPillRect;
    private bool _hoverCalEntry;
    private Rect _calBackBtn, _calPrevBtn, _calTodayBtn, _calNextBtn;
    private Rect _timerPrimaryBtn, _timerResetBtn, _timerAckBtn, _timerRestartBtn;
    private readonly Rect[] _timerPresetBtns = new Rect[4];
    private string? _hoverCalBtn;

    // ---- 收起态倒计时片段与下挂横幅热区 ----
    private Rect _collapsedCountdownRect;
    private Rect _collapsedBannerRect;
    private Rect _collapsedPetRect;
    private Rect _bannerAckBtn;
    private Rect _bannerRestartBtn;

    // ---- 宠物伙伴子视图状态与热区 ----
    private static readonly string[] PetAccessoryOrder =
        { "auto", "none", "sprout", "bow", "headphones", "sunglasses", "crown", "halo" };
    private readonly HoverPettingDetector _petStageDetector = new();
    private Rect _petEntryPillRect;
    private bool _hoverPetEntry;
    private Rect _petBackBtn;
    private Rect _petDetachBtn;
    private Rect _petStageRect;
    private Point _petStageCenter;
    private Point _petStageLook = new(999, 999);
    private bool _petStageHover;
    private bool _petStagePressing;
    private bool _petStageDragDetached;
    private Point _petStagePressPos;
    private readonly Rect[] _petActionBtns = new Rect[3];
    private readonly Rect[] _petAccBtns = new Rect[8];
    private Rect _petStylePrevBtn, _petStyleNextBtn, _petColorPrevBtn, _petColorNextBtn;
    private string? _hoverPetBtn;

    public Rect CollapsedPetRect => !_isExpanded && View == "pet" ? _collapsedPetRect : default;
    public Point PetSubViewLookPoint => _petStageLook;
    public bool PetStageHover => _petStageHover;
    public bool IsPetStagePressing => _petStagePressing;

    /// <summary>取消监控宠物舞台的在途按压态并复位弹性挤压。</summary>
    public void CancelPetStagePress()
    {
        if (!_petStagePressing && !_petStageDragDetached && Pet.Spread <= 0.01) return;
        _petStagePressing = false;
        _petStageDragDetached = false;
        Pet.Spread = 0;
        MarkDirty();
    }

    /// <summary>每屏"允许重试写入"按钮（写入未确认被暂停后出现）。对齐参考版 allowRetry。</summary>
    public Dictionary<uint, Rect> ScreenRetryButtons { get; } = new();
    /// <summary>每屏「设置与预设」折叠行的热区（点击展开/收起）。</summary>
    public Dictionary<uint, Rect> ScreenSettingsRows { get; } = new();
    /// <summary>每屏亮度范围三档的热区（展开后才有效）。</summary>
    public Dictionary<uint, Rect[]> ScreenRangeOptions { get; } = new();
    /// <summary>每屏 RGB 增益滑条热区（颜色设置）：红 / 绿 / 蓝。</summary>
    public Dictionary<uint, Rect[]> ScreenRgbBars { get; } = new();
    /// <summary>每屏「颜色重置」按钮热区。</summary>
    public Dictionary<uint, Rect> ScreenColorResetButtons { get; } = new();
    /// <summary>「自动色温」开关热区（每屏）。</summary>
    public Dictionary<uint, Rect> ScreenAutoColorToggles { get; } = new();
    /// <summary>色温档位分段按钮热区（每屏）：Boxes 按序，Values 是对应的 VCP 20 预设索引。</summary>
    public Dictionary<uint, (Rect[] Boxes, int[] Values)> ScreenColorTempOptions { get; } = new();
    /// <summary>该屏支持的色温档位（VCP 20 预设索引）。空 = 显示器不支持色温预设。</summary>
    public Dictionary<uint, int[]> ScreenColorTempValues { get; } = new();
    /// <summary>每屏「自动色温」开关状态（true = 交给显示器标准白点，false = 手动 RGB）。</summary>
    public Dictionary<uint, bool> ScreenAutoColorState { get; } = new();
    /// <summary>某屏是否处于「自动色温」状态。</summary>
    public bool IsAutoColorOn(uint id) => ScreenAutoColorState.TryGetValue(id, out var v) && v;
    /// <summary>点击「设置与预设」行。</summary>
    public HashSet<uint> ScreenSettingsOpen { get; } = new();
    /// <summary>点击「设置与预设」行。</summary>
    public event Action<uint>? SettingsRowClicked;
    /// <summary>RGB 增益拖动：屏幕Id, vcp(22/24/26), 百分比。</summary>
    public event Action<uint, int, int>? RgbDragged;
    /// <summary>「颜色重置」：把 RGB 恢复成 100/100/100。</summary>
    public event Action<uint>? ColorResetClicked;
    /// <summary>「自动色温」开关：true = 交给显示器（标准白点），false = 手动调 RGB。</summary>
    public event Action<uint, bool>? AutoColorToggled;
    /// <summary>选择显示器的色温档位（VCP 20 预设索引）。</summary>
    public event Action<uint, int>? ColorTempPresetSelected;
    /// <summary>点击亮度范围档位。屏幕Id, (min,max)。</summary>
    public event Action<uint, int, int>? RangeSelected;
    /// <summary>窗口底部的说明文字（屏幕页专用，对齐参考界面）。</summary>
    public Rect ScreensFooterHint;
    /// <summary>每屏静音开关热区。</summary>
    public Dictionary<uint, Rect> ScreenMuteToggles { get; } = new();
    public Rect BuiltinToggleButton;
    /// <summary>内建屏关闭后的倒计时秒数（守护进程 15s 超时前需确认；null=无需确认）。</summary>
    private int? _builtinOffCountdown; public int? BuiltinOffCountdown { get => _builtinOffCountdown; set { if (_builtinOffCountdown != value) Dirty = true; _builtinOffCountdown = value; } }
    public Rect BuiltinKeepButton;
    public event Action? BuiltinKeepClicked;

    /// <summary>亮度范围三档（与托盘菜单的档位一致）。</summary>
    public static readonly (string name, int min, int max)[] ScreenRangeChoices =
        { ("全范围 0–100", 0, 100), ("护眼 10–90", 10, 90), ("窄范围 20–80", 20, 80) };

    /// <summary>当前 (min,max) 对应哪一档；都不匹配时返回 -1（不选中任何一档）。</summary>
    public static int RangeChoiceIndex(int min, int max)
    {
        for (int i = 0; i < ScreenRangeChoices.Length; i++)
            if (ScreenRangeChoices[i].min == min && ScreenRangeChoices[i].max == max) return i;
        return -1;
    }

    /// <summary>屏幕页交互回调。</summary>
    public event Action<uint, int, int>? SliderDragged;      // 屏幕Id, vcpCode, 百分比
    public event Action<uint>? FollowToggled;
    public event Action<uint, bool>? PresetAction;          // 屏幕Id, save(true)/restore(false)
    public event Action<uint>? RetryRequested;              // 屏幕Id：允许重试写入
    public event Action<uint, bool>? MuteToggled;           // 屏幕Id, 静音
    public event Action? BuiltinToggleClicked;
    private Palette _palette = Palette.Dark; public Palette Palette { get => _palette; set { if (!ReferenceEquals(_palette, value)) Dirty = true; _palette = value; } }

    // ---- 收起态装饰（参考 Vibe Island 刘海岛造型，逐项可开关；所有收起态视图共用）----
    private bool _decorLetters = true; public bool DecorLetters { get => _decorLetters; set { if (_decorLetters != value) Dirty = true; _decorLetters = value; } }
    private bool _decorNotch = true;   public bool DecorNotch   { get => _decorNotch;   set { if (_decorNotch != value) Dirty = true; _decorNotch = value; } }
    private string _edge = "top";      public string Edge       { get => _edge;        set { string v = string.IsNullOrEmpty(value) ? "top" : value; if (_edge != v) Dirty = true; _edge = v; } }
    private string _glassReflection = LiquidGlassStyle.Soft;
    public string GlassReflection
    {
        get => _glassReflection;
        set { string norm = LiquidGlassStyle.Normalize(value); if (_glassReflection != norm) Dirty = true; _glassReflection = norm; }
    }
    private readonly GlassTabRail _macTabRail = new();
    private string _macLastTabPage = "";
    private readonly GlassPress[] _macMediaPress = { new(), new(), new() };

    /// <summary>推进 macOS 展开态液态滑块与播控按压回弹弹簧；返回 true 表示仍在运动需保持高刷帧率。</summary>
    public bool StepGlassAnimations(double dt)
    {
        bool reduced = _glassReflection == LiquidGlassStyle.Off || _palette.SquareCorners;
        bool moving = false;
        if (!_macTabRail.AtRest)
        {
            _macTabRail.Step(dt, reduced);
            moving = moving || !_macTabRail.AtRest;
        }
        for (int i = 0; i < _macMediaPress.Length; i++)
        {
            if (!_macMediaPress[i].AtRest)
            {
                _macMediaPress[i].Step(dt, reduced);
                moving = moving || !_macMediaPress[i].AtRest;
            }
        }
        if (moving) Dirty = true;
        return moving;
    }
    /// <summary>信息胶囊样式：true=数字主角（第五十四轮新版），false=经典版（时间与读数同级）。</summary>
    private bool _comboNumericHero = true; public bool ComboNumericHero { get => _comboNumericHero; set { if (_comboNumericHero != value) Dirty = true; _comboNumericHero = value; } }
    // 注：第五十七轮已移除「左侧彩色状态环」与「右侧彩色柱状指示」，
    // 连带删掉了 DecorExtraW / DecorLeftBandW / DecorRightBandW —— 胶囊不再有左右装饰带。

    // ---- 媒体播放与文件中转（对齐 Windows 版 MediaPage / FileTrayService）----
    private MacMediaSnapshot _media = new();
    public MacMediaSnapshot Media { get => _media; set { if (_media != value) Dirty = true; _media = value; } }
    public double[]? AudioBars { get; set; }
    public double DragOffsetX { get; set; }
    public IReadOnlyList<Island.Core.Monitoring.ResolvedPluginCard>? PluginCards { get; set; }
    private IReadOnlyList<StagedFileItem> _stagedFiles = Array.Empty<StagedFileItem>();
    public IReadOnlyList<StagedFileItem> StagedFiles { get => _stagedFiles; set { Dirty = true; _stagedFiles = value; } }

    public event Action? MediaPrevClicked;
    public event Action? MediaPlayPauseClicked;
    public event Action? MediaNextClicked;
    public event Action<double>? MediaSeekRequested;
    public event Action? SettingsRequested;
    public event Action<string>? FileRevealRequested;
    public event Action<string>? FileRemoveRequested;
    public event Action? FilesClearRequested;

    // 页签热区与媒体/设置按钮热区（绘制时记录，宿主点击命中用）
    private Rect _tabMonitor, _tabQuota, _tabMedia, _tabClips, _tabScreens, _tabDevices;
    private Rect _settingsBtn, _headerClockRect, _headerPluginBadgeRect;
    private Rect _mediaPrevBtn, _mediaPlayBtn, _mediaNextBtn, _mediaSeekRect;
    private readonly List<(string Path, Rect Row, Rect Del)> _fileRows = new();
    private Rect _filesClearBtn;

    /// <summary>判断点是否落在展开态顶栏空白区（可左键直拖整窗，避开页签、设置齿轮、时间与插件徽章）。</summary>
    public bool IsExpandedHeaderBlankArea(Point pt)
    {
        if (!IsExpanded) return false;
        var r = BodyRect;
        if (r.Width < 40 || r.Height < 40) return false;
        if (pt.X < r.X || pt.X > r.Right || pt.Y < r.Y || pt.Y > r.Y + 40) return false;
        if (HitRect(_tabMonitor, pt) || HitRect(_tabQuota, pt) || HitRect(_tabMedia, pt)
            || HitRect(_tabClips, pt) || HitRect(_tabScreens, pt) || HitRect(_tabDevices, pt)
            || HitRect(_settingsBtn, pt) || HitRect(_headerClockRect, pt) || HitRect(_headerPluginBadgeRect, pt))
            return false;
        return true;
    }

    private static bool HitRect(Rect rect, Point pt)
        => rect.Width > 0 && rect.Height > 0 && rect.Contains(pt);

    /// <summary>页签、顶栏时间（直达月历与倒计时）与设置齿轮点击命中；命中返回 true。</summary>
    public bool HandleTabClick(Point pos)
    {
        if (!IsExpanded) return false;
        if (_settingsBtn.Contains(pos))
        {
            SettingsRequested?.Invoke();
            return true;
        }
        if (HitRect(_headerClockRect, pos))
        {
            if (Page == "monitor" && _monitorSubView == MonitorSubView.Calendar)
            {
                ExitMonitorSubView();
                return true;
            }
            string prev = Page;
            Page = "monitor";
            OpenCalendarSubView();
            if (Page != prev) PageChanged?.Invoke(Page);
            return true;
        }
        string before = Page;
        if (_tabMonitor.Contains(pos)) Page = "monitor";
        else if (_tabQuota.Contains(pos)) Page = "quota";
        else if (_tabMedia.Contains(pos)) Page = "media";
        else if (_tabClips.Contains(pos)) Page = "clips";
        else if (_tabScreens.Contains(pos)) Page = "screens";
        else if (_tabDevices.Contains(pos)) Page = "devices";
        else return false;
        if (Page == "monitor" && before == "monitor" && _monitorSubView != MonitorSubView.Main)
            ExitMonitorSubView();
        Dirty = true;   // Page 的 setter 已标脏；这里兜底
        if (Page != before) PageChanged?.Invoke(Page);
        return true;
    }

    public bool IsCollapsedCountdownPoint(Point pos) => !_isExpanded && HitRect(_collapsedCountdownRect, pos);
    public bool IsOverCollapsedBanner(Point pos) => !_isExpanded && HitRect(_collapsedBannerRect, pos);

    /// <summary>处理收起态下挂倒计时到期横幅按钮点击（知道了 / 再来一次）。</summary>
    public bool HandleCollapsedBannerPress(Point pos)
    {
        if (_isExpanded) return false;
        if (HitRect(_bannerAckBtn, pos))
        {
            CountdownAcknowledgeRequested?.Invoke();
            return true;
        }
        if (HitRect(_bannerRestartBtn, pos))
        {
            CountdownRestartRequested?.Invoke();
            return true;
        }
        return HitRect(_collapsedBannerRect, pos);
    }


    /// <summary>展开面板的页切换（监控/剪贴板/屏幕）——宿主据此决定采样需求。</summary>
    public event Action<string>? PageChanged;

    /// <summary>当前拖动中的 VCP 码（0=未拖动）。</summary>
    public int DraggingVcp { get; private set; }
    public uint DraggingScreen { get; private set; }

    // ---- 资源色：每种资源一个固定色，环 / 图标 / 数字三处同色（对齐 BrimDeck）----
    // 这些色**独立于主题**（主题换的是底色和文字色，资源色不变），只在浅色主题下过 Readable() 压对比度。
    private static readonly Color CpuC = Color.FromRgb(0x2E, 0x9B, 0xFF);   // CPU  蓝
    private static readonly Color MemC = Color.FromRgb(0x4F, 0xE3, 0xD7);   // 内存 青
    private static readonly Color GpuC = Color.FromRgb(0xF2, 0x72, 0xA8);   // GPU  粉
    private static readonly Color DiskC = Color.FromRgb(0x5F, 0xD3, 0xA0);  // 硬盘 青绿（BrimDeck 同款；原来是蓝紫，和内存的青分不开）
    private static readonly Color BattC = Color.FromRgb(0x3F, 0xB8, 0xFF);  // 电池 蓝
    private static readonly Color NetC  = Color.FromRgb(0x6F, 0xB8, 0xFF);  // 网络 蓝

    /// <summary>按资源取色（环 / 图标 / 数字共用一个来源）。</summary>
    private enum Res { Cpu, Mem, Gpu, Disk, Batt, Net }
    private static Color ResColor(Res r, Palette pal) => r switch
    {
        Res.Cpu => CpuCFor(pal), Res.Mem => MemCFor(pal), Res.Gpu => GpuCFor(pal),
        Res.Disk => DiskCFor(pal), Res.Batt => ReadableCached(BattC, pal), _ => ReadableCached(NetC, pal),
    };
    private static readonly Color DownC = Color.FromRgb(0x60, 0xC0, 0x78);
    private static readonly Color UpC = Color.FromRgb(0xD8, 0x90, 0x78);
    private static readonly Color PowerC = Color.FromRgb(0xE8, 0xC8, 0x8F);

    /// <summary>对比度自动校正：委托共享 <see cref="ColorMath.Readable"/>。</summary>
    private static Color Readable(Color c, Palette pal, double min = 3.0)
        => RenderKit.Readable(c, pal, min);

    // 对比度校正结果按 (颜色, 主题) 缓存：浅色主题下每次要跑最多 12 次 Pow 循环，时钟视图一帧 3 次、监控页 15 次。
    private static readonly Dictionary<(Color, Palette), Color> _readableCache = new();
    private static Color ReadableCached(Color c, Palette pal)
    {
        var k = (c, pal);
        if (_readableCache.TryGetValue(k, out var r)) return r;
        return _readableCache[k] = Readable(c, pal);
    }
    /// <summary>按当前主题校正后的数值色（结果缓存，不每帧重算）。</summary>
    private static Color CpuCFor(Palette pal) => ReadableCached(CpuC, pal);
    private static Color MemCFor(Palette pal) => ReadableCached(MemC, pal);
    private static Color GpuCFor(Palette pal) => ReadableCached(GpuC, pal);
    private static Color DiskCFor(Palette pal) => ReadableCached(DiskC, pal);

    /// <summary>温度分级：≤60° 绿 / 60°–90° 黄 / ≥90° 红。</summary>
    private static Color TempColor(double? t, Palette pal) => t switch
    {
        null => Color.FromRgb(0x90, 0xA8, 0xF0),
        >= 90 => ReadableCached(ThermalHotC, pal),
        > 60 => ReadableCached(ThermalWarmC, pal),
        _ => ReadableCached(ThermalCoolC, pal),
    };

    // macOS 无 root 读不到温度数值时用 NSProcessInfo.thermalState 档位降级显示。
    private static Color ThermalColor(string state, Palette pal) => state switch
    {
        "正常" => Color.FromRgb(0x60, 0xC0, 0x78),
        "偏高" => Color.FromRgb(0xE8, 0xC8, 0x8F),
        "较高" => pal.Warning,
        "过高" => pal.Up,
        _ => Color.FromRgb(0x90, 0xA8, 0xF0),
    };

    public override void Render(DrawingContext dc)
    {
        var pal = Palette;
        var r = BodyRect;
        if (r.Width < 40 || r.Height < 20) return;

        if (IsExpanded && r.Width > 300)
        {
            DrawExpanded(dc, pal, r);
            return;
        }

        using var dragTx = Math.Abs(DragOffsetX) > 0.2
            ? dc.PushTransform(Matrix.CreateTranslation(DragOffsetX, 0))
            : default(DrawingContext.PushedState?);

        double cy = r.Y + r.Height / 2;
        // 刘海融合造型仅在贴顶停靠（Edge == "top"）时绘制耳翼；自由悬浮或非顶边停靠始终绘制纯圆角胶囊
        if (_decorNotch && _edge == "top" && DrawNotchBody(dc, pal, r, cy))
        {
            // 造型已画好，走装饰带分支
        }
        else
        {
            double corner = pal.SquareCorners ? Math.Min(3, r.Height / 2) : r.Height / 2;
            double glassGain = LiquidGlassStyle.GainOf(_glassReflection, pal.SquareCorners);
            // 胶囊背景保持不透明以保证读数高对比度，边缘与表层叠加 145° 分层液态玻璃折光
            RenderKit.DrawGlassLens(dc, r, corner, pal, pal.Surface, 1.0, pal.Accent, glassGain, rimThickness: 1.05);
        }

        // 第五十七轮：左右装饰带（左状态环 / 右彩柱）已移除，胶囊内容直接占满整个区域。
        // 倒计时按需段：仅在 Running / Paused 时占右侧小段；Idle 严格 0px 零占位。
        double cdSegW = _countdown.IsActive ? MeasureCountdownBadgeWidth() : 0;
        Rect viewRect = cdSegW > 0 && r.Width > cdSegW + 44
            ? SafeRect(r.X, r.Y, r.Width - cdSegW, r.Height)
            : r;

        if (View == "pet")
        {
            _collapsedPetRect = viewRect;
            Pet.CpuTemp = Snapshot?.CpuTemp;                  // 情境（高温流汗）
            // macOS 下 DiskUsagePercent 是卷空间占用百分比而非磁盘实时 I/O 繁忙度，不能传给晕眩动画
            Pet.DiskActive = OperatingSystem.IsMacOS() ? 0 : (Snapshot?.DiskUsagePercent ?? 0);
            Pet.SurfaceColor = pal.Surface;                     // 眼睑遮罩与深浅对比度跟随主题
            Pet.AccentColor = pal.Accent;                       // accent 配色跟随主题强调色
            double petScale = Math.Clamp(viewRect.Height / 44.0, 0.64, 0.82);
            Pet.Draw(dc, viewRect.X + viewRect.Width / 2, cy + 0.8, petScale, 1, LookPoint, PointerNear);
        }
        else
        {
            _collapsedPetRect = default;
            if (View == "clock") DrawClock(dc, pal, viewRect, cy);
            else if (View == "combo") DrawCombo(dc, pal, viewRect, cy);
            else if (View == "ai") DrawAiQuotaCompact(dc, pal, viewRect, cy);
            else if (View == "media") DrawMedia(dc, pal, viewRect, cy);
            else DrawDash(dc, pal, viewRect, cy);
        }

        if (cdSegW > 0 && viewRect.Width < r.Width)
        {
            DrawCollapsedCountdownSegment(dc, pal, SafeRect(viewRect.Right, r.Y, cdSegW, r.Height), cy);
        }
        else
        {
            _collapsedCountdownRect = default;
        }

        // 收起态下挂浮层（倒计时到期横幅 / 1.5s 输入法轻提示 / 告警徽标 / 1.5s 宠物情绪气泡）：无激活项时零绘制零占位
        _collapsedBannerRect = default;
        _bannerAckBtn = default;
        _bannerRestartBtn = default;
        double overlayY = r.Bottom + 4;
        if (_countdown.IsFinished)
        {
            overlayY += DrawCountdownFinishedBanner(dc, pal, r, overlayY) + 4;
        }
        if (_transientToast is { } toast)
        {
            overlayY += DrawTransientToast(dc, pal, r, overlayY, toast) + 4;
        }
        if (_alert is not null)
        {
            DrawAlertBadge(dc, pal, r, overlayY);
        }
        else if (ShouldShowCollapsedPetBubble)
        {
            DrawCollapsedPetBubble(dc, pal, r, overlayY, _petState.Bubble);
        }
    }

    // ==================== 展开态：页签 + 监控页 / 剪贴板页 ====================
    private void DrawExpanded(DrawingContext dc, Palette pal, Rect r)
    {
        // 「容器先于内容」平滑耦合：底面按 CardOpacity 先行成型，内部文字与页签随后淡入
        double openP = Math.Clamp((r.Width - 220.0) / 340.0, 0.0, 1.0);
        double cardAlpha = openP >= 0.99 ? 1.0 : Island.Core.Monitoring.MotionCoupling.CardOpacity(openP);
        double contentAlpha = openP >= 0.99 ? 1.0 : Island.Core.Monitoring.MotionCoupling.ContentOpacity(openP);
        double glassGain = LiquidGlassStyle.GainOf(_glassReflection, pal.SquareCorners);
        // 与收起态一致用完全不透明背景：0.96 会让后方窗口文字透过面板形成重影；边缘叠加 145° 液态玻璃双峰折光
        RenderKit.DrawGlassLens(dc, r, pal.SquareCorners ? 3 : 20, pal, pal.Surface, cardAlpha, pal.Accent, glassGain * cardAlpha, rimThickness: 1.05);
        if (contentAlpha < 0.03) return;
        using var contentOpacity = contentAlpha < 0.99 ? dc.PushOpacity(contentAlpha) : default(DrawingContext.PushedState?);

        // ---- 顶部工具栏：连续液态玻璃选中滑块 + 图标/文字页签 + 右侧时间 ----
        double tabX = r.X + 20, tabY = r.Y + 14;
        Rect activeTabRect = default;
        int tabCount = 0;
        double firstTabLeft = tabX - 7, lastTabRight = tabX;
        (FormattedText Text, string PageId, Glyph Icon, double X, Color IconColor)[] tabDraws =
            new (FormattedText, string, Glyph, double, Color)[6];

        void MeasureTab(string label, string page, Glyph icon, ref Rect rect)
        {
            bool active = Page == page;
            var t = RenderKit.Text(label, 12, active ? pal.Text : pal.TextDim, active);
            Color ic = active ? pal.Accent : pal.TextDim;
            const double iconW = 14;
            rect = SafeRect(tabX - 7, tabY - 5, iconW + 5 + t.WidthIncludingTrailingWhitespace + 14, t.Height + 10);
            if (active) activeTabRect = rect;
            lastTabRight = rect.Right;
            tabDraws[tabCount++] = (t, page, icon, tabX, ic);
            tabX += rect.Width + 6;
        }
        MeasureTab("监控", "monitor", Glyph.Spark, ref _tabMonitor);
        MeasureTab("额度", "quota", Glyph.Spark, ref _tabQuota);
        MeasureTab("媒体", "media", Glyph.Speaker, ref _tabMedia);
        MeasureTab("剪贴板", "clips", Glyph.ClipBox, ref _tabClips);
        if (OperatingSystem.IsMacOS()) MeasureTab("屏幕", "screens", Glyph.SunLine, ref _tabScreens);
        if (OperatingSystem.IsMacOS()) MeasureTab("设备", "devices", Glyph.Battery, ref _tabDevices);

        if (activeTabRect.Width > 1)
        {
            double avgStride = Math.Max(36.0, (lastTabRight - firstTabLeft) / Math.Max(1, tabCount));
            double targetCx = activeTabRect.X + activeTabRect.Width * 0.5;
            bool reduced = glassGain <= 0.02;
            if (!_macTabRail.IsInitialized || reduced)
            {
                _macTabRail.SnapTo(targetCx, activeTabRect.Width, avgStride);
                _macLastTabPage = Page;
            }
            else if (_macLastTabPage != Page)
            {
                _macLastTabPage = Page;
                _macTabRail.GlideTo(targetCx, activeTabRect.Width, avgStride, reducedMotion: false);
                Dirtied?.Invoke();
            }
            var tg = _macTabRail.Geometry(reduced);
            double pw = Math.Max(12, tg.Width * tg.ScaleX);
            double ph = Math.Max(10, activeTabRect.Height * tg.ScaleY);
            var pillRect = SafeRect(tg.CenterX - pw * 0.5, activeTabRect.Y + (activeTabRect.Height - ph) * 0.5, pw, ph);
            if (glassGain <= 0.02)
                dc.DrawRectangle(RenderKit.Faint(pal.Accent, 0.20), null, new RoundedRect(pillRect, 8));
            else
                RenderKit.DrawGlassLens(dc, pillRect, Math.Min(8, ph * 0.5), pal, pal.Accent,
                    (pal.IsDark ? 0.22 : 0.16) + 0.06 * tg.Pressure, pal.Accent, glassGain,
                    pressure: 0.22 + 0.78 * tg.Pressure, rimThickness: 0.95);
        }

        for (int i = 0; i < tabCount; i++)
        {
            var td = tabDraws[i];
            DrawIcon(dc, td.Icon, td.X, tabY, td.IconColor, 1.0);
            dc.DrawText(td.Text, new Point(td.X + 19, tabY));
        }

        // 顶栏右侧：实时时间 + 设置中心齿轮按钮（对齐 Windows 版顶栏交互）
        var gearTxt = RenderKit.Text("⚙", 13, pal.TextDim);
        double gearX = r.Right - 20 - gearTxt.WidthIncludingTrailingWhitespace;
        _settingsBtn = SafeRect(gearX - 6, tabY - 4, gearTxt.WidthIncludingTrailingWhitespace + 12, 22);
        dc.DrawText(gearTxt, new Point(gearX, tabY - 1));

        bool calActive = Page == "monitor" && _monitorSubView == MonitorSubView.Calendar;
        string headerClockLabel = _countdown.IsActive
            ? $"⏱ {_countdown.FormattedRemaining}"
            : DateTime.Now.ToString("HH:mm");
        var clockText = RenderKit.Text(headerClockLabel, 12, calActive || _countdown.IsActive ? pal.Accent : pal.TextDim, calActive || _countdown.IsActive);
        double clockX = gearX - 12 - clockText.WidthIncludingTrailingWhitespace;
        if (_countdown.IsActive && clockX < lastTabRight + 8)
        {
            clockText = RenderKit.Text(_countdown.FormattedRemaining, 11.5, pal.Accent, true);
            clockX = gearX - 10 - clockText.WidthIncludingTrailingWhitespace;
        }
        _headerClockRect = SafeRect(clockX - 6, tabY - 4, clockText.WidthIncludingTrailingWhitespace + 12, clockText.Height + 8);
        if (calActive || _hoverCalEntry)
        {
            dc.DrawRectangle(RenderKit.Faint(pal.Accent, calActive ? 0.20 : 0.12),
                calActive ? RenderKit.PenOf(pal.Accent, 0.8, 0.55) : null,
                new RoundedRect(_headerClockRect, pal.SquareCorners ? 3 : 8));
        }
        dc.DrawText(clockText, new Point(clockX, tabY));

        _headerPluginBadgeRect = default;
        if (PluginCards is { Count: > 0 })
            DrawPluginBadge(dc, pal, r, clockText, gearX - 18 - clockText.WidthIncludingTrailingWhitespace, tabY);

        double contentY = tabY + 24 + 16;
        if (Page == "quota") { DrawQuotaPage(dc, pal, r, contentY); return; }
        if (Page == "media") { DrawMediaPage(dc, pal, r, contentY); return; }
        if (Page == "clips")
        {
            DrawClipsPage(dc, pal, r, contentY);
            DrawClipMenu(dc, pal, r);   // 右键菜单浮层画在最上层
            return;
        }
        if (Page == "screens") { DrawScreensPage(dc, pal, r, contentY); return; }
        if (Page == "devices") { DrawDevicesPage(dc, pal, r, contentY); return; }
        DrawMonitorPage(dc, pal, r, contentY);
    }

    private void DrawPluginBadge(DrawingContext dc, Palette pal, Rect r, FormattedText _, double rightEdgeX, double tabY)
    {
        if (PluginCards is null) return;
        string? summary = null;
        foreach (var c in PluginCards)
        {
            if (!string.IsNullOrEmpty(c.Error)) continue;
            foreach (var b in c.ExpandedBlocks.Count > 0 ? c.ExpandedBlocks : c.IslandBlocks)
            {
                summary = b.Kind switch
                {
                    Island.Core.Monitoring.PluginBlockKind.Metric when !string.IsNullOrWhiteSpace(b.Label) => $"{b.Label} {b.Text}",
                    Island.Core.Monitoring.PluginBlockKind.Text when !string.IsNullOrWhiteSpace(b.Text) => b.Text,
                    Island.Core.Monitoring.PluginBlockKind.Progress when !string.IsNullOrWhiteSpace(b.Label) => $"{b.Label} {Math.Clamp((int)Math.Round(b.Value * 100), 0, 100)}%",
                    _ => summary,
                };
                if (!string.IsNullOrEmpty(summary)) break;
            }
            if (!string.IsNullOrEmpty(summary)) break;
        }
        if (string.IsNullOrEmpty(summary)) return;

        double maxW = Math.Max(40, rightEdgeX - (_tabDevices.Right > 0 ? _tabDevices.Right : _tabClips.Right) - 12);
        if (maxW < 50) return;
        var pt = RenderKit.Trimmed(summary, 10.5, pal.Accent, maxW - 12, true);
        var box = SafeRect(rightEdgeX - pt.WidthIncludingTrailingWhitespace - 12, tabY - 2, pt.WidthIncludingTrailingWhitespace + 12, 19);
        _headerPluginBadgeRect = box;
        dc.DrawRectangle(RenderKit.Faint(pal.Accent, 0.16), null, new RoundedRect(box, 9));
        dc.DrawText(pt, new Point(box.X + 6, tabY + 1));
    }

    private byte[]? _mediaArtBytes;
    private global::Avalonia.Media.Imaging.Bitmap? _mediaArtBmp;
}
