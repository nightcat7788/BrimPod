using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json.Nodes;
using Island.Core.Monitoring;

namespace Island.Tests;

internal static class McpAndUxTests
{
    public static void Run(Action<string, bool> check)
    {
        TestThermalHoldFilter(check);
        TestProcessOrderFreezer(check);
        TestMcpHardwareMerge(check);
        TestMcpReadOnlyServer(check);
        TestWindowsRightClickGuards(check);
    }

    private static void TestWindowsRightClickGuards(Action<string, bool> check)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        string? repoRoot = null;
        for (int i = 0; i < 8 && dir is not null; i++, dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "Island.sln"))) { repoRoot = dir.FullName; break; }
        }
        check("Windows 右键回归守卫: IslandWindow 捕获必须落在 islandCanvas 上且 App 具备 0x88980406 渲染线程自愈",
            repoRoot is not null
            && VerifyRightClickSourceGuards(repoRoot));
    }

    private static bool VerifyRightClickSourceGuards(string repoRoot)
    {
        string controlsDir = Path.Combine(repoRoot, "src", "Island.App", "Controls");
        string winCs = string.Concat(
            Directory.EnumerateFiles(controlsDir, "IslandWindow*.cs").Select(File.ReadAllText));
        string appCs = File.ReadAllText(Path.Combine(repoRoot, "src", "Island.App", "App.xaml.cs"));
        return winCs.Contains("islandCanvas.CaptureMouse()", StringComparison.Ordinal)
            && winCs.Contains("islandCanvas.ReleaseMouseCapture()", StringComparison.Ordinal)
            && winCs.Contains("islandCanvas.LostMouseCapture += OnLostMouseCapture;", StringComparison.Ordinal)
            && !winCs.Contains("if (!CaptureMouse())", StringComparison.Ordinal)
            && appCs.Contains("0x88980406", StringComparison.OrdinalIgnoreCase)
            && appCs.Contains("TryRecoverFromRenderThreadFailure()", StringComparison.Ordinal)
            && appCs.Contains("--render-recovered", StringComparison.Ordinal);
    }

    private static void TestThermalHoldFilter(Action<string, bool> check)
    {
        var filter = new ThermalHoldFilter(TimeSpan.FromSeconds(3));
        var t0 = new DateTime(2026, 12, 10, 12, 0, 0, DateTimeKind.Utc);

        check("ThermalHoldFilter: 有效温度立即返回并缓存",
            filter.Update(64.5, t0) == 64.5);

        check("ThermalHoldFilter: 3秒内短暂缺测沿用上次有效读数不掉0",
            filter.Update(null, t0.AddSeconds(1)) == 64.5
            && filter.Update(0.0, t0.AddSeconds(2.5)) == 64.5
            && filter.Update(double.NaN, t0.AddSeconds(3.0)) == 64.5);

        check("ThermalHoldFilter: 超过3秒仍缺测返回 null 而非伪造0度",
            filter.Update(null, t0.AddSeconds(3.1)) is null);

        check("ThermalHoldFilter: 恢复有效读数后立即刷新",
            filter.Update(71.0, t0.AddSeconds(4.0)) == 71.0);
    }

    private static void TestProcessOrderFreezer(Action<string, bool> check)
    {
        var freezer = new ProcessOrderFreezer();
        var s1 = new[]
        {
            new TopProcess { Name = "chrome", CpuPercent = 25, MemoryMB = 1200 },
            new TopProcess { Name = "code", CpuPercent = 15, MemoryMB = 900 },
            new TopProcess { Name = "dotnet", CpuPercent = 10, MemoryMB = 400 },
        };
        var s2 = new[]
        {
            new TopProcess { Name = "dotnet", CpuPercent = 40, MemoryMB = 500 },
            new TopProcess { Name = "chrome", CpuPercent = 5, MemoryMB = 1300 },
            new TopProcess { Name = "code", CpuPercent = 20, MemoryMB = 950 },
        };

        var r1 = freezer.Apply(s1, frozen: false, sortKey: "cpu");
        var r2 = freezer.Apply(s2, frozen: true, sortKey: "cpu");
        check("ProcessOrderFreezer: 悬停冻结保持原行序且实时刷新每行数值",
            r1[0].Name == "chrome"
            && r2.Length == 3
            && r2[0].Name == "chrome" && r2[0].CpuPercent == 5 && r2[0].MemoryMB == 1300
            && r2[1].Name == "code" && r2[1].CpuPercent == 20
            && r2[2].Name == "dotnet" && r2[2].CpuPercent == 40);

        var r3 = freezer.Apply(s2, frozen: true, sortKey: "mem");
        check("ProcessOrderFreezer: 切换排序维度立即解除旧冻结顺序",
            r3[0].Name == "dotnet");

        var r4 = freezer.Apply(s2, frozen: false, sortKey: "cpu");
        check("ProcessOrderFreezer: 移开指针后恢复最新快照顺序",
            r4[0].Name == "dotnet" && r4[1].Name == "chrome");

        var disappeared = new ProcessOrderFreezer();
        disappeared.Apply(s1, frozen: false, sortKey: "cpu");
        var replacement = disappeared.Apply(new[]
        {
            new TopProcess { Name = "new-app", CpuPercent = 50, MemoryMB = 100 },
        }, frozen: true, sortKey: "cpu");
        check("ProcessOrderFreezer: 冻结时淘汰消失进程并保留新榜单",
            replacement.Length == 1 && replacement[0].Name == "new-app"
            && replacement[0].CpuPercent == 50);

        var reordered = disappeared.Apply(new[]
        {
            new TopProcess { Name = "other-app", CpuPercent = 60, MemoryMB = 200 },
            new TopProcess { Name = "new-app", CpuPercent = 55, MemoryMB = 110 },
        }, frozen: true, sortKey: "cpu");
        check("ProcessOrderFreezer: 新进入的行后续也保持冻结顺序",
            reordered.Length == 2 && reordered[0].Name == "new-app"
            && reordered[1].Name == "other-app" && reordered[0].CpuPercent == 55);
    }

    private static void TestMcpHardwareMerge(Action<string, bool> check)
    {
        var previous = new McpHardwareStatus
        {
            CpuUsagePct = 42.5,
            MemoryUsagePct = 61.5,
            MemoryUsedGB = 9.75,
            MemoryTotalGB = 16,
            GpuUsagePct = 73.5,
            DownloadBps = 1200,
            UploadBps = 3400,
            BatteryPct = 18,
            BatteryOnExternalPower = false,
        };
        var partial = new MonitorSnapshot
        {
            Timestamp = new DateTime(2026, 12, 10, 12, 1, 0, DateTimeKind.Utc),
            // 旧数值字段的默认值模拟“本轮未请求”，不能覆盖 previous。
            Status = new ReadingStatus(),
        };
        var preserved = McpStateStore.MergeHardware(previous, partial);
        check("MCP 快照合并: 未请求的 CPU/内存/GPU/网络/电池不清零",
            preserved.CpuUsagePct == 42.5
            && preserved.MemoryUsagePct == 61.5 && preserved.MemoryUsedGB == 9.75
            && preserved.MemoryTotalGB == 16 && preserved.GpuUsagePct == 73.5
            && preserved.DownloadBps == 1200 && preserved.UploadBps == 3400
            && preserved.BatteryPct == 18 && !preserved.BatteryOnExternalPower);

        var full = new MonitorSnapshot
        {
            Timestamp = new DateTime(2026, 12, 10, 12, 2, 0, DateTimeKind.Utc),
            CpuUsage = 44.4,
            MemoryUsagePercent = 62.4,
            MemoryUsedGB = 10.25,
            MemoryTotalGB = 16,
            GpuUsage = 74.4,
            DownloadSpeed = 2200,
            UploadSpeed = 4400,
            BatteryPercent = 19,
            BatteryOnExternalPower = true,
            Status = new ReadingStatus
            {
                Cpu = Reading<double>.Of(44.4),
                Memory = Reading<double>.Of(62.4),
                Gpu = Reading<double>.Of(74.4),
                NetDown = Reading<double>.Of(2200),
                NetUp = Reading<double>.Of(4400),
                Battery = Reading<double>.Of(19),
            },
        };
        var updated = McpStateStore.MergeHardware(previous, full);
        check("MCP 快照合并: Available 读数仍按最新采样更新",
            updated.CpuUsagePct == 44.4 && updated.MemoryUsagePct == 62.4
            && updated.MemoryUsedGB == 10.25 && updated.GpuUsagePct == 74.4
            && updated.DownloadBps == 2200 && updated.UploadBps == 4400
            && updated.BatteryPct == 19 && updated.BatteryOnExternalPower);
    }

    private static void TestMcpReadOnlyServer(Action<string, bool> check)
    {
        var sampleState = new McpStateSnapshot
        {
            Hardware = new McpHardwareStatus
            {
                TimestampUtc = new DateTime(2026, 12, 10, 12, 0, 0, DateTimeKind.Utc),
                CpuUsagePct = 32.5,
                MemoryUsagePct = 61.0,
                CpuTempC = 58.0,
            },
            AiQuotas =
            {
                new McpAiToolQuota { ToolId = "claude", DisplayName = "Claude Code", TodayTokens = 12345, TodayCostUsd = 0.42 },
            },
            RecentAlerts =
            {
                new McpAlertRecord
                {
                    TimestampUtc = new DateTime(2026, 12, 10, 11, 55, 0, DateTimeKind.Utc),
                    Kind = "HighTemperature",
                    Value = 92.0,
                    Threshold = 90.0,
                    TopProcesses = { new McpAlertProcess { Name = "dotnet", CpuPct = 68.5 } },
                },
            },
        };

        string? initResp = McpReadOnlyServer.HandleRequestLine(
            "{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"initialize\",\"params\":{}}",
            () => false, () => sampleState);
        check("MCP: initialize 返回协议版本与 brimpod 服务名",
            initResp is not null
            && initResp.Contains("\"brimpod\"", StringComparison.Ordinal)
            && initResp.Contains(McpReadOnlyServer.ProtocolVersion, StringComparison.Ordinal));

        string? notifResp = McpReadOnlyServer.HandleRequestLine(
            "{\"jsonrpc\":\"2.0\",\"method\":\"notifications/initialized\"}",
            () => false, () => sampleState);
        check("MCP: notifications/initialized 不返回响应体", notifResp is null);

        string? listResp = McpReadOnlyServer.HandleRequestLine(
            "{\"jsonrpc\":\"2.0\",\"id\":2,\"method\":\"tools/list\"}",
            () => false, () => sampleState);
        check("MCP: tools/list 声明 3 个只读工具且带 readOnlyHint=true",
            listResp is not null
            && listResp.Contains("get_hardware_status", StringComparison.Ordinal)
            && listResp.Contains("get_ai_quota_summary", StringComparison.Ordinal)
            && listResp.Contains("get_recent_alerts", StringComparison.Ordinal)
            && listResp.Contains("\"readOnlyHint\":true", StringComparison.Ordinal));

        string? blockedResp = McpReadOnlyServer.HandleRequestLine(
            "{\"jsonrpc\":\"2.0\",\"id\":3,\"method\":\"tools/call\",\"params\":{\"name\":\"get_hardware_status\"}}",
            () => false, () => sampleState);
        check("MCP: 未开启 McpEnabled 时拒绝工具调用（-32001）",
            blockedResp is not null && blockedResp.Contains("-32001", StringComparison.Ordinal));

        string? hwResp = McpReadOnlyServer.HandleRequestLine(
            "{\"jsonrpc\":\"2.0\",\"id\":4,\"method\":\"tools/call\",\"params\":{\"name\":\"get_hardware_status\"}}",
            () => true, () => sampleState);
        string? aiResp = McpReadOnlyServer.HandleRequestLine(
            "{\"jsonrpc\":\"2.0\",\"id\":5,\"method\":\"tools/call\",\"params\":{\"name\":\"get_ai_quota_summary\"}}",
            () => true, () => sampleState);
        string? alertResp = McpReadOnlyServer.HandleRequestLine(
            "{\"jsonrpc\":\"2.0\",\"id\":6,\"method\":\"tools/call\",\"params\":{\"name\":\"get_recent_alerts\"}}",
            () => true, () => sampleState);
        check("MCP: 开启后 3 个只读工具返回脱敏快照 JSON",
            hwResp is not null && hwResp.Contains("32.5", StringComparison.Ordinal) && hwResp.Contains("58", StringComparison.Ordinal)
            && aiResp is not null && aiResp.Contains("Claude Code", StringComparison.Ordinal) && aiResp.Contains("12345", StringComparison.Ordinal)
            && alertResp is not null && alertResp.Contains("HighTemperature", StringComparison.Ordinal) && alertResp.Contains("dotnet", StringComparison.Ordinal));

        string? unknownResp = McpReadOnlyServer.HandleRequestLine(
            "{\"jsonrpc\":\"2.0\",\"id\":7,\"method\":\"tools/call\",\"params\":{\"name\":\"kill_process\"}}",
            () => true, () => sampleState);
        check("MCP: 未知或非只读工具名返回 -32602 错误",
            unknownResp is not null && unknownResp.Contains("-32602", StringComparison.Ordinal));

        string? badMethodResp = McpReadOnlyServer.HandleRequestLine(
            "{\"jsonrpc\":\"2.0\",\"id\":8,\"method\":123}",
            () => true, () => sampleState);
        check("MCP: 非字符串 method 返回 -32600 而不抛出",
            badMethodResp is not null && badMethodResp.Contains("-32600", StringComparison.Ordinal));

        string? badNameResp = McpReadOnlyServer.HandleRequestLine(
            "{\"jsonrpc\":\"2.0\",\"id\":9,\"method\":\"tools/call\",\"params\":{\"name\":123}}",
            () => true, () => sampleState);
        check("MCP: 非字符串工具名返回 -32602 而不抛出",
            badNameResp is not null && badNameResp.Contains("-32602", StringComparison.Ordinal));

        string? badNotificationResp = McpReadOnlyServer.HandleRequestLine(
            "{\"jsonrpc\":\"2.0\",\"method\":123}",
            () => true, () => sampleState);
        check("MCP: 畸形 notification 仍不返回响应体", badNotificationResp is null);

        string? stateFailureResp = McpReadOnlyServer.HandleRequestLine(
            "{\"jsonrpc\":\"2.0\",\"id\":10,\"method\":\"tools/call\",\"params\":{\"name\":\"get_hardware_status\"}}",
            () => true, () => throw new InvalidOperationException("test read failure"));
        check("MCP: 单条状态读取异常返回 -32603 而不终止会话",
            stateFailureResp is not null && stateFailureResp.Contains("-32603", StringComparison.Ordinal));

        string cfgJson = McpReadOnlyServer.BuildClientConfigJson(@"C:\Program Files\BrimPod\BrimPod.exe");
        var cfgNode = JsonNode.Parse(cfgJson);
        check("MCP: BuildClientConfigJson 生成合法 JSON 且参数为 --mcp",
            cfgNode?["mcpServers"]?["brimpod"]?["args"]?[0]?.GetValue<string>() == "--mcp");

        string tmpPath = Path.Combine(Path.GetTempPath(), $"brimpod-mcp-test-{Guid.NewGuid():N}.json");
        try
        {
            for (int i = 0; i < 25; i++)
                sampleState.RecentAlerts.Add(new McpAlertRecord { Kind = "HighTemperature", Value = 90 + i, Threshold = 90 });
            long oldGeneration = McpStateStore.GetStateGeneration(tmpPath);
            McpStateStore.Save(sampleState, tmpPath, sequence: 10, expectedGeneration: oldGeneration);
            var staleState = new McpStateSnapshot
            {
                Hardware = new McpHardwareStatus { CpuUsagePct = 1.0 },
            };
            McpStateStore.Save(staleState, tmpPath, sequence: 9);
            var reloaded = McpStateStore.Load(tmpPath);
            check("McpStateStore: 原子落盘往返成功、乱序旧序号被拦截且告警环形缓冲上限为 20 条",
                reloaded?.Hardware?.CpuUsagePct == 32.5
                && reloaded.RecentAlerts.Count == McpStateStore.MaxAlerts);

            McpStateStore.DeleteStateFile(tmpPath);
            check("McpStateStore: DeleteStateFile 彻底清理磁盘快照", !File.Exists(tmpPath));

            // 模拟关闭前已排队、删除后才获得写入锁的旧任务：旧代次绝不能重建快照。
            McpStateStore.Save(staleState, tmpPath, sequence: 11, expectedGeneration: oldGeneration);
            check("McpStateStore: 关闭后旧代次后台保存被拦截且不会重建状态文件", !File.Exists(tmpPath));
            long newGeneration = McpStateStore.GetStateGeneration(tmpPath);
            McpStateStore.Save(staleState, tmpPath, sequence: 11, expectedGeneration: newGeneration);
            check("McpStateStore: 重新启用后的新代次可以正常保存",
                File.Exists(tmpPath) && McpStateStore.Load(tmpPath)?.Hardware?.CpuUsagePct == 1.0);
            McpStateStore.DeleteStateFile(tmpPath);

            string unicodeBody = "{\"jsonrpc\":\"2.0\",\"id\":11,\"method\":\"tools/list\",\"params\":{\"note\":\"中文帧\"}}";
            int utf8Len = System.Text.Encoding.UTF8.GetByteCount(unicodeBody);
            string framedStream = $"Content-Length: {utf8Len}\r\n\r\n{unicodeBody}1234567890\n";
            using var sr = new StringReader(framedStream);
            bool ok1 = McpReadOnlyServer.TryReadNextMessage(sr, 1024, out string? msg1, out bool isCl1, out bool over1);
            bool ok2 = McpReadOnlyServer.TryReadNextMessage(sr, 5, out string? msg2, out bool isCl2, out bool over2);
            check("MCP: TryReadNextMessage 支持含中文 UTF-8 Content-Length 帧与超限单行拦截",
                ok1 && isCl1 && !over1 && msg1 == unicodeBody
                && ok2 && !isCl2 && over2);

            using var truncatedSr = new StringReader($"Content-Length: {utf8Len + 10}\r\n\r\n{unicodeBody}");
            bool okTruncated = McpReadOnlyServer.TryReadNextMessage(
                truncatedSr, 1024, out string? truncatedMsg, out bool isClTruncated, out bool overTruncated);
            check("MCP: EOF 早于 Content-Length 时拒绝截断帧而不是处理部分正文",
                !okTruncated && truncatedMsg is null && isClTruncated && !overTruncated);

            using var hugeSr = new StringReader("Content-Length: 2147483647\r\n\r\n{}");
            bool okHuge = McpReadOnlyServer.TryReadNextMessage(hugeSr, 1024, out _, out bool isClHuge, out bool overHuge);
            check("MCP: TryReadNextMessage 超大 Content-Length 立即返回超限中止而不挂起排空",
                !okHuge && isClHuge && overHuge);
        }
        finally
        {
            try { if (File.Exists(tmpPath)) File.Delete(tmpPath); } catch { }
        }
    }
}
