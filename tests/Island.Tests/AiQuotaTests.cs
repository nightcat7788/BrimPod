using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using Island.Core.Monitoring;

namespace Island.Tests;

internal static class AiQuotaTests
{
    public static void Run(Action<string, bool> check)
    {
        TestCatalogAndModels(check);
        TestTargetAmountAndDisplayPercent(check);
        TestRateLimitBackoff(check);
        TestHttpsGuard(check);
        TestPricingCatalog(check);
        TestLocalSessionParsers(check);
        TestDeduplicator(check);
        TestEngineOnDemandAndParsers(check);
        TestCustomThresholdsAndNewTools(check);
        TestCodexDirectFallback(check);
        TestNewI18nEnhancements(check);
        TestWinSecretStoreDpapi(check);
    }

    private static void TestCatalogAndModels(Action<string, bool> check)
    {
        // 所有 9 大目标工具均已注册
        string[] required =
        {
            AiToolCatalog.Claude, AiToolCatalog.Codex, AiToolCatalog.Kimi,
            AiToolCatalog.OpenCode, AiToolCatalog.Antigravity, AiToolCatalog.Qoder,
            AiToolCatalog.QoderCn, AiToolCatalog.WorkBuddy, AiToolCatalog.WorkBuddyAi,
            AiToolCatalog.MiniMax, AiToolCatalog.ZCode,
            AiToolCatalog.TraeCn, AiToolCatalog.Trae, AiToolCatalog.Kiro,
            AiToolCatalog.Glm, AiToolCatalog.MiMo,
        };
        check("AiQuota: 全部内置工具（含 TRAE CN/TRAE/Kiro/GLM/MiMo）均已注册",
            required.All(id => AiToolCatalog.Find(id).Id == id));

        var cols = new List<QuotaColumnConfig>
        {
            new() { Id = "c1", QuotaSource = AiToolCatalog.Claude, StatsApp = AiToolCatalog.Claude, TargetAmount = 100 },
            new() { Id = "c2", QuotaSource = AiToolCatalog.KimiPlatform, StatsApp = AiToolCatalog.OpenCode, DisplayName = "月之暗面" },
        };
        string json = QuotaColumnConfig.SerializeList(cols);
        var roundtrip = QuotaColumnConfig.ParseList(json);
        check("AiQuota: 列配置 JSON 往返一致",
            roundtrip.Count == 2 && roundtrip[0].Id == "c1" && roundtrip[1].EffectiveName == "月之暗面"
            && roundtrip[1].QuotaSource == AiToolCatalog.KimiPlatform && roundtrip[1].StatsApp == AiToolCatalog.OpenCode);
    }

    private static void TestTargetAmountAndDisplayPercent(Action<string, bool> check)
    {
        // 余额型：目标 100，剩余 20 → 已用 80%，剩余 20%，预警级别 Warning
        var bal = new QuotaWindow { Key = "bal", Title = "余额", IsBalance = true, BalanceAmount = 20, ValueText = "¥20.00" };
        check("AiQuota: 目标金额余额转已用百分比 = 80%",
            Math.Abs((bal.ComputeDisplayPercent(100, showRemaining: false) ?? -1) - 80.0) < 0.01);
        check("AiQuota: 目标金额余额转剩余百分比 = 20%",
            Math.Abs((bal.ComputeDisplayPercent(100, showRemaining: true) ?? -1) - 20.0) < 0.01);
        check("AiQuota: 余额无目标金额时不计算百分比",
            bal.ComputeDisplayPercent(null, showRemaining: false) is null);
        check("AiQuota: 80% 已用为 Warning，92% 为 Critical",
            bal.ComputeSeverity(100) == QuotaSeverity.Warning
            && new QuotaWindow { UsedPercent = 92 }.ComputeSeverity(null) == QuotaSeverity.Critical
            && new QuotaWindow { UsedPercent = 40 }.ComputeSeverity(null) == QuotaSeverity.Normal);

        // 嵌套环排序：外环→内环 = 短周期→长周期
        var snap = new QuotaColumnSnapshot(
            new QuotaColumnConfig { Id = "t", QuotaSource = AiToolCatalog.Kimi, StatsApp = AiToolCatalog.Kimi },
            "Pro", "",
            new[]
            {
                new QuotaWindow { Key = "monthly", Title = "每月", UsedPercent = 20, SortOrder = 3 },
                new QuotaWindow { Key = "5h", Title = "5小时", UsedPercent = 65, SortOrder = 0 },
                new QuotaWindow { Key = "weekly", Title = "每周", UsedPercent = 45, SortOrder = 2 },
            },
            TokenUsageSummary.Empty, DateTimeOffset.UtcNow, false, "正常", null, null, false, false);

        var nested = snap.SelectRingWindows(nested: true);
        check("AiQuota: 多环默认按周期短→长排列(5h/weekly/monthly)",
            nested.Count == 3 && nested[0]?.Key == "5h" && nested[1]?.Key == "weekly" && nested[2]?.Key == "monthly");
        var single = snap.SelectRingWindows(nested: false);
        check("AiQuota: 单环默认选已用比例最高项(5h)",
            single.Count == 1 && single[0]?.Key == "5h");
    }

    private static void TestRateLimitBackoff(Action<string, bool> check)
    {
        var backoff = new RateLimitBackoff();
        var t0 = new DateTimeOffset(2026, 12, 1, 10, 0, 0, TimeSpan.Zero);

        var u1 = backoff.RecordRateLimit("claude", t0);
        var u2 = backoff.RecordRateLimit("claude", t0);
        var u3 = backoff.RecordRateLimit("claude", t0);
        var u4 = backoff.RecordRateLimit("claude", t0);
        var u5 = backoff.RecordRateLimit("claude", t0);
        var u6 = backoff.RecordRateLimit("claude", t0);

        check("AiQuota: 429 指数退避严格按 2/4/8/16/30/30 分钟递增",
            (u1 - t0).TotalMinutes == 2
            && (u2 - t0).TotalMinutes == 4
            && (u3 - t0).TotalMinutes == 8
            && (u4 - t0).TotalMinutes == 16
            && (u5 - t0).TotalMinutes == 30
            && (u6 - t0).TotalMinutes == 30);

        check("AiQuota: 退避期内 IsBlocked=true，到期后恢复",
            backoff.IsBlocked("claude", t0.AddMinutes(10)) && !backoff.IsBlocked("claude", t0.AddMinutes(31)));

        // Retry-After 解析：超过 7 天视作无效
        check("AiQuota: Retry-After 秒数解析且超7天过滤",
            RateLimitBackoff.ParseRetryAfterHeader("120", t0) == TimeSpan.FromSeconds(120)
            && RateLimitBackoff.ParseRetryAfterHeader("9999999", t0) is null);

        backoff.RecordSuccess("claude");
        check("AiQuota: 成功后重置退避计数",
            !backoff.IsBlocked("claude", t0));
    }

