using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Island.Core.Monitoring;

/// <summary>
/// 只读 SQLite 查询抽象（零 NuGet 留在 Core；宿主 App/Avalonia 用 Microsoft.Data.Sqlite 实现）。
/// </summary>
public interface IReadOnlySqliteRunner
{
    IReadOnlyList<Dictionary<string, object?>> Query(string dbPath, string sql);
}

/// <summary>
/// 各 AI 工具本地会话日志解析器（纯函数 + mtime 增量缓存）：
/// - Claude Code & Qoder / Qoder CN: projects/**/*.jsonl (type=assistant, message.usage)
/// - WorkBuddy / WorkBuddy AI: projects/**/*.jsonl (providerData.rawUsage)
/// - Codex CLI: sessions/**/*.jsonl (event_msg token_count)
/// - Kimi Code: sessions/**/*.jsonl &amp; wire.jsonl
/// - ZCode: cli/db/db.sqlite (model_usage) + cli/rollout/model-io-*.jsonl
/// - OpenCode: opencode.db (session_message / message)
/// - MiniMax Code: v2/sqlite/runtime-state.sqlite (local_runtime_token_usage)
/// - Antigravity: agy -p /usage 文本解析
/// </summary>
public static class LocalSessionParsers
{
    private const int MaxAgeDays = 30;

