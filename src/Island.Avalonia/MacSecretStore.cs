using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using Island.Core.Monitoring;

namespace Island.Avalonia;

/// <summary>
/// macOS 钥匙串（Keychain）安全凭据存储（通过 /usr/bin/security 读写当前用户登录钥匙串）。
/// 在非 macOS 环境（如 Windows 交叉编译或开发运行）自动回落本地受限目录，确保全仓无条件零警告编译。
/// </summary>
public sealed class MacSecretStore : ISecretStore
{
    private const string ServiceName = "com.myisland.aiquota";
    private readonly string _fallbackDir;

    public MacSecretStore(string? fallbackDir = null)
    {
        _fallbackDir = fallbackDir ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "MyIsland", "secrets");
    }

    public string? Get(string key)
    {
        if (OperatingSystem.IsMacOS())
        {
            var (ok, stdout) = RunSecurity("find-generic-password", "-s", ServiceName, "-a", key, "-w");
            return ok && !string.IsNullOrWhiteSpace(stdout) ? stdout.Trim() : null;
        }

        string p = FallbackPath(key);
        if (!File.Exists(p)) return null;
        try { return File.ReadAllText(p).Trim(); }
        catch { return null; }
    }

    public void Set(string key, string value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            Delete(key);
            return;
        }
        if (OperatingSystem.IsMacOS())
        {
            RunSecurity("add-generic-password", "-U", "-s", ServiceName, "-a", key, "-w", value.Trim());
            return;
        }

        try
        {
            Directory.CreateDirectory(_fallbackDir);
            string p = FallbackPath(key);
            File.WriteAllText(p, value.Trim());
        }
        catch { }
    }

    public void Delete(string key)
    {
        if (OperatingSystem.IsMacOS())
        {
            RunSecurity("delete-generic-password", "-s", ServiceName, "-a", key);
            return;
        }
        try
        {
            string p = FallbackPath(key);
            if (File.Exists(p)) File.Delete(p);
        }
        catch { }
    }

    public bool Has(string key) => !string.IsNullOrEmpty(Get(key));

    private string FallbackPath(string key)
    {
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(key ?? ""));
        return Path.Combine(_fallbackDir, Convert.ToHexString(hash).ToLowerInvariant()[..24] + ".sec");
    }

    private static (bool Ok, string Stdout) RunSecurity(params string[] args)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "/usr/bin/security",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            foreach (string a in args) psi.ArgumentList.Add(a);
            using var p = Process.Start(psi);
            if (p is null) return (false, "");
            // 并发排空 stdout/stderr 并严格校验 WaitForExit 超时，防止 Keychain 弹窗或 stderr 满管道死锁
            var outTask = p.StandardOutput.ReadToEndAsync();
            var errTask = p.StandardError.ReadToEndAsync();
            if (!p.WaitForExit(3000))
            {
                try { p.Kill(true); } catch { }
                try { p.WaitForExit(300); } catch { }
                return (false, "");
            }
            string output = outTask.Wait(300) ? outTask.Result : "";
            errTask.Wait(100);
            return (p.ExitCode == 0, output);
        }
        catch
        {
            return (false, "");
        }
    }

    /// <summary>macOS 隔离浏览器登录（打开 Chrome/Edge 临时配置目录或默认浏览器，不污染日常配置）。</summary>
    public static bool LaunchIsolatedLogin(string url)
    {
        if (!QuotaSecurityGuard.IsAllowedUrl(url, allowLocalHttp: false)) return false;
        try
        {
            if (OperatingSystem.IsMacOS())
            {
                string[] browsers =
                {
                    "/Applications/Google Chrome.app/Contents/MacOS/Google Chrome",
                    "/Applications/Microsoft Edge.app/Contents/MacOS/Microsoft Edge",
                };
                string? bin = browsers.FirstOrDefault(File.Exists);
                if (bin is not null)
                {
                    string profile = Path.Combine(Path.GetTempPath(), "BrimPod-Login-" + Guid.NewGuid().ToString("N")[..10]);
                    Directory.CreateDirectory(profile);
                    var psi = new ProcessStartInfo
                    {
                        FileName = bin,
                        UseShellExecute = false,
                    };
                    psi.ArgumentList.Add($"--user-data-dir={profile}");
                    psi.ArgumentList.Add("--no-first-run");
                    psi.ArgumentList.Add("--new-window");
                    psi.ArgumentList.Add(url);
                    var proc = Process.Start(psi);
                    if (proc is not null)
                    {
                        _ = Task.Run(async () =>
                        {
                            try { using (proc) await proc.WaitForExitAsync().ConfigureAwait(false); }
                            catch { }
                            finally { try { if (Directory.Exists(profile)) Directory.Delete(profile, true); } catch { } }
                        });
                        return true;
                    }
                    try { if (Directory.Exists(profile)) Directory.Delete(profile, true); } catch { }
                }
                using var openProc = Process.Start(new ProcessStartInfo("/usr/bin/open", url) { UseShellExecute = false });
                return true;
            }
            using var winProc = Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
            return true;
        }
        catch
        {
            return false;
        }
    }
}
