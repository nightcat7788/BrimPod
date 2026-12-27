using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;

namespace Island.Avalonia;

/// <summary>
/// 剪贴板纯逻辑（分类 / 保留策略 / 淘汰规则），**零 Avalonia 依赖**，可被 Island.Tests 直接链接。
///
/// 【2026-12-08 P2-6】原这些类型与 Avalonia 剪贴板轮询混在 ClipboardHistory.cs 里，
/// 导致测试工程（WPF，无法引用 Avalonia）链接不进来，macOS 端 13k 行纯逻辑零覆盖。
/// 现拆出本文件：生产代码行为不变，只把可测部分与 UI 依赖分离。
/// </summary>
public enum ClipKind { Text, Link, Code, Color, Image }

/// <summary>一条剪贴板记录。Text 存原文（点一下才能粘回去），Preview 是单行截断。</summary>
public sealed record ClipItem(DateTime At, string Preview, ClipKind Kind = ClipKind.Text, string Text = "")
{
    /// <summary>图片数据（截图剪贴时才有）。只保留 PNG 字节，展示用缩略。</summary>
    public byte[]? Image { get; init; }
    /// <summary>常驻标记：右键「标记常驻」后不按保留策略清除（对齐 BrimDeck 的「常用」）。
    /// 与「常用」分类是两回事 —— 那个是按内容类型自动归类的。</summary>
    public bool Pinned { get; init; }
    /// <summary>原始文本的行数。多行时在预览末尾标「+N 行」（对齐 BrimDeck）。</summary>
    public int Lines { get; init; } = 1;
    /// <summary>图片文件名（落盘时用）。内存态为 null。</summary>
    public string? ImageFile { get; init; }
}

/// <summary>
/// 剪贴板内容分类（纯启发式，无网络调用）。规则顺序：链接 → 颜色 → 代码 → 文本。
/// 图片暂不识别（Avalonia 剪贴板 API 取位图需额外处理，这轮先只管文本）。
/// </summary>
public static class ClipClassifier
{
    // 颜色：#RGB / #RRGGBB / #RRGGBBAA / rgb(r,g,b) / rgba(r,g,b,a)
    private static readonly Regex ColorHex = new(@"^#([0-9A-Fa-f]{3}|[0-9A-Fa-f]{6}|[0-9A-Fa-f]{8})$", RegexOptions.Compiled);
    private static readonly Regex ColorRgb = new(@"^rgba?\(\s*\d{1,3}\s*,\s*\d{1,3}\s*,\s*\d{1,3}\s*(,\s*[\d.]+\s*)?\)$", RegexOptions.Compiled);

    // 代码：行首关键字 或 以 ; { } 结尾
    private static readonly Regex CodeKeyword = new(
        @"^\s*(using\s|import\s|from\s+\S+\s+import|package\s|def\s|class\s|function\s|public\s|private\s|protected\s|static\s|const\s|let\s|var\s|fn\s|pub\s|struct\s|enum\s|interface\s|type\s+\w+\s*=|#include|#define|if\s*\(|for\s*\(|while\s*\(|return\s)",
        RegexOptions.Compiled);

    /// <summary>判断文本类型。</summary>
    public static ClipKind Classify(string text)
    {
        string t = text.Trim();
        if (t.Length == 0) return ClipKind.Text;
        if (!t.Contains('\n') && t.Length <= 2048 && IsLink(t)) return ClipKind.Link;
        if (!t.Contains('\n') && (ColorHex.IsMatch(t) || ColorRgb.IsMatch(t))) return ClipKind.Color;
        return LooksLikeCode(t) ? ClipKind.Code : ClipKind.Text;
    }

    /// <summary>单行、无空白、http(s) 且有 host。</summary>
    public static bool IsLink(string text)
        => !text.Any(char.IsWhiteSpace)
        && Uri.TryCreate(text, UriKind.Absolute, out var uri)
        && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps)
        && uri.Host.Length > 0;

    /// <summary>多行：命中行过半才算代码；单行：需带括号或等号（避免把 "return 餐厅" 误判）。</summary>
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

