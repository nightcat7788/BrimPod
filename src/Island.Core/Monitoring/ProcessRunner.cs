using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;

namespace Island.Core.Monitoring;

/// <summary>
/// 统一带超时与异步排干管道的子进程运行器。
/// Windows 控制台输出按需直接调 kernel32 MultiByteToWideChar(CP_ACP/CP_OEMCP) 整块解码，
/// 无需引入 842KB 的 System.Text.Encoding.CodePages 数据表，且杜绝多字节字符跨流缓冲截断。
/// </summary>
public static class ProcessRunner
{
    public readonly record struct Result(int ExitCode, string Output, string Error, bool TimedOut = false);

    public static Result Run(
        string fileName,
        string arguments,
        int timeoutMs = 3000,
        bool useLocalCodePage = false,
        bool useOemCodePage = false)
    {
        try
        {
            var psi = new ProcessStartInfo(fileName, arguments)
            {
                CreateNoWindow = true,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            using var p = Process.Start(psi);
            if (p is null) return new Result(-1, "", "无法启动子进程");

            Task<byte[]> outTask = ReadAllBytesAsync(p.StandardOutput.BaseStream);
            Task<byte[]> errTask = ReadAllBytesAsync(p.StandardError.BaseStream);

            bool timedOut = false;
            if (!p.WaitForExit(timeoutMs))
            {
                timedOut = true;
                try { p.Kill(entireProcessTree: true); } catch { }
                try { p.WaitForExit(1000); } catch { }
            }

            byte[] outBytes = outTask.Wait(1000) ? outTask.Result : Array.Empty<byte>();
            byte[] errBytes = errTask.Wait(500) ? errTask.Result : Array.Empty<byte>();

            string output = useLocalCodePage ? DecodeConsoleBytes(outBytes, useOemCodePage) : Encoding.UTF8.GetString(outBytes);
            string error = useLocalCodePage ? DecodeConsoleBytes(errBytes, useOemCodePage) : Encoding.UTF8.GetString(errBytes);
            return new Result(timedOut ? -1 : p.ExitCode, output, error, timedOut);
        }
        catch (Exception ex)
        {
            return new Result(-1, "", ex.Message);
        }
    }

    public static string DecodeConsoleBytes(ReadOnlySpan<byte> bytes, bool useOemCodePage = false, uint codePageOverride = 0)
    {
        if (bytes.IsEmpty) return "";
        if (!OperatingSystem.IsWindows()) return Encoding.UTF8.GetString(bytes);

        uint cp = codePageOverride != 0 ? codePageOverride : (useOemCodePage ? 1u /* CP_OEMCP */ : 0u /* CP_ACP */);
        ref readonly byte srcRef = ref MemoryMarshal.GetReference(bytes);
        int chars = MultiByteToWideChar(cp, 0, in srcRef, bytes.Length, null, 0);
        if (chars <= 0) return Encoding.UTF8.GetString(bytes);
        char[] dst = new char[chars];
        int written = MultiByteToWideChar(cp, 0, in srcRef, bytes.Length, dst, chars);
        return written > 0 ? new string(dst, 0, written) : Encoding.UTF8.GetString(bytes);
    }

    private const int MaxCapturedBytes = 1024 * 1024;

    private static async Task<byte[]> ReadAllBytesAsync(Stream stream)
    {
        using var ms = new MemoryStream();
        var buf = new byte[8192];
        int remaining = MaxCapturedBytes;
        while (true)
        {
            int n = await stream.ReadAsync(buf).ConfigureAwait(false);
            if (n <= 0) break;
            if (remaining > 0)
            {
                int take = Math.Min(n, remaining);
                ms.Write(buf, 0, take);
                remaining -= take;
            }
            // 超限后继续排空丢弃，避免子进程写满管道阻塞
        }
        return ms.ToArray();
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern int MultiByteToWideChar(
        uint codePage, uint dwFlags, in byte lpMultiByteStr, int cbMultiByte, [Out] char[]? lpWideCharStr, int cchWideChar);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    internal static extern int WideCharToMultiByte(
        uint codePage, uint dwFlags, string lpWideCharStr, int cchWideChar, [Out] byte[]? lpMultiByteStr, int cbMultiByte, IntPtr lpDefaultChar, IntPtr lpUsedDefaultChar);
}
