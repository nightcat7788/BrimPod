using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Island.Core.Monitoring;

public sealed record UpdateAsset(string Name, string DownloadUrl, long SizeBytes, string? Sha256 = null, bool IsInstaller = false);

public sealed record UpdateDownloadProgress(long BytesRead, long TotalBytes, double BytesPerSecond)
{
    public double Ratio => TotalBytes > 0 ? Math.Clamp((double)BytesRead / TotalBytes, 0, 1) : 0;
}

public sealed record ReleaseCheckResult(
    bool Success,
    bool HasUpdate,
    string CurrentVersion,
    string LatestVersion,
    string ReleaseUrl,
    string Message,
    UpdateAsset? PreferredAsset = null);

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
                var asset = SelectPreferredAsset(root);
                return new ReleaseCheckResult(
                    true, true, cur, latest, safeUrl,
                    I18n.T($"发现新版本 v{latest}（当前 v{cur}）"),
                    asset);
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

    public static bool IsSafeAssetDownloadUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(url, UriKind.Absolute, out var u) || u.Scheme != Uri.UriSchemeHttps)
            return false;
        return url.StartsWith(AllowedUrlPrefix + "releases/download/", StringComparison.OrdinalIgnoreCase)
               || url.StartsWith(LegacyAllowedUrlPrefix + "releases/download/", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>从 Release JSON 的 assets 数组挑选最适合当前运行环境的更新包（安装版 Setup.exe 优先，否则便携 zip）。</summary>
    public static UpdateAsset? SelectPreferredAsset(JsonElement root, bool preferPortable = false)
    {
        if (!root.TryGetProperty("assets", out var assets) || assets.ValueKind != JsonValueKind.Array)
            return null;

        string body = root.TryGetProperty("body", out var bp) && bp.ValueKind == JsonValueKind.String
            ? bp.GetString() ?? ""
            : "";

        UpdateAsset? setup = null, portable = null;
        foreach (var a in assets.EnumerateArray())
        {
            if (a.ValueKind != JsonValueKind.Object) continue;
            string name = a.TryGetProperty("name", out var np) && np.ValueKind == JsonValueKind.String ? np.GetString() ?? "" : "";
            string dl = a.TryGetProperty("browser_download_url", out var dp) && dp.ValueKind == JsonValueKind.String ? dp.GetString() ?? "" : "";
            long size = a.TryGetProperty("size", out var sp) && sp.TryGetInt64(out long sv) ? sv : 0;
            if (!IsSafeAssetDownloadUrl(dl)) continue;

            string? sha = ExtractSha256FromReleaseBody(body, name);
            if (a.TryGetProperty("digest", out var dig) && dig.ValueKind == JsonValueKind.String)
            {
                string rawDig = dig.GetString() ?? "";
                if (rawDig.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase) && rawDig.Length == 71)
                    sha = rawDig[7..].ToLowerInvariant();
            }

            if (name.StartsWith("BrimPod-Setup-", StringComparison.OrdinalIgnoreCase) && name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                setup = new UpdateAsset(name, dl, size, sha, IsInstaller: true);
            else if (name.StartsWith("BrimPod-", StringComparison.OrdinalIgnoreCase) && name.EndsWith("-portable.zip", StringComparison.OrdinalIgnoreCase))
                portable = new UpdateAsset(name, dl, size, sha, IsInstaller: false);
        }
        return preferPortable ? (portable ?? setup) : (setup ?? portable);
    }

    public static string? ExtractSha256FromReleaseBody(string? body, string assetName)
    {
        if (string.IsNullOrWhiteSpace(body) || string.IsNullOrWhiteSpace(assetName)) return null;
        foreach (string rawLine in body.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
        {
            if (!rawLine.Contains(assetName, StringComparison.OrdinalIgnoreCase)) continue;
            var parts = rawLine.Split(new[] { ' ', '\t', ':', '`', '|', '*' }, StringSplitOptions.RemoveEmptyEntries);
            foreach (string tok in parts)
            {
                if (tok.Length == 64 && IsHex(tok))
                    return tok.ToLowerInvariant();
            }
        }
        return null;
    }

    private static bool IsHex(string s)
    {
        foreach (char c in s)
        {
            bool ok = c is >= '0' and <= '9' or >= 'a' and <= 'f' or >= 'A' and <= 'F';
            if (!ok) return false;
        }
        return true;
    }

    /// <summary>流式下载更新资产（支持进度/速度/取消与可选 SHA-256 强制校验，防半包残留）。</summary>
    public static async Task<(bool Ok, string Error)> DownloadAssetAsync(
        UpdateAsset asset,
        string destPath,
        IProgress<UpdateDownloadProgress>? progress = null,
        CancellationToken ct = default)
    {
        if (!IsSafeAssetDownloadUrl(asset.DownloadUrl))
            return (false, "下载地址不在官方白名单内");

        string tmpPath = $"{destPath}.part.{Environment.ProcessId}.{Guid.NewGuid():N}";
        try
        {
            string? dir = Path.GetDirectoryName(destPath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

            using var handler = new SocketsHttpHandler { AllowAutoRedirect = true, MaxAutomaticRedirections = 5 };
            using var client = new HttpClient(handler) { Timeout = TimeSpan.FromMinutes(10) };
            client.DefaultRequestHeaders.UserAgent.ParseAdd($"BrimPod-Updater/{AiQuotaEngine.CoreVersionString}");

            using var resp = await client.GetAsync(asset.DownloadUrl, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
                return (false, $"下载失败（HTTP {(int)resp.StatusCode}）");

            // 重定向终址也必须属于 GitHub 官方发布域或 GitHub CDN
            string finalHost = resp.RequestMessage?.RequestUri?.Host ?? "";
            if (!finalHost.Equals("github.com", StringComparison.OrdinalIgnoreCase)
                && !finalHost.EndsWith(".githubusercontent.com", StringComparison.OrdinalIgnoreCase))
            {
                return (false, "拒绝从非官方域名下载更新包");
            }

            long total = resp.Content.Headers.ContentLength ?? asset.SizeBytes;
            await using var src = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            using var hasher = System.Security.Cryptography.IncrementalHash.CreateHash(System.Security.Cryptography.HashAlgorithmName.SHA256);
            long readTotal = 0;
            long startTick = Environment.TickCount64;
            long lastReportTick = 0;
            var buf = new byte[32 * 1024];

            await using (var dst = new FileStream(tmpPath, FileMode.Create, FileAccess.Write, FileShare.None, buf.Length, useAsync: true))
            {
                while (true)
                {
                    int n = await src.ReadAsync(buf, ct).ConfigureAwait(false);
                    if (n <= 0) break;
                    await dst.WriteAsync(buf.AsMemory(0, n), ct).ConfigureAwait(false);
                    hasher.AppendData(buf, 0, n);
                    readTotal += n;

                    long nowTick = Environment.TickCount64;
                    if (nowTick - lastReportTick >= 150)
                    {
                        lastReportTick = nowTick;
                        double elapsedSec = Math.Max(0.1, (nowTick - startTick) / 1000.0);
                        progress?.Report(new UpdateDownloadProgress(readTotal, total, readTotal / elapsedSec));
                    }
                }
            }

            double totalSec = Math.Max(0.1, (Environment.TickCount64 - startTick) / 1000.0);
            progress?.Report(new UpdateDownloadProgress(readTotal, total > 0 ? total : readTotal, readTotal / totalSec));

            if (!string.IsNullOrEmpty(asset.Sha256))
            {
                string actual = Convert.ToHexString(hasher.GetHashAndReset()).ToLowerInvariant();
                if (!string.Equals(actual, asset.Sha256, StringComparison.OrdinalIgnoreCase))
                {
                    try { File.Delete(tmpPath); } catch { }
                    return (false, "更新包 SHA-256 校验失败，已自动删除");
                }
            }

            if (File.Exists(destPath)) File.Delete(destPath);
            File.Move(tmpPath, destPath);
            return (true, "");
        }
        catch (OperationCanceledException)
        {
            try { if (File.Exists(tmpPath)) File.Delete(tmpPath); } catch { }
            return (false, "已取消下载");
        }
        catch (Exception ex)
        {
            try { if (File.Exists(tmpPath)) File.Delete(tmpPath); } catch { }
            return (false, ex.Message);
        }
    }

    /// <summary>生成安全的退出/重启更新脚本（兼容安装版 Setup.exe 与便携版 ZIP 原目录覆盖）。</summary>
    public static string? ScheduleWindowsUpdate(string packagePath, bool isInstaller, bool restartAfter, int currentPid)
    {
        if (!OperatingSystem.IsWindows() || string.IsNullOrWhiteSpace(packagePath) || !File.Exists(packagePath))
            return null;
        try
        {
            string appDir = AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar);
            string exePath = Environment.ProcessPath ?? Path.Combine(appDir, "BrimPod.exe");
            string scriptPath = Path.Combine(Path.GetTempPath(), $"brimpod-update-{Environment.ProcessId}.cmd");
            string escPkg = packagePath.Replace("\"", "");
            string escDir = appDir.Replace("\"", "");
            string escExe = exePath.Replace("\"", "");
            var sb = new System.Text.StringBuilder();
            sb.AppendLine("@echo off");
            sb.AppendLine($"set PID={currentPid}");
            sb.AppendLine(":waitloop");
            sb.AppendLine("tasklist /FI \"PID eq %PID%\" 2>nul | find \"%PID%\" >nul");
            sb.AppendLine("if %ERRORLEVEL%==0 (timeout /t 1 /nobreak >nul & goto waitloop)");
            if (isInstaller)
            {
                sb.AppendLine($"start /wait \"\" \"{escPkg}\" /SILENT /NORESTART");
            }
            else
            {
                string ps = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), @"WindowsPowerShell\v1.0\powershell.exe");
                sb.AppendLine($"\"{ps}\" -NoProfile -ExecutionPolicy Bypass -Command \"Expand-Archive -LiteralPath '{escPkg.Replace("'", "''")}' -DestinationPath '{escDir.Replace("'", "''")}' -Force\"");
            }
            if (restartAfter)
                sb.AppendLine($"start \"\" \"{escExe}\"");
            sb.AppendLine("del /f /q \"%~f0\" >nul 2>&1");
            File.WriteAllText(scriptPath, sb.ToString(), System.Text.Encoding.Default);
            return scriptPath;
        }
        catch
        {
            return null;
        }
    }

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
