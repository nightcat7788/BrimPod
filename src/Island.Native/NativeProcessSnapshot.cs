using System;
using System.Runtime.InteropServices;

namespace Island.Native;

/// <summary>
/// 一次系统调用拿全系统进程快照（NtQuerySystemInformation / SystemProcessInformation）。
///
/// 为什么不用 Process.GetProcesses()：它为每个进程建一个 Process 对象，读 CPU 时间/启动时间
/// 还要逐个 OpenProcess，受保护进程直接抛异常（异常本身就很贵），每 3 秒一轮会产生几百个对象。
/// 这里一次调用、零句柄，受保护进程的 CPU 时间也能拿到（进程榜更完整）。
///
/// 只支持 x64 结构偏移（应用只发布 win-x64）；其它情况返回 false，调用方回退旧路径。
/// </summary>
internal static class NativeProcessSnapshot
{
    /// <summary>
    /// 访问者回调。namePtr/nameChars 指向快照缓冲区里的映像名（如 "chrome.exe"），
    /// 只在回调期间有效；需要字符串时调 <see cref="ReadName"/>。
    /// </summary>
    public delegate void Visitor(int pid, long createTime, TimeSpan cpu, long workingSet, IntPtr namePtr, int nameChars);

    private const int SystemProcessInformation = 5;
    private const int StatusInfoLengthMismatch = unchecked((int)0xC0000004);

    // SYSTEM_PROCESS_INFORMATION（x64）字段偏移
    private const int OffNext = 0x00;
    private const int OffCreateTime = 0x20;
    private const int OffUserTime = 0x28;
    private const int OffKernelTime = 0x30;
    private const int OffNameLength = 0x38;   // UNICODE_STRING.Length（字节）
    private const int OffNameBuffer = 0x40;   // UNICODE_STRING.Buffer
    private const int OffPid = 0x50;
    private const int OffWorkingSet = 0x90;

    /// <summary>上次实际需要的缓冲区大小（加余量），下次直接按它分配，避免反复扩容。</summary>
    private static int _sizeHint = 512 * 1024;

    public static bool Enumerate(Visitor visit)
    {
        if (IntPtr.Size != 8) return false;
        int size = _sizeHint;
        for (int attempt = 0; attempt < 4; attempt++)
        {
            IntPtr buf = Marshal.AllocHGlobal(size);
            try
            {
                int status = NtQuerySystemInformation(SystemProcessInformation, buf, size, out int needed);
                if (status == StatusInfoLengthMismatch)
                {
                    size = Math.Max(size * 2, needed + 64 * 1024);
                    continue;
                }
                if (status != 0) return false;
                _sizeHint = Math.Max(256 * 1024, needed + 64 * 1024);

                int offset = 0;
                while (true)
                {
                    IntPtr e = buf + offset;
                    int next = Marshal.ReadInt32(e, OffNext);
                    long create = Marshal.ReadInt64(e, OffCreateTime);
                    long cpuTicks = Marshal.ReadInt64(e, OffUserTime) + Marshal.ReadInt64(e, OffKernelTime);
                    int nameChars = (ushort)Marshal.ReadInt16(e, OffNameLength) / 2;
                    IntPtr namePtr = Marshal.ReadIntPtr(e, OffNameBuffer);
                    int pid = (int)Marshal.ReadIntPtr(e, OffPid).ToInt64();
                    long ws = Marshal.ReadIntPtr(e, OffWorkingSet).ToInt64();
                    visit(pid, create, TimeSpan.FromTicks(cpuTicks), ws, namePtr, nameChars);
                    if (next <= 0) break;
                    offset += next;
                    if (offset >= size) break;
                }
                return true;
            }
            catch { return false; }
            finally { Marshal.FreeHGlobal(buf); }
        }
        return false;
    }

    /// <summary>读映像名并去掉 ".exe"，与 Process.ProcessName 口径一致。</summary>
    public static string ReadName(IntPtr namePtr, int nameChars)
    {
        if (namePtr == IntPtr.Zero || nameChars <= 0) return "";
        string s = Marshal.PtrToStringUni(namePtr, nameChars) ?? "";
        return s.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? s[..^4] : s;
    }

    [DllImport("ntdll.dll")]
    private static extern int NtQuerySystemInformation(int infoClass, IntPtr buffer, int length, out int returnLength);
}
