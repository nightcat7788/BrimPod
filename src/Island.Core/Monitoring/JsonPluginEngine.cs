using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;

namespace Island.Core.Monitoring;

public enum PluginBlockKind
{
    Text,
    Metric,
    Progress,
    Divider,
}

public sealed record ResolvedPluginBlock(
    PluginBlockKind Kind,
    string Text,
    string Label,
    double Value);

public sealed record ResolvedPluginCard(
    string Id,
    string Name,
    string Version,
    string? Error,
    IReadOnlyList<ResolvedPluginBlock> IslandBlocks,
    IReadOnlyList<ResolvedPluginBlock> ExpandedBlocks);

/// <summary>
/// 安全只读 JSON 积木插件引擎（借鉴 DotIsle PLUGIN-DEVELOPMENT v1 契约）：
/// - 宿主绝不加载插件目录中的任何 DLL 或执行任何脚本；
/// - 仅解析 <c>plugins/&lt;id&gt;/manifest.json</c> 与实时 <c>state.json</c>（严格限制文件大小、ID 字符集、路径格式与积木总数）；
/// - 支持 <c>text</c> / <c>metric</c> / <c>progress</c> / <c>divider</c> 4 种积木，同时投射到收起胶囊与展开面板。
/// </summary>
public static class JsonPluginEngine
{
    public const int SupportedApiVersion = 1;
    public const int MaxPlugins = 32;
    public const int MaxBlocksPerView = 8;
    public const int MaxManifestBytes = 64 * 1024;
    public const int MaxStateBytes = 128 * 1024;

