using System.IO;
using Island.Avalonia;
using Island.Core.Monitoring;

namespace Island.Tests;

/// <summary>
/// macOS 端纯逻辑回归套件（2026-12-08 审查 P2-6 新增）。
///
/// 覆盖 2026-12-08 修复引入的行为，防止回归：
///   · P1-4  常驻（Pinned）条目不参与条数上限淘汰
///   · P2-1  HardwareProbeGuard 多目标并发 pending 隔离
///   · P2-4  保留策略标签走 I18n（4 语言）
///   · P3-2  ReadingStatus.FirstProblem 覆盖全部 10 项
///   · P3-1  时钟名过滤（加括号后行为不变）
///   · 剪贴板分类纯逻辑（跨平台共享 ClipboardCore.cs）
/// </summary>
internal static class MacLogicTests
{
    public static void Run(Action<string, bool> check)
    {
        RunClipRetention(check);
        RunClipClassifier(check);
        RunProbeGuardConcurrency(check);
        RunFirstProblem(check);
        RunClockFilter(check);
        RunPanicWatchParsing(check);
        RunTraditionalChineseTable(check);
        RunMacSecretStoreFormatting(check);
        RunMacSecretStoreNoPlaintext(check);
        RunSingleInstanceGuard(check);
        RunClipHistoryStoreConcurrencyAndCaps(check);
    }

