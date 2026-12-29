using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;

namespace Island.Core.Monitoring;

/// <summary>跨平台剪贴板条目内容分类（零 UI 依赖）。</summary>
public enum SharedClipKind { Text, Link, Code, Color, Image }

/// <summary>一条跨平台剪贴板历史记录。</summary>
public sealed record SharedClipItem(DateTime At, string Preview, SharedClipKind Kind = SharedClipKind.Text, string Text = "")
{
    /// <summary>PNG 图片字节（截图/位图条目才有）。</summary>
    public byte[]? Image { get; init; }
    /// <summary>常驻标记：置顶后不随保留期自动清除，享有独立条数与字节硬预算。</summary>
    public bool Pinned { get; init; }
    /// <summary>原始文本行数（多行预览末尾展示 +N 行）。</summary>
    public int Lines { get; init; } = 1;
    /// <summary>落盘图片文件名（仅持久化映射使用）。</summary>
    public string? ImageFile { get; init; }
}

/// <summary>跨平台剪贴板内容启发式分类器（零网络调用）。规则顺序：链接 → 颜色 → 代码 → 文本。</summary>
public static class SharedClipClassifier
{
    private static readonly Regex ColorHex = new(
        @"^#([0-9A-Fa-f]{3}|[0-9A-Fa-f]{6}|[0-9A-Fa-f]{8})$",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private static readonly Regex ColorRgb = new(
        @"^rgba?\(\s*\d{1,3}\s*,\s*\d{1,3}\s*,\s*\d{1,3}\s*(,\s*[\d.]+\s*)?\)$",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private static readonly Regex CodeKeyword = new(
        @"^\s*(using\s|import\s|from\s+\S+\s+import|package\s|def\s|class\s|function\s|public\s|private\s|protected\s|static\s|const\s|let\s|var\s|fn\s|pub\s|struct\s|enum\s|interface\s|type\s+\w+\s*=|#include|#define|if\s*\(|for\s*\(|while\s*\(|return\s)",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);

    public static SharedClipKind Classify(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return SharedClipKind.Text;
        string t = text.Trim();
        if (!t.Contains('\n') && t.Length <= 2048 && IsLink(t)) return SharedClipKind.Link;
        if (!t.Contains('\n') && (ColorHex.IsMatch(t) || ColorRgb.IsMatch(t))) return SharedClipKind.Color;
        return LooksLikeCode(t) ? SharedClipKind.Code : SharedClipKind.Text;
    }

    public static bool IsLink(string text)
        => !text.Any(char.IsWhiteSpace)
        && Uri.TryCreate(text, UriKind.Absolute, out var uri)
        && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps)
        && uri.Host.Length > 0;

    private static bool LooksLikeCode(string t)
    {
        var lines = t.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (lines.Length == 0) return false;
        if (lines.Length == 1)
        {
            string l = lines[0];
            if (!CodeKeyword.IsMatch(l)) return false;
            return l.Contains('(') || l.Contains('=') || l.EndsWith(';') || l.EndsWith('{');
        }
        int hits = lines.Count(l => CodeKeyword.IsMatch(l) || l.EndsWith(";") || l.EndsWith("{") || l.EndsWith("}"));
        return hits * 2 >= lines.Length;
    }
}

/// <summary>跨平台剪贴板保留策略与硬上限淘汰算法。</summary>
public static class SharedClipRetention
{
    public static readonly string[] RetentionOptions = { "session", "1d", "7d", "30d" };

    public const int DefaultMaxCount = 20;
    public const long DefaultMaxTotalBytes = 32L * 1024 * 1024;
    public const int DefaultMaxPinnedCount = 50;
    public const long DefaultMaxPinnedBytes = 64L * 1024 * 1024;
    public const long MaxJsonFileBytes = 8L * 1024 * 1024;
    public const int MaxLoadedRows = 120;
    public const long MaxSingleImageBytes = 16L * 1024 * 1024;
    public const int MaxSingleTextChars = 256_000;

    public static int RetentionDays(string? retention) => retention switch
    {
        "1d" => 1,
        "7d" => 7,
        "30d" => 30,
        _ => 0,
    };

    public static string RetentionLabel(string? retention) => retention switch
    {
        "1d" => I18n.T("保留 1 天"),
        "7d" => I18n.T("保留 7 天"),
        "30d" => I18n.T("保留 30 天"),
        _ => I18n.T("退出时清除（纯内存）"),
    };

