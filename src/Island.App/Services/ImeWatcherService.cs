using System;
using System.Runtime.InteropServices;
using System.Windows.Threading;
using Island.Core.Monitoring;
using static Island.Native.NativeMethods;

namespace Island.App.Services;

/// <summary>输入法中/英状态或 Caps Lock 变化产生的瞬态轻提示事件。</summary>
public sealed record ImeToastEvent(
    string Kind,
    string BadgeGlyph,
    string Label,
    string Subtitle,
    bool Highlight);

/// <summary>
/// 纯 Win32 输入法与大写锁定状态监听服务（零外部依赖、关闭零开销）：
/// - 结合 SetWinEventHook(EVENT_SYSTEM_FOREGROUND) 与低开销 250ms 变化检测；
/// - 首次基线与普通窗口切换静默更新，绝不误弹；
/// - 仅在同一前台窗口内切换中/英输入法模式，或系统 Caps Lock 状态变化时触发。
/// </summary>
public sealed class ImeWatcherService : IDisposable
{
    private const uint WM_IME_CONTROL = 0x0283;
    private const int IMC_GETCONVERSIONMODE = 0x0001;
    private const int IMC_GETOPENSTATUS = 0x0005;
    private const uint SMTO_ABORTIFHUNG = 0x0002;
    private const int VK_CAPITAL = 0x14;
    private const long IME_CMODE_NATIVE = 0x0001;

    private readonly Dispatcher _dispatcher;
    private readonly DispatcherTimer _timer;
    private readonly WinEventDelegate _fgProc;
    private IntPtr _fgHook;
    private bool _enabled;
    private bool _disposed;
    private bool _initialized;
    private bool _lastCaps;
    private IntPtr _lastHwnd;
    private string _lastImeMode = "en";

    public event Action<ImeToastEvent>? Changed;

    public ImeWatcherService(Dispatcher dispatcher)
    {
        _dispatcher = dispatcher;
        _fgProc = OnForegroundWinEvent;
        _timer = new DispatcherTimer(DispatcherPriority.Background, dispatcher)
        {
            Interval = TimeSpan.FromMilliseconds(250),
        };
        _timer.Tick += (_, _) => Sample(fromForegroundEvent: false);
    }

    public void SetEnabled(bool enabled)
    {
        if (_disposed) return;
        if (_enabled == enabled) return;
        _enabled = enabled;

        if (!enabled)
        {
            StopLocked();
            return;
        }

        _initialized = false;
        Sample(fromForegroundEvent: true);
        try
        {
            if (_fgHook == IntPtr.Zero)
            {
                _fgHook = SetWinEventHook(
                    EVENT_SYSTEM_FOREGROUND, EVENT_SYSTEM_FOREGROUND,
                    IntPtr.Zero, _fgProc, 0, 0,
                    WINEVENT_OUTOFCONTEXT | WINEVENT_SKIPOWNPROCESS);
            }
        }
        catch
        {
            _fgHook = IntPtr.Zero;
        }
        if (!_timer.IsEnabled) _timer.Start();
    }