    /// <summary>解析 Claude Code / Qoder / Qoder CN 的单份 JSONL 会话文件。</summary>
    public static List<TokenUsageRecord> ParseClaudeOrQoderJsonl(IEnumerable<string> lines, DateTimeOffset fallbackUtc)
    {
        var list = new List<TokenUsageRecord>();
        foreach (string line in lines)
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            if (!line.Contains("input_tokens", StringComparison.Ordinal)
                && !line.Contains("output_tokens", StringComparison.Ordinal))
                continue;
            try
            {
                using var doc = JsonDocument.Parse(line);
                var root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object) continue;

                JsonElement msg = root;
                if (root.TryGetProperty("message", out var m) && m.ValueKind == JsonValueKind.Object)
                    msg = m;

                if (!msg.TryGetProperty("usage", out var usage) || usage.ValueKind != JsonValueKind.Object)
                    continue;

                long inp = ReadLong(usage, "input_tokens");
                long outp = ReadLong(usage, "output_tokens");
                long cr = ReadLong(usage, "cache_read_input_tokens");
                long cw = ReadLong(usage, "cache_creation_input_tokens");
                if (inp + outp + cr + cw <= 0) continue;

                string model = ReadString(msg, "model") ?? ReadString(root, "model") ?? "unknown";
                string? dedup = ReadString(msg, "id") ?? ReadString(root, "uuid");
                double? cost = ReadDouble(root, "costUSD") ?? ReadDouble(msg, "cost");
                var ts = ReadTimestamp(root, "timestamp") ?? ReadTimestamp(msg, "timestamp") ?? fallbackUtc;

                list.Add(new TokenUsageRecord(ts, model, inp, outp, cr, cw, cost, dedup));
            }
            catch { }
        }
        return list;
    }

    /// <summary>解析 Antigravity 本地会话日志（brain/*/transcript.jsonl 根节点每轮 token 统计）。</summary>
    public static List<TokenUsageRecord> ParseAntigravityTranscriptJsonl(IEnumerable<string> lines, DateTimeOffset fallbackUtc)
    {
        var list = new List<TokenUsageRecord>();
        int idx = 0;
        foreach (string line in lines)
        {
            idx++;
            if (string.IsNullOrWhiteSpace(line)) continue;
            if (!line.Contains("input_tokens", StringComparison.Ordinal)
                && !line.Contains("output_tokens", StringComparison.Ordinal))
                continue;
            try
            {
                using var doc = JsonDocument.Parse(line);
                var root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object) continue;

                JsonElement src = root;
                if (!root.TryGetProperty("input_tokens", out _) && !root.TryGetProperty("output_tokens", out _)
                    && root.TryGetProperty("usage", out var u) && u.ValueKind == JsonValueKind.Object)
                {
                    src = u;
                }

                long inp = ReadLong(src, "input_tokens");
                long outp = ReadLong(src, "output_tokens") + ReadLong(src, "thinking_tokens");
                long cr = ReadLong(src, "cache_read_tokens");
                if (cr == 0) cr = ReadLong(src, "cache_read_input_tokens");
                long cw = ReadLong(src, "cache_write_tokens");
                if (cw == 0) cw = ReadLong(src, "cache_creation_input_tokens");
                if (inp + outp + cr + cw <= 0) continue;

                string model = ReadString(root, "model") ?? "gemini";
                var ts = ReadTimestamp(root, "created_at") ?? ReadTimestamp(root, "timestamp") ?? fallbackUtc;
                long step = ReadLong(root, "step_index");
                string dedup = $"agy:{ts.ToUnixTimeMilliseconds()}:{step}:{inp}:{outp}:{cr}:{idx}";

                list.Add(new TokenUsageRecord(ts, model, inp, outp, cr, cw, null, dedup));
            }
            catch { }
        }
        return list;
    }

    /// <summary>解析 WorkBuddy / WorkBuddy AI 的单份 JSONL 会话文件（providerData.rawUsage）。</summary>
    public static List<TokenUsageRecord> ParseWorkBuddyJsonl(IEnumerable<string> lines, DateTimeOffset fallbackUtc)
    {
        var list = new List<TokenUsageRecord>();
        foreach (string line in lines)
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            if (!line.Contains("rawUsage", StringComparison.Ordinal)
                && !line.Contains("prompt_tokens", StringComparison.Ordinal))
                continue;
            try
            {
                using var doc = JsonDocument.Parse(line);
                var root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object) continue;

                if (!root.TryGetProperty("providerData", out var pd) || pd.ValueKind != JsonValueKind.Object)
                    continue;
                if (!pd.TryGetProperty("rawUsage", out var usage) || usage.ValueKind != JsonValueKind.Object)
                    continue;

                long prompt = ReadLong(usage, "prompt_tokens");
                long completion = ReadLong(usage, "completion_tokens");
                long cached = 0;
                if (usage.TryGetProperty("prompt_tokens_details", out var ptd) && ptd.ValueKind == JsonValueKind.Object)
                    cached = ReadLong(ptd, "cached_tokens");
                if (cached == 0) cached = ReadLong(usage, "cache_read_input_tokens");
                long cacheWrite = ReadLong(usage, "cache_creation_input_tokens");
                long nonCachedIn = Math.Max(0, prompt - cached);

                if (nonCachedIn + completion + cached + cacheWrite <= 0) continue;

                string model = ReadString(pd, "requestModelName")
                    ?? ReadString(pd, "model")
                    ?? ReadString(pd, "requestModelId")
                    ?? "unknown";
                string? msgId = ReadString(pd, "messageId") ?? ReadString(root, "id");
                long step = ReadLong(pd, "stepSeq");
                string? dedup = msgId is not null ? $"{msgId}#{step}" : null;
                var ts = ReadTimestamp(root, "timestamp") ?? fallbackUtc;

                list.Add(new TokenUsageRecord(ts, model, nonCachedIn, completion, cached, cacheWrite, null, dedup));
            }
            catch { }
        }
        return list;
    }

    /// <summary>解析 Codex CLI 的 JSONL 会话记录（event_msg / token_count）。</summary>
    public static List<TokenUsageRecord> ParseCodexJsonl(IEnumerable<string> lines, DateTimeOffset fallbackUtc)
    {
        var list = new List<TokenUsageRecord>();
        string currentModel = "gpt-5-codex";
        long prevTotalIn = 0, prevTotalOut = 0, prevTotalCached = 0;
        int idx = 0;

        foreach (string line in lines)
        {
            idx++;
            if (string.IsNullOrWhiteSpace(line)) continue;
            if (!line.Contains("token_count", StringComparison.Ordinal)
                && !line.Contains("turn_context", StringComparison.Ordinal)
                && !line.Contains("session_meta", StringComparison.Ordinal))
                continue;
            try
            {
                using var doc = JsonDocument.Parse(line);
                var root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object) continue;

                string? type = ReadString(root, "type");
                if (type is "turn_context" or "session_meta"
                    && root.TryGetProperty("payload", out var meta) && meta.ValueKind == JsonValueKind.Object)
                {
                    string? m = ReadString(meta, "model");
                    if (!string.IsNullOrWhiteSpace(m)) currentModel = m;
                    continue;
                }

                if (type != "event_msg") continue;
                if (!root.TryGetProperty("payload", out var payload) || payload.ValueKind != JsonValueKind.Object) continue;
                if (ReadString(payload, "type") != "token_count") continue;
                if (!payload.TryGetProperty("info", out var info) || info.ValueKind != JsonValueKind.Object) continue;

                long inp = 0, outp = 0, cached = 0;
                bool hasTotal = info.TryGetProperty("total_token_usage", out var tot) && tot.ValueKind == JsonValueKind.Object;
                long rawTotalIn = 0, rawTotalCached = 0, rawTotalOut = 0;
                if (hasTotal)
                {
                    rawTotalIn = ReadLong(tot, "input_tokens");
                    rawTotalCached = ReadLong(tot, "cached_input_tokens");
                    rawTotalOut = ReadLong(tot, "output_tokens");
                }

                if (info.TryGetProperty("last_token_usage", out var last) && last.ValueKind == JsonValueKind.Object)
                {
                    // Codex 在更新速率限制等事件时会重复输出同一轮的 token_count（带相同的 total_token_usage 与 last_token_usage）；
                    // 若 total_token_usage 存在且总计数并未比上一条前进，则跳过重复行避免翻倍计费。
                    if (hasTotal)
                    {
                        bool advanced = rawTotalIn > prevTotalIn || rawTotalCached > prevTotalCached || rawTotalOut > prevTotalOut;
                        prevTotalIn = Math.Max(prevTotalIn, rawTotalIn);
                        prevTotalCached = Math.Max(prevTotalCached, rawTotalCached);
                        prevTotalOut = Math.Max(prevTotalOut, rawTotalOut);
                        if (!advanced) continue;
                    }
                    long rawIn = ReadLong(last, "input_tokens");
                    cached = ReadLong(last, "cached_input_tokens");
                    inp = Math.Max(0, rawIn - cached);
                    outp = ReadLong(last, "output_tokens");
                }
                else if (hasTotal)
                {
                    long dIn = Math.Max(0, rawTotalIn - prevTotalIn);
                    long dCached = Math.Max(0, rawTotalCached - prevTotalCached);
                    long dOut = Math.Max(0, rawTotalOut - prevTotalOut);
                    prevTotalIn = Math.Max(prevTotalIn, rawTotalIn);
                    prevTotalCached = Math.Max(prevTotalCached, rawTotalCached);
                    prevTotalOut = Math.Max(prevTotalOut, rawTotalOut);
                    inp = Math.Max(0, dIn - dCached);
                    cached = dCached;
                    outp = dOut;
                }
                if (inp + outp + cached <= 0) continue;

                var ts = ReadTimestamp(root, "timestamp") ?? fallbackUtc;
                list.Add(new TokenUsageRecord(ts, currentModel, inp, outp, cached, 0, null, $"codex:{ts.ToUnixTimeMilliseconds()}:{idx}"));
            }
            catch { }
        }
        return list;
    }

    /// <summary>解析 Kimi Code CLI/桌面版 JSONL 会话日志。</summary>
    public static List<TokenUsageRecord> ParseKimiJsonl(IEnumerable<string> lines, DateTimeOffset fallbackUtc)
    {
        var list = new List<TokenUsageRecord>();
        int idx = 0;
        foreach (string line in lines)
        {
            idx++;
            if (string.IsNullOrWhiteSpace(line)) continue;
            if (!line.Contains("usage", StringComparison.Ordinal)
                && !line.Contains("token_usage", StringComparison.Ordinal)
                && !line.Contains("input_other", StringComparison.Ordinal))
                continue;
            try
            {
                using var doc = JsonDocument.Parse(line);
                var root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object) continue;

                JsonElement payload = root;
                if (root.TryGetProperty("message", out var m) && m.ValueKind == JsonValueKind.Object
                    && m.TryGetProperty("payload", out var mp) && mp.ValueKind == JsonValueKind.Object)
                    payload = mp;
                else if (root.TryGetProperty("payload", out var p) && p.ValueKind == JsonValueKind.Object)
                    payload = p;

                JsonElement usage = default;
                if (payload.TryGetProperty("token_usage", out var tu) && tu.ValueKind == JsonValueKind.Object) usage = tu;
                else if (payload.TryGetProperty("usage", out var u) && u.ValueKind == JsonValueKind.Object) usage = u;
                else if (root.TryGetProperty("usage", out var ru) && ru.ValueKind == JsonValueKind.Object) usage = ru;
                else continue;

                long inp = ReadLong(usage, "input_other");
                if (inp == 0) inp = ReadLong(usage, "input_tokens");
                if (inp == 0) inp = ReadLong(usage, "prompt_tokens");
                long cr = ReadLong(usage, "input_cache_read");
                if (cr == 0) cr = ReadLong(usage, "cache_read_input_tokens");
                long cw = ReadLong(usage, "input_cache_creation");
                if (cw == 0) cw = ReadLong(usage, "cache_creation_input_tokens");
                long outp = ReadLong(usage, "output");
                if (outp == 0) outp = ReadLong(usage, "output_tokens");
                if (outp == 0) outp = ReadLong(usage, "completion_tokens");
                if (inp + outp + cr + cw <= 0) continue;

                string model = ReadString(payload, "model") ?? ReadString(root, "model") ?? "kimi-for-coding";
                var ts = ReadTimestamp(root, "timestamp") ?? ReadTimestamp(payload, "timestamp") ?? fallbackUtc;
                string? dedup = ReadString(payload, "id") ?? ReadString(root, "id") ?? $"kimi:{ts.ToUnixTimeMilliseconds()}:{idx}";
                list.Add(new TokenUsageRecord(ts, model, inp, outp, cr, cw, null, dedup));
            }
            catch { }
        }
        return list;
    }

    /// <summary>解析 ZCode rollout JSONL（~/.zcode/cli/rollout/model-io-*.jsonl）。</summary>
    public static List<TokenUsageRecord> ParseZCodeRolloutJsonl(IEnumerable<string> lines, DateTimeOffset fallbackUtc)
    {
        var list = new List<TokenUsageRecord>();
        foreach (string line in lines)
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            if (!line.Contains("inputTokens", StringComparison.Ordinal)
                && !line.Contains("outputTokens", StringComparison.Ordinal))
                continue;
            try
            {
                using var doc = JsonDocument.Parse(line);
                var root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object) continue;
                if (!root.TryGetProperty("response", out var resp) || resp.ValueKind != JsonValueKind.Object) continue;
                if (!resp.TryGetProperty("usage", out var usage) || usage.ValueKind != JsonValueKind.Object) continue;

                long inp = ReadLong(usage, "inputTokens");
                long outp = ReadLong(usage, "outputTokens");
                long cr = ReadLong(usage, "cacheReadTokens");
                long cw = ReadLong(usage, "cacheWriteTokens");
                if (inp + outp + cr + cw <= 0) continue;

                string model = ReadString(resp, "modelId") ?? "unknown";
                if (model == "unknown" && root.TryGetProperty("model", out var mObj) && mObj.ValueKind == JsonValueKind.Object)
                    model = ReadString(mObj, "modelId") ?? "unknown";
                string? dedup = ReadString(root, "requestId") ?? ReadString(resp, "responseId");
                var ts = ReadTimestamp(root, "completedAt") ?? fallbackUtc;

                list.Add(new TokenUsageRecord(ts, model, inp, outp, cr, cw, null, dedup));
            }
            catch { }
        }
        return list;
    }

    /// <summary>解析 OpenCode session_message/message 表的单条 data JSON。</summary>
    public static TokenUsageRecord? ParseOpenCodeMessageRow(string id, long timeCreatedMs, string dataJson)
    {
        if (string.IsNullOrWhiteSpace(dataJson) || !dataJson.Contains("tokens", StringComparison.Ordinal))
            return null;
        try
        {
            using var doc = JsonDocument.Parse(dataJson);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;
            if (!root.TryGetProperty("tokens", out var tok) || tok.ValueKind != JsonValueKind.Object) return null;

            long inp = ReadLong(tok, "input");
            long outp = ReadLong(tok, "output") + ReadLong(tok, "reasoning");
            long cr = 0, cw = 0;
            if (tok.TryGetProperty("cache", out var cache) && cache.ValueKind == JsonValueKind.Object)
            {
                cr = ReadLong(cache, "read");
                cw = ReadLong(cache, "write");
            }
            if (inp + outp + cr + cw <= 0) return null;

            string model = ReadString(root, "modelID") ?? ReadString(root, "model") ?? "unknown";
            if (model == "unknown" && root.TryGetProperty("model", out var mObj) && mObj.ValueKind == JsonValueKind.Object)
                model = ReadString(mObj, "modelID") ?? ReadString(mObj, "id") ?? "unknown";
            double? cost = ReadDouble(root, "cost");
            if (NormalizeUnixTimestamp(timeCreatedMs) is not { } ts) return null;

            return new TokenUsageRecord(ts, model, inp, outp, cr, cw, cost, id);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// 解析 Antigravity CLI `agy -p /usage` 输出中的配额窗口。
    /// 优先解析真实 4 列 TSV 格式：`ModelGroup \t WindowLabel \t Percent% \t ResetAtIso`，
    /// 并兼容常规文本行（如 `Gemini 3 Pro: 40% used` / `75% remaining`）。
    /// </summary>
    public static List<QuotaWindow> ParseAntigravityUsageText(string output)
    {
        var windows = new List<QuotaWindow>();
        if (string.IsNullOrWhiteSpace(output)) return windows;

        // 1. 优先解析官方 TSV 输出（4 列：模型组 / 窗口说明 / 百分比 / ISO 重置时间）
        int tsvIdx = 0;
        foreach (string rawLine in output.Split('\n'))
        {
            string line = rawLine.Trim('\r', '\n');
            if (!line.Contains('\t')) continue;
            string[] cols = line.Split('\t');
            if (cols.Length < 3) continue;

            string group = cols[0].Trim();
            string label = cols[1].Trim();
            string pctStr = cols[2].Trim().TrimEnd('%');
            if (!double.TryParse(pctStr, NumberStyles.Float, CultureInfo.InvariantCulture, out double pct))
                continue;
            pct = Math.Clamp(pct, 0, 100);

            bool isRemaining = label.Contains("remaining", StringComparison.OrdinalIgnoreCase)
                || label.Contains("left", StringComparison.OrdinalIgnoreCase)
                || label.Contains("剩余", StringComparison.Ordinal);
            double usedPct = isRemaining ? Math.Clamp(100.0 - pct, 0, 100) : pct;

            DateTimeOffset? resetAt = null;
            if (cols.Length >= 4 && DateTimeOffset.TryParse(cols[3].Trim(), CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal, out var dt) && dt.Year > 1971)
            {
                resetAt = dt;
            }

            string shortGroup = group.Contains("Claude", StringComparison.OrdinalIgnoreCase) ? "Claude/GPT"
                : group.Contains("Gemini", StringComparison.OrdinalIgnoreCase) ? "Gemini"
                : group;
            bool is5h = label.Contains("Five Hour", StringComparison.OrdinalIgnoreCase) || label.Contains("5h", StringComparison.OrdinalIgnoreCase);
            bool isWeek = label.Contains("Weekly", StringComparison.OrdinalIgnoreCase) || label.Contains("Week", StringComparison.OrdinalIgnoreCase);
            string winTag = is5h ? "5小时" : (isWeek ? "每周" : label);
            int order = (is5h ? 0 : (isWeek ? 2 : 4)) + (shortGroup == "Gemini" ? 0 : 1);

            windows.Add(new QuotaWindow
            {
                Key = $"agy_{tsvIdx++}",
                Title = $"{shortGroup} · {winTag}",
                UsedPercent = usedPct,
                ValueText = $"{usedPct:0}%",
                SuffixText = "已用",
                ResetAt = resetAt,
                SortOrder = order,
            });
        }
        if (windows.Count > 0)
            return windows.OrderBy(w => w.SortOrder).ToList();

        // 2. 兼容通用文本格式（如 "Gemini 3 Pro: 40% used" / "Claude Sonnet: 75% remaining"）
        var rx = new Regex(@"(?<name>[A-Za-z0-9\u4e00-\u9fa5 ._\-/]{2,32})[:\s]+(?<pct>\d{1,3}(?:\.\d+)?)%\s*(?<mode>used|remaining|left|已用|剩余)?",
            RegexOptions.IgnoreCase);
        int order2 = 0;
        foreach (string rawLine in output.Split('\n'))
        {
            string line = rawLine.Trim();
            if (line.Length < 4) continue;
            var m = rx.Match(line);
            if (!m.Success) continue;
            if (!double.TryParse(m.Groups["pct"].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double pct))
                continue;
            pct = Math.Clamp(pct, 0, 100);
            string mode = m.Groups["mode"].Value.ToLowerInvariant();
            double usedPct = mode is "remaining" or "left" or "剩余" ? 100.0 - pct : pct;
            string name = m.Groups["name"].Value.Trim(' ', '-', '*', '•', ':');
            if (string.IsNullOrWhiteSpace(name)) continue;

            windows.Add(new QuotaWindow
            {
                Key = $"agy_{order2}",
                Title = name,
                UsedPercent = usedPct,
                ValueText = $"{usedPct:0}%",
                SuffixText = "已用",
                SortOrder = order2++,
            });
            if (windows.Count >= 4) break;
        }
        return windows;
    }

    /// <summary>汇总记录为今日 / 7日 / 30日与按模型明细（自动按 DedupKey 去重）。</summary>
    public static TokenUsageSummary SummarizeRecords(
        IEnumerable<TokenUsageRecord> records,
        DateTime localNow,
        ModelPricingCatalog pricing)
    {
        var todayStartLocal = localNow.Date;
        var weekStartLocal = todayStartLocal.AddDays(-6);
        var monthStartLocal = todayStartLocal.AddDays(-(MaxAgeDays - 1));

        // Claude Code 等流式日志会对同一 message.id 写多行（首行 message_start 仅数个 output_tokens，末行才带完整累计 output_tokens）；
        // 先按 DedupKey 聚合保留总 Token 数最大（相等时取较新一条）的记录，防止首行占位把真实输出 Token 吞掉 90%+。
        var deduped = new List<TokenUsageRecord>();
        var keyToIndex = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var rec in records)
        {
            if (string.IsNullOrEmpty(rec.DedupKey))
            {
                deduped.Add(rec);
                continue;
            }
            long recTotal = rec.InputTokens + rec.OutputTokens + rec.CacheReadTokens + rec.CacheWriteTokens;
            if (keyToIndex.TryGetValue(rec.DedupKey, out int existingIdx))
            {
                var prev = deduped[existingIdx];
                long prevTotal = prev.InputTokens + prev.OutputTokens + prev.CacheReadTokens + prev.CacheWriteTokens;
                if (recTotal >= prevTotal)
                    deduped[existingIdx] = rec;
            }
            else
            {
                keyToIndex[rec.DedupKey] = deduped.Count;
                deduped.Add(rec);
            }
        }

        long tIn = 0, tOut = 0, tCr = 0, tCw = 0;
        long wIn = 0, wOut = 0, wCr = 0, wCw = 0;
        long mTok = 0;
        double tCost = 0, wCost = 0, mCost = 0;
        bool any = false;

        var byModel = new Dictionary<string, ModelBucket>(StringComparer.OrdinalIgnoreCase);

        foreach (var rec in deduped)
        {
            var localTime = rec.TimestampUtc.ToLocalTime().DateTime;
            if (localTime < monthStartLocal) continue;

            any = true;
            string modelKey = string.IsNullOrWhiteSpace(rec.Model) ? "unknown" : rec.Model.Trim();
            bool hasPrice = rec.RecordedCostUsd is >= 0;
            double cost = 0;
            if (rec.RecordedCostUsd is { } rc && double.IsFinite(rc) && rc >= 0)
            {
                cost = rc;
            }
            else if (pricing.TryResolve(modelKey, out var mp))
            {
                hasPrice = true;
                cost = mp.EstimateCost(rec.InputTokens, rec.OutputTokens, rec.CacheReadTokens, rec.CacheWriteTokens);
            }

            long total = rec.InputTokens + rec.OutputTokens + rec.CacheReadTokens + rec.CacheWriteTokens;
            mTok += total;
            mCost += cost;

            if (!byModel.TryGetValue(modelKey, out var b))
            {
                b = new ModelBucket(modelKey);
                byModel[modelKey] = b;
            }
            b.MonthTokens += total;
            b.MonthCost += cost;
            if (hasPrice) b.HasPricing = true;

            if (localTime >= weekStartLocal)
            {
                wIn += rec.InputTokens; wOut += rec.OutputTokens;
                wCr += rec.CacheReadTokens; wCw += rec.CacheWriteTokens;
                wCost += cost;
                b.WeekIn += rec.InputTokens; b.WeekOut += rec.OutputTokens;
                b.WeekCr += rec.CacheReadTokens; b.WeekCw += rec.CacheWriteTokens;
                b.WeekCost += cost;
            }
            if (localTime >= todayStartLocal)
            {
                tIn += rec.InputTokens; tOut += rec.OutputTokens;
                tCr += rec.CacheReadTokens; tCw += rec.CacheWriteTokens;
                tCost += cost;
                b.TodayIn += rec.InputTokens; b.TodayOut += rec.OutputTokens;
                b.TodayCr += rec.CacheReadTokens; b.TodayCw += rec.CacheWriteTokens;
                b.TodayCost += cost;
            }
        }

        if (!any) return TokenUsageSummary.Empty;

        var rows = byModel.Values
            .OrderByDescending(b => b.WeekTotal)
            .ThenByDescending(b => b.MonthTokens)
            .Select(b => new ModelUsageRow(
                b.Model, b.TodayTotal, b.WeekTotal, b.MonthTokens,
                b.TodayIn, b.TodayOut, b.TodayCr, b.TodayCw,
                b.WeekIn, b.WeekOut, b.WeekCr, b.WeekCw,
                b.TodayCost, b.WeekCost, b.MonthCost, b.HasPricing))
            .ToArray();

        return new TokenUsageSummary(
            tIn, tOut, tCr, tCw, tCost,
            wIn, wOut, wCr, wCw, wCost,
            mTok, mCost, rows, true);
    }

    private sealed class ModelBucket(string model)
    {
        public string Model { get; } = model;
        public long TodayIn, TodayOut, TodayCr, TodayCw;
        public long WeekIn, WeekOut, WeekCr, WeekCw;
        public long MonthTokens;
        public double TodayCost, WeekCost, MonthCost;
        public bool HasPricing;
        public long TodayTotal => TodayIn + TodayOut + TodayCr + TodayCw;
        public long WeekTotal => WeekIn + WeekOut + WeekCr + WeekCw;
    }

    private static long ReadLong(JsonElement obj, string prop)
    {
        if (!obj.TryGetProperty(prop, out var el)) return 0;
        if (el.ValueKind == JsonValueKind.Number && el.TryGetInt64(out long v)) return Math.Max(0, v);
        if (el.ValueKind == JsonValueKind.Number && el.TryGetDouble(out double d) && double.IsFinite(d)) return Math.Max(0, (long)d);
        return 0;
    }

    private static double? ReadDouble(JsonElement obj, string prop)
    {
        if (!obj.TryGetProperty(prop, out var el)) return null;
        if (el.ValueKind == JsonValueKind.Number && el.TryGetDouble(out double d) && double.IsFinite(d)) return d;
        return null;
    }

    private static string? ReadString(JsonElement obj, string prop)
    {
        if (!obj.TryGetProperty(prop, out var el) || el.ValueKind != JsonValueKind.String) return null;
        return el.GetString();
    }

    private static DateTimeOffset? ReadTimestamp(JsonElement obj, string prop)
    {
        if (!obj.TryGetProperty(prop, out var el)) return null;
        if (el.ValueKind == JsonValueKind.String)
        {
            if (DateTimeOffset.TryParse(el.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var dt))
                return dt;
        }
        else if (el.ValueKind == JsonValueKind.Number && el.TryGetInt64(out long num) && num > 0)
        {
            return NormalizeUnixTimestamp(num);
        }
        return null;
    }

    /// <summary>安全识别秒 / 毫秒 / 微秒 / 纳秒 Unix 时间戳并夹紧在合法范围内，永不抛 ArgumentOutOfRangeException。</summary>
    public static DateTimeOffset? NormalizeUnixTimestamp(long raw)
    {
        if (raw <= 0) return null;
        long ms = raw switch
        {
            > 100_000_000_000_000_000L => raw / 1_000_000L, // nanoseconds -> ms
            > 100_000_000_000_000L => raw / 1_000L,         // microseconds -> ms
            > 100_000_000_000L => raw,                      // milliseconds
            _ => raw * 1_000L,                              // seconds -> ms
        };
        const long MaxValidUnixMs = 253_402_300_799_999L;   // 9999-12-31T23:59:59.999Z
        if (ms <= 0 || ms > MaxValidUnixMs) return null;
        return DateTimeOffset.FromUnixTimeMilliseconds(ms);
    }
}

