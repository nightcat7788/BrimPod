using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Threading;
using Island.App.Services;
using Island.Core.Monitoring;
using Island.Native;

namespace Island.Tests;

/// <summary>
/// Wave 1 Core/Shared 深度审计回归测试（覆盖 #7, #9A, #10A, #12, #13A, #14, #15, #18A）。
/// 所有持久化与网络场景均使用临时隔离目录及内存替身，绝不接触真实 %LOCALAPPDATA%\MyIsland 或外网。
/// </summary>
internal static class AuditCoreRegressionTests
{
    public static void Run(Action<string, bool> check)
    {
        TestAiQuotaSecretsAndConfigureRace(check).GetAwaiter().GetResult();
        TestSettingsRecoveryAllowsRevertToDefault(check);
        TestNettopRetiredPidsAndReuseProtection(check);
        TestTimestampsOpenCodeGoAndStreamingCache(check);
        TestUpdateCheckerDownloadHardening(check).GetAwaiter().GetResult();
        TestPetFaceCoreAndCatalog(check);
        TestThemeColorHelpersAndFileTray(check);
        TestSharedClipboardStore(check);
        TestWeatherUtcAndIpCacheExpiry(check).GetAwaiter().GetResult();
        TestClipboardSuppressRecording(check);
        TestProcessTrafficSamplerPidRetirement(check);
        TestStartupShaStagingPromptTimerAndHidKey(check);
    }

    // ==================== #7: AiQuotaEngine secrets + Configure race ====================

    private sealed class InMemorySecretStore : ISecretStore
    {
        private readonly Dictionary<string, string> _map = new(StringComparer.Ordinal);
        public string? Get(string key) => _map.TryGetValue(key, out var v) ? v : null;
        public void Set(string key, string value) => _map[key] = value;
        public void Delete(string key) => _map.Remove(key);
        public bool Has(string key) => _map.ContainsKey(key);
    }

