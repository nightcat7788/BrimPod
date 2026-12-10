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
        TestMcpReadOnlyServer(check);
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

        string cfgJson = McpReadOnlyServer.BuildClientConfigJson(@"C:\Program Files\BrimPod\Island.App.exe");
        var cfgNode = JsonNode.Parse(cfgJson);
        check("MCP: BuildClientConfigJson 生成合法 JSON 且参数为 --mcp",
            cfgNode?["mcpServers"]?["brimpod"]?["args"]?[0]?.GetValue<string>() == "--mcp");

        string tmpPath = Path.Combine(Path.GetTempPath(), $"brimpod-mcp-test-{Guid.NewGuid():N}.json");
        try
        {
            for (int i = 0; i < 25; i++)
                sampleState.RecentAlerts.Add(new McpAlertRecord { Kind = "HighTemperature", Value = 90 + i, Threshold = 90 });
            McpStateStore.Save(sampleState, tmpPath);
            var reloaded = McpStateStore.Load(tmpPath);
            check("McpStateStore: 原子落盘往返成功且告警环形缓冲上限为 20 条",
                reloaded?.Hardware?.CpuUsagePct == 32.5
                && reloaded.RecentAlerts.Count == McpStateStore.MaxAlerts);
        }
        finally
        {
            try { if (File.Exists(tmpPath)) File.Delete(tmpPath); } catch { }
        }
    }
}
