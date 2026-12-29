using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;

namespace Island.Core.Monitoring;

/// <summary>
/// 平台加密凭据存储接口（Windows=DPAPI，macOS=Keychain），绝不把密钥明文写入 settings.json。
/// </summary>
public interface ISecretStore
{
    string? Get(string key);
    void Set(string key, string value);
    void Delete(string key);
    bool Has(string key);
}

/// <summary>
/// AI 额度与本地 Token 统计引擎（Windows WPF / macOS Avalonia 共用）：
/// - 按需省电：零后台定时器，仅当宿主调用 SetActive(true)（展开额度页或收起态显示 ai 胶囊）
///   且超过 3 分钟冷却时才拉取；离开视图后 0 网络、0 磁盘、0 CPU。
/// - 429 严格退避：不因手动刷新绕过。
/// - 多列去重：同一配额来源或统计应用只拉取/扫描一次。
/// - 失败降级：保留上次成功快照与时间戳，不清空界面。
/// </summary>
public sealed class AiQuotaEngine : IDisposable
{
    public static readonly TimeSpan MinRefreshCooldown = TimeSpan.FromMinutes(3);
    internal static string CoreVersionString
    {
        get
        {
            var v = typeof(AiQuotaEngine).Assembly.GetName().Version;
            return v is null ? "1.5.1" : $"{v.Major}.{v.Minor}.{Math.Max(0, v.Build)}";
        }
    }
    private static readonly TimeSpan AntigravityCliCooldown = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan PricingSyncInterval = TimeSpan.FromHours(24);
    private static readonly TimeSpan HttpTimeout = TimeSpan.FromSeconds(12);

    private readonly ISecretStore _secrets;
    private readonly IReadOnlySqliteRunner? _sqlite;
    private HttpClient? _http;
    private readonly bool _ownsHttp;
    private HttpClient? _directHttp;
    private readonly bool _ownsDirectHttp;
    private readonly string _cacheDir;
    private int _pricingCacheLoaded;
    private readonly SessionFileCache _fileCache = new();
    private readonly RateLimitBackoff _backoff = new();
    private readonly object _gate = new();
    private int _warningUsedPercent = 70;
    private int _criticalUsedPercent = 90;

    private List<QuotaColumnConfig> _columns = new();
    private readonly Dictionary<string, QuotaColumnSnapshot> _snapshots = new(StringComparer.Ordinal);
    private readonly Dictionary<string, QuotaFetchResult> _lastGoodQuota = new(StringComparer.Ordinal);
    private readonly Dictionary<string, TokenUsageSummary> _lastStats = new(StringComparer.OrdinalIgnoreCase);

    private bool _active;
    private int _refreshing;
    private long _configGeneration;
    private int _pendingManualRefresh;
    private volatile bool _disposed;
    private DateTimeOffset _lastRefreshUtc = DateTimeOffset.MinValue;
    private DateTimeOffset _lastAgyCliUtc = DateTimeOffset.MinValue;
    private int _pricingSyncing;

    public ModelPricingCatalog Pricing { get; } = new();

    public event Action<IReadOnlyList<QuotaColumnSnapshot>>? Updated;

    public int WarningUsedPercent { get { lock (_gate) return _warningUsedPercent; } }
    public int CriticalUsedPercent { get { lock (_gate) return _criticalUsedPercent; } }

    public void SetSeverityThresholds(int warningUsedPercent, int criticalUsedPercent)
    {
        int warn = Math.Clamp(warningUsedPercent, 30, 95);
        int minCrit = Math.Min(99, Math.Max(50, warn + 5));
        int crit = Math.Clamp(criticalUsedPercent, minCrit, 99);
        lock (_gate)
        {
            _warningUsedPercent = warn;
            _criticalUsedPercent = crit;
        }
    }

    public AiQuotaEngine(
        ISecretStore secrets,
        IReadOnlySqliteRunner? sqlite = null,
        string? cacheDir = null,
        HttpClient? httpClient = null,
        HttpClient? directHttpClient = null)
    {
        _secrets = secrets;
        _sqlite = sqlite;
        _cacheDir = cacheDir ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MyIsland");
        if (httpClient is not null)
        {
            _http = httpClient;
            _ownsHttp = false;
        }
        else
        {
            _ownsHttp = true;
        }
        if (directHttpClient is not null)
        {
            _directHttp = directHttpClient;
            _ownsDirectHttp = false;
        }
        else
        {
            _ownsDirectHttp = true;
        }
    }

    private HttpClient GetDirectHttpClient()
    {
        var existing = Volatile.Read(ref _directHttp);
        if (existing is not null) return existing;
        var handler = new SocketsHttpHandler
        {
            UseProxy = false,
            AllowAutoRedirect = false,
            PooledConnectionLifetime = TimeSpan.FromMinutes(10),
        };
        var created = new HttpClient(handler)
        {
            Timeout = HttpTimeout,
            MaxResponseContentBufferSize = 8 * 1024 * 1024,
        };
        created.DefaultRequestHeaders.UserAgent.ParseAdd($"BrimPod/{CoreVersionString}");
        var prev = Interlocked.CompareExchange(ref _directHttp, created, null);
        if (prev is not null)
        {
            created.Dispose();
            return prev;
        }
        return created;
    }

    private HttpClient GetHttpClient()
    {
        var existing = Volatile.Read(ref _http);
        if (existing is not null) return existing;
        var handler = new SocketsHttpHandler
        {
            // 禁止自动跟随 301/302/307 跳转：防止服务端重定向绕过 IsAllowedUrl 的 HTTPS 检查，或将手动附加的 Cookie/自定义头带到第三方站点
            AllowAutoRedirect = false,
            PooledConnectionLifetime = TimeSpan.FromMinutes(10),
        };
        var created = new HttpClient(handler)
        {
            Timeout = HttpTimeout,
            MaxResponseContentBufferSize = 8 * 1024 * 1024,
        };
        created.DefaultRequestHeaders.UserAgent.ParseAdd($"BrimPod/{CoreVersionString}");
        var prev = Interlocked.CompareExchange(ref _http, created, null);
        if (prev is not null)
        {
            created.Dispose();
            return prev;
        }
        return created;
    }

    private void EnsurePricingCacheLoaded()
    {
        if (Interlocked.Exchange(ref _pricingCacheLoaded, 1) != 0) return;
        string pricesPath = Path.Combine(_cacheDir, "model-prices.json");
        Pricing.TryLoadCacheFile(pricesPath, out _);
    }

    public IReadOnlyList<QuotaColumnSnapshot> GetSnapshots()
    {
        lock (_gate)
        {
            var list = new List<QuotaColumnSnapshot>(_columns.Count);
            foreach (var col in _columns)
            {
                if (!col.Enabled) continue;
                if (_snapshots.TryGetValue(col.Id, out var snap))
                    list.Add(snap);
                else
                    list.Add(MakeEmptySnapshot(col, isLoading: _refreshing != 0));
            }
            return list;
        }
    }

    public void Configure(IReadOnlyList<QuotaColumnConfig> columns, string? customPricesJson = null)
    {
        if (customPricesJson is not null)
            Pricing.LoadCustomPricesJson(customPricesJson);

        lock (_gate)
        {
            _configGeneration++;
            _columns = columns.Select(c => c.Clone()).ToList();
            var validIds = new HashSet<string>(_columns.Select(c => c.Id), StringComparer.Ordinal);
            foreach (string staleId in _snapshots.Keys.Where(k => !validIds.Contains(k)).ToArray())
                _snapshots.Remove(staleId);
            foreach (var col in _columns)
            {
                if (_snapshots.TryGetValue(col.Id, out var prev))
                    _snapshots[col.Id] = prev with { Config = col.Clone() };
                else
                    _snapshots[col.Id] = MakeEmptySnapshot(col, isLoading: false);
            }
        }
        EmitUpdated();
    }

    /// <summary>删除列的同时清除该列对应的本地加密凭据（若已无其他列引用同一 QuotaSource，则一并清除浏览器 Token）。</summary>
    public void DeleteColumnSecrets(string columnId, string? quotaSource = null)
    {
        if (string.IsNullOrWhiteSpace(columnId)) return;
        string? effectiveSource = quotaSource;
        bool deleteSourceBrowserToken = false;
        lock (_gate)
        {
            if (string.IsNullOrWhiteSpace(effectiveSource))
            {
                var existing = _columns.FirstOrDefault(c => string.Equals(c.Id, columnId, StringComparison.Ordinal));
                effectiveSource = existing?.QuotaSource;
            }
            if (!string.IsNullOrWhiteSpace(effectiveSource)
                && !string.Equals(effectiveSource, AiToolCatalog.None, StringComparison.OrdinalIgnoreCase))
            {
                bool referencedElsewhere = _columns.Any(c =>
                    !string.Equals(c.Id, columnId, StringComparison.Ordinal)
                    && string.Equals(c.QuotaSource, effectiveSource, StringComparison.OrdinalIgnoreCase));
                deleteSourceBrowserToken = !referencedElsewhere;
            }
        }

        _secrets.Delete(ApiKeySecretKey(columnId));
        _secrets.Delete(BrowserTokenSecretKey(columnId));
        if (deleteSourceBrowserToken && !string.IsNullOrWhiteSpace(effectiveSource))
            _secrets.Delete(BrowserTokenSecretKey(effectiveSource));
    }

    public static string ApiKeySecretKey(string columnId) => $"ai.apikey.{columnId}";
    public static string BrowserTokenSecretKey(string sourceOrColumnId) => $"ai.browser.{sourceOrColumnId}";

    /// <summary>
    /// 按需省电入口：仅当用户正在看收起态 ai 胶囊或展开态「额度」页时传 true。
    /// 离开后传 false，引擎零后台活动；再次进入时若超过 3 分钟冷却自动触发一次异步刷新。
    /// </summary>
    public void SetActive(bool visible)
    {
        bool trigger = false;
        lock (_gate)
        {
            _active = visible;
            if (visible && (DateTimeOffset.UtcNow - _lastRefreshUtc) >= MinRefreshCooldown)
                trigger = true;
        }
        if (trigger)
            _ = Task.Run(() => RefreshAsync(manual: false));
    }

    public bool IsActive { get { lock (_gate) return _active; } }

    /// <summary>手动或按需触发一次刷新。manual=true 时跳过 3 分钟总冷却，但仍严格遵守 429 退避。</summary>
    public Task RefreshAsync(bool manual = true, CancellationToken ct = default)
        => Task.Run(() => RefreshCoreAsync(manual, ct), ct);

