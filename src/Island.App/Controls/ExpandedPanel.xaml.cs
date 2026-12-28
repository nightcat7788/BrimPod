using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using Island.App.Animation;
using Island.App.Services;

namespace Island.App.Controls;

/// <summary>静音按钮文字（true→取消静音 / false→静音）。</summary>
public sealed class MuteTextConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        => Island.Core.Monitoring.I18n.T(value is true ? "取消静音" : "静音");
    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => throw new NotSupportedException();
}

/// <summary>true→Collapsed / false→Visible。</summary>
public sealed class InverseBoolToVis : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        => value is true ? Visibility.Collapsed : Visibility.Visible;
    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => throw new NotSupportedException();
}

/// <summary>
/// 展开面板（BrimDeck + LunarCN 融合页面结构）：
/// 0=系统监控  1=媒体播放  2=剪贴板·文件  3=设备电量  4=显示器·控制
/// </summary>
public partial class ExpandedPanel : UserControl
{
    public const int MonitorPageIndex = 0;
    public const int QuotaPageIndex = 1;
    public const int MediaPageIndex = 2;
    public const int ShelfPageIndex = 3;
    public const int DevicesPageIndex = 4;
    public const int ControlPageIndex = 5;

    private readonly Button[] _pageBtns;
    private readonly Path[] _pageIcons;
    private readonly TextBlock[] _pageLabels;
    private readonly UIElement[] _pages;
    private readonly Button[] _filterBtns;
    private readonly DispatcherTimer _clock;

    public int CurrentPageIndex { get; private set; }
    public Island.App.Themes.Palette CurrentPalette { get; set; } = Island.App.Themes.Palette.Dark;
    private string _glassReflection = LiquidGlassStyle.Soft;
    public string GlassReflection
    {
        get => _glassReflection;
        set
        {
            string norm = LiquidGlassStyle.Normalize(value);
            if (_glassReflection == norm) return;
            _glassReflection = norm;
            mediaPage.GlassReflection = norm;
            RefreshTabStyles();
        }
    }

    // 顶栏连续液态玻璃滑块 + 滑杆水滴弹性拉伸（仅在运动期唤醒 16ms 定时器，静止态 0% 开销）
    private readonly GlassTabRail _tabRail = new();
    private readonly DispatcherTimer _liquidTimer;
    private long _lastLiquidTickMs;
    private bool _tabNeedsSnap = true;
    private Point _tabDownPos;
    private bool _tabPointerDown;
    private bool _tabScrubbing;

    private ScaleTransform? _activeThumbScale;
    private readonly Spring _thumbPress = new(0, 28 * 28, 0.78, 0.003);
    private readonly Spring _thumbStretch = new(0, 41 * 41, 0.88, 0.003);
    private bool _thumbDragging;

    public MonitorPage Monitor => monitorPage;
    public AiQuotaPage AiQuotaView => aiQuotaPage;
    public MediaPage MediaView => mediaPage;
    public DevicesPage DevicesView => devicesPage;

    public event Action? CloseRequested;
    public event Action? SettingsRequested;
    public event Action? AiQuotaSettingsRequested;
    public event Action? HeaderDragStarted;
    public event Action<int>? PageSelected;
    public event Action<string>? DisplayPreferencesChanged;

    private Dictionary<string, ControlService.DisplayPref> _displayPrefs = new(StringComparer.Ordinal);
    private readonly HashSet<string> _expandedDisplayColor = new(StringComparer.Ordinal);
    private readonly DispatcherTimer _builtinRevertTimer;
    private int _builtinRevertLeft;
    private bool _builtinTurnedOff;

    public void LoadDisplayPreferences(string? json)
    {
        _displayPrefs = ControlService.ParseDisplayPrefs(json);
        ControlService.SyncDisplayRanges(_displayPrefs);
    }

    public IReadOnlyDictionary<string, ControlService.DisplayPref> CurrentDisplayPreferences => _displayPrefs;

    private bool _suppressToggle;

    private Window? _activePreviewWindow;

    private void ShowSinglePreviewWindow(Window win)
    {
        try
        {
            if (_activePreviewWindow is { IsLoaded: true } prev)
                prev.Close();
        }
        catch { }
        _activePreviewWindow = win;
        win.Closed += (_, _) =>
        {
            if (ReferenceEquals(_activePreviewWindow, win))
                _activePreviewWindow = null;
        };
        win.Show();
    }

    public void SyncQuickControlsFromData()
    {
        if (DataContext is PanelData pd)
            btnMic.Content = Island.Core.Monitoring.I18n.T(pd.MicMuted ? "已静音" : "麦克风");
    }

