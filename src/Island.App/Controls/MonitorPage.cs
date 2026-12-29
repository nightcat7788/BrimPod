using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using Island.App.Animation;
using Island.App.Services;
using Island.App.Themes;
using Island.Core.Monitoring;

namespace Island.App.Controls;

/// <summary>
/// 展开面板的系统监控页（Bento 卡片式双栏自绘布局）：
/// - 左栏三张高内聚圆角卡片：处理器与显卡（CPU 读数+走势+逐核柱+GPU 摘要）/ 内存与磁盘（进度渐变条+逐盘读写与容量）/ 网络与能耗（上下行双曲线+延迟+功耗+矢量电池）；
/// - 右栏整高卡片：进程榜（CPU/内存胶囊分段开关 + 真实应用图标 + 迷你占比条 + 悬停高亮 + 一键任务管理器 + 底部今日/会话流量盒）。
/// 读数变化只触发轻量 OnRender，不重建 XAML 视觉树；所有画刷/画笔/文本/渐变均走冻结缓存。
/// </summary>
public sealed class MonitorPage : DpiAwareElement
{
    public MonitorSnapshot? Snapshot { get; set; }
    public ThermalSnapshot? Thermal { get; set; }
    public double[]? CpuHistory { get; set; }
    /// <summary>下行/上行各自的历史（网速卡片左右两条填充曲线）。</summary>
    public double[]? DownHistory { get; set; }
    public double[]? UpHistory { get; set; }
    public Palette? Palette { get; set; }

    /// <summary>进程榜排序："cpu"（默认）或 "mem"。</summary>
    public string TopSort { get; private set; } = "cpu";

    /// <summary>二级「网络流量统计」子视图确认清零回调。</summary>
    public event Action? ResetTrafficRequested;

    /// <summary>倒计时 / 番茄钟交互事件（与宿主共享 CountdownTimerEngine）。</summary>
    public CountdownSnapshot Countdown { get; set; }
    public int CustomTimerMinutes { get; set; } = 25;
    public event Action<int>? CountdownStartRequested;
    public event Action? CountdownTogglePauseRequested;
    public event Action? CountdownResetRequested;
    public event Action? CountdownAcknowledgeRequested;
    public event Action? CountdownRestartLastRequested;

    /// <summary>宠物伙伴状态与互动事件（与宿主共享 PetCompanionEngine）。</summary>
    public PetStateSnapshot PetState { get; set; }
    public string PetStyle { get; set; } = "classic";
    public string PetColor { get; set; } = "vivid";
    public string ConfiguredPetAccessory { get; set; } = "auto";
    public bool PetDetached { get; set; }
    public event Action<PetActionKind>? PetActionRequested;
    public event Action<string>? PetAccessorySelected;
    public event Action<string>? PetStyleSelected;
    public event Action<string>? PetColorSelected;
    public event Action<bool>? PetDetachedToggled;
    public event Action? DetachPetDragRequested;

    /// <summary>当前是否处于「网络流量统计」二级子视图。</summary>
    public bool IsTrafficDetailOpen => _showTrafficDetail;

    /// <summary>当前是否处于「月历与倒计时」二级子视图。</summary>
    public bool IsCalendarViewOpen => _showCalendarView;

    /// <summary>当前是否处于「宠物伙伴」二级子视图。</summary>
    public bool IsPetViewOpen => _showPetView;

    /// <summary>宠物伙伴子视图是否处于活跃预览动画中（供宿主驱动平滑渲染）。</summary>
    public bool IsPetPreviewAnimating => _showPetView
        && (_hoverPetStage || _previewPet.IsActiveAnimation(_petStageLook, _hoverPetStage) || PetState.Bubble.Active);

    /// <summary>切入「宠物伙伴」二级子视图（复用监控页二级下钻，绝不新增第 7 页签）。</summary>
    public void EnterPetView()
    {
        _showTrafficDetail = false;
        _showCalendarView = false;
        _showPetView = true;
        _hoverPetBtn = null;
        _hoverPetStage = false;
        _petStageDragging = false;
        _petStageDragTriggered = false;
        _previewPet.Spread = 0;
        _stageHoverPetDetector.Reset();
        Cursor = Cursors.Arrow;
        InvalidateVisual();
    }

    /// <summary>若当前位于「宠物伙伴」二级子视图则退回监控主视图并返回 true。</summary>
    public bool ExitPetView()
    {
        if (!_showPetView) return false;
        _showPetView = false;
        _hoverPetBtn = null;
        _hoverPetStage = false;
        _petStageDragging = false;
        _petStageDragTriggered = false;
        _previewPet.Spread = 0;
        if (IsMouseCaptured) ReleaseMouseCapture();
        _stageHoverPetDetector.Reset();
        Cursor = Cursors.Arrow;
        InvalidateVisual();
        return true;
    }

    /// <summary>若当前位于流量统计二级子视图则退回监控主视图并返回 true。</summary>
    public bool ExitTrafficDetail()
    {
        if (!_showTrafficDetail) return false;
        _showTrafficDetail = false;
        _resetConfirmUntilUtc = DateTime.MinValue;
        _resetRevertTimer?.Stop();
        _hoverDetailBtn = null;
        _hoverDayIdx = -1;
        _hoverAppIdx = -1;
        _hoverAppCard = false;
        _appFreezer.Reset();
        Cursor = Cursors.Arrow;
        InvalidateVisual();
        return true;
    }

    /// <summary>切入「月历与倒计时」二级子视图（复用二级下钻模式，不增第 7 页签）。</summary>
    public void EnterCalendarView()
    {
        _showTrafficDetail = false;
        _showPetView = false;
        _showCalendarView = true;
        var today = DateTime.Today;
        if (_calYear <= 0 || _calMonth <= 0)
        {
            _calYear = today.Year;
            _calMonth = today.Month;
        }
        _calGridCache = null;
        _hoverCalBtn = null;
        _hoverCalCellIdx = -1;
        Cursor = Cursors.Arrow;
        InvalidateVisual();
    }

    /// <summary>若当前位于「月历与倒计时」二级子视图则退回监控主视图并返回 true。</summary>
    public bool ExitCalendarView()
    {
        if (!_showCalendarView) return false;
        _showCalendarView = false;
        _hoverCalBtn = null;
        _hoverCalCellIdx = -1;
        Cursor = Cursors.Arrow;
        InvalidateVisual();
        return true;
    }

    /// <summary>退回任意当前打开的二级子视图（宠物伙伴 / 月历倒计时 / 网络流量统计）。</summary>
    public bool ExitAnyDetail() => ExitPetView() || ExitCalendarView() || ExitTrafficDetail();

    // 交互热区与悬停态（主视图）
    private Rect _sortToggleRect;
    private Rect _calendarEntryRect;
    private Rect _petEntryRect;
    private Rect _taskMgrRect;
    private Rect _procCardRect;
    private Rect _netSpeedEntryRect;
    private Rect _trafficBoxRect;
    private readonly List<Rect> _procRowRects = new(6);
    private bool _hoverSort;
    private bool _hoverCalendarEntry;
    private bool _hoverPetEntry;
    private bool _hoverTaskMgr;
    private bool _hoverProcCard;
    private bool _hoverNetSpeedEntry;
    private bool _hoverTrafficBox;
    private int _hoverProcIdx = -1;
    private readonly ProcessOrderFreezer _procFreezer = new();
    private MonitorSnapshot? _pausedSnapshot;
    private ThermalSnapshot? _pausedThermal;

    // 宠物伙伴二级子视图状态与交互热区
    private bool _showPetView;
    private readonly PetFace _previewPet = new();
    private readonly HoverPettingDetector _stageHoverPetDetector = new();
    private Point _petStageLook;
    private bool _hoverPetStage;
    private string? _hoverPetBtn;
    private Rect _petBackBtnRect;
    private Rect _petDetachBtnRect;
    private Rect _petStageRect;
    private bool _petStageDragging;
    private bool _petStageDragTriggered;
    private Point _petStagePressPt;
    private readonly Rect[] _petActionRects = new Rect[3];
    private readonly Rect[] _petAccRects = new Rect[8];
    private Rect _petStylePrevRect;
    private Rect _petStyleNextRect;
    private Rect _petColorPrevRect;
    private Rect _petColorNextRect;

    private static readonly (string Id, string Label)[] PetStyleItems =
    {
        ("classic", "经典双眼"), ("mono", "独眼"), ("cat", "猫咪"), ("robot", "机器人"),
        ("pixel", "像素"), ("alien", "外星人"), ("ghost", "小幽灵"), ("frog", "小青蛙"),
    };
    private static readonly (string Id, string Label, Color Swatch)[] PetColorItems =
    {
        ("vivid", "多彩默认（款式专属）", Color.FromRgb(0x6E, 0xC8, 0xFF)),
        ("accent", "跟随主题色", Color.FromRgb(0x0A, 0x84, 0xFF)),
        ("sakura", "樱花粉", Color.FromRgb(0xFF, 0x7A, 0xB4)),
        ("ice", "冰晶蓝", Color.FromRgb(0x56, 0xD4, 0xFF)),
        ("mint", "薄荷绿", Color.FromRgb(0x52, 0xF0, 0xA4)),
        ("amber", "琥珀金", Color.FromRgb(0xFF, 0xC2, 0x4E)),
        ("violet", "霓虹紫", Color.FromRgb(0xBC, 0x8A, 0xFF)),
        ("coral", "珊瑚橙", Color.FromRgb(0xFF, 0x8E, 0x68)),
        ("white", "极简纯白", Color.FromRgb(0xF0, 0xF4, 0xFF)),
    };
    private static readonly string[] PetAccessoryOrder =
        { "auto", "none", "sprout", "bow", "headphones", "sunglasses", "crown", "halo" };

    // 月历与倒计时二级子视图状态与交互热区
    private bool _showCalendarView;
    private int _calYear;
    private int _calMonth;
    private DateTime _calGridToday;
    private CalendarMonthGrid? _calGridCache;
    private Rect _calBackBtnRect;
    private Rect _calPrevMonthRect;
    private Rect _calNextMonthRect;
    private Rect _calTodayBtnRect;
    private readonly Rect[] _calPresetRects = new Rect[4];
    private Rect _calMinusRect;
    private Rect _calCustomStartRect;
    private Rect _calPlusRect;
    private Rect _calPrimaryActionRect;
    private Rect _calSecondaryActionRect;
    private readonly List<Rect> _calCellRects = new(42);
    private string? _hoverCalBtn;
    private int _hoverCalCellIdx = -1;

    // 流量统计二级子视图状态与交互热区
    private bool _showTrafficDetail;
    private int _trafficRange; // 0=今日, 1=7日, 2=30日
    private bool _appSortCumulative; // false=实时, true=累计
    private readonly AppTrafficOrderFreezer _appFreezer = new();
    private DateTime _resetConfirmUntilUtc = DateTime.MinValue;
    private System.Windows.Threading.DispatcherTimer? _resetRevertTimer;
    private Rect _backBtnRect;
    private readonly Rect[] _rangeBtnRects = new Rect[3];
    private Rect _resetBtnRect;
    private Rect _appSortToggleRect;
    private Rect _appCardRect;
    private readonly List<Rect> _dayBarHitRects = new(30);
    private readonly List<Rect> _appRowRects = new(10);
    private string? _hoverDetailBtn;
    private int _hoverDayIdx = -1;
    private int _hoverAppIdx = -1;
    private bool _hoverAppCard;
    private MonitorSnapshot? _detailDownSparkSnap, _detailUpSparkSnap;
    private Rect _detailDownSparkRect, _detailUpSparkRect;
    private (StreamGeometry? Line, StreamGeometry? Under) _detailDownSparkGeos, _detailUpSparkGeos;

    // 显示项过滤（null = 全部；宿主由 Settings.MonitorItems 注入）
    public HashSet<string>? Items { get; set; }
    private bool Want(string key) => Items is null || Items.Contains(key);

    // 核心峰值保持游标（仅在快照真正更新时衰减，避免 120Hz 鼠标悬停移动加速峰值衰减）
    private readonly double[] _corePeaks = new double[32];
    private MonitorSnapshot? _lastPeakSnap;

    // 走势图几何缓存（同一快照与矩形尺寸下悬停/温度局部重绘零 StreamGeometry 分配与零 GPU 资源重传）
    private MonitorSnapshot? _cpuSparkSnap, _downSparkSnap, _upSparkSnap;
    private Rect _cpuSparkRect, _downSparkRect, _upSparkRect;
    private (StreamGeometry? Line, StreamGeometry? Under) _cpuSparkGeos, _downSparkGeos, _upSparkGeos;

    /// <summary>非管理员运行时为 true：温度位显示轻量「需提权」标签而不是「—」。</summary>
    public bool TempNeedAdmin { get; set; }

    // 语义配色（清晰区分各硬件维度，深浅主题分别校准 WCAG 对比度）
    private static readonly Color CpuC = Color.FromRgb(0x2E, 0x9B, 0xFF);
    private static readonly Color MemC = Color.FromRgb(0x4F, 0xE3, 0xD7);
    private static readonly Color GpuC = Color.FromRgb(0xF2, 0x72, 0xA8);
    private static readonly Color DownC = Color.FromRgb(0x30, 0xD1, 0x58);
    private static readonly Color UpC = Color.FromRgb(0xFF, 0x9F, 0x5A);
    private static readonly Color PowerC = Color.FromRgb(0xF5, 0xC2, 0x42);
    private static readonly Color DiskC = Color.FromRgb(0x7C, 0x9E, 0xFF);

    private static Color CpuTint(Palette p) => p.IsDark ? CpuC : Color.FromRgb(0x0B, 0x6E, 0xD6);
    private static Color MemTint(Palette p) => p.IsDark ? MemC : Color.FromRgb(0x0D, 0x8F, 0x84);
    private static Color GpuTint(Palette p) => p.IsDark ? GpuC : Color.FromRgb(0xC9, 0x3D, 0x7B);
    private static Color DownTint(Palette p) => p.IsDark ? DownC : Color.FromRgb(0x16, 0x94, 0x4A);
    private static Color UpTint(Palette p) => p.IsDark ? UpC : Color.FromRgb(0xD4, 0x5F, 0x1A);
    private static Color DiskTint(Palette p) => p.IsDark ? DiskC : Color.FromRgb(0x44, 0x65, 0xD8);
    private static Color PowerTint(Palette p) => p.IsDark ? PowerC : Color.FromRgb(0xC9, 0x88, 0x0A);

    private static string CompactDriveCap(DiskStat d)
    {
        static string F(double gb) => gb >= 1024 ? $"{gb / 1024:F1}T" : $"{gb:F0}G";
        return $"{F(d.UsedGB)}/{F(d.TotalGB)}";
    }

    /// <summary>温度分级：≤60° 绿 / 60°–90° 黄 / ≥90° 红（浅色主题自动加深保证高对比度）。</summary>
    private static Color TempColor(double t, Palette p)
    {
        if (p.IsDark) return RenderKit.ThermalColor(t);
        return t >= 90 ? Color.FromRgb(0xD6, 0x28, 0x28)
            : t > 60 ? Color.FromRgb(0xC6, 0x7B, 0x08)
            : Color.FromRgb(0x15, 0x8F, 0x48);
    }

    /// <summary>渐变画刷缓存（冻结，每帧零分配）。</summary>
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<(int From, int To), LinearGradientBrush>
        _gradients = new();

    private static int Argb(Color c) => (c.A << 24) | (c.R << 16) | (c.G << 8) | c.B;

    private static LinearGradientBrush GradientOf(Color from, Color to)
        => _gradients.GetOrAdd((Argb(from), Argb(to)), _ =>
        {
            var g = new LinearGradientBrush(from, to, 0);
            g.Freeze();
            return g;
        });

    /// <summary>横向圆头渐变进度条。</summary>
    private static void GradientBar(DrawingContext dc, Rect r, double frac, Color from, Color to, Palette pal)
    {
        double rad = r.Height / 2;
        dc.DrawRoundedRectangle(RenderKit.Faint(pal.Track, pal.IsDark ? 0.82 : 0.9), null, r, rad, rad);
        double w = Math.Clamp(frac, 0, 1) * r.Width;
        if (w < 2) return;
        double drawW = Math.Max(r.Height, w);
        if (drawW > r.Width) drawW = r.Width;
        dc.DrawRoundedRectangle(GradientOf(from, to), null,
            RenderKit.SafeRect(r.X, r.Y, drawW, r.Height), rad, rad);
    }

    /// <summary>紧凑微胶囊标签（温度 / 状态 / 盘符）。</summary>
    private static double DrawMiniPill(DrawingContext dc, double x, double cy, string text, Color tint, double ppd,
        double bgOpacity = 0.16, double fontSize = 9.5, bool strong = true, double cornerRad = 4.5)
    {
        var ft = RenderKit.Text(text, fontSize, tint, strong, ppd);
        double pw = ft.WidthIncludingTrailingWhitespace + 9;
        double ph = 15;
        var rect = RenderKit.SafeRect(x, cy - ph / 2, pw, ph);
        dc.DrawRoundedRectangle(RenderKit.Faint(tint, bgOpacity), null, rect, cornerRad, cornerRad);
        dc.DrawText(ft, new Point(rect.X + (pw - ft.WidthIncludingTrailingWhitespace) / 2, rect.Y + (ph - ft.Height) / 2 - 0.3));
        return pw;
    }

    /// <summary>绘制 Bento 卡片容器（圆角背景 + 极细高光边框）。</summary>
    private static void DrawCard(DrawingContext dc, Rect rect, Palette pal)
    {
        double rad = pal.SquareCorners ? 3 : 11;
        var bg = pal.IsDark ? RenderKit.Faint(pal.SurfaceAlt, 0.92) : RenderKit.BrushOf(pal.SurfaceAlt);
        var border = RenderKit.PenOf(pal.Track, 0.85, pal.IsDark ? 0.58 : 0.72);
        dc.DrawRoundedRectangle(bg, border, rect, rad, rad);
    }

    // 电池读数缓存（避免每帧复制设备表）
    private static DeviceInfo? _batteryCache;
    private static DateTime _batteryAt = DateTime.MinValue;

    private static DeviceInfo? BatteryDevice()
    {
        if ((DateTime.Now - _batteryAt).TotalSeconds < 2) return _batteryCache;
        _batteryAt = DateTime.Now;
        _batteryCache = DeviceService.Snapshot.FirstOrDefault(d => d.Kind == "battery");
        return _batteryCache;
    }

    private void ArmResetRevertTimer()
    {
        if (_resetRevertTimer is null)
        {
            _resetRevertTimer = new System.Windows.Threading.DispatcherTimer(
                System.Windows.Threading.DispatcherPriority.Background)
            {
                Interval = TimeSpan.FromSeconds(3),
            };
            _resetRevertTimer.Tick += (_, _) =>
            {
                _resetRevertTimer.Stop();
                if (_resetConfirmUntilUtc != DateTime.MinValue && DateTime.UtcNow >= _resetConfirmUntilUtc)
                {
                    _resetConfirmUntilUtc = DateTime.MinValue;
                    InvalidateVisual();
                }
            };
        }
        _resetRevertTimer.Stop();
        _resetRevertTimer.Start();
    }

    private void EnterTrafficDetail()
    {
        _showPetView = false;
        _showCalendarView = false;
        _showTrafficDetail = true;
        _hoverNetSpeedEntry = false;
        _hoverTrafficBox = false;
        _hoverSort = false;
        _hoverTaskMgr = false;
        _hoverProcCard = false;
        _hoverProcIdx = -1;
        _hoverDetailBtn = null;
        _hoverDayIdx = -1;
        _hoverAppIdx = -1;
        _hoverAppCard = false;
        _appFreezer.Reset();
        InvalidateVisual();
    }

    protected override void OnMouseWheel(MouseWheelEventArgs e)
    {
        base.OnMouseWheel(e);
        if (!_showCalendarView) return;
        StepCalendarMonth(e.Delta < 0 ? 1 : -1);
        e.Handled = true;
    }

