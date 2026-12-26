using System.Runtime.InteropServices;
using System.Windows.Threading;
using static Island.Native.NativeMethods;

namespace Island.App.Services;

/// <summary>只在划词启用时接收左键边沿，避免快速按下、松开都发生在两个 UI 帧之间。</summary>
internal sealed class SelectionMouseInput : IDisposable
{
    private const int WH_MOUSE_LL = 14;
    private const int WM_LBUTTONDOWN = 0x0201, WM_LBUTTONUP = 0x0202;
    private readonly Dispatcher _ui;
    private readonly Action<bool, POINT, bool> _button;
    private readonly Action _fallback;
    private readonly MouseProc _callback;
    private volatile Dispatcher? _pump;
    private volatile bool _stopped;

    internal SelectionMouseInput(Dispatcher ui, Action<bool, POINT, bool> button, Action fallback)
    {
        _ui = ui;
        _button = button;
        _fallback = fallback;
        _callback = OnMouse;
        new Thread(Run) { IsBackground = true, Name = "Selection mouse events" }.Start();
    }

    private void Run()
    {
        // 低级鼠标回调运行在注册线程，不能让 WPF 布局、剪贴板或网络延迟阻塞系统输入。
        if (_stopped) return;
        nint hook = SetWindowsHookExW(WH_MOUSE_LL, _callback, GetModuleHandleW(null), 0);
        if (hook == 0)
        {
            _ui.InvokeAsync(() => { if (!_stopped) _fallback(); });
            return;
        }
        try
        {
            _pump = Dispatcher.CurrentDispatcher;
            if (!_stopped) Dispatcher.Run();
        }
        finally
        {
            _pump = null;
            UnhookWindowsHookEx(hook);
            GC.KeepAlive(_callback);
        }
    }

    private nint OnMouse(int code, nint message, nint data)
    {
        if (code >= 0 && !_stopped && (message == WM_LBUTTONDOWN || message == WM_LBUTTONUP))
        {
            try
            {
                // MSLLHOOKSTRUCT 首字段为物理坐标 POINT。异步派发前复制，不能稍后再取光标位置。
                var point = Marshal.PtrToStructure<POINT>(data);
                bool down = message == WM_LBUTTONDOWN;
                bool modified = ((GetAsyncKeyState(VK_CONTROL) | GetAsyncKeyState(0x12 /* Alt */)) & 0x8000) != 0;
                _ui.InvokeAsync(() => { if (!_stopped) _button(down, point, modified); }, DispatcherPriority.Input);
            }
            catch (Exception) { /* 不让托管异常越过系统回调边界 */ }
        }
        return CallNextHookEx(0, code, message, data);
    }

    public void Dispose()
    {
        if (_stopped) return;
        _stopped = true;
        _pump?.BeginInvokeShutdown(DispatcherPriority.Send);
    }

    private delegate nint MouseProc(int code, nint message, nint data);
    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern nint SetWindowsHookExW(int id, MouseProc callback, nint module, uint threadId);
    [DllImport("user32.dll")]
    private static extern bool UnhookWindowsHookEx(nint hook);
    [DllImport("user32.dll")]
    private static extern nint CallNextHookEx(nint hook, int code, nint message, nint data);
    [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern nint GetModuleHandleW(string? name);
}

/// <summary>仅保存一次拖动的起点，不依赖计时器或最短按压时长。</summary>
internal struct SelectionGesture
{
    private POINT? _start;

    internal bool Process(bool down, POINT point, bool modified)
    {
        var start = _start;
        _start = down && !modified ? point : null;
        if (down || modified || start is not { } origin) return false;
        int dx = Math.Abs(point.X - origin.X);
        int dy = Math.Abs(point.Y - origin.Y);
        return (dx >= 18 || dy >= 18) && dy <= 260;
    }
}
