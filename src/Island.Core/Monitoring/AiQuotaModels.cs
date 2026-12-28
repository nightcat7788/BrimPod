using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Island.Core.Monitoring;

/// <summary>
/// AI 开发工具额度与本地 Token 统计的跨平台核心数据模型、429 退避、HTTPS 校验与请求去重。
/// 零外部 NuGet 依赖，供 Island.App (Windows WPF)、Island.Avalonia (macOS) 与 Island.Tests 共用。
/// </summary>
public enum QuotaAuthKind
{
    LocalSession,
    ApiKey,
    BrowserLogin,
    LocalOrApiKey,
    None,
}

public enum QuotaSeverity
{
    Normal,
    Warning,  // >= 70% used (or <= 30% remaining)
    Critical, // >= 90% used (or <= 10% remaining)
}

public sealed record AiToolDescriptor(
    string Id,
    string DisplayName,
    string ShortLetter,
    string DefaultColorHex,
    bool SupportsQuota,
    bool SupportsStats,
    QuotaAuthKind AuthKind,
    bool BalanceBased = false,
    string? OfficialDomain = null,
    string? Hint = null);

public static class AiToolCatalog
{
    public const string None = "none";
    public const string Claude = "claude";
    public const string Codex = "codex";
    public const string Kimi = "kimi";
    public const string KimiApi = "kimi_api";
    public const string KimiPlatform = "kimi_platform";
    public const string OpenCode = "opencode";
    public const string OpenCodeGo = "opencode_go";
    public const string Antigravity = "antigravity";
    public const string Qoder = "qoder";
    public const string QoderCn = "qoder_cn";
    public const string WorkBuddy = "workbuddy";
    public const string WorkBuddyAi = "workbuddy_ai";
    public const string MiniMax = "minimax";
    public const string ZCode = "zcode";
    public const string TraeCn = "trae_cn";
    public const string Trae = "trae";
    public const string Kiro = "kiro";
    public const string Glm = "glm";
    public const string MiMo = "mimo";

