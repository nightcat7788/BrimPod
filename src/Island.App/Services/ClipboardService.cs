using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Island.Core.Monitoring;

namespace Island.App.Services;

/// <summary>一条剪贴板记录。Sequence 用于区分内容不同但 Full 都为空的图片。</summary>
public sealed record ClipboardItem(DateTime At, string Kind, string Preview, string Full)
{
    public uint Sequence { get; init; }
    /// <summary>自动分类标签：common（常用文本）/ link（链接）/ code（代码）/ color（色值）/ image（图片）。</summary>
    public string Category { get; init; } = "common";
    /// <summary>文本总行数（>1 时在列表末尾标「+N 行」）。</summary>
    public int Lines { get; init; } = 1;
    /// <summary>常驻置顶（不随条数上限自动淘汰）。</summary>
    public bool Pinned { get; init; }
    /// <summary>十六进制颜色串（Category=="color" 时用于预览色块）。</summary>
    public string? HexColor { get; init; }
    /// <summary>图片条目的缩放 PNG 字节（支持列表缩略图与点击写回系统剪贴板）。</summary>
    public byte[]? ImagePng { get; init; }
}

/// <summary>
/// 剪贴板工作台服务（对齐 macOS 版 ClipboardHistory 功能）：
/// - 自动分类（文本 / 链接 / 代码 / 颜色 / 图片缩略图）+ 多行计数 + 常驻置顶 + 单条删除；
/// - 自动跳过标记了 Windows 标准隐私格式及密码管理器进程的敏感内容；
/// - 支持按 Settings.ClipboardRetention（session / 1d / 7d / 30d）本地保留与一键导出到下载目录。
/// </summary>
public static class ClipboardService
{
    private static readonly object _gate = new();
    private static readonly object _saveGate = new();
    private static readonly List<ClipboardItem> _items = new();
    private static HwndSourceHook? _hook;
    private static IntPtr _hwnd;
    private const int WM_CLIPBOARDUPDATE = 0x031D;

    private const int Max = 50;
    private const int MaxPinnedCount = SharedClipRetention.DefaultMaxPinnedCount;
    private const int MaxSingleTextChars = SharedClipRetention.MaxSingleTextChars;
    private const long MaxTotalBytes = 4 * 1024 * 1024;
    private const long MaxPinnedBytes = 16L * 1024 * 1024;
    private const long SuppressGraceMs = 250;
    private static string _retention = "session";
    private static bool _initialLoadPending;
    private static int _suppressDepth;
    private static long _suppressUntilTick;
    private static SharedClipHistoryStore? _store;
    private static string? _storeDirCache;

    private static readonly string[] BuiltinExcluded =
    {
        "keepass", "keepassxc", "1password", "bitwarden", "enpass", "roboform", "dashlane", "protonpass"
    };
    private static readonly HashSet<string> _excluded = new(BuiltinExcluded, StringComparer.OrdinalIgnoreCase);

    public static string LastPreview { get { lock (_gate) return _items.Count == 0 ? "" : _items[0].Preview; } }
    public static int Count { get { lock (_gate) return _items.Count; } }
    public static List<ClipboardItem> Items { get { lock (_gate) return new List<ClipboardItem>(_items); } }

    public static event Action? Changed;

    private static HwndSource? _source;
    private static BlockingCollection<Action>? _queue;
    private static Thread? _reader;
    private static bool _detached;

    private static string StoreDirPath => Path.Combine(
        Settings.DirectoryOverride ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MyIsland"),
        "clipboard");

    private static SharedClipHistoryStore GetStore()
    {
        string dir = StoreDirPath;
        lock (_saveGate)
        {
            if (_store is null || !string.Equals(_storeDirCache, dir, StringComparison.OrdinalIgnoreCase))
            {
                _store?.Dispose();
                _store = new SharedClipHistoryStore(dir, Max, MaxTotalBytes, MaxPinnedCount, MaxPinnedBytes);
                _storeDirCache = dir;
            }
            return _store;
        }
    }

    /// <summary>
    /// 线程安全地临时抑制剪贴板历史记录（支持嵌套，释放后保留 250ms 宽限期以吸收异步 WM_CLIPBOARDUPDATE）。
    /// </summary>
    public static IDisposable SuppressRecording()
    {
        Interlocked.Increment(ref _suppressDepth);
        return new SuppressScope();
    }