/// <summary>剪贴板保留策略（纯逻辑，无 Avalonia 依赖）。</summary>
public static class ClipRetention
{
    /// <summary>保留策略的可选值。</summary>
    public static readonly string[] RetentionOptions = { "session", "1d", "7d", "30d" };

    /// <summary>保留期 → 天数；session（不落盘）返回 0。</summary>
    public static int RetentionDays(string retention) => retention switch
    {
        "1d" => 1,
        "7d" => 7,
        "30d" => 30,
        _ => 0,
    };

    /// <summary>
    /// 保留策略的显示标签（设置项用）。走 I18n，4 语言实时切换时不再残留简体中文。
    /// 【2026-12-08 审查 P2-4】原实现直接返回中文字面量。
    /// </summary>
    public static string RetentionLabel(string retention) => retention switch
    {
        "1d" => Island.Core.Monitoring.I18n.T("保留 1 天"),
        "7d" => Island.Core.Monitoring.I18n.T("保留 7 天"),
        "30d" => Island.Core.Monitoring.I18n.T("保留 30 天"),
        _ => Island.Core.Monitoring.I18n.T("退出时清除（纯内存）"),
    };

    /// <summary>默认非常驻条数上限（20 条）。</summary>
    public const int DefaultMaxCount = 20;

    /// <summary>默认非常驻内存字节预算上限（32 MB）：防止连续高分屏截图在常驻进程中无限囤积原始 PNG 字节。</summary>
    public const long DefaultMaxTotalBytes = 32L * 1024 * 1024;

    /// <summary>常驻（Pinned）条目独立条数硬上限（50 条）：保留用户置顶条目的同时防止长期无限累积占满内存与磁盘。</summary>
    public const int DefaultMaxPinnedCount = 50;

    /// <summary>常驻（Pinned）条目独立总字节硬上限（64 MB）：防止大量高分辨率截图全部置顶导致启动与常驻内存失控。</summary>
    public const long DefaultMaxPinnedBytes = 64L * 1024 * 1024;

    /// <summary>持久化 JSON 元数据文件硬上限（8 MB）：解析前校验，拒绝反序列化损坏或异常膨胀文件。</summary>
    public const long MaxJsonFileBytes = 8L * 1024 * 1024;

    /// <summary>启动加载最大扫描行数上限（120 行）。</summary>
    public const int MaxLoadedRows = 120;

    /// <summary>单张持久化/采集 PNG 图片硬上限（16 MB）：读取前校验文件长度。</summary>
    public const long MaxSingleImageBytes = 16L * 1024 * 1024;

    /// <summary>单条文本最大字符数硬上限（256K 字符，约 512 KB UTF-16）。</summary>
    public const int MaxSingleTextChars = 256_000;

    /// <summary>
    /// 条数与内存字节上限淘汰：
    ///   1. 常驻（Pinned）条目享有独立硬预算（<paramref name="maxPinnedCount"/> / <paramref name="maxPinnedBytes"/>），
    ///      超出独立预算时从最旧的常驻项开始淘汰（绝不删 index 0 最新项）；
    ///   2. 非常驻条目按 <paramref name="maxCount"/> 与 <paramref name="maxBytes"/> 滑动淘汰，不挤占常驻预算。
    /// </summary>
    /// <param name="items">待裁剪列表（就地修改，需调用方自行加锁）。</param>
    /// <param name="maxCount">非 Pinned 项的条数上限。</param>
    /// <param name="maxBytes">非 Pinned 项参考内存字节预算（0 或负数表示不限字节）。</param>
    /// <param name="maxPinnedCount">Pinned 项独立条数硬上限（0 或负数表示不限）。</param>
    /// <param name="maxPinnedBytes">Pinned 项独立总字节硬上限（0 或负数表示不限）。</param>
    public static void TrimExcess(
        List<ClipItem> items,
        int maxCount,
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

        // 1) 常驻项独立硬上限（仅当超出独立预算时从最旧的常驻项起淘汰，保护 index 0）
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

        // 2) 非常驻项滑动窗口淘汰（当常驻条目已满或接近上限时，仍为非常驻新复制保留滑动缓冲窗口，且绝不误删 index 0）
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

    public static long ItemBytes(ClipItem it)
        => (it.Text?.Length ?? 0) * 2L + (it.Image?.Length ?? 0);

    /// <summary>按保留期清理过期条目（常驻项跳过）。返回被清掉的条数。</summary>
    public static int ApplyRetention(List<ClipItem> items, string retention, DateTime now)
    {
        int days = RetentionDays(retention);
        if (days <= 0) return 0;
        var cut = now.AddDays(-days);
        return items.RemoveAll(it => !it.Pinned && it.At < cut);
    }
}

/// <summary>
/// 线程安全剪贴板历史内存与持久化引擎（零 Avalonia 依赖，支持测试目录隔离、保存级互斥与硬上限校验）。
/// </summary>
public sealed class ClipHistoryStore : IDisposable
{
    private static readonly JsonSerializerOptions WriteJsonOpts = new() { WriteIndented = false };

