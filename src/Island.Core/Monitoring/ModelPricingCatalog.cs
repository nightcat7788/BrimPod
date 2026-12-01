using System.Globalization;
using System.IO;
using System.Text.Json;

namespace Island.Core.Monitoring;

/// <summary>每百万 Token 单价（美元）。</summary>
public sealed record ModelPrice(
    double InputPerMillion,
    double OutputPerMillion,
    double CacheReadPerMillion = 0,
    double CacheWritePerMillion = 0)
{
    public double EstimateCost(long input, long output, long cacheRead, long cacheWrite)
    {
        double cost =
            (Math.Max(0, input) * InputPerMillion
            + Math.Max(0, output) * OutputPerMillion
            + Math.Max(0, cacheRead) * (CacheReadPerMillion > 0 ? CacheReadPerMillion : InputPerMillion * 0.1)
            + Math.Max(0, cacheWrite) * (CacheWritePerMillion > 0 ? CacheWritePerMillion : InputPerMillion * 1.25))
            / 1_000_000.0;
        return double.IsFinite(cost) && cost > 0 ? cost : 0;
    }
}

/// <summary>
/// 模型费用估算单价目录：
/// 优先级：用户自定义单价 &gt; OpenRouter 每日缓存单价 &gt; 内置主流模型官方单价。
/// 别名类模型（如 kimi-for-coding）默认只统计 Token 不估算费用，除非用户手动添加单价。
/// </summary>
public sealed class ModelPricingCatalog
{
    private readonly Dictionary<string, ModelPrice> _builtin = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, ModelPrice> _remote = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, ModelPrice> _custom = new(StringComparer.OrdinalIgnoreCase);
    // 解析结果缓存：同一模型名只做一次归一化 + 最长前缀扫描（原来每条会话记录都要扫约 1500 个单价条目）
    private readonly Dictionary<string, ModelPrice?> _resolved = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _gate = new();

    private static readonly HashSet<string> TokenOnlyAliases = new(StringComparer.OrdinalIgnoreCase)
    {
        "kimi-for-coding",
        "kimi-for-coding-highspeed",
        "auto",
        "default",
        "unknown",
    };

    public DateTimeOffset LastRemoteSyncUtc { get; private set; }

    public ModelPricingCatalog()
    {
        SeedBuiltin();
    }

    private void SeedBuiltin()
    {
        // Claude
        Add("claude-opus-4-6",   15.0, 75.0, 1.50, 18.75);
        Add("claude-opus-4-5",   15.0, 75.0, 1.50, 18.75);
        Add("claude-opus-4",     15.0, 75.0, 1.50, 18.75);
        Add("claude-sonnet-4-6",  3.0, 15.0, 0.30,  3.75);
        Add("claude-sonnet-4-5",  3.0, 15.0, 0.30,  3.75);
        Add("claude-sonnet-4",    3.0, 15.0, 0.30,  3.75);
        Add("claude-3-7-sonnet",  3.0, 15.0, 0.30,  3.75);
        Add("claude-3-5-sonnet",  3.0, 15.0, 0.30,  3.75);
        Add("claude-haiku-4-5",   1.0,  5.0, 0.10,  1.25);
        Add("claude-3-5-haiku",   0.8,  4.0, 0.08,  1.00);

        // OpenAI / Codex
        Add("gpt-5.4",            2.50, 15.0, 0.25, 0);
        Add("gpt-5.3-codex",      1.75, 14.0, 0.175, 0);
        Add("gpt-5.2-codex",      1.75, 14.0, 0.175, 0);
        Add("gpt-5-codex",        1.25, 10.0, 0.125, 0);
        Add("gpt-5",              1.25, 10.0, 0.125, 0);
        Add("gpt-5-mini",         0.25,  2.0, 0.025, 0);
        Add("gpt-4.1",            2.00,  8.0, 0.50,  0);
        Add("gpt-4.1-mini",       0.40,  1.6, 0.10,  0);
        Add("gpt-4o",             2.50, 10.0, 1.25,  0);
        Add("o3",                 2.00,  8.0, 0.50,  0);
        Add("o4-mini",            1.10,  4.4, 0.275, 0);

        // Gemini / Antigravity
        Add("gemini-3.1-pro",     2.00, 12.0, 0.20, 0);
        Add("gemini-3-pro",       2.00, 12.0, 0.20, 0);
        Add("gemini-3-flash",     0.50,  3.0, 0.05, 0);
        Add("gemini-2.5-pro",     1.25, 10.0, 0.125, 0);
        Add("gemini-2.5-flash",   0.30,  2.5, 0.03,  0);

        // Kimi / Moonshot
        Add("kimi-k3.1-pro-highspeed", 2.00, 8.00, 0.20, 0);
        Add("kimi-k3.1-pro",           1.20, 4.80, 0.15, 0);
        Add("kimi-k3",                 0.60, 2.50, 0.15, 0);
        Add("k3-256k",                 0.60, 2.50, 0.15, 0);
        Add("kimi-k2.5",               0.60, 2.50, 0.15, 0);
        Add("kimi-k2",                 0.60, 2.50, 0.15, 0);

        // MiniMax
        Add("minimax-m2.5",       0.30, 1.20, 0.03, 0);
        Add("minimax-m2",         0.30, 1.20, 0.03, 0);
        Add("minimax-m1",         0.40, 2.20, 0.04, 0);
        Add("minimax-text-01",    0.20, 1.10, 0.02, 0);

        // Qwen / Qoder
        Add("qwen3-coder-plus",   1.00, 5.00, 0.10, 0);
        Add("qwen3-coder",        0.30, 1.50, 0.03, 0);
        Add("qwen3-max",          1.20, 6.00, 0.12, 0);
        Add("qwen-max",           1.60, 6.40, 0.16, 0);
        Add("qwen-plus",          0.40, 1.20, 0.04, 0);

        // GLM / ZCode
        Add("glm-5.3",            1.40, 4.40, 0.14, 0);
        Add("glm-5",              1.00, 3.20, 0.10, 0);
        Add("glm-4.7",            0.60, 2.20, 0.06, 0);
        Add("glm-4.5",            0.60, 2.20, 0.06, 0);

        // DeepSeek / Hunyuan (often invoked via WorkBuddy / OpenCode)
        Add("deepseek-v3",        0.27, 1.10, 0.07, 0);
        Add("deepseek-r1",        0.55, 2.19, 0.14, 0);
        Add("deepseek-chat",      0.27, 1.10, 0.07, 0);
        Add("deepseek-reasoner",  0.55, 2.19, 0.14, 0);
        Add("hy4",                0.40, 1.60, 0.04, 0);
        Add("hunyuan-turbos",     0.15, 0.60, 0.02, 0);

        void Add(string id, double inp, double outp, double cr, double cw)
            => _builtin[id] = new ModelPrice(inp, outp, cr, cw);
    }

