using System;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Island.Core.Monitoring;

public sealed record ReleaseCheckResult(
    bool Success,
    bool HasUpdate,
    string CurrentVersion,
    string LatestVersion,
    string ReleaseUrl,
    string Message);

/// <summary>
/// 按需版本更新检查器（仅在用户手动点击「检查更新」时发起一次 HTTPS 请求，零后台静默联网）。
/// 主查询 nightcat7788/BrimPod，仓库改名过渡期内 404 时平滑回退查询 nightcat7788/MyIsland；
/// 严格校验跳转链接归属官方 GitHub 仓库域名，防止异常响应诱导打开外部任意协议。
/// </summary>
public static class UpdateChecker
{
    public const string LatestApiUrl = "https://api.github.com/repos/nightcat7788/BrimPod/releases/latest";
    public const string LegacyLatestApiUrl = "https://api.github.com/repos/nightcat7788/MyIsland/releases/latest";
    public const string ReleasesPageUrl = "https://github.com/nightcat7788/BrimPod/releases";
    private const string AllowedUrlPrefix = "https://github.com/nightcat7788/BrimPod/";
    private const string LegacyAllowedUrlPrefix = "https://github.com/nightcat7788/MyIsland/";

    private static readonly Lazy<HttpClient> SharedHttp = new(() =>
    {
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            PooledConnectionLifetime = TimeSpan.FromMinutes(10),
        };
        var client = new HttpClient(handler, disposeHandler: true)
        {
            Timeout = TimeSpan.FromSeconds(8),
            MaxResponseContentBufferSize = 1024 * 1024,
        };
        client.DefaultRequestHeaders.UserAgent.ParseAdd($"BrimPod-UpdateCheck/{AiQuotaEngine.CoreVersionString}");
        client.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
        return client;
    });

    public static async Task<ReleaseCheckResult> CheckLatestAsync(
        string currentVersion,
        HttpClient? httpClient = null,
        CancellationToken ct = default)
    {
        string cur = NormalizeVersionString(currentVersion);
        try
        {
            var client = httpClient ?? SharedHttp.Value;
            using var resp = await client.GetAsync(LatestApiUrl, ct).ConfigureAwait(false);
            if (resp.StatusCode == HttpStatusCode.NotFound && httpClient is null)
            {
                using var legacyResp = await client.GetAsync(LegacyLatestApiUrl, ct).ConfigureAwait(false);
                if (legacyResp.IsSuccessStatusCode)
                {
                    string legacyJson = await legacyResp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                    return ParseGitHubReleaseJson(legacyJson, cur);
                }
            }
            if ((int)resp.StatusCode == 403 || (int)resp.StatusCode == 429)
            {
                return new ReleaseCheckResult(
                    false, false, cur, "", ReleasesPageUrl,
                    I18n.T("GitHub 接口访问受限（稍后重试或直接打开 Releases 页面查看）"));
            }
            if (!resp.IsSuccessStatusCode)
            {
                return new ReleaseCheckResult(
                    false, false, cur, "", ReleasesPageUrl,
                    I18n.T($"检查更新失败（HTTP {(int)resp.StatusCode}）"));
            }
            string json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            return ParseGitHubReleaseJson(json, cur);
        }
        catch (TaskCanceledException)
        {
            return new ReleaseCheckResult(false, false, cur, "", ReleasesPageUrl, I18n.T("检查更新超时，请检查网络连接"));
        }
        catch (Exception ex)
        {
            return new ReleaseCheckResult(false, false, cur, "", ReleasesPageUrl, I18n.T($"网络请求失败：{ex.Message}"));
        }
    }

    public static ReleaseCheckResult ParseGitHubReleaseJson(string json, string currentVersion)
    {
        string cur = NormalizeVersionString(currentVersion);
        if (string.IsNullOrWhiteSpace(json))
            return new ReleaseCheckResult(false, false, cur, "", ReleasesPageUrl, I18n.T("返回内容为空"));

        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return new ReleaseCheckResult(false, false, cur, "", ReleasesPageUrl, I18n.T("响应格式无效"));

            string rawTag = root.TryGetProperty("tag_name", out var tProp) && tProp.ValueKind == JsonValueKind.String
                ? tProp.GetString() ?? ""
                : "";
            if (!HasValidNumericVersion(rawTag))
                return new ReleaseCheckResult(false, false, cur, "", ReleasesPageUrl, I18n.T("未读取到有效版本号"));
            string latest = NormalizeVersionString(rawTag);

            string rawUrl = root.TryGetProperty("html_url", out var uProp) && uProp.ValueKind == JsonValueKind.String
                ? uProp.GetString() ?? ""
                : "";
            string safeUrl = IsSafeOfficialReleaseUrl(rawUrl) ? rawUrl : ReleasesPageUrl;

            int cmp = CompareSemVer(currentVersion, rawTag);
            if (cmp < 0)
            {
                return new ReleaseCheckResult(
                    true, true, cur, latest, safeUrl,
                    I18n.T($"发现新版本 v{latest}（当前 v{cur}）"));
            }
            return new ReleaseCheckResult(
                true, false, cur, latest, safeUrl,
                I18n.T($"当前已是最新版本（v{cur}）"));
        }
        catch (JsonException)
        {
            return new ReleaseCheckResult(false, false, cur, "", ReleasesPageUrl, I18n.T("解析版本信息失败"));
        }
    }

    public static bool IsSafeOfficialReleaseUrl(string? url)
        => !string.IsNullOrWhiteSpace(url)
           && (url.StartsWith(AllowedUrlPrefix, StringComparison.OrdinalIgnoreCase)
               || url.StartsWith(LegacyAllowedUrlPrefix, StringComparison.OrdinalIgnoreCase))
           && Uri.TryCreate(url, UriKind.Absolute, out var u)
           && u.Scheme == Uri.UriSchemeHttps;

    public static string NormalizeVersionString(string? ver)
    {
        if (string.IsNullOrWhiteSpace(ver)) return "0.0.0";
        string s = ver.Trim();
        if (s.StartsWith("v", StringComparison.OrdinalIgnoreCase))
            s = s[1..].Trim();
        int plus = s.IndexOf('+');
        if (plus > 0) s = s[..plus];
        int dash = s.IndexOf('-');
        if (dash > 0) s = s[..dash];
        return s.Trim();
    }

    /// <summary>比较两个语义化版本：current &lt; latest 返回 -1，相等返回 0，current &gt; latest 返回 1（同主次修订号下预发布版小于正式版）。</summary>
    public static int CompareSemVer(string? current, string? latest)
    {
        var a = ParseParts(NormalizeVersionString(current));
        var b = ParseParts(NormalizeVersionString(latest));
        for (int i = 0; i < 4; i++)
        {
            if (a[i] < b[i]) return -1;
            if (a[i] > b[i]) return 1;
        }
        bool aPre = HasPreReleaseSuffix(current);
        bool bPre = HasPreReleaseSuffix(latest);
        if (aPre != bPre) return aPre ? -1 : 1;
        return 0;
    }

    private static bool HasValidNumericVersion(string? ver)
    {
        if (string.IsNullOrWhiteSpace(ver)) return false;
        string norm = NormalizeVersionString(ver);
        if (string.IsNullOrWhiteSpace(norm)) return false;
        foreach (string seg in norm.Split('.'))
        {
            if (int.TryParse(seg, out _)) return true;
        }
        return false;
    }

    private static bool HasPreReleaseSuffix(string? ver)
    {
        if (string.IsNullOrWhiteSpace(ver)) return false;
        string s = ver.Trim();
        int plus = s.IndexOf('+');
        if (plus > 0) s = s[..plus];
        int dash = s.IndexOf('-');
        return dash > 0 && dash < s.Length - 1;
    }

    private static int[] ParseParts(string s)
    {
        var res = new int[4];
        var segs = s.Split('.', StringSplitOptions.RemoveEmptyEntries);
        for (int i = 0; i < Math.Min(4, segs.Length); i++)
        {
            if (int.TryParse(segs[i], out int n) && n >= 0)
                res[i] = n;
        }
        return res;
    }
}
