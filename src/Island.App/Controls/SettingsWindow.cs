using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using Island.App.Services;
using Island.App.Themes;
using Island.Core.Monitoring;

namespace Island.App.Controls;

/// <summary>
/// 设置中心（2026-11-23 v2，参考 LiteMonitor 设置面板）：
/// 左侧图标导航 + 右侧卡片分页 + 底部按钮栏；无边框圆角深色窗口，
/// 胶囊开关 + 重模板深色下拉 + 主题色主按钮。所有改动即时生效并持久化。
/// </summary>
public sealed class SettingsWindow : Window
{
    /// <summary>宿主回调（由 App 注入，窗口不直接持有窗口/服务引用）。</summary>
    public sealed class Host
    {
        public Action<string> SetTheme = _ => { };
        public Action<string> SetLanguage = _ => { };
        public Action<string> SetEdge = _ => { };
        public Action<bool> SetPositionLocked = _ => { };
        public Action ResetPosition = () => { };
        public Action<string> SetExpandMode = _ => { };
        public Action<string> SetCompactView = _ => { };
        public Action<string> SetPetStyle = _ => { };
        public Action<string> SetPetColor = _ => { };
        public Action<string> SetPetAccessory = _ => { };
        public Action<bool> SetPetBubbleEnabled = _ => { };
        public Action<bool> SetPetContextReactEnabled = _ => { };
        public Action<bool> SetPetDetached = _ => { };
        public Action<string> SetDesktopPetSize = _ => { };
        public Action<bool> SetDesktopPetStroll = _ => { };
        public Action<bool> SetDesktopPetAlwaysOnTop = _ => { };
        public Action<bool> SetPetAutoCycle = _ => { };
        public Action<bool> SetPetHoverOnly = _ => { };
        public Action<int> SetPetPhaseSeconds = _ => { };
        public Action<int> SetInfoPhaseSeconds = _ => { };
        public Action<bool> SetDecorNotch = _ => { };
        public Action<bool> SetDecorLetters = _ => { };
        public Action<bool> SetComboNumericHero = _ => { };
        public Action<string> SetGlassReflection = _ => { };
        public Action<string> SetClipboardRetention = _ => { };
        public Action<string> SetWeatherCity = _ => { };
        public Action ShowDashSettings = () => { };
        public Action ShowComboSettings = () => { };
        public Action ShowMonitorSettings = () => { };
        public Action ApplyItemFilters = () => { };
        public Action RestartAsAdmin = () => { };
        public Func<bool> RestartAsAdminWithAutoStart = () => false;
        public Action<bool> SetClickThrough = _ => { };
        public Action<int> SetMonitorInterval = _ => { };
        public Action<string> SetPreferredNic = _ => { };
        public Func<string> GetHardwareSummary = () => "";
        public Func<string?> PromptCity = () => null;
        public AiQuotaEngine? AiQuota;
        public ISecretStore? AiSecrets;
        public Action ApplyAiQuotaConfig = () => { };
        public Action McpChanged = () => { };
        public Action BehaviorOptionsChanged = () => { };
        public Func<string?> NotificationError = () => null;
        public Action<string, bool> ScheduleUpdate = (_, _) => { };
        public bool IsElevated = true;
    }

    private readonly Settings _settings;
    private readonly Palette _p;
    private readonly Host _host;
    private bool _ready;
    private ToggleSwitch? _notificationToggle;
    private TextBlock? _notificationError;
    private ComboBox? _edgeCombo;
    private ComboBox? _petAccessoryCombo;
    private ToggleSwitch? _petBubbleToggle;
    private ToggleSwitch? _petContextReactToggle;
    private ToggleSwitch? _petDetachedToggle;
    private ComboBox? _desktopPetSizeCombo;
    private ToggleSwitch? _desktopPetStrollToggle;
    private ToggleSwitch? _desktopPetAlwaysOnTopToggle;
    private Action? _refreshAutostartText;
    private Action? _refreshPawnIoText;
    private Action? _refreshAiColumnsUi;
    private string? _lastStatusRaw;

    internal void RefreshNotificationStatus()
    {
        if (_notificationToggle is null || _notificationError is null) return;
        _notificationToggle.IsChecked = _settings.NotificationsEnabled;
        _notificationError.Text = I18n.T(_host.NotificationError() ?? "");
        _notificationError.Visibility = _notificationError.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
    }
    private ControlTemplate? _comboTemplate;
    private ControlTemplate? _ghostBtnTemplate;
    private ControlTemplate? _primaryBtnTemplate;
    private readonly Grid _pageHost;

    // 保存失败提示条（标题栏下方）：写盘失败时把原因摆到用户眼前，不再"照常关窗"
    private readonly Border _statusBar;
    private readonly TextBlock _statusText;
    // 「全部重置」的两段式确认计时器：提成字段，窗口关闭时能停掉
    private readonly System.Windows.Threading.DispatcherTimer _resetTimer;
    private readonly System.Windows.Threading.DispatcherTimer _flashTimer;
    private System.Threading.CancellationTokenSource? _updateDownloadCts;
    private TextBlock? _flashTarget;
    private string? _flashOrigKey;
    private Button? _resetButton;
    private bool _resetArmed;
    // 天气下拉内部改选中项时的重入保护
    private bool _cityUpdating;

    // 导航状态
    private readonly Dictionary<string, UIElement> _pages = new();
    private readonly Dictionary<string, Border> _navItems = new();
    private string _currentPage = "";

    private static readonly (string Id, string Label)[] Themes =
    {
        ("Dark", "深色"), ("Light", "浅色"), ("Auto", "跟随系统+壁纸"), ("OneDark", "One Dark Pro"),
        ("GitHubDark", "GitHub Dark"), ("Dracula", "Dracula"), ("NightOwl", "Night Owl"),
        ("IslandAuto", "海岛假日 · 自动日夜"), ("IslandDay", "海岛假日 · 白天"), ("IslandNight", "海岛假日 · 夜晚"),
        ("Cyberpunk", "赛博朋克"), ("Pixel", "像素方块"),
    };
    private static readonly (string Id, string Label)[] Edges =
        { ("top", "顶部"), ("bottom", "底部"), ("left", "左侧"), ("right", "右侧"), ("free", "自由悬浮") };
    private static readonly (string Id, string Label)[] ExpandModes =
        { ("hover", "悬停展开"), ("always", "常驻展开"), ("never", "长关") };
    private static readonly (string Id, string Label)[] Views =
    {
        ("clock", "时间胶囊"), ("combo", "信息胶囊"), ("dash", "仪表盘"), ("ai", "AI 额度"), ("media", "媒体律动"), ("pet", "小形象"),
        ("monitor", "系统读数"), ("devices", "设备电量"), ("clipboard", "剪贴板"), ("window", "活动窗口"),
    };
    private static readonly (string Id, string Label)[] PetStyles =
    {
        ("classic", "经典双眼"), ("mono", "独眼"), ("cat", "猫咪"), ("robot", "机器人"),
        ("pixel", "像素"), ("alien", "外星人"), ("ghost", "小幽灵"), ("frog", "小青蛙"),
    };
    private static readonly (string Id, string Label)[] PetColors =
    {
        ("vivid", "多彩默认（款式专属）"), ("accent", "跟随主题色"), ("sakura", "樱花粉"),
        ("ice", "冰晶蓝"), ("mint", "薄荷绿"), ("amber", "琥珀金"),
        ("violet", "霓虹紫"), ("coral", "珊瑚橙"), ("white", "极简纯白"),
    };
    private static readonly (string Id, string Label)[] PetAccessories =
    {
        ("auto", "情境自动"), ("none", "无配饰"), ("sprout", "小芽"), ("bow", "蝴蝶结"),
        ("headphones", "耳机"), ("sunglasses", "墨镜"), ("crown", "皇冠"), ("halo", "光环"),
    };
    private static readonly (string Id, string Label)[] DesktopPetSizes =
    {
        ("small", "小号"), ("medium", "中号"), ("large", "大号"),
    };
    private static readonly (string Id, string Label)[] GlassReflections =
    {
        ("soft", "自然融合（默认）"), ("subtle", "低调微光"), ("crystal", "晶莹通透"), ("off", "关闭（经典纯色）"),
    };
    private static readonly string[] Cities =
        { "北京", "上海", "广州", "深圳", "杭州", "成都", "重庆", "西安", "武汉", "南京", "苏州", "厦门", "长沙", "青岛" };

    private static readonly (string Id, string Glyph, string Label)[] Nav =
        { ("appearance", "◐", "外观"), ("behavior", "⚡", "行为"), ("content", "▦", "内容"), ("aiquota", "◈", "AI 额度"), ("system", "⚙", "系统") };