    private readonly string _storeDir;
    private readonly List<ClipItem> _items = new();
    private readonly object _gate = new();
    private readonly SemaphoreSlim _saveGate = new(1, 1);
    private long _mutationVersion;
    private long _savedVersion;
    private string _retention = "session";
    private string _lastSavedRetention = "";
    private bool _disposed;

    public ClipHistoryStore(string? storeDirOverride = null)
    {
        _storeDir = !string.IsNullOrWhiteSpace(storeDirOverride)
            ? storeDirOverride
            : DefaultStoreDir;
    }

    public static string DefaultStoreDir => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MyIsland", "clipboard");

    public string StoreDir => _storeDir;
    private string JsonPath => Path.Combine(_storeDir, "clips.json");
    private string ImgDir => Path.Combine(_storeDir, "images");

    public event Action? ItemsChanged;

    public IReadOnlyList<ClipItem> Items
    {
        get { lock (_gate) return _items.ToList(); }
    }

    public string Retention
    {
        get { lock (_gate) return _retention; }
    }

    public void SetRetention(string? retention)
    {
        string norm = ClipRetention.RetentionDays(retention ?? "") > 0 ? retention! : "session";
        lock (_gate) _retention = norm;
    }

    private void TrimExcessLocked()
        => ClipRetention.TrimExcess(_items, ClipRetention.DefaultMaxCount);

    public bool InsertCapturedImage(byte[] png, DateTime? at = null)
    {
        if (png is not { Length: > 0 } || png.Length > ClipRetention.MaxSingleImageBytes)
            return false;
        DateTime ts = at ?? DateTime.Now;
        lock (_gate)
        {
            _items.Insert(0, new ClipItem(ts, $"图片 {png.Length / 1024} KB", ClipKind.Image, "") { Image = png });
            TrimExcessLocked();
            _mutationVersion++;
        }
        ItemsChanged?.Invoke();
        return true;
    }

    public bool InsertCapturedText(string rawText, DateTime? at = null)
    {
        if (string.IsNullOrWhiteSpace(rawText)) return false;
        string text = rawText.Length > ClipRetention.MaxSingleTextChars
            ? rawText[..ClipRetention.MaxSingleTextChars]
            : rawText;
        var kind = ClipClassifier.Classify(text);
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
            _items.Insert(0, new ClipItem(ts, firstLine, kind, text) { Lines = lines });
            TrimExcessLocked();
            _mutationVersion++;
        }
        ItemsChanged?.Invoke();
        return true;
    }

    public void Add(ClipItem item)
    {
        if (item.Image is { Length: > 0 } img && img.Length > ClipRetention.MaxSingleImageBytes)
            return;
        string safeText = (item.Text?.Length ?? 0) > ClipRetention.MaxSingleTextChars
            ? item.Text![..ClipRetention.MaxSingleTextChars]
            : (item.Text ?? "");
        string safePreview = (item.Preview?.Length ?? 0) > 120
            ? item.Preview![..120]
            : (item.Preview ?? "");
        var clean = item with { Text = safeText, Preview = safePreview };
        lock (_gate)
        {
            int i = _items.FindIndex(it => it.At < clean.At);
            if (i < 0) i = _items.Count;
            _items.Insert(i, clean);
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
                _retention = ClipRetention.RetentionDays(retention) > 0 ? retention : "session";
            removed = ClipRetention.ApplyRetention(_items, _retention, DateTime.Now);
            if (removed > 0) _mutationVersion++;
        }
        if (removed > 0) ItemsChanged?.Invoke();
        return removed;
    }