    public static readonly IReadOnlyList<AiToolDescriptor> All = new AiToolDescriptor[]
    {
        new(Claude,       "Claude Code",   "C", "#D97757", true,  true,  QuotaAuthKind.LocalOrApiKey, false, "api.anthropic.com",
            "读取本机 ~/.claude 登录与会话记录，或填写官方凭证"),
        new(Codex,        "Codex",         "X", "#10A37F", true,  true,  QuotaAuthKind.LocalOrApiKey, false, "chatgpt.com",
            "读取本机 ~/.codex 会话与登录，或填写 OpenAI API Key"),
        new(Kimi,         "Kimi Code",     "K", "#38BDF8", true,  true,  QuotaAuthKind.LocalOrApiKey, false, "api.kimi.com",
            "读取本机 Kimi Code CLI/桌面/VS Code 登录与会话"),
        new(KimiApi,      "Kimi Code API", "K", "#38BDF8", true,  false, QuotaAuthKind.ApiKey,        false, "api.kimi.com",
            "填写 Kimi Code 控制台 API 密钥（sk-kimi- 开头）"),
        new(KimiPlatform, "Kimi 开放平台", "K", "#0EA5E9", true,  false, QuotaAuthKind.ApiKey,        true,  "api.moonshot.cn",
            "填写 Kimi 开放平台按量计费 API 密钥，显示现金/代金券余额"),
        new(OpenCode,     "OpenCode",      "O", "#F97316", true,  true,  QuotaAuthKind.LocalSession,  false, "opencode.ai",
            "读取本机 opencode.db 令牌用量、费用与 OpenCode Go 订阅额度"),
        new(OpenCodeGo,   "OpenCode Go",   "O", "#F97316", true,  false, QuotaAuthKind.ApiKey,        false, "opencode.ai",
            "填写 OpenCode Console API 密钥（oc_sk_ 开头）"),
        new(Antigravity,  "Antigravity",   "A", "#6366F1", true,  true,  QuotaAuthKind.LocalSession,  false, null,
            "检测运行中的 Antigravity 桌面版/IDE；可按需开启 agy CLI 读取（>=5分钟冷却）"),
        new(Qoder,        "Qoder",         "Q", "#22C55E", true,  true,  QuotaAuthKind.LocalSession,  false, "qoder.com",
            "读取 Qoder 国际版桌面/CLI/IDE 积分与项目会话统计"),
        new(QoderCn,      "Qoder CN",      "Q", "#16A34A", true,  true,  QuotaAuthKind.LocalSession,  false, "qoder.com.cn",
            "读取 Qoder CN 国内版桌面/CLI/IDE 积分与项目会话统计"),
        new(WorkBuddy,    "WorkBuddy",     "W", "#EC4899", true,  true,  QuotaAuthKind.BrowserLogin,  true,  "www.workbuddy.cn",
            "独立浏览器登录 www.workbuddy.cn 查询积分；本地读取 ~/.workbuddy 会话"),
        new(WorkBuddyAi,  "WorkBuddy AI",  "W", "#DB2777", true,  true,  QuotaAuthKind.BrowserLogin,  true,  "www.workbuddy.ai",
            "独立浏览器登录 www.workbuddy.ai 查询积分；本地读取 ~/.workbuddy-ai 会话"),
        new(MiniMax,      "MiniMax Code",  "M", "#EF4444", true,  true,  QuotaAuthKind.LocalOrApiKey, false, "www.minimaxi.com",
            "读取 ~/.minimax 本地 Token 统计，并支持 Coding Plan API Key 查询额度"),
        new(ZCode,        "ZCode",         "Z", "#8B5CF6", true,  true,  QuotaAuthKind.LocalOrApiKey, false, "open.bigmodel.cn",
            "读取 ~/.zcode/cli 本地数据库与 rollout 统计，支持登录/API Key 查询额度"),
        new(TraeCn,       "TRAE CN",       "T", "#06B6D4", true,  false, QuotaAuthKind.LocalOrApiKey, false, "api.trae.com.cn",
            "检测本机 TRAE CN 并支持填写 Bearer JWT 令牌查询官方订阅额度"),
        new(Trae,         "TRAE",          "T", "#0EA5E9", true,  false, QuotaAuthKind.LocalOrApiKey, false, "api.trae.ai",
            "检测本机 TRAE 并支持填写 Bearer JWT 令牌查询官方订阅额度"),
        new(Kiro,         "Kiro",          "K", "#A855F7", true,  false, QuotaAuthKind.LocalSession,  false, null,
            "只读检测本机 ~/.kiro 与 AWS SSO 登录缓存状态"),
        new(Glm,          "GLM 套餐",      "G", "#3B82F6", true,  false, QuotaAuthKind.ApiKey,        false, "open.bigmodel.cn",
            "填写智谱 GLM Coding Plan API Key 查询套餐额度"),
        new(MiMo,         "MiMo 套餐",     "M", "#FF6700", true,  false, QuotaAuthKind.ApiKey,        false, "api.xiaomimimo.com",
            "填写小米 MiMo 套餐密钥（tp- 开头）查询额度"),
        new(None,         "无",            "·", "#64748B", false, false, QuotaAuthKind.None,          false, null,
            "不读取该项"),
    };

    private static readonly Dictionary<string, AiToolDescriptor> ById =
        All.ToDictionary(d => d.Id, StringComparer.OrdinalIgnoreCase);

    public static AiToolDescriptor Find(string? id)
        => !string.IsNullOrWhiteSpace(id) && ById.TryGetValue(id, out var d) ? d : ById[None];

    public static IReadOnlyList<AiToolDescriptor> QuotaSources =>
        All.Where(d => d.SupportsQuota || d.Id == None).ToArray();

    public static IReadOnlyList<AiToolDescriptor> StatsApps =>
        All.Where(d => d.SupportsStats || d.Id == None).ToArray();
}