    protected override void OnPropertyChanged(DependencyPropertyChangedEventArgs e)
    {
        if (e.Property == DataContextProperty)
        {
            _suppressToggle = true;
            SyncQuickControlsFromData();
            Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() => _suppressToggle = false));
        }
        base.OnPropertyChanged(e);
    }

    public ExpandedPanel()
    {
        InitializeComponent();
        _pageBtns = new[] { btnMonitor, btnQuota, btnMedia, btnShelf, btnDevices, btnControl };
        _pageIcons = new[] { icoMonitor, icoQuota, icoMedia, icoShelf, icoDevices, icoControl };
        _pageLabels = new[] { lblMonitor, lblQuota, lblMedia, lblShelf, lblDevices, lblControl };
        _pages = new UIElement[] { monitorPage, aiQuotaPage, mediaPage, pageShelf, pageDevices, pageControl };
        aiQuotaPage.SettingsRequested += () => AiQuotaSettingsRequested?.Invoke();
        _filterBtns = new[] { fltAll, fltCommon, fltLink, fltCode };

        _liquidTimer = new DispatcherTimer(DispatcherPriority.Render) { Interval = TimeSpan.FromMilliseconds(16) };
        _liquidTimer.Tick += OnLiquidTick;
        tabGlassLayer.Rail = _tabRail;
        tabStack.SizeChanged += (_, _) => SyncTabRailTarget(snap: true);
        AddHandler(Thumb.DragStartedEvent, new DragStartedEventHandler(OnSliderThumbDragStarted), true);
        AddHandler(Thumb.DragDeltaEvent, new DragDeltaEventHandler(OnSliderThumbDragDelta), true);
        AddHandler(Thumb.DragCompletedEvent, new DragCompletedEventHandler(OnSliderThumbDragCompleted), true);

        SelectPage(0);
        SyncFilterButtons("all");

        _clock = new DispatcherTimer { Interval = TimeSpan.FromSeconds(10) };
        _clock.Tick += (_, _) => TickClock();
        clockText.Cursor = Cursors.Hand;
        clockText.MouseLeftButtonUp += OnClockTextClick;
        IsVisibleChanged += (_, _) =>
        {
            if (IsVisible)
            {
                TickClock();
                if (!_clock.IsEnabled) _clock.Start();
                Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() => SyncTabRailTarget(snap: true)));
                if (CurrentPageIndex == ControlPageIndex)
                {
                    RefreshDisplayCards();
                    RefreshPowerPlans();
                    if (DataContext is PanelData pd)
                        btnMic.Content = Island.Core.Monitoring.I18n.T(pd.MicMuted ? "已静音" : "麦克风");
                }
            }
            else
            {
                if (_clock.IsEnabled) _clock.Stop();
                if (_liquidTimer.IsEnabled) _liquidTimer.Stop();
            }
        };
        TickClock();

        _builtinRevertTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _builtinRevertTimer.Tick += (_, _) =>
        {
            if (_builtinRevertLeft <= 1)
            {
                _builtinRevertTimer.Stop();
                _builtinRevertLeft = 0;
                _builtinTurnedOff = false;
                Task.Run(() => ControlService.SwitchBuiltinDisplay(turnOff: false));
                RefreshDisplayCards();
                return;
            }
            _builtinRevertLeft--;
            RefreshDisplayCards();
        };

        ApplyLanguage();
    }

    public void ApplyLanguage()
    {
        FluentChrome.LocalizeTree(this);
        clockText.ToolTip = Island.Core.Monitoring.I18n.T("月历与倒计时");
        TickClock();
        if (DataContext is PanelData pd)
        {
            pd.UpdateClipboard(force: true);
            pd.UpdateControls();
            btnMic.Content = Island.Core.Monitoring.I18n.T(pd.MicMuted ? "已静音" : "麦克风");
        }
        monitorPage.InvalidateVisual();
        aiQuotaPage.InvalidateVisual();
        mediaPage.InvalidateVisual();
        devicesPage.InvalidateVisual();
        _tabNeedsSnap = true;
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() => SyncTabRailTarget(snap: true)));
        if (CurrentPageIndex == ControlPageIndex && IsVisible)
        {
            RefreshDisplayCards();
            RefreshPowerPlans();
            SyncQuickControlsFromData();
        }
    }

    private void TickClock()
    {
        string nowStr = DateTime.Now.ToString("HH:mm");
        var cd = monitorPage.Countdown;
        clockText.Text = cd.IsActive
            ? $"{nowStr} · ⏱ {cd.FormattedRemaining}"
            : nowStr;
    }

    public void RefreshClockDisplay() => TickClock();

    private void OnClockTextClick(object sender, MouseButtonEventArgs e)
    {
        if (CurrentPageIndex == MonitorPageIndex && monitorPage.IsCalendarViewOpen)
        {
            monitorPage.ExitCalendarView();
        }
        else
        {
            SelectPage(MonitorPageIndex);
            PageSelected?.Invoke(MonitorPageIndex);
            monitorPage.EnterCalendarView();
        }
        e.Handled = true;
    }

    public void StopTimers()
    {
        _clock.Stop();
        _builtinRevertTimer.Stop();
        _liquidTimer.Stop();
    }

    private void OnClose(object sender, RoutedEventArgs e) => CloseRequested?.Invoke();
    private void OnSettings(object sender, RoutedEventArgs e) => SettingsRequested?.Invoke();

    public void CycleNextPage() => SelectPage((CurrentPageIndex + 1) % _pages.Length);

    /// <summary>在顶部导航栏空白区（避开按钮与页签滑轨）按下左键时请求整窗拖动。</summary>
    private void OnTopBarMouseLeftDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount != 1) return;
        DependencyObject? cur = e.OriginalSource as DependencyObject;
        while (cur is not null && !ReferenceEquals(cur, sender))
        {
            if (cur is ButtonBase || ReferenceEquals(cur, tabRailBorder) || ReferenceEquals(cur, clockText))
                return;
            cur = cur is Visual or System.Windows.Media.Media3D.Visual3D
                ? VisualTreeHelper.GetParent(cur)
                : LogicalTreeHelper.GetParent(cur);
        }
        HeaderDragStarted?.Invoke();
        e.Handled = true;
    }

    /// <summary>在顶部导航栏滚动滚轮快速切换 6 个页签（不干扰页面内部列表滚动）。</summary>
    private void OnTabBarWheel(object sender, System.Windows.Input.MouseWheelEventArgs e)
    {
        int next = (CurrentPageIndex + (e.Delta < 0 ? 1 : -1) + _pages.Length) % _pages.Length;
        SelectPage(next);
        PageSelected?.Invoke(next);
        e.Handled = true;
    }

    // ---------- 剪贴板工作台与文件中转交互 ----------
    private Point _fileDragOrigin;
    private bool _fileDragPending;

    private void OnClipFilter(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string flt }) return;
        SyncFilterButtons(flt);
        if (DataContext is PanelData pd) pd.ClipFilter = flt;
    }

    private void SyncFilterButtons(string active)
    {
        var accent = TryFindResource("Accent") as SolidColorBrush;
        var fg = TryFindResource("Fg") as Brush ?? Brushes.White;
        var dim = TryFindResource("FgDim") as Brush ?? Brushes.Gray;
        foreach (var b in _filterBtns)
        {
            bool on = (b.Tag as string) == active;
            if (on && accent is not null)
            {
                var bg = new SolidColorBrush(accent.Color) { Opacity = 0.25 };
                bg.Freeze();
                b.Background = bg;
            }
            else
            {
                b.Background = Brushes.Transparent;
            }
            b.Foreground = on ? fg : dim;
            b.FontWeight = on ? FontWeights.SemiBold : FontWeights.Normal;
        }
    }

    private void OnClipboardItemClick(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: PanelData.ClipboardRow row }) return;
        // 对齐 macOS 版 ClipPicked：图片条目点击直接弹出大图预览窗（支持存下载与复制），文本条目写回剪贴板
        if (row.IsImage && row.Raw.ImagePng is { Length: > 0 } png)
        {
            try
            {
                ShowSinglePreviewWindow(new ImagePreviewWindow(png, row.Preview, CurrentPalette));
                shelfHint.Text = "已打开图片大图预览（按 Esc 关闭）";
            }
            catch
            {
                ClipboardService.CopyBack(row.Raw);
            }
            e.Handled = true;
            return;
        }
        if (ClipboardService.CopyBack(row.Raw))
            shelfHint.Text = Island.Core.Monitoring.I18n.T($"✓ 已写回剪贴板（{DateTime.Now:HH:mm:ss}）");
        else
            shelfHint.Text = Island.Core.Monitoring.I18n.T("剪贴板正被其它程序占用，请稍后重试");
        e.Handled = true;
    }

    private void OnClipboardItemRightClick(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: PanelData.ClipboardRow row } fe) return;
        // 对齐 macOS 版剪贴板右键菜单：复制 / 查看详情(或查看大图) / 标记常驻 / 删除
        var cm = new ContextMenu();
        FluentChrome.ApplyContextMenuTheme(cm, CurrentPalette);
        var miCopy = new MenuItem { Header = "复制回剪贴板" };
        miCopy.Click += (_, _) =>
        {
            shelfHint.Text = ClipboardService.CopyBack(row.Raw)
                ? Island.Core.Monitoring.I18n.T($"✓ 已写回剪贴板（{DateTime.Now:HH:mm:ss}）")
                : Island.Core.Monitoring.I18n.T("剪贴板正被其它程序占用，请稍后重试");
        };
        cm.Items.Add(miCopy);

        var miDetail = new MenuItem { Header = row.IsImage ? "查看大图预览" : "查看完整详情" };
        miDetail.Click += (_, _) =>
        {
            try
            {
                if (row.IsImage && row.Raw.ImagePng is { Length: > 0 } png)
                    ShowSinglePreviewWindow(new ImagePreviewWindow(png, row.Preview, CurrentPalette));
                else
                    ShowSinglePreviewWindow(new ClipDetailWindow(row.Raw, CurrentPalette));
            }
            catch { }
        };
        cm.Items.Add(miDetail);

        var miPin = new MenuItem { Header = row.Pinned ? "取消常驻置顶" : "★ 标记为常驻（不淘汰）" };
        miPin.Click += (_, _) =>
        {
            ClipboardService.TogglePin(row.Raw.At, row.Raw.Sequence, row.Raw.Full);
            if (DataContext is PanelData pd) pd.UpdateClipboard(force: true);
            shelfHint.Text = Island.Core.Monitoring.I18n.T(row.Pinned ? "已取消常驻" : "★ 已标记为常驻（不随上限淘汰）");
        };
        cm.Items.Add(miPin);
        cm.Items.Add(new Separator());

        var miDel = new MenuItem { Header = "删除该条" };
        miDel.Click += (_, _) =>
        {
            ClipboardService.Remove(row.Raw.At, row.Raw.Sequence, row.Raw.Full);
            if (DataContext is PanelData pd) pd.UpdateClipboard(force: true);
            shelfHint.Text = Island.Core.Monitoring.I18n.T("已删除该条剪贴板记录");
        };
        cm.Items.Add(miDel);
        FluentChrome.LocalizeTree(cm);

        cm.PlacementTarget = fe;
        cm.IsOpen = true;
        e.Handled = true;
    }

    private void OnClipboardPinClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: PanelData.ClipboardRow row }) return;
        ClipboardService.TogglePin(row.Raw.At, row.Raw.Sequence, row.Raw.Full);
        if (DataContext is PanelData pd) pd.UpdateClipboard(force: true);
        e.Handled = true;
    }

    private void OnClipboardDeleteClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: PanelData.ClipboardRow row }) return;
        ClipboardService.Remove(row.Raw.At, row.Raw.Sequence, row.Raw.Full);
        if (DataContext is PanelData pd) pd.UpdateClipboard(force: true);
        shelfHint.Text = "已删除该条剪贴板记录";
        e.Handled = true;
    }

    private void OnClipboardClear(object sender, RoutedEventArgs e)
    {
        ClipboardService.Clear(keepPinned: true);
        if (DataContext is PanelData pd) pd.UpdateClipboard(force: true);
        shelfHint.Text = "已清空非常驻记录（常驻项已保留）";
    }

    private void OnClipboardExport(object sender, RoutedEventArgs e)
    {
        string? dir = ClipboardService.ExportToDownloads();
        shelfHint.Text = dir is not null ? "✓ 已导出到下载目录并打开" : "暂无可导出的剪贴板条目";
    }

    private void OnFileItemMouseDown(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        _fileDragOrigin = e.GetPosition(this);
        _fileDragPending = true;
    }

    private void OnFileItemMouseMove(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (!_fileDragPending || e.LeftButton != System.Windows.Input.MouseButtonState.Pressed)
        {
            _fileDragPending = false;
            return;
        }
        var cur = e.GetPosition(this);
        if (Math.Abs(cur.X - _fileDragOrigin.X) < SystemParameters.MinimumHorizontalDragDistance &&
            Math.Abs(cur.Y - _fileDragOrigin.Y) < SystemParameters.MinimumVerticalDragDistance)
            return;

        _fileDragPending = false;
        if (sender is FrameworkElement { DataContext: PanelData.FileRow row } fe && System.IO.File.Exists(row.Full))
        {
            try
            {
                var data = new DataObject(DataFormats.FileDrop, new[] { row.Full });
                DragDrop.DoDragDrop(fe, data, DragDropEffects.Copy);
            }
            catch { }
        }
    }

    private void OnFileItemClick(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        _fileDragPending = false;
        if (sender is not FrameworkElement { DataContext: PanelData.FileRow row }) return;
        if (!System.IO.File.Exists(row.Full))
        {
            FileTrayService.Remove(row.Full);
            if (DataContext is PanelData pd) pd.ForceRefreshShelf();
            shelfHint.Text = "原文件已移动或删除，已从列表移除";
            return;
        }
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = "explorer.exe",
                Arguments = $"/select,\"{row.Full}\"",
                UseShellExecute = true,
            });
        }
        catch { }
        e.Handled = true;
    }

    private void OnFileItemRightClick(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        _fileDragPending = false;
        if (sender is not FrameworkElement { DataContext: PanelData.FileRow row }) return;
        FileTrayService.Remove(row.Full);
        if (DataContext is PanelData pd) pd.ForceRefreshShelf();
        e.Handled = true;
    }

    // ---------- 多显示器无级 DDC/CI + WMI 控制卡片 ----------
    private int _displayGen;

    private void RefreshDisplayCards()
    {
        int gen = ++_displayGen;
        if (displayCardsHost.Children.Count == 0)
        {
            displayCardsHost.Children.Add(new Border
            {
                Background = TryFindResource("CardBg") as Brush,
                BorderBrush = TryFindResource("CardBorder") as Brush,
                BorderThickness = new Thickness(0.85),
                CornerRadius = new CornerRadius(11),
                Padding = new Thickness(12, 9, 12, 9),
                Margin = new Thickness(0, 0, 0, 7),
                Child = new TextBlock
                {
                    Text = Island.Core.Monitoring.I18n.T("正在检测显示器控制通道（WMI / DDC-CI）…"),
                    FontSize = 10.5,
                    Foreground = TryFindResource("FgDim") as Brush,
                },
            });
        }

        Task.Run(ControlService.ListDisplays).ContinueWith(t =>
        {
            Dispatcher.BeginInvoke(() =>
            {
                if (gen != _displayGen) return;
                displayCardsHost.Children.Clear();
                if (t.Status != TaskStatus.RanToCompletion || t.Result.Count == 0)
                {
                    displayCardsHost.Children.Add(BuildUnsupportedDisplayCard());
                    FluentChrome.LocalizeTree(displayCardsHost);
                    return;
                }
                bool hasBuiltin = t.Result.Any(s => s.Builtin);
                bool hasExternal = t.Result.Any(s => !s.Builtin);
                if (_builtinTurnedOff && !hasBuiltin)
                    displayCardsHost.Children.Add(BuildBuiltinRestorerCard());
                foreach (var scr in t.Result)
                    displayCardsHost.Children.Add(BuildDisplayCard(scr, hasBuiltin, hasExternal));
                FluentChrome.LocalizeTree(displayCardsHost);
            });
        });
    }

    private void SavePref(string key, Func<ControlService.DisplayPref, ControlService.DisplayPref> mutate)
    {
        var cur = _displayPrefs.TryGetValue(key, out var p) ? p : new ControlService.DisplayPref();
        var next = mutate(cur);
        _displayPrefs[key] = next;
        ControlService.SetBrightnessRange(key, next.Min, next.Max);
        DisplayPreferencesChanged?.Invoke(ControlService.SerializeDisplayPrefs(_displayPrefs));
    }

    private UIElement BuildBuiltinRestorerCard()
    {
        var fg = TryFindResource("Fg") as Brush ?? Brushes.White;
        var dim = TryFindResource("FgDim") as Brush ?? Brushes.Gray;
        var stack = new StackPanel();
        stack.Children.Add(new TextBlock
        {
            Text = "内置笔记本屏幕（已关闭）", FontSize = 12, FontWeight = FontWeights.SemiBold, Foreground = fg,
        });
        stack.Children.Add(new TextBlock
        {
            Text = _builtinRevertLeft > 0
                ? $"{_builtinRevertLeft} 秒后自动恢复 · 点「保持关闭」确认仅用外接屏"
                : "已保持关闭 · 可随时点击下方恢复内置屏幕",
            FontSize = 10, Foreground = dim, Margin = new Thickness(0, 3, 0, 8),
        });
        var btns = new StackPanel { Orientation = Orientation.Horizontal };
        var restoreBtn = new Button
        {
            Content = "恢复内置屏幕", Height = 24, Padding = new Thickness(10, 0, 10, 0),
            Margin = new Thickness(0, 0, 8, 0), FontSize = 10.5, Foreground = fg,
            Background = TryFindResource("Accent") as Brush, Style = (Style)FindResource("FlatBtn"),
        };
        restoreBtn.Click += (_, _) =>
        {
            _builtinRevertTimer.Stop();
            _builtinRevertLeft = 0;
            _builtinTurnedOff = false;
            Task.Run(() => ControlService.SwitchBuiltinDisplay(turnOff: false));
            RefreshDisplayCards();
        };
        btns.Children.Add(restoreBtn);
        if (_builtinRevertLeft > 0)
        {
            var keepBtn = new Button
            {
                Content = "保持关闭", Height = 24, Padding = new Thickness(10, 0, 10, 0),
                FontSize = 10.5, Foreground = fg, Style = (Style)FindResource("FlatBtn"),
            };
            keepBtn.Click += (_, _) =>
            {
                _builtinRevertTimer.Stop();
                _builtinRevertLeft = 0;
                RefreshDisplayCards();
            };
            btns.Children.Add(keepBtn);
        }
        stack.Children.Add(btns);
        return new Border
        {
            Background = TryFindResource("CardBg") as Brush,
            BorderBrush = TryFindResource("CardBorder") as Brush,
            BorderThickness = new Thickness(0.85),
            CornerRadius = new CornerRadius(11),
            Padding = new Thickness(12, 9, 12, 9),
            Margin = new Thickness(0, 0, 0, 7),
            Child = stack,
        };
    }

    private UIElement BuildUnsupportedDisplayCard()
    {
        return new Border
        {
            Background = TryFindResource("CardBg") as Brush,
            BorderBrush = TryFindResource("CardBorder") as Brush,
            BorderThickness = new Thickness(0.85),
            CornerRadius = new CornerRadius(11),
            Padding = new Thickness(12, 9, 12, 9),
            Margin = new Thickness(0, 0, 0, 7),
            Child = new TextBlock
            {
                Text = "当前显示器未开放 WMI / DDC-CI 硬件调光接口（外接显示器可在 OSD 菜单中开启 DDC/CI）",
                FontSize = 10,
                TextWrapping = TextWrapping.Wrap,
                Foreground = TryFindResource("FgDim") as Brush,
            },
        };
    }

    private UIElement BuildDisplayCard(ControlService.DisplayScreenInfo scr, bool hasBuiltin, bool hasExternal)
    {
        var fg = TryFindResource("Fg") as Brush ?? Brushes.White;
        var dim = TryFindResource("FgDim") as Brush ?? Brushes.Gray;
        var accent = TryFindResource("Accent") as SolidColorBrush;
        var pref = _displayPrefs.TryGetValue(scr.Key, out var existingPref) ? existingPref : new ControlService.DisplayPref();
        var stack = new StackPanel();

        // 卡片标题行：屏幕名称 + 类型副标题
        var head = new DockPanel { Margin = new Thickness(0, 0, 0, 6) };
        var tag = new TextBlock
        {
            Text = scr.Builtin ? "内置屏幕" : "DDC/CI 外接屏",
            FontSize = 9.5,
            Foreground = (Brush?)accent ?? fg,
            VerticalAlignment = VerticalAlignment.Center,
        };
        DockPanel.SetDock(tag, Dock.Right);
        head.Children.Add(tag);
        head.Children.Add(new TextBlock
        {
            Text = scr.Name,
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            Foreground = fg,
            TextTrimming = TextTrimming.CharacterEllipsis,
        });
        stack.Children.Add(head);

        Slider? briSlider = null;
        Slider? conSlider = null;
        Slider? volSlider = null;
        int liveBri = scr.Brightness ?? 50;
        int liveCon = scr.Contrast ?? 50;
        int liveVol = scr.Volume ?? 50;

        if (scr.Brightness is { } bri)
        {
            stack.Children.Add(BuildDisplaySliderRow("亮度", bri, fg, dim, out briSlider,
                pct =>
                {
                    liveBri = pct;
                    ControlService.QueueDisplayWrite(scr.Key, ControlService.DisplayControlKind.Brightness, pct);
                    if (scr.Builtin)
                        Task.Run(() => ControlService.SyncExternalFollowBrightness(_displayPrefs, force: true));
                }));

            // 护眼快捷档：15% / 45% / 75% / 100%
            var presets = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(58, 2, 0, 4) };
            presets.Children.Add(new TextBlock
            {
                Text = "快捷：", FontSize = 9.5, Foreground = dim,
                VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 4, 0),
            });
            foreach (var p in new[] { 15, 45, 75, 100 })
            {
                int target = p;
                var pb = new Button
                {
                    Content = $"{target}%", Height = 20, Padding = new Thickness(7, 0, 7, 0),
                    Margin = new Thickness(0, 0, 4, 0), FontSize = 9.5, Foreground = dim,
                    Style = (Style)FindResource("FlatBtn"),
                };
                var targetSlider = briSlider;
                pb.Click += (_, _) => { if (targetSlider is not null) targetSlider.Value = Math.Clamp(target, pref.Min, pref.Max); };
                presets.Children.Add(pb);
            }
            stack.Children.Add(presets);
        }

        // 内置笔记本屏 + 存在外接屏：支持一键关闭内置屏（带 15 秒未确认自动恢复护栏，对齐 macOS 版）
        if (scr.Builtin && hasExternal)
        {
            var offBtn = new Button
            {
                Content = "关闭内置屏幕（仅用外接屏 · 15秒安全确认）",
                Height = 24, Padding = new Thickness(10, 0, 10, 0),
                Margin = new Thickness(0, 4, 0, 2), HorizontalAlignment = HorizontalAlignment.Left,
                FontSize = 10, Foreground = dim, Style = (Style)FindResource("FlatBtn"),
            };
            offBtn.Click += (_, _) =>
            {
                _builtinTurnedOff = true;
                _builtinRevertLeft = 15;
                _builtinRevertTimer.Start();
                Task.Run(() => ControlService.SwitchBuiltinDisplay(turnOff: true));
                RefreshDisplayCards();
            };
            stack.Children.Add(offBtn);
        }

        // 外接屏专属：三档亮度范围（对齐 macOS 屏幕页：全范围 0–100 / 护眼 10–90 / 窄范围 20–80）
        if (!scr.Builtin && scr.Brightness is not null)
        {
            var rangeRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 3, 0, 4) };
            rangeRow.Children.Add(new TextBlock
            {
                Text = "亮度范围", Width = 58, FontSize = 10, Foreground = dim,
                VerticalAlignment = VerticalAlignment.Center,
            });
            foreach (var (rLabel, rMin, rMax) in new[] { ("0–100", 0, 100), ("护眼 10–90", 10, 90), ("窄 20–80", 20, 80) })
            {
                bool active = pref.Min == rMin && pref.Max == rMax;
                int lo = rMin, hi = rMax;
                var rb = new Button
                {
                    Content = rLabel, Height = 21, Padding = new Thickness(7, 0, 7, 0),
                    Margin = new Thickness(0, 0, 4, 0), FontSize = 9.5,
                    Foreground = active ? fg : dim,
                    Background = active && accent is not null
                        ? RenderKit.Faint(accent.Color, 0.25)
                        : Brushes.Transparent,
                    Style = (Style)FindResource("FlatBtn"),
                };
                rb.Click += (_, _) =>
                {
                    SavePref(scr.Key, p => p with { Min = lo, Max = hi });
                    RefreshDisplayCards();
                };
                rangeRow.Children.Add(rb);
            }
            stack.Children.Add(rangeRow);
        }

        if (!scr.Builtin && scr.Contrast is { } con)
        {
            stack.Children.Add(BuildDisplaySliderRow("对比度", con, fg, dim, out conSlider,
                pct => { liveCon = pct; ControlService.QueueDisplayWrite(scr.Key, ControlService.DisplayControlKind.Contrast, pct); }));
        }

        // 外接屏自动跟随内建屏亮度开关（仅存在内建屏时出现）
        if (!scr.Builtin && hasBuiltin && scr.Brightness is not null)
        {
            var followRow = new DockPanel { Margin = new Thickness(0, 4, 0, 4) };
            var cb = new CheckBox
            {
                IsChecked = pref.FollowBuiltin,
                VerticalAlignment = VerticalAlignment.Center,
            };
            cb.Click += (_, _) =>
            {
                bool on = cb.IsChecked == true;
                SavePref(scr.Key, p => p with { FollowBuiltin = on });
                if (on) Task.Run(() => ControlService.SyncExternalFollowBrightness(_displayPrefs, force: true));
            };
            DockPanel.SetDock(cb, Dock.Right);
            followRow.Children.Add(cb);
            followRow.Children.Add(new TextBlock
            {
                Text = "自动亮度 · 跟随内建屏", FontSize = 10.5, Foreground = fg,
                VerticalAlignment = VerticalAlignment.Center,
            });
            stack.Children.Add(followRow);
        }

        if (!scr.Builtin && scr.Volume is { } vol)
        {
            stack.Children.Add(BuildDisplaySliderRow("屏幕音量", vol, fg, dim, out volSlider,
                pct => { liveVol = pct; ControlService.QueueDisplayWrite(scr.Key, ControlService.DisplayControlKind.Volume, pct); }));
        }

        // 外接屏静音开关（仅显示器支持 VCP 0x8D 时展示）
        if (!scr.Builtin && scr.Mute is { } mv)
        {
            var muteRow = new DockPanel { Margin = new Thickness(0, 2, 0, 4) };
            bool isMuted = mv == 1;
            var mcb = new CheckBox { IsChecked = isMuted, VerticalAlignment = VerticalAlignment.Center };
            mcb.Click += (_, _) =>
            {
                bool nextMute = mcb.IsChecked == true;
                ControlService.QueueDisplayWrite(scr.Key, ControlService.DisplayControlKind.Mute, nextMute ? 1 : 2);
            };
            DockPanel.SetDock(mcb, Dock.Right);
            muteRow.Children.Add(mcb);
            muteRow.Children.Add(new TextBlock { Text = "屏幕静音", FontSize = 10.5, Foreground = dim, VerticalAlignment = VerticalAlignment.Center });
            stack.Children.Add(muteRow);
        }

        // 外接屏折叠区：RGB 三原色硬件增益 + 颜色重置 + 预设保存/恢复（对齐 macOS 屏幕页 Lunar 功能）
        if (!scr.Builtin && (scr.Brightness is not null || scr.Red is not null))
        {
            bool open = _expandedDisplayColor.Contains(scr.Key);
            var toggleBtn = new Button
            {
                Content = open ? "⌄ 收起颜色与预设" : "› 颜色增益（RGB）与预设",
                Height = 22, Padding = new Thickness(6, 0, 6, 0), Margin = new Thickness(0, 4, 0, 2),
                HorizontalAlignment = HorizontalAlignment.Left, FontSize = 10,
                Foreground = (Brush?)accent ?? dim, Style = (Style)FindResource("FlatBtn"),
            };
            toggleBtn.Click += (_, _) =>
            {
                if (!_expandedDisplayColor.Remove(scr.Key)) _expandedDisplayColor.Add(scr.Key);
                RefreshDisplayCards();
            };
            stack.Children.Add(toggleBtn);

            if (open)
            {
                Slider? rSl = null, gSl = null, bSl = null;
                stack.Children.Add(BuildDisplaySliderRow("红增益", scr.Red ?? 100, RenderKit.BrushOf(Color.FromRgb(0xFF, 0x6B, 0x6B)), dim, out rSl,
                    pct => ControlService.QueueDisplayWrite(scr.Key, ControlService.DisplayControlKind.Red, pct)));
                stack.Children.Add(BuildDisplaySliderRow("绿增益", scr.Green ?? 100, RenderKit.BrushOf(Color.FromRgb(0x5A, 0xD1, 0x5A)), dim, out gSl,
                    pct => ControlService.QueueDisplayWrite(scr.Key, ControlService.DisplayControlKind.Green, pct)));
                stack.Children.Add(BuildDisplaySliderRow("蓝增益", scr.Blue ?? 100, RenderKit.BrushOf(Color.FromRgb(0x6B, 0x9C, 0xFF)), dim, out bSl,
                    pct => ControlService.QueueDisplayWrite(scr.Key, ControlService.DisplayControlKind.Blue, pct)));

                var actionRow = new WrapPanel { Margin = new Thickness(0, 4, 0, 2) };
                var resetColor = new Button
                {
                    Content = "重置颜色", Height = 22, Padding = new Thickness(8, 0, 8, 0),
                    Margin = new Thickness(0, 0, 6, 2), FontSize = 10, Foreground = fg,
                    Style = (Style)FindResource("FlatBtn"),
                };
                resetColor.Click += (_, _) =>
                {
                    ControlService.ResetDisplayColor(scr.Key);
                    if (rSl is not null) rSl.Value = 100;
                    if (gSl is not null) gSl.Value = 100;
                    if (bSl is not null) bSl.Value = 100;
                };
                actionRow.Children.Add(resetColor);

                var savePreset = new Button
                {
                    Content = pref.PresetBrightness is null ? "保存为预设" : "更新预设",
                    Height = 22, Padding = new Thickness(8, 0, 8, 0),
                    Margin = new Thickness(0, 0, 6, 2), FontSize = 10, Foreground = fg,
                    Style = (Style)FindResource("FlatBtn"),
                };
                savePreset.Click += (_, _) =>
                {
                    SavePref(scr.Key, p => p with
                    {
                        PresetBrightness = liveBri,
                        PresetContrast = scr.Contrast is not null ? liveCon : p.PresetContrast,
                        PresetVolume = scr.Volume is not null ? liveVol : p.PresetVolume,
                    });
                    RefreshDisplayCards();
                };
                actionRow.Children.Add(savePreset);

                if (pref.PresetBrightness is { } pbVal)
                {
                    var restorePreset = new Button
                    {
                        Content = $"恢复预设 ({pbVal}%)", Height = 22, Padding = new Thickness(8, 0, 8, 0),
                        Margin = new Thickness(0, 0, 6, 2), FontSize = 10, Foreground = (Brush?)accent ?? fg,
                        Style = (Style)FindResource("FlatBtn"),
                    };
                    restorePreset.Click += (_, _) =>
                    {
                        if (briSlider is not null) briSlider.Value = Math.Clamp(pbVal, pref.Min, pref.Max);
                        if (pref.PresetContrast is { } pc && conSlider is not null) conSlider.Value = pc;
                        if (pref.PresetVolume is { } pv && volSlider is not null) volSlider.Value = pv;
                    };
                    actionRow.Children.Add(restorePreset);
                }
                stack.Children.Add(actionRow);
            }
        }

        if (scr.Brightness is null && scr.Contrast is null && scr.Volume is null)
        {
            stack.Children.Add(new TextBlock
            {
                Text = "该显示器未响应 DDC/CI 控制指令",
                FontSize = 10,
                Foreground = dim,
            });
        }

        return new Border
        {
            Background = TryFindResource("CardBg") as Brush,
            BorderBrush = TryFindResource("CardBorder") as Brush,
            BorderThickness = new Thickness(0.85),
            CornerRadius = new CornerRadius(11),
            Padding = new Thickness(12, 9, 12, 9),
            Margin = new Thickness(0, 0, 0, 7),
            Child = stack,
        };
    }

    private static UIElement BuildDisplaySliderRow(string label, int initial, Brush fg, Brush dim,
        out Slider sliderOut, Action<int> onChanged)
    {
        var row = new DockPanel { Margin = new Thickness(0, 3, 0, 3) };
        row.Children.Add(new TextBlock
        {
            Text = label, Width = 58, FontSize = 11,
            Foreground = dim, VerticalAlignment = VerticalAlignment.Center,
        });
        var valTb = new TextBlock
        {
            Text = $"{initial}%", Width = 42, FontSize = 11.5,
            FontWeight = FontWeights.SemiBold, TextAlignment = TextAlignment.Right,
            Foreground = fg, VerticalAlignment = VerticalAlignment.Center,
        };
        DockPanel.SetDock(valTb, Dock.Right);
        row.Children.Add(valTb);

        var sl = new Slider
        {
            Minimum = 0, Maximum = 100, Value = Math.Clamp(initial, 0, 100),
            TickFrequency = 1, IsSnapToTickEnabled = true,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 8, 0),
        };
        sl.ValueChanged += (_, e) =>
        {
            int pct = (int)Math.Round(e.NewValue);
            valTb.Text = $"{pct}%";
            onChanged(pct);
        };
        row.Children.Add(sl);
        sliderOut = sl;
        return row;
    }

    // ---------- 音量 / 电源计划 / 系统开关 ----------
    private void OnVolumeSlider(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (DataContext is PanelData pd && Math.Abs(e.NewValue - pd.VolumeValue) > 0.001)
            pd.ApplyVolume(e.NewValue);
    }

    private void OnMuteToggle(object sender, RoutedEventArgs e)
    {
        if (DataContext is PanelData pd) pd.ApplyToggleMute();
    }

    private void OnMicToggle(object sender, RoutedEventArgs e)
    {
        if (DataContext is not PanelData pd) return;
        pd.ApplyToggleMicMute();
        btnMic.Content = Island.Core.Monitoring.I18n.T(pd.MicMuted ? "已静音" : "麦克风");
    }

    private void OnCleanMemory(object sender, RoutedEventArgs e)
    {
        if (_cleaning) return;
        _cleaning = true;
        memCleanResult.Text = "正在清理…";
        ControlService.CleanMemoryAsync().ContinueWith(t =>
        {
            Dispatcher.BeginInvoke(() =>
            {
                _cleaning = false;
                if (t.Status != TaskStatus.RanToCompletion)
                {
                    memCleanResult.Text = "清理失败";
                    return;
                }
                long freed = t.Result;
                memCleanResult.Text = freed > 0
                    ? Island.Core.Monitoring.I18n.T($"已释放 {freed} MB")
                    : Island.Core.Monitoring.I18n.Pick("已清理（0 MB）", "Cleaned (0 MB)", "解放済み (0 MB)", "已清理（0 MB）");
            });
        });
    }

    private bool _cleaning;
    private int _powerPlanGen;

    private void RefreshPowerPlans()
    {
        int gen = ++_powerPlanGen;
        powerPlanHost.Children.Clear();
        powerPlanHost.Children.Add(new TextBlock
        {
            Text = Island.Core.Monitoring.I18n.T("读取中…"), FontSize = 10,
            Foreground = TryFindResource("FgDim") as Brush,
        });
        Task.Run(ControlService.GetPowerPlans).ContinueWith(t =>
        {
            Dispatcher.BeginInvoke(() =>
            {
                if (gen != _powerPlanGen) return;
                if (t.Status != TaskStatus.RanToCompletion)
                {
                    powerPlanHost.Children.Clear();
                    powerPlanHost.Children.Add(new TextBlock
                    {
                        Text = Island.Core.Monitoring.I18n.T("读取失败"), FontSize = 10,
                        Foreground = TryFindResource("FgDim") as Brush,
                    });
                    return;
                }
                var (plans, active) = t.Result;
                FillPowerPlans(plans, active);
            });
        });
    }

    private void FillPowerPlans(List<(string Id, string Name)> plans, int active)
    {
        powerPlanHost.Children.Clear();
        var accent = TryFindResource("Accent") as SolidColorBrush;
        for (int idx = 0; idx < plans.Count; idx++)
        {
            var (id, name) = plans[idx];
            var b = new Button
            {
                Content = name,
                Height = 24,
                Padding = new Thickness(9, 0, 9, 0),
                Margin = new Thickness(4, 1, 0, 1),
                FontSize = 10.5,
                Style = (Style)FindResource("PillBtn"),
                Foreground = TryFindResource("Fg") as Brush,
                Tag = id,
            };
            if (idx == active && accent is not null)
            {
                var bg = new SolidColorBrush(accent.Color) { Opacity = 0.28 };
                bg.Freeze();
                b.Background = bg;
                b.BorderBrush = accent;
            }
            b.Click += (_, _) =>
            {
                if (b.Tag is not string guid) return;
                b.IsEnabled = false;
                Task.Run(() => ControlService.SetPowerPlan(guid)).ContinueWith(t =>
                {
                    Dispatcher.BeginInvoke(() =>
                    {
                        b.IsEnabled = true;
                        if (t.Status == TaskStatus.RanToCompletion && t.Result)
                            RefreshPowerPlans();
                    });
                });
            };
            powerPlanHost.Children.Add(b);
        }
        if (plans.Count == 0)
            powerPlanHost.Children.Add(new TextBlock
            {
                Text = "读取失败", FontSize = 10,
                Foreground = TryFindResource("FgDim") as Brush,
            });
    }

    private void OnLightThemeToggle(object sender, RoutedEventArgs e)
    {
        if (_suppressToggle) return;
        if (DataContext is PanelData pd && sender is CheckBox cb)
            pd.ApplyLightTheme(cb.IsChecked == true);
    }

    private void OnNightLightToggle(object sender, RoutedEventArgs e)
    {
        if (_suppressToggle) return;
        if (DataContext is PanelData pd && sender is CheckBox cb)
            pd.ApplyNightLight(cb.IsChecked == true);
    }

    private void OnClickThroughToggle(object sender, RoutedEventArgs e)
    {
        if (_suppressToggle) return;
        if (DataContext is PanelData pd && sender is CheckBox cb)
        {
            pd.ApplyClickThrough(cb.IsChecked == true);
            if (cb.IsChecked == true) CloseRequested?.Invoke();
        }
    }

    private void OnPage(object sender, RoutedEventArgs e)
    {
        if (sender is Button b && int.TryParse(b.Tag?.ToString(), out int i))
        {
            SelectPage(i);
            PageSelected?.Invoke(i);
        }
    }

    public void SelectPage(int idx)
    {
        if (idx < 0 || idx >= _pages.Length) return;
        CurrentPageIndex = idx;
        for (int i = 0; i < _pages.Length; i++)
            _pages[i].Visibility = i == idx ? Visibility.Visible : Visibility.Collapsed;

        if (idx == ShelfPageIndex && DataContext is PanelData shelfPd)
            shelfPd.ForceRefreshShelf();

        // 仅在面板实际可见时触发显示器 DDC/CI 与电源计划后台枚举，避免启动收起态空跑 WMI / powercfg
        if (idx == ControlPageIndex && IsVisible)
        {
            RefreshDisplayCards();
            RefreshPowerPlans();
            if (DataContext is PanelData pd)
                btnMic.Content = Island.Core.Monitoring.I18n.T(pd.MicMuted ? "已静音" : "麦克风");
        }

        RefreshTabStyles();
        SyncTabRailTarget(snap: !IsVisible || !IsLoaded || _tabNeedsSnap);
    }

    /// <summary>仅刷新页签高亮画刷（供主题资源更新调用，不重复触发页面数据加载）。</summary>
    public void RefreshTabStyles()
    {
        var accent = TryFindResource("Accent") as SolidColorBrush;
        var fg = TryFindResource("Fg") as Brush ?? Brushes.White;
        var dim = TryFindResource("FgDim") as Brush ?? Brushes.Gray;
        tabGlassLayer.Palette = CurrentPalette;
        tabGlassLayer.GlassReflection = _glassReflection;
        tabGlassLayer.InvalidateVisual();

        for (int i = 0; i < _pageBtns.Length; i++)
        {
            bool on = i == CurrentPageIndex;
            // 选中态底衬统一交给底层连续液态玻璃滑块 tabGlassLayer 渲染，避免双层底色叠脏
            _pageBtns[i].Background = Brushes.Transparent;
            _pageIcons[i].Stroke = on && accent is not null ? accent : dim;
            _pageLabels[i].Foreground = on ? fg : dim;
            _pageLabels[i].FontWeight = on ? FontWeights.SemiBold : FontWeights.Normal;
        }
    }

    private bool TryMeasureTabSlot(int index, out double centerX, out double width, out double avgStride)
    {
        centerX = 0; width = 0; avgStride = 56;
        if (index < 0 || index >= _pageBtns.Length) return false;
        var btn = _pageBtns[index];
        if (btn.ActualWidth <= 1 || tabRailHost.ActualWidth <= 1) return false;
        Point pt = btn.TranslatePoint(new Point(0, 0), tabRailHost);
        width = btn.ActualWidth;
        centerX = pt.X + width * 0.5;
        avgStride = Math.Max(28.0, tabRailHost.ActualWidth / _pageBtns.Length);
        return true;
    }

    private void SyncTabRailTarget(bool snap)
    {
        if (!TryMeasureTabSlot(CurrentPageIndex, out double cx, out double w, out double stride))
        {
            _tabNeedsSnap = true;
            return;
        }
        bool reduced = _glassReflection == LiquidGlassStyle.Off || CurrentPalette.SquareCorners;
        if (snap || reduced || !_tabRail.IsInitialized)
        {
            _tabRail.SnapTo(cx, w, stride);
            _tabNeedsSnap = false;
            tabGlassLayer.InvalidateVisual();
        }
        else
        {
            _tabRail.GlideTo(cx, w, stride, reducedMotion: false);
            WakeLiquidTimer();
        }
    }

    private int ClosestTabIndex(double localX)
    {
        int best = CurrentPageIndex;
        double bestDist = double.MaxValue;
        for (int i = 0; i < _pageBtns.Length; i++)
        {
            if (!TryMeasureTabSlot(i, out double cx, out _, out _)) continue;
            double d = Math.Abs(localX - cx);
            if (d < bestDist) { bestDist = d; best = i; }
        }
        return best;
    }

    private void OnTabRailMouseDown(object sender, MouseButtonEventArgs e)
    {
        _tabDownPos = e.GetPosition(tabRailHost);
        _tabPointerDown = true;
        _tabScrubbing = false;
    }

    private void OnTabRailMouseMove(object sender, MouseEventArgs e)
    {
        if (!_tabPointerDown) return;
        if (e.LeftButton != MouseButtonState.Pressed)
        {
            _tabPointerDown = false;
            if (_tabScrubbing)
            {
                _tabScrubbing = false;
                tabRailBorder.ReleaseMouseCapture();
                SyncTabRailTarget(snap: false);
            }
            return;
        }
        Point p = e.GetPosition(tabRailHost);
        if (!_tabScrubbing && Math.Abs(p.X - _tabDownPos.X) >= 5.0)
        {
            if (TryMeasureTabSlot(CurrentPageIndex, out double cx, out double w, out double stride))
            {
                _tabScrubbing = true;
                tabRailBorder.CaptureMouse();
                _tabRail.BeginDrag(cx, w, stride);
                WakeLiquidTimer();
            }
        }
        if (_tabScrubbing
            && TryMeasureTabSlot(0, out double minCx, out _, out _)
            && TryMeasureTabSlot(_pageBtns.Length - 1, out double maxCx, out _, out _))
        {
            int near = ClosestTabIndex(p.X);
            TryMeasureTabSlot(near, out _, out double nearW, out _);
            _tabRail.DragTo(p.X, minCx, maxCx, nearW);
            if (near != CurrentPageIndex)
            {
                CurrentPageIndex = near;
                for (int i = 0; i < _pages.Length; i++)
                    _pages[i].Visibility = i == near ? Visibility.Visible : Visibility.Collapsed;
                RefreshTabStyles();
            }
            WakeLiquidTimer();
            e.Handled = true;
        }
    }

    private void OnTabRailMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (!_tabPointerDown) return;
        _tabPointerDown = false;
        if (!_tabScrubbing) return;
        _tabScrubbing = false;
        tabRailBorder.ReleaseMouseCapture();
        Point p = e.GetPosition(tabRailHost);
        int picked = ClosestTabIndex(p.X);
        SelectPage(picked);
        PageSelected?.Invoke(picked);
        if (TryMeasureTabSlot(picked, out double cx, out double w, out _))
        {
            bool reduced = _glassReflection == LiquidGlassStyle.Off || CurrentPalette.SquareCorners;
            _tabRail.EndDrag(cx, w, reduced);
            WakeLiquidTimer();
        }
        e.Handled = true;
    }

    // ---------- 滑杆水滴滑块弹性拉伸（音量与全部显示器 DDC 滑杆共享单组路由监听器） ----------
    private void OnSliderThumbDragStarted(object sender, DragStartedEventArgs e)
    {
        if (_glassReflection == LiquidGlassStyle.Off || CurrentPalette.SquareCorners) return;
        if (e.OriginalSource is Thumb thumb && thumb.Parent is Track && thumb.RenderTransform is ScaleTransform st)
        {
            if (_activeThumbScale is not null && !ReferenceEquals(_activeThumbScale, st))
            {
                _activeThumbScale.ScaleX = 1.0;
                _activeThumbScale.ScaleY = 1.0;
            }
            _activeThumbScale = st;
            _thumbDragging = true;
            _thumbPress.To(1.0, 28 * 28, 0.78);
            _thumbStretch.To(0.0, 41 * 41, 0.88);
            WakeLiquidTimer();
        }
    }

    private void OnSliderThumbDragDelta(object sender, DragDeltaEventArgs e)
    {
        if (!_thumbDragging || _activeThumbScale is null) return;
        double stretch = Math.Clamp(Math.Abs(e.HorizontalChange) / 14.0, 0.0, 1.0);
        _thumbStretch.To(stretch, 55 * 55, 0.90);
        WakeLiquidTimer();
    }

    private void OnSliderThumbDragCompleted(object sender, DragCompletedEventArgs e)
    {
        if (_activeThumbScale is null) return;
        _thumbDragging = false;
        _thumbPress.To(0.0, 24 * 24, 0.74);
        _thumbStretch.To(0.0, 28 * 28, 0.82);
        WakeLiquidTimer();
    }

    private void WakeLiquidTimer()
    {
        if (_liquidTimer.IsEnabled) return;
        _lastLiquidTickMs = Environment.TickCount64;
        _liquidTimer.Start();
    }

    private void OnLiquidTick(object? sender, EventArgs e)
    {
        long now = Environment.TickCount64;
        double dt = Math.Clamp((now - _lastLiquidTickMs) * 0.001, 1.0 / 240.0, 0.05);
        _lastLiquidTickMs = now;
        bool reduced = _glassReflection == LiquidGlassStyle.Off || CurrentPalette.SquareCorners;

        bool tabMoving = !_tabRail.AtRest;
        if (tabMoving || _tabRail.IsDragging)
        {
            _tabRail.Step(dt, reduced);
            tabGlassLayer.InvalidateVisual();
            tabMoving = !_tabRail.AtRest;
        }

        bool thumbMoving = false;
        if (_activeThumbScale is not null)
        {
            if (_thumbDragging)
                _thumbStretch.To(_thumbStretch.Target * 0.82, 41 * 41, 0.88);
            _thumbPress.Step(dt);
            _thumbStretch.Step(dt);
            double a = Easing.Clamp(_thumbPress.Value, 0.0, 1.2);
            double st = Easing.Clamp(_thumbStretch.Value, 0.0, 1.0);
            _activeThumbScale.ScaleX = Easing.Clamp(1.0 + 0.14 * a + 0.18 * st, 0.9, 1.38);
            _activeThumbScale.ScaleY = Easing.Clamp(1.0 + 0.12 * a - 0.10 * st, 0.86, 1.22);
            thumbMoving = _thumbDragging || !_thumbPress.AtRest || !_thumbStretch.AtRest;
            if (!thumbMoving)
            {
                _activeThumbScale.ScaleX = 1.0;
                _activeThumbScale.ScaleY = 1.0;
                _activeThumbScale = null;
            }
        }

        if (!tabMoving && !thumbMoving)
            _liquidTimer.Stop();
    }
}

