using System.Runtime.InteropServices;
using System.Text;
using Avalonia.Threading;
using Island.Core.Monitoring;

namespace Island.Avalonia;

/// <summary>
/// 瞬态轻提示事件（1.5s Live Activity 浮条）：
/// 用于输入法中/英切换、Caps Lock 状态切换或 AI 额度高占比告警。
/// 收起态绝不常驻占位。
/// </summary>
public readonly record struct TransientToastEvent(
    string Badge,
    string Label,
    bool Highlight,
    bool IsCritical = false);

/// <summary>
/// macOS 输入法与 Caps Lock 状态变化监听器（零外部依赖、低开销、仅真实变化触发）：
/// - macOS 下在主线程通过 Carbon <c>TISCopyCurrentKeyboardInputSource</c> +
///   <c>TISGetInputSourceProperty</c> 与 CoreGraphics <c>CGEventSourceFlagsState</c> 读取状态；
/// - 严禁对 CoreFoundation 全局符号直接解引用非指针常量（全部通过 <c>CFStringCreateWithCString</c> 构造键名并在 Dispose 配对 <c>CFRelease</c>）；
/// - 非 macOS 平台安全 no-op；
/// - 关闭（<c>Settings.ImeToastEnabled == false</c>）时完全停用零开销；首轮建立基线静默，全屏隐藏期间静默不弹。
/// </summary>
public sealed class MacImeWatcher : IDisposable
{
    private const string CarbonLib = "/System/Library/Frameworks/Carbon.framework/Carbon";
    private const string CoreFoundationLib = "/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation";
    private const string CoreGraphicsLib = "/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics";
    private const string ObjcLib = "/usr/lib/libobjc.A.dylib";

    private const uint kCFStringEncodingUTF8 = 0x08000100;
    private const int kCGEventSourceStateCombinedSessionState = 0;
    private const ulong kCGEventFlagMaskAlphaShift = 0x00010000UL;
    private const ulong NSWindowOcclusionStateVisible = 1UL << 1;

    [DllImport(CarbonLib, EntryPoint = "TISCopyCurrentKeyboardInputSource")]
    private static extern IntPtr TISCopyCurrentKeyboardInputSource();

    [DllImport(CarbonLib, EntryPoint = "TISGetInputSourceProperty")]
    private static extern IntPtr TISGetInputSourceProperty(IntPtr inputSource, IntPtr propertyKey);

    [DllImport(CoreFoundationLib, EntryPoint = "CFStringCreateWithCString")]
    private static extern IntPtr CFStringCreateWithCString(
        IntPtr alloc, [MarshalAs(UnmanagedType.LPUTF8Str)] string cStr, uint encoding);

    [DllImport(CoreFoundationLib, EntryPoint = "CFRelease")]
    private static extern void CFRelease(IntPtr cf);

    [DllImport(CoreFoundationLib, EntryPoint = "CFStringGetLength")]
    private static extern nint CFStringGetLength(IntPtr theString);

    [DllImport(CoreFoundationLib, EntryPoint = "CFStringGetMaximumSizeForEncoding")]
    private static extern nint CFStringGetMaximumSizeForEncoding(nint length, uint encoding);

    [DllImport(CoreFoundationLib, EntryPoint = "CFStringGetCString")]
    [return: MarshalAs(UnmanagedType.I1)]
    private static extern bool CFStringGetCString(IntPtr theString, byte[] buffer, nint bufferSize, uint encoding);

    [DllImport(CoreFoundationLib, EntryPoint = "CFGetTypeID")]
    private static extern nuint CFGetTypeID(IntPtr cf);

    [DllImport(CoreFoundationLib, EntryPoint = "CFStringGetTypeID")]
    private static extern nuint CFStringGetTypeID();

    [DllImport(CoreGraphicsLib, EntryPoint = "CGEventSourceFlagsState")]
    private static extern ulong CGEventSourceFlagsState(int stateID);

    [DllImport(ObjcLib, EntryPoint = "sel_registerName")]
    private static extern IntPtr sel_registerName([MarshalAs(UnmanagedType.LPUTF8Str)] string name);