    private async Task RefreshCoreAsync(bool manual, CancellationToken ct)
    {
        if (_disposed) return;
        if (Interlocked.CompareExchange(ref _refreshing, 1, 0) != 0)
        {
            if (manual) Interlocked.Exchange(ref _pendingManualRefresh, 1);
            return;
        }

        try
        {
            List<QuotaColumnConfig> cols;
            long startGen;
            lock (_gate)
            {
                startGen = _configGeneration;
                cols = _columns.Where(c => c.Enabled).Select(c => c.Clone()).ToList();
            }
            if (cols.Count == 0) return;

            var nowUtc = DateTimeOffset.UtcNow;
            if (!manual && (nowUtc - _lastRefreshUtc) < MinRefreshCooldown)
                return;

            // 按需首次加载本地 950KB 单价缓存（避免未查看 AI 额度时在冷启动期无条件抢占 CPU 与 GC），再懒同步每日价格表
            EnsurePricingCacheLoaded();
            MaybeSyncPricingCatalogInBackground(nowUtc);

            // 标记加载态
            lock (_gate)
            {
                var enabledIds = new HashSet<string>(_columns.Where(c => c.Enabled).Select(c => c.Id), StringComparer.Ordinal);
                foreach (var c in cols)
                {
                    if (!enabledIds.Contains(c.Id)) continue;
                    if (_snapshots.TryGetValue(c.Id, out var prev))
                        _snapshots[c.Id] = prev with { IsLoading = true };
                    else
                        _snapshots[c.Id] = MakeEmptySnapshot(c, isLoading: true);
                }
            }
            EmitUpdated();

            // 1. 去重并发扫描各唯一 StatsApp 的本地会话记录
            var uniqueApps = cols
                .Select(c => c.StatsApp)
                .Where(a => !string.IsNullOrWhiteSpace(a) && a != AiToolCatalog.None)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();

            var statsTasks = uniqueApps.ToDictionary(
                app => app,
                app => Task.Run(() => ReadLocalStatsSafe(app), ct),
                StringComparer.OrdinalIgnoreCase);

            // 2. 去重并发拉取各唯一 QuotaSource 的额度（显式 Task.Run 并发，避免同步文件/SQLite/进程枚举串行卡住）
            var quotaGroups = cols
                .Where(c => !string.IsNullOrWhiteSpace(c.QuotaSource) && c.QuotaSource != AiToolCatalog.None)
                .GroupBy(QuotaDeduplicator.QuotaFetchKey, StringComparer.OrdinalIgnoreCase)
                .ToArray();

            var quotaTasks = quotaGroups.ToDictionary(
                g => g.Key,
                g => Task.Run(() => FetchQuotaWithBackoffAsync(g.First(), g.Key, ct), ct),
                StringComparer.OrdinalIgnoreCase);

            // 【2026-12-08 审查 P2-3】原实现直接 await WhenAll：任一 task 被取消/抛异常时
            // 会跳过下方的快照汇总，直接进 finally 只重置 _refreshing —— 所有列的 IsLoading
            // 永远停在 true，界面永久显示「刷新中」。这里改成 try/catch 兜住异常后仍进汇总，
            // 未完成的列按「读取失败」落库（保留上次成功数据）。
            try
            {
                await Task.WhenAll(statsTasks.Values.Cast<Task>().Concat(quotaTasks.Values)).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[quota] refresh interrupted: {ex.GetType().Name}: {ex.Message}");
            }

            var doneUtc = DateTimeOffset.UtcNow;
            lock (_gate)
            {
                _lastRefreshUtc = doneUtc;
                foreach (var (app, t) in statsTasks)
                    if (t.IsCompletedSuccessfully) _lastStats[app] = t.Result;

                bool configChanged = _configGeneration != startGen;
                var currentById = new Dictionary<string, QuotaColumnConfig>(_columns.Count, StringComparer.Ordinal);
                foreach (var cur in _columns)
                    currentById[cur.Id] = cur;

                foreach (var col in cols)
                {
                    // 刷新期间被删除或禁用的列直接跳过，绝不复活旧快照
                    if (!currentById.TryGetValue(col.Id, out var currentCol) || !currentCol.Enabled)
                        continue;

                    // 刷新期间同一列的 QuotaSource 或 StatsApp 已切换：丢弃旧来源在途结果，仅清除加载态
                    if (configChanged
                        && (!string.Equals(currentCol.QuotaSource, col.QuotaSource, StringComparison.OrdinalIgnoreCase)
                            || !string.Equals(currentCol.StatsApp, col.StatsApp, StringComparison.OrdinalIgnoreCase)))
                    {
                        if (_snapshots.TryGetValue(col.Id, out var existingSnap) && existingSnap.IsLoading)
                            _snapshots[col.Id] = existingSnap with { Config = currentCol.Clone(), IsLoading = false };
                        continue;
                    }

                    var effectiveCol = currentCol.Clone();
                    var stats = (!string.IsNullOrWhiteSpace(effectiveCol.StatsApp) && _lastStats.TryGetValue(effectiveCol.StatsApp, out var st))
                        ? st
                        : TokenUsageSummary.Empty;

                    if (string.IsNullOrWhiteSpace(effectiveCol.QuotaSource) || effectiveCol.QuotaSource == AiToolCatalog.None)
                    {
                        _snapshots[col.Id] = new QuotaColumnSnapshot(
                            effectiveCol, "", "仅统计本地用量", Array.Empty<QuotaWindow>(), stats,
                            doneUtc, false, stats.HasAnyRecord ? "已统计" : "暂无本地记录",
                            null, null, false, false);
                        continue;
                    }

                    string qKey = QuotaDeduplicator.QuotaFetchKey(col);
                    var res = quotaTasks.TryGetValue(qKey, out var qt) && qt.IsCompletedSuccessfully
                        ? qt.Result
                        : new QuotaFetchResult(false, "", "", Array.Empty<QuotaWindow>(), "读取失败", "请求异常");

                    if (res.Success)
                    {
                        _lastGoodQuota[qKey] = res;
                        _snapshots[col.Id] = new QuotaColumnSnapshot(
                            effectiveCol, res.PlanName, res.SourceSubtitle, res.Windows, stats,
                            res.SourceTimestampUtc ?? doneUtc, false, res.StatusText,
                            null, null, false, false);
                    }
                    else
                    {
                        var blockedUntil = _backoff.GetBlockedUntil(qKey, doneUtc);
                        if (_lastGoodQuota.TryGetValue(qKey, out var cached) && cached.Windows.Count > 0)
                        {
                            // 失败降级：保留上次成功数据并标明过期时间与失败原因
                            _snapshots[col.Id] = new QuotaColumnSnapshot(
                                effectiveCol, cached.PlanName, cached.SourceSubtitle, cached.Windows, stats,
                                cached.SourceTimestampUtc ?? doneUtc, true,
                                res.StatusText, res.ErrorMessage, blockedUntil, res.RequiresAuth, false);
                        }
                        else
                        {
                            _snapshots[col.Id] = new QuotaColumnSnapshot(
                                effectiveCol, res.PlanName, res.SourceSubtitle, res.Windows, stats,
                                doneUtc, false, res.StatusText, res.ErrorMessage, blockedUntil, res.RequiresAuth, false);
                        }
                    }
                }
            }

            EmitUpdated();
        }
        finally
        {
            Interlocked.Exchange(ref _refreshing, 0);
            if (!_disposed && Interlocked.Exchange(ref _pendingManualRefresh, 0) != 0)
                _ = Task.Run(() => RefreshCoreAsync(manual: true, CancellationToken.None));
        }
    }

    /// <summary>设置页「测试连接」按钮：立即执行单列探测并返回可读摘要与耗时。</summary>
    public async Task<(bool Ok, string Message, long ElapsedMs)> TestColumnAsync(QuotaColumnConfig col, CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        try
        {
            string qKey = QuotaDeduplicator.QuotaFetchKey(col);
            var res = col.QuotaSource == AiToolCatalog.None
                ? new QuotaFetchResult(true, "", "", Array.Empty<QuotaWindow>(), "仅本地统计")
                : await FetchQuotaWithBackoffAsync(col, qKey, ct).ConfigureAwait(false);
            var stats = col.StatsApp == AiToolCatalog.None
                ? TokenUsageSummary.Empty
                : ReadLocalStatsSafe(col.StatsApp);
            sw.Stop();

            string statsPart = stats.HasAnyRecord
                ? $"；本地今日 {QuotaFormat.FormatTokens(stats.TodayTotalTokens)} / 7日 {QuotaFormat.FormatTokens(stats.WeekTotalTokens)}"
                : "";
            if (res.Success)
            {
                string winPart = res.Windows.Count > 0
                    ? string.Join("，", res.Windows.Take(3).Select(w => $"{w.Title}:{w.ValueText}"))
                    : res.StatusText;
                return (true, $"✓ {winPart}{statsPart}（{sw.ElapsedMilliseconds}ms）", sw.ElapsedMilliseconds);
            }
            return (false, $"× {res.ErrorMessage ?? res.StatusText}{statsPart}（{sw.ElapsedMilliseconds}ms）", sw.ElapsedMilliseconds);
        }
        catch (Exception ex)
        {
            sw.Stop();
            return (false, $"× 异常：{ex.Message}", sw.ElapsedMilliseconds);
        }
    }

    /// <summary>首次运行自动探测本机已安装/已登录的 AI 工具，生成默认列。</summary>
    public static List<QuotaColumnConfig> DetectDefaultColumns()
    {
        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        var detected = new List<QuotaColumnConfig>();

        void Add(string source, string stats, double? target = null)
        {
            detected.Add(new QuotaColumnConfig
            {
                Id = $"auto_{source}",
                QuotaSource = source,
                StatsApp = stats,
                TargetAmount = target,
                Enabled = true,
            });
        }

        if (Directory.Exists(Path.Combine(home, ".claude")))
            Add(AiToolCatalog.Claude, AiToolCatalog.Claude);
        if (Directory.Exists(Path.Combine(home, ".codex")))
            Add(AiToolCatalog.Codex, AiToolCatalog.Codex);
        if (Directory.Exists(Path.Combine(home, ".kimi"))
            || Directory.Exists(Path.Combine(home, ".kimi-work"))
            || Directory.Exists(Path.Combine(appData, "kimi-desktop"))
            || Directory.Exists(Path.Combine(home, "Library", "Application Support", "kimi-desktop")))
            Add(AiToolCatalog.Kimi, AiToolCatalog.Kimi);
        if (File.Exists(ResolveOpenCodeDbPath(home)))
            Add(AiToolCatalog.OpenCode, AiToolCatalog.OpenCode);
        if (Directory.Exists(Path.Combine(home, ".gemini", "antigravity")))
            Add(AiToolCatalog.Antigravity, AiToolCatalog.Antigravity);
        if (Directory.Exists(Path.Combine(home, ".qoder-cn")))
            Add(AiToolCatalog.QoderCn, AiToolCatalog.QoderCn);
        else if (Directory.Exists(Path.Combine(home, ".qoder")))
            Add(AiToolCatalog.Qoder, AiToolCatalog.Qoder);
        if (Directory.Exists(Path.Combine(home, ".workbuddy")))
            Add(AiToolCatalog.WorkBuddy, AiToolCatalog.WorkBuddy);
        if (Directory.Exists(Path.Combine(home, ".workbuddy-ai")))
            Add(AiToolCatalog.WorkBuddyAi, AiToolCatalog.WorkBuddyAi);
        if (Directory.Exists(Path.Combine(home, ".minimax")))
            Add(AiToolCatalog.MiniMax, AiToolCatalog.MiniMax);
        if (Directory.Exists(Path.Combine(home, ".zcode")))
            Add(AiToolCatalog.ZCode, AiToolCatalog.ZCode);

        if (detected.Count == 0)
        {
            Add(AiToolCatalog.Claude, AiToolCatalog.Claude);
            Add(AiToolCatalog.Codex, AiToolCatalog.Codex);
            Add(AiToolCatalog.OpenCode, AiToolCatalog.OpenCode);
            Add(AiToolCatalog.Kimi, AiToolCatalog.Kimi);
        }

        return detected;
    }

    // ==================== 429 退避包装 ====================

    private async Task<QuotaFetchResult> FetchQuotaWithBackoffAsync(QuotaColumnConfig col, string key, CancellationToken ct)
    {
        var nowUtc = DateTimeOffset.UtcNow;
        if (_backoff.GetBlockedUntil(key, nowUtc) is { } blockedUntil)
        {
            string localTime = blockedUntil.ToLocalTime().ToString("HH:mm");
            return new QuotaFetchResult(false, "", "", Array.Empty<QuotaWindow>(),
                $"限流暂停至 {localTime}", $"接口返回 429 限流，将于 {localTime} 后恢复请求", IsRateLimited: true);
        }

        try
        {
            var result = await FetchQuotaCoreAsync(col, ct).ConfigureAwait(false);
            if (result.IsRateLimited)
            {
                var until = _backoff.RecordRateLimit(key, DateTimeOffset.UtcNow, result.RetryAfter);
                string localTime = until.ToLocalTime().ToString("HH:mm");
                return result with
                {
                    StatusText = $"限流暂停至 {localTime}",
                    ErrorMessage = $"接口 429 限流，暂停至 {localTime}（退避期内不重复请求）",
                };
            }
            if (result.Success) _backoff.RecordSuccess(key);
            return result;
        }
        catch (OperationCanceledException)
        {
            return new QuotaFetchResult(false, "", "", Array.Empty<QuotaWindow>(), "已取消", "请求超时或被取消");
        }
        catch (Exception ex)
        {
            return new QuotaFetchResult(false, "", "", Array.Empty<QuotaWindow>(), "读取失败", ex.Message);
        }
    }

    private Task<QuotaFetchResult> FetchQuotaCoreAsync(QuotaColumnConfig col, CancellationToken ct)
    {
        return col.QuotaSource switch
        {
            AiToolCatalog.Claude => FetchClaudeQuotaAsync(col, ct),
            AiToolCatalog.Codex => FetchCodexQuotaAsync(col, ct),
            AiToolCatalog.Kimi => FetchKimiQuotaAsync(col, isApiKeyOnly: false, ct),
            AiToolCatalog.KimiApi => FetchKimiQuotaAsync(col, isApiKeyOnly: true, ct),
            AiToolCatalog.KimiPlatform => FetchKimiPlatformBalanceAsync(col, ct),
            AiToolCatalog.OpenCode => FetchOpenCodeQuotaAsync(col, isApiKeyOnly: false, ct),
            AiToolCatalog.OpenCodeGo => FetchOpenCodeQuotaAsync(col, isApiKeyOnly: true, ct),
            AiToolCatalog.Antigravity => FetchAntigravityQuotaAsync(col, ct),
            AiToolCatalog.Qoder => FetchQoderQuotaAsync(col, isCn: false, ct),
            AiToolCatalog.QoderCn => FetchQoderQuotaAsync(col, isCn: true, ct),
            AiToolCatalog.WorkBuddy => FetchWorkBuddyQuotaAsync(col, isAi: false, ct),
            AiToolCatalog.WorkBuddyAi => FetchWorkBuddyQuotaAsync(col, isAi: true, ct),
            AiToolCatalog.MiniMax => FetchMiniMaxQuotaAsync(col, ct),
            AiToolCatalog.ZCode => FetchZCodeQuotaAsync(col, ct),
            AiToolCatalog.TraeCn => FetchTraeQuotaAsync(col, isCn: true, ct),
            AiToolCatalog.Trae => FetchTraeQuotaAsync(col, isCn: false, ct),
            AiToolCatalog.Kiro => FetchKiroQuotaAsync(col, ct),
            AiToolCatalog.Glm => FetchGlmQuotaAsync(col, ct),
            AiToolCatalog.MiMo => FetchMiMoQuotaAsync(col, ct),
            _ => Task.FromResult(new QuotaFetchResult(true, "", "", Array.Empty<QuotaWindow>(), "未配置配额来源")),
        };
    }

    // ==================== 9 大工具配额适配器 ====================

