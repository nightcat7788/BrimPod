using System.IO;
using Island.Core.Monitoring;

namespace Island.Tests;

internal static class BatteryHistoryTests
{
    public static void Run(Action<string, bool> check)
    {
        var t0 = new DateTimeOffset(2026, 12, 16, 12, 0, 0, TimeSpan.Zero);
        var store = new BatteryHistoryStore();

        check("电量历史：记录首个真实读数并拒绝非法百分比",
            store.Record(new BatterySample("mouse", t0, 80, false))
            && !store.Record(new BatterySample("mouse", t0, -1, false))
            && !store.Record(new BatterySample("mouse", t0, 101, false))
            && !store.Record(new BatterySample("", t0, 80, false)));

        check("电量历史：60 秒内不重复记录，充电变化最快 60 秒记一点",
            !store.Record(new BatterySample("mouse", t0.AddSeconds(30), 80, false))
            && store.Record(new BatterySample("mouse", t0.AddMinutes(2), 82, true)));

        check("电量历史：相同充电状态的普通读数按 30 分钟节流",
            !store.Record(new BatterySample("mouse", t0.AddMinutes(20), 81, true))
            && store.Record(new BatterySample("mouse", t0.AddMinutes(33), 78, true)));

        check("电量历史：不同设备独立节流",
            store.Record(new BatterySample("keyboard", t0.AddMinutes(5), 50, false)));

        var summary = store.Summarize("mouse", t0.AddHours(-24), t0.AddHours(1));
        check("电量历史：24 小时汇总首末值、极值和样本数正确",
            summary.Count == 3 && summary.FirstPercent == 80 && summary.LastPercent == 78
            && summary.LowestPercent == 78 && summary.HighestPercent == 82
            && summary.ChangePercent == -2);
        check("电量历史：设备键匹配不区分大小写且窗口外读数不计入",
            store.Summarize("MOUSE", t0.AddHours(-1), t0.AddHours(1)).Count == 3
            && store.Summarize("mouse", t0.AddHours(2), t0.AddHours(3)).Count == 0);
        check("电量历史：乱序写入不会污染最新样本",
            !store.Record(new BatterySample("mouse", t0.AddMinutes(1), 90, false))
            && store.Summarize("mouse", t0.AddHours(-24), t0.AddHours(1)).LastPercent == 78);

        var clockRollback = new BatteryHistoryStore();
        clockRollback.Record(new BatterySample("mouse", t0, 80, false));
        clockRollback.Record(new BatterySample("mouse", t0.AddMinutes(31), 79, false));
        clockRollback.Record(new BatterySample("keyboard", t0, 55, false));
        int beforeRollback = clockRollback.Count;
        check("电量历史：大幅回拨的旧时间戳被拒绝且不清空任何设备有效历史",
            !clockRollback.Record(new BatterySample("mouse", t0.AddHours(-2), 85, false))
            && clockRollback.Count == beforeRollback
            && clockRollback.SnapshotSamples().Count(s => s.TimestampUtc >= t0) == beforeRollback);

        string dir = Path.Combine(Path.GetTempPath(), "Island-BatteryHistory-" + Guid.NewGuid().ToString("N"));
        string file = Path.Combine(dir, "battery-history.json");
        try
        {
            check("电量历史：原子保存成功且不留临时文件",
                store.Save(file) && File.Exists(file)
                && !File.Exists(file + ".tmp." + Environment.ProcessId));
            var loaded = BatteryHistoryStore.Load(file, t0.AddHours(1));
            var roundTrip = loaded.Summarize("mouse", t0.AddHours(-24), t0.AddHours(1));
            check("电量历史：JSON 落盘往返保留统计与样本总数",
                loaded.Count == 4 && roundTrip.Count == 3 && roundTrip.FirstPercent == 80
                && roundTrip.LastPercent == 78 && roundTrip.HighestPercent == 82);

            var pruning = new BatteryHistoryStore();
            pruning.Load(new[]
            {
                new BatterySample("old", t0.AddDays(-31), 20, false),
                new BatterySample("current", t0, 90, false),
                new BatterySample("future", t0.AddHours(2), 90, false),
            }, t0);
            check("电量历史：加载时修剪超过 30 天及异常未来的样本",
                pruning.Count == 1 && pruning.Summarize("current", t0.AddDays(-1), t0).Count == 1);

            File.WriteAllText(file, "{broken");
            var broken = BatteryHistoryStore.Load(file, t0);
            check("电量历史：损坏文件安全退回空库", broken.Count == 0);
            check("电量历史：空值与非法时间不会入库",
                !BatteryHistoryStore.IsValid(null)
                && !BatteryHistoryStore.IsValid(new BatterySample("mouse", DateTimeOffset.MinValue, 50, false)));
        }
        finally
        {
            try { if (Directory.Exists(dir)) Directory.Delete(dir, true); } catch { }
        }
    }
}