/// <summary>按文件 LastWriteTimeUtc + Length + 首部指纹做增量偏移缓存，避免百 MB 活跃会话每追加一行都从头重扫。</summary>
public sealed class SessionFileCache
{
    private sealed record CacheEntry(DateTime MtimeUtc, long Length, long CompleteOffset, int HeaderHash, List<TokenUsageRecord> Records);

    private readonly Dictionary<string, CacheEntry> _cache = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _gate = new();

    public List<TokenUsageRecord> ScanDirectory(
        string rootDir,
        string searchPattern,
        Func<IEnumerable<string>, DateTimeOffset, List<TokenUsageRecord>> parser,
        DateTimeOffset cutoffUtc)
    {
        var results = new List<TokenUsageRecord>();
        if (string.IsNullOrWhiteSpace(rootDir) || !Directory.Exists(rootDir))
            return results;

        bool canAppendIncrementally = parser.Method.Name != nameof(LocalSessionParsers.ParseCodexJsonl);
        var opts = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.ReparsePoint,
        };

        try
        {
            string rootPrefix = Path.GetFullPath(rootDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                + Path.DirectorySeparatorChar;
            var activePaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (string path in Directory.EnumerateFiles(rootDir, searchPattern, opts))
            {
                FileInfo fi;
                try { fi = new FileInfo(path); }
                catch { continue; }
                if (!fi.Exists || fi.Length == 0 || fi.LastWriteTimeUtc < cutoffUtc.UtcDateTime)
                    continue;

                activePaths.Add(path);
                CacheEntry? prevEntry = null;
                List<TokenUsageRecord>? cached = null;
                lock (_gate)
                {
                    if (_cache.TryGetValue(path, out var entry))
                    {
                        prevEntry = entry;
                        if (entry.MtimeUtc == fi.LastWriteTimeUtc && entry.Length == fi.Length)
                            cached = entry.Records;
                    }
                }

                if (cached is null)
                {
                    try
                    {
                        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                        int headerHash = ComputeHeaderHash(fs);
                        long fileLen = fs.Length;
                        var fallbackTs = new DateTimeOffset(fi.LastWriteTimeUtc, TimeSpan.Zero);

                        long completeEnd = FindLastNewlineEnd(fs, fileLen);
                        string fileKey = ComputeStableFileKey(path);
                        if (canAppendIncrementally
                            && prevEntry is not null
                            && completeEnd > prevEntry.CompleteOffset
                            && fileLen >= prevEntry.Length
                            && headerHash == prevEntry.HeaderHash)
                        {
                            long startOffset = prevEntry.CompleteOffset;
                            long span = completeEnd - startOffset;
                            fs.Seek(startOffset, SeekOrigin.Begin);
                            using var sub = new BoundedReadStream(fs, span);
                            using var sr = new StreamReader(sub, System.Text.Encoding.UTF8, detectEncodingFromByteOrderMarks: false, bufferSize: 16384, leaveOpen: true);
                            var delta = DisambiguateSyntheticKeys(parser(ReadLines(sr), fallbackTs), fileKey, startOffset);
                            if (delta.Count == 0)
                            {
                                cached = prevEntry.Records;
                            }
                            else
                            {
                                cached = new List<TokenUsageRecord>(prevEntry.Records.Count + delta.Count);
                                cached.AddRange(prevEntry.Records);
                                cached.AddRange(delta);
                            }
                        }
                        else if (canAppendIncrementally
                            && prevEntry is not null
                            && completeEnd == prevEntry.CompleteOffset
                            && fileLen >= prevEntry.Length
                            && headerHash == prevEntry.HeaderHash)
                        {
                            cached = prevEntry.Records;
                        }
                        else
                        {
                            long readLen = canAppendIncrementally ? completeEnd : fileLen;
                            if (readLen <= 0)
                            {
                                cached = new List<TokenUsageRecord>();
                            }
                            else
                            {
                                fs.Seek(0, SeekOrigin.Begin);
                                using var sub = new BoundedReadStream(fs, readLen);
                                using var sr = new StreamReader(sub, System.Text.Encoding.UTF8, detectEncodingFromByteOrderMarks: true, bufferSize: 16384, leaveOpen: true);
                                cached = DisambiguateSyntheticKeys(parser(ReadLines(sr), fallbackTs), fileKey, 0);
                            }
                        }

                        lock (_gate) _cache[path] = new CacheEntry(fi.LastWriteTimeUtc, fileLen, completeEnd, headerHash, cached);
                    }
                    catch
                    {
                        continue;
                    }
                }

                results.AddRange(cached);
            }

            // 顺手淘汰同目录下已过期（>31 天）或已被外部工具删除的旧缓存键，防止常驻数周只增不减
            lock (_gate)
            {
                List<string>? stale = null;
                foreach (string key in _cache.Keys)
                {
                    if (key.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase) && !activePaths.Contains(key))
                        (stale ??= new List<string>()).Add(key);
                }
                if (stale is not null)
                {
                    foreach (string k in stale) _cache.Remove(k);
                }
            }
        }
        catch { }

