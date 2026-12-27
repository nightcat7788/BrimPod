using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using Island.Core.Monitoring;

namespace Island.Avalonia;

/// <summary>
/// macOS 钥匙串（Keychain）安全凭据存储（当前用户登录钥匙串）。
/// 跨平台安全契约（绝不落盘明文凭据）：
///   · macOS：走 <c>/usr/bin/security -i</c> 标准输入通道写入登录钥匙串；
///   · Windows：走原生 <c>crypt32.dll!CryptProtectData</c>（DPAPI 当前用户加密，<c>.dpapi</c> 密文落盘并自动迁移/清除旧 <c>.sec</c>）；
///   · 其它无系统密钥后端的环境：仅保留在当前进程会话内存中（<see cref="_sessionOnly"/>），绝不向磁盘写入任何明文文件。
/// </summary>
public sealed class MacSecretStore : ISecretStore
{
    private const string ServiceName = "com.myisland.aiquota";
    private const int CryptProtectUiForbidden = 0x1;

    private readonly string _fallbackDir;
    private readonly bool _forceSessionOnly;
    private readonly ConcurrentDictionary<string, string> _sessionOnly = new(StringComparer.Ordinal);
    private int _warnedSessionOnly;

    public MacSecretStore(string? fallbackDir = null)
        : this(fallbackDir, forceSessionOnly: false)
    {
    }

