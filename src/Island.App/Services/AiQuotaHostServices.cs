using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Island.Core.Monitoring;

namespace Island.App.Services;

/// <summary>
/// Windows DPAPI 加密凭据存储（直接 P/Invoke crypt32.dll!CryptProtectData / CryptUnprotectData，
/// 绑定当前 Windows 用户，无需额外 NuGet，绝不将密钥明文写入 settings.json）。
/// </summary>
public sealed class WinSecretStore : ISecretStore
{
    private const int CryptProtectUiForbidden = 0x1;

    private readonly string _dir;

    public WinSecretStore(string? baseDir = null)
    {
        _dir = baseDir ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "MyIsland", "secrets");
    }

    public string? Get(string key)
    {
        string path = FilePathFor(key);
        if (!File.Exists(path)) return null;
        try
        {
            byte[] cipher = File.ReadAllBytes(path);
            byte[]? plain = Unprotect(cipher);
            if (plain is null) return null;
            try { return Encoding.UTF8.GetString(plain); }
            finally { CryptographicOperations.ZeroMemory(plain); }
        }
        catch
        {
            return null;
        }
    }

    public void Set(string key, string value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            Delete(key);
            return;
        }
        try
        {
            Directory.CreateDirectory(_dir);
            byte[] plain = Encoding.UTF8.GetBytes(value.Trim());
            byte[]? cipher;
            try { cipher = Protect(plain); }
            finally { CryptographicOperations.ZeroMemory(plain); }
            if (cipher is null) return;
            string path = FilePathFor(key);
            string tmp = $"{path}.tmp.{Environment.ProcessId}";
            File.WriteAllBytes(tmp, cipher);
            File.Move(tmp, path, overwrite: true);
        }
        catch { }
    }

    public void Delete(string key)
    {
        try
        {
            string path = FilePathFor(key);
            if (File.Exists(path)) File.Delete(path);
        }
        catch { }
    }

    public bool Has(string key) => File.Exists(FilePathFor(key));

    private string FilePathFor(string key)
    {
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(key ?? ""));
        string hex = Convert.ToHexString(hash).ToLowerInvariant()[..24];
        return Path.Combine(_dir, $"{hex}.dpapi");
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DataBlob
    {
        public int cbData;
        public IntPtr pbData;
    }

    // 【必须用 ref 而不是 out】DataBlob 是 blittable 结构体，out/ref 都只传地址；
    // 用 out 时 CLR 认为 callee 一定会写，而 crypt32 在失败路径**不保证**写 pDataOut，
    // 栈上残留值会让 finally 里的 LocalFree 释放野指针 → 直接终止进程。
    // 改成 ref 后语义明确「结构体由调用方初始化」，配合下方 succeeded 标记双保险。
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

    private static byte[]? Protect(byte[] data)
    {
        if (data.Length == 0) return null;
        var input = new DataBlob { cbData = data.Length, pbData = Marshal.AllocHGlobal(data.Length) };
        var output = new DataBlob();     // ref 语义：调用方负责初始化，失败路径保持全零
        bool succeeded = false;
        try
        {
            Marshal.Copy(data, 0, input.pbData, data.Length);
            if (!CryptProtectData(ref input, "BrimPod.AiQuota", IntPtr.Zero, IntPtr.Zero, IntPtr.Zero,
                    CryptProtectUiForbidden, ref output))
                return null;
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
                ZeroNative(input.pbData, input.cbData);
                Marshal.FreeHGlobal(input.pbData);
            }
            // 仅在 API 成功返回后才释放系统分配的缓冲区，避免对未初始化指针调 LocalFree
            if (succeeded && output.pbData != IntPtr.Zero) LocalFree(output.pbData);
        }
    }

    private static byte[]? Unprotect(byte[] data)
    {
        if (data.Length == 0) return null;
        var input = new DataBlob { cbData = data.Length, pbData = Marshal.AllocHGlobal(data.Length) };
        var output = new DataBlob();
        bool succeeded = false;
        try
        {
            Marshal.Copy(data, 0, input.pbData, data.Length);
            if (!CryptUnprotectData(ref input, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero,
                    CryptProtectUiForbidden, ref output))
                return null;
            succeeded = true;
            if (output.pbData == IntPtr.Zero || output.cbData <= 0) return null;
            byte[] res = new byte[output.cbData];
            Marshal.Copy(output.pbData, res, 0, output.cbData);
            return res;
        }
        finally
        {
            if (input.pbData != IntPtr.Zero) Marshal.FreeHGlobal(input.pbData);
            if (succeeded && output.pbData != IntPtr.Zero)
            {
                ZeroNative(output.pbData, output.cbData);
                LocalFree(output.pbData);
            }
        }
    }

    private static unsafe void ZeroNative(IntPtr ptr, int length)
    {
        if (ptr != IntPtr.Zero && length > 0)
            CryptographicOperations.ZeroMemory(new Span<byte>((void*)ptr, length));
    }
}