    private void StepCalendarMonth(int delta)
    {
        var cur = new DateTime(Math.Clamp(_calYear <= 0 ? DateTime.Today.Year : _calYear, 2, 9998),
            Math.Clamp(_calMonth <= 0 ? DateTime.Today.Month : _calMonth, 1, 12), 1);
        try
        {
            var next = cur.AddMonths(delta);
            _calYear = next.Year;
            _calMonth = next.Month;
            _calGridCache = null;
            _hoverCalCellIdx = -1;
            InvalidateVisual();
        }
        catch { }
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);
        if (!_showPetView) return;
        var pt = e.GetPosition(this);
        if (_petStageRect.Contains(pt))
        {
            _petStageDragging = true;
            _petStageDragTriggered = false;
            _petStagePressPt = pt;
            _previewPet.Spread = 3.2;
            CaptureMouse();
            InvalidateVisual();
            e.Handled = true;
        }
    }

    protected override void OnLostMouseCapture(MouseEventArgs e)
    {
        base.OnLostMouseCapture(e);
        if (_petStageDragging)
        {
            _petStageDragging = false;
            _previewPet.Spread = 0;
            InvalidateVisual();
        }
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonUp(e);
        var pt = e.GetPosition(this);
        if (_showPetView)
        {
            bool wasDragTriggered = _petStageDragTriggered;
            _petStageDragging = false;
            _petStageDragTriggered = false;
            _previewPet.Spread = 0;
            if (IsMouseCaptured) ReleaseMouseCapture();
            if (wasDragTriggered)
            {
                InvalidateVisual();
                e.Handled = true;
                return;
            }
            if (_petBackBtnRect.Contains(pt))
            {
                ExitPetView();
                e.Handled = true;
                return;
            }
            if (_petDetachBtnRect.Contains(pt))
            {
                PetDetachedToggled?.Invoke(!PetDetached);
                InvalidateVisual();
                e.Handled = true;
                return;
            }
            if (_petStageRect.Contains(pt))
            {
                _previewPet.React("surprise");
                PetActionRequested?.Invoke(PetActionKind.Poke);
                InvalidateVisual();
                e.Handled = true;
                return;
            }
            for (int i = 0; i < _petActionRects.Length; i++)
            {
                if (_petActionRects[i].Contains(pt))
                {
                    var kind = i switch
                    {
                        0 => PetActionKind.PetStroke,
                        1 => PetActionKind.Feed,
                        _ => PetActionKind.Play,
                    };
                    _previewPet.React(i switch { 0 => "purr", 1 => "feed", _ => "play" });
                    PetActionRequested?.Invoke(kind);
                    InvalidateVisual();
                    e.Handled = true;
                    return;
                }
            }
            int curLevel = Math.Max(1, PetState.Level);
            for (int i = 0; i < _petAccRects.Length && i < PetAccessoryOrder.Length; i++)
            {
                if (_petAccRects[i].Contains(pt))
                {
                    string accId = PetAccessoryOrder[i];
                    if (PetCompanionCatalog.IsAccessoryUnlocked(accId, curLevel))
                    {
                        ConfiguredPetAccessory = accId;
                        _previewPet.React("play");
                        PetAccessorySelected?.Invoke(accId);
                        InvalidateVisual();
                    }
                    e.Handled = true;
                    return;
                }
            }
            if (_petStylePrevRect.Contains(pt) || _petStyleNextRect.Contains(pt))
            {
                int delta = _petStyleNextRect.Contains(pt) ? 1 : -1;
                int idx = Array.FindIndex(PetStyleItems, it => string.Equals(it.Id, PetStyle, StringComparison.Ordinal));
                if (idx < 0) idx = 0;
                string next = PetStyleItems[(idx + delta + PetStyleItems.Length) % PetStyleItems.Length].Id;
                PetStyle = next;
                _previewPet.Style = next;
                _previewPet.React("surprise");
                PetStyleSelected?.Invoke(next);
                InvalidateVisual();
                e.Handled = true;
                return;
            }
            if (_petColorPrevRect.Contains(pt) || _petColorNextRect.Contains(pt))
            {
                int delta = _petColorNextRect.Contains(pt) ? 1 : -1;
                int idx = Array.FindIndex(PetColorItems, it => string.Equals(it.Id, PetColor, StringComparison.Ordinal));
                if (idx < 0) idx = 0;
                string next = PetColorItems[(idx + delta + PetColorItems.Length) % PetColorItems.Length].Id;
                PetColor = next;
                _previewPet.ColorTheme = next;
                _previewPet.React("surprise");
                PetColorSelected?.Invoke(next);
                InvalidateVisual();
                e.Handled = true;
                return;
            }
            return;
        }
        if (_showCalendarView)
        {
            if (_calBackBtnRect.Contains(pt))
            {
                ExitCalendarView();
                e.Handled = true;
                return;
            }
            if (_calPrevMonthRect.Contains(pt))
            {
                StepCalendarMonth(-1);
                e.Handled = true;
                return;
            }
            if (_calNextMonthRect.Contains(pt))
            {
                StepCalendarMonth(1);
                e.Handled = true;
                return;
            }
            if (_calTodayBtnRect.Contains(pt))
            {
                var today = DateTime.Today;
                _calYear = today.Year;
                _calMonth = today.Month;
                _calGridCache = null;
                InvalidateVisual();
                e.Handled = true;
                return;
            }
            for (int i = 0; i < CountdownTimerEngine.DefaultPresetMinutes.Length && i < _calPresetRects.Length; i++)
            {
                if (_calPresetRects[i].Contains(pt))
                {
                    int mins = CountdownTimerEngine.DefaultPresetMinutes[i];
                    CustomTimerMinutes = mins;
                    CountdownStartRequested?.Invoke(mins);
                    InvalidateVisual();
                    e.Handled = true;
                    return;
                }
            }
            if (_calMinusRect.Contains(pt))
            {
                int step = CustomTimerMinutes > 30 ? 5 : 1;
                CustomTimerMinutes = Math.Clamp(CustomTimerMinutes - step, CountdownTimerEngine.MinPresetMinutes, CountdownTimerEngine.MaxPresetMinutes);
                InvalidateVisual();
                e.Handled = true;
                return;
            }
            if (_calPlusRect.Contains(pt))
            {
                int step = CustomTimerMinutes >= 30 ? 5 : 1;
                CustomTimerMinutes = Math.Clamp(CustomTimerMinutes + step, CountdownTimerEngine.MinPresetMinutes, CountdownTimerEngine.MaxPresetMinutes);
                InvalidateVisual();
                e.Handled = true;
                return;
            }
            if (_calCustomStartRect.Contains(pt))
            {
                CountdownStartRequested?.Invoke(Math.Clamp(CustomTimerMinutes, CountdownTimerEngine.MinPresetMinutes, CountdownTimerEngine.MaxPresetMinutes));
                InvalidateVisual();
                e.Handled = true;
                return;
            }
            if (_calPrimaryActionRect.Contains(pt))
            {
                switch (Countdown.State)
                {
                    case CountdownState.Running:
                    case CountdownState.Paused:
                        CountdownTogglePauseRequested?.Invoke();
                        break;
                    case CountdownState.Finished:
                        CountdownRestartLastRequested?.Invoke();
                        break;
                    default:
                        CountdownStartRequested?.Invoke(Math.Clamp(CustomTimerMinutes, CountdownTimerEngine.MinPresetMinutes, CountdownTimerEngine.MaxPresetMinutes));
                        break;
                }
                InvalidateVisual();
                e.Handled = true;
                return;
            }
            if (_calSecondaryActionRect.Contains(pt))
            {
                if (Countdown.State == CountdownState.Finished)
                    CountdownAcknowledgeRequested?.Invoke();
                else if (Countdown.IsActive)
                    CountdownResetRequested?.Invoke();
                InvalidateVisual();
                e.Handled = true;
                return;
            }
            return;
        }
        if (_showTrafficDetail)
        {
            if (_backBtnRect.Contains(pt))
            {
                ExitTrafficDetail();
                e.Handled = true;
                return;
            }
            for (int i = 0; i < 3; i++)
            {
                if (_rangeBtnRects[i].Contains(pt))
                {
                    if (_trafficRange != i)
                    {
                        _trafficRange = i;
                        _hoverDayIdx = -1;
                        InvalidateVisual();
                    }
                    e.Handled = true;
                    return;
                }
            }
            if (_resetBtnRect.Contains(pt))
            {
                if (DateTime.UtcNow < _resetConfirmUntilUtc)
                {
                    _resetConfirmUntilUtc = DateTime.MinValue;
                    _resetRevertTimer?.Stop();
                    _appFreezer.Reset();
                    ResetTrafficRequested?.Invoke();
                }
                else
                {
                    _resetConfirmUntilUtc = DateTime.UtcNow.AddSeconds(3);
                    ArmResetRevertTimer();
                }
                InvalidateVisual();
                e.Handled = true;
                return;
            }
            if (_appSortToggleRect.Contains(pt))
            {
                double mid = _appSortToggleRect.X + _appSortToggleRect.Width / 2;
                bool wantCum = pt.X >= mid;
                if (wantCum == _appSortCumulative) wantCum = !_appSortCumulative;
                _appSortCumulative = wantCum;
                _appFreezer.Reset();
                InvalidateVisual();
                e.Handled = true;
                return;
            }
            // 点击空白处若处于待确认清零态则安全复位
            if (_resetConfirmUntilUtc != DateTime.MinValue)
            {
                _resetConfirmUntilUtc = DateTime.MinValue;
                _resetRevertTimer?.Stop();
                InvalidateVisual();
            }
            return;
        }

        if (_calendarEntryRect.Contains(pt))
        {
            EnterCalendarView();
            e.Handled = true;
            return;
        }
        if (_petEntryRect.Contains(pt))
        {
            EnterPetView();
            e.Handled = true;
            return;
        }
        if (_trafficBoxRect.Contains(pt) || _netSpeedEntryRect.Contains(pt))
        {
            EnterTrafficDetail();
            e.Handled = true;
            return;
        }
        if (_sortToggleRect.Contains(pt))
        {
            double mid = _sortToggleRect.X + _sortToggleRect.Width / 2;
            string next = pt.X < mid ? "cpu" : "mem";
            if (next == TopSort) next = TopSort == "cpu" ? "mem" : "cpu";
            TopSort = next;
            InvalidateVisual();
            e.Handled = true;
            return;
        }
        if (_taskMgrRect.Contains(pt))
        {
            try
            {
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("taskmgr.exe")
                {
                    UseShellExecute = true,
                });
            }
            catch { }
            e.Handled = true;
        }
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        var pt = e.GetPosition(this);
        if (_showPetView)
        {
            if (_petStageDragging)
            {
                if (e.LeftButton != MouseButtonState.Pressed)
                {
                    _petStageDragging = false;
                    _previewPet.Spread = 0;
                    if (IsMouseCaptured) ReleaseMouseCapture();
                    InvalidateVisual();
                }
                else if (!_petStageDragTriggered)
                {
                    double dx = pt.X - _petStagePressPt.X;
                    double dy = pt.Y - _petStagePressPt.Y;
                    double dist = Math.Sqrt(dx * dx + dy * dy);
                    bool outside = !_petStageRect.Contains(pt);
                    if (!PetDetached && DesktopPetPolicy.ShouldDetachFromSubView(dist, outside))
                    {
                        _petStageDragTriggered = true;
                        _petStageDragging = false;
                        _previewPet.Spread = 0;
                        if (IsMouseCaptured) ReleaseMouseCapture();
                        DetachPetDragRequested?.Invoke();
                        InvalidateVisual();
                        return;
                    }
                    double scx = _petStageRect.X + _petStageRect.Width * 0.5;
                    double scy = _petStageRect.Y + _petStageRect.Height * 0.5;
                    _petStageLook = new Point((pt.X - scx) * 1.15, (pt.Y - scy) * 1.15);
                    InvalidateVisual();
                    return;
                }
            }

            string? btn = null;
            bool inStage = _petStageRect.Contains(pt);
            if (_petBackBtnRect.Contains(pt)) btn = "back";
            else if (_petDetachBtnRect.Contains(pt)) btn = "detach";
            else if (_petStylePrevRect.Contains(pt)) btn = "style_prev";
            else if (_petStyleNextRect.Contains(pt)) btn = "style_next";
            else if (_petColorPrevRect.Contains(pt)) btn = "color_prev";
            else if (_petColorNextRect.Contains(pt)) btn = "color_next";
            else
            {
                for (int i = 0; i < _petActionRects.Length; i++)
                {
                    if (_petActionRects[i].Contains(pt)) { btn = $"act{i}"; break; }
                }
                if (btn is null)
                {
                    int curLv = Math.Max(1, PetState.Level);
                    for (int i = 0; i < _petAccRects.Length && i < PetAccessoryOrder.Length; i++)
                    {
                        if (_petAccRects[i].Contains(pt))
                        {
                            if (PetCompanionCatalog.IsAccessoryUnlocked(PetAccessoryOrder[i], curLv))
                                btn = $"acc{i}";
                            break;
                        }
                    }
                }
            }

            if (inStage)
            {
                double cx = _petStageRect.X + _petStageRect.Width * 0.5;
                double cy = _petStageRect.Y + _petStageRect.Height * 0.5;
                _petStageLook = new Point((pt.X - cx) * 1.15, (pt.Y - cy) * 1.15);
                if (_stageHoverPetDetector.RecordMove(pt.X, pt.Y, Environment.TickCount64 / 1000.0))
                {
                    _previewPet.React("purr");
                    PetActionRequested?.Invoke(PetActionKind.PetStroke);
                }
            }
            else if (_hoverPetStage)
            {
                _stageHoverPetDetector.Reset();
                _petStageLook = new Point(0, 0);
            }

            Cursor = (btn is not null || inStage) ? Cursors.Hand : Cursors.Arrow;
            if (btn != _hoverPetBtn || inStage != _hoverPetStage || inStage)
            {
                _hoverPetBtn = btn;
                _hoverPetStage = inStage;
                InvalidateVisual();
            }
            return;
        }
        if (_showCalendarView)
        {
            string? btn = null;
            if (_calBackBtnRect.Contains(pt)) btn = "back";
            else if (_calPrevMonthRect.Contains(pt)) btn = "prev";
            else if (_calNextMonthRect.Contains(pt)) btn = "next";
            else if (_calTodayBtnRect.Contains(pt)) btn = "today";
            else if (_calMinusRect.Contains(pt)) btn = "minus";
            else if (_calPlusRect.Contains(pt)) btn = "plus";
            else if (_calCustomStartRect.Contains(pt)) btn = "custom";
            else if (_calPrimaryActionRect.Contains(pt)) btn = "primary";
            else if (_calSecondaryActionRect.Contains(pt)) btn = "secondary";
            else
            {
                for (int i = 0; i < _calPresetRects.Length; i++)
                {
                    if (_calPresetRects[i].Contains(pt)) { btn = $"preset{i}"; break; }
                }
            }
            int cellIdx = -1;
            for (int i = 0; i < _calCellRects.Count; i++)
            {
                if (_calCellRects[i].Contains(pt)) { cellIdx = i; break; }
            }
            Cursor = btn is not null ? Cursors.Hand : Cursors.Arrow;
            if (btn != _hoverCalBtn || cellIdx != _hoverCalCellIdx)
            {
                _hoverCalBtn = btn;
                _hoverCalCellIdx = cellIdx;
                InvalidateVisual();
            }
            return;
        }
        if (_showTrafficDetail)
        {
            string? btn = null;
            if (_backBtnRect.Contains(pt)) btn = "back";
            else if (_resetBtnRect.Contains(pt)) btn = "reset";
            else if (_appSortToggleRect.Contains(pt)) btn = "appsort";
            else
            {
                for (int i = 0; i < 3; i++)
                {
                    if (_rangeBtnRects[i].Contains(pt)) { btn = $"range{i}"; break; }
                }
            }
            int dayIdx = -1;
            for (int i = 0; i < _dayBarHitRects.Count; i++)
            {
                if (_dayBarHitRects[i].Contains(pt)) { dayIdx = i; break; }
            }
            bool hAppCard = _appCardRect.Contains(pt);
            int appIdx = -1;
            for (int i = 0; i < _appRowRects.Count; i++)
            {
                if (_appRowRects[i].Contains(pt)) { appIdx = i; break; }
            }
            Cursor = btn is not null ? Cursors.Hand : Cursors.Arrow;
            if (btn != _hoverDetailBtn || dayIdx != _hoverDayIdx || hAppCard != _hoverAppCard || appIdx != _hoverAppIdx)
            {
                _hoverDetailBtn = btn;
                _hoverDayIdx = dayIdx;
                _hoverAppCard = hAppCard;
                _hoverAppIdx = appIdx;
                InvalidateVisual();
            }
            return;
        }

        bool hSort = _sortToggleRect.Contains(pt);
        bool hCal = _calendarEntryRect.Contains(pt);
        bool hPet = _petEntryRect.Contains(pt);
        bool hTm = _taskMgrRect.Contains(pt);
        bool hCard = _procCardRect.Contains(pt);
        bool hNet = _netSpeedEntryRect.Contains(pt);
        bool hTraffic = _trafficBoxRect.Contains(pt);
        int hProc = -1;
        for (int i = 0; i < _procRowRects.Count; i++)
        {
            if (_procRowRects[i].Contains(pt)) { hProc = i; break; }
        }
        Cursor = (hSort || hCal || hPet || hTm || hNet || hTraffic) ? Cursors.Hand : Cursors.Arrow;
        if (hSort != _hoverSort || hCal != _hoverCalendarEntry || hPet != _hoverPetEntry || hTm != _hoverTaskMgr || hProc != _hoverProcIdx
            || hCard != _hoverProcCard || hNet != _hoverNetSpeedEntry || hTraffic != _hoverTrafficBox)
        {
            _hoverSort = hSort;
            _hoverCalendarEntry = hCal;
            _hoverPetEntry = hPet;
            _hoverTaskMgr = hTm;
            _hoverProcCard = hCard;
            _hoverNetSpeedEntry = hNet;
            _hoverTrafficBox = hTraffic;
            _hoverProcIdx = hProc;
            InvalidateVisual();
        }
    }

    protected override void OnMouseLeave(MouseEventArgs e)
    {
        base.OnMouseLeave(e);
        _stageHoverPetDetector.Reset();
        if (_hoverSort || _hoverCalendarEntry || _hoverPetEntry || _hoverTaskMgr || _hoverProcIdx != -1 || _hoverProcCard
            || _hoverNetSpeedEntry || _hoverTrafficBox
            || _hoverDetailBtn is not null || _hoverDayIdx != -1 || _hoverAppIdx != -1 || _hoverAppCard
            || _hoverCalBtn is not null || _hoverCalCellIdx != -1
            || _hoverPetBtn is not null || _hoverPetStage)
        {
            _hoverSort = false;
            _hoverCalendarEntry = false;
            _hoverPetEntry = false;
            _hoverTaskMgr = false;
            _hoverProcCard = false;
            _hoverNetSpeedEntry = false;
            _hoverTrafficBox = false;
            _hoverProcIdx = -1;
            _hoverDetailBtn = null;
            _hoverDayIdx = -1;
            _hoverAppIdx = -1;
            _hoverAppCard = false;
            _hoverCalBtn = null;
            _hoverCalCellIdx = -1;
            _hoverPetBtn = null;
            _hoverPetStage = false;
            _petStageLook = new Point(0, 0);
            Cursor = Cursors.Arrow;
            InvalidateVisual();
        }
    }

    protected override void OnRender(DrawingContext dc)
    {
        var pal = Palette ?? Palette.Dark;
        double W = ActualWidth, H = ActualHeight;
        if (W < 140 || H < 100) return;

        // 透明底保障全区域鼠标移动/离开命中
        dc.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, W, H));

        // 按住 Ctrl 临时暂停监控刷新（借鉴 Argus），松开自动恢复实时快照
        bool ctrlPaused = (Keyboard.Modifiers & ModifierKeys.Control) != 0;
        MonitorSnapshot? s;
        ThermalSnapshot? th;
        if (ctrlPaused && _pausedSnapshot is not null)
        {
            s = _pausedSnapshot;
            th = _pausedThermal;
        }
        else
        {
            s = Snapshot;
            th = Thermal;
            _pausedSnapshot = s;
            _pausedThermal = th;
        }
        double ppd = Ppd;

        if (_showPetView)
        {
            _sortToggleRect = Rect.Empty;
            _calendarEntryRect = Rect.Empty;
            _petEntryRect = Rect.Empty;
            _taskMgrRect = Rect.Empty;
            _procCardRect = Rect.Empty;
            _netSpeedEntryRect = Rect.Empty;
            _trafficBoxRect = Rect.Empty;
            _procRowRects.Clear();
            DrawPetCompanionView(dc, pal, W, H, ppd);
            return;
        }

        if (_showCalendarView)
        {
            _sortToggleRect = Rect.Empty;
            _calendarEntryRect = Rect.Empty;
            _petEntryRect = Rect.Empty;
            _taskMgrRect = Rect.Empty;
            _procCardRect = Rect.Empty;
            _netSpeedEntryRect = Rect.Empty;
            _trafficBoxRect = Rect.Empty;
            _procRowRects.Clear();
            DrawCalendarAndTimerView(dc, pal, W, H, ppd);
            return;
        }

        if (_showTrafficDetail)
        {
            _sortToggleRect = Rect.Empty;
            _calendarEntryRect = Rect.Empty;
            _petEntryRect = Rect.Empty;
            _taskMgrRect = Rect.Empty;
            _procCardRect = Rect.Empty;
            _netSpeedEntryRect = Rect.Empty;
            _trafficBoxRect = Rect.Empty;
            _procRowRects.Clear();
            DrawTrafficDetailView(dc, pal, s, W, H, ppd);
            if (ctrlPaused) DrawPausedBadge(dc, pal, W, ppd);
            return;
        }

        _petBackBtnRect = _petStageRect = Rect.Empty;
        _petStylePrevRect = _petStyleNextRect = _petColorPrevRect = _petColorNextRect = Rect.Empty;
        for (int i = 0; i < _petActionRects.Length; i++) _petActionRects[i] = Rect.Empty;
        for (int i = 0; i < _petAccRects.Length; i++) _petAccRects[i] = Rect.Empty;

        _calBackBtnRect = Rect.Empty;
        _calPrevMonthRect = _calNextMonthRect = _calTodayBtnRect = Rect.Empty;
        _calMinusRect = _calCustomStartRect = _calPlusRect = Rect.Empty;
        _calPrimaryActionRect = _calSecondaryActionRect = Rect.Empty;
        for (int i = 0; i < _calPresetRects.Length; i++) _calPresetRects[i] = Rect.Empty;
        _calCellRects.Clear();
        _calendarEntryRect = Rect.Empty;
        _petEntryRect = Rect.Empty;

        _backBtnRect = Rect.Empty;
        _rangeBtnRects[0] = _rangeBtnRects[1] = _rangeBtnRects[2] = Rect.Empty;
        _resetBtnRect = Rect.Empty;
        _appSortToggleRect = Rect.Empty;
        _appCardRect = Rect.Empty;
        _dayBarHitRects.Clear();
        _appRowRects.Clear();
        _netSpeedEntryRect = Rect.Empty;
        _trafficBoxRect = Rect.Empty;

        bool showTopProc = Want("topproc") && W >= 320;
        const double colGap = 8;
        const double cardGap = 7;
        double leftW = showTopProc ? Math.Floor(W * 0.595) : W;
        double rightX = leftW + colGap;
        double rightW = W - rightX;

        // 动态计算左栏三张卡片高度（按可见开关自适应分配，彻底杜绝溢出或大片空白）
        bool showCpuCard = Want("cpu") || Want("cores") || Want("gpu");
        bool showMemCard = Want("mem") || Want("disk");
        bool showNetCard = Want("net") || Want("power");

        var leftCards = new List<(string Id, double Weight, double MinH)>(3);
        if (showCpuCard)
        {
            double wCpu = (Want("cpu") ? 1.15 : 0) + (Want("cores") ? 1.05 : 0) + (Want("gpu") ? 0.85 : 0);
            leftCards.Add(("cpu", Math.Max(1.0, wCpu), Want("cores") ? 104 : 68));
        }
        if (showMemCard)
        {
            double wMem = (Want("mem") ? 1.05 : 0) + (Want("disk") ? 1.10 : 0);
            leftCards.Add(("mem", Math.Max(0.9, wMem), 68));
        }
        if (showNetCard)
        {
            double wNet = (Want("net") ? 1.05 : 0) + (Want("power") ? 0.65 : 0);
            leftCards.Add(("net", Math.Max(0.8, wNet), 56));
        }

        if (leftCards.Count > 0)
        {
            double totalGap = cardGap * (leftCards.Count - 1);
            double availH = Math.Max(60, H - totalGap - 2);
            double sumWeight = 0;
            foreach (var c in leftCards) sumWeight += c.Weight;

            double y = 1;
            for (int i = 0; i < leftCards.Count; i++)
            {
                var card = leftCards[i];
                double ch = i == leftCards.Count - 1
                    ? Math.Max(48, H - 1 - y)
                    : Math.Max(card.MinH, Math.Floor(availH * (card.Weight / sumWeight)));
                if (y + ch > H - 1) ch = Math.Max(40, H - 1 - y);
                var rect = RenderKit.SafeRect(0, y, leftW, ch);
                DrawCard(dc, rect, pal);

                switch (card.Id)
                {
                    case "cpu":
                        DrawCpuGpuCard(dc, pal, s, th, rect, ppd);
                        break;
                    case "mem":
                        DrawMemDiskCard(dc, pal, s, th, rect, ppd);
                        break;
                    case "net":
                        DrawNetPowerCard(dc, pal, s, th, rect, ppd);
                        break;
                }
                y += ch + cardGap;
            }
        }

        if (showTopProc)
        {
            var rightRect = RenderKit.SafeRect(rightX, 1, rightW, Math.Max(80, H - 2));
            DrawCard(dc, rightRect, pal);
            DrawTopProcessesCard(dc, pal, s, rightRect, ppd);
        }
        else
        {
            _sortToggleRect = Rect.Empty;
            _taskMgrRect = Rect.Empty;
            _procCardRect = Rect.Empty;
            _procRowRects.Clear();
        }

        if (ctrlPaused) DrawPausedBadge(dc, pal, W, ppd);
    }

    private static void DrawPausedBadge(DrawingContext dc, Palette pal, double W, double ppd)
    {
        var badgeFt = RenderKit.Text("已暂停", 9, pal.Accent, true, ppd);
        double bw = badgeFt.WidthIncludingTrailingWhitespace + 12;
        var badgeRect = RenderKit.SafeRect(W - bw - 6, 4, bw, 16);
        double rad = pal.SquareCorners ? 3 : 8;
        dc.DrawRoundedRectangle(RenderKit.Faint(pal.Surface, 0.92), RenderKit.PenOf(pal.Accent, 0.9, 0.7), badgeRect, rad, rad);
        dc.DrawText(badgeFt, new Point(badgeRect.X + 6, badgeRect.Y + (16 - badgeFt.Height) / 2));
    }

    /// <summary>左栏卡片 1：CPU 读数与实时走势 + 逐核负载柱 + GPU 独立状态条。</summary>
    private void DrawCpuGpuCard(DrawingContext dc, Palette pal, MonitorSnapshot? s, ThermalSnapshot? th, Rect card, double ppd)
    {
        const double padX = 11;
        double x0 = card.X + padX;
        double iw = Math.Max(60, card.Width - padX * 2);
        double y = card.Y + 8;

        bool hasCpu = Want("cpu");
        bool hasCores = Want("cores") && s?.CoreUsages is { Length: > 0 };
        bool hasGpu = Want("gpu") && s is not null;

        // 1. CPU 主行：色点 + CPU + 大号占用率 + 主频 + 温度胶囊 ｜ 右侧平滑走势曲线
        if (hasCpu)
        {
            double rowH = 26;
            double cy = y + rowH / 2;
            double bl = Math.Round(cy + 6.5);

            // 右侧走势图先定边界，左侧信息严格裁剪在 sparkX 之前，彻底零重叠
            double sparkW = Math.Clamp(iw * 0.28, 56, 84);
            double sparkX = card.Right - padX - sparkW;
            double leftLimit = sparkX - 8;

            // 左侧标签徽章 + 大号数字
            dc.DrawRoundedRectangle(RenderKit.BrushOf(CpuC), null,
                RenderKit.SafeRect(x0, cy - 6, 3, 12), 1.5, 1.5);
            double x = x0 + 7;

            var cpuLbl = RenderKit.Text("CPU", 10.5, pal.TextDim, true, ppd);
            RenderKit.Baseline(dc, cpuLbl, x, bl - 1);
            x += cpuLbl.WidthIncludingTrailingWhitespace + 6;

            double cpuVal = s?.CpuUsage ?? 0;
            Color cpuCol = s is null ? pal.Text : RenderKit.LevelColor(cpuVal, pal.Text, pal);
            var numFt = RenderKit.Text(s is null ? "—" : $"{Math.Round(cpuVal)}", 19, cpuCol, true, ppd);
            RenderKit.Baseline(dc, numFt, x, bl);
            x += numFt.WidthIncludingTrailingWhitespace + 1;

            var pctFt = RenderKit.Text("%", 10, pal.TextDim, true, ppd);
            RenderKit.Baseline(dc, pctFt, x, bl - 1);
            x += pctFt.WidthIncludingTrailingWhitespace + 7;

            if (s is not null)
            {
                double freqGHz = th?.CpuClockGHz is { } realClk && realClk > 0.1 ? realClk : s.CpuFrequencyGHz;
                if (freqGHz > 0.1)
                {
                    var freqFt = RenderKit.Text($"{freqGHz:F2}GHz", 9.5, pal.TextTertiary, false, ppd);
                    if (x + freqFt.WidthIncludingTrailingWhitespace + 6 <= leftLimit)
                    {
                        RenderKit.Baseline(dc, freqFt, x, bl - 1);
                        x += freqFt.WidthIncludingTrailingWhitespace + 6;
                    }
                }

                // 温度胶囊（有温度按分级着彩，非提权时显示紧凑「需提权」标签）
                if (th?.CpuTemp is { } ct)
                {
                    string tStr = $"{Math.Round(ct)}°";
                    if (x + 30 <= leftLimit)
                        DrawMiniPill(dc, x, cy, tStr, TempColor(ct, pal), ppd);
                }
                else if (TempNeedAdmin && x + 38 <= leftLimit)
                {
                    DrawMiniPill(dc, x, cy, "需提权", pal.Warning, ppd, bgOpacity: 0.14, fontSize: 8.5, strong: false);
                }
            }

            var cpuSparkArea = RenderKit.SafeRect(sparkX, y + 2, sparkW, rowH - 4);
            if (!ReferenceEquals(s, _cpuSparkSnap) || cpuSparkArea != _cpuSparkRect)
            {
                _cpuSparkSnap = s;
                _cpuSparkRect = cpuSparkArea;
                _cpuSparkGeos = RenderKit.BuildSparkGeometries(cpuSparkArea, CpuHistory, 36);
            }
            RenderKit.DrawSparkCached(dc, _cpuSparkGeos, CpuTint(pal));
            y += rowH + 6;
        }

        bool advancePeak = !ReferenceEquals(s, _lastPeakSnap);
        if (advancePeak) _lastPeakSnap = s;

        // 2. 逐核负载柱（最多 16 核，带峰值保持游标线）
        if (hasCores && s?.CoreUsages is { Length: > 0 } cores)
        {
            double gpuReserve = hasGpu ? 32 : 8;
            double bh = Math.Clamp(card.Bottom - y - gpuReserve - 4, 22, 42);
            int n = Math.Min(16, cores.Length);
            double gap = n > 12 ? 2.5 : 3.5;
            double bw = Math.Max(4, (iw - gap * (n - 1)) / n);
            var peakPen = RenderKit.PenOf(pal.Text, 1.3, 0.72);
            double rad = Math.Min(3.5, bw / 2);

            for (int i = 0; i < n; i++)
            {
                double v = Math.Clamp(cores[i] / 100.0, 0, 1);
                if (i < _corePeaks.Length)
                {
                    _corePeaks[i] = advancePeak
                        ? Math.Max(v, _corePeaks[i] * 0.965 - 0.004)
                        : Math.Max(v, _corePeaks[i]);
                }
                double peak = i < _corePeaks.Length ? _corePeaks[i] : v;

                double bx = x0 + i * (bw + gap);
                dc.DrawRoundedRectangle(RenderKit.Faint(pal.Track, pal.IsDark ? 0.78 : 0.85), null,
                    RenderKit.SafeRect(bx, y, bw, bh), rad, rad);

                double fill = Math.Max(3, v * bh);
                Color barCol = RenderKit.LevelColor(v * 100, i < n / 2 ? CpuTint(pal) : MemTint(pal), pal);
                dc.DrawRoundedRectangle(RenderKit.BrushOf(barCol), null,
                    RenderKit.SafeRect(bx, y + bh - fill, bw, fill), rad, rad);

                if (bw >= 5 && peak > 0.06)
                {
                    double py = Math.Clamp(y + bh - peak * bh, y + 2.5, y + bh - 2.5);
                    dc.DrawLine(peakPen, new Point(bx + 1.5, py), new Point(bx + bw - 1.5, py));
                }
            }
            y += bh + 6;
        }

        // 3. GPU 底部独立子行（发丝线隔开 + 百分比 + 温度 + 显存 + 紧凑进度条）
        if (hasGpu && s is not null && card.Bottom - y >= 22)
        {
            if (hasCpu || hasCores)
            {
                dc.DrawLine(RenderKit.PenOf(pal.Track, 0.8, 0.55),
                    new Point(x0, y), new Point(card.Right - padX, y));
                y += 5;
            }

            double rowH = Math.Max(18, card.Bottom - y - 5);
            double cy = y + rowH / 2;
            double bl = Math.Round(cy + 4.5);

            double gpuPct = Math.Max(s.GpuUsage, th?.GpuLoad ?? 0);

            // 右侧预留紧凑 GPU 进度条（与上方 CPU 曲线同宽对齐），永不和左侧读数撞车
            double barW = Math.Clamp(iw * 0.28, 56, 80);
            double barX = card.Right - padX - barW;
            double leftMax = barX - 8;

            dc.DrawRoundedRectangle(RenderKit.BrushOf(GpuTint(pal)), null,
                RenderKit.SafeRect(x0, cy - 5, 3, 10), 1.5, 1.5);
            double x = x0 + 7;

            var gLbl = RenderKit.Text("GPU", 10, pal.TextDim, true, ppd);
            RenderKit.Baseline(dc, gLbl, x, bl);
            x += gLbl.WidthIncludingTrailingWhitespace + 6;

            var gVal = RenderKit.Text($"{Math.Round(gpuPct)}%", 12.5,
                RenderKit.LevelColor(gpuPct, pal.Text, pal), true, ppd);
            RenderKit.Baseline(dc, gVal, x, bl);
            x += gVal.WidthIncludingTrailingWhitespace + 6;

            if (th?.GpuTemp is { } gt && x + 30 <= leftMax)
            {
                x += DrawMiniPill(dc, x, cy, $"{Math.Round(gt)}°", TempColor(gt, pal), ppd) + 6;
            }
            if (th?.GpuMemoryUsedGB is { } gmu && x + 46 <= leftMax)
            {
                string vram = th.GpuMemoryTotalGB is { } gtot && gtot > 0.5
                    ? $"显存 {gmu:F1}/{gtot:F0}G" : $"显存 {gmu:F1}G";
                var vFt = RenderKit.Trimmed(vram, 9.5, pal.TextTertiary, leftMax - x, false, ppd);
                RenderKit.Baseline(dc, vFt, x, bl);
                x += vFt.WidthIncludingTrailingWhitespace + 6;
            }
            else if (x + 48 <= leftMax)
            {
                string gpuTitle = !string.IsNullOrEmpty(th?.GpuHardwareName) ? th.GpuHardwareName : s.GpuName;
                if (!string.IsNullOrEmpty(gpuTitle))
                {
                    var nameFt = RenderKit.Trimmed(gpuTitle, 9.5, pal.TextTertiary, leftMax - x, false, ppd);
                    RenderKit.Baseline(dc, nameFt, x, bl);
                }
            }

            GradientBar(dc, RenderKit.SafeRect(barX, cy - 2.5, barW, 5), gpuPct / 100.0, GpuC, Color.FromRgb(0xC8, 0x6B, 0xFF), pal);
        }
    }

    /// <summary>左栏卡片 2：内存用量渐变条 + 磁盘活动读写与容量进度条。</summary>
    private void DrawMemDiskCard(DrawingContext dc, Palette pal, MonitorSnapshot? s, ThermalSnapshot? th, Rect card, double ppd)
    {
        const double padX = 11;
        double x0 = card.X + padX;
        double iw = Math.Max(60, card.Width - padX * 2);
        double y = card.Y + 8;

        bool hasMem = Want("mem");
        bool hasDisk = Want("disk") && s is not null;

        // 1. 内存区块
        if (hasMem)
        {
            double cy = y + 8;
            double bl = Math.Round(cy + 4.5);

            dc.DrawRoundedRectangle(RenderKit.BrushOf(MemTint(pal)), null,
                RenderKit.SafeRect(x0, cy - 5, 3, 10), 1.5, 1.5);
            double x = x0 + 7;

            var mLbl = RenderKit.Text("内存", 10.5, pal.TextDim, true, ppd);
            RenderKit.Baseline(dc, mLbl, x, bl);
            x += mLbl.WidthIncludingTrailingWhitespace + 6;

            double rightEdge = card.Right - padX;
            if (s is not null)
            {
                var mp = RenderKit.Text($"{Math.Round(s.MemoryUsagePercent)}%", 12.5,
                    RenderKit.LevelColor(s.MemoryUsagePercent, MemTint(pal), pal), true, ppd);
                double rightStart = rightEdge - mp.WidthIncludingTrailingWhitespace;
                RenderKit.Baseline(dc, mp, rightStart, bl);

                var used = RenderKit.Text($"{s.MemoryUsedGB:F1}", 12.5, pal.Text, true, ppd);
                var tot = RenderKit.Text($"/{s.MemoryTotalGB:F0}GB", 10, pal.TextDim, false, ppd);
                RenderKit.Baseline(dc, used, x, bl); x += used.WidthIncludingTrailingWhitespace;
                RenderKit.Baseline(dc, tot, x, bl); x += tot.WidthIncludingTrailingWhitespace + 8;

                if (s.CommitLimitGB > 0.1 && rightStart - x >= 66)
                {
                    double cpct = s.CommitGB / s.CommitLimitGB * 100;
                    var cm = RenderKit.Trimmed($"提交 {s.CommitGB:F0}/{s.CommitLimitGB:F0}G", 9.5,
                        RenderKit.LevelColor(cpct, pal.TextTertiary, pal), rightStart - x - 6, false, ppd);
                    RenderKit.Baseline(dc, cm, x, bl);
                }
            }
            else
            {
                var wait = RenderKit.Text("—", 12, pal.TextDim, true, ppd);
                RenderKit.Baseline(dc, wait, x, bl);
            }

            y += 20;
            double memFrac = s is null ? 0 : Math.Clamp(s.MemoryUsagePercent / 100.0, 0, 1);
            GradientBar(dc, RenderKit.SafeRect(x0, y, iw, 5), memFrac, CpuTint(pal), MemTint(pal), pal);
            y += 11;
        }

        // 2. 磁盘区块（系统盘配容量条 + 可选副盘紧凑行）
        if (hasDisk && s is not null && card.Bottom - y >= 24)
        {
            if (hasMem)
            {
                dc.DrawLine(RenderKit.PenOf(pal.Track, 0.8, 0.55),
                    new Point(x0, y), new Point(card.Right - padX, y));
                y += 6;
            }

            var rows = new List<DiskStat>(2);
            if (s.Disks is { Length: > 0 } dl) rows.AddRange(dl);
            if (rows.Count == 0)
                rows.Add(new DiskStat
                {
                    Name = s.DriveName, ActivePercent = s.DiskUsagePercent,
                    ReadSpeed = s.DiskReadSpeed, WriteSpeed = s.DiskWriteSpeed,
                    UsedGB = s.DriveUsedGB, TotalGB = s.DriveTotalGB,
                });

            int maxRows = (card.Bottom - y) >= 44 ? 2 : 1;
            for (int idx = 0; idx < Math.Min(maxRows, rows.Count); idx++)
            {
                var d = rows[idx];
                double cy = y + 8;
                double bl = Math.Round(cy + 4.5);
                double rightEdge = card.Right - padX;

                // 右侧：容量配额
                double leftMax = rightEdge;
                if (d.TotalGB > 0.1)
                {
                    var capFt = RenderKit.Text(CompactDriveCap(d), 9.5, pal.TextTertiary, false, ppd);
                    leftMax = rightEdge - capFt.WidthIncludingTrailingWhitespace - 6;
                    RenderKit.Baseline(dc, capFt, rightEdge - capFt.WidthIncludingTrailingWhitespace, bl);
                }

                // 左侧：盘符微胶囊 + 活动% + 读写速度 + SSD 温度
                string letter = d.Name.Length > 0 ? $"{d.Name[..1]}:" : "D:";
                double x = x0 + DrawMiniPill(dc, x0, cy, letter, DiskTint(pal), ppd, bgOpacity: 0.18, fontSize: 9.5) + 6;

                var dPct = RenderKit.Text($"{Math.Round(d.ActivePercent)}%", 11.5,
                    RenderKit.LevelColor(d.ActivePercent, pal.Text, pal), true, ppd);
                RenderKit.Baseline(dc, dPct, x, bl);
                x += dPct.WidthIncludingTrailingWhitespace + 7;

                if (idx == 0 && th?.SsdTemp is { } st && x + 28 <= leftMax)
                {
                    x += DrawMiniPill(dc, x, cy, $"{Math.Round(st)}°", TempColor(st, pal), ppd, fontSize: 9) + 6;
                }

                if (leftMax - x >= 44)
                {
                    string rwText = $"读 {MonitorSnapshot.FormatSpeed(d.ReadSpeed)}  写 {MonitorSnapshot.FormatSpeed(d.WriteSpeed)}";
                    var rwFt = RenderKit.Trimmed(rwText, 9.5, pal.TextDim, leftMax - x, false, ppd);
                    RenderKit.Baseline(dc, rwFt, x, bl);
                }

                y += 18;
                if (idx == 0 && d.TotalGB > 0.1 && card.Bottom - y >= 6)
                {
                    GradientBar(dc, RenderKit.SafeRect(x0, y, iw, 4), d.UsedGB / d.TotalGB, MemTint(pal), DiskTint(pal), pal);
                    y += 7;
                }
            }
        }
    }

    /// <summary>左栏卡片 3：下行/上行双曲线 + 功耗 / 延迟 / 开机时长 / 矢量电池。</summary>
    private void DrawNetPowerCard(DrawingContext dc, Palette pal, MonitorSnapshot? s, ThermalSnapshot? th, Rect card, double ppd)
    {
        const double padX = 11;
        double x0 = card.X + padX;
        double iw = Math.Max(60, card.Width - padX * 2);
        double y = card.Y + 8;

        bool hasNet = Want("net") && s is not null;
        bool hasPower = Want("power");

        // 1. 上下行双曲线（左右等分两列，固定曲线起点零抖动且箭头紧贴数值；整区可点击进入流量统计子视图）
        if (hasNet && s is not null)
        {
            double colW = (iw - 12) / 2;
            double rowH = hasPower ? Math.Min(30, Math.Max(22, card.Height * 0.48)) : Math.Max(26, card.Height - 16);
            _netSpeedEntryRect = RenderKit.SafeRect(x0 - 4, y - 3, iw + 8, rowH + 2);
            if (_hoverNetSpeedEntry)
            {
                double hRad = pal.SquareCorners ? 3 : 6;
                dc.DrawRoundedRectangle(RenderKit.Faint(pal.Accent, pal.IsDark ? 0.11 : 0.08),
                    RenderKit.PenOf(pal.Accent, 0.8, 0.48), _netSpeedEntryRect, hRad, hRad);
            }
            double bl = Math.Round(y + 11.5);
            Color dnCol = DownTint(pal);
            Color upCol = UpTint(pal);
            const double speedReserve = 56;

            // 左：下行
            var di = RenderKit.Text("↓", 11.5, dnCol, true, ppd);
            RenderKit.Baseline(dc, di, x0, bl);
            var dr = RenderKit.Text(MonitorSnapshot.FormatSpeedFixed(s.DownloadSpeed).TrimStart(), 11.5, pal.Text, true, ppd);
            RenderKit.Baseline(dc, dr, x0 + 11, bl);
            double sx1 = x0 + Math.Max(speedReserve, 11 + dr.WidthIncludingTrailingWhitespace + 6);
            double sw1 = x0 + colW - sx1;
            if (sw1 >= 24)
            {
                var downArea = RenderKit.SafeRect(sx1, y + 1, sw1, rowH - 5);
                if (!ReferenceEquals(s, _downSparkSnap) || downArea != _downSparkRect)
                {
                    _downSparkSnap = s;
                    _downSparkRect = downArea;
                    _downSparkGeos = RenderKit.BuildSparkGeometries(downArea, DownHistory, 36);
                }
                RenderKit.DrawSparkCached(dc, _downSparkGeos, dnCol);
            }

            // 中间极淡竖分隔
            dc.DrawLine(RenderKit.PenOf(pal.Track, 0.8, 0.45),
                new Point(x0 + colW + 6, y + 2), new Point(x0 + colW + 6, y + rowH - 5));

            // 右：上行
            double x2 = x0 + colW + 12;
            var ui = RenderKit.Text("↑", 11.5, upCol, true, ppd);
            RenderKit.Baseline(dc, ui, x2, bl);
            var ur = RenderKit.Text(MonitorSnapshot.FormatSpeedFixed(s.UploadSpeed).TrimStart(), 11.5, pal.Text, true, ppd);
            RenderKit.Baseline(dc, ur, x2 + 11, bl);
            double sx2 = x2 + Math.Max(speedReserve, 11 + ur.WidthIncludingTrailingWhitespace + 6);
            double sw2 = card.Right - padX - sx2;
            if (sw2 >= 24)
            {
                var upArea = RenderKit.SafeRect(sx2, y + 1, sw2, rowH - 5);
                if (!ReferenceEquals(s, _upSparkSnap) || upArea != _upSparkRect)
                {
                    _upSparkSnap = s;
                    _upSparkRect = upArea;
                    _upSparkGeos = RenderKit.BuildSparkGeometries(upArea, UpHistory, 36);
                }
                RenderKit.DrawSparkCached(dc, _upSparkGeos, upCol);
            }

            y += rowH + 2;
        }

        // 2. 底部状态条：功耗 + Ping + 风扇/开机 ｜ 右侧精致矢量电池
        if (hasPower && card.Bottom - y >= 18)
        {
            if (hasNet)
            {
                dc.DrawLine(RenderKit.PenOf(pal.Track, 0.8, 0.55),
                    new Point(x0, y), new Point(card.Right - padX, y));
                y += 4;
            }

            double rowH = Math.Max(16, card.Bottom - y - 5);
            double cy = y + rowH / 2;
            double bl = Math.Round(cy + 4);
            double rightLimit = card.Right - padX;
            Color pwrCol = PowerTint(pal);

            // 先画右侧矢量电池并锁定右边界，防止左侧文字撞上电池
            var batDev = BatteryDevice();
            double? batPct = batDev?.Percent ?? s?.BatteryPercent;
            bool batCharging = (batDev?.Charging ?? false) || (batDev?.PluggedIn ?? false) || (s?.BatteryCharging ?? false);
            if (batPct is { } bpVal)
            {
                int pctInt = (int)Math.Round(Math.Clamp(bpVal, 0, 100));
                Color bc = batCharging ? DownTint(pal)
                         : pctInt <= 20 ? pal.Up
                         : pctInt <= 40 ? pal.Warning
                         : CpuTint(pal);
                var pctTxt = RenderKit.Text($"{pctInt}%", 11, pal.Text, true, ppd);
                double txtX = rightLimit - pctTxt.WidthIncludingTrailingWhitespace;
                RenderKit.Baseline(dc, pctTxt, txtX, bl);

                double iconW = 20, iconH = 10;
                double iconX = txtX - 5 - iconW - 2.5;
                double iconY = cy - iconH / 2;
                dc.DrawRoundedRectangle(null, RenderKit.PenOf(bc, 1.25, 0.92),
                    RenderKit.SafeRect(iconX, iconY, iconW, iconH), 2.5, 2.5);
                dc.DrawRoundedRectangle(RenderKit.BrushOf(bc), null,
                    RenderKit.SafeRect(iconX + iconW + 1, iconY + 2.8, 1.8, 4.4), 0.7, 0.7);
                double fillW = Math.Max(2, (iconW - 4) * (pctInt / 100.0));
                dc.DrawRoundedRectangle(RenderKit.BrushOf(bc), null,
                    RenderKit.SafeRect(iconX + 2, iconY + 2, fillW, iconH - 4), 1.2, 1.2);

                double nextLimit = iconX - 6;
                if (batCharging)
                {
                    var bBolt = RenderKit.Text("⚡", 8.5, pwrCol, true, ppd);
                    dc.DrawText(bBolt, new Point(iconX - bBolt.Width - 2, iconY - 1));
                    nextLimit = iconX - bBolt.Width - 7;
                }
                rightLimit = nextLimit;
            }

            // 左侧状态项（按优先级依次放：功耗 → Ping → 风扇/主板 → 已开机，空间不足自动停止绝不重叠）
            double x = x0;
            var bolt = RenderKit.Text("⚡", 10.5, pwrCol, ppd: ppd);
            RenderKit.Baseline(dc, bolt, x, bl);
            x += 13;

            string power = th?.CpuPower is { } p && p > 0.01 ? $"{p:F1}W"
                : th?.PlatformPower is { } pp && pp > 0.01 ? $"{pp:F1}W"
                : th?.GpuPower is { } gp && gp > 0.01 ? $"{gp:F1}W" : "—";
            var pw = RenderKit.Text(power, 10.5, pal.Text, true, ppd);
            RenderKit.Baseline(dc, pw, x, bl);
            x += pw.WidthIncludingTrailingWhitespace + 8;

            if (s is not null && s.PingMs >= 0 && x + 44 <= rightLimit)
            {
                var pc = s.PingMs <= 50 ? DownTint(pal) : s.PingMs <= 120 ? pal.Warning : pal.Up;
                x += DrawMiniPill(dc, x, cy, $"{s.PingMs}ms", pc, ppd, bgOpacity: 0.14, fontSize: 9) + 7;
            }

            string? extra = (th?.CpuFanRpm ?? th?.GpuFanRpm) is { } f && f > 0.01
                ? $"{Math.Round(f)} rpm"
                : th?.MotherboardTemp is { } mb ? $"主板 {Math.Round(mb)}°" : null;
            if (extra is not null && rightLimit - x >= 48)
            {
                var exFt = RenderKit.Trimmed(extra, 9.5, pal.TextDim, rightLimit - x, false, ppd);
                RenderKit.Baseline(dc, exFt, x, bl);
                x += exFt.WidthIncludingTrailingWhitespace + 7;
            }

            if (s is not null && s.UptimeHours > 0 && rightLimit - x >= 50)
            {
                var upFt = RenderKit.Trimmed($"运行 {MonitorSnapshot.FormatUptime(s.UptimeHours)}", 9.5, pal.TextTertiary, rightLimit - x, false, ppd);
                RenderKit.Baseline(dc, upFt, x, bl);
            }
        }
    }

    /// <summary>右栏整高卡片：进程榜（CPU/内存胶囊开关 + 真实图标 + 迷你占比条 + 任务管理器 + 底部今日/会话流量盒）。</summary>
    private void DrawTopProcessesCard(DrawingContext dc, Palette pal, MonitorSnapshot? s, Rect card, double ppd)
    {
        _procCardRect = card;
        const double padX = 10;
        double x0 = card.X + padX;
        double iw = Math.Max(80, card.Width - padX * 2);
        double y = card.Y + 8;

        // 1. 卡片顶栏：标题 + CPU|内存 分段胶囊开关
        double headCy = y + 10;
        dc.DrawRoundedRectangle(RenderKit.BrushOf(pal.Accent), null,
            RenderKit.SafeRect(x0, headCy - 5.5, 3, 11), 1.5, 1.5);
        var titleFt = RenderKit.Text("进程榜", 11, pal.Text, true, ppd);
        dc.DrawText(titleFt, new Point(x0 + 7, headCy - titleFt.Height / 2));

        const double segW = 70, segH = 20;
        _sortToggleRect = RenderKit.SafeRect(card.Right - padX - segW, y, segW, segH);

        dc.DrawRoundedRectangle(
            RenderKit.Faint(pal.Track, _hoverSort ? 1.0 : 0.85), null, _sortToggleRect, 10, 10);
        double halfW = segW / 2;
        var selRect = RenderKit.SafeRect(_sortToggleRect.X + (TopSort == "cpu" ? 1.5 : halfW), y + 1.5, halfW - 1.5, segH - 3);
        dc.DrawRoundedRectangle(RenderKit.BrushOf(pal.Accent), null, selRect, 8.5, 8.5);
        Color activeTxt = (pal.Accent.R * 299 + pal.Accent.G * 587 + pal.Accent.B * 114) / 1000 > 155
            ? Color.FromRgb(0x14, 0x18, 0x20) : Colors.White;
        var cpuT = RenderKit.Text("CPU", 9, TopSort == "cpu" ? activeTxt : pal.TextDim, true, ppd);
        var memT = RenderKit.Text("内存", 9, TopSort == "mem" ? activeTxt : pal.TextDim, true, ppd);
        dc.DrawText(cpuT, new Point(_sortToggleRect.X + halfW / 2 - cpuT.Width / 2, y + (segH - cpuT.Height) / 2 - 0.3));
        dc.DrawText(memT, new Point(_sortToggleRect.X + halfW + halfW / 2 - memT.Width / 2, y + (segH - memT.Height) / 2 - 0.3));
        y += segH + 5;

        // 1.5 紧凑二级子视图快捷入口条：「月历与倒计时」 + 「宠物」（四语言均不重叠）
        const double quickH = 19, quickGap = 5;
        double quickRad = pal.SquareCorners ? 3 : 9;
        double petPillW = Math.Clamp(Math.Floor(iw * 0.40), 56, 86);
        double calPillW = Math.Max(48, iw - quickGap - petPillW);
        _calendarEntryRect = RenderKit.SafeRect(x0, y, calPillW, quickH);
        _petEntryRect = RenderKit.SafeRect(x0 + calPillW + quickGap, y, petPillW, quickH);

        string calTxt = Countdown.IsActive
            ? $"⏱ {Countdown.FormattedRemaining}"
            : (Countdown.IsFinished ? I18n.T("计时结束") : I18n.T("月历与倒计时"));
        bool activeCd = Countdown.State != CountdownState.Idle;
        Color calColor = Countdown.IsFinished ? pal.Warning : (activeCd || _hoverCalendarEntry ? pal.Accent : pal.TextDim);
        var calFt = RenderKit.Trimmed(calTxt, 8.8, calColor, Math.Max(28, _calendarEntryRect.Width - 10), activeCd || _hoverCalendarEntry, ppd);
        dc.DrawRoundedRectangle(
            RenderKit.Faint(activeCd || _hoverCalendarEntry ? pal.Accent : pal.Track,
                activeCd ? (pal.IsDark ? 0.20 : 0.14) : (_hoverCalendarEntry ? 0.16 : 0.50)),
            activeCd || _hoverCalendarEntry ? RenderKit.PenOf(calColor, 0.75, 0.55) : null,
            _calendarEntryRect, quickRad, quickRad);
        dc.DrawText(calFt, new Point(_calendarEntryRect.X + (_calendarEntryRect.Width - calFt.WidthIncludingTrailingWhitespace) / 2,
            _calendarEntryRect.Y + (_calendarEntryRect.Height - calFt.Height) / 2 - 0.2));

        int petLv = Math.Max(1, PetState.Level);
        string petTxt = $"{I18n.T("宠物")} · Lv.{petLv}";
        Color petCol = _hoverPetEntry ? pal.Accent : pal.TextDim;
        var petFt = RenderKit.Trimmed(petTxt, 8.8, petCol, Math.Max(28, _petEntryRect.Width - 10), _hoverPetEntry, ppd);
        dc.DrawRoundedRectangle(
            RenderKit.Faint(_hoverPetEntry ? pal.Accent : pal.Track, _hoverPetEntry ? 0.16 : 0.50),
            _hoverPetEntry ? RenderKit.PenOf(pal.Accent, 0.75, 0.55) : null,
            _petEntryRect, quickRad, quickRad);
        dc.DrawText(petFt, new Point(_petEntryRect.X + (_petEntryRect.Width - petFt.WidthIncludingTrailingWhitespace) / 2,
            _petEntryRect.Y + (_petEntryRect.Height - petFt.Height) / 2 - 0.2));
        y += quickH + 5;

        // 2. 元信息行：进程/线程数（自动截断不重叠） + 一键任务管理器
        _taskMgrRect = Rect.Empty;
        if (s is not null && s.ProcessCount > 0)
        {
            var tmLabel = RenderKit.Text("任务管理器 ›", 9, pal.Accent, true, ppd);
            double tmW = tmLabel.WidthIncludingTrailingWhitespace + 8;
            double tmX = card.Right - padX - tmW + 4;
            _taskMgrRect = RenderKit.SafeRect(tmX, y - 1, tmW, 15);
            if (_hoverTaskMgr)
                dc.DrawRoundedRectangle(RenderKit.Faint(pal.Accent, 0.16), null, _taskMgrRect, 5, 5);
            dc.DrawText(tmLabel, new Point(tmX + 4, y + (13 - tmLabel.Height) / 2));

            double cntMaxW = Math.Max(30, tmX - x0 - 4);
            var counts = RenderKit.Trimmed($"{s.ProcessCount}进程 · {s.ThreadCount}线程", 9, pal.TextTertiary, cntMaxW, false, ppd);
            dc.DrawText(counts, new Point(x0, y + (13 - counts.Height) / 2));
            y += 17;
        }

        dc.DrawLine(RenderKit.PenOf(pal.Track, 0.8, 0.55), new Point(x0, y), new Point(card.Right - padX, y));
        y += 6;

        // 3. 底部流量统计盒先留出固定高度，中间空间全部给进程列表（最多 6 条）
        double footBoxH = s is not null ? 38 : 0;
        double listBottom = card.Bottom - (footBoxH > 0 ? footBoxH + 10 : 8);

        _procRowRects.Clear();
        var rawTops = TopSort == "mem" ? s?.TopProcessesByMem : s?.TopProcesses;
        var tops = _procFreezer.Apply(rawTops, frozen: _hoverProcCard || _hoverProcIdx >= 0, sortKey: TopSort);
        if (tops is null || tops.Length == 0)
        {
            var wait = RenderKit.Text("采样中…", 10, pal.TextTertiary, ppd: ppd);
            dc.DrawText(wait, new Point(x0, y + 8));
        }
        else
        {
            int maxShow = Math.Clamp((int)Math.Floor((listBottom - y) / 27.0), 3, 7);
            int count = Math.Min(maxShow, tops.Length);
            double rowStep = count > 0 ? Math.Min(34, (listBottom - y) / count) : 28;

            // 归一化分母（内存按总内存或榜首 1.15 倍，CPU 按 100%）
            double memRef = s is not null && s.MemoryTotalGB > 0.5
                ? s.MemoryTotalGB * 1024.0 * 0.35
                : Math.Max(512.0, tops[0].MemoryMB * 1.15);

            for (int i = 0; i < count; i++)
            {
                var p = tops[i];
                var rowRect = RenderKit.SafeRect(x0 - 4, y, iw + 8, Math.Max(22, rowStep - 2));
                _procRowRects.Add(rowRect);

                if (i == _hoverProcIdx)
                    dc.DrawRoundedRectangle(RenderKit.Faint(pal.Text, pal.IsDark ? 0.06 : 0.05), null, rowRect, 6, 6);

                double iconY = y + 3;
                var icon = RenderKit.AppIcon(p.ExePath);
                if (icon is not null)
                {
                    dc.DrawImage(icon, RenderKit.SafeRect(x0, iconY, 14, 14));
                }
                else
                {
                    Color badgeCol = TopSort == "mem" ? MemTint(pal) : CpuTint(pal);
                    dc.DrawRoundedRectangle(RenderKit.Faint(badgeCol, 0.22), null,
                        RenderKit.SafeRect(x0, iconY, 14, 14), 4, 4);
                    var ini = RenderKit.Text(p.Name.Length > 0 ? p.Name[..1].ToUpperInvariant() : "?", 8.5, badgeCol, true, ppd);
                    dc.DrawText(ini, new Point(x0 + 7 - ini.Width / 2, iconY + 7 - ini.Height / 2));
                }

                string mainText;
                Color mainColor;
                double barFrac;
                Color barColor;
                if (TopSort == "mem")
                {
                    mainText = p.MemoryMB >= 1024 ? $"{p.MemoryMB / 1024:F1}G" : $"{p.MemoryMB:F0}M";
                    mainColor = pal.Text;
                    barFrac = Math.Clamp(p.MemoryMB / Math.Max(1, memRef), 0.04, 1.0);
                    barColor = MemTint(pal);
                }
                else
                {
                    mainText = $"{p.CpuPercent:F1}%";
                    mainColor = RenderKit.LevelColor(p.CpuPercent, pal.Text, pal);
                    barFrac = Math.Clamp(p.CpuPercent / 100.0, 0.02, 1.0);
                    barColor = RenderKit.LevelColor(p.CpuPercent, CpuTint(pal), pal);
                }

                var mainFt = RenderKit.Text(mainText, 10.5, mainColor, true, ppd);
                double mainX = card.Right - padX - mainFt.WidthIncludingTrailingWhitespace;
                dc.DrawText(mainFt, new Point(mainX, iconY + (14 - mainFt.Height) / 2));

                double nameMaxW = Math.Max(28, mainX - (x0 + 19) - 6);
                var nameFt = RenderKit.Trimmed(p.Name, 10.5, pal.Text, nameMaxW, false, ppd);
                dc.DrawText(nameFt, new Point(x0 + 19, iconY + (14 - nameFt.Height) / 2));

                // 迷你占比条（紧贴进程名下方，一眼分辨负载权重）
                double barY = iconY + 16.5;
                double barTotalW = Math.Max(24, card.Right - padX - (x0 + 19));
                dc.DrawRoundedRectangle(RenderKit.Faint(pal.Track, 0.6), null,
                    RenderKit.SafeRect(x0 + 19, barY, barTotalW, 2.4), 1.2, 1.2);
                dc.DrawRoundedRectangle(RenderKit.Faint(barColor, 0.85), null,
                    RenderKit.SafeRect(x0 + 19, barY, Math.Max(3, barTotalW * barFrac), 2.4), 1.2, 1.2);

                y += rowStep;
            }
        }

        // 4. 底部内嵌流量盒（今日累计 + 本次会话 + 可悬停点击「统计 ›」胶囊热区）
        if (s is not null)
        {
            var footBox = RenderKit.SafeRect(x0 - 2, card.Bottom - footBoxH - 6, iw + 4, footBoxH);
            _trafficBoxRect = footBox;
            double footRad = pal.SquareCorners ? 3 : 7;
            var footBg = _hoverTrafficBox
                ? RenderKit.Faint(pal.Accent, pal.IsDark ? 0.16 : 0.11)
                : RenderKit.Faint(pal.Surface, pal.IsDark ? 0.58 : 0.72);
            var footPen = _hoverTrafficBox
                ? RenderKit.PenOf(pal.Accent, 0.9, 0.72)
                : RenderKit.PenOf(pal.Track, 0.7, 0.45);
            dc.DrawRoundedRectangle(footBg, footPen, footBox, footRad, footRad);

            var statFt = RenderKit.Text("统计 ›", 8.8, pal.Accent, true, ppd);
            double pillW = statFt.WidthIncludingTrailingWhitespace + 10;
            double pillH = 16;
            double pillX = footBox.Right - 6 - pillW;
            double pillY = footBox.Y + (footBox.Height - pillH) / 2;
            var pillRect = RenderKit.SafeRect(pillX, pillY, pillW, pillH);
            double pillRad = pal.SquareCorners ? 2.5 : 5;
            dc.DrawRoundedRectangle(
                RenderKit.Faint(pal.Accent, _hoverTrafficBox ? (pal.IsDark ? 0.30 : 0.22) : (pal.IsDark ? 0.16 : 0.12)),
                _hoverTrafficBox ? RenderKit.PenOf(pal.Accent, 0.75, 0.6) : null,
                pillRect, pillRad, pillRad);
            dc.DrawText(statFt, new Point(pillRect.X + (pillW - statFt.WidthIncludingTrailingWhitespace) / 2,
                pillRect.Y + (pillH - statFt.Height) / 2 - 0.3));

            double fx = footBox.X + 7;
            double fw = Math.Max(36, pillX - fx - 5);
            double fy1 = footBox.Y + 5;
            double fy2 = footBox.Y + 21;

            DrawTrafficLine(dc, pal, "今日", s.TodayDownload, s.TodayUpload, fx, fy1, fw, strong: true, ppd);
            DrawTrafficLine(dc, pal, "会话", s.SessionDownload, s.SessionUpload, fx, fy2, fw, strong: false, ppd);
        }
    }

    // ==================== 二级下钻：网络流量统计子视图 ====================

    private void DrawTrafficDetailView(DrawingContext dc, Palette pal, MonitorSnapshot? s, double W, double H, double ppd)
    {
        var ts = s?.TrafficStats ?? TrafficStatsSnapshot.Empty;
        double radBtn = pal.SquareCorners ? 3 : 7;
        double radPill = pal.SquareCorners ? 2.5 : 8;
        Color activeTxt = (pal.Accent.R * 299 + pal.Accent.G * 587 + pal.Accent.B * 114) / 1000 > 155
            ? Color.FromRgb(0x14, 0x18, 0x20) : Colors.White;

        // 1. 顶栏：左「← 返回监控」 ｜ 中「网络流量统计」+ 实时速率微胶囊 ｜ 右「今日|7日|30日」+ 防误触「重置」
        const double topH = 24;
        double topY = 1;

        var backFt = RenderKit.Text("← 返回监控", 9.5, _hoverDetailBtn == "back" ? pal.Text : pal.TextDim, _hoverDetailBtn == "back", ppd);
        double backW = Math.Clamp(backFt.WidthIncludingTrailingWhitespace + 14, 62, 108);
        _backBtnRect = DrawDetailPillButton(dc, pal, "← 返回监控", 0, topY, backW, 22, false, _hoverDetailBtn == "back", pal.Accent, radBtn, ppd);

        // 右侧从右往左排，绝不越界或与标题碰撞
        double rx = W;
        bool confirmReset = DateTime.UtcNow < _resetConfirmUntilUtc;
        string resetLabel = confirmReset ? "确认清零?" : "重置";
        var resetFt = RenderKit.Text(resetLabel, 9.2, confirmReset ? pal.Up : pal.TextDim, confirmReset, ppd);
        double resetW = Math.Max(confirmReset ? 62 : 36, resetFt.WidthIncludingTrailingWhitespace + 12);
        rx -= resetW;
        _resetBtnRect = RenderKit.SafeRect(rx, topY, resetW, 22);
        {
            var rBg = confirmReset
                ? RenderKit.Faint(pal.Up, pal.IsDark ? 0.24 : 0.16)
                : (_hoverDetailBtn == "reset" ? RenderKit.Faint(pal.Warning, pal.IsDark ? 0.18 : 0.12) : RenderKit.Faint(pal.SurfaceAlt, 0.90));
            var rPen = confirmReset
                ? RenderKit.PenOf(pal.Up, 0.95, 0.85)
                : (_hoverDetailBtn == "reset" ? RenderKit.PenOf(pal.Warning, 0.85, 0.65) : RenderKit.PenOf(pal.Track, 0.8, 0.6));
            dc.DrawRoundedRectangle(rBg, rPen, _resetBtnRect, radBtn, radBtn);
            var rTxt = RenderKit.Text(resetLabel, 9.2,
                confirmReset ? pal.Up : (_hoverDetailBtn == "reset" ? pal.Warning : pal.TextDim), confirmReset, ppd);
            dc.DrawText(rTxt, new Point(_resetBtnRect.X + (_resetBtnRect.Width - rTxt.WidthIncludingTrailingWhitespace) / 2,
                _resetBtnRect.Y + (_resetBtnRect.Height - rTxt.Height) / 2 - 0.2));
        }
        rx -= 5;

        // 今日 | 7日 | 30日 三段胶囊
        string[] rangeLabels = { "今日", "7日", "30日" };
        double[] segWs = new double[3];
        double totalSegW = 3;
        for (int i = 0; i < 3; i++)
        {
            var lt = RenderKit.Text(rangeLabels[i], 9.2, pal.Text, true, ppd);
            segWs[i] = Math.Max(31, Math.Ceiling(lt.WidthIncludingTrailingWhitespace + 10));
            totalSegW += segWs[i];
        }
        rx -= totalSegW;
        var segTrack = RenderKit.SafeRect(rx, topY, totalSegW, 22);
        dc.DrawRoundedRectangle(RenderKit.Faint(pal.Track, pal.IsDark ? 0.85 : 0.92), null, segTrack, radBtn, radBtn);
        double sx = segTrack.X + 1.5;
        for (int i = 0; i < 3; i++)
        {
            var itemRect = RenderKit.SafeRect(sx, topY + 1.5, segWs[i], 19);
            _rangeBtnRects[i] = itemRect;
            bool active = _trafficRange == i;
            bool hover = _hoverDetailBtn == $"range{i}";
            if (active)
                dc.DrawRoundedRectangle(RenderKit.BrushOf(pal.Accent), null, itemRect, Math.Max(2, radBtn - 1.5), Math.Max(2, radBtn - 1.5));
            else if (hover)
                dc.DrawRoundedRectangle(RenderKit.Faint(pal.Text, pal.IsDark ? 0.10 : 0.07), null, itemRect, Math.Max(2, radBtn - 1.5), Math.Max(2, radBtn - 1.5));
            var lt = RenderKit.Text(rangeLabels[i], 9.2, active ? activeTxt : (hover ? pal.Text : pal.TextDim), active, ppd);
            dc.DrawText(lt, new Point(itemRect.X + (itemRect.Width - lt.WidthIncludingTrailingWhitespace) / 2,
                itemRect.Y + (itemRect.Height - lt.Height) / 2 - 0.2));
            sx += segWs[i];
        }

        // 中部标题 + 实时速率微胶囊（仅在有足够空间时绘制，确保零碰撞）
        double centerLeft = _backBtnRect.Right + 8;
        double centerRight = rx - 6;
        if (centerRight > centerLeft + 24)
        {
            double maxTitleW = centerRight - centerLeft;
            var titleFt = RenderKit.Trimmed("网络流量统计", 11, pal.Text, maxTitleW, true, ppd);
            dc.DrawText(titleFt, new Point(centerLeft, topY + (22 - titleFt.Height) / 2));

            double pillStart = centerLeft + titleFt.WidthIncludingTrailingWhitespace + 6;
            double pillAvail = centerRight - pillStart;
            if (s is not null && pillAvail >= 76)
            {
                string dnS = $"↓{MonitorSnapshot.FormatSpeedFixed(s.DownloadSpeed).Trim()}";
                string upS = $"↑{MonitorSnapshot.FormatSpeedFixed(s.UploadSpeed).Trim()}";
                var dnFt = RenderKit.Text(dnS, 8.6, DownTint(pal), true, ppd);
                var upFt = RenderKit.Text(upS, 8.6, UpTint(pal), true, ppd);
                double liveW = dnFt.WidthIncludingTrailingWhitespace + 5 + upFt.WidthIncludingTrailingWhitespace + 12;
                if (liveW <= pillAvail)
                {
                    var liveRect = RenderKit.SafeRect(pillStart, topY + 2.5, liveW, 17);
                    dc.DrawRoundedRectangle(RenderKit.Faint(pal.SurfaceAlt, 0.90), RenderKit.PenOf(pal.Track, 0.7, 0.55), liveRect, radPill, radPill);
                    double tx = liveRect.X + 6;
                    dc.DrawText(dnFt, new Point(tx, liveRect.Y + (17 - dnFt.Height) / 2 - 0.2));
                    dc.DrawText(upFt, new Point(tx + dnFt.WidthIncludingTrailingWhitespace + 5, liveRect.Y + (17 - upFt.Height) / 2 - 0.2));
                }
            }
        }

        // 2. 双栏 Bento 主体：左栏（上汇总趋势卡 + 下网卡分项卡） ｜ 右栏（整高应用流量榜卡）
        const double colGap = 8, cardGap = 7;
        double bodyY = topY + topH + 5;
        double bodyH = Math.Max(120, H - bodyY - 2);
        double leftW = Math.Floor(W * 0.565);
        double rightX = leftW + colGap;
        double rightW = Math.Max(120, W - rightX);

        double topCardH = Math.Floor((bodyH - cardGap) * 0.59);
        double botCardH = Math.Max(74, bodyH - cardGap - topCardH);

        var summaryCard = RenderKit.SafeRect(0, bodyY, leftW, topCardH);
        var adapterCard = RenderKit.SafeRect(0, bodyY + topCardH + cardGap, leftW, botCardH);
        var appCard = RenderKit.SafeRect(rightX, bodyY, rightW, bodyH);

        DrawCard(dc, summaryCard, pal);
        DrawCard(dc, adapterCard, pal);
        DrawCard(dc, appCard, pal);

        DrawTrafficSummaryCard(dc, pal, s, ts, summaryCard, ppd);
        DrawTrafficAdaptersCard(dc, pal, ts, adapterCard, ppd);
        DrawTrafficAppsCard(dc, pal, s, ts, appCard, activeTxt, ppd);
    }

    private void DrawTrafficSummaryCard(DrawingContext dc, Palette pal, MonitorSnapshot? s, TrafficStatsSnapshot ts, Rect card, double ppd)
    {
        const double padX = 11;
        double x0 = card.X + padX;
        double iw = Math.Max(60, card.Width - padX * 2);
        double y = card.Y + 8;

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
        DailyTrafficPoint[]? dailyWindow = _trafficRange == 0 ? null : SelectDailyWindow(ts.DailyHistory, daysCount);

        // 1. 卡片标题行 + 悬停某日柱子时右上角精确读数
        double cy = y + 7;
        dc.DrawRoundedRectangle(RenderKit.BrushOf(pal.Accent), null, RenderKit.SafeRect(x0, cy - 5, 3, 10), 1.5, 1.5);
        var titleFt = RenderKit.Text(periodTitle, 10, pal.TextDim, true, ppd);
        dc.DrawText(titleFt, new Point(x0 + 7, cy - titleFt.Height / 2));

        if (dailyWindow is not null && _hoverDayIdx >= 0 && _hoverDayIdx < dailyWindow.Length)
        {
            var dp = dailyWindow[_hoverDayIdx];
            string dateStr = dp.Date ?? "";
            string shortDate = dateStr.Length >= 10 ? dateStr[5..10] : dateStr;
            var dDate = RenderKit.Text(shortDate, 8.6, pal.TextDim, true, ppd);
            var dDn = RenderKit.Text($"↓{MonitorSnapshot.FormatBytes(dp.DownBytes)}", 8.6, DownTint(pal), true, ppd);
            var dUp = RenderKit.Text($"↑{MonitorSnapshot.FormatBytes(dp.UpBytes)}", 8.6, UpTint(pal), true, ppd);
            double tipW = dDate.WidthIncludingTrailingWhitespace + dDn.WidthIncludingTrailingWhitespace + dUp.WidthIncludingTrailingWhitespace + 18;
            double maxTipW = Math.Max(40, card.Right - padX - (x0 + 7 + titleFt.WidthIncludingTrailingWhitespace + 6));
            if (tipW <= maxTipW)
            {
                var tipRect = RenderKit.SafeRect(card.Right - padX - tipW, y - 1, tipW, 16);
                double tRad = pal.SquareCorners ? 2.5 : 5;
                dc.DrawRoundedRectangle(RenderKit.Faint(pal.Surface, pal.IsDark ? 0.85 : 0.94),
                    RenderKit.PenOf(pal.Accent, 0.75, 0.55), tipRect, tRad, tRad);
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
            var totFt = RenderKit.Text(MonitorSnapshot.FormatBytes(curDown + curUp), 9.2, pal.TextTertiary, true, ppd);
            dc.DrawText(totFt, new Point(card.Right - padX - totFt.WidthIncludingTrailingWhitespace, cy - totFt.Height / 2));
        }
        y += 17;

        // 2. 大字累计上下行读数
        double bl = Math.Round(y + 16);
        Color dnCol = DownTint(pal);
        Color upCol = UpTint(pal);
        var dArrow = RenderKit.Text("↓", 13, dnCol, true, ppd);
        var dVal = RenderKit.Text(MonitorSnapshot.FormatBytes(curDown), 15.5, pal.Text, true, ppd);
        RenderKit.Baseline(dc, dArrow, x0, bl);
        RenderKit.Baseline(dc, dVal, x0 + dArrow.WidthIncludingTrailingWhitespace + 2, bl);

        double upStart = Math.Max(x0 + iw * 0.48, x0 + dArrow.WidthIncludingTrailingWhitespace + dVal.WidthIncludingTrailingWhitespace + 14);
        if (upStart + 44 < card.Right - padX)
        {
            var uArrow = RenderKit.Text("↑", 13, upCol, true, ppd);
            var uVal = RenderKit.Trimmed(MonitorSnapshot.FormatBytes(curUp), 15.5, pal.Text,
                Math.Max(30, card.Right - padX - upStart - uArrow.WidthIncludingTrailingWhitespace - 2), true, ppd);
            RenderKit.Baseline(dc, uArrow, upStart, bl);
            RenderKit.Baseline(dc, uVal, upStart + uArrow.WidthIncludingTrailingWhitespace + 2, bl);
        }
        y += 22;

        // 3. 副行：本次会话 + 今日峰值（两段分排，互不重叠）
        double rightEdge = card.Right - padX;
        var peakLbl = RenderKit.Text("今日峰值", 8.6, pal.TextTertiary, false, ppd);
        var peakVal = RenderKit.Text($"↓{MonitorSnapshot.FormatSpeedFixed(ts.PeakDownSpeed).Trim()} ↑{MonitorSnapshot.FormatSpeedFixed(ts.PeakUpSpeed).Trim()}", 8.6, pal.TextDim, false, ppd);
        double peakTotalW = peakLbl.WidthIncludingTrailingWhitespace + 3 + peakVal.WidthIncludingTrailingWhitespace;
        double peakX = rightEdge - peakTotalW;

        var sessLbl = RenderKit.Text("本次会话", 8.6, pal.TextTertiary, false, ppd);
        dc.DrawText(sessLbl, new Point(x0, y));
        double sessValX = x0 + sessLbl.WidthIncludingTrailingWhitespace + 3;
        double sessValMaxW = Math.Max(30, peakX - sessValX - 8);
        var sessVal = RenderKit.Trimmed($"↓{MonitorSnapshot.FormatBytes(sessDown)} ↑{MonitorSnapshot.FormatBytes(sessUp)}", 8.6, pal.TextDim, sessValMaxW, false, ppd);
        dc.DrawText(sessVal, new Point(sessValX, y));

        if (peakX >= sessValX + 34)
        {
            dc.DrawText(peakLbl, new Point(peakX, y));
            dc.DrawText(peakVal, new Point(peakX + peakLbl.WidthIncludingTrailingWhitespace + 3, y));
        }
        y += 15;

        dc.DrawLine(RenderKit.PenOf(pal.Track, 0.8, 0.5), new Point(x0, y), new Point(rightEdge, y));
        y += 5;

        // 4. 趋势图区：今日 = 实时双面积曲线 + 上下行占比条；7日/30日 = 双色日柱状图
        double chartH = Math.Max(28, card.Bottom - y - 7);
        var chartRect = RenderKit.SafeRect(x0, y, iw, chartH);
        _dayBarHitRects.Clear();

        if (_trafficRange == 0)
        {
            double ratioH = 14;
            double sparkH = Math.Max(18, chartRect.Height - ratioH - 6);
            double halfW = (chartRect.Width - 10) / 2;

            var downArea = RenderKit.SafeRect(chartRect.X, chartRect.Y + 1, halfW, sparkH);
            var downSparkRect = RenderKit.SafeRect(downArea.X + 2, downArea.Y + 14, Math.Max(4, downArea.Width - 4), Math.Max(6, downArea.Height - 16));
            if (!ReferenceEquals(s, _detailDownSparkSnap) || downSparkRect != _detailDownSparkRect)
            {
                _detailDownSparkSnap = s;
                _detailDownSparkRect = downSparkRect;
                _detailDownSparkGeos = RenderKit.BuildSparkGeometries(downSparkRect, DownHistory, 36);
            }
            dc.DrawRoundedRectangle(RenderKit.Faint(pal.Surface, pal.IsDark ? 0.36 : 0.55), null, downArea, pal.SquareCorners ? 2 : 5, pal.SquareCorners ? 2 : 5);
            RenderKit.DrawSparkCached(dc, _detailDownSparkGeos, dnCol);
            var dnTag = RenderKit.Text($"↓ {MonitorSnapshot.FormatSpeed(s?.DownloadSpeed ?? 0)}", 8.5, dnCol, true, ppd);
            dc.DrawText(dnTag, new Point(downArea.X + 4, downArea.Y + 2));

            double rightSparkX = chartRect.X + halfW + 10;
            var upArea = RenderKit.SafeRect(rightSparkX, chartRect.Y + 1, Math.Max(20, chartRect.Right - rightSparkX), sparkH);
            var upSparkRect = RenderKit.SafeRect(upArea.X + 2, upArea.Y + 14, Math.Max(4, upArea.Width - 4), Math.Max(6, upArea.Height - 16));
            if (!ReferenceEquals(s, _detailUpSparkSnap) || upSparkRect != _detailUpSparkRect)
            {
                _detailUpSparkSnap = s;
                _detailUpSparkRect = upSparkRect;
                _detailUpSparkGeos = RenderKit.BuildSparkGeometries(upSparkRect, UpHistory, 36);
            }
            dc.DrawRoundedRectangle(RenderKit.Faint(pal.Surface, pal.IsDark ? 0.36 : 0.55), null, upArea, pal.SquareCorners ? 2 : 5, pal.SquareCorners ? 2 : 5);
            RenderKit.DrawSparkCached(dc, _detailUpSparkGeos, upCol);
            var upTag = RenderKit.Text($"↑ {MonitorSnapshot.FormatSpeed(s?.UploadSpeed ?? 0)}", 8.5, upCol, true, ppd);
            dc.DrawText(upTag, new Point(upArea.X + 4, upArea.Y + 2));

            // 上下行占比条
            double barRowY = chartRect.Bottom - ratioH + 2;
            long sumToday = Math.Max(0L, curDown) + Math.Max(0L, curUp);
            double downFrac = sumToday > 0 ? Math.Clamp(curDown / (double)Math.Max(1L, sumToday), 0, 1) : 0;
            int dnPct = sumToday > 0 ? (int)Math.Round(downFrac * 100) : 0;
            int upPct = sumToday > 0 ? 100 - dnPct : 0;

            var dPctFt = RenderKit.Text($"↓{dnPct}%", 8.5, dnCol, true, ppd);
            var uPctFt = RenderKit.Text($"↑{upPct}%", 8.5, upCol, true, ppd);
            dc.DrawText(dPctFt, new Point(chartRect.X, barRowY));
            dc.DrawText(uPctFt, new Point(chartRect.Right - uPctFt.WidthIncludingTrailingWhitespace, barRowY));

            double barX = chartRect.X + dPctFt.WidthIncludingTrailingWhitespace + 6;
            double barW = Math.Max(20, chartRect.Right - uPctFt.WidthIncludingTrailingWhitespace - 6 - barX);
            double barY = barRowY + 4;
            double barRad = pal.SquareCorners ? 1.5 : 2.5;
            dc.DrawRoundedRectangle(RenderKit.Faint(pal.Track, 0.78), null, RenderKit.SafeRect(barX, barY, barW, 5), barRad, barRad);
            if (sumToday > 0)
            {
                double dw = barW * downFrac;
                double uw = barW - dw;
                if (dw >= 2)
                    dc.DrawRoundedRectangle(RenderKit.BrushOf(dnCol), null, RenderKit.SafeRect(barX, barY, dw, 5), barRad, barRad);
                if (uw >= 2)
                    dc.DrawRoundedRectangle(RenderKit.BrushOf(upCol), null, RenderKit.SafeRect(barX + dw + (dw >= 2 ? 1 : 0), barY, Math.Max(2, uw - (dw >= 2 ? 1 : 0)), 5), barRad, barRad);
            }
        }
        else if (dailyWindow is { Length: > 0 })
        {
            double axisH = 13;
            double plotH = Math.Max(18, chartRect.Height - axisH);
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
                var hitRect = RenderKit.SafeRect(slotX, chartRect.Y, slotW, chartRect.Height);
                _dayBarHitRects.Add(hitRect);

                bool hovered = i == _hoverDayIdx;
                if (hovered)
                {
                    dc.DrawRoundedRectangle(RenderKit.Faint(pal.Accent, pal.IsDark ? 0.14 : 0.10), null,
                        RenderKit.SafeRect(slotX + 0.5, chartRect.Y, Math.Max(2, slotW - 1), plotH + 1),
                        pal.SquareCorners ? 1.5 : 4, pal.SquareCorners ? 1.5 : 4);
                }

                double bx = slotX + (slotW - barW) / 2;
                long dn = Math.Max(0L, dp.DownBytes);
                long up = Math.Max(0L, dp.UpBytes);
                long tot = dn + up;

                if (tot <= 0)
                {
                    dc.DrawRoundedRectangle(RenderKit.Faint(pal.Track, hovered ? 0.95 : 0.62), null,
                        RenderKit.SafeRect(bx, plotBottom - 2, barW, 2), 1, 1);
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
                        dc.DrawRoundedRectangle(hovered ? RenderKit.BrushOf(dnCol) : RenderKit.Faint(dnCol, 0.88), null,
                            RenderKit.SafeRect(bx, curBottom - dH, barW, dH), barRad, barRad);
                        curBottom -= dH + (uH >= 1 ? 0.8 : 0);
                    }
                    if (uH >= 1)
                    {
                        dc.DrawRoundedRectangle(hovered ? RenderKit.BrushOf(upCol) : RenderKit.Faint(upCol, 0.88), null,
                            RenderKit.SafeRect(bx, Math.Max(chartRect.Y, curBottom - uH), barW, uH), barRad, barRad);
                    }
                }

                // 横轴日期刻度：7日全标，30日标首/中/尾防重叠
                bool showTick = n <= 7 || i == 0 || i == n / 2 || i == n - 1;
                if (showTick)
                {
                    string dateStr = dp.Date ?? "";
                    string lbl = dateStr.Length >= 10 ? dateStr[5..10] : dateStr;
                    var tickFt = RenderKit.Text(lbl, 7.8, hovered ? pal.Text : pal.TextTertiary, hovered, ppd);
                    double tx = slotX + (slotW - tickFt.WidthIncludingTrailingWhitespace) / 2;
                    tx = Math.Clamp(tx, chartRect.X, Math.Max(chartRect.X, chartRect.Right - tickFt.WidthIncludingTrailingWhitespace));
                    dc.DrawText(tickFt, new Point(tx, plotBottom + 2));
                }
            }
        }
    }

    private void DrawTrafficAdaptersCard(DrawingContext dc, Palette pal, TrafficStatsSnapshot ts, Rect card, double ppd)
    {
        const double padX = 11;
        double x0 = card.X + padX;
        double iw = Math.Max(60, card.Width - padX * 2);
        double y = card.Y + 7;

        double cy = y + 7;
        dc.DrawRoundedRectangle(RenderKit.BrushOf(DiskTint(pal)), null, RenderKit.SafeRect(x0, cy - 5, 3, 10), 1.5, 1.5);
        var titleFt = RenderKit.Text("网卡分项", 10, pal.Text, true, ppd);
        dc.DrawText(titleFt, new Point(x0 + 7, cy - titleFt.Height / 2));

        string rangeTag = _trafficRange switch { 0 => "今日", 1 => "7日", _ => "30日" };
        var tagFt = RenderKit.Text(rangeTag, 8.8, pal.TextTertiary, false, ppd);
        dc.DrawText(tagFt, new Point(card.Right - padX - tagFt.WidthIncludingTrailingWhitespace, cy - tagFt.Height / 2));
        y += 17;

        dc.DrawLine(RenderKit.PenOf(pal.Track, 0.8, 0.5), new Point(x0, y), new Point(card.Right - padX, y));
        y += 5;

        var adapters = SortAdaptersByPeriod(ts.Adapters, _trafficRange);
        if (adapters.Length == 0)
        {
            var emptyFt = RenderKit.Text("暂无网卡流量记录", 9.8, pal.TextTertiary, false, ppd);
            dc.DrawText(emptyFt, new Point(x0, y + 6));
            return;
        }

        double availH = Math.Max(24, card.Bottom - y - 5);
        int maxShow = availH >= 74 ? 3 : 2;
        int count = Math.Min(maxShow, adapters.Length);
        double rowStep = Math.Min(28, availH / Math.Max(1, count));

        long totalPeriod = 0;
        for (int i = 0; i < adapters.Length; i++)
        {
            var (adDn, adUp) = AdapterPeriodBytes(adapters[i], _trafficRange);
            totalPeriod += Math.Max(0L, adDn) + Math.Max(0L, adUp);
        }
        double denom = Math.Max(1.0, totalPeriod);
        double miniRad = pal.SquareCorners ? 2.5 : 4.5;

        for (int i = 0; i < count; i++)
        {
            var a = adapters[i];
            var (adDn, adUp) = AdapterPeriodBytes(a, _trafficRange);
            double rcy = y + 7;

            string kindLabel = a.Kind == "wifi" ? "无线网络" : a.Kind == "ethernet" ? "有线网络" : "网络";
            Color kindCol = a.Kind == "wifi" ? CpuTint(pal) : a.Kind == "ethernet" ? DownTint(pal) : pal.TextDim;
            double pw = DrawMiniPill(dc, x0, rcy, kindLabel, kindCol, ppd, bgOpacity: 0.16, fontSize: 8.2, strong: true, cornerRad: miniRad);

            var dnFt = RenderKit.Text($"↓{MonitorSnapshot.FormatBytes(adDn)}", 8.8, DownTint(pal), true, ppd);
            var upFt = RenderKit.Text($"↑{MonitorSnapshot.FormatBytes(adUp)}", 8.8, UpTint(pal), false, ppd);
            double rightW = dnFt.WidthIncludingTrailingWhitespace + 5 + upFt.WidthIncludingTrailingWhitespace;
            double valX = card.Right - padX - rightW;
            dc.DrawText(dnFt, new Point(valX, rcy - dnFt.Height / 2));
            dc.DrawText(upFt, new Point(valX + dnFt.WidthIncludingTrailingWhitespace + 5, rcy - upFt.Height / 2));

            double nameX = x0 + pw + 5;
            double nameMaxW = Math.Max(24, valX - nameX - 5);
            var nameFt = RenderKit.Trimmed(a.Name ?? "", 9.5, a.IsUp ? pal.Text : pal.TextDim, nameMaxW, false, ppd);
            dc.DrawText(nameFt, new Point(nameX, rcy - nameFt.Height / 2));

            double frac = totalPeriod > 0 ? Math.Clamp((Math.Max(0L, adDn) + Math.Max(0L, adUp)) / denom, 0, 1) : 0;
            GradientBar(dc, RenderKit.SafeRect(x0, y + 17, iw, 3.5), frac, DownTint(pal), kindCol, pal);
            y += rowStep;
        }
    }

    private void DrawTrafficAppsCard(DrawingContext dc, Palette pal, MonitorSnapshot? s, TrafficStatsSnapshot ts, Rect card, Color activeTxt, double ppd)
    {
        _appCardRect = card;
        const double padX = 10;
        double x0 = card.X + padX;
        double iw = Math.Max(80, card.Width - padX * 2);
        double y = card.Y + 8;

        // 1. 卡片标题 + 实时|累计 分段开关
        double headCy = y + 10;
        dc.DrawRoundedRectangle(RenderKit.BrushOf(DownTint(pal)), null,
            RenderKit.SafeRect(x0, headCy - 5.5, 3, 11), 1.5, 1.5);

        var liveT = RenderKit.Text("实时", 8.8, !_appSortCumulative ? activeTxt : pal.TextDim, true, ppd);
        var cumT = RenderKit.Text("累计", 8.8, _appSortCumulative ? activeTxt : pal.TextDim, true, ppd);
        const double segH = 20;
        double segW = Math.Clamp(Math.Ceiling(Math.Max(liveT.WidthIncludingTrailingWhitespace, cumT.WidthIncludingTrailingWhitespace) * 2 + 16), 72, Math.Max(72, iw - 56));
        double segRad = pal.SquareCorners ? 3 : 10;
        double segInnerRad = pal.SquareCorners ? 2 : 8.5;
        _appSortToggleRect = RenderKit.SafeRect(card.Right - padX - segW, y, segW, segH);
        dc.DrawRoundedRectangle(
            RenderKit.Faint(pal.Track, _hoverDetailBtn == "appsort" ? 1.0 : 0.85), null, _appSortToggleRect, segRad, segRad);
        double halfW = segW / 2;
        var selRect = RenderKit.SafeRect(_appSortToggleRect.X + (_appSortCumulative ? halfW : 1.5), y + 1.5, halfW - 1.5, segH - 3);
        dc.DrawRoundedRectangle(RenderKit.BrushOf(pal.Accent), null, selRect, segInnerRad, segInnerRad);
        dc.DrawText(liveT, new Point(_appSortToggleRect.X + halfW / 2 - liveT.WidthIncludingTrailingWhitespace / 2, y + (segH - liveT.Height) / 2 - 0.3));
        dc.DrawText(cumT, new Point(_appSortToggleRect.X + halfW + halfW / 2 - cumT.WidthIncludingTrailingWhitespace / 2, y + (segH - cumT.Height) / 2 - 0.3));

        double titleMaxW = Math.Max(40, _appSortToggleRect.X - (x0 + 7) - 5);
        var titleFt = RenderKit.Trimmed("应用流量榜", 10.5, pal.Text, titleMaxW, true, ppd);
        dc.DrawText(titleFt, new Point(x0 + 7, headCy - titleFt.Height / 2));
        y += segH + 5;

        if (ts.AppTrafficNeedsAdmin)
        {
            DrawMiniPill(dc, x0, y + 7, "需提权统计流量", pal.Warning, ppd, bgOpacity: 0.16, fontSize: 8.6, strong: true,
                cornerRad: pal.SquareCorners ? 2.5 : 4.5);
            y += 18;
        }

        dc.DrawLine(RenderKit.PenOf(pal.Track, 0.8, 0.55), new Point(x0, y), new Point(card.Right - padX, y));
        y += 6;

        _appRowRects.Clear();
        if (s is null || !ts.AppTrafficReady)
        {
            var waitFt = RenderKit.Text("采样中…", 10, pal.TextTertiary, false, ppd);
            dc.DrawText(waitFt, new Point(x0, y + 8));
            return;
        }

        string sortKey = ts.AppTrafficNeedsAdmin ? "conn" : (_appSortCumulative ? "cum" : "live");
        var incoming = SortAppTraffic(ts.TopApps, ts.AppTrafficNeedsAdmin, _appSortCumulative);
        var apps = _appFreezer.Apply(incoming, frozen: _hoverAppCard || _hoverAppIdx >= 0, sortKey: sortKey);

        if (apps.Length == 0)
        {
            var emptyFt = RenderKit.Text("暂无活跃网络应用", 10, pal.TextTertiary, false, ppd);
            dc.DrawText(emptyFt, new Point(x0, y + 8));
            return;
        }

        double availH = Math.Max(28, card.Bottom - y - 6);
        int maxShow = Math.Clamp((int)Math.Floor(availH / 28.0), 3, 9);
        int count = Math.Min(maxShow, apps.Length);
        double rowStep = Math.Min(33, availH / Math.Max(1, count));

        double maxMetric = 1;
        for (int i = 0; i < count; i++)
        {
            double m = ts.AppTrafficNeedsAdmin
                ? apps[i].ActiveConnections
                : (_appSortCumulative ? (apps[i].SessionDown + apps[i].SessionUp) : (apps[i].DownSpeed + apps[i].UpSpeed));
            if (m > maxMetric) maxMetric = m;
        }

        double rowRad = pal.SquareCorners ? 3 : 6;
        for (int i = 0; i < count; i++)
        {
            var app = apps[i];
            var rowRect = RenderKit.SafeRect(x0 - 4, y, iw + 8, Math.Max(22, rowStep - 2));
            _appRowRects.Add(rowRect);
            if (i == _hoverAppIdx)
                dc.DrawRoundedRectangle(RenderKit.Faint(pal.Text, pal.IsDark ? 0.06 : 0.05), null, rowRect, rowRad, rowRad);

            double iconY = y + 3;
            var icon = RenderKit.AppIcon(app.ExePath);
            if (icon is not null)
            {
                dc.DrawImage(icon, RenderKit.SafeRect(x0, iconY, 14, 14));
            }
            else
            {
                Color badgeCol = ts.AppTrafficNeedsAdmin ? pal.Warning : (_appSortCumulative ? CpuTint(pal) : DownTint(pal));
                dc.DrawRoundedRectangle(RenderKit.Faint(badgeCol, 0.22), null,
                    RenderKit.SafeRect(x0, iconY, 14, 14), pal.SquareCorners ? 2 : 4, pal.SquareCorners ? 2 : 4);
                string appName = app.Name ?? "";
                var ini = RenderKit.Text(appName.Length > 0 ? appName[..1].ToUpperInvariant() : "?", 8.5, badgeCol, true, ppd);
                dc.DrawText(ini, new Point(x0 + 7 - ini.WidthIncludingTrailingWhitespace / 2, iconY + 7 - ini.Height / 2));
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
            else if (_appSortCumulative)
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
                rightCol = spd >= 1 ? DownTint(pal) : pal.TextTertiary;
                downPart = Math.Max(0, app.DownSpeed);
                upPart = Math.Max(0, app.UpSpeed);
            }

            var valFt = RenderKit.Text(rightText, 9.8, rightCol, true, ppd);
            double valX = card.Right - padX - valFt.WidthIncludingTrailingWhitespace;
            dc.DrawText(valFt, new Point(valX, iconY + (14 - valFt.Height) / 2));

            double nameMaxW = Math.Max(26, valX - (x0 + 19) - 5);
            var nameFt = RenderKit.Trimmed(app.Name ?? "", 10, pal.Text, nameMaxW, false, ppd);
            dc.DrawText(nameFt, new Point(x0 + 19, iconY + (14 - nameFt.Height) / 2));

            // 迷你占比条（双色区分下行/上行，连接回退模式用 Warning 色）
            double barY = iconY + 16.5;
            double barW = Math.Max(24, card.Right - padX - (x0 + 19));
            double barRad = pal.SquareCorners ? 1 : 1.2;
            dc.DrawRoundedRectangle(RenderKit.Faint(pal.Track, 0.6), null,
                RenderKit.SafeRect(x0 + 19, barY, barW, 2.4), barRad, barRad);
            double totMetric = downPart + upPart;
            if (totMetric > 0)
            {
                double totalFill = Math.Clamp(totMetric / Math.Max(1.0, maxMetric), 0.04, 1.0) * barW;
                if (ts.AppTrafficNeedsAdmin)
                {
                    dc.DrawRoundedRectangle(RenderKit.Faint(pal.Warning, 0.88), null,
                        RenderKit.SafeRect(x0 + 19, barY, Math.Max(3, totalFill), 2.4), barRad, barRad);
                }
                else
                {
                    double dFill = totalFill * (downPart / Math.Max(1e-6, totMetric));
                    double uFill = totalFill - dFill;
                    if (dFill >= 1.5)
                        dc.DrawRoundedRectangle(RenderKit.Faint(DownTint(pal), 0.88), null,
                            RenderKit.SafeRect(x0 + 19, barY, dFill, 2.4), barRad, barRad);
                    if (uFill >= 1.5)
                        dc.DrawRoundedRectangle(RenderKit.Faint(UpTint(pal), 0.88), null,
                            RenderKit.SafeRect(x0 + 19 + dFill, barY, uFill, 2.4), barRad, barRad);
                }
            }
            y += rowStep;
        }
    }

    private static Rect DrawDetailPillButton(DrawingContext dc, Palette pal, string label, double x, double y, double w, double h,
        bool active, bool hover, Color accent, double rad, double ppd)
    {
        var rect = RenderKit.SafeRect(x, y, w, h);
        var bg = active
            ? RenderKit.Faint(accent, pal.IsDark ? 0.28 : 0.18)
            : (hover ? RenderKit.Faint(pal.Text, pal.IsDark ? 0.12 : 0.08) : RenderKit.Faint(pal.SurfaceAlt, 0.90));
        var border = active
            ? RenderKit.PenOf(accent, 0.95, 0.78)
            : (hover ? RenderKit.PenOf(accent, 0.85, 0.55) : RenderKit.PenOf(pal.Track, 0.8, 0.6));
        dc.DrawRoundedRectangle(bg, border, rect, rad, rad);
        var ft = RenderKit.Text(label, 9.5, active || hover ? pal.Text : pal.TextDim, active || hover, ppd);
        dc.DrawText(ft, new Point(rect.X + (rect.Width - ft.WidthIncludingTrailingWhitespace) / 2,
            rect.Y + (rect.Height - ft.Height) / 2 - 0.2));
        return rect;
    }

    private static (long Down, long Up) AdapterPeriodBytes(AdapterTrafficStat a, int range) => range switch
    {
        0 => (a.TodayDown, a.TodayUp),
        1 => (a.Days7Down, a.Days7Up),
        _ => (a.Days30Down, a.Days30Up),
    };

    private static AdapterTrafficStat[] SortAdaptersByPeriod(AdapterTrafficStat[]? raw, int range)
    {
        if (raw is null || raw.Length == 0) return Array.Empty<AdapterTrafficStat>();
        var arr = new AdapterTrafficStat[raw.Length];
        Array.Copy(raw, arr, raw.Length);
        Array.Sort(arr, (a, b) =>
        {
            var (ad, au) = AdapterPeriodBytes(a, range);
            var (bd, bu) = AdapterPeriodBytes(b, range);
            int c = (Math.Max(0L, bd) + Math.Max(0L, bu)).CompareTo(Math.Max(0L, ad) + Math.Max(0L, au));
            if (c != 0) return c;
            int up = b.IsUp.CompareTo(a.IsUp);
            return up != 0 ? up : string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase);
        });
        return arr;
    }

    private static DailyTrafficPoint[] SelectDailyWindow(DailyTrafficPoint[]? history, int days)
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

    private static AppTrafficStat[] SortAppTraffic(AppTrafficStat[]? raw, bool needsAdmin, bool cumulative)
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

    private static void DrawTrafficLine(DrawingContext dc, Palette pal, string label, double downBytes, double upBytes,
        double x, double y, double w, bool strong, double ppd)
    {
        var lbl = RenderKit.Text(label, 9, strong ? pal.TextDim : pal.TextTertiary, strong, ppd);
        dc.DrawText(lbl, new Point(x, y));

        double colX = x + lbl.WidthIncludingTrailingWhitespace + 6;
        double remain = Math.Max(30, w - (colX - x));
        double half = remain / 2;

        var dTxt = RenderKit.Trimmed($"↓{MonitorSnapshot.FormatBytes(downBytes)}", 9,
            strong ? DownTint(pal) : pal.TextTertiary, half - 2, strong, ppd);
        dc.DrawText(dTxt, new Point(colX, y));

        var uTxt = RenderKit.Trimmed($"↑{MonitorSnapshot.FormatBytes(upBytes)}", 9,
            strong ? UpTint(pal) : pal.TextTertiary, half, strong, ppd);
        dc.DrawText(uTxt, new Point(colX + half, y));
    }

    // ==================== 二级子视图：月历 / 农历 / 节假日倒计时 + 番茄钟 ====================

    private CalendarMonthGrid GetCachedCalendarGrid(DateTime today)
    {
        int yr = _calYear > 0 ? _calYear : today.Year;
        int mo = _calMonth is >= 1 and <= 12 ? _calMonth : today.Month;
        if (_calGridCache is not null
            && _calGridCache.Year == yr
            && _calGridCache.Month == mo
            && _calGridToday == today)
        {
            return _calGridCache;
        }
        _calYear = yr;
        _calMonth = mo;
        _calGridToday = today;
        _calGridCache = LunarCalendarEngine.BuildMonthGrid(yr, mo, today, mondayFirst: true);
        return _calGridCache;
    }

    private void DrawCalendarAndTimerView(DrawingContext dc, Palette pal, double W, double H, double ppd)
    {
        var today = DateTime.Today;
        var grid = GetCachedCalendarGrid(today);
        double radBtn = pal.SquareCorners ? 3 : 7;
        Color activeTxt = (pal.Accent.R * 299 + pal.Accent.G * 587 + pal.Accent.B * 114) / 1000 > 155
            ? Color.FromRgb(0x14, 0x18, 0x20) : Colors.White;

        // 1. 顶栏：左「← 返回」 ｜ 中「< 2026年12月 > 干支年 今天」 ｜ 右「下一个法定节假日倒计时」
        const double topH = 24;
        double topY = 1;

        var backFt = RenderKit.Text($"← {I18n.T("返回")}", 9.5, _hoverCalBtn == "back" ? pal.Text : pal.TextDim, _hoverCalBtn == "back", ppd, translate: false);
        double backW = Math.Clamp(backFt.WidthIncludingTrailingWhitespace + 14, 52, 92);
        _calBackBtnRect = DrawDetailPillButton(dc, pal, $"← {I18n.T("返回")}", 0, topY, backW, 22, false, _hoverCalBtn == "back", pal.Accent, radBtn, ppd);

        // 右侧：法定节假日倒计时胶囊
        double rightEdge = W;
        var nextHoliday = LunarCalendarEngine.GetNextHolidayCountdown(today);
        if (nextHoliday is not null)
        {
            string hRaw = nextHoliday.IsToday
                ? $"距离 {nextHoliday.Name} 就是今天"
                : $"距离 {nextHoliday.Name} 还有 {nextHoliday.DaysRemaining} 天";
            string hText = I18n.T(hRaw);
            Color hCol = nextHoliday.IsToday ? DownTint(pal) : pal.Accent;
            var hFt = RenderKit.Trimmed(hText, 9.2, hCol, Math.Max(80, W * 0.36), true, ppd);
            double hW = hFt.WidthIncludingTrailingWhitespace + 14;
            var hRect = RenderKit.SafeRect(W - hW, topY + 1, hW, 20);
            dc.DrawRoundedRectangle(RenderKit.Faint(hCol, pal.IsDark ? 0.16 : 0.11),
                RenderKit.PenOf(hCol, 0.75, 0.45), hRect, radBtn, radBtn);
            dc.DrawText(hFt, new Point(hRect.X + 7, hRect.Y + (hRect.Height - hFt.Height) / 2 - 0.2));
            rightEdge = hRect.X - 6;
        }

        // 中部月份导航
        double nx = _calBackBtnRect.Right + 8;
        _calPrevMonthRect = DrawDetailPillButton(dc, pal, "‹", nx, topY, 22, 22, false, _hoverCalBtn == "prev", pal.Accent, radBtn, ppd);
        nx = _calPrevMonthRect.Right + 4;

        string ymStr = I18n.T($"{grid.Year}年{grid.Month}月");
        var ymFt = RenderKit.Text(ymStr, 11, pal.Text, true, ppd, translate: false);
        dc.DrawText(ymFt, new Point(nx + 2, topY + (22 - ymFt.Height) / 2));
        nx += ymFt.WidthIncludingTrailingWhitespace + 6;

        _calNextMonthRect = DrawDetailPillButton(dc, pal, "›", nx, topY, 22, 22, false, _hoverCalBtn == "next", pal.Accent, radBtn, ppd);
        nx = _calNextMonthRect.Right + 5;

        bool isCurrentMonth = grid.Year == today.Year && grid.Month == today.Month;
        string todayLbl = I18n.T("今天");
        var todayFt = RenderKit.Text(todayLbl, 9.0, pal.Text, true, ppd, translate: false);
        double todayW = Math.Max(34, todayFt.WidthIncludingTrailingWhitespace + 10);
        if (nx + todayW <= rightEdge)
        {
            _calTodayBtnRect = DrawDetailPillButton(dc, pal, todayLbl, nx, topY + 1, todayW, 20,
                isCurrentMonth, _hoverCalBtn == "today", pal.Accent, radBtn, ppd);
            nx = _calTodayBtnRect.Right + 6;
        }
        else
        {
            _calTodayBtnRect = Rect.Empty;
        }

        if (!string.IsNullOrEmpty(grid.LunarYearHeader) && rightEdge - nx >= 46)
        {
            var gzFt = RenderKit.Trimmed(grid.LunarYearHeader, 9.2, pal.TextTertiary, rightEdge - nx, false, ppd);
            dc.DrawText(gzFt, new Point(nx, topY + (22 - gzFt.Height) / 2));
        }

        // 2. 主体分区：上 6×7 月历卡 + 下 倒计时/番茄钟控制卡
        const double cardGap = 7;
        double bodyY = topY + topH + 5;
        double bodyH = Math.Max(160, H - bodyY - 2);
        double timerCardH = Math.Clamp(Math.Floor(bodyH * 0.255), 74, 86);
        double calCardH = Math.Max(120, bodyH - cardGap - timerCardH);

        var calCard = RenderKit.SafeRect(0, bodyY, W, calCardH);
        var timerCard = RenderKit.SafeRect(0, bodyY + calCardH + cardGap, W, timerCardH);
        DrawCard(dc, calCard, pal);
        DrawCard(dc, timerCard, pal);

        DrawCalendarGridCard(dc, pal, grid, calCard, activeTxt, ppd);
        DrawTimerControlCard(dc, pal, timerCard, activeTxt, ppd);
    }

    private void DrawCalendarGridCard(DrawingContext dc, Palette pal, CalendarMonthGrid grid, Rect card, Color activeTxt, double ppd)
    {
        const double padX = 8;
        const double padY = 6;
        double innerX = card.X + padX;
        double innerW = Math.Max(70, card.Width - padX * 2);
        double colW = innerW / 7.0;

        // 星期头（周一 ~ 周日）
        string[] weekDays = { "一", "二", "三", "四", "五", "六", "日" };
        const double headerH = 16;
        double y = card.Y + padY;
        for (int c = 0; c < 7; c++)
        {
            bool weekend = c >= 5;
            var wf = RenderKit.Text(weekDays[c], 9.2, weekend ? UpTint(pal) : pal.TextTertiary, true, ppd);
            dc.DrawText(wf, new Point(innerX + c * colW + (colW - wf.Width) / 2, y + (headerH - wf.Height) / 2));
        }
        y += headerH + 2;

        // 6×7 日历网格
        double gridH = Math.Max(60, card.Bottom - padY - y);
        double rowH = gridH / 6.0;
        double cellRad = pal.SquareCorners ? 2.5 : 6;
        Color holidayC = DownTint(pal);
        Color workC = UpTint(pal);

        _calCellRects.Clear();
        int count = Math.Min(42, grid.Days.Count);
        for (int i = 0; i < count; i++)
        {
            var cell = grid.Days[i];
            int row = i / 7;
            int col = i % 7;
            var cellRect = RenderKit.SafeRect(innerX + col * colW + 1.5, y + row * rowH + 1, Math.Max(10, colW - 3), Math.Max(12, rowH - 2));
            _calCellRects.Add(cellRect);

            bool hover = i == _hoverCalCellIdx;
            if (cell.IsToday)
            {
                dc.DrawRoundedRectangle(RenderKit.BrushOf(pal.Accent), null, cellRect, cellRad, cellRad);
            }
            else if (hover)
            {
                dc.DrawRoundedRectangle(RenderKit.Faint(pal.Text, pal.IsDark ? 0.09 : 0.06), null, cellRect, cellRad, cellRad);
            }
            else if (cell.IsHoliday && cell.IsCurrentMonth)
            {
                dc.DrawRoundedRectangle(RenderKit.Faint(holidayC, pal.IsDark ? 0.08 : 0.07), null, cellRect, cellRad, cellRad);
            }

            double alpha = cell.IsCurrentMonth ? 1.0 : 0.36;
            Color dayColor = cell.IsToday ? activeTxt
                : cell.IsWeekend ? (cell.IsCurrentMonth ? UpTint(pal) : Color.FromArgb((byte)(alpha * 255), pal.TextDim.R, pal.TextDim.G, pal.TextDim.B))
                : (cell.IsCurrentMonth ? pal.Text : Color.FromArgb((byte)(alpha * 255), pal.TextDim.R, pal.TextDim.G, pal.TextDim.B));

            var dayFt = RenderKit.Text(cell.Date.Day.ToString(), 11, dayColor, cell.IsToday || cell.IsCurrentMonth, ppd, translate: false);
            double dayY = cellRect.Y + Math.Max(1, (cellRect.Height - 22) / 2);
            dc.DrawText(dayFt, new Point(cellRect.X + (cellRect.Width - dayFt.Width) / 2, dayY));

            // 休 / 班 角标
            if (cell.HolidayKind != CalendarHolidayKind.None)
            {
                Color badgeCol = cell.IsHoliday ? holidayC : workC;
                Color badgeTextCol = cell.IsToday ? activeTxt : badgeCol;
                var bFt = RenderKit.Text(cell.BadgeText, 7.5, badgeTextCol, true, ppd);
                double bw = Math.Max(11, bFt.WidthIncludingTrailingWhitespace + 3);
                var bRect = RenderKit.SafeRect(cellRect.Right - bw - 1.5, cellRect.Y + 1.5, bw, 10.5);
                dc.DrawRoundedRectangle(
                    cell.IsToday ? RenderKit.Faint(activeTxt, 0.22) : RenderKit.Faint(badgeCol, pal.IsDark ? 0.22 : 0.16),
                    null, bRect, 2.5, 2.5);
                dc.DrawText(bFt, new Point(bRect.X + (bRect.Width - bFt.Width) / 2, bRect.Y + (bRect.Height - bFt.Height) / 2 - 0.2));
            }

            // 农历 / 节气 / 节日次行
            if (!string.IsNullOrEmpty(cell.DisplaySubLabel) && cellRect.Height >= 24)
            {
                Color subColor = cell.IsToday ? activeTxt
                    : (cell.HasHighlightSubLabel && cell.IsCurrentMonth ? pal.Accent
                    : (cell.IsCurrentMonth ? pal.TextTertiary : Color.FromArgb((byte)(alpha * 255), pal.TextTertiary.R, pal.TextTertiary.G, pal.TextTertiary.B)));
                var subFt = RenderKit.Trimmed(cell.DisplaySubLabel, 8.0, subColor, Math.Max(14, cellRect.Width - 4), cell.HasHighlightSubLabel && cell.IsCurrentMonth, ppd);
                dc.DrawText(subFt, new Point(cellRect.X + (cellRect.Width - subFt.Width) / 2, cellRect.Bottom - subFt.Height - 1.5));
            }
        }
    }

    private void DrawTimerControlCard(DrawingContext dc, Palette pal, Rect card, Color activeTxt, double ppd)
    {
        const double padX = 11;
        double x0 = card.X + padX;
        double y0 = card.Y + 8;
        double radBtn = pal.SquareCorners ? 3 : 7;
        var snap = Countdown;

        // 左侧区：标题 + 大号剩余时间 + 细进度条
        double leftW = Math.Clamp(card.Width * 0.31, 130, 175);
        dc.DrawRoundedRectangle(RenderKit.BrushOf(pal.Accent), null, RenderKit.SafeRect(x0, y0 + 2, 3, 10), 1.5, 1.5);
        string titleLabel = $"{I18n.T("倒计时")} / {I18n.T("番茄钟")}";
        var tFt = RenderKit.Trimmed(titleLabel, 9.8, pal.TextDim, leftW - 10, true, ppd);
        dc.DrawText(tFt, new Point(x0 + 7, y0));

        string readout = snap.State switch
        {
            CountdownState.Running or CountdownState.Paused => snap.FormattedRemaining,
            CountdownState.Finished => I18n.T("计时结束"),
            _ => CountdownTimerEngine.FormatDuration(TimeSpan.FromMinutes(Math.Clamp(CustomTimerMinutes, 1, 180))),
        };
        Color readoutColor = snap.IsFinished ? pal.Warning
            : snap.IsRunning ? pal.Accent
            : pal.Text;
        var rFt = RenderKit.Trimmed(readout, snap.IsFinished ? 15 : 21, readoutColor, leftW, true, ppd);
        double readoutY = y0 + 16;
        dc.DrawText(rFt, new Point(x0, readoutY));

        double barY = Math.Min(card.Bottom - 10, readoutY + 28);
        var barRect = RenderKit.SafeRect(x0, barY, leftW - 6, 4.5);
        double progress = snap.State == CountdownState.Idle ? 0 : snap.Progress;
        GradientBar(dc, barRect, progress, pal.Accent, snap.IsFinished ? pal.Warning : DownTint(pal), pal);

        // 右侧区（两排紧凑控制条）：上排 预设 5m/15m/25m/45m + 自定义分钟；下排 主操作 + 次操作
        double rightX = x0 + leftW + 8;
        double rightW = Math.Max(120, card.Right - padX - rightX);

        double row1Y = card.Y + 9;
        double px = rightX;
        for (int i = 0; i < CountdownTimerEngine.DefaultPresetMinutes.Length && i < _calPresetRects.Length; i++)
        {
            int mins = CountdownTimerEngine.DefaultPresetMinutes[i];
            string pLbl = $"{mins}m";
            bool selected = snap.State == CountdownState.Idle && CustomTimerMinutes == mins;
            double pw = 36;
            if (px + pw <= card.Right - padX)
            {
                _calPresetRects[i] = DrawDetailPillButton(dc, pal, pLbl, px, row1Y, pw, 22,
                    selected, _hoverCalBtn == $"preset{i}", pal.Accent, radBtn, ppd);
                px += pw + 4;
            }
            else
            {
                _calPresetRects[i] = Rect.Empty;
            }
        }

        // 自定义分钟步进器（- / 25 分钟 / +）
        double remW = card.Right - padX - px;
        if (remW >= 78)
        {
            double stepX = card.Right - padX - Math.Min(remW, 114);
            _calMinusRect = DrawDetailPillButton(dc, pal, "−", stepX, row1Y, 22, 22, false, _hoverCalBtn == "minus", pal.Accent, radBtn, ppd);
            double plusX = card.Right - padX - 22;
            _calPlusRect = DrawDetailPillButton(dc, pal, "+", plusX, row1Y, 22, 22, false, _hoverCalBtn == "plus", pal.Accent, radBtn, ppd);
            double midX = _calMinusRect.Right + 3;
            double midW = Math.Max(26, plusX - 3 - midX);
            string customLbl = I18n.T($"{CustomTimerMinutes} 分钟");
            _calCustomStartRect = DrawDetailPillButton(dc, pal, customLbl, midX, row1Y, midW, 22,
                false, _hoverCalBtn == "custom", pal.Accent, radBtn, ppd);
        }
        else
        {
            _calMinusRect = _calCustomStartRect = _calPlusRect = Rect.Empty;
        }

        // 第二排：状态主/次动作按钮
        double row2Y = card.Bottom - 31;
        string primaryLbl = snap.State switch
        {
            CountdownState.Running => I18n.T("暂停"),
            CountdownState.Paused => I18n.T("继续"),
            CountdownState.Finished => I18n.T("再来一次"),
            _ => I18n.T("开始"),
        };
        string? secondaryLbl = snap.State switch
        {
            CountdownState.Running or CountdownState.Paused => I18n.T("重置"),
            CountdownState.Finished => I18n.T("知道了"),
            _ => null,
        };

        double primaryW = secondaryLbl is null ? Math.Min(136, rightW) : Math.Min(116, (rightW - 6) * 0.56);
        _calPrimaryActionRect = DrawDetailPillButton(dc, pal, primaryLbl, rightX, row2Y, primaryW, 23,
            true, _hoverCalBtn == "primary", snap.IsFinished ? pal.Warning : pal.Accent, radBtn, ppd);

        if (secondaryLbl is not null)
        {
            double secX = _calPrimaryActionRect.Right + 6;
            double secW = Math.Min(98, Math.Max(52, card.Right - padX - secX));
            _calSecondaryActionRect = DrawDetailPillButton(dc, pal, secondaryLbl, secX, row2Y, secW, 23,
                false, _hoverCalBtn == "secondary", pal.Accent, radBtn, ppd);
        }
        else
        {
            _calSecondaryActionRect = Rect.Empty;
            // 空闲提示文字
            double hintX = _calPrimaryActionRect.Right + 8;
            double hintW = card.Right - padX - hintX;
            if (hintW > 40)
            {
                var hFt = RenderKit.Trimmed(I18n.T("空闲"), 9.2, pal.TextTertiary, hintW, false, ppd);
                dc.DrawText(hFt, new Point(hintX, row2Y + (23 - hFt.Height) / 2));
            }
        }
    }

    // ==================== 二级子视图：宠物伙伴（互动舞台 + 好感进度 + 动作 + 配饰 + 外观配色） ====================

    private void DrawPetCompanionView(DrawingContext dc, Palette pal, double W, double H, double ppd)
    {
        var snap = PetState;
        int level = Math.Max(1, snap.Level);
        int span = Math.Max(1, snap.LevelSpan);
        double radBtn = pal.SquareCorners ? 3 : 7;
        double topY = 1;
        const double topH = 24;

        // 1. 顶栏：← 返回 ｜ 宠物伙伴 ｜ 右侧放到桌面/收回灵动岛按钮 + 当前心情徽章
        string backText = $"← {I18n.T("返回")}";
        var backFt = RenderKit.Text(backText, 9.5, _hoverPetBtn == "back" ? pal.Text : pal.TextDim, _hoverPetBtn == "back", ppd, translate: false);
        double backW = Math.Clamp(backFt.WidthIncludingTrailingWhitespace + 14, 52, 92);
        _petBackBtnRect = DrawDetailPillButton(dc, pal, backText, 0, topY, backW, 22, false, _hoverPetBtn == "back", pal.Accent, radBtn, ppd);

        var titleFt = RenderKit.Text("宠物伙伴", 11.2, pal.Text, true, ppd);
        dc.DrawText(titleFt, new Point(_petBackBtnRect.Right + 9, topY + (22 - titleFt.Height) / 2));

        string detachText = I18n.T(PetDetached ? "收回灵动岛" : "放到桌面");
        var detachFt = RenderKit.Trimmed(detachText, 9.2, pal.Text, Math.Max(64, W * 0.30), true, ppd);
        double detachW = Math.Clamp(detachFt.WidthIncludingTrailingWhitespace + 16, 68, Math.Max(68, W * 0.32));
        _petDetachBtnRect = DrawDetailPillButton(dc, pal, detachText, W - detachW, topY, detachW, 22,
            PetDetached, _hoverPetBtn == "detach", pal.Accent, radBtn, ppd);

        string moodLabel = I18n.T(PetCompanionCatalog.GetMoodLabel(snap.EffectiveMood));
        double moodAvail = Math.Max(48, _petDetachBtnRect.X - (_petBackBtnRect.Right + titleFt.WidthIncludingTrailingWhitespace + 22));
        var moodFt = RenderKit.Trimmed(moodLabel, 9.0, pal.Accent, Math.Min(moodAvail, Math.Max(48, W * 0.28)), true, ppd);
        double moodW = moodFt.WidthIncludingTrailingWhitespace + 14;
        if (moodW <= moodAvail + 12)
        {
            var moodRect = RenderKit.SafeRect(_petDetachBtnRect.X - 6 - moodW, topY + 1, moodW, 20);
            dc.DrawRoundedRectangle(RenderKit.Faint(pal.Accent, pal.IsDark ? 0.18 : 0.12),
                RenderKit.PenOf(pal.Accent, 0.75, 0.45), moodRect, radBtn, radBtn);
            dc.DrawText(moodFt, new Point(moodRect.X + 7, moodRect.Y + (moodRect.Height - moodFt.Height) / 2 - 0.2));
        }

        // 2. 双栏主体：左栏互动舞台 + 好感统计，右栏互动动作 / 配饰网格 / 外观配色
        const double colGap = 8;
        const double cardGap = 7;
        double bodyY = topY + topH + 5;
        double bodyH = Math.Max(180, H - bodyY - 2);
        double leftW = Math.Floor(W * 0.44);
        double rightX = leftW + colGap;
        double rightW = Math.Max(140, W - rightX);

        var leftCard = RenderKit.SafeRect(0, bodyY, leftW, bodyH);
        DrawCard(dc, leftCard, pal);
        DrawPetStageCard(dc, pal, snap, level, span, leftCard, radBtn, ppd);

        double actH = 66;
        double styleH = 74;
        double accH = Math.Max(90, bodyH - actH - styleH - cardGap * 2);
        var actCard = RenderKit.SafeRect(rightX, bodyY, rightW, actH);
        var accCard = RenderKit.SafeRect(rightX, actCard.Bottom + cardGap, rightW, accH);
        var styleCard = RenderKit.SafeRect(rightX, accCard.Bottom + cardGap, rightW, Math.Max(58, bodyY + bodyH - (accCard.Bottom + cardGap)));

        DrawCard(dc, actCard, pal);
        DrawCard(dc, accCard, pal);
        DrawCard(dc, styleCard, pal);

        DrawPetActionsCard(dc, pal, actCard, radBtn, ppd);
        DrawPetAccessoriesCard(dc, pal, level, accCard, radBtn, ppd);
        DrawPetAppearanceCard(dc, pal, styleCard, radBtn, ppd);
    }

    private void DrawPetStageCard(DrawingContext dc, Palette pal, PetStateSnapshot snap, int level, int span,
        Rect card, double radBtn, double ppd)
    {
        const double pad = 10;
        double x0 = card.X + pad;
        double iw = Math.Max(60, card.Width - pad * 2);
        double y = card.Y + 9;

        // 顶部等级胶囊 + 今日陪伴时长
        string lvStr = $"Lv.{level}";
        var lvFt = RenderKit.Text(lvStr, 9.5, pal.Accent, true, ppd, translate: false);
        double lvW = lvFt.WidthIncludingTrailingWhitespace + 12;
        var lvRect = RenderKit.SafeRect(x0, y, lvW, 18);
        dc.DrawRoundedRectangle(RenderKit.Faint(pal.Accent, pal.IsDark ? 0.22 : 0.14),
            RenderKit.PenOf(pal.Accent, 0.8, 0.5), lvRect, radBtn, radBtn);
        dc.DrawText(lvFt, new Point(lvRect.X + 6, lvRect.Y + (18 - lvFt.Height) / 2 - 0.2));

        string todayMinStr = I18n.T($"已陪伴 {snap.TodayCompanionMinutes} 分钟");
        var minFt = RenderKit.Trimmed(todayMinStr, 8.8, pal.TextDim, Math.Max(30, card.Right - pad - (lvRect.Right + 6)), false, ppd);
        dc.DrawText(minFt, new Point(card.Right - pad - minFt.WidthIncludingTrailingWhitespace, y + (18 - minFt.Height) / 2));

        // 底部预留亲密度进度条与互动计数区
        const double footerH = 44;
        double stageTop = y + 23;
        double stageBottom = card.Bottom - footerH - 8;
        double stageH = Math.Max(74, stageBottom - stageTop);
        _petStageRect = RenderKit.SafeRect(x0, stageTop, iw, stageH);

        double stageRad = pal.SquareCorners ? 3 : 10;
        dc.DrawRoundedRectangle(
            RenderKit.Faint(pal.Surface, pal.IsDark ? 0.68 : 0.78),
            RenderKit.PenOf(_hoverPetStage ? pal.Accent : pal.Track, _hoverPetStage ? 0.95 : 0.75, _hoverPetStage ? 0.6 : 0.55),
            _petStageRect, stageRad, stageRad);

        // 柔和舞台中心底晕
        double petCx = _petStageRect.X + _petStageRect.Width * 0.5;
        double petCy = _petStageRect.Y + _petStageRect.Height * 0.52;
        dc.DrawEllipse(RenderKit.Faint(pal.Accent, pal.IsDark ? 0.10 : 0.08), null,
            new Point(petCx, petCy), Math.Min(iw * 0.34, 54), Math.Min(stageH * 0.32, 38));

        // 瞬态轻语气泡 或 已在桌面悬浮状态徽章（舞台上方居中）
        if (snap.Bubble.Active && !string.IsNullOrWhiteSpace(snap.Bubble.Text))
        {
            double bAlpha = Math.Clamp(snap.Bubble.RemainingSeconds / 0.25, 0.0, 1.0);
            var bCol = Color.FromArgb((byte)(255 * bAlpha), pal.Text.R, pal.Text.G, pal.Text.B);
            var bFt = RenderKit.Trimmed(I18n.T(snap.Bubble.Text), 9.0, bCol, Math.Max(40, iw - 24), true, ppd);
            double bw = Math.Min(iw - 12, bFt.WidthIncludingTrailingWhitespace + 14);
            var bRect = RenderKit.SafeRect(petCx - bw * 0.5, _petStageRect.Y + 6, bw, 18);
            dc.DrawRoundedRectangle(RenderKit.Faint(pal.SurfaceAlt, 0.94 * bAlpha),
                RenderKit.PenOf(pal.Accent, 0.8, 0.5 * bAlpha), bRect, pal.SquareCorners ? 3 : 9, pal.SquareCorners ? 3 : 9);
            dc.DrawText(bFt, new Point(bRect.X + (bRect.Width - bFt.WidthIncludingTrailingWhitespace) * 0.5,
                bRect.Y + (bRect.Height - bFt.Height) * 0.5 - 0.2));
        }
        else if (PetDetached)
        {
            var badgeFt = RenderKit.Trimmed(I18n.T("已在桌面悬浮"), 8.8, pal.Accent, Math.Max(40, iw - 24), true, ppd);
            double bw = Math.Min(iw - 12, badgeFt.WidthIncludingTrailingWhitespace + 14);
            var bRect = RenderKit.SafeRect(petCx - bw * 0.5, _petStageRect.Y + 6, bw, 18);
            dc.DrawRoundedRectangle(RenderKit.Faint(pal.Accent, pal.IsDark ? 0.20 : 0.13),
                RenderKit.PenOf(pal.Accent, 0.8, 0.55), bRect, pal.SquareCorners ? 3 : 9, pal.SquareCorners ? 3 : 9);
            dc.DrawText(badgeFt, new Point(bRect.X + (bRect.Width - badgeFt.WidthIncludingTrailingWhitespace) * 0.5,
                bRect.Y + (bRect.Height - badgeFt.Height) * 0.5 - 0.2));
        }

        // 大号实时可互动宠物预览
        _previewPet.Style = PetStyle;
        _previewPet.ColorTheme = PetColor;
        _previewPet.SurfaceColor = pal.Surface;
        _previewPet.AccentColor = pal.Accent;
        _previewPet.CompanionMood = string.IsNullOrEmpty(snap.EffectiveMood) ? null : snap.EffectiveMood;
        _previewPet.EffectiveAccessory = string.IsNullOrEmpty(snap.EffectiveAccessory) ? "none" : snap.EffectiveAccessory;
        _previewPet.PurrIntensity = snap.PurrIntensity;
        _previewPet.CelebrateIntensity = snap.CelebrateIntensity;
        _previewPet.PeekIntensity = snap.PeekIntensity;
        double previewScale = Math.Clamp(Math.Min(iw, stageH) / 68.0, 1.25, 1.85);
        _previewPet.Draw(dc, petCx, petCy, previewScale, PetDetached ? 0.65 : 1.0, _petStageLook, _hoverPetStage);

        // 舞台底部提示语
        string stageHint = PetDetached ? I18n.T("已在桌面悬浮") : I18n.T("拖出宠物或点击放到桌面");
        var hintFt = RenderKit.Trimmed(stageHint, 8.3, pal.TextTertiary, Math.Max(40, iw - 12), false, ppd);
        dc.DrawText(hintFt, new Point(petCx - hintFt.WidthIncludingTrailingWhitespace * 0.5, _petStageRect.Bottom - hintFt.Height - 5));

        // 底部亲密度进度条与今日互动统计
        double fy = _petStageRect.Bottom + 8;
        var affLbl = RenderKit.Text("亲密度", 9.5, pal.TextDim, true, ppd);
        dc.DrawText(affLbl, new Point(x0, fy));

        string progText = snap.IsMaxLevel ? I18n.T("已满级") : $"{snap.LevelProgress}/{span}";
        var progFt = RenderKit.Text(progText, 9.2, snap.IsMaxLevel ? DownTint(pal) : pal.Accent, true, ppd, translate: false);
        dc.DrawText(progFt, new Point(card.Right - pad - progFt.WidthIncludingTrailingWhitespace, fy));

        double barY = fy + 15;
        double barRad = pal.SquareCorners ? 1.5 : 3.0;
        dc.DrawRoundedRectangle(RenderKit.Faint(pal.Track, 0.72), null, RenderKit.SafeRect(x0, barY, iw, 5.5), barRad, barRad);
        double pct = snap.IsMaxLevel ? 1.0 : Math.Clamp(snap.LevelProgress / (double)span, 0.0, 1.0);
        if (pct > 0.005)
        {
            dc.DrawRoundedRectangle(RenderKit.BrushOf(snap.IsMaxLevel ? DownTint(pal) : pal.Accent), null,
                RenderKit.SafeRect(x0, barY, Math.Max(5.5, iw * pct), 5.5), barRad, barRad);
        }

        string statStr = $"{I18n.T($"{snap.TodayInteractions} 次互动")} · {I18n.T("累计轻抚")} {snap.TotalPets}";
        var statFt = RenderKit.Trimmed(statStr, 8.6, pal.TextTertiary, iw, false, ppd);
        dc.DrawText(statFt, new Point(x0, barY + 9));
    }

    private void DrawPetActionsCard(DrawingContext dc, Palette pal, Rect card, double radBtn, double ppd)
    {
        const double pad = 10;
        double x0 = card.X + pad;
        double iw = Math.Max(60, card.Width - pad * 2);
        double y = card.Y + 8;

        dc.DrawRoundedRectangle(RenderKit.BrushOf(pal.Accent), null, RenderKit.SafeRect(x0, y + 2, 3, 10), 1.5, 1.5);
        var hdr = RenderKit.Text("今日互动", 10.2, pal.Text, true, ppd);
        dc.DrawText(hdr, new Point(x0 + 7, y));

        double btnY = y + 21;
        const double gap = 6;
        double btnW = Math.Max(36, (iw - gap * 2) / 3.0);
        double btnH = Math.Clamp(card.Bottom - btnY - 9, 24, 30);

        (string Key, string Label, Color Tint)[] actions =
        {
            ("act0", $"♥ {I18n.T("摸摸头")}", GpuTint(pal)),
            ("act1", $"✦ {I18n.T("投喂零食")}", PowerTint(pal)),
            ("act2", $"♪ {I18n.T("逗一逗")}", pal.Accent),
        };
        for (int i = 0; i < 3; i++)
        {
            double bx = x0 + i * (btnW + gap);
            bool hov = _hoverPetBtn == actions[i].Key;
            var rect = RenderKit.SafeRect(bx, btnY, btnW, btnH);
            _petActionRects[i] = rect;
            dc.DrawRoundedRectangle(
                RenderKit.Faint(actions[i].Tint, hov ? (pal.IsDark ? 0.28 : 0.20) : (pal.IsDark ? 0.14 : 0.10)),
                RenderKit.PenOf(actions[i].Tint, hov ? 1.0 : 0.8, hov ? 0.82 : 0.45),
                rect, radBtn, radBtn);
            var ft = RenderKit.Trimmed(actions[i].Label, 9.5, hov ? pal.Text : actions[i].Tint, Math.Max(20, btnW - 8), true, ppd);
            dc.DrawText(ft, new Point(rect.X + (rect.Width - ft.WidthIncludingTrailingWhitespace) * 0.5,
                rect.Y + (rect.Height - ft.Height) * 0.5 - 0.2));
        }
    }

    private void DrawPetAccessoriesCard(DrawingContext dc, Palette pal, int level, Rect card, double radBtn, double ppd)
    {
        const double pad = 10;
        double x0 = card.X + pad;
        double iw = Math.Max(60, card.Width - pad * 2);
        double y = card.Y + 8;

        dc.DrawRoundedRectangle(RenderKit.BrushOf(pal.Accent), null, RenderKit.SafeRect(x0, y + 2, 3, 10), 1.5, 1.5);
        var hdr = RenderKit.Text("配饰", 10.2, pal.Text, true, ppd);
        dc.DrawText(hdr, new Point(x0 + 7, y));

        if (PetCompanionCatalog.TryGetAccessory(ConfiguredPetAccessory, out var cfgInfo))
        {
            var curFt = RenderKit.Trimmed(I18n.T(cfgInfo.Label), 8.8, pal.Accent, Math.Max(40, iw * 0.55), true, ppd);
            dc.DrawText(curFt, new Point(card.Right - pad - curFt.WidthIncludingTrailingWhitespace, y + 1));
        }

        double gridY = y + 20;
        double gridH = Math.Max(56, card.Bottom - gridY - 9);
        const int cols = 4, rows = 2;
        const double gapX = 5, gapY = 5;
        double cellW = Math.Max(28, (iw - gapX * (cols - 1)) / cols);
        double cellH = Math.Max(24, (gridH - gapY * (rows - 1)) / rows);

        for (int i = 0; i < PetAccessoryOrder.Length && i < _petAccRects.Length; i++)
        {
            string id = PetAccessoryOrder[i];
            PetCompanionCatalog.TryGetAccessory(id, out var info);
            bool unlocked = level >= info.UnlockLevel;
            bool selected = string.Equals(ConfiguredPetAccessory, id, StringComparison.OrdinalIgnoreCase);
            bool hov = _hoverPetBtn == $"acc{i}";

            int r = i / cols, c = i % cols;
            var rect = RenderKit.SafeRect(x0 + c * (cellW + gapX), gridY + r * (cellH + gapY), cellW, cellH);
            _petAccRects[i] = rect;

            if (!unlocked)
            {
                dc.DrawRoundedRectangle(RenderKit.Faint(pal.Surface, pal.IsDark ? 0.35 : 0.48),
                    RenderKit.PenOf(pal.Track, 0.7, 0.35), rect, radBtn, radBtn);
                var nameFt = RenderKit.Trimmed(I18n.T(info.Label), 8.8, pal.TextTertiary, Math.Max(18, cellW - 6), false, ppd);
                var lockFt = RenderKit.Trimmed(I18n.T($"Lv.{info.UnlockLevel} 解锁"), 7.8, pal.TextTertiary, Math.Max(18, cellW - 6), false, ppd);
                double stackH = nameFt.Height + lockFt.Height + 1;
                double sy = rect.Y + (rect.Height - stackH) * 0.5;
                dc.DrawText(nameFt, new Point(rect.X + (rect.Width - nameFt.WidthIncludingTrailingWhitespace) * 0.5, sy));
                dc.DrawText(lockFt, new Point(rect.X + (rect.Width - lockFt.WidthIncludingTrailingWhitespace) * 0.5, sy + nameFt.Height + 1));
            }
            else
            {
                var bg = selected
                    ? RenderKit.Faint(pal.Accent, pal.IsDark ? 0.28 : 0.18)
                    : (hov ? RenderKit.Faint(pal.Text, pal.IsDark ? 0.12 : 0.08) : RenderKit.Faint(pal.Surface, pal.IsDark ? 0.62 : 0.75));
                var border = selected
                    ? RenderKit.PenOf(pal.Accent, 1.0, 0.85)
                    : (hov ? RenderKit.PenOf(pal.Accent, 0.85, 0.55) : RenderKit.PenOf(pal.Track, 0.75, 0.55));
                dc.DrawRoundedRectangle(bg, border, rect, radBtn, radBtn);
                var nameFt = RenderKit.Trimmed(I18n.T(info.Label), 9.0, selected || hov ? pal.Text : pal.TextDim, Math.Max(18, cellW - 6), selected || hov, ppd);
                dc.DrawText(nameFt, new Point(rect.X + (rect.Width - nameFt.WidthIncludingTrailingWhitespace) * 0.5,
                    rect.Y + (rect.Height - nameFt.Height) * 0.5 - 0.2));
            }
        }
    }

    private void DrawPetAppearanceCard(DrawingContext dc, Palette pal, Rect card, double radBtn, double ppd)
    {
        const double pad = 10;
        double x0 = card.X + pad;
        double iw = Math.Max(60, card.Width - pad * 2);
        double y = card.Y + 7;

        dc.DrawRoundedRectangle(RenderKit.BrushOf(pal.Accent), null, RenderKit.SafeRect(x0, y + 2, 3, 10), 1.5, 1.5);
        var hdr = RenderKit.Text("外观与配色", 10.0, pal.Text, true, ppd);
        dc.DrawText(hdr, new Point(x0 + 7, y));

        double rowY = y + 18;
        double rowH = 21;
        double cyclerW = Math.Clamp(iw * 0.56, 118, 172);
        double cyclerX = card.Right - pad - cyclerW;
        double lblMaxW = Math.Max(40, cyclerX - x0 - 6);

        // 行 1：款式切换
        var styleLbl = RenderKit.Trimmed(I18n.T("小形象款式"), 9.2, pal.TextDim, lblMaxW, false, ppd);
        dc.DrawText(styleLbl, new Point(x0, rowY + (rowH - styleLbl.Height) * 0.5));
        _petStylePrevRect = DrawDetailPillButton(dc, pal, "‹", cyclerX, rowY, 22, rowH, false, _hoverPetBtn == "style_prev", pal.Accent, radBtn, ppd);
        _petStyleNextRect = DrawDetailPillButton(dc, pal, "›", card.Right - pad - 22, rowY, 22, rowH, false, _hoverPetBtn == "style_next", pal.Accent, radBtn, ppd);

        int sIdx = Array.FindIndex(PetStyleItems, it => string.Equals(it.Id, PetStyle, StringComparison.Ordinal));
        string styleName = I18n.T(sIdx >= 0 ? PetStyleItems[sIdx].Label : "经典双眼");
        double valBoxX = _petStylePrevRect.Right + 4;
        double valBoxW = Math.Max(28, _petStyleNextRect.X - 4 - valBoxX);
        var valRect1 = RenderKit.SafeRect(valBoxX, rowY, valBoxW, rowH);
        dc.DrawRoundedRectangle(RenderKit.Faint(pal.Surface, pal.IsDark ? 0.62 : 0.78), RenderKit.PenOf(pal.Track, 0.7, 0.5), valRect1, radBtn, radBtn);
        var svFt = RenderKit.Trimmed(styleName, 9.0, pal.Text, Math.Max(20, valBoxW - 10), true, ppd);
        dc.DrawText(svFt, new Point(valRect1.X + (valRect1.Width - svFt.WidthIncludingTrailingWhitespace) * 0.5,
            valRect1.Y + (valRect1.Height - svFt.Height) * 0.5 - 0.2));

        // 行 2：配色切换
        double row2Y = rowY + rowH + 5;
        var colorLbl = RenderKit.Trimmed(I18n.T("小形象配色"), 9.2, pal.TextDim, lblMaxW, false, ppd);
        dc.DrawText(colorLbl, new Point(x0, row2Y + (rowH - colorLbl.Height) * 0.5));
        _petColorPrevRect = DrawDetailPillButton(dc, pal, "‹", cyclerX, row2Y, 22, rowH, false, _hoverPetBtn == "color_prev", pal.Accent, radBtn, ppd);
        _petColorNextRect = DrawDetailPillButton(dc, pal, "›", card.Right - pad - 22, row2Y, 22, rowH, false, _hoverPetBtn == "color_next", pal.Accent, radBtn, ppd);

        int cIdx = Array.FindIndex(PetColorItems, it => string.Equals(it.Id, PetColor, StringComparison.Ordinal));
        var cItem = cIdx >= 0 ? PetColorItems[cIdx] : PetColorItems[0];
        var valRect2 = RenderKit.SafeRect(valBoxX, row2Y, valBoxW, rowH);
        dc.DrawRoundedRectangle(RenderKit.Faint(pal.Surface, pal.IsDark ? 0.62 : 0.78), RenderKit.PenOf(pal.Track, 0.7, 0.5), valRect2, radBtn, radBtn);
        Color swatch = cItem.Id == "accent" ? pal.Accent : cItem.Swatch;
        var cvFt = RenderKit.Trimmed(I18n.T(cItem.Label), 9.0, pal.Text, Math.Max(20, valBoxW - 22), true, ppd);
        double contentW = 8 + 5 + cvFt.WidthIncludingTrailingWhitespace;
        double startX = valRect2.X + Math.Max(5, (valRect2.Width - contentW) * 0.5);
        dc.DrawEllipse(RenderKit.BrushOf(swatch), RenderKit.PenOf(pal.Rim, 0.6, 0.6), new Point(startX + 4, valRect2.Y + rowH * 0.5), 3.6, 3.6);
        dc.DrawText(cvFt, new Point(startX + 12, valRect2.Y + (valRect2.Height - cvFt.Height) * 0.5 - 0.2));
    }
}