    private static void TestHttpsGuard(Action<string, bool> check)
    {
        check("AiQuota: HTTPS 地址允许", QuotaSecurityGuard.IsAllowedUrl("https://api.kimi.com/coding/v1/usages"));
        check("AiQuota: 本机 HTTP 地址允许",
            QuotaSecurityGuard.IsAllowedUrl("http://localhost:8080/api")
            && QuotaSecurityGuard.IsAllowedUrl("http://127.0.0.1:3000/v1"));
        check("AiQuota: 远程明文 HTTP 地址拒绝",
            !QuotaSecurityGuard.IsAllowedUrl("http://api.example.com/v1/usage"));
        check("AiQuota: 站点地址自动剥离 /v1",
            QuotaSecurityGuard.NormalizeBaseUrl("https://api.kimi.com/v1/") == "https://api.kimi.com");
        TestKimiCredentialHostGuard(check);
    }

    /// <summary>P2-2：凭据发往自定义站前的域名白名单（防 token 外带）。</summary>
    private static void TestKimiCredentialHostGuard(Action<string, bool> check)
    {
        // 放行：官方域名（精确 / 子域）与本机环回
        check("P2-2 Kimi/Moonshot 官方域名允许接收凭据",
            QuotaSecurityGuard.IsAllowedKimiCredentialHost("https://api.kimi.com")
            && QuotaSecurityGuard.IsAllowedKimiCredentialHost("https://kimi.ai")
            && QuotaSecurityGuard.IsAllowedKimiCredentialHost("https://api.moonshot.cn/v1")
            && QuotaSecurityGuard.IsAllowedKimiCredentialHost("https://console.kimi.com/"));
        check("P2-2 本机环回允许（本地代理是合法用法，不构成外带）",
            QuotaSecurityGuard.IsAllowedKimiCredentialHost("http://localhost:8080")
            && QuotaSecurityGuard.IsAllowedKimiCredentialHost("http://127.0.0.1:3000")
            && QuotaSecurityGuard.IsAllowedKimiCredentialHost("https://localhost:8443"));

        // 拒绝：任意第三方域名 —— 修复前这些都会收到 Bearer token
        check("P2-2 任意第三方 HTTPS 域名拒绝（修复前放行）",
            !QuotaSecurityGuard.IsAllowedKimiCredentialHost("https://evil.example.com")
            && !QuotaSecurityGuard.IsAllowedKimiCredentialHost("https://attacker.io/coding"));

        // 拒绝：伪装域名 —— 白名单最常见的前缀/后缀拼接绕过
        check("P2-2 伪装域名拒绝：evilkimi.com / kimi.com.evil.net / notkimi.ai",
            !QuotaSecurityGuard.IsAllowedKimiCredentialHost("https://evilkimi.com")
            && !QuotaSecurityGuard.IsAllowedKimiCredentialHost("https://kimi.com.evil.net")
            && !QuotaSecurityGuard.IsAllowedKimiCredentialHost("https://kimi.com@evil.net")   // userinfo 伪装
            && !QuotaSecurityGuard.IsAllowedKimiCredentialHost("https://api-kimi.com")
            && !QuotaSecurityGuard.IsAllowedKimiCredentialHost("https://xkimi.ai"));

        // 拒绝：非环回明文 HTTP 与非法输入
        check("P2-2 远程明文 HTTP 拒绝",
            !QuotaSecurityGuard.IsAllowedKimiCredentialHost("http://api.kimi.com")   // 官方域名但走 HTTP：明文外带，拒
            && !QuotaSecurityGuard.IsAllowedKimiCredentialHost("http://192.168.1.10:8080"));
        check("P2-2 非法/空输入拒绝",
            !QuotaSecurityGuard.IsAllowedKimiCredentialHost(null)
            && !QuotaSecurityGuard.IsAllowedKimiCredentialHost("")
            && !QuotaSecurityGuard.IsAllowedKimiCredentialHost("not a url")
            && !QuotaSecurityGuard.IsAllowedKimiCredentialHost("ftp://api.kimi.com"));

        // 既有行为不回归：IsAllowedUrl 的语义未被本修复改动
        check("P2-2 IsAllowedUrl 语义未变（仍只校验 HTTPS）",
            QuotaSecurityGuard.IsAllowedUrl("https://evil.example.com")
            && !QuotaSecurityGuard.IsAllowedUrl("http://evil.example.com"));
    }

    private static void TestPricingCatalog(Action<string, bool> check)
    {
        var cat = new ModelPricingCatalog();
        check("AiQuota: 内置 Claude 日期后缀模型可解析单价",
            cat.TryResolve("claude-sonnet-4-5-20250929", out var p) && p.InputPerMillion == 3.0);
        check("AiQuota: 别名 kimi-for-coding 默认不计费",
            !cat.TryResolve("kimi-for-coding", out _));
        cat.SetCustomPrice("kimi-for-coding", new ModelPrice(1.0, 4.0));
        check("AiQuota: 用户自定义单价覆盖别名默认规则",
            cat.TryResolve("kimi-for-coding", out var cp) && cp.InputPerMillion == 1.0);

        string orJson = """{"data":[{"id":"acme/super-model","pricing":{"prompt":"0.000002","completion":"0.000008","input_cache_read":"0.0000002"}}]}""";
        int count = cat.ApplyOpenRouterModelsJson(orJson, DateTimeOffset.UtcNow);
        check("AiQuota: OpenRouter JSON 解析与短名索引",
            count >= 2 && cat.TryResolve("super-model", out var rp) && Math.Abs(rp.InputPerMillion - 2.0) < 0.001);
    }

