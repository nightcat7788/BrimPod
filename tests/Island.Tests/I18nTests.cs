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

            // v1.6.0 ~ v1.6.2 全量本地化与动态模板回归（en / ja / zh-TW）
            VerifyFullCoverageRegression(check);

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

    private static void VerifyFullCoverageRegression(Action<string, bool> check)
    {
        static bool HasHan(string s)
        {
            foreach (char c in s)
                if (c is >= '\u4E00' and <= '\u9FFF') return true;
            return false;
        }

        const string winHotkeys =
            "Ctrl + Alt + Space：展开 / 收起灵动岛\n"
            + "Ctrl + Alt + D：循环切换收起胶囊样式（信息胶囊 / 时间胶囊 / 媒体 / 仪表盘）\n"
            + "Ctrl + Alt + S：循环切换展开面板页签\n"
            + "收起胶囊上滚动滚轮 / 单击鼠标中键：快速切换胶囊视图\n"
            + "左键拖动胶囊或面板顶栏空白区：任意位置自由悬浮，靠近屏幕边缘 24px 内自动磁吸；Esc 取消\n"
            + "连续左键三击胶囊：一键进入半透明专注模式";

        const string macHotkeys =
            "⌘ + ⌥ + M：展开 / 收起灵动岛\n"
            + "⌘ + ⌥ + D：循环切换收起胶囊样式\n"
            + "⌘ + ⌥ + S：循环切换展开页签\n"
            + "胶囊上双指滚动：切换视图；拖拽文件到灵动岛：暂存至剪贴板页底部中转栏\n"
            + "左键拖动胶囊或面板顶栏空白区：任意位置自由悬浮，靠近屏幕边缘 24px 内自动磁吸；Esc 取消";

        string[] coreSamples =
        [
            "截图中隐藏（防截图/录屏入镜）",
            "顶部胶囊避让窗口关闭按钮",
            "允许拖入底部任务栏空隙吸附（零注入）",
            "全屏隐藏白名单",
            "最大化缩条白名单",
            "系统通知与划词翻译",
            "监听 Windows 通知并汇总到灵动岛（不拦截系统横幅）",
            "启用划词翻译（拖选文字后光标旁浮出「译」按钮）",
            "译",
            "翻译提示",
            "翻译失败",
            "译文 (MyMemory)",
            "译文 (自定义 API)",
            "自定义翻译接口必须使用 HTTPS",
            "翻译接口错误 (429)",
            "下载更新",
            "取消下载",
            "立即重启更新",
            "退出时更新",
            "下载中：12.5/28.0 MB（4.2 MB/s）",
            "下载中：12,5/28,0 MB（4,2 MB/s）",
            "下载中：12.5 MB（4.2 MB/s）",
            "已就绪：BrimPod-Setup.exe（SHA-256 校验通过）",
            "已就绪：BrimPod-Setup.exe（未附带校验和）",
            "下载失败（HTTP 404）",
            "更新包 SHA-256 校验失败，已自动删除",
            "发布页 v1.6.2",
            winHotkeys,
            macHotkeys,
            "深夜", "清晨", "上午", "中午", "下午", "傍晚", "晚上",
            "周一", "周二", "周三", "周四", "周五", "周六", "周日",
            "周六 · 下午",
            "晴", "少云", "阴", "毛毛雨", "雷暴", "冰雹雷暴",
            "未检测到无线设备电量（蓝牙/HID）",
            "剪贴板为空",
            "12 条",
            "+3 行",
            "桌面",
            "主板",
            "Claude Code · 模型明细",
            "Kimi 开放平台 · 模型明细",
            "80%余",
            "模型",
            "Token 用量与占比",
            "Token 用量",
            "估算费用",
            "当前时间范围内暂无该工具的本地会话 Token 记录",
            "仅统计",
            "合计（3 个模型）",
            "即将重置",
            "<1分后",
            "25分后",
            "3时15分后",
            "2天4时后",
            "24h 记录 88%",
            "24h 95→62% · 低 60%",
            "剩余 3h 25m",
            "PawnIO 驱动已就绪（运行中） · 管理员权限正常",
            "PawnIO 驱动已安装（按需调用）（需以管理员重启后读取温度）",
            "已请求开启无线网络（WLAN）",
            "开关蓝牙服务失败（错误码 5）",
            "正在跟随内建屏：75% · 已调 2 块",
            "亮度：显示器响应超时，请检查连接后刷新。",
            "15 秒后自动恢复 · 不确认会自动打开",
            "全范围 0–100",
            "预设 80%",
            "已切到显示器的色温档位（预设 4）",
            "当前值：Tokyo",
        ];

        // 1) English: 全部样本必须零残留中文字符，并验证关键精确结果
        I18n.SetLanguage("en");
        bool enAllClean = true;
        foreach (string s in coreSamples)
        {
            string tr = I18n.T(s);
            if (HasHan(tr))
            {
                enAllClean = false;
                break;
            }
        }
        bool enCatalogClean = true;
        foreach (var d in AiToolCatalog.All)
        {
            if (HasHan(I18n.T(d.DisplayName)) || (!string.IsNullOrEmpty(d.Hint) && HasHan(I18n.T(d.Hint))))
            {
                enCatalogClean = false;
                break;
            }
        }
        check("I18n: v1.6.0~v1.6.2 设置/翻译/更新/AI明细/电量/macOS 屏控在英文下零残留中文",
            enAllClean
            && enCatalogClean
            && I18n.T("12月26日") == "Dec 26"
            && I18n.T("1月5日") == "Jan 5"
            && I18n.T("周六 · 下午") == "Sat · Afternoon"
            && I18n.T("译文 (自定义 API)") == "Translation (Custom API)"
            && I18n.T("Claude Code · 模型明细") == "Claude Code · Models"
            && I18n.T("Kimi 开放平台 · 模型明细") == "Kimi Open Platform · Models"
            && I18n.T("80%余") == "80% left"
            && I18n.T("下载中：12,5/28,0 MB（4,2 MB/s）") == "Downloading: 12,5/28,0 MB (4,2 MB/s)"
            && I18n.T("合计（3 个模型）") == "Total (3 models)"
            && I18n.T("24h 95→62% · 低 60%") == "24h 95→62% · Low 60%"
            && I18n.T("3时15分后") == "in 3h 15m"
            && I18n.T("2天4时后") == "in 2d 4h"
            && I18n.T("剩余 3h 25m") == "3h 25m left"
            && I18n.T("+3 行") == "+3 lines"
            && I18n.T("12 条") == "12 items");

        // 2) Japanese: 关键项精准本地化，日期保持 M月d日
        I18n.SetLanguage("ja");
        check("I18n: 日文模式下日期/v1.6.2设置/翻译/更新/AI明细/电量/macOS 屏控翻译准确",
            I18n.T("12月26日") == "12月26日"
            && I18n.T("周六 · 下午") == "土 · 午後"
            && I18n.T("截图中隐藏（防截图/录屏入镜）").Contains("スクリーンショット")
            && I18n.T("译") == "訳"
            && I18n.T("译文 (MyMemory)") == "翻訳 (MyMemory)"
            && I18n.T("下载更新") == "更新をダウンロード"
            && I18n.T("已就绪：BrimPod-Setup.exe（SHA-256 校验通过）").Contains("SHA-256 検証済み")
            && I18n.T("Claude Code · 模型明细") == "Claude Code · モデル内訳"
            && I18n.T("Kimi 开放平台 · 模型明细") == "Kimi オープンプラットフォーム · モデル内訳"
            && I18n.T("80%余") == "残80%"
            && I18n.T("合计（3 个模型）") == "合計（3 モデル）"
            && I18n.T("3时15分后") == "3時間15分後"
            && I18n.T("24h 95→62% · 低 60%") == "24h 95→62% · 最低 60%"
            && I18n.T("正在跟随内建屏：75% · 已调 2 块").Contains("内蔵画面に追従中")
            && I18n.T(winHotkeys).Contains("24px")
            && I18n.T(macHotkeys).Contains("24px"));

        // 3) Traditional Chinese: 关键项精准繁化且无简体残留
        I18n.SetLanguage("zh-TW");
        check("I18n: 繁體中文模式下日期/v1.6.2设置/翻译/更新/AI明细/电量/macOS 屏控精准转换",
            I18n.T("12月26日") == "12月26日"
            && I18n.T("周六 · 下午") == "週六 · 下午"
            && I18n.T("截图中隐藏（防截图/录屏入镜）").Contains("截圖中隱藏")
            && I18n.T("译") == "譯"
            && I18n.T("译文 (自定义 API)") == "譯文 (自訂 API)"
            && I18n.T("下载中：12.5/28.0 MB（4.2 MB/s）").StartsWith("下載中：")
            && I18n.T("Claude Code · 模型明细") == "Claude Code · 模型明細"
            && I18n.T("Kimi 开放平台 · 模型明细") == "Kimi 開放平台 · 模型明細"
            && I18n.T("80%余") == "80%餘"
            && I18n.T("合计（3 个模型）") == "合計（3 個模型）"
            && I18n.T("3时15分后") == "3時15分後"
            && I18n.T("24h 记录 88%") == "24h 記錄 88%"
            && I18n.T("正在跟随内建屏：75% · 已调 2 块").Contains("內建螢幕")
            && I18n.T(winHotkeys).Contains("任意位置自由懸浮")
            && I18n.T(macHotkeys).Contains("任意位置自由懸浮"));

        // 4) 安全红线：TryUi 在 en / ja / zh-TW 下 100% 原样保留用户剪贴板句子、歌名、进程名
        string[] userContents =
        [
            "今天 12月26日 记得去超市买牛奶，一共 3 条待办",
            "周杰伦 - 晴天 (Live) · 2026巡演现场版",
            "这是一段包含屏幕、电池、内存字样的剪贴板笔记：已连接服务器",
            "独立浏览器登录教程：先打开设置再复制链接",
            "屏幕 亮度今天感觉刚刚好，不用调",
            "24h 营业便利店距离这里 500 米",
            "今年利润增长 20%余",
        ];
        bool userSafe = true;
        foreach (string lang in new[] { "en", "ja", "zh-TW" })
        {
            I18n.SetLanguage(lang);
            foreach (string u in userContents)
            {
                if (I18n.TryUi(u) != u)
                {
                    userSafe = false;
                    break;
                }
            }
        }
        check("I18n: TryUi 在英/日/繁中下 100% 原样保护用户剪贴板句子与歌名", userSafe);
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