        return results;
    }

    private static long FindLastNewlineEnd(FileStream fs, long fileLen)
    {
        if (fileLen <= 0) return 0;
        const int chunk = 4096;
        var buf = new byte[chunk];
        long pos = fileLen;
        while (pos > 0)
        {
            int toRead = (int)Math.Min(chunk, pos);
            pos -= toRead;
            fs.Seek(pos, SeekOrigin.Begin);
            int read = ReadExact(fs, buf.AsSpan(0, toRead));
            for (int i = read - 1; i >= 0; i--)
                if (buf[i] == (byte)'\n') return pos + i + 1;
        }
        return 0;
    }

    private static int ReadExact(FileStream fs, Span<byte> dest)
    {
        int total = 0;
        while (total < dest.Length)
        {
            int n = fs.Read(dest[total..]);
            if (n <= 0) break;
            total += n;
        }
        return total;
    }

    private static int ComputeHeaderHash(FileStream fs)
    {
        Span<byte> header = stackalloc byte[256];
        fs.Seek(0, SeekOrigin.Begin);
        int n = fs.Read(header);
        var hc = new HashCode();
        hc.AddBytes(header[..n]);
        return hc.ToHashCode();
    }

    private static List<TokenUsageRecord> DisambiguateSyntheticKeys(
        List<TokenUsageRecord> records, string fileKey, long startOffset)
    {
        for (int i = 0; i < records.Count; i++)
        {
            string? k = records[i].DedupKey;
            if (string.IsNullOrEmpty(k)) continue;
            if (k.StartsWith("kimi:", StringComparison.Ordinal)
                || k.StartsWith("agy:", StringComparison.Ordinal)
                || k.StartsWith("codex:", StringComparison.Ordinal))
            {
                records[i] = records[i] with { DedupKey = $"{k}@{fileKey}:{startOffset}" };
            }
        }
        return records;
    }

    private static string ComputeStableFileKey(string path)
    {
        string full = Path.GetFullPath(path);
        ulong h = 14695981039346656037UL;
        for (int i = 0; i < full.Length; i++)
        {
            h ^= char.ToUpperInvariant(full[i]);
            h *= 1099511628211UL;
        }
        return h.ToString("x16", CultureInfo.InvariantCulture);
    }

    private static IEnumerable<string> ReadLines(StreamReader sr)
    {
        while (sr.ReadLine() is { } line)
        {
            // 跳过超大工具输出行（如 >2 MB 的 base64 截图行）若明显不含 token 统计关键字，避免无谓的 JsonDocument 解析峰值
            if (line.Length > 2 * 1024 * 1024
                && !line.Contains("tokens", StringComparison.OrdinalIgnoreCase)
                && !line.Contains("usage", StringComparison.OrdinalIgnoreCase))
                continue;
            yield return line;
        }
    }

    /// <summary>有界只读流包装器：直接从 FileStream 顺序读取至多 <c>maxBytes</c> 字节，零大数组分配且支持超过 2 GiB 文件。</summary>
    private sealed class BoundedReadStream : Stream
    {
        private readonly Stream _inner;
        private readonly long _length;
        private long _remaining;

        public BoundedReadStream(Stream inner, long maxBytes)
        {
            _inner = inner;
            _length = Math.Max(0L, maxBytes);
            _remaining = _length;
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => _length;
        public override long Position { get => _length - _remaining; set => throw new NotSupportedException(); }

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (_remaining <= 0 || count <= 0) return 0;
            int toRead = (int)Math.Min(count, _remaining);
            int n = _inner.Read(buffer, offset, toRead);
            if (n > 0) _remaining -= n;
            return n;
        }

        public override int Read(Span<byte> buffer)
        {
            if (_remaining <= 0 || buffer.IsEmpty) return 0;
            int toRead = (int)Math.Min(buffer.Length, _remaining);
            int n = _inner.Read(buffer[..toRead]);
            if (n > 0) _remaining -= n;
            return n;
        }

        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