    public static long ItemBytes(SharedClipItem it)
        => (it.Text?.Length ?? 0) * 2L + (it.Image?.Length ?? 0);

    public static void TrimExcess(
        List<SharedClipItem> items,
        int maxCount = DefaultMaxCount,
        long maxBytes = DefaultMaxTotalBytes,
        int maxPinnedCount = DefaultMaxPinnedCount,
        long maxPinnedBytes = DefaultMaxPinnedBytes)
    {
        int pinnedCount = 0;
        long pinnedBytes = 0;
        long total = 0;
        for (int i = 0; i < items.Count; i++)
        {
            long b = ItemBytes(items[i]);
            total += b;
            if (items[i].Pinned)
            {
                pinnedCount++;
                pinnedBytes += b;
            }
        }

        // 1) 常驻项独立条数与字节硬上限（保护 index 0 最新项）
        if (maxPinnedCount > 0 && pinnedCount > maxPinnedCount)
        {
            for (int idx = items.Count - 1; idx >= 1 && pinnedCount > maxPinnedCount; idx--)
            {
                if (!items[idx].Pinned) continue;
                long b = ItemBytes(items[idx]);
                pinnedCount--;
                pinnedBytes -= b;
                total -= b;
                items.RemoveAt(idx);
            }
        }

        if (maxPinnedBytes > 0 && pinnedBytes > maxPinnedBytes)
        {
            for (int idx = items.Count - 1; idx >= 1 && pinnedBytes > maxPinnedBytes && pinnedCount > 1; idx--)
            {
                if (!items[idx].Pinned) continue;
                long b = ItemBytes(items[idx]);
                pinnedCount--;
                pinnedBytes -= b;
                total -= b;
                items.RemoveAt(idx);
            }
        }

        // 2) 非常驻项滑动窗口淘汰
        int effectiveMaxCount = Math.Max(maxCount, pinnedCount + Math.Max(1, Math.Min(10, maxCount / 2)));
        for (int idx = items.Count - 1; idx >= 1 && items.Count > effectiveMaxCount; idx--)
        {
            if (!items[idx].Pinned)
            {
                total -= ItemBytes(items[idx]);
                items.RemoveAt(idx);
            }
        }

        if (maxBytes <= 0 || items.Count <= 1) return;
        long effectiveMaxBytes = Math.Max(maxBytes, pinnedBytes + Math.Max(1, maxBytes / 2));
        for (int idx = items.Count - 1; idx >= 1 && total > effectiveMaxBytes; idx--)
        {
            if (items[idx].Pinned) continue;
            total -= ItemBytes(items[idx]);
            items.RemoveAt(idx);
        }
    }

    public static int ApplyRetention(List<SharedClipItem> items, string? retention, DateTime now)
    {
        int days = RetentionDays(retention);
        if (days <= 0) return 0;
        var cut = now.AddDays(-days);
        return items.RemoveAll(it => !it.Pinned && it.At < cut);
    }
}

/// <summary>
/// 跨平台线程安全剪贴板历史存储引擎（零 WPF / Avalonia 依赖）：
/// - <see cref="SemaphoreSlim"/> 串行化落盘 + 单调版本号防并发回滚；
/// - 唯一 <c>.tmp.&lt;pid&gt;.&lt;guid&gt;</c> 原子替换 + 孤儿图片清理 + 退出 <see cref="FlushAndSave"/>；
/// - 支持 <see cref="DirectoryOverride"/> 与构造参数目录隔离，绝不污染真实用户配置；
/// - 启动加载校验文件大小、行数、单图大小、单文本长度与 Pinned 独立条数/字节硬上限。
/// </summary>
public sealed class SharedClipHistoryStore : IDisposable
{
    private static readonly JsonSerializerOptions WriteJsonOpts = new() { WriteIndented = false };

    /// <summary>全局测试隔离钩子：未传构造目录时优先使用此目录。</summary>
    public static string? DirectoryOverride { get; set; }

    private readonly string _storeDir;
    private readonly int _maxCount;
    private readonly long _maxBytes;
    private readonly int _maxPinnedCount;
    private readonly long _maxPinnedBytes;
    private readonly List<SharedClipItem> _items = new();
    private readonly object _gate = new();
    private readonly SemaphoreSlim _saveGate = new(1, 1);
    private long _mutationVersion;
    private long _savedVersion;
    private string _retention = "session";
    private string _lastSavedRetention = "";
    private bool _disposed;

