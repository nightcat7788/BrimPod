using System;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using Avalonia.Platform;
using Avalonia.Threading;
using Island.App.Services;
using Island.App.Themes;
using Island.Core.Monitoring;

namespace Island.Avalonia;

/// <summary>
/// macOS 独立透明桌面悬浮宠物窗口（纯代码 Avalonia Window）：
/// - 透明无底托发光模式（PetFaceAv.TransparentBackdrop = true），极低透明度命中区防穿漏；
/// - 完整复用宿主 PetCompanionEngine：点击戳戳连击、悬停轻抚、右键互动菜单、1.5s 情绪气泡；
/// - 自由拖拽、底边轻坐吸附、拖回灵动岛胶囊磁吸收回、可选「偶尔散步」；
/// - 动态帧率（活跃 30fps / 平静 10fps / 全屏隐藏或关闭 0fps）。
/// </summary>
public sealed class DesktopPetWindow : Window
{
    public sealed class Host
    {
        public Func<DockRect> GetCapsuleScreenRect = () => default;
        public Action<PetActionKind> TriggerPetAction = _ => { };
        public Action DockBackRequested = () => { };
        public Action OpenPetCompanion = () => { };
        public Action<double, double, string> SavePlacement = (_, _, _) => { };
        public Action<string> SetSize = _ => { };
        public Action<bool> SetStroll = _ => { };
        public Action<bool> SetAlwaysOnTop = _ => { };
        public Action<string> SetPetStyle = _ => { };
        public Action<string> SetPetColor = _ => { };
        public Action<string> SetPetAccessory = _ => { };
        public Func<string> GetConfiguredAccessory = () => "auto";
        public Func<bool> GetPetBubbleEnabled = () => true;
    }

    private const double DragThresholdDip = 6.0;
    private const long NsFloatingWindowLevel = 3;

    private readonly Host _host;
    private readonly DesktopPetCanvas _canvas;
    private readonly DesktopPetStrollEngine _stroll = new();
    private readonly HoverPettingDetector _petDetector = new();
    private readonly DispatcherTimer _frameTimer;

    private DesktopPetDimensions _dims;
    private string _size = "medium";
    private bool _strollEnabled;
    private bool _alwaysOnTop = true;
    private bool _hideFullscreen = true;
    private bool _hideInScreenshots;
    private bool _occlusionPaused;
    private bool _hasPlaced;
    private bool _closed;

    private double _savedNormX = DesktopPetPolicy.DefaultPosX;
    private double _savedNormY = DesktopPetPolicy.DefaultPosY;
    private string _savedScreenBounds = "";
    private double _windowLeft;
    private double _windowTop;
    private double _lastTickSec;
    private int _frameTier = -1; // -1=stopped, 0=10fps, 1=30fps

    // 交互手势状态
    private bool _pressingLeft;
    private bool _dragging;
    private bool _externalDragging;
    private bool _pointerNear;
    private bool _inDockBackZone;
    private bool _contextMenuOpen;
    private Point _dragStartWindowPointer;
    private Point _dragStartScreen;
    private IPointer? _capturedPointer;
    private ContextMenu? _contextMenu;

