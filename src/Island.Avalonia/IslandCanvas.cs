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
    private IReadOnlyList<ClipItem> _clips = Array.Empty<ClipItem>();
    /// <summary>
    /// 剪贴板列表。setter 只在**条数变化**时触发 <see cref="ClipsCountChanged"/> ——
    /// 展开面板的高度按条数算（两列，行数 = ceil(条数/2)），条数变了高度必须跟着重算，
    /// 否则新条目会被裁掉、删到最后几条时下方留大片空白。
    /// 在 setter 里联动而不是在 9 个赋值点各调一次：以后谁再赋值都不会漏。
    /// 内容变但条数不变（如相对时间刷新）不触发，避免每 2 秒的无谓重算。
    /// </summary>
    public IReadOnlyList<ClipItem> Clips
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
    private IReadOnlyList<StagedFile> _stagedFiles = Array.Empty<StagedFile>();
    public IReadOnlyList<StagedFile> StagedFiles { get => _stagedFiles; set { Dirty = true; _stagedFiles = value; } }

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

    /// <summary>打开监控页二级「月历与倒计时」子视图（不新增第 7 个顶栏页签）。</summary>
    public void OpenCalendarSubView()
    {
        bool wasPet = _monitorSubView == MonitorSubView.Pet;
        var today = DateTime.Today;
        if (_calYear <= 0 || _calMonth is < 1 or > 12)
        {
            _calYear = today.Year;
            _calMonth = today.Month;
        }
        _monitorSubView = MonitorSubView.Calendar;
        _hoverCalEntry = false;
        _hoverTrafficEntry = false;
        _hoverPetEntry = false;
        HoverProcessCard = false;
        _hoverCalBtn = null;
        _hoverPetBtn = null;
        _petStageHover = false;
        _petStageDetector.Reset();
        CancelPetStagePress();
        Cursor = null;
        MarkDirty();
        if (wasPet) PetSubViewChanged?.Invoke();
    }

    /// <summary>打开监控页二级「宠物伙伴」子视图（不新增第 7 个顶栏页签）。</summary>
    public void OpenPetSubView()
    {
        bool changed = _monitorSubView != MonitorSubView.Pet;
        _monitorSubView = MonitorSubView.Pet;
        _hoverCalEntry = false;
        _hoverTrafficEntry = false;
        _hoverPetEntry = false;
        HoverProcessCard = false;
        _hoverCalBtn = null;
        _hoverPetBtn = null;
        _petStageHover = false;
        _petStageLook = new Point(0, 0);
        _petStageDetector.Reset();
        CancelPetStagePress();
        Cursor = null;
        MarkDirty();
        if (changed) PetSubViewChanged?.Invoke();
    }

    /// <summary>若当前处于监控页二级子视图（流量统计、月历倒计时或宠物伙伴）则优先退回监控主视图并返回 true。</summary>
    public bool ExitMonitorSubView()
    {
        if (_monitorSubView == MonitorSubView.Main) return false;
        if (_monitorSubView == MonitorSubView.Traffic) return ExitTrafficDetail();
        bool wasPet = _monitorSubView == MonitorSubView.Pet;
        _monitorSubView = MonitorSubView.Main;
        _hoverCalBtn = null;
        _hoverPetBtn = null;
        _petStageHover = false;
        _petStageDetector.Reset();
        CancelPetStagePress();
        Cursor = null;
        MarkDirty();
        if (wasPet) PetSubViewChanged?.Invoke();
        return true;
    }

    /// <summary>媒体页按钮及进度条点击命中（上一曲 / 播放暂停 / 下一曲 / Seek 跳转）。</summary>
    public bool HandleMediaPress(Point pos)
    {
        if (!IsExpanded || Page != "media") return false;
        if (Media.DurationSeconds > 1 && _mediaSeekRect.Width > 10)
        {
            var seekHit = new Rect(_mediaSeekRect.X - 4, _mediaSeekRect.Y - 7, _mediaSeekRect.Width + 8, _mediaSeekRect.Height + 14);
            if (seekHit.Contains(pos))
            {
                double frac = Math.Clamp((pos.X - _mediaSeekRect.X) / _mediaSeekRect.Width, 0, 1);
                MediaSeekRequested?.Invoke(frac * Media.DurationSeconds);
                return true;
            }
        }
        if (_mediaPrevBtn.Contains(pos)) { TriggerMacMediaTap(0); MediaPrevClicked?.Invoke(); return true; }
        if (_mediaPlayBtn.Contains(pos)) { TriggerMacMediaTap(1); MediaPlayPauseClicked?.Invoke(); return true; }
        if (_mediaNextBtn.Contains(pos)) { TriggerMacMediaTap(2); MediaNextClicked?.Invoke(); return true; }
        return false;
    }

    private void TriggerMacMediaTap(int idx)
    {
        bool reduced = _glassReflection == LiquidGlassStyle.Off || _palette.SquareCorners;
        if (reduced || (uint)idx >= (uint)_macMediaPress.Length) return;
        _macMediaPress[idx].Touch(false);
        _macMediaPress[idx].Lift(wasQuickTap: true, reducedMotion: false);
        MarkDirty();
    }

    /// <summary>展开面板的页切换（监控/剪贴板/屏幕）——宿主据此决定采样需求。</summary>
    public event Action<string>? PageChanged;

    /// <summary>当前拖动中的 VCP 码（0=未拖动）。</summary>
    public int DraggingVcp { get; private set; }
    public uint DraggingScreen { get; private set; }

    /// <summary>若当前处于「网络流量统计」二级子视图则退回监控主视图并返回 true。</summary>
    public bool ExitTrafficDetail()
    {
        if (_monitorSubView != MonitorSubView.Traffic) return false;
        _monitorSubView = MonitorSubView.Main;
        _trafficResetConfirmUntilUtc = DateTime.MinValue;
        _trafficResetTimer?.Stop();
        _hoverTrafficBtn = null;
        _hoverTrafficDayIdx = -1;
        _hoverTrafficAppIdx = -1;
        _hoverTrafficAppCard = false;
        _appTrafficFreezer.Reset();
        Cursor = null;
        MarkDirty();
        return true;
    }

    /// <summary>清理监控页主视图及二级子视图悬停态与手型光标。</summary>
    public void ClearMonitorHover()
    {
        bool changed = HoverProcessCard || _hoverTrafficEntry || _hoverCalEntry || _hoverPetEntry
            || _hoverTrafficBtn is not null || _hoverTrafficDayIdx != -1
            || _hoverTrafficAppIdx != -1 || _hoverTrafficAppCard || _hoverCalBtn is not null
            || _hoverPetBtn is not null || _petStageHover;
        HoverProcessCard = false;
        _hoverTrafficEntry = false;
        _hoverCalEntry = false;
        _hoverPetEntry = false;
        _hoverTrafficBtn = null;
        _hoverTrafficDayIdx = -1;
        _hoverTrafficAppIdx = -1;
        _hoverTrafficAppCard = false;
        _hoverCalBtn = null;
        _hoverPetBtn = null;
        _petStageHover = false;
        _petStageDetector.Reset();
        if (Cursor is not null) Cursor = null;
        if (changed) MarkDirty();
    }

    /// <summary>监控页指针悬停检测：处理主视图热区高亮/进程榜冻结及流量/月历/宠物子视图悬停态。</summary>
    public void HandleMonitorHover(Point pos)
    {
        if (!IsExpanded || Page != "monitor")
        {
            ClearMonitorHover();
            return;
        }
        if (_monitorSubView == MonitorSubView.Pet)
        {
            string? pbtn = null;
            bool stageHov = HitRect(_petStageRect, pos);
            if (_petStageRect.Width > 1)
                _petStageLook = new Point(pos.X - _petStageCenter.X, pos.Y - _petStageCenter.Y);
            if (stageHov)
            {
                if (_petStageDetector.RecordMove(pos.X, pos.Y, Environment.TickCount64 / 1000.0))
                    PetActionRequested?.Invoke(PetActionKind.PetStroke);
            }
            else
            {
                _petStageDetector.Reset();
            }

            int level = Math.Max(1, _petState.Level);
            if (HitRect(_petBackBtn, pos)) pbtn = "back";
            else if (HitRect(_petDetachBtn, pos)) pbtn = "detach";
            else if (HitRect(_petStylePrevBtn, pos)) pbtn = "style-prev";
            else if (HitRect(_petStyleNextBtn, pos)) pbtn = "style-next";
            else if (HitRect(_petColorPrevBtn, pos)) pbtn = "color-prev";
            else if (HitRect(_petColorNextBtn, pos)) pbtn = "color-next";
            else
            {
                for (int i = 0; i < _petActionBtns.Length; i++)
                {
                    if (HitRect(_petActionBtns[i], pos)) { pbtn = $"act{i}"; break; }
                }
                if (pbtn is null)
                {
                    for (int i = 0; i < _petAccBtns.Length && i < PetAccessoryOrder.Length; i++)
                    {
                        if (HitRect(_petAccBtns[i], pos))
                        {
                            if (PetCompanionCatalog.IsAccessoryUnlocked(PetAccessoryOrder[i], level))
                                pbtn = $"acc{i}";
                            break;
                        }
                    }
                }
            }
            Cursor = (pbtn is not null || stageHov) ? HandCursor : null;
            if (pbtn != _hoverPetBtn || stageHov != _petStageHover)
            {
                _hoverPetBtn = pbtn;
                _petStageHover = stageHov;
                MarkDirty();
            }
            return;
        }
        if (_monitorSubView == MonitorSubView.Calendar)
        {
            string? cbtn = null;
            if (HitRect(_calBackBtn, pos)) cbtn = "back";
            else if (HitRect(_calPrevBtn, pos)) cbtn = "prev";
            else if (HitRect(_calTodayBtn, pos)) cbtn = "today";
            else if (HitRect(_calNextBtn, pos)) cbtn = "next";
            else if (HitRect(_timerPrimaryBtn, pos)) cbtn = "tprimary";
            else if (HitRect(_timerResetBtn, pos)) cbtn = "treset";
            else if (HitRect(_timerAckBtn, pos)) cbtn = "tack";
            else if (HitRect(_timerRestartBtn, pos)) cbtn = "trestart";
            else
            {
                for (int i = 0; i < _timerPresetBtns.Length; i++)
                {
                    if (HitRect(_timerPresetBtns[i], pos)) { cbtn = $"tp{i}"; break; }
                }
            }
            Cursor = cbtn is not null ? HandCursor : null;
            if (cbtn != _hoverCalBtn)
            {
                _hoverCalBtn = cbtn;
                MarkDirty();
            }
            return;
        }
        if (_monitorSubView == MonitorSubView.Traffic)
        {
            string? btn = null;
            if (_trafficBackBtn.Contains(pos)) btn = "back";
            else if (_trafficResetBtn.Contains(pos)) btn = "reset";
            else if (_trafficAppSortBtn.Contains(pos)) btn = "appsort";
            else
            {
                for (int i = 0; i < 3; i++)
                {
                    if (_trafficRangeBtns[i].Contains(pos)) { btn = $"range{i}"; break; }
                }
            }
            int dayIdx = -1;
            for (int i = 0; i < _trafficDayBarRects.Count; i++)
            {
                if (_trafficDayBarRects[i].Contains(pos)) { dayIdx = i; break; }
            }
            bool hAppCard = _trafficAppCardRect.Contains(pos);
            int appIdx = -1;
            for (int i = 0; i < _trafficAppRowRects.Count; i++)
            {
                if (_trafficAppRowRects[i].Contains(pos)) { appIdx = i; break; }
            }
            Cursor = btn is not null ? HandCursor : null;
            if (btn != _hoverTrafficBtn || dayIdx != _hoverTrafficDayIdx
                || hAppCard != _hoverTrafficAppCard || appIdx != _hoverTrafficAppIdx)
            {
                _hoverTrafficBtn = btn;
                _hoverTrafficDayIdx = dayIdx;
                _hoverTrafficAppCard = hAppCard;
                _hoverTrafficAppIdx = appIdx;
                MarkDirty();
            }
            return;
        }

        bool hProc = ProcessCardRect.Contains(pos);
        bool hSort = ProcessSortButton.Contains(pos);
        bool hEntry = _trafficEntryPillRect.Contains(pos) || _trafficFooterRect.Contains(pos);
        bool hCal = HitRect(_calEntryPillRect, pos) || HitRect(_headerClockRect, pos);
        bool hPet = HitRect(_petEntryPillRect, pos);
        Cursor = (hSort || hEntry || hCal || hPet) ? HandCursor : null;
        if (hProc != HoverProcessCard || hEntry != _hoverTrafficEntry || hCal != _hoverCalEntry || hPet != _hoverPetEntry)
        {
            HoverProcessCard = hProc;
            _hoverTrafficEntry = hEntry;
            _hoverCalEntry = hCal;
            _hoverPetEntry = hPet;
            MarkDirty();
        }
    }

    private void ArmTrafficResetTimer()
    {
        if (_trafficResetTimer is null)
        {
            _trafficResetTimer = new DispatcherTimer(DispatcherPriority.Background)
            {
                Interval = TimeSpan.FromSeconds(3),
            };
            _trafficResetTimer.Tick += (_, _) =>
            {
                _trafficResetTimer.Stop();
                if (_trafficResetConfirmUntilUtc != DateTime.MinValue && DateTime.UtcNow >= _trafficResetConfirmUntilUtc)
                {
                    _trafficResetConfirmUntilUtc = DateTime.MinValue;
                    MarkDirty();
                }
            };
        }
        _trafficResetTimer.Stop();
        _trafficResetTimer.Start();
    }

    /// <summary>监控宠物伙伴舞台拖出检测（按住舞台拖动超过阈值或拖出卡片时分离到桌面）。</summary>
    public bool HandleMonitorMove(Point pos, bool leftButtonPressed)
    {
        if (!IsExpanded || Page != "monitor" || _monitorSubView != MonitorSubView.Pet)
        {
            if (_petStagePressing) CancelPetStagePress();
            return false;
        }
        if (!_petStagePressing) return false;
        if (!leftButtonPressed)
        {
            CancelPetStagePress();
            return false;
        }
        if (_petDetached || _petStageDragDetached) return false;

        double dx = pos.X - _petStagePressPos.X;
        double dy = pos.Y - _petStagePressPos.Y;
        double dist = Math.Sqrt(dx * dx + dy * dy);
        bool outside = !HitRect(_petStageRect, pos);
        if (DesktopPetPolicy.ShouldDetachFromSubView(dist, outside))
        {
            _petStageDragDetached = true;
            _petStagePressing = false;
            Pet.Spread = 0;
            MarkDirty();
            DetachPetDragRequested?.Invoke(pos);
            return true;
        }
        return false;
    }

    /// <summary>监控宠物伙伴舞台松手：未触发拖出分离且仍命中舞台时计一次戳戳互动。</summary>
    public bool HandleMonitorRelease(Point pos)
    {
        if (!_petStagePressing) return false;
        bool wasDetached = _petStageDragDetached;
        _petStagePressing = false;
        _petStageDragDetached = false;
        Pet.Spread = 0;
        MarkDirty();
        if (!wasDetached && IsExpanded && Page == "monitor" && _monitorSubView == MonitorSubView.Pet && HitRect(_petStageRect, pos))
            PetActionRequested?.Invoke(PetActionKind.Poke);
        return true;
    }

    /// <summary>监控页：按下。处理流量统计、月历倒计时、宠物伙伴下钻入口、子视图交互及「CPU / 内存」分段按钮。</summary>
    public bool HandleMonitorPress(Point pos)
    {
        if (!IsExpanded || Page != "monitor") return false;
        if (_monitorSubView == MonitorSubView.Pet)
        {
            if (HitRect(_petBackBtn, pos)) { ExitMonitorSubView(); return true; }
            if (HitRect(_petDetachBtn, pos))
            {
                PetDetachToggleRequested?.Invoke(!_petDetached);
                return true;
            }
            if (HitRect(_petStageRect, pos))
            {
                // 按下只给可逆弹性挤压；拖出超过阈值触发桌面分离，松手未拖出才计一次戳戳
                _petStagePressing = true;
                _petStageDragDetached = false;
                _petStagePressPos = pos;
                Pet.Spread = 3.2;
                MarkDirty();
                return true;
            }
            if (HitRect(_petActionBtns[0], pos)) { PetActionRequested?.Invoke(PetActionKind.PetStroke); return true; }
            if (HitRect(_petActionBtns[1], pos)) { PetActionRequested?.Invoke(PetActionKind.Feed); return true; }
            if (HitRect(_petActionBtns[2], pos)) { PetActionRequested?.Invoke(PetActionKind.Play); return true; }
            int level = Math.Max(1, _petState.Level);
            for (int i = 0; i < _petAccBtns.Length && i < PetAccessoryOrder.Length; i++)
            {
                if (HitRect(_petAccBtns[i], pos))
                {
                    string accId = PetAccessoryOrder[i];
                    if (PetCompanionCatalog.IsAccessoryUnlocked(accId, level))
                        PetAccessorySelected?.Invoke(accId);
                    return true;
                }
            }
            if (HitRect(_petStylePrevBtn, pos) || HitRect(_petStyleNextBtn, pos))
            {
                int delta = HitRect(_petStylePrevBtn, pos) ? -1 : 1;
                int idx = Array.FindIndex(PetFaceAv.Styles, s => s.Id == Pet.Style);
                if (idx < 0) idx = 0;
                int next = (idx + delta + PetFaceAv.Styles.Length) % PetFaceAv.Styles.Length;
                PetStyleSelected?.Invoke(PetFaceAv.Styles[next].Id);
                return true;
            }
            if (HitRect(_petColorPrevBtn, pos) || HitRect(_petColorNextBtn, pos))
            {
                int delta = HitRect(_petColorPrevBtn, pos) ? -1 : 1;
                int idx = Array.FindIndex(PetFaceAv.ColorThemes, c => c.Id == Pet.ColorTheme);
                if (idx < 0) idx = 0;
                int next = (idx + delta + PetFaceAv.ColorThemes.Length) % PetFaceAv.ColorThemes.Length;
                PetColorSelected?.Invoke(PetFaceAv.ColorThemes[next].Id);
                return true;
            }
            return false;
        }
        if (_monitorSubView == MonitorSubView.Calendar)
        {
            if (HitRect(_calBackBtn, pos)) { ExitMonitorSubView(); return true; }
            if (HitRect(_calPrevBtn, pos))
            {
                var prev = new DateTime(Math.Clamp(_calYear, 2, 9998), Math.Clamp(_calMonth, 1, 12), 1).AddMonths(-1);
                _calYear = prev.Year;
                _calMonth = prev.Month;
                MarkDirty();
                return true;
            }
            if (HitRect(_calNextBtn, pos))
            {
                var next = new DateTime(Math.Clamp(_calYear, 2, 9998), Math.Clamp(_calMonth, 1, 12), 1).AddMonths(1);
                _calYear = next.Year;
                _calMonth = next.Month;
                MarkDirty();
                return true;
            }
            if (HitRect(_calTodayBtn, pos))
            {
                var today = DateTime.Today;
                _calYear = today.Year;
                _calMonth = today.Month;
                MarkDirty();
                return true;
            }
            if (HitRect(_timerAckBtn, pos)) { CountdownAcknowledgeRequested?.Invoke(); return true; }
            if (HitRect(_timerRestartBtn, pos)) { CountdownRestartRequested?.Invoke(); return true; }
            if (HitRect(_timerResetBtn, pos)) { CountdownResetRequested?.Invoke(); return true; }
            if (HitRect(_timerPrimaryBtn, pos))
            {
                if (_countdown.IsActive)
                    CountdownTogglePauseRequested?.Invoke();
                else
                {
                    int mins = Math.Clamp((int)Math.Round(_countdown.LastPresetDuration.TotalMinutes), 1, 180);
                    if (mins <= 0) mins = 25;
                    CountdownStartMinutesRequested?.Invoke(mins);
                }
                return true;
            }
            for (int i = 0; i < _timerPresetBtns.Length && i < CountdownTimerEngine.DefaultPresetMinutes.Length; i++)
            {
                if (HitRect(_timerPresetBtns[i], pos))
                {
                    CountdownStartMinutesRequested?.Invoke(CountdownTimerEngine.DefaultPresetMinutes[i]);
                    return true;
                }
            }
            return false;
        }
        if (_monitorSubView == MonitorSubView.Traffic)
        {
            if (_trafficBackBtn.Contains(pos))
            {
                ExitTrafficDetail();
                return true;
            }
            for (int i = 0; i < 3; i++)
            {
                if (_trafficRangeBtns[i].Contains(pos))
                {
                    if (_trafficRange != i)
                    {
                        _trafficRange = i;
                        _hoverTrafficDayIdx = -1;
                        MarkDirty();
                    }
                    return true;
                }
            }
            if (_trafficResetBtn.Contains(pos))
            {
                if (DateTime.UtcNow < _trafficResetConfirmUntilUtc)
                {
                    _trafficResetConfirmUntilUtc = DateTime.MinValue;
                    _trafficResetTimer?.Stop();
                    _appTrafficFreezer.Reset();
                    ResetTrafficRequested?.Invoke();
                }
                else
                {
                    _trafficResetConfirmUntilUtc = DateTime.UtcNow.AddSeconds(3);
                    ArmTrafficResetTimer();
                }
                MarkDirty();
                return true;
            }
            if (_trafficAppSortBtn.Contains(pos))
            {
                double mid = _trafficAppSortBtn.X + _trafficAppSortBtn.Width / 2;
                bool wantCum = pos.X >= mid;
                if (wantCum == _trafficAppCumulative) wantCum = !_trafficAppCumulative;
                _trafficAppCumulative = wantCum;
                _appTrafficFreezer.Reset();
                MarkDirty();
                return true;
            }
            if (_trafficResetConfirmUntilUtc != DateTime.MinValue)
            {
                _trafficResetConfirmUntilUtc = DateTime.MinValue;
                _trafficResetTimer?.Stop();
                MarkDirty();
            }
            return false;
        }

        if (HitRect(_petEntryPillRect, pos))
        {
            OpenPetSubView();
            return true;
        }
        if (HitRect(_calEntryPillRect, pos))
        {
            OpenCalendarSubView();
            return true;
        }
        if (_trafficEntryPillRect.Contains(pos) || _trafficFooterRect.Contains(pos))
        {
            _monitorSubView = MonitorSubView.Traffic;
            _hoverTrafficEntry = false;
            HoverProcessCard = false;
            _hoverTrafficBtn = null;
            _hoverTrafficDayIdx = -1;
            _hoverTrafficAppIdx = -1;
            _hoverTrafficAppCard = false;
            _appTrafficFreezer.Reset();
            Cursor = null;
            MarkDirty();
            return true;
        }
        if (ProcessSortButton.Contains(pos))
        {
            bool wantMem = pos.X >= ProcessSortButton.X + ProcessSortButton.Width / 2;
            if (ProcessListByMemory != wantMem)
            {
                ProcessListByMemory = wantMem;
                MarkDirty();
                ProcessSortToggled?.Invoke();
            }
            return true;
        }
        return false;
    }

    /// <summary>屏幕页：按下。命中滑块或按钮返回 true。</summary>
    public bool HandleScreenPress(Point pos)
    {
        if (!IsExpanded || Page != "screens") return false;
        if (BuiltinToggleButton.Contains(pos)) { BuiltinToggleClicked?.Invoke(); return true; }
        if (BuiltinKeepButton.Contains(pos)) { BuiltinKeepClicked?.Invoke(); return true; }
        foreach (var (id, r) in ScreenFollowToggles)
            if (r.Contains(pos)) { FollowToggled?.Invoke(id); return true; }
        foreach (var (id, r) in ScreenPresetSaveButtons)
            if (r.Contains(pos)) { PresetAction?.Invoke(id, true); return true; }
        foreach (var (id, r) in ScreenPresetRestoreButtons)
            if (r.Contains(pos)) { PresetAction?.Invoke(id, false); return true; }
        foreach (var (id, r) in ScreenColorResetButtons)
            if (r.Contains(pos)) { ColorResetClicked?.Invoke(id); return true; }
        foreach (var (id, r) in ScreenAutoColorToggles)
            if (r.Contains(pos)) { AutoColorToggled?.Invoke(id, !IsAutoColorOn(id)); return true; }
        foreach (var (id, opt) in ScreenColorTempOptions)
            for (int i = 0; i < opt.Boxes.Length; i++)
                if (opt.Boxes[i].Contains(pos)) { ColorTempPresetSelected?.Invoke(id, opt.Values[i]); return true; }
        foreach (var (id, arr) in ScreenRgbBars)
            for (int i = 0; i < arr.Length; i++)
                if (arr[i].Contains(pos))
                {
                    DraggingScreen = id; DraggingVcp = DisplayControl.VcpRed + i * 2;
                    ApplyRgbDrag(pos);
                    return true;
                }
        foreach (var (id, r) in ScreenRetryButtons)
            if (r.Contains(pos)) { RetryRequested?.Invoke(id); return true; }
        foreach (var (id, r) in ScreenRangeOptions)
            for (int i = 0; i < r.Length; i++)
                if (r[i].Contains(pos))
                {
                    RangeSelected?.Invoke(id, ScreenRangeChoices[i].min, ScreenRangeChoices[i].max);
                    return true;
                }
        foreach (var (id, r) in ScreenSettingsRows)
            if (r.Contains(pos))
            {
                if (!ScreenSettingsOpen.Remove(id)) ScreenSettingsOpen.Add(id);
                Dirty = true;
                SettingsRowClicked?.Invoke(id);
                return true;
            }
        foreach (var (id, r) in ScreenMuteToggles)
            if (r.Contains(pos))
            {
                // 切换而不是"一律设为静音"：之前写死 true，点第二次也还是静音。
                var cur = Screens.FirstOrDefault(x => x.Id == id);
                bool nowMuted = cur?.Mute is null ? true : cur.Mute.Value == 1;
                MuteToggled?.Invoke(id, !nowMuted);
                return true;
            }
        foreach (var (id, r) in ScreenBrightnessBars)
            if (r.Contains(pos)) { DraggingVcp = DisplayControl.VcpBrightness; DraggingScreen = id; ApplyDrag(pos); return true; }
        foreach (var (id, r) in ScreenContrastBars)
            if (r.Contains(pos)) { DraggingVcp = DisplayControl.VcpContrast; DraggingScreen = id; ApplyDrag(pos); return true; }
        foreach (var (id, r) in ScreenVolumeBars)
            if (r.Contains(pos)) { DraggingVcp = DisplayControl.VcpVolume; DraggingScreen = id; ApplyDrag(pos); return true; }
        return false;
    }

    /// <summary>屏幕页：拖动中。</summary>
    public bool HandleScreenDrag(Point pos)
    {
        if (DraggingVcp == 0) return false;
        if (DraggingVcp is DisplayControl.VcpRed or DisplayControl.VcpGreen or DisplayControl.VcpBlue)
        {
            ApplyRgbDrag(pos);
            return true;
        }
        var dict = DraggingVcp switch
        {
            DisplayControl.VcpContrast => ScreenContrastBars,
            DisplayControl.VcpVolume => ScreenVolumeBars,
            _ => ScreenBrightnessBars,
        };
        if (dict.TryGetValue(DraggingScreen, out var bar)) ApplyDrag(pos);
        return true;
    }

    public void EndScreenDrag() => DraggingVcp = 0;

    private void ApplyDrag(Point pos)
    {
        var dict = DraggingVcp switch
        {
            DisplayControl.VcpContrast => ScreenContrastBars,
            DisplayControl.VcpVolume => ScreenVolumeBars,
            _ => ScreenBrightnessBars,
        };
        if (!dict.TryGetValue(DraggingScreen, out var bar)) return;
        int pct = (int)Math.Round(Math.Clamp((pos.X - bar.X) / bar.Width, 0, 1) * 100);
        SliderDragged?.Invoke(DraggingScreen, DraggingVcp, pct);
    }

    /// <summary>RGB 增益拖动（颜色设置）。热区数组下标 0/1/2 = 红/绿/蓝。</summary>
    private void ApplyRgbDrag(Point pos)
    {
        if (!ScreenRgbBars.TryGetValue(DraggingScreen, out var arr)) return;
        int idx = DraggingVcp switch
        {
            DisplayControl.VcpGreen => 1,
            DisplayControl.VcpBlue => 2,
            _ => 0,
        };
        if (idx >= arr.Length) return;
        var bar = arr[idx];
        int pct = (int)Math.Round(Math.Clamp((pos.X - bar.X) / bar.Width, 0, 1) * 100);
        RgbDragged?.Invoke(DraggingScreen, DraggingVcp, pct);
    }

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

    /// <summary>
    /// 对比度自动校正（借鉴 BrimDeck PanelThemes 的 Readable）：数值色是为深色底调的亮色，
    /// 直接放到浅色主题上会糊成一团。这里沿色相不动、只压亮度/加饱和，直到对背景的对比度 ≥ min。
    /// 深色主题原样返回，不改变现有外观。
    /// </summary>
    private static Color Readable(Color c, Palette pal, double min = 3.0)
    {
        if (pal.IsDark) return c;
        double L(Color x) => RelativeLuminance(x);
        double bg = L(pal.Surface);
        if (ContrastRatio(L(c), bg) >= min) return c;
        // 浅底：逐步压暗（保留色相），最多 12 步
        var hsv = ColorToHsv(c);
        for (int i = 1; i <= 12; i++)
        {
            double v = hsv.v * (1 - i * 0.07);
            double s = Math.Min(1, hsv.s + i * 0.03);
            var cand = ColorFromHsv(hsv.h, s, Math.Max(0.08, v));
            if (ContrastRatio(L(cand), bg) >= min) return cand;
        }
        return ColorFromHsv(hsv.h, Math.Min(1, hsv.s + 0.3), 0.15);
    }

    /// <summary>WCAG 相对亮度。</summary>
    private static double RelativeLuminance(Color c)
    {
        static double Lin(byte b) { double x = b / 255.0; return x <= 0.03928 ? x / 12.92 : Math.Pow((x + 0.055) / 1.055, 2.4); }
        return 0.2126 * Lin(c.R) + 0.7152 * Lin(c.G) + 0.0722 * Lin(c.B);
    }

    private static double ContrastRatio(double l1, double l2)
    {
        double a = Math.Max(l1, l2), b = Math.Min(l1, l2);
        return (a + 0.05) / (b + 0.05);
    }

    private static (double h, double s, double v) ColorToHsv(Color c)
    {
        double r = c.R / 255.0, g = c.G / 255.0, b = c.B / 255.0;
        double max = Math.Max(r, Math.Max(g, b)), min = Math.Min(r, Math.Min(g, b)), d = max - min;
        double h = 0;
        if (d > 0)
        {
            if (max == r) h = ((g - b) / d) % 6;
            else if (max == g) h = (b - r) / d + 2;
            else h = (r - g) / d + 4;
            h *= 60; if (h < 0) h += 360;
        }
        return (h, max == 0 ? 0 : d / max, max);
    }

    private static Color ColorFromHsv(double h, double s, double v)
    {
        double c = v * s, x = c * (1 - Math.Abs((h / 60) % 2 - 1)), m = v - c;
        (double r, double g, double b) rgb = h switch
        {
            < 60 => (c, x, 0.0), < 120 => (x, c, 0.0), < 180 => (0.0, c, x),
            < 240 => (0.0, x, c), < 300 => (x, 0.0, c), _ => (c, 0.0, x),
        };
        double r = rgb.Item1, g = rgb.Item2, b = rgb.Item3;
        return Color.FromRgb((byte)Math.Round((r + m) * 255), (byte)Math.Round((g + m) * 255), (byte)Math.Round((b + m) * 255));
    }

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

    /// <summary>收起态倒计时按需段宽度：空闲/到期严格返回 0（零占位），仅运行/暂停态按实际文字实测。</summary>
    public double MeasureCountdownBadgeWidth()
    {
        if (!_countdown.IsActive) return 0;
        var ft = RenderKit.Text($"⏱ {_countdown.FormattedRemaining}", 11.5, Palette.Accent, true);
        return Math.Ceiling(Math.Max(70, ft.WidthIncludingTrailingWhitespace + 22));
    }

    private void DrawCollapsedCountdownSegment(DrawingContext dc, Palette pal, Rect seg, double cy)
    {
        _collapsedCountdownRect = seg;
        dc.DrawLine(RenderKit.PenOf(pal.Hairline, 1, 0.55), new Point(seg.X + 1, cy - 8), new Point(seg.X + 1, cy + 8));
        Color tint = _countdown.IsPaused ? pal.Warning : pal.Accent;
        var ft = RenderKit.Text($"⏱ {_countdown.FormattedRemaining}", 11.5, tint, true);
        double tx = seg.X + 8 + Math.Max(0, (seg.Width - 14 - ft.WidthIncludingTrailingWhitespace) / 2);
        double ty = cy - ft.Height / 2 - 2.2;
        dc.DrawText(ft, new Point(tx, ty));

        double barW = Math.Max(20, seg.Width - 18);
        double barX = seg.X + 8 + Math.Max(0, (seg.Width - 14 - barW) / 2);
        double barY = Math.Min(seg.Bottom - 5.5, ty + ft.Height + 1.5);
        dc.DrawRectangle(RenderKit.Faint(pal.Track, 0.85), null, new RoundedRect(SafeRect(barX, barY, barW, 2.5), 1.25));
        double fillW = barW * Math.Clamp(_countdown.Progress, 0, 1);
        if (fillW >= 1.5)
            dc.DrawRectangle(RenderKit.BrushOf(tint), null, new RoundedRect(SafeRect(barX, barY, Math.Max(3, fillW), 2.5), 1.25));
    }

    /// <summary>倒计时到期 Live Activity 横幅（挂于胶囊正下方，提供「知道了」与「再来一次」点击热区）。</summary>
    private double DrawCountdownFinishedBanner(DrawingContext dc, Palette pal, Rect r, double y)
    {
        var titleFt = RenderKit.Text("⏱ " + I18n.T("计时结束"), 11, pal.Text, true);
        var ackFt = RenderKit.Text("知道了", 10, pal.Text, true);
        var restartFt = RenderKit.Text("再来一次", 10, pal.Surface, true);

        double ackW = Math.Max(52, ackFt.WidthIncludingTrailingWhitespace + 16);
        double restartW = Math.Max(60, restartFt.WidthIncludingTrailingWhitespace + 16);
        const double btnH = 22, gap = 6, padX = 12, h = 34;
        double totalW = padX + titleFt.WidthIncludingTrailingWhitespace + 10 + ackW + gap + restartW + padX;
        double x = r.X + (r.Width - totalW) / 2;
        var box = SafeRect(x, y, totalW, h);
        _collapsedBannerRect = box;

        double rad = pal.SquareCorners ? 4 : h / 2;
        dc.DrawRectangle(RenderKit.Faint(pal.Surface, 0.96), RenderKit.PenOf(pal.Accent, 1.1, 0.85), new RoundedRect(box, rad));

        double cx = box.X + padX;
        dc.DrawText(titleFt, new Point(cx, box.Y + (h - titleFt.Height) / 2));
        cx += titleFt.WidthIncludingTrailingWhitespace + 10;

        double btnY = box.Y + (h - btnH) / 2;
        double btnRad = pal.SquareCorners ? 3 : btnH / 2;
        _bannerAckBtn = SafeRect(cx, btnY, ackW, btnH);
        dc.DrawRectangle(RenderKit.Faint(pal.Elevated, 0.95), RenderKit.PenOf(pal.Rim, 0.9, 0.7), new RoundedRect(_bannerAckBtn, btnRad));
        dc.DrawText(ackFt, new Point(_bannerAckBtn.X + (ackW - ackFt.WidthIncludingTrailingWhitespace) / 2,
            _bannerAckBtn.Y + (btnH - ackFt.Height) / 2 - 0.3));
        cx += ackW + gap;

        _bannerRestartBtn = SafeRect(cx, btnY, restartW, btnH);
        dc.DrawRectangle(RenderKit.BrushOf(pal.Accent), null, new RoundedRect(_bannerRestartBtn, btnRad));
        dc.DrawText(restartFt, new Point(_bannerRestartBtn.X + (restartW - restartFt.WidthIncludingTrailingWhitespace) / 2,
            _bannerRestartBtn.Y + (btnH - restartFt.Height) / 2 - 0.3));

        return h;
    }

    /// <summary>1.5s Live Activity 瞬态轻提示浮条（输入法切换 / Caps Lock / AI 额度告警）。</summary>
    private double DrawTransientToast(DrawingContext dc, Palette pal, Rect r, double y, TransientToastEvent toast)
    {
        Color tint = toast.IsCritical ? pal.Up : (toast.Highlight ? pal.Accent : pal.TextDim);
        var badgeFt = RenderKit.Text(toast.Badge, 10, toast.Highlight || toast.IsCritical ? pal.Surface : pal.Text, true);
        var labelFt = RenderKit.Trimmed(toast.Label, 10.5, pal.Text, 180, true);

        const double h = 24, padX = 8;
        double badgeW = Math.Max(22, badgeFt.WidthIncludingTrailingWhitespace + 10);
        bool showLabel = !string.IsNullOrWhiteSpace(toast.Label)
            && !string.Equals(toast.Label, toast.Badge, StringComparison.OrdinalIgnoreCase);
        double totalW = padX + badgeW + (showLabel ? 7 + labelFt.WidthIncludingTrailingWhitespace : 0) + padX;
        double x = r.X + (r.Width - totalW) / 2;
        var box = SafeRect(x, y, totalW, h);
        double rad = pal.SquareCorners ? 4 : h / 2;

        dc.DrawRectangle(RenderKit.Faint(pal.Surface, 0.95), RenderKit.PenOf(tint, 1.0, 0.7), new RoundedRect(box, rad));

        var badgeRect = SafeRect(box.X + padX - 2, box.Y + 3, badgeW, h - 6);
        dc.DrawRectangle(toast.Highlight || toast.IsCritical ? RenderKit.BrushOf(tint) : RenderKit.Faint(pal.Elevated, 0.95),
            null, new RoundedRect(badgeRect, pal.SquareCorners ? 2 : (h - 6) / 2));
        dc.DrawText(badgeFt, new Point(badgeRect.X + (badgeW - badgeFt.WidthIncludingTrailingWhitespace) / 2,
            badgeRect.Y + (badgeRect.Height - badgeFt.Height) / 2 - 0.3));

        if (showLabel)
        {
            dc.DrawText(labelFt, new Point(badgeRect.Right + 6, box.Y + (h - labelFt.Height) / 2 - 0.2));
        }
        return h;
    }

    /// <summary>
    /// 在胶囊**正下方**挂一枚告警徽标（红底 + 数值）。温度 "95°"、电量 "18%"。
    ///
    /// 【为什么在下方】两个候选位置都被排除：
    ///   · 胶囊上方：收起态 <c>BodyRect.Y = 0</c> 且窗口贴屏幕顶边，上方零空间，画了也在屏幕外；
    ///   · 胶囊内部：各视图高仅 32–46px 且内容实测撑满，任何叠加都会遮住网速 / 波形。
    /// 窗口高 600，胶囊下方全是透明区——挂在下沿外侧既可见又不遮挡，也不改变胶囊宽度。
    /// </summary>
    private void DrawAlertBadge(DrawingContext dc, Palette pal, Rect r, double y)
    {
        var ev = _alert!;
        string value = Core.Monitoring.AlertEvaluator.FormatValue(ev.Kind, ev.Value);
        if (string.IsNullOrEmpty(value)) return;
        string text = string.IsNullOrWhiteSpace(ev.Label) ? value : $"{I18n.TryUi(ev.Label)} · {value}";

        double fontSize = 10.5;
        var ft = RenderKit.Trimmed(text, fontSize, Colors.White, 220, strong: true);
        double padX = 6, h = fontSize + 8;
        double w = Math.Max(h, ft.Width + padX * 2);
        // 居中挂在胶囊下沿外侧（留间隙，与胶囊之间有一道「悬浮」感）
        double x = r.X + (r.Width - w) / 2;

        var bg = new RoundedRect(SafeRect(x, y, w, h), h / 2);
        // 高温与低电都用 pal.Up（现有语义：红 = 过高 / 低电量告警）
        dc.DrawRectangle(RenderKit.BrushOf(pal.Up), RenderKit.PenOf(pal.Surface, 1, 0.6), bg);
        dc.DrawText(ft, new Point(x + (w - ft.Width) / 2, y + (h - ft.Height) / 2));
    }

    /// <summary>1.5s 收起态小形象轻语情绪气泡（空闲或存在告警/IME轻提示/倒计时到期横幅时零占位零绘制）。</summary>
    private static void DrawCollapsedPetBubble(DrawingContext dc, Palette pal, Rect r, double y, PetBubbleSnapshot bubble)
    {
        string text = I18n.T(bubble.Text);
        if (string.IsNullOrWhiteSpace(text)) return;

        double fade = Math.Clamp(bubble.RemainingSeconds / 0.28, 0.0, 1.0);
        if (fade <= 0.02) return;

        var ft = RenderKit.Trimmed(text, 10.2, pal.Text, 176, true);
        const double h = 23, padX = 10;
        double w = Math.Max(44, ft.WidthIncludingTrailingWhitespace + padX * 2);
        double x = r.X + (r.Width - w) / 2;
        var box = SafeRect(x, y, w, h);
        double rad = pal.SquareCorners ? 4 : h / 2;

        using (dc.PushOpacity(fade))
        {
            dc.DrawRectangle(
                RenderKit.Faint(pal.Surface, 0.96),
                RenderKit.PenOf(pal.Accent, 0.95, 0.72),
                new RoundedRect(box, rad));
            dc.DrawText(ft, new Point(
                box.X + (box.Width - ft.WidthIncludingTrailingWhitespace) / 2,
                box.Y + (box.Height - ft.Height) / 2 - 0.3));
        }
    }

    // ============ 收起态装饰（参考 Vibe Island 刘海岛）============
    // 现存两元素：刘海造型 / 字母标识环。均可独立开关。
    // 左侧状态环与右侧柱状指示已于第五十七轮移除。

    /// <summary>
    /// 环中心：DecorLetters 开 → 画资源字母 C/M/G/D/B/N（参考图同款）；关 → 画矢量图标（原样）。
    /// </summary>
    private void DrawGaugeCenter(DrawingContext dc, Palette pal, Glyph icon, Res res,
        double x, double cy, double dial, Color color)
    {
        if (_decorLetters)
        {
            string letter = res switch
            {
                Res.Cpu => "C", Res.Mem => "M", Res.Gpu => "G", Res.Disk => "D",
                Res.Batt => "B", Res.Net => "N", _ => "?",
            };
            var t = RenderKit.Text(letter, dial * 0.52, color, true);
            dc.DrawText(t, new Point(x + (dial - t.Width) / 2, cy - t.Height / 2));
        }
        else
        {
            DrawIcon(dc, icon, x + (dial - 12 * 0.6) / 2, cy, color, 0.6);
        }
    }

    /// <summary>
    /// 刘海融合造型：两端上扬 + 顶部中间凹口（露出后方刘海）的胶囊形。
    /// 用 StreamGeometry 画一条闭合路径；凹口是向内的圆弧，宽度取窗口 1/3 且限幅，
    /// 太窄会像缺口、太宽会把两端"耳朵"吃掉。渲染不依赖窗口高度变化（#100 再定夺高度）。
    /// 返回 false 表示窗口太窄画不了，调用方退回普通圆角。
    /// </summary>
    private Rect _cachedNotchRect;
    private StreamGeometry? _cachedNotchBody;
    private StreamGeometry? _cachedNotchLine;

    private bool DrawNotchBody(DrawingContext dc, Palette pal, Rect r, double cy)
    {
        if (r.Width < 120 || r.Height < 26) return false;
        double h = r.Height, corner = h / 2;
        double notchW = Math.Clamp(r.Width * 0.32, 96, 150);
        double notchDepth = Math.Min(15, h * 0.34);
        double cx = r.X + r.Width / 2;
        double nl = cx - notchW / 2, nr = cx + notchW / 2;

        if (_cachedNotchBody is null || _cachedNotchLine is null || _cachedNotchRect != r)
        {
            var g = new StreamGeometry();
            using (var ctx = g.Open())
            {
                // 从左上角圆角起点出发，沿顶边 → 凹口 → 右端 → 底边 → 左端闭合。
                ctx.BeginFigure(new Point(r.X + corner, r.Y), true);
                ctx.LineTo(new Point(nl, r.Y));
                ctx.ArcTo(new Point(nr, r.Y), new Size(notchW / 2, notchDepth),
                    0, false, SweepDirection.Clockwise);
                ctx.LineTo(new Point(r.Right - corner, r.Y));
                ctx.ArcTo(new Point(r.Right, cy), new Size(corner, corner), 0, false, SweepDirection.Clockwise);
                ctx.ArcTo(new Point(r.Right - corner, r.Bottom), new Size(corner, corner), 0, false, SweepDirection.Clockwise);
                ctx.LineTo(new Point(r.X + corner, r.Bottom));
                ctx.ArcTo(new Point(r.X, cy), new Size(corner, corner), 0, false, SweepDirection.Clockwise);
                ctx.ArcTo(new Point(r.X + corner, r.Y), new Size(corner, corner), 0, false, SweepDirection.Clockwise);
                ctx.EndFigure(true);
            }
            var notchLine = new StreamGeometry();
            using (var nx = notchLine.Open())
            {
                nx.BeginFigure(new Point(nl, r.Y + 0.5), false);
                nx.ArcTo(new Point(nr, r.Y + 0.5), new Size(notchW / 2, notchDepth),
                    0, false, SweepDirection.Clockwise);
                nx.EndFigure(false);
            }
            _cachedNotchRect = r;
            _cachedNotchBody = g;
            _cachedNotchLine = notchLine;
        }
        dc.DrawGeometry(RenderKit.Faint(pal.Surface, 1.0), RenderKit.PenOf(pal.Rim, 1.2, 0.85), _cachedNotchBody);
        dc.DrawGeometry(null, RenderKit.PenOf(pal.TextDim, 1, 0.7), _cachedNotchLine);
        // 高光只画在两端"耳朵"上，不盖住凹口（原来整条高光矩形会把凹口糊平）
        double ear = (r.Width - notchW) / 2 - corner;
        if (ear > 4)
        {
            dc.DrawRectangle(RenderKit.Faint(Colors.White, 0.035), null,
                new RoundedRect(SafeRect(r.X + 1, r.Y + 1, ear, r.Height * 0.34), corner - 1));
            dc.DrawRectangle(RenderKit.Faint(Colors.White, 0.035), null,
                new RoundedRect(SafeRect(r.Right - 1 - ear, r.Y + 1, ear, r.Height * 0.34), corner - 1));
        }
        return true;
    }

    // ============ 信息胶囊（combo）布局 ============
    // 和时钟一样：测量与绘制**共用** LayoutCombo 算出的数字。之前两边各写一遍公式，
    // 和时钟出框是同一种病（宽度测量靠手算魔数：24 / 30 / 58 …，和实际绘制对不上）。
    private const double ComboPadX = 16;       // 胶囊左右内边距（与实机截图及 Windows 版一致）
    // 收起态三个视图共用同一套图标槽尺寸与组间距 —— 风格统一的基础。
    private const double CompactIconBox = 12 * 0.9, CompactIconGap = 4, CompactTempGap = 10;
    /// <summary>温度数值的最小占位宽度。</summary>
    private const double TempValueMinW = 21;
    /// <summary>收起态分组之间的分隔留白（dash / combo 共用）。</summary>
    private const double CompactGroupGap = 11;

    private static readonly Color ThermalCoolC = Color.FromRgb(0x2F, 0xD0, 0x6B);
    private static readonly Color ThermalWarmC = Color.FromRgb(0xF5, 0xC2, 0x42);
    private static readonly Color ThermalHotC = Color.FromRgb(0xFF, 0x45, 0x3A);
    private static readonly Color NetDownArrowC = Color.FromRgb(0x2F, 0xD0, 0x6B);
    private static readonly Color NetUpArrowC = Color.FromRgb(0xFF, 0x3B, 0x5C);

    /// <summary>温度分级配色：≤60° 绿色 / 60°–90° 黄色 / ≥90° 红色。</summary>
    private static Color ComboTempColor(double temp, Palette pal)
    {
        Color raw = temp >= 90 ? ThermalHotC : temp > 60 ? ThermalWarmC : ThermalCoolC;
        return ReadableCached(raw, pal);
    }

    private struct ComboStyle
    {
        public double FigureFont;    // 占用/温度字号
        public double Dial;          // 字母环直径
        public double DialGap;       // 环 → 数值
        public double GaugeGap;      // 环组之间
        public double ClockGap;      // 时间后留白
        public bool ClockStrong;     // 时间是否粗体
        public bool FigureResColor;  // 占用数值是否用资源色
    }

    private ComboStyle CurrentComboStyle => _comboNumericHero
        ? new ComboStyle
        {
            FigureFont = 13.5, Dial = 22, DialGap = 5, GaugeGap = 10, ClockGap = 12,
            ClockStrong = false, FigureResColor = false,
        }
        : new ComboStyle
        {
            FigureFont = FontValue, Dial = 20, DialGap = 4, GaugeGap = 10, ClockGap = 12,
            ClockStrong = true, FigureResColor = true,
        };

    /// <summary>信息胶囊的版式（1:1 对齐实机截图：03:08 [C]% [M]% [G]% │ [C]° [G]° [D]% │ ↓ 6.1K ↑ 120.5K）。</summary>
    private sealed class ComboLayout
    {
        public FormattedText Clock = null!;
        public FormattedText NetDownArrow = null!, NetDownVal = null!, NetUpArrow = null!, NetUpVal = null!;
        public double NetDownValSlotW, NetUpValSlotW;
        public readonly List<(Glyph Icon, Res Res, double Share, Color RingColor, FormattedText Figure, double FigureSlotW)> LeftRings = new();
        public readonly List<(Glyph Icon, Res Res, double Share, Color RingColor, FormattedText Figure, double FigureSlotW)> MidRings = new();
        public ComboStyle Style;

        public const double NetArrowGap = 4;
        public const double NetPairGap = 8;

        public double ClockW => Clock.WidthIncludingTrailingWhitespace;
        public double ClockGap => Style.ClockGap;
        public double DialGap => Style.DialGap;
        public double GaugeGap => Style.GaugeGap;
        public double Dial => Style.Dial;

        private double MeasureGroup(List<(Glyph Icon, Res Res, double Share, Color RingColor, FormattedText Figure, double FigureSlotW)> list)
            => list.Count == 0 ? 0
                : list.Sum(g => Dial + DialGap + g.FigureSlotW + GaugeGap) - GaugeGap;

        public double LeftRingsW => MeasureGroup(LeftRings);
        public double MidRingsW => MeasureGroup(MidRings);

        public double NetW => NetDownArrow.WidthIncludingTrailingWhitespace + NetArrowGap + NetDownValSlotW
            + NetPairGap
            + NetUpArrow.WidthIncludingTrailingWhitespace + NetArrowGap + NetUpValSlotW;

        public double ContentW => ClockW
            + (LeftRings.Count > 0 ? ClockGap + LeftRingsW : 0)
            + (MidRings.Count > 0 ? CompactGroupGap * 2 + MidRingsW : 0)
            + CompactGroupGap * 2 + NetW;
        public double CapsuleW => ContentW + ComboPadX * 2;
    }

    private ComboLayout LayoutCombo(Palette pal)
    {
        var snap = Snapshot;
        var style = CurrentComboStyle;
        var l = new ComboLayout { Style = style };
        l.Clock = RenderKit.Text(DateTime.Now.ToString("HH:mm"), FontValue,
            style.ClockStrong ? pal.Text : pal.TextDim, style.ClockStrong);

        double minPctSlot = Math.Ceiling(RenderKit.Text("9%", style.FigureFont, pal.Text, true).WidthIncludingTrailingWhitespace);
        double minTempSlot = Math.Ceiling(RenderKit.Text("88°", style.FigureFont, pal.Text, true).WidthIncludingTrailingWhitespace);
        double minSpeedSlot = Math.Ceiling(RenderKit.Text("99.9K", style.FigureFont, pal.Text, true).WidthIncludingTrailingWhitespace);

        string dn = MonitorSnapshot.FormatSpeedFixed(snap?.DownloadSpeed ?? 0).Trim();
        string up = MonitorSnapshot.FormatSpeedFixed(snap?.UploadSpeed ?? 0).Trim();
        l.NetDownArrow = RenderKit.Text("↓", style.FigureFont, ReadableCached(NetDownArrowC, pal), true);
        l.NetDownVal = RenderKit.Text(dn, style.FigureFont, pal.Text, true);
        l.NetDownValSlotW = Math.Max(l.NetDownVal.WidthIncludingTrailingWhitespace, minSpeedSlot);
        l.NetUpArrow = RenderKit.Text("↑", style.FigureFont, ReadableCached(NetUpArrowC, pal), true);
        l.NetUpVal = RenderKit.Text(up, style.FigureFont, pal.Text, true);
        l.NetUpValSlotW = Math.Max(l.NetUpVal.WidthIncludingTrailingWhitespace, minSpeedSlot);

        if (snap is not null)
        {
            void AddUsageRing(List<(Glyph, Res, double, Color, FormattedText, double)> target, Glyph icon, Res res, double usage)
            {
                Color rc = ResColor(res, pal);
                Color figC = style.FigureResColor ? rc : RenderKit.LevelColor(usage, pal.Text, pal);
                var fig = RenderKit.Text($"{Math.Round(usage)}%", style.FigureFont, figC, true);
                double share = usage > 0 ? Math.Max(usage / 100.0, 0.05) : 0;
                target.Add((icon, res, share, rc, fig, Math.Max(fig.WidthIncludingTrailingWhitespace, minPctSlot)));
            }

            void AddTempRing(Glyph icon, Res res, double? temp)
            {
                if (temp is not { } tv || tv <= 0) return;
                Color tc = ComboTempColor(tv, pal);
                var fig = RenderKit.Text($"{Math.Round(tv)}°", style.FigureFont, tc, true);
                l.MidRings.Add((icon, res, Math.Clamp(tv / 100.0, 0.06, 1.0), tc, fig,
                    Math.Max(fig.WidthIncludingTrailingWhitespace, minTempSlot)));
            }

            // ① 左组：CPU / 内存 / GPU / 硬盘 占用环（C% / M% / G% / D%）
            AddUsageRing(l.LeftRings, Glyph.Cpu, Res.Cpu, snap.CpuUsage);
            AddUsageRing(l.LeftRings, Glyph.Mem, Res.Mem, snap.MemoryUsagePercent);
            AddUsageRing(l.LeftRings, Glyph.Gpu, Res.Gpu, snap.GpuUsage);
            AddUsageRing(l.LeftRings, Glyph.Disk, Res.Disk, snap.DiskUsagePercent);

            // ② 中组：CPU 温度环 + GPU 温度环 + 硬盘温度环 + 电池状态环（C° / G° / D° / B%⚡）
            AddTempRing(Glyph.Cpu, Res.Cpu, snap.CpuTemp);
            AddTempRing(Glyph.Gpu, Res.Gpu, snap.GpuTemp);
            AddTempRing(Glyph.Ssd, Res.Disk, snap.SsdTemp);
            if (snap.BatteryPercent is { } bpVal)
            {
                int pct = (int)Math.Round(Math.Clamp(bpVal, 0, 100));
                bool charging = snap.BatteryCharging;
                Color rc = charging
                    ? ReadableCached(ThermalCoolC, pal)
                    : pct <= 20 ? pal.Up
                    : pct <= 40 ? pal.Warning
                    : ResColor(Res.Batt, pal);
                Color figC = charging
                    ? ReadableCached(ThermalCoolC, pal)
                    : pct <= 20 ? pal.Up
                    : (style.FigureResColor ? rc : pal.Text);
                string label = charging ? $"{pct}%⚡" : $"{pct}%";
                var fig = RenderKit.Text(label, style.FigureFont, figC, true);
                l.MidRings.Add((Glyph.Battery, Res.Batt, Math.Clamp(pct / 100.0, 0.05, 1.0), rc, fig,
                    Math.Max(fig.WidthIncludingTrailingWhitespace, minPctSlot)));
            }
        }
        return l;
    }

    /// <summary>信息胶囊所需宽度（宿主用它设置窗口大小）。</summary>
    public double MeasureComboWidth() => LayoutCombo(Palette).CapsuleW;

    /// <summary>信息胶囊：03:08 [C]% [M]% [G]% │ [C]° [G]° [D]% │ ↓ 6.1K ↑ 120.5K（与 Windows 版 1:1 像素对齐）。</summary>
    private void DrawCombo(DrawingContext dc, Palette pal, Rect r, double cy)
    {
        var L = LayoutCombo(pal);
        if (Snapshot is null) return;
        double x = r.X + (r.Width - L.ContentW) / 2;

        void Divider()
            => dc.DrawLine(RenderKit.PenOf(pal.Hairline, 1, 0.78),
                new Point(x + CompactGroupGap, cy - 9), new Point(x + CompactGroupGap, cy + 9));
        void Gap() { Divider(); x += CompactGroupGap * 2; }

        void DrawRingGroup(List<(Glyph Icon, Res Res, double Share, Color RingColor, FormattedText Figure, double FigureSlotW)> list)
        {
            for (int i = 0; i < list.Count; i++)
            {
                var g = list[i];
                RenderKit.Ring(dc, new Point(x + L.Dial / 2, cy), L.Dial, 2.3, g.Share, pal.Track, g.RingColor);
                DrawGaugeCenter(dc, pal, g.Icon, g.Res, x, cy, L.Dial, g.RingColor);
                x += L.Dial + L.DialGap;
                dc.DrawText(g.Figure, new Point(x, cy - g.Figure.Height / 2));
                x += g.FigureSlotW;
                if (i < list.Count - 1) x += L.GaugeGap;
            }
        }

        // ① 时间
        dc.DrawText(L.Clock, new Point(x, cy - L.Clock.Height / 2));
        x += L.ClockW;

        // ② 左组（C% / M% / G%）
        if (L.LeftRings.Count > 0)
        {
            x += L.ClockGap;
            DrawRingGroup(L.LeftRings);
        }

        // ③ 中组（C° / G° / D%）
        if (L.MidRings.Count > 0)
        {
            Gap();
            DrawRingGroup(L.MidRings);
        }

        // ④ 右组（绿↓ / 红↑ + 纯白速率）
        Gap();
        dc.DrawText(L.NetDownArrow, new Point(x, cy - L.NetDownArrow.Height / 2));
        x += L.NetDownArrow.WidthIncludingTrailingWhitespace + ComboLayout.NetArrowGap;
        double dnOffset = L.NetDownValSlotW - L.NetDownVal.WidthIncludingTrailingWhitespace;
        dc.DrawText(L.NetDownVal, new Point(x + dnOffset, cy - L.NetDownVal.Height / 2));
        x += L.NetDownValSlotW + ComboLayout.NetPairGap;

        dc.DrawText(L.NetUpArrow, new Point(x, cy - L.NetUpArrow.Height / 2));
        x += L.NetUpArrow.WidthIncludingTrailingWhitespace + ComboLayout.NetArrowGap;
        double upOffset = L.NetUpValSlotW - L.NetUpVal.WidthIncludingTrailingWhitespace;
        dc.DrawText(L.NetUpVal, new Point(x + upOffset, cy - L.NetUpVal.Height / 2));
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

    private global::Avalonia.Media.Imaging.Bitmap? ResolveMediaArtwork(byte[]? bytes)
    {
        if (ReferenceEquals(bytes, _mediaArtBytes)) return _mediaArtBmp;
        _mediaArtBytes = bytes;
        try { _mediaArtBmp?.Dispose(); } catch { }
        _mediaArtBmp = null;
        if (bytes is { Length: > 0 })
        {
            try
            {
                using var ms = new MemoryStream(bytes);
                _mediaArtBmp = new global::Avalonia.Media.Imaging.Bitmap(ms);
            }
            catch { _mediaArtBmp = null; }
        }
        return _mediaArtBmp;
    }

    /// <summary>展开态媒体播放页（对齐 Windows v1.3.5 Studio 卡片：黑胶/封面 + 状态微标 + 独立歌词微卡 + 全宽 24 段频谱 + 时间轴与控制圆钮）。</summary>
    private void DrawMediaPage(DrawingContext dc, Palette pal, Rect r, double y0)
    {
        _mediaPrevBtn = _mediaPlayBtn = _mediaNextBtn = _mediaSeekRect = default;
        var m = Media;
        double cardH = Math.Max(164, r.Bottom - y0 - 12);
        var cardRect = SafeRect(r.X + 14, y0 + 2, Math.Max(160, r.Width - 28), cardH);
        dc.DrawRectangle(
            RenderKit.Faint(pal.Elevated, pal.IsDark ? 0.72 : 0.88),
            RenderKit.PenOf(pal.Rim, 0.85, pal.IsDark ? 0.58 : 0.72),
            new RoundedRect(cardRect, 14));

        double coverSize = Math.Clamp(Math.Min(136, cardH - 36), 104, 136);
        double cx = cardRect.X + 16;
        double cy = cardRect.Y + (cardRect.Height - coverSize) / 2;
        var coverBox = SafeRect(cx, cy, coverSize, coverSize);
        dc.DrawRectangle(RenderKit.Faint(pal.Accent, pal.IsDark ? 0.16 : 0.12), null,
            new RoundedRect(SafeRect(cx - 3, cy - 3, coverSize + 6, coverSize + 6), 18));

        var artBmp = ResolveMediaArtwork(m.ArtworkBytes);
        if (artBmp is not null)
        {
            using (dc.PushClip(new RoundedRect(coverBox, 15)))
                dc.DrawImage(artBmp, coverBox);
            dc.DrawRectangle(null, RenderKit.PenOf(pal.Rim, 1, 0.55), new RoundedRect(coverBox, 15));
        }
        else
        {
            // 深炭黑黑胶唱片同心纹路（深浅主题均清晰高质感）
            var sleeve = pal.IsDark ? Color.FromRgb(0x16, 0x1A, 0x24) : Color.FromRgb(0x1F, 0x26, 0x35);
            dc.DrawRectangle(RenderKit.BrushOf(sleeve), RenderKit.PenOf(pal.Rim, 1, 0.45), new RoundedRect(coverBox, 15));
            var diskC = new Point(cx + coverSize / 2, cy + coverSize / 2);
            double diskR = coverSize * 0.37;
            dc.DrawEllipse(RenderKit.BrushOf(Color.FromRgb(0x0E, 0x11, 0x18)),
                RenderKit.PenOf(Color.FromArgb(60, 255, 255, 255), 1.0), diskC, diskR, diskR);
            dc.DrawEllipse(null, RenderKit.PenOf(Color.FromArgb(26, 255, 255, 255), 0.9), diskC, diskR * 0.78, diskR * 0.78);
            dc.DrawEllipse(null, RenderKit.PenOf(Color.FromArgb(20, 255, 255, 255), 0.8), diskC, diskR * 0.56, diskR * 0.56);
            dc.DrawEllipse(RenderKit.Faint(pal.Accent, 0.92), null, diskC, diskR * 0.30, diskR * 0.30);
            dc.DrawEllipse(RenderKit.BrushOf(Color.FromRgb(0x12, 0x16, 0x20)), null, diskC, 4.0, 4.0);
        }

        if (m.HasMedia)
        {
            string bLabel = m.IsPlaying ? "播放中" : "已暂停";
            var bFt = RenderKit.Text(bLabel, 8.5, Colors.White, true);
            double bw = bFt.WidthIncludingTrailingWhitespace + 16;
            var bRect = SafeRect(coverBox.Right - bw - 6, coverBox.Bottom - 22, bw, 16);
            dc.DrawRectangle(RenderKit.Faint(Colors.Black, 0.62), null, new RoundedRect(bRect, 8));
            var dotCol = m.IsPlaying ? Color.FromRgb(0x3F, 0xC1, 0x5E) : Color.FromRgb(0x94, 0xA3, 0xB8);
            dc.DrawEllipse(RenderKit.BrushOf(dotCol), null, new Point(bRect.X + 7, bRect.Y + 8), 2.4, 2.4);
            dc.DrawText(bFt, new Point(bRect.X + 12, bRect.Y + (16 - bFt.Height) / 2));
        }

        double tx = cx + coverSize + 18;
        double tw = Math.Max(100, cardRect.Right - 16 - tx);
        double ctrlY = cardRect.Bottom - 36;
        double seekY = ctrlY - 22;
        double ty = cardRect.Y + 12;

        // 来源标签胶囊
        var appTxt = string.IsNullOrEmpty(m.AppName)
            ? RenderKit.Text("系统媒体控制", 9.5, pal.Accent, true)
            : RenderKit.Trimmed(m.AppName, 9.5, pal.Accent, Math.Max(40, tw - 14), true);
        var pill = SafeRect(tx, ty, appTxt.WidthIncludingTrailingWhitespace + 14, 18);
        dc.DrawRectangle(RenderKit.Faint(pal.Accent, 0.16), RenderKit.PenOf(pal.Accent, 0.7, 0.35), new RoundedRect(pill, 9));
        dc.DrawText(appTxt, new Point(tx + 7, ty + (18 - appTxt.Height) / 2));
        ty += 22;

        string title = m.HasMedia && !string.IsNullOrEmpty(m.Title) ? m.Title : I18n.T("暂无正在播放的媒体");
        string artist = m.HasMedia && !string.IsNullOrEmpty(m.Artist)
            ? (string.IsNullOrEmpty(m.Album) ? m.Artist : $"{m.Artist} · {m.Album}")
            : I18n.T("打开 Apple Music / Spotify / 浏览器播放音频后自动同步");
        dc.DrawText(RenderKit.Trimmed(title, 16, pal.Text, tw, true), new Point(tx, ty));
        ty += 21;
        dc.DrawText(RenderKit.Trimmed(artist, 11.2, pal.TextDim, tw, false), new Point(tx, ty));
        ty += 17;

        // 独立同步歌词微卡片
        bool hasLyric = m.HasMedia && !string.IsNullOrWhiteSpace(m.LyricCurrent);
        if (hasLyric)
        {
            string second = !string.IsNullOrWhiteSpace(m.LyricTrans) ? m.LyricTrans : m.LyricNext;
            bool hasSecond = !string.IsNullOrWhiteSpace(second);
            double lH = hasSecond ? 38 : 23;
            var lRect = SafeRect(tx, ty, tw, lH);
            dc.DrawRectangle(RenderKit.Faint(pal.Surface, pal.IsDark ? 0.56 : 0.82),
                RenderKit.PenOf(pal.Rim, 0.7, 0.45), new RoundedRect(lRect, 8));
            dc.DrawRectangle(RenderKit.BrushOf(pal.Accent), null,
                new RoundedRect(SafeRect(lRect.X + 4, lRect.Y + 4, 2.5, lH - 8), 1.25));
            var l1 = RenderKit.Trimmed(m.LyricCurrent, 11, pal.Accent, tw - 18, true);
            dc.DrawText(l1, new Point(lRect.X + 12, lRect.Y + (hasSecond ? 3 : (lH - l1.Height) / 2)));
            if (hasSecond)
                dc.DrawText(RenderKit.Trimmed(second, 9.6, pal.TextTertiary, tw - 18, false), new Point(lRect.X + 12, lRect.Y + 20));
            ty += lH + 6;
        }

        // 全宽 24 段插值频谱柱（与进度条右对齐）
        double availSpecH = Math.Max(12, Math.Min(hasLyric ? 20 : 30, seekY - ty - 8));
        if (availSpecH >= 12)
        {
            const int nVis = 24;
            const double bGap = 3.0;
            double barW = Math.Max(2.5, (tw - bGap * (nVis - 1)) / nVis);
            double specY = seekY - availSpecH - 8;
            var bars = AudioBars;
            var trBrush = RenderKit.Faint(pal.Track, pal.IsDark ? 0.34 : 0.45);
            for (int i = 0; i < nVis; i++)
            {
                double raw = 0.16;
                if (m.IsPlaying && bars is { Length: > 0 })
                {
                    double pos = bars.Length > 1 ? i * (bars.Length - 1.0) / (nVis - 1.0) : 0;
                    int i0 = (int)pos;
                    int i1 = Math.Min(bars.Length - 1, i0 + 1);
                    double f = pos - i0;
                    raw = Math.Clamp(bars[i0] * (1 - f) + bars[i1] * f, 0.10, 1.0);
                }
                double bh = Math.Max(3, raw * availSpecH);
                double bx = tx + i * (barW + bGap);
                dc.DrawRectangle(trBrush, null, new RoundedRect(SafeRect(bx, specY, barW, availSpecH), barW / 2));
                dc.DrawRectangle(RenderKit.Faint(pal.Accent, m.IsPlaying ? 0.65 + 0.35 * raw : 0.38), null,
                    new RoundedRect(SafeRect(bx, specY + availSpecH - bh, barW, bh), barW / 2));
            }
        }

        // 可点击拖动播放进度条 + 液态玻璃滑块 + 时间戳
        double mediaGlassGain = LiquidGlassStyle.GainOf(_glassReflection, pal.SquareCorners);
        double frac = m.DurationSeconds > 1 ? Math.Clamp(m.PositionSeconds / m.DurationSeconds, 0, 1) : 0;
        _mediaSeekRect = SafeRect(tx, seekY, tw, 4.5);
        dc.DrawRectangle(RenderKit.BrushOf(pal.Track), null, new RoundedRect(_mediaSeekRect, 2.2));
        if (frac > 0.005)
            dc.DrawRectangle(RenderKit.BrushOf(pal.Accent), null, new RoundedRect(SafeRect(tx, seekY, Math.Max(4, tw * frac), 4.5), 2.2));
        if (m.DurationSeconds > 1 && mediaGlassGain > 0.02)
        {
            double thumbX = tx + tw * frac;
            var thumbBox = SafeRect(thumbX - 6.5, seekY - 2.25, 13, 9);
            RenderKit.DrawGlassLens(dc, thumbBox, 4.5, pal, Colors.White, pal.IsDark ? 0.30 : 0.65, pal.Accent, mediaGlassGain, rimThickness: 1.0);
        }
        static string FmtSec(double s)
        {
            if (!double.IsFinite(s) || s < 0) s = 0;
            var ts = TimeSpan.FromSeconds(s);
            return ts.TotalHours >= 1 ? $"{(int)ts.TotalHours}:{ts.Minutes:D2}:{ts.Seconds:D2}" : $"{ts.Minutes}:{ts.Seconds:D2}";
        }
        var pFt = RenderKit.Text(FmtSec(m.PositionSeconds), 9.5, pal.TextTertiary);
        var dFt = RenderKit.Text(m.DurationSeconds > 1 ? FmtSec(m.DurationSeconds) : "--:--", 9.5, pal.TextTertiary);
        dc.DrawText(pFt, new Point(tx, seekY + 6));
        dc.DrawText(dFt, new Point(tx + tw - dFt.WidthIncludingTrailingWhitespace, seekY + 6));

        // 播放控制按钮：上一曲 / 播放暂停 / 下一曲（液态玻璃弹性鼓起镜片）
        Rect MediaBtn(int idx, double bx, double by, double bw, double bh, string glyph, bool primary)
        {
            var hitBox = SafeRect(bx, by, bw, bh);
            var g = _macMediaPress[idx].Geometry(primary, mediaGlassGain <= 0.02);
            double dw = bw * g.ScaleX, dh = bh * g.ScaleY;
            var drawBox = SafeRect(bx + (bw - dw) * 0.5, by + (bh - dh) * 0.5, dw, dh);
            if (primary)
                dc.DrawRectangle(RenderKit.Faint(pal.Accent, 0.20 + 0.10 * g.Pressure), null,
                    new RoundedRect(SafeRect(drawBox.X - 3, drawBox.Y - 3, drawBox.Width + 6, drawBox.Height + 6), (drawBox.Height + 6) / 2));
            if (mediaGlassGain > 0.02)
            {
                RenderKit.DrawGlassLens(dc, drawBox, drawBox.Height / 2, pal,
                    primary ? pal.Accent : pal.Surface,
                    primary ? 0.88 : (pal.IsDark ? 0.76 : 0.92),
                    primary ? Colors.White : pal.Accent,
                    primary ? Math.Min(1.15, mediaGlassGain * 1.2) : mediaGlassGain,
                    pressure: (primary ? 0.20 : 0.05) + 0.80 * g.Pressure,
                    rimThickness: primary ? 1.15 : 0.95);
            }
            else
            {
                dc.DrawRectangle(primary ? RenderKit.BrushOf(pal.Accent) : RenderKit.Faint(pal.Surface, pal.IsDark ? 0.72 : 0.95),
                    primary ? null : RenderKit.PenOf(pal.Rim, 0.9, 0.6), new RoundedRect(drawBox, drawBox.Height / 2));
            }
            var gt = RenderKit.Text(glyph, (primary ? 13.5 : 11.5) * g.GlyphScale, primary ? Colors.White : pal.Text, true);
            dc.DrawText(gt, new Point(drawBox.X + (drawBox.Width - gt.WidthIncludingTrailingWhitespace) / 2, drawBox.Y + (drawBox.Height - gt.Height) / 2));
            return hitBox;
        }
        double midBtnX = tx + tw / 2;
        _mediaPrevBtn = MediaBtn(0, midBtnX - 74, ctrlY + 2, 34, 30, "⏮", false);
        _mediaPlayBtn = MediaBtn(1, midBtnX - 22, ctrlY, 44, 34, m.IsPlaying ? "⏸" : "▶", true);
        _mediaNextBtn = MediaBtn(2, midBtnX + 40, ctrlY + 2, 34, 30, "⏭", false);
    }

    /// <summary>
    /// 屏幕页：显示器控制。布局对齐参考界面（LunarCN 主窗口）的**纵向流式卡片**：
    ///   卡片头（行首图标 + 名称 / 副标题）→ 每个控制项独占一行（行首图标 + 标签 + 滑轨 + 数值）
    ///   → 开关行 → 状态行 → 可展开的「设置与预设」。面板宽 560（参考是 698），高度按内容自适应。
    /// 配色沿用主题 token，不照搬参考图的浅色。
    /// </summary>
    /// <summary>单张外接屏卡片高度（DrawScreensPage 与 MeasureScreensHeight 共用，杜绝两处高度计算漂移）。</summary>
    private double ExternalScreenCardHeight(DdcScreen s, bool hasBuiltin)
    {
        const double cardPad = 16, rowH = 34;
        double card = 38 + 2 + rowH;                 // 头 + 亮度
        card += 28;                                  // 亮度范围（三档分段）
        card += rowH;                                // 对比度
        if (hasBuiltin) card += rowH;                // 跟随开关
        card += rowH;                                // 音量
        if (s.Mute is not null) card += rowH;        // 静音开关
        card += 24 + 3 * 30 + 38;                    // 颜色标题 + 三条 RGB 滑条 + 重置按钮
        card += ScreenColorTempValues.TryGetValue(s.Id, out var presets) && presets.Length > 0 ? 28 : 24; // 色温档位行或自动色温单独行
        card += 30 + 30;                             // 状态行 + 折叠行
        if (ScreenSettingsOpen.Contains(s.Id)) card += 32; // 展开后的预设保存行
        return card + cardPad - 4;
    }

    private void DrawScreensPage(DrawingContext dc, Palette pal, Rect r, double y0)
    {
        ScreenBrightnessBars.Clear(); ScreenContrastBars.Clear(); ScreenVolumeBars.Clear();
        ScreenFollowToggles.Clear(); ScreenPresetSaveButtons.Clear(); ScreenPresetRestoreButtons.Clear();
        ScreenRetryButtons.Clear(); ScreenMuteToggles.Clear();
        ScreenSettingsRows.Clear(); ScreenRangeOptions.Clear();
        ScreenRgbBars.Clear(); ScreenColorResetButtons.Clear();
        ScreenAutoColorToggles.Clear(); ScreenColorTempOptions.Clear();
        BuiltinToggleButton = default; BuiltinKeepButton = default; ScreensFooterHint = default;

        double x = r.X + 20, w = r.Width - 40, y = y0;
        const double cardPad = 16, cardGap = 12, radius = 12, iconBox = 14, iconGap = 8, rowH = 34;
        double labelColW = Math.Ceiling(RenderKit.Text("显示器音量", 11, pal.Text).WidthIncludingTrailingWhitespace) + 16;

        if (Screens.Count == 0 && !BuiltinOff)
        {
            var t = RenderKit.Text("未检测到屏幕控制通道（随包工具缺失或非 Apple Silicon）", 11, pal.TextDim);
            dc.DrawText(t, new Point(x, y + 30));
            return;
        }

        // ---------- 共用绘制件 ----------
        void Card(double cy, double ch)
            => dc.DrawRectangle(RenderKit.BrushOf(pal.Elevated), RenderKit.PenOf(pal.Rim, 1, 0.55),
                 new RoundedRect(SafeRect(x, cy, w, ch), radius));

        double ScreenCardHeight(DdcScreen s, bool hasBuiltin) => ExternalScreenCardHeight(s, hasBuiltin);

        // 卡片头：行首图标（强调色）+ 名称 / 副标题。返回内容起始 y。
        double CardHead(double cy, Glyph g, string name, string sub)
        {
            double iy = cy + cardPad;
            DrawIcon(dc, g, x + cardPad, iy + 8, pal.Accent, 1.2);
            double tx = x + cardPad + iconBox + iconGap;
            dc.DrawText(RenderKit.Trimmed(name, 12.5, pal.Text, w - 2 * cardPad - 40, true), new Point(tx, iy - 3));
            dc.DrawText(RenderKit.Trimmed(sub, 9.5, pal.TextTertiary, w - 2 * cardPad - 40, false), new Point(tx, iy + 16));
            return iy + 38;
        }

        // 一行滑块：行首图标 + 标签 ·············· 滑轨 ······●······ 数值
        // 对齐参考图：滑轨有**刻度点**，滑块是**圆钮**（不是纯色填充条）。
        // 不支持的项：不画滑轨，数值处显示"不支持"，不返回热区。
        Rect Slider(double sy, Glyph g, string label, int pct,
                    bool loaded = true, bool ok = true, bool paused = false, (int min, int max)? range = null)
        {
            double ly = sy + 3;
            DrawIcon(dc, g, x + cardPad + 1, ly + 6, ok ? pal.TextDim : pal.TextTertiary, 1.0);
            double lx = x + cardPad + iconBox + iconGap;
            dc.DrawText(RenderKit.Text(label, 11, ok ? pal.Text : pal.TextTertiary), new Point(lx, ly - 1));
            // 标签列宽按最长标签（"显示器音量"）实测，滑轨起点统一 → 三行的滑轨左对齐
            double bx = lx + labelColW, bw = w - (bx - x) - cardPad - 52;
            double by = sy + 6, barH = 4;
            double kx0 = bx + 6, kx1 = bx + bw - 6;      // 圆钮可活动范围（两端各留 6）

            dc.DrawRectangle(RenderKit.BrushOf(pal.Track), null, new RoundedRect(SafeRect(bx, by, bw, barH), 2));
            if (ok)
            {
                // 范围外压暗（告诉用户"这里写不进去"）
                if (range is { } rg)
                {
                    if (rg.min > 0)
                        dc.DrawRectangle(RenderKit.Faint(pal.Surface, 0.55), null,
                            new RoundedRect(SafeRect(bx, by, Math.Max(1, bw * rg.min / 100.0), barH), 2));
                    if (rg.max < 100)
                        dc.DrawRectangle(RenderKit.Faint(pal.Surface, 0.55), null,
                            new RoundedRect(SafeRect(bx + bw * rg.max / 100.0, by, Math.Max(1, bw * (100 - rg.max) / 100.0), barH), 2));
                }
                double f = Math.Clamp(pct / 100.0, 0, 1);
                if (loaded && f > 0.002)
                    dc.DrawRectangle(RenderKit.BrushOf(paused ? pal.Warning : pal.Accent), null,
                        new RoundedRect(SafeRect(bx, by, Math.Max(3, (kx0 - bx) + (kx1 - kx0) * f), barH), 2));
            }
            // 刻度点（参考图同款：轨道下方一排小点）
            for (int i = 1; i < 20; i++)
                dc.DrawEllipse(RenderKit.BrushOf(pal.TextTertiary), null, new Point(bx + bw * i / 20.0, by + barH + 5), 0.8, 0.8);

            if (!ok)
            {
                dc.DrawText(RenderKit.Text("不支持", 11, pal.TextTertiary, true), new Point(bx + bw + 10, ly - 1));
                return default;
            }
            if (loaded)
            {
                double kx = kx0 + (kx1 - kx0) * Math.Clamp(pct / 100.0, 0, 1);
                double ky = by + barH / 2;
                dc.DrawEllipse(RenderKit.BrushOf(pal.Elevated), null, new Point(kx, ky), 9, 9);    // 圆钮外圈：与卡片底色同色，盖住轨道
                dc.DrawEllipse(RenderKit.BrushOf(paused ? pal.Warning : pal.Text), null, new Point(kx, ky), 6.5, 6.5);
            }
            dc.DrawText(RenderKit.Text(loaded ? $"{pct}%" : "--", 11, paused ? pal.Warning : pal.Text, true),
                new Point(bx + bw + 10, ly - 1));
            return SafeRect(bx, by - 10, bw, barH + 22);
        }

        Rect Toggle(double tx, double ty, bool on, bool enabled = true)
        {
            var box = SafeRect(tx, ty, 36, 20);
            dc.DrawRectangle(RenderKit.Faint(on ? pal.Accent : pal.Track, enabled ? (on ? 0.95 : 1) : 0.4), null, new RoundedRect(box, 10));
            dc.DrawEllipse(RenderKit.BrushOf(enabled && on ? pal.Surface : enabled ? pal.Text : pal.TextTertiary), null,
                new Point(tx + (on ? 26 : 10), ty + 10), 7, 7);
            return box.Inflate(new Thickness(6, 6));
        }

        // 按钮：primary=实心；否则浅底描边（对齐参考图：主操作是灰底实心，次要操作是浅底）
        Rect Button(double bx, double by, string label, bool enabled, bool primary = false, Color? tint = null)
        {
            var t = RenderKit.Text(label, 10.5, !enabled ? pal.TextTertiary : primary ? pal.Surface : (tint ?? pal.Text), true);
            double bw = t.WidthIncludingTrailingWhitespace + 20, bh = 24;
            var box = SafeRect(bx, by, bw, bh);
            var bg = primary ? RenderKit.BrushOf(tint ?? pal.Accent) : RenderKit.Faint(tint ?? pal.Text, enabled ? 0.08 : 0.03);
            dc.DrawRectangle(bg, primary ? null : RenderKit.PenOf(pal.Rim, 1, enabled ? 0.7 : 0.3), new RoundedRect(box, 7));
            dc.DrawText(t, new Point(bx + 10, by + 4));
            return box;
        }

        bool hasBuiltinScreen = Screens.Any(s => s.Builtin);

        // ---------- 卡片 ①：内建屏 ----------
        if (hasBuiltinScreen || BuiltinOff)
        {
            double cy = y;
            Card(cy, cardPad + 38 + 2 + (hasBuiltinScreen ? rowH : 0) + 24 + cardPad);     // 先画底（含上下 cardPad，防按钮贴底边）
            double inner = CardHead(cy, Glyph.Laptop, I18n.T(BuiltinOff ? "内建屏（已关闭）" : "笔记本屏幕"),
                BuiltinOff
                    ? (BuiltinOffCountdown is { } c && c > 0 ? I18n.T($"{c} 秒后自动恢复 · 不确认会自动打开") : I18n.T("已保持关闭 · 退出或拔掉外接屏会自动恢复"))
                    : I18n.T("关闭内置屏幕后，键盘和触控板仍可使用。"));
            double by = inner + 2;
            // 内建屏的亮度滑块并入这张卡（参考图：内建屏只有一张卡，不单独再出一张）
            var builtinScreen = Screens.FirstOrDefault(t => t.Builtin);
            if (builtinScreen is { } bs)
            {
                var bset = ScreenSettings.FirstOrDefault(k => k.Uuid == bs.Uuid);
                ScreenBrightnessBars[bs.Id] = Slider(by - 4, Glyph.SunLine, "亮度", bs.Brightness,
                    bs.ValuesLoaded, bs.BrightnessOk, false, (bset?.Min ?? 0, bset?.Max ?? 100));
                by += rowH;
            }
            if (BuiltinOff)
            {
                BuiltinToggleButton = Button(x + cardPad, by, "恢复内置屏幕", true, primary: true);
                if (BuiltinOffCountdown is { } cd && cd > 0)
                    BuiltinKeepButton = Button(x + cardPad + BuiltinToggleButton.Width + 8, by, "保持关闭", true, tint: pal.Warning);
            }
            else
            {
                BuiltinToggleButton = Button(x + cardPad, by, "关闭内置屏幕", true);
            }
            y = by + 24 + cardPad + cardGap;
        }

        // ---------- 卡片 ②：每块屏 ----------
        foreach (var s in Screens)
        {
            if (s.Builtin) continue;   // 内建屏已并入顶部「笔记本屏幕」卡片
            var setting = ScreenSettings.FirstOrDefault(k => k.Uuid == s.Uuid);
            var paused = DisplayControl.PausedControls(s.Uuid);
            bool briPaused = paused.Contains(DisplayControl.VcpBrightness);
            (int min, int max) range = (setting?.Min ?? 0, setting?.Max ?? 100);
            bool settingsOpen = ScreenSettingsOpen.Contains(s.Id);
            bool follow = setting?.FollowBuiltin ?? false;

            double cy = y;
            Card(cy, ScreenCardHeight(s, hasBuiltinScreen));     // 先画底
            double inner = CardHead(cy, s.Builtin ? Glyph.Laptop : Glyph.Disk, s.Name,
                I18n.T(s.Builtin ? "内置显示器 · 系统调光" : "外接显示器 · 硬件调光"));

            // 亮度（内建屏只有这一行）
            double ry = inner + 2;
            ScreenBrightnessBars[s.Id] = Slider(ry, Glyph.SunLine, "亮度", s.Brightness,
                s.ValuesLoaded, s.BrightnessOk, briPaused, range);
            ry += rowH;

            // 亮度范围（每屏可调区间）：**提到主卡片** —— 之前藏在「设置与预设」折叠区里，
            // 用户几乎发现不了这个功能。它和亮度是直接相关的，放一起才说得通。
            if (!s.Builtin)
            {
                double lx = x + cardPad + iconBox + iconGap;
                dc.DrawText(RenderKit.Text("亮度范围", 10, pal.TextTertiary), new Point(lx, ry + 3));
                double cx = lx + 54;
                var rects = new Rect[ScreenRangeChoices.Length];
                int curIdx = RangeChoiceIndex(range.min, range.max);
                for (int i = 0; i < ScreenRangeChoices.Length; i++)
                {
                    var ch = ScreenRangeChoices[i];
                    bool sel = i == curIdx;
                    var st = RenderKit.Text(ch.name, 10, sel ? pal.Surface : pal.TextDim, sel);
                    double sw2 = st.WidthIncludingTrailingWhitespace + 14;
                    var box = SafeRect(cx, ry - 1, sw2, 21);
                    dc.DrawRectangle(sel ? RenderKit.BrushOf(pal.Accent) : RenderKit.Faint(pal.Text, 0.06),
                        sel ? null : RenderKit.PenOf(pal.Rim, 1, 0.6), new RoundedRect(box, 6));
                    dc.DrawText(st, new Point(cx + 7, ry + 2));
                    rects[i] = box; cx += sw2 + 5;
                }
                ScreenRangeOptions[s.Id] = rects;
                ry += 28;
            }

            if (!s.Builtin)
            {
                ScreenContrastBars[s.Id] = Slider(ry, Glyph.Contrast, "对比度", s.Contrast,
                    s.ValuesLoaded, s.ContrastOk, paused.Contains(DisplayControl.VcpContrast));
                ry += rowH;

                // 开关行：跟随内建屏（只有真有内建屏才有意义）
                if (hasBuiltinScreen)
                {
                    double lx = x + cardPad + iconBox + iconGap;
                    dc.DrawText(RenderKit.Text("自动亮度 · 跟随内建屏", 11, pal.Text), new Point(lx, ry + 4));
                    ScreenFollowToggles[s.Id] = Toggle(x + w - cardPad - 36, ry + 4, follow);
                    // 保留亮度滑块热区：用户手动拖动时宿主 OnSliderDragged 会自动关闭「跟随内建屏」，避免滑块看起来可拖却无响应
                    ry += rowH;
                }

                // 音量
                ScreenVolumeBars[s.Id] = Slider(ry, Glyph.Speaker, "显示器音量", s.Volume,
                    s.ValuesLoaded, s.VolumeOk, paused.Contains(DisplayControl.VcpVolume));
                ry += rowH;

                // 静音开关（VCP 141）。显示器不支持时**不显示**（不摆假控件）。
                // 数据早就读到了（DdcScreen.Mute），只是之前没画出来。
                if (s.Mute is { } mv)
                {
                    bool muted = mv == 1;   // 1=静音 2=有声（参考版 MuteState 枚举）
                    double lx2 = x + cardPad + iconBox + iconGap;
                    dc.DrawText(RenderKit.Text("静音", 11, muted ? pal.Up : pal.Text),
                        new Point(lx2, ry + 4));
                    ScreenMuteToggles[s.Id] = Toggle(x + w - cardPad - 36, ry + 4, muted);
                    ry += rowH;
                }
            }

            // ---------- 颜色设置（RGB 硬件增益 + 重置，对齐 LunarCN 功能表 M08）----------
            // 只有显示器**真的支持** RGB 增益时才显示（读不到就不显示，不摆假控件）。
            if (!s.Builtin)
            {
                // 外接屏恒显示颜色区：读不到时显示 "--"，而不是把整个功能藏起来
                // （用户就永远看不到这个功能了）。三态同其余读数。
                int rv = s.Red ?? -1, gv = s.Green ?? -1, bv = s.Blue ?? -1;
                var ct = RenderKit.Text("颜色", 10, pal.TextTertiary);
                dc.DrawText(ct, new Point(x + cardPad + iconBox + iconGap, ry + 1));
                // 「重置颜色」不在标题行：色温行的右边还有「自动色温」开关，
                // 两个右对齐控件上下只隔一行会挤在一起。重置按钮挪到 RGB 滑条之后。
                ry += 24;

                // 色温档位（显示器自带的白点预设，VCP 20）：只列显示器**实测有效**的档
                if (ScreenColorTempValues.TryGetValue(s.Id, out var presets) && presets.Length > 0)
                {
                    var boxes = new Rect[presets.Length];
                    double bx = x + cardPad + iconBox + iconGap;
                    double by = ry - 2;
                    dc.DrawText(RenderKit.Text("色温", 10, pal.TextTertiary), new Point(x + cardPad, by + 3));
                    bx += 34;
                    for (int i = 0; i < presets.Length; i++)
                    {
                        int v = presets[i];
                        bool sel = s.ColorTempPreset == v;
                        var label = RenderKit.Text(PresetLabel(v, s.ColorTempPreset == v), 10, sel ? pal.Surface : pal.TextDim, sel);
                        double bw2 = label.WidthIncludingTrailingWhitespace + 14;
                        var box = SafeRect(bx, by, bw2, 21);
                        dc.DrawRectangle(sel ? RenderKit.BrushOf(pal.Accent) : RenderKit.Faint(pal.Text, 0.06),
                            sel ? null : RenderKit.PenOf(pal.Rim, 1, 0.6), new RoundedRect(box, 6));
                        dc.DrawText(label, new Point(bx + 7, by + 3));
                        boxes[i] = box;
                        bx += bw2 + 5;
                    }
                    ScreenColorTempOptions[s.Id] = (boxes, presets);

                    // 「自动色温」开关放这一行右侧：开 = 交给显示器自己的标准白点，
                    // 关 = 下面的 RGB / 色温档由用户手动调。
                    // （放在标题行会和「重置颜色」按钮打架 —— 宽度不够。）
                    bool autoOn = IsAutoColorOn(s.Id);
                    double aw = x + w - cardPad;
                    var at = RenderKit.Text("自动色温", 10, autoOn ? pal.Accent : pal.TextTertiary);
                    dc.DrawText(at, new Point(aw - at.WidthIncludingTrailingWhitespace - 40, by + 3));
                    ScreenAutoColorToggles[s.Id] = Toggle(aw - 36, by, autoOn);
                    ry += 28;
                }
                else
                {
                    // 显示器不支持色温预设时，自动色温开关单独占一行
                    bool autoOn = IsAutoColorOn(s.Id);
                    double aw = x + w - cardPad;
                    var at = RenderKit.Text("自动色温", 10, autoOn ? pal.Accent : pal.TextTertiary);
                    dc.DrawText(at, new Point(aw - at.WidthIncludingTrailingWhitespace - 40, ry + 1));
                    ScreenAutoColorToggles[s.Id] = Toggle(aw - 36, ry - 1, autoOn);
                    ry += 24;
                }

                // 三条 RGB 滑条（复用 Slider 的样式：轨道 + 刻度点 + 圆钮）
                var bars = new Rect[3];
                var rgbVals = new[] { rv, gv, bv };
                var rgbIcons = new[] { Glyph.RgbRed, Glyph.RgbGreen, Glyph.RgbBlue };
                var rgbCols = new[] { Color.FromRgb(0xFF, 0x6B, 0x6B), Color.FromRgb(0x5A, 0xD1, 0x5A), Color.FromRgb(0x6B, 0x9C, 0xFF) };
                var rgbNames = new[] { "红", "绿", "蓝" };
                for (int i = 0; i < 3; i++)
                {
                    double sy = ry + i * 30;
                    DrawIcon(dc, rgbIcons[i], x + cardPad + 1, sy + 8, rgbCols[i], 0.9);
                    dc.DrawText(RenderKit.Text(rgbNames[i], 10, pal.TextDim), new Point(x + cardPad + 14 + 4, sy + 3));
                    double bx = x + cardPad + 40, bw = w - (bx - x) - cardPad - 46;
                    double by = sy + 4, barH = 4;
                    dc.DrawRectangle(RenderKit.BrushOf(pal.Track), null, new RoundedRect(SafeRect(bx, by, bw, barH), 2));
                    double f = rgbVals[i] < 0 ? 0 : Math.Clamp(rgbVals[i] / 100.0, 0, 1);
                    if (rgbVals[i] >= 0 && f > 0.002)
                        dc.DrawRectangle(RenderKit.BrushOf(rgbCols[i]), null,
                            new RoundedRect(SafeRect(bx, by, Math.Max(4, bw * f), barH), 2));
                    for (int t = 1; t < 20; t++)
                        dc.DrawEllipse(RenderKit.BrushOf(pal.TextTertiary), null, new Point(bx + bw * t / 20.0, by + barH + 4), 0.7, 0.7);
                    if (rgbVals[i] >= 0)
                    {
                        double kx = bx + Math.Max(6, Math.Min(bw - 6, bw * f));
                        dc.DrawEllipse(RenderKit.BrushOf(pal.Elevated), null, new Point(kx, by + barH / 2), 8, 8);
                        dc.DrawEllipse(RenderKit.BrushOf(rgbCols[i]), null, new Point(kx, by + barH / 2), 6, 6);
                    }
                    dc.DrawText(RenderKit.Text(rgbVals[i] >= 0 ? $"{rgbVals[i]}%" : "--", 10,
                        rgbVals[i] >= 0 ? pal.Text : pal.TextTertiary, true), new Point(bx + bw + 8, sy + 3));
                    bars[i] = SafeRect(bx, by - 10, bw, barH + 20);
                }
                ScreenRgbBars[s.Id] = bars;
                ry += 3 * 30;

                // 重置颜色（放在 RGB 滑条之后，不和色温行的「自动色温」开关抢位置）
                var resetBtn = Button(x + cardPad + iconBox + iconGap, ry - 2, "重置颜色", true);
                ScreenColorResetButtons[s.Id] = resetBtn;
                ry += 38;
            }

            // 状态行 + 右侧动作（参考图：左"已读取当前设置"，右是动作按钮）
            bool pausedNow = paused.Count > 0;
            string rawMsg = pausedNow
                ? "写入已暂停：显示器未确认目标值 · 检查连接线与 DDC/CI"
                : string.IsNullOrEmpty(s.Message) ? (s.ValuesLoaded ? "已读取当前设置" : "正在读取…") : s.Message;
            Color mc = pausedNow ? pal.Warning
                : (rawMsg.Contains("失败") || rawMsg.Contains("超时") || rawMsg.StartsWith("亮度：")) ? pal.Warning : pal.TextTertiary;
            double right = x + w - cardPad;
            if (pausedNow)
            {
                var rb = Button(right - 84, ry - 4, "允许重试", true, tint: pal.Warning);
                ScreenRetryButtons[s.Id] = rb; right = rb.X - 10;
            }
            else if (setting?.Brightness is { } pb0)
            {
                var rb = Button(right - 84, ry - 4, "恢复预设", true);
                ScreenPresetRestoreButtons[s.Id] = rb; right = rb.X - 6;
                var pt = RenderKit.Text($"{I18n.T("预设")} {pb0:F0}%", 9.5, pal.TextTertiary);
                right -= pt.WidthIncludingTrailingWhitespace;
                dc.DrawText(pt, new Point(right, ry + 1));
            }
            dc.DrawText(RenderKit.Trimmed(LocalizeScreenStatus(rawMsg), 10, mc, Math.Max(40, right - (x + cardPad + iconBox + iconGap) - 10), false),
                new Point(x + cardPad + iconBox + iconGap, ry + 1));
            ry += 30;

            // 「设置与预设」折叠行（参考图：› 设置与预设）
            var chevron = RenderKit.Text(settingsOpen ? "⌄" : "›", 13, pal.Accent, true);
            dc.DrawText(chevron, new Point(x + cardPad + 3, ry));
            dc.DrawText(RenderKit.Text("设置与预设", 11, pal.TextDim), new Point(x + cardPad + iconBox + iconGap - 2, ry + 3));
            ScreenSettingsRows[s.Id] = SafeRect(x + 4, ry - 6, w - 8, 28);
            ry += 30;

            if (settingsOpen)
            {
                double lx = x + cardPad + iconBox + iconGap;

                // 预设：保存 / 更新
                dc.DrawText(RenderKit.Text("预设", 10, pal.TextTertiary), new Point(lx, ry + 4));
                var saveBtn = Button(lx + 64, ry - 1, setting?.Brightness is null ? "保存当前为预设" : "更新预设", s.ValuesLoaded);
                ScreenPresetSaveButtons[s.Id] = saveBtn;
                var tip = RenderKit.Trimmed(I18n.T("保存亮度 / 对比度 / 音量的当前设备值"), 9.5, pal.TextTertiary,
                    Math.Max(20, x + w - cardPad - saveBtn.Right - 10), false);
                dc.DrawText(tip, new Point(saveBtn.Right + 10, ry + 4));
                ry += 32;
            }

            y = cy + ScreenCardHeight(s, hasBuiltinScreen) + cardGap;
        }

        // ---------- 收尾：跟随状态 + 窗口底部说明（对齐参考图最下方那行灰字）----------
        if (!string.IsNullOrEmpty(AutoFollowStatus))
        {
            var st = RenderKit.Trimmed(LocalizeAutoFollowStatus(AutoFollowStatus), 9.5, pal.TextTertiary, w, false);
            dc.DrawText(st, new Point(x, y + 2));
            y += 16;
        }
        var hint = RenderKit.Trimmed(I18n.T("亮度拖动即生效；对比度、音量同样即时生效。外接屏需在显示器菜单中开启 DDC/CI。"), 9.5, pal.TextTertiary, w, false);
        dc.DrawText(hint, new Point(x, y + 4));
        ScreensFooterHint = SafeRect(x, y, w, 18);
    }

    private static string LocalizeScreenStatus(string raw)
    {
        if (string.IsNullOrEmpty(raw)) return raw;
        string direct = I18n.T(raw);
        if (direct != raw || I18n.Current == AppLanguage.ZhCn) return direct;
        string[] parts = raw.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        string sep = I18n.Current == AppLanguage.En ? ": " : "：";
        for (int i = 0; i < parts.Length; i++)
        {
            string p = parts[i].Trim();
            string tp = I18n.T(p);
            if (tp == p)
            {
                int colon = p.IndexOf('：');
                if (colon > 0 && colon < p.Length - 1)
                {
                    string lhs = p[..colon];
                    string rhs = p[(colon + 1)..];
                    string withColon = lhs + "：";
                    string tlhs = I18n.T(withColon);
                    tp = tlhs != withColon
                        ? tlhs + I18n.T(rhs)
                        : $"{I18n.T(lhs)}{sep}{I18n.T(rhs)}";
                }
            }
            parts[i] = tp;
        }
        return string.Join(" · ", parts);
    }

    private static string LocalizeAutoFollowStatus(string raw)
    {
        if (string.IsNullOrEmpty(raw)) return raw;
        string direct = I18n.T(raw);
        if (direct != raw || I18n.Current == AppLanguage.ZhCn) return direct;
        const string pausePrefix = "自动亮度有屏暂停：";
        if (raw.StartsWith(pausePrefix, StringComparison.Ordinal))
        {
            string[] items = raw[pausePrefix.Length..].Split('；', StringSplitOptions.RemoveEmptyEntries);
            string sep = I18n.Current == AppLanguage.En ? ": " : "：";
            for (int i = 0; i < items.Length; i++)
            {
                int colon = items[i].IndexOf('：');
                if (colon > 0 && colon < items[i].Length - 1)
                    items[i] = $"{items[i][..colon]}{sep}{I18n.T(items[i][(colon + 1)..])}";
            }
            return I18n.T(pausePrefix) + string.Join(I18n.Current == AppLanguage.En ? "; " : "；", items);
        }
        int cIdx = raw.IndexOf('：');
        if (cIdx > 0 && cIdx < raw.Length - 1)
        {
            string withColon = raw[..(cIdx + 1)];
            string tlhs = I18n.T(withColon);
            if (tlhs != withColon)
                return tlhs + I18n.T(raw[(cIdx + 1)..]);
        }
        return direct;
    }

    /// <summary>
    /// 设备电量页（对齐 BrimDeck「设备电量」页）：每个设备一个大电量环，
    /// 环内是设备类型图标，下方是大号百分比 + 名称 + 状态（低电量/偏低/充电中）。
    /// 读不到电量的设备不显示——绝不编造数值。
    /// </summary>
    private readonly record struct DeviceCardModel(DeviceBattery.Device Device, string? PartsSubtitle);

    private List<DeviceCardModel> BuildDeviceCards()
    {
        var cards = new List<DeviceCardModel>(Devices.Count);
        string leftLbl = I18n.T("左");
        string rightLbl = I18n.T("右");
        string caseLbl = I18n.T("盒");

        // 将同一副 AirPods/蓝牙耳机的 Left/Right/Case 分项行（若存在）聚合为单张多部件卡，并走 AirPodsBleParser.FormatPartsSubtitle
        var groupedParts = new Dictionary<string, (string BaseName, string Kind, string Id, int? L, int? R, int? C, bool LC, bool RC, bool CC)>(StringComparer.OrdinalIgnoreCase);
        var partOrder = new List<string>();
        var standalone = new List<DeviceBattery.Device>();

        foreach (var dev in Devices)
        {
            if (TryParseAirPodsPartName(dev.Name, out string baseName, out char slot))
            {
                if (!groupedParts.TryGetValue(baseName, out var acc))
                {
                    acc = (baseName, dev.Kind, dev.Id, null, null, null, false, false, false);
                    partOrder.Add(baseName);
                }
                if (slot == 'L') { acc.L = dev.Percent; acc.LC = dev.Charging; }
                else if (slot == 'R') { acc.R = dev.Percent; acc.RC = dev.Charging; }
                else { acc.C = dev.Percent; acc.CC = dev.Charging; }
                groupedParts[baseName] = acc;
            }
            else
            {
                standalone.Add(dev);
            }
        }

        foreach (var baseName in partOrder)
        {
            var g = groupedParts[baseName];
            var reading = new AirPodsReading(
                ModelId: 0,
                ModelName: g.BaseName,
                IsSingleUnit: false,
                LeftPercent: g.L,
                RightPercent: g.R,
                CasePercent: g.C,
                LeftCharging: g.LC,
                RightCharging: g.RC,
                CaseCharging: g.CC,
                IsFlipped: false);
            int summaryPct = Math.Clamp(reading.SummaryPercent >= 0 ? reading.SummaryPercent : 0, 0, 100);
            var synth = new DeviceBattery.Device(g.Kind, g.BaseName, summaryPct, reading.AnyCharging, g.Id);
            string sub = AirPodsBleParser.FormatPartsSubtitle(reading, leftLbl, rightLbl, caseLbl);
            cards.Add(new DeviceCardModel(synth, sub));
        }

        foreach (var dev in standalone)
        {
            string? partsSub = null;
            if (_airPodsReadings is not null
                && (_airPodsReadings.TryGetValue(dev.Id, out var r) || _airPodsReadings.TryGetValue(dev.Name, out r))
                && r.HasAnyBattery)
            {
                partsSub = AirPodsBleParser.FormatPartsSubtitle(r, leftLbl, rightLbl, caseLbl);
            }
            cards.Add(new DeviceCardModel(dev, partsSub));
        }

        return cards;
    }

    private static bool TryParseAirPodsPartName(string name, out string baseName, out char slot)
    {
        baseName = "";
        slot = '\0';
        if (string.IsNullOrWhiteSpace(name)) return false;
        string trimmed = name.Trim();
        if (!trimmed.Contains("AirPods", StringComparison.OrdinalIgnoreCase)
            && !trimmed.Contains("Beats", StringComparison.OrdinalIgnoreCase)
            && !trimmed.Contains("Buds", StringComparison.OrdinalIgnoreCase))
            return false;

        static bool StripSuffix(string s, string suffix, out string stripped)
        {
            if (s.EndsWith(suffix, StringComparison.OrdinalIgnoreCase) && s.Length > suffix.Length + 2)
            {
                stripped = s[..^suffix.Length].TrimEnd(' ', '-', '·', '(', '（');
                return stripped.Length > 0;
            }
            stripped = "";
            return false;
        }

        if (StripSuffix(trimmed, " Left", out baseName) || StripSuffix(trimmed, "-Left", out baseName) || StripSuffix(trimmed, " (Left)", out baseName) || StripSuffix(trimmed, " 左耳", out baseName))
        { slot = 'L'; return true; }
        if (StripSuffix(trimmed, " Right", out baseName) || StripSuffix(trimmed, "-Right", out baseName) || StripSuffix(trimmed, " (Right)", out baseName) || StripSuffix(trimmed, " 右耳", out baseName))
        { slot = 'R'; return true; }
        if (StripSuffix(trimmed, " Case", out baseName) || StripSuffix(trimmed, "-Case", out baseName) || StripSuffix(trimmed, " (Case)", out baseName) || StripSuffix(trimmed, " 充电盒", out baseName))
        { slot = 'C'; return true; }
        return false;
    }

    private void DrawDevicesPage(DrawingContext dc, Palette pal, Rect r, double y0)
    {
        double x = r.X + 18, w = r.Width - 36, y = y0;
        var cards = BuildDeviceCards();
        if (cards.Count == 0)
        {
            var emptyBox = SafeRect(x + Math.Max(0, (w - 360) / 2), y + 24, Math.Min(360, w), 108);
            dc.DrawRectangle(RenderKit.Faint(pal.Elevated, 0.8), RenderKit.PenOf(pal.Rim, 0.85, 0.6), new RoundedRect(emptyBox, 14));
            var t1 = RenderKit.Text("未检测到带电量汇报的外设或电池", 12.5, pal.Text, true);
            dc.DrawText(t1, new Point(emptyBox.X + (emptyBox.Width - t1.WidthIncludingTrailingWhitespace) / 2, emptyBox.Y + 30));
            var t2 = RenderKit.Trimmed(I18n.T("支持蓝牙鼠标 / 键盘 / 耳机 / 手柄及本机内置电池"), 10.5, pal.TextDim, emptyBox.Width - 28, false);
            dc.DrawText(t2, new Point(emptyBox.X + (emptyBox.Width - t2.WidthIncludingTrailingWhitespace) / 2, emptyBox.Y + 56));
            return;
        }

        // 顶部设备状态汇总胶囊（对齐 Windows v1.3.5 + 自定义外设低电阈值）
        int chargingCnt = 0, minPct = 101;
        for (int i = 0; i < cards.Count; i++)
        {
            var dev = cards[i].Device;
            if (dev.Charging) chargingCnt++;
            if (dev.Percent >= 0 && dev.Percent < minPct) minPct = dev.Percent;
        }
        string sumStr = minPct <= 100
            ? $"已连接 {cards.Count} 台设备 · 最低电量 {minPct}%{(chargingCnt > 0 ? $" · {chargingCnt} 台充电中" : "")}"
            : $"已连接 {cards.Count} 台设备{(chargingCnt > 0 ? $" · {chargingCnt} 台充电中" : "")}";
        var sumFt = RenderKit.Trimmed(I18n.T(sumStr), 10.2, pal.TextDim, w - 24, false);
        var sumPill = SafeRect(x, y, Math.Min(w, sumFt.WidthIncludingTrailingWhitespace + 26), 22);
        dc.DrawRectangle(RenderKit.Faint(pal.Elevated, 0.85), RenderKit.PenOf(pal.Rim, 0.8, 0.55), new RoundedRect(sumPill, 11));
        var dotCol = minPct <= _peripheralLowBatteryPercent ? pal.Up : (chargingCnt > 0 ? DownC : pal.Accent);
        dc.DrawEllipse(RenderKit.BrushOf(dotCol), null, new Point(sumPill.X + 11, sumPill.Y + 11), 3, 3);
        dc.DrawText(sumFt, new Point(sumPill.X + 19, sumPill.Y + (22 - sumFt.Height) / 2));
        y += 30;

        // 每个设备一张 Bento 卡：柔光底晕 + 大电量环 + 图标 + 百分比(含充电⚡) + 名称 + 多部件副标题/24h历史 + 状态胶囊
        const double cardW = 130, cardH = 180, gap = 10;
        int perRow = Math.Max(1, (int)((w + gap) / (cardW + gap)));
        int rowCnt = Math.Min(perRow, cards.Count);
        double rowStartX = x + Math.Max(0, (w - (rowCnt * cardW + (rowCnt - 1) * gap)) / 2);

        for (int i = 0; i < cards.Count; i++)
        {
            var card = cards[i];
            var dev = card.Device;
            double cx = (cards.Count <= perRow ? rowStartX : x) + (i % perRow) * (cardW + gap);
            double cy = y + (i / perRow) * (cardH + gap);
            var box = SafeRect(cx, cy, cardW, cardH);
            dc.DrawRectangle(RenderKit.Faint(pal.Elevated, pal.IsDark ? 0.82 : 0.92),
                RenderKit.PenOf(pal.Rim, 0.85, 0.6), new RoundedRect(box, 13));

            int lowThr = dev.Kind == "内置" ? 20 : _peripheralLowBatteryPercent;
            int warnThr = Math.Min(90, Math.Max(40, lowThr + 15));
            Color c = dev.Charging ? DownC : dev.Percent <= lowThr ? pal.Up : dev.Percent <= warnThr ? pal.Warning : ResColor(Res.Batt, pal);

            const double ring = 58;
            double rx = cx + cardW / 2, ry = cy + 16 + ring / 2;
            dc.DrawEllipse(RenderKit.Faint(c, pal.IsDark ? 0.10 : 0.08), null, new Point(rx, ry), ring / 2 + 4, ring / 2 + 4);
            RenderKit.Ring(dc, new Point(rx, ry), ring, 5.2, dev.Percent / 100.0, pal.Track, c);

            string lowName = dev.Name.ToLowerInvariant();
            Glyph g = dev.Kind == "内置" ? Glyph.Battery
                : (lowName.Contains("headset") || lowName.Contains("airpods") || lowName.Contains("buds")
                    || lowName.Contains("arctis") || lowName.Contains("cloud") || lowName.Contains("void")
                    || lowName.Contains("耳机")) ? Glyph.Speaker
                : Glyph.Battery;
            DrawIcon(dc, g, rx - (12 * 1.1) / 2, ry, pal.Text, 1.1);

            string pctLabel = dev.Charging ? $"{dev.Percent}%⚡" : $"{dev.Percent}%";
            var pct = RenderKit.Text(pctLabel, dev.Charging ? 18.5 : 20, c, true);
            dc.DrawText(pct, new Point(rx - pct.WidthIncludingTrailingWhitespace / 2, cy + 16 + ring + 8));

            var nm = RenderKit.Trimmed(dev.Name, 11, pal.Text, cardW - 14, true);
            dc.DrawText(nm, new Point(rx - nm.WidthIncludingTrailingWhitespace / 2, cy + 16 + ring + 35));

            if (!string.IsNullOrEmpty(card.PartsSubtitle))
            {
                var pt = RenderKit.Trimmed(card.PartsSubtitle, 8.6, pal.Accent, cardW - 10, true);
                dc.DrawText(pt, new Point(rx - pt.WidthIncludingTrailingWhitespace / 2, cy + 16 + ring + 51));
            }
            else
            {
                var history = BatteryHistoryService.Summarize(dev.HistoryKey, TimeSpan.FromHours(24));
                if (history.Count > 0)
                {
                    string historyText = history.Count == 1
                        ? I18n.T($"24h 记录 {history.LastPercent}%")
                        : I18n.T($"24h {history.FirstPercent}→{history.LastPercent}% · 低 {history.LowestPercent}%");
                    var ht = RenderKit.Trimmed(historyText, 8.5, pal.TextTertiary, cardW - 12, false);
                    dc.DrawText(ht, new Point(rx - ht.WidthIncludingTrailingWhitespace / 2, cy + 16 + ring + 51));
                }
            }

            string state = dev.Charging ? $"⚡ {I18n.T("充电中")}"
                : dev.Percent <= lowThr ? I18n.T("电量低")
                : dev.Percent <= warnThr ? I18n.T("电量偏低")
                : I18n.T("电量充足");
            bool hl = dev.Charging || dev.Percent <= warnThr;
            var st = RenderKit.Text(state, 9.5, hl ? c : pal.TextDim, hl);
            double pw = Math.Min(cardW - 14, st.WidthIncludingTrailingWhitespace + 14);
            var stPill = SafeRect(rx - pw / 2, cy + cardH - 25, pw, 17);
            dc.DrawRectangle(hl ? RenderKit.Faint(c, pal.IsDark ? 0.16 : 0.12) : RenderKit.Faint(pal.Surface, 0.72),
                null, new RoundedRect(stPill, 8.5));
            dc.DrawText(st, new Point(rx - st.WidthIncludingTrailingWhitespace / 2, stPill.Y + (17 - st.Height) / 2));
        }
    }

    /// <summary>
    /// 色温档位标签。显示器厂商的预设索引含义各不相同（实测 DELL U3225QE 有效索引为
    /// 1/4/5/6/8/9/11/12，其中 12 = 用户自定义），没有统一标准，所以**不编造**色温名称，
    /// 只标出「用户」（我们手动调色的那一档）和其余的编号档。
    /// </summary>
    private static string PresetLabel(int preset, bool selected) => preset == 12 ? "用户" : $"档 {preset}";

    /// <summary>剪贴板页：20 条环形循环，两列各 10 条全部可见（纯本地内存，不写盘）。
    /// 按内容类型差异化显示（借鉴 BrimDeck）：链接 host 主色 + 🔗，颜色显示色块 + 等宽，代码等宽 + ⌘，点击粘回。</summary>
    private void DrawClipsPage(DrawingContext dc, Palette pal, Rect r, double y0)
    {
        ClipRows.Clear();
        ClipDeleteRows.Clear();
        ClipFilterButtons.Clear();
        _clipVisibleIdx.Clear();
        _fileRows.Clear();
        _filesClearBtn = default;
        ClipClearButton = default;
        ClipExportButton = default;
        ClipScrollBar = default;
        double x = r.X + 24, y = y0;
        if (Clips.Count == 0 && StagedFiles.Count == 0)
        {
            var t = RenderKit.Text("复制文字或拖入文件到灵动岛即可暂存", 12, pal.TextDim);
            dc.DrawText(t, new Point(x, y + 30));
            return;
        }

        // ---- 分类标签栏（参考图：全部 / ●常用 / ●工作 / ●代码）----
        // 彩色圆点沿用参考语义：常用青 / 工作绿 / 代码紫；"全部"无点。
        (string Id, string Label, Color? Dot)[] tabs =
        {
            ("all", "全部", null),
            ("common", "常用", Color.FromRgb(0x5F, 0xD3, 0xA0)),
            ("work", "工作", Color.FromRgb(0x60, 0xC0, 0x78)),
            ("code", "代码", Color.FromRgb(0x8E, 0x9B, 0xF5)),
        };
        double tx = x;
        foreach (var (id, label, dot) in tabs)
        {
            bool active = _clipFilter == id;
            double dotW = dot is { } ? 8 : 0;
            var lt = RenderKit.Text(label, 11, active ? pal.Text : pal.TextDim, active);
            var box = SafeRect(tx - 7, y - 5, dotW + lt.WidthIncludingTrailingWhitespace + 14, 22);
            if (active)
                dc.DrawRectangle(RenderKit.Faint(pal.Accent, 0.18), null, new RoundedRect(box, 7));
            if (dot is { } dc0)
            {
                dc.DrawEllipse(RenderKit.BrushOf(dc0), null, new Point(tx, y + 6), 3, 3);
            }
            dc.DrawText(lt, new Point(tx + dotW, y));
            ClipFilterButtons[id] = box;
            tx += box.Width + 2;
        }

        // 右上角从左到右：导出全部 · 计数 · 垃圾桶。
        // 【踩过的坑】三者必须从最右的图标出发、用图标的**真实边界**往左依次排。
        // 第五十九轮把垃圾桶移到这里时计数仍停在"最右端" → 图标压住计数（"5/20" 读成 "5量0"）。
        // 第一次修又把余量算反：DrawTrashIcon 的横向范围是 [x-5.6, x+5.6]（含 1.2px 描边），
        // 计数右缘 = trashRight - 8 却落到了 trashX+2 —— 仍压在图标中心上。
        // 这里以 IconHalf = 6 为图标半宽（取整上界），间距 8，不再依赖拍脑袋的数字。
        const double IconHalf = 6, IconGap = 8;
        double trashX = r.Right - 24 - 14;          // 垃圾桶中心：最右
        double iconLeft = trashX - IconHalf;        // 图标左缘
        var count = RenderKit.Text($"{Clips.Count}/20", 10, pal.TextTertiary);
        double countRight = iconLeft - IconGap;                                 // 计数右缘与图标留 8px
        double countX = countRight - count.WidthIncludingTrailingWhitespace;
        var export = RenderKit.Text("导出全部", 10, pal.TextDim);
        double exportX = countX - 10 - export.WidthIncludingTrailingWhitespace;  // 导出在计数左侧
        dc.DrawText(export, new Point(exportX, y));
        ClipExportButton = SafeRect(exportX - 6, y - 5, export.WidthIncludingTrailingWhitespace + 12, 22);
        dc.DrawText(count, new Point(countX, y));

        // 垃圾桶图标（BrimDeck 位置 —— 分类标签行的右端）
        DrawTrashIcon(dc, pal, trashX, y + 6);
        ClipClearButton = SafeRect(trashX - 7, y - 6, 20, 22);

        // ---- 筛选后的可见条目：记录 显示行→原始索引 的映射 ----
        var source = Clips.Take(20).Select((c, i) => (c, i)).ToList();
        if (_clipFilter != "all") source = source.Where(e => ClipTagOf(e.c) == _clipFilter).ToList();
        y += 30;   // 标签栏占一行

        if (source.Count == 0)
        {
            var none = RenderKit.Text("这个分类下暂无记录", 11, pal.TextDim);
            dc.DrawText(none, new Point(x, y + 10));
            return;
        }

        // 两列：左列前半、右列后半。每行 30px。
        double colW = (r.Width - 48 - 20) / 2;
        double rowH = 30;
        int perCol = (source.Count + 1) / 2;
        // 底部文件中转暂存条（有拖入文件时自动显示，对齐 Windows 版文件中转架）
        double fileStripH = StagedFiles.Count > 0 ? Math.Min(3, StagedFiles.Count) * 24 + 26 : 0;
        double listTop = y;
        double listBottom = r.Bottom - 8 - fileStripH;
        double viewH = Math.Max(rowH, listBottom - listTop);
        double rowsH = Math.Ceiling(source.Count / 2.0) * rowH;
        // 滚动偏移夹在合法范围：内容不足时为 0，超出时最多滚到底。
        _clipScroll = Math.Clamp(_clipScroll, 0, Math.Max(0, rowsH - viewH));
        _clipViewH = viewH;
        _clipContentH = rowsH;

        var clipViewport = SafeRect(r.X, listTop, r.Width, viewH);
        using (dc.PushClip(clipViewport))
        {
        for (int vis = 0; vis < source.Count; vis++)
        {
            var (c, origIdx) = source[vis];
            _clipVisibleIdx.Add(origIdx);
            double cx = x + (vis / perCol) * (colW + 20);
            double cy = listTop + (vis % perCol) * rowH - _clipScroll;
            // 完全在可见区外的行不画也不登记热区（避免滚出可见区的行遮挡顶部筛选标签）
            if (cy + rowH <= listTop || cy >= listBottom) continue;
            var rawRow = SafeRect(cx, cy, colW, rowH - 4).Intersect(clipViewport);
            if (rawRow.Width <= 0 || rawRow.Height <= 0) continue;
            ClipRows[vis] = rawRow;

            // 类型圆点（参考图每条左侧带颜色点）
            Color tagColor = ClipTagOf(c) switch
            {
                "code" => Color.FromRgb(0x8E, 0x9B, 0xF5),
                "work" => Color.FromRgb(0x60, 0xC0, 0x78),
                _ => Color.FromRgb(0x5F, 0xD3, 0xA0),
            };
            dc.DrawEllipse(RenderKit.BrushOf(tagColor), null, new Point(cx + 3, cy + 11), 2.5, 2.5);

            double textStart = cx + 12;
            double textW = colW - 12 - 66;   // 右侧给相对时间 + 删除留位
            Color color = vis == 0 ? pal.Text : pal.TextDim;

            switch (c.Kind)
            {
                case ClipKind.Link:
                {
                    if (Uri.TryCreate(c.Text.Trim(), UriKind.Absolute, out var u))
                    {
                        var host = RenderKit.Trimmed(u.Host, 11, pal.Accent, textW * 0.55, false);
                        dc.DrawText(host, new Point(textStart, cy));
                        var path = RenderKit.Trimmed(u.PathAndQuery, 10, pal.TextTertiary, textW - host.WidthIncludingTrailingWhitespace - 4, false);
                        dc.DrawText(path, new Point(textStart + host.WidthIncludingTrailingWhitespace + 4, cy + 1));
                    }
                    else { var p = RenderKit.Trimmed(c.Preview, 11, pal.Accent, textW, false); dc.DrawText(p, new Point(textStart, cy)); }
                    break;
                }
                case ClipKind.Color:
                {
                    if (ClipColorParser.ParseColor(c.Text) is { } col)
                        dc.DrawRectangle(RenderKit.BrushOf(col),
                            col.A < 255 ? RenderKit.PenOf(pal.Rim, 1, 0.8) : null,
                            new RoundedRect(SafeRect(textStart, cy + 3, 14, 14), 3));
                    var hex = RenderKit.Trimmed(c.Text.Trim().ToUpperInvariant(), 10.5, color, textW - 20, false);
                    dc.DrawText(hex, new Point(textStart + 20, cy + 1));
                    break;
                }
                case ClipKind.Code:
                {
                    // 代码用等宽字体（BrimDeck 同款）：等宽才能看出缩进与对齐关系。
                    var prev = RenderKit.MonoTrimmed(c.Preview, 10.5, color, textW, false);
                    dc.DrawText(prev, new Point(textStart, cy + 1));
                    break;
                }
                case ClipKind.Image:
                {
                    if (GetClipThumb(c) is { } tb)
                        dc.DrawImage(tb, SafeRect(textStart, cy + 2, Math.Min(56, tb.Size.Width * 18 / Math.Max(1, tb.Size.Height)), Math.Min(18, tb.Size.Height)));
                    var sz = RenderKit.Trimmed(c.Preview, 10.5, color, textW - 60, false);
                    dc.DrawText(sz, new Point(textStart + 60, cy + 3));
                    break;
                }
                default:
                {
                    var plain = RenderKit.Trimmed(c.Preview, 11, color, textW, false);
                    dc.DrawText(plain, new Point(textStart, cy));
                    break;
                }
            }

            // 右侧先画相对时间与删除 ×，再按剩余空间排布「+N 行」避免重叠
            double right = cx + colW;
            var tm = RenderKit.Text(RelTime(c.At), 9.5, pal.TextTertiary);
            double tmX = right - 20 - tm.WidthIncludingTrailingWhitespace;
            dc.DrawText(tm, new Point(tmX, cy + 2));
            if (c.Lines > 1 && c.Kind != ClipKind.Image)
            {
                var more = RenderKit.Text($"+{c.Lines - 1} 行", 9.5, pal.TextTertiary);
                double mx = textStart + Math.Min(textW, TextWidth(c, textW)) + 6;
                double maxMoreX = tmX - 6 - more.WidthIncludingTrailingWhitespace;
                if (maxMoreX > textStart + 24)
                    dc.DrawText(more, new Point(Math.Min(mx, maxMoreX), cy + 2));
            }
            var del = RenderKit.Text("×", 12, pal.TextDim);
            dc.DrawText(del, new Point(right - 4, cy + 1));
            var delRect = SafeRect(right - 10, cy - 2, 16, rowH - 4).Intersect(clipViewport);
            if (delRect.Width > 0 && delRect.Height > 0) ClipDeleteRows[vis] = delRect;
        }
        }   // ← 结束列表裁剪

        // 滚动条：内容超出可见区才画（右侧竖条，滑块高度按比例）
        if (rowsH > viewH + 2)
        {
            double trackX = r.Right - 8;
            double trackH = viewH;
            dc.DrawRectangle(RenderKit.Faint(pal.Hairline, 0.5), null,
                new RoundedRect(SafeRect(trackX, listTop, 3, trackH), 1.5));
            double ratio = viewH / rowsH;
            double thumbH = Math.Max(24, trackH * ratio);
            double maxScroll = rowsH - viewH;
            double thumbY = listTop + (maxScroll > 0 ? (_clipScroll / maxScroll) * (trackH - thumbH) : 0);
            dc.DrawRectangle(RenderKit.Faint(pal.TextDim, 0.45), null,
                new RoundedRect(SafeRect(trackX, thumbY, 3, thumbH), 1.5));
            ClipScrollBar = SafeRect(trackX - 4, listTop, 11, trackH);
        }
        else ClipScrollBar = new Rect();

        // 绘制底部文件中转暂存架（拖入文件后显示；点击在 Finder 中定位，点 × 移除）
        if (StagedFiles.Count > 0)
        {
            double fy = listBottom + 6;
            dc.DrawLine(RenderKit.PenOf(pal.Hairline, 1, 0.7), new Point(x, fy), new Point(r.Right - 24, fy));
            fy += 6;
            var fh = RenderKit.Text($"文件中转（{StagedFiles.Count}）· 点击定位", 10, pal.TextTertiary, true);
            dc.DrawText(fh, new Point(x, fy));
            var fclr = RenderKit.Text("清空文件", 10, pal.TextDim);
            double fclrX = r.Right - 24 - fclr.WidthIncludingTrailingWhitespace;
            dc.DrawText(fclr, new Point(fclrX, fy));
            _filesClearBtn = SafeRect(fclrX - 6, fy - 3, fclr.WidthIncludingTrailingWhitespace + 12, 18);
            fy += 18;
            foreach (var sf in StagedFiles.Take(3))
            {
                var rowRect = SafeRect(x, fy, r.Width - 48, 22);
                var nm = RenderKit.Trimmed($"📄 {sf.Name}", 11, pal.Text, r.Width - 130, false);
                dc.DrawText(nm, new Point(x, fy + 2));
                var sz = RenderKit.Text(sf.SizeText, 9.5, pal.TextTertiary);
                dc.DrawText(sz, new Point(r.Right - 46 - sz.WidthIncludingTrailingWhitespace, fy + 4));
                var dx = RenderKit.Text("×", 12, pal.TextDim);
                dc.DrawText(dx, new Point(r.Right - 30, fy + 2));
                var delRect = SafeRect(r.Right - 36, fy, 16, 22);
                _fileRows.Add((sf.FullPath, rowRect, delRect));
                fy += 24;
            }
        }
    }

    private readonly Dictionary<ClipItem, global::Avalonia.Media.IImage> _clipThumbs = new();

    /// <summary>剪贴板条目被删或清空后，立即释放并移除对应缩略图缓存（防止已删截图滞留内存）。</summary>
    private void PruneClipThumbs(IReadOnlyList<ClipItem> current)
    {
        if (_clipThumbs.Count == 0) return;
        if (current.Count == 0)
        {
            foreach (var img in _clipThumbs.Values)
                if (img is IDisposable disp) { try { disp.Dispose(); } catch { } }
            _clipThumbs.Clear();
            return;
        }
        List<ClipItem>? stale = null;
        foreach (var k in _clipThumbs.Keys)
        {
            bool keep = false;
            for (int i = 0; i < current.Count; i++)
            {
                if (current[i].At == k.At && ReferenceEquals(current[i].Image, k.Image))
                {
                    keep = true;
                    break;
                }
            }
            if (!keep) (stale ??= new List<ClipItem>()).Add(k);
        }
        if (stale is not null)
        {
            foreach (var k in stale)
            {
                if (_clipThumbs.Remove(k, out var oldImg) && oldImg is IDisposable disp)
                {
                    try { disp.Dispose(); } catch { }
                }
            }
        }
    }

    /// <summary>图片剪贴项的缩略图（解码一次缓存；ClipItem 是 record，按值相等）。</summary>
    private global::Avalonia.Media.IImage? GetClipThumb(ClipItem c)
    {
        if (c.Image is not { } png) return null;
        if (_clipThumbs.TryGetValue(c, out var cached)) return cached;
        try
        {
            using var ms = new System.IO.MemoryStream(png);
            var full = global::Avalonia.Media.Imaging.Bitmap.DecodeToWidth(ms, 112);
            if (_clipThumbs.Count >= 24)
            {
                foreach (var k in _clipThumbs.Keys.Take(4).ToList())
                {
                    if (_clipThumbs.Remove(k, out var oldImg) && oldImg is IDisposable disp)
                    {
                        try { disp.Dispose(); } catch { }
                    }
                }
            }
            _clipThumbs[c] = full;
            return full;
        }
        catch { return null; }
    }

    /// <summary>剪贴板行热区（点击粘回）；键=显示行号，原始索引查 <see cref="_clipVisibleIdx"/>。</summary>
    public Dictionary<int, Rect> ClipRows { get; } = new();
    /// <summary>每行的删除小热区（行尾 ×）；键=显示行号。</summary>
    public Dictionary<int, Rect> ClipDeleteRows { get; } = new();
    /// <summary>剪贴板条目显示行号 → 原始 Clips 索引（筛选后行号与原始索引不一致，靠它映射，防止点错条目）。</summary>
    private readonly List<int> _clipVisibleIdx = new();

    /// <summary>
    /// 画剪贴板右键菜单浮层。自绘（不用 NSMenu）：这个浮窗没有系统焦点，
    /// NSMenu 的菜单跟踪跑不起来。
    /// </summary>
    private void DrawClipMenu(DrawingContext dc, Palette pal, Rect panel)
    {
        if (!_clipMenuOpen) return;
        _clipMenuItems.Clear();
        _clipMenuRects.Clear();

        // 菜单项：BrimDeck 右键菜单的精简版（macOS 无焦点浮窗里放太多项反而难用）
        var target = _clipMenuTarget >= 0 && _clipMenuTarget < Clips.Count ? Clips[_clipMenuTarget] : null;
        bool pinned = target?.Pinned == true;
        _clipMenuItems.Add(new ClipMenuItem("paste", "粘贴到当前窗口"));
        _clipMenuItems.Add(new ClipMenuItem("copy", "只复制不粘贴"));
        _clipMenuItems.Add(new ClipMenuItem("pin", pinned ? "取消常驻" : "标记常驻", pinned));
        _clipMenuItems.Add(new ClipMenuItem("detail", "查看详情"));
        _clipMenuItems.Add(new ClipMenuItem("delete", "删除"));

        const double itemH = 26, padX = 12, menuW = 152;
        double h = _clipMenuItems.Count * itemH + 10;
        // 贴着鼠标弹出，超出面板就往内收
        double mx = Math.Min(_clipMenuPos.X, panel.Right - menuW - 8);
        double my = Math.Min(_clipMenuPos.Y, panel.Bottom - h - 8);
        mx = Math.Max(panel.X + 8, mx);
        my = Math.Max(panel.Y + 8, my);

        // 浮层：比面板更亮的表面 + 描边 + 阴影（用两层不同透明度模拟）
        var rect = SafeRect(mx, my, menuW, h);
        dc.DrawRectangle(RenderKit.Faint(Colors.Black, 0.35), null, new RoundedRect(rect, 9));
        dc.DrawRectangle(RenderKit.BrushOf(pal.Elevated), RenderKit.PenOf(pal.Rim, 1, 0.9), new RoundedRect(rect, 9));

        double iy = my + 5;
        foreach (var it in _clipMenuItems)
        {
            var row = SafeRect(mx + 5, iy, menuW - 10, itemH);
            // 已勾选项：左侧打勾
            if (it.Checked)
            {
                var ck = RenderKit.Text("✓", 11, pal.Accent, true);
                dc.DrawText(ck, new Point(mx + padX, iy + 4));
            }
            var label = RenderKit.Text(it.Label, 11.5, it.Id == "delete" ? pal.Up : pal.Text);
            dc.DrawText(label, new Point(mx + padX + (it.Checked ? 14 : 0), iy + 4));
            _clipMenuRects[it.Id] = row;
            iy += itemH;
        }
    }
    /// <summary>当前分类标签：all/common/work/code。</summary>
    private string _clipFilter = "all";
    /// <summary>剪贴板列表滚动偏移（px）。内容超出可见区时可滚动。</summary>
    private double _clipScroll;
    /// <summary>剪贴板列表上一次的总内容高度（算滚动条比例用）。</summary>
    private double _clipContentH;
    /// <summary>剪贴板列表可见区高度。</summary>
    private double _clipViewH;
    /// <summary>分类标签热区，键=标签 id，供点击切换筛选。</summary>
    public Dictionary<string, Rect> ClipFilterButtons { get; } = new();
    /// <summary>「清空」按钮热区。</summary>
    public Rect ClipClearButton { get; private set; }
    /// <summary>「导出全部」按钮热区。</summary>
    public Rect ClipExportButton { get; private set; }
    /// <summary>滚动条热区（内容超出时有效，空 Rect = 无需滚动）。</summary>
    public Rect ClipScrollBar { get; private set; }

    // ==================== 剪贴板右键菜单（自绘浮层）====================
    // macOS 上这个浮窗没有系统焦点体系，NSMenu 弹不出来（也没法在无焦点窗口里
    // 走 AppKit 的菜单跟踪），所以自己画一个菜单层：记录每项热区，点谁执行谁。
    /// <summary>菜单项定义。</summary>
    public readonly record struct ClipMenuItem(string Id, string Label, bool Checked = false, bool Separator = false);

    private readonly List<ClipMenuItem> _clipMenuItems = new();
    private readonly Dictionary<string, Rect> _clipMenuRects = new();
    private bool _clipMenuOpen;
    private Point _clipMenuPos;
    private int _clipMenuTarget = -1;      // 菜单针对的剪贴板显示行号
    /// <summary>右键菜单项被点中（id 见 ClipMenuItem.Id），由宿主执行实际动作。</summary>
    public event Action<string>? ClipMenuAction;

    /// <summary>触发右键菜单动作（宿主点击命中后调用）。</summary>
    public void RaiseClipMenuAction(string id) => ClipMenuAction?.Invoke(id);

    /// <summary>右键菜单是否开着（宿主点击时先判它）。</summary>
    public bool ClipMenuVisible => _clipMenuOpen;
    /// <summary>菜单针对的条目显示行号（-1 = 无）。</summary>
    public int ClipMenuTarget => _clipMenuTarget;

    /// <summary>打开剪贴板右键菜单（针对某个显示行，内部自动映射到原始 Clips 索引）。</summary>
    public void OpenClipMenu(int visRow, Point at)
    {
        int origIdx = visRow >= 0 && visRow < _clipVisibleIdx.Count ? _clipVisibleIdx[visRow] : visRow;
        if (origIdx < 0 || origIdx >= Clips.Count) return;
        _clipMenuTarget = origIdx;
        _clipMenuPos = at;
        _clipMenuOpen = true;
        Dirty = true;
    }

    /// <summary>关闭右键菜单。</summary>
    public void CloseClipMenu()
    {
        if (!_clipMenuOpen) return;
        _clipMenuOpen = false;
        _clipMenuItems.Clear();
        _clipMenuRects.Clear();
        Dirty = true;
    }

    /// <summary>菜单里某项的命中（返回 id，未命中返回 null）。</summary>
    public string? HitClipMenu(Point pos)
    {
        if (!_clipMenuOpen) return null;
        foreach (var (id, rect) in _clipMenuRects)
            if (rect.Contains(pos)) return id;
        return null;
    }

    /// <summary>
    /// 剪贴板列表滚轮滚动。返回 true 表示已消费（避免被外层当成切视图）。
    /// </summary>
    public bool ScrollClips(double delta)
    {
        if (_clipContentH <= _clipViewH + 2) return false;
        _clipScroll = Math.Clamp(_clipScroll - delta, 0, Math.Max(0, _clipContentH - _clipViewH));
        Dirty = true;
        return true;
    }

    /// <summary>把一条剪贴记录归到参考图的四个标签之一（全部=不过滤）。基于已有 ClipKind，不编造来源。</summary>
    private static string ClipTagOf(ClipItem c) => c.Kind switch
    {
        ClipKind.Code => "code",       // 代码：紫点
        ClipKind.Link => "work",       // 链接：绿点（工作/资料链接）
        _ => "common",                 // 文字/颜色/图片：常用，青点
    };

    /// <summary>相对时间："刚刚" / "X分钟前" / "X小时前" / "X天前"。</summary>
    private static string RelTime(DateTime at)
    {
        var d = DateTime.Now - at;
        if (d.TotalSeconds < 60) return "刚刚";
        if (d.TotalMinutes < 60) return $"{Math.Max(1, (int)d.TotalMinutes)}分钟前";
        if (d.TotalHours < 24) return $"{(int)d.TotalHours}小时前";
        return $"{(int)d.TotalDays}天前";
    }
    /// <summary>用户点了一条剪贴板记录（宿主负责写回剪贴板）。</summary>
    public event Action<int>? ClipPicked;
    /// <summary>用户点了某行的删除 ×（敏感信息立刻清掉）。</summary>
    public event Action<int>? ClipDeleted;
    /// <summary>用户点了「清空」。</summary>
    public event Action? ClipCleared;
    /// <summary>用户点了「导出全部」（文字存 txt / 图片存 png 到下载目录）。</summary>
    public event Action? ClipExportAll;

    /// <summary>剪贴板页点击：命中标签/行返回 true。</summary>
    public bool HandleClipPress(Point pos)
    {
        if (!IsExpanded || Page != "clips") return false;
        // 标签切换（最优先）
        foreach (var (id, rect) in ClipFilterButtons)
            if (rect.Contains(pos))
            {
                if (_clipFilter != id) { _clipFilter = id; Dirty = true; }
                return true;
            }
        // 删除 × 优先于整行点击（× 在行热区内，先判小热区）
        foreach (var (vis, rect) in ClipDeleteRows)
            if (rect.Contains(pos))
            {
                if (vis < _clipVisibleIdx.Count) ClipDeleted?.Invoke(_clipVisibleIdx[vis]);
                return true;
            }
        if (_filesClearBtn.Contains(pos)) { FilesClearRequested?.Invoke(); return true; }
        foreach (var (path, rowRect, delRect) in _fileRows)
        {
            if (delRect.Contains(pos)) { FileRemoveRequested?.Invoke(path); return true; }
            if (rowRect.Contains(pos)) { FileRevealRequested?.Invoke(path); return true; }
        }
        if (ClipClearButton.Contains(pos)) { ClipCleared?.Invoke(); return true; }
        if (ClipExportButton.Contains(pos)) { ClipExportAll?.Invoke(); return true; }
        foreach (var (vis, rect) in ClipRows)
            if (rect.Contains(pos))
            {
                if (vis < _clipVisibleIdx.Count) ClipPicked?.Invoke(_clipVisibleIdx[vis]);
                return true;
            }
        return false;
    }

    // ==================== 展开态：四组卡片（占用 / 温度 / 上下速度 / 电池） ====================
    private void DrawMonitorPage(DrawingContext dc, Palette pal, Rect r, double y0)
    {
        if (_monitorSubView == MonitorSubView.Pet)
        {
            ProcessSortButton = default;
            ProcessCardRect = default;
            _trafficEntryPillRect = default;
            _trafficFooterRect = default;
            _calEntryPillRect = default;
            _petEntryPillRect = default;
            DrawPetCompanionSubView(dc, pal, r, y0);
            return;
        }

        if (_monitorSubView == MonitorSubView.Calendar)
        {
            ProcessSortButton = default;
            ProcessCardRect = default;
            _trafficEntryPillRect = default;
            _trafficFooterRect = default;
            _calEntryPillRect = default;
            _petEntryPillRect = default;
            DrawCalendarSubView(dc, pal, r, y0);
            return;
        }

        if (_monitorSubView == MonitorSubView.Traffic)
        {
            ProcessSortButton = default;
            ProcessCardRect = default;
            _trafficEntryPillRect = default;
            _trafficFooterRect = default;
            _calEntryPillRect = default;
            _petEntryPillRect = default;
            DrawTrafficDetailPage(dc, pal, r, y0);
            if (MonitorPaused)
            {
                var pt = RenderKit.Text("已暂停", 9.5, pal.Accent, true);
                double pw = pt.WidthIncludingTrailingWhitespace + 12;
                var pr = SafeRect(r.Right - 18 - pw, y0 - 20, pw, 16);
                dc.DrawRectangle(RenderKit.Faint(pal.Surface, 0.92), RenderKit.PenOf(pal.Accent, 0.9, 0.7),
                    new RoundedRect(pr, pal.SquareCorners ? 3 : 8));
                dc.DrawText(pt, new Point(pr.X + 6, pr.Y + 2));
            }
            return;
        }

        _petBackBtn = _petStageRect = _petStylePrevBtn = _petStyleNextBtn = _petColorPrevBtn = _petColorNextBtn = default;
        for (int i = 0; i < _petActionBtns.Length; i++) _petActionBtns[i] = default;
        for (int i = 0; i < _petAccBtns.Length; i++) _petAccBtns[i] = default;
        _calBackBtn = _calPrevBtn = _calTodayBtn = _calNextBtn = default;
        _timerPrimaryBtn = _timerResetBtn = _timerAckBtn = _timerRestartBtn = default;
        for (int i = 0; i < _timerPresetBtns.Length; i++) _timerPresetBtns[i] = default;
        _trafficBackBtn = default;
        _trafficRangeBtns[0] = _trafficRangeBtns[1] = _trafficRangeBtns[2] = default;
        _trafficResetBtn = default;
        _trafficAppSortBtn = default;
        _trafficAppCardRect = default;
        _trafficDayBarRects.Clear();
        _trafficAppRowRects.Clear();
        _trafficEntryPillRect = default;
        _trafficFooterRect = default;
        ProcessSortButton = default;
        var s = Snapshot;
        const double pad = 18, gap = 12;
        double cardW = (r.Width - pad * 2 - gap) / 2;
        double availH = r.Bottom - y0 - pad;
        if (cardW < 120 || availH < 100) return;

        // 卡片高度按内容算，不再两行均分——原来 3 行内容撑满 230px 高度，下半大片空白。
        // 上排：标题 44 + 3 行 × 37 + 12 余量 = 167
        const double headH = 42, rowH = 44, rowGap = 7;   // 行高 44：进度条下方留 16px 给历史曲线
        double topCardH = headH + 3 * rowH + rowGap;                       // 占用 / 温度：3 行 → 148
        double botCardH = Math.Max(headH + 2 * 46 + 22, headH + 86);      // 速度：2 行 + 网络标签；电池：大字 → 156
        double topH = topCardH, botH = botCardH;
        double cardRad = pal.SquareCorners ? 3 : 12;

        // 卡片外壳 + 图标标题 + 分隔线，返回内容起始 y
        // Apple 风格：卡片用 Elevated 材质色区分层级，不加描边（描边只留给浅色主题的极淡轮廓）
        double Card(double cx, double cy0, double h, string title, Glyph icon, Color accent)
        {
            var box = SafeRect(cx, cy0, cardW, h);
            dc.DrawRectangle(RenderKit.BrushOf(pal.Elevated), null, new RoundedRect(box, cardRad));
            DrawIcon(dc, icon, cx + 15, cy0 + 19, accent);
            var t = RenderKit.Text(title, 12, pal.Text, true);
            dc.DrawText(t, new Point(cx + 33, cy0 + 12));
            dc.DrawLine(RenderKit.PenOf(pal.Hairline, 1, 0.9),
                new Point(cx + 15, cy0 + 36), new Point(cx + cardW - 15, cy0 + 36));
            return cy0 + 44;
        }

        // 复用类级 _curveBuf，避免每帧分配 new double[96]

        // 一行读数：图标 + 标签 + 右对齐数值 + 进度条 +（可选）历史曲线
        // 图标 / 数值 / 进度条 / 曲线**同色**（资源色），和收起态保持一致（对齐 BrimDeck）。
        // 语义色（温度过高）优先于资源色——异常才喊。
        void Row(double cx, double yy, Glyph g, Color c, string label, string value, double frac,
                 string? warn = null, HistoryBuffer.Kind? curve = null, double curveMax = 0)
        {
            Color main = warn is not null ? pal.Warning : c;
            DrawIcon(dc, g, cx + 15, yy + 9, main);
            var lb = RenderKit.Text(label, 10, pal.TextDim);
            dc.DrawText(lb, new Point(cx + 33, yy + 3));
            var vl = RenderKit.Text(value, 14, main, true);
            dc.DrawText(vl, new Point(cx + cardW - 15 - vl.WidthIncludingTrailingWhitespace, yy - 1));
            double bx = cx + 33, bw = cardW - 48;
            dc.DrawRectangle(RenderKit.BrushOf(pal.Track), null,
                new RoundedRect(SafeRect(bx, yy + 22, bw, 4), 2));
            double f = Math.Clamp(frac, 0, 1);
            if (f > 0.002)
                dc.DrawRectangle(RenderKit.BrushOf(main), null,
                    new RoundedRect(SafeRect(bx, yy + 22, Math.Max(4, bw * f), 4), 2));
            // 历史曲线：画在进度条右侧（BrimDeck 每张读数卡旁都有一条曲线）
            if (curve is { } k && _curveBuf.Length > 1)
            {
                int n = _history.Series(k, _curveBuf.Length, _curveBuf, curveMax);
                if (n > 1)
                    RenderKit.Sparkline(dc, new Rect(bx, yy + 29, bw, 14), _curveBuf, n, main);
            }
        }


        double x1 = r.X + pad, x2 = x1 + cardW + gap;
        double y1 = y0, y2 = y1 + topH + gap;
        // 读不到显示 "--"（Reading 三态），读到 0 显示 0%
        var stt = s?.Status ?? ReadingStatus.Empty;
        string Pct(Reading<double> r, double v) => r.HasValue ? $"{Math.Round(v)}%" : "--";

        // ① 占用：CPU / 内存 / 磁盘，各用资源色 + 历史曲线（对齐 BrimDeck）
        double cy = Card(x1, y1, topH, "占用", Glyph.Cpu, ResColor(Res.Cpu, pal));
        if (s is not null && s.GpuUsage > 0)
        {
            var gx = RenderKit.Text($"GPU {Math.Round(s.GpuUsage)}%", 10, ResColor(Res.Gpu, pal), true);
            dc.DrawText(gx, new Point(x1 + cardW - 15 - gx.WidthIncludingTrailingWhitespace, y1 + 14));
        }
        // 行高 44：进度条下方留 16px 给历史曲线（否则曲线会压到下一行的标签上）
        string diskLabel = (s is not null && (s.DiskReadSpeed + s.DiskWriteSpeed) >= 1024)
            ? $"{I18n.T("磁盘")}  {I18n.T($"读 {MonitorSnapshot.FormatSpeedFixed(s.DiskReadSpeed).Trim()} 写 {MonitorSnapshot.FormatSpeedFixed(s.DiskWriteSpeed).Trim()}")}"
            : "磁盘";
        Row(x1, cy,       Glyph.Cpu,  ResColor(Res.Cpu, pal),  "CPU",      Pct(stt.Cpu, s?.CpuUsage ?? 0),           (s?.CpuUsage ?? 0) / 100,  null, HistoryBuffer.Kind.Cpu);
        Row(x1, cy + 44,  Glyph.Mem,  ResColor(Res.Mem, pal),  "内存",     Pct(stt.Memory, s?.MemoryUsagePercent ?? 0), (s?.MemoryUsagePercent ?? 0) / 100, null, HistoryBuffer.Kind.Mem);
        Row(x1, cy + 88,  Glyph.Disk, ResColor(Res.Disk, pal), diskLabel, Pct(stt.Disk, s?.DiskUsagePercent ?? 0),   (s?.DiskUsagePercent ?? 0) / 100, null, HistoryBuffer.Kind.DiskRead, 8 * 1024 * 1024);

        // ② 温度：CPU / GPU / SSD，统一采用 ≤60°绿 / 60°–90°黄 / ≥90°红 分级配色
        cy = Card(x2, y1, topH, "温度", Glyph.Thermo, ResColor(Res.Cpu, pal));
        string Deg(double? v) => v is { } x && x > 0 ? $"{Math.Round(x)}°" : "--";
        Color TCol(double? v, Color fallback) => v is { } x && x > 0 ? TempColor(x, pal) : fallback;
        Row(x2, cy,      Glyph.Thermo, TCol(s?.CpuTemp, pal.TextTertiary), "CPU", Deg(s?.CpuTemp), (s?.CpuTemp ?? 0) / 110);
        Row(x2, cy + 44, Glyph.Gpu,    TCol(s?.GpuTemp, pal.TextTertiary), "GPU", Deg(s?.GpuTemp), (s?.GpuTemp ?? 0) / 110);
        Row(x2, cy + 88, Glyph.Ssd,    TCol(s?.SsdTemp, pal.TextTertiary), "SSD", Deg(s?.SsdTemp), (s?.SsdTemp ?? 0) / 110);

        // ③ 上下速度：图标 + 数值 + 流量条（2 MB/s 为满格）+ 右上角「统计 ›」胶囊热区
        cy = Card(x1, y2, botH, "上下速度", Glyph.Down, pal.Accent);
        {
            var statFt = RenderKit.Text("统计 ›", 9.5, pal.Accent, true);
            double pw = statFt.WidthIncludingTrailingWhitespace + 12;
            double ph = 18;
            var pill = SafeRect(x1 + cardW - 14 - pw, y2 + 10, pw, ph);
            _trafficEntryPillRect = pill;
            double pillRad = pal.SquareCorners ? 3 : 6;
            dc.DrawRectangle(
                RenderKit.Faint(pal.Accent, _hoverTrafficEntry ? (pal.IsDark ? 0.30 : 0.22) : (pal.IsDark ? 0.16 : 0.11)),
                _hoverTrafficEntry ? RenderKit.PenOf(pal.Accent, 0.85, 0.65) : null,
                new RoundedRect(pill, pillRad));
            dc.DrawText(statFt, new Point(pill.X + (pw - statFt.WidthIncludingTrailingWhitespace) / 2,
                pill.Y + (ph - statFt.Height) / 2 - 0.3));
        }
        void Speed(double yy, Glyph g, Color c, string label, double v, HistoryBuffer.Kind? curve = null)
        {
            DrawIcon(dc, g, x1 + 15, yy + 11, c);
            var lb = RenderKit.Text(label, 10, pal.TextDim);
            dc.DrawText(lb, new Point(x1 + 33, yy + 6));
            var val = RenderKit.Text(MonitorSnapshot.FormatSpeedFixed(v), 16, pal.Text, true);
            dc.DrawText(val, new Point(x1 + cardW - 15 - val.WidthIncludingTrailingWhitespace, yy + 2));
            double bx = x1 + 33, bw = cardW - 48;
            dc.DrawRectangle(RenderKit.BrushOf(pal.Track), null,
                new RoundedRect(SafeRect(bx, yy + 27, bw, 3), 1.5));
            // 对数刻度：低速（几 KB/s）也能看到明显条长，2MB/s 为满格
            double f = v <= 0 ? 0 : Math.Clamp(Math.Log10(1 + v) / Math.Log10(1 + 2 * 1024 * 1024), 0, 1);
            if (f > 0.002)
                dc.DrawRectangle(RenderKit.BrushOf(c), null,
                    new RoundedRect(SafeRect(bx, yy + 27, Math.Max(4, bw * f), 3), 1.5));
            // 历史曲线（BrimDeck 每条速率旁都有曲线）
            if (curve is { } k && _curveBuf.Length > 1)
            {
                int n = _history.Series(k, _curveBuf.Length, _curveBuf, 2 * 1024 * 1024);
                if (n > 1) RenderKit.Sparkline(dc, new Rect(bx, yy + 33, bw, 14), _curveBuf, n, c);
            }
        }
        Speed(cy,      Glyph.Down, DownC, "下行", s?.DownloadSpeed ?? 0, HistoryBuffer.Kind.Down);
        Speed(cy + 46, Glyph.Up,   UpC,   "上行", s?.UploadSpeed ?? 0, HistoryBuffer.Kind.Up);
        // 卡底信息位：今日流量 / 运行时长（可点击下钻流量统计） + 右侧电池
        string uptimePart = s is { UptimeHours: > 0 }
            ? $" · {I18n.T($"运行 {MonitorSnapshot.FormatUptime(s.UptimeHours)}")}"
            : "";
        string linkTypeText = !string.IsNullOrEmpty(s?.LinkType) ? I18n.T(s.LinkType) : "--";
        string netFooter = s is not null && (s.TodayDownload > 0 || s.TodayUpload > 0)
            ? $"{I18n.T("今日")} ↓{MonitorSnapshot.FormatBytes(s.TodayDownload)} ↑{MonitorSnapshot.FormatBytes(s.TodayUpload)}{uptimePart}"
            : $"{I18n.T("网络")} {linkTypeText}{uptimePart}";
        double footMaxW = s?.BatteryPercent is not null ? cardW * 0.62 : cardW - 30;
        var link = RenderKit.Trimmed(netFooter, 9.5, _hoverTrafficEntry ? pal.Accent : pal.TextTertiary, footMaxW, _hoverTrafficEntry);
        var footHit = SafeRect(x1 + 11, y2 + botH - 21, Math.Min(cardW - 22, link.WidthIncludingTrailingWhitespace + 10), 17);
        _trafficFooterRect = footHit;
        if (_hoverTrafficEntry)
        {
            dc.DrawRectangle(RenderKit.Faint(pal.Accent, pal.IsDark ? 0.14 : 0.10), null,
                new RoundedRect(footHit, pal.SquareCorners ? 2 : 5));
        }
        dc.DrawText(link, new Point(x1 + 15, y2 + botH - 18));
        if (s?.BatteryPercent is { } bp0)
        {
            Color bc0 = bp0 <= 20 ? pal.Up : ResColor(Res.Batt, pal);
            string battText = $"{I18n.T("电池")} {Math.Round(bp0)}%" + (s.BatteryCharging ? $" · {I18n.T("充电中")}" : "");
            var bt = RenderKit.Text(battText, 10, bc0, true);
            dc.DrawText(bt, new Point(x1 + cardW - 16 - bt.WidthIncludingTrailingWhitespace, y2 + botH - 18));
        }

        // ④ 应用榜（右下）：真实应用图标 + 名称 + 数值，右上角「CPU / 内存」切换排序依据。
        //    对齐 BrimDeck 监控页右区。电池信息挪到速度卡底部（那里本来就有"网络"这类信息位）。
        ProcessCardRect = SafeRect(x2, y2, cardW, botH);
        cy = Card(x2, y2, botH, ProcessListByMemory ? "占用最高 · 内存" : "占用最高 · CPU", Glyph.Ping, pal.Accent);

        // 右上角：CPU / 内存 分段切换
        {
            double sw = 96, sx2 = x2 + cardW - 15 - sw, sy2 = y2 + 10;
            dc.DrawRectangle(RenderKit.BrushOf(pal.Track), null, new RoundedRect(SafeRect(sx2, sy2, sw, 20), 6));
            void Seg(string label, bool on, double off)
            {
                var t = RenderKit.Text(label, 10, on ? pal.Surface : pal.TextDim, on);
                var bxx = SafeRect(sx2 + off, sy2, sw / 2, 20);
                if (on) dc.DrawRectangle(RenderKit.BrushOf(pal.Accent), null, new RoundedRect(bxx, 6));
                dc.DrawText(t, new Point(sx2 + off + (sw / 2 - t.WidthIncludingTrailingWhitespace) / 2, sy2 + 4));
            }
            Seg("CPU", !ProcessListByMemory, 0);
            Seg("内存", ProcessListByMemory, sw / 2);
            ProcessSortButton = SafeRect(sx2, sy2, sw, 20);
        }

        // 榜体：图标 + 名称 + 右侧数值（悬停时冻结行序、数值照常更新）
        var rawList = ProcessListByMemory ? (s?.TopProcessesByMem ?? System.Array.Empty<Island.Core.Monitoring.TopProcess>())
                                          : (s?.TopProcesses ?? System.Array.Empty<Island.Core.Monitoring.TopProcess>());
        var list = _procFreezer.Apply(rawList, frozen: HoverProcessCard, sortKey: ProcessListByMemory ? "mem" : "cpu");
        int rows = Math.Min(list.Length, 5);   // 数组用 Length：.Count 是 LINQ 扩展方法（方法组）
        for (int i = 0; i < rows; i++)
        {
            var tp = list[i];
            double ry = cy + i * 21;
            // 图标：优先真实应用图标，取不到用首字母圆底兜底
            byte[]? iconBytes = tp.ExePath is { Length: > 0 } ep ? AppIcons?.Get(ep) : null;
            var bmp = RenderKit.Bitmap(iconBytes);
            if (bmp is not null)
            {
                RenderKit.DrawBitmap(dc, bmp, new Rect(x2 + 16, ry, 15, 15));
            }
            else
            {
                var initial = RenderKit.Text(string.IsNullOrEmpty(tp.Name) ? "?" : tp.Name[..1].ToUpperInvariant(), 9, pal.Text, true);
                dc.DrawEllipse(RenderKit.BrushOf(pal.Track), null, new Point(x2 + 23, ry + 8), 8, 8);
                dc.DrawText(initial, new Point(x2 + 23 - initial.Width / 2, ry + 3));
            }
            var nm = RenderKit.Trimmed(tp.Name, 11, pal.Text, cardW - 110, false);
            dc.DrawText(nm, new Point(x2 + 38, ry + 1));
            string val = ProcessListByMemory ? $"{tp.MemoryMB:F0} MB" : $"{tp.CpuPercent:F0}%";
            var vt = RenderKit.Text(val, 11, pal.TextDim, true);
            dc.DrawText(vt, new Point(x2 + cardW - 16 - vt.WidthIncludingTrailingWhitespace, ry + 1));
        }
        if (rows == 0)
        {
            var none = RenderKit.Text(s?.TopProcesses is null ? "未采集（仅监控页读取）" : "暂无高占用应用", 10.5, pal.TextTertiary);
            dc.DrawText(none, new Point(x2 + 16, cy + 8));
        }

        // ⑤ 底部：左侧读数健康状态 + 右侧「宠物」「月历与倒计时」二级下钻快捷徽标（绝不增第 7 个顶栏页签）
        double statusY = Math.Min(r.Bottom - 20, y2 + botH + 9);
        string calPillLabel = _countdown.IsActive
            ? $"⏱ {_countdown.FormattedRemaining} · {I18n.T("月历与倒计时")} ›"
            : $"{DateTime.Today:MM/dd} · {I18n.T("月历与倒计时")} ›";
        var calPillFt = RenderKit.Trimmed(calPillLabel, 9.5, pal.Accent, Math.Max(110, r.Width * 0.36), true);
        double calPillW = Math.Clamp(calPillFt.WidthIncludingTrailingWhitespace + 14, 72, r.Width * 0.40);
        _calEntryPillRect = SafeRect(r.Right - pad - calPillW, statusY - 3, calPillW, 18);
        dc.DrawRectangle(
            RenderKit.Faint(pal.Accent, _hoverCalEntry ? (pal.IsDark ? 0.28 : 0.22) : (pal.IsDark ? 0.14 : 0.10)),
            _hoverCalEntry ? RenderKit.PenOf(pal.Accent, 0.85, 0.65) : null,
            new RoundedRect(_calEntryPillRect, pal.SquareCorners ? 3 : 9));
        dc.DrawText(calPillFt, new Point(
            _calEntryPillRect.X + (_calEntryPillRect.Width - calPillFt.WidthIncludingTrailingWhitespace) / 2,
            _calEntryPillRect.Y + (_calEntryPillRect.Height - calPillFt.Height) / 2 - 0.3));

        int petLv = Math.Max(1, _petState.Level);
        string petPillLabel = $"♥ {I18n.T("宠物")} · Lv.{petLv} ›";
        var petPillFt = RenderKit.Trimmed(petPillLabel, 9.5, pal.Accent, Math.Max(74, r.Width * 0.24), true);
        double petPillW = Math.Clamp(petPillFt.WidthIncludingTrailingWhitespace + 14, 66, r.Width * 0.26);
        _petEntryPillRect = SafeRect(_calEntryPillRect.X - 6 - petPillW, statusY - 3, petPillW, 18);
        dc.DrawRectangle(
            RenderKit.Faint(pal.Accent, _hoverPetEntry ? (pal.IsDark ? 0.28 : 0.22) : (pal.IsDark ? 0.14 : 0.10)),
            _hoverPetEntry ? RenderKit.PenOf(pal.Accent, 0.85, 0.65) : null,
            new RoundedRect(_petEntryPillRect, pal.SquareCorners ? 3 : 9));
        dc.DrawText(petPillFt, new Point(
            _petEntryPillRect.X + (_petEntryPillRect.Width - petPillFt.WidthIncludingTrailingWhitespace) / 2,
            _petEntryPillRect.Y + (_petEntryPillRect.Height - petPillFt.Height) / 2 - 0.3));

        double statusMaxW = Math.Max(70, _petEntryPillRect.X - (r.X + pad) - 10);
        if (s is not null)
        {
            var problems = new List<string>();
            void Check(string name, Reading<double> r)
            {
                if (r.HasValue || r.Reason == "尚未读取" || r.Reason == "首个采样周期") return;
                if (r.Reason == "无内置电池") return;   // 台式机，正常
                string colon = I18n.Current == AppLanguage.En ? ": " : "：";
                problems.Add($"{I18n.T(name)}{colon}{I18n.T(r.Reason)}");
            }
            Check("CPU", stt.Cpu); Check("内存", stt.Memory); Check("磁盘", stt.Disk);
            Check("网速", stt.NetDown); Check("CPU 温度", stt.CpuTemp); Check("GPU 温度", stt.GpuTemp);
            Check("SSD 温度", stt.SsdTemp);
            if (problems.Count > 0)
            {
                var line = RenderKit.Trimmed("⚠ " + string.Join(" · ", problems), 9, pal.Warning, statusMaxW, false);
                dc.DrawText(line, new Point(r.X + pad, statusY));
            }
            else
            {
                var ok = RenderKit.Text("读数正常", 9, pal.TextTertiary);
                dc.DrawText(ok, new Point(r.X + pad, statusY));
            }
        }
        if (MonitorPaused)
        {
            var pt = RenderKit.Text("已暂停", 9.5, pal.Accent, true);
            double pw = pt.WidthIncludingTrailingWhitespace + 12;
            var pr = SafeRect(r.Right - pad - pw, y0 - 20, pw, 16);
            dc.DrawRectangle(RenderKit.Faint(pal.Surface, 0.92), RenderKit.PenOf(pal.Accent, 0.9, 0.7),
                new RoundedRect(pr, pal.SquareCorners ? 3 : 8));
            dc.DrawText(pt, new Point(pr.X + 6, pr.Y + 2));
        }
    }

    // ==================== 监控页二级下钻：宠物伙伴子视图 ====================

    private void DrawPetCompanionSubView(DrawingContext dc, Palette pal, Rect r, double y0)
    {
        _petBackBtn = _petDetachBtn = _petStageRect = _petStylePrevBtn = _petStyleNextBtn = _petColorPrevBtn = _petColorNextBtn = default;
        for (int i = 0; i < _petActionBtns.Length; i++) _petActionBtns[i] = default;
        for (int i = 0; i < _petAccBtns.Length; i++) _petAccBtns[i] = default;

        const double pad = 16;
        double left = r.X + pad;
        double W = Math.Max(220, r.Width - pad * 2);
        double cardRad = pal.SquareCorners ? 3 : 11;
        double btnRad = pal.SquareCorners ? 3 : 7;

        var st = _petState;
        int level = Math.Max(1, st.Level);
        int span = Math.Max(1, st.LevelSpan);
        double frac = st.IsMaxLevel ? 1.0 : Math.Clamp((double)st.LevelProgress / span, 0.0, 1.0);
        string moodLabel = I18n.T(PetCompanionCatalog.GetMoodLabel(st.EffectiveMood));

        Rect PillBtn(string key, string text, double x, double y, double w, double h, bool primary = false, bool disabled = false)
        {
            bool hov = !disabled && _hoverPetBtn == key;
            var rect = SafeRect(x, y, w, h);
            IBrush bg = disabled
                ? RenderKit.Faint(pal.Track, 0.42)
                : primary
                    ? RenderKit.Faint(pal.Accent, hov ? 1.0 : 0.88)
                    : RenderKit.Faint(pal.Elevated, hov ? 0.98 : 0.84);
            IPen? pen = primary
                ? null
                : RenderKit.PenOf(hov ? pal.Accent : pal.Rim, 0.85, disabled ? 0.30 : (hov ? 0.78 : 0.52));
            dc.DrawRectangle(bg, pen, new RoundedRect(rect, btnRad));
            Color fg = disabled ? pal.TextTertiary : (primary ? pal.Surface : (hov ? pal.Text : pal.TextDim));
            var ft = RenderKit.Trimmed(I18n.T(text), 9.8, fg, Math.Max(24, rect.Width - 10), primary || hov);
            dc.DrawText(ft, new Point(
                rect.X + (rect.Width - ft.WidthIncludingTrailingWhitespace) / 2,
                rect.Y + (rect.Height - ft.Height) / 2 - 0.3));
            return rect;
        }

        // ① 顶部控制栏：← 返回 | 宠物伙伴 | 放到桌面/收回灵动岛 | 当前心情胶囊
        var backFt = RenderKit.Text("← 返回", 9.8, pal.TextDim);
        double backW = Math.Clamp(backFt.WidthIncludingTrailingWhitespace + 16, 56, 92);
        _petBackBtn = PillBtn("back", "← 返回", left, y0, backW, 22);

        var moodBadgeFt = RenderKit.Trimmed(moodLabel, 9.6, pal.Accent, 136, true);
        double moodBadgeW = Math.Clamp(moodBadgeFt.WidthIncludingTrailingWhitespace + 16, 54, 148);
        var moodBadgeRect = SafeRect(left + W - moodBadgeW, y0 + 1, moodBadgeW, 20);
        dc.DrawRectangle(RenderKit.Faint(pal.Accent, pal.IsDark ? 0.18 : 0.12),
            RenderKit.PenOf(pal.Accent, 0.75, 0.50), new RoundedRect(moodBadgeRect, pal.SquareCorners ? 3 : 10));
        dc.DrawText(moodBadgeFt, new Point(
            moodBadgeRect.X + (moodBadgeRect.Width - moodBadgeFt.WidthIncludingTrailingWhitespace) / 2,
            moodBadgeRect.Y + (moodBadgeRect.Height - moodBadgeFt.Height) / 2 - 0.3));

        string detachLabel = _petDetached ? "收回灵动岛" : "放到桌面";
        var detachFt = RenderKit.Trimmed(I18n.T(detachLabel), 9.6, pal.Text, 136, true);
        double detachW = Math.Clamp(detachFt.WidthIncludingTrailingWhitespace + 18, 72, 144);
        _petDetachBtn = PillBtn("detach", detachLabel, moodBadgeRect.X - detachW - 6, y0, detachW, 22, primary: _petDetached);

        double titleAvail = Math.Max(48, _petDetachBtn.X - (_petBackBtn.Right + 10) - 6);
        var titleFt = RenderKit.Trimmed(I18n.T("宠物伙伴"), 12.5, pal.Text, titleAvail, true);
        dc.DrawText(titleFt, new Point(_petBackBtn.Right + 10, y0 + (22 - titleFt.Height) / 2));

        // ② 主视觉区：左大号互动舞台 + 右好感进度/今日统计/3 轻互动按钮
        double heroY = y0 + 28;
        const double heroH = 148;
        const double colGap = 10;
        double stageW = Math.Clamp(W * 0.40, 180, 220);
        double infoW = Math.Max(180, W - stageW - colGap);

        _petStageRect = SafeRect(left, heroY, stageW, heroH);
        bool stageGlow = _petStageHover || st.PurrIntensity > 0.05 || st.CelebrateIntensity > 0.05;
        dc.DrawRectangle(
            RenderKit.Faint(pal.Elevated, pal.IsDark ? 0.90 : 0.96),
            RenderKit.PenOf(stageGlow ? pal.Accent : pal.Rim, stageGlow ? 1.1 : 0.8, stageGlow ? 0.78 : 0.52),
            new RoundedRect(_petStageRect, cardRad));

        // 实时 2x 宠物矢量预览（跟随光标、点击戳戳、悬停轻抚触发呼噜；拖出至桌面时轻度柔化并显示悬浮徽标）
        _petStageCenter = new Point(_petStageRect.X + _petStageRect.Width * 0.5, _petStageRect.Y + _petStageRect.Height * 0.44);
        Pet.CpuTemp = Snapshot?.CpuTemp;
        Pet.DiskActive = OperatingSystem.IsMacOS() ? 0 : (Snapshot?.DiskUsagePercent ?? 0);
        Pet.SurfaceColor = pal.Elevated;
        Pet.AccentColor = pal.Accent;
        Pet.Draw(dc, _petStageCenter.X, _petStageCenter.Y, 1.58, _petDetached ? 0.46 : 1.0, _petStageLook, _petStageHover);

        // 已在桌面悬浮徽标（舞台左上角）
        if (_petDetached)
        {
            var floatFt = RenderKit.Trimmed(I18n.T("已在桌面悬浮"), 8.8, pal.Accent, stageW * 0.62, true);
            double fw = Math.Clamp(floatFt.WidthIncludingTrailingWhitespace + 12, 52, stageW - 16);
            var fRect = SafeRect(_petStageRect.X + 8, _petStageRect.Y + 8, fw, 18);
            dc.DrawRectangle(RenderKit.Faint(pal.Accent, pal.IsDark ? 0.22 : 0.14),
                RenderKit.PenOf(pal.Accent, 0.8, 0.65), new RoundedRect(fRect, pal.SquareCorners ? 3 : 9));
            dc.DrawText(floatFt, new Point(
                fRect.X + (fRect.Width - floatFt.WidthIncludingTrailingWhitespace) / 2,
                fRect.Y + (fRect.Height - floatFt.Height) / 2 - 0.3));
        }

        // 舞台右上角：瞬态互动情绪气泡芯片
        if (st.Bubble.Active && !string.IsNullOrWhiteSpace(st.Bubble.Text))
        {
            double fade = Math.Clamp(st.Bubble.RemainingSeconds / 0.25, 0.0, 1.0);
            var bFt = RenderKit.Trimmed(I18n.T(st.Bubble.Text), 9.4, pal.Text, stageW * 0.62, true);
            double bw = Math.Clamp(bFt.WidthIncludingTrailingWhitespace + 14, 38, stageW - 16);
            var bRect = SafeRect(_petStageRect.Right - bw - 8, _petStageRect.Y + 8, bw, 20);
            using (dc.PushOpacity(fade))
            {
                dc.DrawRectangle(RenderKit.Faint(pal.Surface, 0.95), RenderKit.PenOf(pal.Accent, 0.85, 0.7),
                    new RoundedRect(bRect, pal.SquareCorners ? 3 : 10));
                dc.DrawText(bFt, new Point(
                    bRect.X + (bRect.Width - bFt.WidthIncludingTrailingWhitespace) / 2,
                    bRect.Y + (bRect.Height - bFt.Height) / 2 - 0.3));
            }
        }

        // 舞台底部提示语
        string stageTip = _petDetached ? "悬停轻抚小形象可触发呼噜互动" : "拖出宠物或点击放到桌面";
        var tipFt = RenderKit.Trimmed(I18n.T(stageTip), 8.8, pal.TextTertiary, stageW - 16, false);
        dc.DrawText(tipFt, new Point(
            _petStageRect.X + (_petStageRect.Width - tipFt.WidthIncludingTrailingWhitespace) / 2,
            _petStageRect.Bottom - tipFt.Height - 8));

        // 右卡：等级、亲密度进度条、今日统计、3 个轻互动按钮
        var infoCard = SafeRect(_petStageRect.Right + colGap, heroY, infoW, heroH);
        dc.DrawRectangle(
            RenderKit.Faint(pal.Elevated, pal.IsDark ? 0.88 : 0.95),
            RenderKit.PenOf(pal.Rim, 0.8, 0.52),
            new RoundedRect(infoCard, cardRad));

        double ix = infoCard.X + 12;
        double iw = Math.Max(120, infoCard.Width - 24);
        double iy = infoCard.Y + 11;

        var lvBadgeFt = RenderKit.Text($"Lv.{level}", 10.5, pal.Surface, true);
        double lvBadgeW = Math.Max(36, lvBadgeFt.WidthIncludingTrailingWhitespace + 12);
        var lvBadgeRect = SafeRect(ix, iy, lvBadgeW, 20);
        dc.DrawRectangle(RenderKit.BrushOf(pal.Accent), null, new RoundedRect(lvBadgeRect, pal.SquareCorners ? 3 : 10));
        dc.DrawText(lvBadgeFt, new Point(
            lvBadgeRect.X + (lvBadgeRect.Width - lvBadgeFt.WidthIncludingTrailingWhitespace) / 2,
            lvBadgeRect.Y + (lvBadgeRect.Height - lvBadgeFt.Height) / 2 - 0.3));

        string progressLabel = st.IsMaxLevel ? I18n.T("已满级") : $"{st.LevelProgress}/{span}";
        var progFt = RenderKit.Text(progressLabel, 10, st.IsMaxLevel ? pal.Accent : pal.TextDim, true);
        dc.DrawText(progFt, new Point(ix + iw - progFt.WidthIncludingTrailingWhitespace, iy + 3));

        double affAvail = Math.Max(48, (ix + iw - progFt.WidthIncludingTrailingWhitespace) - (lvBadgeRect.Right + 8) - 6);
        var affFt = RenderKit.Trimmed(I18n.T("亲密度"), 11, pal.Text, affAvail, true);
        dc.DrawText(affFt, new Point(lvBadgeRect.Right + 8, iy + 2.5));

        // 亲密进度条
        double barY = iy + 27;
        dc.DrawRectangle(RenderKit.BrushOf(pal.Track), null, new RoundedRect(SafeRect(ix, barY, iw, 6), 3));
        if (frac > 0.005)
            dc.DrawRectangle(RenderKit.BrushOf(pal.Accent), null, new RoundedRect(SafeRect(ix, barY, Math.Max(6, iw * frac), 6), 3));

        // 今日陪伴与互动统计
        double statY = barY + 13;
        string compStr = I18n.T($"已陪伴 {st.TodayCompanionMinutes} 分钟");
        string interStr = I18n.T($"{st.TodayInteractions} 次互动");
        var statFt = RenderKit.Trimmed($"{compStr} · {interStr}", 9.6, pal.TextDim, iw, false);
        dc.DrawText(statFt, new Point(ix, statY));

        string moodRowText = $"{I18n.T("当前心情")}: {moodLabel}";
        var moodRowFt = RenderKit.Trimmed(moodRowText, 9.4, pal.TextTertiary, iw, false);
        dc.DrawText(moodRowFt, new Point(ix, statY + 17));

        // 3 个轻互动按钮：摸摸头 / 投喂零食 / 逗一逗
        double actY = infoCard.Bottom - 40;
        const double actGap = 6, actH = 29;
        double actW = Math.Max(50, (iw - actGap * 2) / 3.0);
        _petActionBtns[0] = PillBtn("act0", "摸摸头", ix, actY, actW, actH, primary: true);
        _petActionBtns[1] = PillBtn("act1", "投喂零食", ix + actW + actGap, actY, actW, actH);
        _petActionBtns[2] = PillBtn("act2", "逗一逗", ix + (actW + actGap) * 2, actY, actW, actH);

        // ③ 配饰选择器卡片（2 行 × 4 列，解锁可点、未解锁灰显 Lv.X 解锁）
        double accCardY = heroY + heroH + 10;
        const double accCardH = 98;
        var accCard = SafeRect(left, accCardY, W, accCardH);
        dc.DrawRectangle(
            RenderKit.Faint(pal.Elevated, pal.IsDark ? 0.88 : 0.95),
            RenderKit.PenOf(pal.Rim, 0.8, 0.52),
            new RoundedRect(accCard, cardRad));

        double ax0 = accCard.X + 12;
        double aw = Math.Max(180, accCard.Width - 24);
        var accTitleFt = RenderKit.Text("配饰", 10.8, pal.Text, true);
        dc.DrawText(accTitleFt, new Point(ax0, accCard.Y + 8));

        string effAccLabel = PetCompanionCatalog.TryGetAccessory(st.EffectiveAccessory, out var effInfo)
            ? I18n.T(effInfo.Label) : I18n.T("无配饰");
        var effAccFt = RenderKit.Trimmed(effAccLabel, 9.4, pal.TextTertiary, aw * 0.5, false);
        dc.DrawText(effAccFt, new Point(ax0 + aw - effAccFt.WidthIncludingTrailingWhitespace, accCard.Y + 9));

        const double cellGapX = 6, cellGapY = 6, cellH = 28;
        double cellW = Math.Max(46, (aw - cellGapX * 3) / 4.0);
        double gridTop = accCard.Y + 29;
        for (int i = 0; i < PetAccessoryOrder.Length && i < _petAccBtns.Length; i++)
        {
            string accId = PetAccessoryOrder[i];
            if (!PetCompanionCatalog.TryGetAccessory(accId, out var info)) continue;
            bool unlocked = level >= info.UnlockLevel;
            bool selected = string.Equals(ConfiguredPetAccessory, accId, StringComparison.OrdinalIgnoreCase);
            bool hov = unlocked && _hoverPetBtn == $"acc{i}";
            int row = i / 4;
            int col = i % 4;
            var cell = SafeRect(ax0 + col * (cellW + cellGapX), gridTop + row * (cellH + cellGapY), cellW, cellH);
            _petAccBtns[i] = cell;

            IBrush bg = !unlocked
                ? RenderKit.Faint(pal.Track, 0.36)
                : selected
                    ? RenderKit.Faint(pal.Accent, pal.IsDark ? 0.24 : 0.16)
                    : RenderKit.Faint(pal.Surface, hov ? 0.92 : 0.66);
            IPen pen = !unlocked
                ? RenderKit.PenOf(pal.Rim, 0.7, 0.28)
                : RenderKit.PenOf(selected || hov ? pal.Accent : pal.Rim, selected ? 1.05 : 0.8, selected ? 0.85 : (hov ? 0.7 : 0.45));
            dc.DrawRectangle(bg, pen, new RoundedRect(cell, btnRad));

            if (unlocked)
            {
                var lblFt = RenderKit.Trimmed(I18n.T(info.Label), 9.6, selected ? pal.Accent : pal.Text, cell.Width - 10, selected || hov);
                dc.DrawText(lblFt, new Point(
                    cell.X + (cell.Width - lblFt.WidthIncludingTrailingWhitespace) / 2,
                    cell.Y + (cell.Height - lblFt.Height) / 2 - 0.3));
            }
            else
            {
                var lblFt = RenderKit.Trimmed(I18n.T(info.Label), 8.6, pal.TextTertiary, cell.Width - 8, false);
                var lockFt = RenderKit.Trimmed(I18n.T($"Lv.{info.UnlockLevel} 解锁"), 8.0, pal.TextTertiary, cell.Width - 8, false);
                dc.DrawText(lblFt, new Point(
                    cell.X + (cell.Width - lblFt.WidthIncludingTrailingWhitespace) / 2,
                    cell.Y + 2));
                dc.DrawText(lockFt, new Point(
                    cell.X + (cell.Width - lockFt.WidthIncludingTrailingWhitespace) / 2,
                    cell.Y + cell.Height - lockFt.Height - 2));
            }
        }

        // ④ 外观与配色快捷切换栏（款式 & 配色双循环器）
        double lookY = accCardY + accCardH + 10;
        double lookH = Math.Clamp(r.Bottom - lookY - 12, 48, 58);
        var lookCard = SafeRect(left, lookY, W, lookH);
        dc.DrawRectangle(
            RenderKit.Faint(pal.Elevated, pal.IsDark ? 0.88 : 0.95),
            RenderKit.PenOf(pal.Rim, 0.8, 0.52),
            new RoundedRect(lookCard, cardRad));

        double lx0 = lookCard.X + 12;
        double lw = Math.Max(180, lookCard.Width - 24);
        var lookTitleFt = RenderKit.Text("外观与配色", 10.2, pal.TextDim, true);
        dc.DrawText(lookTitleFt, new Point(lx0, lookCard.Y + 6));

        double cycY = lookCard.Y + 24;
        const double cycH = 24, arrowW = 24;
        double halfW = Math.Max(90, (lw - 10) / 2.0);

        string curStyleLabel = Pet.Style;
        foreach (var (id, lbl) in PetFaceAv.Styles)
            if (id == Pet.Style) { curStyleLabel = I18n.T(lbl); break; }
        string curColorLabel = Pet.ColorTheme;
        foreach (var (id, lbl) in PetFaceAv.ColorThemes)
            if (id == Pet.ColorTheme) { curColorLabel = I18n.T(lbl); break; }

        void DrawCycler(string prevKey, string nextKey, string valueText, double x, out Rect prevR, out Rect nextR)
        {
            prevR = PillBtn(prevKey, "‹", x, cycY, arrowW, cycH);
            nextR = PillBtn(nextKey, "›", x + halfW - arrowW, cycY, arrowW, cycH);
            var mid = SafeRect(prevR.Right + 4, cycY, Math.Max(20, halfW - arrowW * 2 - 8), cycH);
            dc.DrawRectangle(RenderKit.Faint(pal.Surface, 0.65), RenderKit.PenOf(pal.Rim, 0.7, 0.4), new RoundedRect(mid, btnRad));
            var vFt = RenderKit.Trimmed(valueText, 9.6, pal.Text, mid.Width - 10, true);
            dc.DrawText(vFt, new Point(
                mid.X + (mid.Width - vFt.WidthIncludingTrailingWhitespace) / 2,
                mid.Y + (mid.Height - vFt.Height) / 2 - 0.3));
        }

        DrawCycler("style-prev", "style-next", curStyleLabel, lx0, out _petStylePrevBtn, out _petStyleNextBtn);
        DrawCycler("color-prev", "color-next", curColorLabel, lx0 + halfW + 10, out _petColorPrevBtn, out _petColorNextBtn);
    }

    // ==================== 监控页二级下钻：月历 / 农历 + 倒计时 / 番茄钟子视图 ====================

    private CalendarMonthGrid GetCachedMonthGrid(int year, int month, DateTime today)
    {
        if (_calGridCache is not null && _calCacheYear == year && _calCacheMonth == month && _calCacheToday == today)
            return _calGridCache;
        _calCacheYear = year;
        _calCacheMonth = month;
        _calCacheToday = today;
        return _calGridCache = LunarCalendarEngine.BuildMonthGrid(year, month, today);
    }

    private void DrawCalendarSubView(DrawingContext dc, Palette pal, Rect r, double y0)
    {
        _calBackBtn = _calPrevBtn = _calTodayBtn = _calNextBtn = default;
        _timerPrimaryBtn = _timerResetBtn = _timerAckBtn = _timerRestartBtn = default;
        for (int i = 0; i < _timerPresetBtns.Length; i++) _timerPresetBtns[i] = default;

        const double pad = 16;
        double left = r.X + pad;
        double W = Math.Max(200, r.Width - pad * 2);
        double cardRad = pal.SquareCorners ? 3 : 11;
        double btnRad = pal.SquareCorners ? 3 : 7;
        DateTime today = DateTime.Today;
        var grid = GetCachedMonthGrid(_calYear, _calMonth, today);

        Rect PillBtn(string key, string text, double x, double y, double w, double h, bool primary = false)
        {
            bool hov = _hoverCalBtn == key;
            var rect = SafeRect(x, y, w, h);
            IBrush bg = primary
                ? RenderKit.Faint(pal.Accent, hov ? 1.0 : 0.90)
                : RenderKit.Faint(pal.Elevated, hov ? 0.98 : 0.84);
            IPen? pen = primary
                ? null
                : RenderKit.PenOf(hov ? pal.Accent : pal.Rim, 0.85, hov ? 0.75 : 0.55);
            dc.DrawRectangle(bg, pen, new RoundedRect(rect, btnRad));
            var ft = RenderKit.Text(text, 9.8, primary ? pal.Surface : (hov ? pal.Text : pal.TextDim), primary || hov);
            dc.DrawText(ft, new Point(rect.X + (rect.Width - ft.WidthIncludingTrailingWhitespace) / 2,
                rect.Y + (rect.Height - ft.Height) / 2 - 0.3));
            return rect;
        }

        // ① 顶部控制栏：← 返回 | 2026-12 丙午马年 | ‹ 今天 ›
        var backFt = RenderKit.Text("← 返回", 9.8, pal.TextDim);
        double backW = Math.Clamp(backFt.WidthIncludingTrailingWhitespace + 16, 56, 92);
        _calBackBtn = PillBtn("back", "← 返回", left, y0, backW, 22);

        double rightX = left + W;
        _calNextBtn = PillBtn("next", "›", rightX - 24, y0, 24, 22);
        rightX -= 28;
        var todayFt = RenderKit.Text("今天", 9.8, pal.Text);
        double todayW = Math.Clamp(todayFt.WidthIncludingTrailingWhitespace + 14, 42, 74);
        _calTodayBtn = PillBtn("today", "今天", rightX - todayW, y0, todayW, 22);
        rightX -= todayW + 4;
        _calPrevBtn = PillBtn("prev", "‹", rightX - 24, y0, 24, 22);
        rightX -= 28;

        string monthHeader = string.IsNullOrEmpty(grid.LunarYearHeader)
            ? $"{grid.Year}-{grid.Month:D2}"
            : $"{grid.Year}-{grid.Month:D2} · {grid.LunarYearHeader}";
        double titleAvail = Math.Max(80, rightX - (_calBackBtn.Right + 10));
        var mhFt = RenderKit.Trimmed(monthHeader, 12, pal.Text, titleAvail, true);
        dc.DrawText(mhFt, new Point(_calBackBtn.Right + 10, y0 + (22 - mhFt.Height) / 2));

        // ② 农历今日 + 最近法定节假日倒计时条
        double stripY = y0 + 28;
        var stripRect = SafeRect(left, stripY, W, 24);
        dc.DrawRectangle(RenderKit.Faint(pal.Elevated, 0.85), RenderKit.PenOf(pal.Rim, 0.75, 0.5), new RoundedRect(stripRect, 8));

        string todayLunar = LunarCalendarEngine.FormatLunarDate(today);
        string leftInfo = string.IsNullOrEmpty(todayLunar)
            ? $"{today:yyyy-MM-dd}"
            : $"{I18n.T("农历")} · {todayLunar}";
        var hc = LunarCalendarEngine.GetNextHolidayCountdown(today);
        string rightInfo = "";
        if (hc is not null)
        {
            rightInfo = hc.IsToday
                ? I18n.T($"距离 {hc.Name} 就是今天")
                : I18n.T($"距离 {hc.Name} 还有 {hc.DaysRemaining} 天");
        }
        double rightReserve = 0;
        if (!string.IsNullOrEmpty(rightInfo))
        {
            var rFt = RenderKit.Text(rightInfo, 9.6, pal.Accent, true);
            rightReserve = rFt.WidthIncludingTrailingWhitespace + 18;
            var badgeBox = SafeRect(stripRect.Right - rightReserve + 2, stripRect.Y + 3, rightReserve - 6, 18);
            dc.DrawRectangle(RenderKit.Faint(pal.Accent, 0.16), null, new RoundedRect(badgeBox, 6));
            dc.DrawText(rFt, new Point(badgeBox.X + (badgeBox.Width - rFt.WidthIncludingTrailingWhitespace) / 2,
                badgeBox.Y + (badgeBox.Height - rFt.Height) / 2 - 0.3));
        }
        var lFt = RenderKit.Trimmed(leftInfo, 9.8, pal.TextDim, Math.Max(80, W - rightReserve - 16), false);
        dc.DrawText(lFt, new Point(stripRect.X + 10, stripRect.Y + (24 - lFt.Height) / 2));

        // ③ 6×7 阴阳双历网格卡
        double gridY = stripY + 30;
        const double gridH = 216;
        var gridCard = SafeRect(left, gridY, W, gridH);
        dc.DrawRectangle(RenderKit.Faint(pal.Elevated, pal.IsDark ? 0.86 : 0.94),
            RenderKit.PenOf(pal.Rim, 0.8, 0.55), new RoundedRect(gridCard, cardRad));

        double innerX = gridCard.X + 8;
        double innerW = Math.Max(140, gridCard.Width - 16);
        double colW = innerW / 7.0;
        string[] weekHeaders = { "一", "二", "三", "四", "五", "六", "日" };
        for (int c = 0; c < 7; c++)
        {
            var wh = RenderKit.Text(weekHeaders[c], 9.2, c >= 5 ? pal.Accent : pal.TextTertiary, true);
            dc.DrawText(wh, new Point(innerX + c * colW + (colW - wh.WidthIncludingTrailingWhitespace) / 2, gridCard.Y + 5));
        }
        dc.DrawLine(RenderKit.PenOf(pal.Hairline, 0.8, 0.5),
            new Point(innerX, gridCard.Y + 21), new Point(innerX + innerW, gridCard.Y + 21));

        double cellsTop = gridCard.Y + 24;
        double cellH = (gridH - 28) / 6.0;
        Color holCol = ReadableCached(DownC, pal);
        Color workCol = pal.Warning;

        for (int i = 0; i < grid.Days.Count && i < 42; i++)
        {
            var cell = grid.Days[i];
            int row = i / 7;
            int col = i % 7;
            var box = SafeRect(innerX + col * colW + 1.5, cellsTop + row * cellH + 1, colW - 3, cellH - 2);

            if (cell.IsToday)
            {
                dc.DrawRectangle(RenderKit.Faint(pal.Accent, pal.IsDark ? 0.28 : 0.20),
                    RenderKit.PenOf(pal.Accent, 1.1, 0.85), new RoundedRect(box, 6));
            }
            else if (cell.IsHoliday && cell.IsCurrentMonth)
            {
                dc.DrawRectangle(RenderKit.Faint(holCol, pal.IsDark ? 0.13 : 0.10), null, new RoundedRect(box, 6));
            }
            else if (cell.IsWorkdayAdjustment && cell.IsCurrentMonth)
            {
                dc.DrawRectangle(RenderKit.Faint(workCol, pal.IsDark ? 0.13 : 0.10), null, new RoundedRect(box, 6));
            }

            Color dayCol = cell.IsToday ? pal.Text
                : !cell.IsCurrentMonth ? pal.TextTertiary
                : cell.IsWeekend ? pal.Accent
                : pal.Text;
            var dayFt = RenderKit.Text(cell.Date.Day.ToString(), 10.5, dayCol, cell.IsToday || cell.IsCurrentMonth);
            dc.DrawText(dayFt, new Point(box.X + (box.Width - dayFt.WidthIncludingTrailingWhitespace) / 2, box.Y + 1.5));

            if (!string.IsNullOrEmpty(cell.BadgeText))
            {
                Color bCol = cell.IsHoliday ? holCol : workCol;
                var bFt = RenderKit.Text(cell.BadgeText, 7.2, bCol, true);
                dc.DrawText(bFt, new Point(box.Right - bFt.WidthIncludingTrailingWhitespace - 2.5, box.Y + 1.5));
            }

            if (!string.IsNullOrEmpty(cell.DisplaySubLabel))
            {
                Color subCol = cell.HasHighlightSubLabel
                    ? (cell.IsCurrentMonth ? pal.Accent : pal.TextTertiary)
                    : (cell.IsCurrentMonth ? pal.TextDim : pal.TextTertiary);
                var subFt = RenderKit.Trimmed(cell.DisplaySubLabel, 7.6, subCol, Math.Max(14, box.Width - 4), cell.HasHighlightSubLabel && cell.IsCurrentMonth);
                dc.DrawText(subFt, new Point(box.X + (box.Width - subFt.WidthIncludingTrailingWhitespace) / 2,
                    Math.Min(box.Bottom - subFt.Height - 1, box.Y + 14.5)));
            }
        }

        // ④ 底部紧凑倒计时 / 番茄钟快捷控制条（5m / 15m / 25m / 45m + 开始/暂停/重置/到期操作）
        double timerY = gridY + gridH + 8;
        double timerH = Math.Max(74, r.Bottom - timerY - 12);
        var timerCard = SafeRect(left, timerY, W, timerH);
        dc.DrawRectangle(RenderKit.Faint(pal.Elevated, pal.IsDark ? 0.88 : 0.94),
            RenderKit.PenOf(_countdown.IsFinished ? pal.Accent : pal.Rim, 0.9, _countdown.IsFinished ? 0.8 : 0.55),
            new RoundedRect(timerCard, cardRad));

        double tx = timerCard.X + 12;
        double topRowY = timerCard.Y + 8;
        Color timerColor = _countdown.IsFinished ? pal.Up : (_countdown.IsPaused ? pal.Warning : pal.Accent);
        var titleFt = RenderKit.Text($"⏱ {I18n.T("倒计时")} / {I18n.T("番茄钟")}", 10, pal.TextDim, true);
        dc.DrawText(titleFt, new Point(tx, topRowY + 4));

        string readoutText = _countdown.IsActive || _countdown.IsFinished
            ? _countdown.FormattedRemaining
            : I18n.T("空闲");
        var readoutFt = RenderKit.Text(readoutText, 15.5, _countdown.IsActive || _countdown.IsFinished ? timerColor : pal.Text, true);
        dc.DrawText(readoutFt, new Point(tx + titleFt.WidthIncludingTrailingWhitespace + 12, topRowY));

        if (_countdown.IsFinished || _countdown.IsPaused)
        {
            string tag = _countdown.IsFinished ? "计时结束" : "暂停";
            var tagFt = RenderKit.Text(tag, 8.8, timerColor, true);
            var tagBox = SafeRect(tx + titleFt.WidthIncludingTrailingWhitespace + 12 + readoutFt.WidthIncludingTrailingWhitespace + 8,
                topRowY + 3, tagFt.WidthIncludingTrailingWhitespace + 10, 16);
            dc.DrawRectangle(RenderKit.Faint(timerColor, 0.16), null, new RoundedRect(tagBox, 8));
            dc.DrawText(tagFt, new Point(tagBox.X + 5, tagBox.Y + (16 - tagFt.Height) / 2 - 0.3));
        }

        // 右侧主操作按钮
        double btnRight = timerCard.Right - 12;
        if (_countdown.IsFinished)
        {
            _timerRestartBtn = PillBtn("trestart", "再来一次", btnRight - 64, topRowY, 64, 22, primary: true);
            _timerAckBtn = PillBtn("tack", "知道了", _timerRestartBtn.X - 60, topRowY, 54, 22, primary: false);
        }
        else if (_countdown.IsActive)
        {
            _timerResetBtn = PillBtn("treset", "重置", btnRight - 48, topRowY, 48, 22, primary: false);
            string toggleLbl = _countdown.IsRunning ? "暂停" : "继续";
            _timerPrimaryBtn = PillBtn("tprimary", toggleLbl, _timerResetBtn.X - 58, topRowY, 52, 22, primary: true);
        }
        else
        {
            _timerPrimaryBtn = PillBtn("tprimary", "开始", btnRight - 56, topRowY, 56, 22, primary: true);
        }

        // 细进度条
        double barY = topRowY + 27;
        double barW = Math.Max(60, timerCard.Width - 24);
        dc.DrawRectangle(RenderKit.Faint(pal.Track, 0.8), null, new RoundedRect(SafeRect(tx, barY, barW, 3.5), 1.75));
        if (_countdown.IsActive || _countdown.IsFinished)
        {
            double fillW = barW * Math.Clamp(_countdown.Progress, 0, 1);
            if (fillW > 1)
                dc.DrawRectangle(RenderKit.BrushOf(timerColor), null, new RoundedRect(SafeRect(tx, barY, Math.Max(4, fillW), 3.5), 1.75));
        }

        // 预设快捷按钮：5m / 15m / 25m / 45m
        double presetY = barY + 9;
        int lastPresetMin = (int)Math.Round(_countdown.LastPresetDuration.TotalMinutes);
        double px = tx;
        int[] presets = CountdownTimerEngine.DefaultPresetMinutes;
        for (int i = 0; i < presets.Length && i < _timerPresetBtns.Length; i++)
        {
            int mins = presets[i];
            bool selected = lastPresetMin == mins;
            string lbl = $"{mins}m";
            _timerPresetBtns[i] = PillBtn($"tp{i}", lbl, px, presetY, 46, 21, primary: selected && !_countdown.IsActive);
            px += 52;
        }
    }

    // ==================== 监控页二级下钻：网络流量统计子视图（Avalonia） ====================

    private static uint ColorKey(Color c) => (uint)((c.A << 24) | (c.R << 16) | (c.G << 8) | c.B);

    private static ImmutableLinearGradientBrush TrafficGradientOf(Color from, Color to)
    {
        var key = (ColorKey(from), ColorKey(to));
        if (_trafficGradients.TryGetValue(key, out var g)) return g;
        if (_trafficGradients.Count > 128) _trafficGradients.Clear();
        var stops = new[]
        {
            new ImmutableGradientStop(0.0, from),
            new ImmutableGradientStop(1.0, to),
        };
        g = new ImmutableLinearGradientBrush(
            stops,
            opacity: 1.0,
            transform: null,
            transformOrigin: null,
            spreadMethod: GradientSpreadMethod.Pad,
            startPoint: new RelativePoint(0, 0.5, RelativeUnit.Relative),
            endPoint: new RelativePoint(1, 0.5, RelativeUnit.Relative));
        return _trafficGradients[key] = g;
    }

    private static void DrawTrafficGradientBar(DrawingContext dc, Rect rect, double frac, Color from, Color to, Palette pal)
    {
        double rad = pal.SquareCorners ? 1.0 : rect.Height / 2;
        dc.DrawRectangle(RenderKit.Faint(pal.Track, pal.IsDark ? 0.82 : 0.90), null, new RoundedRect(rect, rad));
        double w = Math.Clamp(frac, 0, 1) * rect.Width;
        if (w < 2) return;
        double drawW = Math.Min(rect.Width, Math.Max(rect.Height, w));
        dc.DrawRectangle(TrafficGradientOf(from, to), null,
            new RoundedRect(SafeRect(rect.X, rect.Y, drawW, rect.Height), rad));
    }

    private static double DrawTrafficMiniPill(DrawingContext dc, double x, double cy, string text, Color tint, Palette pal,
        double bgOpacity = 0.16, double fontSize = 8.8, bool strong = true)
    {
        var ft = RenderKit.Text(text, fontSize, tint, strong);
        double pw = ft.WidthIncludingTrailingWhitespace + 10;
        double ph = 15;
        var rect = SafeRect(x, cy - ph / 2, pw, ph);
        double rad = pal.SquareCorners ? 2.5 : 4.5;
        dc.DrawRectangle(RenderKit.Faint(tint, bgOpacity), null, new RoundedRect(rect, rad));
        dc.DrawText(ft, new Point(rect.X + (pw - ft.WidthIncludingTrailingWhitespace) / 2,
            rect.Y + (ph - ft.Height) / 2 - 0.3));
        return pw;
    }

    private void DrawTrafficDetailPage(DrawingContext dc, Palette pal, Rect r, double y0)
    {
        var s = Snapshot;
        var ts = s?.TrafficStats ?? TrafficStatsSnapshot.Empty;
        const double pad = 16;
        double left = r.X + pad;
        double W = Math.Max(160, r.Width - pad * 2);
        double H = Math.Max(140, r.Bottom - y0 - 14);

        Color dnCol = ReadableCached(DownC, pal);
        Color upCol = ReadableCached(UpC, pal);
        Color cpuCol = ResColor(Res.Cpu, pal);
        Color diskCol = ResColor(Res.Disk, pal);
        double cardRad = pal.SquareCorners ? 3 : 11;
        double btnRad = pal.SquareCorners ? 3 : 7;
        double pillRad = pal.SquareCorners ? 2.5 : 8;
        Color activeTxt = (pal.Accent.R * 299 + pal.Accent.G * 587 + pal.Accent.B * 114) / 1000 > 155
            ? Color.FromRgb(0x14, 0x18, 0x20) : Colors.White;

        // 1. 顶栏：左「← 返回监控」｜ 中「网络流量统计」+ 实时速率微胶囊 ｜ 右「今日|7日|30日」+ 防误触「重置」
        const double topH = 24;
        double topY = y0;

        var backFt = RenderKit.Text("← 返回监控", 9.5, _hoverTrafficBtn == "back" ? pal.Text : pal.TextDim, _hoverTrafficBtn == "back");
        double backW = Math.Clamp(backFt.WidthIncludingTrailingWhitespace + 14, 62, 108);
        _trafficBackBtn = SafeRect(left, topY, backW, 22);
        {
            bool h = _hoverTrafficBtn == "back";
            dc.DrawRectangle(
                h ? RenderKit.Faint(pal.Text, pal.IsDark ? 0.12 : 0.08) : RenderKit.Faint(pal.Elevated, 0.90),
                h ? RenderKit.PenOf(pal.Accent, 0.85, 0.6) : RenderKit.PenOf(pal.Rim, 0.8, 0.6),
                new RoundedRect(_trafficBackBtn, btnRad));
            dc.DrawText(backFt, new Point(_trafficBackBtn.X + (_trafficBackBtn.Width - backFt.WidthIncludingTrailingWhitespace) / 2,
                _trafficBackBtn.Y + (_trafficBackBtn.Height - backFt.Height) / 2 - 0.2));
        }

        double rx = left + W;
        bool confirmReset = DateTime.UtcNow < _trafficResetConfirmUntilUtc;
        string resetLabel = confirmReset ? "确认清零?" : "重置";
        var resetFt = RenderKit.Text(resetLabel, 9.2,
            confirmReset ? pal.Up : (_hoverTrafficBtn == "reset" ? pal.Warning : pal.TextDim), confirmReset);
        double resetW = Math.Max(confirmReset ? 62 : 36, resetFt.WidthIncludingTrailingWhitespace + 12);
        rx -= resetW;
        _trafficResetBtn = SafeRect(rx, topY, resetW, 22);
        {
            var rBg = confirmReset
                ? RenderKit.Faint(pal.Up, pal.IsDark ? 0.24 : 0.16)
                : (_hoverTrafficBtn == "reset" ? RenderKit.Faint(pal.Warning, pal.IsDark ? 0.18 : 0.12) : RenderKit.Faint(pal.Elevated, 0.90));
            var rPen = confirmReset
                ? RenderKit.PenOf(pal.Up, 0.95, 0.85)
                : (_hoverTrafficBtn == "reset" ? RenderKit.PenOf(pal.Warning, 0.85, 0.65) : RenderKit.PenOf(pal.Rim, 0.8, 0.6));
            dc.DrawRectangle(rBg, rPen, new RoundedRect(_trafficResetBtn, btnRad));
            dc.DrawText(resetFt, new Point(_trafficResetBtn.X + (_trafficResetBtn.Width - resetFt.WidthIncludingTrailingWhitespace) / 2,
                _trafficResetBtn.Y + (_trafficResetBtn.Height - resetFt.Height) / 2 - 0.2));
        }
        rx -= 5;

        // 今日 | 7日 | 30日 三段胶囊
        string[] rangeLabels = { "今日", "7日", "30日" };
        double[] segWs = new double[3];
        double totalSegW = 3;
        for (int i = 0; i < 3; i++)
        {
            var lt = RenderKit.Text(rangeLabels[i], 9.2, pal.Text, true);
            segWs[i] = Math.Max(31, Math.Ceiling(lt.WidthIncludingTrailingWhitespace + 10));
            totalSegW += segWs[i];
        }
        rx -= totalSegW;
        var segTrack = SafeRect(rx, topY, totalSegW, 22);
        dc.DrawRectangle(RenderKit.Faint(pal.Track, pal.IsDark ? 0.85 : 0.92), null, new RoundedRect(segTrack, btnRad));
        double sx = segTrack.X + 1.5;
        for (int i = 0; i < 3; i++)
        {
            var itemRect = SafeRect(sx, topY + 1.5, segWs[i], 19);
            _trafficRangeBtns[i] = itemRect;
            bool active = _trafficRange == i;
            bool hover = _hoverTrafficBtn == $"range{i}";
            if (active)
                dc.DrawRectangle(RenderKit.BrushOf(pal.Accent), null, new RoundedRect(itemRect, Math.Max(2, btnRad - 1.5)));
            else if (hover)
                dc.DrawRectangle(RenderKit.Faint(pal.Text, pal.IsDark ? 0.10 : 0.07), null, new RoundedRect(itemRect, Math.Max(2, btnRad - 1.5)));
            var lt = RenderKit.Text(rangeLabels[i], 9.2, active ? activeTxt : (hover ? pal.Text : pal.TextDim), active);
            dc.DrawText(lt, new Point(itemRect.X + (itemRect.Width - lt.WidthIncludingTrailingWhitespace) / 2,
                itemRect.Y + (itemRect.Height - lt.Height) / 2 - 0.2));
            sx += segWs[i];
        }

        // 中部标题 + 实时速率微胶囊
        double centerLeft = _trafficBackBtn.Right + 8;
        double centerRight = rx - 6;
        if (centerRight > centerLeft + 24)
        {
            var titleFt = RenderKit.Trimmed(I18n.T("网络流量统计"), 11, pal.Text, centerRight - centerLeft, true);
            dc.DrawText(titleFt, new Point(centerLeft, topY + (22 - titleFt.Height) / 2));

            double pillStart = centerLeft + titleFt.WidthIncludingTrailingWhitespace + 6;
            double pillAvail = centerRight - pillStart;
            if (s is not null && pillAvail >= 76)
            {
                var dnFt = RenderKit.Text($"↓{MonitorSnapshot.FormatSpeedFixed(s.DownloadSpeed).Trim()}", 8.6, dnCol, true);
                var upFt = RenderKit.Text($"↑{MonitorSnapshot.FormatSpeedFixed(s.UploadSpeed).Trim()}", 8.6, upCol, true);
                double liveW = dnFt.WidthIncludingTrailingWhitespace + 5 + upFt.WidthIncludingTrailingWhitespace + 12;
                if (liveW <= pillAvail)
                {
                    var liveRect = SafeRect(pillStart, topY + 2.5, liveW, 17);
                    dc.DrawRectangle(RenderKit.Faint(pal.Elevated, 0.92), RenderKit.PenOf(pal.Rim, 0.7, 0.55), new RoundedRect(liveRect, pillRad));
                    double tx = liveRect.X + 6;
                    dc.DrawText(dnFt, new Point(tx, liveRect.Y + (17 - dnFt.Height) / 2 - 0.2));
                    dc.DrawText(upFt, new Point(tx + dnFt.WidthIncludingTrailingWhitespace + 5, liveRect.Y + (17 - upFt.Height) / 2 - 0.2));
                }
            }
        }

        // 2. 双栏 Bento 主体
        const double colGap = 9, cardGap = 8;
        double bodyY = topY + topH + 8;
        double bodyH = Math.Max(140, y0 + H - bodyY);
        double leftW = Math.Floor(W * 0.565);
        double rightX = left + leftW + colGap;
        double rightW = Math.Max(120, left + W - rightX);

        double topCardH = Math.Floor((bodyH - cardGap) * 0.59);
        double botCardH = Math.Max(80, bodyH - cardGap - topCardH);

        var summaryCard = SafeRect(left, bodyY, leftW, topCardH);
        var adapterCard = SafeRect(left, bodyY + topCardH + cardGap, leftW, botCardH);
        var appCard = SafeRect(rightX, bodyY, rightW, bodyH);

        var cardBorder = RenderKit.PenOf(pal.Rim, 0.85, pal.IsDark ? 0.50 : 0.70);
        dc.DrawRectangle(RenderKit.BrushOf(pal.Elevated), cardBorder, new RoundedRect(summaryCard, cardRad));
        dc.DrawRectangle(RenderKit.BrushOf(pal.Elevated), cardBorder, new RoundedRect(adapterCard, cardRad));
        dc.DrawRectangle(RenderKit.BrushOf(pal.Elevated), cardBorder, new RoundedRect(appCard, cardRad));

        DrawTrafficSummaryCardAv(dc, pal, s, ts, summaryCard, dnCol, upCol);
        DrawTrafficAdaptersCardAv(dc, pal, ts, adapterCard, dnCol, upCol, cpuCol, diskCol);
        DrawTrafficAppsCardAv(dc, pal, s, ts, appCard, dnCol, upCol, cpuCol, activeTxt);
    }

    private void DrawTrafficSummaryCardAv(DrawingContext dc, Palette pal, MonitorSnapshot? s, TrafficStatsSnapshot ts,
        Rect card, Color dnCol, Color upCol)
    {
        const double padX = 12;
        double x0 = card.X + padX;
        double iw = Math.Max(60, card.Width - padX * 2);
        double y = card.Y + 9;

        long curDown = _trafficRange switch
        {
            0 => s?.TrafficStats?.TodayDown ?? s?.TodayDownload ?? 0,
            1 => ts.Days7Down,
            _ => ts.Days30Down,
        };
        long curUp = _trafficRange switch
        {
            0 => s?.TrafficStats?.TodayUp ?? s?.TodayUpload ?? 0,
            1 => ts.Days7Up,
            _ => ts.Days30Up,
        };
        long sessDown = s?.TrafficStats?.SessionDown ?? s?.SessionDownload ?? 0;
        long sessUp = s?.TrafficStats?.SessionUp ?? s?.SessionUpload ?? 0;
        string periodTitle = _trafficRange switch
        {
            0 => "今日累计",
            1 => "近7日累计",
            _ => "近30日累计",
        };

        int daysCount = _trafficRange == 1 ? 7 : 30;
        DailyTrafficPoint[]? dailyWindow = _trafficRange == 0 ? null : SelectDailyWindowAv(ts.DailyHistory, daysCount);

        double cy = y + 7;
        dc.DrawRectangle(RenderKit.BrushOf(pal.Accent), null, new RoundedRect(SafeRect(x0, cy - 5, 3, 10), 1.5));
        var titleFt = RenderKit.Text(periodTitle, 10.5, pal.TextDim, true);
        dc.DrawText(titleFt, new Point(x0 + 7, cy - titleFt.Height / 2));

        if (dailyWindow is not null && _hoverTrafficDayIdx >= 0 && _hoverTrafficDayIdx < dailyWindow.Length)
        {
            var dp = dailyWindow[_hoverTrafficDayIdx];
            string dateStr = dp.Date ?? "";
            string shortDate = dateStr.Length >= 10 ? dateStr[5..10] : dateStr;
            var dDate = RenderKit.Text(shortDate, 8.8, pal.TextDim, true);
            var dDn = RenderKit.Text($"↓{MonitorSnapshot.FormatBytes(dp.DownBytes)}", 8.8, dnCol, true);
            var dUp = RenderKit.Text($"↑{MonitorSnapshot.FormatBytes(dp.UpBytes)}", 8.8, upCol, true);
            double tipW = dDate.WidthIncludingTrailingWhitespace + dDn.WidthIncludingTrailingWhitespace + dUp.WidthIncludingTrailingWhitespace + 18;
            double maxTipW = Math.Max(40, card.Right - padX - (x0 + 7 + titleFt.WidthIncludingTrailingWhitespace + 6));
            if (tipW <= maxTipW)
            {
                var tipRect = SafeRect(card.Right - padX - tipW, y - 1, tipW, 16);
                dc.DrawRectangle(RenderKit.Faint(pal.Surface, pal.IsDark ? 0.85 : 0.94),
                    RenderKit.PenOf(pal.Accent, 0.75, 0.55), new RoundedRect(tipRect, pal.SquareCorners ? 2.5 : 5));
                double tx = tipRect.X + 5;
                dc.DrawText(dDate, new Point(tx, tipRect.Y + (16 - dDate.Height) / 2 - 0.2));
                tx += dDate.WidthIncludingTrailingWhitespace + 4;
                dc.DrawText(dDn, new Point(tx, tipRect.Y + (16 - dDn.Height) / 2 - 0.2));
                tx += dDn.WidthIncludingTrailingWhitespace + 4;
                dc.DrawText(dUp, new Point(tx, tipRect.Y + (16 - dUp.Height) / 2 - 0.2));
            }
        }
        else
        {
            var totFt = RenderKit.Text(MonitorSnapshot.FormatBytes(curDown + curUp), 9.5, pal.TextTertiary, true);
            dc.DrawText(totFt, new Point(card.Right - padX - totFt.WidthIncludingTrailingWhitespace, cy - totFt.Height / 2));
        }
        y += 18;

        // 大字累计上下行读数
        double bl = Math.Round(y + 16);
        var dArrow = RenderKit.Text("↓", 13.5, dnCol, true);
        var dVal = RenderKit.Text(MonitorSnapshot.FormatBytes(curDown), 16, pal.Text, true);
        RenderKit.Baseline(dc, dArrow, x0, bl);
        RenderKit.Baseline(dc, dVal, x0 + dArrow.WidthIncludingTrailingWhitespace + 2, bl);

        double upStart = Math.Max(x0 + iw * 0.48, x0 + dArrow.WidthIncludingTrailingWhitespace + dVal.WidthIncludingTrailingWhitespace + 14);
        if (upStart + 44 < card.Right - padX)
        {
            var uArrow = RenderKit.Text("↑", 13.5, upCol, true);
            var uVal = RenderKit.Trimmed(MonitorSnapshot.FormatBytes(curUp), 16, pal.Text,
                Math.Max(30, card.Right - padX - upStart - uArrow.WidthIncludingTrailingWhitespace - 2), true);
            RenderKit.Baseline(dc, uArrow, upStart, bl);
            RenderKit.Baseline(dc, uVal, upStart + uArrow.WidthIncludingTrailingWhitespace + 2, bl);
        }
        y += 23;

        // 副行：本次会话 + 今日峰值
        double rightEdge = card.Right - padX;
        var peakLbl = RenderKit.Text("今日峰值", 8.8, pal.TextTertiary);
        var peakVal = RenderKit.Text($"↓{MonitorSnapshot.FormatSpeedFixed(ts.PeakDownSpeed).Trim()} ↑{MonitorSnapshot.FormatSpeedFixed(ts.PeakUpSpeed).Trim()}", 8.8, pal.TextDim);
        double peakW = peakLbl.WidthIncludingTrailingWhitespace + 3 + peakVal.WidthIncludingTrailingWhitespace;
        double peakX = rightEdge - peakW;

        var sessLbl = RenderKit.Text("本次会话", 8.8, pal.TextTertiary);
        dc.DrawText(sessLbl, new Point(x0, y));
        double sessValX = x0 + sessLbl.WidthIncludingTrailingWhitespace + 3;
        var sessVal = RenderKit.Trimmed($"↓{MonitorSnapshot.FormatBytes(sessDown)} ↑{MonitorSnapshot.FormatBytes(sessUp)}",
            8.8, pal.TextDim, Math.Max(30, peakX - sessValX - 8), false);
        dc.DrawText(sessVal, new Point(sessValX, y));
        if (peakX >= sessValX + 34)
        {
            dc.DrawText(peakLbl, new Point(peakX, y));
            dc.DrawText(peakVal, new Point(peakX + peakLbl.WidthIncludingTrailingWhitespace + 3, y));
        }
        y += 16;

        dc.DrawLine(RenderKit.PenOf(pal.Hairline, 0.9, 0.7), new Point(x0, y), new Point(rightEdge, y));
        y += 6;

        double chartH = Math.Max(30, card.Bottom - y - 8);
        var chartRect = SafeRect(x0, y, iw, chartH);
        _trafficDayBarRects.Clear();

        if (_trafficRange == 0)
        {
            double ratioH = 15;
            double sparkH = Math.Max(20, chartRect.Height - ratioH - 7);
            double halfW = (chartRect.Width - 10) / 2;
            double subRad = pal.SquareCorners ? 2 : 5;

            var downArea = SafeRect(chartRect.X, chartRect.Y + 1, halfW, sparkH);
            dc.DrawRectangle(RenderKit.Faint(pal.Surface, pal.IsDark ? 0.42 : 0.60), null, new RoundedRect(downArea, subRad));
            int nDn = _history.Series(HistoryBuffer.Kind.Down, _curveBuf.Length, _curveBuf, 0);
            if (nDn > 1) RenderKit.Sparkline(dc, SafeRect(downArea.X + 2, downArea.Y + 14, Math.Max(4, downArea.Width - 4), Math.Max(4, downArea.Height - 16)), _curveBuf, nDn, dnCol);
            dc.DrawText(RenderKit.Text($"↓ {MonitorSnapshot.FormatSpeed(s?.DownloadSpeed ?? 0)}", 8.8, dnCol, true),
                new Point(downArea.X + 4, downArea.Y + 2));

            double rightSparkX = chartRect.X + halfW + 10;
            var upArea = SafeRect(rightSparkX, chartRect.Y + 1, Math.Max(20, chartRect.Right - rightSparkX), sparkH);
            dc.DrawRectangle(RenderKit.Faint(pal.Surface, pal.IsDark ? 0.42 : 0.60), null, new RoundedRect(upArea, subRad));
            int nUp = _history.Series(HistoryBuffer.Kind.Up, _curveBuf.Length, _curveBuf, 0);
            if (nUp > 1) RenderKit.Sparkline(dc, SafeRect(upArea.X + 2, upArea.Y + 14, Math.Max(4, upArea.Width - 4), Math.Max(4, upArea.Height - 16)), _curveBuf, nUp, upCol);
            dc.DrawText(RenderKit.Text($"↑ {MonitorSnapshot.FormatSpeed(s?.UploadSpeed ?? 0)}", 8.8, upCol, true),
                new Point(upArea.X + 4, upArea.Y + 2));

            // 上下行占比条
            double barRowY = chartRect.Bottom - ratioH + 2;
            long sumToday = Math.Max(0L, curDown) + Math.Max(0L, curUp);
            double downFrac = sumToday > 0 ? Math.Clamp(curDown / (double)Math.Max(1L, sumToday), 0, 1) : 0;
            int dnPct = sumToday > 0 ? (int)Math.Round(downFrac * 100) : 0;
            int upPct = sumToday > 0 ? 100 - dnPct : 0;

            var dPctFt = RenderKit.Text($"↓{dnPct}%", 8.8, dnCol, true);
            var uPctFt = RenderKit.Text($"↑{upPct}%", 8.8, upCol, true);
            dc.DrawText(dPctFt, new Point(chartRect.X, barRowY));
            dc.DrawText(uPctFt, new Point(chartRect.Right - uPctFt.WidthIncludingTrailingWhitespace, barRowY));

            double barX = chartRect.X + dPctFt.WidthIncludingTrailingWhitespace + 6;
            double barW = Math.Max(20, chartRect.Right - uPctFt.WidthIncludingTrailingWhitespace - 6 - barX);
            double barY = barRowY + 4;
            double barRad = pal.SquareCorners ? 1.5 : 2.5;
            dc.DrawRectangle(RenderKit.Faint(pal.Track, 0.8), null, new RoundedRect(SafeRect(barX, barY, barW, 5), barRad));
            if (sumToday > 0)
            {
                double dw = barW * downFrac;
                double uw = barW - dw;
                if (dw >= 2)
                    dc.DrawRectangle(RenderKit.BrushOf(dnCol), null, new RoundedRect(SafeRect(barX, barY, dw, 5), barRad));
                if (uw >= 2)
                    dc.DrawRectangle(RenderKit.BrushOf(upCol), null,
                        new RoundedRect(SafeRect(barX + dw + (dw >= 2 ? 1 : 0), barY, Math.Max(2, uw - (dw >= 2 ? 1 : 0)), 5), barRad));
            }
        }
        else if (dailyWindow is { Length: > 0 })
        {
            double axisH = 14;
            double plotH = Math.Max(20, chartRect.Height - axisH);
            double plotBottom = chartRect.Y + plotH;
            int n = dailyWindow.Length;
            long maxDay = 1L;
            for (int i = 0; i < n; i++)
            {
                long tot = Math.Max(0L, dailyWindow[i].DownBytes) + Math.Max(0L, dailyWindow[i].UpBytes);
                if (tot > maxDay) maxDay = tot;
            }

            double slotW = chartRect.Width / Math.Max(1, n);
            double barW = Math.Clamp(slotW * (n <= 7 ? 0.52 : 0.68), 3, 22);
            double barRad = pal.SquareCorners ? 1 : Math.Min(3, barW / 2);

            for (int i = 0; i < n; i++)
            {
                var dp = dailyWindow[i];
                double slotX = chartRect.X + i * slotW;
                _trafficDayBarRects.Add(SafeRect(slotX, chartRect.Y, slotW, chartRect.Height));

                bool hovered = i == _hoverTrafficDayIdx;
                if (hovered)
                {
                    dc.DrawRectangle(RenderKit.Faint(pal.Accent, pal.IsDark ? 0.14 : 0.10), null,
                        new RoundedRect(SafeRect(slotX + 0.5, chartRect.Y, Math.Max(2, slotW - 1), plotH + 1), pal.SquareCorners ? 1.5 : 4));
                }

                double bx = slotX + (slotW - barW) / 2;
                long dn = Math.Max(0L, dp.DownBytes);
                long up = Math.Max(0L, dp.UpBytes);
                long tot = dn + up;

                if (tot <= 0)
                {
                    dc.DrawRectangle(RenderKit.Faint(pal.Track, hovered ? 0.95 : 0.62), null,
                        new RoundedRect(SafeRect(bx, plotBottom - 2, barW, 2), 1));
                }
                else
                {
                    double totalH = Math.Max(4, (tot / (double)maxDay) * (plotH - 3));
                    double dH = dn > 0 ? totalH * (dn / (double)tot) : 0;
                    double uH = up > 0 ? totalH - dH : 0;
                    if (dn > 0 && dH < 2) { dH = 2; uH = Math.Max(0, totalH - dH); }
                    if (up > 0 && uH < 2) { uH = 2; dH = Math.Max(0, totalH - uH); }

                    double curBottom = plotBottom;
                    if (dH >= 1)
                    {
                        dc.DrawRectangle(hovered ? RenderKit.BrushOf(dnCol) : RenderKit.Faint(dnCol, 0.88), null,
                            new RoundedRect(SafeRect(bx, curBottom - dH, barW, dH), barRad));
                        curBottom -= dH + (uH >= 1 ? 0.8 : 0);
                    }
                    if (uH >= 1)
                    {
                        dc.DrawRectangle(hovered ? RenderKit.BrushOf(upCol) : RenderKit.Faint(upCol, 0.88), null,
                            new RoundedRect(SafeRect(bx, Math.Max(chartRect.Y, curBottom - uH), barW, uH), barRad));
                    }
                }

                bool showTick = n <= 7 || i == 0 || i == n / 2 || i == n - 1;
                if (showTick)
                {
                    string dateStr = dp.Date ?? "";
                    string lbl = dateStr.Length >= 10 ? dateStr[5..10] : dateStr;
                    var tickFt = RenderKit.Text(lbl, 8, hovered ? pal.Text : pal.TextTertiary, hovered);
                    double tx = slotX + (slotW - tickFt.WidthIncludingTrailingWhitespace) / 2;
                    tx = Math.Clamp(tx, chartRect.X, Math.Max(chartRect.X, chartRect.Right - tickFt.WidthIncludingTrailingWhitespace));
                    dc.DrawText(tickFt, new Point(tx, plotBottom + 2));
                }
            }
        }
    }

    private void DrawTrafficAdaptersCardAv(DrawingContext dc, Palette pal, TrafficStatsSnapshot ts, Rect card,
        Color dnCol, Color upCol, Color cpuCol, Color diskCol)
    {
        const double padX = 12;
        double x0 = card.X + padX;
        double iw = Math.Max(60, card.Width - padX * 2);
        double y = card.Y + 8;

        double cy = y + 7;
        dc.DrawRectangle(RenderKit.BrushOf(diskCol), null, new RoundedRect(SafeRect(x0, cy - 5, 3, 10), 1.5));
        var titleFt = RenderKit.Text("网卡分项", 10.5, pal.Text, true);
        dc.DrawText(titleFt, new Point(x0 + 7, cy - titleFt.Height / 2));

        string rangeTag = _trafficRange switch { 0 => "今日", 1 => "7日", _ => "30日" };
        var tagFt = RenderKit.Text(rangeTag, 9, pal.TextTertiary);
        dc.DrawText(tagFt, new Point(card.Right - padX - tagFt.WidthIncludingTrailingWhitespace, cy - tagFt.Height / 2));
        y += 18;

        dc.DrawLine(RenderKit.PenOf(pal.Hairline, 0.9, 0.7), new Point(x0, y), new Point(card.Right - padX, y));
        y += 6;

        var adapters = SortAdaptersByPeriodAv(ts.Adapters, _trafficRange);
        if (adapters.Length == 0)
        {
            dc.DrawText(RenderKit.Text("暂无网卡流量记录", 10, pal.TextTertiary), new Point(x0, y + 6));
            return;
        }

        double availH = Math.Max(26, card.Bottom - y - 6);
        int maxShow = availH >= 78 ? 3 : 2;
        int count = Math.Min(maxShow, adapters.Length);
        double rowStep = Math.Min(31, availH / Math.Max(1, count));

        long totalPeriod = 0;
        for (int i = 0; i < adapters.Length; i++)
        {
            var (adDn, adUp) = AdapterPeriodBytesAv(adapters[i], _trafficRange);
            totalPeriod += Math.Max(0L, adDn) + Math.Max(0L, adUp);
        }
        double denom = Math.Max(1.0, totalPeriod);

        for (int i = 0; i < count; i++)
        {
            var a = adapters[i];
            var (adDn, adUp) = AdapterPeriodBytesAv(a, _trafficRange);
            double rcy = y + 7;

            string kindLabel = a.Kind == "wifi" ? "无线网络" : a.Kind == "ethernet" ? "有线网络" : "网络";
            Color kindCol = a.Kind == "wifi" ? cpuCol : a.Kind == "ethernet" ? dnCol : pal.TextDim;
            double pw = DrawTrafficMiniPill(dc, x0, rcy, kindLabel, kindCol, pal, bgOpacity: 0.16, fontSize: 8.4, strong: true);

            var dnFt = RenderKit.Text($"↓{MonitorSnapshot.FormatBytes(adDn)}", 9, dnCol, true);
            var upFt = RenderKit.Text($"↑{MonitorSnapshot.FormatBytes(adUp)}", 9, upCol);
            double rightW = dnFt.WidthIncludingTrailingWhitespace + 5 + upFt.WidthIncludingTrailingWhitespace;
            double valX = card.Right - padX - rightW;
            dc.DrawText(dnFt, new Point(valX, rcy - dnFt.Height / 2));
            dc.DrawText(upFt, new Point(valX + dnFt.WidthIncludingTrailingWhitespace + 5, rcy - upFt.Height / 2));

            double nameX = x0 + pw + 5;
            double nameMaxW = Math.Max(24, valX - nameX - 5);
            var nameFt = RenderKit.Trimmed(a.Name ?? "", 9.8, a.IsUp ? pal.Text : pal.TextDim, nameMaxW, false);
            dc.DrawText(nameFt, new Point(nameX, rcy - nameFt.Height / 2));

            double frac = totalPeriod > 0 ? Math.Clamp((Math.Max(0L, adDn) + Math.Max(0L, adUp)) / denom, 0, 1) : 0;
            DrawTrafficGradientBar(dc, SafeRect(x0, y + 18, iw, 3.8), frac, dnCol, kindCol, pal);
            y += rowStep;
        }
    }

    private void DrawTrafficAppsCardAv(DrawingContext dc, Palette pal, MonitorSnapshot? s, TrafficStatsSnapshot ts,
        Rect card, Color dnCol, Color upCol, Color cpuCol, Color activeTxt)
    {
        _trafficAppCardRect = card;
        const double padX = 11;
        double x0 = card.X + padX;
        double iw = Math.Max(80, card.Width - padX * 2);
        double y = card.Y + 9;

        double headCy = y + 10;
        dc.DrawRectangle(RenderKit.BrushOf(dnCol), null, new RoundedRect(SafeRect(x0, headCy - 5.5, 3, 11), 1.5));

        var liveT = RenderKit.Text("实时", 9, !_trafficAppCumulative ? activeTxt : pal.TextDim, true);
        var cumT = RenderKit.Text("累计", 9, _trafficAppCumulative ? activeTxt : pal.TextDim, true);
        const double segH = 20;
        double segW = Math.Clamp(Math.Ceiling(Math.Max(liveT.WidthIncludingTrailingWhitespace, cumT.WidthIncludingTrailingWhitespace) * 2 + 16), 74, Math.Max(74, iw - 56));
        double segRad = pal.SquareCorners ? 3 : 10;
        double segInnerRad = pal.SquareCorners ? 2 : 8.5;
        _trafficAppSortBtn = SafeRect(card.Right - padX - segW, y, segW, segH);
        dc.DrawRectangle(RenderKit.Faint(pal.Track, _hoverTrafficBtn == "appsort" ? 1.0 : 0.85), null,
            new RoundedRect(_trafficAppSortBtn, segRad));
        double halfW = segW / 2;
        var selRect = SafeRect(_trafficAppSortBtn.X + (_trafficAppCumulative ? halfW : 1.5), y + 1.5, halfW - 1.5, segH - 3);
        dc.DrawRectangle(RenderKit.BrushOf(pal.Accent), null, new RoundedRect(selRect, segInnerRad));
        dc.DrawText(liveT, new Point(_trafficAppSortBtn.X + halfW / 2 - liveT.WidthIncludingTrailingWhitespace / 2, y + (segH - liveT.Height) / 2 - 0.3));
        dc.DrawText(cumT, new Point(_trafficAppSortBtn.X + halfW + halfW / 2 - cumT.WidthIncludingTrailingWhitespace / 2, y + (segH - cumT.Height) / 2 - 0.3));

        double titleMaxW = Math.Max(40, _trafficAppSortBtn.X - (x0 + 7) - 5);
        var titleFt = RenderKit.Trimmed(I18n.T("应用流量榜"), 10.8, pal.Text, titleMaxW, true);
        dc.DrawText(titleFt, new Point(x0 + 7, headCy - titleFt.Height / 2));
        y += segH + 5;

        if (ts.AppTrafficNeedsAdmin)
        {
            DrawTrafficMiniPill(dc, x0, y + 7, "需提权统计流量", pal.Warning, pal, bgOpacity: 0.16, fontSize: 8.8, strong: true);
            y += 18;
        }

        dc.DrawLine(RenderKit.PenOf(pal.Hairline, 0.9, 0.7), new Point(x0, y), new Point(card.Right - padX, y));
        y += 6;

        _trafficAppRowRects.Clear();
        if (s is null || !ts.AppTrafficReady)
        {
            dc.DrawText(RenderKit.Text("采样中…", 10, pal.TextTertiary), new Point(x0, y + 8));
            return;
        }

        string sortKey = ts.AppTrafficNeedsAdmin ? "conn" : (_trafficAppCumulative ? "cum" : "live");
        var incoming = SortAppTrafficAv(ts.TopApps, ts.AppTrafficNeedsAdmin, _trafficAppCumulative);
        var apps = _appTrafficFreezer.Apply(incoming, frozen: _hoverTrafficAppCard || _hoverTrafficAppIdx >= 0, sortKey: sortKey);

        if (apps.Length == 0)
        {
            dc.DrawText(RenderKit.Text("暂无活跃网络应用", 10, pal.TextTertiary), new Point(x0, y + 8));
            return;
        }

        double availH = Math.Max(28, card.Bottom - y - 6);
        int maxShow = Math.Clamp((int)Math.Floor(availH / 30.0), 3, 10);
        int count = Math.Min(maxShow, apps.Length);
        double rowStep = Math.Min(35, availH / Math.Max(1, count));

        double maxMetric = 1;
        for (int i = 0; i < count; i++)
        {
            double m = ts.AppTrafficNeedsAdmin
                ? apps[i].ActiveConnections
                : (_trafficAppCumulative ? (apps[i].SessionDown + apps[i].SessionUp) : (apps[i].DownSpeed + apps[i].UpSpeed));
            if (m > maxMetric) maxMetric = m;
        }

        double rowRad = pal.SquareCorners ? 3 : 6;
        for (int i = 0; i < count; i++)
        {
            var app = apps[i];
            var rowRect = SafeRect(x0 - 4, y, iw + 8, Math.Max(24, rowStep - 2));
            _trafficAppRowRects.Add(rowRect);
            if (i == _hoverTrafficAppIdx)
                dc.DrawRectangle(RenderKit.Faint(pal.Text, pal.IsDark ? 0.06 : 0.05), null, new RoundedRect(rowRect, rowRad));

            double iconY = y + 3;
            byte[]? iconBytes = app.ExePath is { Length: > 0 } ep ? AppIcons?.Get(ep) : null;
            var bmp = RenderKit.Bitmap(iconBytes);
            if (bmp is not null)
            {
                RenderKit.DrawBitmap(dc, bmp, SafeRect(x0, iconY, 15, 15));
            }
            else
            {
                Color badgeCol = ts.AppTrafficNeedsAdmin ? pal.Warning : (_trafficAppCumulative ? cpuCol : dnCol);
                dc.DrawRectangle(RenderKit.Faint(badgeCol, 0.22), null,
                    new RoundedRect(SafeRect(x0, iconY, 15, 15), pal.SquareCorners ? 2 : 4));
                string appName = app.Name ?? "";
                var ini = RenderKit.Text(appName.Length > 0 ? appName[..1].ToUpperInvariant() : "?", 8.5, badgeCol, true);
                dc.DrawText(ini, new Point(x0 + 7.5 - ini.WidthIncludingTrailingWhitespace / 2, iconY + 7.5 - ini.Height / 2));
            }

            string rightText;
            Color rightCol;
            double downPart, upPart;
            if (ts.AppTrafficNeedsAdmin)
            {
                rightText = $"{app.ActiveConnections} 连接";
                rightCol = pal.Warning;
                downPart = app.ActiveConnections;
                upPart = 0;
            }
            else if (_trafficAppCumulative)
            {
                long tot = Math.Max(0L, app.SessionDown) + Math.Max(0L, app.SessionUp);
                rightText = MonitorSnapshot.FormatBytes(tot);
                rightCol = tot > 0 ? pal.Text : pal.TextTertiary;
                downPart = Math.Max(0L, app.SessionDown);
                upPart = Math.Max(0L, app.SessionUp);
            }
            else
            {
                double spd = Math.Max(0, app.DownSpeed) + Math.Max(0, app.UpSpeed);
                rightText = MonitorSnapshot.FormatSpeed(spd);
                rightCol = spd >= 1 ? dnCol : pal.TextTertiary;
                downPart = Math.Max(0, app.DownSpeed);
                upPart = Math.Max(0, app.UpSpeed);
            }

            var valFt = RenderKit.Text(rightText, 9.8, rightCol, true);
            double valX = card.Right - padX - valFt.WidthIncludingTrailingWhitespace;
            dc.DrawText(valFt, new Point(valX, iconY + (15 - valFt.Height) / 2));

            double nameMaxW = Math.Max(26, valX - (x0 + 20) - 5);
            var nameFt = RenderKit.Trimmed(app.Name ?? "", 10.2, pal.Text, nameMaxW, false);
            dc.DrawText(nameFt, new Point(x0 + 20, iconY + (15 - nameFt.Height) / 2));

            double barY = iconY + 17.5;
            double barW = Math.Max(24, card.Right - padX - (x0 + 20));
            double barRad = pal.SquareCorners ? 1 : 1.2;
            dc.DrawRectangle(RenderKit.Faint(pal.Track, 0.62), null, new RoundedRect(SafeRect(x0 + 20, barY, barW, 2.5), barRad));
            double totMetric = downPart + upPart;
            if (totMetric > 0)
            {
                double totalFill = Math.Clamp(totMetric / Math.Max(1.0, maxMetric), 0.04, 1.0) * barW;
                if (ts.AppTrafficNeedsAdmin)
                {
                    dc.DrawRectangle(RenderKit.Faint(pal.Warning, 0.88), null,
                        new RoundedRect(SafeRect(x0 + 20, barY, Math.Max(3, totalFill), 2.5), barRad));
                }
                else
                {
                    double dFill = totalFill * (downPart / Math.Max(1e-6, totMetric));
                    double uFill = totalFill - dFill;
                    if (dFill >= 1.5)
                        dc.DrawRectangle(RenderKit.Faint(dnCol, 0.88), null,
                            new RoundedRect(SafeRect(x0 + 20, barY, dFill, 2.5), barRad));
                    if (uFill >= 1.5)
                        dc.DrawRectangle(RenderKit.Faint(upCol, 0.88), null,
                            new RoundedRect(SafeRect(x0 + 20 + dFill, barY, uFill, 2.5), barRad));
                }
            }
            y += rowStep;
        }
    }

    private static (long Down, long Up) AdapterPeriodBytesAv(AdapterTrafficStat a, int range) => range switch
    {
        0 => (a.TodayDown, a.TodayUp),
        1 => (a.Days7Down, a.Days7Up),
        _ => (a.Days30Down, a.Days30Up),
    };

    private static AdapterTrafficStat[] SortAdaptersByPeriodAv(AdapterTrafficStat[]? raw, int range)
    {
        if (raw is null || raw.Length == 0) return Array.Empty<AdapterTrafficStat>();
        var arr = new AdapterTrafficStat[raw.Length];
        Array.Copy(raw, arr, raw.Length);
        Array.Sort(arr, (a, b) =>
        {
            var (ad, au) = AdapterPeriodBytesAv(a, range);
            var (bd, bu) = AdapterPeriodBytesAv(b, range);
            int c = (Math.Max(0L, bd) + Math.Max(0L, bu)).CompareTo(Math.Max(0L, ad) + Math.Max(0L, au));
            if (c != 0) return c;
            int up = b.IsUp.CompareTo(a.IsUp);
            return up != 0 ? up : string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase);
        });
        return arr;
    }

    private static DailyTrafficPoint[] SelectDailyWindowAv(DailyTrafficPoint[]? history, int days)
    {
        if (history is { Length: > 0 } && history.Length >= days)
        {
            var slice = new DailyTrafficPoint[days];
            Array.Copy(history, history.Length - days, slice, 0, days);
            return slice;
        }
        var byDate = new Dictionary<string, DailyTrafficPoint>(StringComparer.Ordinal);
        if (history is not null)
        {
            foreach (var p in history)
                if (!string.IsNullOrEmpty(p.Date)) byDate[p.Date] = p;
        }
        var today = DateTime.Today;
        var res = new DailyTrafficPoint[days];
        for (int i = 0; i < days; i++)
        {
            string ds = today.AddDays(-(days - 1 - i)).ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
            res[i] = byDate.TryGetValue(ds, out var hit) ? hit : new DailyTrafficPoint { Date = ds };
        }
        return res;
    }

    private static AppTrafficStat[] SortAppTrafficAv(AppTrafficStat[]? raw, bool needsAdmin, bool cumulative)
    {
        if (raw is null || raw.Length == 0) return Array.Empty<AppTrafficStat>();
        var arr = new AppTrafficStat[raw.Length];
        Array.Copy(raw, arr, raw.Length);
        Array.Sort(arr, (a, b) =>
        {
            if (needsAdmin)
            {
                int c = b.ActiveConnections.CompareTo(a.ActiveConnections);
                return c != 0 ? c : string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase);
            }
            if (cumulative)
            {
                int c = (b.SessionDown + b.SessionUp).CompareTo(a.SessionDown + a.SessionUp);
                if (c != 0) return c;
                int c2 = (b.DownSpeed + b.UpSpeed).CompareTo(a.DownSpeed + a.UpSpeed);
                return c2 != 0 ? c2 : string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase);
            }
            int s = (b.DownSpeed + b.UpSpeed).CompareTo(a.DownSpeed + a.UpSpeed);
            if (s != 0) return s;
            int s2 = (b.SessionDown + b.SessionUp).CompareTo(a.SessionDown + a.SessionUp);
            return s2 != 0 ? s2 : string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase);
        });
        return arr;
    }

    // ==================== 收起态 ====================
    // ============ 仪表盘（dash）布局 ============
    // 和时钟 / 信息胶囊一样：测量与绘制共用 LayoutDash 算出的数字。
    // 每项 = 小环（资源色）包同色图标 + 同色数值（对齐 BrimDeck「环 / 图标 / 数字三处同色」）。
    private const double DashPadX = 14;
    private const double DashRing = 16;        // 环直径
    private const double DashItemGap = 14;     // 项与项之间
    // 与 combo 共用同一套（CompactIconBox / CompactIconGap / CompactTempGap / CompactGroupGap）——统一后只有一处定义
    private const double DashIconBox = CompactIconBox, DashIconGap = CompactIconGap, DashTempGap = CompactTempGap;

    private sealed class DashLayout
    {
        public readonly List<(Glyph Icon, Res Res, bool Ok, FormattedText Text)> Temps = new();   // 温度组
        public readonly List<(Glyph Icon, Res Res, double Share, FormattedText Text)> Usage = new();  // 占用组（环包图标）
        public (Glyph Icon, double Share, Color Color, FormattedText Text)? Battery;
        public FormattedText NetDown = null!, NetUp = null!;
        /// <summary>渐变频谱柱（CPU 历史，对齐 BrimDeck 收起形态的柱状图）。</summary>
        public double[] Spectrum = Array.Empty<double>();
        public int SpectrumCount;
        /// <summary>剪贴板条数（对齐 BrimDeck 的收件箱图标 + 数字）。</summary>
        public int ClipCount;
        /// <summary>设备电量（收起态显示电量环，对齐 BrimDeck）。</summary>
        public IReadOnlyList<DeviceBattery.Device> Devices = Array.Empty<DeviceBattery.Device>();

        public double TempW => Temps.Sum(t => DashIconBox + DashIconGap + Math.Max(t.Text.WidthIncludingTrailingWhitespace, TempValueMinW) + DashTempGap) - (Temps.Count > 0 ? DashTempGap : 0);
        public double UsageW => Usage.Sum(u => DashRing + 5 + Math.Max(u.Text.WidthIncludingTrailingWhitespace, 34) + DashItemGap) - (Usage.Count > 0 ? DashItemGap : 0);
        public double BattW => Battery is { } b ? DashRing + 5 + Math.Max(b.Text.WidthIncludingTrailingWhitespace, 34) : 0;
        public const double NetGap = 10;
        public double NetW => NetDown.WidthIncludingTrailingWhitespace + NetGap + NetUp.WidthIncludingTrailingWhitespace;

        public double ContentW
        {
            get
            {
                double w = NetW; int groups = 1;
                if (SpectrumCount > 1) { w += SpectrumW; groups++; }
                if (ClipCount > 0) { w += ClipW; groups++; }
                if (Temps.Count > 0) { w += TempW; groups++; }
                if (Usage.Count > 0) { w += UsageW; groups++; }
                if (Battery is not null) { w += BattW; groups++; }
                if (Devices.Count > 0) { w += DevW; groups++; }
                return w + (groups - 1) * CompactGroupGap * 2;
            }
        }

        /// <summary>频谱柱宽度（10 根柱 + 间距）。</summary>
        public const double SpectrumW = 46;
        public const double SpectrumH = 20;
        /// <summary>剪贴板图标 + 数字宽度。</summary>
        public double ClipW => 12 + 4 + 16;
        /// <summary>设备电量环宽度（每个 14px 环 + 间距）。</summary>
        public double DevW => Devices.Count * (14 + 6) - 6;
        public double CapsuleW => ContentW + DashPadX * 2;
    }

    private DashLayout LayoutDash(Palette pal)
    {
        var snap = Snapshot;
        var l = new DashLayout();
        if (snap is null) return l;
        var st = snap.Status;
        bool Known(Core.Monitoring.Reading<double> r) => r.HasValue || r.Reason == "首个采样周期";

        // ① 温度组：图标 + 数值，颜色用对应资源色（过热才转警告/告警）
        foreach (var (icon, res, t) in new[] { (Glyph.Cpu, Res.Cpu, snap.CpuTemp), (Glyph.Gpu, Res.Gpu, snap.GpuTemp), (Glyph.Ssd, Res.Disk, snap.SsdTemp) })
        {
            if (res == Res.Disk && snap.SsdTemp is null && !st.Disk.HasValue) continue;
            bool ok = t is { } tv0 && tv0 > 0;
            double tv = t ?? 0;
            Color c = !ok ? pal.TextTertiary : tv >= RenderKit.CritPct ? pal.Up : tv >= RenderKit.WarnPct ? pal.Warning : ResColor(res, pal);
            l.Temps.Add((icon, res, ok, RenderKit.Text(ok ? $"{Math.Round(tv)}°" : "--", FontValue, c, true)));
        }
        // ② 占用组：环包图标
        if (Known(st.Memory)) l.Usage.Add((Glyph.Mem, Res.Mem, snap.MemoryUsagePercent / 100, RenderKit.Text($"{snap.MemoryUsagePercent:F0}%", FontValue, ResColor(Res.Mem, pal), true)));
        if (snap.GpuUsage > 0) l.Usage.Add((Glyph.Gpu, Res.Gpu, snap.GpuUsage / 100, RenderKit.Text($"{snap.GpuUsage:F0}%", FontValue, ResColor(Res.Gpu, pal), true)));
        if (st.Disk.HasValue) l.Usage.Add((Glyph.Disk, Res.Disk, snap.DiskUsagePercent / 100, RenderKit.Text($"{snap.DiskUsagePercent:F0}%", FontValue, ResColor(Res.Disk, pal), true)));
        // ③ 电池：低电量红、偏低橙、充电绿、否则蓝
        if (snap.BatteryPercent is { } bp)
        {
            Color bc = bp <= 20 ? pal.Up : bp <= 40 ? pal.Warning : snap.BatteryCharging ? DownC : ResColor(Res.Batt, pal);
            l.Battery = (Glyph.Battery, (double)bp / 100, bc, RenderKit.Text($"{Math.Round(bp)}%", FontValue, ReadableCached(bc, pal), true));
        }
        // ④ 网速
        l.NetDown = RenderKit.Text("↓" + Core.Monitoring.MonitorSnapshot.FormatSpeedFixed(snap.DownloadSpeed), FontValue, pal.Down);
        l.NetUp = RenderKit.Text("↑" + Core.Monitoring.MonitorSnapshot.FormatSpeedFixed(snap.UploadSpeed), FontValue, pal.Up);
        // ⑤ 渐变频谱柱：CPU 历史（对齐 BrimDeck 收起形态的柱状图）
        var spec = new double[20];
        int n = _history.Series(HistoryBuffer.Kind.Cpu, spec.Length, spec, 100);
        l.Spectrum = spec; l.SpectrumCount = n;
        // ⑥ 剪贴板条数
        l.ClipCount = Clips.Count;
        // ⑦ 设备电量（收起态显示电量环）
        l.Devices = Devices;
        return l;
    }

    /// <summary>
    /// 仪表盘收起胶囊：温度组 │ 占用组（环包图标）│ 电池 │ 网速。
    /// 环 / 图标 / 数字三处同色（对齐 BrimDeck），颜色独立于主题。
    /// </summary>
    private void DrawDash(DrawingContext dc, Palette pal, Rect r, double cy)
    {
        var L = LayoutDash(pal);
        if (Snapshot is null) return;
        // 胶囊背景由外层统一画（不透明 + 描边 + 全圆角），这里不再重复画一层
        // —— 重复画会因透明度不同（0.94 vs 1.0）让 dash/combo 比 clock 略透，风格不统一。
        double x = r.X + (r.Width - L.ContentW) / 2;      // 内容居中
        double top = cy - 7;

        void Divider()
            => dc.DrawLine(RenderKit.PenOf(pal.Hairline, 1, 0.8), new Point(x + CompactGroupGap / 2, cy - 9), new Point(x + CompactGroupGap / 2, cy + 9));
        void Gap() { x += CompactGroupGap; Divider(); x += CompactGroupGap; }

        // ⓪ 渐变频谱柱（CPU 历史，蓝→青渐变）+ 剪贴板条数 + 设备电量环
        //    对齐 BrimDeck 收起形态：左侧柱状图、中间图标环、右侧读数。
        if (L.SpectrumCount > 1)
        {
            RenderKit.Spectrum(dc, new Rect(x, cy - 11, DashLayout.SpectrumW, DashLayout.SpectrumH),
                L.Spectrum, L.SpectrumCount, ResColor(Res.Cpu, pal), ResColor(Res.Mem, pal));
            x += DashLayout.SpectrumW;
            Gap();
        }
        if (L.ClipCount > 0)
        {
            DrawIcon(dc, Glyph.ClipBox, x, cy, pal.TextDim, 0.95);
            x += 13;
            dc.DrawText(RenderKit.Text($"{L.ClipCount}", FontValue, pal.Text, true), new Point(x, top));
            x += Math.Max(RenderKit.Text($"{L.ClipCount}", FontValue, pal.Text, true).WidthIncludingTrailingWhitespace, 16);
            Gap();
        }

        // ① 温度组
        for (int i = 0; i < L.Temps.Count; i++)
        {
            var t = L.Temps[i];
            DrawIcon(dc, t.Icon, x, cy, t.Ok ? ResColor(t.Res, pal) : pal.TextTertiary, 0.9);
            x += DashIconBox + DashIconGap;
            dc.DrawText(t.Text, new Point(x, top));
            x += Math.Max(t.Text.WidthIncludingTrailingWhitespace, TempValueMinW);   // 同 combo：只留最小槽位
            if (i < L.Temps.Count - 1) x += DashTempGap;
        }
        if (L.Temps.Count > 0) Gap();

        // ② 占用组：环包图标
        for (int i = 0; i < L.Usage.Count; i++)
        {
            var u = L.Usage[i];
            var c = ResColor(u.Res, pal);
            RenderKit.Ring(dc, new Point(x + DashRing / 2, cy), DashRing, 2.2, u.Share, pal.Track, c);
            DrawGaugeCenter(dc, pal, u.Icon, u.Res, x, cy, DashRing, c);
            x += DashRing + 5;
            dc.DrawText(u.Text, new Point(x, top));
            x += Math.Max(u.Text.WidthIncludingTrailingWhitespace, 34);
            if (i < L.Usage.Count - 1) x += DashItemGap;
        }
        if (L.Usage.Count > 0) Gap();

        // ③ 电池
        if (L.Battery is { } b)
        {
            RenderKit.Ring(dc, new Point(x + DashRing / 2, cy), DashRing, 2.2, b.Share, pal.Track, b.Color);
            DrawGaugeCenter(dc, pal, b.Icon, Res.Batt, x, cy, DashRing, b.Color);
            x += DashRing + 5;
            dc.DrawText(b.Text, new Point(x, top));
            x += Math.Max(b.Text.WidthIncludingTrailingWhitespace, 34);
            Gap();
        }

        // 设备电量环（对齐 BrimDeck 收起形态：鼠标/键盘/耳机/手柄各一个电量环）
        for (int i = 0; i < L.Devices.Count; i++)
        {
            var dev = L.Devices[i];
            Color dc2 = dev.Charging ? DownC : dev.Percent <= 20 ? pal.Up : dev.Percent <= 40 ? pal.Warning : ResColor(Res.Batt, pal);
            RenderKit.Ring(dc, new Point(x + 7, cy), 14, 2, dev.Percent / 100.0, pal.Track, dc2);
            x += 14 + 6;
        }
        if (L.Devices.Count > 0) Gap();

        // ④ 网速：一行，下载在前。方向语义色保留。
        RenderKit.Baseline(dc, L.NetDown, x, Math.Round(cy + FontValue * 0.36));
        x += L.NetDown.WidthIncludingTrailingWhitespace + DashLayout.NetGap;
        RenderKit.Baseline(dc, L.NetUp, x, Math.Round(cy + FontValue * 0.36));
    }

    // ============ 胶囊监控图标（12×12 单位矢量，描边式） ============
    // 用 StreamGeometry 自绘而非 emoji：跨机型字体一致、可随数值分级配色。
    private enum Glyph { Cpu, Gpu, Mem, Down, Up, Battery, Disk, Ssd, Thermo, Ping, Spark,
                         // 天气（时钟视图用，矢量绘制不用 emoji——emoji 各系统渲染不一致）
                         Sun, Cloud, Rain, Snow, Fog, Bolt,
                         // 显示器控制页的行首图标（描边式，对齐参考界面 LunarCN 的行图标）
                         SunLine, Contrast, Speaker, Laptop,
                         // 颜色设置：红 / 绿 / 蓝增益
                         RgbRed, RgbGreen, RgbBlue,
                         // 剪贴板（收起态显示条数，对齐 BrimDeck 的收件箱图标）
                         ClipBox }

    /// <summary>在 (x,cy) 处画一枚 12×12 图标，返回其宽度（恒 12）。</summary>
    private readonly double[] _curveBuf = new double[96];
    // ---- 图标预构建缓存（性能优化）----
    // 几何与颜色无关，仅按 Glyph 缓存（总计约 25 项，永不膨胀），描边复用 RenderKit.PenOf。
    private static readonly Dictionary<Glyph, (Geometry stroke, Geometry fill)> _iconCache = new();


    /// <summary>把一个图标的描边段和填充形状构建成两个独立 Geometry（基准 12×12）。
    /// 填充形状用 RectangleGeometry / EllipseGeometry（原生支持圆角和椭圆），描边段用 StreamGeometry。</summary>
    private static (Geometry stroke, Geometry fill) BuildIcon(Glyph g)
    {
        var stroke = new StreamGeometry();
        var fills = new StreamGeometry();
        using (var sctx = stroke.Open())
        using (var fctx = fills.Open())
        {
            void Begin(double x, double y) => sctx.BeginFigure(new Point(x, y), false);
            void Line(double x, double y) => sctx.LineTo(new Point(x, y));
            void End() => sctx.EndFigure(false);
            void Box(double x, double y, double w, double h, double r = 0)   // 描边矩形
            {
                if (r <= 0)
                {
                    sctx.BeginFigure(new Point(x, y), false);
                    sctx.LineTo(new Point(x + w, y)); sctx.LineTo(new Point(x + w, y + h)); sctx.LineTo(new Point(x, y + h));
                    sctx.EndFigure(true);
                }
                else
                {
                    // 圆角矩形路径：四段弧
                    var rr = new Rect(x, y, w, h);
                    sctx.BeginFigure(new Point(rr.X + r, rr.Y), false);
                    sctx.LineTo(new Point(rr.Right - r, rr.Y));
                    sctx.ArcTo(new Point(rr.Right, rr.Y + r), new Size(r, r), 0, false, SweepDirection.Clockwise);
                    sctx.LineTo(new Point(rr.Right, rr.Bottom - r));
                    sctx.ArcTo(new Point(rr.Right - r, rr.Bottom), new Size(r, r), 0, false, SweepDirection.Clockwise);
                    sctx.LineTo(new Point(rr.X + r, rr.Bottom));
                    sctx.ArcTo(new Point(rr.X, rr.Bottom - r), new Size(r, r), 0, false, SweepDirection.Clockwise);
                    sctx.LineTo(new Point(rr.X, rr.Y + r));
                    sctx.ArcTo(new Point(rr.X + r, rr.Y), new Size(r, r), 0, false, SweepDirection.Clockwise);
                    sctx.EndFigure(true);
                }
            }
            // 填充形状也用 StreamGeometry 画（不用 GeometryGroup）：GeometryGroup 依赖平台实现，
            // 缓存跨次复用时可能不画出来（实测天气图标整个不显示）。统一成路径最稳。
            void FRect(double x, double y, double w, double h, double r = 0)   // 填充矩形（r>0 圆角）
            {
                if (r <= 0)
                {
                    fctx.BeginFigure(new Point(x, y), true);
                    fctx.LineTo(new Point(x + w, y)); fctx.LineTo(new Point(x + w, y + h)); fctx.LineTo(new Point(x, y + h));
                    fctx.EndFigure(true);
                }
                else
                {
                    var rr = new Rect(x, y, w, h);
                    fctx.BeginFigure(new Point(rr.X + r, rr.Y), true);
                    fctx.LineTo(new Point(rr.Right - r, rr.Y));
                    fctx.ArcTo(new Point(rr.Right, rr.Y + r), new Size(r, r), 0, false, SweepDirection.Clockwise);
                    fctx.LineTo(new Point(rr.Right, rr.Bottom - r));
                    fctx.ArcTo(new Point(rr.Right - r, rr.Bottom), new Size(r, r), 0, false, SweepDirection.Clockwise);
                    fctx.LineTo(new Point(rr.X + r, rr.Bottom));
                    fctx.ArcTo(new Point(rr.X, rr.Bottom - r), new Size(r, r), 0, false, SweepDirection.Clockwise);
                    fctx.LineTo(new Point(rr.X, rr.Y + r));
                    fctx.ArcTo(new Point(rr.X + r, rr.Y), new Size(r, r), 0, false, SweepDirection.Clockwise);
                    fctx.EndFigure(true);
                }
            }
            void FPoly(params (double x, double y)[] pts)                       // 填充多边形（不用弧，避开自相交抵消）
            {
                if (pts.Length == 0) return;
                fctx.BeginFigure(new Point(pts[0].x, pts[0].y), true);
                for (int i = 1; i < pts.Length; i++) fctx.LineTo(new Point(pts[i].x, pts[i].y));
                fctx.EndFigure(true);
            }
            void FEllipse(double cx, double cy, double rx, double ry)           // 填充椭圆（两段弧）
            {
                fctx.BeginFigure(new Point(cx + rx, cy), true);
                fctx.ArcTo(new Point(cx - rx, cy), new Size(rx, ry), 0, true, SweepDirection.Clockwise);
                fctx.ArcTo(new Point(cx + rx, cy), new Size(rx, ry), 0, true, SweepDirection.Clockwise);
                fctx.EndFigure(true);
            }

            switch (g)
            {
                case Glyph.Cpu:
                    Box(3, 3, 6, 6);
                    FEllipse(6, 6, 1.4, 1.4);
                    foreach (var (ax, ay, bx, by) in new[] { (5.0, 1, 5, 3), (7, 1, 7, 3), (5, 9, 5, 11), (7, 9, 7, 11),
                                                              (1, 5, 3, 5), (1, 7, 3, 7), (9, 5, 11, 5), (9, 7, 11, 7) })
                    { Begin(ax, ay); Line(bx, by); End(); }
                    break;
                case Glyph.Gpu:
                    // 简化成与其它资源图标同风格的**几何形**：
                    // 原来「方框 + 圆 + 三条辐射线」细节太多，缩到 11px 后糊成一团（看着像摄像头）。
                    // 现在用「双层方框 + 中心点」，与 CPU 的方框、SSD 的格子同一套语言。
                    Box(2.2, 2.2, 7.6, 7.6, 1.4);
                    FRect(3.8, 3.8, 4.4, 4.4);
                    FEllipse(6, 6, 1.1, 1.1);
                    break;
                case Glyph.Mem:
                    Box(1, 4, 10, 4);
                    for (int i = 0; i < 4; i++) { Begin(2.5 + i * 2.2, 8); Line(2.5 + i * 2.2, 10); End(); }
                    break;
                case Glyph.Down:
                    Begin(6, 1); Line(6, 10); End();
                    Begin(2.5, 6.5); Line(6, 10); Line(9.5, 6.5); End();
                    break;
                case Glyph.Up:
                    Begin(6, 11); Line(6, 2); End();
                    Begin(2.5, 5.5); Line(6, 2); Line(9.5, 5.5); End();
                    break;
                case Glyph.Battery:
                    Box(1, 3, 9, 6);
                    FRect(10, 5, 1.5, 2);
                    FRect(2.2, 4.2, 4, 3.6);
                    break;
                case Glyph.Disk:
                    Begin(1, 3); Line(11, 3); End();
                    Begin(1, 3); Line(1, 9); End();
                    Begin(11, 3); Line(11, 9); End();
                    Begin(1, 9); Line(11, 9); End();
                    Begin(1, 6); Line(11, 6); End();
                    break;
                case Glyph.Ssd:
                    Box(0.8, 3, 10.4, 6, 1);
                    FRect(2, 4.2, 2.4, 3.6);
                    FRect(5.1, 4.2, 2.4, 3.6);
                    Begin(8.9, 4.4); Line(8.9, 7.6); End();
                    Begin(10.3, 4.4); Line(10.3, 7.6); End();
                    break;
                case Glyph.Thermo:
                    Box(4.3, 0.8, 3.4, 7, 1.5);
                    FRect(5.2, 3.2, 1.6, 4.4);
                    FEllipse(6, 9, 2.7, 2.5);
                    break;
                case Glyph.Ping:
                    Begin(1, 9); Line(2.2, 9); End();
                    Begin(4, 7.5); Line(5.5, 6); End();
                    Begin(7, 5); Line(8.5, 3.5); End();
                    Begin(10, 2.5); Line(11, 1.5); End();
                    break;
                case Glyph.Spark:
                    Begin(6, 1); Line(6, 4); End();
                    Begin(6, 8); Line(6, 11); End();
                    Begin(1, 6); Line(4, 6); End();
                    Begin(8, 6); Line(11, 6); End();
                    FEllipse(6, 6, 1.4, 1.4);
                    break;
                // ---- 天气图标 ----
                case Glyph.Sun:   // 太阳：实心圆 + 8 道短光芒
                    {
                        var pts = new (double, double)[14];
                        for (int i = 0; i < 14; i++)
                        { double a = i * Math.PI * 2 / 14; pts[i] = (6 + Math.Cos(a) * 2.6, 6 + Math.Sin(a) * 2.6); }
                        FPoly(pts);
                    }
                    for (int i = 0; i < 8; i++)
                    {
                        double a = i * Math.PI / 4;
                        double c1 = Math.Cos(a), s1 = Math.Sin(a);
                        Begin(6 + c1 * 4.2, 6 + s1 * 4.2); Line(6 + c1 * 5.6, 6 + s1 * 5.6); End();
                    }
                    break;
                case Glyph.Cloud: // 云：多边形拼的云团（不用弧：弧在 NonZero 下会自相抵消）
                    FPoly((3.2, 5.2), (5.0, 5.2), (5.6, 4.4), (7.0, 4.4), (7.8, 5.3), (9.4, 5.3), (9.4, 8.4), (3.2, 8.4));
                    break;
                case Glyph.Rain:  // 云 + 三条雨线
                    FPoly((3.2, 6.0), (5.0, 6.0), (5.6, 5.2), (7.0, 5.2), (7.8, 6.1), (9.4, 6.1), (9.4, 8.6), (3.2, 8.6));
                    for (int i = 0; i < 3; i++)
                    { double rx = 4.2 + i * 2.0; Begin(rx, 9.4); Line(rx - 0.8, 11.2); End(); }
                    break;
                case Glyph.Snow: // 云 + 三个雪花点
                    FPoly((3.2, 6.0), (5.0, 6.0), (5.6, 5.2), (7.0, 5.2), (7.8, 6.1), (9.4, 6.1), (9.4, 8.6), (3.2, 8.6));
                    FPoly((3.2, 10.2), (4.0, 10.2), (4.0, 11.2), (3.2, 11.2));
                    FPoly((5.7, 10.8), (6.5, 10.8), (6.5, 11.6), (5.7, 11.6));
                    FPoly((8.2, 10.2), (9.0, 10.2), (9.0, 11.2), (8.2, 11.2));
                    break;
                case Glyph.Fog:  // 云 + 三条雾线
                    FPoly((3.2, 6.8), (5.0, 6.8), (5.6, 6.0), (7.0, 6.0), (7.8, 6.9), (9.4, 6.9), (9.4, 8.8), (3.2, 8.8));
                    for (int i = 0; i < 3; i++)
                    { double yy = 9.6 + i * 0.8; Begin(3.2, yy); Line(9.2, yy); End(); }
                    break;
                case Glyph.Bolt: // 闪电
                    sctx.BeginFigure(new Point(7.2, 1.0), false);
                    sctx.LineTo(new Point(3.4, 6.8)); sctx.LineTo(new Point(6.2, 6.8)); sctx.LineTo(new Point(4.8, 11.0));
                    sctx.LineTo(new Point(8.6, 5.2)); sctx.LineTo(new Point(5.8, 5.2)); sctx.EndFigure(true);
                    break;
                case Glyph.SunLine: // 亮度：空心圆 + 8 道光芒（描边，比实心 Sun 更轻，适合做行首图标）
                    // 圆 = 两段 180° 弧（不能写起点=终点的一段整圆，那样画不出来）
                    sctx.BeginFigure(new Point(8.4, 6), false);
                    sctx.ArcTo(new Point(3.6, 6), new Size(2.4, 2.4), 0, false, SweepDirection.Clockwise);
                    sctx.ArcTo(new Point(8.4, 6), new Size(2.4, 2.4), 0, false, SweepDirection.Clockwise);
                    sctx.EndFigure(false);
                    for (int i = 0; i < 8; i++)
                    {
                        double a = i * Math.PI / 4, c1 = Math.Cos(a), s1 = Math.Sin(a);
                        Begin(6 + c1 * 3.6, 6 + s1 * 3.6); Line(6 + c1 * 4.9, 6 + s1 * 4.9); End();
                    }
                    break;
                case Glyph.Contrast: // 对比度：描边圆 + 右半实心
                    sctx.BeginFigure(new Point(9.6, 6), false);
                    sctx.ArcTo(new Point(2.4, 6), new Size(3.6, 3.6), 0, false, SweepDirection.Clockwise);
                    sctx.ArcTo(new Point(9.6, 6), new Size(3.6, 3.6), 0, false, SweepDirection.Clockwise);
                    sctx.EndFigure(false);
                    {
                        // 右半圆填充：从顶点沿右侧到 底点，再用直径闭合
                        var pts = new List<(double, double)>();
                        for (int i = 0; i <= 12; i++)
                        { double a = -Math.PI / 2 + i * Math.PI / 12; pts.Add((6 + Math.Cos(a) * 3.3, 6 + Math.Sin(a) * 3.3)); }
                        FPoly(pts.ToArray());
                    }
                    break;
                case Glyph.Speaker: // 音量：喇叭 + 一道声波
                    sctx.BeginFigure(new Point(1.6, 4.4), false);
                    sctx.LineTo(new Point(3.8, 4.4)); sctx.LineTo(new Point(6.6, 2.2));
                    sctx.LineTo(new Point(6.6, 9.8)); sctx.LineTo(new Point(3.8, 7.6));
                    sctx.LineTo(new Point(1.6, 7.6)); sctx.EndFigure(true);
                    {
                        // 声波弧：用折线近似一段圆弧（圆心 (7.2,6) 半径 2.8，-50°..50°）
                        var pts = new List<(double, double)>();
                        for (int i = 0; i <= 8; i++)
                        { double a = -50 * Math.PI / 180 + i * (100 * Math.PI / 180) / 8; pts.Add((7.2 + Math.Cos(a) * 2.8, 6 + Math.Sin(a) * 2.8)); }
                        Begin(pts[0].Item1, pts[0].Item2);
                        for (int i = 1; i < pts.Count; i++) Line(pts[i].Item1, pts[i].Item2);
                        End();
                    }
                    break;
                case Glyph.ClipBox:  // 剪贴板：盒子 + 上方小夹子
                    Box(1.6, 3.2, 8.8, 7.6, 1.2);
                    Begin(4.2, 3.2); Line(4.2, 1.8); Line(7.8, 1.8); Line(7.8, 3.2); End();
                    break;
                case Glyph.RgbRed:   // 红增益：实心圆点
                    FEllipse(6, 6, 3.6, 3.6);
                    break;
                case Glyph.RgbGreen: // 绿增益
                    FEllipse(6, 6, 3.6, 3.6);
                    break;
                case Glyph.RgbBlue:  // 蓝增益
                    FEllipse(6, 6, 3.6, 3.6);
                    break;
                case Glyph.Laptop: // 笔记本：屏幕 + 底座
                    Box(2.4, 2.2, 7.2, 5.2, 0.8);
                    Begin(1.2, 9.4); Line(10.8, 9.4); End();
                    Begin(3.6, 8.2); Line(3.6, 9.4); End();
                    Begin(8.4, 8.2); Line(8.4, 9.4); End();
                    break;
            }
        }
        return (stroke, fills);
    }

    /// <summary>一条剪贴记录在预览区实际占用的宽度（用于把「+N 行」标在文本右侧）。</summary>
    private static double TextWidth(ClipItem c, double maxW)
    {
        var t = c.Kind switch
        {
            ClipKind.Code => RenderKit.MonoTrimmed(c.Preview, 10.5, Colors.White, maxW, false),
            ClipKind.Link => RenderKit.Trimmed(c.Preview, 11, Colors.White, maxW, false),
            ClipKind.Color => RenderKit.Trimmed(c.Preview, 10.5, Colors.White, maxW - 20, false),
            ClipKind.Image => RenderKit.Trimmed(c.Preview, 10.5, Colors.White, maxW - 60, false),
            _ => RenderKit.Trimmed(c.Preview, 11, Colors.White, maxW, false),
        };
        return Math.Min(t.WidthIncludingTrailingWhitespace, maxW);
    }

    /// <summary>垃圾桶图标（描边式，12×12）：桶盖 + 提手 + 桶身。
    /// 剪贴板页「清空」按钮用（BrimDeck 位置：分类标签行右端）。
    /// 不走 Glyph 枚举 —— 那套几何都按 12×12 网格缓存，塞一个只此一处用的图标不划算。
    /// </summary>
    private static void DrawTrashIcon(DrawingContext dc, Palette pal, double x, double cy)
    {
        var pen = RenderKit.PenOf(pal.TextDim, 1.2, 0.9);
        // 桶盖：横线
        dc.DrawLine(pen, new Point(x - 5, cy - 3.5), new Point(x + 5, cy - 3.5));
        // 提手：短竖 + 顶横
        dc.DrawLine(pen, new Point(x - 2, cy - 3.5), new Point(x - 2, cy - 5));
        dc.DrawLine(pen, new Point(x - 2, cy - 5), new Point(x + 2, cy - 5));
        dc.DrawLine(pen, new Point(x + 2, cy - 5), new Point(x + 2, cy - 3.5));
        // 桶身：上宽下窄的梯形 + 两条竖纹
        dc.DrawLine(pen, new Point(x - 4, cy - 1.5), new Point(x - 3, cy + 4.5));
        dc.DrawLine(pen, new Point(x + 4, cy - 1.5), new Point(x + 3, cy + 4.5));
        dc.DrawLine(pen, new Point(x - 3, cy + 4.5), new Point(x + 3, cy + 4.5));
        dc.DrawLine(pen, new Point(x - 1.2, cy - 1), new Point(x - 1, cy + 3));
        dc.DrawLine(pen, new Point(x + 1.2, cy - 1), new Point(x + 1, cy + 3));
    }

    /// <summary>在 (x,cy) 处画一枚 12×12 图标，返回其宽度（恒 12×scale）。几何按 Glyph 单例缓存。</summary>
    private static double DrawIcon(DrawingContext dc, Glyph g, double x, double cy, Color color, double scale = 1.0)
    {
        if (!_iconCache.TryGetValue(g, out var geos)) _iconCache[g] = geos = BuildIcon(g);
        using (dc.PushTransform(Matrix.CreateScale(scale, scale) * Matrix.CreateTranslation(x, cy - 6 * scale)))
        {
            if (geos.stroke.Bounds.Width > 0 && geos.stroke.Bounds.Height > 0) dc.DrawGeometry(null, RenderKit.PenOf(color, 1.3 * scale), geos.stroke);
            if (geos.fill.Bounds.Width > 0 && geos.fill.Bounds.Height > 0) dc.DrawGeometry(RenderKit.BrushOf(color), null, geos.fill);
        }
        return 12 * scale;
    }

    /// <summary>时间胶囊：温度 / 网络 / 系统三组合并为一行，图标 + 数值同时显示。</summary>
    /// <summary>
    /// 时钟视图 = 信息胶囊：时间（大）+ 日期 + 天气。
    /// 简约——不塞系统监控读数（那些在展开后的监控页）。布局：
    ///   [ 14:32 | 11月24日 星期二 33 | ☂ 18° 北京 ]
    /// </summary>
    // ============ 收起态字号阶梯 ============
    // 之前三个收起视图各定各的，一共用了 9 种字号（9.5 / 10 / 11 / 11.5 / 12.5 / 15 / 22 …），
    // 一个 46px 高的胶囊里塞 4 种层级，看着"奇奇怪怪"（2026-11-24 用户反馈）。
    // 统一成 4 级，**所有收起视图只用这四个**：
    private const double FontHero = 22;      // 主数值：时钟的时间
    private const double FontValue = 13;     // 数值：百分比 / 温度 / 网速 / 日期
    private const double FontBody = 11.5;    // 正文：天气、副标题
    private const double FontLabel = 10;     // 标签：城市、单位缩写

    // ============ 时钟胶囊布局 ============
    // 测量和绘制**共用**下面这套 Layout 计算量出来的数字。
    // 之前测量（MeasureClockWidth）和绘制（DrawClock）各写一遍公式，三处对不上
    // （秒间距 3 vs 6、天气图标前少算 8px），合计少算 11px，城市名被顶出胶囊外
    // （2026-11-24 用户截图："Tokyo" 出框）。
    private const double ClockPadX = 18;      // 胶囊左右内边距
    private const double ClockColGap = 14;    // 三个分区的间距（分隔线居中）

    /// <summary>时钟胶囊各段的文本与槽宽（测量与绘制共用，保证零抖动与精确居中）。</summary>
    private sealed class ClockLayout
    {
        public FormattedText Hour = null!, Colon = null!, Minute = null!, Sec = null!;
        public FormattedText DateTop = null!, DateBottom = null!;
        public double HourSlotW, ColonW, MinuteSlotW, SecPillW;
        public double SecProgress;
        public bool ColonBright;
        public Glyph? Icon; public Color IconColor;
        public FormattedText? Temp, City;
        public bool HasWeather;
        public FormattedText? BattText;
        public Color BattColor;
        public double BattShare;
        public bool HasBattery;

        public const double RingSize = 15;
        public const double RingGap = 8;
        public const double SecGap = 6;
        public const double SecPillPadX = 4.5;
        public const double SecPillH = 17;
        public const double IconW = 15;
        public const double IconGap = 7;
        public const double BattRingSize = 15;
        public const double BattGap = 6;

        public double TimeBlockW => HourSlotW + ColonW + MinuteSlotW;
        public double LeftW => RingSize + RingGap + TimeBlockW + SecGap + SecPillW;
        public double DateW => Math.Max(DateTop.WidthIncludingTrailingWhitespace, DateBottom.WidthIncludingTrailingWhitespace);
        public double WeatherTextW => Math.Max(
            Temp?.WidthIncludingTrailingWhitespace ?? 0,
            City?.WidthIncludingTrailingWhitespace ?? 0);
        public double WeatherW => HasWeather ? IconW + IconGap + WeatherTextW : 0;
        public double BattW => HasBattery && BattText is not null
            ? BattRingSize + BattGap + BattText.WidthIncludingTrailingWhitespace : 0;

        /// <summary>内容总宽 = 秒进环+时间+秒徽章 + 双行日期 + 双行天气 + 环形电池。</summary>
        public double ContentW => LeftW + ClockColGap + DateW
            + (HasWeather ? ClockColGap + WeatherW : 0)
            + (HasBattery ? ClockColGap + BattW : 0);
        /// <summary>胶囊宽度 = 内容 + 左右内边距。</summary>
        public double CapsuleW => ContentW + ClockPadX * 2;
    }

    private static string TimePeriodLabel(int hour) => hour switch
    {
        < 5 or >= 23 => "深夜",
        < 7 => "清晨",
        < 11 => "上午",
        < 13 => "中午",
        < 17 => "下午",
        < 19 => "傍晚",
        _ => "晚上",
    };

    /// <summary>把颜色往基准色混（降低饱和度）：语义色在收起态胶囊里太抢眼时用它压一档。</summary>
    private static Color Mute(Color c, Color toward, double towardShare)
        => Color.FromRgb(
            (byte)Math.Round(c.R + (toward.R - c.R) * towardShare),
            (byte)Math.Round(c.G + (toward.G - c.G) * towardShare),
            (byte)Math.Round(c.B + (toward.B - c.B) * towardShare));

    /// <summary>城市名的最大宽度：超过就尾部省略。</summary>
    private const double ClockCityMaxW = 104;

    /// <summary>
    /// 排出时钟胶囊的版式（Apple Watch / Standby 风格层次）：
    /// 左侧 15px 秒进环 + 锁定等宽槽的 HH:mm（呼吸冒号）+ 秒数微胶囊 │ 双行星期时段/月日 │ 彩色天气图标+温度/城市 │ 环形电池。
    /// </summary>
    private ClockLayout LayoutClock(Palette pal)
    {
        var now = DateTime.Now;
        var (wGlyph, wColor, weatherText, temp, city) = WeatherParts(pal);
        bool colonBright = (now.Second & 1) == 0;
        var hourTxt = RenderKit.Text(now.ToString("HH"), FontHero, pal.Text, true);
        var colonTxt = RenderKit.Text(":", FontHero, colonBright ? pal.Text : Mute(pal.TextDim, pal.Text, 0.25), true);
        var minTxt = RenderKit.Text(now.ToString("mm"), FontHero, pal.Text, true);
        var secTxt = RenderKit.Text(now.ToString("ss"), FontLabel, pal.Accent, true);

        double digitPairW = RenderKit.Text("00", FontHero, pal.Text, true).WidthIncludingTrailingWhitespace;
        double secPairW = RenderKit.Text("00", FontLabel, pal.Accent, true).WidthIncludingTrailingWhitespace;

        var l = new ClockLayout
        {
            Hour = hourTxt,
            Colon = colonTxt,
            Minute = minTxt,
            Sec = secTxt,
            HourSlotW = Math.Max(hourTxt.WidthIncludingTrailingWhitespace, digitPairW),
            ColonW = colonTxt.WidthIncludingTrailingWhitespace,
            MinuteSlotW = Math.Max(minTxt.WidthIncludingTrailingWhitespace, digitPairW),
            SecPillW = Math.Max(secTxt.WidthIncludingTrailingWhitespace, secPairW) + ClockLayout.SecPillPadX * 2,
            SecProgress = now.Second / 60.0,
            ColonBright = colonBright,
            DateTop = RenderKit.Text($"{I18n.T(WeekdayShort(now.DayOfWeek))} · {I18n.T(TimePeriodLabel(now.Hour))}", 9.5, pal.TextDim, true),
            DateBottom = RenderKit.Text(now.ToString("M月d日"), 11.5, pal.Text, true),
            Icon = wGlyph,
            IconColor = wColor,
            HasWeather = weatherText is not null && wGlyph is not null,
        };
        if (l.HasWeather)
        {
            if (temp is { } tp) l.Temp = RenderKit.Text($"{Math.Round(tp)}°", 12.5, pal.Text, true);
            if (city is { Length: > 0 } cs)
            {
                var full = RenderKit.Text(cs, 9.5, pal.TextDim);
                l.City = full.WidthIncludingTrailingWhitespace <= ClockCityMaxW
                    ? full
                    : RenderKit.Trimmed(cs, 9.5, pal.TextDim, ClockCityMaxW, false);
            }
        }
        if (Snapshot?.BatteryPercent is { } bpVal)
        {
            l.HasBattery = true;
            int pct = (int)Math.Round(Math.Clamp(bpVal, 0, 100));
            bool chg = Snapshot.BatteryCharging;
            l.BattShare = pct / 100.0;
            l.BattColor = chg ? DownC : pct <= 20 ? pal.Up : pct <= 40 ? pal.Warning : ResColor(Res.Batt, pal);
            string label = chg ? $"{pct}%⚡" : $"{pct}%";
            l.BattText = RenderKit.Text(label, 12, pct <= 20 && !chg ? pal.Up : pal.Text, true);
        }
        return l;
    }

    /// <summary>时钟胶囊所需宽度（宿主用它设置窗口大小）。</summary>
    public double MeasureClockWidth() => LayoutClock(Palette).CapsuleW;
    /// <summary>时间胶囊：秒进环 + 呼吸冒号时间 + 秒数微胶囊 │ 双行日期 │ 彩色天气 │ 环形电池。</summary>
    private void DrawClock(DrawingContext dc, Palette pal, Rect r, double cy)
    {
        var L = LayoutClock(pal);
        double x = r.X + (r.Width - L.ContentW) / 2;
        double mid = cy;

        // ① 15px 实时秒进环（随秒数平滑填充，中心小圆点呼吸）
        var ringCenter = new Point(x + ClockLayout.RingSize / 2, mid);
        RenderKit.Ring(dc, ringCenter, ClockLayout.RingSize, 2.0, Math.Max(0.03, L.SecProgress), pal.Track, pal.Accent);
        dc.DrawEllipse(RenderKit.Faint(pal.Accent, L.ColonBright ? 0.95 : 0.45), null, ringCenter, 2.0, 2.0);
        x += ClockLayout.RingSize + ClockLayout.RingGap;

        // ② 主时间（等宽槽防抖）+ 呼吸冒号 + 秒数微胶囊
        double timeTop = mid - L.Hour.Height / 2;
        double hOff = (L.HourSlotW - L.Hour.WidthIncludingTrailingWhitespace) / 2;
        double mOff = (L.MinuteSlotW - L.Minute.WidthIncludingTrailingWhitespace) / 2;
        dc.DrawText(L.Hour, new Point(x + hOff, timeTop));
        dc.DrawText(L.Colon, new Point(x + L.HourSlotW, timeTop - 1));
        dc.DrawText(L.Minute, new Point(x + L.HourSlotW + L.ColonW + mOff, timeTop));

        double pillX = x + L.TimeBlockW + ClockLayout.SecGap;
        var pillRect = SafeRect(pillX, mid - ClockLayout.SecPillH / 2 + 1, L.SecPillW, ClockLayout.SecPillH);
        dc.DrawRectangle(RenderKit.Faint(pal.Accent, 0.14), RenderKit.PenOf(pal.Accent, 0.8, 0.32), new RoundedRect(pillRect, 6));
        dc.DrawText(L.Sec, new Point(
            pillRect.X + (pillRect.Width - L.Sec.WidthIncludingTrailingWhitespace) / 2,
            pillRect.Y + (pillRect.Height - L.Sec.Height) / 2));
        x = pillX + L.SecPillW;

        void Divider(double px)
            => dc.DrawLine(RenderKit.PenOf(pal.Hairline, 1, 0.38), new Point(px, mid - 7), new Point(px, mid + 7));

        // ③ 双行日期（上：星期·时段，下：月日）
        Divider(x + ClockColGap / 2);
        x += ClockColGap;
        double dateStackH = L.DateTop.Height + 1 + L.DateBottom.Height;
        double dateY = mid - dateStackH / 2;
        dc.DrawText(L.DateTop, new Point(x, dateY));
        dc.DrawText(L.DateBottom, new Point(x, dateY + L.DateTop.Height + 1));
        x += L.DateW;

        // ④ 天气：亮色矢量图标 + 双行温度/城市
        if (L.HasWeather && L.Icon is { } g)
        {
            Divider(x + ClockColGap / 2);
            x += ClockColGap;
            DrawIcon(dc, g, x, mid, Mute(L.IconColor, pal.Text, 0.22), ClockLayout.IconW / 12.0);
            x += ClockLayout.IconW + ClockLayout.IconGap;
            if (L.Temp is not null && L.City is not null)
            {
                double wh = L.Temp.Height + 0.5 + L.City.Height;
                double wy = mid - wh / 2;
                dc.DrawText(L.Temp, new Point(x, wy));
                dc.DrawText(L.City, new Point(x, wy + L.Temp.Height + 0.5));
            }
            else if (L.Temp is not null)
            {
                dc.DrawText(L.Temp, new Point(x, mid - L.Temp.Height / 2));
            }
            else if (L.City is not null)
            {
                dc.DrawText(L.City, new Point(x, mid - L.City.Height / 2));
            }
            x += L.WeatherTextW;
        }

        // ⑤ 环形本机电池（带电池机型显示）
        if (L.HasBattery && L.BattText is not null)
        {
            Divider(x + ClockColGap / 2);
            x += ClockColGap;
            RenderKit.Ring(dc, new Point(x + ClockLayout.BattRingSize / 2, mid), ClockLayout.BattRingSize, 2.0, L.BattShare, pal.Track, L.BattColor);
            x += ClockLayout.BattRingSize + ClockLayout.BattGap;
            dc.DrawText(L.BattText, new Point(x, mid - L.BattText.Height / 2));
        }
    }

    /// <summary>媒体律动收起胶囊（对齐 Windows 版 DrawMedia：圆角唱片 + 实时歌词/歌名 + 5 根律动柱）。</summary>
    public double MeasureMediaWidth()
    {
        var m = Media;
        if (!m.HasMedia)
            return RenderKit.Text("暂无正在播放的媒体", FontBody, Palette.TextDim).WidthIncludingTrailingWhitespace + 68;
        string label = m.IsPlaying && !string.IsNullOrWhiteSpace(m.LyricCurrent)
            ? $"♪ {m.LyricCurrent}"
            : (string.IsNullOrEmpty(m.Artist) ? m.Title : $"{m.Title} · {m.Artist}");
        double textW = Math.Min(230, RenderKit.Trimmed(label, FontBody, Palette.Text, 230, true).WidthIncludingTrailingWhitespace);
        return 14 + 28 + 10 + textW + 12 + 24 + 14;
    }

    private void DrawMedia(DrawingContext dc, Palette pal, Rect r, double cy)
    {
        var m = Media;
        double x = r.X + 14;
        var cover = SafeRect(x, cy - 14, 28, 28);
        dc.DrawRectangle(RenderKit.BrushOf(pal.Elevated), RenderKit.PenOf(pal.Rim, 0.8, 0.5), new RoundedRect(cover, 7));
        var miniArt = ResolveMediaArtwork(m.ArtworkBytes);
        if (miniArt is not null)
        {
            using (dc.PushClip(new RoundedRect(cover, 7)))
                dc.DrawImage(miniArt, cover);
            dc.DrawRectangle(null, RenderKit.PenOf(pal.Rim, 0.8, 0.5), new RoundedRect(cover, 7));
        }
        else
        {
            var center = new Point(x + 14, cy);
            dc.DrawEllipse(RenderKit.Faint(pal.Accent, 0.22), RenderKit.PenOf(pal.Accent, 1.2, 0.8), center, 8.5, 8.5);
            dc.DrawEllipse(RenderKit.BrushOf(pal.Accent), null, center, 2.8, 2.8);
        }
        x += 28 + 10;

        if (!m.HasMedia)
        {
            var idle = RenderKit.Text("暂无正在播放的媒体", FontBody, pal.TextDim);
            dc.DrawText(idle, new Point(x, cy - idle.Height / 2));
            return;
        }

        const int barCount = 5;
        const double barW = 3.2, barGap = 2.0, barMaxH = 18;
        double waveTotalW = barCount * barW + (barCount - 1) * barGap;
        double waveX = r.Right - 14 - waveTotalW;
        var bars = AudioBars;
        for (int i = 0; i < barCount; i++)
        {
            double v = m.IsPlaying && bars is { Length: > 0 }
                ? Math.Clamp(bars[(i * 3) % bars.Length], 0.18, 1.0)
                : (0.22 + (i % 2) * 0.12);
            double bh = Math.Max(4, v * barMaxH);
            dc.DrawRectangle(RenderKit.BrushOf(pal.Accent), null,
                new RoundedRect(SafeRect(waveX + i * (barW + barGap), cy - bh / 2, barW, bh), barW / 2));
        }

        double availW = Math.Max(40, waveX - 12 - x);
        bool showLyric = m.IsPlaying && !string.IsNullOrWhiteSpace(m.LyricCurrent);
        string label = showLyric
            ? $"♪ {m.LyricCurrent}"
            : (string.IsNullOrEmpty(m.Artist) ? m.Title : $"{m.Title} · {m.Artist}");
        var txt = RenderKit.Trimmed(label, FontBody, showLyric ? pal.Accent : pal.Text, availW, true);
        dc.DrawText(txt, new Point(x, cy - txt.Height / 2));
    }

    /// <summary>星期两字缩写（周二/周三）——比"星期二"紧凑。</summary>
    private static string WeekdayShort(DayOfWeek d) => d switch
    {
        DayOfWeek.Monday => "周一", DayOfWeek.Tuesday => "周二", DayOfWeek.Wednesday => "周三",
        DayOfWeek.Thursday => "周四", DayOfWeek.Friday => "周五",
        DayOfWeek.Saturday => "周六", DayOfWeek.Sunday => "周日",
        _ => "",
    };

    /// <summary>
    /// 屏幕页实际内容高度——展开面板高度按它算，不写死。
    /// 组成：顶部提示（无内建屏时 20）+ 内建屏顶栏（有内建屏时 34+10 / 已关闭 56+10）
    ///      + 每张卡片（内建 68 / 外接 150）+ 间距 10 + 底部状态行 20。
    /// </summary>
    /// <summary>
    /// 屏幕页实际内容高度——展开面板高度按它算，不写死。
    /// 必须和 DrawScreensPage 的排布**逐项一致**（常量同名同值）：
    ///   卡片头 38 + 每个控制行 34 + 状态行 30 + 折叠行 30 (+ 展开区 64) + 上下内边距。
    /// </summary>
    public double MeasureScreensHeight()
    {
        const double cardPad = 16, cardGap = 12, rowH = 34;
        if (Screens.Count == 0 && !BuiltinOff) return 60;
        double h = 0;
        bool hasBuiltin = Screens.Any(s => s.Builtin);
        if (hasBuiltin || BuiltinOff) h += cardPad + 38 + 2 + (hasBuiltin ? rowH : 0) + 24 + cardPad + cardGap;   // 笔记本屏幕卡（含上下 cardPad）
        foreach (var s in Screens)
        {
            if (s.Builtin) continue;                                    // 已并入笔记本屏幕卡
            h += ExternalScreenCardHeight(s, hasBuiltin) + cardGap;
        }
        if (!string.IsNullOrEmpty(AutoFollowStatus)) h += 16;
        return h + 22;
    }

    /// <summary>设备页高度：与 DrawDevicesPage 严格一致（顶部汇总胶囊 30 + 每行 Bento 卡 180 + 间距 10）。</summary>
    public double MeasureDevicesHeight()
    {
        const double cardW = 130, cardH = 180, gap = 10;
        int count = BuildDeviceCards().Count;
        if (count == 0) return 144;              // 空状态 Bento 引导卡（24 + 108 + 12）
        double w = 524;                          // 与 DrawDevicesPage 的 r.Width - 36（560 - 36）一致
        int perRow = Math.Max(1, (int)((w + gap) / (cardW + gap)));
        int rows = (count + perRow - 1) / perRow;
        return 30 + rows * cardH + (rows - 1) * gap + 12;
    }

    /// <summary>dash 胶囊所需宽度（宿主用它设置窗口大小）。</summary>
    public double MeasureDashWidth() => LayoutDash(Palette).CapsuleW;

    /// <summary>信息胶囊实际所需宽度（时间 + 4 表盘 + 温度 + 网速）。</summary>
    /// <summary>天气的绘制部分（图标/颜色/文字/温度/城市）。</summary>
    private (Glyph? glyph, Color color, string? text, double? temp, string? city) WeatherParts(Palette pal)
    {
        var w = Weather;
        if (w is null) return (null, pal.TextDim, null, null, null);
        return (WeatherGlyph(w.Condition), WeatherColor(w.Condition, pal), w.Condition, w.Temp, w.City);
    }

    /// <summary>天气现象 → 图标（矢量，不用 emoji：emoji 在各系统渲染不一致）。</summary>
    private static Glyph WeatherGlyph(string condition) => condition switch
    {
        var c when c.Contains("雷") => Glyph.Bolt,
        var c when c.Contains("雨") => Glyph.Rain,
        var c when c.Contains("雪") => Glyph.Snow,
        var c when c.Contains("雾") || c.Contains("霾") => Glyph.Fog,
        var c when c.Contains("云") || c.Contains("阴") => Glyph.Cloud,
        _ => Glyph.Sun,
    };

    /// <summary>天气的语义色：雨天偏蓝、雪偏青、晴偏暖。</summary>
    private static Color WeatherColor(string condition, Palette pal)
    {
        if (condition.Contains("雷")) return Color.FromRgb(0xC9, 0xA6, 0xFF);
        if (condition.Contains("雨")) return Color.FromRgb(0x6F, 0xB8, 0xFF);
        if (condition.Contains("雪")) return Color.FromRgb(0xA8, 0xE6, 0xF0);
        if (condition.Contains("雾") || condition.Contains("霾")) return pal.TextDim;
        if (condition.Contains("云") || condition.Contains("阴")) return Color.FromRgb(0x9F, 0xB4, 0xD0);
        return Color.FromRgb(0xFF, 0xC4, 0x6B);
    }
}