    public SharedClipHistoryStore(
        string? storeDirOverride = null,
        int maxCount = SharedClipRetention.DefaultMaxCount,
        long maxBytes = SharedClipRetention.DefaultMaxTotalBytes,
        int maxPinnedCount = SharedClipRetention.DefaultMaxPinnedCount,
        long maxPinnedBytes = SharedClipRetention.DefaultMaxPinnedBytes)
    {
        _storeDir = !string.IsNullOrWhiteSpace(storeDirOverride)
            ? storeDirOverride
            : (!string.IsNullOrWhiteSpace(DirectoryOverride) ? DirectoryOverride! : DefaultStoreDir);
        _maxCount = Math.Max(1, maxCount);
        _maxBytes = maxBytes > 0 ? maxBytes : SharedClipRetention.DefaultMaxTotalBytes;
        _maxPinnedCount = Math.Max(1, maxPinnedCount);
        _maxPinnedBytes = maxPinnedBytes > 0 ? maxPinnedBytes : SharedClipRetention.DefaultMaxPinnedBytes;
    }

    public static string DefaultStoreDir => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MyIsland", "clipboard");

    public string StoreDir => _storeDir;
    private string JsonPath => Path.Combine(_storeDir, "clips.json");
    private string ImgDir => Path.Combine(_storeDir, "images");

    public event Action? ItemsChanged;

    public IReadOnlyList<SharedClipItem> Items
    {
        get { lock (_gate) return _items.ToList(); }
    }

    public string Retention
    {
        get { lock (_gate) return _retention; }
    }

    public void SetRetention(string? retention)
    {
        string norm = SharedClipRetention.RetentionDays(retention) > 0 ? retention! : "session";
        lock (_gate) _retention = norm;
    }

    private void TrimExcessLocked()
        => SharedClipRetention.TrimExcess(_items, _maxCount, _maxBytes, _maxPinnedCount, _maxPinnedBytes);

    public bool InsertCapturedImage(byte[] png, DateTime? at = null, string? customPreview = null)
    {
        if (png is not { Length: > 0 } || png.Length > SharedClipRetention.MaxSingleImageBytes)
            return false;
        DateTime ts = at ?? DateTime.Now;
        string preview = string.IsNullOrWhiteSpace(customPreview)
            ? $"图片 {png.Length / 1024} KB"
            : (customPreview.Length > 120 ? customPreview[..120] : customPreview);
        lock (_gate)
        {
            _items.Insert(0, new SharedClipItem(ts, preview, SharedClipKind.Image, "") { Image = png });
            TrimExcessLocked();
            _mutationVersion++;
        }
        ItemsChanged?.Invoke();
        return true;
    }

    public bool InsertCapturedText(string rawText, DateTime? at = null)
    {
        if (string.IsNullOrWhiteSpace(rawText)) return false;
        string text = rawText.Length > SharedClipRetention.MaxSingleTextChars
            ? rawText[..SharedClipRetention.MaxSingleTextChars]
            : rawText;
        var kind = SharedClipClassifier.Classify(text);
        string normalized = text.Replace("\r", "");
        int lines = 1;
        for (int i = 0; i < normalized.Length; i++)
            if (normalized[i] == '\n') lines++;
        int nl = normalized.IndexOf('\n');
        string firstLine = (nl >= 0 ? normalized[..nl] : normalized).Trim();
        if (firstLine.Length > 60) firstLine = firstLine[..60] + "…";
        DateTime ts = at ?? DateTime.Now;
        lock (_gate)
        {
            _items.Insert(0, new SharedClipItem(ts, firstLine, kind, text) { Lines = lines });
            TrimExcessLocked();
            _mutationVersion++;
        }
        ItemsChanged?.Invoke();
        return true;
    }

    public void Add(SharedClipItem item)
    {
        if (item.Image is { Length: > 0 } img && img.Length > SharedClipRetention.MaxSingleImageBytes)
            return;
        string safeText = (item.Text?.Length ?? 0) > SharedClipRetention.MaxSingleTextChars
            ? item.Text![..SharedClipRetention.MaxSingleTextChars]
            : (item.Text ?? "");
        string safePreview = (item.Preview?.Length ?? 0) > 120
            ? item.Preview![..120]
            : (item.Preview ?? "");
        var clean = item with { Text = safeText, Preview = safePreview };
        lock (_gate)
        {
            int i = _items.FindIndex(it => it.At <= clean.At);
            if (i < 0) i = _items.Count;
            _items.Insert(i, clean);
            TrimExcessLocked();
            _mutationVersion++;
        }
        ItemsChanged?.Invoke();
    }

