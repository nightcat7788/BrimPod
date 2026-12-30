using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace Island.Core.Monitoring;

/// <summary>
/// 极简只读本地 MCP 快照数据结构（严禁包含任何凭据、Cookie、Token、剪贴板、命令行、文件路径或窗口标题）。
/// 由主进程在 McpEnabled=true 时节流落盘到 %LOCALAPPDATA%\MyIsland\mcp-state.json，供 `--mcp` 只读读取。
/// </summary>
public sealed class McpStateSnapshot
{
    public McpHardwareStatus? Hardware { get; set; }
    public List<McpAiToolQuota> AiQuotas { get; set; } = new();
    public List<McpAlertRecord> RecentAlerts { get; set; } = new();
}

public sealed class McpHardwareStatus
{
    public DateTime TimestampUtc { get; set; }
    public double CpuUsagePct { get; set; }
    public double MemoryUsagePct { get; set; }
    public double MemoryUsedGB { get; set; }
    public double MemoryTotalGB { get; set; }
    public double GpuUsagePct { get; set; }
    public double? CpuTempC { get; set; }
    public double? GpuTempC { get; set; }
    public double? SsdTempC { get; set; }
    public double? BatteryPct { get; set; }
    public bool BatteryOnExternalPower { get; set; }
    public double DownloadBps { get; set; }
    public double UploadBps { get; set; }
    public double UptimeHours { get; set; }
}

public sealed class McpAiQuotaWindow
{
    public string Label { get; set; } = "";
    public double UsedPct { get; set; }
    public string ResetsAt { get; set; } = "";
}

public sealed class McpAiToolQuota
{
    public string ToolId { get; set; } = "";
    public string DisplayName { get; set; } = "";
    public long TodayTokens { get; set; }
    public double TodayCostUsd { get; set; }
    public long MonthTokens { get; set; }
    public double MonthCostUsd { get; set; }
    public List<McpAiQuotaWindow> Windows { get; set; } = new();
}

public sealed class McpAlertProcess
{
    public string Name { get; set; } = "";
    public double CpuPct { get; set; }
}

public sealed class McpAlertRecord
{
    public DateTime TimestampUtc { get; set; }
    public string Kind { get; set; } = "";
    public double Value { get; set; }
    public double Threshold { get; set; }
    public List<McpAlertProcess> TopProcesses { get; set; } = new();
}