public sealed record QuotaWindow
{
    public string Key { get; init; } = "";
    public string Title { get; init; } = "";
    /// <summary>0..100 已用百分比；余额型无目标金额时为 null。</summary>
    public double? UsedPercent { get; init; }
    public string ValueText { get; init; } = "";
    public string SuffixText { get; init; } = "";
    public DateTimeOffset? ResetAt { get; init; }
    public string ResetText { get; init; } = "";
    public bool IsBalance { get; init; }
    public double? BalanceAmount { get; init; }
    public double? SpentAmount { get; init; }
    public string Currency { get; init; } = "$";
    /// <summary>窗口周期排序（越小越靠外环：0=5h, 1=日, 2=周, 3=月, 4=余额/积分, 5=工具调用/其他）。</summary>
    public int SortOrder { get; init; } = 3;

    /// <summary>计算 0..100 的已用百分比（含目标金额换算）。无比例返回 null。</summary>
    public double? ComputeUsedPercent(double? targetAmount)
    {
        if (UsedPercent is { } u && double.IsFinite(u))
            return Math.Clamp(u, 0, 100);
        if (targetAmount is > 0 and double t && double.IsFinite(t))
        {
            if (IsBalance && BalanceAmount is { } bal && double.IsFinite(bal))
            {
                double remPct = Math.Clamp(bal / t * 100.0, 0, 100);
                return Math.Clamp(100.0 - remPct, 0, 100);
            }
            if (SpentAmount is { } spent && double.IsFinite(spent))
                return Math.Clamp(spent / t * 100.0, 0, 100);
        }
        return null;
    }

    /// <summary>按“已用/剩余”显示模式返回进度条与环的百分比（0..100）。</summary>
    public double? ComputeDisplayPercent(double? targetAmount, bool showRemaining)
    {
        double? used = ComputeUsedPercent(targetAmount);
        if (used is null) return null;
        return showRemaining ? Math.Clamp(100.0 - used.Value, 0, 100) : used.Value;
    }

    public QuotaSeverity ComputeSeverity(double? targetAmount, int warningUsedPercent = 70, int criticalUsedPercent = 90)
    {
        double? used = ComputeUsedPercent(targetAmount);
        if (used is null) return QuotaSeverity.Normal;
        int warn = Math.Clamp(warningUsedPercent, 1, 98);
        int crit = Math.Clamp(criticalUsedPercent, warn + 1, 100);
        if (used.Value >= crit) return QuotaSeverity.Critical;
        if (used.Value >= warn) return QuotaSeverity.Warning;
        return QuotaSeverity.Normal;
    }
}