    private static void TestLocalSessionParsers(Action<string, bool> check)
    {
        var now = DateTimeOffset.UtcNow;
        string nowIso = now.ToString("O");

        // Claude / Qoder JSONL（含重复 message.id 去重）
        string claudeLine = """{"type":"assistant","timestamp":"__TS__","message":{"id":"msg_1","model":"claude-sonnet-4-6","usage":{"input_tokens":1000,"output_tokens":500,"cache_read_input_tokens":200,"cache_creation_input_tokens":100}}}"""
            .Replace("__TS__", nowIso);
        var claudeRecs = LocalSessionParsers.ParseClaudeOrQoderJsonl(new[] { claudeLine, claudeLine }, now);
        var claudeSum = LocalSessionParsers.SummarizeRecords(claudeRecs, DateTime.Now, new ModelPricingCatalog());
        check("AiQuota: Claude/Qoder 解析与 message.id 去重",
            claudeSum.TodayTotalTokens == 1800 && claudeSum.TodayCostUsd > 0 && claudeSum.Models.Count == 1);

        // WorkBuddy JSONL（providerData.rawUsage）
        string wbLine = """{"type":"function_call","timestamp":__MS__,"providerData":{"messageId":"wb1","stepSeq":1,"requestModelName":"hy4-free","rawUsage":{"prompt_tokens":1200,"completion_tokens":300,"prompt_tokens_details":{"cached_tokens":200}}}}"""
            .Replace("__MS__", now.ToUnixTimeMilliseconds().ToString());
        var wbRecs = LocalSessionParsers.ParseWorkBuddyJsonl(new[] { wbLine }, now);
        check("AiQuota: WorkBuddy rawUsage 解析（剥离 cached_tokens）",
            wbRecs.Count == 1 && wbRecs[0].InputTokens == 1000 && wbRecs[0].CacheReadTokens == 200 && wbRecs[0].OutputTokens == 300);

        // Codex JSONL
        string cxMeta = """{"type":"turn_context","timestamp":"__TS__","payload":{"model":"gpt-5.3-codex"}}""".Replace("__TS__", nowIso);
        string cxTok = """{"type":"event_msg","timestamp":"__TS__","payload":{"type":"token_count","info":{"last_token_usage":{"input_tokens":900,"cached_input_tokens":100,"output_tokens":400}}}}""".Replace("__TS__", nowIso);
        var cxRecs = LocalSessionParsers.ParseCodexJsonl(new[] { cxMeta, cxTok }, now);
        check("AiQuota: Codex JSONL 解析",
            cxRecs.Count == 1 && cxRecs[0].Model == "gpt-5.3-codex" && cxRecs[0].InputTokens == 800 && cxRecs[0].OutputTokens == 400);

        // ZCode rollout JSONL
        string zcLine = """{"type":"model_io","requestId":"r1","completedAt":"__TS__","model":{"modelId":"glm-5"},"response":{"usage":{"inputTokens":600,"outputTokens":250,"cacheReadTokens":50,"cacheWriteTokens":0}}}""".Replace("__TS__", nowIso);
        var zcRecs = LocalSessionParsers.ParseZCodeRolloutJsonl(new[] { zcLine }, now);
        check("AiQuota: ZCode rollout JSONL 解析",
            zcRecs.Count == 1 && zcRecs[0].Model == "glm-5" && zcRecs[0].InputTokens == 600 && zcRecs[0].OutputTokens == 250);

        // OpenCode session_message JSON（保留记录费用）
        string ocData = """{"modelID":"claude-sonnet-4-6","cost":0.042,"tokens":{"input":500,"output":200,"reasoning":100,"cache":{"read":50,"write":25}}}""";
        var ocRec = LocalSessionParsers.ParseOpenCodeMessageRow("m1", now.ToUnixTimeMilliseconds(), ocData);
        check("AiQuota: OpenCode message 解析并保留原始 cost",
            ocRec is not null && ocRec.InputTokens == 500 && ocRec.OutputTokens == 300 && Math.Abs((ocRec.RecordedCostUsd ?? 0) - 0.042) < 1e-6);

        // Antigravity CLI 文本解析（通用文本 + 真实 4 列 TSV）
        var agyWins = LocalSessionParsers.ParseAntigravityUsageText("Gemini 3 Pro: 40% used\nClaude Sonnet: 75% remaining");
        check("AiQuota: Antigravity CLI 文本解析（区分 used 与 remaining）",
            agyWins.Count == 2 && agyWins[0].UsedPercent == 40 && agyWins[1].UsedPercent == 25);

        string agyTsv =
            "Gemini Models\tWeekly Limit Remaining\t99%\t2026-12-08T08:53:45Z\n" +
            "Gemini Models\tFive Hour Limit Remaining\t97%\t2026-12-01T13:53:45Z\n" +
            "Claude and GPT models\tWeekly Limit Remaining\t13%\t2026-12-02T08:11:51Z\n" +
            "Claude and GPT models\tFive Hour Limit Remaining\t100%\t1970-01-01T00:00:00Z";
        var agyTsvWins = LocalSessionParsers.ParseAntigravityUsageText(agyTsv);
        check("AiQuota: Antigravity CLI 真实 TSV 解析（转已用比例 + 重置时间 + 过滤 1970 占位时间）",
            agyTsvWins.Count == 4
            && agyTsvWins[0].Title == "Gemini · 5小时" && agyTsvWins[0].UsedPercent == 3 && agyTsvWins[0].ResetAt is not null
            && agyTsvWins[1].Title == "Claude/GPT · 5小时" && agyTsvWins[1].UsedPercent == 0 && agyTsvWins[1].ResetAt is null
            && agyTsvWins[3].Title == "Claude/GPT · 每周" && agyTsvWins[3].UsedPercent == 87 && agyTsvWins[3].ResetAt is not null);

        // Antigravity 本地会话 transcript.jsonl 真实结构解析 + SessionFileCache 失效键回收
        string agyTranscript1 = """{"step_index":1,"source":"model","type":"turn","status":"done","created_at":"__TS__","model":"gemini-2.5-pro","input_tokens":17216,"cache_read_tokens":0,"output_tokens":251}"""
            .Replace("__TS__", nowIso);
        string agyTranscript2 = """{"step_index":3,"source":"model","type":"turn","status":"done","created_at":"__TS__","model":"gemini-2.5-pro","input_tokens":2440,"cache_read_tokens":15159,"output_tokens":143}"""
            .Replace("__TS__", nowIso);
        var agyRecs = LocalSessionParsers.ParseAntigravityTranscriptJsonl(new[] { agyTranscript1, agyTranscript2 }, now);
        check("AiQuota: Antigravity 本地 transcript.jsonl 解析（区分增量 input 与 cache_read）",
            agyRecs.Count == 2
            && agyRecs[0].InputTokens == 17216 && agyRecs[0].CacheReadTokens == 0 && agyRecs[0].OutputTokens == 251
            && agyRecs[1].InputTokens == 2440 && agyRecs[1].CacheReadTokens == 15159 && agyRecs[1].OutputTokens == 143);

        string tempScanDir = Path.Combine(Path.GetTempPath(), "brimpod-cache-" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            Directory.CreateDirectory(tempScanDir);
            string f1 = Path.Combine(tempScanDir, "transcript.jsonl");
            File.WriteAllText(f1, agyTranscript1 + "\n");
            var cache = new SessionFileCache();
            var r1 = cache.ScanDirectory(tempScanDir, "transcript.jsonl", LocalSessionParsers.ParseAntigravityTranscriptJsonl, now.AddDays(-7));
            File.AppendAllText(f1, agyTranscript2 + "\n");
            var rAppended = cache.ScanDirectory(tempScanDir, "transcript.jsonl", LocalSessionParsers.ParseAntigravityTranscriptJsonl, now.AddDays(-7));
            File.Delete(f1);
            var r2 = cache.ScanDirectory(tempScanDir, "transcript.jsonl", LocalSessionParsers.ParseAntigravityTranscriptJsonl, now.AddDays(-7));
            check("AiQuota: SessionFileCache 支持追加字节增量解析并在文件删除后自动清空旧记录",
                r1.Count == 1 && rAppended.Count == 2 && r2.Count == 0);
        }
        finally
        {
            try { if (Directory.Exists(tempScanDir)) Directory.Delete(tempScanDir, recursive: true); } catch { }
        }

        // Claude Code 多内容块流式日志同 message.id 保留最大累计 output_tokens（防首行 message_start 吞掉 99% 输出）
        string claudeStart = """{"type":"assistant","timestamp":"__TS__","message":{"id":"msg_stream_1","model":"claude-sonnet-4-5","usage":{"input_tokens":500,"output_tokens":3}}}"""
            .Replace("__TS__", nowIso);
        string claudeFinal = """{"type":"assistant","timestamp":"__TS__","message":{"id":"msg_stream_1","model":"claude-sonnet-4-5","usage":{"input_tokens":500,"output_tokens":1850}}}"""
            .Replace("__TS__", nowIso);
        var streamRecs = LocalSessionParsers.ParseClaudeOrQoderJsonl(new[] { claudeStart, claudeFinal }, now);
        var streamSum = LocalSessionParsers.SummarizeRecords(streamRecs, DateTime.Now, new ModelPricingCatalog());
        check("AiQuota: Claude 流式同 message.id 多块日志保留完整累计 output_tokens",
            streamSum.TodayTotalTokens == 2350);

        // Codex 重复 token_count 行（total_token_usage 未前进）不翻倍累加 + 微秒/毫秒时间戳归一化
        string codexDup1 = """{"type":"event_msg","timestamp":"__TS__","payload":{"type":"token_count","info":{"total_token_usage":{"input_tokens":1000,"cached_input_tokens":200,"output_tokens":300},"last_token_usage":{"input_tokens":1000,"cached_input_tokens":200,"output_tokens":300}}}}"""
            .Replace("__TS__", nowIso);
        var codexDupRecs = LocalSessionParsers.ParseCodexJsonl(new[] { codexDup1, codexDup1 }, now);
        check("AiQuota: Codex total_token_usage 未前进的重复 token_count 事件不重复累加",
            codexDupRecs.Count == 1 && codexDupRecs[0].InputTokens == 800 && codexDupRecs[0].OutputTokens == 300);

        check("AiQuota: Unix 时间戳秒/毫秒/微秒安全归一化且越界返回 null 不抛异常",
            LocalSessionParsers.NormalizeUnixTimestamp(1_765_000_000L) is not null
            && LocalSessionParsers.NormalizeUnixTimestamp(1_765_000_000_000L) is not null
            && LocalSessionParsers.NormalizeUnixTimestamp(1_765_000_000_000_000L) is not null
            && LocalSessionParsers.NormalizeUnixTimestamp(-5) is null);

        // OpenCode 自建服务器凭据严禁回退泄露给公网 opencode.ai
        var corpUrls = AiQuotaEngine.BuildOpenCodeEndpointList(false, "https://opencode.corp.example.com/console?foo=1", "org_1");
        var officialUrls = AiQuotaEngine.BuildOpenCodeEndpointList(false, "https://opencode.ai/console", "org_1");
        var manualKeyUrls = AiQuotaEngine.BuildOpenCodeEndpointList(true, "https://opencode.corp.example.com", "org_1");
        check("AiQuota: OpenCode 自建服务器不回退公网 opencode.ai，手动 Key 仅发往官方端点",
            corpUrls.Count == 1 && corpUrls[0].Url == "https://opencode.corp.example.com/console/api/go/status"
            && officialUrls.Count == 2
            && manualKeyUrls.Count == 1 && manualKeyUrls[0].Url == "https://opencode.ai/zen/go/v1/usage");
    }