/// <summary>
/// 只读 MCP 状态与最近告警环形缓冲（最多保留 20 条，原子写入，macOS/Linux 0600 权限）。
/// </summary>
public static class McpStateStore
{
    public const int MaxAlerts = 20;

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = false,
    };

    private static readonly object Gate = new();

    public static string DefaultFilePath()
    {
        string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrWhiteSpace(local)) local = Path.GetTempPath();
        return Path.Combine(local, "MyIsland", "mcp-state.json");
    }

    private static readonly Dictionary<string, long> LastSavedSequenceByPath = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Dictionary<string, long> StateGenerationByPath = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>取得当前启用代次。后台保存任务必须携带该代次，关闭/删除后旧代次一律失效。</summary>
    public static long GetStateGeneration(string? filePath = null)
    {
        string key = Path.GetFullPath(string.IsNullOrWhiteSpace(filePath) ? DefaultFilePath() : filePath);
        lock (Gate) return GetStateGenerationLocked(key);
    }

    private static long GetStateGenerationLocked(string key)
        => StateGenerationByPath.TryGetValue(key, out long generation) ? generation : 0;

    public static McpStateSnapshot? Load(string? filePath = null)
    {
        string path = string.IsNullOrWhiteSpace(filePath) ? DefaultFilePath() : filePath;
        for (int attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                if (!File.Exists(path)) return null;
                using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var sr = new StreamReader(fs, Encoding.UTF8);
                string json = sr.ReadToEnd();
                return JsonSerializer.Deserialize<McpStateSnapshot>(json, JsonOpts);
            }
            catch (IOException) when (attempt < 2)
            {
                System.Threading.Thread.Sleep(20);
            }
            catch
            {
                return null;
            }
        }
        return null;
    }

    public static void Save(
        McpStateSnapshot state,
        string? filePath = null,
        long sequence = 0,
        long? expectedGeneration = null)
    {
        string path = string.IsNullOrWhiteSpace(filePath) ? DefaultFilePath() : filePath;
        string key = Path.GetFullPath(path);
        lock (Gate)
        {
            // DeleteStateFile 会推进代次：已经排队但属于旧启用会话的任务不得重新创建文件。
            if (expectedGeneration is { } expected && GetStateGenerationLocked(key) != expected)
                return;

            if (sequence > 0)
            {
                if (LastSavedSequenceByPath.TryGetValue(key, out long prevSeq) && sequence < prevSeq)
                    return;
                LastSavedSequenceByPath[key] = sequence;
            }

            string tmp = $"{path}.tmp.{Environment.ProcessId}.{Guid.NewGuid():N}";
            try
            {
                if (state.RecentAlerts.Count > MaxAlerts)
                    state.RecentAlerts.RemoveRange(0, state.RecentAlerts.Count - MaxAlerts);

                string? dir = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                string json = JsonSerializer.Serialize(state, JsonOpts);
                File.WriteAllText(tmp, json, new UTF8Encoding(false));
                if (!OperatingSystem.IsWindows())
                {
                    try { File.SetUnixFileMode(tmp, UnixFileMode.UserRead | UnixFileMode.UserWrite); } catch { }
                }
                File.Move(tmp, path, overwrite: true);
            }
            catch { }
            finally
            {
                try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
            }
        }
    }

    public static void DeleteStateFile(string? filePath = null)
    {
        string path = string.IsNullOrWhiteSpace(filePath) ? DefaultFilePath() : filePath;
        string key = Path.GetFullPath(path);
        lock (Gate)
        {
            StateGenerationByPath[key] = GetStateGenerationLocked(key) + 1;
            LastSavedSequenceByPath.Remove(key);
            try { if (File.Exists(path)) File.Delete(path); } catch { }
        }
    }

    public static McpHardwareStatus FromMonitor(MonitorSnapshot s, double? cpuTempOverride = null, double? gpuTempOverride = null, double? ssdTempOverride = null) => new()
    {
        TimestampUtc = s.Timestamp.ToUniversalTime(),
        CpuUsagePct = Math.Round(s.CpuUsage, 1),
        MemoryUsagePct = Math.Round(s.MemoryUsagePercent, 1),
        MemoryUsedGB = Math.Round(s.MemoryUsedGB, 2),
        MemoryTotalGB = Math.Round(s.MemoryTotalGB, 2),
        GpuUsagePct = Math.Round(s.GpuUsage, 1),
        CpuTempC = RoundOpt(cpuTempOverride ?? s.CpuTemp),
        GpuTempC = RoundOpt(gpuTempOverride ?? s.GpuTemp),
        SsdTempC = RoundOpt(ssdTempOverride ?? s.SsdTemp),
        BatteryPct = RoundOpt(s.BatteryPercent),
        BatteryOnExternalPower = s.BatteryOnExternalPower,
        DownloadBps = Math.Round(s.DownloadSpeed, 0),
        UploadBps = Math.Round(s.UploadSpeed, 0),
        UptimeHours = Math.Round(s.UptimeHours, 2),
    };

    /// <summary>
    /// 将一轮按 UI 需求裁剪的采样合并进 MCP 快照。
    /// MonitorSnapshot 的旧数值字段在未请求/读取失败时通常是 0，不能把这些默认值
    /// 当成真实测量值覆盖上一份有效读数；有明确 Available 状态时才更新对应字段。
    /// 温度由 ThermalHoldFilter/平台采样器单独表达不可用，因此继续保留本轮 null 语义。
    /// </summary>
    public static McpHardwareStatus MergeHardware(
        McpHardwareStatus? previous,
        MonitorSnapshot s,
        double? cpuTempOverride = null,
        double? gpuTempOverride = null,
        double? ssdTempOverride = null)
    {
        var next = FromMonitor(s, cpuTempOverride, gpuTempOverride, ssdTempOverride);
        if (previous is null) return next;

        var status = s.Status;
        if (!status.Cpu.HasValue) next.CpuUsagePct = previous.CpuUsagePct;
        if (!status.Memory.HasValue)
        {
            next.MemoryUsagePct = previous.MemoryUsagePct;
            next.MemoryUsedGB = previous.MemoryUsedGB;
            next.MemoryTotalGB = previous.MemoryTotalGB;
        }
        if (!status.Gpu.HasValue) next.GpuUsagePct = previous.GpuUsagePct;
        if (!status.NetDown.HasValue) next.DownloadBps = previous.DownloadBps;
        if (!status.NetUp.HasValue) next.UploadBps = previous.UploadBps;
        if (!status.Battery.HasValue)
        {
            next.BatteryPct = previous.BatteryPct;
            next.BatteryOnExternalPower = previous.BatteryOnExternalPower;
        }
        return next;
    }

    public static List<McpAiToolQuota> FromAiQuotas(IReadOnlyList<QuotaColumnSnapshot>? snapshots)
    {
        var list = new List<McpAiToolQuota>();
        if (snapshots is null) return list;
        foreach (var snap in snapshots)
        {
            var item = new McpAiToolQuota
            {
                ToolId = snap.Config.QuotaSource != AiToolCatalog.None ? snap.Config.QuotaSource : snap.Config.StatsApp,
                DisplayName = snap.Config.EffectiveName,
                TodayTokens = snap.Usage?.TodayTotalTokens ?? 0,
                TodayCostUsd = Math.Round(snap.Usage?.TodayCostUsd ?? 0, 4),
                MonthTokens = snap.Usage?.MonthTokens ?? 0,
                MonthCostUsd = Math.Round(snap.Usage?.MonthCostUsd ?? 0, 4),
            };
            if (snap.Windows is not null)
            {
                foreach (var w in snap.Windows)
                {
                    double? used = w.ComputeUsedPercent(snap.Config.TargetAmount);
                    item.Windows.Add(new McpAiQuotaWindow
                    {
                        Label = string.IsNullOrWhiteSpace(w.Title) ? w.Key : w.Title,
                        UsedPct = used is { } u ? Math.Round(u, 1) : 0,
                        ResetsAt = w.ResetAt?.ToUniversalTime().ToString("O") ?? w.ResetText,
                    });
                }
            }
            list.Add(item);
        }
        return list;
    }

    public static McpAlertRecord FromAlert(AlertEvent ev, double threshold, TopProcess[]? topProcesses)
    {
        var rec = new McpAlertRecord
        {
            TimestampUtc = ev.At.ToUniversalTime(),
            Kind = ev.Kind.ToString(),
            Value = Math.Round(ev.Value, 1),
            Threshold = Math.Round(threshold, 1),
        };
        if (topProcesses is not null)
        {
            foreach (var p in topProcesses.Take(3))
            {
                if (!string.IsNullOrWhiteSpace(p.Name))
                    rec.TopProcesses.Add(new McpAlertProcess { Name = p.Name, CpuPct = Math.Round(p.CpuPercent, 1) });
            }
        }
        return rec;
    }

    private static double? RoundOpt(double? v)
        => v is { } x && double.IsFinite(x) ? Math.Round(x, 1) : null;
}

