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
        long generation = Island.Core.Monitoring.McpStateStore.GetStateGeneration();
        _ = Task.Run(() => Island.Core.Monitoring.McpStateStore.Save(new Island.Core.Monitoring.McpStateSnapshot
        {
            Hardware = hw,
            AiQuotas = ai,
            RecentAlerts = alertsCopy,
        }, sequence: seq, expectedGeneration: generation));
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
}
