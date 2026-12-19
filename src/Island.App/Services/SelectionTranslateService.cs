using System;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Island.Core.Monitoring;
using static Island.Native.NativeMethods;

namespace Island.App.Services;

/// <summary>
/// 可选划词翻译轻触发服务：
/// 仅在 TranslateEnabled = true 时启动低频鼠标左键拖选监测（无全局键盘/鼠标钩子，零 DLL 注入）；
/// 拖选结束后在光标旁浮出轻量「译」按钮，点击后临时复制选中文本（并尽力还原原剪贴板），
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
    private bool _wasDown;
    private POINT _downPos;
    private volatile bool _enabled;
    private volatile bool _disposed;
    private int _translating;

    public SelectionTranslateService(Dispatcher dispatcher, Func<Settings> getSettings, Func<string?> getApiKey)
    {
        _dispatcher = dispatcher;
        _getSettings = getSettings;
        _getApiKey = getApiKey;
    }

    public void SetEnabled(bool enabled)
    {
        if (_enabled == enabled) return;
        _enabled = enabled;
        _dispatcher.BeginInvoke(new Action(() =>
        {
            if (enabled && !_disposed)
            {
                _pollTimer ??= new DispatcherTimer(DispatcherPriority.Background, _dispatcher)
                {
                    Interval = TimeSpan.FromMilliseconds(90),
                };
                _pollTimer.Tick += OnPollTick;
                _pollTimer.Start();
            }
            else
            {
                if (_pollTimer is not null)
                {
                    _pollTimer.Stop();
                    _pollTimer.Tick -= OnPollTick;
                }
                HideTrigger();
            }
        }));
    }

    private void OnPollTick(object? sender, EventArgs e)
    {
        if (!_enabled || _disposed) return;
        bool down = (GetAsyncKeyState(VK_LBUTTON) & 0x8000) != 0;
        if (down && !_wasDown)
        {
            _wasDown = true;
            GetCursorPos(out _downPos);
            if (_triggerWin is { IsVisible: true } && !IsCursorOverTrigger())
                HideTrigger();
            return;
        }
        if (!down && _wasDown)
        {
            _wasDown = false;
            if (!GetCursorPos(out var upPos)) return;
            int dx = Math.Abs(upPos.X - _downPos.X);
            int dy = Math.Abs(upPos.Y - _downPos.Y);
            if (dx >= 18 || dy >= 18)
                ShowTriggerAt(upPos);
        }
    }

    private bool IsCursorOverTrigger()
    {
        if (_triggerWin is null || !_triggerWin.IsVisible || !GetCursorPos(out var pt)) return false;
        var dpi = VisualTreeHelper.GetDpi(_triggerWin);
        double x = pt.X / Math.Max(0.5, dpi.DpiScaleX);
        double y = pt.Y / Math.Max(0.5, dpi.DpiScaleY);
        return x >= _triggerWin.Left && x <= _triggerWin.Left + _triggerWin.Width
            && y >= _triggerWin.Top && y <= _triggerWin.Top + _triggerWin.Height;
    }

    private void ShowTriggerAt(POINT physPt)
    {
        if (_triggerWin is null)
        {
            var btn = new Border
            {
                Width = 26,
                Height = 26,
                CornerRadius = new CornerRadius(13),
                Background = new SolidColorBrush(Color.FromArgb(0xEC, 0x1A, 0x1C, 0x22)),
                BorderBrush = new SolidColorBrush(Color.FromArgb(0x70, 0xFF, 0xFF, 0xFF)),
                BorderThickness = new Thickness(1),
                Cursor = Cursors.Hand,
                Child = new TextBlock
                {
                    Text = "译",
                    Foreground = Brushes.White,
                    FontSize = 12,
                    FontWeight = FontWeights.SemiBold,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                },
            };
            btn.MouseLeftButtonDown += async (_, args) =>
            {
                args.Handled = true;
                HideTrigger();
                await CaptureAndTranslateAsync();
            };

            _triggerWin = new Window
            {
                Width = 28,
                Height = 28,
                WindowStyle = WindowStyle.None,
                AllowsTransparency = true,
                Background = Brushes.Transparent,
                Topmost = true,
                ShowInTaskbar = false,
                ShowActivated = false,
                ResizeMode = ResizeMode.NoResize,
                Content = btn,
            };
            _hideTimer = new DispatcherTimer(DispatcherPriority.Background, _dispatcher)
            {
                Interval = TimeSpan.FromSeconds(3.2),
            };
            _hideTimer.Tick += (_, _) => HideTrigger();
        }

        var dpi = VisualTreeHelper.GetDpi(_triggerWin);
        double sx = Math.Max(0.5, dpi.DpiScaleX);
        double sy = Math.Max(0.5, dpi.DpiScaleY);
        _triggerWin.Left = (physPt.X / sx) + 10;
        _triggerWin.Top = (physPt.Y / sy) + 12;
        if (!_triggerWin.IsVisible)
        {
            _triggerWin.Show();
            try
            {
                IntPtr th = new System.Windows.Interop.WindowInteropHelper(_triggerWin).Handle;
                if (th != IntPtr.Zero)
                    SetWindowDisplayAffinity(th, _getSettings().HideInScreenshots ? WDA_EXCLUDEFROMCAPTURE : WDA_NONE);
            }
            catch { }
        }
        _hideTimer?.Stop();
        _hideTimer?.Start();
    }

    private void HideTrigger()
    {
        _hideTimer?.Stop();
        if (_triggerWin is { IsVisible: true }) _triggerWin.Hide();
    }

    private async Task CaptureAndTranslateAsync()
    {
        if (Interlocked.CompareExchange(ref _translating, 1, 0) != 0) return;
        try
        {
            string? backup = null;
            string? selected = null;
            try
            {
                if (Clipboard.ContainsText()) backup = Clipboard.GetText();
                Clipboard.Clear();
            }
            catch { }

            // 给目标窗口释放焦点的短缓冲并发送 Ctrl+C
            await Task.Delay(60);
            try
            {
                keybd_event(VK_CONTROL, 0, 0, UIntPtr.Zero);
                keybd_event(VK_C, 0, 0, UIntPtr.Zero);
                keybd_event(VK_C, 0, KEYEVENTF_KEYUP, UIntPtr.Zero);
                keybd_event(VK_CONTROL, 0, KEYEVENTF_KEYUP, UIntPtr.Zero);
            }
            catch { }

            await Task.Delay(140);
            try
            {
                if (Clipboard.ContainsText()) selected = Clipboard.GetText();
            }
            catch { }

            // 尽力恢复原剪贴板内容
            if (backup is not null)
            {
                try { Clipboard.SetText(backup); } catch { }
            }

            if (string.IsNullOrWhiteSpace(selected)) return;

            var st = _getSettings();
            var res = await Translator.TranslateAsync(
                selected,
                st.TranslateTargetLang,
                st.TranslateApiUrl,
                _getApiKey());
            Translated?.Invoke(selected.Trim(), res);
        }
        finally
        {
            Volatile.Write(ref _translating, 0);
        }
    }

    public void Dispose()
    {
        _disposed = true;
        _enabled = false;
        _dispatcher.BeginInvoke(new Action(() =>
        {
            _pollTimer?.Stop();
            _hideTimer?.Stop();
            _triggerWin?.Close();
            _triggerWin = null;
        }));
    }
}