    /// <summary>按调用方快照原序一次性原子替换全部内存条目并仅递增一次版本号（避免逐条逆序插入破坏同时间戳相对顺序）。</summary>
    public void ReplaceAll(IReadOnlyList<SharedClipItem> items)
    {
        if (items is null)
        {
            ClearAll();
            return;
        }
        var sanitized = new List<SharedClipItem>(items.Count);
        for (int i = 0; i < items.Count; i++)
        {
            var item = items[i];
            if (item.Image is { Length: > 0 } img && img.Length > SharedClipRetention.MaxSingleImageBytes)
                continue;
            string safeText = (item.Text?.Length ?? 0) > SharedClipRetention.MaxSingleTextChars
                ? item.Text![..SharedClipRetention.MaxSingleTextChars]
                : (item.Text ?? "");
            string safePreview = (item.Preview?.Length ?? 0) > 120
                ? item.Preview![..120]
                : (item.Preview ?? "");
            sanitized.Add(item with
            {
                Text = safeText,
                Preview = safePreview,
                Lines = item.Lines <= 0 ? 1 : item.Lines,
            });
        }
        lock (_gate)
        {
            _items.Clear();
            _items.AddRange(sanitized);
            TrimExcessLocked();
            _mutationVersion++;
        }
        ItemsChanged?.Invoke();
    }

    public void Remove(string text, DateTime at)
    {
        bool removed;
        lock (_gate)
        {
            removed = _items.RemoveAll(it => it.At == at && it.Text == text) > 0;
            if (removed) _mutationVersion++;
        }
        if (removed) ItemsChanged?.Invoke();
    }

    public void ClearAll()
    {
        bool hadItems;
        lock (_gate)
        {
            hadItems = _items.Count > 0;
            _items.Clear();
            if (hadItems) _mutationVersion++;
        }
        ItemsChanged?.Invoke();
    }

    public void TogglePin(string text, DateTime at)
    {
        bool changed = false;
        lock (_gate)
        {
            int i = _items.FindIndex(it => it.At == at && it.Text == text);
            if (i >= 0)
            {
                _items[i] = _items[i] with { Pinned = !_items[i].Pinned };
                TrimExcessLocked();
                _mutationVersion++;
                changed = true;
            }
        }
        if (changed) ItemsChanged?.Invoke();
    }

    public int ApplyRetention(string? retention = null)
    {
        int removed;
        lock (_gate)
        {
            if (retention is not null)
                _retention = SharedClipRetention.RetentionDays(retention) > 0 ? retention : "session";
            removed = SharedClipRetention.ApplyRetention(_items, _retention, DateTime.Now);
            if (removed > 0) _mutationVersion++;
        }
        if (removed > 0) ItemsChanged?.Invoke();
        return removed;
    }

    public void Save(string? retention = null)
        => SaveCore(retention, Timeout.Infinite);

    public bool FlushAndSave(string? retention = null, int timeoutMs = 3000)
        => SaveCore(retention, timeoutMs);