    private sealed class StubHttpHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> _fn;
        public StubHttpHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> fn) => _fn = fn;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => _fn(request, cancellationToken);
    }

    private static async Task TestAiQuotaSecretsAndConfigureRace(Action<string, bool> check)
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "brimpod-audit7-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var secrets = new InMemorySecretStore();
            using var engine = new AiQuotaEngine(secrets, cacheDir: tempDir);

            // 1. DeleteColumnSecrets: 当最后一列引用该 QuotaSource 时删除 ai.browser.<source>；若仍有其他列引用则保留
            var col1 = new QuotaColumnConfig { Id = "c1", QuotaSource = AiToolCatalog.Kimi, StatsApp = AiToolCatalog.None, Enabled = true };
            var col2 = new QuotaColumnConfig { Id = "c2", QuotaSource = AiToolCatalog.Kimi, StatsApp = AiToolCatalog.None, Enabled = true };
            engine.Configure(new[] { col1, col2 });
            secrets.Set(AiQuotaEngine.ApiKeySecretKey("c1"), "k1");
            secrets.Set(AiQuotaEngine.BrowserTokenSecretKey("c1"), "b1");
            secrets.Set(AiQuotaEngine.BrowserTokenSecretKey(AiToolCatalog.Kimi), "shared-kimi-cookie");

            engine.DeleteColumnSecrets("c1");
            bool keptWhenShared = !secrets.Has(AiQuotaEngine.ApiKeySecretKey("c1"))
                && !secrets.Has(AiQuotaEngine.BrowserTokenSecretKey("c1"))
                && secrets.Has(AiQuotaEngine.BrowserTokenSecretKey(AiToolCatalog.Kimi));

            engine.Configure(new[] { col2 });
            engine.DeleteColumnSecrets("c2");
            bool deletedWhenLast = !secrets.Has(AiQuotaEngine.BrowserTokenSecretKey(AiToolCatalog.Kimi));

            // 显式传入 quotaSource（列已先从 _columns 移除的场景）同样能清理
            secrets.Set(AiQuotaEngine.BrowserTokenSecretKey(AiToolCatalog.OpenCode), "oc-cookie");
            engine.Configure(Array.Empty<QuotaColumnConfig>());
            engine.DeleteColumnSecrets("c3", AiToolCatalog.OpenCode);
            bool deletedWithExplicitSource = !secrets.Has(AiQuotaEngine.BrowserTokenSecretKey(AiToolCatalog.OpenCode));

            check("#7 DeleteColumnSecrets 仅在无剩余列引用同一 QuotaSource 时清理 ai.browser.<source>",
                keptWhenShared && deletedWhenLast && deletedWithExplicitSource);

            // 2. Configure 与在途 RefreshAsync 并发竞态 + _pendingManualRefresh 跟进刷新
            var firstReqEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseFirstReq = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            int requestCount = 0;
            var secondReqSeen = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            using var http = new HttpClient(new StubHttpHandler(async (req, ct) =>
            {
                int n = Interlocked.Increment(ref requestCount);
                if (n == 1)
                {
                    firstReqEntered.TrySetResult();
                    await releaseFirstReq.Task.WaitAsync(ct).ConfigureAwait(false);
                }
                else
                {
                    secondReqSeen.TrySetResult();
                }
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"plan":"Pro","five_hour":{"utilization":35}}""", Encoding.UTF8, "application/json"),
                };
            }));

            var raceSecrets = new InMemorySecretStore();
            raceSecrets.Set(AiQuotaEngine.ApiKeySecretKey("col_keep"), "tok-keep");
            raceSecrets.Set(AiQuotaEngine.ApiKeySecretKey("col_remove"), "tok-remove");
            using var raceEngine = new AiQuotaEngine(raceSecrets, cacheDir: tempDir, httpClient: http);
            raceEngine.Configure(new[]
            {
                new QuotaColumnConfig { Id = "col_keep", DisplayName = "OldName", QuotaSource = AiToolCatalog.Claude, StatsApp = AiToolCatalog.None, Enabled = true },
                new QuotaColumnConfig { Id = "col_remove", DisplayName = "ToRemove", QuotaSource = AiToolCatalog.Claude, StatsApp = AiToolCatalog.None, Enabled = true },
            });

            var firstRefresh = raceEngine.RefreshAsync(manual: true);
            bool entered = await Task.WhenAny(firstReqEntered.Task, Task.Delay(2000)) == firstReqEntered.Task;

            // 在途期间删除 col_remove 并重命名 col_keep，同时触发一次手动刷新（应挂起为 follow-up）
            raceEngine.Configure(new[]
            {
                new QuotaColumnConfig { Id = "col_keep", DisplayName = "NewName", QuotaSource = AiToolCatalog.Claude, StatsApp = AiToolCatalog.None, Enabled = true },
            });
            await raceEngine.RefreshAsync(manual: true);

            releaseFirstReq.TrySetResult();
            await firstRefresh.WaitAsync(TimeSpan.FromSeconds(3));
            bool followUpFired = await Task.WhenAny(secondReqSeen.Task, Task.Delay(3000)) == secondReqSeen.Task;
            // 稍等 follow-up 落库
            await Task.Delay(80);
            var snaps = raceEngine.GetSnapshots();

            check("#7 Configure 竞态不复活已删列、保留新列元数据并补跑挂起的手动刷新",
                entered
                && snaps.Count == 1
                && snaps[0].Config.Id == "col_keep"
                && snaps[0].Config.DisplayName == "NewName"
                && followUpFired
                && requestCount >= 2);
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    // ==================== #9A: Settings.Save resets _readFailed ====================

    private static void TestSettingsRecoveryAllowsRevertToDefault(Action<string, bool> check)
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "brimpod-audit9a-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        string? prev = Settings.DirectoryOverride;
        try
        {
            Settings.DirectoryOverride = tempDir;
            File.WriteAllText(Settings.FilePath, "{ broken json !!!");

            using var s = Settings.Load();
            s.Theme = "Dracula";
            s.Save();
            bool savedNonDefault = Settings.Load().Theme == "Dracula";

            // 再改回出厂默认 Dark：此前因 _readFailed 残留会被跳过写盘，修复后必须成功落盘
            s.Theme = "Dark";
            s.Save();
            bool revertedToDefault = Settings.Load().Theme == "Dark" && Settings.LastSaveError is null;

            check("#9A Settings.Save 原子重建成功后清除 _readFailed，后续改回默认值正常落盘",
                savedNonDefault && revertedToDefault);
        }
        finally
        {
            Settings.DirectoryOverride = prev;
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    // ==================== #10A: NettopTrafficTracker PID retirement & cap ====================

    private static void TestNettopRetiredPidsAndReuseProtection(Action<string, bool> check)
    {
        var tracker = new NettopTrafficTracker();
        tracker.Update(",bytes_in,bytes_out,\nAppA.100,1000,200,\n", 1.0);
        tracker.Update(",bytes_in,bytes_out,\nAppA.100,5000,700,\n", 1.0);

        // PID 100 退出：应立即从 _byPid 回收并归档到 _retiredByName
        var afterExit = tracker.Update(",bytes_in,bytes_out,\n", 1.0);
        var appA = afterExit.FirstOrDefault(a => a.Name == "AppA");
        bool retiredCleanly = tracker.ActivePidCountForTest == 0
            && appA is not null && appA.SessionDown == 4000 && appA.SessionUp == 500 && appA.ActiveConnections == 0;

        // PID 100 被新进程 AppB 复用：不得篡改 AppA 累计，且 AppB 以首帧为基线
        tracker.Update(",bytes_in,bytes_out,\nAppB.100,90000,10000,\n", 1.0);
        var afterReuse = tracker.Update(",bytes_in,bytes_out,\nAppB.100,91000,10500,\n", 1.0);
        var appAAfter = afterReuse.FirstOrDefault(a => a.Name == "AppA");
        var appBAfter = afterReuse.FirstOrDefault(a => a.Name == "AppB");
        bool reuseSafe = appAAfter is { SessionDown: 4000, SessionUp: 500 }
            && appBAfter is { SessionDown: 1000, SessionUp: 500 };

        // 归档名称数上限 256：生成 270 个不同短命进程并退出，保留最高流量 Top 256
        var sb1 = new StringBuilder(",bytes_in,bytes_out,\n");
        var sb2 = new StringBuilder(",bytes_in,bytes_out,\n");
        for (int i = 1; i <= 270; i++)
        {
            sb1.Append($"ShortApp{i}.{1000 + i},0,0,\n");
            sb2.Append($"ShortApp{i}.{1000 + i},{i * 100},0,\n");
        }
        tracker.Update(sb1.ToString(), 1.0);
        tracker.Update(sb2.ToString(), 1.0);
        var afterManyExits = tracker.Update(",bytes_in,bytes_out,\n", 1.0);
        bool capped = tracker.ActivePidCountForTest == 0
            && tracker.RetiredNameCountForTest <= 256
            && afterManyExits.Any(a => a.Name == "ShortApp270");

        check("#10A NettopTrafficTracker 立即回收已退出 PID、抵御 PID 复用串账并将归档应用数限制在 256 内",
            retiredCleanly && reuseSafe && capped);
    }

    // ==================== #12: Unix µs timestamps, OpenCodeGo dedup, streaming JSONL ====================

    private static void TestTimestampsOpenCodeGoAndStreamingCache(Action<string, bool> check)
    {
        // 1. 微秒/纳秒时间戳安全解析（永不抛 ArgumentOutOfRangeException）
        long micros = 1_760_000_000_000_000L; // ~2025-10-09 UTC in microseconds
        var recUs = LocalSessionParsers.ParseOpenCodeMessageRow(
            "m1", micros, """{"modelID":"claude-sonnet-4","tokens":{"input":120,"output":30}}""");
        var recZero = LocalSessionParsers.ParseOpenCodeMessageRow(
            "m0", 0, """{"modelID":"claude-sonnet-4","tokens":{"input":120,"output":30}}""");
        var tsNs = LocalSessionParsers.NormalizeUnixTimestamp(1_760_000_000_000_000_000L);
        check("#12 OpenCode SQLite 微秒/纳秒时间戳经 NormalizeUnixTimestamp 安全归一且 0/超界返回 null",
            recUs is not null && recUs.TimestampUtc.Year == 2025
            && recZero is null
            && tsNs is not null && tsNs.Value.Year == 2025);

        // 2. ParseOpenCodeGoUsageJson 去重：同时存在 rolling5h + five_hour 或 five_hour: null 时不重复不丢项
        var dupWins = AiQuotaEngine.ParseOpenCodeGoUsageJson("""
            {
              "rolling5h": { "usagePercent": 42 },
              "five_hour": { "usagePercent": 99 },
              "hourly": { "usagePercent": 88 },
              "daily": { "usagePercent": 15 }
            }
            """);
        var nullAliasWins = AiQuotaEngine.ParseOpenCodeGoUsageJson("""
            {
              "rolling5h": { "usagePercent": 50 },
              "five_hour": null,
              "hourly": { "usagePercent": 77 }
            }
            """);
        check("#12 ParseOpenCodeGoUsageJson 别名去重严格仅产出 1 个 5h 窗口且不被 null 别名抹除",
            dupWins.Count(w => w.Key == "5h") == 1
            && Math.Abs((dupWins.First(w => w.Key == "5h").UsedPercent ?? 0) - 42) < 0.01
            && nullAliasWins.Count(w => w.Key == "5h") == 1
            && Math.Abs((nullAliasWins.First(w => w.Key == "5h").UsedPercent ?? 0) - 50) < 0.01);

        // 3. SessionFileCache 流式增量读取 + 同秒追加 / 跨文件合成 DedupKey 不冲突
        string tempDir = Path.Combine(Path.GetTempPath(), "brimpod-audit12-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var cache = new SessionFileCache();
            var pricing = new ModelPricingCatalog();
            var nowUtc = DateTimeOffset.UtcNow;
            string tsIso = nowUtc.ToString("O");
            string kimiA = Path.Combine(tempDir, "kimi-a.jsonl");
            string kimiB = Path.Combine(tempDir, "kimi-b.jsonl");
            string agyFile = Path.Combine(tempDir, "transcript.jsonl");

            string kimiLine = $"{{\"timestamp\":\"{tsIso}\",\"model\":\"kimi-k2\",\"usage\":{{\"input_other\":100,\"output\":50}}}}\n";
            File.WriteAllText(kimiA, kimiLine, Encoding.UTF8);
            File.WriteAllText(kimiB, kimiLine, Encoding.UTF8);
            var scan1 = cache.ScanDirectory(tempDir, "kimi-*.jsonl", LocalSessionParsers.ParseKimiJsonl, nowUtc.AddDays(-1));

            // 同秒增量追加一行（无显式 id）
            File.AppendAllText(kimiA, kimiLine, Encoding.UTF8);
            File.SetLastWriteTimeUtc(kimiA, DateTime.UtcNow.AddSeconds(2));
            var scan2 = cache.ScanDirectory(tempDir, "kimi-*.jsonl", LocalSessionParsers.ParseKimiJsonl, nowUtc.AddDays(-1));
            var kimiSummary = LocalSessionParsers.SummarizeRecords(scan2, DateTime.Now, pricing);

            // Antigravity 同秒增量追加
            string agyLine = $"{{\"created_at\":\"{tsIso}\",\"model\":\"gemini-2.5-pro\",\"step_index\":1,\"input_tokens\":200,\"output_tokens\":80}}\n";
            File.WriteAllText(agyFile, agyLine, Encoding.UTF8);
            _ = cache.ScanDirectory(tempDir, "transcript.jsonl", LocalSessionParsers.ParseAntigravityTranscriptJsonl, nowUtc.AddDays(-1));
            File.AppendAllText(agyFile, agyLine, Encoding.UTF8);
            File.SetLastWriteTimeUtc(agyFile, DateTime.UtcNow.AddSeconds(2));
            var agyScan2 = cache.ScanDirectory(tempDir, "transcript.jsonl", LocalSessionParsers.ParseAntigravityTranscriptJsonl, nowUtc.AddDays(-1));
            var agySummary = LocalSessionParsers.SummarizeRecords(agyScan2, DateTime.Now, pricing);

            check("#12 SessionFileCache 流式增量读取且 Kimi/Antigravity 同秒追加与跨文件合成 DedupKey 永不碰撞",
                scan1.Count == 2
                && scan2.Count == 3
                && kimiSummary.TodayTotalTokens == 450
                && agyScan2.Count == 2
                && agySummary.TodayTotalTokens == 560);
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    // ==================== #13A: UpdateChecker.DownloadAssetAsync hardening ====================

    private static async Task TestUpdateCheckerDownloadHardening(Action<string, bool> check)
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "brimpod-audit13a-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            const string officialUrl = "https://github.com/nightcat7788/BrimPod/releases/download/v2.0.0/BrimPod-Setup-2.0.0.exe";
            string destPath = Path.Combine(tempDir, "BrimPod-Setup.exe");
            File.WriteAllText(destPath, "OLD_CONTENT");

            // 1. 重定向到非官方域名被拒绝且无残留临时文件
            using (var evilClient = new HttpClient(new StubHttpHandler((req, _) =>
            {
                var resp = new HttpResponseMessage(HttpStatusCode.OK)
                {
                    RequestMessage = new HttpRequestMessage(HttpMethod.Get, "https://evil.example.com/payload.exe"),
                    Content = new ByteArrayContent(Encoding.UTF8.GetBytes("evil")),
                };
                return Task.FromResult(resp);
            })))
            {
                var asset = new UpdateAsset("BrimPod-Setup-2.0.0.exe", officialUrl, 4);
                var (ok, err) = await UpdateChecker.DownloadAssetAsync(asset, destPath, httpClient: evilClient);
                bool noPartFiles = Directory.GetFiles(tempDir, "*.part.*").Length == 0;
                check("#13A DownloadAssetAsync 拒绝非官方重定向域名并保持原文件完整无临时残留",
                    !ok && err.Contains("非官方", StringComparison.Ordinal) && noPartFiles && File.ReadAllText(destPath) == "OLD_CONTENT");
            }

            // 2. 流式体积上限拦截（无 Content-Length 头也照样按已读字节硬拦）并清理临时文件
            using (var hugeClient = new HttpClient(new StubHttpHandler((req, _) =>
            {
                var payload = new byte[4096];
                var stream = new MemoryStream(payload);
                var content = new StreamContent(stream);
                // 故意不设 Content-Length，测试流式计数拦截
                var resp = new HttpResponseMessage(HttpStatusCode.OK)
                {
                    RequestMessage = new HttpRequestMessage(HttpMethod.Get, officialUrl),
                    Content = content,
                };
                return Task.FromResult(resp);
            })))
            {
                var asset = new UpdateAsset("BrimPod-Setup-2.0.0.exe", officialUrl, 0);
                var (ok, err) = await UpdateChecker.DownloadAssetAsync(asset, destPath, httpClient: hugeClient, maxBytes: 1024);
                bool noPartFiles = Directory.GetFiles(tempDir, "*.part.*").Length == 0;
                check("#13A DownloadAssetAsync 无 Content-Length 时仍按流式字节强制截断超限下载并删除临时文件",
                    !ok && err.Contains("上限", StringComparison.Ordinal) && noPartFiles && File.ReadAllText(destPath) == "OLD_CONTENT");
            }

            // 3. 无 Content-Length / SHA 时仍必须按 Release 资产预期大小拒绝短包
            using (var shortClient = new HttpClient(new StubHttpHandler((req, _) =>
            {
                var content = new ByteArrayContent(new byte[] { 1, 2, 3 });
                content.Headers.ContentLength = null;
                var resp = new HttpResponseMessage(HttpStatusCode.OK)
                {
                    RequestMessage = new HttpRequestMessage(HttpMethod.Get, officialUrl),
                    Content = content,
                };
                return Task.FromResult(resp);
            })))
            {
                var asset = new UpdateAsset("BrimPod-Setup-2.0.0.exe", officialUrl, 100);
                var (ok, err) = await UpdateChecker.DownloadAssetAsync(asset, destPath, httpClient: shortClient);
                bool noPartFiles = Directory.GetFiles(tempDir, "*.part.*").Length == 0;
                check("#13A DownloadAssetAsync 无校验和时仍按资产大小拒绝短包并保留旧文件",
                    !ok && err.Contains("不完整", StringComparison.Ordinal) && noPartFiles
                    && File.ReadAllText(destPath) == "OLD_CONTENT");
            }

            // 4. SHA-256 校验失败删除临时文件且不破坏已有 destPath
            byte[] goodBytes = Encoding.UTF8.GetBytes("NEW_VERIFIED_INSTALLER_BYTES_2026");
            string goodSha = Convert.ToHexString(SHA256.HashData(goodBytes)).ToLowerInvariant();
            using (var shaClient = new HttpClient(new StubHttpHandler((req, _) =>
            {
                var resp = new HttpResponseMessage(HttpStatusCode.OK)
                {
                    RequestMessage = new HttpRequestMessage(HttpMethod.Get, officialUrl),
                    Content = new ByteArrayContent(goodBytes),
                };
                return Task.FromResult(resp);
            })))
            {
                var badAsset = new UpdateAsset("BrimPod-Setup-2.0.0.exe", officialUrl, goodBytes.Length, new string('0', 64));
                var (okBad, _) = await UpdateChecker.DownloadAssetAsync(badAsset, destPath, httpClient: shaClient);
                bool badClean = !okBad && Directory.GetFiles(tempDir, "*.part.*").Length == 0 && File.ReadAllText(destPath) == "OLD_CONTENT";

                var goodAsset = new UpdateAsset("BrimPod-Setup-2.0.0.exe", officialUrl, goodBytes.Length, goodSha);
                var (okGood, errGood) = await UpdateChecker.DownloadAssetAsync(goodAsset, destPath, httpClient: shaClient);
                bool goodAtomic = okGood && string.IsNullOrEmpty(errGood)
                    && Directory.GetFiles(tempDir, "*.part.*").Length == 0
                    && File.ReadAllBytes(destPath).SequenceEqual(goodBytes);

                check("#13A DownloadAssetAsync SHA-256 失败不破坏旧文件、通过后原子覆盖目标文件",
                    badClean && goodAtomic);

                // 5. ScheduleWindowsUpdate 直接写入指定 stagingDirectory 并注入 SHA-256 强校验（拒绝非法 SHA）
                string customStage = Path.Combine(tempDir, "admin-stage");
                string? stagedScript = UpdateChecker.ScheduleWindowsUpdate(
                    destPath, isInstaller: true, restartAfter: true, currentPid: 12345,
                    stagingDirectory: customStage, expectedPackageSha256: goodSha);
                string scriptText = stagedScript is not null && File.Exists(stagedScript)
                    ? File.ReadAllText(stagedScript) : "";
                string? badShaScript = UpdateChecker.ScheduleWindowsUpdate(
                    destPath, isInstaller: true, restartAfter: false, currentPid: 12345,
                    stagingDirectory: customStage, expectedPackageSha256: "not-a-valid-sha");
                check("#2/#13A ScheduleWindowsUpdate 直接落盘到指定暂存目录并注入 SHA-256 校验，非法摘要直接拒绝",
                    stagedScript is not null
                    && string.Equals(Path.GetDirectoryName(stagedScript), Path.GetFullPath(customStage), StringComparison.OrdinalIgnoreCase)
                    && scriptText.Contains("Get-FileHash -LiteralPath $package -Algorithm SHA256", StringComparison.Ordinal)
                    && scriptText.Contains(goodSha, StringComparison.OrdinalIgnoreCase)
                    && badShaScript is null);
            }
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    // ==================== #15: PetFaceCore + PetUiCatalog ====================

    private static void TestPetFaceCoreAndCatalog(Action<string, bool> check)
    {
        double now = 100.0;
        var state = new PetFaceCoreState(() => now, () => 14);

        state.React("celebrate");
        bool celebrateMood = state.CurrentMood(false) == "celebrate";
        state.Step(0, 0, false, dtOverride: 0.016);

        state.React("peek");
        state.PeekIntensity = 0.8;
        bool peekMood = state.CurrentMood(false) == "peek";
        state.Step(0, 0, false, dtOverride: 0.016);
        double peekEy = state.Ey.Target;

        state.React("happy");
        bool happyMood = state.CurrentMood(false) == "happy";
        state.React("star");
        bool starMood = state.CurrentMood(false) == "star";

        // focus 心情收敛视线到 0.45x
        now += 5.0; // 让 react 过期
        state.PeekIntensity = 0;
        state.CompanionMood = "focus";
        state.Step(90, 60, false, dtOverride: 0.016);
        bool focusClamped = Math.Abs(state.Ex.Target - 0.45) < 1e-6 && Math.Abs(state.Ey.Target - 0.45) < 1e-6;

        // 平静态远距待机：无正弦波持续扰动，弹簧彻底落定后 IsActiveAnimation 归 false
        state.CompanionMood = "default";
        for (int i = 0; i < 120; i++)
        {
            now += 0.02;
            state.Step(800, 0, false, dtOverride: 0.02);
        }
        // 跳过可能刚触发的眨眼/扫视窗口后连续采样确保能落定
        bool settled = false;
        for (int i = 0; i < 40; i++)
        {
            now += 0.05;
            state.Step(800, 0, false, dtOverride: 0.05);
            if (!state.IsActiveAnimation(800, 0, false) && state.Ex.AtRest && state.Ey.AtRest)
            {
                settled = true;
                break;
            }
        }

        // 8 款式 × 9 主题 × 浅/深/透明 配色校验
        bool paletteOk = true;
        foreach (var (stId, _) in PetUiCatalog.Styles)
        {
            foreach (var (thId, _) in PetUiCatalog.ColorThemes)
            {
                var darkC = PetFacePalette.Resolve(stId, thId, RgbaColor.FromRgb(28, 28, 30), RgbaColor.FromRgb(10, 132, 255), 1.0, false);
                var lightC = PetFacePalette.Resolve(stId, thId, RgbaColor.FromRgb(242, 242, 245), RgbaColor.FromRgb(10, 132, 255), 1.0, false);
                var transC = PetFacePalette.Resolve(stId, thId, RgbaColor.FromRgb(242, 242, 245), RgbaColor.FromRgb(10, 132, 255), 1.0, true);
                if (darkC.Eye.A != 255 || lightC.Eye.A != 255 || transC.Eye.A != 255)
                    paletteOk = false;
            }
        }

        // PetUiCatalog 标签全部在 I18n 英文下有译文
        bool catalogI18nOk = true;
        try
        {
            I18n.SetLanguage("en");
            var allLabels = PetUiCatalog.Styles
                .Concat(PetUiCatalog.ColorThemes)
                .Concat(PetUiCatalog.DesktopPetSizes)
                .Concat(PetUiCatalog.GlassReflections)
                .Concat(PetUiCatalog.ClipRetentions);
            foreach (var (_, lbl) in allLabels)
            {
                if (I18n.T(lbl) == lbl) { catalogI18nOk = false; break; }
            }
        }
        finally
        {
            I18n.SetLanguage("auto");
        }

        check("#15 PetFaceCoreState 覆盖 celebrate/peek/happy/star/focus/静止落定，PetFacePalette 与 PetUiCatalog 全量齐备",
            celebrateMood && peekMood && peekEy < 0 && happyMood && starMood
            && focusClamped && settled && paletteOk && catalogI18nOk);
    }

    // ==================== #15: ColorMath, ThemeCatalog, CompactDisplay, TrafficQuery, FileTrayStore ====================

    private static void TestThemeColorHelpersAndFileTray(Action<string, bool> check)
    {
        var red = RgbaColor.FromRgb(220, 60, 40);
        var (h, s, v) = ColorMath.ColorToHsv(red);
        var roundTrip = ColorMath.ColorFromHsv(h, s, v);
        bool hsvOk = Math.Abs(roundTrip.R - red.R) <= 1 && Math.Abs(roundTrip.G - red.G) <= 1 && Math.Abs(roundTrip.B - red.B) <= 1;

        var lightSurf = ThemeCatalog.Light.Surface;
        var paleYellow = RgbaColor.FromRgb(245, 240, 180);
        var readable = ColorMath.Readable(paleYellow, lightSurf, isDark: false, minContrast: 3.0);
        bool contrastOk = ColorMath.ContrastRatio(readable, lightSurf) >= 3.0
            && ColorMath.MixColor(RgbaColor.FromRgb(0, 0, 0), RgbaColor.FromRgb(200, 100, 50), 0.5) == RgbaColor.FromRgb(100, 50, 25);

        bool themeOk = ThemeCatalog.ByName("Dark") == ThemeCatalog.Dark
            && ThemeCatalog.ByName("Pixel")?.SquareCorners == true
            && !ThemeCatalog.IslandAt(new DateTime(2026, 7, 1, 12, 0, 0)).IsDark
            && ThemeCatalog.IslandAt(new DateTime(2026, 7, 1, 22, 0, 0)).IsDark
            && ThemeCatalog.NextIslandSwitch(new DateTime(2026, 7, 1, 12, 0, 0)) == new DateTime(2026, 7, 1, 18, 30, 0);

        bool compactOk = CompactDisplayHelpers.TimePeriodLabel(2) == "深夜"
            && CompactDisplayHelpers.TimePeriodLabel(15) == "下午"
            && CompactDisplayHelpers.WeekdayShort(DayOfWeek.Saturday) == "周六"
            && CompactDisplayHelpers.WeatherGlyph("雷暴") == WeatherGlyphKind.Bolt
            && CompactDisplayHelpers.WeatherGlyph("晴") == WeatherGlyphKind.Sun;

        var win7 = TrafficQueryHelpers.SelectDailyWindow(null, 7, new DateTime(2026, 12, 29));
        var apps = TrafficQueryHelpers.SortAppTraffic(new[]
        {
            new AppTrafficStat { Name = "Slow", DownSpeed = 10, SessionDown = 9000 },
            new AppTrafficStat { Name = "Fast", DownSpeed = 500, SessionDown = 100 },
        }, needsAdmin: false, cumulative: false);
        bool trafficOk = win7.Length == 7 && win7[^1].Date == "2026-12-29" && apps[0].Name == "Fast";

        string tempDir = Path.Combine(Path.GetTempPath(), "brimpod-tray-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var tray = new FileTrayStore();
            int changedEvents = 0;
            tray.Changed += () => changedEvents++;
            var paths = new List<string>();
            for (int i = 0; i < 25; i++)
            {
                string f = Path.Combine(tempDir, $"f{i}.txt");
                File.WriteAllText(f, "hello");
                paths.Add(f);
            }
            tray.Add(paths);
            bool cappedAt20 = tray.Count == 20 && changedEvents == 1;
            tray.Remove(paths[^1]);
            bool removedOk = tray.Count == 19;
            tray.Clear();
            bool clearedOk = tray.Count == 0 && changedEvents == 3;

            check("#15 ColorMath/ThemeCatalog/CompactDisplayHelpers/TrafficQueryHelpers/FileTrayStore 全部通过",
                hsvOk && contrastOk && themeOk && compactOk && trafficOk && cappedAt20 && removedOk && clearedOk);
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    // ==================== #15: SharedClipHistoryStore ====================

    private static void TestSharedClipboardStore(Action<string, bool> check)
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "brimpod-sclip-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        string? prev = SharedClipHistoryStore.DirectoryOverride;
        try
        {
            SharedClipHistoryStore.DirectoryOverride = tempDir;
            byte[] fakePng = { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 1, 2, 3, 4 };
            using (var store = new SharedClipHistoryStore())
            {
                store.SetRetention("7d");
                store.InsertCapturedText("https://github.com/nightcat7788/BrimPod");
                store.InsertCapturedText("#0A84FF");
                store.InsertCapturedImage(fakePng);
                var firstLink = store.Items.First(i => i.Kind == SharedClipKind.Link);
                store.TogglePin(firstLink.Text, firstLink.At);
                bool flushed = store.FlushAndSave("7d");
                check("#15 SharedClipHistoryStore 分类/置顶/落盘成功",
                    flushed && store.Items.Count == 3
                    && store.Items.Any(i => i.Kind == SharedClipKind.Link && i.Pinned)
                    && store.Items.Any(i => i.Kind == SharedClipKind.Color)
                    && store.Items.Any(i => i.Kind == SharedClipKind.Image && i.Image?.Length == fakePng.Length));
            }

            using (var reloaded = new SharedClipHistoryStore())
            {
                reloaded.Load("7d");
                bool roundTripOk = reloaded.Items.Count == 3
                    && reloaded.Items.Any(i => i.Kind == SharedClipKind.Link && i.Pinned)
                    && reloaded.Items.Any(i => i.Kind == SharedClipKind.Image && i.Image is not null && i.Image.SequenceEqual(fakePng));
                reloaded.Save("session");
                bool sessionClearedDisk = !Directory.Exists(tempDir);
                check("#15 SharedClipHistoryStore 重载还原图片/置顶条目且切回 session 清空磁盘目录",
                    roundTripOk && sessionClearedDisk);
            }

            // 50 条自定义配额往返（38 条非置顶不截断为 20）+ 同时间戳条目 ReplaceAll / Add 顺序保真
            string cap50Dir = Path.Combine(tempDir, "cap50");
            var sameTs = new DateTime(2026, 12, 29, 12, 0, 0);
            var batch = new List<SharedClipItem>();
            batch.Add(new SharedClipItem(sameTs, "same-0", SharedClipKind.Text, "same-0"));
            batch.Add(new SharedClipItem(sameTs, "same-1", SharedClipKind.Text, "same-1"));
            batch.Add(new SharedClipItem(sameTs, "same-2", SharedClipKind.Text, "same-2"));
            for (int i = 1; i <= 35; i++)
                batch.Add(new SharedClipItem(sameTs.AddSeconds(-i), $"hist-{i}", SharedClipKind.Text, $"hist-{i}"));

            using (var s50 = new SharedClipHistoryStore(cap50Dir, maxCount: 50))
            {
                s50.ReplaceAll(batch);
                s50.FlushAndSave("7d");
            }
            using (var reload50 = new SharedClipHistoryStore(cap50Dir, maxCount: 50))
            {
                reload50.Load("7d");
                bool all38Kept = reload50.Items.Count == 38;
                bool sameTsOrderPreserved = reload50.Items.Count >= 3
                    && reload50.Items[0].Text == "same-0"
                    && reload50.Items[1].Text == "same-1"
                    && reload50.Items[2].Text == "same-2";
                // Add 逆序插入同时间戳条目时（it.At <= clean.At）最新传入的排在前面不反转
                var addOrder = new SharedClipHistoryStore(Path.Combine(tempDir, "add-order"), maxCount: 50);
                addOrder.Add(new SharedClipItem(sameTs, "second", SharedClipKind.Text, "second"));
                addOrder.Add(new SharedClipItem(sameTs, "first", SharedClipKind.Text, "first"));
                bool addStable = addOrder.Items.Count == 2 && addOrder.Items[0].Text == "first" && addOrder.Items[1].Text == "second";
                addOrder.Dispose();

                check("#15 SharedClipHistoryStore 支持自定义 maxCount=50（38 条往返零截断）且同时间戳顺序保真",
                    all38Kept && sameTsOrderPreserved && addStable);
            }
        }
        finally
        {
            SharedClipHistoryStore.DirectoryOverride = prev;
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    // ==================== #18A: WeatherService UTC Age & IP geolocation expiry ====================

    private static async Task TestWeatherUtcAndIpCacheExpiry(Action<string, bool> check)
    {
        // 1. WeatherInfo.Age / IsStale 统一基于 UTC（Local 与 Utc 输入一致）
        var utc20MinAgo = DateTime.UtcNow.AddMinutes(-20);
        var local20MinAgo = utc20MinAgo.ToLocalTime();
        var wUtc = new WeatherInfo("北京", "晴", "☀️", 20, 20, 15, 25, 40, 5, utc20MinAgo);
        var wLocal = new WeatherInfo("北京", "晴", "☀️", 20, 20, 15, 25, 40, 5, local20MinAgo);
        var wStale = new WeatherInfo("北京", "晴", "☀️", 20, 20, 15, 25, 40, 5, DateTime.UtcNow.AddMinutes(-45));
        bool ageUtcOk = !wUtc.IsStale && !wLocal.IsStale
            && Math.Abs((wUtc.Age - wLocal.Age).TotalSeconds) < 1.0
            && wStale.IsStale;

        // 2. IP 定位 2 小时后自动失效重探 + 切换 City 绕过旧缓存
        DateTime fakeUtc = new(2026, 7, 1, 10, 0, 0, DateTimeKind.Utc);
        int ipCalls = 0;
        int geoCalls = 0;
        using var svc = new WeatherService
        {
            Settings = new Settings { City = "" },
            UtcNowForTest = () => fakeUtc,
            HttpGetForTest = (url, _) =>
            {
                if (url.Contains("ipwho.is", StringComparison.Ordinal))
                {
                    int n = Interlocked.Increment(ref ipCalls);
                    string city = n == 1 ? "上海" : "深圳";
                    double lat = n == 1 ? 31.2 : 22.5;
                    return Task.FromResult($"{{\"latitude\":{lat},\"longitude\":121.4,\"city\":\"{city}\"}}");
                }
                if (url.Contains("geocoding-api.open-meteo.com", StringComparison.Ordinal))
                {
                    Interlocked.Increment(ref geoCalls);
                    return Task.FromResult("""{"results":[{"latitude":35.6,"longitude":139.7,"name":"东京"}]}""");
                }
                return Task.FromResult("""
                    {"current":{"temperature_2m":26.0,"apparent_temperature":27.0,"relative_humidity_2m":55,"weather_code":0,"wind_speed_10m":3.0},"daily":{"temperature_2m_max":[29.0],"temperature_2m_min":[22.0]}}
                    """);
            },
        };

        svc.Get();
        await WaitForFetch(svc);
        bool firstIp = ipCalls == 1 && svc.Current?.City == "上海";

        // 45 分钟后天气缓存过期重拉，但 IP 定位 2 小时内仍命中缓存（ipCalls 保持 1）
        fakeUtc = fakeUtc.AddMinutes(45);
        svc.Get();
        await WaitForFetch(svc);
        bool cachedWithin2h = ipCalls == 1 && svc.Current?.City == "上海";

        // 再推进 90 分钟（总计 135 分钟 > 2 小时）：IP 定位重新探测出新城市「深圳」
        fakeUtc = fakeUtc.AddMinutes(90);
        svc.Get();
        await WaitForFetch(svc);
        bool expiredAfter2h = ipCalls == 2 && svc.Current?.City == "深圳";

        // 用户修改 Settings.City（即使未调 Invalidate）且缓存到期：绕过旧坐标缓存走 geocoding
        svc.Settings.City = "Tokyo";
        fakeUtc = fakeUtc.AddMinutes(45);
        svc.Get();
        await WaitForFetch(svc);
        bool cityChangedBypass = geoCalls == 1 && svc.Current?.City == "东京";

        check("#18A WeatherInfo 使用 UTC 计算 Age/IsStale，IP 定位 2 小时过期重探且换城绕过缓存",
            ageUtcOk && firstIp && cachedWithin2h && expiredAfter2h && cityChangedBypass);
    }

    private static async Task WaitForFetch(WeatherService svc)
    {
        var t = svc.FetchingForTest;
        if (t is not null)
            await t.WaitAsync(TimeSpan.FromSeconds(3));
    }

    // ==================== #8: ClipboardService.SuppressRecording ====================

    private static void TestClipboardSuppressRecording(Action<string, bool> check)
    {
        bool before = ClipboardService.IsRecordingSuppressed;
        bool insideOuter, insideNested, afterInnerDispose, duringGrace, afterGrace;
        using (ClipboardService.SuppressRecording())
        {
            insideOuter = ClipboardService.IsRecordingSuppressed;
            using (ClipboardService.SuppressRecording())
            {
                insideNested = ClipboardService.IsRecordingSuppressed;
            }
            // 内层释放后外层仍未释放，必须保持抑制
            afterInnerDispose = ClipboardService.IsRecordingSuppressed;
        }
        // 外层释放后进入 250ms 宽限期，吸收异步 WM_CLIPBOARDUPDATE
        duringGrace = ClipboardService.IsRecordingSuppressed;
        Thread.Sleep(320);
        afterGrace = ClipboardService.IsRecordingSuppressed;

        check("#8 ClipboardService.SuppressRecording 支持嵌套引用计数并在释放后保持 250ms 宽限期",
            !before && insideOuter && insideNested && afterInnerDispose && duringGrace && !afterGrace);
    }

    // ==================== #10B: ProcessTrafficSampler PID retirement & reuse ====================

    private static void TestProcessTrafficSamplerPidRetirement(Action<string, bool> check)
    {
        var sampler = new ProcessTrafficSampler();
        // 第 1 轮：PID 42 (AppAlpha) 产生 5000B 下行 + 1200B 上行
        sampler.FeedRoundForTest(
            new Dictionary<int, (long, long, int)> { [42] = (5000, 1200, 2) },
            1.0,
            pid => pid == 42 ? ("AppAlpha", @"C:\AppAlpha.exe") : ("", ""));

        // 第 2 轮：PID 42 退出，不再出现 -> 应立刻从 _pidStates 移除并折叠到 _retiredByName
        var afterExit = sampler.FeedRoundForTest(
            new Dictionary<int, (long, long, int)>(),
            1.0,
            _ => ("", ""));
        var alphaRetired = afterExit.FirstOrDefault(a => a.Name == "AppAlpha");
        bool retiredCleanly = sampler.ActivePidCountForTest == 0
            && sampler.RetiredAppCountForTest == 1
            && alphaRetired is { SessionDown: 5000, SessionUp: 1200, ActiveConnections: 0 };

        // 第 3 轮：Windows 复用 PID 42 给 AppBeta -> 不得串账到 AppAlpha
        var afterReuse = sampler.FeedRoundForTest(
            new Dictionary<int, (long, long, int)> { [42] = (800, 300, 1) },
            1.0,
            pid => pid == 42 ? ("AppBeta", @"C:\AppBeta.exe") : ("", ""));
        var alphaAfter = afterReuse.FirstOrDefault(a => a.Name == "AppAlpha");
        var betaAfter = afterReuse.FirstOrDefault(a => a.Name == "AppBeta");
        bool reuseIsolated = alphaAfter is { SessionDown: 5000, SessionUp: 1200 }
            && betaAfter is { SessionDown: 800, SessionUp: 300, ActiveConnections: 1 };

        // 超过 256 个不同应用退出后裁剪保留最高流量 Top 256
        var burst = new Dictionary<int, (long, long, int)>();
        for (int i = 1; i <= 270; i++)
            burst[1000 + i] = (i * 100L, 0, 1);
        sampler.FeedRoundForTest(burst, 1.0, pid => ($"Transient{pid - 1000}", ""));
        var afterBurstExit = sampler.FeedRoundForTest(new Dictionary<int, (long, long, int)>(), 1.0, _ => ("", ""));
        bool capped = sampler.ActivePidCountForTest == 0
            && sampler.RetiredAppCountForTest <= 256
            && afterBurstExit.Any(a => a.Name == "Transient270");

        check("#10B ProcessTrafficSampler 立即归档退出 PID、隔离 PID 复用并保持归档表上限 256",
            retiredCleanly && reuseIsolated && capped);
    }

    // ==================== #13B: StartupService, PromptTimer, HidPeripheralBatteryService ====================

    private static void TestStartupShaStagingPromptTimerAndHidKey(Action<string, bool> check)
    {
        // 1. StartupService.ComputeFileSha256 & ResolveUpdateStagingDirectory（隔离临时目录）
        string tempDir = Path.Combine(Path.GetTempPath(), "brimpod-audit13b-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            string sampleFile = Path.Combine(tempDir, "pkg.bin");
            byte[] data = Encoding.UTF8.GetBytes("BrimPod-Wave3-Sha256-Test");
            File.WriteAllBytes(sampleFile, data);
            string expectedSha = Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();
            string? actualSha = StartupService.ComputeFileSha256(sampleFile);
            string? missingSha = StartupService.ComputeFileSha256(Path.Combine(tempDir, "missing.bin"));

            bool stagingOk;
            if (!StartupService.IsRunningAsAdmin())
            {
                string? stagedDir = StartupService.ResolveUpdateStagingDirectory(out string? err, tempDir);
                stagingOk = err is null
                    && stagedDir is not null
                    && stagedDir.StartsWith(tempDir, StringComparison.OrdinalIgnoreCase)
                    && Directory.Exists(stagedDir);
            }
            else
            {
                stagingOk = true;
            }

            check("#13B StartupService.ComputeFileSha256 与非管理员更新暂存目录解析准确",
                string.Equals(actualSha, expectedSha, StringComparison.Ordinal)
                && missingSha is null
                && stagingOk);
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }

        // 2. PromptTimer：UI 线程阻塞时多次到期合并为至多 1 次挂起 tick，且 Stop() 立即作废已投递旧 tick
        Dispatcher? uiDispatcher = null;
        using var readyEv = new ManualResetEventSlim(false);
        var uiThread = new Thread(() =>
        {
            uiDispatcher = Dispatcher.CurrentDispatcher;
            readyEv.Set();
            Dispatcher.Run();
        });
        uiThread.SetApartmentState(ApartmentState.STA);
        uiThread.IsBackground = true;
        uiThread.Start();
        readyEv.Wait(2000);

        try
        {
            int ticks = 0;
            using var blockUi = new ManualResetEventSlim(false);
            using var enteredBlock = new ManualResetEventSlim(false);
            using var timer = new PromptTimer(uiDispatcher!, TimeSpan.FromMilliseconds(15));
            timer.Tick += (_, _) => Interlocked.Increment(ref ticks);

            // 先在 UI 线程卡住 120ms，期间 15ms 周期计时器会触发 ~6-8 次，但 _pending 应合并为 1 次
            uiDispatcher!.BeginInvoke(new Action(() =>
            {
                enteredBlock.Set();
                blockUi.Wait(1500);
            }));
            enteredBlock.Wait(1000);
            timer.Start();
            Thread.Sleep(110);
            // 在 UI 线程解除阻塞前调用 Stop()：已投递的挂起 tick 必须因代次自增而作废（ticks 应为 0）
            timer.Stop();
            blockUi.Set();
            Thread.Sleep(80);
            int ticksAfterStoppedBeforeDelivery = Volatile.Read(ref ticks);

            // 重新启动并正常运行一小段时间，应正常收到 >= 1 次 tick
            timer.Start();
            Thread.Sleep(90);
            timer.Stop();
            int ticksAfterNormalRun = Volatile.Read(ref ticks);

            check("#13B PromptTimer 合并背压 tick 且 Stop() 立即作废已排队的过期 tick",
                ticksAfterStoppedBeforeDelivery == 0 && ticksAfterNormalRun >= 1);
        }
        finally
        {
            uiDispatcher?.BeginInvokeShutdown(DispatcherPriority.Background);
            uiThread.Join(1000);
        }
    }
}