    public void LoadCustomPricesJson(string? json)
    {
        lock (_gate)
        {
            _custom.Clear();
            _resolved.Clear();
            if (string.IsNullOrWhiteSpace(json)) return;
            try
            {
                var dict = JsonSerializer.Deserialize<Dictionary<string, ModelPrice>>(json);
                if (dict is null) return;
                foreach (var (k, v) in dict)
                {
                    if (!string.IsNullOrWhiteSpace(k) && v is not null && v.InputPerMillion >= 0 && v.OutputPerMillion >= 0)
                        _custom[k.Trim()] = v;
                }
            }
            catch { }
        }
    }

    public string ExportCustomPricesJson()
    {
        lock (_gate) return JsonSerializer.Serialize(_custom);
    }

    public void SetCustomPrice(string model, ModelPrice price)
    {
        if (string.IsNullOrWhiteSpace(model)) return;
        lock (_gate) { _custom[model.Trim()] = price; _resolved.Clear(); }
    }

    public void RemoveCustomPrice(string model)
    {
        if (string.IsNullOrWhiteSpace(model)) return;
        lock (_gate) { _custom.Remove(model.Trim()); _resolved.Clear(); }
    }

    public IReadOnlyDictionary<string, ModelPrice> GetCustomPricesSnapshot()
    {
        lock (_gate) return new Dictionary<string, ModelPrice>(_custom, StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>解析 OpenRouter /api/v1/models JSON 并更新内存单价表。</summary>
    public int ApplyOpenRouterModelsJson(string json, DateTimeOffset syncedUtc)
    {
        if (string.IsNullOrWhiteSpace(json)) return 0;
        var parsed = new Dictionary<string, ModelPrice>(StringComparer.OrdinalIgnoreCase);
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("data", out var arr) || arr.ValueKind != JsonValueKind.Array)
                return 0;

            foreach (var item in arr.EnumerateArray())
            {
                if (!item.TryGetProperty("id", out var idEl) || idEl.ValueKind != JsonValueKind.String) continue;
                string fullId = idEl.GetString() ?? "";
                if (string.IsNullOrWhiteSpace(fullId)) continue;
                if (!item.TryGetProperty("pricing", out var pr) || pr.ValueKind != JsonValueKind.Object) continue;

                double inp = ParsePerTokenToPerMillion(pr, "prompt");
                double outp = ParsePerTokenToPerMillion(pr, "completion");
                if (inp <= 0 && outp <= 0) continue;
                double cr = ParsePerTokenToPerMillion(pr, "input_cache_read");
                double cw = ParsePerTokenToPerMillion(pr, "input_cache_write");

                var price = new ModelPrice(inp, outp, cr, cw);
                parsed[fullId] = price;
                int slash = fullId.IndexOf('/');
                if (slash > 0 && slash + 1 < fullId.Length)
                {
                    string shortId = fullId[(slash + 1)..];
                    parsed.TryAdd(shortId, price);
                }
            }
        }
        catch
        {
            return 0;
        }

        if (parsed.Count == 0) return 0;
        lock (_gate)
        {
            _remote.Clear();
            foreach (var (k, v) in parsed) _remote[k] = v;
            _resolved.Clear();
            LastRemoteSyncUtc = syncedUtc;
        }
        return parsed.Count;
    }

