using System.IO;
using Island.App.Services;

namespace Island.Tests;

internal static class StartupServiceTests
{
    public static void Run(Action<string, bool> check)
    {
        string targetExe = @"C:\Program Files\BrimPod & Tools\BrimPod.exe";
        string xml = StartupService.BuildTaskXml(targetExe, "S-1-5-21-1000-2000-3000-1001");

        check("管理员自启任务 XML 使用 HighestAvailable 最高权限",
            xml.Contains("<RunLevel>HighestAvailable</RunLevel>", StringComparison.Ordinal));
        check("管理员自启任务 XML 关闭电池禁启与断电强杀并取消 72h 限时",
            xml.Contains("<DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>", StringComparison.Ordinal)
            && xml.Contains("<StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>", StringComparison.Ordinal)
            && xml.Contains("<ExecutionTimeLimit>PT0S</ExecutionTimeLimit>", StringComparison.Ordinal)
            && xml.Contains("<Priority>4</Priority>", StringComparison.Ordinal));
        check("管理员自启任务 XML 正确转义路径中的特殊字符并能无损往返解析",
            StartupService.TryParseTaskXml(xml, out bool enabled, out string? parsedPath)
            && enabled
            && string.Equals(parsedPath, Path.GetFullPath(targetExe), StringComparison.OrdinalIgnoreCase));

        string sysXml = StartupService.BuildTaskXml(@"C:\Program Files\BrimPod\BrimPod.exe", "S-1-5-18");
        check("SYSTEM 上下文生成任务 XML 时自动回退至 Administrators 组触发",
            sysXml.Contains("<GroupId>S-1-5-32-544</GroupId>", StringComparison.Ordinal));

        string disabledXml = xml.Replace(
            "<AllowStartOnDemand>true</AllowStartOnDemand>\n    <Enabled>true</Enabled>",
            "<AllowStartOnDemand>true</AllowStartOnDemand>\n    <Enabled>false</Enabled>",
            StringComparison.Ordinal)
            .Replace(
            "<AllowStartOnDemand>true</AllowStartOnDemand>\r\n    <Enabled>true</Enabled>",
            "<AllowStartOnDemand>true</AllowStartOnDemand>\r\n    <Enabled>false</Enabled>",
            StringComparison.Ordinal);
        check("被禁用的计划任务 XML 解析后识别为 enabled=false",
            StartupService.TryParseTaskXml(disabledXml, out bool disEnabled, out _) && !disEnabled);

        if (OperatingSystem.IsWindows())
        {
            string pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            string userConfigDir = Path.Combine(localAppData, "MyIsland");
            string dedicatedPortableDir = @"D:\Tools\MyIsland-Portable";
            string downloadsDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");

            if (!string.IsNullOrEmpty(pf) && Directory.Exists(pf))
            {
                check("Program Files 目录通过仅管理员可写 ACL 与祖先防劫持校验",
                    StartupService.HasAdminOnlyWriteAcl(pf)
                    && StartupService.HasProtectedAncestors(pf));
            }
            if (!string.IsNullOrEmpty(localAppData) && Directory.Exists(localAppData))
            {
                check("普通用户 LocalAppData 目录不通过管理员独占写 ACL 校验",
                    !StartupService.HasAdminOnlyWriteAcl(localAppData)
                    && !StartupService.HasProtectedAncestors(localAppData));
            }

            string writableParent = Path.Combine(Path.GetTempPath(), "BrimPod-Audit-" + Guid.NewGuid().ToString("N")[..8]);
            string childDir = Path.Combine(writableParent, "BrimPod");
            try
            {
                Directory.CreateDirectory(childDir);
                check("普通用户可写父目录下的子目录拒绝通过祖先防调包校验（防重命名父目录提权）",
                    !StartupService.HasProtectedAncestors(writableParent)
                    && !StartupService.IsAdminProtectedLocation(Path.Combine(childDir, "BrimPod.exe"))
                    && !StartupService.IsAdminProtectedLocation(Path.Combine(childDir, "Island.App.exe")));
            }
            finally
            {
                try { if (Directory.Exists(writableParent)) Directory.Delete(writableParent, recursive: true); } catch { }
            }

            check("严禁对用户配置目录 %LOCALAPPDATA%\\MyIsland 执行目录 ACL 锁定",
                !StartupService.CanSafelyHardenAppDirectory(userConfigDir));
            check("严禁对公共 Downloads 目录或盘符根目录执行目录 ACL 锁定",
                !StartupService.CanSafelyHardenAppDirectory(downloadsDir)
                && !StartupService.CanSafelyHardenAppDirectory(@"C:\"));
            check("允许对独立命名的便携版目录执行目录 ACL 加固",
                StartupService.CanSafelyHardenAppDirectory(dedicatedPortableDir));

            const string samplePlanCn = "电源方案 GUID: 381b4222-f694-41f0-9685-ff5bb260df2e  (平衡) *";
            int gbkLen = Island.Core.Monitoring.ProcessRunner.WideCharToMultiByte(936, 0, samplePlanCn, samplePlanCn.Length, null, 0, IntPtr.Zero, IntPtr.Zero);
            bool gbkOk = gbkLen <= 0;
            if (gbkLen > 0)
            {
                byte[] gbkBytes = new byte[gbkLen];
                Island.Core.Monitoring.ProcessRunner.WideCharToMultiByte(936, 0, samplePlanCn, samplePlanCn.Length, gbkBytes, gbkBytes.Length, IntPtr.Zero, IntPtr.Zero);
                gbkOk = Island.Core.Monitoring.ProcessRunner.DecodeConsoleBytes(gbkBytes, codePageOverride: 936) == samplePlanCn;
            }
            const string samplePlanAscii = "Power Scheme GUID: 381b4222-f694-41f0-9685-ff5bb260df2e  (Balanced) *";
            int acpLen = Island.Core.Monitoring.ProcessRunner.WideCharToMultiByte(0, 0, samplePlanAscii, samplePlanAscii.Length, null, 0, IntPtr.Zero, IntPtr.Zero);
            byte[] acpBytes = new byte[Math.Max(1, acpLen)];
            Island.Core.Monitoring.ProcessRunner.WideCharToMultiByte(0, 0, samplePlanAscii, samplePlanAscii.Length, acpBytes, acpBytes.Length, IntPtr.Zero, IntPtr.Zero);
            check("ProcessRunner.DecodeConsoleBytes 原生解码本机与中文代码页字节流且兼容空缓冲",
                Island.Core.Monitoring.ProcessRunner.DecodeConsoleBytes(ReadOnlySpan<byte>.Empty) == ""
                && Island.Core.Monitoring.ProcessRunner.DecodeConsoleBytes(acpBytes) == samplePlanAscii
                && gbkOk);

            check("NativeMethods.TryGetMemoryStatus 原生读取物理内存总量与可用量有效",
                Island.Native.NativeMethods.TryGetMemoryStatus(out var mem)
                && mem.ullTotalPhys > 64UL * 1024 * 1024
                && mem.ullAvailPhys <= mem.ullTotalPhys);
        }
    }
}