    [DllImport(ObjcLib, EntryPoint = "objc_msgSend")]
    private static extern ulong objc_msgSend_ULongRet(IntPtr obj, IntPtr sel);

    private static IntPtr _selOcclusionState;

    private readonly Func<bool>? _isSuppressed;
    private DispatcherTimer? _timer;
    private IntPtr _keyInputSourceId;
    private IntPtr _keyLocalizedName;
    private bool _enabled;
    private bool _disposed;
    private bool _hasBaseline;
    private string _lastSourceId = "";
    private bool _lastCapsLock;

    public event Action<TransientToastEvent>? Changed;

    public bool Enabled => _enabled;

    public MacImeWatcher(Func<bool>? isSuppressed = null)
    {
        _isSuppressed = isSuppressed;
    }

    /// <summary>启停监听。关闭后立即停止定时器实现零开销；重开后首轮静默建立基线，不误弹提示。</summary>
    public void SetEnabled(bool enabled)
    {
        if (_disposed) return;
        _enabled = enabled;
        if (!OperatingSystem.IsMacOS()) return;

        if (!enabled)
        {
            _timer?.Stop();
            _hasBaseline = false;
            return;
        }

        EnsurePropertyKeys();
        // 首轮基线静默采集（不触发任何事件）
        PollOnce(emitEvents: false);

        if (_timer is null)
        {
            _timer = new DispatcherTimer(DispatcherPriority.Background)
            {
                Interval = TimeSpan.FromMilliseconds(240),
            };
            _timer.Tick += OnTimerTick;
        }
        if (!_timer.IsEnabled)
            _timer.Start();
    }

    private void OnTimerTick(object? sender, EventArgs e)
    {
        if (_disposed || !_enabled) return;
        PollOnce(emitEvents: true);
    }

    private void PollOnce(bool emitEvents)
    {
        if (!OperatingSystem.IsMacOS()) return;
        if (!TryReadCurrentState(out string sourceId, out string localizedName, out bool capsLockOn))
            return;

        if (!_hasBaseline)
        {
            _lastSourceId = sourceId;
            _lastCapsLock = capsLockOn;
            _hasBaseline = true;
            return;
        }

        bool capsChanged = capsLockOn != _lastCapsLock;
        bool sourceChanged = !string.IsNullOrEmpty(sourceId)
            && !string.Equals(sourceId, _lastSourceId, StringComparison.Ordinal);

        if (!capsChanged && !sourceChanged)
            return;

        _lastCapsLock = capsLockOn;
        if (!string.IsNullOrEmpty(sourceId))
            _lastSourceId = sourceId;

        if (!emitEvents)
            return;

        if (_isSuppressed?.Invoke() == true)
            return;

        if (capsChanged)
            Changed?.Invoke(FormatCapsToast(capsLockOn));
        else if (sourceChanged)
            Changed?.Invoke(FormatImeToast(sourceId, localizedName));
    }

    private void EnsurePropertyKeys()
    {
        if (_keyInputSourceId == IntPtr.Zero)
            _keyInputSourceId = CFStringCreateWithCString(IntPtr.Zero, "TISPropertyInputSourceID", kCFStringEncodingUTF8);
        if (_keyLocalizedName == IntPtr.Zero)
            _keyLocalizedName = CFStringCreateWithCString(IntPtr.Zero, "TISPropertyLocalizedName", kCFStringEncodingUTF8);
    }