/// <summary>
/// 独立临时配置目录浏览器登录助手（对齐 BrimDeck 隔离登录模式）：
/// 用独立 --user-data-dir 启动 Edge/Chrome 打开官网登录页，完全不触碰日常浏览器配置；
/// 窗口关闭后自动清理临时目录。
/// </summary>
public static class BrowserLoginHelper
{
    public static bool LaunchIsolatedLogin(string url, out string? tempProfileDir, out string error)
    {
        tempProfileDir = null;
        error = "";
        if (!QuotaSecurityGuard.IsAllowedUrl(url, allowLocalHttp: false)
            || !Uri.TryCreate(url.Trim(), UriKind.Absolute, out var cleanUri))
        {
            error = "仅允许使用 HTTPS 官网地址登录";
            return false;
        }

        SweepStaleLoginProfiles();
        string cleanUrl = cleanUri.AbsoluteUri;
        string? browser = FindChromiumBrowser();
        string profile = Path.Combine(Path.GetTempPath(), "MyIsland-Login-" + Guid.NewGuid().ToString("N")[..10]);
        try
        {
            if (!string.IsNullOrEmpty(browser))
            {
                Directory.CreateDirectory(profile);
                var psi = new ProcessStartInfo
                {
                    FileName = browser,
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
                    tempProfileDir = profile;
                    _ = Task.Run(async () =>
                    {
                        try
                        {
                            using (proc) await proc.WaitForExitAsync().ConfigureAwait(false);
                        }
                        catch { }
                        finally
                        {
                            await DeleteProfileWithRetryAsync(profile).ConfigureAwait(false);
                        }
                    });
                    return true;
                }
                try { if (Directory.Exists(profile)) Directory.Delete(profile, recursive: true); } catch { }
            }

            // 未检测到 Chromium 浏览器时回落系统默认浏览器（tempProfileDir 保持 null，由 UI 准确提示）
            Process.Start(new ProcessStartInfo(cleanUrl) { UseShellExecute = true });
            return true;
        }
        catch (Exception ex)
        {
            try { if (Directory.Exists(profile)) Directory.Delete(profile, recursive: true); } catch { }
            error = ex.Message;
            return false;
        }
    }

    private static async Task DeleteProfileWithRetryAsync(string profile)
    {
        int[] delaysMs = { 150, 400, 900, 1800, 3500 };
        for (int i = 0; i <= delaysMs.Length; i++)
        {
            try
            {
                if (!Directory.Exists(profile)) return;
                Directory.Delete(profile, recursive: true);
                return;
            }
            catch
            {
                if (i < delaysMs.Length)
                    await Task.Delay(delaysMs[i]).ConfigureAwait(false);
            }
        }
    }

    private static void SweepStaleLoginProfiles()
    {
        try
        {
            string tempRoot = Path.GetTempPath();
            DateTime cutoff = DateTime.UtcNow.AddHours(-6);
            foreach (string dir in Directory.EnumerateDirectories(tempRoot, "MyIsland-Login-*"))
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

    private static string? FindChromiumBrowser()
    {
        string pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        string pf86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
        string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string[] candidates =
        {
            Path.Combine(pf86, "Microsoft", "Edge", "Application", "msedge.exe"),
            Path.Combine(pf, "Microsoft", "Edge", "Application", "msedge.exe"),
            Path.Combine(pf, "Google", "Chrome", "Application", "chrome.exe"),
            Path.Combine(pf86, "Google", "Chrome", "Application", "chrome.exe"),
            Path.Combine(local, "Google", "Chrome", "Application", "chrome.exe"),
        };
        return candidates.FirstOrDefault(File.Exists);
    }
}