    private bool SaveCore(string? retention, int timeoutMs)
    {
        if (retention is not null)
            SetRetention(retention);

        bool entered = false;
        try
        {
            if (_disposed) return false;
            entered = _saveGate.Wait(timeoutMs);
            if (!entered) return false;

            List<SharedClipItem> snap;
            long snapVer;
            string effRetention;
            bool alreadySaved;
            lock (_gate)
            {
                effRetention = _retention;
                snapVer = _mutationVersion;
                alreadySaved = snapVer == _savedVersion && effRetention == _lastSavedRetention;
                snap = _items.ToList();
            }

            if (SharedClipRetention.RetentionDays(effRetention) <= 0)
            {
                if (Directory.Exists(_storeDir)) TryDeleteDir(_storeDir);
                lock (_gate)
                {
                    _savedVersion = snapVer;
                    _lastSavedRetention = effRetention;
                }
                return true;
            }

            if (alreadySaved && File.Exists(JsonPath))
                return true;

            Directory.CreateDirectory(ImgDir);
            SetOwnerOnlyPermissions(_storeDir, isDir: true);
            SetOwnerOnlyPermissions(ImgDir, isDir: true);

            var rows = new List<ClipRow>(snap.Count);
            var keptImages = new HashSet<string>(StringComparer.Ordinal);
            foreach (var it in snap)
            {
                string? imgFile = null;
                if (it.Image is { Length: > 0 } png && png.Length <= SharedClipRetention.MaxSingleImageBytes)
                {
                    string digest = Convert.ToHexString(SHA256.HashData(png)).ToLowerInvariant()[..12];
                    imgFile = $"{it.At.Ticks}_{digest}.png";
                    string imgPath = Path.Combine(ImgDir, imgFile);
                    if (!File.Exists(imgPath))
                    {
                        string imgTmp = $"{imgPath}.tmp.{Environment.ProcessId}.{Guid.NewGuid():N}";
                        try
                        {
                            File.WriteAllBytes(imgTmp, png);
                            SetOwnerOnlyPermissions(imgTmp, isDir: false);
                            File.Move(imgTmp, imgPath, overwrite: true);
                        }
                        catch
                        {
                            imgFile = null;
                        }
                        finally
                        {
                            TryDeleteFile(imgTmp);
                        }
                    }
                    if (!string.IsNullOrEmpty(imgFile))
                        keptImages.Add(imgFile);
                }
                rows.Add(new ClipRow(it.At, it.Preview, it.Kind.ToString(), it.Text, it.Pinned, it.Lines, imgFile));
            }

            string json = JsonSerializer.Serialize(rows, WriteJsonOpts);
            string tmp = $"{JsonPath}.tmp.{Environment.ProcessId}.{Guid.NewGuid():N}";
            try
            {
                File.WriteAllText(tmp, json);
                SetOwnerOnlyPermissions(tmp, isDir: false);
                File.Move(tmp, JsonPath, overwrite: true);
            }
            finally
            {
                TryDeleteFile(tmp);
            }

            DeleteOrphanImages(keptImages);
            SweepStaleTempFiles(_storeDir);
            SweepStaleTempFiles(ImgDir);

            lock (_gate)
            {
                _savedVersion = snapVer;
                _lastSavedRetention = effRetention;
            }
            return true;
        }
        catch (ObjectDisposedException)
        {
            return false;
        }
        catch
        {
            return false;
        }
        finally
        {
            if (entered)
            {
                try { _saveGate.Release(); } catch (ObjectDisposedException) { }
            }
        }
    }