public sealed class QuotaColumnConfig
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..10];
    public string QuotaSource { get; set; } = AiToolCatalog.Claude;
    public string StatsApp { get; set; } = AiToolCatalog.Claude;
    public string DisplayName { get; set; } = "";
    public string ColorHex { get; set; } = "";
    public double? TargetAmount { get; set; }
    public bool? ShowRemaining { get; set; }
    public string[]? RingSlots { get; set; }
    public bool OnlineEnabled { get; set; } = true;
    public bool CliProbeEnabled { get; set; } = false;
    public bool Enabled { get; set; } = true;

    [JsonIgnore]
    public string EffectiveName
    {
        get
        {
            if (!string.IsNullOrWhiteSpace(DisplayName)) return DisplayName.Trim();
            if (QuotaSource != AiToolCatalog.None) return AiToolCatalog.Find(QuotaSource).DisplayName;
            return AiToolCatalog.Find(StatsApp).DisplayName;
        }
    }

    [JsonIgnore]
    public string EffectiveColorHex
    {
        get
        {
            if (!string.IsNullOrWhiteSpace(ColorHex) && ColorHex.StartsWith('#') && ColorHex.Length is 7 or 9)
                return ColorHex;
            if (QuotaSource != AiToolCatalog.None) return AiToolCatalog.Find(QuotaSource).DefaultColorHex;
            return AiToolCatalog.Find(StatsApp).DefaultColorHex;
        }
    }

    [JsonIgnore]
    public string EffectiveLetter
    {
        get
        {
            if (!string.IsNullOrWhiteSpace(DisplayName))
                return DisplayName.Trim()[..1].ToUpperInvariant();
            var desc = QuotaSource != AiToolCatalog.None
                ? AiToolCatalog.Find(QuotaSource)
                : AiToolCatalog.Find(StatsApp);
            return desc.ShortLetter;
        }
    }

    public QuotaColumnConfig Clone() => new()
    {
        Id = Id,
        QuotaSource = QuotaSource,
        StatsApp = StatsApp,
        DisplayName = DisplayName,
        ColorHex = ColorHex,
        TargetAmount = TargetAmount,
        ShowRemaining = ShowRemaining,
        RingSlots = RingSlots?.ToArray(),
        OnlineEnabled = OnlineEnabled,
        CliProbeEnabled = CliProbeEnabled,
        Enabled = Enabled,
    };

    public static List<QuotaColumnConfig> ParseList(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return new();
        try
        {
            var list = JsonSerializer.Deserialize<List<QuotaColumnConfig>>(json);
            if (list is null) return new();
            foreach (var c in list)
            {
                if (string.IsNullOrWhiteSpace(c.Id)) c.Id = Guid.NewGuid().ToString("N")[..10];
                if (string.IsNullOrWhiteSpace(c.QuotaSource)) c.QuotaSource = AiToolCatalog.None;
                if (string.IsNullOrWhiteSpace(c.StatsApp)) c.StatsApp = AiToolCatalog.None;
                if (c.TargetAmount is <= 0 || (c.TargetAmount.HasValue && !double.IsFinite(c.TargetAmount.Value)))
                    c.TargetAmount = null;
            }
            return list;
        }
        catch
        {
            return new();
        }
    }

    public static string SerializeList(IEnumerable<QuotaColumnConfig> list)
        => JsonSerializer.Serialize(list);
}

public sealed record TokenUsageRecord(
    DateTimeOffset TimestampUtc,
    string Model,
    long InputTokens,
    long OutputTokens,
    long CacheReadTokens,
    long CacheWriteTokens,
    double? RecordedCostUsd,
    string? DedupKey);

public sealed record ModelUsageRow(
    string Model,
    long TodayTokens,
    long WeekTokens,
    long MonthTokens,
    long TodayInput,
    long TodayOutput,
    long TodayCacheRead,
    long TodayCacheWrite,
    long WeekInput,
    long WeekOutput,
    long WeekCacheRead,
    long WeekCacheWrite,
    double TodayCostUsd,
    double WeekCostUsd,
    double MonthCostUsd,
    bool HasPricing);

public sealed record TokenUsageSummary(
    long TodayInput,
    long TodayOutput,
    long TodayCacheRead,
    long TodayCacheWrite,
    double TodayCostUsd,
    long WeekInput,
    long WeekOutput,
    long WeekCacheRead,
    long WeekCacheWrite,
    double WeekCostUsd,
    long MonthTokens,
    double MonthCostUsd,
    IReadOnlyList<ModelUsageRow> Models,
    bool HasAnyRecord)
{
    public static readonly TokenUsageSummary Empty = new(
        0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, Array.Empty<ModelUsageRow>(), false);

    public long TodayTotalTokens => TodayInput + TodayOutput + TodayCacheRead + TodayCacheWrite;
    public long WeekTotalTokens => WeekInput + WeekOutput + WeekCacheRead + WeekCacheWrite;
}

public sealed record QuotaFetchResult(
    bool Success,
    string PlanName,
    string SourceSubtitle,
    IReadOnlyList<QuotaWindow> Windows,
    string StatusText,
    string? ErrorMessage = null,
    bool IsRateLimited = false,
    TimeSpan? RetryAfter = null,
    bool RequiresAuth = false,
    DateTimeOffset? SourceTimestampUtc = null);