    private async Task<QuotaFetchResult> FetchClaudeQuotaAsync(QuotaColumnConfig col, CancellationToken ct)
    {
        if (!col.OnlineEnabled)
            return new QuotaFetchResult(true, "本地模式", "未联网", Array.Empty<QuotaWindow>(), "已关闭联网读取");

        string? token = _secrets.Get(ApiKeySecretKey(col.Id));
        if (string.IsNullOrWhiteSpace(token))
            token = TryReadClaudeLocalOAuthToken();
        if (string.IsNullOrWhiteSpace(token))
            return new QuotaFetchResult(false, "", "Claude Code", Array.Empty<QuotaWindow>(),
                "未登录", "未检测到 ~/.claude 登录凭据，请登录 Claude Code 或在设置填写凭据", RequiresAuth: true);

        using var req = new HttpRequestMessage(HttpMethod.Get, "https://api.anthropic.com/api/oauth/usage");
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        req.Headers.TryAddWithoutValidation("anthropic-beta", "oauth-2025-04-20");

        var (status, body, retryAfter) = await SendCheckedAsync(req, ct).ConfigureAwait(false);
        if (status == HttpStatusCode.TooManyRequests)
            return new QuotaFetchResult(false, "", "Claude Code", Array.Empty<QuotaWindow>(), "请求频繁", "HTTP 429", true, retryAfter);
        if (status is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            return new QuotaFetchResult(false, "", "Claude Code", Array.Empty<QuotaWindow>(), "登录已失效", "凭据已过期，请重新登录 Claude Code", RequiresAuth: true);
        if (status != HttpStatusCode.OK)
            return new QuotaFetchResult(false, "", "Claude Code", Array.Empty<QuotaWindow>(), $"HTTP {(int)status}", $"接口返回 HTTP {(int)status}");

        var windows = new List<QuotaWindow>();
        using var doc = JsonDocument.Parse(body);
        var root = doc.RootElement;
        TryAddClaudeWindow(windows, root, "five_hour", "5h", "5 小时", 0);
        TryAddClaudeWindow(windows, root, "seven_day", "weekly", "每周", 2);
        TryAddClaudeWindow(windows, root, "seven_day_sonnet", "weekly_sonnet", "Sonnet 每周", 3);
        TryAddClaudeWindow(windows, root, "seven_day_opus", "weekly_opus", "Opus 每周", 4);

        string plan = ReadJsonString(root, "plan") ?? ReadJsonString(root, "tier") ?? "Claude";
        return new QuotaFetchResult(true, plan, "Claude 账户", windows, windows.Count > 0 ? "正常" : "无额度项");
    }

    private static void TryAddClaudeWindow(List<QuotaWindow> list, JsonElement root, string prop, string key, string title, int order)
    {
        if (!root.TryGetProperty(prop, out var el) || el.ValueKind != JsonValueKind.Object) return;
        double? util = ReadJsonDouble(el, "utilization");
        if (util is null) return;
        double pct = Math.Clamp(util.Value, 0, 100);
        DateTimeOffset? resetAt = ReadJsonDate(el, "resets_at");
        list.Add(new QuotaWindow
        {
            Key = key,
            Title = title,
            UsedPercent = pct,
            ValueText = $"{pct:0}%",
            SuffixText = "已用",
            ResetAt = resetAt,
            SortOrder = order,
        });
    }

    private async Task<QuotaFetchResult> FetchCodexQuotaAsync(QuotaColumnConfig col, CancellationToken ct)
    {
        if (!col.OnlineEnabled)
            return new QuotaFetchResult(true, "本地模式", "未联网", Array.Empty<QuotaWindow>(), "已关闭联网读取");

        string? token = _secrets.Get(ApiKeySecretKey(col.Id)) ?? TryReadCodexLocalToken();
        if (string.IsNullOrWhiteSpace(token))
            return new QuotaFetchResult(false, "", "Codex", Array.Empty<QuotaWindow>(),
                "未登录", "未检测到 ~/.codex/auth.json 登录凭据，请先登录 Codex", RequiresAuth: true);

        var (status, body, retryAfter) = await SendCheckedWithDirectFallbackAsync(() =>
        {
            var req = new HttpRequestMessage(HttpMethod.Get, "https://chatgpt.com/backend-api/wham/usage");
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            return req;
        }, ct).ConfigureAwait(false);
        if (status == HttpStatusCode.TooManyRequests)
            return new QuotaFetchResult(false, "", "Codex", Array.Empty<QuotaWindow>(), "请求频繁", "HTTP 429", true, retryAfter);
        if (status is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            return new QuotaFetchResult(false, "", "Codex", Array.Empty<QuotaWindow>(), "登录已失效", "Codex 登录已过期，请重新打开 Codex", RequiresAuth: true);
        if (status != HttpStatusCode.OK)
            return new QuotaFetchResult(false, "", "Codex", Array.Empty<QuotaWindow>(), $"HTTP {(int)status}", $"接口返回 HTTP {(int)status}");

        var windows = new List<QuotaWindow>();
        using var doc = JsonDocument.Parse(body);
        var root = doc.RootElement;
        string plan = ReadJsonString(root, "plan_type") ?? "Codex";
        if (root.TryGetProperty("rate_limit", out var rl) && rl.ValueKind == JsonValueKind.Object)
        {
            TryAddCodexWindow(windows, rl, "primary_window", "5h", "5 小时", 0);
            TryAddCodexWindow(windows, rl, "secondary_window", "weekly", "每周", 2);
        }
        return new QuotaFetchResult(true, plan, "Codex 账户", windows, windows.Count > 0 ? "正常" : "无额度项");
    }

    private static void TryAddCodexWindow(List<QuotaWindow> list, JsonElement rl, string prop, string key, string title, int order)
    {
        if (!rl.TryGetProperty(prop, out var w) || w.ValueKind != JsonValueKind.Object) return;
        double? used = ReadJsonDouble(w, "used_percent");
        if (used is null) return;
        double pct = Math.Clamp(used.Value, 0, 100);
        DateTimeOffset? resetAt = ReadJsonDate(w, "reset_at");
        if (resetAt is null && ReadJsonDouble(w, "reset_after_seconds") is > 0 and double sec)
            resetAt = DateTimeOffset.UtcNow.AddSeconds(sec);
        list.Add(new QuotaWindow
        {
            Key = key,
            Title = title,
            UsedPercent = pct,
            ValueText = $"{pct:0}%",
            SuffixText = "已用",
            ResetAt = resetAt,
            SortOrder = order,
        });
    }

    private async Task<QuotaFetchResult> FetchKimiQuotaAsync(QuotaColumnConfig col, bool isApiKeyOnly, CancellationToken ct)
    {
        string? token = _secrets.Get(ApiKeySecretKey(col.Id));
        if (string.IsNullOrWhiteSpace(token) && !isApiKeyOnly)
            token = TryReadKimiLocalToken();

        if (string.IsNullOrWhiteSpace(token))
        {
            string msg = isApiKeyOnly ? "请在设置中填写 Kimi Code API 密钥（sk-kimi- 开头）" : "未检测到 Kimi Code 本机登录，请登录或填写 API 密钥";
            return new QuotaFetchResult(false, "", "Kimi Code", Array.Empty<QuotaWindow>(), "未配置凭据", msg, RequiresAuth: true);
        }

        string? envBase = Environment.GetEnvironmentVariable("KIMI_CODE_BASE_URL");
        var endpoints = new List<(string Url, string Site)>();
        if (!string.IsNullOrWhiteSpace(envBase))
        {
            // 【2026-12-08 审查 P2-2】这里要把上面的 token（可能是本机登录态）发给环境变量指定的站点，
            // 原先只校验「是 HTTPS」—— 任何域名都能收到凭据。现要求落在 Kimi/Moonshot 官方域名或本机环回。
            // 不满足时不静默吞掉：记一条日志说明原因，否则用户只会看到「自定义站没生效」而不知为何。
            if (QuotaSecurityGuard.IsAllowedKimiCredentialHost(envBase))
                endpoints.Add((QuotaSecurityGuard.NormalizeBaseUrl(envBase) + "/coding/v1/usages", "自定义站"));
            else
                Console.Error.WriteLine(
                    $"[quota] KIMI_CODE_BASE_URL 已忽略：非 Kimi/Moonshot 官方域名，出于凭据安全不向其发送 token（主机={SafeHostForLog(envBase)}）");
        }
        endpoints.Add(("https://api.kimi.com/coding/v1/usages", "kimi.com"));
        endpoints.Add(("https://api.kimi.ai/coding/v1/usages", "kimi.ai"));

        HttpStatusCode lastStatus = 0;
        foreach (var (url, site) in endpoints)
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            var (status, body, retryAfter) = await SendCheckedAsync(req, ct).ConfigureAwait(false);
            lastStatus = status;
            if (status == HttpStatusCode.TooManyRequests)
                return new QuotaFetchResult(false, "", $"Kimi · {site}", Array.Empty<QuotaWindow>(), "请求频繁", "HTTP 429", true, retryAfter);
            if (status is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                continue;
            if (status != HttpStatusCode.OK) continue;

            return ParseKimiUsageResponse(body, site);
        }

        return lastStatus is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden
            ? new QuotaFetchResult(false, "", "Kimi Code", Array.Empty<QuotaWindow>(), "登录/密钥失效", "Kimi 凭据被拒绝，请检查密钥或重新登录", RequiresAuth: true)
            : new QuotaFetchResult(false, "", "Kimi Code", Array.Empty<QuotaWindow>(), "读取失败", $"Kimi 接口返回 HTTP {(int)lastStatus}");
    }

    internal static QuotaFetchResult ParseKimiUsageResponse(string body, string site)
    {
        var windows = new List<QuotaWindow>();
        using var doc = JsonDocument.Parse(body);
        var root = doc.RootElement;
        string plan = ReadJsonString(root, "membership_level")
            ?? ReadJsonString(root, "plan_name")
            ?? (root.TryGetProperty("user", out var u) && u.ValueKind == JsonValueKind.Object ? ReadJsonString(u, "membership") : null)
            ?? "Kimi Code";

        if (root.TryGetProperty("limits", out var limits) && limits.ValueKind == JsonValueKind.Array)
        {
            int idx = 0;
            foreach (var item in limits.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) continue;
                var detail = item.TryGetProperty("detail", out var d) && d.ValueKind == JsonValueKind.Object ? d : item;
                double limit = ReadJsonDouble(detail, "limit") ?? 0;
                double used = ReadJsonDouble(detail, "used") ?? 0;
                double remaining = ReadJsonDouble(detail, "remaining") ?? Math.Max(0, limit - used);
                if (limit <= 0 && ReadJsonDouble(detail, "used_percent") is null) continue;
                double pct = ReadJsonDouble(detail, "used_percent") ?? (limit > 0 ? Math.Clamp((limit - remaining) / limit * 100.0, 0, 100) : 0);

                string windowType = ReadJsonString(item, "window") ?? ReadJsonString(item, "scope") ?? $"w{idx}";
                (string title, int order) = windowType.ToLowerInvariant() switch
                {
                    var s when s.Contains("5h") || s.Contains("hour") => ("5 小时", 0),
                    var s when s.Contains("week") || s.Contains("7d") => ("每周", 2),
                    var s when s.Contains("month") || s.Contains("30d") => ("每月", 3),
                    _ => (idx == 0 ? "5 小时" : "周期额度", idx),
                };
                windows.Add(new QuotaWindow
                {
                    Key = $"kimi_{idx}",
                    Title = title,
                    UsedPercent = pct,
                    ValueText = $"{pct:0}%",
                    SuffixText = "已用",
                    ResetAt = ReadJsonDate(detail, "resetTime") ?? ReadJsonDate(detail, "reset_at"),
                    SortOrder = order,
                });
                idx++;
            }
        }
        else if (root.TryGetProperty("usage", out var usage) && usage.ValueKind == JsonValueKind.Object)
        {
            double limit = ReadJsonDouble(usage, "limit") ?? 0;
            double used = ReadJsonDouble(usage, "used") ?? 0;
            if (limit > 0)
            {
                double pct = Math.Clamp(used / limit * 100.0, 0, 100);
                windows.Add(new QuotaWindow
                {
                    Key = "kimi_main",
                    Title = "套餐额度",
                    UsedPercent = pct,
                    ValueText = $"{pct:0}%",
                    SuffixText = "已用",
                    ResetAt = ReadJsonDate(usage, "resetTime"),
                    SortOrder = 1,
                });
            }
        }

        return new QuotaFetchResult(true, plan, $"Kimi Code · {site}", windows,
            windows.Count > 0 ? "正常" : "未订阅 Kimi Code 套餐");
    }

    private async Task<QuotaFetchResult> FetchKimiPlatformBalanceAsync(QuotaColumnConfig col, CancellationToken ct)
    {
        string? apiKey = _secrets.Get(ApiKeySecretKey(col.Id));
        if (string.IsNullOrWhiteSpace(apiKey))
            return new QuotaFetchResult(false, "", "Kimi 开放平台", Array.Empty<QuotaWindow>(),
                "未填密钥", "请在设置中填写 Kimi 开放平台 API 密钥", RequiresAuth: true);

        var hosts = new[]
        {
            ("https://api.moonshot.cn/v1/users/me/balance", "kimi.com", "¥"),
            ("https://api.moonshot.ai/v1/users/me/balance", "kimi.ai", "$"),
        };

        foreach (var (url, site, currency) in hosts)
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
            var (status, body, retryAfter) = await SendCheckedAsync(req, ct).ConfigureAwait(false);
            if (status == HttpStatusCode.TooManyRequests)
                return new QuotaFetchResult(false, "", $"Kimi 开放平台 · {site}", Array.Empty<QuotaWindow>(), "请求频繁", "HTTP 429", true, retryAfter);
            if (status is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden) continue;
            if (status != HttpStatusCode.OK) continue;

            using var doc = JsonDocument.Parse(body);
            var data = doc.RootElement.TryGetProperty("data", out var d) ? d : doc.RootElement;
            double avail = ReadJsonDouble(data, "available_balance") ?? 0;
            double cash = ReadJsonDouble(data, "cash_balance") ?? 0;
            double voucher = ReadJsonDouble(data, "voucher_balance") ?? 0;

            var windows = new List<QuotaWindow>
            {
                new()
                {
                    Key = "balance",
                    Title = "账户余额",
                    ValueText = $"{currency}{avail:0.00}",
                    SuffixText = avail <= 0 ? "余额不足" : "可用",
                    IsBalance = true,
                    BalanceAmount = avail,
                    Currency = currency,
                    SortOrder = 0,
                },
                new()
                {
                    Key = "cash",
                    Title = "现金余额",
                    ValueText = $"{currency}{cash:0.00}",
                    IsBalance = true,
                    BalanceAmount = cash,
                    Currency = currency,
                    SortOrder = 1,
                },
            };
            if (voucher > 0)
            {
                windows.Add(new QuotaWindow
                {
                    Key = "voucher",
                    Title = "代金券",
                    ValueText = $"{currency}{voucher:0.00}",
                    IsBalance = true,
                    BalanceAmount = voucher,
                    Currency = currency,
                    SortOrder = 2,
                });
            }
            return new QuotaFetchResult(true, "按量计费", $"Kimi 开放平台 · {site}", windows, avail <= 0 ? "余额不足" : "正常");
        }

        return new QuotaFetchResult(false, "", "Kimi 开放平台", Array.Empty<QuotaWindow>(),
            "密钥无效", "Kimi 开放平台 API 密钥被拒绝（sk-kimi- 请改选 Kimi Code API）", RequiresAuth: true);
    }

