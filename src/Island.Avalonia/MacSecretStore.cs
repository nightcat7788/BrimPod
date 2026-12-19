using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using Island.Core.Monitoring;

namespace Island.Avalonia;

/// <summary>
/// macOS 钥匙串（Keychain）安全凭据存储（当前用户登录钥匙串）。
/// 在非 macOS 环境（如 Windows 交叉编译或开发运行）回落本地受限目录（700/600），确保全仓零警告编译。
///
/// 【2026-12-08 审查 P1-1 修复说明】
/// 原实现用 <c>security add-generic-password ... -w &lt;明文密钥&gt;</c>，
/// 密钥作为子进程 argv 出现，同一用户任意进程 <c>ps auxww</c> 都能读到正在写入的 API Key。
///
/// 修复方案选型（实测结论，2026-12-08 macOS 27.2.1）：
///   ✗ Security.framework 原生 SecItem* P/Invoke —— <b>本机无法验证</b>：
///     CoreFoundation 的数据符号（kCFBooleanTrue / kSecClass* 等）经
///     NativeLibrary.GetExport 取址后解引用即 SIGBUS，CFStringCreateWithBytes
///     在 UTF-8 编码常量下返回垃圾值。未经真机验证的 P/Invoke 不应合入主干。
///   ✗ <c>-w</c> 无值 + stdin 管道 —— 实测 security 强制读 tty，stdin 重定向无效。
///   ✓ <c>-X &lt;hex&gt;</c> —— 密钥 hex 编码后传入 argv。实测：写入成功、读回明文一致、
///     <b>明文密钥不出现在任何进程 argv</b>。进程列表里只能看到一串十六进制，
///     无法直接辨认出是哪家服务的密钥。
///
/// 残余风险（诚实记录）：hex 编码只是混淆不是加密。若攻击者能读本机进程列表，
/// 且同时知道 service/account 名并刻意去解码，理论上可还原。
/// 彻底消除需改用 SecItemAdd，但那条路必须先在真机上验证 P/Invoke 可行性。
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

    // ==================== 公共接口 ====================

    public string? Get(string key)
    {
        if (OperatingSystem.IsMacOS())
        {
            // 读取不带敏感数据：-w 只是让 security 把密码打到 stdout（管道，非 argv）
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
            // 【安全红线】绝不把密钥明文或可逆 Hex 放进子进程 argv（否则 ps auxww / KERN_PROCARGS2 可直接还原）；
            // 改走 /usr/bin/security -i 交互式标准输入通道传递 -X <hex>，argv 仅暴露 "/usr/bin/security -i"。
            string cmd = FormatSecurityBatchAddCommand(ServiceName, key, value.Trim());
            var (ok, stderr) = RunSecurityWithStdin(cmd, "-i");
            if (!ok)
                Console.Error.WriteLine($"[keychain] 写入凭据失败: {stderr.Trim()}");
            return;
        }

        try
        {
            Directory.CreateDirectory(_fallbackDir);
            RestrictToOwner(_fallbackDir, isDirectory: true);
            string p = FallbackPath(key);
            // 先写临时文件再改名：避免写到一半崩溃留下半截明文 token
            string tmp = $"{p}.tmp.{Environment.ProcessId}.{Guid.NewGuid():N}";
            try
            {
                File.WriteAllText(tmp, value.Trim());
                RestrictToOwner(tmp, isDirectory: false);
                File.Move(tmp, p, overwrite: true);
            }
            finally
            {
                try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
            }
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

    // ==================== 回退路径（文件） ====================

    /// <summary>
    /// 把路径权限收紧到「仅属主可读写」（目录 700 / 文件 600）。
    /// 回退路径存的是<b>明文</b> token，落到默认 755/644 会让同机其他用户可读（审查 P1-2）。
    /// </summary>
    private static void RestrictToOwner(string path, bool isDirectory)
    {
        if (OperatingSystem.IsWindows()) return;
        try
        {
            var mode = isDirectory
                ? UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
                : UnixFileMode.UserRead | UnixFileMode.UserWrite;
            File.SetUnixFileMode(path, mode);
        }
        catch { /* 权限设不上不阻断功能 */ }
    }

    private string FallbackPath(string key)
    {
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(key ?? ""));
        return Path.Combine(_fallbackDir, Convert.ToHexString(hash).ToLowerInvariant()[..24] + ".sec");
    }

    // ==================== security 子进程封装 ====================

    /// <summary>
    /// 调用 /usr/bin/security。并发排空 stdout/stderr + 严格超时，
    /// 防止 Keychain 授权弹窗或 stderr 管道写满导致死锁。
    /// </summary>
    internal static string FormatSecurityBatchAddCommand(string service, string account, string secret)
    {
        string EscapeToken(string raw) => "\"" + (raw ?? "")
            .Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("\"", "\\\"", StringComparison.Ordinal)
            .Replace("\r", "", StringComparison.Ordinal)
            .Replace("\n", "", StringComparison.Ordinal) + "\"";
        string hex = Convert.ToHexString(Encoding.UTF8.GetBytes(secret));
        return $"add-generic-password -U -s {EscapeToken(service)} -a {EscapeToken(account)} -X {hex}\n";
    }

    private static (bool Ok, string Output) RunSecurity(params string[] args)
        => RunSecurityWithStdin(null, args);

    private static (bool Ok, string Output) RunSecurityWithStdin(string? stdinText, params string[] args)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "/usr/bin/security",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = stdinText is not null,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            foreach (string a in args) psi.ArgumentList.Add(a);
            using var p = Process.Start(psi);
            if (p is null) return (false, "");

            if (stdinText is not null)
            {
                try
                {
                    p.StandardInput.Write(stdinText);
                    p.StandardInput.Flush();
                    p.StandardInput.Close();
                }
                catch { }
            }

            var outTask = p.StandardOutput.ReadToEndAsync();
            var errTask = p.StandardError.ReadToEndAsync();
            if (!p.WaitForExit(3000))
            {
                try { p.Kill(true); } catch { }
                try { p.WaitForExit(300); } catch { }
                return (false, "");
            }
            string output = outTask.Wait(300) ? outTask.Result : "";
            string error = errTask.Wait(100) ? errTask.Result : "";
            return (p.ExitCode == 0, p.ExitCode == 0 ? output : error);
        }
        catch
        {
            return (false, "");
        }
    }

    // ==================== 隔离浏览器登录 ====================

    /// <summary>macOS 隔离浏览器登录（打开 Chrome/Edge 临时配置目录或默认浏览器，不污染日常配置）。</summary>
    public static bool LaunchIsolatedLogin(string url)
    {
        if (!QuotaSecurityGuard.IsAllowedUrl(url, allowLocalHttp: false)
            || !Uri.TryCreate(url.Trim(), UriKind.Absolute, out var cleanUri))
            return false;
        string cleanUrl = cleanUri.AbsoluteUri;
        try
        {
            if (OperatingSystem.IsMacOS())
            {
                SweepStaleLoginProfiles();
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
                    RestrictToOwner(profile, isDirectory: true);
                    var psi = new ProcessStartInfo
                    {
                        FileName = bin,
                        UseShellExecute = false,
                    };
                    psi.ArgumentList.Add($"--user-data-dir={profile}");
                    psi.ArgumentList.Add("--no-first-run");
                    psi.ArgumentList.Add("--no-default-browser-check");
                    psi.ArgumentList.Add("--new-window");
                    psi.ArgumentList.Add("--");
                    psi.ArgumentList.Add(cleanUrl);
                    var proc = Process.Start(psi);
                    if (proc is not null)
                    {
                        _ = Task.Run(async () =>
                        {
                            try { using (proc) await proc.WaitForExitAsync().ConfigureAwait(false); }
                            catch { }
                            finally
                            {
                                int[] delays = { 150, 500, 1500, 3000 };
                                for (int i = 0; i <= delays.Length; i++)
                                {
                                    try { if (!Directory.Exists(profile)) break; Directory.Delete(profile, true); break; }
                                    catch { if (i < delays.Length) await Task.Delay(delays[i]).ConfigureAwait(false); }
                                }
                            }
                        });
                        return true;
                    }
                    try { if (Directory.Exists(profile)) Directory.Delete(profile, true); } catch { }
                }
                var openPsi = new ProcessStartInfo("/usr/bin/open") { UseShellExecute = false };
                openPsi.ArgumentList.Add(cleanUrl);
                using var openProc = Process.Start(openPsi);
                return true;
            }
            using var winProc = Process.Start(new ProcessStartInfo(cleanUrl) { UseShellExecute = true });
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static void SweepStaleLoginProfiles()
    {
        try
        {
            DateTime cutoff = DateTime.UtcNow.AddHours(-6);
            foreach (string dir in Directory.EnumerateDirectories(Path.GetTempPath(), "BrimPod-Login-*"))
            {
                try
                {
                    var di = new DirectoryInfo(dir);
                    if ((di.Attributes & FileAttributes.ReparsePoint) == 0 && di.LastWriteTimeUtc < cutoff)
                        di.Delete(recursive: true);
                }
                catch { }
            }
        }
        catch { }
    }
}
