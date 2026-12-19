using System.Runtime.InteropServices;

namespace Island.Avalonia;

/// <summary>
/// macOS 原生互操作。Avalonia 没有内建「鼠标穿透」，必须走 AppKit。
///
/// 实现取舍：只做 objc_msgSend 传 BOOL 的调用 —— 不碰 NSRect 这类结构体返回值
/// （ARM64 上 struct 返回走隐藏指针，C# P/Invoke 声明不了，踩过坑）。
/// </summary>
internal static class MacInterop
{
    private const string ObjcLib = "/usr/lib/libobjc.A.dylib";

    [DllImport(ObjcLib, EntryPoint = "objc_getClass")]
    private static extern IntPtr objc_getClass([MarshalAs(UnmanagedType.LPUTF8Str)] string name);

    [DllImport(ObjcLib, EntryPoint = "sel_registerName")]
    private static extern IntPtr sel_registerName([MarshalAs(UnmanagedType.LPUTF8Str)] string name);

    [DllImport(ObjcLib, EntryPoint = "objc_msgSend")]
    private static extern void objc_msgSend_Bool(IntPtr obj, IntPtr sel, [MarshalAs(UnmanagedType.I1)] bool value);

    [DllImport(ObjcLib, EntryPoint = "objc_msgSend")]
    private static extern IntPtr objc_msgSend_IntPtr(IntPtr obj, IntPtr sel);

    [DllImport(ObjcLib, EntryPoint = "objc_msgSend")]
    private static extern IntPtr objc_msgSend_IntPtr_IntPtr(IntPtr obj, IntPtr sel, IntPtr arg1);

    [DllImport(ObjcLib, EntryPoint = "objc_msgSend")]
    private static extern long objc_msgSend_LongRet(IntPtr obj, IntPtr sel);

    [DllImport(ObjcLib, EntryPoint = "objc_autoreleasePoolPush")]
    private static extern IntPtr objc_autoreleasePoolPush();

    [DllImport(ObjcLib, EntryPoint = "objc_autoreleasePoolPop")]
    private static extern void objc_autoreleasePoolPop(IntPtr pool);

    [DllImport("/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation", EntryPoint = "CFStringCreateWithCString")]
    private static extern IntPtr CFStringCreateWithCString(IntPtr alloc, [MarshalAs(UnmanagedType.LPUTF8Str)] string cStr, uint encoding);

    [DllImport("/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation", EntryPoint = "CFRelease")]
    private static extern void CFRelease(IntPtr cf);

    private const uint kCFStringEncodingUTF8 = 0x08000100;

    // 缓存常用 ObjC 类与 selector，避免高频调用重复查表
    private static IntPtr _clsPasteboard, _selGeneralPasteboard, _selChangeCount;
    private static IntPtr _clsRunningApp, _selRunningAppsByBundleId, _selCount;
    private static IntPtr _selSetFrameDisplay, _selSetIgnoresMouseEvents, _selSetLevel, _selSetCollectionBehavior;

    /// <summary>
    /// 设置「鼠标穿透」：NSWindow.ignoresMouseEvents = true 时，鼠标点击会穿过窗口
    /// （面板还能被看见，但点不到 —— 游戏时就不会误触展开）。
    /// macOS 上实现 click-through 的标准做法；Avalonia 没有内建。
    /// </summary>
    public static void SetIgnoresMouseEvents(IntPtr window, bool ignore)
    {
        if (!OperatingSystem.IsMacOS() || window == IntPtr.Zero) return;
        try
        {
            if (_selSetIgnoresMouseEvents == IntPtr.Zero)
                _selSetIgnoresMouseEvents = sel_registerName("setIgnoresMouseEvents:");
            objc_msgSend_Bool(window, _selSetIgnoresMouseEvents, ignore);
        }
        catch (Exception ex) { Console.Error.WriteLine($"[mac] ignoresMouseEvents: {ex.Message}"); }
    }

