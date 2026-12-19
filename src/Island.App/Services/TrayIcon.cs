using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace Island.App.Services;

/// <summary>
/// 纯 WPF 托盘图标（Shell_NotifyIcon P/Invoke）：
/// - 处理 explorer.exe 重启后的 TaskbarCreated 重建；
/// - 右键弹出前 SetForegroundWindow 保证点击外部可正常收起菜单；
/// - Dispose 时释放自载入的 HICON 句柄。
/// </summary>
public sealed class TrayIcon : IDisposable
{
    private readonly HwndSource _hwndSource;
    private readonly IntPtr _hwnd;
    private string _toolTip;
    private readonly int _id = 1;
    private readonly uint _taskbarCreatedMsg;
    private IntPtr _ownedIcon;
    private readonly IntPtr _iconHandle;
    private bool _added;

    private const int WM_TRAYICON = 0x8000;
    private const int WM_RBUTTONUP = 0x0205;
    private const int WM_LBUTTONUP = 0x0202;

    public event Action? LeftClicked;
    public event Action? RightClicked;

    public TrayIcon(string toolTip)
    {
        _toolTip = toolTip;
        // 直接创建轻量隐藏顶层 Win32 HwndSource（不构造完整 WPF Window 视觉树，既省启动耗时又能接收 TaskbarCreated 广播）
        var p = new HwndSourceParameters("MyIsland.TraySink")
        {
            Width = 0,
            Height = 0,
            WindowStyle = 0,
            ExtendedWindowStyle = unchecked((int)Island.Native.NativeMethods.WS_EX_TOOLWINDOW),
        };
        _hwndSource = new HwndSource(p);
        _hwnd = _hwndSource.Handle;

        _taskbarCreatedMsg = Island.Native.NativeMethods.RegisterWindowMessage("TaskbarCreated");
        _hwndSource.AddHook(WndProc);

        _ownedIcon = LoadBrandIcon() ?? IntPtr.Zero;
        _iconHandle = _ownedIcon != IntPtr.Zero ? _ownedIcon : LoadDefaultIcon();
        AddOrRestoreIcon();
    }

    private void AddOrRestoreIcon()
    {
        var data = new NOTIFYICONDATA
        {
            cbSize = Marshal.SizeOf<NOTIFYICONDATA>(),
            hWnd = _hwnd,
            uID = _id,
            uFlags = NIF_MESSAGE | NIF_ICON | NIF_TIP,
            uCallbackMessage = WM_TRAYICON,
            hIcon = _iconHandle,
            szTip = _toolTip,
        };
        // 多显示器插拔也会触发 TaskbarCreated 广播，此时原托盘图标可能仍在注册表中导致 NIM_ADD 返回 false；
        // 回退 NIM_MODIFY 保持 _added = true，防止悬浮提示停更与退出残留幽灵图标。
        _added = Shell_NotifyIcon(NIM_ADD, ref data) || Shell_NotifyIcon(NIM_MODIFY, ref data);
    }

    private static IntPtr? LoadBrandIcon()
    {
        try
        {
            string? dir = Environment.GetEnvironmentVariable("ISLAND_DIR");
            string[] candidates =
            {
                System.IO.Path.Combine(AppContext.BaseDirectory, "island-logo.ico"),
                System.IO.Path.Combine(AppContext.BaseDirectory, "branding", "island-logo.ico"),
                dir is null ? "" : System.IO.Path.Combine(dir, "island-logo.ico"),
            };
            foreach (var path in candidates)
            {
                if (string.IsNullOrEmpty(path) || !System.IO.File.Exists(path)) continue;
                IntPtr h = LoadImage(IntPtr.Zero, path, 1 /*IMAGE_ICON*/, 0, 0, 0x10 | 0x40);
                if (h != IntPtr.Zero) return h;
            }
            string? exe = Environment.ProcessPath;
            if (!string.IsNullOrEmpty(exe) && System.IO.File.Exists(exe)
                && ExtractIconEx(exe, 0, out IntPtr large, out IntPtr small, 1) > 0)
            {
                if (small != IntPtr.Zero)
                {
                    if (large != IntPtr.Zero) DestroyIcon(large);
                    return small;
                }
                if (large != IntPtr.Zero) return large;
            }
        }
        catch { }
        return null;
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (_taskbarCreatedMsg != 0 && (uint)msg == _taskbarCreatedMsg)
        {
            AddOrRestoreIcon();
            return IntPtr.Zero;
        }
        if (msg == WM_TRAYICON && (wParam.ToInt64() & 0xFFFF) == _id)
        {
            long ev = lParam.ToInt64() & 0xFFFF;
            if (ev == WM_LBUTTONUP)
            {
                LeftClicked?.Invoke();
            }
            else if (ev == WM_RBUTTONUP)
            {
                SetForegroundWindow(_hwnd);
                RightClicked?.Invoke();
            }
            handled = true;
        }
        return IntPtr.Zero;
    }

    private static IntPtr LoadDefaultIcon()
        => LoadIcon(IntPtr.Zero, new IntPtr(32512)); // IDI_APPLICATION

    public void Dispose()
    {
        if (_added)
        {
            var data = new NOTIFYICONDATA
            {
                cbSize = Marshal.SizeOf<NOTIFYICONDATA>(),
                hWnd = _hwnd,
                uID = _id,
            };
            Shell_NotifyIcon(NIM_DELETE, ref data);
            _added = false;
        }
        if (_ownedIcon != IntPtr.Zero)
        {
            DestroyIcon(_ownedIcon);
            _ownedIcon = IntPtr.Zero;
        }
        try
        {
            _hwndSource.RemoveHook(WndProc);
            _hwndSource.Dispose();
        }
        catch { }
    }

    private const int NIM_ADD = 0, NIM_MODIFY = 1, NIM_DELETE = 2;

    public void UpdateToolTip(string toolTip)
    {
        _toolTip = toolTip;
        if (!_added) return;
        var data = new NOTIFYICONDATA
        {
            cbSize = Marshal.SizeOf<NOTIFYICONDATA>(),
            hWnd = _hwnd,
            uID = _id,
            uFlags = NIF_TIP,
            szTip = _toolTip,
        };
        Shell_NotifyIcon(NIM_MODIFY, ref data);
    }
    private const int NIF_MESSAGE = 1, NIF_ICON = 2, NIF_TIP = 4;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NOTIFYICONDATA
    {
        public int cbSize;
        public IntPtr hWnd;
        public int uID;
        public int uFlags;
        public int uCallbackMessage;
        public IntPtr hIcon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string szTip;
        public int dwState;
        public int dwStateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string szInfo;
        public uint uTimeoutOrVersion;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string szInfoTitle;
        public int dwInfoFlags;
        public Guid guidItem;
        public IntPtr hBalloonIcon;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern bool Shell_NotifyIcon(int dwMessage, ref NOTIFYICONDATA lpData);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr LoadIcon(IntPtr hInstance, IntPtr lpIconName);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr LoadImage(IntPtr hInst, string lpszName, uint uType,
        int cxDesired, int cyDesired, uint fuLoad);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern uint ExtractIconEx(string lpszFile, int nIconIndex, out IntPtr phiconLarge, out IntPtr phiconSmall, uint nIcons);

    private static bool DestroyIcon(IntPtr hIcon) => Island.Native.NativeMethods.DestroyIcon(hIcon);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);
}