/// <summary>
/// 零依赖本地只读 MCP（Model Context Protocol）JSON-RPC 2.0 Stdio 服务端。
/// 仅在用户于设置中显式开启 McpEnabled 时响应工具调用，仅暴露 3 个脱敏只读工具。
/// </summary>
public static class McpReadOnlyServer
{
    public const string ProtocolVersion = "2024-11-05";

    private static readonly JsonSerializerOptions OutJson = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = false,
    };

    private const int MaxStdioRequestChars = 1024 * 1024;

    public static int RunStdioLoop(Func<bool> isEnabled, Func<McpStateSnapshot?> loadState)
    {
        try
        {
            Console.InputEncoding = new UTF8Encoding(false);
            Console.OutputEncoding = new UTF8Encoding(false);
        }
        catch { }

        while (true)
        {
            bool ok = TryReadNextMessage(Console.In, MaxStdioRequestChars, out string? msg, out bool useContentLength, out bool tooLarge);
            if (tooLarge)
            {
                WriteStdioResponse(ErrorJson(null, -32600, "Request payload exceeds 1 MiB limit"), useContentLength);
                if (!ok) break;   // Content-Length 超限已放弃排空，直接退出避免帧错位或阻塞
                continue;
            }
            if (!ok) break;
            if (string.IsNullOrWhiteSpace(msg)) continue;
            string? response = HandleRequestLine(msg, isEnabled, loadState);
            if (response is not null)
                WriteStdioResponse(response, useContentLength);
        }
        return 0;
    }

    private static void WriteStdioResponse(string json, bool useContentLength)
    {
        if (useContentLength)
        {
            int byteLen = Encoding.UTF8.GetByteCount(json);
            Console.Out.Write($"Content-Length: {byteLen}\r\n\r\n{json}");
        }
        else
        {
            Console.Out.WriteLine(json);
        }
        Console.Out.Flush();
    }

    /// <summary>兼容标准换行分隔 JSON-RPC 与 LSP Content-Length 帧格式，且严格限制单帧上限防无换行输入撑爆内存。</summary>
    public static bool TryReadNextMessage(TextReader reader, int maxChars, out string? message, out bool isContentLengthFramed, out bool tooLarge)
    {
        message = null;
        isContentLengthFramed = false;
        tooLarge = false;

        var sb = new StringBuilder();
        while (true)
        {
            int ch = reader.Read();
            if (ch < 0)
            {
                if (sb.Length == 0) return false;
                message = sb.ToString();
                return true;
            }
            if (ch == '\n')
            {
                string line = sb.ToString().TrimEnd('\r');
                sb.Clear();
                if (string.IsNullOrWhiteSpace(line)) continue;

                if (line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
                {
                    isContentLengthFramed = true;
                    string numPart = line["Content-Length:".Length..].Trim();
                    if (!int.TryParse(numPart, out int contentLen) || contentLen < 0)
                        return false;

                    // 跳过剩余头部直至空行
                    while (true)
                    {
                        string? hdr = ReadBoundedLine(reader, 4096, out _);
                        if (hdr is null) return false;
                        if (hdr.Length == 0) break;
                    }

                    if (contentLen > maxChars)
                    {
                        // 不按不可信长度排空，避免攻击者发送 2 GiB Content-Length 挂死 stdio 循环或吞掉后续帧
                        tooLarge = true;
                        return false;
                    }

                    var bodySb = new StringBuilder(Math.Min(contentLen, 4096));
                    int utf8Bytes = 0;
                    bool malformed = false;
                    while (utf8Bytes < contentLen)
                    {
                        int bch = reader.Read();
                        if (bch < 0) { malformed = true; break; }
                        char c = (char)bch;
                        if (char.IsHighSurrogate(c))
                        {
                            int low = reader.Read();
                            if (low < 0 || !char.IsLowSurrogate((char)low) || utf8Bytes + 4 > contentLen)
                            {
                                malformed = true;
                                break;
                            }
                            bodySb.Append(c).Append((char)low);
                            utf8Bytes += 4;
                            continue;
                        }
                        if (char.IsLowSurrogate(c)) { malformed = true; break; }

                        int charBytes = c <= 0x7F ? 1 : (c <= 0x7FF ? 2 : 3);
                        if (utf8Bytes + charBytes > contentLen) { malformed = true; break; }
                        bodySb.Append(c);
                        utf8Bytes += charBytes;
                    }
                    // EOF、代理项错误或声明长度不足都不能把部分正文交给 JSON-RPC 层。
                    if (malformed || utf8Bytes != contentLen) return false;
                    message = bodySb.ToString();
                    return bodySb.Length > 0;
                }

                message = line;
                return true;
            }

            if (sb.Length < maxChars)
                sb.Append((char)ch);
            else
                tooLarge = true;

            if (tooLarge)
            {
                while ((ch = reader.Read()) >= 0 && ch != '\n') { }
                return true;
            }
        }
    }

    private static string? ReadBoundedLine(TextReader reader, int maxChars, out bool overflow)
    {
        overflow = false;
        var sb = new StringBuilder();
        int ch;
        while ((ch = reader.Read()) >= 0)
        {
            if (ch == '\n') return sb.ToString().TrimEnd('\r');
            if (sb.Length < maxChars) sb.Append((char)ch);
            else overflow = true;
        }
        return sb.Length > 0 ? sb.ToString().TrimEnd('\r') : null;
    }

    public static string? HandleRequestLine(string line, Func<bool> isEnabled, Func<McpStateSnapshot?> loadState)
    {
        JsonNode? root;
        try
        {
            root = JsonNode.Parse(line);
        }
        catch
        {
            return ErrorJson(null, -32700, "Parse error");
        }

        if (root is not JsonObject obj)
            return ErrorJson(null, -32600, "Invalid Request");

        JsonNode? id = obj["id"]?.DeepClone();
        try
        {
            // GetValue<string>() 对数字/对象会抛异常；先验类型，避免一个坏请求杀掉 stdio 服务。
            JsonNode? methodNode = obj["method"];
            if (methodNode is null || methodNode.GetValueKind() != JsonValueKind.String)
                return id is null ? null : ErrorJson(id, -32600, "Invalid method");
            string? method = methodNode.GetValue<string>();
            if (string.IsNullOrEmpty(method))
                return id is null ? null : ErrorJson(id, -32600, "Missing method");

            // JSON-RPC notifications (no id) must not receive a response
            if (method.StartsWith("notifications/", StringComparison.Ordinal) || id is null)
                return null;

            return method switch
            {
                "initialize" => OkJson(id, new JsonObject
                {
                    ["protocolVersion"] = ProtocolVersion,
                    ["capabilities"] = new JsonObject { ["tools"] = new JsonObject() },
                    ["serverInfo"] = new JsonObject
                    {
                        ["name"] = "brimpod",
                        ["version"] = AiQuotaEngine.CoreVersionString,
                    },
                }),
                "ping" => OkJson(id, new JsonObject()),
                "tools/list" => OkJson(id, BuildToolsList()),
                "tools/call" => HandleToolCall(id, obj["params"] as JsonObject, isEnabled, loadState),
                _ => ErrorJson(id, -32601, $"Method not found: {method}"),
            };
        }
        catch (Exception)
        {
            // 单条请求的类型/序列化/状态读取异常不能终止整个 MCP 会话；
            // notification 没有 id，仍严格遵守不回应的协议约定。
            return id is null ? null : ErrorJson(id, -32603, "Internal error");
        }
    }

    private static JsonObject BuildToolsList()
    {
        static JsonObject Tool(string name, string desc) => new()
        {
            ["name"] = name,
            ["description"] = desc,
            ["inputSchema"] = new JsonObject
            {
                ["type"] = "object",
                ["properties"] = new JsonObject(),
                ["additionalProperties"] = false,
            },
            ["annotations"] = new JsonObject
            {
                ["readOnlyHint"] = true,
                ["destructiveHint"] = false,
                ["idempotentHint"] = true,
                ["openWorldHint"] = false,
            },
        };

        return new JsonObject
        {
            ["tools"] = new JsonArray
            {
                Tool("get_hardware_status", "Read latest BrimPod hardware snapshot (CPU, RAM, GPU, temperatures, battery, network speed, uptime). Read-only."),
                Tool("get_ai_quota_summary", "Read latest BrimPod AI developer quota usage and local token/cost totals (sanitized metadata only, no keys or prompts). Read-only."),
                Tool("get_recent_alerts", "Read recent BrimPod high-temperature and low-battery alerts with top process names. Read-only."),
            },
        };
    }

    private static string HandleToolCall(JsonNode id, JsonObject? @params, Func<bool> isEnabled, Func<McpStateSnapshot?> loadState)
    {
        if (!isEnabled())
            return ErrorJson(id, -32001, "MCP read-only access is disabled in BrimPod Settings.");

        JsonNode? nameNode = @params?["name"];
        if (nameNode is null || nameNode.GetValueKind() != JsonValueKind.String)
            return ErrorJson(id, -32602, "Invalid tool name");
        string toolName = nameNode.GetValue<string>();
        var state = loadState() ?? new McpStateSnapshot();

        object? payload = toolName switch
        {
            "get_hardware_status" => state.Hardware is not null
                ? state.Hardware
                : new { status = "unavailable", hint = "Ensure BrimPod is running with MCP enabled." },
            "get_ai_quota_summary" => new { tools = state.AiQuotas },
            "get_recent_alerts" => new { alerts = state.RecentAlerts },
            _ => null,
        };

        if (payload is null)
            return ErrorJson(id, -32602, $"Unknown tool: {toolName}");

        string text = JsonSerializer.Serialize(payload, OutJson);
        return OkJson(id, new JsonObject
        {
            ["content"] = new JsonArray
            {
                new JsonObject
                {
                    ["type"] = "text",
                    ["text"] = text,
                },
            },
        });
    }

    private static string OkJson(JsonNode id, JsonNode result)
    {
        var resp = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = id,
            ["result"] = result,
        };
        return resp.ToJsonString();
    }

    private static string ErrorJson(JsonNode? id, int code, string message)
    {
        var resp = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = id,
            ["error"] = new JsonObject
            {
                ["code"] = code,
                ["message"] = message,
            },
        };
        return resp.ToJsonString();
    }

    /// <summary>生成可直接粘贴进 Claude Desktop / Cursor / Antigravity MCP 配置的 JSON。</summary>
    public static string BuildClientConfigJson(string exePath)
    {
        var obj = new JsonObject
        {
            ["mcpServers"] = new JsonObject
            {
                ["brimpod"] = new JsonObject
                {
                    ["command"] = exePath,
                    ["args"] = new JsonArray("--mcp"),
                },
            },
        };
        return obj.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
    }

    /// <summary>生成发给 AI 编程助手的一句话自动配置指令。</summary>
    public static string BuildAiSetupPrompt(string exePath, AppLanguage lang) => lang switch
    {
        AppLanguage.En => $"Please add a read-only local MCP server named \"brimpod\" to my MCP configuration with command \"{exePath}\" and args [\"--mcp\"].",
        AppLanguage.Ja => $"MCP 設定に読み取り専用ローカル MCP サーバー \"brimpod\" を追加してください。command は \"{exePath}\"、args は [\"--mcp\"] です。",
        AppLanguage.ZhTw => $"請在我的 MCP 設定中新增名為 \"brimpod\" 的唯讀本機 MCP 伺服器，command 為 \"{exePath}\"，args 為 [\"--mcp\"]。",
        _ => $"请在我的 MCP 配置中添加名为 \"brimpod\" 的只读本地 MCP 服务器，command 为 \"{exePath}\"，args 为 [\"--mcp\"]。",
    };
}
