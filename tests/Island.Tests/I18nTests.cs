using System.Globalization;
using System.IO;
using Island.App.Services;
using Island.Core.Monitoring;

namespace Island.Tests;

internal static class I18nTests
{
    public static void Run(Action<string, bool> check)
    {
        try
        {
            check("I18n: 系统区域自动识别简中/繁中/日文/英文",
                I18n.ResolveCulture(new CultureInfo("zh-CN")) == AppLanguage.ZhCn
                && I18n.ResolveCulture(new CultureInfo("zh-TW")) == AppLanguage.ZhTw
                && I18n.ResolveCulture(new CultureInfo("zh-HK")) == AppLanguage.ZhTw
                && I18n.ResolveCulture(new CultureInfo("ja-JP")) == AppLanguage.Ja
                && I18n.ResolveCulture(new CultureInfo("en-US")) == AppLanguage.En
                && I18n.ResolveCulture(new CultureInfo("fr-FR")) == AppLanguage.En);

            I18n.SetLanguage("zh-CN");
            check("I18n: 简中快路径直返原文且保持品牌文案映射",
                I18n.T("监控") == "监控"
                && I18n.T("MyIsland 设置") == "BrimPod 设置"
                && I18n.TryUi("任意剪贴板文本") == "任意剪贴板文本");

            I18n.SetLanguage("en");
            check("I18n: 英文模式下核心页签、设置与动态状态精确翻译",
                I18n.T("监控") == "Monitor"
                && I18n.T("管理员权限自启（免 UAC 弹窗）") == "Run as Admin at Login (Skip UAC)"
                && I18n.T("已连接 3 台设备 · 最低电量 45% · 1 台充电中") == "3 connected · Min 45% · 1 charging"
                && I18n.T("运行 1天 4时 12分") == "Up 1d 4h 12m"
                && I18n.T("MyIsland 设置") == "BrimPod Settings");

            const string userClip = "这是一段用户剪贴板里的简体中文代码注释 // 严禁被 UI 翻译器篡改";
            check("I18n: TryUi 安全保护用户剪贴板与歌名原文不被篡改",
                I18n.TryUi(userClip) == userClip
                && I18n.TryUi("暂无配额数据") == "No quota data");

            I18n.SetLanguage("ja");
            check("I18n: 日文模式下页签与动态时长翻译准确",
                I18n.T("监控") == "モニター"
                && I18n.T("设备") == "デバイス"
                && I18n.T("5分钟前") == "5分前"
                && I18n.T("当前版本 v1.4.0") == "現在のバージョン v1.4.0");

            // 设置中心「软件渲染」开关：缺译文时界面会留在简体中文，所以四种语言逐个确认
            const string swLabel = "软件渲染（更省 CPU 和内存，重启后生效）";
            I18n.SetLanguage("en");
            string swEn = I18n.T(swLabel);
            I18n.SetLanguage("ja");
            string swJa = I18n.T(swLabel);
            I18n.SetLanguage("zh-TW");
            string swTw = I18n.T(swLabel);
            check("I18n: 设置中心「软件渲染」开关在英/日/繁中下都有译文",
                swEn != swLabel && swJa != swLabel && swTw != swLabel
                && swEn.Contains("Software Rendering") && swTw.Contains("軟體渲染"));

            I18n.SetLanguage("zh-TW");
            check("I18n: 繁體中文模式下专业计算机术语地道转换且不破坏用户剪贴板原文",
                I18n.T("内存") == "記憶體"
                && I18n.T("剪贴板") == "剪貼簿"
                && I18n.T("开机自动启动") == "開機自動啟動"
                && I18n.TryUi(userClip) == userClip);

            string tempDir = Path.Combine(Path.GetTempPath(), "brimpod-i18n-test-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);
            string? prevOverride = Settings.DirectoryOverride;
            try
            {
                Settings.DirectoryOverride = tempDir;
                using (var s = new Settings { Language = "ja" })
                {
                    s.Save();
                }
                using var loaded = Settings.Load();
                check("Settings: Language 字段往返持久化且非法值自动归一为 auto",
                    loaded.Language == "ja"
                    && I18n.NormalizeSettingCode("invalid-lang") == "auto");
            }
            finally
            {
                Settings.DirectoryOverride = prevOverride;
                try { Directory.Delete(tempDir, recursive: true); } catch { }
            }

            check("I18n: NormalizeSettingCode 兼容 Inno Setup 下划线语言代码",
                I18n.NormalizeSettingCode("zh_CN") == "zh-CN"
                && I18n.NormalizeSettingCode("zh_TW") == "zh-TW"
                && I18n.NormalizeSettingCode("en") == "en"
                && I18n.NormalizeSettingCode("ja") == "ja");

            string? repoRoot = FindRepoRoot();
            check("Installer: MyIsland.iss 完整收录简中/英文/日文/繁中四语种与 .isl 语言文件",
                repoRoot is not null
                && VerifyInstallerLanguages(repoRoot));
        }
        finally
        {
            I18n.SetLanguage("auto");
        }
    }

    private static string? FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        for (int i = 0; i < 8 && dir is not null; i++, dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "Island.sln")))
                return dir.FullName;
        }
        return null;
    }

    private static bool VerifyInstallerLanguages(string repoRoot)
    {
        string issPath = Path.Combine(repoRoot, "installer", "MyIsland.iss");
        string zhCnPath = Path.Combine(repoRoot, "installer", "Languages", "ChineseSimplified.isl");
        string zhTwPath = Path.Combine(repoRoot, "installer", "Languages", "ChineseTraditional.isl");
        if (!File.Exists(issPath) || !File.Exists(zhCnPath) || !File.Exists(zhTwPath))
            return false;

        string iss = File.ReadAllText(issPath);
        string zhCn = File.ReadAllText(zhCnPath);
        string zhTw = File.ReadAllText(zhTwPath);
        return iss.Contains("Name: \"zh_CN\"", StringComparison.Ordinal)
            && iss.Contains("Name: \"en\"", StringComparison.Ordinal)
            && iss.Contains("Name: \"ja\"", StringComparison.Ordinal)
            && iss.Contains("Name: \"zh_TW\"", StringComparison.Ordinal)
            && iss.Contains("zh_CN.AdminAutoStart=", StringComparison.Ordinal)
            && iss.Contains("zh_TW.AdminAutoStart=", StringComparison.Ordinal)
            && iss.Contains("zh_CN.LaunchNow=", StringComparison.Ordinal)
            && iss.Contains("zh_TW.LaunchNow=", StringComparison.Ordinal)
            && iss.Contains("UsePreviousPrivileges=no", StringComparison.Ordinal)
            && iss.Contains("DisableDirPage=no", StringComparison.Ordinal)
            && iss.Contains("OldUserDir :=", StringComparison.Ordinal)
            && zhCn.Contains("LanguageID=$0804", StringComparison.OrdinalIgnoreCase)
            && zhCn.Contains("SelectLanguageTitle=", StringComparison.Ordinal)
            && zhTw.Contains("LanguageID=$0404", StringComparison.OrdinalIgnoreCase)
            && zhTw.Contains("SelectLanguageTitle=", StringComparison.Ordinal);
    }
}
