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
public sealed partial class SettingsWindow : Window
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
    private static readonly (string Id, string Label)[] PetStyles = PetUiCatalog.Styles;
    private static readonly (string Id, string Label)[] PetColors = PetUiCatalog.ColorThemes;
    private static readonly (string Id, string Label)[] PetAccessories =
        PetCompanionCatalog.Accessories.Select(a => (a.Id, a.Label)).ToArray();
    private static readonly (string Id, string Label)[] DesktopPetSizes = PetUiCatalog.DesktopPetSizes;
    private static readonly (string Id, string Label)[] GlassReflections = PetUiCatalog.GlassReflections;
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
        _settings.AutoCycleViews = true;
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
}
