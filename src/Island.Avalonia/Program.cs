using Avalonia;
using System.Runtime.InteropServices;

namespace Island.Avalonia;

internal static class Program
{
    private static FileStream? _instanceLock;

    [STAThread]
    public static void Main(string[] args)
    {
        // 只读本地 MCP 模式：不抢单实例锁、不重定向 stdout/stderr、不初始化图形界面
        foreach (string a in args)
        {
            if (a.Equals("--mcp", StringComparison.OrdinalIgnoreCase))
            {
                Environment.ExitCode = Island.Core.Monitoring.McpReadOnlyServer.RunStdioLoop(
                    isEnabled: () => { try { using var s = Island.App.Services.Settings.Load(); return s.McpEnabled; } catch { return false; } },
                    loadState: () => Island.Core.Monitoring.McpStateStore.Load());
                return;
            }
        }

        // 先获取单实例锁再轮转日志：避免二次启动在退出前覆盖/截断运行中实例的 app.log 与 app.log.1（PanicWatch 基线）
        if (!TryAcquireSingleInstance())
        {
            Console.Error.WriteLine("[startup] 已有 BrimPod 实例在运行，本次启动退出。");
            return;
        }
        // 日志落盘：代码里有 31 处 Console.Error 诊断点（DDC 失败原因 / 热键注册 / 布局告警），
        // 但 .app 双击启动时 stderr 无人接收 → 用户报障时无现场。重定向到固定文件，滚动保留 3 份。
        RedirectLogs();
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
            Console.Error.WriteLine($"[fatal] UnhandledException: {e.ExceptionObject}");
        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            Console.Error.WriteLine($"[task] UnobservedTaskException: {e.Exception}");
            e.SetObserved();
        };
        WakeDisplays();               // 必须在 Avalonia 初始化之前
        try
        {
            BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
        }
        finally
        {
            try { _instanceLock?.Dispose(); } catch { }
        }
    }

    private static bool TryAcquireSingleInstance()
    {
        try
        {
            string dir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MyIsland");
            Directory.CreateDirectory(dir);
            string lockPath = Path.Combine(dir, "avalonia-instance.lock");
            _instanceLock = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            return true;
        }
        catch (IOException)
        {
            return false;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[startup] single-instance lock skipped: {ex.Message}");
            return true;
        }
    }

    private const long MaxLogBytes = 2 * 1024 * 1024;

    /// <summary>stderr + stdout → macOS: ~/Library/Logs/MyIsland/app.log；其它平台: LocalAppData/MyIsland/avalonia.log。</summary>
    private static void RedirectLogs()
    {
        try
        {
            string dir = OperatingSystem.IsMacOS()
                ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Library", "Logs", "MyIsland")
                : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MyIsland");
            Directory.CreateDirectory(dir);
            RestrictUnixOwner(dir, isDir: true);
            string log = Path.Combine(dir, OperatingSystem.IsMacOS() ? "app.log" : "avalonia.log");
            RotateLogFiles(log);
            var writer = TextWriter.Synchronized(new CappedLogWriter(log, MaxLogBytes));
            Console.SetError(writer);
            Console.SetOut(writer);
            Console.Error.WriteLine($"[log] === BrimPod 启动 {DateTime.Now:yyyy-MM-dd HH:mm:ss} pid={Environment.ProcessId} ===");
        }
        catch { /* 日志失败不阻塞启动 */ }
    }

    private static void RotateLogFiles(string log)
    {
        for (int i = 2; i >= 1; i--)
        {
            string src = log + $".{i}";
            if (File.Exists(src))
            {
                string dst = log + $".{i + 1}";
                File.Move(src, dst, true);
                RestrictUnixOwner(dst, isDir: false);
            }
        }
        if (File.Exists(log))
        {
            string dst1 = log + ".1";
            File.Move(log, dst1, true);
            RestrictUnixOwner(dst1, isDir: false);
        }
    }

    private static void RestrictUnixOwner(string path, bool isDir)
    {
        if (OperatingSystem.IsWindows()) return;
        try
        {
            var mode = isDir
                ? UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
                : UnixFileMode.UserRead | UnixFileMode.UserWrite;
            File.SetUnixFileMode(path, mode);
        }
        catch { }
    }

    private sealed class CappedLogWriter : TextWriter
    {
        private readonly string _path;
        private readonly long _maxBytes;
        private StreamWriter _inner;

        public CappedLogWriter(string path, long maxBytes)
        {
            _path = path;
            _maxBytes = maxBytes;
            _inner = OpenStream(path);
        }

        public override System.Text.Encoding Encoding => System.Text.Encoding.UTF8;

        public override void Write(char value)
        {
            _inner.Write(value);
            CheckCap();
        }

        public override void Write(string? value)
        {
            if (value is null) return;
            _inner.Write(value);
            CheckCap();
        }

        public override void WriteLine(string? value)
        {
            _inner.WriteLine(value);
            CheckCap();
        }

        private void CheckCap()
        {
            try
            {
                if (_inner.BaseStream.Length <= _maxBytes) return;
                _inner.Dispose();
                RotateLogFiles(_path);
                _inner = OpenStream(_path);
            }
            catch { }
        }

        private static StreamWriter OpenStream(string path)
        {
            var sw = new StreamWriter(path, append: true, System.Text.Encoding.UTF8) { AutoFlush = true };
            RestrictUnixOwner(path, isDir: false);
            return sw;
        }
    }

    public static AppBuilder BuildAvaloniaApp()
    {
        var builder = AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .With(new SkiaOptions { MaxGpuResourceSizeBytes = 32 * 1024 * 1024 });
#if DEBUG
        builder = builder.LogToTrace();
#endif
        return builder;
    }

    // ---------- 显示器唤醒 ----------
    private const string IOPMAssertionName = "BrimPod wake display";
    private const int kIOPMUserActiveLocal = 0;

    // 原型：IOReturn IOPMAssertionDeclareUserActivity(CFStringRef AssertionName, IOPMUserActiveType userType, IOPMAssertionID *AssertionID)
    [DllImport("/System/Library/Frameworks/IOKit.framework/IOKit", EntryPoint = "IOPMAssertionDeclareUserActivity")]
    private static extern int IOPMAssertionDeclareUserActivity(
        IntPtr assertionName, int userType, out uint assertionIDOut);

    [DllImport("/System/Library/Frameworks/IOKit.framework/IOKit", EntryPoint = "IOPMAssertionRelease")]
    private static extern void IOPMAssertionRelease(uint assertionID);

    // CFString → 原生指针（CoreFoundation 的字符串是不可变引用计数对象）
    private static class CFString
    {
        private const uint kCFStringEncodingUTF8 = 0x08000100;

        [DllImport("/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation",
            EntryPoint = "CFStringCreateWithCString")]
        private static extern IntPtr CFStringCreateWithCString(
            IntPtr alloc, [MarshalAs(UnmanagedType.LPUTF8Str)] string cStr, uint encoding);

        [DllImport("/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation", EntryPoint = "CFRelease")]
        private static extern void CFRelease(IntPtr cf);

        /// <summary>建一个 CFString（调用方负责 CFRelease）。</summary>
        public static IntPtr CreateNative(string s)
            => CFStringCreateWithCString(IntPtr.Zero, s, kCFStringEncodingUTF8);

        public static void Release(IntPtr p) { if (p != IntPtr.Zero) CFRelease(p); }
    }

    [DllImport("/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics")]
    private static extern uint CGMainDisplayID();

    [DllImport("/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics")]
    private static extern int CGDisplayIsAsleep(uint display);

    private static void WakeDisplays()
    {
        if (!OperatingSystem.IsMacOS()) return;
        IntPtr name = IntPtr.Zero;
        try
        {
            // 主屏已唤醒时无需触发系统唤醒断言与 350ms 同步阻塞（冷启动立省 350ms）
            if (CGDisplayIsAsleep(CGMainDisplayID()) == 0) return;
            uint id = 0;
            name = CFString.CreateNative(IOPMAssertionName);
            if (name == IntPtr.Zero) return;
            int kr = IOPMAssertionDeclareUserActivity(name, kIOPMUserActiveLocal, out id);
            if (kr != 0) { Console.Error.WriteLine($"[wake] IOPMAssertionDeclareUserActivity failed kr={kr}"); return; }
            IOPMAssertionRelease(id);
            Thread.Sleep(350);
        }
        catch (Exception ex) { Console.Error.WriteLine($"[wake] {ex.GetType().Name}: {ex.Message}"); }
        finally { CFString.Release(name); }
    }
}