    public static string DefaultPluginsDirectory() => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "MyIsland", "plugins");

    public static IReadOnlyList<ResolvedPluginCard> LoadAll(string? pluginsRoot = null)
    {
        string root = pluginsRoot ?? DefaultPluginsDirectory();
        if (!Directory.Exists(root)) return Array.Empty<ResolvedPluginCard>();

        var result = new List<ResolvedPluginCard>();
        try
        {
            string[] dirs = Directory.GetDirectories(root);
            Array.Sort(dirs, StringComparer.OrdinalIgnoreCase);
            foreach (string dir in dirs)
            {
                if (result.Count >= MaxPlugins) break;
                string manifestPath = Path.Combine(dir, "manifest.json");
                if (!File.Exists(manifestPath)) continue;
                var card = LoadOne(dir);
                if (card is not null) result.Add(card);
            }
        }
        catch { }
        return result;
    }

    public static ResolvedPluginCard? LoadOne(string pluginFolder)
    {
        string manifestPath = Path.Combine(pluginFolder, "manifest.json");
        string statePath = Path.Combine(pluginFolder, "state.json");
        string fallbackId = Path.GetFileName(pluginFolder.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));

        try
        {
            var mInfo = new FileInfo(manifestPath);
            if (!mInfo.Exists || mInfo.Length > MaxManifestBytes)
                return ErrorCard(fallbackId, fallbackId, "manifest.json 缺失或超过 64 KiB 限制");

            using var mDoc = JsonDocument.Parse(File.ReadAllText(manifestPath, Encoding.UTF8));
            var root = mDoc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return ErrorCard(fallbackId, fallbackId, "manifest.json 根节点必须为对象");

            int apiVer = root.TryGetProperty("apiVersion", out var av) && av.ValueKind == JsonValueKind.Number
                ? av.GetInt32() : 0;
            if (apiVer != SupportedApiVersion)
                return ErrorCard(fallbackId, fallbackId, $"不支持的 apiVersion={apiVer}");

            string id = root.TryGetProperty("id", out var idEl) ? (idEl.GetString() ?? "").Trim() : "";
            if (!IsValidPluginId(id))
                return ErrorCard(fallbackId, fallbackId, "插件 id 非法（仅允许小写字母/数字/点/连字符）");

            string name = ClampText(root.TryGetProperty("name", out var nEl) ? nEl.GetString() : id, 40);
            if (name.Length == 0) name = id;
            string version = ClampText(root.TryGetProperty("version", out var vEl) ? vEl.GetString() : "1.0.0", 32);

            JsonDocument? sDoc = null;
            string? stateErr = null;
            if (File.Exists(statePath))
            {
                try
                {
                    var sInfo = new FileInfo(statePath);
                    if (sInfo.Length > MaxStateBytes)
                        stateErr = "state.json 超过 128 KiB 限制";
                    else
                    {
                        sDoc = JsonDocument.Parse(File.ReadAllText(statePath, Encoding.UTF8));
                        if (sDoc.RootElement.ValueKind != JsonValueKind.Object)
                        {
                            sDoc.Dispose();
                            sDoc = null;
                            stateErr = "state.json 必须为 JSON 对象";
                        }
                    }
                }
                catch { stateErr = "state.json 解析失败"; }
            }

            using (sDoc)
            {
                var stateRoot = sDoc?.RootElement;
                IReadOnlyList<ResolvedPluginBlock> island = Array.Empty<ResolvedPluginBlock>();
                IReadOnlyList<ResolvedPluginBlock> expanded = Array.Empty<ResolvedPluginBlock>();

                if (root.TryGetProperty("views", out var views) && views.ValueKind == JsonValueKind.Object)
                {
                    if (views.TryGetProperty("island", out var iv))
                        island = ResolveView(iv, stateRoot);
                    if (views.TryGetProperty("overview", out var ov))
                        expanded = ResolveView(ov, stateRoot);
                    else if (views.TryGetProperty("desktop", out var dv))
                        expanded = ResolveView(dv, stateRoot);
                }

                return new ResolvedPluginCard(id, name, version, stateErr, island, expanded);
            }
        }
        catch (Exception ex)
        {
            return ErrorCard(fallbackId, fallbackId, $"插件读取异常: {ex.Message}");
        }
    }

    private static IReadOnlyList<ResolvedPluginBlock> ResolveView(JsonElement arr, JsonElement? state)
    {
        if (arr.ValueKind != JsonValueKind.Array) return Array.Empty<ResolvedPluginBlock>();
        var list = new List<ResolvedPluginBlock>(Math.Min(MaxBlocksPerView, arr.GetArrayLength()));
        foreach (var item in arr.EnumerateArray())
        {
            if (list.Count >= MaxBlocksPerView) break;
            if (item.ValueKind != JsonValueKind.Object) continue;
            string kindRaw = item.TryGetProperty("kind", out var kEl) ? (kEl.GetString() ?? "").Trim() : "";
            PluginBlockKind? kind = kindRaw switch
            {
                "text" => PluginBlockKind.Text,
                "metric" => PluginBlockKind.Metric,
                "progress" => PluginBlockKind.Progress,
                "divider" => PluginBlockKind.Divider,
                _ => null,
            };
            if (kind is null) continue;

            string label = ClampText(item.TryGetProperty("label", out var lEl) ? lEl.GetString() : "", 40);
            string bind = item.TryGetProperty("bind", out var bEl) ? (bEl.GetString() ?? "").Trim() : "";
            JsonElement? bound = !string.IsNullOrEmpty(bind) && state is { } st ? ResolvePath(st, bind) : null;

            if (kind == PluginBlockKind.Divider)
            {
                list.Add(new ResolvedPluginBlock(PluginBlockKind.Divider, "", "", 0));
                continue;
            }

            if (kind == PluginBlockKind.Progress)
            {
                double val = ResolveNumericValue(item, bound, state);
                list.Add(new ResolvedPluginBlock(PluginBlockKind.Progress, "", label, val));
                continue;
            }

            string text;
            if (bound is { } bt)
                text = FormatBoundValue(bt);
            else
            {
                string rawText = item.TryGetProperty("text", out var tEl) ? (tEl.GetString() ?? "") : "—";
                text = ClampText(InterpolateTemplate(rawText, state), 160);
            }

            if (string.IsNullOrEmpty(text)) text = "—";
            double metricVal = kind == PluginBlockKind.Metric ? ResolveNumericValue(item, null, state) : 0;
            list.Add(new ResolvedPluginBlock(kind.Value, text, label, metricVal));
        }
        return list;
    }

    private static double ResolveNumericValue(JsonElement item, JsonElement? bound, JsonElement? state)
    {
        if (bound is { } b && TryAsDouble(b, out double bd))
            return double.IsFinite(bd) ? Math.Clamp(bd, 0.0, 1.0) : 0.0;
        if (item.TryGetProperty("value", out var vEl))
        {
            if (TryAsDouble(vEl, out double vd))
                return double.IsFinite(vd) ? Math.Clamp(vd, 0.0, 1.0) : 0.0;
            if (vEl.ValueKind == JsonValueKind.String && state is { } st)
            {
                string s = (vEl.GetString() ?? "").Trim();
                if (s.Length >= 3 && s[0] == '{' && s[^1] == '}')
                {
                    var resolved = ResolvePath(st, s[1..^1].Trim());
                    if (resolved is { } rv && TryAsDouble(rv, out double rvd))
                        return double.IsFinite(rvd) ? Math.Clamp(rvd, 0.0, 1.0) : 0.0;
                }
            }
        }
        return 0.0;
    }

    private static string InterpolateTemplate(string template, JsonElement? state)
    {
        if (string.IsNullOrEmpty(template) || state is not { } st || !template.Contains('{'))
            return template;
        var sb = new StringBuilder(template.Length);
        int i = 0;
        while (i < template.Length)
        {
            int open = template.IndexOf('{', i);
            if (open < 0)
            {
                sb.Append(template, i, template.Length - i);
                break;
            }
            sb.Append(template, i, open - i);
            int close = template.IndexOf('}', open + 1);
            if (close < 0)
            {
                sb.Append(template, open, template.Length - open);
                break;
            }
            string path = template.Substring(open + 1, close - open - 1).Trim();
            var resolved = ResolvePath(st, path);
            if (resolved is { } el)
                sb.Append(FormatBoundValue(el));
            else
                sb.Append(template, open, close - open + 1);
            i = close + 1;
        }
        return sb.ToString();
    }

    public static bool IsValidPluginId(string id)
    {
        if (string.IsNullOrEmpty(id) || id.Length > 64) return false;
        if (id[0] == '.' || id[^1] == '.' || id.Contains("..", StringComparison.Ordinal)) return false;
        foreach (char c in id)
        {
            bool ok = c is (>= 'a' and <= 'z') or (>= '0' and <= '9') or '.' or '-';
            if (!ok) return false;
        }
        return true;
    }

    public static JsonElement? ResolvePath(JsonElement root, string path)
    {
        if (string.IsNullOrEmpty(path) || path.Length > 128) return null;
        foreach (char c in path)
        {
            bool ok = c is (>= 'a' and <= 'z') or (>= 'A' and <= 'Z') or (>= '0' and <= '9') or '_' or '.';
            if (!ok) return null;
        }
        var cur = root;
        foreach (string seg in path.Split('.'))
        {
            if (seg.Length == 0 || cur.ValueKind != JsonValueKind.Object) return null;
            if (!cur.TryGetProperty(seg, out var next)) return null;
            cur = next;
        }
        return cur;
    }

    private static bool TryAsDouble(JsonElement el, out double v)
    {
        if (el.ValueKind == JsonValueKind.Number && el.TryGetDouble(out v) && double.IsFinite(v))
            return true;
        if (el.ValueKind == JsonValueKind.String && double.TryParse(el.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out v) && double.IsFinite(v))
            return true;
        v = 0;
        return false;
    }

    private static string FormatBoundValue(JsonElement el) => el.ValueKind switch
    {
        JsonValueKind.String => ClampText(el.GetString(), 160),
        JsonValueKind.Number => ClampText(el.GetRawText(), 40),
        JsonValueKind.True => "是",
        JsonValueKind.False => "否",
        _ => "—",
    };

    private static string ClampText(string? raw, int maxLen)
    {
        if (string.IsNullOrEmpty(raw)) return "";
        var sb = new StringBuilder(Math.Min(raw.Length, maxLen));
        foreach (char c in raw)
        {
            if (c < ' ') continue;
            sb.Append(c);
            if (sb.Length >= maxLen) break;
        }
        return sb.ToString().Trim();
    }

    private static ResolvedPluginCard ErrorCard(string id, string name, string err)
        => new(id, name, "", err, Array.Empty<ResolvedPluginBlock>(), Array.Empty<ResolvedPluginBlock>());
}
