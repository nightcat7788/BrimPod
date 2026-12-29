using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Security;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Xml.Linq;
using Microsoft.Win32;

namespace Island.App.Services;

/// <summary>开机自启模式。</summary>
public enum StartupMode
{
    Disabled = 0,
    StandardRunKey = 1,   // HKCU\...\Run（普通权限自启）
    AdminTask = 2,        // 计划任务 ONLOGON + HighestAvailable（管理员免 UAC 弹窗自启）
}

/// <summary>
/// 开机自启与免 UAC 管理员启动服务：
/// - 普通模式：写入 <c>HKCU\Software\Microsoft\Windows\CurrentVersion\Run</c>；
/// - 管理员免弹窗模式：通过任务计划程序 XML 注册 <c>ONLOGON + HighestAvailable</c>（关闭电池禁启/断电强杀与 72h 限时，进程正常优先级）；
/// - 安全红线：仅当目标目录具备严格的「仅 SYSTEM / Administrators 可写」NTFS ACL 时才允许注册或触发高权限计划任务，杜绝本地提权通道。
/// </summary>
public static class StartupService
{
    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string RunValueName = "BrimPod";
    private const string LegacyRunValueName = "MyIsland";
    public const string TaskName = "BrimPod-AutoStart";
    public const string LegacyTaskName = "MyIsland-AutoStart";

    private const string SystemSid = "S-1-5-18";
    private const string BuiltinAdminsSid = "S-1-5-32-544";
    private const string BuiltinUsersSid = "S-1-5-32-545";
    private const string CreatorOwnerSid = "S-1-3-0";
    private const string TrustedInstallerSid = "S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464";

    private const FileSystemRights DangerousWriteMask =
        FileSystemRights.WriteData |
        FileSystemRights.AppendData |
        FileSystemRights.WriteExtendedAttributes |
        FileSystemRights.WriteAttributes |
        FileSystemRights.Delete |
        FileSystemRights.DeleteSubdirectoriesAndFiles |
        FileSystemRights.ChangePermissions |
        FileSystemRights.TakeOwnership;

    // GENERIC_ALL (0x10000000) | GENERIC_WRITE (0x40000000)
    private const int RawGenericWriteMask = unchecked((int)(0x10000000u | 0x40000000u));

    // 父目录可重命名/删除子项/改权限/夺取所有权时，普通权限进程无需 UAC 即可整体调包路径劫持高权限计划任务
    private const FileSystemRights AncestorHijackMask =
        FileSystemRights.Delete |
        FileSystemRights.DeleteSubdirectoriesAndFiles |
        FileSystemRights.ChangePermissions |
        FileSystemRights.TakeOwnership;

    // GENERIC_ALL (0x10000000) | GENERIC_WRITE (0x40000000) | DELETE (0x00010000)
    private const int RawAncestorHijackMask = unchecked((int)(0x10000000u | 0x40000000u | 0x00010000u));

    public static string? ExePath => ResolveExePath();