public sealed record QuotaColumnSnapshot(
    QuotaColumnConfig Config,
    string PlanName,
    string SourceSubtitle,
    IReadOnlyList<QuotaWindow> Windows,
    TokenUsageSummary Usage,
    DateTimeOffset? UpdatedAtUtc,
    bool IsStale,
    string StatusText,
    string? ErrorMessage,
    DateTimeOffset? NextAllowedFetchUtc,
    bool RequiresAuth,
    bool IsLoading)
{
    public QuotaWindow? PrimaryWindow
    {
        get
        {
            if (Windows.Count == 0) return null;
            var balance = Windows.FirstOrDefault(w => w.IsBalance);
            if (balance is not null) return balance;
            return Windows
                .OrderByDescending(w => w.ComputeUsedPercent(Config.TargetAmount) ?? -1)
                .First();
        }
    }

    /// <summary>
    /// 选择收起态配额环要显示的窗口（1~3 个）。
    /// nested=false: 返回 1 个（有余额项优先，否则已用比例最高项）；
    /// nested=true: 默认按 SortOrder 从短周期到长周期取最多 3 个（外环→中环→内环），或按自定义 RingSlots。
    /// </summary>
    public IReadOnlyList<QuotaWindow?> SelectRingWindows(bool nested)
    {
        if (!nested)
            return PrimaryWindow is { } p ? new QuotaWindow?[] { p } : Array.Empty<QuotaWindow?>();

        if (Config.RingSlots is { Length: > 0 } slots)
        {
            var res = new List<QuotaWindow?>(3);
            var usedKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < Math.Min(3, slots.Length); i++)
            {
                string key = slots[i];
                if (string.IsNullOrWhiteSpace(key) || key == "none")
                {
                    res.Add(null);
                    continue;
                }
                var match = Windows.FirstOrDefault(w =>
                    string.Equals(w.Key, key, StringComparison.OrdinalIgnoreCase) && usedKeys.Add(w.Key));
                res.Add(match);
            }
            return res;
        }

        return Windows
            .OrderBy(w => w.SortOrder)
            .Take(3)
            .Cast<QuotaWindow?>()
            .ToArray();
    }
}

/// <summary>
/// 429 指数退避状态机（2 → 4 → 8 → 16 → 30 分钟），严格遵循 Retry-After（>7天视作无效），
/// 退避期内手动刷新也不绕过。
/// </summary>
public sealed class RateLimitBackoff
{
    private static readonly int[] StepMinutes = { 2, 4, 8, 16, 30 };
    private static readonly TimeSpan MaxRetryAfter = TimeSpan.FromDays(7);

    private readonly Dictionary<string, (int Failures, DateTimeOffset UntilUtc)> _state =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly object _gate = new();

    public DateTimeOffset? GetBlockedUntil(string key, DateTimeOffset nowUtc)
    {
        lock (_gate)
        {
            if (!_state.TryGetValue(key, out var s)) return null;
            if (nowUtc >= s.UntilUtc) return null;
            return s.UntilUtc;
        }
    }

    public bool IsBlocked(string key, DateTimeOffset nowUtc) => GetBlockedUntil(key, nowUtc) is not null;

    public DateTimeOffset RecordRateLimit(string key, DateTimeOffset nowUtc, TimeSpan? retryAfter = null)
    {
        lock (_gate)
        {
            int failures = _state.TryGetValue(key, out var prev) ? prev.Failures + 1 : 1;
            TimeSpan delay;
            if (retryAfter is { } ra && ra > TimeSpan.Zero && ra <= MaxRetryAfter)
            {
                delay = ra;
            }
            else
            {
                int idx = Math.Clamp(failures - 1, 0, StepMinutes.Length - 1);
                delay = TimeSpan.FromMinutes(StepMinutes[idx]);
            }
            var until = nowUtc + delay;
            _state[key] = (failures, until);
            return until;
        }
    }