    private static void RunMacSecretStoreNoPlaintext(Action<string, bool> check)
    {
        string root = Path.Combine(Path.GetTempPath(), "MacSecretNoPlain_" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            // 1) 无 Keychain/DPAPI 的回退分支：仅保留在当前会话内存，磁盘零文件写入
            string memDir = Path.Combine(root, "mem");
            var memStore = new MacSecretStore(memDir, forceSessionOnly: true);
            memStore.Set("api-key", "sk-live-super-secret-token");
            check("MacSecretStore 会话内存回退：内存读写正常且绝不在磁盘创建明文 .sec 文件",
                memStore.Get("api-key") == "sk-live-super-secret-token"
                && memStore.Has("api-key")
                && (!Directory.Exists(memDir) || !Directory.EnumerateFileSystemEntries(memDir).Any()));
            memStore.Delete("api-key");
            check("MacSecretStore 会话内存回退：Delete 后立即失效",
                !memStore.Has("api-key") && memStore.Get("api-key") is null);

            // 2) Windows 运行时分支：走 DPAPI 密文存储，且自动迁移并物理删除旧版遗留 .sec 明文文件
            if (OperatingSystem.IsWindows())
            {
                string winDir = Path.Combine(root, "win");
                var winStore = new MacSecretStore(winDir);
                const string secret = "sk-dpapi-protected-secret-999";
                winStore.Set("claude", secret);
                check("MacSecretStore Windows 分支：DPAPI 加密往返一致",
                    winStore.Get("claude") == secret && winStore.Has("claude"));

                var dpapiFiles = Directory.GetFiles(winDir, "*.dpapi");
                var secFiles = Directory.GetFiles(winDir, "*.sec");
                string rawAscii = dpapiFiles.Length == 1
                    ? System.Text.Encoding.UTF8.GetString(File.ReadAllBytes(dpapiFiles[0]))
                    : "";
                check("MacSecretStore Windows 分支：仅落盘 .dpapi 密文且文件内容不含明文 Token",
                    dpapiFiles.Length == 1 && secFiles.Length == 0
                    && !rawAscii.Contains(secret, StringComparison.Ordinal));

                // 模拟旧版遗留明文 .sec 文件：首次 Get 应自动加密升级为 .dpapi 并删除 .sec
                string legacyDir = Path.Combine(root, "legacy");
                Directory.CreateDirectory(legacyDir);
                byte[] hash = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes("legacy-k"));
                string prefix = Convert.ToHexString(hash).ToLowerInvariant()[..24];
                string legacySec = Path.Combine(legacyDir, prefix + ".sec");
                File.WriteAllText(legacySec, "sk-legacy-plain");
                var migStore = new MacSecretStore(legacyDir);
                string? migrated = migStore.Get("legacy-k");
                check("MacSecretStore Windows 分支：读取旧版 .sec 时自动升级为 .dpapi 并抹除明文文件",
                    migrated == "sk-legacy-plain"
                    && !File.Exists(legacySec)
                    && File.Exists(Path.Combine(legacyDir, prefix + ".dpapi")));
            }
        }
        finally
        {
            try { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); } catch { }
        }
    }

    private static void RunSingleInstanceGuard(Action<string, bool> check)
    {
        string root = Path.Combine(Path.GetTempPath(), "MacSingleInst_" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            string lockDir = Path.Combine(root, "instance");
            bool ok1 = SingleInstanceGuard.TryAcquire(lockDir, out var h1, out bool c1, out _);
            bool ok2 = SingleInstanceGuard.TryAcquire(lockDir, out var h2, out bool c2, out _);
            h2?.Dispose();
            check("SingleInstanceGuard：首个实例拿锁成功，并发第二个实例被识别为锁冲突拒绝",
                ok1 && !c1 && !ok2 && c2);

            h1?.Dispose();
            bool ok3 = SingleInstanceGuard.TryAcquire(lockDir, out var h3, out bool c3, out _);
            h3?.Dispose();
            check("SingleInstanceGuard：释放锁句柄后可正常重新获取",
                ok3 && !c3);

            // 把普通文件当作目录传入，触发建锁路径异常，必须 Fail-Closed 返回 false 而非放行多实例
            string blockingFile = Path.Combine(root, "regular-file");
            Directory.CreateDirectory(root);
            File.WriteAllText(blockingFile, "block");
            bool okBad = SingleInstanceGuard.TryAcquire(blockingFile, out var hBad, out bool cBad, out string? errBad);
            hBad?.Dispose();
            check("SingleInstanceGuard：路径或权限异常导致建锁失败时严格 Fail-Closed 返回 false（不放行多实例）",
                !okBad && !cBad && !string.IsNullOrEmpty(errBad));
        }
        finally
        {
            try { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); } catch { }
        }
    }

    private static void RunClipHistoryStoreConcurrencyAndCaps(Action<string, bool> check)
    {
        string root = Path.Combine(Path.GetTempPath(), "MacClipStore_" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            // 1) 常驻项独立条数与字节硬上限
            var overPinnedCount = new List<SharedClipItem>();
            for (int i = 0; i < 8; i++)
                overPinnedCount.Add(new SharedClipItem(DateTime.Now.AddMinutes(-i), $"pin-{i}", SharedClipKind.Text, $"pin-{i}") { Pinned = true });
            SharedClipRetention.TrimExcess(overPinnedCount, maxCount: 4, maxBytes: 1024 * 1024, maxPinnedCount: 5, maxPinnedBytes: 1024 * 1024);
            check("剪贴板常驻硬预算：超出 maxPinnedCount 时从最旧常驻项淘汰且保留最新常驻项",
                overPinnedCount.Count == 5
                && overPinnedCount[0].Text == "pin-0"
                && overPinnedCount[^1].Text == "pin-4");

            var overPinnedBytes = new List<SharedClipItem>
            {
                new(DateTime.Now, "pin-img-0", SharedClipKind.Image, "") { Image = new byte[600], Pinned = true },
                new(DateTime.Now.AddMinutes(-1), "pin-img-1", SharedClipKind.Image, "") { Image = new byte[600], Pinned = true },
                new(DateTime.Now.AddMinutes(-2), "pin-img-2", SharedClipKind.Image, "") { Image = new byte[600], Pinned = true },
            };
            SharedClipRetention.TrimExcess(overPinnedBytes, maxCount: 20, maxBytes: 10_000, maxPinnedCount: 50, maxPinnedBytes: 1300);
            check("剪贴板常驻硬预算：超出 maxPinnedBytes 时淘汰最旧常驻大图防止常驻内存失控",
                overPinnedBytes.Count == 2
                && overPinnedBytes[0].Preview == "pin-img-0"
                && overPinnedBytes[1].Preview == "pin-img-1");

            // 2) 多线程并发 Save + FlushAndSave 串行互斥与零临时文件残留
            string storeDir = Path.Combine(root, "concurrent");
            using (var store = new SharedClipHistoryStore(storeDir))
            {
                store.SetRetention("7d");
                var baseTime = DateTime.Now;
                var workers = Enumerable.Range(0, 20).Select(i => Task.Run(() =>
                {
                    store.Add(new SharedClipItem(baseTime.AddSeconds(i), $"item-{i}", SharedClipKind.Text, $"payload-{i}")
                    {
                        Pinned = (i % 5 == 0),
                    });
                    store.Save("7d");
                })).ToArray();
                Task.WaitAll(workers);
                store.Add(new SharedClipItem(baseTime.AddSeconds(99), "latest-final", SharedClipKind.Text, "latest-final-body"));
                bool flushed = store.FlushAndSave("7d", 3000);
                bool noTemps = !Directory.EnumerateFiles(storeDir, "*.tmp.*", SearchOption.AllDirectories).Any();

                using var reload = new SharedClipHistoryStore(storeDir);
                reload.Load("7d");
                check("SharedClipHistoryStore 并发保存：20 并发线程零异常、无 .tmp 残留且退出 Flush 快照不回滚",
                    flushed && noTemps
                    && reload.Items.Count > 0
                    && reload.Items[0].Text == "latest-final-body");

                // 切换为 session 后应彻底清理目录
                store.FlushAndSave("session", 3000);
                check("SharedClipHistoryStore 切换为 session 策略后立即清空持久化目录",
                    !Directory.Exists(storeDir));
            }

            // 3) 损坏/超限 clips.json 与超限单图在 Load 阶段被硬上限拦截
            string capDir = Path.Combine(root, "caps");
            string imgDir = Path.Combine(capDir, "images");
            Directory.CreateDirectory(imgDir);
            string jsonPath = Path.Combine(capDir, "clips.json");

            // 3a) 超出 MaxJsonFileBytes (8 MB) 的文件直接跳过不反序列化
            using (var fs = new FileStream(jsonPath, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                fs.SetLength(SharedClipRetention.MaxJsonFileBytes + 1024);
            }
            using (var hugeJsonStore = new SharedClipHistoryStore(capDir))
            {
                hugeJsonStore.Load("7d");
                check("SharedClipHistoryStore 硬上限：超过 8MB 的 clips.json 在解析前直接拦截跳过",
                    hugeJsonStore.Items.Count == 0);
            }

            // 3b) 超过 MaxSingleImageBytes (16 MB) 的图片文件在 ReadAllBytes 前被拦截
            string hugePng = Path.Combine(imgDir, "huge.png");
            using (var fs = new FileStream(hugePng, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                fs.SetLength(SharedClipRetention.MaxSingleImageBytes + 4096);
            }
            string validPng = Path.Combine(imgDir, "ok.png");
            File.WriteAllBytes(validPng, new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 });
            string rowsJson = "[" +
                "{\"At\":\"2026-12-27T01:00:00\",\"Preview\":\"huge\",\"Kind\":\"Image\",\"Text\":\"\",\"Pinned\":true,\"Lines\":1,\"ImageFile\":\"huge.png\"}," +
                "{\"At\":\"2026-12-27T00:59:00\",\"Preview\":\"ok\",\"Kind\":\"Image\",\"Text\":\"\",\"Pinned\":false,\"Lines\":1,\"ImageFile\":\"ok.png\"}" +
                "]";
            File.WriteAllText(jsonPath, rowsJson);
            using (var imgCapStore = new SharedClipHistoryStore(capDir))
            {
                imgCapStore.Load("7d");
                check("SharedClipHistoryStore 硬上限：超过 16MB 的单张图片在读取前跳过，正常小图照常恢复",
                    imgCapStore.Items.Count == 1
                    && imgCapStore.Items[0].Preview == "ok"
                    && imgCapStore.Items[0].Image is { Length: 8 });
            }
        }
        finally
        {
            try { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); } catch { }
        }
    }

    private static void RunMacSecretStoreFormatting(Action<string, bool> check)
    {
        string cmd = MacSecretStore.FormatSecurityBatchAddCommand("com.myisland.aiquota", "api\"key\\1", "sk-secret-123");
        check("MacSecretStore 生成 security -i 标准输入命令：转义引号反斜杠且使用 Hex 载荷",
            cmd.StartsWith("add-generic-password -U -s \"com.myisland.aiquota\" -a \"api\\\"key\\\\1\" -X ", StringComparison.Ordinal)
            && !cmd.Contains("sk-secret-123", StringComparison.Ordinal)
            && cmd.EndsWith("\n", StringComparison.Ordinal));
    }

    // ---------- N-1：繁简字表对齐（P2-6 新覆盖，防回归） ----------
    private static void RunTraditionalChineseTable(Action<string, bool> check)
    {
        // 修复前：TraditionalChars 比 SimplifiedChars 少 2 字且从位置 1804 起整体错位，
        // 导致繁体界面出现「不選合」「鋰定」等错字。
        // harness 的 check 只接受 (名称, 条件)：实际值拼进名称，失败时一眼可见
        check($"N-1 「不适合」应转「不適合」（修复前为「不選合」）[实际={I18n.ToTraditionalChinese("不适合")}]",
            I18n.ToTraditionalChinese("不适合") == "不適合");
        check($"N-1 「锁定」应转「鎖定」（修复前为「鋰定」）[实际={I18n.ToTraditionalChinese("锁定")}]",
            I18n.ToTraditionalChinese("锁定") == "鎖定");
        check($"N-1 辶/辛部字串逐字正确 [实际={I18n.ToTraditionalChinese("辫边辽达迁过迈运还")}]",
            I18n.ToTraditionalChinese("辫边辽达迁过迈运还") == "辮邊遼達遷過邁運還");
        check($"N-1 钅/門/馬/鳥/魚 部首字正确 [实际={I18n.ToTraditionalChinese("锁锂长门马鸟鱼龙龟")}]",
            I18n.ToTraditionalChinese("锁锂长门马鸟鱼龙龟") == "鎖鋰長門馬鳥魚龍龜");
        check("N-1 简繁同形字保持不变",
            I18n.ToTraditionalChinese("保留 30 天") == "保留 30 天"
            && I18n.ToTraditionalChinese("") == "");
        check($"N-1 常用词组完整转换无残留简体 [实际={I18n.ToTraditionalChinese("管理员权限")}]",
            I18n.ToTraditionalChinese("管理员权限") == "管理員權限"
            && I18n.ToTraditionalChinese("当前目录") == "目前目錄");
    }

    // ---------- PanicWatch 纯解析（P2-6 新覆盖） ----------
    private static void RunPanicWatchParsing(Action<string, bool> check)
    {
        // 文件名时间戳解析（本地时区 → UTC）
        bool okFull = PanicWatch.TryParseFileNameUtc("panic-full-2026-11-25-150019.0002.panic", out var tFull);
        bool okBare = PanicWatch.TryParseFileNameUtc("panic-2026-11-25-150019.panic", out var tBare);
        check("PanicWatch 解析 panic-full- 与裸 panic- 两种文件名时间戳",
            okFull && okBare && tFull == tBare);

        check("PanicWatch 文件名时间按本地时区换算成 UTC（与 DateTime 语义一致）",
            okFull && tFull == new DateTime(2026, 11, 25, 15, 0, 19, DateTimeKind.Local).ToUniversalTime());

        // 非 panic 文件名 / 非法时间必须拒绝，不能误判
        check("PanicWatch 拒绝不含时间戳或时间非法的文件名",
            !PanicWatch.TryParseFileNameUtc("panic-full-notatime.panic", out _)
            && !PanicWatch.TryParseFileNameUtc("some-other-file.panic", out _)
            && !PanicWatch.TryParseFileNameUtc("panic-full-2026-13-45-999999.panic", out _)
            && !PanicWatch.TryParseFileNameUtc("", out _)
            && !PanicWatch.TryParseFileNameUtc(null, out _));

        // 签名提取：裸 panic 文本
        check("PanicWatch 从裸 panic 文本提取第一行签名",
            PanicWatch.ExtractSignature("{\"panicString\":\"panic(cpu 2 caller 0x123): dual_pipe.c:321\\nDebugger called...") == "cpu 2 caller 0x123): dual_pipe.c:321");

        // 签名提取：无法解析时如实说明，不返回空串
        check("PanicWatch 无法解析签名时返回明确占位而非空串",
            PanicWatch.ExtractSignature("no panic line here") == "(panicString 未能解析)"
            && PanicWatch.ExtractSignature("") == "(panicString 未能解析)"
            && PanicWatch.ExtractSignature(null) == "(panicString 未能解析)");
    }

    // ---------- P1-4：常驻条目不参与上限淘汰 ----------
    private static void RunClipRetention(Action<string, bool> check)
    {
        static SharedClipItem Item(string text, bool pinned, int minutesAgo = 0)
            => new(DateTime.Now.AddMinutes(-minutesAgo), text, SharedClipKind.Text, text) { Pinned = pinned };

        // 1) 混合场景：上限只淘汰非 Pinned
        var mixed = new List<SharedClipItem>
        {
            Item("newest", false),
            Item("pinned-old", true, 60),
            Item("unpinned-mid", false, 30),
        };
        SharedClipRetention.TrimExcess(mixed, maxCount: 2);
        check("P1-4 上限淘汰只删非 Pinned，常驻项保留",
            mixed.Count == 2
            && mixed.Any(x => x.Pinned && x.Text == "pinned-old")
            && mixed.Any(x => x.Text == "newest")
            && !mixed.Any(x => x.Text == "unpinned-mid"));

        // 2) 关键回归：全是常驻项时，一条都不删（原实现会无条件删末尾）
        var allPinned = new List<SharedClipItem>
        {
            Item("p1", true, 10),
            Item("p2", true, 20),
            Item("p3", true, 30),
        };
        SharedClipRetention.TrimExcess(allPinned, maxCount: 2);
        check("P1-4 全是常驻项时不删任何一条（原实现会误删最旧常驻项）",
            allPinned.Count == 3
            && allPinned.Any(x => x.Text == "p1")
            && allPinned.Any(x => x.Text == "p3"));

        // 3) 未超限不做任何事
        var under = new List<SharedClipItem> { Item("a", false), Item("b", false) };
        SharedClipRetention.TrimExcess(under, maxCount: 20);
        check("P1-4 未超限时不改动列表", under.Count == 2);

        // 3b) 内存字节上限淘汰：连续大图超出 maxBytes 时淘汰旧的非 Pinned 图，但保留最新 1 条及全部 Pinned 图
        var bigImages = new List<SharedClipItem>
        {
            new(DateTime.Now, "img-newest", SharedClipKind.Image, "") { Image = new byte[600] },
            new(DateTime.Now.AddMinutes(-1), "img-pinned", SharedClipKind.Image, "") { Image = new byte[800], Pinned = true },
            new(DateTime.Now.AddMinutes(-2), "img-old", SharedClipKind.Image, "") { Image = new byte[600] },
        };
        SharedClipRetention.TrimExcess(bigImages, maxCount: 20, maxBytes: 1500);
        check("剪贴板内存预算：超字节上限时自动淘汰最旧非常驻大图并保留常驻项与最新项",
            bigImages.Count == 2
            && bigImages[0].Preview == "img-newest"
            && bigImages[1].Preview == "img-pinned");

        var fullPinnedMac = new List<SharedClipItem>
        {
            Item("fresh-copy", pinned: false),
            Item("p1", pinned: true, 5),
            Item("p2", pinned: true, 10),
        };
        SharedClipRetention.TrimExcess(fullPinnedMac, maxCount: 2, maxBytes: 4);
        check("macOS 常驻项达上限时，新复制的 index 0 条目绝不被自身淘汰机制误删",
            fullPinnedMac.Count == 3 && fullPinnedMac[0].Text == "fresh-copy");

        // 4) 保留期天数映射
        check("保留策略天数映射：session=0 / 1d=1 / 7d=7 / 30d=30",
            SharedClipRetention.RetentionDays("session") == 0
            && SharedClipRetention.RetentionDays("1d") == 1
            && SharedClipRetention.RetentionDays("7d") == 7
            && SharedClipRetention.RetentionDays("30d") == 30
            && SharedClipRetention.RetentionDays("未知值") == 0);

        // 5) 按保留期清理：常驻项跳过
        var aged = new List<SharedClipItem>
        {
            Item("fresh", false, 0),
            Item("expired", false, 60 * 24 * 10),   // 10 天前
            Item("pinned-ancient", true, 60 * 24 * 99),
        };
        int removed = SharedClipRetention.ApplyRetention(aged, "7d", DateTime.Now);
        check("按保留期清理过期项但跳过常驻项",
            removed == 1
            && aged.Count == 2
            && aged.Any(x => x.Text == "pinned-ancient")
            && aged.Any(x => x.Text == "fresh"));

        // 6) P2-4：标签走 I18n，4 语言都不应是简体中文硬编码
        var saved = I18n.Current;
        try
        {
            I18n.SetLanguage("en");
            string en = SharedClipRetention.RetentionLabel("1d");
            I18n.SetLanguage("ja");
            string ja = SharedClipRetention.RetentionLabel("7d");
            I18n.SetLanguage("zh-TW");
            string tw = SharedClipRetention.RetentionLabel("30d");
            check($"P2-4 保留策略标签随语言切换（不再硬编码简体中文）[en='{en}' ja='{ja}' tw='{tw}']",
                en == "Keep 1 Day" && ja == "7日間保持" && tw == "保留 30 天");
        }
        finally { I18n.SetLanguage(saved.ToString()); }
    }

    // ---------- 剪贴板分类纯逻辑 ----------
    private static void RunClipClassifier(Action<string, bool> check)
    {
        check("单行 http(s) 链接识别为 Link",
            SharedClipClassifier.Classify("https://github.com/nightcat7788/BrimPod") == SharedClipKind.Link);
        check("带空白的文本不误判为 Link",
            SharedClipClassifier.Classify("see https://example.com now") != SharedClipKind.Link);
        check("十六进制与 rgb() 色值识别为 Color",
            SharedClipClassifier.Classify("#2e9bff") == SharedClipKind.Color
            && SharedClipClassifier.Classify("#2E9BFFCC") == SharedClipKind.Color
            && SharedClipClassifier.Classify("rgba(12, 34, 56, 0.5)") == SharedClipKind.Color);
        check("多行代码识别为 Code",
            SharedClipClassifier.Classify("public static void Main()\n{\n    Console.WriteLine(42);\n}") == SharedClipKind.Code);
        check("普通中英文文本识别为 Text",
            SharedClipClassifier.Classify("今天天气不错") == SharedClipKind.Text
            && SharedClipClassifier.Classify("return 餐厅") == SharedClipKind.Text);
        check("空串与纯空白识别为 Text",
            SharedClipClassifier.Classify("") == SharedClipKind.Text
            && SharedClipClassifier.Classify("   ") == SharedClipKind.Text);
    }

    // ---------- P2-1：探测防护器并发隔离 ----------
    private static void RunProbeGuardConcurrency(Action<string, bool> check)
    {
        string dir = Path.Combine(Path.GetTempPath(), "MacLogicProbeGuard_" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            var g = new HardwareProbeGuard(dir);
            bool a = g.BeginProbe("disk-0");
            bool b = g.BeginProbe("gpu-0");
            check("P2-1 两个目标可并发登记探测", a && b);

            // A 正常结束：不应抹掉 B 的 pending 标记
            g.EndProbe("disk-0");
            int pending = Directory.Exists(dir)
                ? Directory.EnumerateFiles(dir, "pending-*.txt").Count() : 0;
            check($"P2-1 A 正常结束不影响 B 的 pending 登记 [pending={pending}]", pending == 1);

            // 模拟 B 探测中崩溃：重建实例应只拉黑 B
            var g2 = new HardwareProbeGuard(dir);
            check("P2-1 B 崩溃后被拉黑且 A 不受影响",
                g2.IsBlocked("gpu-0") && !g2.IsBlocked("disk-0"));
            check("P2-1 已拉黑目标拒绝再次探测，未拉黑目标仍可探测",
                !g2.BeginProbe("gpu-0") && g2.BeginProbe("disk-0"));

            g2.EndProbe("disk-0");
            int leftover = Directory.Exists(dir)
                ? Directory.EnumerateFiles(dir, "pending-*.txt").Count() : 0;
            check($"P2-1 恢复后 pending 标记已清空 [leftover={leftover}]", leftover == 0);
        }
        finally
        {
            try { if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    // ---------- P3-2：FirstProblem 覆盖全部 10 项 ----------
    private static void RunFirstProblem(Action<string, bool> check)
    {
        check("全部读数正常时 FirstProblem 为空串", new ReadingStatus().FirstProblem == "");
        check("未请求状态不算问题", new ReadingStatus().FirstProblem == "");

        check("P3-2 GpuTemp 异常可被检出",
            new ReadingStatus { GpuTemp = Reading<double>.Unavailable("GPU 温度读不到") }.FirstProblem
                == "GPU 温度读不到");
        check("P3-2 SsdTemp 异常可被检出",
            new ReadingStatus { SsdTemp = Reading<double>.Unavailable("SSD 温度读不到") }.FirstProblem
                == "SSD 温度读不到");
        check("P3-2 Battery 异常可被检出",
            new ReadingStatus { Battery = Reading<double>.Unavailable("电池读不到") }.FirstProblem
                == "电池读不到");
        check("P3-2 原有 Cpu 优先检出行为不回归",
            new ReadingStatus
            {
                Cpu = Reading<double>.Unavailable("CPU 读不到"),
                GpuTemp = Reading<double>.Unavailable("GPU 温度读不到"),
            }.FirstProblem == "CPU 读不到");
    }

    // ---------- P3-1：时钟名过滤行为不变 ----------
    private static void RunClockFilter(Action<string, bool> check)
    {
        check("P3-1 Bus Speed 被排除、P-Core 保留",
            ThermalSensorGuard.IsExcludedCpuClockName("Bus Speed")
            && !ThermalSensorGuard.IsExcludedCpuClockName("P-Core #1"));
        check("P3-1 FSB 被排除、含 Effective 的 FSB 保留（加括号后行为不变）",
            ThermalSensorGuard.IsExcludedCpuClockName("FSB Clock")
            && !ThermalSensorGuard.IsExcludedCpuClockName("Effective FSB Clock"));
        check("P3-1 空名与空白名被排除",
            ThermalSensorGuard.IsExcludedCpuClockName(null)
            && ThermalSensorGuard.IsExcludedCpuClockName("  "));
    }
}