/// <summary>展开面板顶栏底层连续液态玻璃选中滑块层（参考 Qyin Liquid Glass 2.0 tabs 镜片, MIT）。</summary>
public sealed class LiquidTabPillLayer : DpiAwareElement
{
    public GlassTabRail? Rail { get; set; }
    public Island.App.Themes.Palette? Palette { get; set; }
    public string GlassReflection { get; set; } = LiquidGlassStyle.Soft;

    protected override void OnRender(DrawingContext dc)
    {
        if (Rail is not { IsInitialized: true } rail) return;
        double H = ActualHeight;
        if (H <= 4 || ActualWidth <= 10) return;

        var pal = Palette ?? Island.App.Themes.Palette.Dark;
        bool reduced = GlassReflection == LiquidGlassStyle.Off || pal.SquareCorners;
        var g = rail.Geometry(reduced);
        if (g.Width <= 1) return;

        double pw = Math.Max(12, g.Width * g.ScaleX);
        double ph = Math.Max(10, H * g.ScaleY);
        var rect = RenderKit.SafeRect(g.CenterX - pw * 0.5, (H - ph) * 0.5, pw, ph);
        double gain = LiquidGlassStyle.GainOf(GlassReflection, pal.SquareCorners);
        double corner = pal.SquareCorners ? 2.5 : Math.Min(7.5, ph * 0.5);

        if (gain <= 0.02)
        {
            dc.DrawRoundedRectangle(RenderKit.Faint(pal.Accent, 0.22), null, rect, corner, corner);
            return;
        }

        RenderKit.DrawGlassLens(
            dc,
            rect,
            cornerRadius: corner,
            pal: pal,
            bodyColor: pal.Accent,
            bodyOpacity: (pal.IsDark ? 0.22 : 0.16) + 0.06 * g.Pressure,
            tint: pal.Accent,
            gain: gain,
            pressure: 0.22 + 0.78 * g.Pressure,
            lightX: g.LightShiftX,
            lightY: -0.25,
            rimThickness: 0.95,
            drawShadow: false);
    }
}