    public void Save(string? retention = null)
        => SaveCore(retention, Timeout.Infinite);

    /// <summary>退出前同步等待在途后台保存完成并落盘最终快照。</summary>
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

            List<ClipItem> snap;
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

            if (ClipRetention.RetentionDays(effRetention) <= 0)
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
                if (it.Image is { Length: > 0 } png && png.Length <= ClipRetention.MaxSingleImageBytes)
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
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[clipboard] save: {ex.Message}");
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
        if (ClipRetention.RetentionDays(retention) <= 0)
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
            if (jsonFi.Length <= 0 || jsonFi.Length > ClipRetention.MaxJsonFileBytes)
            {
                Console.Error.WriteLine($"[clipboard] load skipped: clips.json size {jsonFi.Length} exceeds limit {ClipRetention.MaxJsonFileBytes}");
                return;
            }

            var rawRows = JsonSerializer.Deserialize<List<ClipRow>>(File.ReadAllText(jsonFi.FullName));
            if (rawRows is null || rawRows.Count == 0) return;

            // 先限制总扫描行数并按常驻/非常驻独立条数预算挑出最新候选，绝不一次性把超限行或全目录图片读入内存
            var boundedRows = rawRows
                .Take(ClipRetention.MaxLoadedRows)
                .OrderByDescending(r => r.At)
                .ToList();

            var candidates = new List<ClipRow>(ClipRetention.DefaultMaxPinnedCount + ClipRetention.DefaultMaxCount);
            int pinnedTaken = 0;
            int unpinnedTaken = 0;
            foreach (var r in boundedRows)
            {
                if (r.Pinned)
                {
                    if (pinnedTaken >= ClipRetention.DefaultMaxPinnedCount) continue;
                    pinnedTaken++;
                    candidates.Add(r);
                }
                else
                {
                    if (unpinnedTaken >= ClipRetention.DefaultMaxCount) continue;
                    unpinnedTaken++;
                    candidates.Add(r);
                }
            }

            var loaded = new List<ClipItem>(candidates.Count);
            long pinnedBytesUsed = 0;
            long unpinnedBytesUsed = 0;
            foreach (var r in candidates)
            {
                if (!Enum.TryParse<ClipKind>(r.Kind, out var kind)) kind = ClipKind.Text;
                string safeText = (r.Text?.Length ?? 0) > ClipRetention.MaxSingleTextChars
                    ? r.Text![..ClipRetention.MaxSingleTextChars]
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
                                && imgFi.Length <= ClipRetention.MaxSingleImageBytes)
                            {
                                long nextBytes = (r.Pinned ? pinnedBytesUsed : unpinnedBytesUsed) + textBytes + imgFi.Length;
                                long limit = r.Pinned ? ClipRetention.DefaultMaxPinnedBytes : ClipRetention.DefaultMaxTotalBytes;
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

                // 图片型条目若因单图超限/损坏/超总预算未能加载图像字节且无文本，直接跳过不留空壳
                if (kind == ClipKind.Image && img is null && string.IsNullOrEmpty(safeText))
                    continue;

                long itemBytes = textBytes + (img?.Length ?? 0);
                if (r.Pinned)
                {
                    if (pinnedBytesUsed + itemBytes > ClipRetention.DefaultMaxPinnedBytes && pinnedBytesUsed > 0)
                        continue;
                    pinnedBytesUsed += itemBytes;
                }
                else
                {
                    if (unpinnedBytesUsed + itemBytes > ClipRetention.DefaultMaxTotalBytes && unpinnedBytesUsed > 0)
                        continue;
                    unpinnedBytesUsed += itemBytes;
                }

                loaded.Add(new ClipItem(r.At, safePreview, kind, safeText)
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
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[clipboard] load: {ex.Message}");
        }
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
                try { File.Delete(path); }
                catch (Exception ex) { Console.Error.WriteLine($"[clipboard] orphan image: {ex.Message}"); }
            }
        }
        catch (Exception ex) { Console.Error.WriteLine($"[clipboard] orphan scan: {ex.Message}"); }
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