    private async Task<QuotaFetchResult> FetchOpenCodeQuotaAsync(QuotaColumnConfig col, bool isApiKeyOnly, CancellationToken ct)
    {
        string? apiKey = _secrets.Get(ApiKeySecretKey(col.Id));
        OpenCodeLocalCred? localCred = (!isApiKeyOnly && string.IsNullOrWhiteSpace(apiKey))
            ? TryReadOpenCodeLocalCredential()
            : null;

        if (string.IsNullOrWhiteSpace(apiKey) && localCred is null)
        {
            string msg = isApiKeyOnly
                ? "请在设置中填写 OpenCode Console API 密钥（oc_sk_ 开头）"
                : "未检测到 OpenCode Console 登录；仍可正常统计本机 opencode.db 用量";
            return new QuotaFetchResult(false, "", "OpenCode", Array.Empty<QuotaWindow>(), "未登录 Go", msg, RequiresAuth: true);
        }

        if (localCred is { IsExpired: true })
            return new QuotaFetchResult(false, localCred.OrgName, "OpenCode", Array.Empty<QuotaWindow>(),
                "登录已过期", "OpenCode Console 登录已过期，打开一次 OpenCode 即可自动续期", RequiresAuth: true);

        bool hasManualApiKey = !string.IsNullOrWhiteSpace(apiKey);
        string token = hasManualApiKey ? apiKey! : localCred!.AccessToken;
        string planLabel = !string.IsNullOrWhiteSpace(localCred?.OrgName) ? localCred!.OrgName : "OpenCode Go";

        // 优先走 Console OAuth 的 /api/go/status（带 x-org-id）；手动 API Key 仅发往官方 /zen/go/v1/usage。
        // 【安全红线】当本机凭据绑定了非 opencode.ai 的自建服务器时，严禁在自建站返回 404/5xx 时回退把内网 Bearer Token 发往公网 opencode.ai。
        var urls = BuildOpenCodeEndpointList(hasManualApiKey, localCred?.ServerUrl, localCred?.OrgId);
        if (urls.Count == 0)
            return new QuotaFetchResult(false, planLabel, "OpenCode", Array.Empty<QuotaWindow>(),
                "地址不受信任", "OpenCode 服务器地址必须使用 HTTPS 或本机环回地址");

        HttpStatusCode lastStatus = 0;
        foreach (var (url, sendOrg) in urls)
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            if (sendOrg && !string.IsNullOrWhiteSpace(localCred?.OrgId))
                req.Headers.TryAddWithoutValidation("x-org-id", localCred.OrgId);

            var (status, body, retryAfter) = await SendCheckedAsync(req, ct).ConfigureAwait(false);
            lastStatus = status;
            if (status == HttpStatusCode.TooManyRequests)
                return new QuotaFetchResult(false, planLabel, "OpenCode", Array.Empty<QuotaWindow>(), "请求频繁", "HTTP 429", true, retryAfter);
            if (status == HttpStatusCode.Unauthorized)
                return new QuotaFetchResult(false, planLabel, "OpenCode", Array.Empty<QuotaWindow>(), "登录已失效", "OpenCode 凭据已过期", RequiresAuth: true);
            if (status == HttpStatusCode.Forbidden && body.Contains("EntitlementError", StringComparison.OrdinalIgnoreCase))
                return new QuotaFetchResult(true, planLabel, "OpenCode Console", Array.Empty<QuotaWindow>(), "未订阅 Go");
            if (status == HttpStatusCode.OK)
            {
                string trimmed = body.Trim();
                if (string.IsNullOrEmpty(trimmed) || trimmed.Equals("null", StringComparison.OrdinalIgnoreCase))
                    return new QuotaFetchResult(true, planLabel, "OpenCode Console", Array.Empty<QuotaWindow>(), "未订阅 Go");
                var windows = ParseOpenCodeGoUsageJson(trimmed);
                return new QuotaFetchResult(true, "OpenCode Go", planLabel, windows,
                    windows.Count > 0 ? "正常" : "未订阅 Go");
            }
        }