    public bool TryLoadCacheFile(string path, out DateTimeOffset cachedAtUtc)
    {
        cachedAtUtc = default;
        try
        {
            if (!File.Exists(path)) return false;
            var fi = new FileInfo(path);
            cachedAtUtc = fi.LastWriteTimeUtc;
            string json = File.ReadAllText(path);
            return ApplyOpenRouterModelsJson(json, cachedAtUtc) > 0;
        }
        catch
        {
            return false;
        }
    }

    public bool TryResolve(string? rawModel, out ModelPrice price)
    {
        price = new ModelPrice(0, 0);
        if (string.IsNullOrWhiteSpace(rawModel)) return false;
        string trimmed = rawModel.Trim();

        lock (_gate)
        {
            if (_resolved.TryGetValue(trimmed, out var hit))
            {
                if (hit is null) return false;
                price = hit;
                return true;
            }
            bool ok = TryResolveUncached(trimmed, out price);
            _resolved[trimmed] = ok ? price : null;
            return ok;
        }
    }

    private bool TryResolveUncached(string trimmed, out ModelPrice price)
    {
        price = new ModelPrice(0, 0);
        {
            // 1. 用户自定义单价绝对优先（含对别名或带后缀模型单独指定单价）
            if (_custom.TryGetValue(trimmed, out var cp)) { price = cp; return true; }

            if (TokenOnlyAliases.Contains(trimmed)) return false;

            string norm = NormalizeModelId(trimmed);
            if (_custom.TryGetValue(norm, out cp)) { price = cp; return true; }

            // 2. OpenRouter 远程目录精确匹配
            if (_remote.TryGetValue(trimmed, out var rp) || _remote.TryGetValue(norm, out rp))
            {
                price = rp;
                return true;
            }

            // 3. 内置表精确匹配
            if (_builtin.TryGetValue(trimmed, out var bp) || _builtin.TryGetValue(norm, out bp))
            {
                price = bp;
                return true;
            }

            // 4. 最长前缀匹配（例如 claude-sonnet-4-5-20250929 → claude-sonnet-4-5）
            ModelPrice? best = null;
            int bestLen = 0;
            foreach (var dict in new[] { _custom, _builtin, _remote })
            {
                foreach (var (k, v) in dict)
                {
                    if (k.Length > bestLen && norm.StartsWith(k, StringComparison.OrdinalIgnoreCase))
                    {
                        best = v;
                        bestLen = k.Length;
                    }
                }
            }
            if (best is not null) { price = best; return true; }
        }
        return false;
    }

    public static string NormalizeModelId(string raw)
    {
        string s = raw.Trim().ToLowerInvariant();
        int slash = s.LastIndexOf('/');
        if (slash >= 0 && slash + 1 < s.Length) s = s[(slash + 1)..];
        int colon = s.IndexOf(':');
        if (colon > 0) s = s[..colon];
        foreach (string suffix in new[] { "-free", "-preview", "-latest", "-thinking", "-highspeed" })
        {
            // 保留 kimi-k3.1-pro-highspeed，其余常规通道后缀剥离
            if (suffix == "-highspeed" && s.Contains("kimi-k3.1")) continue;
            if (s.EndsWith(suffix, StringComparison.Ordinal) && s.Length > suffix.Length + 2)
                s = s[..^suffix.Length];
        }
        // 剥离尾部 8 位日期戳（如 -20250514）
        if (s.Length > 9 && s[^9] == '-' && AllDigits(s.AsSpan(s.Length - 8)))
            s = s[..^9];
        return s;
    }

    private static bool AllDigits(ReadOnlySpan<char> span)
    {
        foreach (char c in span)
            if (c < '0' || c > '9') return false;
        return true;
    }

    private static double ParsePerTokenToPerMillion(JsonElement pricingObj, string prop)
    {
        if (!pricingObj.TryGetProperty(prop, out var el)) return 0;
        double val = el.ValueKind switch
        {
            JsonValueKind.Number when el.TryGetDouble(out double d) => d,
            JsonValueKind.String when double.TryParse(el.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out double d) => d,
            _ => 0,
        };
        if (!double.IsFinite(val) || val <= 0) return 0;
        return val * 1_000_000.0;
    }
}
