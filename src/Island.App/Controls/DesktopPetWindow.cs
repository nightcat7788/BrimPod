using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Island.App.Animation;
using Island.App.Themes;
using Island.Core.Monitoring;

namespace Island.App.Controls;

/// <summary>
/// Windows 桌面独立悬浮宠物窗口（纯代码透明分层 WPF Window）：
/// - 纯透明发光 PetFace（TransparentBackdrop = true），零厚重底托与不透明眼睑色块；
/// - 轮廓内极低透明度（alpha=1）冻结命中区，保证点击/拖拽/悬停轻抚/右键菜单不穿漏；
/// - 支持自由跨屏拖拽、底边轻坐吸附、拖回灵动岛胶囊磁吸收回、可选「偶尔散步」与四语言右键菜单；
/// - 活跃/拖拽/行走/悬停期 30fps，平静态降 10fps，全屏隐藏/关闭期彻底停表 0fps。
/// </summary>
public sealed class DesktopPetWindow : Window
{
    private static readonly (string Id, string Label)[] StyleChoices =
    {
        ("classic", "经典双眼"), ("mono", "独眼"), ("cat", "猫咪"), ("robot", "机器人"),
        ("pixel", "像素"), ("alien", "外星人"), ("ghost", "小幽灵"), ("frog", "小青蛙"),
    };

    private static readonly (string Id, string Label)[] ColorChoices =
    {
        ("vivid", "多彩默认（款式专属）"), ("accent", "跟随主题色"), ("sakura", "樱花粉"), ("ice", "冰晶蓝"),
        ("mint", "薄荷绿"), ("amber", "琥珀金"), ("violet", "霓虹紫"), ("coral", "珊瑚橙"), ("white", "极简纯白"),
    };

    private static readonly SolidColorBrush FrozenHitTestBrush = CreateHitTestBrush();
    private static SolidColorBrush CreateHitTestBrush()
    {
        var b = new SolidColorBrush(Color.FromArgb(1, 0, 0, 0));
        b.Freeze();
        return b;
    }

    private readonly PetFace _pet = new() { TransparentBackdrop = true };
    private readonly HoverPettingDetector _hoverDetector = new();
    private readonly DesktopPetStrollEngine _strollEngine = new();
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly DispatcherTimer _timer;
    private readonly PetCanvasElement _canvas;
    private readonly Func<DockRect> _getCapsuleScreenRectPhys;

    private Palette _palette = Palette.Dark;
    private PetStateSnapshot _petState;
    private DesktopPetDimensions _dims;
    private string _sizeId = "medium";
    private string _configuredAccessory = "auto";
    private bool _petBubbleEnabled = true;
    private bool _strollEnabled;
    private bool _alwaysOnTop = true;
    private bool _hideInScreenshots;
    private bool _hiddenByFullscreen;
    private bool _closed;

    private double _normX = DesktopPetPolicy.DefaultPosX;
    private double _normY = DesktopPetPolicy.DefaultPosY;
    private string _screenBounds = "";
    private IntPtr _targetMonitor;
    private double _dpiScale;
    private double _winLeftDip;
    private double _winTopDip;
    private double _winWidthDip;
    private double _winHeightDip;

    private bool _leftPressed;
    private bool _dragging;
    private bool _externalDrag;
    private bool _inDragPos;
    private bool _inDockBackZone;
    private bool _pointerNear;
    private bool _contextMenuOpen;
    private Point _lookPoint;
    private POINT _pressStartPhys;
    private Point _dragGrabOffset;
    private DesktopPetStrollStep _lastStrollStep;
    private double _lastTickSec;
    private bool _isHighFps;

    public event Action<PetActionKind>? PetActionRequested;
    public event Action? DockBackRequested;
    public event Action? OpenCompanionRequested;
    public event Action<string>? SizeSelected;
    public event Action<bool>? StrollToggled;
    public event Action<bool>? AlwaysOnTopToggled;
    public event Action<string>? StyleSelected;
    public event Action<string>? ColorSelected;
    public event Action<string>? AccessorySelected;
    public event Action<double, double, string>? PlacementCommitted;

    public DesktopPetWindow(Func<DockRect> getCapsuleScreenRectPhys)
    {
        _getCapsuleScreenRectPhys = getCapsuleScreenRectPhys;
        _dims = DesktopPetPolicy.GetDimensions(_sizeId);

        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        ShowInTaskbar = false;
        ResizeMode = ResizeMode.NoResize;
        ShowActivated = false;
        Topmost = _alwaysOnTop;
        Width = _dims.WindowW;
        Height = _dims.WindowH;

        _canvas = new PetCanvasElement(this);
        Content = _canvas;

        _timer = new DispatcherTimer(DispatcherPriority.Render)
        {
            Interval = TimeSpan.FromMilliseconds(100),
        };
        _timer.Tick += OnFrameTick;

        SourceInitialized += OnSourceInitialized;
        PreviewKeyDown += OnPreviewKeyDown;
        Closed += OnWindowClosed;
    }

    public bool IsDragging => _dragging || _externalDrag;

    public void Configure(
        Palette palette,
        PetStateSnapshot petState,
        string style,
        string colorTheme,
        string configuredAccessory,
        bool petBubbleEnabled,
        string size,
        bool strollEnabled,
        bool alwaysOnTop,
        bool hideInScreenshots,
        double normX,
        double normY,
        string screenBounds)
    {
        _palette = palette;
        _petState = petState;
        _configuredAccessory = string.IsNullOrWhiteSpace(configuredAccessory) ? "auto" : configuredAccessory;
        _petBubbleEnabled = petBubbleEnabled;
        _strollEnabled = strollEnabled;
        _alwaysOnTop = alwaysOnTop;
        _hideInScreenshots = hideInScreenshots;
        _normX = double.IsFinite(normX) ? Math.Clamp(normX, 0.0, 1.0) : DesktopPetPolicy.DefaultPosX;
        _normY = double.IsFinite(normY) ? Math.Clamp(normY, 0.0, 1.0) : DesktopPetPolicy.DefaultPosY;
        _screenBounds = screenBounds ?? "";
        _sizeId = DesktopPetPolicy.NormalizeSize(size);
        _dims = DesktopPetPolicy.GetDimensions(_sizeId);

        _pet.Style = style;
        _pet.ColorTheme = colorTheme;
        _pet.AccentColor = palette.Accent;
        _pet.SurfaceColor = palette.Surface;
        _pet.TransparentBackdrop = true;
        ApplyPetSnapshot(petState);

        Topmost = _alwaysOnTop;
        ApplyScreenshotAffinity();
        RestorePlacementFromSettings();
    }