    private static string? ResolveExePath()
    {
        // 严格依据当前进程或程序基准目录，不信任用户可任意注入的 ISLAND_DIR 环境变量用于持久化开机自启
        string? main = Environment.ProcessPath;
        if (string.IsNullOrEmpty(main))
        {
            try { main = Process.GetCurrentProcess().MainModule?.FileName; } catch { }
        }
        if (!string.IsNullOrEmpty(main) &&
            (string.Equals(Path.GetFileNameWithoutExtension(main), "BrimPod", StringComparison.OrdinalIgnoreCase)
             || string.Equals(Path.GetFileNameWithoutExtension(main), "Island.App", StringComparison.OrdinalIgnoreCase)))
        {
            return Path.GetFullPath(main);
        }

        string guess = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "BrimPod.exe"));
        if (File.Exists(guess)) return guess;
        string legacy = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "Island.App.exe"));
        return File.Exists(legacy) ? legacy : null;
    }

    /// <summary>探测当前实际生效的自启模式（精确区分「管理员计划任务」与「普通注册表自启」）。</summary>
    public static StartupMode GetMode()
    {
        if (TryGetValidAdminTaskCommand(out _, out _))
            return StartupMode.AdminTask;
        if (RunKeyExists())
            return StartupMode.StandardRunKey;
        return StartupMode.Disabled;
    }

    /// <summary>切换到指定的自启模式；返回 null 表示成功，否则返回具体失败说明（绝不静默降级欺骗用户）。</summary>
    public static string? SetMode(StartupMode mode, bool elevated)
    {
        try
        {
            return mode switch
            {
                StartupMode.Disabled => DisableAll(elevated),
                StartupMode.StandardRunKey => EnableStandardRunKey(elevated),
                StartupMode.AdminTask => EnableAdminTask(elevated),
                _ => "未知的自启模式",
            };
        }
        catch (Exception ex)
        {
            return ex.Message;
        }
    }

    /// <summary>
    /// 当用户手动双击桌面/开始菜单图标（非提权启动）且已开启「管理员自启」时，
    /// 若当前 exe 已被高权限计划任务绑定且目录受管理员 ACL 保护，直接通过计划任务免 UAC 拉起管理员实例。
    /// </summary>
    public static bool TryLaunchCurrentExeViaAdminTask()
    {
        try
        {
            if (!MayTaskExistInRegistryCache(TaskName) && !MayTaskExistInRegistryCache(LegacyTaskName))
                return false;
            string? exe = ExePath;
            if (string.IsNullOrEmpty(exe) || !File.Exists(exe)) return false;
            if (!TryGetValidAdminTaskCommand(out string? taskExe, out string activeTask) || string.IsNullOrEmpty(taskExe))
                return false;
            if (!string.Equals(Path.GetFullPath(taskExe), Path.GetFullPath(exe), StringComparison.OrdinalIgnoreCase))
                return false;

            var (code, _, _) = RunSchtasks($"/Run /TN \"{activeTask}\"");
            return code == 0;
        }
        catch
        {
            return false;
        }
    }

    // ---------- 目录安全校验与独立应用目录 ACL 加固 ----------

    public static bool IsUnderProgramFiles(string exePath)
    {
        try
        {
            string full = Path.GetFullPath(exePath);
            string pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            string pf86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
            if (!string.IsNullOrEmpty(pf) && full.StartsWith(EnsureTrailingSeparator(pf), StringComparison.OrdinalIgnoreCase))
                return true;
            if (!string.IsNullOrEmpty(pf86) && full.StartsWith(EnsureTrailingSeparator(pf86), StringComparison.OrdinalIgnoreCase))
                return true;
        }
        catch { }
        return false;
    }

    /// <summary>校验目标可执行文件、同目录动态库、所在目录及整条祖先路径是否均具备防调包保护（无重解析点、Owner 与写权限均仅限管理员/系统）。</summary>
    public static bool IsAdminProtectedLocation(string exePath)
    {
        try
        {
            string full = Path.GetFullPath(exePath);
            string? dir = Path.GetDirectoryName(full);
            if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) return false;
            if (!HasAdminOnlyWriteAcl(dir)) return false;
            if (!HasProtectedAncestors(dir)) return false;
            if (File.Exists(full))
            {
                if ((File.GetAttributes(full) & FileAttributes.ReparsePoint) != 0) return false;
                if (!HasAdminOnlyWriteFileAcl(full)) return false;
            }
            var dirs = new Stack<string>();
            dirs.Push(dir);
            while (dirs.Count > 0)
            {
                string curDir = dirs.Pop();
                foreach (string sub in Directory.EnumerateDirectories(curDir))
                {
                    if ((File.GetAttributes(sub) & FileAttributes.ReparsePoint) != 0) return false;
                    dirs.Push(sub);
                }
                foreach (string f in Directory.EnumerateFiles(curDir))
                {
                    string name = Path.GetFileName(f);
                    string ext = Path.GetExtension(f);
                    bool sensitive = ext.Equals(".exe", StringComparison.OrdinalIgnoreCase)
                        || ext.Equals(".dll", StringComparison.OrdinalIgnoreCase)
                        || ext.Equals(".sys", StringComparison.OrdinalIgnoreCase)
                        || name.EndsWith(".deps.json", StringComparison.OrdinalIgnoreCase)
                        || name.EndsWith(".runtimeconfig.json", StringComparison.OrdinalIgnoreCase);
                    if (!sensitive) continue;
                    if ((File.GetAttributes(f) & FileAttributes.ReparsePoint) != 0) return false;
                    if (!HasAdminOnlyWriteFileAcl(f)) return false;
                }
            }
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// 逐级向上校验直到盘符根目录：禁止任何目录联接/符号链接（ReparsePoint），
    /// 且禁止任何祖先目录对非 SYSTEM/Administrators/TrustedInstaller 授予实际生效的删除、重命名或改权限 ACE。
    /// </summary>
    public static bool HasProtectedAncestors(string? directoryPath)
    {
        if (string.IsNullOrWhiteSpace(directoryPath)) return false;
        try
        {
            string? cur = Path.GetFullPath(directoryPath);
            while (!string.IsNullOrEmpty(cur))
            {
                var di = new DirectoryInfo(cur);
                if (!di.Exists) return false;
                if ((di.Attributes & FileAttributes.ReparsePoint) != 0) return false;
                var sec = di.GetAccessControl(AccessControlSections.Access | AccessControlSections.Owner);
                if (!IsTrustedOwnerSid(sec.GetOwner(typeof(SecurityIdentifier)))) return false;
                var rules = sec.GetAccessRules(includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier));
                if (!ValidateAncestorNoHijack(rules)) return false;

                string? root = Path.GetPathRoot(cur);
                if (!string.IsNullOrEmpty(root) &&
                    string.Equals(TrimTrailingSeparator(cur), TrimTrailingSeparator(root), StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
                cur = Path.GetDirectoryName(TrimTrailingSeparator(cur));
            }
            return false;
        }
        catch
        {
            return false;
        }
    }

    private static bool ValidateAncestorNoHijack(AuthorizationRuleCollection rules)
    {
        foreach (AuthorizationRule raw in rules)
        {
            if (raw is not FileSystemAccessRule rule) continue;
            if (rule.AccessControlType != AccessControlType.Allow) continue;
            // InheritOnly 仅作用于未来新建的子项（如盘符根 C:\ 的 Authenticated Users InheritOnly 规则），不赋予当前祖先目录本身的删除/重命名权
            if ((rule.PropagationFlags & PropagationFlags.InheritOnly) != 0) continue;

            bool canHijack = (rule.FileSystemRights & AncestorHijackMask) != 0
                || ((int)rule.FileSystemRights & RawAncestorHijackMask) != 0;
            if (!canHijack) continue;

            string sid = (rule.IdentityReference as SecurityIdentifier)?.Value ?? "";
            if (!IsTrustedElevatedWriterSid(sid, PropagationFlags.None))
                return false;
        }
        return true;
    }

    /// <summary>检查目录 Owner 与 DACL 是否均受管理员/系统独占保护（无重解析点、无普通用户写权限或 WRITE_DAC 所有权）。</summary>
    public static bool HasAdminOnlyWriteAcl(string directoryPath)
    {
        try
        {
            var di = new DirectoryInfo(directoryPath);
            return di.Exists && (di.Attributes & FileAttributes.ReparsePoint) == 0
                && IsAdminOnlyWriteSecurity(di.GetAccessControl(AccessControlSections.Access | AccessControlSections.Owner));
        }
        catch { return false; }
    }

    public static bool HasAdminOnlyWriteFileAcl(string filePath)
    {
        try
        {
            var fi = new FileInfo(filePath);
            return fi.Exists && (fi.Attributes & FileAttributes.ReparsePoint) == 0
                && IsAdminOnlyWriteSecurity(fi.GetAccessControl(AccessControlSections.Access | AccessControlSections.Owner));
        }
        catch { return false; }
    }

    private static bool IsAdminOnlyWriteSecurity(FileSystemSecurity security)
        => IsTrustedOwnerSid(security.GetOwner(typeof(SecurityIdentifier)))
           && ValidateSecurityRulesAdminOnlyWrite(
               security.GetAccessRules(includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier)));

    private static bool IsTrustedOwnerSid(IdentityReference? owner)
    {
        string sid = (owner as SecurityIdentifier)?.Value ?? "";
        return string.Equals(sid, SystemSid, StringComparison.OrdinalIgnoreCase)
            || string.Equals(sid, BuiltinAdminsSid, StringComparison.OrdinalIgnoreCase)
            || string.Equals(sid, TrustedInstallerSid, StringComparison.OrdinalIgnoreCase);
    }

    private static bool ValidateSecurityRulesAdminOnlyWrite(AuthorizationRuleCollection rules)
    {
        bool hasAdminWrite = false;
        foreach (AuthorizationRule raw in rules)
        {
            if (raw is not FileSystemAccessRule rule) continue;
            if (rule.AccessControlType != AccessControlType.Allow) continue;

            bool hasWrite = (rule.FileSystemRights & DangerousWriteMask) != 0
                || ((int)rule.FileSystemRights & RawGenericWriteMask) != 0;
            if (!hasWrite) continue;

            string sid = (rule.IdentityReference as SecurityIdentifier)?.Value ?? "";
            if (IsTrustedElevatedWriterSid(sid, rule.PropagationFlags))
            {
                hasAdminWrite = true;
                continue;
            }
            return false;
        }
        return hasAdminWrite;
    }

    private static bool IsTrustedElevatedWriterSid(string sid, PropagationFlags propagation)
    {
        if (string.Equals(sid, SystemSid, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(sid, BuiltinAdminsSid, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(sid, TrustedInstallerSid, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
        // Program Files 默认带一条 InheritOnly 的 CREATOR OWNER GenericAll，仅作用于已获准新建的子项创建者
        if (string.Equals(sid, CreatorOwnerSid, StringComparison.OrdinalIgnoreCase) &&
            (propagation & PropagationFlags.InheritOnly) != 0)
        {
            return true;
        }
        return false;
    }

    /// <summary>
    /// 判断某个目录是否为专属于 MyIsland 的独立程序目录（绝不触碰系统特殊目录、用户数据目录 `%LOCALAPPDATA%\MyIsland` 或源码构建目录）。
    /// </summary>
    public static bool CanSafelyHardenAppDirectory(string? directoryPath)
    {
        if (string.IsNullOrWhiteSpace(directoryPath)) return false;
        try
        {
            string full = TrimTrailingSeparator(Path.GetFullPath(directoryPath));
            string? root = Path.GetPathRoot(full);
            if (!string.IsNullOrEmpty(root) &&
                string.Equals(full, TrimTrailingSeparator(root), StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            // 目录名本身必须包含 BrimPod 或 Island，防止误锁 Downloads / Desktop / Tools 根目录
            string leaf = Path.GetFileName(full);
            if (!leaf.Contains("BrimPod", StringComparison.OrdinalIgnoreCase) &&
                !leaf.Contains("Island", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            // 严禁锁定用户配置与日志目录 %LOCALAPPDATA%\MyIsland
            string userDataDir = TrimTrailingSeparator(Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MyIsland"));
            if (string.Equals(full, userDataDir, StringComparison.OrdinalIgnoreCase) ||
                full.StartsWith(EnsureTrailingSeparator(userDataDir), StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            // 严禁锁定任何系统/用户顶层特殊文件夹本身
            Environment.SpecialFolder[] forbiddenRoots =
            [
                Environment.SpecialFolder.UserProfile,
                Environment.SpecialFolder.Desktop,
                Environment.SpecialFolder.DesktopDirectory,
                Environment.SpecialFolder.MyDocuments,
                Environment.SpecialFolder.ApplicationData,
                Environment.SpecialFolder.LocalApplicationData,
                Environment.SpecialFolder.CommonApplicationData,
                Environment.SpecialFolder.Windows,
                Environment.SpecialFolder.System,
                Environment.SpecialFolder.ProgramFiles,
                Environment.SpecialFolder.ProgramFilesX86,
            ];
            foreach (var sf in forbiddenRoots)
            {
                string p = Environment.GetFolderPath(sf);
                if (!string.IsNullOrEmpty(p) &&
                    string.Equals(full, TrimTrailingSeparator(p), StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }
            }

            string userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (!string.IsNullOrEmpty(userProfile))
            {
                string downloads = TrimTrailingSeparator(Path.Combine(userProfile, "Downloads"));
                if (string.Equals(full, downloads, StringComparison.OrdinalIgnoreCase))
                    return false;
            }

            // 严禁锁定源码仓库构建输出目录（避免后续非管理员 dotnet build / publish 报权限拒绝）
            string? cursor = full;
            for (int depth = 0; depth < 5 && !string.IsNullOrEmpty(cursor); depth++)
            {
                if (File.Exists(Path.Combine(cursor, "Island.sln")) ||
                    File.Exists(Path.Combine(cursor, "Island.App.csproj")))
                {
                    return false;
                }
                cursor = Path.GetDirectoryName(cursor);
            }

            return true;
        }
        catch
        {
            return false;
        }
    }

    public static bool IsRunningAsAdmin()
    {
        if (!OperatingSystem.IsWindows()) return false;
        try
        {
            using var id = WindowsIdentity.GetCurrent();
            return new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch { return false; }
    }

    /// <summary>
    /// 解析更新包与更新脚本的暂存目录：
    /// 管理员模式下强制落入 %ProgramData%\BrimPod\updates 并加固为管理员独占写 ACL（拒绝重解析点）；
    /// 非管理员模式保持 %LOCALAPPDATA%\MyIsland\updates。
    /// </summary>
    internal static string? ResolveUpdateStagingDirectory(out string? error, string? localAppDataOverride = null)
    {
        error = null;
        try
        {
            if (!IsRunningAsAdmin())
            {
                string baseLocal = !string.IsNullOrWhiteSpace(localAppDataOverride)
                    ? localAppDataOverride
                    : Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                string userDir = Path.Combine(baseLocal, "MyIsland", "updates");
                Directory.CreateDirectory(userDir);
                if ((File.GetAttributes(userDir) & FileAttributes.ReparsePoint) != 0)
                {
                    error = "更新目录包含重解析点，已拒绝";
                    return null;
                }
                return userDir;
            }

            string progData = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
            string rootDir = Path.Combine(progData, "BrimPod");
            string updDir = Path.Combine(rootDir, "updates");

            if (Directory.Exists(rootDir) && (File.GetAttributes(rootDir) & FileAttributes.ReparsePoint) != 0)
            {
                error = "管理员更新根目录是符号链接或联接点，已拒绝";
                return null;
            }
            if (Directory.Exists(updDir) && (File.GetAttributes(updDir) & FileAttributes.ReparsePoint) != 0)
            {
                error = "管理员更新子目录是符号链接或联接点，已拒绝";
                return null;
            }

            Directory.CreateDirectory(updDir);
            if (!TryHardenAppDirectoryAcl(rootDir, out error) || !HasAdminOnlyWriteAcl(updDir))
            {
                error ??= "无法为管理员更新目录设置独占写权限";
                return null;
            }
            return updDir;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return null;
        }
    }

    /// <summary>
    /// 管理员模式下将更新脚本迁入 %ProgramData%\BrimPod\updates 并收紧文件 ACL；非管理员直接返回原路径。
    /// </summary>
    internal static string? StageUpdateScriptForAdmin(string generatedScriptPath, out string? error)
    {
        error = null;
        try
        {
            if (string.IsNullOrWhiteSpace(generatedScriptPath) || !File.Exists(generatedScriptPath))
            {
                error = "更新脚本不存在";
                return null;
            }
            if ((File.GetAttributes(generatedScriptPath) & FileAttributes.ReparsePoint) != 0)
            {
                error = "更新脚本是符号链接，已拒绝";
                return null;
            }
            if (!IsRunningAsAdmin())
                return generatedScriptPath;

            string? updDir = ResolveUpdateStagingDirectory(out error);
            if (string.IsNullOrEmpty(updDir)) return null;

            string fullSrc = Path.GetFullPath(generatedScriptPath);
            string fullDest = Path.GetFullPath(Path.Combine(updDir, Path.GetFileName(generatedScriptPath)));
            // 管理员模式下严禁接受来自受保护更新目录之外的脚本（堵死 %LOCALAPPDATA% TOCTOU 窗口），
            // 且对已在 updDir 内的脚本仅执行幂等 ACL 加固与复核（严禁自删）
            if (!string.Equals(fullSrc, fullDest, StringComparison.OrdinalIgnoreCase))
            {
                error = "管理员模式拒绝执行受保护更新目录之外的脚本";
                return null;
            }

            if (!TryHardenAppDirectoryAcl(updDir, out error) || !HasAdminOnlyWriteFileAcl(fullDest))
            {
                error ??= "无法加固管理员更新脚本 ACL";
                return null;
            }
            return fullDest;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return null;
        }
    }

    internal static string? ComputeFileSha256(string path)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return null;
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) return null;
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            byte[] hash = System.Security.Cryptography.SHA256.HashData(fs);
            return Convert.ToHexString(hash).ToLowerInvariant();
        }
        catch
        {
            return null;
        }
    }

    internal static bool TryHardenAppDirectoryAcl(string directoryPath, out string? error)
    {
        error = null;
        try
        {
            var di = new DirectoryInfo(directoryPath);
            if ((di.Attributes & FileAttributes.ReparsePoint) != 0)
            {
                error = "程序目录是符号链接或联接点，拒绝加固";
                return false;
            }
            var sec = new DirectorySecurity();
            var systemSid = new SecurityIdentifier(SystemSid);
            var adminsSid = new SecurityIdentifier(BuiltinAdminsSid);
            var usersSid = new SecurityIdentifier(BuiltinUsersSid);
            const InheritanceFlags inherit = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;

            sec.SetOwner(adminsSid);
            sec.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
            sec.AddAccessRule(new FileSystemAccessRule(systemSid, FileSystemRights.FullControl, inherit, PropagationFlags.None, AccessControlType.Allow));
            sec.AddAccessRule(new FileSystemAccessRule(adminsSid, FileSystemRights.FullControl, inherit, PropagationFlags.None, AccessControlType.Allow));
            sec.AddAccessRule(new FileSystemAccessRule(usersSid, FileSystemRights.ReadAndExecute | FileSystemRights.Synchronize, inherit, PropagationFlags.None, AccessControlType.Allow));
            di.SetAccessControl(sec);

            // 递归接管所有子目录与文件（含 BrimPod.exe 及全部 .dll）的 Owner 为 Administrators 并清除显式非管理员 ACE，
            // 防止原解压普通用户凭文件 Owner 隐式持有的 WRITE_DAC 自行恢复写权限（本地提权）。
            foreach (string subDir in Directory.EnumerateDirectories(directoryPath, "*", SearchOption.AllDirectories))
            {
                var sdi = new DirectoryInfo(subDir);
                if ((sdi.Attributes & FileAttributes.ReparsePoint) != 0)
                {
                    error = "程序子目录包含重解析点，拒绝加固";
                    return false;
                }
                var dsec = sdi.GetAccessControl(AccessControlSections.Access | AccessControlSections.Owner);
                dsec.SetOwner(adminsSid);
                ClearExplicitRulesAndEnableInheritance(dsec);
                sdi.SetAccessControl(dsec);
            }

            foreach (string file in Directory.EnumerateFiles(directoryPath, "*", SearchOption.AllDirectories))
            {
                var fi = new FileInfo(file);
                if ((fi.Attributes & FileAttributes.ReparsePoint) != 0)
                {
                    error = "程序目录内包含符号链接文件，拒绝加固";
                    return false;
                }
                var fsec = fi.GetAccessControl(AccessControlSections.Access | AccessControlSections.Owner);
                fsec.SetOwner(adminsSid);
                ClearExplicitRulesAndEnableInheritance(fsec);
                fi.SetAccessControl(fsec);
            }
            return HasAdminOnlyWriteAcl(directoryPath);
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    private static void TryRestoreInheritedAclIfCustomDir(string? exePath)
    {
        if (string.IsNullOrEmpty(exePath) || IsUnderProgramFiles(exePath)) return;
        try
        {
            string? dir = Path.GetDirectoryName(Path.GetFullPath(exePath));
            if (!CanSafelyHardenAppDirectory(dir)) return;
            var di = new DirectoryInfo(dir!);
            if (!di.Exists) return;
            var sec = di.GetAccessControl(AccessControlSections.Access);
            ClearExplicitRulesAndEnableInheritance(sec);
            di.SetAccessControl(sec);
        }
        catch { }
    }

    private static void ClearExplicitRulesAndEnableInheritance(FileSystemSecurity sec)
    {
        sec.SetAccessRuleProtection(isProtected: false, preserveInheritance: true);
        foreach (AuthorizationRule raw in sec.GetAccessRules(includeExplicit: true, includeInherited: false, typeof(SecurityIdentifier)))
        {
            if (raw is FileSystemAccessRule explicitRule)
                sec.RemoveAccessRuleSpecific(explicitRule);
        }
    }

    private static string EnsureTrailingSeparator(string p)
        => p.EndsWith(Path.DirectorySeparatorChar) ? p : p + Path.DirectorySeparatorChar;

    private static string TrimTrailingSeparator(string p)
        => p.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

    // ---------- 模式切换核心 ----------

    private static string? DisableAll(bool elevated)
    {
        TryDeleteRunValue();
        if (!TaskExistsRaw()) return null;

        if (!elevated)
            return RunSelfElevatedForMode("disabled");

        string? err = DeleteTask();
        if (err is null) TryRestoreInheritedAclIfCustomDir(ExePath);
        return err;
    }

    private static string? EnableStandardRunKey(bool elevated)
    {
        if (TaskExistsRaw())
        {
            if (!elevated)
            {
                string? helperErr = RunSelfElevatedForMode("standard");
                if (helperErr is not null) return helperErr;
                return SetRunKeyCore(true);
            }
            string? delErr = DeleteTask();
            if (delErr is not null) return delErr;
            TryRestoreInheritedAclIfCustomDir(ExePath);
        }
        return SetRunKeyCore(true);
    }

    private static string? EnableAdminTask(bool elevated)
    {
        if (!elevated)
            return "需要管理员权限才能创建免 UAC 弹窗的开机自启计划任务";

        string? exe = ExePath;
        if (exe is null)
            return "无法确定自启程序路径（当前不是以 BrimPod.exe 方式运行），未创建计划任务";
        if (!File.Exists(exe))
            return $"自启程序不存在：{exe}，未创建计划任务";

        string? dir = Path.GetDirectoryName(exe);
        if (string.IsNullOrEmpty(dir))
            return "无法解析程序所在目录";

        if (!IsAdminProtectedLocation(exe))
        {
            string? parentDir = Path.GetDirectoryName(TrimTrailingSeparator(dir));
            if (!CanSafelyHardenAppDirectory(dir) || !HasProtectedAncestors(parentDir))
            {
                return "当前所在父目录允许普通权限重命名或替换（如桌面/下载/普通用户子目录），为防止本地提权，请使用安装包安装到 Program Files，或将便携版放到盘符根目录下的独立 BrimPod 文件夹（如 C:\\BrimPod）后再开启管理员自启";
            }
            if (!TryHardenAppDirectoryAcl(dir, out string? aclErr) || !IsAdminProtectedLocation(exe))
            {
                return "加固程序目录管理员权限失败" + (string.IsNullOrWhiteSpace(aclErr) ? "" : $"：{aclErr}");
            }
        }

        string? userSid = null;
        try { userSid = WindowsIdentity.GetCurrent().User?.Value; } catch { }
        string xml = BuildTaskXml(exe, userSid);

        // 临时任务 XML 直接写入已通过 IsAdminProtectedLocation 校验的受保护程序目录内，
        // 彻底消除写往 %LOCALAPPDATA% 后被普通权限进程 TOCTOU 抢写替换 <Command> 的提权窗口。
        string xmlPath = Path.Combine(dir, $".autostart-{Guid.NewGuid():N}.xml");
        try
        {
            File.WriteAllText(xmlPath, xml, Encoding.Unicode);
            var (code, _, err) = RunSchtasks($"/Create /TN \"{TaskName}\" /XML \"{xmlPath}\" /F");
            if (code != 0)
                return string.IsNullOrWhiteSpace(err) ? "创建管理员开机自启计划任务失败" : err.Trim();
        }
        finally
        {
            try { if (File.Exists(xmlPath)) File.Delete(xmlPath); } catch { }
        }

        // 计划任务建好后移除 HKCU Run 键与旧版 MyIsland-AutoStart 计划任务，避免开机重复拉起两份实例
        TryDeleteRunValue();
        DeleteNamedTask(LegacyTaskName);
        return null;
    }

    private static string? RunSelfElevatedForMode(string modeArg)
    {
        string? exe = ExePath;
        if (string.IsNullOrEmpty(exe) || !File.Exists(exe))
            return "找不到 BrimPod.exe，请以管理员身份运行后再操作";
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = exe,
                Arguments = $"--set-startup-mode {modeArg}",
                UseShellExecute = true,
                Verb = "runas",
                CreateNoWindow = true,
            };
            using var p = Process.Start(psi);
            if (p is null) return "未授予管理员权限";
            if (!p.WaitForExit(15000)) return "修改计划任务超时";
            return p.ExitCode == 0 ? null : "修改计划任务失败";
        }
        catch
        {
            return "已取消 UAC 管理员授权";
        }
    }

    // ---------- 任务计划程序 XML 构建与解析 ----------

    public static string BuildTaskXml(string exePath, string? userSid)
    {
        string fullExe = Path.GetFullPath(exePath);
        string workDir = Path.GetDirectoryName(fullExe) ?? AppContext.BaseDirectory;
        string escapedExe = SecurityElement.Escape(fullExe) ?? fullExe;
        string escapedDir = SecurityElement.Escape(workDir) ?? workDir;

        bool validUserSid = !string.IsNullOrWhiteSpace(userSid)
            && !string.Equals(userSid, SystemSid, StringComparison.OrdinalIgnoreCase);
        string escapedSid = validUserSid ? (SecurityElement.Escape(userSid!.Trim()) ?? "") : "";

        string triggerUser = validUserSid ? $"\n      <UserId>{escapedSid}</UserId>" : "";
        string principalBody = validUserSid
            ? $"<UserId>{escapedSid}</UserId>\n      <LogonType>InteractiveToken</LogonType>"
            : $"<GroupId>{BuiltinAdminsSid}</GroupId>";

        // Priority=4：NORMAL_PRIORITY_CLASS + 正常 I/O 与内存优先级（避免计划任务默认的 Priority=7 导致 UI 动画降级掉帧）
        // DisallowStartIfOnBatteries=false / StopIfGoingOnBatteries=false / ExecutionTimeLimit=PT0S：
        // 修复笔记本使用电池开机不自启、拔掉电源被强杀、运行满 72 小时被强杀三大经典问题
        return $"""
            <?xml version="1.0" encoding="UTF-16"?>
            <Task version="1.2" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
              <RegistrationInfo>
                <Author>BrimPod</Author>
                <Description>BrimPod UAC-free Administrator Auto-Start at Login</Description>
              </RegistrationInfo>
              <Triggers>
                <LogonTrigger>
                  <Enabled>true</Enabled>{triggerUser}
                </LogonTrigger>
              </Triggers>
              <Principals>
                <Principal id="Author">
                  {principalBody}
                  <RunLevel>HighestAvailable</RunLevel>
                </Principal>
              </Principals>
              <Settings>
                <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>
                <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>
                <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>
                <AllowHardTerminate>true</AllowHardTerminate>
                <StartWhenAvailable>true</StartWhenAvailable>
                <RunOnlyIfNetworkAvailable>false</RunOnlyIfNetworkAvailable>
                <IdleSettings>
                  <StopOnIdleEnd>false</StopOnIdleEnd>
                  <RestartOnIdle>false</RestartOnIdle>
                </IdleSettings>
                <AllowStartOnDemand>true</AllowStartOnDemand>
                <Enabled>true</Enabled>
                <Hidden>false</Hidden>
                <RunOnlyIfIdle>false</RunOnlyIfIdle>
                <WakeToRun>false</WakeToRun>
                <ExecutionTimeLimit>PT0S</ExecutionTimeLimit>
                <Priority>4</Priority>
              </Settings>
              <Actions Context="Author">
                <Exec>
                  <Command>"{escapedExe}"</Command>
                  <WorkingDirectory>{escapedDir}</WorkingDirectory>
                </Exec>
              </Actions>
            </Task>
            """;
    }

    public static bool TryParseTaskXml(string xml, out bool enabled, out string? commandPath)
    {
        enabled = false;
        commandPath = null;
        if (string.IsNullOrWhiteSpace(xml)) return false;

        try
        {
            int start = xml.IndexOf("<Task", StringComparison.OrdinalIgnoreCase);
            if (start > 0) xml = xml[start..];

            var doc = XDocument.Parse(xml);
            var root = doc.Root;
            if (root is null) return false;
            XNamespace ns = root.Name.Namespace;

            var settingsEl = root.Element(ns + "Settings");
            string? enabledVal = settingsEl?.Element(ns + "Enabled")?.Value?.Trim();
            enabled = enabledVal is null || !string.Equals(enabledVal, "false", StringComparison.OrdinalIgnoreCase);

            string? rawCmd = root.Element(ns + "Actions")
                ?.Element(ns + "Exec")
                ?.Element(ns + "Command")
                ?.Value;
            if (string.IsNullOrWhiteSpace(rawCmd)) return false;
            string trimmed = rawCmd.Trim();
            commandPath = trimmed[0] == '"' ? ExtractExePath(trimmed) : trimmed;
            return !string.IsNullOrEmpty(commandPath);
        }
        catch
        {
            return false;
        }
    }

    private static bool TaskExistsRaw()
        => NamedTaskExistsRaw(TaskName) || NamedTaskExistsRaw(LegacyTaskName);

    private static bool MayTaskExistInRegistryCache(string name)
    {
        try
        {
            using var treeRoot = Registry.LocalMachine.OpenSubKey(
                @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Schedule\TaskCache\Tree", writable: false);
            if (treeRoot is null) return true;
            using var taskKey = treeRoot.OpenSubKey(name, writable: false);
            return taskKey is not null;
        }
        catch
        {
            return true;
        }
    }

    private static bool NamedTaskExistsRaw(string name)
    {
        if (!MayTaskExistInRegistryCache(name)) return false;
        var (code, output, _) = RunSchtasks($"/Query /TN \"{name}\"");
        return code == 0 && output.Contains(name, StringComparison.OrdinalIgnoreCase);
    }

    private static bool TryGetValidAdminTaskCommand(out string? commandPath, out string activeTaskName)
    {
        if (TryQueryTaskCommand(TaskName, out commandPath))
        {
            activeTaskName = TaskName;
            return true;
        }
        if (TryQueryTaskCommand(LegacyTaskName, out commandPath))
        {
            activeTaskName = LegacyTaskName;
            return true;
        }
        activeTaskName = "";
        return false;
    }

    private static bool TryQueryTaskCommand(string name, out string? commandPath)
    {
        commandPath = null;
        if (!MayTaskExistInRegistryCache(name)) return false;
        var (code, output, _) = RunSchtasks($"/Query /TN \"{name}\" /XML");
        if (code != 0 || string.IsNullOrWhiteSpace(output)) return false;
        if (!TryParseTaskXml(output, out bool enabled, out string? path) || !enabled || string.IsNullOrEmpty(path))
            return false;
        if (!File.Exists(path) || !IsAdminProtectedLocation(path)) return false;
        commandPath = path;
        return true;
    }

    private static void DeleteNamedTask(string name)
    {
        if (!NamedTaskExistsRaw(name)) return;
        _ = RunSchtasks($"/Delete /TN \"{name}\" /F");
    }

    private static string? DeleteTask()
    {
        string? err1 = DeleteTaskCore(TaskName);
        string? err2 = DeleteTaskCore(LegacyTaskName);
        return err1 ?? err2;
    }

    private static string? DeleteTaskCore(string name)
    {
        if (!NamedTaskExistsRaw(name)) return null;

        var (code, _, err) = RunSchtasks($"/Delete /TN \"{name}\" /F");
        if (code == 0) return null;
        return string.IsNullOrWhiteSpace(err)
            ? Island.Core.Monitoring.I18n.T("删除已存在的计划任务失败（请以管理员身份运行后再操作）")
            : err.Trim();
    }

    // ---------- HKCU Run 键 ----------

    private static bool RunKeyExists()
    {
        using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: false);
        if (key is null) return false;
        foreach (string valName in new[] { RunValueName, LegacyRunValueName })
        {
            if (key.GetValue(valName) is not string s || s.Length == 0) continue;
            string? path = ExtractExePath(s);
            if (path is not null && File.Exists(path)) return true;
        }
        return false;
    }

    public static string? ExtractExePath(string value)
    {
        string s = value.Trim();
        if (s.Length == 0) return null;
        if (s[0] == '"')
        {
            int endQuote = s.IndexOf('"', 1);
            if (endQuote <= 1) return null;
            string quoted = s.Substring(1, endQuote - 1).Trim();
            return quoted.Length == 0 ? null : quoted;
        }
        if (File.Exists(s)) return s;
        int sp = s.IndexOf(' ');
        if (sp > 0) s = s.Substring(0, sp);
        return s.Length == 0 ? null : s;
    }

    private static void TryDeleteRunValue()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: true);
            key?.DeleteValue(RunValueName, throwOnMissingValue: false);
            key?.DeleteValue(LegacyRunValueName, throwOnMissingValue: false);
        }
        catch { }
    }

    private static string? SetRunKeyCore(bool enabled)
    {
        using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: true);
        if (key is null) return "无法打开注册表 Run 键";
        key.DeleteValue(LegacyRunValueName, throwOnMissingValue: false);
        if (!enabled)
        {
            key.DeleteValue(RunValueName, throwOnMissingValue: false);
            return null;
        }
        string? exe = ExePath;
        if (exe is null)
            return "无法确定自启程序路径（当前不是以 BrimPod.exe 方式运行），未写入开机自启";
        if (!File.Exists(exe))
            return $"自启程序不存在：{exe}，未写入开机自启";
        key.SetValue(RunValueName, $"\"{exe}\"");
        return null;
    }

    private static (int Code, string Output, string Error) RunSchtasks(string args)
    {
        string schtasks = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "schtasks.exe");
        var r = Island.Core.Monitoring.ProcessRunner.Run(
            schtasks, args, timeoutMs: 10_000, useLocalCodePage: true, useOemCodePage: true);
        return (r.ExitCode, r.Output, r.Error);
    }
}