    private void OnForegroundWinEvent(
        IntPtr hWinEventHook, uint eventType, IntPtr hwnd,
        int idObject, int idChild, uint dwEventThread, uint dwmsEventTime)
    {
        if (!_enabled || _disposed) return;
        // 同步刷新前台窗口基线，避免普通切换窗口误触发输入法提示
        _dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
        {
            if (_enabled && !_disposed) Sample(fromForegroundEvent: true);
        }));
    }

    private void Sample(bool fromForegroundEvent)
    {
        if (!_enabled || _disposed) return;

        bool caps = (GetKeyState(VK_CAPITAL) & 1) != 0;
        IntPtr hwnd = GetForegroundWindow();
        string mode = QueryImeMode(hwnd);

        if (!_initialized)
        {
            _initialized = true;
            _lastCaps = caps;
            _lastHwnd = hwnd;
            _lastImeMode = mode;
            return;
        }

        if (caps != _lastCaps)
        {
            _lastCaps = caps;
            _lastHwnd = hwnd;
            _lastImeMode = mode;
            Emit(new ImeToastEvent(
                Kind: "caps",
                BadgeGlyph: caps ? "A" : "a",
                Label: I18n.T("大写锁定"),
                Subtitle: I18n.T(caps ? "大写已开启" : "大写已关闭"),
                Highlight: caps));
            return;
        }

        // 前台窗口切换时仅静默刷新基线，避免 A 窗中文切到 B 窗英文产生误报
        if (hwnd != _lastHwnd)
        {
            _lastHwnd = hwnd;
            _lastImeMode = mode;
            return;
        }

        if (!fromForegroundEvent && !string.Equals(mode, _lastImeMode, StringComparison.Ordinal))
        {
            _lastImeMode = mode;
            Emit(BuildImeToast(mode));
        }
    }

    private static ImeToastEvent BuildImeToast(string mode) => mode switch
    {
        "zh" => new ImeToastEvent("ime", I18n.T("中"), I18n.T("中"), I18n.T("中文"), true),
        "ja" => new ImeToastEvent("ime", "あ", "あ", "日本語", true),
        "ko" => new ImeToastEvent("ime", "한", "한", "한국어", true),
        _ => new ImeToastEvent("ime", I18n.T("英"), I18n.T("英"), I18n.T("英文"), false),
    };

    private void Emit(ImeToastEvent ev)
    {
        try { Changed?.Invoke(ev); } catch { }
    }

    private static string QueryImeMode(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return "en";
        try
        {
            uint tid = GetWindowThreadProcessId(hwnd, out _);
            if (tid == 0) return "en";

            IntPtr hkl = GetKeyboardLayout(tid);
            int primaryLang = (int)((long)hkl & 0x3FF);
            if (primaryLang is not (0x04 or 0x11 or 0x12))
                return "en";

            if (IsHungAppWindow(hwnd))
                return "en";

            IntPtr imeWnd = ImmGetDefaultIMEWnd(hwnd);
            if (imeWnd == IntPtr.Zero)
                return "en";

            bool openOk = SendMessageTimeoutW(
                imeWnd, WM_IME_CONTROL, (IntPtr)IMC_GETOPENSTATUS, IntPtr.Zero,
                SMTO_ABORTIFHUNG, 50, out IntPtr openStatus) != IntPtr.Zero;
            if (!openOk || openStatus == IntPtr.Zero)
                return "en";

            bool convOk = SendMessageTimeoutW(
                imeWnd, WM_IME_CONTROL, (IntPtr)IMC_GETCONVERSIONMODE, IntPtr.Zero,
                SMTO_ABORTIFHUNG, 50, out IntPtr convMode) != IntPtr.Zero;
            bool isNative = !convOk || ((long)convMode & IME_CMODE_NATIVE) != 0;
            if (!isNative)
                return "en";

            return primaryLang switch
            {
                0x04 => "zh",
                0x11 => "ja",
                0x12 => "ko",
                _ => "en",
            };
        }
        catch
        {
            return "en";
        }
    }

    private void StopLocked()
    {
        _timer.Stop();
        _initialized = false;
        if (_fgHook != IntPtr.Zero)
        {
            try { UnhookWinEvent(_fgHook); } catch { }
            _fgHook = IntPtr.Zero;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _enabled = false;
        StopLocked();
    }

    [DllImport("user32.dll")]
    private static extern IntPtr GetKeyboardLayout(uint idThread);

    [DllImport("user32.dll")]
    private static extern short GetKeyState(int nVirtKey);

    [DllImport("user32.dll")]
    private static extern bool IsHungAppWindow(IntPtr hwnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr SendMessageTimeoutW(
        IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam,
        uint fuFlags, uint uTimeout, out IntPtr lpdwResult);

    [DllImport("imm32.dll")]
    private static extern IntPtr ImmGetDefaultIMEWnd(IntPtr hWnd);
}