    // ---- NSWindow 改尺寸（窗口宽度要跟得上胶囊宽度）----
    // setFrame:display: 有两个参数（NSRect, BOOL），ARM64 下必须完整声明 display 参数（1 字节 BOOL），
    // 否则寄存器里残留随机值会导致窗口不重绘或异常。
    [DllImport(ObjcLib, EntryPoint = "objc_msgSend")]
    private static extern void objc_msgSend_Rect_Bool(IntPtr obj, IntPtr sel, CGRect rect, [MarshalAs(UnmanagedType.I1)] bool display);

    /// <summary>NSRect（AppKit 里是 CGFloat 双精度）。</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct CGRect { public double X, Y, Width, Height; }

    /// <summary>
    /// 直接改 NSWindow 的尺寸。Avalonia 的 <c>Window.Width</c> 对**已显示**的窗口不生效
    /// （实测改了窗口实际大小不变，胶囊两端被裁平），所以这里走 AppKit。
    /// </summary>
    public static void SetWindowSize(IntPtr window, double x, double y, double w, double h)
    {
        if (!OperatingSystem.IsMacOS() || window == IntPtr.Zero) return;
        try
        {
            if (_selSetFrameDisplay == IntPtr.Zero)
                _selSetFrameDisplay = sel_registerName("setFrame:display:");
            objc_msgSend_Rect_Bool(window, _selSetFrameDisplay, new CGRect { X = x, Y = y, Width = w, Height = h }, true);
        }
        catch (Exception ex) { Console.Error.WriteLine($"[mac] setFrame: {ex.Message}"); }
    }

    /// <summary>
    /// 读取 [[NSPasteboard generalPasteboard] changeCount]（O(1) 整数读取）。
    /// 剪贴板内容未变化时直接跳过 Avalonia 异步读图/读文，彻底消除 50MB 截图每 1.5s 重复拷贝。
    /// </summary>
    public static long? GetPasteboardChangeCount()
    {
        if (!OperatingSystem.IsMacOS()) return null;
        IntPtr pool = IntPtr.Zero;
        try
        {
            pool = objc_autoreleasePoolPush();
            if (_clsPasteboard == IntPtr.Zero) _clsPasteboard = objc_getClass("NSPasteboard");
            if (_selGeneralPasteboard == IntPtr.Zero) _selGeneralPasteboard = sel_registerName("generalPasteboard");
            if (_selChangeCount == IntPtr.Zero) _selChangeCount = sel_registerName("changeCount");
            if (_clsPasteboard == IntPtr.Zero) return null;
            IntPtr pb = objc_msgSend_IntPtr(_clsPasteboard, _selGeneralPasteboard);
            if (pb == IntPtr.Zero) return null;
            return objc_msgSend_LongRet(pb, _selChangeCount);
        }
        catch { return null; }
        finally { if (pool != IntPtr.Zero) objc_autoreleasePoolPop(pool); }
    }

    /// <summary>
    /// O(1) 检查指定 Bundle ID 的应用是否正在运行（NSRunningApplication.runningApplicationsWithBundleIdentifier:）。
    /// 用于媒体轮询前预判 Music/Spotify 是否在运行，未运行时实现零 osascript 子进程。
    /// </summary>
    public static bool IsAppRunningByBundleId(string bundleId)
    {
        if (!OperatingSystem.IsMacOS() || string.IsNullOrEmpty(bundleId)) return false;
        IntPtr pool = IntPtr.Zero;
        IntPtr cfStr = IntPtr.Zero;
        try
        {
            pool = objc_autoreleasePoolPush();
            if (_clsRunningApp == IntPtr.Zero) _clsRunningApp = objc_getClass("NSRunningApplication");
            if (_selRunningAppsByBundleId == IntPtr.Zero) _selRunningAppsByBundleId = sel_registerName("runningApplicationsWithBundleIdentifier:");
            if (_selCount == IntPtr.Zero) _selCount = sel_registerName("count");
            if (_clsRunningApp == IntPtr.Zero) return false;
            cfStr = CFStringCreateWithCString(IntPtr.Zero, bundleId, kCFStringEncodingUTF8);
            if (cfStr == IntPtr.Zero) return false;
            IntPtr arr = objc_msgSend_IntPtr_IntPtr(_clsRunningApp, _selRunningAppsByBundleId, cfStr);
            if (arr == IntPtr.Zero) return false;
            return objc_msgSend_LongRet(arr, _selCount) > 0;
        }
        catch { return false; }
        finally
        {
            if (cfStr != IntPtr.Zero) CFRelease(cfStr);
            if (pool != IntPtr.Zero) objc_autoreleasePoolPop(pool);
        }
    }

