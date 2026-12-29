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

    // ---------- 小形象 ⇄ 信息胶囊 自动轮换（参考 BrimDeck 刘海轮播） ----------

    private void StartPetCycle()
    {
        _cycleTimer.Stop();
        if (_settings.PetDetached || _settings.PetHoverOnly || !_settings.AutoCycleViews) return;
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
        if (_settings.PetDetached || _settings.PetHoverOnly || !_settings.AutoCycleViews) { _cycleTimer.Stop(); return; }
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
}