    internal static bool IsRecordingSuppressed
        => Volatile.Read(ref _suppressDepth) > 0
           || Environment.TickCount64 < Volatile.Read(ref _suppressUntilTick);

    private sealed class SuppressScope : IDisposable
    {
        private int _disposed;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            long until = Environment.TickCount64 + SuppressGraceMs;
            while (true)
            {
                long prev = Volatile.Read(ref _suppressUntilTick);
                if (prev >= until) break;
                if (Interlocked.CompareExchange(ref _suppressUntilTick, until, prev) == prev) break;
            }
            Interlocked.Decrement(ref _suppressDepth);
        }
    }

    public static void Attach(IntPtr hwnd, string retention = "session")
    {
        string norm = RetentionDays(retention) > 0 ? retention : "session";
        lock (_gate)
        {
            // 【关键修复】必须在注册系统剪贴板监听前同步写入 _retention 并排入历史加载任务：
            // 否则启动瞬间收到的 WM_CLIPBOARDUPDATE 看到默认 "session" 会在 SaveIfNeeded 中误执行 File.Delete 永久清空历史。
            _retention = norm;
            _initialLoadPending = RetentionDays(norm) > 0 && _items.Count == 0;
        }
        EnsureReader();
        if (_initialLoadPending)
        {
            try
            {
                _queue?.Add(() =>
                {
                    bool changed = false;
                    lock (_gate)
                    {
                        if (_initialLoadPending)
                        {
                            _initialLoadPending = false;
                            if (RetentionDays(_retention) > 0 && _items.Count == 0)
                            {
                                LoadLocked();
                                TrimLocked();
                                changed = _items.Count > 0;
                            }
                        }
                    }
                    if (changed) Changed?.Invoke();
                });
            }
            catch { }
        }

        if (_source is null)
        {
            _hwnd = hwnd;
            if (AddClipboardFormatListener(hwnd))
            {
                var src = HwndSource.FromHwnd(hwnd);
                if (src is not null)
                {
                    _source = src;
                    _hook = WndProc;
                    src.AddHook(_hook);
                    lock (_gate) _detached = false;
                }
            }
        }
        if (RetentionDays(norm) <= 0)
            _ = System.Threading.Tasks.Task.Run(SaveIfNeeded);
    }

    public static void Detach()
    {
        SaveIfNeeded(flush: true);
        if (_source is not null && _hook is not null) _source.RemoveHook(_hook);
        if (_hwnd != IntPtr.Zero) RemoveClipboardFormatListener(_hwnd);
        _source = null;
        _hook = null;
        lock (_gate)
        {
            _detached = true;
            try { _queue?.CompleteAdding(); } catch { }
            _queue = null;
            _reader = null;
        }
    }

    public static int RetentionDays(string? policy) => SharedClipRetention.RetentionDays(policy);

    public static void SetRetention(string? policy, bool loadIfPersisted = false)
    {
        string norm = RetentionDays(policy) > 0 ? policy! : "session";
        lock (_gate)
        {
            _retention = norm;
            _initialLoadPending = false;
            if (loadIfPersisted && RetentionDays(norm) > 0 && _items.Count == 0)
                LoadLocked();
            TrimLocked();
        }
        SaveIfNeeded();
        Changed?.Invoke();
    }

    private static IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WM_CLIPBOARDUPDATE)
        {
            if (!IsRecordingSuppressed)
            {
                try
                {
                    uint seq = GetClipboardSequenceNumber();
                    EnsureReader();
                    _queue?.Add(() => Record(seq));
                }
                catch { }
            }
            handled = false;
        }
        return IntPtr.Zero;
    }

    private static void EnsureReader()
    {
        lock (_gate)
        {
            if (_reader is not null) return;
            _queue ??= new BlockingCollection<Action>(new ConcurrentQueue<Action>());
            var q = _queue;
            var t = new Thread(() =>
            {
                foreach (var act in q.GetConsumingEnumerable())
                {
                    try { act(); } catch { }
                }
            })
            { Name = "MyIsland.Clipboard", IsBackground = true };
            try { t.SetApartmentState(ApartmentState.STA); } catch { }
            t.Start();
            _reader = t;
        }
    }

    /// <summary>识别 Windows 剪贴板隐私扩展标记（密码管理器与浏览器插件通用规范）。</summary>
    private static bool HasSensitiveClipboardMarker(IDataObject data)
    {
        try
        {
            if (data.GetDataPresent("ExcludeClipboardContentFromMonitorProcessing", false))
                return true;
            if (data.GetDataPresent("ClipboardViewerIgnore", false))
                return true;
            if (data.GetDataPresent("CanIncludeInClipboardHistory", false))
            {
                object? val = data.GetData("CanIncludeInClipboardHistory", false);
                if (val is MemoryStream ms && ms.Length >= 1)
                {
                    var buf = new byte[Math.Min(4, (int)ms.Length)];
                    int n = ms.Read(buf, 0, buf.Length);
                    bool allZero = n > 0;
                    for (int k = 0; k < n; k++) if (buf[k] != 0) { allZero = false; break; }
                    if (allZero) return true;
                }
                else if (val is int i && i == 0) return true;
                else if (val is bool b && !b) return true;
            }
        }
        catch { }
        return false;
    }

    /// <summary>纯函数识别文本类型（委托给 <see cref="SharedClipClassifier"/>，供单测与生产共用）：link / color / code / common。</summary>
    internal static (string Category, int Lines, string? HexColor) ClassifyText(string full)
    {
        if (string.IsNullOrWhiteSpace(full)) return ("common", 1, null);
        string trimmed = full.Trim();
        int lines = 1;
        for (int i = 0; i < full.Length; i++)
            if (full[i] == '\n') lines++;

        var kind = SharedClipClassifier.Classify(full);
        return kind switch
        {
            SharedClipKind.Link => ("link", lines, null),
            SharedClipKind.Color => ("color", lines, TryNormalizeHexColor(trimmed)),
            SharedClipKind.Code => ("code", lines, null),
            _ => ("common", lines, null),
        };
    }

    private static string? TryNormalizeHexColor(string s)
    {
        if (!s.StartsWith('#')) return null;
        if (s.Length == 4)
            return $"#{s[1]}{s[1]}{s[2]}{s[2]}{s[3]}{s[3]}".ToUpperInvariant();
        if (s.Length == 7) return s.ToUpperInvariant();
        if (s.Length == 9) return s[..7].ToUpperInvariant();
        return null;
    }

    private static void Record(uint seq)
    {
        try
        {
            if (IsRecordingSuppressed) return;
            if (GetClipboardSequenceNumber() != seq) return;

            string? owner = GetClipboardOwnerProcessName();
            if (owner is not null && IsExcluded(owner)) return;

            IDataObject? data = Clipboard.GetDataObject();
            if (data is null) return;
            if (HasSensitiveClipboardMarker(data)) return;

            ClipboardItem item;
            if (data.GetDataPresent(DataFormats.UnicodeText, true) || data.GetDataPresent(DataFormats.Text, true))
            {
                string full = (data.GetData(DataFormats.UnicodeText, true) as string)
                    ?? (data.GetData(DataFormats.Text, true) as string)
                    ?? "";
                if (string.IsNullOrWhiteSpace(full)) return;
                if (full.Length > MaxSingleTextChars)
                    full = full[..MaxSingleTextChars];
                var (cat, lines, hex) = ClassifyText(full);
                string firstLine = ExtractFirstNonEmptyLine(full);
                string preview = firstLine.Length > 56 ? firstLine[..56] + "…" : firstLine;
                item = new ClipboardItem(DateTime.Now, "text", preview, full)
                {
                    Sequence = seq,
                    Category = cat,
                    Lines = lines,
                    HexColor = hex,
                };
            }
            else if (data.GetDataPresent(DataFormats.Bitmap, true))
            {
                var img = Clipboard.GetImage();
                if (img is null) return;
                byte[]? pngBytes = EncodeThumbnailPng(img, 360);
                item = new ClipboardItem(DateTime.Now, "image", $"图片 {img.PixelWidth}×{img.PixelHeight}", "")
                {
                    Sequence = seq,
                    Category = "image",
                    Lines = 1,
                    ImagePng = pngBytes,
                };
            }
            else
            {
                return;
            }

            lock (_gate)
            {
                if (_detached) return;
                if (_items.Count > 0 && IsDuplicate(_items[0], item.Kind, item.Full, seq)) return;
                // 若历史中已有同全文条目，保留其常驻状态并提到顶部
                bool wasPinned = false;
                if (item.Kind == "text")
                {
                    int oldIdx = _items.FindIndex(x => x.Kind == "text" && x.Full == item.Full);
                    if (oldIdx >= 0)
                    {
                        wasPinned = _items[oldIdx].Pinned;
                        _items.RemoveAt(oldIdx);
                    }
                }
                if (wasPinned) item = item with { Pinned = true };
                _items.Insert(0, item);
                TrimLocked();
            }
            SaveIfNeeded();
            Changed?.Invoke();
        }
        catch { }
    }

    private static byte[]? EncodeThumbnailPng(BitmapSource src, int maxWidth)
    {
        try
        {
            BitmapSource target = src;
            if (src.PixelWidth > maxWidth && src.PixelWidth > 0)
            {
                double scale = (double)maxWidth / src.PixelWidth;
                target = new TransformedBitmap(src, new ScaleTransform(scale, scale));
            }
            var enc = new PngBitmapEncoder();
            enc.Frames.Add(BitmapFrame.Create(target));
            using var ms = new MemoryStream();
            enc.Save(ms);
            return ms.ToArray();
        }
        catch { return null; }
    }

    /// <summary>在 UI 线程把选中的文本或图片条目重新写回系统剪贴板。</summary>
    public static bool CopyBack(ClipboardItem? item)
    {
        if (item is null) return false;
        try
        {
            if (item.Kind == "text" && !string.IsNullOrEmpty(item.Full))
            {
                Clipboard.SetDataObject(item.Full, true);
                return true;
            }
            if (item.Kind == "image" && item.ImagePng is { Length: > 0 } png)
            {
                using var ms = new MemoryStream(png);
                var bmp = new BitmapImage();
                bmp.BeginInit();
                bmp.CacheOption = BitmapCacheOption.OnLoad;
                bmp.StreamSource = ms;
                bmp.EndInit();
                bmp.Freeze();
                Clipboard.SetImage(bmp);
                return true;
            }
        }
        catch { }
        return false;
    }

    /// <summary>切换单条常驻置顶状态。</summary>
    public static void TogglePin(DateTime at, uint seq, string full)
    {
        lock (_gate)
        {
            int idx = _items.FindIndex(x => x.At == at && x.Sequence == seq && x.Full == full);
            if (idx < 0) return;
            _items[idx] = _items[idx] with { Pinned = !_items[idx].Pinned };
            TrimLocked();
        }
        SaveIfNeeded();
        Changed?.Invoke();
    }

    /// <summary>删除单条剪贴板记录。</summary>
    public static void Remove(DateTime at, uint seq, string full)
    {
        lock (_gate)
        {
            int idx = _items.FindIndex(x => x.At == at && x.Sequence == seq && x.Full == full);
            if (idx < 0) return;
            _items.RemoveAt(idx);
        }
        SaveIfNeeded();
        Changed?.Invoke();
    }

    /// <summary>导出全部剪贴板条目到下载文件夹，并在资源管理器打开该目录。</summary>
    public static string? ExportToDownloads()
    {
        List<ClipboardItem> snapshot;
        lock (_gate) snapshot = _items.ToList();
        if (snapshot.Count == 0) return null;
        try
        {
            string downloads = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                "Downloads",
                $"{Island.Core.Monitoring.I18n.BrandName}-剪贴板导出-{DateTime.Now:yyyyMMdd-HHmmss}");
            Directory.CreateDirectory(downloads);
            for (int i = 0; i < snapshot.Count; i++)
            {
                var c = snapshot[i];
                string stamp = c.At.ToString("HHmmss");
                if (c.Kind == "image" && c.ImagePng is { Length: > 0 } png)
                {
                    File.WriteAllBytes(Path.Combine(downloads, $"{i + 1:00}-{stamp}-图片.png"), png);
                }
                else if (!string.IsNullOrEmpty(c.Full))
                {
                    string safe = string.Concat(c.Preview.Where(ch => !Path.GetInvalidFileNameChars().Contains(ch))).Trim();
                    if (safe.Length > 20) safe = safe[..20];
                    if (safe.Length == 0) safe = "文本";
                    File.WriteAllText(Path.Combine(downloads, $"{i + 1:00}-{stamp}-{safe}.txt"), c.Full);
                }
            }
            try
            {
                Process.Start(new ProcessStartInfo { FileName = downloads, UseShellExecute = true });
            }
            catch { }
            return downloads;
        }
        catch { return null; }
    }

    internal static bool IsDuplicate(ClipboardItem latest, string kind, string full, uint sequence)
    {
        if (!latest.Kind.Equals(kind, StringComparison.Ordinal)) return false;
        return kind == "image" ? latest.Sequence == sequence : latest.Full == full;
    }

    /// <summary>淘汰超限记录：优先保留 Pinned（常驻）条目（对齐 macOS 版淘汰规则）。</summary>
    /// <remarks>
    /// 【2026-12-08 审查 P1-4】原实现在「全是常驻项」时回退成 <c>victim = list.Count - 1</c>，
    /// 把常驻项也删了 —— 与 UI 文案「★ 常驻不随上限淘汰」直接矛盾。
    /// 现改为：常驻项**不参与**条数上限淘汰，上限只约束非 Pinned 项；
    /// 全是常驻项时不再删任何一条（用户明确标记要留的，就尊重用户选择）。
    /// </remarks>
    private static string ExtractFirstNonEmptyLine(string text)
    {
        int pos = 0;
        while (pos < text.Length)
        {
            int nl = text.IndexOfAny(new[] { '\r', '\n' }, pos);
            ReadOnlySpan<char> slice = (nl < 0 ? text.AsSpan(pos) : text.AsSpan(pos, nl - pos)).Trim();
            if (!slice.IsEmpty) return slice.ToString();
            if (nl < 0) break;
            pos = nl + 1;
        }
        return text.Trim();
    }

    internal static void TrimList(
        List<ClipboardItem> list,
        int maxCount,
        TimeSpan maxAge,
        long maxBytes,
        int maxPinnedCount = MaxPinnedCount,
        long maxPinnedBytes = MaxPinnedBytes)
    {
        DateTime now = DateTime.Now;
        for (int i = list.Count - 1; i >= 1; i--)
        {
            if (!list[i].Pinned && now - list[i].At > maxAge)
                list.RemoveAt(i);
        }
        if (list.Count == 1 && !list[0].Pinned && now - list[0].At > maxAge)
            list.RemoveAt(0);

        if (list.Count == 0) return;

        // 委托共享核心 SharedClipRetention.TrimExcess 执行常驻独立预算与滑动窗口淘汰
        var shared = new List<SharedClipItem>(list.Count);
        for (int i = 0; i < list.Count; i++)
        {
            var it = list[i];
            shared.Add(new SharedClipItem(it.At, i.ToString(), MapToSharedKind(it), it.Full)
            {
                Image = it.ImagePng,
                Pinned = it.Pinned,
                Lines = it.Lines,
            });
        }

        SharedClipRetention.TrimExcess(shared, maxCount, maxBytes, maxPinnedCount, maxPinnedBytes);
        if (shared.Count == list.Count) return;

        var kept = new List<ClipboardItem>(shared.Count);
        for (int i = 0; i < shared.Count; i++)
        {
            if (int.TryParse(shared[i].Preview, out int idx) && idx >= 0 && idx < list.Count)
                kept.Add(list[idx]);
        }
        list.Clear();
        list.AddRange(kept);
    }

    private static SharedClipKind MapToSharedKind(ClipboardItem item)
    {
        if (string.Equals(item.Kind, "image", StringComparison.OrdinalIgnoreCase) || item.Category == "image")
            return SharedClipKind.Image;
        return item.Category switch
        {
            "link" => SharedClipKind.Link,
            "code" => SharedClipKind.Code,
            "color" => SharedClipKind.Color,
            _ => SharedClipKind.Text,
        };
    }

    private static void TrimLocked()
    {
        int days = RetentionDays(_retention);
        TimeSpan maxAge = days > 0 ? TimeSpan.FromDays(days) : TimeSpan.FromHours(24);
        TrimList(_items, Max, maxAge, MaxTotalBytes);
    }

    private static void LoadLocked()
    {
        try
        {
            var store = GetStore();
            store.ClearAll();
            store.Load(_retention);
            var loaded = store.Items;
            if (loaded.Count == 0) return;

            _items.Clear();
            uint seqSeed = 1;
            foreach (var s in loaded)
            {
                bool isImage = s.Kind == SharedClipKind.Image;
                string kind = isImage ? "image" : "text";
                string category;
                string? hexColor = null;
                int lines = Math.Max(1, s.Lines);
                if (isImage)
                {
                    category = "image";
                }
                else
                {
                    var (cat, ln, hex) = ClassifyText(s.Text);
                    category = cat;
                    lines = Math.Max(lines, ln);
                    hexColor = hex;
                }
                _items.Add(new ClipboardItem(s.At, kind, s.Preview, s.Text)
                {
                    Sequence = seqSeed++,
                    Category = category,
                    Lines = lines,
                    Pinned = s.Pinned,
                    HexColor = hexColor,
                    ImagePng = s.Image,
                });
            }
        }
        catch { }
    }

    private static void SaveIfNeeded() => SaveIfNeeded(flush: false);

    private static void SaveIfNeeded(bool flush)
    {
        try
        {
            string retention;
            List<SharedClipItem>? snapshot = null;
            lock (_gate)
            {
                if (_initialLoadPending) return;
                retention = _retention;
                if (RetentionDays(retention) > 0)
                {
                    snapshot = new List<SharedClipItem>(_items.Count);
                    foreach (var x in _items)
                    {
                        snapshot.Add(new SharedClipItem(x.At, x.Preview, MapToSharedKind(x), x.Full)
                        {
                            Image = x.ImagePng,
                            Pinned = x.Pinned,
                            Lines = x.Lines,
                        });
                    }
                }
            }

            lock (_saveGate)
            {
                var store = GetStore();
                if (snapshot is not null) store.ReplaceAll(snapshot);
                else store.ClearAll();
                if (flush) store.FlushAndSave(retention);
                else store.Save(retention);
            }
        }
        catch { }
    }

    public static void SetExcludedProcesses(string? csv)
    {
        var names = (csv ?? "").Split(
            ',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        SetExcludedProcesses(names);
    }

    public static void SetExcludedProcesses<T>(IEnumerable<T>? names) where T : class
    {
        lock (_gate)
        {
            _excluded.Clear();
            foreach (var b in BuiltinExcluded) _excluded.Add(b);
            if (names is null) return;
            foreach (var n in names)
            {
                string t = Normalize(n?.ToString() ?? "");
                if (t.Length > 0) _excluded.Add(t);
            }
        }
    }

    private static string Normalize(string name)
    {
        string t = name.Trim();
        if (t.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) t = t[..^4];
        return t;
    }

    private static bool IsExcluded(string processName)
    {
        string t = Normalize(processName);
        if (t.Length == 0) return false;
        lock (_gate) return _excluded.Contains(t);
    }

    public static void Clear(bool keepPinned = true)
    {
        lock (_gate)
        {
            _initialLoadPending = false;
            if (keepPinned) _items.RemoveAll(x => !x.Pinned);
            else _items.Clear();
        }
        SaveIfNeeded();
        Changed?.Invoke();
    }

    private static string? GetClipboardOwnerProcessName()
    {
        try
        {
            IntPtr owner = GetClipboardOwner();
            if (owner == IntPtr.Zero) return null;
            if (Island.Native.NativeMethods.GetWindowThreadProcessId(owner, out uint pid) == 0 || pid == 0) return null;
            using var proc = Process.GetProcessById((int)pid);
            return proc.ProcessName;
        }
        catch { return null; }
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool AddClipboardFormatListener(IntPtr hwnd);
    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RemoveClipboardFormatListener(IntPtr hwnd);
    [DllImport("user32.dll")]
    internal static extern IntPtr GetClipboardOwner();
    [DllImport("user32.dll")]
    internal static extern uint GetClipboardSequenceNumber();
}
