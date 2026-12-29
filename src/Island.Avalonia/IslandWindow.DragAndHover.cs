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

public sealed partial class IslandWindow
{
    private void InitKeyboardAndPointer()
    {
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

        // 悬停开/关防抖（150ms 开 / 350ms 关）：同一个计时器反复复用
        _hoverTimer.Tick += OnHoverTick;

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
    }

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

}
