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
    private void InitPetAndCountdown()
    {
        _imeWatcher.Changed += ev => Dispatcher.UIThread.Post(() =>
        {
            ShowTransientToast(ev, durationMs: 1500);
            if (_settings.PetContextReactEnabled)
                TriggerPetAction(PetActionKind.ImeSwitch);
        });
        InitMacAiQuota();
        try { _petStore.LoadInto(_petEngine); }
        catch (Exception ex) { Console.Error.WriteLine($"[pet] load failed: {ex.Message}"); }
        _petEngine.StateChanged += SchedulePetSave;
        _canvas.PetActionRequested += kind => TriggerPetAction(kind);
        _canvas.PetAccessorySelected += SetPetAccessory;
        _canvas.PetStyleSelected += SetPetStyle;
        _canvas.PetColorSelected += SetPetColor;
        _canvas.PetSubViewChanged += () => { UpdateDemand(); WakeFrame(); };
        _canvas.PetDetachToggleRequested += detach => SetPetDetached(detach, showWelcomeBack: !detach);
        _canvas.DetachPetDragRequested += canvasPos =>
        {
            var screenCur = new Point(Position.X + canvasPos.X, Position.Y + canvasPos.Y);
            BeginExternalPetDragHandoff(screenCur, _petStagePointer);
        };
        _canvas.CountdownStartMinutesRequested += StartCountdownMinutes;
        _canvas.CountdownTogglePauseRequested += ToggleCountdownPause;
        _canvas.CountdownResetRequested += ResetCountdown;
        _canvas.CountdownAcknowledgeRequested += AcknowledgeCountdown;
        _canvas.CountdownRestartRequested += RestartCountdown;

        // 弹簧初值按初始视图尺寸直接到位（否则从 550 宽慢慢收缩）
        var s0 = ViewSize(_canvas.View);
        _bodyW.Snap(s0.W); _bodyH.Snap(s0.H);
    }

    private void InitSecondTickAndCycle()
    {
        // 秒级心跳：仅在时钟胶囊（秒进环/秒数跳动）或展开态顶栏分钟变化时标脏，
        // 避免收起态 combo/ai/media/pet 或展开态静态面板每秒无谓重绘。
        int lastClockMinute = -1;
        _tick.Tick += (_, _) =>
        {
            int min = DateTime.Now.Minute;
            if (!_expanded && _canvas.View == "clock")
            {
                lastClockMinute = min;
                _canvas.MarkDirty();
            }
            else if (min != lastClockMinute)
            {
                lastClockMinute = min;
                if (_expanded || _canvas.View is "combo" or "dash")
                    _canvas.MarkDirty();
            }

            // 倒计时状态机轮询：Idle / Paused / 已展示到期横幅时零额外渲染与唤醒开销
            var cdState = _countdown.State;
            if (cdState == CountdownState.Running || (cdState == CountdownState.Finished && !_canvas.Countdown.IsFinished))
            {
                var cdSnap = _countdown.PollTick();
                _canvas.Countdown = cdSnap;
                if (cdSnap.JustFinished)
                {
                    Haptics.Alignment();
                    TriggerPetAction(PetActionKind.CountdownDone);
                    RefreshCollapsedWidth();
                    _canvas.MarkDirty();
                    WakeFrame();
                }
                else if (cdSnap.IsRunning)
                {
                    if (!_expanded)
                    {
                        double want = ViewSize(_canvas.View).W;
                        if (Math.Abs(want - _bodyW.Target) > 1.5)
                            _bodyW.To(want + (_hoverGrow ? HoverGrowW : 0), null, SpringHoverRatio);
                        _canvas.MarkDirty();
                    }
                    else if (_canvas.Page == "monitor")
                    {
                        _canvas.MarkDirty();
                    }
                }
            }

            // 宠物伙伴每秒同步陪伴分钟数、情境与气泡状态（复用现有 _tick，零新增计时器）
            SyncPetCompanionState(updateContext: true);
            _desktopPetWindow?.PollFullscreenOcclusion();
        };
        _tick.Start();

        // pet 10s → 信息胶囊 30s 轮换（与 Windows 版一致）
        // 注意：必须显式 Normal 优先级——默认 Background 会被 60fps 渲染循环饿死
        _cycleTimer.Tick += (_, _) => CycleCompact();
        StartPetCycle();

    }

    private bool IsImeToastSuppressed()
    {
        if (!IsVisible) return true;
        if (_hideFullscreen && _alwaysOnTop && OperatingSystem.IsMacOS()
            && TryGetNativeWindowHandle(this, out var h)
            && MacImeWatcher.IsWindowOccluded(h))
            return true;
        return false;
    }

    private void ShowTransientToast(TransientToastEvent ev, int durationMs = 1500)
    {
        if (_expanded) return;
        _canvas.TransientToast = ev;
        _canvas.MarkDirty();
        WakeFrame();
        if (_toastClearTimer is null)
        {
            _toastClearTimer = new DispatcherTimer(DispatcherPriority.Normal);
            _toastClearTimer.Tick += (_, _) =>
            {
                _toastClearTimer.Stop();
                _canvas.TransientToast = null;
                _canvas.MarkDirty();
                WakeFrame();
            };
        }
        _toastClearTimer.Stop();
        _toastClearTimer.Interval = TimeSpan.FromMilliseconds(Math.Clamp(durationMs, 800, 6000));
        _toastClearTimer.Start();
    }

    // ---------- 倒计时 / 番茄钟控制 ----------
    private void StartCountdownMinutes(int minutes)
    {
        int clamped = Math.Clamp(minutes, CountdownTimerEngine.MinPresetMinutes, CountdownTimerEngine.MaxPresetMinutes);
        if (!_countdown.StartMinutes(clamped)) return;
        UpdateSetting(s => s.LastTimerMinutes = clamped);
        _canvas.Countdown = _countdown.GetSnapshot();
        SyncPetCompanionState(updateContext: true);
        RefreshCollapsedWidth();
        _canvas.MarkDirty();
        WakeFrame();
    }

    private void ToggleCountdownPause()
    {
        if (!_countdown.TogglePauseResume()) return;
        _canvas.Countdown = _countdown.GetSnapshot();
        SyncPetCompanionState(updateContext: true);
        _canvas.MarkDirty();
        WakeFrame();
    }

    private void ResetCountdown()
    {
        _canvas.Countdown = _countdown.Reset();
        SyncPetCompanionState(updateContext: true);
        RefreshCollapsedWidth();
        _canvas.MarkDirty();
        WakeFrame();
    }

    private void AcknowledgeCountdown()
    {
        _canvas.Countdown = _countdown.Acknowledge();
        SyncPetCompanionState(updateContext: true);
        RefreshCollapsedWidth();
        _canvas.MarkDirty();
        WakeFrame();
    }

    private void RestartCountdown()
    {
        _canvas.Countdown = _countdown.RestartLast();
        SyncPetCompanionState(updateContext: true);
        RefreshCollapsedWidth();
        _canvas.MarkDirty();
        WakeFrame();
    }

    // ---------- 虚拟宠物伙伴情境、互动与持久化 ----------
    private PetContextInput BuildPetContextInput()
    {
        var snap = _lastMonitorSnapshot ?? _canvas.Snapshot;
        int? battPct = snap?.BatteryPercent is double bp ? (int)Math.Round(bp) : null;
        bool battCharging = snap?.BatteryCharging ?? false;
        var cd = _countdown.GetSnapshot();
        return new PetContextInput(
            CpuTemp: snap?.CpuTemp,
            DiskActive: OperatingSystem.IsMacOS() ? 0 : (snap?.DiskUsagePercent ?? 0),
            IsMediaPlaying: _canvas.Media.IsPlaying,
            IsCountdownRunning: cd.IsRunning,
            IsCountdownFinished: cd.IsFinished,
            BatteryPercent: battPct,
            IsBatteryCharging: battCharging,
            HourOfDay: DateTime.Now.Hour);
    }

    private void SyncPetCompanionState(bool updateContext)
    {
        string acc = _settings.PetAccessory;
        bool bubbleOn = _settings.PetBubbleEnabled;
        var state = updateContext
            ? _petEngine.UpdateContext(BuildPetContextInput(), _settings.PetContextReactEnabled, bubbleOn, acc)
            : _petEngine.GetSnapshot(bubbleOn, acc);
        _canvas.ConfiguredPetAccessory = acc;
        _canvas.PetBubbleSuppressed = IsImeToastSuppressed();
        _canvas.PetState = state;
        SyncDesktopPetState(state);
        if (state.Bubble.Active != _petBubbleWasActive)
        {
            _petBubbleWasActive = state.Bubble.Active;
            _canvas.MarkDirty();
            WakeFrame();
        }
    }

    private void TriggerPetAction(PetActionKind kind)
    {
        bool isContextEvent = kind is PetActionKind.ClipboardCopy or PetActionKind.ImeSwitch or PetActionKind.BatteryPlugged;
        if (isContextEvent && !_settings.PetContextReactEnabled) return;

        _petEngine.TriggerAction(kind);
        string? reactKind = kind switch
        {
            PetActionKind.Poke => "surprise",
            PetActionKind.PetStroke => "purr",
            PetActionKind.Feed => "feed",
            PetActionKind.Play => "play",
            PetActionKind.ClipboardCopy or PetActionKind.ImeSwitch when _settings.PetContextReactEnabled => "peek",
            PetActionKind.CountdownDone when _settings.PetContextReactEnabled => "play",
            _ => null,
        };
        if (reactKind is not null)
        {
            _canvas.Pet.React(reactKind);
            _desktopPetWindow?.React(reactKind);
        }
        SyncPetCompanionState(updateContext: false);
        _canvas.MarkDirty();
        WakeFrame();
    }

    private void SchedulePetSave()
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (_petSaveTimer is null)
            {
                _petSaveTimer = new DispatcherTimer(DispatcherPriority.Background)
                {
                    Interval = TimeSpan.FromMilliseconds(1500),
                };
                _petSaveTimer.Tick += (_, _) =>
                {
                    _petSaveTimer.Stop();
                    _ = _petStore.SaveAsync(_petEngine);
                };
            }
            _petSaveTimer.Stop();
            _petSaveTimer.Start();
        });
    }

    private void SetPetStyle(string st)
    {
        _canvas.Pet.Style = st;
        _canvas.MarkDirty();
        UpdateSetting(s => s.PetStyle = st);
        SyncDesktopPetState();
    }

    private void SetPetColor(string c)
    {
        _canvas.Pet.ColorTheme = c;
        _canvas.MarkDirty();
        UpdateSetting(s => s.PetColor = c);
        SyncDesktopPetState();
    }

    private void SetPetAccessory(string accessory)
    {
        string norm = Array.IndexOf(Island.App.Services.Settings.PetAccessoryValues, accessory) >= 0 ? accessory : "auto";
        _settings.PetAccessory = norm;
        UpdateSetting(s => s.PetAccessory = norm);
        SyncPetCompanionState(updateContext: false);
        _canvas.MarkDirty();
        WakeFrame();
    }

    private void SetPetBubbleEnabled(bool enabled)
    {
        _settings.PetBubbleEnabled = enabled;
        UpdateSetting(s => s.PetBubbleEnabled = enabled);
        SyncPetCompanionState(updateContext: false);
        _canvas.MarkDirty();
        WakeFrame();
    }

    private void SetPetContextReactEnabled(bool enabled)
    {
        _settings.PetContextReactEnabled = enabled;
        UpdateSetting(s => s.PetContextReactEnabled = enabled);
        SyncPetCompanionState(updateContext: true);
        UpdateDemand();
        _canvas.MarkDirty();
        WakeFrame();
    }

    // ---------- 桌面独立悬浮宠物生命周期与磁吸收回 ----------

    private DockRect GetCapsuleScreenRect()
    {
        // 展开态或收起弹簧尚未落定时，按收起态目标胶囊尺寸与停靠锚点计算磁吸区，
        // 防止把 560×455 的展开面板当成磁吸收回区而误吸刚拖出的桌面宠。
        if (_expanded || !_bodyW.AtRest || !_bodyH.AtRest)
        {
            string compactView = DesktopPetPolicy.ResolveEffectiveCompactView(_canvas.View, _lastNonPetCompactView, _petDetached);
            var compactSize = ViewSizeRaw(compactView);
            var anchored = ComputeAnchoredPosition(compactSize.W, compactSize.H);
            double cw = Math.Max(40, compactSize.W);
            double ch = Math.Max(24, compactSize.H);
            return new DockRect(anchored.X + (WinW - cw) * 0.5, anchored.Y, cw, ch);
        }
        var body = _canvas.BodyRect;
        if (body.Width > 1 && body.Height > 1)
            return new DockRect(Position.X + body.X, Position.Y + body.Y, body.Width, body.Height);
        double w = Math.Max(40, _bodyW.Value > 1 ? _bodyW.Value : _bodyW.Target);
        double h = Math.Max(24, _bodyH.Value > 1 ? _bodyH.Value : _bodyH.Target);
        return new DockRect(Position.X + (WinW - w) * 0.5, Position.Y, w, h);
    }

    private void SyncDesktopPetState(PetStateSnapshot? stateOverride = null)
    {
        if (_desktopPetWindow is null) return;
        var st = stateOverride ?? _canvas.PetState;
        _desktopPetWindow.SyncState(
            st,
            _canvas.Palette,
            _canvas.Pet.Style,
            _canvas.Pet.ColorTheme,
            _canvas.Snapshot?.CpuTemp,
            OperatingSystem.IsMacOS() ? 0 : (_canvas.Snapshot?.DiskUsagePercent ?? 0),
            _settings.PetBubbleEnabled);
    }

    private void SetPetDetached(bool detached, Point? dragCursorScreen = null, bool showWelcomeBack = false, bool fromSettings = false)
    {
        // 遵守 [ui/shared-settings-early-return]：不因 _settings.PetDetached 已被设置页改写而早退跳过窗口启停
        _settings.PetDetached = detached;
        UpdateSetting(s => s.PetDetached = detached);
        _petDetached = detached;
        _canvas.PetDetached = detached;

        if (detached)
        {
            _preDetachCompactView = _canvas.View;
            _cycleTimer.Stop();
            string eff = DesktopPetPolicy.ResolveEffectiveCompactView(_canvas.View, _lastNonPetCompactView, petDetached: true);
            if (!string.Equals(_canvas.View, eff, StringComparison.Ordinal))
                SetView(eff);

            if (_desktopPetWindow is null)
            {
                _desktopPetWindow = CreateDesktopPetWindow();
                SyncDesktopPetState();
                if (dragCursorScreen is { } cur)
                {
                    // 先预设外部拖拽态与光标落位再 Show()，消除 Opened 读旧坐标闪帧
                    _desktopPetWindow.BeginExternalDrag(cur);
                    _desktopPetWindow.Show();
                }
                else
                {
                    _desktopPetWindow.ApplySavedPlacement(_settings.DesktopPetPosX, _settings.DesktopPetPosY, _settings.DesktopPetScreenBounds);
                    _desktopPetWindow.Show();
                }
            }
            else
            {
                SyncDesktopPetState();
                if (dragCursorScreen is { } cur) _desktopPetWindow.BeginExternalDrag(cur);
                if (!_desktopPetWindow.IsVisible) _desktopPetWindow.Show();
            }

            _desktopPetWindow.PollFullscreenOcclusion();
        }
        else
        {
            ReleaseExternalPetDragPointer();
            _externalPetDragActive = false;
            var old = _desktopPetWindow;
            _desktopPetWindow = null;
            if (old is not null)
            {
                try { old.Close(); } catch { }
            }

            if (_petHoverOnly || showWelcomeBack || string.Equals(_preDetachCompactView, "pet", StringComparison.OrdinalIgnoreCase))
            {
                SetView("pet");
            }
            else
            {
                StartPetCycle();
            }

            if (showWelcomeBack)
            {
                _petEngine.TriggerAction(PetActionKind.PetStroke, customHint: "欢迎回来 ♥");
                _canvas.Pet.React("purr");
                SyncPetCompanionState(updateContext: false);
            }
        }

        UpdateDemand();
        _canvas.MarkDirty();
        WakeFrame();
        if (!fromSettings) _settingsWin?.RebuildUi();
    }

    private DesktopPetWindow CreateDesktopPetWindow()
    {
        var host = new DesktopPetWindow.Host
        {
            GetCapsuleScreenRect = GetCapsuleScreenRect,
            TriggerPetAction = TriggerPetAction,
            DockBackRequested = () => SetPetDetached(false, showWelcomeBack: true),
            OpenPetCompanion = () =>
            {
                UserPickedPage("monitor");
                _canvas.OpenPetSubView();
                SetExpanded(true);
                Activate();
            },
            SavePlacement = (nx, ny, bounds) =>
            {
                double cx = double.IsFinite(nx) ? Math.Clamp(nx, 0.0, 1.0) : DesktopPetPolicy.DefaultPosX;
                double cy = double.IsFinite(ny) ? Math.Clamp(ny, 0.0, 1.0) : DesktopPetPolicy.DefaultPosY;
                UpdateSetting(s =>
                {
                    s.DesktopPetPosX = cx;
                    s.DesktopPetPosY = cy;
                    s.DesktopPetScreenBounds = bounds ?? "";
                });
            },
            SetSize = sz => SetDesktopPetSize(sz),
            SetStroll = on => SetDesktopPetStroll(on),
            SetAlwaysOnTop = on => SetDesktopPetAlwaysOnTop(on),
            SetPetStyle = SetPetStyle,
            SetPetColor = SetPetColor,
            SetPetAccessory = SetPetAccessory,
            GetConfiguredAccessory = () => _settings.PetAccessory,
            GetPetBubbleEnabled = () => _settings.PetBubbleEnabled,
        };
        return new DesktopPetWindow(
            host,
            _canvas.Palette,
            _settings.DesktopPetSize,
            _settings.DesktopPetStroll,
            _settings.DesktopPetAlwaysOnTop,
            _hideFullscreen,
            _hideInScreenshots);
    }

    private void SetDesktopPetSize(string size, bool fromSettings = false)
    {
        string norm = DesktopPetPolicy.NormalizeSize(size);
        _settings.DesktopPetSize = norm;
        UpdateSetting(s => s.DesktopPetSize = norm);
        _desktopPetWindow?.ApplyAppearance(norm, _settings.DesktopPetStroll, _settings.DesktopPetAlwaysOnTop, _hideFullscreen, _hideInScreenshots);
        if (!fromSettings) _settingsWin?.RebuildUi();
    }

    private void SetDesktopPetStroll(bool enabled, bool fromSettings = false)
    {
        _settings.DesktopPetStroll = enabled;
        UpdateSetting(s => s.DesktopPetStroll = enabled);
        _desktopPetWindow?.ApplyAppearance(_settings.DesktopPetSize, enabled, _settings.DesktopPetAlwaysOnTop, _hideFullscreen, _hideInScreenshots);
        if (!fromSettings) _settingsWin?.RebuildUi();
    }

    private void SetDesktopPetAlwaysOnTop(bool enabled, bool fromSettings = false)
    {
        _settings.DesktopPetAlwaysOnTop = enabled;
        UpdateSetting(s => s.DesktopPetAlwaysOnTop = enabled);
        _desktopPetWindow?.ApplyAppearance(_settings.DesktopPetSize, _settings.DesktopPetStroll, enabled, _hideFullscreen, _hideInScreenshots);
        if (!fromSettings) _settingsWin?.RebuildUi();
    }

    private void BeginExternalPetDragHandoff(Point screenCursorDip, IPointer? pointer)
    {
        _hoverTimer.Stop();
        _hoverOpen = false;
        _canvas.PointerNear = false;
        ApplyHoverGrow(false);
        if (_expanded)
            SetExpanded(false);

        _externalPetDragActive = true;
        _externalPetDragPointer = pointer;
        try { pointer?.Capture(_canvas); } catch { }
        Haptics.Alignment();
        SetPetDetached(true, dragCursorScreen: screenCursorDip);
    }

    private void FinishExternalPetDrag(Point screenCursorDip)
    {
        _externalPetDragActive = false;
        ReleaseExternalPetDragPointer();
        _petStagePointer = null;
        _desktopPetWindow?.EndExternalDrag(screenCursorDip);
    }

    private void CancelExternalPetDrag()
    {
        _externalPetDragActive = false;
        ReleaseExternalPetDragPointer();
        _petStagePointer = null;
        _desktopPetWindow?.CancelExternalDrag();
    }

    private void ReleaseExternalPetDragPointer()
    {
        var p = _externalPetDragPointer;
        _externalPetDragPointer = null;
        try { p?.Capture(null); } catch { }
    }

    private void CancelAltDetachCandidate()
    {
        _altDetachCandidate = false;
        var p = _altDetachPointer;
        _altDetachPointer = null;
        try { p?.Capture(null); } catch { }
        _canvas.Pet.Spread = 0;
        _canvas.MarkDirty();
    }

    private void SetImeToastEnabled(bool enabled)
    {
        // 遵守 [ui/shared-settings-early-return]：无条件同步监听器与持久化
        _imeWatcher.SetEnabled(enabled);
        if (!enabled)
        {
            _toastClearTimer?.Stop();
            _canvas.TransientToast = null;
        }
        UpdateSetting(s => s.ImeToastEnabled = enabled);
    }

    private void SetPeripheralLowBatteryPercent(int percent)
    {
        int clamped = Math.Clamp(percent, 5, 50);
        _peripheralAlerts.Reset();
        _canvas.PeripheralLowBatteryPercent = clamped;
        UpdateSetting(s => s.PeripheralLowBatteryPercent = clamped);
        _canvas.MarkDirty();
    }

    private void SetQuotaThresholds(int warningPercent, int criticalPercent)
    {
        int warn = Math.Clamp(warningPercent, 30, 95);
        int minCrit = Math.Min(99, Math.Max(50, warn + 5));
        int crit = Math.Clamp(criticalPercent, minCrit, 99);
        _quotaCriticalAlerted.Clear();
        _aiQuota.SetSeverityThresholds(warn, crit);
        UpdateSetting(s =>
        {
            s.QuotaWarningPercent = warn;
            s.QuotaCriticalPercent = crit;
        });
        SyncMacAiQuotaDisplay();
        _canvas.MarkDirty();
    }

    private bool _petHoverOnly;
    private int _petPhaseSec = PetPhaseSec;
    private int _infoPhaseSec = ComboPhaseSec;

    // ---------- 小形象 ⇄ 信息胶囊轮换 ----------
    private void StartPetCycle()
    {
        _cycleTimer.Stop();
        // 宠物已拖出到桌面、长期小形象模式或自动循环关闭 → 不轮换到 pet 相位，防止双份重复宠物
        if (_petDetached || _petHoverOnly || !_autoCycle)
        {
            Console.Error.WriteLine($"[cycle] StartPetCycle skipped: detached={_petDetached} petHoverOnly={_petHoverOnly} autoCycle={_autoCycle} (view={_canvas.View})");
            return;
        }
        if (_canvas.View is not ("pet" or "combo")) return;
        int sec = _canvas.View == "pet" ? Math.Clamp(_petPhaseSec, 3, 300) : Math.Clamp(_infoPhaseSec, 3, 300);
        _cycleTimer.Interval = TimeSpan.FromSeconds(sec);
        _cycleTimer.Start();
        Console.Error.WriteLine($"[cycle] started: view={_canvas.View} interval={sec}s");
    }

    private void CycleCompact()
    {
        if (_expanded) { StartPetCycle(); return; }
        if (_petDetached || _petHoverOnly || !_autoCycle)
        {
            _cycleTimer.Stop();
            return;
        }
        if (_canvas.View is not ("pet" or "combo")) { _cycleTimer.Stop(); return; }
        string autoNext = _canvas.View == "pet" ? "combo" : "pet";
        Console.Error.WriteLine($"[cycle] auto-change {_canvas.View} → {autoNext}");
        SetView(autoNext);
    }

    private void SetPetHoverOnlyMode(bool on)
    {
        _petHoverOnly = on;
        UpdateSetting(s => s.PetHoverOnly = on);
        if (on)
        {
            _cycleTimer.Stop();
            if (_expanded && _expandMode == "always")
            {
                _expandMode = "hover";
                UpdateSetting(s => s.ExpandMode = "hover");
                SetExpanded(false);
            }
            if (!_petDetached) SetView("pet");
        }
        else
        {
            StartPetCycle();
        }
    }

    /// <summary>
    /// 用户主动切换收起视图：落盘 CompactView。
    /// 自动循环**开启**时：只切过去，循环继续（下一拍又切走）——
    /// 用户想「一直停在这个视图」应该去关自动轮换，而不是靠这里的隐式副作用。
    /// 自动循环**关闭**时：钉死（CompactViewPinned=true），不再被自动轮换改动。
    /// 所有入口（滚轮 / 托盘菜单 / 快捷键 D）都走这里，避免只改 UI 不保存。
    /// </summary>
    private void UserPickedView(string view)
    {
        Console.Error.WriteLine($"[cycle] UserPickedView {_canvas.View} → {view}");
        SetView(view);
        if (_autoCycle)
        {
            // 循环继续：重新按新视图的时长起计时（pet 10s / combo 30s）
            StartPetCycle();
            UpdateSetting(s => { s.CompactView = view; s.CompactViewPinned = false; });
        }
        else
        {
            _viewPinned = true;
            _cycleTimer.Stop();           // 用户明确选了，且不开自动轮换 → 钉死
            UpdateSetting(s => { s.CompactView = view; s.CompactViewPinned = true; });
        }
    }

    /// <summary>用户主动切换展开页：落盘 LastPage。</summary>
    private void UserPickedPage(string page)
    {
        _canvas.Page = page;
        if (page != "monitor") ResetMonitorInteraction();
        UpdateDemand();
        UpdateExpandHeight();
        _canvas.MarkDirty();
        UpdateSetting(s => s.LastPage = page);
    }

    // ---------- 温度 / 电量告警（2026-12-08 补齐：此前 macOS 版没有告警能力）----------
    /// <summary>判定与防抖在 Core，与 Windows 版共用同一份语义。</summary>
    private readonly AlertEvaluator _alertEvaluator = new();
    private readonly PeripheralAlertEvaluator _peripheralAlerts = new();
    private readonly List<McpAlertRecord> _mcpAlerts = new(McpStateStore.MaxAlerts + 2);
    private DateTime _lastMcpSaveUtc = DateTime.MinValue;
    private McpHardwareStatus? _lastMcpHardware;
    private MonitorSnapshot? _lastMonitorSnapshot;
    private long _mcpSaveSeq;

    private void MaybePersistMcpState(MonitorSnapshot? s, bool force)
    {
        if (!_settings.McpEnabled || s is null) return;
        var nowUtc = DateTime.UtcNow;
        if (!force && (nowUtc - _lastMcpSaveUtc).TotalSeconds < 5) return;
        _lastMcpSaveUtc = nowUtc;

        var hw = McpStateStore.MergeHardware(_lastMcpHardware, s);
        _lastMcpHardware = hw;
        var ai = McpStateStore.FromAiQuotas(_aiQuota.GetSnapshots());
        var alertsCopy = new List<McpAlertRecord>(_mcpAlerts);
        long seq = System.Threading.Interlocked.Increment(ref _mcpSaveSeq);
        long generation = McpStateStore.GetStateGeneration();
        _ = Task.Run(() => McpStateStore.Save(new McpStateSnapshot
        {
            Hardware = hw,
            AiQuotas = ai,
            RecentAlerts = alertsCopy,
        }, sequence: seq, expectedGeneration: generation));
    }

    private void RecordMcpAlert(McpAlertRecord rec, MonitorSnapshot? snap)
    {
        if (_mcpAlerts.Count > 0 && string.Equals(_mcpAlerts[^1].Kind, rec.Kind, StringComparison.Ordinal)
            && (rec.TimestampUtc - _mcpAlerts[^1].TimestampUtc).TotalMinutes < 10)
        {
            _mcpAlerts[^1] = rec;
        }
        else
        {
            _mcpAlerts.Add(rec);
            if (_mcpAlerts.Count > McpStateStore.MaxAlerts) _mcpAlerts.RemoveAt(0);
        }
        MaybePersistMcpState(snap ?? _lastMonitorSnapshot, force: true);
    }

    /// <summary>告警展示时长：与 Windows 版浮条一致（4 秒）。到期把 <see cref="IslandCanvas.Alert"/> 置 null。</summary>
    private DispatcherTimer? _alertClearTimer;

    private void CheckPeripheralAlerts(IReadOnlyList<DeviceBattery.Device> devices)
    {
        if (!_settings.BatteryAlertEnabled)
        {
            _peripheralAlerts.Reset();
            return;
        }
        if (_expanded) return;
        int periphThreshold = Math.Clamp(_settings.PeripheralLowBatteryPercent, 5, 50);
        foreach (var device in devices)
        {
            if (device.Kind == "内置") continue;   // 本机电池由 OnSnapshot 的 AlertEvaluator 负责
            var level = _peripheralAlerts.Evaluate(
                device.HistoryKey, device.Percent, device.Charging,
                threshold: periphThreshold,
                tiered: _settings.BatteryAlertTiered);
            if (level == PeripheralAlertLevel.None) continue;
            var alertEv = new AlertEvent(AlertKind.LowBattery, device.Percent, DateTime.UtcNow, device.Name);
            RecordMcpAlert(McpStateStore.FromAlert(alertEv, periphThreshold, _lastMonitorSnapshot?.TopProcesses), _lastMonitorSnapshot);
            ShowAlertBadge(alertEv);
            Console.Error.WriteLine($"[alert] peripheral {device.Name} = {device.Percent}% ({level}, threshold={periphThreshold}%)");
        }
    }

    private void ShowAlertBadge(AlertEvent ev)
    {
        _canvas.Alert = ev;
        if (_canvas.View == "pet") _canvas.Pet.React("surprise");
        // 4 秒后清除。独立计时器，不碰 _cycleTimer / View / 弹簧宽度
        if (_alertClearTimer is null)
        {
            _alertClearTimer = new DispatcherTimer(DispatcherPriority.Normal) { Interval = TimeSpan.FromSeconds(4) };
            _alertClearTimer.Tick += (_, _) =>
            {
                _alertClearTimer.Stop();
                _canvas.Alert = null;
            };
        }
        _alertClearTimer.Stop();
        _alertClearTimer.Start();
    }

    /// <summary>评估本次采样并决定是否弹告警。必须在 OnSnapshot 的早退 return 之前调用。</summary>
    private void CheckAlerts(MonitorSnapshot s)
    {
        _lastMonitorSnapshot = s;
        // 展开态不推进冷却计时，否则命中会被静默吞掉且收起后 5 分钟内不再补弹。
        if (_expanded) return;

        var ev = _alertEvaluator.Evaluate(
            cpuTemp: s.CpuTemp,
            gpuTemp: s.GpuTemp,
            batteryPercent: s.BatteryPercent,
            batteryOnExternalPower: s.BatteryOnExternalPower,
            tempEnabled: _settings.TempAlertEnabled,
            tempThreshold: _settings.TempAlertThreshold,
            batteryEnabled: _settings.BatteryAlertEnabled,
            batteryThreshold: _settings.BatteryAlertThreshold,
            now: DateTime.UtcNow);
        if (ev is null) return;

        bool isTemp = ev.Kind == AlertKind.HighTemperature;
        RecordMcpAlert(McpStateStore.FromAlert(ev, isTemp ? _settings.TempAlertThreshold : _settings.BatteryAlertThreshold, s.TopProcesses), s);
        ShowAlertBadge(ev);
        Console.Error.WriteLine($"[alert] {ev.Kind} = {AlertEvaluator.FormatValue(ev.Kind, ev.Value)}（阈值判定命中）");
    }

}