    public void RecordSuccess(string key)
    {
        lock (_gate) _state.Remove(key);
    }

    public static TimeSpan? ParseRetryAfterHeader(string? headerValue, DateTimeOffset nowUtc)
    {
        if (string.IsNullOrWhiteSpace(headerValue)) return null;
        string trimmed = headerValue.Trim();
        if (long.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out long seconds))
        {
            if (seconds <= 0) return null;
            var span = TimeSpan.FromSeconds(seconds);
            return span <= MaxRetryAfter ? span : null;
        }
        if (DateTimeOffset.TryParse(trimmed, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var dt))
        {
            var span = dt - nowUtc;
            return span > TimeSpan.Zero && span <= MaxRetryAfter ? span : null;
        }
        return null;
    }
}

/// <summary>URL 安全守卫：强制 HTTPS，仅允许本机环回使用 HTTP。</summary>
public static class QuotaSecurityGuard
{
    public static bool IsAllowedUrl(string? url, bool allowLocalHttp = true)
    {
        if (string.IsNullOrWhiteSpace(url)) return false;
        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri)) return false;
        if (string.Equals(uri.Scheme, "https", StringComparison.OrdinalIgnoreCase))
            return !string.IsNullOrWhiteSpace(uri.Host);
        if (allowLocalHttp && string.Equals(uri.Scheme, "http", StringComparison.OrdinalIgnoreCase))
        {
            string host = uri.Host.ToLowerInvariant();
            return host is "localhost" or "127.0.0.1" or "::1" or "[::1]";
        }
        return false;
    }

    /// <summary>
    /// 凭据可发往的官方域名后缀（小写）。只用于「把凭据发到环境变量指定的自定义站」这一处——
    /// <see cref="AiQuotaEngine"/> 会把 Kimi 本机登录 token / 用户 API Key 作为 Bearer 发给
    /// <c>KIMI_CODE_BASE_URL</c> 指定的任意 HTTPS 域名，等于给了恶意软件一条外带 token 的通道
    /// （2026-12-08 审查 P2-2）。域名取自引擎里已硬编码的官方端点，不凭空新增。
    /// </summary>
    private static readonly string[] KimiOfficialHostSuffixes =
    {
        "kimi.com", "kimi.ai", "kimi.cn", "moonshot.cn", "moonshot.ai", "kimi.com.cn",
    };

    /// <summary>
    /// 自定义站地址是否允许接收 <b>Kimi</b> 凭据：HTTPS 且主机落在 Kimi/Moonshot 官方域名下。
    ///
    /// 有意收窄的范围：只约束「环境变量指定的站」。OpenCode 凭据里 <c>metadata.server</c>
    /// 是该凭据自带的服务器地址（自建 OpenCode 服务器的用户依赖它），不在本方法约束内。
    /// 本机环回（localhost / 127.0.0.1）同样放行——本机代理是合法用法，且不构成外带。
    /// </summary>
    public static bool IsAllowedKimiCredentialHost(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return false;
        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri)) return false;
        if (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp) return false;

        string host = uri.IdnHost.ToLowerInvariant().TrimEnd('.');
        if (uri.Scheme == Uri.UriSchemeHttp)
            return host is "localhost" or "127.0.0.1" or "::1" or "[::1]";

        // 本机环回走 HTTPS 也放行（如 https://localhost:8443 的本地代理）
        if (host is "localhost" or "127.0.0.1" or "::1" or "[::1]") return true;

        foreach (string suffix in KimiOfficialHostSuffixes)
        {
            // 精确等于后缀，或是其子域；用 "." 前缀防止 evilkimi.com / kimi.com.evil.net 这类伪装
            if (host.Equals(suffix, StringComparison.Ordinal)
                || host.EndsWith("." + suffix, StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    public static bool IsOfficialOpenCodeHost(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return false;
        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri)) return false;
        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)) return false;
        string host = uri.IdnHost.ToLowerInvariant().TrimEnd('.');
        return host.Equals("opencode.ai", StringComparison.Ordinal)
            || host.EndsWith(".opencode.ai", StringComparison.Ordinal);
    }

    public static string NormalizeBaseUrl(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";
        string trimmed = raw.Trim();
        if (Uri.TryCreate(trimmed, UriKind.Absolute, out var uri)
            && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp))
        {
            string authority = uri.IsDefaultPort ? $"{uri.Scheme}://{uri.IdnHost}" : $"{uri.Scheme}://{uri.IdnHost}:{uri.Port}";
            string path = uri.AbsolutePath.TrimEnd('/');
            trimmed = authority + path;
        }
        else
        {
            trimmed = trimmed.TrimEnd('/');
        }
        if (trimmed.EndsWith("/v1", StringComparison.OrdinalIgnoreCase))
            trimmed = trimmed[..^3].TrimEnd('/');
        return trimmed;
    }
}