    private static void TestDeduplicator(Action<string, bool> check)
    {
        var usage = new TokenUsageSummary(1000, 500, 0, 0, 0.05, 4000, 2000, 0, 0, 0.20, 6000, 0.20, Array.Empty<ModelUsageRow>(), true);
        var s1 = new QuotaColumnSnapshot(
            new QuotaColumnConfig { Id = "a", QuotaSource = AiToolCatalog.Kimi, StatsApp = AiToolCatalog.Claude },
            "", "", Array.Empty<QuotaWindow>(), usage, null, false, "", null, null, false, false);
        var s2 = new QuotaColumnSnapshot(
            new QuotaColumnConfig { Id = "b", QuotaSource = AiToolCatalog.KimiPlatform, StatsApp = AiToolCatalog.Claude },
            "", "", Array.Empty<QuotaWindow>(), usage, null, false, "", null, null, false, false);

        var totals = QuotaDeduplicator.ComputeUniqueTotals(new[] { s1, s2 });
        check("AiQuota: 多列共用同一统计应用时合计不重复计算",
            totals.TodayTokens == 1500 && Math.Abs(totals.TodayCost - 0.05) < 1e-6);
    }

    private static void TestEngineOnDemandAndParsers(Action<string, bool> check)
    {
        // 测试 Kimi / MiniMax / ZCode 响应解析器
        string kimiBody = """{"membership_level":"Pro","limits":[{"window":"5h","detail":{"limit":100,"used":35,"remaining":65}},{"window":"weekly","detail":{"limit":500,"used":250,"remaining":250}}]}""";
        var kr = AiQuotaEngine.ParseKimiUsageResponse(kimiBody, "kimi.com");
        check("AiQuota: Kimi 配额 JSON 解析",
            kr.Success && kr.PlanName == "Pro" && kr.Windows.Count == 2 && kr.Windows[0].UsedPercent == 35);

        string mmBody = """{"model_remains":[{"model_name":"MiniMax-M2.5","current_interval_total_count":300,"current_interval_usage_count":210}]}""";
        var mr = AiQuotaEngine.ParseMiniMaxRemainsResponse(mmBody, "minimaxi.com");
        check("AiQuota: MiniMax Coding Plan JSON 解析",
            mr.Success && mr.Windows.Count == 1 && Math.Abs((mr.Windows[0].UsedPercent ?? 0) - 30.0) < 0.1);

        string zcBody = """{"data":{"limits":[{"type":"TOKENS_LIMIT","percentage":62},{"type":"TIME_LIMIT","percentage":18}]}}""";
        var zw = AiQuotaEngine.ParseZCodeOrGlmQuota(zcBody);
        check("AiQuota: ZCode/GLM 配额 JSON 解析",
            zw.Count == 2 && zw[0].Title == "5 小时" && zw[0].UsedPercent == 62);

        string ocGoBody = """{"rolling5h":{"usageDollars":2.34,"limitDollars":12.0,"usagePercent":19.5,"resetInSec":7200},"weekly":{"usagePercent":29.7,"resetInSec":345600},"monthly":{"usagePercent":25.0,"resetInSec":1414800}}""";
        var ocw = AiQuotaEngine.ParseOpenCodeGoUsageJson(ocGoBody);
        check("AiQuota: OpenCode Go 5h/周/月配额 JSON 解析",
            ocw.Count == 3 && ocw[0].Key == "5h" && Math.Abs((ocw[0].UsedPercent ?? 0) - 19.5) < 0.01 && ocw[0].ResetAt is not null
            && ocw[1].Key == "weekly" && ocw[2].Key == "monthly");

        // 测试引擎按需模式 + 429 退避 + 失败保留旧快照
        var memSecrets = new InMemorySecretStore();
        memSecrets.Set(AiQuotaEngine.ApiKeySecretKey("c_kimi"), "sk-kimi-test");
        int callCount = 0;
        var handler = new StubHttpHandler(req =>
        {
            if (req.RequestUri?.Host.Equals("openrouter.ai", StringComparison.OrdinalIgnoreCase) == true)
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"data":[]}""", Encoding.UTF8, "application/json"),
                };
            callCount++;
            if (callCount == 1)
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(kimiBody, Encoding.UTF8, "application/json"),
                };
            var r429 = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
            r429.Headers.Add("Retry-After", "300");
            return r429;
        });

        using var engine = new AiQuotaEngine(memSecrets, null, Path.Combine(Path.GetTempPath(), "myisland-test-" + Guid.NewGuid().ToString("N")), new HttpClient(handler));
        engine.Configure(new[]
        {
            new QuotaColumnConfig { Id = "c_kimi", QuotaSource = AiToolCatalog.KimiApi, StatsApp = AiToolCatalog.None },
        });
        check("AiQuota: 非活跃状态下引擎零网络请求", callCount == 0);

        engine.RefreshAsync(manual: true).GetAwaiter().GetResult();
        var snaps1 = engine.GetSnapshots();
        check("AiQuota: 首次手动刷新成功解析 2 个窗口",
            snaps1.Count == 1 && snaps1[0].Windows.Count == 2 && !snaps1[0].IsStale);

        // 第二次刷新触发 429 → 必须保留上次成功快照且标 IsStale=true
        engine.RefreshAsync(manual: true).GetAwaiter().GetResult();
        var snaps2 = engine.GetSnapshots();
        check("AiQuota: 429 失败时保留上次成功快照并标 IsStale",
            snaps2.Count == 1 && snaps2[0].Windows.Count == 2 && snaps2[0].IsStale && snaps2[0].NextAllowedFetchUtc is not null);

        // 第三次在退避期内手动刷新 → 绝不绕过退避发出第 3 次 HTTP 请求！
        int beforeThird = callCount;
        engine.RefreshAsync(manual: true).GetAwaiter().GetResult();
        check("AiQuota: 429 退避期内手动刷新不绕过限流",
            callCount == beforeThird);
    }

    private static void TestCustomThresholdsAndNewTools(Action<string, bool> check)
    {
        // 1. 自定义预警/告警阈值与单参向后兼容
        var w65 = new QuotaWindow { UsedPercent = 65 };
        var w82 = new QuotaWindow { UsedPercent = 82 };
        check("AiQuota: ComputeSeverity 支持自定义预警/告警阈值且兼容单参默认 70/90",
            w65.ComputeSeverity(null) == QuotaSeverity.Normal
            && w65.ComputeSeverity(null, 60, 80) == QuotaSeverity.Warning
            && w82.ComputeSeverity(null) == QuotaSeverity.Warning
            && w82.ComputeSeverity(null, 60, 80) == QuotaSeverity.Critical
            && new QuotaWindow { UsedPercent = 86 }.ComputeSeverity(null, 85, 70) == QuotaSeverity.Critical);

        var memSecrets = new InMemorySecretStore();
        using var thresholdEngine = new AiQuotaEngine(memSecrets, null,
            Path.Combine(Path.GetTempPath(), "myisland-th-" + Guid.NewGuid().ToString("N")));
        check("AiQuota: 引擎默认预警/告警阈值为 70/90",
            thresholdEngine.WarningUsedPercent == 70 && thresholdEngine.CriticalUsedPercent == 90);
        thresholdEngine.SetSeverityThresholds(60, 80);
        check("AiQuota: SetSeverityThresholds 更新自定义阈值生效",
            thresholdEngine.WarningUsedPercent == 60 && thresholdEngine.CriticalUsedPercent == 80);
        thresholdEngine.SetSeverityThresholds(85, 70);
        check("AiQuota: SetSeverityThresholds 强制告警阈值 >= 预警+5",
            thresholdEngine.WarningUsedPercent == 85 && thresholdEngine.CriticalUsedPercent == 90);
        thresholdEngine.SetSeverityThresholds(95, 90);
        check("AiQuota: SetSeverityThresholds 预警 95 时告警安全钳制到 99",
            thresholdEngine.WarningUsedPercent == 95 && thresholdEngine.CriticalUsedPercent == 99);
        thresholdEngine.SetSeverityThresholds(10, 20);
        check("AiQuota: SetSeverityThresholds 越界低值安全钳制到 30/50",
            thresholdEngine.WarningUsedPercent == 30 && thresholdEngine.CriticalUsedPercent == 50);

        // 2. TRAE CN / TRAE 解析与端到端只读查询
        string traeBody = """
        {
          "data": {
            "user_entitlement_pack_list": [
              {
                "entitlement_base_info": { "product_extra": { "name": "TRAE Pro" } },
                "usage": { "fast_request_used": 120, "fast_request_limit": 600 },
                "end_time": "2026-12-31T23:59:59Z"
              }
            ]
          }
        }
        """;
        var traeParsed = AiQuotaEngine.ParseTraeEntitlementResponse(traeBody, "TRAE CN", "api.trae.com.cn");
        var traeBad = AiQuotaEngine.ParseTraeEntitlementResponse("not-json", "TRAE CN", "api.trae.com.cn");
        check("AiQuota: TRAE 订阅响应解析与损坏 JSON 安全降级",
            traeParsed.Success && traeParsed.PlanName == "TRAE Pro"
            && traeParsed.Windows.Count == 1 && Math.Abs((traeParsed.Windows[0].UsedPercent ?? -1) - 20.0) < 0.01
            && !traeBad.Success && traeBad.StatusText == "解析失败");

        // 3. Kiro 本机 ~/.kiro 与 AWS SSO 缓存只读探测（隔离在临时目录，绝不泄露明文 token）
        string kiroHome = Path.Combine(Path.GetTempPath(), "brimpod-kiro-" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            Directory.CreateDirectory(kiroHome);
            var kiroNone = AiQuotaEngine.InspectKiroLocalState(kiroHome);
            Directory.CreateDirectory(Path.Combine(kiroHome, ".kiro"));
            var kiroDirOnly = AiQuotaEngine.InspectKiroLocalState(kiroHome);

            string ssoDir = Path.Combine(kiroHome, ".aws", "sso", "cache");
            Directory.CreateDirectory(ssoDir);
            string ssoFile = Path.Combine(ssoDir, "kiro-auth-token.json");
            const string secretTok = "secret-kiro-access-token-xyz";
            File.WriteAllText(ssoFile,
                "{\"accessToken\":\"" + secretTok + "\",\"provider\":\"BuilderId\",\"expiresAt\":\""
                + DateTimeOffset.UtcNow.AddHours(6).ToString("O") + "\"}");
            var kiroActive = AiQuotaEngine.InspectKiroLocalState(kiroHome);

            File.WriteAllText(ssoFile,
                "{\"accessToken\":\"" + secretTok + "\",\"provider\":\"BuilderId\",\"expiresAt\":\""
                + DateTimeOffset.UtcNow.AddHours(-2).ToString("O") + "\"}");
            var kiroExpired = AiQuotaEngine.InspectKiroLocalState(kiroHome);

            string activeDump = $"{kiroActive.PlanName}|{kiroActive.StatusText}|{kiroActive.ErrorMessage}";
            check("AiQuota: Kiro 本机只读探测覆盖未安装/仅目录/有效SSO/过期SSO 且绝不泄露 token",
                !kiroNone.Success && kiroNone.StatusText == "未安装"
                && kiroDirOnly.Success && kiroDirOnly.PlanName == "本机已安装"
                && kiroActive.Success && kiroActive.PlanName == "BuilderId" && kiroActive.Windows.Count == 1
                && !activeDump.Contains(secretTok, StringComparison.Ordinal)
                && !kiroExpired.Success && kiroExpired.RequiresAuth);
        }
        finally
        {
            try { if (Directory.Exists(kiroHome)) Directory.Delete(kiroHome, recursive: true); } catch { }
        }

        // 4. GLM 套餐 / MiMo 套餐 / TRAE CN 端到端 HTTP 桩验证
        string glmBody = """{"data":{"limits":[{"type":"TOKENS_LIMIT","percentage":48},{"type":"WEEK_LIMIT","percentage":25}]}}""";
        string mimoBody = """{"data":{"plan_name":"MiMo Pro","limits":[{"window":"5h","used":40,"limit":100},{"window":"monthly","used_percent":15}]}}""";
        var mimoParsed = AiQuotaEngine.ParseMiMoQuotaResponse(mimoBody);
        var mimoBad = AiQuotaEngine.ParseMiMoQuotaResponse("{broken");
        check("AiQuota: MiMo 套餐响应解析与损坏 JSON 安全降级",
            mimoParsed.Success && mimoParsed.PlanName == "MiMo Pro"
            && mimoParsed.Windows.Count == 2 && Math.Abs((mimoParsed.Windows[0].UsedPercent ?? -1) - 40.0) < 0.01
            && !mimoBad.Success && mimoBad.StatusText == "解析失败");

        var secrets = new InMemorySecretStore();
        secrets.Set(AiQuotaEngine.ApiKeySecretKey("c_trae_cn"), "Bearer jwt-trae-cn-token");
        secrets.Set(AiQuotaEngine.ApiKeySecretKey("c_glm"), "glm-api-key-123");
        secrets.Set(AiQuotaEngine.ApiKeySecretKey("c_mimo_ok"), "tp-mimo-valid-key");
        secrets.Set(AiQuotaEngine.ApiKeySecretKey("c_mimo_bad"), "sk-wrong-prefix");

        var stubHandler = new StubHttpHandler(req =>
        {
            string host = req.RequestUri?.Host ?? "";
            if (host.Equals("openrouter.ai", StringComparison.OrdinalIgnoreCase))
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"data":[]}""", Encoding.UTF8, "application/json") };
            if (host.Equals("api.trae.com.cn", StringComparison.OrdinalIgnoreCase)
                && req.Headers.Authorization?.Parameter == "jwt-trae-cn-token")
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(traeBody, Encoding.UTF8, "application/json") };
            if (host.Equals("open.bigmodel.cn", StringComparison.OrdinalIgnoreCase)
                && req.Headers.Authorization?.Parameter == "glm-api-key-123")
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(glmBody, Encoding.UTF8, "application/json") };
            if (host.Equals("api.xiaomimimo.com", StringComparison.OrdinalIgnoreCase)
                && req.Headers.Authorization?.Parameter == "tp-mimo-valid-key")
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(mimoBody, Encoding.UTF8, "application/json") };
            return new HttpResponseMessage(HttpStatusCode.Unauthorized);
        });

        using var engine = new AiQuotaEngine(secrets, null,
            Path.Combine(Path.GetTempPath(), "myisland-newtools-" + Guid.NewGuid().ToString("N")),
            new HttpClient(stubHandler));
        engine.Configure(new[]
        {
            new QuotaColumnConfig { Id = "c_trae_cn", QuotaSource = AiToolCatalog.TraeCn, StatsApp = AiToolCatalog.None },
            new QuotaColumnConfig { Id = "c_glm", QuotaSource = AiToolCatalog.Glm, StatsApp = AiToolCatalog.None },
            new QuotaColumnConfig { Id = "c_mimo_ok", QuotaSource = AiToolCatalog.MiMo, StatsApp = AiToolCatalog.None },
            new QuotaColumnConfig { Id = "c_mimo_bad", QuotaSource = AiToolCatalog.MiMo, StatsApp = AiToolCatalog.None },
        });
        engine.RefreshAsync(manual: true).GetAwaiter().GetResult();
        var snaps = engine.GetSnapshots().ToDictionary(s => s.Config.Id);
        check("AiQuota: TRAE CN / GLM / MiMo 端到端查询成功且非 tp- 密钥安全提示格式不符",
            snaps["c_trae_cn"].Windows.Count == 1 && snaps["c_trae_cn"].PlanName == "TRAE Pro"
            && snaps["c_glm"].Windows.Count == 2 && snaps["c_glm"].Windows[0].UsedPercent == 48
            && snaps["c_mimo_ok"].Windows.Count == 2 && snaps["c_mimo_ok"].Windows[0].UsedPercent == 40
            && snaps["c_mimo_bad"].RequiresAuth && snaps["c_mimo_bad"].StatusText == "密钥格式不符");
    }

    private static void TestCodexDirectFallback(Action<string, bool> check)
    {
        const string codexBody = """
        {
          "plan_type": "plus",
          "rate_limit": {
            "primary_window": { "used_percent": 33, "reset_after_seconds": 3600 },
            "secondary_window": { "used_percent": 12, "reset_after_seconds": 86400 }
          }
        }
        """;

        // 场景 A：代理通道抛出 HttpRequestException → 自动用无代理直连通道重试并成功
        int proxyCallsA = 0, directCallsA = 0;
        var secretsA = new InMemorySecretStore();
        secretsA.Set(AiQuotaEngine.ApiKeySecretKey("c_codex_a"), "tok-codex-a");
        var proxyHandlerA = new StubHttpHandler(req =>
        {
            if (req.RequestUri?.Host.Equals("openrouter.ai", StringComparison.OrdinalIgnoreCase) == true)
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"data":[]}""", Encoding.UTF8, "application/json") };
            proxyCallsA++;
            throw new HttpRequestException("Simulated proxy connection failure");
        });
        var directHandlerA = new StubHttpHandler(req =>
        {
            directCallsA++;
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(codexBody, Encoding.UTF8, "application/json") };
        });

        using (var engineA = new AiQuotaEngine(secretsA, null,
            Path.Combine(Path.GetTempPath(), "myisland-codex-a-" + Guid.NewGuid().ToString("N")),
            new HttpClient(proxyHandlerA), new HttpClient(directHandlerA)))
        {
            engineA.Configure(new[] { new QuotaColumnConfig { Id = "c_codex_a", QuotaSource = AiToolCatalog.Codex, StatsApp = AiToolCatalog.None } });
            engineA.RefreshAsync(manual: true).GetAwaiter().GetResult();
            var snapsA = engineA.GetSnapshots();
            check("AiQuota: Codex 代理抛 HttpRequestException 自动无代理直连重试一次并成功",
                proxyCallsA == 1 && directCallsA == 1
                && snapsA.Count == 1 && snapsA[0].Windows.Count == 2 && snapsA[0].Windows[0].UsedPercent == 33);
        }

        // 场景 B：代理通道超时抛出 TaskCanceledException → 自动用无代理直连通道重试并成功
        int proxyCallsB = 0, directCallsB = 0;
        var secretsB = new InMemorySecretStore();
        secretsB.Set(AiQuotaEngine.ApiKeySecretKey("c_codex_b"), "tok-codex-b");
        var proxyHandlerB = new StubHttpHandler(req =>
        {
            if (req.RequestUri?.Host.Equals("openrouter.ai", StringComparison.OrdinalIgnoreCase) == true)
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"data":[]}""", Encoding.UTF8, "application/json") };
            proxyCallsB++;
            throw new TaskCanceledException("Simulated proxy timeout");
        });
        var directHandlerB = new StubHttpHandler(req =>
        {
            directCallsB++;
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(codexBody, Encoding.UTF8, "application/json") };
        });

        using (var engineB = new AiQuotaEngine(secretsB, null,
            Path.Combine(Path.GetTempPath(), "myisland-codex-b-" + Guid.NewGuid().ToString("N")),
            new HttpClient(proxyHandlerB), new HttpClient(directHandlerB)))
        {
            engineB.Configure(new[] { new QuotaColumnConfig { Id = "c_codex_b", QuotaSource = AiToolCatalog.Codex, StatsApp = AiToolCatalog.None } });
            engineB.RefreshAsync(manual: true).GetAwaiter().GetResult();
            var snapsB = engineB.GetSnapshots();
            check("AiQuota: Codex 代理超时抛 TaskCanceledException 自动无代理直连重试一次并成功",
                proxyCallsB == 1 && directCallsB == 1
                && snapsB.Count == 1 && snapsB[0].Windows.Count == 2 && snapsB[0].PlanName == "plus");
        }
    }

    private static void TestNewI18nEnhancements(Action<string, bool> check)
    {
        try
        {
            I18n.SetLanguage("en");
            check("I18n: 本轮新增 1/2/4/5 UI 文案与严格锚定动态模板在英文下准确翻译",
                I18n.T("输入法与大写提示") == "Input Method & Caps Lock Toast"
                && I18n.T("外设低电提醒阈值") == "Peripheral Low Battery Threshold"
                && I18n.T("避让浏览器/WPS 标签栏") == "Avoid Browser / WPS Tab Bar"
                && I18n.T("额度预警阈值") == "Quota Warning Threshold"
                && I18n.T("额度告警阈值") == "Quota Critical Threshold"
                && I18n.T("GLM 套餐") == "GLM Plan"
                && I18n.T("MiMo 套餐") == "MiMo Plan"
                && I18n.T("倒计时") == "Countdown"
                && I18n.T("番茄钟") == "Pomodoro"
                && I18n.T("月历与节假日") == "Calendar & Holidays"
                && I18n.T("还有 5 天") == "5 days left"
                && I18n.T("距离春节还有 12 天") == "Spring Festival in 12 days"
                && I18n.T("距离元旦就是今天") == "New Year's Day is today"
                && I18n.T("2026年12月") == "Dec 2026"
                && I18n.T("L 90% · R 85% · 盒 70%") == "L 90% · R 85% · Case 70%");

            check("I18n: 新增动态模板在 TryUi 下绝不误篡改普通中文句子",
                I18n.TryUi("今天距离项目截止还有 5 天记得提交周报") == "今天距离项目截止还有 5 天记得提交周报");

            I18n.SetLanguage("ja");
            check("I18n: 本轮新增文案与动态模板在日文下准确翻译",
                I18n.T("倒计时") == "カウントダウン"
                && I18n.T("番茄钟") == "ポモドーロ"
                && I18n.T("还有 3 天") == "あと 3 日"
                && I18n.T("L 90% · R 85% · 盒 70%") == "左 90% · 右 85% · ケース 70%");

            I18n.SetLanguage("zh-TW");
            check("I18n: 本轮新增文案与动态模板在繁體中文下准确转换",
                I18n.T("倒计时") == "倒數計時"
                && I18n.T("避让浏览器/WPS 标签栏") == "避讓瀏覽器/WPS 分頁列"
                && I18n.T("还有 5 天") == "還有 5 天");
        }
        finally
        {
            I18n.SetLanguage("auto");
        }
    }

    private static void TestWinSecretStoreDpapi(Action<string, bool> check)
    {
        if (!OperatingSystem.IsWindows()) return;
        string dir = Path.Combine(Path.GetTempPath(), "brimpod-dpapi-" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            var store = new Island.App.Services.WinSecretStore(dir);
            const string secret = "sk-live-super-secret-token-987654";
            store.Set("test.key", secret);
            check("WinSecretStore: DPAPI 加密落盘后可完整解密读回",
                store.Has("test.key") && store.Get("test.key") == secret);

            string[] files = Directory.GetFiles(dir, "*.dpapi");
            string rawAscii = files.Length == 1 ? Encoding.UTF8.GetString(File.ReadAllBytes(files[0])) : "";
            check("WinSecretStore: 磁盘密文不包含任何明文密钥片段",
                files.Length == 1 && !rawAscii.Contains("super-secret", StringComparison.Ordinal));

            // 篡改密文触发 CryptUnprotectData 失败路径（验证 P1-3 ref DataBlob 不崩且安全返回 null）
            File.WriteAllBytes(files[0], new byte[] { 0xDE, 0xAD, 0xBE, 0xEF, 0x00, 0x01 });
            check("WinSecretStore: 损坏密文走 DPAPI 失败路径安全返回 null 不崩溃",
                store.Get("test.key") is null);

            store.Delete("test.key");
            check("WinSecretStore: Delete 后凭据文件已彻底移除",
                !store.Has("test.key") && store.Get("test.key") is null);
        }
        finally
        {
            try { if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    private sealed class InMemorySecretStore : ISecretStore
    {
        private readonly Dictionary<string, string> _map = new();
        public string? Get(string key) => _map.TryGetValue(key, out var v) ? v : null;
        public void Set(string key, string value) => _map[key] = value;
        public void Delete(string key) => _map.Remove(key);
        public bool Has(string key) => _map.ContainsKey(key);
    }

    private sealed class StubHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(responder(request));
    }
}