    // ============ 窗口层级（为什么 Avalonia 的 Topmost 不够高）============
    // NSWindowLevel（NSInteger，64 位）
    public const long NsNormalWindowLevel = 0;
    public const long NsStatusWindowLevel = 25;

    // NSWindowCollectionBehavior（NSUInteger，64 位）
    public const ulong CollectionCanJoinAllSpaces = 1UL << 0;      // 所有桌面都显示（切 Space 不消失）
    public const ulong CollectionStationary = 1UL << 4;            // 不随桌面切换移动
    public const ulong CollectionIgnoresCycle = 1UL << 6;          // 不出现在 Cmd+Tab 切换列表
    public const ulong CollectionFullScreenAuxiliary = 1UL << 8;   // 全屏应用在前时仍然显示

    /// <summary>「最高可见层级」的完整行为组合（含全屏空间叠加）。</summary>
    public const ulong CollectionAlwaysOnTop =
        CollectionCanJoinAllSpaces | CollectionStationary | CollectionIgnoresCycle | CollectionFullScreenAuxiliary;

    /// <summary>「全屏自动隐藏」行为组合：桌面全空间置顶，但在全屏应用空间内由 macOS 原生隐身。</summary>
    public const ulong CollectionHideInFullscreen =
        CollectionCanJoinAllSpaces | CollectionStationary | CollectionIgnoresCycle;

    [DllImport(ObjcLib, EntryPoint = "objc_msgSend")]
    private static extern void objc_msgSend_Long(IntPtr obj, IntPtr sel, long value);

    [DllImport(ObjcLib, EntryPoint = "objc_msgSend")]
    private static extern void objc_msgSend_ULong(IntPtr obj, IntPtr sel, ulong value);

    /// <summary>
    /// 设置窗口层级与 collectionBehavior —— 让胶囊真正压在所有窗口之上
    /// （含全屏应用），且切桌面/进全屏都不消失、不进 Cmd+Tab 列表。
    /// </summary>
    public static void SetWindowLevel(IntPtr window, long level, ulong collectionBehavior)
    {
        if (!OperatingSystem.IsMacOS() || window == IntPtr.Zero) return;
        try
        {
            if (_selSetLevel == IntPtr.Zero) _selSetLevel = sel_registerName("setLevel:");
            if (_selSetCollectionBehavior == IntPtr.Zero) _selSetCollectionBehavior = sel_registerName("setCollectionBehavior:");
            objc_msgSend_Long(window, _selSetLevel, level);
            objc_msgSend_ULong(window, _selSetCollectionBehavior, collectionBehavior);
        }
        catch (Exception ex) { Console.Error.WriteLine($"[mac] setLevel: {ex.Message}"); }
    }

    private static IntPtr _selSetSharingType;

    /// <summary>设置 macOS 截图中隐藏（NSWindowSharingNone = 0；恢复 NSWindowSharingReadOnly = 1）。</summary>
    public static void SetWindowSharingType(IntPtr window, bool excludeFromCapture)
    {
        if (!OperatingSystem.IsMacOS() || window == IntPtr.Zero) return;
        try
        {
            if (_selSetSharingType == IntPtr.Zero) _selSetSharingType = sel_registerName("setSharingType:");
            objc_msgSend_ULong(window, _selSetSharingType, excludeFromCapture ? 0UL : 1UL);
        }
        catch (Exception ex) { Console.Error.WriteLine($"[mac] setSharingType: {ex.Message}"); }
    }
}