    public void UpdatePalette(Palette palette)
    {
        _palette = palette;
        _pet.AccentColor = palette.Accent;
        _pet.SurfaceColor = palette.Surface;
        _canvas.InvalidateVisual();
    }

    public void UpdateSnapshot(PetStateSnapshot snap, string configuredAccessory, bool bubbleEnabled, double? cpuTemp, double diskActive)
    {
        _petState = snap;
        _configuredAccessory = string.IsNullOrWhiteSpace(configuredAccessory) ? "auto" : configuredAccessory;
        _petBubbleEnabled = bubbleEnabled;
        _pet.CpuTemp = cpuTemp;
        _pet.DiskActive = diskActive;
        ApplyPetSnapshot(snap);
        if (!_hiddenByFullscreen && IsVisible)
        {
            SyncTimerRate(forceHigh: snap.Bubble.Active);
            _canvas.InvalidateVisual();
        }
    }

    public void UpdateStyle(string style)
    {
        _pet.Style = style;
        _pet.React("surprise");
        WakeHighFps();
    }

    public void UpdateColor(string color)
    {
        _pet.ColorTheme = color;
        _pet.React("surprise");
        WakeHighFps();
    }

    public void UpdateSize(string size)
    {
        string norm = DesktopPetPolicy.NormalizeSize(size);
        if (_sizeId == norm) return;
        _sizeId = norm;
        _dims = DesktopPetPolicy.GetDimensions(norm);
        _strollEngine.Reset();
        if (!_dragging && !_externalDrag)
            RestorePlacementFromSettings();
        WakeHighFps();
    }

    public void UpdateStroll(bool enabled)
    {
        _strollEnabled = enabled;
        if (!enabled)
        {
            _strollEngine.Reset();
            _lastStrollStep = default;
        }
        _canvas.InvalidateVisual();
    }

    public void UpdateAlwaysOnTop(bool alwaysOnTop)
    {
        _alwaysOnTop = alwaysOnTop;
        Topmost = alwaysOnTop;
    }

    public void UpdateHideInScreenshots(bool hide)
    {
        _hideInScreenshots = hide;
        ApplyScreenshotAffinity();
    }

    public void React(string kind)
    {
        _pet.React(kind);
        WakeHighFps();
    }

    public void SetHiddenByFullscreen(bool hidden)
    {
        if (_closed) return;
        _hiddenByFullscreen = hidden;
        if (hidden)
        {
            if (_dragging || _externalDrag)
                CancelDragToLastPlacement();
            _timer.Stop();
            if (Visibility != Visibility.Hidden)
                Visibility = Visibility.Hidden;
        }
        else
        {
            if (Visibility != Visibility.Visible)
                ShowAndEnsureTimer();
            else if (!_timer.IsEnabled)
                StartTimerLoop();
        }
    }

    public void ShowAtRestoredPosition()
    {
        if (_closed) return;
        RestorePlacementFromSettings();
        if (!_hiddenByFullscreen)
            ShowAndEnsureTimer();
    }

    /// <summary>
    /// 从展开态宠物子视图或收起态 Alt+Drag 无缝拖出到桌面：
    /// 立即在当前光标正下方显示并接管拖拽，松手即按磁吸收回或落位停靠处理。
    /// </summary>
    public void BeginExternalDrag()
    {
        if (_closed) return;
        _hiddenByFullscreen = false;
        _strollEngine.Reset();
        _lastStrollStep = default;
        _hoverDetector.Reset();

        double scale;
        double cxDip, cyDip;
        double cxPhys, cyPhys;
        if (GetCursorPos(out var curPhys))
        {
            _targetMonitor = MonitorFromPoint(curPhys, MONITOR_DEFAULTTONEAREST);
            _dpiScale = ReadMonitorDpiScale(_targetMonitor);
            scale = Math.Max(0.1, _dpiScale);
            cxPhys = curPhys.X;
            cyPhys = curPhys.Y;
            cxDip = curPhys.X / scale;
            cyDip = curPhys.Y / scale;
        }
        else
        {
            scale = Math.Max(0.1, WindowWpfDpiScale);
            cxDip = SystemParameters.PrimaryScreenWidth * 0.5;
            cyDip = SystemParameters.PrimaryScreenHeight * 0.5;
            cxPhys = cxDip * scale;
            cyPhys = cyDip * scale;
        }

        double left = cxDip - _dims.WindowW * 0.5;
        double top = cyDip - _dims.PetCenterY;

        _externalDrag = true;
        _dragging = true;
        _leftPressed = false;
        _dragGrabOffset = new Point(_dims.WindowW * 0.5, _dims.PetCenterY);
        _pet.Spread = 3.2;
        _inDockBackZone = IsPetInDockBackZone(cxPhys, cyPhys, scale);

        if (!IsVisible) Show();
        SetWindowBoundsDip(left, top, _dims.WindowW, _dims.WindowH, scale);
        UpdateDragFromCursor();
        _canvas.CaptureMouse();
        StartTimerLoop(forceHigh: true);
        _canvas.InvalidateVisual();
    }