    private bool TryReadCurrentState(out string sourceId, out string localizedName, out bool capsLockOn)
    {
        sourceId = "";
        localizedName = "";
        capsLockOn = false;
        if (!OperatingSystem.IsMacOS()) return false;

        IntPtr inputSource = IntPtr.Zero;
        try
        {
            ulong flags = CGEventSourceFlagsState(kCGEventSourceStateCombinedSessionState);
            capsLockOn = (flags & kCGEventFlagMaskAlphaShift) != 0;

            EnsurePropertyKeys();
            inputSource = TISCopyCurrentKeyboardInputSource();
            if (inputSource != IntPtr.Zero)
            {
                // TISGetInputSourceProperty 遵循 CoreFoundation Get 规则（借用指针，绝不 CFRelease 返回值）
                if (_keyInputSourceId != IntPtr.Zero)
                {
                    IntPtr idProp = TISGetInputSourceProperty(inputSource, _keyInputSourceId);
                    sourceId = ReadCfString(idProp);
                }
                if (_keyLocalizedName != IntPtr.Zero)
                {
                    IntPtr nameProp = TISGetInputSourceProperty(inputSource, _keyLocalizedName);
                    localizedName = ReadCfString(nameProp);
                }
            }
            return true;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[ime] poll failed: {ex.GetType().Name}: {ex.Message}");
            return false;
        }
        finally
        {
            if (inputSource != IntPtr.Zero)
                CFRelease(inputSource);
        }
    }

    private static string ReadCfString(IntPtr cfStr)
    {
        if (cfStr == IntPtr.Zero) return "";
        if (CFGetTypeID(cfStr) != CFStringGetTypeID()) return "";

        nint len = CFStringGetLength(cfStr);
        if (len <= 0) return "";

        nint maxBytes = CFStringGetMaximumSizeForEncoding(len, kCFStringEncodingUTF8) + 1;
        if (maxBytes <= 1 || maxBytes > 4096) return "";

        var buf = new byte[(int)maxBytes];
        if (!CFStringGetCString(cfStr, buf, maxBytes, kCFStringEncodingUTF8))
            return "";

        int nul = Array.IndexOf(buf, (byte)0);
        int count = nul >= 0 ? nul : buf.Length;
        return count > 0 ? Encoding.UTF8.GetString(buf, 0, count) : "";
    }