    public SettingsWindow(Settings settings, Palette palette, Host host, string initialPage = "appearance")
    {
        _settings = settings;
        _p = palette;
        _host = host;

        // ---------- 无边框圆角深色窗口 ----------
        Title = I18n.T("BrimPod 设置");
        Width = 760; Height = 620;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        ResizeMode = ResizeMode.NoResize;
        Topmost = true;
        Background = Brushes.Transparent;
        FontFamily = new FontFamily("Segoe UI, Microsoft YaHei UI, Yu Gothic UI, Microsoft JhengHei UI");
        FontSize = 13;

        // 外壳改用双层半透明描边营造悬浮层次，去掉整窗 DropShadowEffect：
        // 在 200% DPI（1520×1240 物理像素）AllowsTransparency 窗口上，父级 DropShadowEffect 会强制整树软件模糊重绘，
        // 导致打开设置窗及每次悬停/切页/开关动画均明显掉帧。
        var shadowHalo = new Border
        {
            CornerRadius = new CornerRadius(15),
            Background = Brushes.Transparent,
            BorderBrush = WithOpacity(Colors.Black, _p.IsDark ? 0.34 : 0.14),
            BorderThickness = new Thickness(2),
            Margin = new Thickness(8),
        };
        var shell = new Border
        {
            CornerRadius = new CornerRadius(14),
            Background = BrushOf(_p.Surface),
            BorderBrush = WithOpacity(_p.Track, _p.IsDark ? 0.85 : 0.72),
            BorderThickness = new Thickness(1),
        };
        shadowHalo.Resources.Add(typeof(ScrollBar), FluentChrome.ThinScrollBarStyle(_p));
        shadowHalo.Child = shell;
        var shellGrid = new Grid();
        shellGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });              // 标题栏
        shellGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });              // 提示条
        shellGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) }); // 主区
        shellGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });              // 底部按钮栏
        shell.Child = shellGrid;

        // 保存失败提示条：默认隐藏，写盘失败时才出现
        _statusText = new TextBlock
        {
            Text = "", FontSize = 11, TextWrapping = TextWrapping.Wrap,
            Foreground = BrushOf(_p.Warning),
        };
        _statusBar = new Border
        {
            CornerRadius = new CornerRadius(8),
            Background = WithOpacity(_p.Warning, 0.12),
            BorderBrush = WithOpacity(_p.Warning, 0.45),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(12, 6, 12, 6),
            Margin = new Thickness(18, 0, 18, 4),
            Child = _statusText,
            Visibility = Visibility.Collapsed,
        };
        Grid.SetRow(_statusBar, 1);
        shellGrid.Children.Add(_statusBar);

        shellGrid.Children.Add(BuildTitleBar());

        // ---------- 主区：左导航（独立微底侧栏 + 细分割线） + 右分页 ----------
        var main = new Grid { Margin = new Thickness(0) };
        main.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(162) });
        main.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var navPanel = new StackPanel { Margin = new Thickness(10, 6, 10, 8) };
        foreach (var (id, glyph, label) in Nav)
            navPanel.Children.Add(BuildNavItem(id, glyph, label));
        var navRail = new Border
        {
            Background = WithOpacity(_p.SurfaceAlt, _p.IsDark ? 0.32 : 0.48),
            BorderBrush = WithOpacity(_p.Track, 0.50),
            BorderThickness = new Thickness(0, 1, 1, 0),
            Child = navPanel,
        };
        main.Children.Add(navRail);

        // 分页容器：按需懒构建各分页，打开设置窗时只构建当前目标页，避免同步触发系统页 schtasks / 网卡枚举 / DPAPI 扫描
        var pageWrap = new Border
        {
            BorderBrush = WithOpacity(_p.Track, 0.50),
            BorderThickness = new Thickness(0, 1, 0, 0),
            Padding = new Thickness(12, 8, 12, 4),
        };
        _pageHost = new Grid();
        pageWrap.Child = _pageHost;
        Grid.SetColumn(pageWrap, 1);
        main.Children.Add(pageWrap);

        Grid.SetRow(main, 2);
        shellGrid.Children.Add(main);

        // ---------- 底部按钮栏（LiteMonitor 同款：左重置 + 右确定） ----------
        shellGrid.Children.Add(BuildFooter());

        // 「全部重置」两段确认计时器：提成字段，窗口关闭时必须停掉，
        // 否则关窗后计时器还会持有闭包跑满 3 秒（DispatcherTimer 是强引用，不会随窗口释放）。
        _resetTimer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
        _resetTimer.Tick += (_, _) => DisarmReset();
        _flashTimer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1500) };
        _flashTimer.Tick += (_, _) => RestoreFlashButton();
        Closed += (_, _) =>
        {
            DisarmReset();
            RestoreFlashButton();
            try { _updateDownloadCts?.Cancel(); } catch { }
            _updateDownloadCts?.Dispose();
            _updateDownloadCts = null;
        };
        // 打开窗口时把"上一次写盘失败"摆出来（可能是本次会话早先的失败）
        Loaded += (_, _) => ShowSaveError();

        Content = shadowHalo;
        ShowPage(_navItems.ContainsKey(initialPage) ? initialPage : "appearance");
        FluentChrome.LocalizeTree(this);
        _ready = true;
    }

    // ---------- 标题栏（可拖动 + 关闭） ----------

    private UIElement BuildTitleBar()
    {
        var bar = new Grid { Margin = new Thickness(18, 12, 14, 8) };
        bar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        bar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var title = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        title.Children.Add(new Border
        {
            Width = 8, Height = 8, CornerRadius = new CornerRadius(4),
            Background = BrushOf(_p.Accent), Margin = new Thickness(0, 0, 8, 0),
        });
        title.Children.Add(new TextBlock
        {
            Text = "BrimPod 设置", FontSize = 15, FontWeight = FontWeights.SemiBold,
            Foreground = BrushOf(_p.Text), VerticalAlignment = VerticalAlignment.Center,
        });
        title.Children.Add(new Border
        {
            CornerRadius = new CornerRadius(5),
            Background = WithOpacity(_p.Accent, 0.16),
            Padding = new Thickness(6, 2, 6, 2),
            Margin = new Thickness(8, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Child = new TextBlock
            {
                Text = $"v{Settings.AppVersion}", FontSize = 10.5, FontWeight = FontWeights.SemiBold,
                Foreground = BrushOf(_p.Accent),
            },
        });
        bar.Children.Add(title);

        var close = new Border
        {
            Width = 28, Height = 28, CornerRadius = new CornerRadius(14),
            Background = Brushes.Transparent, Cursor = Cursors.Hand,
            Child = new TextBlock
            {
                Text = "✕", FontSize = 12, Foreground = BrushOf(_p.TextDim),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            },
        };
        close.MouseEnter += (_, _) => close.Background = BrushOf(_p.SurfaceAlt);
        close.MouseLeave += (_, _) => close.Background = Brushes.Transparent;
        close.MouseLeftButtonUp += (_, _) =>
        {
            _settings.Save();
            if (!CheckSaveError())
            {
                // 写盘失败：问一句要不要仍然关闭（既不让用户以为存上了，也不把他困在窗口里）
                var ans = System.Windows.MessageBox.Show(
                    _statusText.Text + "\n\n" + I18n.Pick("仍然要关闭设置窗口吗？", "Close Settings anyway?", "このまま設定ウィンドウを閉じますか？", "仍然要關閉設定視窗嗎？"),
                    I18n.BrandName, System.Windows.MessageBoxButton.YesNo, System.Windows.MessageBoxImage.Warning,
                    System.Windows.MessageBoxResult.Yes, System.Windows.MessageBoxOptions.DefaultDesktopOnly);
                if (ans != System.Windows.MessageBoxResult.Yes) return;
            }
            Close();
        };
        Grid.SetColumn(close, 1);
        bar.Children.Add(close);

        bar.MouseLeftButtonDown += (_, e) => { if (e.ButtonState == MouseButtonState.Pressed) DragMove(); };
        return bar;
    }

    // ---------- 左侧导航 ----------

    private UIElement BuildNavItem(string id, string glyph, string label)
    {
        var glyphTb = new TextBlock
        {
            Text = glyph, FontSize = 13, Width = 24,
            Foreground = BrushOf(_p.TextDim),
            VerticalAlignment = VerticalAlignment.Center,
        };
        var labelTb = new TextBlock
        {
            Text = label, FontSize = 13,
            Foreground = BrushOf(_p.TextDim),
            VerticalAlignment = VerticalAlignment.Center,
        };
        var dot = new Border
        {
            Width = 3, Height = 16, CornerRadius = new CornerRadius(1.5),
            Background = BrushOf(_p.Accent), Visibility = Visibility.Collapsed,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 8, 0),
        };
        var row = new StackPanel { Orientation = Orientation.Horizontal };
        row.Children.Add(dot);
        row.Children.Add(glyphTb);
        row.Children.Add(labelTb);

        var item = new Border
        {
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(10, 9, 10, 9),
            Margin = new Thickness(0, 1, 0, 1),
            Background = Brushes.Transparent,
            Cursor = Cursors.Hand,
            Child = row,
            Tag = (glyphTb, labelTb, dot),
        };
        item.MouseLeftButtonUp += (_, _) => ShowPage(id);
        item.MouseEnter += (_, _) =>
        {
            if (_currentPage != id) item.Background = WithOpacity(_p.SurfaceAlt, 0.6);
        };
        item.MouseLeave += (_, _) =>
        {
            if (_currentPage != id) item.Background = Brushes.Transparent;
        };
        _navItems[id] = item;
        return item;
    }

    private UIElement EnsurePageBuilt(string id)
    {
        if (_pages.TryGetValue(id, out var existing)) return existing;
        bool prevReady = _ready;
        _ready = false;
        UIElement page;
        try
        {
            page = WrapScroll(id switch
            {
                "behavior" => BuildBehaviorPage(),
                "content" => BuildContentPage(),
                "aiquota" => BuildAiQuotaPage(),
                "system" => BuildSystemPage(),
                _ => BuildAppearancePage(),
            });
        }
        finally
        {
            _ready = prevReady;
        }
        page.Visibility = Visibility.Collapsed;
        FluentChrome.LocalizeTree(page);
        _pages[id] = page;
        _pageHost.Children.Add(page);
        return page;
    }

    private void ShowPage(string id)
    {
        if (!_navItems.ContainsKey(id)) id = "appearance";
        _currentPage = id;
        EnsurePageBuilt(id);
        foreach (var (pid, page) in _pages)
            page.Visibility = pid == id ? Visibility.Visible : Visibility.Collapsed;
        foreach (var (pid, item) in _navItems)
        {
            bool on = pid == id;
            item.Background = on ? WithOpacity(_p.Accent, _p.IsDark ? 0.16 : 0.12) : Brushes.Transparent;
            if (item.Tag is (TextBlock g, TextBlock l, Border dot))
            {
                g.Foreground = BrushOf(on ? _p.Accent : _p.TextDim);
                l.Foreground = BrushOf(on ? _p.Text : _p.TextDim);
                l.FontWeight = on ? FontWeights.SemiBold : FontWeights.Normal;
                dot.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
            }
        }
    }

    // ---------- 底部按钮栏 ----------

    private UIElement BuildFooter()
    {
        var bar = new Border
        {
            BorderBrush = BrushOf(_p.Track),
            BorderThickness = new Thickness(0, 1, 0, 0),
            Padding = new Thickness(16, 10, 16, 12),
        };
        var dock = new DockPanel { LastChildFill = false };

        // 左：全部重置（两段确认，防误触）
        var reset = OutlineButton("全部重置", _p.Warning);
        _resetButton = reset;
        reset.Click += (_, _) =>
        {
            if (!_resetArmed)
            {
                _resetArmed = true;
                reset.Content = I18n.T("再点一次确认重置");
                _resetTimer.Start();
                return;
            }
            _resetTimer.Stop();
            _resetArmed = false;
            ResetDefaults();
            // 保存失败：不关窗，先把原因摆出来（用户重试或按 ✕ 关闭）
            if (!CheckSaveError()) return;
            Close();
        };
        DockPanel.SetDock(reset, Dock.Left);
        dock.Children.Add(reset);

        // 右：完成（主题色主按钮）
        var done = PrimaryButton("完成");
        done.Width = 96;
        done.IsDefault = true;
        done.Click += (_, _) =>
        {
            _settings.Save();
            // 保存失败：提示原因并留在窗口里，别让用户以为设置存上了
            if (!CheckSaveError()) return;
            Close();
        };
        DockPanel.SetDock(done, Dock.Right);
        dock.Children.Add(done);

        bar.Child = dock;
        Grid.SetRow(bar, 3);
        return bar;
    }

    /// <summary>取消「全部重置」的待确认状态（计时器到点或窗口关闭时调用）。</summary>
    private void RestoreFlashButton()
    {
        _flashTimer.Stop();
        if (_flashTarget is not null && _flashOrigKey is not null)
            _flashTarget.Text = I18n.T(_flashOrigKey) + " ›";
        _flashTarget = null;
        _flashOrigKey = null;
    }

    private void DisarmReset()
    {
        _resetTimer.Stop();
        _resetArmed = false;
        if (_resetButton is not null) _resetButton.Content = I18n.T("全部重置");
    }

    // ---------- 保存失败提示（S5） ----------

    /// <summary>把提示条内容设成消息；null/空则隐藏提示条。</summary>
    private void ShowStatus(string? message)
    {
        if (string.IsNullOrWhiteSpace(message))
        {
            _lastStatusRaw = null;
            _statusText.Text = "";
            _statusBar.Visibility = Visibility.Collapsed;
            return;
        }
        _lastStatusRaw = message;
        _statusText.Text = I18n.T(message);
        _statusBar.Visibility = Visibility.Visible;
    }

    /// <summary>显示最近一次保存失败的原因（没有失败就不显示）。</summary>
    private void ShowSaveError()
    {
        string? err = Settings.LastSaveError;
        if (string.IsNullOrWhiteSpace(err)) { ShowStatus(null); return; }
        // 生产者已经带了"保存…"前缀，就别再叠一层
        ShowStatus(err.StartsWith("保存", StringComparison.Ordinal) ? err : "保存失败：" + err);
    }

    /// <summary>检查最近一次写盘是否失败：失败就把原因摆到提示条上。返回 true = 写盘正常。</summary>
    private bool CheckSaveError()
    {
        if (string.IsNullOrWhiteSpace(Settings.LastSaveError)) { ShowStatus(null); return true; }
        ShowSaveError();
        return false;
    }

    /// <summary>
    /// 全部重置：所有设置回到出厂值。
    /// 顺序很重要：先关掉活通道，再把设置写回并落盘，最后走宿主回调让运行时状态跟上。
    /// </summary>
    private void ResetDefaults()
    {
        _settings.Theme = "Dark";
        _settings.Language = "auto";
        _settings.Edge = "top";
        _settings.PosAlongEdge = 0.5;
        _settings.FreePosX = 0.5;
        _settings.FreePosY = 0.08;
        _settings.PositionLocked = false;
        _settings.TargetScreenBounds = "";
        _settings.AlwaysOnTop = true;
        _settings.ExpandMode = "hover";
        _settings.CompactView = "combo";
        _settings.PetStyle = "classic";
        _settings.PetColor = "vivid";
        _settings.PetAccessory = "auto";
        _settings.PetBubbleEnabled = true;
        _settings.PetContextReactEnabled = true;
        _settings.PetDetached = false;
        _settings.DesktopPetPosX = DesktopPetPolicy.DefaultPosX;
        _settings.DesktopPetPosY = DesktopPetPolicy.DefaultPosY;
        _settings.DesktopPetScreenBounds = "";
        _settings.DesktopPetSize = "medium";
        _settings.DesktopPetStroll = false;
        _settings.DesktopPetAlwaysOnTop = true;
        _settings.City = "";
        _settings.ClickThrough = false;
        _settings.IndicatorOnMaximize = true;
        _settings.HideFullscreen = true;
        _settings.HideInScreenshots = false;
        _settings.AvoidWindowButtons = true;
        _settings.AvoidBrowserTabs = true;
        _settings.ImeToastEnabled = true;
        _settings.FullscreenWhitelist = "";
        _settings.MaximizeWhitelist = "";
        _settings.NotificationsEnabled = false;
        _settings.NotificationsAppFilter = "";
        _settings.TranslateEnabled = false;
        _settings.TranslateTargetLang = "zh-CN";
        _settings.TranslateApiUrl = "";
        _settings.TranslateModel = "";
        _settings.TaskbarDockEnabled = true;
        _settings.TaskbarDocked = false;
        _settings.TaskbarSide = "right";
        _settings.PetAutoCycle = true;
        _settings.PetHoverOnly = false;
        _settings.PetPhaseSeconds = 10;
        _settings.InfoPhaseSeconds = 30;
        _settings.DecorNotch = false;
        _settings.DecorLetters = true;
        _settings.ComboNumericHero = true;
        _settings.GlassReflection = "soft";
        _settings.AlwaysVisible = false;
        _settings.SoftwareRender = true;   // 渲染模式重启后才生效，这里只写回设置
        _settings.DashItems = "";
        _settings.ComboItems = "clock,dials,disk,cputemp,gputemp,ssdtemp,battery,net";
        _settings.MonitorItems = "";
        _settings.TempAlertEnabled = true;
        _settings.TempAlertThreshold = 90;
        _settings.BatteryAlertEnabled = true;
        _settings.BatteryAlertThreshold = 20;
        _settings.PeripheralLowBatteryPercent = 20;
        _settings.BatteryAlertTiered = true;
        _settings.BatteryHistoryEnabled = true;
        _settings.McpEnabled = false;
        _settings.MonitorIntervalMs = 1000;
        _settings.PreferredNetwork = "";
        _settings.ClipboardRetention = "session";
        _settings.ClipboardExcludedProcesses = "";
        _settings.CompactViewPinned = false;
        _settings.AutoCycleViews = false;
        _settings.AutoCloseBuiltin = false;
        _settings.AutoColorByScreen = "";
        _settings.DisplayPreferences = "";
        _settings.AiQuotaColumnsJson = "";
        _settings.AiQuotaShowRemaining = false;
        _settings.AiQuotaNestedRings = true;
        _settings.AiQuotaRingLetters = true;
        _settings.AiQuotaCustomPricesJson = "";
        _settings.QuotaWarningPercent = 70;
        _settings.QuotaCriticalPercent = 90;
        _settings.LastTimerMinutes = 25;
        ClipboardService.SetExcludedProcesses("");
        _host.SetClipboardRetention("session");
        BatteryHistoryService.SetEnabled(true);   // 和设置页的开关走同一个入口
        _settings.Save();
        _host.McpChanged();
        _host.BehaviorOptionsChanged();
        _host.ApplyAiQuotaConfig();

        _host.SetTheme("Dark");
        _host.SetLanguage("auto");
        _host.SetPositionLocked(false);
        _host.ResetPosition();
        _host.SetEdge("top");
        _host.SetExpandMode("hover");
        _host.SetCompactView("combo");
        _host.SetPetStyle("classic");
        _host.SetPetColor("vivid");
        _host.SetPetAccessory("auto");
        _host.SetPetBubbleEnabled(true);
        _host.SetPetContextReactEnabled(true);
        _host.SetPetDetached(false);
        _host.SetDesktopPetSize("medium");
        _host.SetDesktopPetStroll(false);
        _host.SetDesktopPetAlwaysOnTop(true);
        _host.SetPetAutoCycle(true);
        SyncComboSelection(_petAccessoryCombo, "auto");
        if (_petBubbleToggle is not null) _petBubbleToggle.IsChecked = true;
        if (_petContextReactToggle is not null) _petContextReactToggle.IsChecked = true;
        if (_petDetachedToggle is not null) _petDetachedToggle.IsChecked = false;
        SyncComboSelection(_desktopPetSizeCombo, "medium");
        if (_desktopPetStrollToggle is not null) _desktopPetStrollToggle.IsChecked = false;
        if (_desktopPetAlwaysOnTopToggle is not null) _desktopPetAlwaysOnTopToggle.IsChecked = true;
        _host.SetPetHoverOnly(false);
        _host.SetPetPhaseSeconds(10);
        _host.SetInfoPhaseSeconds(30);
        _host.SetDecorNotch(false);
        _host.SetDecorLetters(true);
        _host.SetComboNumericHero(true);
        _host.SetGlassReflection("soft");
        _host.ApplyItemFilters();
        _host.SetMonitorInterval(1000);
        _host.SetPreferredNic("");
        _host.SetWeatherCity("");
        _host.SetClickThrough(false);
        _host.BehaviorOptionsChanged();
    }

    // ---------- 四个分页 ----------

    private UIElement WrapScroll(UIElement content) => new ScrollViewer
    {
        Content = content,
        VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
    };

    private UIElement BuildAppearancePage()
    {
        var panel = new StackPanel { Margin = new Thickness(4, 4, 6, 4) };
        // LiteMonitor 式两列网格：标签在上、控件在下
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        void Cell(int row, int col, string label, UIElement control)
        {
            var cell = new StackPanel { Margin = new Thickness(0, 4, 14, 8) };
            cell.Children.Add(new TextBlock
            {
                Text = label, FontSize = 11,
                Foreground = BrushOf(_p.TextDim), Margin = new Thickness(2, 0, 0, 4),
            });
            if (control is FrameworkElement fe)
            {
                fe.HorizontalAlignment = HorizontalAlignment.Left;
                fe.VerticalAlignment = VerticalAlignment.Center;
            }
            cell.Children.Add(control);
            Grid.SetRow(cell, row); Grid.SetColumn(cell, col);
            grid.Children.Add(cell);
        }

        // 每个回调都"先写设置再通知宿主"：宿主回调在岛体窗口缺席时是空转的，
        // 只靠它落盘会让用户在设置中心改的东西既不生效也不写盘，重启后全丢。
        Cell(0, 0, "面板主题", Combo(Themes, _settings.Theme,
            v => { _settings.Theme = v; _settings.RequestSave(); _host.SetTheme(v); }));
        _edgeCombo = Combo(Edges, _settings.Edge,
            v => { _settings.Edge = v; _settings.RequestSave(); _host.SetEdge(v); });
        Cell(0, 1, "停靠边缘", _edgeCombo);
        Cell(1, 0, "收起视图", Combo(Views, _settings.CompactView,
            v => { _settings.CompactView = v; _settings.RequestSave(); _host.SetCompactView(v); }));
        Cell(1, 1, "小形象款式", Combo(PetStyles, _settings.PetStyle,
            v => { _settings.PetStyle = v; _settings.RequestSave(); _host.SetPetStyle(v); }));
        Cell(2, 0, "小形象配色", Combo(PetColors, _settings.PetColor,
            v => { _settings.PetColor = v; _settings.RequestSave(); _host.SetPetColor(v); }));
        ComboBox? langCb = null;
        langCb = Combo(I18n.GetLanguageChoices(), I18n.NormalizeSettingCode(_settings.Language),
            v =>
            {
                _settings.Language = v;
                _settings.RequestSave();
                _host.SetLanguage(v);
                Title = I18n.T("BrimPod 设置");
                if (langCb is { Items.Count: > 0 } && langCb.Items[0] is ComboBoxItem autoItem)
                    autoItem.Content = I18n.GetLanguageChoices()[0].Label;
                FluentChrome.LocalizeTree(this);
                RefreshNotificationStatus();
                _refreshAutostartText?.Invoke();
                _refreshPawnIoText?.Invoke();
                _refreshAiColumnsUi?.Invoke();
                if (_lastStatusRaw is not null) ShowStatus(_lastStatusRaw);
            });
        Cell(2, 1, "界面语言", langCb);
        _petAccessoryCombo = Combo(PetAccessories, _settings.PetAccessory,
            v => { _settings.PetAccessory = v; _settings.RequestSave(); _host.SetPetAccessory(v); });
        Cell(3, 0, "小形象配饰", _petAccessoryCombo);

        var card = Card("外观设置");
        card.Add(grid);
        panel.Children.Add(card);

        var decor = Card("胶囊造型与装饰（Mac 同款）");
        decor.Add(Row("液态玻璃折光质感", Combo(GlassReflections, _settings.GlassReflection,
            v => { _settings.GlassReflection = v; _settings.RequestSave(); _host.SetGlassReflection(v); })));
        decor.Add(ToggleRow("贴顶刘海造型（关闭为默认悬浮纯圆角时间胶囊）", _settings.DecorNotch,
            v => { _settings.DecorNotch = v; _settings.RequestSave(); _host.SetDecorNotch(v); }));
        decor.Add(ToggleRow("字母标识环（圆环内显示 C / M / G / D，关闭显示矢量图标）", _settings.DecorLetters,
            v => { _settings.DecorLetters = v; _settings.RequestSave(); _host.SetDecorLetters(v); }));
        decor.Add(ToggleRow("信息胶囊数字主角样式（大号粗体百分比，关闭为时间同级经典版）", _settings.ComboNumericHero,
            v => { _settings.ComboNumericHero = v; _settings.RequestSave(); _host.SetComboNumericHero(v); }, last: true));
        panel.Children.Add(decor);
        return panel;
    }

    private UIElement BuildBehaviorPage()
    {
        var panel = new StackPanel { Margin = new Thickness(4, 4, 6, 4) };

        var expand = Card("展开方式");
        expand.Add(Row("悬停/常驻/长关", Combo(ExpandModes, _settings.ExpandMode,
            v => { _settings.ExpandMode = v; _settings.RequestSave(); _host.SetExpandMode(v); }), last: true));
        panel.Children.Add(expand);

        var behavior = Card("行为开关");
        // 「长期显示灵动岛」与「全屏隐藏 / 最大化缩条」互斥：任一打开自动关闭对立项，避免同时勾选导致全屏游戏不隐藏的困惑
        const string indMaxLabel = "最大化时缩成指示条";
        const string hideFsLabel = "全屏游戏/视频时自动隐藏";
        const string alwaysVisLabel = "长期显示灵动岛（全屏/最大化也不隐藏，与上方避让互斥）";
        var indMaxToggle = new ToggleSwitch(_p, _settings.IndicatorOnMaximize && !_settings.AlwaysVisible, indMaxLabel);
        var hideFsToggle = new ToggleSwitch(_p, _settings.HideFullscreen && !_settings.AlwaysVisible, hideFsLabel);
        var alwaysVisToggle = new ToggleSwitch(_p, _settings.AlwaysVisible, alwaysVisLabel);
        indMaxToggle.Changed += v =>
        {
            _settings.IndicatorOnMaximize = v;
            if (v && _settings.AlwaysVisible)
            {
                _settings.AlwaysVisible = false;
                alwaysVisToggle.IsChecked = false;
            }
            _settings.RequestSave();
        };
        hideFsToggle.Changed += v =>
        {
            _settings.HideFullscreen = v;
            if (v && _settings.AlwaysVisible)
            {
                _settings.AlwaysVisible = false;
                alwaysVisToggle.IsChecked = false;
            }
            _settings.RequestSave();
        };
        alwaysVisToggle.Changed += v =>
        {
            _settings.AlwaysVisible = v;
            if (v)
            {
                _settings.HideFullscreen = false;
                _settings.IndicatorOnMaximize = false;
                hideFsToggle.IsChecked = false;
                indMaxToggle.IsChecked = false;
            }
            _settings.RequestSave();
        };
        behavior.Add(Row(indMaxLabel, indMaxToggle));
        behavior.Add(Row(hideFsLabel, hideFsToggle));
        // 「长期小形象」与「自动轮换」互斥：任一打开时自动关闭另一项，避免旧配置下两者同时勾选却不切换的困惑
        const string hoverLabel = "长期小形象（鼠标悬停展开信息，与自动轮换互斥）";
        const string cycleLabel = "小形象 ⇄ 信息胶囊 自动轮换";
        var hoverToggle = new ToggleSwitch(_p, _settings.PetHoverOnly, hoverLabel);
        var cycleToggle = new ToggleSwitch(_p, _settings.PetAutoCycle && !_settings.PetHoverOnly, cycleLabel);
        hoverToggle.Changed += v =>
        {
            _settings.PetHoverOnly = v;
            if (v)
            {
                _settings.PetAutoCycle = false;
                cycleToggle.IsChecked = false;
            }
            _settings.RequestSave();
            _host.SetPetHoverOnly(v);
        };
        cycleToggle.Changed += v =>
        {
            _settings.PetAutoCycle = v;
            if (v)
            {
                _settings.PetHoverOnly = false;
                hoverToggle.IsChecked = false;
            }
            _settings.RequestSave();
            _host.SetPetAutoCycle(v);
        };
        behavior.Add(Row(hoverLabel, hoverToggle));
        behavior.Add(Row(cycleLabel, cycleToggle));
        behavior.Add(Row("小形象展示时长", Combo(
            new[] { ("5", "5 秒"), ("10", "10 秒（默认）"), ("15", "15 秒"), ("20", "20 秒"), ("30", "30 秒"), ("60", "60 秒"), ("120", "120 秒") },
            _settings.PetPhaseSeconds.ToString(),
            v => { int sec = int.Parse(v); _settings.PetPhaseSeconds = sec; _settings.RequestSave(); _host.SetPetPhaseSeconds(sec); })));
        behavior.Add(Row("信息胶囊展示时长", Combo(
            new[] { ("10", "10 秒"), ("15", "15 秒"), ("20", "20 秒"), ("30", "30 秒（默认）"), ("45", "45 秒"), ("60", "60 秒"), ("120", "120 秒") },
            _settings.InfoPhaseSeconds.ToString(),
            v => { int sec = int.Parse(v); _settings.InfoPhaseSeconds = sec; _settings.RequestSave(); _host.SetInfoPhaseSeconds(sec); })));
        _petBubbleToggle = new ToggleSwitch(_p, _settings.PetBubbleEnabled, "小形象情绪气泡");
        _petBubbleToggle.Changed += v => { _settings.PetBubbleEnabled = v; _settings.RequestSave(); _host.SetPetBubbleEnabled(v); };
        behavior.Add(RowWithSubtitle("小形象情绪气泡", "互动或情境变化时弹出 1.5 秒轻语气泡", _petBubbleToggle));
        _petContextReactToggle = new ToggleSwitch(_p, _settings.PetContextReactEnabled, "小形象情境联动");
        _petContextReactToggle.Changed += v => { _settings.PetContextReactEnabled = v; _settings.RequestSave(); _host.SetPetContextReactEnabled(v); };
        behavior.Add(RowWithSubtitle("小形象情境联动", "跟随听歌、倒计时、电量与负载变化自动切换表情", _petContextReactToggle));
        _petDetachedToggle = new ToggleSwitch(_p, _settings.PetDetached, "桌面独立小宠");
        _petDetachedToggle.Changed += v => { _settings.PetDetached = v; _settings.RequestSave(); _host.SetPetDetached(v); };
        behavior.Add(RowWithSubtitle("桌面独立小宠", "可拖出宠物到桌面悬浮（支持 Alt 拖出与拖回吸附）", _petDetachedToggle));
        _desktopPetSizeCombo = Combo(DesktopPetSizes, DesktopPetPolicy.NormalizeSize(_settings.DesktopPetSize),
            v => { _settings.DesktopPetSize = v; _settings.RequestSave(); _host.SetDesktopPetSize(v); });
        behavior.Add(Row("桌面宠大小", _desktopPetSizeCombo));
        _desktopPetStrollToggle = new ToggleSwitch(_p, _settings.DesktopPetStroll, "桌面宠偶尔散步");
        _desktopPetStrollToggle.Changed += v => { _settings.DesktopPetStroll = v; _settings.RequestSave(); _host.SetDesktopPetStroll(v); };
        behavior.Add(RowWithSubtitle("桌面宠偶尔散步", "开启后在桌面空闲时偶发小步溜达，默认原地安静陪伴", _desktopPetStrollToggle));
        _desktopPetAlwaysOnTopToggle = new ToggleSwitch(_p, _settings.DesktopPetAlwaysOnTop, "桌面宠始终置顶");
        _desktopPetAlwaysOnTopToggle.Changed += v => { _settings.DesktopPetAlwaysOnTop = v; _settings.RequestSave(); _host.SetDesktopPetAlwaysOnTop(v); };
        behavior.Add(Row("桌面宠始终置顶", _desktopPetAlwaysOnTopToggle));
        behavior.Add(ToggleRow("鼠标穿透（只显示不拦截，游戏适用）", _settings.ClickThrough,
            v => { _settings.ClickThrough = v; _settings.RequestSave(); _host.SetClickThrough(v); }));
        // 渲染模式在创建窗口之前就定了，所以只写设置、重启后才生效
        behavior.Add(ToggleRow("软件渲染（更省 CPU 和内存，重启后生效）", _settings.SoftwareRender,
            v => { _settings.SoftwareRender = v; _settings.RequestSave(); }));
        behavior.Add(ToggleRow("截图中隐藏（防截图/录屏入镜）", _settings.HideInScreenshots,
            v => { _settings.HideInScreenshots = v; _settings.RequestSave(); _host.BehaviorOptionsChanged(); }));
        behavior.Add(ToggleRow("顶部胶囊避让窗口关闭按钮", _settings.AvoidWindowButtons,
            v => { _settings.AvoidWindowButtons = v; _settings.RequestSave(); _host.BehaviorOptionsChanged(); }));
        behavior.Add(ToggleRow("顶部胶囊避让浏览器/WPS 标签栏", _settings.AvoidBrowserTabs,
            v => { _settings.AvoidBrowserTabs = v; _settings.RequestSave(); _host.BehaviorOptionsChanged(); }));
        behavior.Add(ToggleRow("切换输入法或 Caps Lock 时弹出轻提示", _settings.ImeToastEnabled,
            v => { _settings.ImeToastEnabled = v; _settings.RequestSave(); _host.BehaviorOptionsChanged(); }));
        behavior.Add(ToggleRow("允许拖入底部任务栏空隙吸附（零注入）", _settings.TaskbarDockEnabled,
            v => { _settings.TaskbarDockEnabled = v; _settings.RequestSave(); _host.BehaviorOptionsChanged(); }));
        var lockPosToggle = new ToggleSwitch(_p, _settings.PositionLocked, "锁定胶囊位置");
        lockPosToggle.Changed += v => { _settings.PositionLocked = v; _settings.RequestSave(); _host.SetPositionLocked(v); };
        behavior.Add(RowWithSubtitle("锁定胶囊位置", "防止误触拖动移位", lockPosToggle));

        var resetPosBtn = OutlineButton("重置位置（顶部居中）", _p.Accent);
        resetPosBtn.Height = 28;
        resetPosBtn.Padding = new Thickness(12, 0, 12, 0);
        resetPosBtn.Click += (_, _) =>
        {
            _settings.PositionLocked = false;
            _settings.Edge = "top";
            _settings.PosAlongEdge = 0.5;
            _settings.FreePosX = 0.5;
            _settings.FreePosY = 0.08;
            _settings.TaskbarDocked = false;
            _settings.TargetScreenBounds = "";
            _settings.RequestSave();
            _host.ResetPosition();
            lockPosToggle.IsChecked = false;
            SyncComboSelection(_edgeCombo, "top");
        };
        behavior.Add(Row("重置位置", resetPosBtn));

        var fsWlBox = MakeDarkTextBox(_settings.FullscreenWhitelist, "逗号分隔的进程名（如 chrome.exe, code.exe），命中时不隐藏");
        fsWlBox.Width = 220;
        fsWlBox.TextChanged += (_, _) => { if (!_ready) return; _settings.FullscreenWhitelist = fsWlBox.Text.Trim(); _settings.RequestSave(); _host.BehaviorOptionsChanged(); };
        behavior.Add(Row("全屏隐藏白名单", fsWlBox));

        var maxWlBox = MakeDarkTextBox(_settings.MaximizeWhitelist, "逗号分隔的进程名（如 chrome.exe），命中时不缩成小黑条");
        maxWlBox.Width = 220;
        maxWlBox.TextChanged += (_, _) => { if (!_ready) return; _settings.MaximizeWhitelist = maxWlBox.Text.Trim(); _settings.RequestSave(); _host.BehaviorOptionsChanged(); };
        behavior.Add(Row("最大化缩条白名单", maxWlBox));

        behavior.Add(Row(alwaysVisLabel, alwaysVisToggle, last: true));
        panel.Children.Add(behavior);

        var assistant = Card("系统通知与划词翻译");
        const string notificationLabel = "监听 Windows 通知并汇总到灵动岛（不拦截系统横幅）";
        _notificationToggle = new ToggleSwitch(_p, _settings.NotificationsEnabled, notificationLabel);
        _notificationError = Hint("");
        _notificationError.Foreground = BrushOf(_p.Warning);
        _notificationToggle.Changed += v =>
        {
            _settings.NotificationsEnabled = v;
            _settings.RequestSave();
            _host.BehaviorOptionsChanged();
            RefreshNotificationStatus();
        };
        assistant.Add(Row(notificationLabel, _notificationToggle));
        assistant.Add(_notificationError);
        RefreshNotificationStatus();
        var notifFilterBox = MakeDarkTextBox(_settings.NotificationsAppFilter, "留空监听全部应用，否则填逗号分隔的应用名关键字");
        notifFilterBox.Width = 220;
        notifFilterBox.TextChanged += (_, _) => { if (!_ready) return; _settings.NotificationsAppFilter = notifFilterBox.Text.Trim(); _settings.RequestSave(); _host.BehaviorOptionsChanged(); };
        assistant.Add(Row("通知应用过滤", notifFilterBox));

        assistant.Add(ToggleRow("启用划词翻译（拖选文字后光标旁浮出「译」按钮）", _settings.TranslateEnabled,
            v => { _settings.TranslateEnabled = v; _settings.RequestSave(); _host.BehaviorOptionsChanged(); }));
        assistant.Add(Row("翻译目标语言", Combo(
            new[] { ("zh-CN", "简体中文"), ("zh-TW", "繁體中文"), ("en", "English"), ("ja", "日本語") },
            _settings.TranslateTargetLang,
            v => { _settings.TranslateTargetLang = v; _settings.RequestSave(); })));
        var transUrlBox = MakeDarkTextBox(_settings.TranslateApiUrl, "留空使用免费 MyMemory；可填 OpenAI 兼容 HTTPS 接口地址");
        transUrlBox.Width = 220;
        transUrlBox.TextChanged += (_, _) => { if (!_ready) return; _settings.TranslateApiUrl = transUrlBox.Text.Trim(); _settings.RequestSave(); };
        assistant.Add(Row("自定义翻译接口（可选）", transUrlBox));
        var transModelBox = MakeDarkTextBox(_settings.TranslateModel, "留空默认 gpt-4o-mini；可填 deepseek-chat / qwen-turbo 等模型名");
        transModelBox.Width = 220;
        transModelBox.TextChanged += (_, _) => { if (!_ready) return; _settings.TranslateModel = transModelBox.Text.Trim(); _settings.RequestSave(); };
        assistant.Add(Row("自定义翻译模型（可选）", transModelBox));
        var transKeyBox = new PasswordBox
        {
            Width = 220, Height = 28, Padding = new Thickness(6, 3, 6, 3),
            Foreground = BrushOf(_p.Text), Background = BrushOf(_p.SurfaceAlt),
            BorderBrush = BrushOf(_p.Track), BorderThickness = new Thickness(1),
            ToolTip = "API Key 加密保存在系统凭据库，不会明文写入 settings.json",
        };
        transKeyBox.Password = _host.AiSecrets?.Get("translate_api_key") ?? "";
        transKeyBox.PasswordChanged += (_, _) =>
        {
            if (!_ready) return;
            string val = transKeyBox.Password.Trim();
            if (string.IsNullOrEmpty(val)) _host.AiSecrets?.Delete("translate_api_key");
            else _host.AiSecrets?.Set("translate_api_key", val);
        };
        assistant.Add(Row("翻译 API Key（加密存储）", transKeyBox, last: true));
        panel.Children.Add(assistant);

        // 监控：刷新率 + 高温告警（阈值可调）
        var monitor = Card("监控");
        monitor.Add(Row("数据刷新率", Combo(
            new[] { ("500", "0.5 秒（流畅）"), ("1000", "1 秒（推荐）"), ("2000", "2 秒（省电）"), ("5000", "5 秒（最省）") },
            _settings.MonitorIntervalMs.ToString(),
            v =>
            {
                int ms = int.Parse(v);
                _settings.MonitorIntervalMs = ms;
                _settings.RequestSave();
                _host.SetMonitorInterval(ms);
            })));
        monitor.Add(ToggleRow("高温告警（超阈值弹浮条提醒）", _settings.TempAlertEnabled,
            v => { _settings.TempAlertEnabled = v; _settings.RequestSave(); }));
        monitor.Add(Row("告警阈值", Combo(
            new[] { ("80", "80°（敏感）"), ("85", "85°"), ("90", "90°（默认 · 红温档）"), ("95", "95°（宽松）") },
            _settings.TempAlertThreshold.ToString(),
            v => { _settings.TempAlertThreshold = int.Parse(v); _settings.RequestSave(); })));
        monitor.Add(ToggleRow("低电量告警（拔电且低于阈值时弹浮条提醒）", _settings.BatteryAlertEnabled,
            v => { _settings.BatteryAlertEnabled = v; _settings.RequestSave(); }));
        monitor.Add(Row("低电告警阈值", Combo(
            new[] { ("15", "15%"), ("20", "20%（默认）"), ("30", "30%"), ("40", "40%") },
            _settings.BatteryAlertThreshold.ToString(),
            v => { _settings.BatteryAlertThreshold = int.Parse(v); _settings.RequestSave(); })));
        monitor.Add(Row("外设低电提醒阈值", Combo(
            new[] { ("5", "5%"), ("10", "10%"), ("15", "15%"), ("20", "20%（默认）"), ("25", "25%"), ("30", "30%"), ("40", "40%"), ("50", "50%") },
            _settings.PeripheralLowBatteryPercent.ToString(),
            v => { _settings.PeripheralLowBatteryPercent = int.Parse(v); _settings.ClampValues(); _settings.RequestSave(); _host.BehaviorOptionsChanged(); })));
        monitor.Add(ToggleRow("外设分级低电提醒（10% 严重 / 5% 紧急）", _settings.BatteryAlertTiered,
            v => { _settings.BatteryAlertTiered = v; _settings.RequestSave(); }));
        monitor.Add(ToggleRow("记录电量历史（仅本地，保留 30 天）", _settings.BatteryHistoryEnabled,
            v =>
            {
                _settings.BatteryHistoryEnabled = v;
                _settings.RequestSave();
                BatteryHistoryService.SetEnabled(v);
            }, last: true));
        panel.Children.Add(monitor);

        var mcp = Card("本地 AI 访问（MCP 只读）");
        mcp.Add(ToggleRow("允许本地 AI 客户端只读查询硬件与 AI 额度（默认关闭）", _settings.McpEnabled,
            v => { _settings.McpEnabled = v; _settings.RequestSave(); _host.McpChanged(); }));
        var mcpBtns = new StackPanel { Orientation = Orientation.Horizontal };
        string exePath = Environment.ProcessPath ?? "BrimPod.exe";
        void FlashCopied(Border btn, string origKey)
        {
            if (btn.Child is not TextBlock tb) return;
            RestoreFlashButton();
            _flashTarget = tb;
            _flashOrigKey = origKey;
            tb.Text = I18n.T("已复制") + " ✓";
            _flashTimer.Stop();
            _flashTimer.Start();
        }
        Border? copyCfgBtn = null;
        copyCfgBtn = GhostLink("复制 MCP 配置", () =>
        {
            try { Clipboard.SetText(McpReadOnlyServer.BuildClientConfigJson(exePath)); FlashCopied(copyCfgBtn!, "复制 MCP 配置"); } catch { }
        });
        copyCfgBtn.Margin = new Thickness(0, 0, 8, 0);
        Border? copyPromptBtn = null;
        copyPromptBtn = GhostLink("复制 AI 配置指令", () =>
        {
            try { Clipboard.SetText(McpReadOnlyServer.BuildAiSetupPrompt(exePath, I18n.Current)); FlashCopied(copyPromptBtn!, "复制 AI 配置指令"); } catch { }
        });
        mcpBtns.Children.Add(copyCfgBtn);
        mcpBtns.Children.Add(copyPromptBtn);
        mcp.Add(Row("快捷接入", mcpBtns, last: true));
        panel.Children.Add(mcp);

        var hotkeys = Card("全局快捷键与手势速查");
        hotkeys.Add(Hint("Ctrl + Alt + Space：展开 / 收起灵动岛\n"
            + "Ctrl + Alt + D：循环切换收起胶囊样式（信息胶囊 / 时间胶囊 / 媒体 / 仪表盘）\n"
            + "Ctrl + Alt + S：循环切换展开面板页签\n"
            + "收起胶囊上滚动滚轮 / 单击鼠标中键：快速切换胶囊视图\n"
            + "左键拖动胶囊或面板顶栏空白区：任意位置自由悬浮，靠近屏幕边缘 24px 内自动磁吸；Esc 取消\n"
            + "连续左键三击胶囊：一键进入半透明专注模式"));
        panel.Children.Add(hotkeys);
        return panel;
    }

    private UIElement BuildContentPage()
    {
        var panel = new StackPanel { Margin = new Thickness(4, 4, 6, 4) };

        var weather = Card("天气");
        weather.Add(Row("天气城市", CityCombo(), last: true));
        panel.Children.Add(weather);

        var items = Card("显示项自定义");
        items.Add(Row("仪表盘显示项", GhostLink("自定义", () => _host.ShowDashSettings())));
        items.Add(Row("信息胶囊显示项", GhostLink("自定义", () => _host.ShowComboSettings())));
        items.Add(Row("监控页显示项", GhostLink("自定义", () => _host.ShowMonitorSettings()), last: true));
        panel.Children.Add(items);

        var privacy = Card("剪贴板保留与隐私保护");
        privacy.Add(Row("历史保留策略", Combo(
            new[] { ("session", "退出时清除（纯内存）"), ("1d", "保留 1 天"), ("7d", "保留 7 天"), ("30d", "保留 30 天") },
            _settings.ClipboardRetention,
            v => { _settings.ClipboardRetention = v; _settings.RequestSave(); _host.SetClipboardRetention(v); })));
        privacy.Add(Hint("已默认过滤常见密码管理器（1Password / Bitwarden / KeePassXC 等）及系统剪贴板隐私标记；可在此追加额外排除进程名（逗号分隔）："));
        var clipTb = new TextBox
        {
            Width = 260, Height = 30, FontSize = 12,
            Text = _settings.ClipboardExcludedProcesses,
            Background = BrushOf(_p.SurfaceAlt),
            Foreground = BrushOf(_p.Text),
            BorderBrush = BrushOf(_p.Track),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(8, 4, 8, 4),
            ToolTip = "如：wechat,dingtalk",
        };
        clipTb.TextChanged += (_, _) =>
        {
            if (!_ready) return;
            _settings.ClipboardExcludedProcesses = clipTb.Text.Trim();
            ClipboardService.SetExcludedProcesses(_settings.ClipboardExcludedProcesses);
            _settings.RequestSave();
        };
        privacy.Add(Row("追加排除进程", clipTb, last: true));
        panel.Children.Add(privacy);
        return panel;
    }

    private UIElement BuildAiQuotaPage()
    {
        var panel = new StackPanel { Margin = new Thickness(4, 4, 6, 4) };
        var columns = QuotaColumnConfig.ParseList(_settings.AiQuotaColumnsJson);
        if (columns.Count == 0) columns = AiQuotaEngine.DetectDefaultColumns();

        void SaveColumns()
        {
            _settings.AiQuotaColumnsJson = QuotaColumnConfig.SerializeList(columns);
            _settings.RequestSave();
            _host.ApplyAiQuotaConfig();
        }

        // 1. 配额显示与按需省电说明
        var disp = Card("配额显示（按需省电模式）");
        disp.Add(Hint("仅在查看收起态「AI 额度」胶囊或展开面板「额度」页时刷新（3 分钟冷却），离开后零后台轮询、零额外功耗。API 密钥与登录凭据仅通过 Windows DPAPI 加密保存，绝不写入 settings.json。"));
        disp.Add(ToggleRow("显示剩余额度（关 = 已用比例 / 开 = 剩余比例）", _settings.AiQuotaShowRemaining,
            v => { _settings.AiQuotaShowRemaining = v; _settings.RequestSave(); _host.ApplyAiQuotaConfig(); }));
        disp.Add(ToggleRow("收起胶囊嵌套多环（外→内按短→长周期，最多 3 环）", _settings.AiQuotaNestedRings,
            v => { _settings.AiQuotaNestedRings = v; _settings.RequestSave(); _host.ApplyAiQuotaConfig(); }));
        disp.Add(ToggleRow("环内显示工具首字母", _settings.AiQuotaRingLetters,
            v => { _settings.AiQuotaRingLetters = v; _settings.RequestSave(); _host.ApplyAiQuotaConfig(); }));
        ComboBox? critCombo = null;
        var warnCombo = Combo(
            new[] { ("30", "30%"), ("40", "40%"), ("50", "50%"), ("60", "60%"), ("65", "65%"), ("70", "70%"), ("75", "75%"), ("80", "80%"), ("85", "85%"), ("90", "90%"), ("95", "95%") },
            _settings.QuotaWarningPercent.ToString(),
            v =>
            {
                _settings.QuotaWarningPercent = int.Parse(v);
                _settings.ClampValues();
                if (critCombo is not null) SyncComboSelection(critCombo, _settings.QuotaCriticalPercent.ToString());
                _settings.RequestSave();
                _host.ApplyAiQuotaConfig();
            });
        critCombo = Combo(
            new[] { ("50", "50%"), ("55", "55%"), ("60", "60%"), ("65", "65%"), ("70", "70%"), ("75", "75%"), ("80", "80%"), ("85", "85%"), ("90", "90%"), ("95", "95%"), ("99", "99%") },
            _settings.QuotaCriticalPercent.ToString(),
            v =>
            {
                int nextCrit = int.Parse(v);
                if (_settings.QuotaWarningPercent >= nextCrit)
                    _settings.QuotaWarningPercent = Math.Max(30, nextCrit - 5);
                _settings.QuotaCriticalPercent = nextCrit;
                _settings.ClampValues();
                SyncComboSelection(warnCombo, _settings.QuotaWarningPercent.ToString());
                SyncComboSelection(critCombo, _settings.QuotaCriticalPercent.ToString());
                _settings.RequestSave();
                _host.ApplyAiQuotaConfig();
            });
        disp.Add(Row("额度预警阈值", warnCombo));
        disp.Add(Row("额度告警阈值", critCombo, last: true));
        panel.Children.Add(disp);

        // 2. 列配置列表（折叠行设计：8 个工具一眼全可见，点「编辑」展开该列详情）
        var colsCard = Card("监控列配置（每页并排 4 列，点「编辑」展开单列配置）");
        var colsHost = new StackPanel();
        var topActions = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 8) };
        string? expandedColId = null;

        void RebuildColumnsUi()
        {
            colsHost.Children.Clear();
            var quotaOpts = AiToolCatalog.QuotaSources.Select(d => (d.Id, d.DisplayName)).ToArray();
            var statsOpts = AiToolCatalog.StatsApps.Select(d => (d.Id, d.DisplayName)).ToArray();

            for (int i = 0; i < columns.Count; i++)
            {
                int idx = i;
                var col = columns[idx];
                var desc = AiToolCatalog.Find(col.QuotaSource);
                bool isOpen = expandedColId == col.Id;
                var box = new Border
                {
                    CornerRadius = new CornerRadius(8),
                    Background = BrushOf(_p.Surface),
                    BorderBrush = BrushOf(isOpen ? _p.Accent : _p.Track),
                    BorderThickness = new Thickness(1),
                    Padding = new Thickness(10, 7, 10, 7),
                    Margin = new Thickness(0, 0, 0, 6),
                };
                var sp = new StackPanel();

                // 首行：标题 + 展开编辑 / 上移 / 下移 / 测试 / 删除
                var hdr = new DockPanel();
                var btns = new StackPanel { Orientation = Orientation.Horizontal };
                DockPanel.SetDock(btns, Dock.Right);

                var statusTb = new TextBlock { FontSize = 10.5, Foreground = BrushOf(_p.TextDim), Margin = new Thickness(0, 4, 0, 0), TextWrapping = TextWrapping.Wrap };

                var btnEdit = OutlineButton(isOpen ? "收起 ▴" : "编辑 ▾", _p.Accent);
                btnEdit.Padding = new Thickness(8, 2, 8, 2);
                btnEdit.Margin = new Thickness(0, 0, 4, 0);
                btnEdit.Click += (_, _) => { expandedColId = isOpen ? null : col.Id; RebuildColumnsUi(); };

                var btnUp = OutlineButton("↑", _p.TextDim);
                btnUp.Padding = new Thickness(6, 2, 6, 2);
                btnUp.Margin = new Thickness(0, 0, 3, 0);
                btnUp.IsEnabled = idx > 0;
                btnUp.Click += (_, _) => { (columns[idx - 1], columns[idx]) = (columns[idx], columns[idx - 1]); SaveColumns(); RebuildColumnsUi(); };

                var btnDown = OutlineButton("↓", _p.TextDim);
                btnDown.Padding = new Thickness(6, 2, 6, 2);
                btnDown.Margin = new Thickness(0, 0, 4, 0);
                btnDown.IsEnabled = idx + 1 < columns.Count;
                btnDown.Click += (_, _) => { (columns[idx + 1], columns[idx]) = (columns[idx], columns[idx + 1]); SaveColumns(); RebuildColumnsUi(); };

                var btnTest = OutlineButton("测试", _p.Accent);
                btnTest.Padding = new Thickness(7, 2, 7, 2);
                btnTest.Margin = new Thickness(0, 0, 4, 0);
                btnTest.Click += async (_, _) =>
                {
                    if (_host.AiQuota is null) return;
                    btnTest.IsEnabled = false;
                    statusTb.Text = I18n.T("正在测试…");
                    var (ok, msg, _) = await _host.AiQuota.TestColumnAsync(col);
                    statusTb.Text = I18n.T(msg);
                    statusTb.Foreground = BrushOf(ok ? _p.Down : _p.Warning);
                    btnTest.IsEnabled = true;
                };

                var btnDel = OutlineButton("删除", _p.Up);
                btnDel.Padding = new Thickness(7, 2, 7, 2);
                btnDel.Click += (_, _) =>
                {
                    _host.AiQuota?.DeleteColumnSecrets(col.Id);
                    columns.RemoveAt(idx);
                    SaveColumns();
                    RebuildColumnsUi();
                };

                btns.Children.Add(btnEdit);
                btns.Children.Add(btnUp);
                btns.Children.Add(btnDown);
                btns.Children.Add(btnTest);
                btns.Children.Add(btnDel);
                hdr.Children.Add(btns);
                hdr.Children.Add(new TextBlock
                {
                    Text = $"#{idx + 1}  {I18n.TryUi(col.EffectiveName)}",
                    FontSize = 12.5, FontWeight = FontWeights.SemiBold,
                    Foreground = BrushOf(_p.Text), VerticalAlignment = VerticalAlignment.Center,
                });
                sp.Children.Add(hdr);

                if (!isOpen)
                {
                    sp.Children.Add(statusTb);
                    box.Child = sp;
                    colsHost.Children.Add(box);
                    continue;
                }

                // 展开详情区
                var detailSep = new Border { Height = 1, Background = BrushOf(_p.Track), Margin = new Thickness(0, 6, 0, 6), Opacity = 0.5 };
                sp.Children.Add(detailSep);

                // 配额来源 / 统计应用
                var g1 = new Grid { Margin = new Thickness(0, 0, 0, 6) };
                g1.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                g1.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(10) });
                g1.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

                var qPanel = new StackPanel();
                qPanel.Children.Add(new TextBlock { Text = "配额来源", FontSize = 10.5, Foreground = BrushOf(_p.TextDim), Margin = new Thickness(0, 0, 0, 2) });
                qPanel.Children.Add(Combo(quotaOpts, col.QuotaSource, v =>
                {
                    col.QuotaSource = v;
                    SaveColumns();
                    RebuildColumnsUi();
                }));
                g1.Children.Add(qPanel);

                var sPanel = new StackPanel();
                sPanel.Children.Add(new TextBlock { Text = "统计应用（Token & 费用）", FontSize = 10.5, Foreground = BrushOf(_p.TextDim), Margin = new Thickness(0, 0, 0, 2) });
                sPanel.Children.Add(Combo(statsOpts, col.StatsApp, v =>
                {
                    col.StatsApp = v;
                    SaveColumns();
                }));
                Grid.SetColumn(sPanel, 2);
                g1.Children.Add(sPanel);
                sp.Children.Add(g1);

                // 显示名称 + 目标金额（余额型可选）
                var g2 = new Grid { Margin = new Thickness(0, 0, 0, 6) };
                g2.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                g2.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(10) });
                g2.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(130) });

                var nameTb = MakeDarkTextBox(col.DisplayName, "留空使用默认名称");
                nameTb.TextChanged += (_, _) => { col.DisplayName = nameTb.Text.Trim(); SaveColumns(); };
                var nameWrap = new StackPanel();
                nameWrap.Children.Add(new TextBlock { Text = "自定义名称", FontSize = 10.5, Foreground = BrushOf(_p.TextDim), Margin = new Thickness(0, 0, 0, 2) });
                nameWrap.Children.Add(nameTb);
                g2.Children.Add(nameWrap);

                var targetTb = MakeDarkTextBox(col.TargetAmount?.ToString("0.##") ?? "", "如 100");
                targetTb.TextChanged += (_, _) =>
                {
                    if (double.TryParse(targetTb.Text.Trim(), out double t) && t > 0) col.TargetAmount = t;
                    else col.TargetAmount = null;
                    SaveColumns();
                };
                var targetWrap = new StackPanel();
                targetWrap.Children.Add(new TextBlock { Text = "目标金额（可选）", FontSize = 10.5, Foreground = BrushOf(_p.TextDim), Margin = new Thickness(0, 0, 0, 2) });
                targetWrap.Children.Add(targetTb);
                Grid.SetColumn(targetWrap, 2);
                g2.Children.Add(targetWrap);
                sp.Children.Add(g2);

                // 工具专属凭据 / 开关
                if (desc.AuthKind is QuotaAuthKind.ApiKey or QuotaAuthKind.LocalOrApiKey)
                {
                    string secKey = AiQuotaEngine.ApiKeySecretKey(col.Id);
                    bool hasKey = _host.AiSecrets?.Has(secKey) == true;
                    var keyRow = new DockPanel { Margin = new Thickness(0, 2, 0, 4) };
                    var saveKeyBtn = OutlineButton("保存密钥", _p.Accent);
                    saveKeyBtn.Padding = new Thickness(8, 2, 8, 2);
                    saveKeyBtn.Margin = new Thickness(6, 0, 0, 0);
                    var clearKeyBtn = OutlineButton("清除", _p.TextDim);
                    clearKeyBtn.Padding = new Thickness(8, 2, 8, 2);
                    clearKeyBtn.Margin = new Thickness(4, 0, 0, 0);
                    clearKeyBtn.IsEnabled = hasKey;
                    DockPanel.SetDock(clearKeyBtn, Dock.Right);
                    DockPanel.SetDock(saveKeyBtn, Dock.Right);

                    var pb = new PasswordBox
                    {
                        Height = 28, FontSize = 11.5,
                        Background = BrushOf(_p.SurfaceAlt),
                        Foreground = BrushOf(_p.Text),
                        BorderBrush = BrushOf(_p.Track),
                        BorderThickness = new Thickness(1),
                        Padding = new Thickness(6, 3, 6, 3),
                        ToolTip = hasKey ? "已通过 DPAPI 加密保存；输入新值点击保存即可替换" : (desc.Hint ?? "输入官方 API 密钥"),
                    };
                    saveKeyBtn.Click += (_, _) =>
                    {
                        if (_host.AiSecrets is null || string.IsNullOrWhiteSpace(pb.Password)) return;
                        _host.AiSecrets.Set(secKey, pb.Password);
                        pb.Clear();
                        clearKeyBtn.IsEnabled = true;
                        statusTb.Text = I18n.T("✓ 密钥已通过 DPAPI 加密保存（不写入 settings.json）");
                        statusTb.Foreground = BrushOf(_p.Down);
                        _host.ApplyAiQuotaConfig();
                    };
                    clearKeyBtn.Click += (_, _) =>
                    {
                        _host.AiSecrets?.Delete(secKey);
                        clearKeyBtn.IsEnabled = false;
                        statusTb.Text = I18n.T("已清除本机加密密钥");
                        statusTb.Foreground = BrushOf(_p.TextDim);
                        _host.ApplyAiQuotaConfig();
                    };
                    keyRow.Children.Add(clearKeyBtn);
                    keyRow.Children.Add(saveKeyBtn);
                    keyRow.Children.Add(pb);
                    sp.Children.Add(new TextBlock
                    {
                        Text = hasKey ? "API 密钥（● 已加密保存，重新输入可替换）" : "API 密钥（留空时自动尝试读取本机登录）",
                        FontSize = 10.5, Foreground = BrushOf(hasKey ? _p.Down : _p.TextDim), Margin = new Thickness(0, 0, 0, 2),
                    });
                    sp.Children.Add(keyRow);
                }

                if (desc.AuthKind == QuotaAuthKind.BrowserLogin && !string.IsNullOrEmpty(desc.OfficialDomain))
                {
                    string bKey = AiQuotaEngine.BrowserTokenSecretKey(col.QuotaSource);
                    bool loggedIn = _host.AiSecrets?.Has(bKey) == true;
                    var bRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 2, 0, 4) };
                    var btnBrowser = OutlineButton($"独立浏览器登录 {desc.OfficialDomain}", _p.Accent);
                    btnBrowser.Padding = new Thickness(8, 3, 8, 3);
                    btnBrowser.Click += (_, _) =>
                    {
                        string url = $"https://{desc.OfficialDomain}";
                        if (BrowserLoginHelper.LaunchIsolatedLogin(url, out string? isolatedProfile, out string err))
                        {
                            statusTb.Text = I18n.T(isolatedProfile is not null
                                ? $"已以独立临时配置打开 {url}（不影响日常浏览器）。登录后可将 Cookie/Token 粘贴到下方保存。"
                                : $"未检测到独立 Chromium 内核浏览器，已用系统默认浏览器打开 {url}。");
                            statusTb.Foreground = BrushOf(_p.Accent);
                        }
                        else
                        {
                            statusTb.Text = I18n.T($"打开浏览器失败：{err}");
                            statusTb.Foreground = BrushOf(_p.Warning);
                        }
                    };
                    bRow.Children.Add(btnBrowser);
                    if (loggedIn)
                    {
                        var btnLogout = OutlineButton("退出登录", _p.Up);
                        btnLogout.Padding = new Thickness(8, 3, 8, 3);
                        btnLogout.Margin = new Thickness(6, 0, 0, 0);
                        btnLogout.Click += (_, _) =>
                        {
                            _host.AiSecrets?.Delete(bKey);
                            statusTb.Text = I18n.T("已退出登录并删除本地加密凭据");
                            RebuildColumnsUi();
                            _host.ApplyAiQuotaConfig();
                        };
                        bRow.Children.Add(btnLogout);
                    }
                    sp.Children.Add(bRow);

                    var cookieRow = new DockPanel { Margin = new Thickness(0, 2, 0, 4) };
                    var btnSaveCookie = OutlineButton("加密保存凭据", _p.Accent);
                    btnSaveCookie.Padding = new Thickness(8, 2, 8, 2);
                    btnSaveCookie.Margin = new Thickness(6, 0, 0, 0);
                    DockPanel.SetDock(btnSaveCookie, Dock.Right);
                    var cookiePb = new PasswordBox
                    {
                        Height = 26, FontSize = 11,
                        Background = BrushOf(_p.SurfaceAlt), Foreground = BrushOf(_p.Text),
                        BorderBrush = BrushOf(_p.Track), BorderThickness = new Thickness(1),
                        Padding = new Thickness(6, 2, 6, 2),
                        ToolTip = $"仅发往 https://{desc.OfficialDomain}",
                    };
                    btnSaveCookie.Click += (_, _) =>
                    {
                        if (_host.AiSecrets is null || string.IsNullOrWhiteSpace(cookiePb.Password)) return;
                        _host.AiSecrets.Set(bKey, cookiePb.Password);
                        cookiePb.Clear();
                        statusTb.Text = I18n.T($"✓ 已加密保存，仅发往 https://{desc.OfficialDomain}");
                        statusTb.Foreground = BrushOf(_p.Down);
                        _host.ApplyAiQuotaConfig();
                    };
                    cookieRow.Children.Add(btnSaveCookie);
                    cookieRow.Children.Add(cookiePb);
                    sp.Children.Add(cookieRow);
                }

                if (col.QuotaSource is AiToolCatalog.Claude or AiToolCatalog.Codex)
                {
                    sp.Children.Add(ToggleRow("联网获取账户额度（关闭后仅统计本地会话 Token）", col.OnlineEnabled,
                        v => { col.OnlineEnabled = v; SaveColumns(); }, last: true));
                }

                if (col.QuotaSource == AiToolCatalog.Antigravity)
                {
                    bool agyFound = AiQuotaEngine.IsAgyInstalled();
                    string agyLbl = agyFound
                        ? "通过 agy CLI 读取配额（已检测到本机 agy，冷却 >= 5 分钟）"
                        : "允许通过 agy CLI 读取配额（需先安装 agy CLI，冷却 >= 5 分钟）";
                    sp.Children.Add(ToggleRow(agyLbl, col.OnlineEnabled && (col.CliProbeEnabled || agyFound),
                        v => { col.OnlineEnabled = v; col.CliProbeEnabled = v; SaveColumns(); }, last: true));
                }

                if (!string.IsNullOrEmpty(desc.Hint))
                    sp.Children.Add(new TextBlock { Text = desc.Hint, FontSize = 10, Foreground = BrushOf(_p.TextDim), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 2, 0, 0) });
                sp.Children.Add(statusTb);

                box.Child = sp;
                colsHost.Children.Add(box);
            }
            FluentChrome.LocalizeTree(colsHost);
        }

        var btnAutoDetect = OutlineButton("自动探测本机工具", _p.Accent);
        btnAutoDetect.Margin = new Thickness(0, 0, 8, 0);
        btnAutoDetect.Click += (_, _) =>
        {
            columns = AiQuotaEngine.DetectDefaultColumns();
            SaveColumns();
            RebuildColumnsUi();
        };

        var btnAddCol = OutlineButton("+ 添加一列", _p.Down);
        btnAddCol.Margin = new Thickness(0, 0, 8, 0);
        btnAddCol.Click += (_, _) =>
        {
            columns.Add(new QuotaColumnConfig { QuotaSource = AiToolCatalog.Claude, StatsApp = AiToolCatalog.Claude });
            SaveColumns();
            RebuildColumnsUi();
        };

        var btnRefreshNow = OutlineButton("立即刷新", _p.TextDim);
        btnRefreshNow.Click += (_, _) => { if (_host.AiQuota is not null) _ = _host.AiQuota.RefreshAsync(manual: true); };

        topActions.Children.Add(btnAutoDetect);
        topActions.Children.Add(btnAddCol);
        topActions.Children.Add(btnRefreshNow);
        colsCard.Add(topActions);
        colsCard.Add(colsHost);
        _refreshAiColumnsUi = RebuildColumnsUi;
        RebuildColumnsUi();
        panel.Children.Add(colsCard);

        // 3. 自定义模型单价覆盖（每百万 Token 美元）
        var priceCard = Card("自定义模型单价覆盖（每百万 Token / USD）");
        priceCard.Add(Hint("内置主流模型官方单价 + 每日静默同步 OpenRouter 公开目录；在此添加的单价具有最高优先级。"));
        var priceListHost = new StackPanel();
        var catalog = _host.AiQuota?.Pricing ?? new ModelPricingCatalog();
        if (!string.IsNullOrWhiteSpace(_settings.AiQuotaCustomPricesJson))
            catalog.LoadCustomPricesJson(_settings.AiQuotaCustomPricesJson);

        void RebuildPricesUi()
        {
            priceListHost.Children.Clear();
            foreach (var (m, pr) in catalog.GetCustomPricesSnapshot().OrderBy(kv => kv.Key))
            {
                string modelKey = m;
                var row = new DockPanel { Margin = new Thickness(0, 2, 0, 2) };
                var rm = OutlineButton("移除", _p.Up);
                rm.Padding = new Thickness(6, 1, 6, 1);
                DockPanel.SetDock(rm, Dock.Right);
                rm.Click += (_, _) =>
                {
                    catalog.RemoveCustomPrice(modelKey);
                    _settings.AiQuotaCustomPricesJson = catalog.ExportCustomPricesJson();
                    _settings.RequestSave();
                    _host.ApplyAiQuotaConfig();
                    RebuildPricesUi();
                };
                row.Children.Add(rm);
                row.Children.Add(new TextBlock
                {
                    Text = $"{modelKey}  —  输入 ${pr.InputPerMillion:0.##} / 输出 ${pr.OutputPerMillion:0.##}",
                    FontSize = 11.5, Foreground = BrushOf(_p.Text), VerticalAlignment = VerticalAlignment.Center,
                });
                priceListHost.Children.Add(row);
            }
            FluentChrome.LocalizeTree(priceListHost);
        }

        var addPriceGrid = new Grid { Margin = new Thickness(0, 6, 0, 4) };
        addPriceGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        addPriceGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(76) });
        addPriceGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(76) });
        addPriceGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var modelTb = MakeDarkTextBox("", "模型名如 kimi-k3");
        var inTb = MakeDarkTextBox("", "输入$");
        inTb.Margin = new Thickness(6, 0, 0, 0);
        var outTb = MakeDarkTextBox("", "输出$");
        outTb.Margin = new Thickness(6, 0, 6, 0);
        var addPriceBtn = OutlineButton("添加", _p.Accent);
        addPriceBtn.Padding = new Thickness(10, 3, 10, 3);
        addPriceBtn.Click += (_, _) =>
        {
            if (string.IsNullOrWhiteSpace(modelTb.Text)) return;
            if (!double.TryParse(inTb.Text.Trim(), out double inp) || inp < 0) return;
            if (!double.TryParse(outTb.Text.Trim(), out double outp) || outp < 0) return;
            catalog.SetCustomPrice(modelTb.Text.Trim(), new ModelPrice(inp, outp));
            _settings.AiQuotaCustomPricesJson = catalog.ExportCustomPricesJson();
            _settings.RequestSave();
            _host.ApplyAiQuotaConfig();
            modelTb.Clear(); inTb.Clear(); outTb.Clear();
            RebuildPricesUi();
        };
        addPriceGrid.Children.Add(modelTb);
        Grid.SetColumn(inTb, 1); addPriceGrid.Children.Add(inTb);
        Grid.SetColumn(outTb, 2); addPriceGrid.Children.Add(outTb);
        Grid.SetColumn(addPriceBtn, 3); addPriceGrid.Children.Add(addPriceBtn);

        priceCard.Add(addPriceGrid);
        priceCard.Add(priceListHost);
        RebuildPricesUi();
        panel.Children.Add(priceCard);

        return panel;
    }

    private TextBox MakeDarkTextBox(string text, string tooltip) => new()
    {
        Height = 28, FontSize = 11.5, Text = text,
        Background = BrushOf(_p.SurfaceAlt), Foreground = BrushOf(_p.Text),
        BorderBrush = BrushOf(_p.Track), BorderThickness = new Thickness(1),
        Padding = new Thickness(6, 3, 6, 3), ToolTip = tooltip,
    };

    private UIElement BuildSystemPage()
    {
        var panel = new StackPanel { Margin = new Thickness(4, 4, 6, 4) };

        var sys = Card("系统");
        sys.Add(AutostartRow());
        sys.Add(Row("监控网卡", NicCombo(), last: true));
        panel.Children.Add(sys);

        // 版本与按需检查更新（平时零后台静默联网，仅点击按钮时查询官方 GitHub Release）
        var upd = Card("版本与更新");
        var updStatus = new TextBlock
        {
            Text = $"当前版本 v{Settings.AppVersion}",
            FontSize = 12,
            Foreground = BrushOf(_p.Text),
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        string latestUrl = UpdateChecker.ReleasesPageUrl;
        UpdateAsset? latestAsset = null;
        string? downloadedPkgPath = null;

        var openRelBtn = OutlineButton("前往下载", _p.Accent);
        openRelBtn.Margin = new Thickness(6, 0, 0, 0);
        openRelBtn.Visibility = Visibility.Collapsed;
        openRelBtn.Click += (_, _) =>
        {
            if (!UpdateChecker.IsSafeOfficialReleaseUrl(latestUrl) && latestUrl != UpdateChecker.ReleasesPageUrl) return;
            try
            {
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(latestUrl) { UseShellExecute = true });
            }
            catch { }
        };
        var dlProgress = new ProgressBar
        {
            Height = 4, Minimum = 0, Maximum = 100, Value = 0,
            Margin = new Thickness(0, 6, 0, 2),
            Visibility = Visibility.Collapsed,
        };
        var dlBtn = OutlineButton("下载更新", _p.Accent);
        dlBtn.Margin = new Thickness(6, 0, 0, 0);
        dlBtn.Visibility = Visibility.Collapsed;
        var cancelDlBtn = OutlineButton("取消下载", _p.Warning);
        cancelDlBtn.Margin = new Thickness(6, 0, 0, 0);
        cancelDlBtn.Visibility = Visibility.Collapsed;
        var restartUpdBtn = PrimaryButton("立即重启更新");
        restartUpdBtn.Margin = new Thickness(6, 0, 0, 0);
        restartUpdBtn.Visibility = Visibility.Collapsed;
        var exitUpdBtn = OutlineButton("退出时更新", _p.TextDim);
        exitUpdBtn.Margin = new Thickness(6, 0, 0, 0);
        exitUpdBtn.Visibility = Visibility.Collapsed;

        cancelDlBtn.Click += (_, _) => { try { _updateDownloadCts?.Cancel(); } catch { } };
        dlBtn.Click += async (_, _) =>
        {
            if (latestAsset is null) return;
            dlBtn.Visibility = Visibility.Collapsed;
            cancelDlBtn.Visibility = Visibility.Visible;
            dlProgress.Visibility = Visibility.Visible;
            dlProgress.Value = 0;
            try { _updateDownloadCts?.Cancel(); } catch { }
            _updateDownloadCts?.Dispose();
            var cts = new System.Threading.CancellationTokenSource();
            _updateDownloadCts = cts;
            string updDir = System.IO.Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MyIsland", "updates");
            string safeName = System.IO.Path.GetFileName(latestAsset.Name);
            string dest = System.IO.Path.Combine(updDir, safeName);
            var prog = new Progress<UpdateDownloadProgress>(p =>
            {
                dlProgress.Value = p.Ratio * 100.0;
                double mb = p.BytesRead / 1048576.0;
                double tot = p.TotalBytes / 1048576.0;
                double spd = p.BytesPerSecond / 1048576.0;
                updStatus.Text = I18n.T(p.TotalBytes > 0
                    ? $"下载中：{mb:F1}/{tot:F1} MB（{spd:F1} MB/s）"
                    : $"下载中：{mb:F1} MB（{spd:F1} MB/s）");
            });
            var (ok, err) = await UpdateChecker.DownloadAssetAsync(latestAsset, dest, prog, cts.Token);
            if (!IsLoaded) return;
            cancelDlBtn.Visibility = Visibility.Collapsed;
            if (ok)
            {
                downloadedPkgPath = dest;
                dlProgress.Value = 100;
                updStatus.Text = I18n.T(!string.IsNullOrEmpty(latestAsset.Sha256)
                    ? $"已就绪：{safeName}（SHA-256 校验通过）"
                    : $"已就绪：{safeName}（未附带校验和）");
                updStatus.Foreground = BrushOf(_p.Accent);
                restartUpdBtn.Visibility = Visibility.Visible;
                exitUpdBtn.Visibility = Visibility.Visible;
            }
            else
            {
                updStatus.Text = I18n.T(err);
                updStatus.Foreground = BrushOf(_p.Warning);
                dlBtn.Visibility = Visibility.Visible;
            }
        };
        restartUpdBtn.Click += (_, _) =>
        {
            if (downloadedPkgPath is null || latestAsset is null) return;
            string? script = UpdateChecker.ScheduleWindowsUpdate(downloadedPkgPath, latestAsset.IsInstaller, restartAfter: true, Environment.ProcessId);
            if (script is not null) { _host.ScheduleUpdate(script, true); Close(); }
        };
        exitUpdBtn.Click += (_, _) =>
        {
            if (downloadedPkgPath is null || latestAsset is null) return;
            string? script = UpdateChecker.ScheduleWindowsUpdate(downloadedPkgPath, latestAsset.IsInstaller, restartAfter: false, Environment.ProcessId);
            if (script is not null)
            {
                _host.ScheduleUpdate(script, false);
                updStatus.Text = I18n.T("已安排在退出时自动更新");
                exitUpdBtn.IsEnabled = false;
            }
        };

        var checkBtn = OutlineButton("检查更新", _p.TextDim);
        checkBtn.Click += async (_, _) =>
        {
            checkBtn.IsEnabled = false;
            checkBtn.Content = I18n.T("检查中…");
            updStatus.Foreground = BrushOf(_p.TextDim);
            updStatus.Text = I18n.T("正在连接 GitHub 检查最新版本…");
            var res = await UpdateChecker.CheckLatestAsync(Settings.AppVersion);
            latestUrl = res.ReleaseUrl;
            latestAsset = res.PreferredAsset;
            updStatus.Text = I18n.T(res.Message);
            updStatus.Foreground = BrushOf(!res.Success ? _p.Warning : (res.HasUpdate ? _p.Accent : _p.Text));
            openRelBtn.Content = res.HasUpdate ? I18n.T($"发布页 v{res.LatestVersion}") : I18n.T("查看发布页");
            openRelBtn.Visibility = (res.HasUpdate || !res.Success) ? Visibility.Visible : Visibility.Collapsed;
            dlBtn.Visibility = (res.HasUpdate && latestAsset is not null) ? Visibility.Visible : Visibility.Collapsed;
            checkBtn.Content = I18n.T("检查更新");
            checkBtn.IsEnabled = true;
        };
        var updBtns = new WrapPanel { Orientation = Orientation.Horizontal };
        updBtns.Children.Add(checkBtn);
        updBtns.Children.Add(dlBtn);
        updBtns.Children.Add(cancelDlBtn);
        updBtns.Children.Add(restartUpdBtn);
        updBtns.Children.Add(exitUpdBtn);
        updBtns.Children.Add(openRelBtn);
        var updDock = new DockPanel { MinHeight = 30 };
        DockPanel.SetDock(updBtns, Dock.Right);
        updDock.Children.Add(updBtns);
        updDock.Children.Add(updStatus);
        upd.Add(updDock);
        upd.Add(dlProgress);
        panel.Children.Add(upd);

        if (!_host.IsElevated)
        {
            var perm = Card("权限与免弹窗自启");
            perm.Add(Hint("读取 Intel / AMD CPU 温度需要管理员权限与 PawnIO 驱动。点击下方按钮即可一步提权重启并自动配置「免 UAC 弹窗管理员开机自启」，以后开机或双击图标都将自动以管理员身份运行。"));
            var btnRow = new WrapPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 4, 0, 2) };
            var adminAuto = PrimaryButton("以管理员重启并开启免弹窗自启");
            adminAuto.Height = 32;
            adminAuto.Margin = new Thickness(0, 0, 8, 4);
            adminAuto.Click += (_, _) => { if (_host.RestartAsAdminWithAutoStart()) Close(); };
            var adminOnce = OutlineButton("仅本次以管理员重启", _p.Warning);
            adminOnce.Margin = new Thickness(0, 0, 0, 4);
            adminOnce.Click += (_, _) => { _host.RestartAsAdmin(); Close(); };
            btnRow.Children.Add(adminAuto);
            btnRow.Children.Add(adminOnce);
            perm.Add(btnRow);
            panel.Children.Add(perm);
        }

        // 硬件传感器驱动（PawnIO）：LHM 0.9.6 通过微软签名驱动统一支持 Intel MSR 与 AMD Ryzen SMN，无需手动高风险开关
        var drv = Card("硬件传感器驱动（PawnIO）");
        drv.Add(Hint("已通过微软签名的 PawnIO 驱动统一读取 Intel 与 AMD Ryzen CPU 温度/功耗（兼容 Win11 内存完整性，无需手动开关）。"));

        var statusDot = new Border
        {
            Width = 8, Height = 8, CornerRadius = new CornerRadius(4),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 8, 0),
        };
        var statusLabel = new TextBlock
        {
            FontSize = 12, FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
        };
        var statusRow = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
        };
        statusRow.Children.Add(statusDot);
        statusRow.Children.Add(statusLabel);

        var actions = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
        };
        var refreshBtn = OutlineButton("重新检测", _p.TextDim);
        refreshBtn.Height = 28;
        refreshBtn.Padding = new Thickness(10, 0, 10, 0);
        refreshBtn.Margin = new Thickness(0, 0, 8, 0);

        var downloadBtn = OutlineButton("下载 PawnIO", _p.Accent);
        downloadBtn.Height = 28;
        downloadBtn.Padding = new Thickness(10, 0, 10, 0);
        downloadBtn.Click += (_, _) =>
        {
            try
            {
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(PawnIoDetector.DownloadUrl)
                {
                    UseShellExecute = true,
                });
            }
            catch { }
        };

        var hwSummaryText = new TextBlock
        {
            FontSize = 11,
            Foreground = BrushOf(_p.TextDim),
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 6, 0, 0),
        };

        (PawnIoStatus Status, string Hw, bool Elevated)? lastPawnIo = null;

        void ApplyPawnIoDisplay(PawnIoStatus st, string hw, bool elevated)
        {
            bool ok = st.IsInstalled && !st.IsDisabled;
            statusDot.Background = BrushOf(ok ? (elevated ? _p.Accent : _p.Warning) : _p.Warning);
            statusLabel.Foreground = BrushOf(ok && elevated ? _p.Text : _p.Warning);
            statusLabel.Text = I18n.T(ok
                ? (elevated ? $"{st.Summary} · 管理员权限正常" : $"{st.Summary}（需以管理员重启后读取温度）")
                : st.Summary);
            downloadBtn.Visibility = ok ? Visibility.Collapsed : Visibility.Visible;
            hwSummaryText.Text = hw.StartsWith("已识别硬件：", StringComparison.Ordinal)
                ? I18n.T("已识别硬件：") + hw["已识别硬件：".Length..]
                : I18n.T(hw);
            hwSummaryText.Visibility = string.IsNullOrWhiteSpace(hw) ? Visibility.Collapsed : Visibility.Visible;
        }

        _refreshPawnIoText = () =>
        {
            if (lastPawnIo is { } p) ApplyPawnIoDisplay(p.Status, p.Hw, p.Elevated);
        };

        void RefreshPawnIo()
        {
            bool elevated = _host.IsElevated;
            _ = System.Threading.Tasks.Task.Run(() => (PawnIoDetector.Probe(), _host.GetHardwareSummary()))
                .ContinueWith(t =>
                {
                    if (t.Status != System.Threading.Tasks.TaskStatus.RanToCompletion) return;
                    var (st, hw) = t.Result;
                    Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Background, new Action(() =>
                    {
                        lastPawnIo = (st, hw, elevated);
                        ApplyPawnIoDisplay(st, hw, elevated);
                    }));
                });
        }

        refreshBtn.Click += (_, _) => RefreshPawnIo();
        actions.Children.Add(refreshBtn);
        actions.Children.Add(downloadBtn);
        RefreshPawnIo();

        var drvDock = new DockPanel { Margin = new Thickness(0, 4, 0, 0), MinHeight = 32 };
        DockPanel.SetDock(actions, Dock.Right);
        drvDock.Children.Add(actions);
        drvDock.Children.Add(statusRow);
        drv.Add(drvDock);
        drv.Add(hwSummaryText);
        panel.Children.Add(drv);
        return panel;
    }

    // ---------- 卡片与行 ----------

    private CardPanel Card(string title)
    {
        var inner = new StackPanel { Margin = new Thickness(14, 10, 14, 12) };
        var head = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 8) };
        head.Children.Add(new Border
        {
            Width = 3, Height = 14, CornerRadius = new CornerRadius(1.5),
            Background = BrushOf(_p.Accent), Margin = new Thickness(0, 0, 7, 0),
        });
        head.Children.Add(new TextBlock
        {
            Text = title, FontSize = 13, FontWeight = FontWeights.SemiBold,
            Foreground = BrushOf(_p.Accent), VerticalAlignment = VerticalAlignment.Center,
        });
        inner.Children.Add(head);

        var shell = new Border
        {
            CornerRadius = new CornerRadius(12),
            Background = WithOpacity(_p.SurfaceAlt, _p.IsDark ? 0.64 : 0.86),
            BorderBrush = WithOpacity(_p.Track, _p.IsDark ? 0.58 : 0.72),
            BorderThickness = new Thickness(1),
            Margin = new Thickness(0, 0, 0, 12),
            Child = inner,
        };
        return new CardPanel(inner, shell);
    }

    /// <summary>卡片面板：自身只装卡片边框，Add() 把行加进卡片内部。</summary>
    private sealed class CardPanel : StackPanel
    {
        private readonly StackPanel _inner;
        public CardPanel(StackPanel inner, Border shell)
        {
            _inner = inner;
            base.Children.Add(shell);
        }
        public void Add(UIElement element) => _inner.Children.Add(element);
    }

    private FrameworkElement Row(string label, FrameworkElement control, bool last = false)
    {
        var dock = new DockPanel
        {
            Margin = new Thickness(0, 5, 0, 5),
            MinHeight = 30,
        };
        var tb = new TextBlock
        {
            Text = label, VerticalAlignment = VerticalAlignment.Center,
            Foreground = BrushOf(_p.Text),
        };
        DockPanel.SetDock(tb, Dock.Left);
        control.HorizontalAlignment = HorizontalAlignment.Right;
        control.VerticalAlignment = VerticalAlignment.Center;
        dock.Children.Add(tb);
        dock.Children.Add(control);
        if (last) return dock;
        return new Border
        {
            BorderBrush = WithOpacity(_p.Track, _p.IsDark ? 0.34 : 0.48),
            BorderThickness = new Thickness(0, 0, 0, 0.75),
            Child = dock,
        };
    }

    private FrameworkElement ToggleRow(string label, bool current, Action<bool> apply, bool last = false)
    {
        // label 传给开关做无障碍名称：读屏能读到"最大化时缩成指示条：开"这类信息
        var toggle = new ToggleSwitch(_p, current, label);
        toggle.Changed += apply;
        return Row(label, toggle, last);
    }

    private FrameworkElement RowWithSubtitle(string label, string subtitle, FrameworkElement control, bool last = false)
    {
        var dock = new DockPanel
        {
            Margin = new Thickness(0, 5, 0, 5),
            MinHeight = 36,
        };
        var textStack = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        textStack.Children.Add(new TextBlock
        {
            Text = label,
            Foreground = BrushOf(_p.Text),
        });
        textStack.Children.Add(new TextBlock
        {
            Text = subtitle,
            FontSize = 11,
            Foreground = BrushOf(_p.TextDim),
            Margin = new Thickness(0, 1, 0, 0),
        });
        DockPanel.SetDock(textStack, Dock.Left);
        control.HorizontalAlignment = HorizontalAlignment.Right;
        control.VerticalAlignment = VerticalAlignment.Center;
        dock.Children.Add(textStack);
        dock.Children.Add(control);
        if (last) return dock;
        return new Border
        {
            BorderBrush = WithOpacity(_p.Track, _p.IsDark ? 0.34 : 0.48),
            BorderThickness = new Thickness(0, 0, 0, 0.75),
            Child = dock,
        };
    }

    private void SyncComboSelection(ComboBox? cb, string tag)
    {
        if (cb is null) return;
        bool prevReady = _ready;
        _ready = false;
        try
        {
            for (int i = 0; i < cb.Items.Count; i++)
            {
                if (cb.Items[i] is ComboBoxItem { Tag: string t } && t == tag)
                {
                    cb.SelectedIndex = i;
                    break;
                }
            }
        }
        finally { _ready = prevReady; }
    }

    private TextBlock Hint(string text) => new()
    {
        Text = text,
        Foreground = BrushOf(_p.TextDim),
        FontSize = 11,
        TextWrapping = TextWrapping.Wrap,
        Margin = new Thickness(0, 4, 0, 6),
    };

    // ---------- 控件 ----------

    private ComboBox Combo((string Id, string Label)[] items, string current, Action<string> apply)
    {
        var cb = DarkCombo();
        int selected = 0;
        for (int i = 0; i < items.Length; i++)
        {
            cb.Items.Add(new ComboBoxItem { Content = items[i].Label, Tag = items[i].Id });
            if (items[i].Id == current) selected = i;
        }
        cb.SelectedIndex = selected;
        cb.SelectionChanged += (_, _) =>
        {
            if (_ready && cb.SelectedItem is ComboBoxItem { Tag: string id }) apply(id);
        };
        return cb;
    }

    /// <summary>深色下拉框：圆角重模板（折叠态 + 弹出层全部主题色）。</summary>
    private ComboBox DarkCombo()
    {
        _comboTemplate ??= BuildComboTemplate();
        var cb = new ComboBox
        {
            MinWidth = 180,
            Height = 32,
            Foreground = BrushOf(_p.Text),
            Template = _comboTemplate,
        };
        var itemStyle = new Style(typeof(ComboBoxItem));
        itemStyle.Setters.Add(new Setter(ForegroundProperty, BrushOf(_p.Text)));
        itemStyle.Setters.Add(new Setter(BackgroundProperty, Brushes.Transparent));
        itemStyle.Setters.Add(new Setter(PaddingProperty, new Thickness(12, 7, 12, 7)));
        itemStyle.Setters.Add(new Setter(MarginProperty, new Thickness(4, 1, 4, 1)));
        // 圆角项容器
        var itemTpl = new ControlTemplate(typeof(ComboBoxItem));
        var b = new FrameworkElementFactory(typeof(Border));
        b.SetValue(Border.CornerRadiusProperty, new CornerRadius(6));
        b.SetBinding(Border.BackgroundProperty, new Binding("Background")
            { RelativeSource = new RelativeSource(RelativeSourceMode.TemplatedParent) });
        var cp = new FrameworkElementFactory(typeof(ContentPresenter));
        cp.SetValue(ContentPresenter.MarginProperty, new Thickness(12, 7, 12, 7));
        b.AppendChild(cp);
        itemTpl.VisualTree = b;
        itemStyle.Setters.Add(new Setter(TemplateProperty, itemTpl));
        var hover = new Trigger { Property = ComboBoxItem.IsHighlightedProperty, Value = true };
        hover.Setters.Add(new Setter(BackgroundProperty, WithOpacity(_p.Accent, 0.28)));
        itemStyle.Triggers.Add(hover);
        cb.ItemContainerStyle = itemStyle;
        return cb;
    }

    private ControlTemplate BuildComboTemplate()
    {
        var tpl = new ControlTemplate(typeof(ComboBox));
        var root = new FrameworkElementFactory(typeof(Grid));

        var border = new FrameworkElementFactory(typeof(Border));
        border.SetValue(Border.CornerRadiusProperty, new CornerRadius(8));
        border.SetValue(Border.BackgroundProperty, BrushOf(_p.SurfaceAlt));
        border.SetValue(Border.BorderBrushProperty, BrushOf(_p.Track));
        border.SetValue(Border.BorderThicknessProperty, new Thickness(1));
        border.SetValue(Border.SnapsToDevicePixelsProperty, true);
        root.AppendChild(border);

        // 全区域可点的 ToggleButton（透明底 + 右侧箭头）
        var toggle = new FrameworkElementFactory(typeof(ToggleButton));
        toggle.SetValue(ToggleButton.ClickModeProperty, ClickMode.Press);
        toggle.SetValue(ToggleButton.FocusableProperty, false);
        toggle.SetBinding(ToggleButton.IsCheckedProperty, new Binding("IsDropDownOpen")
        { Mode = BindingMode.TwoWay, RelativeSource = new RelativeSource(RelativeSourceMode.TemplatedParent) });

        var toggleTpl = new ControlTemplate(typeof(ToggleButton));
        var tGrid = new FrameworkElementFactory(typeof(Grid));
        tGrid.SetValue(Panel.BackgroundProperty, Brushes.Transparent); // 全区域命中
        var arrow = new FrameworkElementFactory(typeof(Path));
        arrow.SetValue(Path.DataProperty, Geometry.Parse("M0,0 L4,4 L8,0 Z"));
        arrow.SetValue(Path.FillProperty, BrushOf(_p.TextDim));
        arrow.SetValue(FrameworkElement.HorizontalAlignmentProperty, HorizontalAlignment.Right);
        arrow.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
        arrow.SetValue(FrameworkElement.MarginProperty, new Thickness(0, 0, 12, 0));
        tGrid.AppendChild(arrow);
        toggleTpl.VisualTree = tGrid;
        toggle.SetValue(ToggleButton.TemplateProperty, toggleTpl);
        root.AppendChild(toggle);

        var content = new FrameworkElementFactory(typeof(ContentPresenter));
        content.SetValue(ContentPresenter.MarginProperty, new Thickness(12, 0, 30, 0));
        content.SetValue(ContentPresenter.VerticalAlignmentProperty, VerticalAlignment.Center);
        content.SetValue(ContentPresenter.IsHitTestVisibleProperty, false);
        content.SetBinding(ContentPresenter.ContentProperty, new Binding("SelectionBoxItem")
            { RelativeSource = new RelativeSource(RelativeSourceMode.TemplatedParent) });
        content.SetBinding(ContentPresenter.ContentTemplateProperty, new Binding("SelectionBoxItemTemplate")
            { RelativeSource = new RelativeSource(RelativeSourceMode.TemplatedParent) });
        root.AppendChild(content);

        var popup = new FrameworkElementFactory(typeof(Popup));
        popup.SetValue(Popup.PlacementProperty, PlacementMode.Bottom);
        popup.SetValue(Popup.AllowsTransparencyProperty, true);
        popup.SetValue(Popup.PopupAnimationProperty, PopupAnimation.Fade);
        popup.SetBinding(Popup.IsOpenProperty, new Binding("IsDropDownOpen")
            { RelativeSource = new RelativeSource(RelativeSourceMode.TemplatedParent) });
        var pBorder = new FrameworkElementFactory(typeof(Border));
        pBorder.SetValue(Border.CornerRadiusProperty, new CornerRadius(8));
        pBorder.SetValue(Border.BackgroundProperty, BrushOf(_p.SurfaceAlt));
        pBorder.SetValue(Border.BorderBrushProperty, BrushOf(_p.Track));
        pBorder.SetValue(Border.BorderThicknessProperty, new Thickness(1));
        pBorder.SetValue(Border.PaddingProperty, new Thickness(3, 4, 3, 4));
        pBorder.SetValue(Border.MarginProperty, new Thickness(0, 4, 0, 0));
        pBorder.SetBinding(FrameworkElement.MinWidthProperty, new Binding("ActualWidth")
            { RelativeSource = new RelativeSource(RelativeSourceMode.TemplatedParent) });
        var sv = new FrameworkElementFactory(typeof(ScrollViewer));
        sv.SetValue(ScrollViewer.MaxHeightProperty, 280.0);
        sv.SetValue(ScrollViewer.CanContentScrollProperty, true);
        sv.AppendChild(new FrameworkElementFactory(typeof(ItemsPresenter)));
        pBorder.AppendChild(sv);
        popup.AppendChild(pBorder);
        root.AppendChild(popup);

        tpl.VisualTree = root;
        return tpl;
    }

    /// <summary>幽灵按钮：主题色文字 + 圆角，悬停浅底。</summary>
    private Border GhostLink(string text, Action open)
    {
        var label = new TextBlock
        {
            Text = text + " ›", FontSize = 12,
            Foreground = BrushOf(_p.Accent),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        var b = new Border
        {
            Padding = new Thickness(10, 4, 10, 4),
            CornerRadius = new CornerRadius(6),
            Background = Brushes.Transparent,
            Cursor = Cursors.Hand,
            Child = label,
        };
        b.MouseEnter += (_, _) => b.Background = WithOpacity(_p.Accent, 0.15);
        b.MouseLeave += (_, _) => b.Background = Brushes.Transparent;
        b.MouseLeftButtonUp += (_, _) => open();
        return b;
    }

    /// <summary>描边按钮（重置 / 管理员重启等次级动作）。</summary>
    private Button OutlineButton(string text, Color color)
    {
        var b = new Button
        {
            Content = text,
            Height = 32,
            Padding = new Thickness(14, 0, 14, 0),
            Background = Brushes.Transparent,
            Foreground = BrushOf(color),
            BorderBrush = BrushOf(color),
            BorderThickness = new Thickness(1),
            Cursor = Cursors.Hand,
        };
        b.Template = _ghostBtnTemplate ??= RoundButtonTemplate(ghost: true);
        return b;
    }

    /// <summary>主题色主按钮（自动选黑/白字保证对比度）。</summary>
    private Button PrimaryButton(string text)
    {
        double lum = 0.299 * _p.Accent.R + 0.587 * _p.Accent.G + 0.114 * _p.Accent.B;
        var b = new Button
        {
            Content = text,
            Height = 34,
            Padding = new Thickness(16, 0, 16, 0),
            Background = BrushOf(_p.Accent),
            Foreground = BrushOf(lum > 150 ? Color.FromRgb(0x14, 0x18, 0x20) : Colors.White),
            BorderThickness = new Thickness(0),
            FontWeight = FontWeights.SemiBold,
            Cursor = Cursors.Hand,
        };
        b.Template = _primaryBtnTemplate ??= RoundButtonTemplate(ghost: false);
        return b;
    }

    /// <summary>圆角按钮模板：悬停提亮、按下压暗（ghost=描边钮只加浅底）。</summary>
    private ControlTemplate RoundButtonTemplate(bool ghost)
    {
        var tpl = new ControlTemplate(typeof(Button));
        var bd = new FrameworkElementFactory(typeof(Border));
        bd.SetValue(Border.CornerRadiusProperty, new CornerRadius(8));
        bd.SetValue(Border.SnapsToDevicePixelsProperty, true);
        bd.SetBinding(Border.BackgroundProperty, new Binding("Background")
            { RelativeSource = new RelativeSource(RelativeSourceMode.TemplatedParent) });
        bd.SetBinding(Border.BorderBrushProperty, new Binding("BorderBrush")
            { RelativeSource = new RelativeSource(RelativeSourceMode.TemplatedParent) });
        bd.SetBinding(Border.BorderThicknessProperty, new Binding("BorderThickness")
            { RelativeSource = new RelativeSource(RelativeSourceMode.TemplatedParent) });
        bd.SetBinding(Border.PaddingProperty, new Binding("Padding")
            { RelativeSource = new RelativeSource(RelativeSourceMode.TemplatedParent) });
        bd.Name = "bd";
        var cp = new FrameworkElementFactory(typeof(ContentPresenter));
        cp.SetValue(ContentPresenter.HorizontalAlignmentProperty, HorizontalAlignment.Center);
        cp.SetValue(ContentPresenter.VerticalAlignmentProperty, VerticalAlignment.Center);
        cp.SetValue(ContentPresenter.RecognizesAccessKeyProperty, true);
        bd.AppendChild(cp);
        tpl.VisualTree = bd;

        var over = new Trigger { Property = Button.IsMouseOverProperty, Value = true };
        over.Setters.Add(new Setter(Border.BackgroundProperty,
            ghost ? BrushOf(_p.SurfaceAlt) : BrushOf(Lighten(_p.Accent, 0.12)), "bd"));
        tpl.Triggers.Add(over);
        var press = new Trigger { Property = Button.IsPressedProperty, Value = true };
        press.Setters.Add(new Setter(Border.BackgroundProperty,
            ghost ? BrushOf(_p.Track) : BrushOf(Lighten(_p.Accent, -0.10)), "bd"));
        tpl.Triggers.Add(press);
        return tpl;
    }

    private static Color Lighten(Color c, double amount) => Color.FromRgb(
        (byte)Math.Clamp(c.R + 255 * amount, 0, 255),
        (byte)Math.Clamp(c.G + 255 * amount, 0, 255),
        (byte)Math.Clamp(c.B + 255 * amount, 0, 255));

    // ---------- 开机自启 ----------

    private FrameworkElement AutostartRow()
    {
        var panel = new StackPanel { Margin = new Thickness(0, 4, 0, 0) };
        var status = new TextBlock
        {
            Foreground = BrushOf(_p.TextDim),
            FontSize = 11,
            Margin = new Thickness(0, 4, 0, 2),
            TextWrapping = TextWrapping.Wrap,
            Visibility = Visibility.Collapsed,
        };
        bool elevated = _host.IsElevated;
        var autoToggle = new ToggleSwitch(_p, false, "开机自动启动");
        var adminToggle = new ToggleSwitch(_p, false, "管理员权限自启");
        bool syncing = false;
        (StartupMode Mode, string? Error)? lastBanner = null;

        void UpdateModeBanner(StartupMode mode, string? error = null)
        {
            lastBanner = (mode, error);
            syncing = true;
            try
            {
                autoToggle.IsChecked = mode != StartupMode.Disabled;
                adminToggle.IsChecked = mode == StartupMode.AdminTask;
            }
            finally { syncing = false; }

            if (!string.IsNullOrEmpty(error))
            {
                status.Foreground = BrushOf(_p.Warning);
                status.Text = I18n.T($"设置失败：{error}");
                status.Visibility = Visibility.Visible;
                return;
            }

            switch (mode)
            {
                case StartupMode.AdminTask:
                    status.Foreground = BrushOf(_p.Accent);
                    status.Text = I18n.T("已启用管理员计划任务：每次开机（及手动双击图标）均自动以管理员运行，免 UAC 弹窗、无需手动切换。");
                    status.Visibility = Visibility.Visible;
                    break;
                case StartupMode.StandardRunKey:
                    status.Foreground = BrushOf(_p.Warning);
                    status.Text = I18n.T("当前为普通权限自启：开机无法直接读取 CPU 温度，建议开启「管理员权限自启」免去每次手动切换。");
                    status.Visibility = Visibility.Visible;
                    break;
                default:
                    status.Text = "";
                    status.Visibility = Visibility.Collapsed;
                    break;
            }
        }

        void ApplyTargetMode(StartupMode target)
        {
            if (target == StartupMode.AdminTask && !elevated)
            {
                // 当前非管理员：一键触发 UAC 重启并由新管理员实例自动写入计划任务
                if (_host.RestartAsAdminWithAutoStart())
                {
                    Close();
                    return;
                }
                UpdateModeBanner(StartupService.GetMode(), "已取消 UAC 管理员授权");
                return;
            }

            autoToggle.IsEnabled = false;
            adminToggle.IsEnabled = false;
            _ = System.Threading.Tasks.Task.Run(() =>
            {
                string? err = StartupService.SetMode(target, elevated);
                var actual = StartupService.GetMode();
                return (err, actual);
            }).ContinueWith(t => Dispatcher.BeginInvoke(new Action(() =>
            {
                autoToggle.IsEnabled = true;
                adminToggle.IsEnabled = true;
                if (t.Status == System.Threading.Tasks.TaskStatus.RanToCompletion)
                    UpdateModeBanner(t.Result.actual, t.Result.err);
                else
                    UpdateModeBanner(StartupMode.Disabled, "设置开机自启失败");
            })));
        }

        // 异步探测真实自启状态（精确区分 AdminTask 与 StandardRunKey）
        _refreshAutostartText = () =>
        {
            if (lastBanner is { } b) UpdateModeBanner(b.Mode, b.Error);
        };
        _ = System.Threading.Tasks.Task.Run(StartupService.GetMode)
            .ContinueWith(t =>
            {
                if (t.Status == System.Threading.Tasks.TaskStatus.RanToCompletion)
                {
                    Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Background,
                        new Action(() => UpdateModeBanner(t.Result)));
                }
            });

        autoToggle.Changed += on =>
        {
            if (syncing) return;
            if (!on)
            {
                ApplyTargetMode(StartupMode.Disabled);
                return;
            }
            // 已在管理员态下开启「开机自动启动」时默认直接走管理员计划任务，普通态走注册表（也可随时点下方开关一键升为管理员自启）
            ApplyTargetMode(elevated ? StartupMode.AdminTask : StartupMode.StandardRunKey);
        };

        adminToggle.Changed += on =>
        {
            if (syncing) return;
            if (on)
            {
                ApplyTargetMode(StartupMode.AdminTask);
            }
            else
            {
                ApplyTargetMode(autoToggle.IsChecked ? StartupMode.StandardRunKey : StartupMode.Disabled);
            }
        };

        panel.Children.Add(Row("开机自动启动", autoToggle));
        panel.Children.Add(Row("管理员权限自启（免 UAC 弹窗）", adminToggle, last: true));
        panel.Children.Add(status);
        return panel;
    }

    /// <summary>网卡选择下拉（LiteMonitor PreferredNetwork 同款：自动 + 本机物理网卡）。</summary>
    private ComboBox NicCombo()
    {
        var cb = DarkCombo();
        cb.Items.Add(new ComboBoxItem { Content = "自动选择", Tag = "" });
        cb.SelectedIndex = 0;
        bool populating = true;
        string currentPref = _settings.PreferredNetwork;
        _ = System.Threading.Tasks.Task.Run(ControlService.GetNetworkAdapters)
            .ContinueWith(t =>
            {
                if (t.Status != System.Threading.Tasks.TaskStatus.RanToCompletion) return;
                var nics = t.Result;
                Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Background, new Action(() =>
                {
                    populating = true;
                    try
                    {
                        cb.Items.Clear();
                        int selected = 0;
                        for (int i = 0; i < nics.Count; i++)
                        {
                            var item = new ComboBoxItem { Content = nics[i].Name, Tag = nics[i].Id };
                            if (string.IsNullOrEmpty(nics[i].Id)) FluentChrome.LocalizeTree(item);
                            cb.Items.Add(item);
                            if (nics[i].Id == currentPref) selected = i;
                        }
                        if (cb.Items.Count > 0) cb.SelectedIndex = selected;
                    }
                    finally { populating = false; }
                }));
            });
        cb.SelectionChanged += (_, _) =>
        {
            if (!_ready || populating || cb.SelectedItem is not ComboBoxItem { Tag: string id }) return;
            _settings.PreferredNetwork = id;
            _settings.RequestSave();
            _host.SetPreferredNic(id);
        };
        return cb;
    }

    /// <summary>
    /// 天气城市下拉。
    /// 自定义城市不在候选表里时，把它作为一项（「当前值：xxx」）插进列表并选中：
    /// 否则下拉会回落到「自动定位（IP）」，用户再点它时 SelectedIndex 本来就是 0 →
    /// SelectionChanged 不触发 → SetWeatherCity("") 永远不会被调用，就再也切不回自动定位了。
    /// </summary>
    private ComboBox CityCombo()
    {
        var cb = DarkCombo();
        cb.Items.Add(new ComboBoxItem { Content = "自动定位（IP）", Tag = "" });
        foreach (var c in Cities)
            cb.Items.Add(new ComboBoxItem { Content = c, Tag = c });

        string current = _settings.City;
        bool inList = Array.IndexOf(Cities, current) >= 0;
        if (!string.IsNullOrEmpty(current) && !inList)
            cb.Items.Add(new ComboBoxItem { Content = $"当前值：{current}", Tag = current });
        cb.Items.Add(new ComboBoxItem { Content = "自定义…", Tag = "__custom" });

        int selected = 0;
        for (int i = 0; i < cb.Items.Count; i++)
            if (cb.Items[i] is ComboBoxItem { Tag: string t } && t == current) selected = i;
        cb.SelectedIndex = selected;

        cb.SelectionChanged += (_, _) =>
        {
            if (!_ready || _cityUpdating) return;
            if (cb.SelectedItem is not ComboBoxItem { Tag: string tag }) return;
            if (tag == "__custom")
            {
                string? input = _host.PromptCity();
                if (input is null)
                {
                    SelectCityItem(cb, _settings.City);
                    return;
                }
                _settings.City = input;
                _settings.RequestSave();
                _host.SetWeatherCity(input);
                SelectCityItem(cb, input);
            }
            else
            {
                // 空串 = 自动定位（IP）：这里必须真的调用 SetWeatherCity("")，否则切不回去
                _settings.City = tag;
                _settings.RequestSave();
                _host.SetWeatherCity(tag);
            }
        };
        return cb;
    }

    /// <summary>把城市下拉选中项切到指定城市；列表里没有就先插一项「当前值：xxx」。</summary>
    private void SelectCityItem(ComboBox cb, string city)
    {
        for (int i = 0; i < cb.Items.Count; i++)
            if (cb.Items[i] is ComboBoxItem { Tag: string t } && t == city)
            {
                _cityUpdating = true;
                try { cb.SelectedIndex = i; } finally { _cityUpdating = false; }
                return;
            }
        int at = cb.Items.Count > 0 ? cb.Items.Count - 1 : 0;   // 插在「自定义…」前面
        var cityItem = new ComboBoxItem { Content = $"当前值：{city}", Tag = city };
        FluentChrome.LocalizeTree(cityItem);
        cb.Items.Insert(at, cityItem);
        _cityUpdating = true;
        try { cb.SelectedIndex = at; } finally { _cityUpdating = false; }
    }

    private SolidColorBrush BrushOf(Color c) => RenderKit.BrushOf(c);

    private static SolidColorBrush WithOpacity(Color c, double opacity) => RenderKit.Faint(c, opacity);

    // ---------- 胶囊开关 ----------

    /// <summary>
    /// iOS 式胶囊开关：40×22，主题色点亮，140ms 滑动动画。
    /// 键盘可达（Tab 可停靠、空格/回车切换）+ AutomationPeer（读屏能报出开关状态）。
    /// </summary>
    private sealed class ToggleSwitch : Grid
    {
        public event Action<bool>? Changed;
        private bool _isChecked;
        private readonly Palette _p;
        private readonly Border _pill;
        private readonly TranslateTransform _knobX;
        private readonly Border _focusRing;

        public bool IsChecked
        {
            get => _isChecked;
            set => Set(value, animate: false, notify: false);
        }

        /// <param name="label">开关对应的文字标签（给读屏用；传 null 则不设无障碍名称）。</param>
        public ToggleSwitch(Palette p, bool initial, string? label = null)
        {
            _p = p;
            Width = 40; Height = 22;
            Cursor = Cursors.Hand;
            // 键盘可达：Grid 默认不可聚焦，Tab 会直接跳过所有开关
            // （IsTabStop 是 Control 的属性，Grid 没有；UIElement.Focusable=true 就够 Tab 停靠）
            Focusable = true;
            if (!string.IsNullOrWhiteSpace(label))
            {
                AutomationProperties.SetName(this, label);
                AutomationProperties.SetHelpText(this, label);
            }

            // 焦点环：键盘用户必须看得见焦点落在哪个开关上
            _focusRing = new Border
            {
                CornerRadius = new CornerRadius(13),
                BorderBrush = RenderKit.BrushOf(_p.Accent),
                BorderThickness = new Thickness(1.5),
                Margin = new Thickness(-2),
                Visibility = Visibility.Collapsed,
                IsHitTestVisible = false,
            };
            _pill = new Border { CornerRadius = new CornerRadius(11) };
            var knob = new Border
            {
                Width = 16, Height = 16,
                CornerRadius = new CornerRadius(8),
                Background = Brushes.White,
                BorderBrush = RenderKit.Faint(Colors.Black, 0.16),
                BorderThickness = new Thickness(0.5),
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(3, 0, 0, 0),
            };
            _knobX = new TranslateTransform();
            knob.RenderTransform = _knobX;
            Children.Add(_focusRing);
            Children.Add(_pill);
            Children.Add(knob);

            MouseLeftButtonUp += (_, e) => { Set(!_isChecked, animate: true, notify: true); e.Handled = true; };
            Set(initial, animate: false, notify: false);
        }

        protected override void OnGotKeyboardFocus(KeyboardFocusChangedEventArgs e)
        {
            base.OnGotKeyboardFocus(e);
            _focusRing.Visibility = Visibility.Visible;
        }

        protected override void OnLostKeyboardFocus(KeyboardFocusChangedEventArgs e)
        {
            base.OnLostKeyboardFocus(e);
            _focusRing.Visibility = Visibility.Collapsed;
        }

        /// <summary>空格/回车切换开关（键盘用户唯一能操作它的方式）。</summary>
        protected override void OnKeyDown(KeyEventArgs e)
        {
            base.OnKeyDown(e);
            if (e.Key is Key.Space or Key.Enter)
            {
                Set(!_isChecked, animate: true, notify: true);
                e.Handled = true;
            }
        }

        protected override AutomationPeer OnCreateAutomationPeer() => new ToggleSwitchPeer(this);

        /// <summary>无障碍 Toggle() 入口：等价于点一下（走动画 + 通知 Changed）。</summary>
        internal void ToggleFromPeer() => Set(!_isChecked, animate: true, notify: true);

        private void Set(bool value, bool animate, bool notify)
        {
            _isChecked = value;
            _pill.Background = RenderKit.BrushOf(value ? _p.Accent : _p.Track);
            double target = value ? 18 : 0;
            if (animate)
            {
                _knobX.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(target,
                    TimeSpan.FromMilliseconds(140)) { EasingFunction = new QuadraticEase() });
            }
            else
            {
                // ⚠️ 必须先摘掉上一次动画：动画默认 FillBehavior=HoldEnd，播完后仍以最高优先级持有 X 属性，
                // 不摘掉的话下面的本地赋值会被动画遮蔽 —— 药丸底色变了（没走动画）滑块却停在原位，
                // 呈现"底色是关、滑块在开"的自相矛盾状态。
                _knobX.BeginAnimation(TranslateTransform.XProperty, null);
                _knobX.X = target;
            }
            if (notify) Changed?.Invoke(value);
        }

        /// <summary>最小可用的无障碍 peer：读出名称/状态，读屏也能切换开关。</summary>
        private sealed class ToggleSwitchPeer : FrameworkElementAutomationPeer, IToggleProvider
        {
            private readonly ToggleSwitch _owner;

            public ToggleSwitchPeer(ToggleSwitch owner) : base(owner) => _owner = owner;

            protected override string GetClassNameCore() => nameof(ToggleSwitch);
            protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.CheckBox;

            protected override string GetNameCore()
            {
                string name = AutomationProperties.GetName(_owner);
                return string.IsNullOrEmpty(name) ? base.GetNameCore() : name;
            }

            protected override string GetHelpTextCore()
            {
                string help = AutomationProperties.GetHelpText(_owner);
                return string.IsNullOrEmpty(help) ? base.GetHelpTextCore() : help;
            }

            // Toggle 模式：既实现 IToggleProvider，也显式把 PatternInterface.Toggle 指向自己
            public override object GetPattern(PatternInterface patternInterface)
                => patternInterface == PatternInterface.Toggle ? this : base.GetPattern(patternInterface);

            public bool IsTogglePatternAvailable => true;
            public ToggleState ToggleState => _owner.IsChecked ? ToggleState.On : ToggleState.Off;
            public void Toggle() => _owner.ToggleFromPeer();
        }
    }
}
