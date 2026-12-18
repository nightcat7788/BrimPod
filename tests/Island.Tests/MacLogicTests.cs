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
///   · 剪贴板分类纯逻辑（从 ClipboardHistory 提取到 ClipLogic）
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
        static ClipItem Item(string text, bool pinned, int minutesAgo = 0)
            => new(DateTime.Now.AddMinutes(-minutesAgo), text, ClipKind.Text, text) { Pinned = pinned };

        // 1) 混合场景：上限只淘汰非 Pinned
        var mixed = new List<ClipItem>
        {
            Item("newest", false),
            Item("pinned-old", true, 60),
            Item("unpinned-mid", false, 30),
        };
        ClipRetention.TrimExcess(mixed, maxCount: 2);
        check("P1-4 上限淘汰只删非 Pinned，常驻项保留",
            mixed.Count == 2
            && mixed.Any(x => x.Pinned && x.Text == "pinned-old")
            && mixed.Any(x => x.Text == "newest")
            && !mixed.Any(x => x.Text == "unpinned-mid"));

        // 2) 关键回归：全是常驻项时，一条都不删（原实现会无条件删末尾）
        var allPinned = new List<ClipItem>
        {
            Item("p1", true, 10),
            Item("p2", true, 20),
            Item("p3", true, 30),
        };
        ClipRetention.TrimExcess(allPinned, maxCount: 2);
        check("P1-4 全是常驻项时不删任何一条（原实现会误删最旧常驻项）",
            allPinned.Count == 3
            && allPinned.Any(x => x.Text == "p1")
            && allPinned.Any(x => x.Text == "p3"));

        // 3) 未超限不做任何事
        var under = new List<ClipItem> { Item("a", false), Item("b", false) };
        ClipRetention.TrimExcess(under, maxCount: 20);
        check("P1-4 未超限时不改动列表", under.Count == 2);

        // 3b) 内存字节上限淘汰：连续大图超出 maxBytes 时淘汰旧的非 Pinned 图，但保留最新 1 条及全部 Pinned 图
        var bigImages = new List<ClipItem>
        {
            new(DateTime.Now, "img-newest", ClipKind.Image, "") { Image = new byte[600] },
            new(DateTime.Now.AddMinutes(-1), "img-pinned", ClipKind.Image, "") { Image = new byte[800], Pinned = true },
            new(DateTime.Now.AddMinutes(-2), "img-old", ClipKind.Image, "") { Image = new byte[600] },
        };
        ClipRetention.TrimExcess(bigImages, maxCount: 20, maxBytes: 1500);
        check("剪贴板内存预算：超字节上限时自动淘汰最旧非常驻大图并保留常驻项与最新项",
            bigImages.Count == 2
            && bigImages[0].Preview == "img-newest"
            && bigImages[1].Preview == "img-pinned");

        var fullPinnedMac = new List<ClipItem>
        {
            Item("fresh-copy", pinned: false),
            Item("p1", pinned: true, 5),
            Item("p2", pinned: true, 10),
        };
        ClipRetention.TrimExcess(fullPinnedMac, maxCount: 2, maxBytes: 4);
        check("macOS 常驻项达上限时，新复制的 index 0 条目绝不被自身淘汰机制误删",
            fullPinnedMac.Count == 3 && fullPinnedMac[0].Text == "fresh-copy");

        // 4) 保留期天数映射
        check("保留策略天数映射：session=0 / 1d=1 / 7d=7 / 30d=30",
            ClipRetention.RetentionDays("session") == 0
            && ClipRetention.RetentionDays("1d") == 1
            && ClipRetention.RetentionDays("7d") == 7
            && ClipRetention.RetentionDays("30d") == 30
            && ClipRetention.RetentionDays("未知值") == 0);

        // 5) 按保留期清理：常驻项跳过
        var aged = new List<ClipItem>
        {
            Item("fresh", false, 0),
            Item("expired", false, 60 * 24 * 10),   // 10 天前
            Item("pinned-ancient", true, 60 * 24 * 99),
        };
        int removed = ClipRetention.ApplyRetention(aged, "7d", DateTime.Now);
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
            string en = ClipRetention.RetentionLabel("1d");
            I18n.SetLanguage("ja");
            string ja = ClipRetention.RetentionLabel("7d");
            I18n.SetLanguage("zh-TW");
            string tw = ClipRetention.RetentionLabel("30d");
            check($"P2-4 保留策略标签随语言切换（不再硬编码简体中文）[en='{en}' ja='{ja}' tw='{tw}']",
                en == "Keep 1 Day" && ja == "7日間保持" && tw == "保留 30 天");
        }
        finally { I18n.SetLanguage(saved.ToString()); }
    }

    // ---------- 剪贴板分类纯逻辑 ----------
    private static void RunClipClassifier(Action<string, bool> check)
    {
        check("单行 http(s) 链接识别为 Link",
            ClipClassifier.Classify("https://github.com/nightcat7788/BrimPod") == ClipKind.Link);
        check("带空白的文本不误判为 Link",
            ClipClassifier.Classify("see https://example.com now") != ClipKind.Link);
        check("十六进制与 rgb() 色值识别为 Color",
            ClipClassifier.Classify("#2e9bff") == ClipKind.Color
            && ClipClassifier.Classify("#2E9BFFCC") == ClipKind.Color
            && ClipClassifier.Classify("rgba(12, 34, 56, 0.5)") == ClipKind.Color);
        check("多行代码识别为 Code",
            ClipClassifier.Classify("public static void Main()\n{\n    Console.WriteLine(42);\n}") == ClipKind.Code);
        check("普通中英文文本识别为 Text",
            ClipClassifier.Classify("今天天气不错") == ClipKind.Text
            && ClipClassifier.Classify("return 餐厅") == ClipKind.Text);
        check("空串与纯空白识别为 Text",
            ClipClassifier.Classify("") == ClipKind.Text
            && ClipClassifier.Classify("   ") == ClipKind.Text);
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