    /// <summary>
    /// 检测 macOS NSWindow 当前是否处于系统不可见状态（例如开启全屏自动隐藏并切入全屏 Space 后）。
    /// 非 macOS 或异常安全返回 false。
    /// </summary>
    public static bool IsWindowOccluded(IntPtr nsWindow)
    {
        if (!OperatingSystem.IsMacOS() || nsWindow == IntPtr.Zero) return false;
        try
        {
            if (_selOcclusionState == IntPtr.Zero)
                _selOcclusionState = sel_registerName("occlusionState");
            ulong state = objc_msgSend_ULongRet(nsWindow, _selOcclusionState);
            return (state & NSWindowOcclusionStateVisible) == 0;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>格式化 Caps Lock 瞬态轻提示事件（纯函数，可用于自检与单测）。</summary>
    public static TransientToastEvent FormatCapsToast(bool capsLockOn)
        => new(
            Badge: capsLockOn ? "CAPS ON" : "CAPS OFF",
            Label: I18n.T(capsLockOn ? "大写已开启" : "大写已关闭"),
            Highlight: capsLockOn,
            IsCritical: false);

    /// <summary>格式化输入法切换瞬态轻提示事件（纯函数，支持简/繁/英/日/韩及常见第三方输入法）。</summary>
    public static TransientToastEvent FormatImeToast(string? sourceId, string? localizedName)
    {
        string id = (sourceId ?? "").Trim();
        string name = (localizedName ?? "").Trim();
        string low = id.ToLowerInvariant();

        if (IsChineseInputSource(low, name))
        {
            string label = !string.IsNullOrEmpty(name) ? name : I18n.T("中文");
            return new TransientToastEvent(I18n.T("中"), label, Highlight: true);
        }

        if (low.Contains("kotoeri", StringComparison.Ordinal)
            || low.Contains("japanese", StringComparison.Ordinal)
            || low.Contains("hiragana", StringComparison.Ordinal)
            || low.Contains("katakana", StringComparison.Ordinal))
        {
            return new TransientToastEvent("日", !string.IsNullOrEmpty(name) ? name : "Japanese", Highlight: true);
        }

        if (low.Contains("korean", StringComparison.Ordinal)
            || low.Contains("hangul", StringComparison.Ordinal))
        {
            return new TransientToastEvent("한", !string.IsNullOrEmpty(name) ? name : "Korean", Highlight: true);
        }

        if (IsEnglishInputSource(low, name))
        {
            string label = !string.IsNullOrEmpty(name) ? name : I18n.T("英文");
            return new TransientToastEvent(I18n.T("英"), label, Highlight: false);
        }

        string fallback = !string.IsNullOrEmpty(name)
            ? name
            : (id.LastIndexOf('.') is int dot && dot >= 0 && dot + 1 < id.Length ? id[(dot + 1)..] : "IME");
        return new TransientToastEvent("IME", fallback, Highlight: false);
    }

    private static bool IsChineseInputSource(string lowId, string localizedName)
    {
        if (lowId.Contains("scim", StringComparison.Ordinal)
            || lowId.Contains("tcim", StringComparison.Ordinal)
            || lowId.Contains("pinyin", StringComparison.Ordinal)
            || lowId.Contains("shuangpin", StringComparison.Ordinal)
            || lowId.Contains("wubi", StringComparison.Ordinal)
            || lowId.Contains("stroke", StringComparison.Ordinal)
            || lowId.Contains("cangjie", StringComparison.Ordinal)
            || lowId.Contains("sucheng", StringComparison.Ordinal)
            || lowId.Contains("zhuyin", StringComparison.Ordinal)
            || lowId.Contains("sogou", StringComparison.Ordinal)
            || lowId.Contains("baidu", StringComparison.Ordinal)
            || lowId.Contains("rime", StringComparison.Ordinal)
            || lowId.Contains("squirrel", StringComparison.Ordinal)
            || lowId.Contains("wechat", StringComparison.Ordinal)
            || lowId.Contains("wetype", StringComparison.Ordinal)
            || lowId.Contains("flypy", StringComparison.Ordinal)
            || lowId.Contains("chinese", StringComparison.Ordinal)
            || lowId.Contains("zh-hans", StringComparison.Ordinal)
            || lowId.Contains("zh-hant", StringComparison.Ordinal))
            return true;

        return localizedName.Contains("拼音", StringComparison.Ordinal)
            || localizedName.Contains("五笔", StringComparison.Ordinal)
            || localizedName.Contains("双拼", StringComparison.Ordinal)
            || localizedName.Contains("注音", StringComparison.Ordinal)
            || localizedName.Contains("仓颉", StringComparison.Ordinal)
            || localizedName.Contains("中文", StringComparison.Ordinal);
    }

    private static bool IsEnglishInputSource(string lowId, string localizedName)
    {
        if (lowId.Contains("keylayout.abc", StringComparison.Ordinal)
            || lowId.Contains("keylayout.us", StringComparison.Ordinal)
            || lowId.Contains("keylayout.british", StringComparison.Ordinal)
            || lowId.Contains("keylayout.australian", StringComparison.Ordinal)
            || lowId.Contains("keylayout.canadian", StringComparison.Ordinal)
            || lowId.Contains("keylayout.dvorak", StringComparison.Ordinal)
            || lowId.Contains("keylayout.colemak", StringComparison.Ordinal)
            || lowId.Contains("english", StringComparison.Ordinal)
            || lowId.Contains("roman", StringComparison.Ordinal))
            return true;

        return string.Equals(localizedName, "ABC", StringComparison.OrdinalIgnoreCase)
            || string.Equals(localizedName, "U.S.", StringComparison.OrdinalIgnoreCase)
            || string.Equals(localizedName, "US", StringComparison.OrdinalIgnoreCase)
            || string.Equals(localizedName, "English", StringComparison.OrdinalIgnoreCase);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _enabled = false;
        if (_timer is not null)
        {
            _timer.Stop();
            _timer.Tick -= OnTimerTick;
            _timer = null;
        }
        if (OperatingSystem.IsMacOS())
        {
            if (_keyInputSourceId != IntPtr.Zero)
            {
                CFRelease(_keyInputSourceId);
                _keyInputSourceId = IntPtr.Zero;
            }
            if (_keyLocalizedName != IntPtr.Zero)
            {
                CFRelease(_keyLocalizedName);
                _keyLocalizedName = IntPtr.Zero;
            }
        }
    }
}
