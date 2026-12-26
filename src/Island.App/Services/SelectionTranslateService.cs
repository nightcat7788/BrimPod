using System;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Island.Core.Monitoring;
using static Island.Native.NativeMethods;

namespace Island.App.Services;

/// <summary>
/// 可选划词翻译轻触发服务：
/// 仅启用时监听鼠标左键按下与释放，系统不支持事件监听时才回退到轮询；
/// 拖选结束后在光标旁浮出轻量「译」按钮，优先使用辅助功能选区，必要时临时复制，
/// 调用 <see cref="Translator"/> 返回结果并通过回调交由灵动岛展示。
/// </summary>
public sealed class SelectionTranslateService : IDisposable
{
    public event Action<string, TranslationResult>? Translated;

    private readonly Dispatcher _dispatcher;
    private readonly Func<Settings> _getSettings;
    private readonly Func<string?> _getApiKey;
    private DispatcherTimer? _pollTimer;
    private DispatcherTimer? _hideTimer;
    private Window? _triggerWin;
    private TextBlock? _triggerLabel;
    private SelectionMouseInput? _input;
    private SelectionGesture _gesture;
    private bool _polledDown;
    private volatile bool _enabled;
    private volatile bool _disposed;
    private int _translating;
    private IntPtr _sourceWindow;
    private CancellationTokenSource? _capture;

    public SelectionTranslateService(Dispatcher dispatcher, Func<Settings> getSettings, Func<string?> getApiKey)
    {
        _dispatcher = dispatcher;
        _getSettings = getSettings;
        _getApiKey = getApiKey;
    }

    public void SetEnabled(bool enabled)
    {
        _dispatcher.VerifyAccess();
        if (_disposed || _enabled == enabled) return;
        _enabled = enabled;
        _gesture = default;
        _polledDown = false;
        if (enabled)
        {
            _input = new SelectionMouseInput(_dispatcher, OnButton, StartFallbackPolling);
            return;
        }
        _input?.Dispose();
        _input = null;
        _capture?.Cancel();
        _pollTimer?.Stop();
        HideTrigger();
    }

    private void StartFallbackPolling()
    {
        if (_pollTimer is null)
        {
            _pollTimer = new DispatcherTimer(DispatcherPriority.Background, _dispatcher)
            {
                Interval = TimeSpan.FromMilliseconds(40),
            };
            _pollTimer.Tick += (_, _) =>
            {
                bool down = (GetAsyncKeyState(VK_LBUTTON) & 0x8000) != 0;
                if (down == _polledDown || !GetCursorPos(out var point)) return;
                _polledDown = down;
                OnButton(down, point, ((GetAsyncKeyState(VK_CONTROL) | GetAsyncKeyState(0x12)) & 0x8000) != 0);
            };
        }
        _pollTimer.Start();
    }

    private void OnButton(bool down, POINT point, bool modified)
    {
        if (!_enabled || _disposed) return;
        if (down && _triggerWin is { IsVisible: true })
        {
            var hwnd = new System.Windows.Interop.WindowInteropHelper(_triggerWin).Handle;
            if (GetWindowRect(hwnd, out RECT r) && point.X >= r.Left && point.X < r.Right
                && point.Y >= r.Top && point.Y < r.Bottom)
            {
                _gesture = default;
                return;
            }
            HideTrigger();
        }
        if (!_gesture.Process(down, point, modified) || _translating != 0) return;
        IntPtr fg = GetForegroundWindow();
        if (fg == IntPtr.Zero || GetWindowThreadProcessId(fg, out uint pid) == 0 || pid == Environment.ProcessId)
            return;

        // 同一窗口刚切换 F11 时，岛体的低频全屏检查可能还没执行。
        var settings = _getSettings();
        if (settings.HideFullscreen && !settings.AlwaysVisible)
        {
            var ctx = Island.Native.ForegroundDetector.Detect();
            if (WindowPolicy.HideForFullscreen(settings.HideFullscreen, ctx.IsDistracting, ctx.ProcessName, settings.FullscreenWhitelist))
                return;
        }
        _sourceWindow = fg;
        ShowTriggerAt(point);
    }