    private void ShowAndEnsureTimer()
    {
        if (!IsVisible)
            Show();
        else if (Visibility != Visibility.Visible)
            Visibility = Visibility.Visible;

        SetWindowBoundsDip(_winLeftDip, _winTopDip, _dims.WindowW, _dims.WindowH);
        StartTimerLoop(forceHigh: true);
        _canvas.InvalidateVisual();
    }

    private void StartTimerLoop(bool forceHigh = false)
    {
        if (_closed || _hiddenByFullscreen || !IsVisible) return;
        _lastTickSec = _clock.Elapsed.TotalSeconds;
        SyncTimerRate(forceHigh);
        if (!_timer.IsEnabled)
            _timer.Start();
    }

    private void WakeHighFps()
    {
        if (_closed || _hiddenByFullscreen || !IsVisible) return;
        SyncTimerRate(forceHigh: true);
        if (!_timer.IsEnabled)
            _timer.Start();
        _canvas.InvalidateVisual();
    }

    private void ApplyPetSnapshot(PetStateSnapshot snap)
    {
        _pet.CompanionMood = string.IsNullOrEmpty(snap.EffectiveMood) ? null : snap.EffectiveMood;
        _pet.EffectiveAccessory = string.IsNullOrEmpty(snap.EffectiveAccessory) ? "none" : snap.EffectiveAccessory;
        _pet.PurrIntensity = snap.PurrIntensity;
        _pet.CelebrateIntensity = snap.CelebrateIntensity;
        _pet.PeekIntensity = snap.PeekIntensity;
    }

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        IntPtr hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero) return;
        long ex = GetWindowLongPtr(hwnd, GWL_EXSTYLE).ToInt64()
            | WS_EX_LAYERED | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE;
        SetWindowLongPtr(hwnd, GWL_EXSTYLE, new IntPtr(ex));
        Topmost = _alwaysOnTop;
        ApplyScreenshotAffinity();
        HwndSource.FromHwnd(hwnd)?.AddHook(OnWndProc);
        SetWindowBoundsDip(_winLeftDip, _winTopDip, _dims.WindowW, _dims.WindowH);
    }

    private void OnWindowClosed(object? sender, EventArgs e)
    {
        _closed = true;
        _timer.Stop();
        _timer.Tick -= OnFrameTick;
        PreviewKeyDown -= OnPreviewKeyDown;
    }

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && (_dragging || _externalDrag || _leftPressed))
        {
            CancelDragToLastPlacement();
            e.Handled = true;
        }
    }

    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        _dpiScale = double.IsFinite(newDpi.DpiScaleX) && newDpi.DpiScaleX > 0.1 ? newDpi.DpiScaleX : 0;
        if (_dragging || _externalDrag)
            UpdateDragFromCursor();
        else
            RestorePlacementFromSettings();
    }

    private IntPtr OnWndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        // 不吞掉 WM_DPICHANGED，交由 WPF HwndTarget 原生更新 VisualTreeHelper DPI 并触发 OnDpiChanged
        if (msg == WM_DISPLAYCHANGE)
        {
            _dpiScale = 0;
            if (!_dragging && !_externalDrag)
                RestorePlacementFromSettings();
        }
        return IntPtr.Zero;
    }

    private void ApplyScreenshotAffinity()
    {
        IntPtr hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero) return;
        try
        {
            SetWindowDisplayAffinity(hwnd, _hideInScreenshots ? WDA_EXCLUDEFROMCAPTURE : WDA_NONE);
        }
        catch { }
    }

    private void OnFrameTick(object? sender, EventArgs e)
    {
        if (_closed || _hiddenByFullscreen || !IsVisible)
        {
            _timer.Stop();
            return;
        }

        double nowSec = _clock.Elapsed.TotalSeconds;
        double dtSec = Math.Clamp(nowSec - _lastTickSec, 0.001, 0.25);
        _lastTickSec = nowSec;

        if (_externalDrag || _dragging)
        {
            if ((GetAsyncKeyState(VK_ESCAPE) & 0x8000) != 0)
            {
                CancelDragToLastPlacement();
                return;
            }
        }

        if (_externalDrag)
        {
            if (IsPrimaryMouseButtonDown())
            {
                UpdateDragFromCursor();
            }
            else
            {
                FinishDrag();
                return;
            }
        }
        else if (_dragging)
        {
            if (!IsPrimaryMouseButtonDown())
            {
                FinishDrag();
                return;
            }
        }
        else
        {
            bool paused = _leftPressed || _pointerNear || _contextMenuOpen;
            bool isCalm = string.IsNullOrEmpty(_petState.EffectiveMood)
                || _petState.EffectiveMood is "default" or "focus" or "sleepy";
            var work = GetCurrentMonitorWorkAreaDip();
            _lastStrollStep = _strollEngine.Step(
                dtSec, _winLeftDip, _dims.WindowW, work.Left, work.Right,
                _strollEnabled, paused, isCalm);

            if (Math.Abs(_lastStrollStep.DeltaX) > 1e-4)
            {
                double nextLeft = _winLeftDip + _lastStrollStep.DeltaX;
                SetWindowBoundsDip(nextLeft, _winTopDip, _dims.WindowW, _dims.WindowH);
                double spanX = Math.Max(0.0, work.Width - _dims.WindowW);
                if (spanX > 1e-6)
                    _normX = Math.Clamp((_winLeftDip - work.Left) / spanX, 0.0, 1.0);
            }
        }

        SyncTimerRate(forceHigh: false);
        _canvas.InvalidateVisual();
    }

    private void SyncTimerRate(bool forceHigh)
    {
        var look = EffectiveLookPoint();
        bool wantHigh = forceHigh
            || _dragging
            || _externalDrag
            || _leftPressed
            || _pointerNear
            || _contextMenuOpen
            || _lastStrollStep.IsWalking
            || (_petBubbleEnabled && _petState.Bubble.Active)
            || _pet.IsActiveAnimation(look, _pointerNear || _dragging);

        if (wantHigh != _isHighFps)
        {
            _isHighFps = wantHigh;
            _timer.Interval = TimeSpan.FromMilliseconds(wantHigh ? 33 : 100);
        }
    }

    private Point EffectiveLookPoint()
    {
        if (_pointerNear || _dragging || _externalDrag)
            return _lookPoint;
        if (Math.Abs(_lastStrollStep.FacingX) > 0.01)
            return new Point(_lastStrollStep.FacingX * 90.0, 0);
        return new Point(999, 0);
    }

    // ---------- 鼠标手势（左键按压挤压、拖拽移窗/磁吸收回、非拖拽单击戳戳、悬停轻抚、右键菜单） ----------

    private void HandleCanvasMouseDown(MouseButtonEventArgs e)
    {
        if (_closed || _externalDrag) return;
        // 绝不把双击当收回（连击是戳戳连击链）；按压阶段绝不触发 Poke
        if (GetCursorPos(out var curPhys))
        {
            _pressStartPhys = curPhys;
            double scale = Math.Max(0.1, WindowWpfDpiScale);
            _dragGrabOffset = new Point(curPhys.X / scale - _winLeftDip, curPhys.Y / scale - _winTopDip);
        }
        else
        {
            _dragGrabOffset = new Point(_dims.WindowW * 0.5, _dims.PetCenterY);
        }

        _leftPressed = true;
        _dragging = false;
        _inDockBackZone = false;
        _pet.Spread = 3.2;
        _hoverDetector.Reset();
        _canvas.CaptureMouse();
        WakeHighFps();
        e.Handled = true;
    }

    private void HandleCanvasMouseMove(MouseEventArgs e)
    {
        if (_closed) return;
        if (_externalDrag)
        {
            UpdateDragFromCursor();
            return;
        }

        if (_leftPressed)
        {
            if (!_dragging && GetCursorPos(out var curPhys))
            {
                double scale = Math.Max(0.1, WindowWpfDpiScale);
                double dx = (curPhys.X - _pressStartPhys.X) / scale;
                double dy = (curPhys.Y - _pressStartPhys.Y) / scale;
                if (Math.Sqrt(dx * dx + dy * dy) > 6.0)
                {
                    _dragging = true;
                    _strollEngine.Reset();
                    _lastStrollStep = default;
                    _hoverDetector.Reset();
                }
            }
            if (_dragging)
                UpdateDragFromCursor();
            return;
        }

        var pt = e.GetPosition(_canvas);
        double cx = _dims.WindowW * 0.5;
        double cy = _dims.PetCenterY;
        double dist = Math.Sqrt((pt.X - cx) * (pt.X - cx) + (pt.Y - cy) * (pt.Y - cy));
        bool near = dist <= _dims.HitRadius + 10.0;
        _pointerNear = near;
        _lookPoint = new Point((pt.X - cx) * 1.15, (pt.Y - cy) * 1.15);
        _canvas.Cursor = near ? Cursors.Hand : Cursors.Arrow;

        if (near)
        {
            if (_hoverDetector.RecordMove(pt.X, pt.Y, _clock.Elapsed.TotalSeconds))
            {
                PetActionRequested?.Invoke(PetActionKind.PetStroke);
            }
            WakeHighFps();
        }
        else
        {
            _hoverDetector.Reset();
        }
    }

    private void HandleCanvasMouseUp(MouseButtonEventArgs e)
    {
        if (_closed) return;
        if (_externalDrag || _dragging)
        {
            FinishDrag();
            e.Handled = true;
            return;
        }
        if (!_leftPressed) return;

        _leftPressed = false;
        _pet.Spread = 0;
        if (_canvas.IsMouseCaptured) _canvas.ReleaseMouseCapture();

        // 非拖拽左键松手触发戳戳互动（支持快速连击；视觉反应统一由宿主 TriggerPetAction 驱动，避免双发跳态）
        PetActionRequested?.Invoke(PetActionKind.Poke);
        WakeHighFps();
        e.Handled = true;
    }

    private void HandleCanvasMouseLeave()
    {
        if (_dragging || _externalDrag || _leftPressed) return;
        _pointerNear = false;
        _hoverDetector.Reset();
        _canvas.Cursor = Cursors.Arrow;
    }

    private void HandleCanvasLostCapture()
    {
        if (_externalDrag) return; // 外部接管拖拽由帧循环 LBUTTON 状态驱动，不因失焦中断
        if (_dragging)
        {
            FinishDrag();
            return;
        }
        if (_leftPressed)
        {
            _leftPressed = false;
            _pet.Spread = 0;
            _canvas.InvalidateVisual();
        }
    }

    private void HandleCanvasRightUp(MouseButtonEventArgs e)
    {
        if (_closed || _dragging || _externalDrag) return;
        OpenPetContextMenu();
        e.Handled = true;
    }

    private bool IsPetInDockBackZone(double petCenterPhysX, double petCenterPhysY, double scale)
    {
        var capPhys = _getCapsuleScreenRectPhys();
        if (!capPhys.IsValid) return false;
        double s = Math.Max(0.1, scale);
        var capDip = new DockRect(capPhys.Left / s, capPhys.Top / s, capPhys.Width / s, capPhys.Height / s);
        return DesktopPetPolicy.IsInDockBackZone(petCenterPhysX / s, petCenterPhysY / s, capDip);
    }

    private void UpdateDragFromCursor()
    {
        if (_inDragPos) return;
        if (!GetCursorPos(out var curPhys)) return;
        _inDragPos = true;
        try
        {
            // 对齐 IslandWindow.MoveDockToCurrentCursor：拖拽期按窗口当前真实 WPF DPI 换算物理外框，
            // 跨屏触发 OnDpiChanged 后自动按新 DPI 重锚，杜绝跨异构双屏半截裁切与瞬移。
            double scale = Math.Max(0.1, WindowWpfDpiScale);
            IntPtr hwnd = new WindowInteropHelper(this).Handle;
            int pw = Math.Max(1, (int)Math.Round(_dims.WindowW * scale));
            int ph = Math.Max(1, (int)Math.Round(_dims.WindowH * scale));
            int px = (int)Math.Round(curPhys.X - _dragGrabOffset.X * scale);
            int py = (int)Math.Round(curPhys.Y - _dragGrabOffset.Y * scale);

            if (hwnd != IntPtr.Zero)
            {
                SetWindowPos(hwnd, IntPtr.Zero, px, py, pw, ph, SWP_NOZORDER | SWP_NOACTIVATE);
                scale = Math.Max(0.1, WindowWpfDpiScale);
                _winLeftDip = px / scale;
                _winTopDip = py / scale;
                _winWidthDip = pw / scale;
                _winHeightDip = ph / scale;
            }
            else
            {
                SetWindowBoundsDip(px / scale, py / scale, _dims.WindowW, _dims.WindowH, scale);
            }

            double petCenterPhysX = px + _dims.WindowW * 0.5 * scale;
            double petCenterPhysY = py + _dims.PetCenterY * scale;
            _inDockBackZone = IsPetInDockBackZone(petCenterPhysX, petCenterPhysY, scale);
            _lookPoint = new Point(0, 0);
            _canvas.InvalidateVisual();
        }
        finally
        {
            _inDragPos = false;
        }
    }

    private void FinishDrag()
    {
        bool wasInDockBack = _inDockBackZone;
        _externalDrag = false;
        _dragging = false;
        _leftPressed = false;
        _inDockBackZone = false;
        _pet.Spread = 0;
        if (_canvas.IsMouseCaptured) _canvas.ReleaseMouseCapture();

        double winScale = Math.Max(0.1, WindowWpfDpiScale);
        double winLeftPhys = _winLeftDip * winScale;
        double winTopPhys = _winTopDip * winScale;
        double petCenterPhysX = winLeftPhys + _dims.WindowW * 0.5 * winScale;
        double petCenterPhysY = winTopPhys + _dims.PetCenterY * winScale;
        if (wasInDockBack || IsPetInDockBackZone(petCenterPhysX, petCenterPhysY, winScale))
        {
            DockBackRequested?.Invoke();
            return;
        }

        var centerPhys = new POINT
        {
            X = (int)Math.Round(petCenterPhysX),
            Y = (int)Math.Round(petCenterPhysY),
        };
        IntPtr mon = MonitorFromPoint(centerPhys, MONITOR_DEFAULTTONEAREST);
        if (mon != IntPtr.Zero)
        {
            _targetMonitor = mon;
            _dpiScale = ReadMonitorDpiScale(mon);
        }

        double monScale = Math.Max(0.1, ReadMonitorDpiScale(_targetMonitor));
        var work = GetMonitorWorkAreaDip(_targetMonitor);
        double rawLeftMonDip = winLeftPhys / monScale;
        double rawTopMonDip = winTopPhys / monScale;
        var placed = DesktopPetPolicy.SnapFromDrag(rawLeftMonDip, rawTopMonDip, work, _dims);
        _normX = placed.NormX;
        _normY = placed.NormY;
        _screenBounds = FormatMonitorBounds(_targetMonitor);
        SetWindowBoundsDip(placed.Left, placed.Top, _dims.WindowW, _dims.WindowH, monScale);
        PlacementCommitted?.Invoke(_normX, _normY, _screenBounds);
        _canvas.InvalidateVisual();
    }

    private void CancelDragToLastPlacement()
    {
        _externalDrag = false;
        _dragging = false;
        _leftPressed = false;
        _inDockBackZone = false;
        _pet.Spread = 0;
        if (_canvas.IsMouseCaptured) _canvas.ReleaseMouseCapture();
        RestorePlacementFromSettings();
        _canvas.InvalidateVisual();
    }

    // ---------- 右键菜单（实时同步主题与四语言） ----------

    private void OpenPetContextMenu()
    {
        var menu = new ContextMenu();

        menu.Items.Add(MakeItem("摸摸头", () => { PetActionRequested?.Invoke(PetActionKind.PetStroke); WakeHighFps(); }));
        menu.Items.Add(MakeItem("投喂零食", () => { PetActionRequested?.Invoke(PetActionKind.Feed); WakeHighFps(); }));
        menu.Items.Add(MakeItem("逗一逗", () => { PetActionRequested?.Invoke(PetActionKind.Play); WakeHighFps(); }));
        menu.Items.Add(new Separator());
        menu.Items.Add(MakeItem("收回灵动岛", () => DockBackRequested?.Invoke()));
        menu.Items.Add(MakeItem("打开宠物伙伴", () => OpenCompanionRequested?.Invoke()));
        menu.Items.Add(new Separator());

        var sizeMenu = new MenuItem { Header = "大小" };
        foreach (string sz in new[] { "small", "medium", "large" })
        {
            string sId = sz;
            var mi = MakeItem(DesktopPetPolicy.GetSizeLabel(sId), () => SizeSelected?.Invoke(sId));
            mi.IsChecked = string.Equals(_sizeId, sId, StringComparison.Ordinal);
            sizeMenu.Items.Add(mi);
        }
        menu.Items.Add(sizeMenu);

        var strollItem = MakeItem("偶尔散步", () => StrollToggled?.Invoke(!_strollEnabled));
        strollItem.IsChecked = _strollEnabled;
        menu.Items.Add(strollItem);

        var topItem = MakeItem("始终置顶", () => AlwaysOnTopToggled?.Invoke(!_alwaysOnTop));
        topItem.IsChecked = _alwaysOnTop;
        menu.Items.Add(topItem);

        menu.Items.Add(new Separator());

        var styleMenu = new MenuItem { Header = "小形象款式" };
        foreach (var (id, label) in StyleChoices)
        {
            string sid = id;
            var mi = MakeItem(label, () => StyleSelected?.Invoke(sid));
            mi.IsChecked = string.Equals(_pet.Style, sid, StringComparison.Ordinal);
            styleMenu.Items.Add(mi);
        }
        menu.Items.Add(styleMenu);

        var colorMenu = new MenuItem { Header = "小形象配色" };
        foreach (var (id, label) in ColorChoices)
        {
            string cid = id;
            var mi = MakeItem(label, () => ColorSelected?.Invoke(cid));
            mi.IsChecked = string.Equals(_pet.ColorTheme, cid, StringComparison.Ordinal);
            colorMenu.Items.Add(mi);
        }
        menu.Items.Add(colorMenu);

        var accMenu = new MenuItem { Header = "小形象配饰" };
        int curLevel = Math.Max(1, _petState.Level);
        foreach (var acc in PetCompanionCatalog.Accessories)
        {
            if (!PetCompanionCatalog.IsAccessoryUnlocked(acc.Id, curLevel)) continue;
            string aid = acc.Id;
            var mi = MakeItem(acc.Label, () => AccessorySelected?.Invoke(aid));
            mi.IsChecked = string.Equals(_configuredAccessory, aid, StringComparison.OrdinalIgnoreCase);
            accMenu.Items.Add(mi);
        }
        menu.Items.Add(accMenu);

        FluentChrome.ApplyContextMenuTheme(menu, _palette);
        menu.Opened += (_, _) => _contextMenuOpen = true;
        menu.Closed += (_, _) => _contextMenuOpen = false;
        menu.PlacementTarget = _canvas;
        menu.Placement = PlacementMode.MousePoint;
        menu.IsOpen = true;
    }

    private static MenuItem MakeItem(string headerKey, Action onClick)
    {
        var mi = new MenuItem { Header = headerKey };
        mi.Click += (_, _) => onClick();
        return mi;
    }

    // ---------- 屏幕与 DPI 解析 ----------

    private void RestorePlacementFromSettings()
    {
        _targetMonitor = ResolveMonitorFromBounds(_screenBounds);
        _dpiScale = ReadMonitorDpiScale(_targetMonitor);
        var work = GetMonitorWorkAreaDip(_targetMonitor);
        var placed = DesktopPetPolicy.ResolvePlacement(_normX, _normY, work, _dims);
        _winLeftDip = placed.Left;
        _winTopDip = placed.Top;
        _winWidthDip = _dims.WindowW;
        _winHeightDip = _dims.WindowH;
        SetWindowBoundsDip(placed.Left, placed.Top, _dims.WindowW, _dims.WindowH);
    }

    private DockRect GetCurrentMonitorWorkAreaDip()
    {
        if (_targetMonitor == IntPtr.Zero)
        {
            IntPtr hwnd = new WindowInteropHelper(this).Handle;
            _targetMonitor = hwnd != IntPtr.Zero
                ? MonitorFromWindow(hwnd, MONITOR_DEFAULTTONEAREST)
                : MonitorFromPoint(new POINT { X = 0, Y = 0 }, MONITOR_DEFAULTTONEAREST);
        }
        return GetMonitorWorkAreaDip(_targetMonitor);
    }

    private DockRect GetMonitorWorkAreaDip(IntPtr hMon)
    {
        try
        {
            if (hMon == IntPtr.Zero)
                hMon = MonitorFromPoint(new POINT { X = 0, Y = 0 }, MONITOR_DEFAULTTONEAREST);
            var mi = new MONITORINFO { cbSize = (uint)Marshal.SizeOf<MONITORINFO>() };
            if (hMon != IntPtr.Zero && GetMonitorInfo(hMon, ref mi))
            {
                double scale = Math.Max(0.1, ReadMonitorDpiScale(hMon));
                return new DockRect(
                    mi.rcWork.Left / scale,
                    mi.rcWork.Top / scale,
                    (mi.rcWork.Right - mi.rcWork.Left) / scale,
                    (mi.rcWork.Bottom - mi.rcWork.Top) / scale);
            }
        }
        catch { }
        return new DockRect(0, 0, SystemParameters.WorkArea.Width, SystemParameters.WorkArea.Height);
    }

    private static IntPtr ResolveMonitorFromBounds(string? raw)
    {
        if (!string.IsNullOrWhiteSpace(raw))
        {
            string[] parts = raw.Split(',');
            if (parts.Length == 4
                && int.TryParse(parts[0].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int left)
                && int.TryParse(parts[1].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int top)
                && int.TryParse(parts[2].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int width)
                && int.TryParse(parts[3].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int height)
                && width > 0 && height > 0)
            {
                try
                {
                    var center = new POINT { X = left + width / 2, Y = top + height / 2 };
                    IntPtr mon = MonitorFromPoint(center, MONITOR_DEFAULTTONEAREST);
                    var mi = new MONITORINFO { cbSize = (uint)Marshal.SizeOf<MONITORINFO>() };
                    if (mon != IntPtr.Zero && GetMonitorInfo(mon, ref mi)
                        && mi.rcMonitor.Left == left
                        && mi.rcMonitor.Top == top
                        && (mi.rcMonitor.Right - mi.rcMonitor.Left) == width
                        && (mi.rcMonitor.Bottom - mi.rcMonitor.Top) == height)
                    {
                        return mon;
                    }
                }
                catch { }
            }
        }
        return MonitorFromPoint(new POINT { X = 0, Y = 0 }, MONITOR_DEFAULTTONEAREST);
    }

    private static string FormatMonitorBounds(IntPtr hMon)
    {
        if (hMon == IntPtr.Zero) return "";
        try
        {
            var mi = new MONITORINFO { cbSize = (uint)Marshal.SizeOf<MONITORINFO>() };
            if (GetMonitorInfo(hMon, ref mi))
            {
                int w = mi.rcMonitor.Right - mi.rcMonitor.Left;
                int h = mi.rcMonitor.Bottom - mi.rcMonitor.Top;
                if (w > 0 && h > 0)
                    return string.Create(CultureInfo.InvariantCulture, $"{mi.rcMonitor.Left},{mi.rcMonitor.Top},{w},{h}");
            }
        }
        catch { }
        return "";
    }

    private double CurrentDpiScale
    {
        get
        {
            if (_dpiScale > 0.1) return _dpiScale;
            if (_targetMonitor != IntPtr.Zero)
            {
                _dpiScale = ReadMonitorDpiScale(_targetMonitor);
                if (_dpiScale > 0.1) return _dpiScale;
            }
            try
            {
                var src = HwndSource.FromVisual(this);
                if (src?.CompositionTarget is not null)
                {
                    _dpiScale = src.CompositionTarget.TransformToDevice.M11;
                    if (_dpiScale > 0.1) return _dpiScale;
                }
            }
            catch { }
            return 1.0;
        }
    }

    private double ReadMonitorDpiScale(IntPtr hMon)
    {
        if (hMon != IntPtr.Zero)
        {
            try
            {
                if (GetDpiForMonitor(hMon, MDT_EFFECTIVE_DPI, out uint dx, out _) == 0 && dx >= 48)
                    return dx / 96.0;
            }
            catch { }
        }
        try
        {
            var src = HwndSource.FromVisual(this);
            if (src?.CompositionTarget is not null)
                return Math.Max(0.5, src.CompositionTarget.TransformToDevice.M11);
        }
        catch { }
        return 1.0;
    }

    private double WindowWpfDpiScale
    {
        get
        {
            try
            {
                var dpi = VisualTreeHelper.GetDpi(this);
                if (double.IsFinite(dpi.DpiScaleX) && dpi.DpiScaleX > 0.1)
                    return dpi.DpiScaleX;
            }
            catch { }
            return CurrentDpiScale;
        }
    }

    private void SetWindowBoundsDip(double left, double top, double width, double height, double? explicitScale = null)
    {
        double w = double.IsFinite(width) && width > 1 ? width : _dims.WindowW;
        double h = double.IsFinite(height) && height > 1 ? height : _dims.WindowH;
        double l = double.IsFinite(left) ? left : 0;
        double t = double.IsFinite(top) ? top : 0;

        IntPtr hwnd = new WindowInteropHelper(this).Handle;
        double scale = explicitScale is > 0.1 ? explicitScale.Value : CurrentDpiScale;
        if (hwnd != IntPtr.Zero && scale > 0.1)
        {
            int px = (int)Math.Round(l * scale);
            int py = (int)Math.Round(t * scale);
            int pw = Math.Max(1, (int)Math.Round(w * scale));
            int ph = Math.Max(1, (int)Math.Round(h * scale));
            _winLeftDip = px / scale;
            _winTopDip = py / scale;
            _winWidthDip = pw / scale;
            _winHeightDip = ph / scale;
            if (SetWindowPos(hwnd, IntPtr.Zero, px, py, pw, ph, SWP_NOZORDER | SWP_NOACTIVATE))
                return;
        }

        _winLeftDip = l;
        _winTopDip = t;
        _winWidthDip = w;
        _winHeightDip = h;
        Width = w;
        Height = h;
        Left = l;
        Top = t;
    }

    // ---------- 纯自绘透明画布 ----------

    private sealed class PetCanvasElement : FrameworkElement
    {
        private readonly DesktopPetWindow _owner;

        public PetCanvasElement(DesktopPetWindow owner)
        {
            _owner = owner;
            SnapsToDevicePixels = true;
            MouseLeftButtonDown += (_, e) => _owner.HandleCanvasMouseDown(e);
            MouseMove += (_, e) => _owner.HandleCanvasMouseMove(e);
            MouseLeftButtonUp += (_, e) => _owner.HandleCanvasMouseUp(e);
            MouseLeave += (_, _) => _owner.HandleCanvasMouseLeave();
            LostMouseCapture += (_, _) => _owner.HandleCanvasLostCapture();
            MouseRightButtonUp += (_, e) => _owner.HandleCanvasRightUp(e);
        }

        protected override void OnRender(DrawingContext dc)
        {
            var dims = _owner._dims;
            double W = ActualWidth > 1 ? ActualWidth : dims.WindowW;
            double H = ActualHeight > 1 ? ActualHeight : dims.WindowH;
            double ppd = VisualTreeHelper.GetDpi(this).PixelsPerDip;
            if (!double.IsFinite(ppd) || ppd <= 0) ppd = 1.0;

            var pal = _owner._palette;
            double cx = W * 0.5;
            double cy = dims.PetCenterY;

            // 1. 轮廓内极低透明度命中区（alpha=1 冻结画刷，人眼不可见但绝不穿漏点击/拖拽）
            dc.DrawEllipse(FrozenHitTestBrush, null, new Point(cx, cy), dims.HitRadius, dims.HitRadius);

            // 2. 拖入灵动岛胶囊磁吸收回区时的发光强调环
            bool dockBackHighlight = (_owner._dragging || _owner._externalDrag) && _owner._inDockBackZone;
            if (dockBackHighlight)
            {
                double ringR = Math.Max(16, dims.HitRadius * 0.94);
                dc.DrawEllipse(
                    RenderKit.Faint(pal.Accent, 0.16),
                    RenderKit.PenOf(pal.Accent, 1.8, 0.92),
                    new Point(cx, cy), ringR, ringR);
            }

            // 3. 实时透明发光小宠（带散步轻晃步态与朝向视线）
            var look = _owner.EffectiveLookPoint();
            bool near = _owner._pointerNear || _owner._dragging || _owner._externalDrag;
            _owner._pet.Draw(dc, cx, cy + _owner._lastStrollStep.StepBobY, dims.PetScale, 1.0, look, near);

            // 4. 下方磁吸收回提示胶囊 或 1.5s 瞬态情绪气泡（空闲期零绘制）
            if (dockBackHighlight)
            {
                string dockText = I18n.T("松手收回灵动岛");
                var ft = RenderKit.Trimmed(dockText, 9.5, pal.Text, Math.Max(40, W - 18), true, ppd);
                double pw = Math.Clamp(ft.WidthIncludingTrailingWhitespace + 16, 56, Math.Max(56, W - 4));
                const double ph = 20;
                double py = Math.Min(H - ph - 2, cy + dims.HitRadius * 0.68 + 4);
                var pill = RenderKit.SafeRect(cx - pw * 0.5, py, pw, ph);
                double r = pal.SquareCorners ? 3 : ph * 0.5;
                dc.DrawRoundedRectangle(
                    RenderKit.Faint(pal.Surface, 0.94),
                    RenderKit.PenOf(pal.Accent, 1.1, 0.90),
                    pill, r, r);
                dc.DrawText(ft, new Point(
                    pill.X + (pill.Width - ft.WidthIncludingTrailingWhitespace) * 0.5,
                    pill.Y + (pill.Height - ft.Height) * 0.5 - 0.3));
            }
            else if (_owner._petBubbleEnabled
                     && _owner._petState.Bubble.Active
                     && !string.IsNullOrWhiteSpace(_owner._petState.Bubble.Text))
            {
                double bAlpha = Math.Clamp(_owner._petState.Bubble.RemainingSeconds / 0.25, 0.0, 1.0);
                if (bAlpha > 0.02)
                {
                    var textCol = Color.FromArgb((byte)(255 * bAlpha), pal.Text.R, pal.Text.G, pal.Text.B);
                    var ft = RenderKit.Trimmed(I18n.T(_owner._petState.Bubble.Text), 9.2, textCol, Math.Max(40, W - 18), true, ppd);
                    double bw = Math.Clamp(ft.WidthIncludingTrailingWhitespace + 16, 44, Math.Max(44, W - 4));
                    const double bh = 19;
                    double by = Math.Min(H - bh - 2, cy + dims.HitRadius * 0.68 + 4);
                    var rect = RenderKit.SafeRect(cx - bw * 0.5, by, bw, bh);
                    double r = pal.SquareCorners ? 3 : bh * 0.5;
                    dc.DrawRoundedRectangle(
                        RenderKit.Faint(pal.Surface, 0.92 * bAlpha),
                        RenderKit.PenOf(pal.Accent, 0.85, 0.55 * bAlpha),
                        rect, r, r);
                    dc.DrawText(ft, new Point(
                        rect.X + (rect.Width - ft.WidthIncludingTrailingWhitespace) * 0.5,
                        rect.Y + (rect.Height - ft.Height) * 0.5 - 0.3));
                }
            }
        }
    }

    // ---------- Win32 P/Invoke ----------

    private const int GWL_EXSTYLE = -20;
    private const long WS_EX_TOOLWINDOW = 0x00000080L;
    private const long WS_EX_LAYERED = 0x00080000L;
    private const long WS_EX_NOACTIVATE = 0x08000000L;
    private const uint WDA_NONE = 0x00000000;
    private const uint WDA_EXCLUDEFROMCAPTURE = 0x00000011;
    private const uint SWP_NOZORDER = 0x0004;
    private const uint SWP_NOACTIVATE = 0x0010;
    private const uint MONITOR_DEFAULTTONEAREST = 2;
    private const int MDT_EFFECTIVE_DPI = 0;
    private const int VK_LBUTTON = 0x01;
    private const int VK_RBUTTON = 0x02;
    private const int VK_ESCAPE = 0x1B;
    private const int SM_SWAPBUTTON = 23;
    private const int WM_DISPLAYCHANGE = 0x007E;

    private static bool IsPrimaryMouseButtonDown()
        => (GetAsyncKeyState(GetSystemMetrics(SM_SWAPBUTTON) != 0 ? VK_RBUTTON : VK_LBUTTON) & 0x8000) != 0;

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int X; public int Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MONITORINFO
    {
        public uint cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public uint dwFlags;
    }

    private static IntPtr GetWindowLongPtr(IntPtr hWnd, int nIndex)
        => IntPtr.Size == 8 ? GetWindowLongPtr64(hWnd, nIndex) : new IntPtr(GetWindowLong32(hWnd, nIndex));

    private static IntPtr SetWindowLongPtr(IntPtr hWnd, int nIndex, IntPtr dwNewLong)
        => IntPtr.Size == 8 ? SetWindowLongPtr64(hWnd, nIndex, dwNewLong) : new IntPtr(SetWindowLong32(hWnd, nIndex, dwNewLong.ToInt32()));

    [DllImport("user32.dll", EntryPoint = "GetWindowLong")]
    private static extern int GetWindowLong32(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtr")]
    private static extern IntPtr GetWindowLongPtr64(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "SetWindowLong")]
    private static extern int SetWindowLong32(IntPtr hWnd, int nIndex, int dwNewLong);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtr")]
    private static extern IntPtr SetWindowLongPtr64(IntPtr hWnd, int nIndex, IntPtr dwNewLong);

    [DllImport("user32.dll")]
    private static extern bool SetWindowDisplayAffinity(IntPtr hWnd, uint dwAffinity);

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out POINT lpPoint);

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int vKey);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int nIndex);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromPoint(POINT pt, uint dwFlags);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint dwFlags);

    [DllImport("user32.dll")]
    private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFO lpmi);

    [DllImport("shcore.dll")]
    private static extern int GetDpiForMonitor(IntPtr hmonitor, int dpiType, out uint dpiX, out uint dpiY);
}
