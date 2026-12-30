using System;
using System.IO;
using System.Linq;
using Island.Core.Monitoring;
using Island.Native;

namespace Island.Tests;

internal static class NetworkTrafficTests
{
    public static void Run(Action<string, bool> check)
    {
        TestLegacyMigrationAndPersistence(check);
        TestClockRollback(check);
        TestRolloverWindowsAdaptersAndReset(check);
        TestAppTrafficOrderFreezer(check);
        TestNettopParserAndTracker(check);
        TestProcessTrafficSamplerSmoke(check);
        TestTrafficI18n(check);
    }

    private static void TestLegacyMigrationAndPersistence(Action<string, bool> check)
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "Island-TrafficMig-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        string? prevOverride = NetworkTrafficLedger.DirectoryOverride;
        try
        {
            NetworkTrafficLedger.DirectoryOverride = tempDir;
            string filePath = NetworkTrafficLedger.GetStorageFilePath();

            // 写入旧版 v1 单日 traffic.json
            File.WriteAllText(filePath, "{\"date\":\"2026-12-25\",\"down\":1048576,\"up\":262144}");

            DateTime now = new(2026, 12, 25, 14, 30, 0);
            long tick = 10_000;
            var ledger = new NetworkTrafficLedger(() => now, () => tick);
            ledger.Load();

            var snap1 = ledger.BuildSnapshot();
            check("流量账本：平滑迁移旧版 v1 traffic.json 到今日/7日/30日累计",
                snap1.TodayDown == 1_048_576 && snap1.TodayUp == 262_144
                && snap1.Days7Down == 1_048_576 && snap1.Days7Up == 262_144
                && snap1.Days30Down == 1_048_576 && snap1.Days30Up == 262_144
                && snap1.DailyHistory.Length == 30
                && snap1.DailyHistory[^1].Date == "2026-12-25"
                && snap1.DailyHistory[^1].DownBytes == 1_048_576);

            // 追加流量并落盘，应升级为 v2 且不遗留临时文件
            ledger.Record(524_288, 131_072, 2_000_000, 500_000);
            string savedJson = File.ReadAllText(filePath);
            check("流量账本：迁移后落盘升级为 v2 格式且原子写入无临时文件残留",
                savedJson.Contains("\"version\":2", StringComparison.Ordinal)
                && savedJson.Contains("\"days\"", StringComparison.Ordinal)
                && !File.Exists($"{filePath}.tmp.{Environment.ProcessId}"));

            // 30 秒节流验证：10s 后不写盘，31s 后再写盘
            DateTime writeTime1 = File.GetLastWriteTimeUtc(filePath);
            tick += 10_000;
            ledger.Record(100, 200, 100, 200);
            var reloadedBeforeThrottle = new NetworkTrafficLedger(() => now, () => tick);
            reloadedBeforeThrottle.Load();
            check("流量账本：30 秒内多次增量受节流保护不重复刷盘",
                reloadedBeforeThrottle.BuildSnapshot().TodayDown == 1_048_576 + 524_288
                && writeTime1 <= File.GetLastWriteTimeUtc(filePath));

            tick += 31_000;
            ledger.Record(300, 400, 3_500_000, 800_000);
            var reloadedAfterThrottle = new NetworkTrafficLedger(() => now, () => tick);
            reloadedAfterThrottle.Load();
            var snap2 = reloadedAfterThrottle.BuildSnapshot();
            check("流量账本：超过 30 秒后自动落盘并保留峰值速率",
                snap2.TodayDown == 1_048_576 + 524_288 + 400
                && snap2.TodayUp == 262_144 + 131_072 + 600
                && Math.Abs(snap2.PeakDownSpeed - 3_500_000) < 1
                && Math.Abs(snap2.PeakUpSpeed - 800_000) < 1);

            // 损坏文件安全退回空账本
            File.WriteAllText(filePath, "{broken-json");
            var brokenLedger = new NetworkTrafficLedger(() => now, () => tick);
            brokenLedger.Load();
            var brokenSnap = brokenLedger.BuildSnapshot();
            check("流量账本：损坏 traffic.json 静默降级为空账本不抛异常",
                brokenSnap.TodayDown == 0 && brokenSnap.TodayUp == 0 && brokenSnap.DailyHistory.Length == 30);
        }
        finally
        {
            NetworkTrafficLedger.DirectoryOverride = prevOverride;
            try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    private static void TestClockRollback(Action<string, bool> check)
    {
        // 不调用 Load，避免本用例触碰真实流量文件；只验证内存修剪和恢复时钟后的汇总。
        DateTime original = new(2026, 12, 29, 12, 0, 0);
        DateTime now = original;
        long tick = 1_000;
        var ledger = new NetworkTrafficLedger(() => now, () => tick);
        ledger.Record(1_000, 500, 100, 50);

        now = original.AddDays(-28);
        tick += 31_000;
        ledger.Record(1, 1, 1, 1);
        now = original;
        var restored = ledger.BuildSnapshot();

        check("流量账本：系统时钟回拨再恢复不会删除原有日期与流量",
            restored.TodayDown == 1_000 && restored.TodayUp == 500
            && ledger.RetainedDayCount == 2);
    }

    private static void TestRolloverWindowsAdaptersAndReset(Action<string, bool> check)
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "Island-TrafficWin-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        string? prevOverride = NetworkTrafficLedger.DirectoryOverride;
        try
        {
            NetworkTrafficLedger.DirectoryOverride = tempDir;

            DateTime now = new(2026, 10, 20, 10, 0, 0); // 66 天前
            long tick = 1000;
            var ledger = new NetworkTrafficLedger(() => now, () => tick);
            ledger.Load();

            // Day -66（超过 60 天保留期，最终应被修剪）
            ledger.Record(9_000, 1_000, 500, 100, new[]
            {
                new AdapterTrafficDelta("wifi-1", "WLAN", "wifi", true, 9_000, 1_000),
            });

            // Day -35（保留在 60 天内，但不计入 30 日汇总）
            now = new DateTime(2026, 11, 20, 10, 0, 0);
            tick += 60_000;
            ledger.Record(8_000, 2_000, 600, 200, new[]
            {
                new AdapterTrafficDelta("wifi-1", "WLAN", "wifi", true, 8_000, 2_000),
            });

            // Day -15（计入 30 日，不计入 7 日）
            now = new DateTime(2026, 12, 10, 10, 0, 0);
            tick += 60_000;
            ledger.Record(10_000, 3_000, 1_000, 300, new[]
            {
                new AdapterTrafficDelta("eth-1", "Ethernet", "ethernet", true, 10_000, 3_000),
            });

            // Day -3（计入 7 日与 30 日）
            now = new DateTime(2026, 12, 22, 10, 0, 0);
            tick += 60_000;
            ledger.Record(4_000, 1_000, 1_500, 400, new[]
            {
                new AdapterTrafficDelta("wifi-1", "WLAN", "wifi", true, 4_000, 1_000),
            });

            // Day 0（今日 2026-12-25）：Wi-Fi 与有线双网卡同时累计，且测试 NaN/负速率防护
            now = new DateTime(2026, 12, 25, 18, 0, 0);
            tick += 60_000;
            ledger.Record(2_500, 500, 5_000, 1_200, new[]
            {
                new AdapterTrafficDelta("wifi-1", "WLAN", "wifi", true, 2_000, 400),
                new AdapterTrafficDelta("eth-1", "Ethernet", "ethernet", true, 500, 100),
            });
            ledger.Record(-50, -20, double.NaN, double.PositiveInfinity, new[]
            {
                new AdapterTrafficDelta("wifi-1", "WLAN", "wifi", true, 0, 0),
            });

            var snap = ledger.BuildSnapshot();
            bool ascending = true;
            for (int i = 1; i < snap.DailyHistory.Length; i++)
            {
                if (string.CompareOrdinal(snap.DailyHistory[i - 1].Date, snap.DailyHistory[i].Date) >= 0)
                {
                    ascending = false;
                    break;
                }
            }

            check("流量账本：30 个自然日严格升序补零且 60 天外记录被自动修剪",
                snap.DailyHistory.Length == 30
                && ascending
                && snap.DailyHistory[0].Date == "2026-11-26"
                && snap.DailyHistory[^1].Date == "2026-12-25"
                && snap.DailyHistory.Count(d => d.DownBytes == 0 && d.UpBytes == 0) == 27
                && ledger.RetainedDayCount == 4); // Day -35, -15, -3, 0（Day -66 已剪）

            check("流量账本：今日 / 近7日 / 近30日汇总与峰值速率精准无漂移",
                snap.TodayDown == 2_500 && snap.TodayUp == 500
                && snap.Days7Down == 6_500 && snap.Days7Up == 1_500
                && snap.Days30Down == 16_500 && snap.Days30Up == 4_500
                && Math.Abs(snap.PeakDownSpeed - 5_000) < 1
                && Math.Abs(snap.PeakUpSpeed - 1_200) < 1);

            var wifi = snap.Adapters.FirstOrDefault(a => a.Id == "wifi-1");
            var eth = snap.Adapters.FirstOrDefault(a => a.Id == "eth-1");
            check("流量账本：Wi-Fi 与有线网卡分项统计今日/7日/30日及在线态准确",
                wifi is not null && eth is not null
                && wifi.Kind == "wifi" && wifi.IsUp
                && wifi.TodayDown == 2_000 && wifi.Days7Down == 6_000 && wifi.Days30Down == 6_000
                && eth.Kind == "ethernet" && !eth.IsUp // 最后一轮只报了 wifi-1，eth-1 转为 offline
                && eth.TodayDown == 500 && eth.Days7Down == 500 && eth.Days30Down == 10_500);

            // 跨天滚动到 2026-12-26：今日归零、昨日进入 7 日/30 日历史
            now = new DateTime(2026, 12, 26, 0, 5, 0);
            var rolled = ledger.BuildSnapshot();
            check("流量账本：跨天滚动后今日与峰值自动归零且昨日流量平滑转入历史柱",
                rolled.TodayDown == 0 && rolled.TodayUp == 0
                && rolled.PeakDownSpeed == 0 && rolled.PeakUpSpeed == 0
                && rolled.DailyHistory[^1].Date == "2026-12-26" && rolled.DailyHistory[^1].DownBytes == 0
                && rolled.DailyHistory[^2].Date == "2026-12-25" && rolled.DailyHistory[^2].DownBytes == 2_500
                && rolled.Days7Down == 6_500 && rolled.Days30Down == 16_500);

            // 立即 Reset 清零并落盘
            ledger.Reset();
            var afterReset = ledger.BuildSnapshot();
            var reloaded = new NetworkTrafficLedger(() => now, () => tick);
            reloaded.Load();
            var reloadedSnap = reloaded.BuildSnapshot();
            check("流量账本：Reset() 立即清零内存并原子落盘，重新加载仍全零",
                afterReset.SessionDown == 0 && afterReset.TodayDown == 0
                && afterReset.Days7Down == 0 && afterReset.Days30Down == 0
                && afterReset.Adapters.Length == 0 && afterReset.DailyHistory.All(d => d.DownBytes == 0 && d.UpBytes == 0)
                && reloadedSnap.Days30Down == 0 && reloadedSnap.Adapters.Length == 0);
        }
        finally
        {
            NetworkTrafficLedger.DirectoryOverride = prevOverride;
            try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    private static void TestAppTrafficOrderFreezer(Action<string, bool> check)
    {
        var freezer = new AppTrafficOrderFreezer();
        var r1 = new[]
        {
            new AppTrafficStat { Pid = 10, Name = "Chrome", ExePath = @"C:\chrome.exe", DownSpeed = 500 },
            new AppTrafficStat { Pid = 20, Name = "Code", ExePath = @"C:\code.exe", DownSpeed = 300 },
            new AppTrafficStat { Pid = 30, Name = "Steam", ExePath = @"C:\steam.exe", DownSpeed = 100 },
        };

        var out1 = freezer.Apply(r1, frozen: false, sortKey: "live");
        check("AppTrafficOrderFreezer：未冻结时直出原排序",
            out1.Select(x => x.Name).SequenceEqual(new[] { "Chrome", "Code", "Steam" }));

        // 悬停冻结：Steam 跃升第一，Code 掉出榜单，Edge 新进榜
        var r2 = new[]
        {
            new AppTrafficStat { Pid = 30, Name = "Steam", ExePath = @"C:\steam.exe", DownSpeed = 900 },
            new AppTrafficStat { Pid = 10, Name = "Chrome", ExePath = @"C:\chrome.exe", DownSpeed = 400 },
            new AppTrafficStat { Pid = 40, Name = "Edge", ExePath = @"C:\edge.exe", DownSpeed = 200 },
        };
        var out2 = freezer.Apply(r2, frozen: true, sortKey: "live");
        check("AppTrafficOrderFreezer：悬停冻结保位且刷新数值、淘汰退出项、新项追加尾部",
            out2.Select(x => x.Name).SequenceEqual(new[] { "Chrome", "Steam", "Edge" })
            && Math.Abs(out2[0].DownSpeed - 400) < 1e-6
            && Math.Abs(out2[1].DownSpeed - 900) < 1e-6);

        // 切换排序维度（live -> total）时立即按新排序生效
        var out3 = freezer.Apply(r2, frozen: true, sortKey: "total");
        check("AppTrafficOrderFreezer：切换排序维度立即解除旧冻结序",
            out3.Select(x => x.Name).SequenceEqual(new[] { "Steam", "Chrome", "Edge" }));

        freezer.Reset();
        check("AppTrafficOrderFreezer：空输入安全返回空数组",
            freezer.Apply(null, frozen: false, sortKey: "live").Length == 0);
    }

    private static void TestNettopParserAndTracker(Action<string, bool> check)
    {
        const string sample1 = """
            ,bytes_in,bytes_out,
            Google Chrome.1234,10000,2000,
            Google Chrome.1235,5000,1000,
            com.apple.WebKit.Networking.4321,8000,500,
            curl.5678,100,50,
            """;

        var rows = NettopTrafficTracker.ParseOutput(sample1);
        check("Nettop 解析：兼容含空格/点号进程名并精准拆分末尾 PID",
            rows.Count == 4
            && rows[0] == new NettopTrafficTracker.RawRow(1234, "Google Chrome", 10000, 2000)
            && rows[2] == new NettopTrafficTracker.RawRow(4321, "com.apple.WebKit.Networking", 8000, 500));

        const string sampleWithTime = """
            time,,bytes_in,bytes_out,
            12:00:01.000,Google Chrome.1234,16000,5000,
            12:00:01.000,Google Chrome.1235,8000,1000,
            12:00:01.000,com.apple.WebKit.Networking.4321,8000,500,
            12:00:01.000,Safari.5678,999999,888888,
            """;

        var tracker = new NettopTrafficTracker();
        var first = tracker.Update(sample1, elapsedSeconds: 0);
        check("Nettop 差分：首轮仅建基线不把历史累计误算为瞬时峰值",
            tracker.IsReady && first.Length == 0);

        var second = tracker.Update(sampleWithTime, elapsedSeconds: 3.0);
        var chrome = second.FirstOrDefault(a => a.Name == "Google Chrome");
        var safari = second.FirstOrDefault(a => a.Name == "Safari");
        check("Nettop 差分：多 PID 按应用名聚合速率与会话累计，且防御 PID 复用假峰值",
            chrome is not null
            && chrome.SessionDown == 9000 // (16000-10000) + (8000-5000)
            && chrome.SessionUp == 3000   // (5000-2000) + (1000-1000)
            && Math.Abs(chrome.DownSpeed - 3000) < 1e-6
            && Math.Abs(chrome.UpSpeed - 1000) < 1e-6
            && safari is null); // PID 5678 从 curl 复用为 Safari：仅建基线，不产生 999999 假流量

        tracker.Reset();
        check("Nettop 差分：Reset() 清空当前榜单", tracker.CurrentApps.Length == 0);
    }

    private static void TestProcessTrafficSamplerSmoke(Action<string, bool> check)
    {
        if (!OperatingSystem.IsWindows())
        {
            check("ProcessTrafficSampler：非 Windows 跳过原生 P/Invoke 冒烟", true);
            return;
        }

        var sampler = new ProcessTrafficSampler();
        check("ProcessTrafficSampler：首次采样前 IsReady 为 false", !sampler.IsReady);

        var apps = sampler.Sample(pid => ($"proc-{pid}", ""), force: true);
        bool validFallback = !sampler.NeedsAdmin || apps.All(a => a.ActiveConnections > 0);
        check("ProcessTrafficSampler：真实 iphlpapi 采样零异常完成且未提权回退连接数有效",
            sampler.IsReady && apps is not null && validFallback);

        sampler.Reset();
        check("ProcessTrafficSampler：Reset() 清零榜单", sampler.CurrentApps.Length == 0);
    }

    private static void TestTrafficI18n(Action<string, bool> check)
    {
        string[] keys =
        {
            "网络流量统计", "统计 ›", "← 返回监控", "今日累计", "近7日累计", "近30日累计",
            "本次会话", "今日峰值", "网卡分项", "应用流量榜", "实时", "累计",
            "重置", "确认清零?", "需提权统计流量", "暂无活跃网络应用", "暂无网卡流量记录",
            "有线网络", "无线网络",
        };

        try
        {
            I18n.SetLanguage("en");
            bool enOk = keys.All(k => !string.Equals(I18n.T(k), k, StringComparison.Ordinal))
                && I18n.T("5 连接") == "5 conns"
                && I18n.T("1 连接") == "1 conn"
                && I18n.T("本次会话 ↓1.2 GB ↑300 MB") == "Session ↓1.2 GB ↑300 MB"
                && I18n.T("今日峰值 ↓10.0 MB/s ↑2.0 MB/s") == "Peak ↓10.0 MB/s ↑2.0 MB/s";

            I18n.SetLanguage("ja");
            bool jaOk = keys.All(k => !string.IsNullOrEmpty(I18n.T(k)))
                && I18n.T("网络流量统计") == "通信量統計"
                && I18n.T("← 返回监控") == "← モニター"
                && I18n.T("需提权统计流量") == "通信量計測には管理者権限が必要"
                && I18n.T("5 连接") == "5 接続";

            I18n.SetLanguage("zh-TW");
            bool twOk = I18n.T("网络流量统计") == "網路流量統計"
                && I18n.T("网卡分项") == "網路卡分項"
                && I18n.T("有线网络") == "有線網路"
                && I18n.T("无线网络") == "無線網路"
                && I18n.T("5 连接") == "5 連線";

            I18n.SetLanguage("zh-CN");
            bool cnOk = I18n.T("网络流量统计") == "网络流量统计"
                && I18n.T("5 连接") == "5 连接";

            check("I18n：流量统计子视图全部词条与动态模板四语言翻译准确", enOk && jaOk && twOk && cnOk);
        }
        finally
        {
            I18n.SetLanguage("auto");
        }
    }
}