    public void Load(string retention)
    {
        SetRetention(retention);
        if (SharedClipRetention.RetentionDays(retention) <= 0)
        {
            Save("session");
            return;
        }

        bool entered = false;
        try
        {
            if (_disposed) return;
            entered = _saveGate.Wait(Timeout.Infinite);
            var jsonFi = new FileInfo(JsonPath);
            if (!jsonFi.Exists || (jsonFi.Attributes & FileAttributes.ReparsePoint) != 0)
                return;
            if (jsonFi.Length <= 0 || jsonFi.Length > SharedClipRetention.MaxJsonFileBytes)
                return;

            var rawRows = JsonSerializer.Deserialize<List<ClipRow>>(File.ReadAllText(jsonFi.FullName));
            if (rawRows is null || rawRows.Count == 0) return;

            int maxRows = Math.Max(SharedClipRetention.MaxLoadedRows, _maxCount + _maxPinnedCount);
            var boundedRows = rawRows
                .Take(maxRows)
                .OrderByDescending(r => r.At)
                .ToList();

            var candidates = new List<ClipRow>(_maxPinnedCount + _maxCount);
            int pinnedTaken = 0;
            int unpinnedTaken = 0;
            foreach (var r in boundedRows)
            {
                if (r.Pinned)
                {
                    if (pinnedTaken >= _maxPinnedCount) continue;
                    pinnedTaken++;
                    candidates.Add(r);
                }
                else
                {
                    if (unpinnedTaken >= _maxCount) continue;
                    unpinnedTaken++;
                    candidates.Add(r);
                }
            }

            var loaded = new List<SharedClipItem>(candidates.Count);
            long pinnedBytesUsed = 0;
            long unpinnedBytesUsed = 0;
            foreach (var r in candidates)
            {
                if (!Enum.TryParse<SharedClipKind>(r.Kind, out var kind)) kind = SharedClipKind.Text;
                string safeText = (r.Text?.Length ?? 0) > SharedClipRetention.MaxSingleTextChars
                    ? r.Text![..SharedClipRetention.MaxSingleTextChars]
                    : (r.Text ?? "");
                string safePreview = (r.Preview?.Length ?? 0) > 120
                    ? r.Preview![..120]
                    : (r.Preview ?? "");
                long textBytes = safeText.Length * 2L;

                byte[]? img = null;
                string? safeImgFile = null;
                if (!string.IsNullOrEmpty(r.ImageFile))
                {
                    string fileOnly = Path.GetFileName(r.ImageFile);
                    if (fileOnly == r.ImageFile && fileOnly.EndsWith(".png", StringComparison.OrdinalIgnoreCase))
                    {
                        try
                        {
                            var imgFi = new FileInfo(Path.Combine(ImgDir, fileOnly));
                            if (imgFi.Exists
                                && (imgFi.Attributes & FileAttributes.ReparsePoint) == 0
                                && imgFi.Length > 0
                                && imgFi.Length <= SharedClipRetention.MaxSingleImageBytes)
                            {
                                long nextBytes = (r.Pinned ? pinnedBytesUsed : unpinnedBytesUsed) + textBytes + imgFi.Length;
                                long limit = r.Pinned ? _maxPinnedBytes : _maxBytes;
                                if (nextBytes <= limit)
                                {
                                    img = File.ReadAllBytes(imgFi.FullName);
                                    safeImgFile = fileOnly;
                                }
                            }
                        }
                        catch { }
                    }
                }

                if (kind == SharedClipKind.Image && img is null && string.IsNullOrEmpty(safeText))
                    continue;

                long itemBytes = textBytes + (img?.Length ?? 0);
                if (r.Pinned)
                {
                    if (pinnedBytesUsed + itemBytes > _maxPinnedBytes && pinnedBytesUsed > 0)
                        continue;
                    pinnedBytesUsed += itemBytes;
                }
                else
                {
                    if (unpinnedBytesUsed + itemBytes > _maxBytes && unpinnedBytesUsed > 0)
                        continue;
                    unpinnedBytesUsed += itemBytes;
                }

                loaded.Add(new SharedClipItem(r.At, safePreview, kind, safeText)
                {
                    Pinned = r.Pinned,
                    Lines = r.Lines <= 0 ? 1 : r.Lines,
                    Image = img,
                    ImageFile = safeImgFile,
                });
            }

            lock (_gate)
            {
                var merged = _items
                    .Concat(loaded)
                    .GroupBy(x => (x.At, x.Kind, x.Text))
                    .Select(g => g.First())
                    .OrderByDescending(i => i.At)
                    .ToList();
                _items.Clear();
                _items.AddRange(merged);
                TrimExcessLocked();
                _mutationVersion++;
            }
            ItemsChanged?.Invoke();
        }
        catch { }
        finally
        {
            if (entered)
            {
                try { _saveGate.Release(); } catch (ObjectDisposedException) { }
            }
        }
    }

    private void DeleteOrphanImages(HashSet<string> keep)
    {
        try
        {
            if (!Directory.Exists(ImgDir)) return;
            foreach (string path in Directory.EnumerateFiles(ImgDir, "*.png"))
            {
                if (keep.Contains(Path.GetFileName(path))) continue;
                TryDeleteFile(path);
            }
        }
        catch { }
    }

    private static void SweepStaleTempFiles(string dir)
    {
        try
        {
            if (!Directory.Exists(dir)) return;
            foreach (string tmp in Directory.EnumerateFiles(dir, "*.tmp.*"))
                TryDeleteFile(tmp);
        }
        catch { }
    }

    private static void SetOwnerOnlyPermissions(string path, bool isDir)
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

    private static void TryDeleteDir(string dir)
    {
        try { if (Directory.Exists(dir)) Directory.Delete(dir, true); }
        catch { }
    }

    private static void TryDeleteFile(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); }
        catch { }
    }

    private sealed class ClipRow
    {
        public ClipRow() { }
        public ClipRow(DateTime at, string preview, string kind, string text, bool pinned, int lines, string? imageFile)
        {
            At = at; Preview = preview; Kind = kind; Text = text; Pinned = pinned; Lines = lines; ImageFile = imageFile;
        }
        public DateTime At { get; set; }
        public string Preview { get; set; } = "";
        public string Kind { get; set; } = "Text";
        public string Text { get; set; } = "";
        public bool Pinned { get; set; }
        public int Lines { get; set; } = 1;
        public string? ImageFile { get; set; }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { _saveGate.Dispose(); } catch { }
    }
}