        return new QuotaFetchResult(false, planLabel, "OpenCode", Array.Empty<QuotaWindow>(),
            $"HTTP {(int)lastStatus}", $"OpenCode 接口返回 HTTP {(int)lastStatus}");
    }

    public static List<(string Url, bool SendOrg)> BuildOpenCodeEndpointList(
        bool hasManualApiKey, string? localServerUrl, string? orgId)
    {
        var urls = new List<(string Url, bool SendOrg)>(2);
        if (hasManualApiKey)
        {
            urls.Add(("https://opencode.ai/zen/go/v1/usage", false));
            return urls;
        }

        bool hasCustomOrLocalServer = !string.IsNullOrWhiteSpace(localServerUrl);
        if (hasCustomOrLocalServer)
        {
            if (!QuotaSecurityGuard.IsAllowedUrl(localServerUrl))
                return urls;
            string normalized = QuotaSecurityGuard.NormalizeBaseUrl(localServerUrl);
            urls.Add((normalized + "/api/go/status", true));
            if (QuotaSecurityGuard.IsOfficialOpenCodeHost(localServerUrl))
                urls.Add(("https://opencode.ai/zen/go/v1/usage", !string.IsNullOrWhiteSpace(orgId)));
            return urls;
        }

        urls.Add(("https://opencode.ai/zen/go/v1/usage", !string.IsNullOrWhiteSpace(orgId)));
        return urls;
    }

    private async Task<QuotaFetchResult> FetchAntigravityQuotaAsync(QuotaColumnConfig col, CancellationToken ct)
    {
        bool running = IsProcessRunning("Antigravity") || IsProcessRunning("antigravity");
        bool canUseCli = col.OnlineEnabled && (col.CliProbeEnabled || IsAgyInstalled());
        if (!canUseCli)
        {
            if (running)
            {
                return new QuotaFetchResult(true, "运行中", "Antigravity 桌面/IDE",
                    new[]
                    {
                        new QuotaWindow
                        {
                            Key = "agy_status",
                            Title = "桌面版状态",
                            ValueText = "已连接",
                            SuffixText = col.OnlineEnabled ? "安装 agy CLI 后自动读取配额" : "已关闭 CLI 配额探测",
                            SortOrder = 0,
                        },
                    },
                    col.OnlineEnabled ? "桌面版运行中（安装 agy CLI 后自动读取）" : "已关闭 CLI 配额探测");
            }
            return new QuotaFetchResult(false, "", "Antigravity", Array.Empty<QuotaWindow>(),
                "未运行", "Antigravity 未运行且未检测到 agy CLI");
        }

        var now = DateTimeOffset.UtcNow;
        lock (_gate)
        {
            if ((now - _lastAgyCliUtc) < AntigravityCliCooldown && _lastGoodQuota.TryGetValue(QuotaDeduplicator.QuotaFetchKey(col), out var prev))
                return prev;
        }

        string? agyBin = ResolveAgyBinary();
        if (string.IsNullOrEmpty(agyBin))
            return new QuotaFetchResult(false, "", "Antigravity CLI", Array.Empty<QuotaWindow>(),
                "未安装 CLI", "未检测到 agy CLI 可执行文件");

        string? output = await RunShortCliAsync(agyBin, "-p /usage", 20000, ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(output))
            return new QuotaFetchResult(false, "", "Antigravity CLI", Array.Empty<QuotaWindow>(),
                "CLI 无响应", "未找到 agy 命令或执行超时（请确认已安装 agy CLI）");

        var windows = LocalSessionParsers.ParseAntigravityUsageText(output);
        if (windows.Count == 0)
            return new QuotaFetchResult(false, "", "Antigravity CLI", Array.Empty<QuotaWindow>(),
                "未解析到配额", "agy -p /usage 未返回可识别的额度行");

        lock (_gate) _lastAgyCliUtc = DateTimeOffset.UtcNow;
        return new QuotaFetchResult(true, "Antigravity", "agy CLI", windows, "正常");
    }

    public static bool IsAgyInstalled()
    {
        if (OperatingSystem.IsWindows())
        {
            string localBin = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "agy", "bin", "agy.exe");
            return File.Exists(localBin);
        }
        string unixBin = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            ".local", "bin", "agy");
        return File.Exists(unixBin);
    }

    private static string? ResolveAgyBinary()
    {
        if (OperatingSystem.IsWindows())
        {
            string localBin = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "agy", "bin", "agy.exe");
            if (File.Exists(localBin)) return localBin;
        }
        else
        {
            string localBin = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                ".local", "bin", "agy");
            if (File.Exists(localBin)) return localBin;
        }
        return null;
    }

    private async Task<QuotaFetchResult> FetchQoderQuotaAsync(QuotaColumnConfig col, bool isCn, CancellationToken ct)
    {
        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        string dir = Path.Combine(home, isCn ? ".qoder-cn" : ".qoder");
        string label = isCn ? "Qoder CN" : "Qoder";
        string domain = isCn ? "qoder.com.cn" : "qoder.com";

        if (!Directory.Exists(dir))
            return new QuotaFetchResult(false, "", label, Array.Empty<QuotaWindow>(), "未安装", $"未找到 {dir}");

        string? token = _secrets.Get(ApiKeySecretKey(col.Id)) ?? TryReadQoderLocalToken(dir);
        if (!string.IsNullOrWhiteSpace(token))
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, $"https://api.{domain}/api/v1/user/credit/summary");
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            var (status, body, retryAfter) = await SendCheckedAsync(req, ct).ConfigureAwait(false);
            if (status == HttpStatusCode.TooManyRequests)
                return new QuotaFetchResult(false, "", label, Array.Empty<QuotaWindow>(), "请求频繁", "HTTP 429", true, retryAfter);
            if (status == HttpStatusCode.OK)
            {
                var wins = ParseCreditsResponse(body, "积分");
                if (wins.Count > 0)
                    return new QuotaFetchResult(true, label, $"{label} · {domain}", wins, "正常");
            }
        }

        // 检查本机状态文件（只读）
        string statusPath = Path.Combine(dir, ".qoder-app-status.json");
        if (File.Exists(statusPath))
        {
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(statusPath));
                bool loggedIn = doc.RootElement.TryGetProperty("logged_in", out var li) && li.ValueKind == JsonValueKind.True;
                string ver = ReadJsonString(doc.RootElement, "version") ?? "";
                if (loggedIn)
                    return new QuotaFetchResult(true, string.IsNullOrEmpty(ver) ? "已登录" : $"已登录 · v{ver}", label,
                        Array.Empty<QuotaWindow>(), "本机已登录（积分接口需桌面版/凭据）");
            }
            catch { }
            return new QuotaFetchResult(true, "本地会话", label, Array.Empty<QuotaWindow>(),
                "已检测到本机 Qoder，统计已就绪");
        }

        return new QuotaFetchResult(false, "", label, Array.Empty<QuotaWindow>(),
            "未登录", $"请在本机登录 {label} 桌面版/CLI 或在设置填写凭据", RequiresAuth: true);
    }

    private async Task<QuotaFetchResult> FetchWorkBuddyQuotaAsync(QuotaColumnConfig col, bool isAi, CancellationToken ct)
    {
        string domain = isAi ? "www.workbuddy.ai" : "www.workbuddy.cn";
        string label = isAi ? "WorkBuddy AI" : "WorkBuddy";
        string? cookieOrToken = _secrets.Get(BrowserTokenSecretKey(col.QuotaSource))
            ?? _secrets.Get(ApiKeySecretKey(col.Id));

        if (string.IsNullOrWhiteSpace(cookieOrToken))
            return new QuotaFetchResult(false, "", label, Array.Empty<QuotaWindow>(),
                "需浏览器登录", $"请在设置中点击「浏览器登录 {domain}」（仅发往官网，本机加密保存）", RequiresAuth: true);

        using var req = new HttpRequestMessage(HttpMethod.Get, $"https://{domain}/api/v1/user/credits");
        if (cookieOrToken.Contains('='))
            req.Headers.TryAddWithoutValidation("Cookie", cookieOrToken);
        else
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", cookieOrToken);

        var (status, body, retryAfter) = await SendCheckedAsync(req, ct).ConfigureAwait(false);
        if (status == HttpStatusCode.TooManyRequests)
            return new QuotaFetchResult(false, "", label, Array.Empty<QuotaWindow>(), "请求频繁", "HTTP 429", true, retryAfter);
        if (status is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            return new QuotaFetchResult(false, "", label, Array.Empty<QuotaWindow>(), "登录已失效", $"请重新在浏览器登录 {domain}", RequiresAuth: true);
        if (status != HttpStatusCode.OK)
            return new QuotaFetchResult(false, "", label, Array.Empty<QuotaWindow>(), $"HTTP {(int)status}", $"官网接口返回 HTTP {(int)status}");

        var wins = ParseCreditsResponse(body, "积分");
        return new QuotaFetchResult(true, label, domain, wins, wins.Count > 0 ? "正常" : "无可用积分");
    }

    private async Task<QuotaFetchResult> FetchMiniMaxQuotaAsync(QuotaColumnConfig col, CancellationToken ct)
    {
        string? apiKey = _secrets.Get(ApiKeySecretKey(col.Id));
        if (string.IsNullOrWhiteSpace(apiKey))
            return new QuotaFetchResult(false, "", "MiniMax Code", Array.Empty<QuotaWindow>(),
                "未填密钥", "请在设置填写 MiniMax Coding Plan API Key（本地 Token 统计不受影响）", RequiresAuth: true);

        var urls = new[]
        {
            ("https://www.minimaxi.com/v1/api/openplatform/coding_plan/remains", "minimaxi.com"),
            ("https://api.minimax.io/v1/api/openplatform/coding_plan/remains", "minimax.io"),
        };

        foreach (var (url, site) in urls)
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
            var (status, body, retryAfter) = await SendCheckedAsync(req, ct).ConfigureAwait(false);
            if (status == HttpStatusCode.TooManyRequests)
                return new QuotaFetchResult(false, "", $"MiniMax · {site}", Array.Empty<QuotaWindow>(), "请求频繁", "HTTP 429", true, retryAfter);
            if (status is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden) continue;
            if (status != HttpStatusCode.OK) continue;

            return ParseMiniMaxRemainsResponse(body, site);
        }

        return new QuotaFetchResult(false, "", "MiniMax Code", Array.Empty<QuotaWindow>(),
            "密钥无效", "MiniMax Coding Plan API Key 被拒绝", RequiresAuth: true);
    }

    internal static QuotaFetchResult ParseMiniMaxRemainsResponse(string body, string site)
    {
        var windows = new List<QuotaWindow>();
        using var doc = JsonDocument.Parse(body);
        var root = doc.RootElement;
        if (root.TryGetProperty("model_remains", out var arr) && arr.ValueKind == JsonValueKind.Array)
        {
            int idx = 0;
            foreach (var item in arr.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) continue;
                double total = ReadJsonDouble(item, "current_interval_total_count") ?? 0;
                double remain = ReadJsonDouble(item, "current_interval_usage_count") ?? 0;
                if (total <= 0) continue;
                // MiniMax 接口中 current_interval_usage_count 表示剩余或已用（按字段语义兼容）
                double usedPct = Math.Clamp((total - remain) / total * 100.0, 0, 100);
                string model = ReadJsonString(item, "model_name") ?? "5 小时";
                DateTimeOffset? resetAt = ReadJsonDate(item, "end_time");
                windows.Add(new QuotaWindow
                {
                    Key = $"mm_{idx}",
                    Title = idx == 0 ? "5 小时窗口" : model,
                    UsedPercent = usedPct,
                    ValueText = $"{usedPct:0}%",
                    SuffixText = $"余 {remain:0}/{total:0}",
                    ResetAt = resetAt,
                    SortOrder = idx,
                });
                idx++;
                if (idx >= 3) break;
            }
        }
        return new QuotaFetchResult(true, "Coding Plan", $"MiniMax · {site}", windows,
            windows.Count > 0 ? "正常" : "无额度窗口");
    }

    private async Task<QuotaFetchResult> FetchZCodeQuotaAsync(QuotaColumnConfig col, CancellationToken ct)
    {
        string? apiKey = _secrets.Get(ApiKeySecretKey(col.Id));
        if (string.IsNullOrWhiteSpace(apiKey))
            return new QuotaFetchResult(false, "", "ZCode", Array.Empty<QuotaWindow>(),
                "未填密钥", "请在设置填写 ZCode / GLM Coding Plan API Key（本地统计已就绪）", RequiresAuth: true);

        var urls = new[]
        {
            ("https://open.bigmodel.cn/api/monitor/usage/quota/limit", "bigmodel.cn"),
            ("https://api.z.ai/api/monitor/usage/quota/limit", "z.ai"),
        };

        foreach (var (url, site) in urls)
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
            var (status, body, retryAfter) = await SendCheckedAsync(req, ct).ConfigureAwait(false);
            if (status == HttpStatusCode.TooManyRequests)
                return new QuotaFetchResult(false, "", $"ZCode · {site}", Array.Empty<QuotaWindow>(), "请求频繁", "HTTP 429", true, retryAfter);
            if (status is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden) continue;
            if (status != HttpStatusCode.OK) continue;

            var windows = ParseZCodeOrGlmQuota(body);
            return new QuotaFetchResult(true, "Coding Plan", $"ZCode · {site}", windows,
                windows.Count > 0 ? "正常" : "无额度窗口");
        }

        return new QuotaFetchResult(false, "", "ZCode", Array.Empty<QuotaWindow>(),
            "密钥无效", "ZCode / GLM API Key 被拒绝", RequiresAuth: true);
    }

    internal static List<QuotaWindow> ParseZCodeOrGlmQuota(string body)
    {
        var windows = new List<QuotaWindow>();
        try
        {
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return windows;
            var data = root.TryGetProperty("data", out var d) && d.ValueKind == JsonValueKind.Object ? d : root;
            if (data.TryGetProperty("limits", out var arr) && arr.ValueKind == JsonValueKind.Array)
            {
                int idx = 0;
                foreach (var item in arr.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.Object) continue;
                    string type = (ReadJsonString(item, "type") ?? "").ToUpperInvariant();
                    double? pct = ReadJsonDouble(item, "percentage");
                    double? used = ReadJsonDouble(item, "currentValue") ?? ReadJsonDouble(item, "used");
                    double? limit = ReadJsonDouble(item, "usage") ?? ReadJsonDouble(item, "limit");
                    if (pct is null && used is not null && limit is > 0)
                        pct = Math.Clamp(used.Value / limit.Value * 100.0, 0, 100);
                    if (pct is null) continue;

                    (string title, int order) = type switch
                    {
                        var s when s.Contains("TOKENS_LIMIT") || s.Contains("5H") => ("5 小时", 0),
                        var s when s.Contains("WEEK") => ("每周", 2),
                        var s when s.Contains("TIME_LIMIT") || s.Contains("TOOL") => ("工具调用", 5),
                        _ => ($"额度 {idx + 1}", idx + 1),
                    };
                    windows.Add(new QuotaWindow
                    {
                        Key = $"zcode_{idx}",
                        Title = title,
                        UsedPercent = Math.Clamp(pct.Value, 0, 100),
                        ValueText = $"{Math.Clamp(pct.Value, 0, 100):0}%",
                        SuffixText = "已用",
                        ResetAt = ReadJsonDate(item, "nextResetTime"),
                        SortOrder = order,
                    });
                    idx++;
                }
            }
        }
        catch { }
        return windows;
    }

    private async Task<QuotaFetchResult> FetchTraeQuotaAsync(QuotaColumnConfig col, bool isCn, CancellationToken ct)
    {
        string label = isCn ? "TRAE CN" : "TRAE";
        string domain = isCn ? "api.trae.com.cn" : "api.trae.ai";
        bool localInstalled = HasTraeLocalDirectory(isCn);

        if (!col.OnlineEnabled)
            return new QuotaFetchResult(true, localInstalled ? "已安装" : "本地模式", label, Array.Empty<QuotaWindow>(),
                localInstalled ? "已检测到本机安装（已关闭联网读取）" : "已关闭联网读取");

        string? rawToken = _secrets.Get(ApiKeySecretKey(col.Id)) ?? _secrets.Get(BrowserTokenSecretKey(col.QuotaSource));
        if (string.IsNullOrWhiteSpace(rawToken))
        {
            if (localInstalled)
                return new QuotaFetchResult(true, "本机已安装", label, Array.Empty<QuotaWindow>(),
                    "已检测到本机目录（可在设置填写 JWT 令牌查额度）", RequiresAuth: true);
            return new QuotaFetchResult(false, "", label, Array.Empty<QuotaWindow>(),
                "未配置凭据", $"请在设置填写 {label} 官方 Bearer JWT 令牌", RequiresAuth: true);
        }

        string token = rawToken.Trim();
        if (token.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
            token = token[7..].Trim();

        using var req = new HttpRequestMessage(HttpMethod.Get, $"https://{domain}/trae/api/v1/pay/user_current_entitlement_list");
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        var (status, body, retryAfter) = await SendCheckedAsync(req, ct).ConfigureAwait(false);
        if (status == HttpStatusCode.TooManyRequests)
            return new QuotaFetchResult(false, "", label, Array.Empty<QuotaWindow>(), "请求频繁", "HTTP 429", true, retryAfter);
        if (status is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            return new QuotaFetchResult(false, "", label, Array.Empty<QuotaWindow>(), "令牌失效",
                "Bearer JWT 令牌已过期或无效，请在设置重新填写", RequiresAuth: true);
        if (status != HttpStatusCode.OK)
            return new QuotaFetchResult(false, "", label, Array.Empty<QuotaWindow>(), $"HTTP {(int)status}",
                $"官网接口返回 HTTP {(int)status}");

        return ParseTraeEntitlementResponse(body, label, domain);
    }

    private static bool HasTraeLocalDirectory(bool isCn)
    {
        try
        {
            string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            string folder = isCn ? "Trae CN" : "Trae";
            string dotFolder = isCn ? ".trae-cn" : ".trae";
            return Directory.Exists(Path.Combine(appData, folder))
                || Directory.Exists(Path.Combine(home, "Library", "Application Support", folder))
                || Directory.Exists(Path.Combine(home, dotFolder));
        }
        catch { return false; }
    }

    internal static QuotaFetchResult ParseTraeEntitlementResponse(string body, string label, string domain)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return new QuotaFetchResult(false, "", label, Array.Empty<QuotaWindow>(), "解析失败", "接口返回格式无法识别");

            var data = root.TryGetProperty("data", out var d) && d.ValueKind == JsonValueKind.Object ? d : root;
            var windows = new List<QuotaWindow>();
            string plan = ReadJsonString(data, "plan_name") ?? ReadJsonString(data, "product_name") ?? label;

            JsonElement listEl = default;
            bool hasList = (data.TryGetProperty("user_entitlement_pack_list", out listEl) && listEl.ValueKind == JsonValueKind.Array)
                || (data.TryGetProperty("entitlement_list", out listEl) && listEl.ValueKind == JsonValueKind.Array);

            if (hasList)
            {
                int idx = 0;
                foreach (var item in listEl.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.Object) continue;
                    if (item.TryGetProperty("entitlement_base_info", out var baseInfo) && baseInfo.ValueKind == JsonValueKind.Object)
                    {
                        string? pName = ReadJsonString(baseInfo, "product_name")
                            ?? (baseInfo.TryGetProperty("product_extra", out var extra) && extra.ValueKind == JsonValueKind.Object
                                ? ReadJsonString(extra, "name") : null);
                        if (!string.IsNullOrWhiteSpace(pName)) plan = pName;
                    }

                    var usage = item.TryGetProperty("usage", out var u) && u.ValueKind == JsonValueKind.Object ? u : item;
                    double? used = ReadJsonDouble(usage, "premium_model_fast_amount")
                        ?? ReadJsonDouble(usage, "fast_request_used")
                        ?? ReadJsonDouble(usage, "basic_usage_amount")
                        ?? ReadJsonDouble(usage, "used");
                    double? limit = ReadJsonDouble(usage, "premium_model_fast_limit")
                        ?? ReadJsonDouble(usage, "fast_request_limit")
                        ?? ReadJsonDouble(usage, "basic_usage_limit")
                        ?? ReadJsonDouble(usage, "limit");
                    double? pct = ReadJsonDouble(usage, "used_percent") ?? ReadJsonDouble(usage, "percentage");
                    if (pct is null && used is not null && limit is > 0)
                        pct = Math.Clamp(used.Value / limit.Value * 100.0, 0, 100);
                    if (pct is null) continue;

                    double clamped = Math.Clamp(pct.Value, 0, 100);
                    DateTimeOffset? resetAt = ReadJsonDate(item, "end_time") ?? ReadJsonDate(usage, "reset_time");
                    windows.Add(new QuotaWindow
                    {
                        Key = $"trae_{idx}",
                        Title = idx == 0 ? "快速请求" : $"额度 {idx + 1}",
                        UsedPercent = clamped,
                        ValueText = $"{clamped:0}%",
                        SuffixText = (used is not null && limit is > 0) ? $"{used.Value:0}/{limit.Value:0}" : "已用",
                        ResetAt = resetAt,
                        SortOrder = idx == 0 ? 3 : 3 + idx,
                    });
                    idx++;
                }
            }
            else
            {
                var usage = data.TryGetProperty("usage", out var u) && u.ValueKind == JsonValueKind.Object ? u : data;
                double? used = ReadJsonDouble(usage, "used");
                double? limit = ReadJsonDouble(usage, "limit");
                double? pct = ReadJsonDouble(usage, "used_percent") ?? ReadJsonDouble(usage, "percentage");
                if (pct is null && used is not null && limit is > 0)
                    pct = Math.Clamp(used.Value / limit.Value * 100.0, 0, 100);
                if (pct is not null)
                {
                    double clamped = Math.Clamp(pct.Value, 0, 100);
                    windows.Add(new QuotaWindow
                    {
                        Key = "trae_main",
                        Title = "套餐额度",
                        UsedPercent = clamped,
                        ValueText = $"{clamped:0}%",
                        SuffixText = (used is not null && limit is > 0) ? $"{used.Value:0}/{limit.Value:0}" : "已用",
                        ResetAt = ReadJsonDate(usage, "reset_time") ?? ReadJsonDate(data, "end_time"),
                        SortOrder = 3,
                    });
                }
            }

            return new QuotaFetchResult(true, plan, $"{label} · {domain}", windows,
                windows.Count > 0 ? "正常" : "无额度项");
        }
        catch
        {
            return new QuotaFetchResult(false, "", label, Array.Empty<QuotaWindow>(), "解析失败", "接口返回格式无法识别");
        }
    }

    private Task<QuotaFetchResult> FetchKiroQuotaAsync(QuotaColumnConfig col, CancellationToken ct)
    {
        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return Task.FromResult(InspectKiroLocalState(home));
    }

    internal static QuotaFetchResult InspectKiroLocalState(string homeDir)
    {
        try
        {
            string kiroDir = Path.Combine(homeDir, ".kiro");
            string ssoCacheDir = Path.Combine(homeDir, ".aws", "sso", "cache");
            bool hasKiroDir = Directory.Exists(kiroDir);
            bool hasSsoDir = Directory.Exists(ssoCacheDir);

            DateTimeOffset? bestExpiry = null;
            string? bestProvider = null;
            bool foundAnyCache = false;

            var candidateDirs = new[] { ssoCacheDir, kiroDir };
            foreach (string dir in candidateDirs)
            {
                if (!Directory.Exists(dir)) continue;
                IEnumerable<string> files;
                try { files = Directory.EnumerateFiles(dir, "*.json"); }
                catch { continue; }

                foreach (string file in files)
                {
                    try
                    {
                        var fi = new FileInfo(file);
                        if (!fi.Exists || fi.Length <= 0 || fi.Length > 256 * 1024) continue;
                        using var doc = JsonDocument.Parse(File.ReadAllText(file));
                        var root = doc.RootElement;
                        if (root.ValueKind != JsonValueKind.Object) continue;

                        bool hasTokenField = root.TryGetProperty("accessToken", out _)
                            || root.TryGetProperty("access_token", out _)
                            || root.TryGetProperty("refreshToken", out _);
                        DateTimeOffset? exp = ReadJsonDate(root, "expiresAt") ?? ReadJsonDate(root, "expires_at");
                        if (!hasTokenField && exp is null) continue;

                        // 优先识别 Kiro / AWS SSO 缓存文件，绝不把凭据原文放进返回字段
                        string fileName = Path.GetFileName(file);
                        bool looksKiroOrSso = fileName.Contains("kiro", StringComparison.OrdinalIgnoreCase)
                            || dir.Equals(ssoCacheDir, StringComparison.OrdinalIgnoreCase)
                            || root.TryGetProperty("authMethod", out _)
                            || root.TryGetProperty("provider", out _);
                        if (!looksKiroOrSso) continue;

                        foundAnyCache = true;
                        string provider = ReadJsonString(root, "provider")
                            ?? ReadJsonString(root, "authMethod")
                            ?? "AWS SSO";
                        if (exp is not null && (bestExpiry is null || exp.Value > bestExpiry.Value))
                        {
                            bestExpiry = exp;
                            bestProvider = provider;
                        }
                        else if (bestProvider is null)
                        {
                            bestProvider = provider;
                        }
                    }
                    catch { }
                }
            }

            if (foundAnyCache)
            {
                string plan = string.IsNullOrWhiteSpace(bestProvider) ? "AWS SSO" : bestProvider;
                var now = DateTimeOffset.UtcNow;
                if (bestExpiry is { } exp && exp <= now)
                {
                    return new QuotaFetchResult(false, plan, "Kiro", Array.Empty<QuotaWindow>(),
                        "登录已过期", "Kiro 本机 AWS SSO 缓存已过期，请重新打开 Kiro 登录", RequiresAuth: true);
                }

                var windows = new List<QuotaWindow>
                {
                    new()
                    {
                        Key = "kiro_sso",
                        Title = "SSO 会话",
                        ValueText = "已连接",
                        SuffixText = bestExpiry is not null ? QuotaFormat.FormatCountdown(bestExpiry, now) : plan,
                        ResetAt = bestExpiry,
                        SortOrder = 0,
                    },
                };
                return new QuotaFetchResult(true, plan, "Kiro", windows, "SSO 会话有效");
            }

            if (hasKiroDir || hasSsoDir)
                return new QuotaFetchResult(true, "本机已安装", "Kiro", Array.Empty<QuotaWindow>(),
                    "已检测到 ~/.kiro，尚未发现活跃 SSO 会话");

            return new QuotaFetchResult(false, "", "Kiro", Array.Empty<QuotaWindow>(),
                "未安装", "未检测到本机 ~/.kiro 或 AWS SSO 缓存目录");
        }
        catch (Exception ex)
        {
            return new QuotaFetchResult(false, "", "Kiro", Array.Empty<QuotaWindow>(), "读取失败", ex.Message);
        }
    }

    private async Task<QuotaFetchResult> FetchGlmQuotaAsync(QuotaColumnConfig col, CancellationToken ct)
    {
        if (!col.OnlineEnabled)
            return new QuotaFetchResult(true, "本地模式", "GLM 套餐", Array.Empty<QuotaWindow>(), "已关闭联网读取");

        string? apiKey = _secrets.Get(ApiKeySecretKey(col.Id));
        if (string.IsNullOrWhiteSpace(apiKey))
            return new QuotaFetchResult(false, "", "GLM 套餐", Array.Empty<QuotaWindow>(),
                "未填密钥", "请在设置填写智谱 GLM Coding Plan API Key", RequiresAuth: true);

        using var req = new HttpRequestMessage(HttpMethod.Get, "https://open.bigmodel.cn/api/monitor/usage/quota/limit");
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey.Trim());
        var (status, body, retryAfter) = await SendCheckedAsync(req, ct).ConfigureAwait(false);
        if (status == HttpStatusCode.TooManyRequests)
            return new QuotaFetchResult(false, "", "GLM · open.bigmodel.cn", Array.Empty<QuotaWindow>(), "请求频繁", "HTTP 429", true, retryAfter);
        if (status is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            return new QuotaFetchResult(false, "", "GLM 套餐", Array.Empty<QuotaWindow>(),
                "密钥无效", "GLM 套餐 API Key 被拒绝，请检查密钥", RequiresAuth: true);
        if (status != HttpStatusCode.OK)
            return new QuotaFetchResult(false, "", "GLM 套餐", Array.Empty<QuotaWindow>(),
                $"HTTP {(int)status}", $"官网接口返回 HTTP {(int)status}");

        var windows = ParseZCodeOrGlmQuota(body);
        return new QuotaFetchResult(true, "GLM Coding Plan", "GLM · open.bigmodel.cn", windows,
            windows.Count > 0 ? "正常" : "无额度窗口");
    }

    private async Task<QuotaFetchResult> FetchMiMoQuotaAsync(QuotaColumnConfig col, CancellationToken ct)
    {
        if (!col.OnlineEnabled)
            return new QuotaFetchResult(true, "本地模式", "MiMo 套餐", Array.Empty<QuotaWindow>(), "已关闭联网读取");

        string? apiKey = _secrets.Get(ApiKeySecretKey(col.Id));
        if (string.IsNullOrWhiteSpace(apiKey))
            return new QuotaFetchResult(false, "", "MiMo 套餐", Array.Empty<QuotaWindow>(),
                "未填密钥", "请在设置填写 MiMo 套餐密钥（tp- 开头）", RequiresAuth: true);

        string trimmedKey = apiKey.Trim();
        if (!trimmedKey.StartsWith("tp-", StringComparison.Ordinal))
            return new QuotaFetchResult(false, "", "MiMo 套餐", Array.Empty<QuotaWindow>(),
                "密钥格式不符", "MiMo 套餐需填写 tp- 开头的套餐密钥", RequiresAuth: true);

        using var req = new HttpRequestMessage(HttpMethod.Get, "https://api.xiaomimimo.com/v1/quota");
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", trimmedKey);
        var (status, body, retryAfter) = await SendCheckedAsync(req, ct).ConfigureAwait(false);
        if (status == HttpStatusCode.TooManyRequests)
            return new QuotaFetchResult(false, "", "MiMo 套餐", Array.Empty<QuotaWindow>(), "请求频繁", "HTTP 429", true, retryAfter);
        if (status is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            return new QuotaFetchResult(false, "", "MiMo 套餐", Array.Empty<QuotaWindow>(),
                "密钥无效", "MiMo 套餐密钥被拒绝，请确认 tp- 密钥有效", RequiresAuth: true);
        if (status != HttpStatusCode.OK)
            return new QuotaFetchResult(false, "", "MiMo 套餐", Array.Empty<QuotaWindow>(),
                $"HTTP {(int)status}", $"官网接口返回 HTTP {(int)status}");

        return ParseMiMoQuotaResponse(body);
    }

    internal static QuotaFetchResult ParseMiMoQuotaResponse(string body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return new QuotaFetchResult(false, "", "MiMo 套餐", Array.Empty<QuotaWindow>(), "解析失败", "接口返回格式无法识别");

            var data = root.TryGetProperty("data", out var d) && d.ValueKind == JsonValueKind.Object ? d : root;
            string plan = ReadJsonString(data, "plan_name") ?? ReadJsonString(data, "tier") ?? "MiMo Token Plan";
            var windows = new List<QuotaWindow>();

            if (data.TryGetProperty("limits", out var arr) && arr.ValueKind == JsonValueKind.Array)
            {
                int idx = 0;
                foreach (var item in arr.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.Object) continue;
                    double? pct = ReadJsonDouble(item, "used_percent") ?? ReadJsonDouble(item, "percentage");
                    double? used = ReadJsonDouble(item, "used") ?? ReadJsonDouble(item, "current");
                    double? limit = ReadJsonDouble(item, "limit") ?? ReadJsonDouble(item, "total");
                    double? rem = ReadJsonDouble(item, "remaining");
                    if (pct is null && limit is > 0)
                    {
                        if (used is not null) pct = Math.Clamp(used.Value / limit.Value * 100.0, 0, 100);
                        else if (rem is not null) pct = Math.Clamp((limit.Value - rem.Value) / limit.Value * 100.0, 0, 100);
                    }
                    if (pct is null) continue;

                    string scope = (ReadJsonString(item, "window") ?? ReadJsonString(item, "type") ?? "").ToLowerInvariant();
                    (string title, int order) = scope switch
                    {
                        var s when s.Contains("5h") || s.Contains("hour") => ("5 小时", 0),
                        var s when s.Contains("day") || s.Contains("daily") => ("每日", 1),
                        var s when s.Contains("week") || s.Contains("7d") => ("每周", 2),
                        var s when s.Contains("month") || s.Contains("30d") => ("每月", 3),
                        _ => (idx == 0 ? "套餐额度" : $"额度 {idx + 1}", idx + 1),
                    };
                    double clamped = Math.Clamp(pct.Value, 0, 100);
                    windows.Add(new QuotaWindow
                    {
                        Key = $"mimo_{idx}",
                        Title = title,
                        UsedPercent = clamped,
                        ValueText = $"{clamped:0}%",
                        SuffixText = "已用",
                        ResetAt = ReadJsonDate(item, "reset_at") ?? ReadJsonDate(item, "nextResetTime"),
                        SortOrder = order,
                    });
                    idx++;
                }
            }
            else
            {
                double? pct = ReadJsonDouble(data, "used_percent") ?? ReadJsonDouble(data, "percentage");
                double? used = ReadJsonDouble(data, "used");
                double? limit = ReadJsonDouble(data, "limit") ?? ReadJsonDouble(data, "total");
                double? rem = ReadJsonDouble(data, "remaining");
                if (pct is null && limit is > 0)
                {
                    if (used is not null) pct = Math.Clamp(used.Value / limit.Value * 100.0, 0, 100);
                    else if (rem is not null) pct = Math.Clamp((limit.Value - rem.Value) / limit.Value * 100.0, 0, 100);
                }
                if (pct is not null)
                {
                    double clamped = Math.Clamp(pct.Value, 0, 100);
                    windows.Add(new QuotaWindow
                    {
                        Key = "mimo_main",
                        Title = "套餐额度",
                        UsedPercent = clamped,
                        ValueText = $"{clamped:0}%",
                        SuffixText = "已用",
                        ResetAt = ReadJsonDate(data, "reset_at") ?? ReadJsonDate(data, "nextResetTime"),
                        SortOrder = 1,
                    });
                }
            }

            return new QuotaFetchResult(true, plan, "MiMo · xiaomimimo.com", windows,
                windows.Count > 0 ? "正常" : "无额度窗口");
        }
        catch
        {
            return new QuotaFetchResult(false, "", "MiMo 套餐", Array.Empty<QuotaWindow>(), "解析失败", "接口返回格式无法识别");
        }
    }

    // ==================== 本地会话统计读取（9 大工具全覆盖） ====================

    private TokenUsageSummary ReadLocalStatsSafe(string statsApp)
    {
        try
        {
            string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            var cutoffUtc = DateTimeOffset.UtcNow.AddDays(-31);
            var records = new List<TokenUsageRecord>();

            switch (statsApp)
            {
                case AiToolCatalog.Claude:
                {
                    string cfg = Environment.GetEnvironmentVariable("CLAUDE_CONFIG_DIR")
                        ?? Path.Combine(home, ".claude");
                    records.AddRange(_fileCache.ScanDirectory(Path.Combine(cfg, "projects"), "*.jsonl",
                        LocalSessionParsers.ParseClaudeOrQoderJsonl, cutoffUtc));
                    break;
                }
                case AiToolCatalog.Codex:
                {
                    string codexDir = Environment.GetEnvironmentVariable("CODEX_HOME")
                        ?? Path.Combine(home, ".codex");
                    records.AddRange(_fileCache.ScanDirectory(Path.Combine(codexDir, "sessions"), "*.jsonl",
                        LocalSessionParsers.ParseCodexJsonl, cutoffUtc));
                    if (records.Count == 0 && _sqlite is not null)
                    {
                        string db = Path.Combine(codexDir, "state_5.sqlite");
                        if (File.Exists(db))
                        {
                            long minSec = cutoffUtc.ToUnixTimeSeconds();
                            foreach (var row in _sqlite.Query(db,
                                $"SELECT id, model, tokens_used, updated_at FROM threads WHERE tokens_used > 0 AND updated_at >= {minSec}"))
                            {
                                long tok = ToLong(row, "tokens_used");
                                if (tok <= 0) continue;
                                long ts = ToLong(row, "updated_at");
                                var tsDto = LocalSessionParsers.NormalizeUnixTimestamp(ts) ?? cutoffUtc;
                                if (tsDto < cutoffUtc) continue;
                                string model = ToStr(row, "model") ?? "gpt-5-codex";
                                records.Add(new TokenUsageRecord(
                                    tsDto, model, tok, 0, 0, 0, null, ToStr(row, "id")));
                            }
                        }
                    }
                    break;
                }
                case AiToolCatalog.Kimi:
                {
                    records.AddRange(_fileCache.ScanDirectory(Path.Combine(home, ".kimi", "sessions"), "*.jsonl",
                        LocalSessionParsers.ParseKimiJsonl, cutoffUtc));
                    string deskDir = OperatingSystem.IsMacOS()
                        ? Path.Combine(home, "Library", "Application Support", "kimi-desktop", "kimi-agent")
                        : Path.Combine(appData, "kimi-desktop", "kimi-agent");
                    records.AddRange(_fileCache.ScanDirectory(deskDir, "*.jsonl",
                        LocalSessionParsers.ParseKimiJsonl, cutoffUtc));
                    break;
                }
                case AiToolCatalog.OpenCode:
                {
                    string db = ResolveOpenCodeDbPath(home);
                    if (_sqlite is not null && File.Exists(db))
                    {
                        long minSec = cutoffUtc.ToUnixTimeSeconds();
                        foreach (string tbl in new[] { "session_message", "message" })
                        {
                            try
                            {
                                foreach (var row in _sqlite.Query(db,
                                    $"SELECT id, time_created, data FROM {tbl} WHERE time_created >= {minSec} AND data LIKE '%tokens%'"))
                                {
                                    var rec = LocalSessionParsers.ParseOpenCodeMessageRow(
                                        ToStr(row, "id") ?? "", ToLong(row, "time_created"), ToStr(row, "data") ?? "");
                                    if (rec is not null && rec.TimestampUtc >= cutoffUtc) records.Add(rec);
                                }
                            }
                            catch { }
                        }
                    }
                    break;
                }
                case AiToolCatalog.Qoder:
                case AiToolCatalog.QoderCn:
                {
                    string dir = Path.Combine(home, statsApp == AiToolCatalog.QoderCn ? ".qoder-cn" : ".qoder", "projects");
                    records.AddRange(_fileCache.ScanDirectory(dir, "*.jsonl",
                        LocalSessionParsers.ParseClaudeOrQoderJsonl, cutoffUtc));
                    break;
                }
                case AiToolCatalog.WorkBuddy:
                case AiToolCatalog.WorkBuddyAi:
                {
                    string dir = Path.Combine(home, statsApp == AiToolCatalog.WorkBuddyAi ? ".workbuddy-ai" : ".workbuddy", "projects");
                    records.AddRange(_fileCache.ScanDirectory(dir, "*.jsonl",
                        LocalSessionParsers.ParseWorkBuddyJsonl, cutoffUtc));
                    break;
                }
                case AiToolCatalog.MiniMax:
                {
                    string db = Path.Combine(home, ".minimax", "v2", "sqlite", "runtime-state.sqlite");
                    if (_sqlite is not null && File.Exists(db))
                    {
                        long minSec = cutoffUtc.ToUnixTimeSeconds();
                        try
                        {
                            foreach (var row in _sqlite.Query(db,
                                $"SELECT id, model, ts, input_tokens, output_tokens, reasoning_tokens, cache_read_tokens, cache_write_tokens, cost_usd FROM local_runtime_token_usage WHERE ts >= {minSec}"))
                            {
                                long ts = ToLong(row, "ts");
                                if (LocalSessionParsers.NormalizeUnixTimestamp(ts) is not { } dto || dto < cutoffUtc) continue;
                                records.Add(new TokenUsageRecord(
                                    dto,
                                    ToStr(row, "model") ?? "minimax-m2.5",
                                    ToLong(row, "input_tokens"),
                                    ToLong(row, "output_tokens") + ToLong(row, "reasoning_tokens"),
                                    ToLong(row, "cache_read_tokens"),
                                    ToLong(row, "cache_write_tokens"),
                                    ToNullableDouble(row, "cost_usd"),
                                    $"mm:{ToStr(row, "id")}"));
                            }
                        }
                        catch { }
                    }
                    records.AddRange(_fileCache.ScanDirectory(Path.Combine(home, ".minimax", "sessions"), "*.jsonl",
                        LocalSessionParsers.ParseClaudeOrQoderJsonl, cutoffUtc));
                    break;
                }
                case AiToolCatalog.ZCode:
                {
                    string db = Path.Combine(home, ".zcode", "cli", "db", "db.sqlite");
                    if (_sqlite is not null && File.Exists(db))
                    {
                        long minSec = cutoffUtc.ToUnixTimeSeconds();
                        try
                        {
                            foreach (var row in _sqlite.Query(db,
                                $"SELECT id, model_id, completed_at, input_tokens, output_tokens, reasoning_tokens, cache_read_input_tokens, cache_creation_input_tokens FROM model_usage WHERE completed_at >= {minSec}"))
                            {
                                long ts = ToLong(row, "completed_at");
                                if (LocalSessionParsers.NormalizeUnixTimestamp(ts) is not { } dto || dto < cutoffUtc) continue;
                                records.Add(new TokenUsageRecord(
                                    dto,
                                    ToStr(row, "model_id") ?? "glm-5",
                                    ToLong(row, "input_tokens"),
                                    ToLong(row, "output_tokens") + ToLong(row, "reasoning_tokens"),
                                    ToLong(row, "cache_read_input_tokens"),
                                    ToLong(row, "cache_creation_input_tokens"),
                                    null,
                                    ToStr(row, "id")));
                            }
                        }
                        catch { }
                    }
                    if (records.Count == 0)
                    {
                        records.AddRange(_fileCache.ScanDirectory(Path.Combine(home, ".zcode", "cli", "rollout"), "model-io-*.jsonl",
                            LocalSessionParsers.ParseZCodeRolloutJsonl, cutoffUtc));
                    }
                    break;
                }
                case AiToolCatalog.Antigravity:
                {
                    // Antigravity 会话日志位于 ~/.gemini/antigravity/brain/<id>/.system_generated/logs/transcript.jsonl
                    // 仅匹配精确文件名 transcript.jsonl，跳过同目录庞大的 transcript_full.jsonl 以避免重复计费与大内存占用
                    records.AddRange(_fileCache.ScanDirectory(Path.Combine(home, ".gemini", "antigravity", "brain"), "transcript.jsonl",
                        LocalSessionParsers.ParseAntigravityTranscriptJsonl, cutoffUtc));
                    break;
                }
            }

            return LocalSessionParsers.SummarizeRecords(records, DateTime.Now, Pricing);
        }
        catch
        {
            return TokenUsageSummary.Empty;
        }
    }

    // ==================== 辅助方法 ====================

    private void MaybeSyncPricingCatalogInBackground(DateTimeOffset nowUtc)
    {
        if ((nowUtc - Pricing.LastRemoteSyncUtc) < PricingSyncInterval) return;
        if (Interlocked.CompareExchange(ref _pricingSyncing, 1, 0) != 0) return;

        _ = Task.Run(async () =>
        {
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, "https://openrouter.ai/api/v1/models");
                var (status, body, _) = await SendCheckedAsync(req, CancellationToken.None).ConfigureAwait(false);
                if (status == HttpStatusCode.OK && Pricing.ApplyOpenRouterModelsJson(body, DateTimeOffset.UtcNow) > 0)
                {
                    Directory.CreateDirectory(_cacheDir);
                    string tmp = Path.Combine(_cacheDir, "model-prices.json.tmp");
                    string dst = Path.Combine(_cacheDir, "model-prices.json");
                    await File.WriteAllTextAsync(tmp, body).ConfigureAwait(false);
                    File.Move(tmp, dst, overwrite: true);
                }
            }
            catch { }
            finally
            {
                Interlocked.Exchange(ref _pricingSyncing, 0);
            }
        });
    }

    private async Task<(HttpStatusCode Status, string Body, TimeSpan? RetryAfter)> SendCheckedCoreAsync(
        HttpClient client, HttpRequestMessage req, CancellationToken ct)
    {
        if (req.RequestUri is null || !QuotaSecurityGuard.IsAllowedUrl(req.RequestUri.ToString()))
            throw new InvalidOperationException("拒绝发送非 HTTPS 请求");

        using var resp = await client.SendAsync(req, ct).ConfigureAwait(false);
        TimeSpan? retryAfter = null;
        if (resp.StatusCode == HttpStatusCode.TooManyRequests && resp.Headers.TryGetValues("Retry-After", out var vals))
            retryAfter = RateLimitBackoff.ParseRetryAfterHeader(vals.FirstOrDefault(), DateTimeOffset.UtcNow);
        string body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        return (resp.StatusCode, body, retryAfter);
    }

    private Task<(HttpStatusCode Status, string Body, TimeSpan? RetryAfter)> SendCheckedAsync(
        HttpRequestMessage req, CancellationToken ct)
        => SendCheckedCoreAsync(GetHttpClient(), req, ct);

    private async Task<(HttpStatusCode Status, string Body, TimeSpan? RetryAfter)> SendCheckedWithDirectFallbackAsync(
        Func<HttpRequestMessage> requestFactory, CancellationToken ct)
    {
        using var req1 = requestFactory();
        try
        {
            return await SendCheckedCoreAsync(GetHttpClient(), req1, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpRequestException || (ex is TaskCanceledException && !ct.IsCancellationRequested))
        {
            using var req2 = requestFactory();
            return await SendCheckedCoreAsync(GetDirectHttpClient(), req2, ct).ConfigureAwait(false);
        }
    }

    private static string ResolveOpenCodeDbPath(string home)
    {
        string? envDb = Environment.GetEnvironmentVariable("OPENCODE_DB");
        if (!string.IsNullOrWhiteSpace(envDb)) return envDb;
        string? xdg = Environment.GetEnvironmentVariable("XDG_DATA_HOME");
        if (!string.IsNullOrWhiteSpace(xdg) && Path.IsPathRooted(xdg))
            return Path.Combine(xdg, "opencode", "opencode.db");
        return Path.Combine(home, ".local", "share", "opencode", "opencode.db");
    }

    private static string? TryReadClaudeLocalOAuthToken()
    {
        try
        {
            string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            string cfg = Environment.GetEnvironmentVariable("CLAUDE_CONFIG_DIR") ?? Path.Combine(home, ".claude");
            string path = Path.Combine(cfg, ".credentials.json");
            if (!File.Exists(path)) return null;
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            if (doc.RootElement.TryGetProperty("claudeAiOauth", out var oauth) && oauth.ValueKind == JsonValueKind.Object)
                return ReadJsonString(oauth, "accessToken");
        }
        catch { }
        return null;
    }

    private static string? TryReadCodexLocalToken()
    {
        try
        {
            string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            string dir = Environment.GetEnvironmentVariable("CODEX_HOME") ?? Path.Combine(home, ".codex");
            string path = Path.Combine(dir, "auth.json");
            if (!File.Exists(path)) return null;
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            if (doc.RootElement.TryGetProperty("tokens", out var t) && t.ValueKind == JsonValueKind.Object)
                return ReadJsonString(t, "access_token");
            return ReadJsonString(doc.RootElement, "OPENAI_API_KEY");
        }
        catch { }
        return null;
    }

    /// <summary>只取 URL 的主机名用于日志：完整 URL 的路径/查询串可能含密钥，绝不整条写进日志。</summary>
    private static string SafeHostForLog(string url)
    {
        try { return Uri.TryCreate(url.Trim(), UriKind.Absolute, out var u) ? u.IdnHost : "(无法解析)"; }
        catch { return "(无法解析)"; }
    }

    private static string? TryReadKimiLocalToken()
    {
        try
        {
            string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            foreach (string path in new[]
            {
                Path.Combine(home, ".kimi", "credentials", "kimi-code.json"),
                Path.Combine(home, ".kimi", "auth.json"),
            })
            {
                if (!File.Exists(path)) continue;
                using var doc = JsonDocument.Parse(File.ReadAllText(path));
                string? tok = ReadJsonString(doc.RootElement, "access_token")
                    ?? ReadJsonString(doc.RootElement, "token")
                    ?? ReadJsonString(doc.RootElement, "api_key");
                if (!string.IsNullOrWhiteSpace(tok)) return tok;
            }
        }
        catch { }
        return null;
    }

    private sealed record OpenCodeLocalCred(string AccessToken, string ServerUrl, string OrgId, string OrgName, bool IsExpired);

    private OpenCodeLocalCred? TryReadOpenCodeLocalCredential()
    {
        try
        {
            string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            // 1. 优先读 opencode.db 的 credential / account 表（OpenCode 2.x CLI & 桌面版共用）
            string db = ResolveOpenCodeDbPath(home);
            if (_sqlite is not null && File.Exists(db))
            {
                try
                {
                    foreach (var row in _sqlite.Query(db,
                        "SELECT value FROM credential WHERE active = 1 AND integration_id = 'opencode' ORDER BY time_updated DESC LIMIT 3"))
                    {
                        string? raw = ToStr(row, "value");
                        if (string.IsNullOrWhiteSpace(raw)) continue;
                        using var doc = JsonDocument.Parse(raw);
                        var root = doc.RootElement;
                        string? access = ReadJsonString(root, "access") ?? ReadJsonString(root, "key");
                        if (string.IsNullOrWhiteSpace(access)) continue;

                        bool expired = false;
                        if (ReadJsonDouble(root, "expires") is > 0 and double exp)
                        {
                            long expMs = exp > 1_000_000_000_000 ? (long)exp : (long)exp * 1000L;
                            expired = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() >= expMs;
                        }
                        string server = "https://opencode.ai/console", orgId = "", orgName = "";
                        if (root.TryGetProperty("metadata", out var meta) && meta.ValueKind == JsonValueKind.Object)
                        {
                            server = ReadJsonString(meta, "server") ?? server;
                            orgId = ReadJsonString(meta, "orgID") ?? "";
                            orgName = ReadJsonString(meta, "orgName") ?? "";
                        }
                        return new OpenCodeLocalCred(access, server, orgId, orgName, expired);
                    }
                }
                catch { }
            }

            // 2. 回落 auth.json（OpenCode 1.x / API 密钥配置）
            string authPath = Path.Combine(home, ".local", "share", "opencode", "auth.json");
            if (File.Exists(authPath))
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(authPath));
                if (doc.RootElement.TryGetProperty("opencode", out var oc) && oc.ValueKind == JsonValueKind.Object)
                {
                    string? tok = ReadJsonString(oc, "key") ?? ReadJsonString(oc, "access");
                    if (!string.IsNullOrWhiteSpace(tok))
                        return new OpenCodeLocalCred(tok, "https://opencode.ai/console", "", "", false);
                }
            }
        }
        catch { }
        return null;
    }

    private static string? TryReadQoderLocalToken(string dir)
    {
        try
        {
            foreach (string path in new[]
            {
                Path.Combine(dir, ".auth", "token.json"),
                Path.Combine(dir, ".auth", "session.json"),
            })
            {
                if (!File.Exists(path)) continue;
                using var doc = JsonDocument.Parse(File.ReadAllText(path));
                string? tok = ReadJsonString(doc.RootElement, "access_token") ?? ReadJsonString(doc.RootElement, "token");
                if (!string.IsNullOrWhiteSpace(tok)) return tok;
            }
        }
        catch { }
        return null;
    }

    internal static List<QuotaWindow> ParseOpenCodeGoUsageJson(string body)
    {
        var list = new List<QuotaWindow>();
        try
        {
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return list;
            if (root.TryGetProperty("usage", out var inner) && inner.ValueKind == JsonValueKind.Object)
                root = inner;

            var pairs = new[]
            {
                ("rolling5h", "5h", "5 小时", 0),
                ("five_hour", "5h", "5 小时", 0),
                ("hourly", "5h", "5 小时", 0),
                ("daily", "daily", "每日", 1),
                ("weekly", "weekly", "每周", 2),
                ("monthly", "monthly", "每月", 3),
            };
            var seenKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var (prop, key, title, order) in pairs)
            {
                if (seenKeys.Contains(key)) continue;
                if (!root.TryGetProperty(prop, out var el) || el.ValueKind != JsonValueKind.Object)
                    continue;
                double? pct = ReadJsonDouble(el, "usagePercent")
                    ?? ReadJsonDouble(el, "used_percent")
                    ?? ReadJsonDouble(el, "utilization")
                    ?? ReadJsonDouble(el, "percent");
                double? usedUsd = ReadJsonDouble(el, "usageDollars");
                double? limUsd = ReadJsonDouble(el, "limitDollars");
                if (pct is null && usedUsd is not null && limUsd is > 0)
                    pct = Math.Clamp(usedUsd.Value / limUsd.Value * 100.0, 0, 100);
                if (pct is null) continue;

                DateTimeOffset? resetAt = ReadJsonDate(el, "reset_at") ?? ReadJsonDate(el, "resets_at");
                if (resetAt is null && ReadJsonDouble(el, "resetInSec") is > 0 and double sec)
                    resetAt = DateTimeOffset.UtcNow.AddSeconds(sec);

                string suffix = (usedUsd is not null && limUsd is > 0)
                    ? $"${usedUsd.Value:0.00}/${limUsd.Value:0.##}"
                    : "已用";

                list.Add(new QuotaWindow
                {
                    Key = key,
                    Title = title,
                    UsedPercent = Math.Clamp(pct.Value, 0, 100),
                    ValueText = $"{Math.Clamp(pct.Value, 0, 100):0}%",
                    SuffixText = suffix,
                    ResetAt = resetAt,
                    SortOrder = order,
                });
                seenKeys.Add(key);
            }
        }
        catch { }
        return list;
    }

    private static List<QuotaWindow> ParseCreditsResponse(string body, string unit)
    {
        var list = new List<QuotaWindow>();
        try
        {
            using var doc = JsonDocument.Parse(body);
            var data = doc.RootElement.TryGetProperty("data", out var d) && d.ValueKind == JsonValueKind.Object
                ? d : doc.RootElement;

            void TryAdd(string prop, string key, string title, int order)
            {
                double? val = ReadJsonDouble(data, prop);
                if (val is null || val.Value <= 0) return;
                list.Add(new QuotaWindow
                {
                    Key = key,
                    Title = title,
                    ValueText = $"{val.Value:0.#}",
                    SuffixText = unit,
                    IsBalance = true,
                    BalanceAmount = val.Value,
                    Currency = unit,
                    SortOrder = order,
                });
            }

            TryAdd("package_credits", "pkg", "套餐积分", 0);
            TryAdd("gift_credits", "gift", "赠送积分", 1);
            TryAdd("purchased_credits", "buy", "加购积分", 2);
            TryAdd("reward_credits", "reward", "奖励积分", 3);
            if (list.Count == 0) TryAdd("total_credits", "total", "可用积分", 0);
            if (list.Count == 0) TryAdd("balance", "bal", "可用积分", 0);
        }
        catch { }
        return list;
    }

    private static bool IsProcessRunning(string name)
    {
        try
        {
            var procs = Process.GetProcessesByName(name);
            bool any = procs.Length > 0;
            foreach (var p in procs) p.Dispose();
            return any;
        }
        catch { return false; }
    }

    private static async Task<string?> RunShortCliAsync(string fileName, string args, int timeoutMs, CancellationToken ct)
    {
        Process? p = null;
        try
        {
            p = new Process
            {
                StartInfo = new ProcessStartInfo
                {
                    FileName = fileName,
                    Arguments = args,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                },
            };
            if (!p.Start()) return null;
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(timeoutMs);
            // 并发排空 stdout 与 stderr，防止 stderr 写满管道引发死锁；输出上限 1 MiB 防异常子进程撑爆内存
            var outTask = ReadBoundedTextAsync(p.StandardOutput, 1024 * 1024, cts.Token);
            var errTask = ReadBoundedTextAsync(p.StandardError, 64 * 1024, cts.Token);
            await Task.WhenAll(outTask, errTask).ConfigureAwait(false);
            await p.WaitForExitAsync(cts.Token).ConfigureAwait(false);
            return outTask.Result;
        }
        catch
        {
            if (p is not null)
            {
                try { if (!p.HasExited) p.Kill(entireProcessTree: true); } catch { }
            }
            return null;
        }
        finally
        {
            p?.Dispose();
        }
    }

    private static async Task<string> ReadBoundedTextAsync(StreamReader reader, int maxChars, CancellationToken ct)
    {
        var sb = new System.Text.StringBuilder();
        var buf = new char[4096];
        while (true)
        {
            int n = await reader.ReadAsync(buf.AsMemory(), ct).ConfigureAwait(false);
            if (n <= 0) break;
            int remaining = maxChars - sb.Length;
            if (remaining > 0) sb.Append(buf, 0, Math.Min(n, remaining));
            // 超限后继续排空丢弃，避免子进程写满管道死锁
        }
        return sb.ToString();
    }

    private static QuotaColumnSnapshot MakeEmptySnapshot(QuotaColumnConfig col, bool isLoading)
        => new(col.Clone(), "", "", Array.Empty<QuotaWindow>(), TokenUsageSummary.Empty,
            null, false, isLoading ? "读取中…" : "点击刷新", null, null, false, isLoading);

    private void EmitUpdated() => Updated?.Invoke(GetSnapshots());

    private static string? ReadJsonString(JsonElement el, string prop)
        => el.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static double? ReadJsonDouble(JsonElement el, string prop)
    {
        if (!el.TryGetProperty(prop, out var v)) return null;
        if (v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out double d) && double.IsFinite(d)) return d;
        if (v.ValueKind == JsonValueKind.String && double.TryParse(v.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out double sd)) return sd;
        return null;
    }

    private static DateTimeOffset? ReadJsonDate(JsonElement el, string prop)
    {
        if (!el.TryGetProperty(prop, out var v)) return null;
        if (v.ValueKind == JsonValueKind.String && DateTimeOffset.TryParse(v.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var dt))
            return dt;
        if (v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out long n) && n > 0)
            return LocalSessionParsers.NormalizeUnixTimestamp(n);
        return null;
    }

    private static long ToLong(Dictionary<string, object?> row, string col)
    {
        if (!row.TryGetValue(col, out var v) || v is null || v is DBNull) return 0;
        try { return Math.Max(0, Convert.ToInt64(v, CultureInfo.InvariantCulture)); }
        catch { return 0; }
    }

    private static double? ToNullableDouble(Dictionary<string, object?> row, string col)
    {
        if (!row.TryGetValue(col, out var v) || v is null || v is DBNull) return null;
        try
        {
            double d = Convert.ToDouble(v, CultureInfo.InvariantCulture);
            return double.IsFinite(d) && d >= 0 ? d : null;
        }
        catch { return null; }
    }

    private static string? ToStr(Dictionary<string, object?> row, string col)
        => row.TryGetValue(col, out var v) && v is not null && v is not DBNull ? Convert.ToString(v, CultureInfo.InvariantCulture) : null;

    public void Dispose()
    {
        _disposed = true;
        if (_ownsHttp) Volatile.Read(ref _http)?.Dispose();
        if (_ownsDirectHttp) Volatile.Read(ref _directHttp)?.Dispose();
    }
}