    private void ShowTriggerAt(POINT physPt)
    {
        if (_triggerWin is null)
        {
            _triggerLabel = new TextBlock
            {
                Text = I18n.T("译"),
                Foreground = Brushes.White,
                FontSize = 12,
                FontWeight = FontWeights.SemiBold,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            };
            var btn = new Border
            {
                Width = 26,
                Height = 26,
                CornerRadius = new CornerRadius(13),
                Background = new SolidColorBrush(Color.FromArgb(0xEC, 0x1A, 0x1C, 0x22)),
                BorderBrush = new SolidColorBrush(Color.FromArgb(0x70, 0xFF, 0xFF, 0xFF)),
                BorderThickness = new Thickness(1),
                Cursor = Cursors.Hand,
                Child = _triggerLabel,
            };
            btn.MouseLeftButtonDown += async (_, args) =>
            {
                args.Handled = true;
                HideTrigger();
                await CaptureAndTranslateAsync();
            };

            _triggerWin = new Window
            {
                Title = I18n.T("划词翻译"),
                Width = 28,
                Height = 28,
                WindowStyle = WindowStyle.None,
                AllowsTransparency = true,
                Background = null,
                Topmost = true,
                ShowInTaskbar = false,
                ShowActivated = false,
                ResizeMode = ResizeMode.NoResize,
                WindowStartupLocation = WindowStartupLocation.Manual,
                Content = btn,
            };
            // 注入 Win32 WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW：点击「译」绝不抢走原窗口焦点，防止选区丢失
            _triggerWin.SourceInitialized += (_, _) =>
            {
                IntPtr th = new System.Windows.Interop.WindowInteropHelper(_triggerWin).Handle;
                if (th == IntPtr.Zero) return;
                long ex = GetWindowLongPtr(th, GWL_EXSTYLE).ToInt64()
                    | WS_EX_LAYERED | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE;
                SetWindowLongPtr(th, GWL_EXSTYLE, new IntPtr(ex));
            };
            _hideTimer = new DispatcherTimer(DispatcherPriority.Background, _dispatcher)
            {
                Interval = TimeSpan.FromSeconds(6),
            };
            _hideTimer.Tick += (_, _) =>
            {
                if (_triggerWin?.IsMouseOver != true) HideTrigger();
            };
        }

        if (_triggerLabel is not null) _triggerLabel.Text = I18n.T("译");
        _triggerWin.Title = I18n.T("划词翻译");

        if (!_triggerWin.IsVisible)
            _triggerWin.Show();

        IntPtr winHwnd = new System.Windows.Interop.WindowInteropHelper(_triggerWin).Handle;
        if (winHwnd != IntPtr.Zero)
        {
            try
            {
                SetWindowDisplayAffinity(winHwnd, _getSettings().HideInScreenshots ? WDA_EXCLUDEFROMCAPTURE : WDA_NONE);
            }
            catch { }

            var dpi = VisualTreeHelper.GetDpi(_triggerWin);
            double sx = Math.Max(0.5, dpi.DpiScaleX);
            double sy = Math.Max(0.5, dpi.DpiScaleY);
            int pw = Math.Max(1, (int)Math.Round(28 * sx));
            int ph = Math.Max(1, (int)Math.Round(28 * sy));
            int px = physPt.X + (int)Math.Round(10 * sx);
            int py = physPt.Y + (int)Math.Round(12 * sy);
            IntPtr mon = MonitorFromPoint(physPt, MONITOR_DEFAULTTONEAREST);
            var mi = new MONITORINFO { cbSize = (uint)System.Runtime.InteropServices.Marshal.SizeOf<MONITORINFO>() };
            if (mon != IntPtr.Zero && GetMonitorInfo(mon, ref mi))
            {
                px = Math.Clamp(px, mi.rcWork.Left + 4, Math.Max(mi.rcWork.Left + 4, mi.rcWork.Right - pw - 4));
                py = Math.Clamp(py, mi.rcWork.Top + 4, Math.Max(mi.rcWork.Top + 4, mi.rcWork.Bottom - ph - 4));
            }
            SetWindowPos(winHwnd, IntPtr.Zero, px, py, pw, ph, SWP_NOZORDER | SWP_NOACTIVATE);
        }
        _hideTimer?.Stop();
        _hideTimer?.Start();
    }

    private void HideTrigger()
    {
        _hideTimer?.Stop();
        if (_triggerWin is { IsVisible: true }) _triggerWin.Hide();
    }

    // 能通过辅助功能读取选区时完全不碰剪贴板。跨进程 UIA 调用放在后台线程。
    private static string? ReadSelection(IntPtr window)
    {
        try
        {
            if (GetForegroundWindow() != window) return null;
            var focus = AutomationElement.FocusedElement;
            if (focus is null) return null;
            if (focus.Current.IsPassword) return "";
            if (!focus.TryGetCurrentPattern(TextPattern.Pattern, out object pattern)) return null;
            var ranges = ((TextPattern)pattern).GetSelection();
            string? selection = ranges.Length == 1 ? ranges[0].GetText(Translator.MaxInputChars) : null;
            return string.IsNullOrWhiteSpace(selection) ? null : selection;
        }
        catch { return null; }
    }

    private async Task CaptureAndTranslateAsync()
    {
        IntPtr window = _sourceWindow;
        if (!_enabled || _disposed || window == IntPtr.Zero || GetForegroundWindow() != window
            || Interlocked.CompareExchange(ref _translating, 1, 0) != 0) return;
        using var capture = new CancellationTokenSource();
        _capture = capture;
        try
        {
            string? selected;
            try
            {
                selected = await Task.Run(() => ReadSelection(window)).WaitAsync(TimeSpan.FromMilliseconds(500), capture.Token);
            }
            catch (TimeoutException) { selected = null; }

            if (capture.IsCancellationRequested || GetForegroundWindow() != window) return;
            if (selected is null)
                selected = await SelectionClipboard.CopyAsync(window, capture.Token);
            if (capture.IsCancellationRequested || string.IsNullOrWhiteSpace(selected)) return;

            var st = _getSettings();
            var res = await Translator.TranslateAsync(
                selected, st.TranslateTargetLang, st.TranslateApiUrl, _getApiKey(),
                ct: capture.Token, customModel: st.TranslateModel);
            if (!capture.IsCancellationRequested) Translated?.Invoke(selected.Trim(), res);
        }
        catch (OperationCanceledException) when (capture.IsCancellationRequested) { }
        catch (Exception)
        {
            if (!capture.IsCancellationRequested)
                Translated?.Invoke("", new TranslationResult(false, "", "", "无法安全读取选区，请重试"));
        }
        finally
        {
            _capture = null;
            Volatile.Write(ref _translating, 0);
        }
    }

    public void Dispose()
    {
        SetEnabled(false);
        _disposed = true;
        _triggerWin?.Close();
        _triggerWin = null;
        _triggerLabel = null;
    }
}
