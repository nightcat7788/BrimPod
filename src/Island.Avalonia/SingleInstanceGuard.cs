using System.IO;

namespace Island.Avalonia;

/// <summary>
/// 跨平台单实例文件锁守卫（零 Avalonia UI 依赖，可由 Island.Tests 直接覆盖）。
/// 遵循 Fail-Closed 原则：无论是已被运行中实例持有（<paramref name="isContention"/> = true），
/// 还是目录权限/路径异常导致无法建锁（<paramref name="isContention"/> = false），一律返回 false 阻止多实例放行。
/// </summary>
internal static class SingleInstanceGuard
{
    public static bool TryAcquire(
        string? lockDirOverride,
        out FileStream? handle,
        out bool isContention,
        out string? error)
    {
        handle = null;
        isContention = false;
        error = null;

        string dir;
        try
        {
            dir = !string.IsNullOrWhiteSpace(lockDirOverride)
                ? lockDirOverride
                : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MyIsland");
            if (string.IsNullOrWhiteSpace(dir))
            {
                error = "LocalApplicationData path is empty.";
                return false;
            }
            Directory.CreateDirectory(dir);
            RestrictUnixOwner(dir, isDir: true);
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }

        string lockPath = Path.Combine(dir, "avalonia-instance.lock");
        try
        {
            var fs = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            RestrictUnixOwner(lockPath, isDir: false);
            handle = fs;
            return true;
        }
        catch (IOException ex)
        {
            // 目录已确认存在；若目标不是子目录则说明另一进程正持有独占文件锁
            bool isDir = false;
            try { isDir = Directory.Exists(lockPath); } catch { }
            isContention = !isDir;
            error = ex.Message;
            return false;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    internal static void RestrictUnixOwner(string path, bool isDir)
    {
        if (OperatingSystem.IsWindows()) return;
        try
        {
            var mode = isDir
                ? UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
                : UnixFileMode.UserRead | UnixFileMode.UserWrite;
            File.SetUnixFileMode(path, mode);
        }
        catch { }
    }
}