    internal MacSecretStore(string? fallbackDir, bool forceSessionOnly)
    {
        _fallbackDir = fallbackDir ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "MyIsland", "secrets");
        _forceSessionOnly = forceSessionOnly;
    }

    // ==================== 公共接口 ====================

    public string? Get(string key)
    {
        if (!_forceSessionOnly && OperatingSystem.IsMacOS())
        {
            // 读取不带敏感数据：-w 只是让 security 把密码打到 stdout（管道，非 argv）
            var (ok, stdout) = RunSecurity("find-generic-password", "-s", ServiceName, "-a", key, "-w");
            return ok && !string.IsNullOrWhiteSpace(stdout) ? stdout.Trim() : null;
        }

        if (!_forceSessionOnly && OperatingSystem.IsWindows())
        {
            string dpapiPath = DpapiPath(key);
            if (File.Exists(dpapiPath))
            {
                TryDeleteFile(LegacyPlainPath(key));
                try
                {
                    byte[] cipher = File.ReadAllBytes(dpapiPath);
                    byte[]? plain = UnprotectDpapi(cipher);
                    if (plain is null) return null;
                    try { return Encoding.UTF8.GetString(plain); }
                    finally { CryptographicOperations.ZeroMemory(plain); }
                }
                catch
                {
                    return null;
                }
            }

            // 一次性自动升级历史遗留的 .sec 文件至 DPAPI 密文并立即抹除明文文件
            string legacyPath = LegacyPlainPath(key);
            if (File.Exists(legacyPath))
            {
                try
                {
                    string legacySecret = File.ReadAllText(legacyPath).Trim();
                    TryDeleteFile(legacyPath);
                    if (!string.IsNullOrEmpty(legacySecret))
                    {
                        Set(key, legacySecret);
                        return legacySecret;
                    }
                }
                catch
                {
                    TryDeleteFile(legacyPath);
                }
            }
            return null;
        }

        return _sessionOnly.TryGetValue(key ?? "", out string? memVal) ? memVal : null;
    }

    public void Set(string key, string value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            Delete(key);
            return;
        }
        string trimmed = value.Trim();

        if (!_forceSessionOnly && OperatingSystem.IsMacOS())
        {
            // 【安全红线】绝不把密钥明文或可逆 Hex 放进子进程 argv（否则 ps auxww / KERN_PROCARGS2 可直接还原）；
            // 改走 /usr/bin/security -i 交互式标准输入通道传递 -X <hex>，argv 仅暴露 "/usr/bin/security -i"。
            string cmd = FormatSecurityBatchAddCommand(ServiceName, key, trimmed);
            var (ok, stderr) = RunSecurityWithStdin(cmd, "-i");
            if (!ok)
                Console.Error.WriteLine($"[keychain] 写入凭据失败: {stderr.Trim()}");
            return;
        }

        TryDeleteFile(LegacyPlainPath(key));

        if (!_forceSessionOnly && OperatingSystem.IsWindows())
        {
            try
            {
                Directory.CreateDirectory(_fallbackDir);
                byte[] plain = Encoding.UTF8.GetBytes(trimmed);
                byte[]? cipher;
                try { cipher = ProtectDpapi(plain); }
                finally { CryptographicOperations.ZeroMemory(plain); }
                if (cipher is null) return;

                string p = DpapiPath(key);
                string tmp = $"{p}.tmp.{Environment.ProcessId}.{Guid.NewGuid():N}";
                try
                {
                    File.WriteAllBytes(tmp, cipher);
                    File.Move(tmp, p, overwrite: true);
                }
                finally
                {
                    TryDeleteFile(tmp);
                }
            }
            catch { }
            return;
        }

        if (Interlocked.Exchange(ref _warnedSessionOnly, 1) == 0)
            Console.Error.WriteLine("[secrets] 当前运行环境无 macOS Keychain 或 Windows DPAPI，凭据仅保留在当前会话内存中，不写入磁盘明文。");
        _sessionOnly[key ?? ""] = trimmed;
    }

    public void Delete(string key)
    {
        if (!_forceSessionOnly && OperatingSystem.IsMacOS())
        {
            RunSecurity("delete-generic-password", "-s", ServiceName, "-a", key);
            return;
        }
        _sessionOnly.TryRemove(key ?? "", out _);
        TryDeleteFile(DpapiPath(key));
        TryDeleteFile(LegacyPlainPath(key));
    }

    public bool Has(string key) => !string.IsNullOrEmpty(Get(key));

    // ==================== 辅助路径与 Windows DPAPI 封装 ====================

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
        catch { }
    }

    private string KeyHashPrefix(string? key)
    {
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(key ?? ""));
        return Convert.ToHexString(hash).ToLowerInvariant()[..24];
    }

    private string DpapiPath(string? key) => Path.Combine(_fallbackDir, KeyHashPrefix(key) + ".dpapi");
    private string LegacyPlainPath(string? key) => Path.Combine(_fallbackDir, KeyHashPrefix(key) + ".sec");

    private static void TryDeleteFile(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DataBlob
    {
        public int cbData;
        public IntPtr pbData;
    }

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CryptProtectData(
        ref DataBlob pDataIn,
        string? szDataDescr,
        IntPtr pOptionalEntropy,
        IntPtr pvReserved,
        IntPtr pPromptStruct,
        int dwFlags,
        ref DataBlob pDataOut);

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CryptUnprotectData(
        ref DataBlob pDataIn,
        IntPtr ppszDataDescr,
        IntPtr pOptionalEntropy,
        IntPtr pvReserved,
        IntPtr pPromptStruct,
        int dwFlags,
        ref DataBlob pDataOut);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr LocalFree(IntPtr hMem);

    private delegate bool DpapiOp(ref DataBlob input, ref DataBlob output);

    private static byte[]? ProtectDpapi(byte[] data)
        => TransformDpapi(data, zeroInput: true, zeroOutput: false,
            static (ref DataBlob inp, ref DataBlob outp) =>
                CryptProtectData(ref inp, "BrimPod.AiQuota", IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, CryptProtectUiForbidden, ref outp));

    private static byte[]? UnprotectDpapi(byte[] data)
        => TransformDpapi(data, zeroInput: false, zeroOutput: true,
            static (ref DataBlob inp, ref DataBlob outp) =>
                CryptUnprotectData(ref inp, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, CryptProtectUiForbidden, ref outp));

    private static byte[]? TransformDpapi(byte[] data, bool zeroInput, bool zeroOutput, DpapiOp op)
    {
        if (data.Length == 0) return null;
        var input = new DataBlob { cbData = data.Length, pbData = Marshal.AllocHGlobal(data.Length) };
        var output = new DataBlob();
        bool succeeded = false;
        try
        {
            Marshal.Copy(data, 0, input.pbData, data.Length);
            if (!op(ref input, ref output)) return null;
            succeeded = true;
            if (output.pbData == IntPtr.Zero || output.cbData <= 0) return null;
            byte[] res = new byte[output.cbData];
            Marshal.Copy(output.pbData, res, 0, output.cbData);
            return res;
        }
        finally
        {
            if (input.pbData != IntPtr.Zero)
            {
                if (zeroInput) ZeroNative(input.pbData, input.cbData);
                Marshal.FreeHGlobal(input.pbData);
            }
            if (succeeded && output.pbData != IntPtr.Zero)
            {
                if (zeroOutput) ZeroNative(output.pbData, output.cbData);
                LocalFree(output.pbData);
            }
        }
    }

    private static unsafe void ZeroNative(IntPtr ptr, int length)
    {
        if (ptr != IntPtr.Zero && length > 0)
            CryptographicOperations.ZeroMemory(new Span<byte>((void*)ptr, length));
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