    public DesktopPetWindow(Host host, Palette palette, string size, bool strollEnabled, bool alwaysOnTop,
        bool hideFullscreen, bool hideInScreenshots)
    {
        _host = host;
        _size = DesktopPetPolicy.NormalizeSize(size);
        _dims = DesktopPetPolicy.GetDimensions(_size);
        _strollEnabled = strollEnabled;
        _alwaysOnTop = alwaysOnTop;
        _hideFullscreen = hideFullscreen;
        _hideInScreenshots = hideInScreenshots;

        SystemDecorations = SystemDecorations.None;
        TransparencyLevelHint = new[] { WindowTransparencyLevel.Transparent };
        Background = Brushes.Transparent;
        ShowInTaskbar = false;
        CanResize = false;
        Topmost = _alwaysOnTop;
        ExtendClientAreaChromeHints = ExtendClientAreaChromeHints.NoChrome;
        ExtendClientAreaTitleBarHeightHint = -1;

        Width = _dims.WindowW;
        Height = _dims.WindowH;

        _canvas = new DesktopPetCanvas(palette, _dims);
        Content = _canvas;

        _canvas.PointerPressed += OnCanvasPointerPressed;
        _canvas.PointerMoved += OnCanvasPointerMoved;
        _canvas.PointerReleased += OnCanvasPointerReleased;
        _canvas.PointerExited += OnCanvasPointerExited;
        _canvas.PointerCaptureLost += OnCanvasPointerCaptureLost;
        KeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape && (_dragging || _externalDragging || _pressingLeft))
            {
                CancelInFlightDrag();
                e.Handled = true;
            }
        };

        _lastTickSec = NowSec;
        _frameTimer = new DispatcherTimer(DispatcherPriority.Render)
        {
            Interval = TimeSpan.FromMilliseconds(100),
        };
        _frameTimer.Tick += OnFrameTick;

        Opened += (_, _) =>
        {
            ApplyNativeWindowChrome();
            if (!_externalDragging && !_hasPlaced)
                ApplySavedPlacement(_savedNormX, _savedNormY, _savedScreenBounds);
            else
                ApplyWindowFrame(_windowLeft, _windowTop, _dims.WindowW, _dims.WindowH, forceNative: true);
            UpdateTimerState(forceActive: true);
        };
    }

    private static double NowSec => Environment.TickCount64 / 1000.0;

    /// <summary>同步宿主宠物引擎快照、外观与硬件情境（macOS 永不传 DiskUsagePercent 给 DiskActive）。</summary>
    public void SyncState(
        PetStateSnapshot state,
        Palette palette,
        string style,
        string colorTheme,
        double? cpuTemp,
        double diskUsagePercent,
        bool bubbleEnabled)
    {
        if (_closed) return;
        _canvas.Palette = palette;
        _canvas.PetState = state;
        _canvas.BubbleEnabled = bubbleEnabled;
        _canvas.Pet.Style = style;
        _canvas.Pet.ColorTheme = colorTheme;
        _canvas.Pet.AccentColor = palette.Accent;
        _canvas.Pet.SurfaceColor = palette.Surface;
        _canvas.Pet.CpuTemp = cpuTemp;
        _canvas.Pet.DiskActive = OperatingSystem.IsMacOS() ? 0 : diskUsagePercent;
        _canvas.Pet.CompanionMood = state.EffectiveMood;
        _canvas.Pet.EffectiveAccessory = state.EffectiveAccessory;
        _canvas.Pet.PurrIntensity = state.PurrIntensity;
        _canvas.Pet.CelebrateIntensity = state.CelebrateIntensity;
        _canvas.Pet.PeekIntensity = state.PeekIntensity;
        _canvas.InvalidateVisual();
        if (!_occlusionPaused)
            UpdateTimerState(forceActive: state.Bubble.Active || state.PurrIntensity > 0.01 || state.CelebrateIntensity > 0.01);
    }

    /// <summary>触发一次瞬态弹簧反应（与胶囊 PetFaceAv 同步）。</summary>
    public void React(string kind)
    {
        if (_closed) return;
        _canvas.Pet.React(kind);
        _canvas.InvalidateVisual();
        if (!_occlusionPaused)
            UpdateTimerState(forceActive: true);
    }

    /// <summary>热更新桌面宠尺寸、散步、置顶、全屏隐藏与防截屏配置。</summary>
    public void ApplyAppearance(string size, bool strollEnabled, bool alwaysOnTop, bool hideFullscreen, bool hideInScreenshots)
    {
        if (_closed) return;
        string normSize = DesktopPetPolicy.NormalizeSize(size);
        bool sizeChanged = !string.Equals(_size, normSize, StringComparison.Ordinal);
        _size = normSize;
        _dims = DesktopPetPolicy.GetDimensions(_size);
        _canvas.Dimensions = _dims;

        if (_strollEnabled != strollEnabled)
        {
            _strollEnabled = strollEnabled;
            if (!_strollEnabled)
            {
                _stroll.Reset();
                _canvas.StrollStepBobY = 0;
                _canvas.StrollFacingX = 0;
                _canvas.StrollWalking = false;
            }
        }

        _alwaysOnTop = alwaysOnTop;
        _hideFullscreen = hideFullscreen;
        _hideInScreenshots = hideInScreenshots;
        Topmost = _alwaysOnTop;
        ApplyNativeWindowChrome();
        if (!_hideFullscreen && _occlusionPaused)
            SetOcclusionPaused(false);

        if (sizeChanged)
        {
            // 按当前归一化落位围绕新尺寸重新夹紧到工作区
            ApplySavedPlacement(_savedNormX, _savedNormY, _savedScreenBounds);
        }
        else
        {
            _canvas.InvalidateVisual();
        }
        if (!_occlusionPaused)
            UpdateTimerState(forceActive: true);
    }

    /// <summary>按已保存的归一化坐标与显示器矩形落位（拔屏自动回落主屏并严格夹紧在工作区内）。</summary>
    public void ApplySavedPlacement(double normX, double normY, string? screenBounds)
    {
        if (_closed) return;
        _savedNormX = double.IsFinite(normX) ? Math.Clamp(normX, 0.0, 1.0) : DesktopPetPolicy.DefaultPosX;
        _savedNormY = double.IsFinite(normY) ? Math.Clamp(normY, 0.0, 1.0) : DesktopPetPolicy.DefaultPosY;
        _savedScreenBounds = screenBounds ?? "";

        var scr = ResolveScreen(_savedScreenBounds) ?? Screens.Primary;
        if (scr is null) return;
        var work = ToDockRect(scr.WorkingArea);
        var placed = DesktopPetPolicy.ResolvePlacement(_savedNormX, _savedNormY, work, _dims);
        _hasPlaced = true;
        ApplyWindowFrame(placed.Left, placed.Top, _dims.WindowW, _dims.WindowH, forceNative: true);
    }

    /// <summary>显示器插拔/分辨率变更时重新夹紧到有效工作区。</summary>
    public void RepositionForScreenChange()
    {
        if (_closed || _dragging || _externalDragging) return;
        ApplySavedPlacement(_savedNormX, _savedNormY, _savedScreenBounds);
    }

    /// <summary>
    /// 检测桌面宠自身 NSWindow 遮挡态（由宿主 1s _tick 调用，零新增计时器）：
    /// macOS 全屏隐身已由自身 NSWindow 的 CollectionHideInFullscreen 按所在屏原生完成；
    /// 遮挡期仅停止帧循环（0fps）并重置散步，绝不调用 Hide() / orderOut: 以免退出全屏 Space 后无法自动恢复。
    /// </summary>
    public void PollFullscreenOcclusion()
    {
        if (_closed) return;
        if (!_hideFullscreen || !OperatingSystem.IsMacOS())
        {
            if (_occlusionPaused) SetOcclusionPaused(false);
            return;
        }
        bool occluded = TryGetNativeWindowHandle(this, out var h) && MacImeWatcher.IsWindowOccluded(h);
        SetOcclusionPaused(occluded);
    }

    private void SetOcclusionPaused(bool paused)
    {
        if (_occlusionPaused == paused) return;
        _occlusionPaused = paused;
        if (_occlusionPaused)
        {
            _stroll.Reset();
            _canvas.StrollStepBobY = 0;
            _canvas.StrollFacingX = 0;
            _canvas.StrollWalking = false;
            StopFrameTimer();
        }
        else
        {
            _lastTickSec = NowSec;
            UpdateTimerState(forceActive: true);
        }
    }

    /// <summary>从监控宠物伙伴子视图或收起态 Alt+Drag 无缝接管拖出（可在 Show() 前调用避免旧坐标闪帧）。</summary>
    public void BeginExternalDrag(Point screenCursorDip)
    {
        if (_closed) return;
        _stroll.Reset();
        _canvas.StrollStepBobY = 0;
        _canvas.StrollFacingX = 0;
        _canvas.StrollWalking = false;

        _externalDragging = true;
        _dragging = true;
        _pressingLeft = true;
        _hasPlaced = true;
        _dragStartWindowPointer = new Point(_dims.WindowW * 0.5, _dims.PetCenterY);
        _dragStartScreen = screenCursorDip;
        _canvas.Pet.Spread = 3.2;

        double left = screenCursorDip.X - _dims.WindowW * 0.5;
        double top = screenCursorDip.Y - _dims.PetCenterY;
        ApplyWindowFrame(left, top, _dims.WindowW, _dims.WindowH, forceNative: true);
        UpdateDockBackHighlight();
        _canvas.InvalidateVisual();
        if (IsVisible)
            UpdateTimerState(forceActive: true);
    }

    /// <summary>外部接管拖拽期间由宿主持续同步屏幕指针位置。</summary>
    public void UpdateExternalDrag(Point screenCursorDip)
    {
        if (_closed || !_externalDragging) return;
        double left = screenCursorDip.X - _dims.WindowW * 0.5;
        double top = screenCursorDip.Y - _dims.PetCenterY;
        ApplyWindowFrame(left, top, _dims.WindowW, _dims.WindowH, forceNative: false);
        UpdateDockBackHighlight();
        _canvas.InvalidateVisual();
    }

    /// <summary>外部接管拖拽释放：命中胶囊磁吸区则收回，否则底边吸附并持久化落位。</summary>
    public void EndExternalDrag(Point screenCursorDip)
    {
        if (_closed || !_externalDragging) return;
        UpdateExternalDrag(screenCursorDip);
        CompleteDragRelease();
    }

    /// <summary>Esc 取消当前在途拖拽并恢复到上一次已保存落位（复位 Spread = 0）。</summary>
    private void CancelInFlightDrag()
    {
        ReleasePointerCapture();
        bool wasDragging = _dragging || _externalDragging;
        _externalDragging = false;
        _dragging = false;
        _pressingLeft = false;
        _canvas.Pet.Spread = 0;
        _inDockBackZone = false;
        _canvas.InDockBackZone = false;
        if (wasDragging)
            ApplySavedPlacement(_savedNormX, _savedNormY, _savedScreenBounds);
        _canvas.InvalidateVisual();
    }

    /// <summary>外部接管拖拽取消（如捕获丢失或 Esc）：结束拖拽并把当前落位安全夹紧到工作区。</summary>
    public void CancelExternalDrag()
    {
        if (_closed || !_externalDragging) return;
        _externalDragging = false;
        _dragging = false;
        _pressingLeft = false;
        _canvas.Pet.Spread = 0;
        _inDockBackZone = false;
        _canvas.InDockBackZone = false;
        SnapAndPersistCurrentPosition();
        _canvas.InvalidateVisual();
    }

    private void OnCanvasPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (_closed) return;
        var props = e.GetCurrentPoint(_canvas).Properties;
        var pos = e.GetPosition(_canvas);

        if (props.IsRightButtonPressed)
        {
            e.Handled = true;
            if (_dragging || _externalDragging) return;
            OpenContextMenu();
            return;
        }

        if (!props.IsLeftButtonPressed) return;
        if (!IsInsideHitArea(pos)) return;

        // 绝不在 PointerPressed 触发 Poke：按下只给弹性挤压，松手未拖拽才计一次戳戳连击
        _pressingLeft = true;
        _dragging = false;
        _externalDragging = false;
        _dragStartWindowPointer = e.GetPosition(this);
        _dragStartScreen = new Point(Position.X + _dragStartWindowPointer.X, Position.Y + _dragStartWindowPointer.Y);
        _canvas.Pet.Spread = 3.2;
        _capturedPointer = e.Pointer;
        _capturedPointer.Capture(_canvas);
        _canvas.InvalidateVisual();
        UpdateTimerState(forceActive: true);
        e.Handled = true;
    }

    private void OnCanvasPointerMoved(object? sender, PointerEventArgs e)
    {
        if (_closed) return;
        var pos = e.GetPosition(_canvas);
        var winPos = e.GetPosition(this);
        var props = e.GetCurrentPoint(_canvas).Properties;

        if ((_pressingLeft || _externalDragging) && props.IsLeftButtonPressed)
        {
            double curScreenX = Position.X + winPos.X;
            double curScreenY = Position.Y + winPos.Y;
            if (!_dragging)
            {
                double dx = curScreenX - _dragStartScreen.X;
                double dy = curScreenY - _dragStartScreen.Y;
                double dist = Math.Sqrt(dx * dx + dy * dy);
                if (dist > DragThresholdDip)
                {
                    _dragging = true;
                    _petDetector.Reset();
                    _stroll.Reset();
                    _canvas.StrollStepBobY = 0;
                    _canvas.StrollWalking = false;
                    Haptics.Alignment();
                }
            }

            if (_dragging)
            {
                var (nx, ny) = DockDragPolicy.StepWindowPosition(
                    Position.X, Position.Y,
                    winPos.X, winPos.Y,
                    _dragStartWindowPointer.X, _dragStartWindowPointer.Y);
                ApplyWindowFrame(nx, ny, _dims.WindowW, _dims.WindowH, forceNative: false);
                UpdateDockBackHighlight();
                _canvas.InvalidateVisual();
                UpdateTimerState(forceActive: true);
            }
            e.Handled = true;
            return;
        }

        // 非拖拽悬停：更新视线 + 轻抚检测
        double cx = _dims.WindowW * 0.5;
        double cy = _dims.PetCenterY;
        _canvas.LookPoint = new Point(pos.X - cx, pos.Y - cy);
        bool near = IsInsideHitArea(pos, extraMargin: 10.0);
        _pointerNear = near;
        _canvas.PointerNear = near;
        _canvas.Cursor = near ? DesktopPetCanvas.HandCursor : null;

        if (near)
        {
            if (_petDetector.RecordMove(pos.X, pos.Y, NowSec))
            {
                _host.TriggerPetAction(PetActionKind.PetStroke);
                Haptics.Alignment();
            }
        }
        else
        {
            _petDetector.Reset();
        }
        UpdateTimerState(forceActive: near);
    }

    private void OnCanvasPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (_closed) return;
        if (e.InitialPressMouseButton != MouseButton.Left && !_pressingLeft && !_dragging && !_externalDragging)
            return;

        ReleasePointerCapture();

        if (_dragging || _externalDragging)
        {
            CompleteDragRelease();
            e.Handled = true;
            return;
        }

        bool wasPressing = _pressingLeft;
        _pressingLeft = false;
        _canvas.Pet.Spread = 0;
        _canvas.InvalidateVisual();

        if (wasPressing)
        {
            // 非拖拽左键松手：触发戳戳连击（绝不把双击当收回）
            _host.TriggerPetAction(PetActionKind.Poke);
            e.Handled = true;
        }
    }

    private void OnCanvasPointerExited(object? sender, PointerEventArgs e)
    {
        if (_closed) return;
        _pointerNear = false;
        _canvas.PointerNear = false;
        _canvas.LookPoint = new Point(999, 999);
        _canvas.Cursor = null;
        _petDetector.Reset();
        if (!_dragging && !_externalDragging)
        {
            _pressingLeft = false;
            _canvas.Pet.Spread = 0;
            _canvas.InvalidateVisual();
        }
    }

    private void OnCanvasPointerCaptureLost(object? sender, PointerCaptureLostEventArgs e)
    {
        if (_closed) return;
        _capturedPointer = null;
        bool wasDragging = _dragging || _externalDragging;
        _pressingLeft = false;
        _dragging = false;
        _externalDragging = false;
        _canvas.Pet.Spread = 0;
        _inDockBackZone = false;
        _canvas.InDockBackZone = false;
        if (wasDragging)
            SnapAndPersistCurrentPosition();
        _canvas.InvalidateVisual();
    }

    private void CompleteDragRelease()
    {
        _pressingLeft = false;
        _dragging = false;
        _externalDragging = false;
        _canvas.Pet.Spread = 0;

        bool dockBack = UpdateDockBackHighlight();
        _inDockBackZone = false;
        _canvas.InDockBackZone = false;
        _canvas.InvalidateVisual();

        if (dockBack)
        {
            Haptics.Alignment();
            _host.DockBackRequested();
            return;
        }

        SnapAndPersistCurrentPosition();
    }

    private void SnapAndPersistCurrentPosition()
    {
        double centerX = _windowLeft + _dims.WindowW * 0.5;
        double centerY = _windowTop + _dims.PetCenterY;
        var scr = ScreenAt(centerX, centerY) ?? ResolveScreen(_savedScreenBounds) ?? Screens.Primary;
        if (scr is null) return;

        var work = ToDockRect(scr.WorkingArea);
        var snapped = DesktopPetPolicy.SnapFromDrag(_windowLeft, _windowTop, work, _dims);
        _savedNormX = snapped.NormX;
        _savedNormY = snapped.NormY;
        _savedScreenBounds = FormatScreenBounds(scr.Bounds);
        ApplyWindowFrame(snapped.Left, snapped.Top, _dims.WindowW, _dims.WindowH, forceNative: false);
        _host.SavePlacement(snapped.NormX, snapped.NormY, _savedScreenBounds);
        if (snapped.PerchedBottom)
            Haptics.Alignment();
    }

    private bool UpdateDockBackHighlight()
    {
        double centerX = _windowLeft + _dims.WindowW * 0.5;
        double centerY = _windowTop + _dims.PetCenterY;
        var capsuleRect = _host.GetCapsuleScreenRect();
        bool inZone = DesktopPetPolicy.IsInDockBackZone(centerX, centerY, capsuleRect);
        if (inZone != _inDockBackZone)
        {
            _inDockBackZone = inZone;
            _canvas.InDockBackZone = inZone;
            if (inZone) Haptics.Alignment();
        }
        return inZone;
    }

    private bool IsInsideHitArea(Point pos, double extraMargin = 0.0)
    {
        double dx = pos.X - _dims.WindowW * 0.5;
        double dy = pos.Y - _dims.PetCenterY;
        double r = Math.Max(12.0, _dims.HitRadius + extraMargin);
        return dx * dx + dy * dy <= r * r;
    }

    private void ReleasePointerCapture()
    {
        var p = _capturedPointer;
        _capturedPointer = null;
        try { p?.Capture(null); } catch { }
    }

    private void OpenContextMenu()
    {
        if (_contextMenu is not null)
        {
            try { _contextMenu.Close(); } catch { }
        }

        var menu = BuildContextMenu();
        menu.Opened += (_, _) =>
        {
            _contextMenuOpen = true;
            _stroll.Reset();
            _canvas.StrollStepBobY = 0;
            _canvas.StrollWalking = false;
        };
        menu.Closed += (_, _) =>
        {
            _contextMenuOpen = false;
        };
        _contextMenu = menu;
        _canvas.ContextMenu = menu;
        menu.Open(_canvas);
    }

    private ContextMenu BuildContextMenu()
    {
        var items = new List<object>();

        MenuItem ActionItem(string labelKey, Action onClick)
        {
            var mi = new MenuItem { Header = I18n.T(labelKey) };
            mi.Click += (_, _) => onClick();
            return mi;
        }

        MenuItem CheckItem(string labelKey, bool isChecked, Action onClick, bool radio = false)
        {
            var mi = new MenuItem
            {
                Header = I18n.T(labelKey),
                ToggleType = radio ? MenuItemToggleType.Radio : MenuItemToggleType.CheckBox,
                IsChecked = isChecked,
            };
            mi.Click += (_, _) => onClick();
            return mi;
        }

        // 1. 轻互动
        items.Add(ActionItem("摸摸头", () => _host.TriggerPetAction(PetActionKind.PetStroke)));
        items.Add(ActionItem("投喂零食", () => _host.TriggerPetAction(PetActionKind.Feed)));
        items.Add(ActionItem("逗一逗", () => _host.TriggerPetAction(PetActionKind.Play)));
        items.Add(new Separator());

        // 2. 收回与伙伴面板
        items.Add(ActionItem("收回灵动岛", () => _host.DockBackRequested()));
        items.Add(ActionItem("打开宠物伙伴", () => _host.OpenPetCompanion()));
        items.Add(new Separator());

        // 3. 大小 / 偶尔散步 / 始终置顶
        var sizeMenu = new MenuItem { Header = I18n.T("大小") };
        var sizeItems = new List<object>();
        foreach (string sz in Settings.DesktopPetSizeValues)
        {
            string captured = sz;
            sizeItems.Add(CheckItem(DesktopPetPolicy.GetSizeLabel(captured), _size == captured,
                () => _host.SetSize(captured), radio: true));
        }
        sizeMenu.ItemsSource = sizeItems;
        items.Add(sizeMenu);

        items.Add(CheckItem("偶尔散步", _strollEnabled, () => _host.SetStroll(!_strollEnabled)));
        items.Add(CheckItem("始终置顶", _alwaysOnTop, () => _host.SetAlwaysOnTop(!_alwaysOnTop)));
        items.Add(new Separator());

        // 4. 小形象款式 (8)
        var styleMenu = new MenuItem { Header = I18n.T("小形象款式") };
        var styleItems = new List<object>();
        foreach (var (id, label) in PetFaceAv.Styles)
        {
            string captured = id;
            styleItems.Add(CheckItem(label, string.Equals(_canvas.Pet.Style, captured, StringComparison.OrdinalIgnoreCase),
                () => _host.SetPetStyle(captured), radio: true));
        }
        styleMenu.ItemsSource = styleItems;
        items.Add(styleMenu);

        // 5. 小形象配色 (9)
        var colorMenu = new MenuItem { Header = I18n.T("小形象配色") };
        var colorItems = new List<object>();
        foreach (var (id, label) in PetFaceAv.ColorThemes)
        {
            string captured = id;
            colorItems.Add(CheckItem(label, string.Equals(_canvas.Pet.ColorTheme, captured, StringComparison.OrdinalIgnoreCase),
                () => _host.SetPetColor(captured), radio: true));
        }
        colorMenu.ItemsSource = colorItems;
        items.Add(colorMenu);

        // 6. 小形象配饰 (auto / none + 已解锁)
        var accMenu = new MenuItem { Header = I18n.T("小形象配饰") };
        var accItems = new List<object>();
        int level = Math.Max(1, _canvas.PetState.Level);
        string curAcc = _host.GetConfiguredAccessory();
        // 先放情境自动与无配饰，再按目录列已解锁配饰
        string[] fixedFirst = { "auto", "none" };
        foreach (string id in fixedFirst)
        {
            if (PetCompanionCatalog.TryGetAccessory(id, out var info))
            {
                string captured = info.Id;
                accItems.Add(CheckItem(info.Label, string.Equals(curAcc, captured, StringComparison.OrdinalIgnoreCase),
                    () => _host.SetPetAccessory(captured), radio: true));
            }
        }
        foreach (var info in PetCompanionCatalog.Accessories)
        {
            if (info.Id is "auto" or "none") continue;
            if (!PetCompanionCatalog.IsAccessoryUnlocked(info.Id, level)) continue;
            string captured = info.Id;
            accItems.Add(CheckItem(info.Label, string.Equals(curAcc, captured, StringComparison.OrdinalIgnoreCase),
                () => _host.SetPetAccessory(captured), radio: true));
        }
        accMenu.ItemsSource = accItems;
        items.Add(accMenu);

        return new ContextMenu { ItemsSource = items };
    }

    private void OnFrameTick(object? sender, EventArgs e)
    {
        if (_closed || _occlusionPaused || !IsVisible)
        {
            StopFrameTimer();
            return;
        }

        double now = NowSec;
        double dt = Math.Clamp(now - _lastTickSec, 0.001, 0.25);
        _lastTickSec = now;

        // 可选「偶尔散步」状态机推进
        bool isCalm = string.IsNullOrEmpty(_canvas.PetState.EffectiveMood)
            || string.Equals(_canvas.PetState.EffectiveMood, "default", StringComparison.Ordinal);
        bool paused = _dragging || _externalDragging || _pressingLeft || _pointerNear || _contextMenuOpen || _occlusionPaused;

        var scr = ScreenAt(_windowLeft + _dims.WindowW * 0.5, _windowTop + _dims.PetCenterY)
            ?? ResolveScreen(_savedScreenBounds) ?? Screens.Primary;
        if (scr is not null)
        {
            var work = ToDockRect(scr.WorkingArea);
            var step = _stroll.Step(dt, _windowLeft, _dims.WindowW, work.Left, work.Right,
                _strollEnabled, paused, isCalm);
            if (Math.Abs(step.DeltaX) > 1e-4)
            {
                _windowLeft += step.DeltaX;
                double spanX = Math.Max(0.0, work.Width - _dims.WindowW);
                if (spanX > 1e-6)
                    _savedNormX = Math.Clamp((_windowLeft - work.Left) / spanX, 0.0, 1.0);
                int nextPx = (int)Math.Round(_windowLeft);
                int nextPy = (int)Math.Round(_windowTop);
                if (Position.X != nextPx || Position.Y != nextPy)
                    Position = new PixelPoint(nextPx, nextPy);
            }
            _canvas.StrollStepBobY = step.StepBobY;
            _canvas.StrollFacingX = step.FacingX;
            _canvas.StrollWalking = step.IsWalking;
        }

        _canvas.InvalidateVisual();
        UpdateTimerState(forceActive: false);
    }

    private void UpdateTimerState(bool forceActive)
    {
        if (_closed || _occlusionPaused || !IsVisible)
        {
            StopFrameTimer();
            return;
        }

        Point effLook = _canvas.EffectiveLookPoint;
        bool active = forceActive
            || _dragging
            || _externalDragging
            || _pressingLeft
            || _pointerNear
            || _inDockBackZone
            || _canvas.StrollWalking
            || (_canvas.BubbleEnabled && _canvas.PetState.Bubble.Active)
            || _canvas.Pet.IsActiveAnimation(effLook, _pointerNear);

        int desiredTier = active ? 1 : 0;
        if (desiredTier != _frameTier || !_frameTimer.IsEnabled)
        {
            _frameTier = desiredTier;
            _frameTimer.Interval = TimeSpan.FromMilliseconds(active ? 33 : 100);
            if (!_frameTimer.IsEnabled)
            {
                _lastTickSec = NowSec;
                _frameTimer.Start();
            }
        }
    }

    private void StopFrameTimer()
    {
        _frameTimer.Stop();
        _frameTier = -1;
    }

    private void ApplyWindowFrame(double left, double top, double w, double h, bool forceNative)
    {
        if (!double.IsFinite(left)) left = 0;
        if (!double.IsFinite(top)) top = 0;
        w = double.IsFinite(w) && w > 1 ? w : 140;
        h = double.IsFinite(h) && h > 1 ? h : 114;

        bool sizeChanged = Math.Abs(Width - w) > 0.5 || Math.Abs(Height - h) > 0.5;
        _windowLeft = left;
        _windowTop = top;
        if (sizeChanged)
        {
            Width = w;
            Height = h;
        }

        var nextPos = new PixelPoint((int)Math.Round(left), (int)Math.Round(top));
        if (Position != nextPos)
            Position = nextPos;

        if (OperatingSystem.IsMacOS() && (forceNative || sizeChanged))
        {
            try
            {
                if (TryGetNativeWindowHandle(this, out var handle))
                {
                    var primary = Screens.Primary;
                    if (primary is not null)
                    {
                        double appKitY = primary.Bounds.Height - top - h;
                        MacInterop.SetWindowSize(handle, left, appKitY, w, h);
                    }
                }
            }
            catch (Exception ex) { Console.Error.WriteLine($"[desktop-pet] setFrame: {ex.Message}"); }
        }
    }

    private void ApplyNativeWindowChrome()
    {
        if (!OperatingSystem.IsMacOS()) return;
        try
        {
            if (!TryGetNativeWindowHandle(this, out var handle)) return;
            NativeMacPetWindow.ConfigureTransparentWindow(handle);
            long level = _alwaysOnTop ? NsFloatingWindowLevel : MacInterop.NsNormalWindowLevel;
            ulong behavior = _hideFullscreen
                ? MacInterop.CollectionHideInFullscreen
                : (_alwaysOnTop ? MacInterop.CollectionAlwaysOnTop : MacInterop.CollectionHideInFullscreen);
            MacInterop.SetWindowLevel(handle, level, behavior);
            MacInterop.SetWindowSharingType(handle, _hideInScreenshots);
        }
        catch (Exception ex) { Console.Error.WriteLine($"[desktop-pet] chrome: {ex.Message}"); }
    }

    private Screen? ResolveScreen(string? boundsSpec)
    {
        if (TryParseScreenBounds(boundsSpec, out var saved))
        {
            foreach (var s in Screens.All)
                if (s.Bounds == saved) return s;
            var center = new PixelPoint(saved.X + saved.Width / 2, saved.Y + saved.Height / 2);
            foreach (var s in Screens.All)
                if (s.Bounds.Contains(center)) return s;
        }
        return Screens.Primary;
    }

    private Screen? ScreenAt(double x, double y)
    {
        if (!double.IsFinite(x) || !double.IsFinite(y)) return null;
        var pt = new PixelPoint((int)Math.Round(x), (int)Math.Round(y));
        foreach (var s in Screens.All)
            if (s.Bounds.Contains(pt)) return s;
        Screen? nearest = null;
        double bestD2 = double.MaxValue;
        foreach (var s in Screens.All)
        {
            var b = s.Bounds;
            double cx = Math.Clamp(x, b.X, b.X + b.Width);
            double cy = Math.Clamp(y, b.Y, b.Y + b.Height);
            double dx = x - cx, dy = y - cy;
            double d2 = dx * dx + dy * dy;
            if (d2 < bestD2)
            {
                bestD2 = d2;
                nearest = s;
            }
        }
        return nearest;
    }

    private static DockRect ToDockRect(PixelRect r) => new(r.X, r.Y, r.Width, r.Height);

    private static string FormatScreenBounds(PixelRect r)
        => FormattableString.Invariant($"{r.X},{r.Y},{r.Width},{r.Height}");

    private static bool TryParseScreenBounds(string? spec, out PixelRect rect)
    {
        rect = default;
        if (string.IsNullOrWhiteSpace(spec)) return false;
        var parts = spec.Split(',', StringSplitOptions.TrimEntries);
        if (parts.Length != 4) return false;
        if (!int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out int x)
            || !int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int y)
            || !int.TryParse(parts[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out int w)
            || !int.TryParse(parts[3], NumberStyles.Integer, CultureInfo.InvariantCulture, out int h)
            || w <= 0 || h <= 0)
            return false;
        rect = new PixelRect(x, y, w, h);
        return true;
    }

    private static bool TryGetNativeWindowHandle(TopLevel top, out IntPtr handle)
    {
        handle = IntPtr.Zero;
        try
        {
            var h = top.TryGetPlatformHandle();
            if (h is not null && h.Handle != IntPtr.Zero)
            {
                handle = h.Handle;
                return true;
            }
        }
        catch { }
        return false;
    }

    protected override void OnClosed(EventArgs e)
    {
        _closed = true;
        StopFrameTimer();
        ReleasePointerCapture();
        _canvas.PointerPressed -= OnCanvasPointerPressed;
        _canvas.PointerMoved -= OnCanvasPointerMoved;
        _canvas.PointerReleased -= OnCanvasPointerReleased;
        _canvas.PointerExited -= OnCanvasPointerExited;
        _canvas.PointerCaptureLost -= OnCanvasPointerCaptureLost;
        base.OnClosed(e);
    }

    /// <summary>独立桌面宠透明绘制画布：极低透明度命中椭圆 + 发光透明 PetFaceAv + 1.5s 情绪气泡 + 磁吸收回提示。</summary>
    private sealed class DesktopPetCanvas : Control
    {
        // alpha=1 不可变画刷（绝不经过 RenderKit.BrushOf 的 8 级量化归零），确保点击/拖拽/轻抚不穿漏
        private static readonly ImmutableSolidColorBrush HitTestBrush = new(Color.FromArgb(1, 0, 0, 0));
        public static readonly Cursor HandCursor = new(StandardCursorType.Hand);

        public PetFaceAv Pet { get; } = new() { TransparentBackdrop = true };
        public Palette Palette { get; set; }
        public DesktopPetDimensions Dimensions { get; set; }
        public PetStateSnapshot PetState { get; set; }
        public bool BubbleEnabled { get; set; } = true;
        public Point LookPoint { get; set; } = new(999, 999);
        public bool PointerNear { get; set; }
        public bool InDockBackZone { get; set; }
        public double StrollStepBobY { get; set; }
        public double StrollFacingX { get; set; }
        public bool StrollWalking { get; set; }

        public Point EffectiveLookPoint =>
            !PointerNear && Math.Abs(StrollFacingX) > 0.02
                ? new Point(StrollFacingX * 90.0, 0)
                : LookPoint;

        public DesktopPetCanvas(Palette palette, DesktopPetDimensions dims)
        {
            Palette = palette;
            Dimensions = dims;
        }

        public override void Render(DrawingContext dc)
        {
            var dims = Dimensions;
            double w = Bounds.Width > 1 ? Bounds.Width : dims.WindowW;
            double h = Bounds.Height > 1 ? Bounds.Height : dims.WindowH;
            double cx = w * 0.5;
            double cy = dims.PetCenterY - StrollStepBobY;

            // 1. 隐形命中圆（alpha=1），保证眼睛间隙不漏点/不漏拖拽/不漏右键
            double hitR = Math.Max(14.0, dims.HitRadius);
            dc.DrawEllipse(HitTestBrush, null, new Point(cx, dims.PetCenterY), hitR, hitR);

            // 2. 磁吸收回高亮外圈（仅拖入灵动岛胶囊吸附区时绘制）
            if (InDockBackZone)
            {
                var accent = Palette.Accent;
                dc.DrawEllipse(
                    RenderKit.Faint(accent, 0.16),
                    RenderKit.PenOf(accent, 2.0, 0.90),
                    new Point(cx, dims.PetCenterY),
                    hitR + 4.5,
                    hitR + 4.5);
            }

            // 3. 发光纯透明小宠本体
            double scale = double.IsFinite(dims.PetScale) ? Math.Max(0.05, dims.PetScale) : 1.72;
            Pet.Draw(dc, cx, cy, scale, 1.0, EffectiveLookPoint, PointerNear);

            // 4. 下方胶囊提示：磁吸收回优先，其次 1.5s 情绪气泡（空闲零绘制）
            if (InDockBackZone)
            {
                DrawBottomPill(dc, w, h, dims, I18n.T("松手收回灵动岛"), alpha: 1.0, highlight: true);
            }
            else if (BubbleEnabled && PetState.Bubble.Active && !string.IsNullOrWhiteSpace(PetState.Bubble.Text))
            {
                double fade = Math.Clamp(PetState.Bubble.RemainingSeconds / 0.28, 0.0, 1.0);
                if (fade > 0.02)
                    DrawBottomPill(dc, w, h, dims, I18n.T(PetState.Bubble.Text), alpha: fade, highlight: false);
            }
        }

        private void DrawBottomPill(DrawingContext dc, double w, double h, DesktopPetDimensions dims,
            string text, double alpha, bool highlight)
        {
            if (string.IsNullOrWhiteSpace(text)) return;
            var pal = Palette;
            double maxTextW = Math.Max(36, w - 20);
            var ft = RenderKit.Trimmed(text, highlight ? 9.6 : 9.8, highlight ? pal.Surface : pal.Text, maxTextW, true);
            const double pillH = 21.0;
            double pillW = Math.Clamp(ft.WidthIncludingTrailingWhitespace + 14.0, 40.0, Math.Max(40.0, w - 6.0));
            double px = (w - pillW) * 0.5;
            double py = Math.Clamp(dims.PetCenterY + dims.HitRadius * 0.56 + 6.0, 4.0, Math.Max(4.0, h - pillH - 3.0));
            var box = IslandCanvas.SafeRect(px, py, pillW, pillH);
            double rad = pal.SquareCorners ? 4.0 : pillH * 0.5;

            using (dc.PushOpacity(Math.Clamp(alpha, 0.0, 1.0)))
            {
                IBrush bg = highlight
                    ? RenderKit.BrushOf(pal.Accent)
                    : RenderKit.Faint(pal.Surface, 0.94);
                IPen? pen = highlight
                    ? null
                    : RenderKit.PenOf(pal.Accent, 0.95, 0.72);
                dc.DrawRectangle(bg, pen, new RoundedRect(box, rad));
                dc.DrawText(ft, new Point(
                    box.X + (box.Width - ft.WidthIncludingTrailingWhitespace) * 0.5,
                    box.Y + (box.Height - ft.Height) * 0.5 - 0.3));
            }
        }
    }

    /// <summary>macOS 桌面宠原生 NSWindow 透明无阴影配置（仅在 macOS 分支调用）。</summary>
    private static class NativeMacPetWindow
    {
        private const string ObjcLib = "/usr/lib/libobjc.A.dylib";

        [DllImport(ObjcLib, EntryPoint = "objc_getClass")]
        private static extern IntPtr objc_getClass([MarshalAs(UnmanagedType.LPUTF8Str)] string name);

        [DllImport(ObjcLib, EntryPoint = "sel_registerName")]
        private static extern IntPtr sel_registerName([MarshalAs(UnmanagedType.LPUTF8Str)] string name);

        [DllImport(ObjcLib, EntryPoint = "objc_msgSend")]
        private static extern void objc_msgSend_Bool(IntPtr obj, IntPtr sel, [MarshalAs(UnmanagedType.I1)] bool value);

        [DllImport(ObjcLib, EntryPoint = "objc_msgSend")]
        private static extern IntPtr objc_msgSend_IntPtr(IntPtr obj, IntPtr sel);

        [DllImport(ObjcLib, EntryPoint = "objc_msgSend")]
        private static extern void objc_msgSend_Void_IntPtr(IntPtr obj, IntPtr sel, IntPtr arg);

        private static IntPtr _selSetOpaque, _selSetHasShadow, _selSetBackgroundColor;
        private static IntPtr _clsNSColor, _selClearColor;

        public static void ConfigureTransparentWindow(IntPtr nsWindow)
        {
            if (!OperatingSystem.IsMacOS() || nsWindow == IntPtr.Zero) return;
            try
            {
                if (_selSetOpaque == IntPtr.Zero) _selSetOpaque = sel_registerName("setOpaque:");
                if (_selSetHasShadow == IntPtr.Zero) _selSetHasShadow = sel_registerName("setHasShadow:");
                if (_selSetBackgroundColor == IntPtr.Zero) _selSetBackgroundColor = sel_registerName("setBackgroundColor:");
                if (_clsNSColor == IntPtr.Zero) _clsNSColor = objc_getClass("NSColor");
                if (_selClearColor == IntPtr.Zero) _selClearColor = sel_registerName("clearColor");

                objc_msgSend_Bool(nsWindow, _selSetOpaque, false);
                objc_msgSend_Bool(nsWindow, _selSetHasShadow, false);
                if (_clsNSColor != IntPtr.Zero)
                {
                    IntPtr clear = objc_msgSend_IntPtr(_clsNSColor, _selClearColor);
                    if (clear != IntPtr.Zero)
                        objc_msgSend_Void_IntPtr(nsWindow, _selSetBackgroundColor, clear);
                }
            }
            catch (Exception ex) { Console.Error.WriteLine($"[desktop-pet] transparent NSWindow: {ex.Message}"); }
        }
    }
}