/// <summary>多列请求与合计去重器。</summary>
public static class QuotaDeduplicator
{
    public static string QuotaFetchKey(QuotaColumnConfig col)
    {
        var desc = AiToolCatalog.Find(col.QuotaSource);
        if (desc.AuthKind is QuotaAuthKind.ApiKey or QuotaAuthKind.LocalOrApiKey)
            return $"{col.QuotaSource}::{col.Id}::{col.OnlineEnabled}::{col.CliProbeEnabled}";
        return $"{col.QuotaSource}::{col.OnlineEnabled}::{col.CliProbeEnabled}";
    }

    public static (long TodayTokens, double TodayCost, long WeekTokens, double WeekCost) ComputeUniqueTotals(
        IEnumerable<QuotaColumnSnapshot> snapshots)
    {
        var seenApps = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        long tTok = 0, wTok = 0;
        double tCost = 0, wCost = 0;
        foreach (var snap in snapshots)
        {
            if (!snap.Config.Enabled) continue;
            string app = snap.Config.StatsApp;
            if (string.IsNullOrWhiteSpace(app) || app == AiToolCatalog.None) continue;
            if (!seenApps.Add(app)) continue;
            tTok += snap.Usage.TodayTotalTokens;
            tCost += snap.Usage.TodayCostUsd;
            wTok += snap.Usage.WeekTotalTokens;
            wCost += snap.Usage.WeekCostUsd;
        }
        return (tTok, tCost, wTok, wCost);
    }
}

/// <summary>格式化工具：Token 缩写、费用、重置倒计时。</summary>
public static class QuotaFormat
{
    public static string FormatTokens(long tokens)
    {
        if (tokens < 0) tokens = 0;
        if (tokens < 1_000) return tokens.ToString(CultureInfo.InvariantCulture);
        if (tokens < 1_000_000) return $"{tokens / 1_000.0:0.#}K";
        if (tokens < 1_000_000_000) return $"{tokens / 1_000_000.0:0.##}M";
        return $"{tokens / 1_000_000_000.0:0.##}B";
    }

    public static string FormatUsd(double usd)
    {
        if (!double.IsFinite(usd) || usd <= 0) return "$0.00";
        if (usd < 0.01) return "$<0.01";
        if (usd < 100) return $"${usd:0.00}";
        return $"${usd:0.0}";
    }

    public static string FormatCountdown(DateTimeOffset? resetAt, DateTimeOffset nowUtc)
    {
        if (resetAt is null) return "";
        var left = resetAt.Value - nowUtc;
        if (left <= TimeSpan.Zero) return "即将重置";
        if (left.TotalMinutes < 1) return "<1分后";
        if (left.TotalHours < 1) return $"{(int)Math.Ceiling(left.TotalMinutes)}分后";
        if (left.TotalDays < 1) return $"{(int)left.TotalHours}时{left.Minutes}分后";
        return $"{(int)left.TotalDays}天{left.Hours}时后";
    }
}
