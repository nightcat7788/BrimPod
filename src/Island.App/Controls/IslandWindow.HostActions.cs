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
    // ---------- 供 App/托盘调用 ----------
    public void ToggleExpand()
    {
        bool willExpand = !_expanded;
        if (willExpand)
        {
            _lockedClosed = false;
            SetExpanded(true);
            _keepOpenUntilHover = true;
        }
        else
        {
            _keepOpenUntilHover = false;
            SetExpanded(false);
        }
    }
    public void ApplyThemeExternal() => ApplyTheme();
    public void RepositionExternal()
    {
        islandCanvas.Edge = _settings.Edge;
        if (_settings.Edge == "free" && _indicatorMode) SetIndicator(false);
        if (!_expanded) AnimateToCollapsedSize();
        _bodyRect = ComputeBodyRect(_bodyW.Value, _bodyH.Value);
        PositionOnEdge();
        islandCanvas.InvalidateVisual();
    }

    /// <summary>锁定或解锁胶囊与展开面板拖动位置，并立即落盘。</summary>
    public void SetPositionLocked(bool locked)
    {
        if (locked && (_dockMoving || _dockMoveCandidate))
            CancelDockMove();
        if (_settings.PositionLocked == locked) return;
        _settings.PositionLocked = locked;
        _settings.RequestSave();
    }

    /// <summary>重置灵动岛位置回主屏顶部正中（清空多屏记忆与任务栏吸附，解除位置锁定）。</summary>
    public void ResetPositionToTopCenter()
    {
        if (_dockMoving || _dockMoveCandidate)
            CancelDockMove();
        _settings.PositionLocked = false;
        _settings.Edge = "top";
        _settings.PosAlongEdge = 0.5;
        _settings.FreePosX = 0.5;
        _settings.FreePosY = 0.08;
        _settings.TaskbarDocked = false;
        _settings.TargetScreenBounds = "";
        _targetMonitor = IntPtr.Zero;
        _dpiScale = 0;
        _screenDip = null;
        islandCanvas.Edge = "top";
        _settings.Save();
        if (!_expanded)
        {
            var s = CurrentCollapsedSize();
            _lastAutoW = s.Width;
            _bodyW.Snap(s.Width);
            _bodyH.Snap(s.Height);
        }
        IntPtr primaryMon = MonitorFromPoint(new POINT { X = 0, Y = 0 }, MONITOR_DEFAULTTONEAREST);
        if (primaryMon != IntPtr.Zero)
            _targetMonitor = primaryMon;
        _dpiScale = 0;
        _screenDip = null;
        _bodyRect = ComputeBodyRect(_bodyW.Value, _bodyH.Value);
        PositionOnEdge();
        _targetMonitor = IntPtr.Zero;
        islandCanvas.InvalidateVisual();
    }
    public void ApplyItemFiltersExternal() => ApplyItemFilters();
    public string GetHardwareSummary() => _thermal.GetHardwareSummary();
    public void RefreshShelfExternal()
    {
        if (_expandedPanel?.DataContext is PanelData pd) pd.ForceRefreshShelf();
        islandCanvas.InvalidateVisual();
    }
    public void SetPetAutoCycle(bool on)
    {
        _settings.AutoCycleViews = on;
        // 开启「小形象 ⇄ 信息胶囊 自动轮换」时，自动关闭互斥的「长期小形象」，避免开关冲突导致永远不轮换
        if (on && _settings.PetHoverOnly)
        {
            _settings.PetHoverOnly = false;
            SyncPointerTrackState();
        }
        if (on && islandCanvas.CompactView is not ("pet" or "combo"))
        {
            _userCompactView = "combo";
            _settings.CompactView = "combo";
            islandCanvas.ResetCompactMeasure();
            islandCanvas.CompactView = "combo";
            if (_snapshot is not null) islandCanvas.Snapshot = _snapshot;
            if (!_expanded) AnimateToCollapsedSize();
        }
        else if (!on && !_settings.PetHoverOnly)
        {
            string targetView = ResolveEffectiveCompactView(_userCompactView);
            if (islandCanvas.CompactView != targetView)
            {
                islandCanvas.ResetCompactMeasure();
                islandCanvas.CompactView = targetView;
                if (!_expanded) AnimateToCollapsedSize();
            }
        }
        StartPetCycle();
    }

    public void SetPetHoverOnly(bool on)
    {
        _settings.PetHoverOnly = on;
        if (on)
        {
            // 开启「长期小形象」与「自动轮换」互斥：同步关闭自动轮换，避免界面显示互相矛盾
            _settings.AutoCycleViews = false;
            _cycleTimer.Stop();
            _lockedClosed = false;
            if (_expanded && _settings.ExpandMode == "always")
            {
                _settings.ExpandMode = "hover";
                SetExpanded(false);
            }
            string targetView = ResolveEffectiveCompactView("pet");
            if (islandCanvas.CompactView != targetView)
            {
                islandCanvas.ResetCompactMeasure();
                islandCanvas.CompactView = targetView;
                if (!_expanded) AnimateToCollapsedSize();
            }
        }
        else
        {
            string targetView = ResolveEffectiveCompactView(_userCompactView);
            if (islandCanvas.CompactView != targetView)
            {
                islandCanvas.ResetCompactMeasure();
                islandCanvas.CompactView = targetView;
                if (!_expanded) AnimateToCollapsedSize();
            }
            StartPetCycle();
        }
        SyncPointerTrackState();
    }

    public void SetPetPhaseSeconds(int seconds)
    {
        _settings.PetPhaseSeconds = Math.Clamp(seconds, 3, 300);
        StartPetCycle();
    }

    public void SetInfoPhaseSeconds(int seconds)
    {
        _settings.InfoPhaseSeconds = Math.Clamp(seconds, 3, 300);
        StartPetCycle();
    }

    /// <summary>切换天气城市（菜单入口）：作废缓存立即重拉。</summary>
    public void SetWeatherCity(string city)
    {
        _settings.City = city;
        _settings.Save();
        _weather.Settings = _settings;
        _weather.Invalidate();
        _weatherPrimed = true;
        islandCanvas.Weather = _weather.Get();
    }

    private static bool HasAnyTempItem(HashSet<string>? items)
        => items is null
           || items.Contains("cputemp")
           || items.Contains("gputemp")
           || items.Contains("ssdtemp")
           || items.Contains("temp");

    // combo 信息胶囊的默认显示项：时间 + 读数表盘(C/M/G 环) + CPU/GPU 温度 + 硬盘占用 + 网速。
    // 环组已经画了 CPU/内存/GPU 的占用率，所以 cpu/gpu/mem 三个纯数字项默认不勾——需要"数字不要环"时再单独开。
    internal static readonly string[] ComboDefaultItems =
        ["clock", "dials", "disk", "cputemp", "gputemp", "ssdtemp", "battery", "net"];

    /// <summary>
    /// 解析 combo 显示项。
    /// 空 = 默认组合；旧版本遗留值里带 "rings"（从来不是有效键的老写法）也按默认组合处理，
    /// 这样升级后用户立刻能看到新增的温度/硬盘读数，而不是"设置没变所以什么都没加"。
    /// </summary>
    private static HashSet<string> ParseComboItems(string? items)
    {
        if (string.IsNullOrWhiteSpace(items)) return new(ComboDefaultItems);
        // "none" = 一个都不显示（哨兵，与 ParseItems 一致）
        if (items.Trim().Equals("none", StringComparison.OrdinalIgnoreCase)) return new HashSet<string>();
        var set = new HashSet<string>(items.Split(',', StringSplitOptions.RemoveEmptyEntries)
            .Select(s => s.Trim()).Where(s => s.Length > 0));
        if (set.Count == 0) return new(ComboDefaultItems);
        if (set.Contains("rings")) return new(ComboDefaultItems);
        return set;
    }

    /// <summary>把 Settings.DashItems 注入自绘控件（空 = 全部显示）。</summary>
    private void ApplyDashItems()
    {
        islandCanvas.DashItems = ParseItems(_settings.DashItems);
        islandCanvas.InvalidateVisual();
    }

    /// <summary>解析显示项集合：空 = 全部；"none" = 一个都不显示。</summary>
    /// <remarks>
    /// "none" 是哨兵：用户把显示项**全部取消勾选**时必须能表达"什么都不显示"。
    /// 以前"取消最后一个"会存成空串，而空串被约定为"全部" ⇒ 取消全部反而变成全部显示（已修）。
    /// </remarks>
    private static HashSet<string>? ParseItems(string? items)
    {
        if (string.IsNullOrWhiteSpace(items)) return null;          // 空 = 全部
        if (items.Trim().Equals("none", StringComparison.OrdinalIgnoreCase))
            return new HashSet<string>();                          // 一个都不显示
        return new HashSet<string>(items.Split(',', StringSplitOptions.RemoveEmptyEntries));
    }

    /// <summary>三处显示项过滤统一注入（dash / combo / 监控页）。</summary>
    private void ApplyItemFilters()
    {
        ApplyDashItems();
        // 旧值里带 "rings"（从来不是有效键）→ 升到新默认组合，并把这个结果落盘（只做一次）
        if (_settings.ComboItems.Contains("rings"))
        {
            _settings.ComboItems = string.Join(',', ComboDefaultItems);
            _settings.Save();
        }
        islandCanvas.ComboItems = ParseComboItems(_settings.ComboItems);
        islandCanvas.ResetCompactMeasure();
        _lastAutoW = -1;
        islandCanvas.InvalidateVisual();
        if (_expandedPanel is { } ep)
        {
            ep.Monitor.Items = ParseItems(_settings.MonitorItems);
            ep.Monitor.InvalidateVisual();
        }
    }

    /// <summary>打开 dash 显示项设置（勾选 + 实时预览）。</summary>
    public void ShowDashSettings()
    {
        var preview = new IslandCanvas
        {
            CompactView = "dash", Palette = _palette, IsHitTestVisible = false,
            Width = 660, Height = 69,
            BodyRect = new Rect(0, 0, 660, 69),
        };
        preview.LayoutTransform = new ScaleTransform(0.78, 0.78);
        OpenModuleSettings(
            "仪表盘显示项",
            new ModuleSettingsWindow.Module[]
            {
                new("cores", "核心柱"), new("cputemp", "CPU 温度"), new("gputemp", "GPU 温度"),
                new("mem", "内存"), new("gpu", "GPU 使用率"), new("disk", "硬盘活动"),
                new("ssd", "SSD 温度"), new("battery", "电池"), new("net", "网速 ↓↑"),
            },
            preview,
            () => _settings.DashItems,
            v => { _settings.DashItems = v; _settings.Save(); },
            h => preview.DashItems = h);
    }

    /// <summary>打开 combo 信息胶囊显示项设置。</summary>
    public void ShowComboSettings()
    {
        var preview = new IslandCanvas
        {
            CompactView = "combo", Palette = _palette, IsHitTestVisible = false,
            Width = 820, Height = 44,
            BodyRect = new Rect(0, 0, 820, 44),
        };
        // 显示项变多，预览按比例缩一点才塞得进设置窗口
        preview.LayoutTransform = new ScaleTransform(0.62, 0.62);
        OpenModuleSettings(
            "信息胶囊显示项",
            new ModuleSettingsWindow.Module[]
            {
                new("clock", "时间"), new("dials", "资源占用(C/M/G)"), new("disk", "硬盘占用"),
                new("cputemp", "CPU 温度"), new("gputemp", "GPU 温度"), new("ssdtemp", "硬盘温度"),
                new("battery", "电池状态"), new("net", "网速"),
            },
            preview,
            () => _settings.ComboItems,
            v => { _settings.ComboItems = v; _settings.Save(); },
            h => preview.ComboItems = h);
    }

    /// <summary>打开监控页显示项设置。</summary>
    public void ShowMonitorSettings()
    {
        var preview = new MonitorPage { Palette = _palette, Width = 500, Height = 320 };
        preview.LayoutTransform = new ScaleTransform(0.9, 0.9);
        OpenModuleSettings(
            "监控页显示项",
            new ModuleSettingsWindow.Module[]
            {
                new("cpu", "CPU 行"), new("cores", "核心柱"), new("mem", "内存行"),
                new("gpu", "GPU 行"), new("disk", "硬盘行"), new("net", "网速行"),
                new("power", "功耗/主板行"), new("topproc", "进程榜"),
            },
            preview,
            () => _settings.MonitorItems,
            v => { _settings.MonitorItems = v; _settings.Save(); },
            h => preview.Items = h);
    }

    private void OpenModuleSettings(
        string title, ModuleSettingsWindow.Module[] modules, FrameworkElement preview,
        Func<string?> getItems, Action<string> saveItems, Action<HashSet<string>?> applyFilter)
    {
        var win = new ModuleSettingsWindow(
            title, modules, _palette, preview,
            () => (_snapshot, _thermal.Current),
            getItems, saveItems, applyFilter, ApplyItemFilters);
        win.ShowDialog();
    }

    public string CurrentCompactView => _userCompactView;

    /// <summary>切换收起态刘海融合造型（对齐 macOS 版收起态装饰）。</summary>
    public void SetDecorNotch(bool on)
    {
        _settings.DecorNotch = on;
        _settings.RequestSave();
        islandCanvas.DecorNotch = on;
        if (!_expanded) AnimateToCollapsedSize();
        islandCanvas.InvalidateVisual();
    }

    /// <summary>切换环内字母标识 C/M/G/D 与矢量图标（对齐 macOS 版收起态装饰）。</summary>
    public void SetDecorLetters(bool on)
    {
        _settings.DecorLetters = on;
        _settings.RequestSave();
        islandCanvas.DecorLetters = on;
        islandCanvas.InvalidateVisual();
    }

    /// <summary>切换液态玻璃反光质感档位（soft / subtle / crystal / off）。</summary>
    public void SetGlassReflection(string mode)
    {
        string norm = LiquidGlassStyle.Normalize(mode);
        _settings.GlassReflection = norm;
        _settings.RequestSave();
        islandCanvas.GlassReflection = norm;
        if (_expandedPanel is { } ep)
            UpdatePanelResources(ep);
        islandCanvas.InvalidateVisual();
    }

    /// <summary>切换信息胶囊数字主角样式与经典同级样式（对齐 macOS 版胶囊样式）。</summary>
    public void SetComboNumericHero(bool on)
    {
        _settings.ComboNumericHero = on;
        _settings.RequestSave();
        islandCanvas.ComboNumericHero = on;
        if (!_expanded) AnimateToCollapsedSize();
        islandCanvas.InvalidateVisual();
    }

    /// <summary>切收起视图（菜单入口），带挤压回弹反馈。</summary>
    public void SetCompactView(string view)
    {
        _userCompactView = view;
        if (!string.Equals(view, "pet", StringComparison.OrdinalIgnoreCase))
            _lastNonPetCompactView = view;
        if (view != "pet" && _settings.PetHoverOnly)
        {
            _settings.PetHoverOnly = false;
            SyncPointerTrackState();
        }
        islandCanvas.ResetCompactMeasure();
        islandCanvas.CompactView = ResolveEffectiveCompactView(view);
        if (_snapshot is not null) islandCanvas.Snapshot = _snapshot;
        _settings.CompactView = view;
        _settings.CompactViewPinned = !_settings.AutoCycleViews;
        _settings.RequestSave();
        if (!_expanded) AnimateToCollapsedSize(bounceSquash: true);
        StartPetCycle();
    }

    /// <summary>穿透设置来自面板内开关（那种情况由面板自己负责收起）。</summary>
    private bool _clickThroughFromPanel;

    /// <summary>
    /// 鼠标穿透模式：WS_EX_TRANSPARENT 动态切换。
    /// 面板里的开关回写也会走到这里，所以这里不能一开就收起面板 ——
    /// 那会让"穿透模式"开出来就没法用（鼠标已穿透，用户也点不到开关）。
    /// 面板内的收起由用户点开关触发（见 ExpandedPanel.OnClickThroughToggle）；
    /// 设置中心等外部入口开穿透时，这里代收一次（鼠标已穿透，面板留着也没法交互）。
    /// </summary>
    public void SetClickThrough(bool on)
    {
        _settings.ClickThrough = on;
        _settings.Save();
        IntPtr hwnd = new System.Windows.Interop.WindowInteropHelper(this).Handle;
        if (hwnd != IntPtr.Zero)
        {
            IntPtr ex = GetWindowLongPtr(hwnd, GWL_EXSTYLE);
            long style = ex.ToInt64();
            style = on ? style | WS_EX_TRANSPARENT : style & ~WS_EX_TRANSPARENT;
            SetWindowLongPtr(hwnd, GWL_EXSTYLE, new IntPtr(style));
        }
        if (on && !_clickThroughFromPanel) SetExpanded(false);
        SyncPointerTrackState();
    }

    // ---------- 专注模式（L4 三击同款）：三击岛体 → 半透明 + 穿透；再三击恢复 ----------

    private bool _focusFade;
    private readonly System.Collections.Generic.List<DateTime> _clicks = new();

    /// <summary>三击检测（700ms 内三击切换专注模式）。由 PreviewMouseLeftButtonDown 调用。</summary>
    private void TrackTripleClick()
    {
        if (_expanded) return;
        var now = DateTime.Now;
        _clicks.RemoveAll(t => (now - t).TotalMilliseconds > 700);
        _clicks.Add(now);
        if (_clicks.Count >= 3)
        {
            _clicks.Clear();
            // 专注模式只淡出半透明（不穿透明——否则无法再点回来；穿透用设置里的开关）
            _focusFade = !_focusFade;
            Opacity = _focusFade ? 0.35 : 1.0;
        }
    }
}
