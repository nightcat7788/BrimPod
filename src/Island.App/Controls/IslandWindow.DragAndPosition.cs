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

public partial class IslandWindow
{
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
}
