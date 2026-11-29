using Island.Native;

namespace Island.Tests;

/// <summary>进程快照：结构偏移读错时会表现为全 0 或找不到自己，这里用本进程做真机校验。</summary>
internal static class ProcessSnapshotTests
{
    public static void Run(Action<string, bool> check)
    {
        int self = Environment.ProcessId;
        int count = 0;
        bool foundSelf = false;
        string selfName = "";
        long selfWs = 0;
        TimeSpan selfCpu = TimeSpan.Zero;
        DateTime selfStart = DateTime.MinValue;

        bool ok = NativeProcessSnapshot.Enumerate((pid, create, cpu, ws, namePtr, nameChars) =>
        {
            count++;
            if (pid != self) return;
            foundSelf = true;
            selfName = NativeProcessSnapshot.ReadName(namePtr, nameChars);
            selfWs = ws;
            selfCpu = cpu;
            selfStart = DateTime.FromFileTimeUtc(create);
        });

        check("NtQuerySystemInformation 进程快照成功且进程数合理", ok && count > 10);
        check("快照里能找到本进程且名字去掉了 .exe", foundSelf && selfName.Equals("Island.Tests", StringComparison.OrdinalIgnoreCase));
        using var me = System.Diagnostics.Process.GetCurrentProcess();
        check("本进程工作集与 Process 口径同量级（偏移正确）",
            selfWs > 0 && Math.Abs(selfWs - me.WorkingSet64) < 64L * 1024 * 1024);
        check("本进程 CPU 时间与启动时间有效",
            selfCpu > TimeSpan.Zero && Math.Abs((selfStart - me.StartTime.ToUniversalTime()).TotalSeconds) < 2);
    }
}
