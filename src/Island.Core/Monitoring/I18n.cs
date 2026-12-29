using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

namespace Island.Core.Monitoring;

public enum AppLanguage
{
    ZhCn = 0,
    En = 1,
    Ja = 2,
    ZhTw = 3,
}

/// <summary>
/// 跨平台零依赖四语言本地化引擎（简体中文 / English / 日本語 / 繁體中文 + 跟随系统 auto）。
/// - <see cref="T"/>：面向界面标签、菜单、按钮、设置项与状态横幅，支持精确词典、动态模板及繁體中文术语/字表兜底；
/// - <see cref="TryUi"/>：面向与用户内容（歌名/剪贴板/进程名）共用的渲染路径，仅匹配已知界面词条与界面动态模板，绝不改动用户原文。
/// </summary>
public static class I18n
{
    public const string BrandName = "BrimPod";

    private static AppLanguage _current = ResolveCulture(CultureInfo.CurrentUICulture);
    private static string _settingCode = "auto";
    private static int _version = 1;

    private static readonly ConcurrentDictionary<(AppLanguage Lang, string Key, bool UiFallback), string> Memo = new();

    public static AppLanguage Current => _current;
    public static int Version => Volatile.Read(ref _version);

    public static event Action? LanguageChanged;

    public static (string Id, string Label)[] GetLanguageChoices() =>
    [
        ("auto", Pick("跟随系统（自动）", "System Default (Auto)", "システムに従う（自動）", "跟隨系統（自動）")),
        ("zh-CN", "简体中文"),
        ("en", "English"),
        ("ja", "日本語"),
        ("zh-TW", "繁體中文"),
    ];

    public static string NormalizeSettingCode(string? code)
    {
        if (string.IsNullOrWhiteSpace(code)) return "auto";
        string c = code.Trim().Replace('_', '-');
        if (c.Equals("auto", StringComparison.OrdinalIgnoreCase)) return "auto";
        if (c.Equals("zh-CN", StringComparison.OrdinalIgnoreCase) || c.Equals("zh-Hans", StringComparison.OrdinalIgnoreCase)) return "zh-CN";
        if (c.Equals("zh-TW", StringComparison.OrdinalIgnoreCase) || c.Equals("zh-HK", StringComparison.OrdinalIgnoreCase) || c.Equals("zh-Hant", StringComparison.OrdinalIgnoreCase)) return "zh-TW";
        if (c.StartsWith("en", StringComparison.OrdinalIgnoreCase)) return "en";
        if (c.StartsWith("ja", StringComparison.OrdinalIgnoreCase)) return "ja";
        return "auto";
    }

    public static AppLanguage ResolveSetting(string? code, CultureInfo? systemCulture = null)
    {
        string norm = NormalizeSettingCode(code);
        return norm switch
        {
            "zh-CN" => AppLanguage.ZhCn,
            "en" => AppLanguage.En,
            "ja" => AppLanguage.Ja,
            "zh-TW" => AppLanguage.ZhTw,
            _ => ResolveCulture(systemCulture ?? CultureInfo.CurrentUICulture),
        };
    }

    public static AppLanguage ResolveCulture(CultureInfo? culture)
    {
        string name = culture?.Name ?? "";
        if (string.IsNullOrEmpty(name)) return AppLanguage.En;
        if (name.StartsWith("zh", StringComparison.OrdinalIgnoreCase))
        {
            if (name.Contains("TW", StringComparison.OrdinalIgnoreCase) ||
                name.Contains("HK", StringComparison.OrdinalIgnoreCase) ||
                name.Contains("MO", StringComparison.OrdinalIgnoreCase) ||
                name.Contains("Hant", StringComparison.OrdinalIgnoreCase))
            {
                return AppLanguage.ZhTw;
            }
            return AppLanguage.ZhCn;
        }
        if (name.StartsWith("ja", StringComparison.OrdinalIgnoreCase))
            return AppLanguage.Ja;
        return AppLanguage.En;
    }

    public static void SetLanguage(string? settingCode)
    {
        string norm = NormalizeSettingCode(settingCode);
        var resolved = ResolveSetting(norm);
        bool changed = norm != _settingCode || resolved != _current;
        _settingCode = norm;
        _current = resolved;
        if (changed)
        {
            Memo.Clear();
            Interlocked.Increment(ref _version);
            LanguageChanged?.Invoke();
        }
    }

    public static string Pick(string zhCn, string en, string ja, string zhTw) => _current switch
    {
        AppLanguage.En => en,
        AppLanguage.Ja => ja,
        AppLanguage.ZhTw => zhTw,
        _ => zhCn,
    };

    /// <summary>翻译界面文案（支持完整词典 + 动态模板 + 繁體兜底 + 品牌名归一）。</summary>
    public static string T(string? text)
    {
        if (string.IsNullOrEmpty(text)) return text ?? "";
        string src = NormalizeBrand(text);
        var lang = _current;
        if (lang == AppLanguage.ZhCn) return src;
        if (!ContainsCjk(src)) return src;

        var key = (lang, src, true);
        if (Memo.TryGetValue(key, out string? hit)) return hit;
        if (Memo.Count > 1024) Memo.Clear();

        string translated = TranslateCore(src, lang, allowZhTwFallback: true);
        Memo[key] = translated;
        return translated;
    }

    /// <summary>安全翻译：仅翻译已知界面词条与界面动态状态，不触碰未知的用户歌名/剪贴板/进程名文本。</summary>
    public static string TryUi(string? text)
    {
        if (string.IsNullOrEmpty(text)) return text ?? "";
        var lang = _current;
        if (!ContainsCjk(text) && !text.Contains("MyIsland", StringComparison.Ordinal)) return text;

        string src = text.Contains("MyIsland", StringComparison.Ordinal) && Tables.Dict.ContainsKey(NormalizeBrand(text))
            ? NormalizeBrand(text)
            : text;
        if (lang == AppLanguage.ZhCn)
            return Tables.Dict.ContainsKey(src) ? src : text;

        var key = (lang, src, false);
        if (Memo.TryGetValue(key, out string? hit)) return hit;
        if (Memo.Count > 1024) Memo.Clear();

        string translated = TranslateCore(src, lang, allowZhTwFallback: false);
        Memo[key] = translated;
        return translated;
    }

    private static string NormalizeBrand(string s)
        => s.Contains("MyIsland", StringComparison.Ordinal)
            ? s.Replace("MyIsland", BrandName, StringComparison.Ordinal)
            : s;

    private static bool ContainsCjk(string s)
    {
        for (int i = 0; i < s.Length; i++)
        {
            char c = s[i];
            if ((c >= '\u4E00' && c <= '\u9FFF') || (c >= '\u3040' && c <= '\u30FF'))
                return true;
        }
        return false;
    }

    private static string TranslateCore(string src, AppLanguage lang, bool allowZhTwFallback)
    {
        if (Tables.Dict.TryGetValue(src, out var entry))
            return SelectEntry(entry, lang);

        // 处理末尾带空格/冒号/箭头的复合按钮或标签（如 "今日 "、"类型 "、"自定义 ›"）
        string trimmed = src.Trim();
        if (trimmed.Length > 0 && trimmed != src && Tables.Dict.TryGetValue(trimmed, out var trimEntry))
        {
            string core = SelectEntry(trimEntry, lang);
            int lead = src.IndexOf(trimmed, StringComparison.Ordinal);
            string prefix = src[..lead];
            string suffix = src[(lead + trimmed.Length)..];
            return prefix + core + suffix;
        }
        if (trimmed.EndsWith(" ›", StringComparison.Ordinal))
        {
            string stem = trimmed[..^2].TrimEnd();
            if (Tables.Dict.TryGetValue(stem, out var stemEntry))
                return SelectEntry(stemEntry, lang) + " ›";
        }

        if (TryTranslateDynamic(src, lang, out string? dyn) && dyn is not null)
            return dyn;

        if (lang == AppLanguage.ZhTw && allowZhTwFallback)
            return ToTraditionalChinese(src);

        return src;
    }

    /// <summary>
    /// 按语言挑选词条。**只接受 En / Ja / ZhTw** —— 简体中文走「原样返回」路径
    /// （<see cref="T"/> / <see cref="TryUi"/> 在入口处对 ZhCn 提前返回），不应到达此处。
    ///
    /// 【2026-12-08 审查 P2-7】原默认分支是 <c>_ =&gt; e.ZhTw</c>：今天不可达，但若将来新增
    /// 语言枚举值而漏改这里，会静默 fallback 成繁体中文 —— 简体用户看到繁体，极难排查。
    /// 改为显式抛出，让这类遗漏在第一次调用时就暴露。
    /// </summary>
    private static string SelectEntry((string En, string Ja, string ZhTw) e, AppLanguage lang) => lang switch
    {
        AppLanguage.En => e.En,
        AppLanguage.Ja => e.Ja,
        AppLanguage.ZhTw => e.ZhTw,
        _ => throw new ArgumentOutOfRangeException(
            nameof(lang), lang, "SelectEntry 仅支持 En/Ja/ZhTw；新增语言时必须在此处显式处理"),
    };

    // ==================== 动态状态模板匹配 ====================

    private static class DynamicRegexes
    {
        private const RegexOptions Opt = RegexOptions.CultureInvariant;

        public static readonly Regex NewVer = new(@"^发现新版本 v([^\s（(]+)[（(]当前 v([^）)]+)[）)]$", Opt);
        public static readonly Regex UpToDate = new(@"^当前已是最新版本[（(]v([^）)]+)[）)]$", Opt);
        public static readonly Regex PubVer = new(@"^发布页 v([^\s]+)$", Opt);
        public static readonly Regex DlProg = new(@"^下载中：([\d.,]+(?:/[\d.,]+)? MB)[（(]([\d.,]+ MB/s)[）)]$", Opt);
        public static readonly Regex DlReady = new(@"^已就绪：(.+?)[（(](SHA-256 校验通过|未附带校验和)[）)]$", Opt);
        public static readonly Regex DlFail = new(@"^下载失败[（(]HTTP (\d+)[）)]$", Opt);

        public static readonly Regex Date = new(@"^(\d{1,2})月(\d{1,2})日$", Opt);
        public static readonly Regex WkPeriod = new(@"^(周[一二三四五六日])\s*·\s*(深夜|清晨|上午|中午|下午|傍晚|晚上)$", Opt);
        public static readonly Regex TransTitle = new(@"^译文\s*[（(](.+)[）)]$", Opt);
        public static readonly Regex TransErr = new(@"^翻译接口错误 \((.+)\)$", Opt);
        public static readonly Regex PetUnlock = new(@"^Lv\.(\d+)\s*解锁$", Opt);
        public static readonly Regex PetTogether = new(@"^已陪伴\s*(\d+)\s*分钟$", Opt);
        public static readonly Regex PetInteract = new(@"^(\d+)\s*次互动$", Opt);

        public static readonly Regex DiskRw = new(@"^磁盘\s+读(.+?)\s+写(.+)$", Opt);
        public static readonly Regex Rw = new(@"^读\s+(.+?)\s+写\s+(.+)$", Opt);
        public static readonly Regex NetSum = new(@"^今日 (↓.+? ↑.+?) · 会话 (↓.+? ↑.+?)$", Opt);
        public static readonly Regex TodayUp = new(@"^今日 (↓.+? ↑.+?)(?:\s*·\s*已开机 (.+))?$", Opt);
        public static readonly Regex NetUp = new(@"^网络 (.+?)(?:\s*·\s*已开机 (.+))?$", Opt);
        public static readonly Regex BattFoot = new(@"^电池 (\d+)%( · 充电中)?$", Opt);
        public static readonly Regex Proc = new(@"^(\d+)\s*进程\s*·\s*(\d+)\s*线程$", Opt);
        public static readonly Regex Conns = new(@"^(\d+)\s*连接$", Opt);
        public static readonly Regex Uptime = new(@"^(\d+天\s*)?(\d+时\s*)?\d+分$", Opt);

        public static readonly Regex Dev = new(@"^已连接\s*(\d+)\s*台设备(?:\s*·\s*最低电量\s*(\d+)%)?(?:\s*·\s*(\d+)\s*台充电中)?$", Opt);
        public static readonly Regex Hist24One = new(@"^24h 记录 (\d+)%$", Opt);
        public static readonly Regex Hist24Range = new(@"^24h (\d+)→(\d+)% · 低 (\d+)%$", Opt);
        public static readonly Regex RemTime = new(@"^剩余 (\d+)h (\d{1,2})m$", Opt);
        public static readonly Regex ChgVolt = new(@"^充电中 · ([\d.]+V)$", Opt);
        public static readonly Regex CtrlIdx = new(@"^无线控制器 #(\d+)$", Opt);
        public static readonly Regex DispIdx = new(@"^显示器 (\d+)$", Opt);

        public static readonly Regex PctRem = new(@"^(\d+(?:[.,]\d+)?%)余$", Opt);
        public static readonly Regex AiSum = new(@"^今日\s+(.+?)\s*·\s*7日\s+(.+)$", Opt);
        public static readonly Regex ModelDetail = new(@"^(.+?)\s*·\s*模型明细$", Opt);
        public static readonly Regex ModelTotal = new(@"^合计[（(](\d+)\s*个模型[）)]$", Opt);
        public static readonly Regex CdMin = new(@"^(\d+)分后$", Opt);
        public static readonly Regex CdHm = new(@"^(\d+)时(\d+)分后$", Opt);
        public static readonly Regex CdDh = new(@"^(\d+)天(\d+)时后$", Opt);
        public static readonly Regex QuotaRem = new(@"^余 (\d+(?:\.\d+)?)/(\d+(?:\.\d+)?)$", Opt);
        public static readonly Regex QuotaIdx = new(@"^额度 (\d+)$", Opt);
        public static readonly Regex RateLim = new(@"^限流暂停至 (.+)$", Opt);
        public static readonly Regex Rate429 = new(@"^接口(?:返回 )?429 限流，(?:将于|暂停至) ([^\s（(]+)(?: 后恢复请求|（退避期内不重复请求）)$", Opt);
        public static readonly Regex ApiHttp = new(@"^(?:(Kimi|OpenCode|官网)\s*)?接口返回 HTTP (\d+)$", Opt);
        public static readonly Regex KimiSite = new(@"^Kimi 开放平台 · (.+)$", Opt);
        public static readonly Regex LoggedVer = new(@"^已登录 · (v.+)$", Opt);
        public static readonly Regex LocalAppend = new(@"^(.+?)；本地今日 (.+?) / 7日 (.+)$", Opt);
        public static readonly Regex PriceRow = new(@"^(.+?)\s+—\s+输入 (\$\S+)\s*/\s*输出 (\$\S+)$", Opt);
        public static readonly Regex ReLogin = new(@"^请重新在浏览器登录 (\S+)$", Opt);
        public static readonly Regex ClickLogin = new(@"^请在设置中点击「浏览器登录 (\S+)」（仅发往官网，本机加密保存）$", Opt);
        public static readonly Regex LocalLogin = new(@"^请在本机登录 (.+?) 桌面版/CLI 或在设置填写凭据$", Opt);

        public static readonly Regex Items = new(@"^(\d+)\s*条$", Opt);
        public static readonly Regex Lines = new(@"^(\+?)(\d+)\s*行$", Opt);
        public static readonly Regex ImgItem = new(@"^[（(]图片条目，(\d+)\s*KB[）)]$", Opt);
        public static readonly Regex ImgEsc = new(@"^(\d+\s*KB(?:\s*·\s*\d+×\d+)?)\s*·\s*按 Esc 快速关闭$", Opt);
        public static readonly Regex ImgTitle = new(@"^剪贴板图片 · (.+)$", Opt);
        public static readonly Regex ImgDim = new(@"^图片 (\d+×\d+)$", Opt);
        public static readonly Regex ImgKb = new(@"^图片 (\d+) KB$", Opt);
        public static readonly Regex FileTray = new(@"^文件中转[（(](\d+)[）)]\s*·\s*点击定位$", Opt);
        public static readonly Regex Rel = new(@"^(\d+)\s*(秒|分钟|小时|天)前$", Opt);
        public static readonly Regex Sec = new(@"^(\d+)\s*秒(?:（默认）)?$", Opt);

        public static readonly Regex PawnOk = new(@"^(.+?) · 管理员权限正常$", Opt);
        public static readonly Regex PawnAdm = new(@"^(.+?)（需以管理员重启后读取温度）$", Opt);
        public static readonly Regex WlanReq = new(@"^已请求(开启|关闭)无线网络[（(](.+)[）)]$", Opt);
        public static readonly Regex BtErr = new(@"^(开关|启动|停止)蓝牙服务失败[（(]错误码 (\d+)[）)]$", Opt);
        public static readonly Regex ExeMiss = new(@"^自启程序不存在：(.+)，未(创建计划任务|写入开机自启)$", Opt);
        public static readonly Regex Revert = new(@"^(\d+)\s*秒后自动恢复\s*·\s*点「保持关闭」确认仅用外接屏$", Opt);
        public static readonly Regex MacRevert = new(@"^(\d+)\s*秒后自动恢复\s*·\s*不确认会自动打开$", Opt);
        public static readonly Regex Preset = new(@"^恢复预设\s*\((\d+)%\)$", Opt);
        public static readonly Regex PresetVal = new(@"^预设 (\d+)%$", Opt);
        public static readonly Regex ModeIdx = new(@"^档 (\d+)$", Opt);
        public static readonly Regex BrowserLogin = new(@"^独立浏览器登录 ([A-Za-z0-9.-]+)$", Opt);
        public static readonly Regex IsoOpen = new(@"^已以独立临时配置打开 (https?://\S+)（不影响日常浏览器）。登录后可将 Cookie/Token 粘贴到下方保存。$", Opt);
        public static readonly Regex DefOpen = new(@"^未检测到独立 Chromium 内核浏览器，已用系统默认浏览器打开 (https?://\S+)。$", Opt);
        public static readonly Regex OnlyTo = new(@"^仅发往 (https?://\S+)$", Opt);
        public static readonly Regex SavedTo = new(@"^✓ 已加密保存，仅发往 (https?://\S+)$", Opt);

        public static readonly Regex FollowOk = new(@"^正在跟随内建屏：(\d+)% · 已调 (\d+) 块$", Opt);
        public static readonly Regex DispFail = new(@"^(.+?)：(亮度读不到|亮度读取失败|写入未确认，已暂停|写入失败)$", Opt);
        public static readonly Regex BuiltinRead = new(@"^无法读取内置屏幕亮度[（(](-?\d+)[）)]。$", Opt);
        public static readonly Regex BuiltinSet = new(@"^系统拒绝设置内置屏幕亮度[（(](-?\d+)[）)]。$", Opt);
        public static readonly Regex HkFail = new(@"^快捷键注册失败：(-?\d+)[（(]-9878 表示已被其他应用占用[）)]$", Opt);
        public static readonly Regex CtPreset = new(@"^已切到显示器的色温档位[（(]预设 (\d+)[）)]$", Opt);
        public static readonly Regex CtUnsup = new(@"^该显示器不支持色温档位 (\d+)$", Opt);
        public static readonly Regex OutRange = new(@"^(\d+)%[（(]范围外[）)]$", Opt);
        public static readonly Regex CurRange = new(@"^当前范围 (\d+)–(\d+)%，范围外会写到边界$", Opt);
        public static readonly Regex CurBri = new(@"^当前亮度 (.+)$", Opt);
        public static readonly Regex CurPreset = new(@"^当前 (\d+)-(\d+)% · 预设 (\d+)%$", Opt);
        public static readonly Regex ScreenName = new(@"^屏幕 ([A-Za-z0-9][^\r\n]*)$", Opt);
        public static readonly Regex Unconf = new(@"^(\d+)/(\d+) 项写入未确认[（(](\d+) 项已跳过[）)]$", Opt);

        public static readonly Regex DaysLeft = new(@"^还有\s*(\d+)\s*天$", Opt);
        public static readonly Regex HolidayCd = new(@"^距离\s*([\u4E00-\u9FFF]{1,6})\s*还有\s*(\d+)\s*天$", Opt);
        public static readonly Regex HolidayToday = new(@"^距离\s*([\u4E00-\u9FFF]{1,6})\s*就是今天$", Opt);
        public static readonly Regex YearMonth = new(@"^(\d{4})年(\d{1,2})月$", Opt);
        public static readonly Regex MinPreset = new(@"^(\d+)\s*分钟$", Opt);
        public static readonly Regex AirPods = new(@"^(?:L|左)\s*(\d+%⚡?)\s*·\s*(?:R|右)\s*(\d+%⚡?)(?:\s*·\s*盒\s*(\d+%⚡?))?$", Opt);
    }

    private static bool TryTranslateDynamic(string s, AppLanguage lang, out string? result)
    {
        result = null;
        if (s.Length == 0) return false;
        char c0 = s[0];
        bool startsDigit = char.IsAsciiDigit(c0);

        // 1. 版本与更新状态
        if (s.StartsWith("当前版本 v", StringComparison.Ordinal))
        {
            string v = s["当前版本 v".Length..];
            result = ForLang(lang, $"Version v{v}", $"現在のバージョン v{v}", $"目前版本 v{v}");
            return true;
        }
        if (s.StartsWith("下载 v", StringComparison.Ordinal))
        {
            string v = s["下载 v".Length..];
            result = ForLang(lang, $"Download v{v}", $"v{v} を入手", $"下載 v{v}");
            return true;
        }
        if (s.StartsWith("发现新版本 v", StringComparison.Ordinal))
        {
            var mNewVer = DynamicRegexes.NewVer.Match(s);
            if (mNewVer.Success)
            {
                string lat = mNewVer.Groups[1].Value, cur = mNewVer.Groups[2].Value;
                result = ForLang(lang, $"Update available: v{lat} (current v{cur})", $"新バージョン v{lat} があります（現在 v{cur}）", $"發現新版本 v{lat}（目前 v{cur}）");
                return true;
            }
        }
        if (s.StartsWith("当前已是最新版本", StringComparison.Ordinal))
        {
            var mUpToDate = DynamicRegexes.UpToDate.Match(s);
            if (mUpToDate.Success)
            {
                string cur = mUpToDate.Groups[1].Value;
                result = ForLang(lang, $"Up to date (v{cur})", $"最新バージョンです（v{cur}）", $"目前已是最新版本（v{cur}）");
                return true;
            }
        }
        if (s.StartsWith("检查更新失败（HTTP ", StringComparison.Ordinal))
        {
            string code = s["检查更新失败（HTTP ".Length..].TrimEnd('）', ')');
            result = ForLang(lang, $"Update check failed (HTTP {code})", $"更新確認に失敗しました (HTTP {code})", $"檢查更新失敗（HTTP {code}）");
            return true;
        }
        if (s.StartsWith("网络请求失败：", StringComparison.Ordinal))
        {
            string err = s["网络请求失败：".Length..];
            result = ForLang(lang, $"Network error: {err}", $"通信エラー：{err}", $"網路請求失敗：{err}");
            return true;
        }
        if (s.StartsWith("发布页 v", StringComparison.Ordinal))
        {
            var mPubVer = DynamicRegexes.PubVer.Match(s);
            if (mPubVer.Success)
            {
                string v = mPubVer.Groups[1].Value;
                result = ForLang(lang, $"Release v{v}", $"リリース v{v}", $"發佈頁 v{v}");
                return true;
            }
        }
        if (s.StartsWith("下载中：", StringComparison.Ordinal))
        {
            var mDlProg = DynamicRegexes.DlProg.Match(s);
            if (mDlProg.Success)
            {
                string sz = mDlProg.Groups[1].Value, spd = mDlProg.Groups[2].Value;
                result = ForLang(lang, $"Downloading: {sz} ({spd})", $"ダウンロード中：{sz}（{spd}）", $"下載中：{sz}（{spd}）");
                return true;
            }
        }
        if (s.StartsWith("已就绪：", StringComparison.Ordinal))
        {
            var mDlReady = DynamicRegexes.DlReady.Match(s);
            if (mDlReady.Success)
            {
                string fn = mDlReady.Groups[1].Value;
                bool verified = mDlReady.Groups[2].Value.StartsWith("SHA-256", StringComparison.Ordinal);
                result = verified
                    ? ForLang(lang, $"Ready: {fn} (SHA-256 verified)", $"準備完了：{fn}（SHA-256 検証済み）", $"已就緒：{fn}（SHA-256 校驗通過）")
                    : ForLang(lang, $"Ready: {fn} (no checksum provided)", $"準備完了：{fn}（チェックサムなし）", $"已就緒：{fn}（未附帶校驗碼）");
                return true;
            }
        }
        if (s.StartsWith("下载失败", StringComparison.Ordinal))
        {
            var mDlFail = DynamicRegexes.DlFail.Match(s);
            if (mDlFail.Success)
            {
                string code = mDlFail.Groups[1].Value;
                result = ForLang(lang, $"Download failed (HTTP {code})", $"ダウンロード失敗 (HTTP {code})", $"下載失敗（HTTP {code}）");
                return true;
            }
        }

        // 1b. 日期、星期时段、划词翻译标题与错误
        if (startsDigit && s.Length <= 6 && s[^1] == '日')
        {
            var mDate = DynamicRegexes.Date.Match(s);
            if (mDate.Success
                && int.TryParse(mDate.Groups[1].Value, out int mon) && mon is >= 1 and <= 12
                && int.TryParse(mDate.Groups[2].Value, out int day) && day is >= 1 and <= 31)
            {
                result = ForLang(lang, $"{EnMonths[mon - 1]} {day}", $"{mon}月{day}日", $"{mon}月{day}日");
                return true;
            }
        }
        if (c0 == '周' && s.Contains('·'))
        {
            var mWkPeriod = DynamicRegexes.WkPeriod.Match(s);
            if (mWkPeriod.Success
                && Tables.Dict.TryGetValue(mWkPeriod.Groups[1].Value, out var wkEntry)
                && Tables.Dict.TryGetValue(mWkPeriod.Groups[2].Value, out var pdEntry))
            {
                result = $"{SelectEntry(wkEntry, lang)} · {SelectEntry(pdEntry, lang)}";
                return true;
            }
        }
        if (s.StartsWith("译文", StringComparison.Ordinal))
        {
            var mTransTitle = DynamicRegexes.TransTitle.Match(s);
            if (mTransTitle.Success)
            {
                string srcLbl = TranslateCore(mTransTitle.Groups[1].Value, lang, allowZhTwFallback: false);
                result = ForLang(lang, $"Translation ({srcLbl})", $"翻訳 ({srcLbl})", $"譯文 ({srcLbl})");
                return true;
            }
        }
        if (s.StartsWith("翻译接口错误 (", StringComparison.Ordinal))
        {
            var mTransErr = DynamicRegexes.TransErr.Match(s);
            if (mTransErr.Success)
            {
                string rs = mTransErr.Groups[1].Value;
                result = ForLang(lang, $"Translation API error ({rs})", $"翻訳 API エラー ({rs})", $"翻譯介面錯誤 ({rs})");
                return true;
            }
        }
        if (s.StartsWith("Lv.", StringComparison.Ordinal) && s.EndsWith("解锁", StringComparison.Ordinal))
        {
            var mPetUnlock = DynamicRegexes.PetUnlock.Match(s);
            if (mPetUnlock.Success)
            {
                string lv = mPetUnlock.Groups[1].Value;
                result = ForLang(lang, $"Unlock at Lv.{lv}", $"Lv.{lv}で解放", $"Lv.{lv} 解鎖");
                return true;
            }
        }
        if (s.StartsWith("已陪伴", StringComparison.Ordinal))
        {
            var mPetTogether = DynamicRegexes.PetTogether.Match(s);
            if (mPetTogether.Success)
            {
                string mins = mPetTogether.Groups[1].Value;
                result = ForLang(lang, $"{mins}m together", $"{mins}分一緒", $"已陪伴 {mins} 分鐘");
                return true;
            }
        }
        if (startsDigit && s.EndsWith("次互动", StringComparison.Ordinal))
        {
            var mPetInteract = DynamicRegexes.PetInteract.Match(s);
            if (mPetInteract.Success)
            {
                string cnt = mPetInteract.Groups[1].Value;
                result = ForLang(lang, $"{cnt} interactions", $"{cnt}回ふれあい", $"{cnt} 次互動");
                return true;
            }
        }

        // 2. 监控页动态指标
        if (s.StartsWith("显存 ", StringComparison.Ordinal))
        {
            string val = s["显存 ".Length..];
            result = ForLang(lang, $"VRAM {val}", $"VRAM {val}", $"顯存 {val}");
            return true;
        }
        if (s.StartsWith("提交 ", StringComparison.Ordinal))
        {
            string val = s["提交 ".Length..];
            result = ForLang(lang, $"Commit {val}", $"コミット {val}", $"認可 {val}");
            return true;
        }
        if (s.StartsWith("主板 ", StringComparison.Ordinal))
        {
            string val = s["主板 ".Length..];
            result = ForLang(lang, $"Board {val}", $"マザー {val}", $"主機板 {val}");
            return true;
        }
        if (s.StartsWith("磁盘", StringComparison.Ordinal))
        {
            var mDiskRw = DynamicRegexes.DiskRw.Match(s);
            if (mDiskRw.Success)
            {
                string r = mDiskRw.Groups[1].Value.Trim(), w = mDiskRw.Groups[2].Value.Trim();
                result = ForLang(lang, $"Disk  R {r} W {w}", $"ディスク  読{r} 書{w}", $"磁碟  讀{r} 寫{w}");
                return true;
            }
        }
        if (c0 == '读')
        {
            var mRw = DynamicRegexes.Rw.Match(s);
            if (mRw.Success)
            {
                string r = mRw.Groups[1].Value, w = mRw.Groups[2].Value;
                result = ForLang(lang, $"R {r}  W {w}", $"読 {r}  書 {w}", $"讀 {r}  寫 {w}");
                return true;
            }
        }
        if (s.StartsWith("今日 ↓", StringComparison.Ordinal))
        {
            if (s.Contains(" · 会话 ", StringComparison.Ordinal))
            {
                var mNetSum = DynamicRegexes.NetSum.Match(s);
                if (mNetSum.Success)
                {
                    string td = mNetSum.Groups[1].Value, ss = mNetSum.Groups[2].Value;
                    result = ForLang(lang, $"Today {td} · Session {ss}", $"今日 {td} · セッション {ss}", $"今日 {td} · 工作階段 {ss}");
                    return true;
                }
            }
            var mTodayUp = DynamicRegexes.TodayUp.Match(s);
            if (mTodayUp.Success)
            {
                string td = mTodayUp.Groups[1].Value;
                string up = mTodayUp.Groups[2].Success ? FormatUptimeLocalized(mTodayUp.Groups[2].Value, lang) : "";
                result = up.Length > 0
                    ? ForLang(lang, $"Today {td} · Up {up}", $"今日 {td} · 稼働 {up}", $"今日 {td} · 已開機 {up}")
                    : ForLang(lang, $"Today {td}", $"今日 {td}", $"今日 {td}");
                return true;
            }
        }
        if (s.StartsWith("网络 ", StringComparison.Ordinal))
        {
            var mNetUp = DynamicRegexes.NetUp.Match(s);
            if (mNetUp.Success)
            {
                string link = TranslateCore(mNetUp.Groups[1].Value, lang, allowZhTwFallback: false);
                string up = mNetUp.Groups[2].Success ? FormatUptimeLocalized(mNetUp.Groups[2].Value, lang) : "";
                result = up.Length > 0
                    ? ForLang(lang, $"Network {link} · Up {up}", $"ネットワーク {link} · 稼働 {up}", $"網路 {link} · 已開機 {up}")
                    : ForLang(lang, $"Network {link}", $"ネットワーク {link}", $"網路 {link}");
                return true;
            }
        }
        if (s.StartsWith("电池 ", StringComparison.Ordinal))
        {
            var mBattFoot = DynamicRegexes.BattFoot.Match(s);
            if (mBattFoot.Success)
            {
                string pct = mBattFoot.Groups[1].Value;
                bool chg = mBattFoot.Groups[2].Success;
                result = ForLang(lang,
                    $"Battery {pct}%" + (chg ? " · Charging" : ""),
                    $"バッテリー {pct}%" + (chg ? " · 充電中" : ""),
                    $"電池 {pct}%" + (chg ? " · 充電中" : ""));
                return true;
            }
        }
        if (startsDigit && s.EndsWith("线程", StringComparison.Ordinal))
        {
            var mProc = DynamicRegexes.Proc.Match(s);
            if (mProc.Success)
            {
                string p = mProc.Groups[1].Value, t = mProc.Groups[2].Value;
                result = ForLang(lang, $"{p} procs · {t} threads", $"{p} プロセス · {t} スレッド", $"{p} 行程 · {t} 執行緒");
                return true;
            }
        }
        if (startsDigit && s.EndsWith("连接", StringComparison.Ordinal))
        {
            var mConns = DynamicRegexes.Conns.Match(s);
            if (mConns.Success)
            {
                string n = mConns.Groups[1].Value;
                string en = n == "1" ? "1 conn" : $"{n} conns";
                result = ForLang(lang, en, $"{n} 接続", $"{n} 連線");
                return true;
            }
        }
        if (s.StartsWith("本次会话 ", StringComparison.Ordinal))
        {
            string rest = s["本次会话 ".Length..];
            result = ForLang(lang, $"Session {rest}", $"セッション {rest}", $"本次工作階段 {rest}");
            return true;
        }
        if (s.StartsWith("今日峰值 ", StringComparison.Ordinal))
        {
            string rest = s["今日峰值 ".Length..];
            result = ForLang(lang, $"Peak {rest}", $"最大 {rest}", $"今日峰值 {rest}");
            return true;
        }
        if (s.StartsWith("峰值 ", StringComparison.Ordinal))
        {
            string rest = s["峰值 ".Length..];
            result = ForLang(lang, $"Peak {rest}", $"最大 {rest}", $"峰值 {rest}");
            return true;
        }
        if (s.StartsWith("运行 ", StringComparison.Ordinal))
        {
            string up = FormatUptimeLocalized(s["运行 ".Length..], lang);
            result = ForLang(lang, $"Up {up}", $"稼働 {up}", $"運行 {up}");
            return true;
        }
        if (startsDigit && s[^1] == '分' && DynamicRegexes.Uptime.IsMatch(s))
        {
            result = FormatUptimeLocalized(s, lang);
            return true;
        }

        // 3. 设备页汇总、24h 电量历史与外设状态
        if (s.StartsWith("已连接", StringComparison.Ordinal))
        {
            var mDev = DynamicRegexes.Dev.Match(s);
            if (mDev.Success)
            {
                string cnt = mDev.Groups[1].Value;
                string min = mDev.Groups[2].Success ? mDev.Groups[2].Value : "";
                string chg = mDev.Groups[3].Success ? mDev.Groups[3].Value : "";
                string en = $"{cnt} connected" + (min.Length > 0 ? $" · Min {min}%" : "") + (chg.Length > 0 ? $" · {chg} charging" : "");
                string ja = $"{cnt}台接続中" + (min.Length > 0 ? $" · 最低 {min}%" : "") + (chg.Length > 0 ? $" · {chg}台充電中" : "");
                string tw = $"已連線 {cnt} 台裝置" + (min.Length > 0 ? $" · 最低電量 {min}%" : "") + (chg.Length > 0 ? $" · {chg} 台充電中" : "");
                result = ForLang(lang, en, ja, tw);
                return true;
            }
        }
        if (s.StartsWith("24h ", StringComparison.Ordinal))
        {
            if (s.StartsWith("24h 记录 ", StringComparison.Ordinal))
            {
                var m24One = DynamicRegexes.Hist24One.Match(s);
                if (m24One.Success)
                {
                    string p = m24One.Groups[1].Value;
                    result = ForLang(lang, $"24h logged {p}%", $"24h 記録 {p}%", $"24h 記錄 {p}%");
                    return true;
                }
            }
            if (s.Contains('→'))
            {
                var m24Range = DynamicRegexes.Hist24Range.Match(s);
                if (m24Range.Success)
                {
                    string a = m24Range.Groups[1].Value, b = m24Range.Groups[2].Value, lo = m24Range.Groups[3].Value;
                    result = ForLang(lang, $"24h {a}→{b}% · Low {lo}%", $"24h {a}→{b}% · 最低 {lo}%", $"24h {a}→{b}% · 低 {lo}%");
                    return true;
                }
            }
        }
        if (s.StartsWith("剩余 ", StringComparison.Ordinal))
        {
            var mRemTime = DynamicRegexes.RemTime.Match(s);
            if (mRemTime.Success)
            {
                string h = mRemTime.Groups[1].Value, m = mRemTime.Groups[2].Value;
                result = ForLang(lang, $"{h}h {m}m left", $"残り {h}時間 {m}分", $"剩餘 {h}h {m}m");
                return true;
            }
        }
        if (s.StartsWith("充电中 · ", StringComparison.Ordinal))
        {
            var mChgVolt = DynamicRegexes.ChgVolt.Match(s);
            if (mChgVolt.Success)
            {
                string v = mChgVolt.Groups[1].Value;
                result = ForLang(lang, $"Charging · {v}", $"充電中 · {v}", $"充電中 · {v}");
                return true;
            }
        }
        if (s.StartsWith("无线控制器 #", StringComparison.Ordinal))
        {
            var mCtrlIdx = DynamicRegexes.CtrlIdx.Match(s);
            if (mCtrlIdx.Success)
            {
                string n = mCtrlIdx.Groups[1].Value;
                result = ForLang(lang, $"Wireless Controller #{n}", $"ワイヤレスコントローラー #{n}", $"無線控制器 #{n}");
                return true;
            }
        }
        if (s.StartsWith("显示器 ", StringComparison.Ordinal))
        {
            var mDispIdx = DynamicRegexes.DispIdx.Match(s);
            if (mDispIdx.Success)
            {
                string n = mDispIdx.Groups[1].Value;
                result = ForLang(lang, $"Display {n}", $"ディスプレイ {n}", $"顯示器 {n}");
                return true;
            }
        }

        // 4. AI 额度汇总、模型明细、倒计时与状态
        if (startsDigit && s[^1] == '余')
        {
            var mPctRem = DynamicRegexes.PctRem.Match(s);
            if (mPctRem.Success)
            {
                string num = mPctRem.Groups[1].Value;
                result = ForLang(lang, $"{num} left", $"残{num}", $"{num}餘");
                return true;
            }
        }
        if (s.StartsWith("今日", StringComparison.Ordinal) && s.Contains("7日", StringComparison.Ordinal))
        {
            var mAiSum = DynamicRegexes.AiSum.Match(s);
            if (mAiSum.Success)
            {
                string d1 = mAiSum.Groups[1].Value, d7 = mAiSum.Groups[2].Value;
                result = ForLang(lang, $"Today {d1} · 7d {d7}", $"今日 {d1} · 7日 {d7}", $"今日 {d1} · 7日 {d7}");
                return true;
            }
        }
        if (s.StartsWith("更新于：", StringComparison.Ordinal) || s.StartsWith("更新于 ", StringComparison.Ordinal))
        {
            string ts = s[4..].TrimStart();
            result = ForLang(lang, $"Updated {ts}", $"更新 {ts}", $"更新於 {ts}");
            return true;
        }
        if (s.EndsWith("模型明细", StringComparison.Ordinal))
        {
            var mModelDetail = DynamicRegexes.ModelDetail.Match(s);
            if (mModelDetail.Success)
            {
                string name = TranslateCore(mModelDetail.Groups[1].Value, lang, allowZhTwFallback: false);
                result = ForLang(lang, $"{name} · Models", $"{name} · モデル内訳", $"{name} · 模型明細");
                return true;
            }
        }
        if (s.StartsWith("合计", StringComparison.Ordinal))
        {
            var mModelTotal = DynamicRegexes.ModelTotal.Match(s);
            if (mModelTotal.Success)
            {
                string n = mModelTotal.Groups[1].Value;
                string en = n == "1" ? "Total (1 model)" : $"Total ({n} models)";
                result = ForLang(lang, en, $"合計（{n} モデル）", $"合計（{n} 個模型）");
                return true;
            }
        }
        if (startsDigit && s.EndsWith("分后", StringComparison.Ordinal))
        {
            var mCdMin = DynamicRegexes.CdMin.Match(s);
            if (mCdMin.Success)
            {
                string m = mCdMin.Groups[1].Value;
                result = ForLang(lang, $"in {m}m", $"{m}分後", $"{m}分後");
                return true;
            }
            if (s.Contains('时'))
            {
                var mCdHm = DynamicRegexes.CdHm.Match(s);
                if (mCdHm.Success)
                {
                    string h = mCdHm.Groups[1].Value, m = mCdHm.Groups[2].Value;
                    result = ForLang(lang, $"in {h}h {m}m", $"{h}時間{m}分後", $"{h}時{m}分後");
                    return true;
                }
            }
        }
        if (startsDigit && s.EndsWith("时后", StringComparison.Ordinal) && s.Contains('天'))
        {
            var mCdDh = DynamicRegexes.CdDh.Match(s);
            if (mCdDh.Success)
            {
                string d = mCdDh.Groups[1].Value, h = mCdDh.Groups[2].Value;
                result = ForLang(lang, $"in {d}d {h}h", $"{d}日{h}時間後", $"{d}天{h}時後");
                return true;
            }
        }
        if (s.StartsWith("余 ", StringComparison.Ordinal))
        {
            var mQuotaRem = DynamicRegexes.QuotaRem.Match(s);
            if (mQuotaRem.Success)
            {
                string r = mQuotaRem.Groups[1].Value, t = mQuotaRem.Groups[2].Value;
                result = ForLang(lang, $"{r}/{t} left", $"残 {r}/{t}", $"餘 {r}/{t}");
                return true;
            }
        }
        if (s.StartsWith("额度 ", StringComparison.Ordinal))
        {
            var mQuotaIdx = DynamicRegexes.QuotaIdx.Match(s);
            if (mQuotaIdx.Success)
            {
                string n = mQuotaIdx.Groups[1].Value;
                result = ForLang(lang, $"Quota {n}", $"クォータ {n}", $"額度 {n}");
                return true;
            }
        }
        if (s.StartsWith("限流暂停至 ", StringComparison.Ordinal))
        {
            var mRateLim = DynamicRegexes.RateLim.Match(s);
            if (mRateLim.Success)
            {
                string t = mRateLim.Groups[1].Value;
                result = ForLang(lang, $"Rate-limited until {t}", $"{t} までレート制限中", $"限流暫停至 {t}");
                return true;
            }
        }
        if (s.StartsWith("接口", StringComparison.Ordinal) && s.Contains("429 限流", StringComparison.Ordinal))
        {
            var mRate429 = DynamicRegexes.Rate429.Match(s);
            if (mRate429.Success)
            {
                string t = mRate429.Groups[1].Value;
                result = ForLang(lang, $"HTTP 429 rate-limited; paused until {t}", $"HTTP 429 レート制限中（{t} まで一時停止）", $"介面 429 限流，暫停至 {t}");
                return true;
            }
        }
        if (s.Contains("接口返回 HTTP ", StringComparison.Ordinal))
        {
            var mApiHttp = DynamicRegexes.ApiHttp.Match(s);
            if (mApiHttp.Success)
            {
                string src = mApiHttp.Groups[1].Value;
                string code = mApiHttp.Groups[2].Value;
                string srcEn = src == "官网" ? "Official " : (src.Length > 0 ? src + " " : "");
                string srcJa = src == "官网" ? "公式 " : (src.Length > 0 ? src + " " : "");
                string srcTw = src == "官网" ? "官網" : src;
                result = ForLang(lang, $"{srcEn}API returned HTTP {code}", $"{srcJa}API が HTTP {code} を返しました", $"{srcTw}介面傳回 HTTP {code}");
                return true;
            }
        }
        if (s.StartsWith("Kimi 开放平台 · ", StringComparison.Ordinal))
        {
            var mKimiSite = DynamicRegexes.KimiSite.Match(s);
            if (mKimiSite.Success)
            {
                string site = TranslateCore(mKimiSite.Groups[1].Value, lang, allowZhTwFallback: false);
                result = ForLang(lang, $"Kimi Open Platform · {site}", $"Kimi オープンプラットフォーム · {site}", $"Kimi 開放平台 · {site}");
                return true;
            }
        }
        if (s.StartsWith("已登录 · v", StringComparison.Ordinal))
        {
            var mLoggedVer = DynamicRegexes.LoggedVer.Match(s);
            if (mLoggedVer.Success)
            {
                string v = mLoggedVer.Groups[1].Value;
                result = ForLang(lang, $"Signed in · {v}", $"ログイン済み · {v}", $"已登入 · {v}");
                return true;
            }
        }
        if (s.Contains("；本地今日 ", StringComparison.Ordinal))
        {
            var mLocalAppend = DynamicRegexes.LocalAppend.Match(s);
            if (mLocalAppend.Success)
            {
                string pre = TranslateCore(mLocalAppend.Groups[1].Value, lang, allowZhTwFallback: false);
                string d1 = mLocalAppend.Groups[2].Value, d7 = mLocalAppend.Groups[3].Value;
                result = ForLang(lang, $"{pre}; Local Today {d1} / 7d {d7}", $"{pre}；ローカル今日 {d1} / 7日 {d7}", $"{pre}；本機今日 {d1} / 7日 {d7}");
                return true;
            }
        }
        if (s.Contains('—') && s.Contains("输入 $", StringComparison.Ordinal))
        {
            var mPriceRow = DynamicRegexes.PriceRow.Match(s);
            if (mPriceRow.Success)
            {
                string mk = mPriceRow.Groups[1].Value, inp = mPriceRow.Groups[2].Value, outp = mPriceRow.Groups[3].Value;
                result = ForLang(lang, $"{mk}  —  In {inp} / Out {outp}", $"{mk}  —  入力 {inp} / 出力 {outp}", $"{mk}  —  輸入 {inp} / 輸出 {outp}");
                return true;
            }
        }
        if (s.StartsWith("请重新在浏览器登录 ", StringComparison.Ordinal))
        {
            var mReLogin = DynamicRegexes.ReLogin.Match(s);
            if (mReLogin.Success)
            {
                string dom = mReLogin.Groups[1].Value;
                result = ForLang(lang, $"Please sign in again at {dom}", $"{dom} にブラウザで再ログインしてください", $"請重新在瀏覽器登入 {dom}");
                return true;
            }
        }
        if (s.StartsWith("请在设置中点击「浏览器登录 ", StringComparison.Ordinal))
        {
            var mClickLogin = DynamicRegexes.ClickLogin.Match(s);
            if (mClickLogin.Success)
            {
                string dom = mClickLogin.Groups[1].Value;
                result = ForLang(lang, $"Click 'Browser Login {dom}' in Settings (sent only to official site, stored encrypted)", $"設定で「ブラウザログイン {dom}」をクリックしてください（公式サイトのみ送信・暗号化保存）", $"請在設定中點擊「瀏覽器登入 {dom}」（僅發往官網，本機加密儲存）");
                return true;
            }
        }
        if (s.StartsWith("请在本机登录 ", StringComparison.Ordinal))
        {
            var mLocalLogin = DynamicRegexes.LocalLogin.Match(s);
            if (mLocalLogin.Success)
            {
                string lbl = mLocalLogin.Groups[1].Value;
                result = ForLang(lang, $"Sign in to {lbl} Desktop/CLI locally or enter credentials in Settings", $"{lbl} デスクトップ/CLI でログインするか設定で認証情報を入力してください", $"請在本機登入 {lbl} 桌面版/CLI 或在設定填寫憑據");
                return true;
            }
        }
        if (s.StartsWith("× 异常：", StringComparison.Ordinal))
        {
            string ex = s["× 异常：".Length..];
            result = ForLang(lang, $"× Error: {ex}", $"× エラー：{ex}", $"× 例外：{ex}");
            return true;
        }

        // 5. 剪贴板相对时间、条数、行数与图片预览模板
        if (startsDigit && s[^1] == '条')
        {
            var mItems = DynamicRegexes.Items.Match(s);
            if (mItems.Success)
            {
                string n = mItems.Groups[1].Value;
                string en = n == "1" ? "1 item" : $"{n} items";
                result = ForLang(lang, en, $"{n} 件", $"{n} 筆");
                return true;
            }
        }
        if ((c0 == '+' || startsDigit) && s[^1] == '行')
        {
            var mLines = DynamicRegexes.Lines.Match(s);
            if (mLines.Success)
            {
                string plus = mLines.Groups[1].Value;
                string n = mLines.Groups[2].Value;
                string en = n == "1" ? $"{plus}1 line" : $"{plus}{n} lines";
                result = ForLang(lang, en, $"{plus}{n} 行", $"{plus}{n} 行");
                return true;
            }
        }
        if ((c0 == '（' || c0 == '(') && s.Contains("图片条目，", StringComparison.Ordinal))
        {
            var mImgItem = DynamicRegexes.ImgItem.Match(s);
            if (mImgItem.Success)
            {
                string kb = mImgItem.Groups[1].Value;
                result = ForLang(lang, $"(Image item, {kb} KB)", $"（画像項目、{kb} KB）", $"（圖片項目，{kb} KB）");
                return true;
            }
        }
        if (startsDigit && s.EndsWith("按 Esc 快速关闭", StringComparison.Ordinal))
        {
            var mImgEsc = DynamicRegexes.ImgEsc.Match(s);
            if (mImgEsc.Success)
            {
                string info = mImgEsc.Groups[1].Value;
                result = ForLang(lang, $"{info} · Press Esc to close", $"{info} · Esc キーで閉じる", $"{info} · 按 Esc 快速關閉");
                return true;
            }
        }
        if (s.StartsWith("剪贴板图片 · ", StringComparison.Ordinal))
        {
            var mImgTitle = DynamicRegexes.ImgTitle.Match(s);
            if (mImgTitle.Success)
            {
                string src = mImgTitle.Groups[1].Value;
                result = ForLang(lang, $"Clipboard Image · {src}", $"クリップボード画像 · {src}", $"剪貼簿圖片 · {src}");
                return true;
            }
        }
        if (s.StartsWith("图片 ", StringComparison.Ordinal))
        {
            if (s.Contains('×'))
            {
                var mImgDim = DynamicRegexes.ImgDim.Match(s);
                if (mImgDim.Success)
                {
                    string dim = mImgDim.Groups[1].Value;
                    result = ForLang(lang, $"Image {dim}", $"画像 {dim}", $"圖片 {dim}");
                    return true;
                }
            }
            if (s.EndsWith(" KB", StringComparison.Ordinal))
            {
                var mImgKb = DynamicRegexes.ImgKb.Match(s);
                if (mImgKb.Success)
                {
                    string kb = mImgKb.Groups[1].Value;
                    result = ForLang(lang, $"Image {kb} KB", $"画像 {kb} KB", $"圖片 {kb} KB");
                    return true;
                }
            }
        }
        if (s.StartsWith("文件中转", StringComparison.Ordinal))
        {
            var mFileTray = DynamicRegexes.FileTray.Match(s);
            if (mFileTray.Success)
            {
                string n = mFileTray.Groups[1].Value;
                result = ForLang(lang, $"File Tray ({n}) · Click to reveal", $"ファイルトレイ（{n}）· クリックで表示", $"檔案中轉（{n}）· 點擊定位");
                return true;
            }
        }
        if (startsDigit && s[^1] == '前')
        {
            var mRel = DynamicRegexes.Rel.Match(s);
            if (mRel.Success)
            {
                string n = mRel.Groups[1].Value, u = mRel.Groups[2].Value;
                result = u switch
                {
                    "秒" => ForLang(lang, $"{n}s ago", $"{n}秒前", $"{n}秒前"),
                    "分钟" => ForLang(lang, $"{n}m ago", $"{n}分前", $"{n}分鐘前"),
                    "小时" => ForLang(lang, $"{n}h ago", $"{n}時間前", $"{n}小時前"),
                    _ => ForLang(lang, $"{n}d ago", $"{n}日前", $"{n}天前"),
                };
                return true;
            }
        }

        // 6. 内存清理反馈 / 秒数选项
        if (s.StartsWith("已释放 ", StringComparison.Ordinal))
        {
            string mb = s["已释放 ".Length..];
            result = ForLang(lang, $"Freed {mb}", $"{mb} 解放済み", $"已釋放 {mb}");
            return true;
        }
        if (startsDigit && (s[^1] == '秒' || s.EndsWith("秒（默认）", StringComparison.Ordinal)))
        {
            var mSec = DynamicRegexes.Sec.Match(s);
            if (mSec.Success)
            {
                string n = mSec.Groups[1].Value;
                bool isDef = s.Contains("默认", StringComparison.Ordinal);
                result = isDef
                    ? ForLang(lang, $"{n}s (Default)", $"{n}秒（既定）", $"{n} 秒（預設）")
                    : ForLang(lang, $"{n}s", $"{n}秒", $"{n} 秒");
                return true;
            }
        }

        // 7. 设置失败 / 保存失败前缀
        if (s.StartsWith("设置失败：", StringComparison.Ordinal))
        {
            string inner = TranslateCore(s["设置失败：".Length..], lang, allowZhTwFallback: true);
            result = ForLang(lang, $"Failed: {inner}", $"設定失敗：{inner}", $"設定失敗：{inner}");
            return true;
        }
        if (s.StartsWith("✓ 已保存到 ", StringComparison.Ordinal))
        {
            string p = s["✓ 已保存到 ".Length..];
            result = ForLang(lang, $"✓ Saved to {p}", $"✓ 保存しました：{p}", $"✓ 已儲存至 {p}");
            return true;
        }
        if (s.StartsWith("✓ 已写回剪贴板（", StringComparison.Ordinal))
        {
            string ts = s["✓ 已写回剪贴板（".Length..].TrimEnd('）', ')');
            result = ForLang(lang, $"✓ Copied back to clipboard ({ts})", $"✓ クリップボードへ書き戻しました ({ts})", $"✓ 已寫回剪貼簿（{ts}）");
            return true;
        }
        if (s.StartsWith("保存失败：", StringComparison.Ordinal))
        {
            string inner = s["保存失败：".Length..];
            result = ForLang(lang, $"Save failed: {inner}", $"保存失敗：{inner}", $"儲存失敗：{inner}");
            return true;
        }
        if (s.StartsWith("当前值：", StringComparison.Ordinal))
        {
            string val = s["当前值：".Length..];
            result = ForLang(lang, $"Current: {val}", $"現在値：{val}", $"目前值：{val}");
            return true;
        }
        if (s.EndsWith(" · 管理员权限正常", StringComparison.Ordinal))
        {
            var mPawnOk = DynamicRegexes.PawnOk.Match(s);
            if (mPawnOk.Success)
            {
                string pre = TranslateCore(mPawnOk.Groups[1].Value, lang, allowZhTwFallback: true);
                result = ForLang(lang, $"{pre} · Admin privileges OK", $"{pre} · 管理者権限正常", $"{pre} · 管理員權限正常");
                return true;
            }
        }
        if (s.EndsWith("（需以管理员重启后读取温度）", StringComparison.Ordinal))
        {
            var mPawnAdm = DynamicRegexes.PawnAdm.Match(s);
            if (mPawnAdm.Success)
            {
                string pre = TranslateCore(mPawnAdm.Groups[1].Value, lang, allowZhTwFallback: true);
                result = ForLang(lang, $"{pre} (Restart as Admin to read temperatures)", $"{pre}（温度取得には管理者として再起動が必要）", $"{pre}（需以管理員重啟後讀取溫度）");
                return true;
            }
        }
        if (s.StartsWith("已请求", StringComparison.Ordinal) && s.Contains("无线网络", StringComparison.Ordinal))
        {
            var mWlanReq = DynamicRegexes.WlanReq.Match(s);
            if (mWlanReq.Success)
            {
                bool on = mWlanReq.Groups[1].Value == "开启";
                string nic = mWlanReq.Groups[2].Value;
                result = on
                    ? ForLang(lang, $"Requested Wi-Fi ON ({nic})", $"Wi-Fi オンを要求しました（{nic}）", $"已請求開啟無線網路（{nic}）")
                    : ForLang(lang, $"Requested Wi-Fi OFF ({nic})", $"Wi-Fi オフを要求しました（{nic}）", $"已請求關閉無線網路（{nic}）");
                return true;
            }
        }
        if (s.Contains("蓝牙服务失败", StringComparison.Ordinal))
        {
            var mBtErr = DynamicRegexes.BtErr.Match(s);
            if (mBtErr.Success)
            {
                string act = mBtErr.Groups[1].Value, err = mBtErr.Groups[2].Value;
                result = act switch
                {
                    "启动" => ForLang(lang, $"Failed to start Bluetooth service (error {err})", $"Bluetooth サービスの開始に失敗（エラー {err}）", $"啟動藍牙服務失敗（錯誤碼 {err}）"),
                    "停止" => ForLang(lang, $"Failed to stop Bluetooth service (error {err})", $"Bluetooth サービスの停止に失敗（エラー {err}）", $"停止藍牙服務失敗（錯誤碼 {err}）"),
                    _ => ForLang(lang, $"Failed to toggle Bluetooth service (error {err})", $"Bluetooth サービスの切替に失敗（エラー {err}）", $"切換藍牙服務失敗（錯誤碼 {err}）"),
                };
                return true;
            }
        }
        if (s.StartsWith("无法监听系统通知：", StringComparison.Ordinal))
        {
            string err = s["无法监听系统通知：".Length..];
            result = ForLang(lang, $"Cannot monitor system notifications: {err}", $"システム通知を監視できません：{err}", $"無法監聽系統通知：{err}");
            return true;
        }
        if (s.StartsWith("自启程序不存在：", StringComparison.Ordinal))
        {
            var mExeMiss = DynamicRegexes.ExeMiss.Match(s);
            if (mExeMiss.Success)
            {
                string exe = mExeMiss.Groups[1].Value;
                bool task = mExeMiss.Groups[2].Value == "创建计划任务";
                result = task
                    ? ForLang(lang, $"Executable not found: {exe}; startup task not created", $"実行ファイルが見つかりません：{exe}（タスク未作成）", $"自啟程式不存在：{exe}，未建立工作排程")
                    : ForLang(lang, $"Executable not found: {exe}; auto-start not configured", $"実行ファイルが見つかりません：{exe}（自動起動未登録）", $"自啟程式不存在：{exe}，未寫入開機自啟");
                return true;
            }
        }
        if (startsDigit && s.EndsWith("确认仅用外接屏", StringComparison.Ordinal))
        {
            var mRevert = DynamicRegexes.Revert.Match(s);
            if (mRevert.Success)
            {
                string n = mRevert.Groups[1].Value;
                result = ForLang(lang, $"Restoring in {n}s · Click 'Keep Off' to confirm external-only", $"{n}秒後に自動復帰 · 「オフを維持」で外部ディスプレイのみ使用", $"{n} 秒後自動恢復 · 點「保持關閉」確認僅用外接螢幕");
                return true;
            }
        }
        if (startsDigit && s.EndsWith("不确认会自动打开", StringComparison.Ordinal))
        {
            var mMacRevert = DynamicRegexes.MacRevert.Match(s);
            if (mMacRevert.Success)
            {
                string n = mMacRevert.Groups[1].Value;
                result = ForLang(lang, $"Restoring in {n}s · Re-enables automatically unless confirmed", $"{n}秒後に自動復帰 · 未確認時は自動でオンに戻ります", $"{n} 秒後自動恢復 · 不確認會自動開啟");
                return true;
            }
        }
        if (s.StartsWith("恢复预设", StringComparison.Ordinal))
        {
            var mPreset = DynamicRegexes.Preset.Match(s);
            if (mPreset.Success)
            {
                string pct = mPreset.Groups[1].Value;
                result = ForLang(lang, $"Restore Preset ({pct}%)", $"プリセット適用 ({pct}%)", $"恢復預設 ({pct}%)");
                return true;
            }
        }
        if (s.StartsWith("预设 ", StringComparison.Ordinal))
        {
            var mPresetVal = DynamicRegexes.PresetVal.Match(s);
            if (mPresetVal.Success)
            {
                string pct = mPresetVal.Groups[1].Value;
                result = ForLang(lang, $"Preset {pct}%", $"プリセット {pct}%", $"預設 {pct}%");
                return true;
            }
        }
        if (s.StartsWith("档 ", StringComparison.Ordinal))
        {
            var mModeIdx = DynamicRegexes.ModeIdx.Match(s);
            if (mModeIdx.Success)
            {
                string n = mModeIdx.Groups[1].Value;
                result = ForLang(lang, $"Mode {n}", $"モード {n}", $"檔 {n}");
                return true;
            }
        }
        if (s.StartsWith("独立浏览器登录 ", StringComparison.Ordinal))
        {
            var mBrowserLogin = DynamicRegexes.BrowserLogin.Match(s);
            if (mBrowserLogin.Success)
            {
                string dom = mBrowserLogin.Groups[1].Value;
                result = ForLang(lang, $"Isolated Browser Login ({dom})", $"独立ブラウザでログイン ({dom})", $"獨立瀏覽器登入 {dom}");
                return true;
            }
        }
        if (s.StartsWith("已以独立临时配置打开 ", StringComparison.Ordinal))
        {
            var mIsoOpen = DynamicRegexes.IsoOpen.Match(s);
            if (mIsoOpen.Success)
            {
                string url = mIsoOpen.Groups[1].Value;
                result = ForLang(lang, $"Opened {url} in an isolated profile (won't affect your main browser). Paste Cookie/Token below after signing in.", $"独立した一時プロファイルで {url} を開きました（通常のブラウザには影響しません）。ログイン後に Cookie/Token を下欄に貼り付けて保存してください。", $"已以獨立臨時設定檔開啟 {url}（不影響日常瀏覽器）。登入後可將 Cookie/Token 貼上至下方儲存。");
                return true;
            }
        }
        if (s.StartsWith("未检测到独立 Chromium 内核浏览器", StringComparison.Ordinal))
        {
            var mDefOpen = DynamicRegexes.DefOpen.Match(s);
            if (mDefOpen.Success)
            {
                string url = mDefOpen.Groups[1].Value;
                result = ForLang(lang, $"No isolated Chromium browser found; opened {url} in your default browser.", $"独立対応の Chromium ブラウザが見つからないため、既定のブラウザで {url} を開きました。", $"未偵測到獨立 Chromium 核心瀏覽器，已用系統預設瀏覽器開啟 {url}。");
                return true;
            }
        }
        if (s.StartsWith("打开浏览器失败：", StringComparison.Ordinal))
        {
            string err = s["打开浏览器失败：".Length..];
            result = ForLang(lang, $"Failed to open browser: {err}", $"ブラウザを開けませんでした：{err}", $"開啟瀏覽器失敗：{err}");
            return true;
        }
        if (s.StartsWith("仅发往 ", StringComparison.Ordinal))
        {
            var mOnlyTo = DynamicRegexes.OnlyTo.Match(s);
            if (mOnlyTo.Success)
            {
                string url = mOnlyTo.Groups[1].Value;
                result = ForLang(lang, $"Sent only to {url}", $"{url} のみに送信", $"僅發往 {url}");
                return true;
            }
        }
        if (s.StartsWith("✓ 已加密保存，仅发往 ", StringComparison.Ordinal))
        {
            var mSavedTo = DynamicRegexes.SavedTo.Match(s);
            if (mSavedTo.Success)
            {
                string url = mSavedTo.Groups[1].Value;
                result = ForLang(lang, $"✓ Encrypted & saved — sent only to {url}", $"✓ 暗号化保存しました（{url} のみに送信）", $"✓ 已加密儲存，僅發往 {url}");
                return true;
            }
        }

        // 8. macOS 屏幕控制、自动亮度跟随与快捷键报错模板
        if (s.StartsWith("正在跟随内建屏：", StringComparison.Ordinal))
        {
            var mFollowOk = DynamicRegexes.FollowOk.Match(s);
            if (mFollowOk.Success)
            {
                string src = mFollowOk.Groups[1].Value, cnt = mFollowOk.Groups[2].Value;
                result = ForLang(lang, $"Following built-in: {src}% · Adjusted {cnt}", $"内蔵画面に追従中：{src}% · {cnt} 台調整済み", $"正在跟隨內建螢幕：{src}% · 已調 {cnt} 台");
                return true;
            }
        }
        if (s.StartsWith("无法读取内建屏，已暂停跟随：", StringComparison.Ordinal))
        {
            string inner = TranslateCore(s["无法读取内建屏，已暂停跟随：".Length..], lang, allowZhTwFallback: false);
            result = ForLang(lang, $"Cannot read built-in display; auto-follow paused: {inner}", $"内蔵ディスプレイを読み取れず追従を一時停止：{inner}", $"無法讀取內建螢幕，已暫停跟隨：{inner}");
            return true;
        }
        if (s.StartsWith("自动亮度有屏暂停：", StringComparison.Ordinal))
        {
            string rest = s["自动亮度有屏暂停：".Length..];
            string[] parts = rest.Split('；');
            for (int i = 0; i < parts.Length; i++)
                parts[i] = TranslateCore(parts[i], lang, allowZhTwFallback: false);
            string joined = string.Join(lang == AppLanguage.En ? "; " : "；", parts);
            result = ForLang(lang, $"Auto brightness paused: {joined}", $"自動輝度が一部の画面で一時停止：{joined}", $"自動亮度有螢幕暫停：{joined}");
            return true;
        }
        if (s.Contains('：')
            && (s.EndsWith("亮度读不到", StringComparison.Ordinal)
                || s.EndsWith("亮度读取失败", StringComparison.Ordinal)
                || s.EndsWith("写入未确认，已暂停", StringComparison.Ordinal)
                || s.EndsWith("写入失败", StringComparison.Ordinal)))
        {
            var mDispFail = DynamicRegexes.DispFail.Match(s);
            if (mDispFail.Success)
            {
                string name = mDispFail.Groups[1].Value, reason = mDispFail.Groups[2].Value;
                string rLoc = reason switch
                {
                    "亮度读不到" => ForLang(lang, "brightness unreadable", "輝度を読み取れません", "亮度無法讀取"),
                    "亮度读取失败" => ForLang(lang, "brightness read failed", "輝度の取得に失敗", "亮度讀取失敗"),
                    "写入未确认，已暂停" => ForLang(lang, "write unconfirmed, paused", "書込未確認のため一時停止", "寫入未確認，已暫停"),
                    _ => ForLang(lang, "write failed", "書き込み失敗", "寫入失敗"),
                };
                result = ForLang(lang, $"{name}: {rLoc}", $"{name}：{rLoc}", $"{name}：{rLoc}");
                return true;
            }
        }
        if (s.StartsWith("亮度：", StringComparison.Ordinal) || s.StartsWith("对比度：", StringComparison.Ordinal))
        {
            string[] lines = s.Split('\n');
            var sb = new StringBuilder();
            for (int i = 0; i < lines.Length; i++)
            {
                if (i > 0) sb.Append('\n');
                string ln = lines[i];
                if (ln.StartsWith("亮度：", StringComparison.Ordinal))
                {
                    string inner = TranslateCore(ln["亮度：".Length..], lang, allowZhTwFallback: false);
                    sb.Append(ForLang(lang, $"Brightness: {inner}", $"輝度：{inner}", $"亮度：{inner}"));
                }
                else if (ln.StartsWith("对比度：", StringComparison.Ordinal))
                {
                    string inner = TranslateCore(ln["对比度：".Length..], lang, allowZhTwFallback: false);
                    sb.Append(ForLang(lang, $"Contrast: {inner}", $"コントラスト：{inner}", $"對比度：{inner}"));
                }
                else
                {
                    sb.Append(TranslateCore(ln, lang, allowZhTwFallback: false));
                }
            }
            result = sb.ToString();
            return true;
        }
        if (s.StartsWith("无法读取内置屏幕亮度", StringComparison.Ordinal))
        {
            var mBuiltinRead = DynamicRegexes.BuiltinRead.Match(s);
            if (mBuiltinRead.Success)
            {
                string st = mBuiltinRead.Groups[1].Value;
                result = ForLang(lang, $"Cannot read built-in display brightness ({st}).", $"内蔵ディスプレイの輝度を取得できません（{st}）。", $"無法讀取內建螢幕亮度（{st}）。");
                return true;
            }
        }
        if (s.StartsWith("系统拒绝设置内置屏幕亮度", StringComparison.Ordinal))
        {
            var mBuiltinSet = DynamicRegexes.BuiltinSet.Match(s);
            if (mBuiltinSet.Success)
            {
                string st = mBuiltinSet.Groups[1].Value;
                result = ForLang(lang, $"System rejected built-in brightness update ({st}).", $"システムが内蔵輝度の設定を拒否しました（{st}）。", $"系統拒絕設定內建螢幕亮度（{st}）。");
                return true;
            }
        }
        if (s.StartsWith("快捷键注册失败：", StringComparison.Ordinal))
        {
            var mHkFail = DynamicRegexes.HkFail.Match(s);
            if (mHkFail.Success)
            {
                string code = mHkFail.Groups[1].Value;
                result = ForLang(lang, $"Hotkey registration failed: {code} (-9878 means already used by another app)", $"ショートカット登録失敗：{code}（-9878 は他アプリと競合）", $"快速鍵註冊失敗：{code}（-9878 表示已被其他應用佔用）");
                return true;
            }
        }
        if (s.StartsWith("已切到显示器的色温档位", StringComparison.Ordinal))
        {
            var mCtPreset = DynamicRegexes.CtPreset.Match(s);
            if (mCtPreset.Success)
            {
                string n = mCtPreset.Groups[1].Value;
                result = ForLang(lang, $"Switched to monitor color temp mode (Preset {n})", $"モニターの色温度モードに切替（プリセット {n}）", $"已切至顯示器的色溫檔位（預設 {n}）");
                return true;
            }
        }
        if (s.StartsWith("该显示器不支持色温档位 ", StringComparison.Ordinal))
        {
            var mCtUnsup = DynamicRegexes.CtUnsup.Match(s);
            if (mCtUnsup.Success)
            {
                string n = mCtUnsup.Groups[1].Value;
                result = ForLang(lang, $"Display does not support color temp mode {n}", $"このディスプレイは色温度モード {n} に非対応です", $"該顯示器不支援色溫檔位 {n}");
                return true;
            }
        }
        if (startsDigit && s.Contains("范围外", StringComparison.Ordinal))
        {
            var mOutRange = DynamicRegexes.OutRange.Match(s);
            if (mOutRange.Success)
            {
                string p = mOutRange.Groups[1].Value;
                result = ForLang(lang, $"{p}% (Out of range)", $"{p}%（範囲外）", $"{p}%（範圍外）");
                return true;
            }
        }
        if (s.StartsWith("当前范围 ", StringComparison.Ordinal))
        {
            var mCurRange = DynamicRegexes.CurRange.Match(s);
            if (mCurRange.Success)
            {
                string a = mCurRange.Groups[1].Value, b = mCurRange.Groups[2].Value;
                result = ForLang(lang, $"Range {a}–{b}% (out-of-range values clamp to edge)", $"現在の範囲 {a}–{b}%（範囲外は境界値に丸められます）", $"目前範圍 {a}–{b}%，範圍外會寫入邊界");
                return true;
            }
        }
        if (s.StartsWith("当前亮度 ", StringComparison.Ordinal))
        {
            var mCurBri = DynamicRegexes.CurBri.Match(s);
            if (mCurBri.Success)
            {
                string v = TranslateCore(mCurBri.Groups[1].Value, lang, allowZhTwFallback: false);
                result = ForLang(lang, $"Brightness {v}", $"現在の輝度 {v}", $"目前亮度 {v}");
                return true;
            }
        }
        if (s.StartsWith("当前 ", StringComparison.Ordinal) && s.Contains(" · 预设 ", StringComparison.Ordinal))
        {
            var mCurPreset = DynamicRegexes.CurPreset.Match(s);
            if (mCurPreset.Success)
            {
                string a = mCurPreset.Groups[1].Value, b = mCurPreset.Groups[2].Value, p = mCurPreset.Groups[3].Value;
                result = ForLang(lang, $"Range {a}-{b}% · Preset {p}%", $"範囲 {a}-{b}% · プリセット {p}%", $"目前 {a}-{b}% · 預設 {p}%");
                return true;
            }
        }
        if (s.StartsWith("屏幕 ", StringComparison.Ordinal))
        {
            var mScreenName = DynamicRegexes.ScreenName.Match(s);
            if (mScreenName.Success)
            {
                string nm = mScreenName.Groups[1].Value;
                result = ForLang(lang, $"Display {nm}", $"画面 {nm}", $"螢幕 {nm}");
                return true;
            }
        }
        if (startsDigit && s.Contains("项写入未确认", StringComparison.Ordinal))
        {
            var mUnconf = DynamicRegexes.Unconf.Match(s);
            if (mUnconf.Success)
            {
                string f = mUnconf.Groups[1].Value, t = mUnconf.Groups[2].Value, sk = mUnconf.Groups[3].Value;
                result = ForLang(lang, $"{f}/{t} writes unconfirmed ({sk} skipped)", $"{f}/{t} 項目の書込未確認（{sk} 項目スキップ）", $"{f}/{t} 項寫入未確認（{sk} 項已略過）");
                return true;
            }
        }
        if (s.StartsWith("写入失败：", StringComparison.Ordinal))
        {
            string inner = TranslateCore(s["写入失败：".Length..], lang, allowZhTwFallback: false);
            result = ForLang(lang, $"Write failed: {inner}", $"書き込み失敗：{inner}", $"寫入失敗：{inner}");
            return true;
        }
        if (s.StartsWith("内建屏开关操作失败：", StringComparison.Ordinal))
        {
            string inner = TranslateCore(s["内建屏开关操作失败：".Length..], lang, allowZhTwFallback: false);
            result = ForLang(lang, $"Built-in display toggle failed: {inner}", $"内蔵ディスプレイ切替失敗：{inner}", $"內建螢幕切換操作失敗：{inner}");
            return true;
        }
        if (s.StartsWith("关闭失败：", StringComparison.Ordinal))
        {
            string inner = TranslateCore(s["关闭失败：".Length..], lang, allowZhTwFallback: false);
            result = ForLang(lang, $"Turn-off failed: {inner}", $"オフに失敗：{inner}", $"關閉失敗：{inner}");
            return true;
        }

        // 9. 月历、节假日倒计时、番茄钟与 AirPods 多部件电量动态模板（严格 ^...$ 锚点）
        if (s.StartsWith("还有", StringComparison.Ordinal) && s[^1] == '天')
        {
            var mDaysLeft = DynamicRegexes.DaysLeft.Match(s);
            if (mDaysLeft.Success)
            {
                string n = mDaysLeft.Groups[1].Value;
                string en = n == "1" ? "1 day left" : $"{n} days left";
                result = ForLang(lang, en, $"あと {n} 日", $"還有 {n} 天");
                return true;
            }
        }
        if (s.StartsWith("距离", StringComparison.Ordinal))
        {
            if (s[^1] == '天')
            {
                var mHolidayCd = DynamicRegexes.HolidayCd.Match(s);
                if (mHolidayCd.Success)
                {
                    string name = TranslateCore(mHolidayCd.Groups[1].Value, lang, allowZhTwFallback: false);
                    string n = mHolidayCd.Groups[2].Value;
                    string en = n == "1" ? $"{name} in 1 day" : $"{name} in {n} days";
                    result = ForLang(lang, en, $"{name}まであと {n} 日", $"距離 {name} 還有 {n} 天");
                    return true;
                }
            }
            if (s.EndsWith("就是今天", StringComparison.Ordinal))
            {
                var mHolidayToday = DynamicRegexes.HolidayToday.Match(s);
                if (mHolidayToday.Success)
                {
                    string name = TranslateCore(mHolidayToday.Groups[1].Value, lang, allowZhTwFallback: false);
                    result = ForLang(lang, $"{name} is today", $"今日は{name}", $"距離 {name} 就是今天");
                    return true;
                }
            }
        }
        if (startsDigit && s.Length is >= 7 and <= 8 && s[^1] == '月')
        {
            var mYearMonth = DynamicRegexes.YearMonth.Match(s);
            if (mYearMonth.Success
                && int.TryParse(mYearMonth.Groups[2].Value, out int ymMon) && ymMon is >= 1 and <= 12)
            {
                string yr = mYearMonth.Groups[1].Value;
                result = ForLang(lang, $"{EnMonths[ymMon - 1]} {yr}", $"{yr}年{ymMon}月", $"{yr}年{ymMon}月");
                return true;
            }
        }
        if (startsDigit && s.EndsWith("分钟", StringComparison.Ordinal))
        {
            var mMinPreset = DynamicRegexes.MinPreset.Match(s);
            if (mMinPreset.Success)
            {
                string n = mMinPreset.Groups[1].Value;
                result = ForLang(lang, $"{n} min", $"{n} 分", $"{n} 分鐘");
                return true;
            }
        }
        if ((c0 == 'L' || c0 == '左') && s.Contains('·'))
        {
            var mAirPods = DynamicRegexes.AirPods.Match(s);
            if (mAirPods.Success)
            {
                string l = mAirPods.Groups[1].Value;
                string r = mAirPods.Groups[2].Value;
                string c = mAirPods.Groups[3].Success ? mAirPods.Groups[3].Value : "";
                string en = c.Length > 0 ? $"L {l} · R {r} · Case {c}" : $"L {l} · R {r}";
                string ja = c.Length > 0 ? $"左 {l} · 右 {r} · ケース {c}" : $"左 {l} · 右 {r}";
                string tw = c.Length > 0 ? $"左 {l} · 右 {r} · 盒 {c}" : $"左 {l} · 右 {r}";
                result = ForLang(lang, en, ja, tw);
                return true;
            }
        }

        return false;
    }

    private static readonly string[] EnMonths =
        ["Jan", "Feb", "Mar", "Apr", "May", "Jun", "Jul", "Aug", "Sep", "Oct", "Nov", "Dec"];

    private static string FormatUptimeLocalized(string raw, AppLanguage lang)
    {
        return lang switch
        {
            AppLanguage.En => raw.Replace("天", "d").Replace("时", "h").Replace("分", "m"),
            AppLanguage.Ja => raw.Replace("天", "日").Replace("时", "時間").Replace("分", "分"),
            AppLanguage.ZhTw => raw.Replace("时", "時"),
            _ => raw,
        };
    }

    /// <summary>
    /// 按语言挑选动态模板文本。语义同 <see cref="SelectEntry"/>：只接受 En / Ja / ZhTw，
    /// 简体中文在 T/TryUi 入口提前返回，不应到达。默认分支显式抛出，避免新增语言时静默 fallback 成繁体。
    /// </summary>
    private static string ForLang(AppLanguage lang, string en, string ja, string zhTw) => lang switch
    {
        AppLanguage.En => en,
        AppLanguage.Ja => ja,
        AppLanguage.ZhTw => zhTw,
        _ => throw new ArgumentOutOfRangeException(
            nameof(lang), lang, "ForLang 仅支持 En/Ja/ZhTw；新增语言时必须在此处显式处理"),
    };

    // ==================== 四语言精确界面词典（嵌套静态类按需延迟初始化，简体中文启动零词典构建开销） ====================

    private static class Tables
    {
    internal static readonly Dictionary<string, (string En, string Ja, string ZhTw)> Dict = new(StringComparer.Ordinal)
    {
        // 品牌与窗口标题
        ["BrimPod 设置"] = ("BrimPod Settings", "BrimPod 設定", "BrimPod 設定"),
        ["BrimPod 设置中心"] = ("BrimPod Settings", "BrimPod 設定センター", "BrimPod 設定中心"),
        ["桌面灵动岛"] = ("Desktop Dynamic Capsule", "デスクトップ・カプセル", "桌面靈動膠囊"),

        // 顶栏页签与提示
        ["监控"] = ("Monitor", "モニター", "監控"),
        ["额度"] = ("Quota", "クォータ", "額度"),
        ["媒体"] = ("Media", "メディア", "媒體"),
        ["剪贴板"] = ("Clips", "クリップ", "剪貼簿"),
        ["设备"] = ("Devices", "デバイス", "裝置"),
        ["控制"] = ("Control", "コントロール", "控制"),
        ["屏幕"] = ("Displays", "ディスプレイ", "螢幕"),
        ["系统监控（快捷键 1）"] = ("System Monitor (Key 1)", "システム監視 (キー 1)", "系統監控（快速鍵 1）"),
        ["AI 工具额度与用量（快捷键 2）"] = ("AI Quota & Token Usage (Key 2)", "AI クォータと使用量 (キー 2)", "AI 工具額度與用量（快速鍵 2）"),
        ["媒体播放（快捷键 3）"] = ("Media Playback (Key 3)", "メディア再生 (キー 3)", "媒體播放（快速鍵 3）"),
        ["剪贴板 · 文件中转（快捷键 4）"] = ("Clipboard & File Tray (Key 4)", "クリップボード・ファイルトレイ (キー 4)", "剪貼簿 · 檔案中轉（快速鍵 4）"),
        ["设备电量（快捷键 5）"] = ("Device Battery (Key 5)", "デバイス残量 (キー 5)", "裝置電量（快速鍵 5）"),
        ["显示器 · 控制中心（快捷键 6）"] = ("Displays & Control Center (Key 6)", "ディスプレイ・コントロール (キー 6)", "螢幕 · 控制中心（快速鍵 6）"),
        ["打开设置中心"] = ("Open Settings", "設定を開く", "開啟設定中心"),
        ["收起（Esc）"] = ("Collapse (Esc)", "閉じる (Esc)", "收起（Esc）"),

        // 左侧设置导航
        ["外观"] = ("Appearance", "外観", "外觀"),
        ["行为"] = ("Behavior", "動作", "行為"),
        ["内容"] = ("Content", "コンテンツ", "內容"),
        ["AI 额度"] = ("AI Quota", "AI クォータ", "AI 額度"),
        ["系统"] = ("System", "システム", "系統"),
        ["界面语言"] = ("Language", "表示言語", "介面語言"),

        // 主题、位置、展开方式、收起视图、小形象
        ["深色"] = ("Dark", "ダーク", "深色"),
        ["浅色"] = ("Light", "ライト", "淺色"),
        ["跟随系统+壁纸"] = ("Auto (System + Wallpaper)", "自動（システム＋壁紙）", "跟隨系統+桌布"),
        ["海岛假日 · 自动日夜"] = ("Island Holiday · Auto", "アイランド · 自動昼夜", "海島假日 · 自動日夜"),
        ["海岛假日 · 白天"] = ("Island Holiday · Day", "アイランド · デイ", "海島假日 · 白天"),
        ["海岛假日 · 夜晚"] = ("Island Holiday · Night", "アイランド · ナイト", "海島假日 · 夜晚"),
        ["赛博朋克"] = ("Cyberpunk", "サイバーパンク", "賽博龐克"),
        ["像素方块"] = ("Pixel Block", "ピクセル", "像素方塊"),
        ["顶部"] = ("Top", "上端", "頂部"),
        ["底部"] = ("Bottom", "下端", "底部"),
        ["左侧"] = ("Left", "左端", "左側"),
        ["右侧"] = ("Right", "右端", "右側"),
        ["自由悬浮"] = ("Free Float", "フリー配置", "自由懸浮"),
        ["屏幕自由悬浮"] = ("Free Float Anywhere", "画面内フリー配置", "螢幕自由懸浮"),
        ["锁定当前位置"] = ("Lock Position", "現在位置をロック", "鎖定目前位置"),
        ["锁定胶囊位置"] = ("Lock Capsule Position", "カプセル位置をロック", "鎖定膠囊位置"),
        ["防止误触拖动移位"] = ("Prevent accidental dragging", "誤ドラッグによる移動を防止", "防止誤觸拖曳移位"),
        ["重置位置（顶部居中）"] = ("Reset Position (Top Center)", "位置をリセット（上端中央）", "重設位置（頂部置中）"),
        ["重置位置"] = ("Reset Position", "位置をリセット", "重設位置"),
        ["悬停展开"] = ("Expand on Hover", "ホバーで展開", "懸停展開"),
        ["常驻展开"] = ("Always Expanded", "常に展開", "常駐展開"),
        ["长关"] = ("Click Only", "クリック時のみ", "僅點擊展開"),
        ["仅点击展开"] = ("Expand on Click", "クリックで展開", "僅點擊展開"),
        ["时间胶囊"] = ("Time Capsule", "タイムカプセル", "時間膠囊"),
        ["信息胶囊"] = ("Info Capsule", "情報カプセル", "資訊膠囊"),
        ["仪表盘"] = ("Dashboard", "ダッシュボード", "儀表板"),
        ["媒体律动"] = ("Media Wave", "メディア波形", "媒體律動"),
        ["小形象"] = ("Mini Pet", "ミニペット", "小形象"),
        ["系统读数"] = ("System Stats", "システム数値", "系統讀數"),
        ["设备电量"] = ("Battery", "バッテリー", "裝置電量"),
        ["活动窗口"] = ("Active App", "アクティブウィンドウ", "使用中視窗"),
        ["经典双眼"] = ("Classic Twin-Eye", "クラシック", "經典雙眼"),
        ["独眼"] = ("Cyclops", "モノアイ", "獨眼"),
        ["猫咪"] = ("Kitty", "ネコ", "貓咪"),
        ["机器人"] = ("Bot", "ロボット", "機器人"),
        ["像素"] = ("Pixel", "ピクセル", "像素"),
        ["外星人"] = ("Alien", "エイリアン", "外星人"),
        ["小幽灵"] = ("Ghost", "ゴースト", "小幽靈"),
        ["小青蛙"] = ("Froggy", "カエル", "小青蛙"),
        ["多彩默认（款式专属）"] = ("Vivid (Per-Style)", "ビビッド（既定）", "多彩預設（款式專屬）"),
        ["多彩默认"] = ("Vivid Default", "ビビッド既定", "多彩預設"),
        ["跟随主题色"] = ("Theme Accent", "テーマ色に追従", "跟隨主題色"),
        ["樱花粉"] = ("Sakura Pink", "サクラピンク", "櫻花粉"),
        ["冰晶蓝"] = ("Ice Blue", "アイスブルー", "冰晶藍"),
        ["薄荷绿"] = ("Mint Green", "ミントグリーン", "薄荷綠"),
        ["琥珀金"] = ("Amber Gold", "アンバーゴールド", "琥珀金"),
        ["霓虹紫"] = ("Neon Violet", "ネオンバイオレット", "霓虹紫"),
        ["珊瑚橙"] = ("Coral Orange", "コーラルオレンジ", "珊瑚橙"),
        ["极简纯白"] = ("Pure White", "ピュアホワイト", "極簡純白"),

        // 监控页
        ["内存"] = ("RAM", "メモリ", "記憶體"),
        ["硬盘"] = ("Disk", "ディスク", "硬碟"),
        ["进程榜"] = ("Top Processes", "プロセス", "行程榜"),
        ["任务管理器 ›"] = ("Task Manager ›", "タスクマネージャー ›", "工作管理員 ›"),
        ["采样中…"] = ("Sampling…", "計測中…", "取樣中…"),
        ["今日"] = ("Today", "今日", "今日"),
        ["会话"] = ("Session", "セッション", "工作階段"),
        ["需提权"] = ("Admin Req.", "管理者必要", "需提權"),
        ["需管理员"] = ("Admin Req.", "管理者必要", "需管理員"),
        ["读不到"] = ("N/A", "取得不可", "無法讀取"),
        ["核显无接口"] = ("iGPU N/A", "iGPU 非対応", "內顯無介面"),

        // 网络流量统计子视图
        ["网络流量统计"] = ("Network Traffic", "通信量統計", "網路流量統計"),
        ["统计"] = ("Stats", "統計", "統計"),
        ["统计 ›"] = ("Stats ›", "統計 ›", "統計 ›"),
        ["流量统计"] = ("Traffic Stats", "通信量統計", "流量統計"),
        ["流量统计 ›"] = ("Traffic Stats ›", "通信量統計 ›", "流量統計 ›"),
        ["← 返回监控"] = ("← Monitor", "← モニター", "← 返回監控"),
        ["今日累计"] = ("Today Total", "今日の合計", "今日累計"),
        ["近7日累计"] = ("Last 7 Days", "直近7日合計", "近7日累計"),
        ["近30日累计"] = ("Last 30 Days", "直近30日合計", "近30日累計"),
        ["本次会话"] = ("This Session", "今回セッション", "本次工作階段"),
        ["今日峰值"] = ("Today Peak", "今日の最大速度", "今日峰值"),
        ["峰值"] = ("Peak", "最大", "峰值"),
        ["网卡分项"] = ("Adapters", "アダプター別", "網路卡分項"),
        ["应用流量榜"] = ("App Traffic", "アプリ別通信量", "應用流量榜"),
        ["实时"] = ("Live", "リアルタイム", "即時"),
        ["累计"] = ("Total", "累計", "累計"),
        ["重置"] = ("Reset", "リセット", "重設"),
        ["确认清零?"] = ("Confirm?", "消去確認?", "確認清零?"),
        ["确认清零？"] = ("Confirm?", "消去確認？", "確認清零？"),
        ["需提权统计流量"] = ("Admin required for traffic", "通信量計測には管理者権限が必要", "需提權統計流量"),
        ["暂无活跃网络应用"] = ("No active network apps", "通信中のアプリはありません", "暫無活躍網路應用"),
        ["暂无网卡流量记录"] = ("No adapter traffic recorded", "アダプターの通信履歴がありません", "暫無網路卡流量記錄"),
        ["暂无历史流量记录"] = ("No traffic history yet", "通信履歴がありません", "暫無歷史流量記錄"),
        ["有线网络"] = ("Ethernet", "有線LAN", "有線網路"),
        ["无线网络"] = ("Wi-Fi", "Wi-Fi", "無線網路"),
        ["其他网络"] = ("Other Network", "その他", "其他網路"),
        ["有线"] = ("LAN", "有線", "有線"),
        ["无线"] = ("Wi-Fi", "無線", "無線"),
        ["实时趋势"] = ("Live Trend", "リアルタイム推移", "即時趨勢"),
        ["近7日趋势"] = ("7-Day Trend", "7日間の推移", "近7日趨勢"),
        ["近30日趋势"] = ("30-Day Trend", "30日間の推移", "近30日趨勢"),
        ["连接数"] = ("Connections", "接続数", "連線數"),
        ["活跃连接"] = ("Active Conns", "アクティブ接続", "活躍連線"),

        // 媒体页
        ["播放中"] = ("PLAYING", "再生中", "播放中"),
        ["已暂停"] = ("Paused", "一時停止", "已暫停"),
        ["正在播放"] = ("Now Playing", "再生中", "正在播放"),
        ["暂无正在播放的媒体"] = ("No Active Media Playback", "再生中のメディアはありません", "暫無正在播放的媒體"),
        ["播放音乐或视频时将自动提取封面主色与实时音频律动"] = ("Play music or video to sync artwork aura, lyrics, and live audio spectrum", "音楽や動画を再生するとアートワークと波形が自動連動します", "播放音樂或影片時將自動擷取封面主色與即時音訊律動"),
        ["网易云音乐"] = ("NetEase Music", "NetEase Music", "網易雲音樂"),
        ["QQ 音乐"] = ("QQ Music", "QQ Music", "QQ 音樂"),
        ["浏览器媒体"] = ("Browser Media", "ブラウザ再生", "瀏覽器媒體"),
        ["暂无同步歌词"] = ("No synced lyrics", "同期歌詞なし", "暫無同步歌詞"),

        // AI 额度页
        ["配置"] = ("Configure", "設定", "設定"),
        ["刷新"] = ("Refresh", "更新", "重新整理"),
        ["刷新中"] = ("Syncing…", "更新中…", "更新中"),
        ["尚未启用任何 AI 工具列"] = ("No AI Tool Columns Configured", "AI ツール列が未設定です", "尚未啟用任何 AI 工具欄"),
        ["点击右上角「配置」自动探测或手动添加 AI 额度与 Token 统计"] = ("Click 'Configure' above to auto-detect or add AI quota & token trackers", "右上の「設定」から AI クォータとトークン統計を追加できます", "點擊右上角「設定」自動偵測或手動新增 AI 額度與 Token 統計"),
        ["7日"] = ("7d", "7日", "7日"),
        ["30日"] = ("30d", "30日", "30日"),
        ["模型明细 ›"] = ("Models ›", "モデル内訳 ›", "模型明細 ›"),
        ["← 返回"] = ("← Back", "← 戻る", "← 返回"),
        ["暂无配额数据"] = ("No quota data", "データなし", "暫無配額資料"),
        ["正在读取额度…"] = ("Fetching quota…", "クォータ取得中…", "正在讀取額度…"),
        ["点击查看按模型拆解的 Token 与费用明细"] = ("Click to inspect per-model tokens & cost breakdown", "クリックしてモデル別のトークンと費用を表示", "點擊檢視按模型拆解的 Token 與費用明細"),
        ["暂无本地模型用量记录"] = ("No local model session usage found", "ローカルのモデル使用履歴がありません", "暫無本機模型用量記錄"),

        // 设备电量页
        ["充电中"] = ("Charging", "充電中", "充電中"),
        ["电量低"] = ("Low Battery", "残量低下", "電量低"),
        ["电量偏低"] = ("Battery Low", "残量やや低", "電量偏低"),
        ["已连接"] = ("Connected", "接続済み", "已連線"),
        ["未连接"] = ("Offline", "未接続", "未連線"),
        ["无线鼠标"] = ("Wireless Mouse", "ワイヤレスマウス", "無線滑鼠"),
        ["无线键盘"] = ("Wireless Keyboard", "ワイヤレスキーボード", "無線鍵盤"),
        ["无线耳机"] = ("Wireless Headset", "ワイヤレスヘッドセット", "無線耳機"),
        ["真无线耳机"] = ("Earbuds", "ワイヤレスイヤホン", "真無線耳機"),
        ["无线控制器"] = ("Controller", "コントローラー", "無線控制器"),
        ["本机电池"] = ("Internal Battery", "内蔵バッテリー", "本機電池"),
        ["未检测到带电量汇报的外设或电池"] = ("No Battery-Reporting Devices Detected", "バッテリー対応デバイスが見つかりません", "未偵測到支援電量回報的周邊或電池"),
        ["支持蓝牙耳机 / 手柄、2.4G HID 无线键鼠及本机电池"] = ("Supports Bluetooth headsets/gamepads, 2.4G HID mice/keyboards & laptop battery", "Bluetooth機器、2.4G HID マウス/キーボード、内蔵バッテリーに対応", "支援藍牙耳機 / 手把、2.4G HID 無線鍵鼠及本機電池"),

        // 剪贴板 · 文件中转站 · 控制中心
        ["导出"] = ("Export", "書き出し", "匯出"),
        ["清空"] = ("Clear", "クリア", "清空"),
        ["全部"] = ("All", "すべて", "全部"),
        ["常用"] = ("Pinned", "ピン留め", "常用"),
        ["链接"] = ("Links", "リンク", "連結"),
        ["代码"] = ("Code", "コード", "程式碼"),
        ["颜色"] = ("Color", "カラー", "顏色"),
        ["图片"] = ("Image", "画像", "圖片"),
        ["文本"] = ("Text", "テキスト", "文字"),
        ["刚刚"] = ("Just now", "たった今", "剛剛"),
        ["导出全部剪贴板条目到下载文件夹"] = ("Export all clipboard items to Downloads", "クリップボード履歴をダウンロードに書き出す", "匯出全部剪貼簿項目至下載資料夾"),
        ["清空非常驻记录"] = ("Clear unpinned history", "ピン留め以外の履歴を消去", "清空非常駐記錄"),
        ["暂无剪贴板记录"] = ("Clipboard History Empty", "クリップボード履歴はありません", "暫無剪貼簿記錄"),
        ["复制文本、链接、代码或截图后会自动收纳于此"] = ("Copied text, links, code snippets, and screenshots appear here automatically", "コピーしたテキスト・リンク・コード・画像が自動保存されます", "複製文字、連結、程式碼或截圖後會自動收納於此"),
        ["标记/取消常驻（不被自动淘汰）"] = ("Pin / Unpin item", "ピン留め切替（自動消去から保護）", "標記/取消常駐（不被自動淘汰）"),
        ["删除此条记录"] = ("Delete item", "この項目を削除", "刪除此筆記錄"),
        ["点击条目写回剪贴板 · 星标常驻 · 右键更多操作"] = ("Click to copy back · Star to pin · Right-click for more", "クリックでコピー · スターで固定 · 右クリックで詳細", "點擊項目寫回剪貼簿 · 星號常駐 · 右鍵更多操作"),
        ["文件中转站"] = ("File Drop Tray", "ファイルトレイ", "檔案中轉站"),
        ["拖入暂存 · 按住拖出 · 右键移除"] = ("Drop in to stage · Drag out · Right-click to remove", "ドロップで一時保管 · ドラッグで取出 · 右クリックで削除", "拖入暫存 · 按住拖出 · 右鍵移除"),
        ["拖放文件到岛体"] = ("Drop Files onto Capsule", "カプセルにファイルをドロップ", "拖放檔案到膠囊"),
        ["跨窗口快速暂存与拖出"] = ("Quickly stage & drag files across windows", "ウィンドウ間でファイルを素早く一時受け渡し", "跨視窗快速暫存與拖出"),
        ["系统音量"] = ("Volume", "システム音量", "系統音量"),
        ["麦克风"] = ("Mic", "マイク", "麥克風"),
        ["切换麦克风静音"] = ("Toggle microphone mute", "マイクのミュートを切替", "切換麥克風靜音"),
        ["静音"] = ("Mute", "ミュート", "靜音"),
        ["已静音"] = ("Muted", "ミュート中", "已靜音"),
        ["取消静音"] = ("Unmute", "ミュート解除", "取消靜音"),
        ["音量"] = ("Volume", "音量", "音量"),
        ["切换"] = ("Toggle", "切替", "切換"),
        ["设置"] = ("Settings", "設定", "設定"),
        ["蓝牙"] = ("Bluetooth", "Bluetooth", "藍牙"),
        ["系统浅色模式"] = ("System Light Mode", "システムライトモード", "系統淺色模式"),
        ["即时切换 Windows 深/浅色"] = ("Toggle Windows dark / light theme instantly", "Windows のダーク／ライトを即時切替", "即時切換 Windows 深/淺色"),
        ["护眼夜灯"] = ("Night Light", "ナイトライト", "護眼夜燈"),
        ["暖色温护眼，数秒生效"] = ("Warm color filter for eye comfort", "暖色フィルターで目の負担を軽減", "暖色溫護眼，數秒生效"),
        ["鼠标穿透"] = ("Click-Through", "クリックスルー", "滑鼠穿透"),
        ["不拦截点击 · 适合游戏"] = ("Pass clicks through · Ideal for gaming", "クリックを透過 · ゲームに最適", "不攔截點擊 · 適合遊戲"),
        ["内存清理"] = ("RAM Trim", "メモリ解放", "記憶體清理"),
        ["清理"] = ("Clean", "解放", "清理"),
        ["释放进程空闲工作集"] = ("Trim idle process working sets", "待機プロセスのメモリを解放", "釋放行程閒置工作集"),
        ["电源计划"] = ("Power Plan", "電源プラン", "電源計畫"),
        ["锁屏"] = ("Lock", "ロック", "鎖定螢幕"),
        ["睡眠"] = ("Sleep", "スリープ", "睡眠"),
        ["系统："] = ("OS:", "OS:", "系統："),
        ["网络"] = ("Network", "ネットワーク", "網路"),
        ["声音"] = ("Sound", "サウンド", "音效"),
        ["显示"] = ("Display", "ディスプレイ", "顯示"),
        ["电源"] = ("Power", "電源", "電源"),
        ["滚轮切收起视图/顶栏切页 · 1–6 直达页签 · Esc 收起 · Ctrl+Alt+Space 展开"] = ("Wheel: switch view/tab · 1–6: jump to tab · Esc: collapse · Ctrl+Alt+Space: toggle", "ホイール：表示/タブ切替 · 1–6：タブ移動 · Esc：閉じる · Ctrl+Alt+Space：展開", "滾輪切收起視圖/頂欄切頁 · 1–6 直達分頁 · Esc 收起 · Ctrl+Alt+Space 展開"),

        // 瞬态通知 Live Activity & 托盘右键菜单 & 弹窗
        ["高温预警"] = ("Thermal Alert", "高温警告", "高溫預警"),
        // 告警浮条的精确文案（2026-12-08）：Windows 端原写 "高温告警" / "本机低电"，
        // 词典里只有相近的「高温预警」，实际走的是繁体字表兜底而非精确词条。补上，两端共用。
        ["高温告警"] = ("High Temperature", "高温アラート", "高溫告警"),
        ["本机低电"] = ("Low Battery", "バッテリー残量低下", "本機低電"),
        ["配额预警"] = ("Quota Alert", "クォータ警告", "配額預警"),
        ["展开 / 收起"] = ("Expand / Collapse", "展開 / 折りたたみ", "展開 / 收起"),
        ["设置中心…"] = ("Settings…", "設定…", "設定中心…"),
        ["收起样式"] = ("Capsule View", "カプセル表示", "收起樣式"),
        ["自动轮换（小形象 ⇄ 信息胶囊）"] = ("Auto-Cycle (Pet ⇄ Info)", "自動切替（ペット ⇄ 情報）", "自動輪換（小形象 ⇄ 資訊膠囊）"),
        ["胶囊造型与装饰"] = ("Capsule Shape & Decor", "カプセル形状と装飾", "膠囊造型與裝飾"),
        ["贴顶刘海造型（关闭为悬浮胶囊）"] = ("Top Notch Mode (Off = Floating Pill)", "ノッチ形状（オフでフローティング）", "貼頂瀏海造型（關閉為懸浮膠囊）"),
        ["字母标识环 C/M/G/D"] = ("Letter Rings (C/M/G/D)", "文字リング C/M/G/D", "字母標識環 C/M/G/D"),
        ["信息胶囊：数字主角样式"] = ("Info Capsule: Bold Readouts", "情報カプセル：数値強調", "資訊膠囊：數字主角樣式"),
        ["工具"] = ("Tools", "ツール", "工具"),
        ["清空文件中转列表"] = ("Clear File Drop Tray", "ファイルトレイを空にする", "清空檔案中轉清單"),
        ["清空剪贴板历史"] = ("Clear Clipboard History", "クリップボード履歴を消去", "清空剪貼簿歷史"),
        ["打开文件中转目录"] = ("Open File Tray Folder", "ファイルトレイフォルダを開く", "開啟檔案中轉目錄"),
        ["以管理员重启并开启免弹窗自启"] = ("Restart as Admin & Enable UAC-Free Auto-Start", "管理者として再起動し UAC なし自動起動を有効化", "以管理員重啟並開啟免彈窗自啟"),
        ["以管理员重启（仅本次）"] = ("Restart as Admin (This Session)", "管理者として再起動（今回のみ）", "以管理員重啟（僅本次）"),
        ["仅本次以管理员重启"] = ("Restart as Admin Once", "今回のみ管理者として再起動", "僅本次以管理員重啟"),
        ["退出"] = ("Quit", "終了", "結束"),
        ["全选"] = ("Select All", "すべて選択", "全選"),
        ["完成"] = ("Done", "完了", "完成"),
        ["关闭"] = ("Close", "閉じる", "關閉"),
        ["确定"] = ("OK", "OK", "確定"),
        ["取消"] = ("Cancel", "キャンセル", "取消"),
        ["应用"] = ("Apply", "適用", "套用"),
        ["保存"] = ("Save", "保存", "儲存"),
        ["删除"] = ("Delete", "削除", "刪除"),
        ["自定义"] = ("Customize", "カスタマイズ", "自訂"),
        ["复制全部"] = ("Copy All", "すべてコピー", "複製全部"),
        ["复制文本"] = ("Copy Text", "テキストをコピー", "複製文字"),
        ["复制图片"] = ("Copy Image", "画像をコピー", "複製圖片"),
        ["存到下载"] = ("Save to Downloads", "ダウンロードに保存", "存到下載"),
        ["查看详情"] = ("View Details", "詳細を表示", "檢視詳情"),
        ["预览大图"] = ("Preview Image", "画像をプレビュー", "預覽大圖"),
        ["在浏览器打开"] = ("Open in Browser", "ブラウザで開く", "在瀏覽器開啟"),
        ["固定常驻"] = ("Pin Item", "ピン留め", "固定常駐"),
        ["取消常驻"] = ("Unpin Item", "ピン留め解除", "取消常駐"),
        ["剪贴板详情"] = ("Clipboard Details", "クリップボード詳細", "剪貼簿詳情"),
        ["剪贴板图片预览"] = ("Clipboard Image Preview", "画像プレビュー", "剪貼簿圖片預覽"),
        ["按 Esc 快速关闭"] = ("Press Esc to close", "Esc キーで閉じる", "按 Esc 快速關閉"),
        ["✓ 已复制到剪贴板"] = ("✓ Copied to clipboard", "✓ コピーしました", "✓ 已複製到剪貼簿"),
        ["✓ 已复制图片，可直接 Ctrl+V 粘贴"] = ("✓ Image copied (Ctrl+V to paste)", "✓ 画像をコピーしました (Ctrl+V)", "✓ 已複製圖片，可直接 Ctrl+V 貼上"),
        ["类型"] = ("Type", "種類", "類型"),
        ["时间"] = ("Time", "時刻", "時間"),
        ["大小"] = ("Size", "サイズ", "大小"),
        ["行数"] = ("Lines", "行数", "行數"),
        ["字符"] = ("Chars", "文字数", "字元"),
        ["状态"] = ("Status", "状態", "狀態"),
        ["★ 常驻不淘汰"] = ("★ Pinned", "★ ピン留め", "★ 常駐不淘汰"),
        ["点击胶囊切换模块显隐；上方为每秒刷新的真实数据预览。"] = ("Click chips to toggle modules; live preview updates every second.", "チップをクリックして表示項目を切替（上部にリアルタイムプレビュー）。", "點擊膠囊切換模組顯隱；上方為每秒更新的真實資料預覽。"),

        // 设置中心详细卡片与行
        ["全部重置"] = ("Reset All", "すべてリセット", "全部重設"),
        ["再点一次确认重置"] = ("Click Again to Confirm", "もう一度クリックで確定", "再點一次確認重設"),
        ["外观设置"] = ("Appearance", "外観設定", "外觀設定"),
        ["外观与时间胶囊"] = ("Appearance & Capsule", "外観とカプセル", "外觀與時間膠囊"),
        ["面板主题"] = ("Theme", "テーマ", "面板主題"),
        ["停靠边缘"] = ("Screen Edge", "画面の端", "停靠邊緣"),
        ["收起视图"] = ("Collapsed View", "折りたたみ表示", "收起視圖"),
        ["默认收起样式"] = ("Default Capsule View", "既定のカプセル表示", "預設收起樣式"),
        ["小形象款式"] = ("Pet Style", "ペットスタイル", "小形象款式"),
        ["小形象配色"] = ("Pet Color", "ペットカラー", "小形象配色"),
        ["胶囊造型与装饰（Mac 同款）"] = ("Capsule Shape & Styling", "カプセル形状とスタイル", "膠囊造型與裝飾"),
        ["液态玻璃折光质感"] = ("Liquid Glass Refraction", "リキッドガラス質感", "液態玻璃折光質感"),
        ["自然融合（默认）"] = ("Soft Blend (Default)", "ナチュラル（既定）", "自然融合（預設）"),
        ["低调微光"] = ("Subtle Gleam", "控えめな微光", "低調微光"),
        ["晶莹通透"] = ("Crystal Clear", "クリスタル高光沢", "晶瑩通透"),
        ["关闭（经典纯色）"] = ("Off (Classic Solid)", "オフ（クラシック単色）", "關閉（經典純色）"),
        ["贴顶刘海造型（关闭为默认悬浮纯圆角时间胶囊）"] = ("Top Notch Shape (Off = Floating Rounded Pill)", "上端ノッチ形状（オフ＝角丸フローティング）", "貼頂瀏海造型（關閉為預設懸浮純圓角膠囊）"),
        ["刘海融合造型（顶部凹弧贴边）"] = ("Top Notch Blend", "ノッチ融合スタイル", "瀏海融合造型（頂部凹弧貼邊）"),
        ["字母标识环（圆环内显示 C / M / G / D，关闭显示矢量图标）"] = ("Letter Gauge Rings (C / M / G / D inside rings)", "文字ゲージリング（C / M / G / D を表示）", "字母標識環（圓環內顯示 C / M / G / D，關閉顯示圖示）"),
        ["字母标识环 C / M / G / D"] = ("Letter Gauge Rings (C / M / G / D)", "文字ゲージリング C / M / G / D", "字母標識環 C / M / G / D"),
        ["信息胶囊数字主角样式（大号粗体百分比，关闭为时间同级经典版）"] = ("Bold Numeric Readouts in Info Capsule", "情報カプセルの数値を大きく強調表示", "資訊膠囊數字主角樣式（大號粗體百分比）"),
        ["信息胶囊：数字主角大字版"] = ("Info Capsule: Large Bold Numbers", "情報カプセル：大型太字数値", "資訊膠囊：數字主角大字版"),
        ["展开方式"] = ("Expand Trigger", "展開トリガー", "展開方式"),
        ["悬停/常驻/长关"] = ("Hover / Pinned / Click", "ホバー / 常時 / クリック", "懸停/常駐/僅點擊"),
        ["行为开关"] = ("Behavior & Automation", "動作オプション", "行為開關"),
        ["交互与行为"] = ("Interaction & Behavior", "操作と動作", "互動與行為"),
        ["最大化时缩成指示条"] = ("Shrink to Slim Indicator on Maximized Window", "ウィンドウ最大化時にスリムバーへ縮小", "最大化時縮成指示條"),
        ["全屏游戏/视频时自动隐藏"] = ("Auto-Hide in Fullscreen Games & Videos", "フルスクリーンゲーム／動画で自動非表示", "全螢幕遊戲/影片時自動隱藏"),
        ["长期显示灵动岛（全屏/最大化也不隐藏，与上方避让互斥）"] = ("Always Show Capsule (Never hide in fullscreen/maximized)", "常に表示（フルスクリーンでも非表示にしない）", "長期顯示靈動島（全螢幕/最大化也不隱藏，與上方避讓互斥）"),
        ["长期小形象（鼠标悬停展开信息，与自动轮换互斥）"] = ("Persistent Mini Pet (Expand on hover, disables auto-cycle)", "常時ミニペット（ホバーで展開、自動切替と排他）", "長期小形象（滑鼠懸停展開資訊，與自動輪換互斥）"),
        ["长期小形象（悬停展开，与自动轮换互斥）"] = ("Persistent Mini Pet (Expand on hover)", "常時ミニペット（ホバーで展開）", "長期小形象（懸停展開，與自動輪換互斥）"),
        ["小形象 ⇄ 信息胶囊 自动轮换"] = ("Auto-Cycle Mini Pet ⇄ Info Capsule", "ミニペット ⇄ 情報カプセル 自動切替", "小形象 ⇄ 資訊膠囊 自動輪換"),
        ["小形象展示时长"] = ("Pet Display Duration", "ペット表示時間", "小形象展示時長"),
        ["信息胶囊展示时长"] = ("Info Capsule Duration", "情報カプセル表示時間", "資訊膠囊展示時長"),
        ["鼠标穿透（只显示不拦截，游戏适用）"] = ("Click-Through Mode (Pass mouse input to games)", "クリックスルー（マウス操作を透過）", "滑鼠穿透（只顯示不攔截，遊戲適用）"),
        ["软件渲染（更省 CPU 和内存，重启后生效）"] = ("Software Rendering (lower CPU & memory, applies after restart)", "ソフトウェアレンダリング（CPU とメモリを節約、再起動後に適用）", "軟體渲染（更省 CPU 與記憶體，重新啟動後生效）"),
        ["鼠标穿透（游戏防误触）"] = ("Click-Through Mode", "クリックスルー（誤操作防止）", "滑鼠穿透（遊戲防誤觸）"),
        ["常驻置顶"] = ("Always on Top", "常に最前面に表示", "常駐置頂"),
        ["启动时自动关闭内建屏"] = ("Auto Turn Off Built-in Display at Launch", "起動時に内蔵ディスプレイを自動オフ", "啟動時自動關閉內建螢幕"),
        ["数据刷新率"] = ("Sampling Interval", "更新間隔", "資料更新率"),
        ["0.5 秒（流畅）"] = ("0.5s (Fast)", "0.5秒（高速）", "0.5 秒（流暢）"),
        ["1 秒（推荐）"] = ("1s (Recommended)", "1秒（推奨）", "1 秒（推薦）"),
        ["2 秒（省电）"] = ("2s (Power Saver)", "2秒（省電力）", "2 秒（省電）"),
        ["5 秒（最省）"] = ("5s (Ultra Low)", "5秒（超省電力）", "5 秒（最省）"),
        ["高温告警（超阈值弹浮条提醒）"] = ("High Temperature Live Alert", "高温アラート通知", "高溫告警（超閾值彈浮條提醒）"),
        ["告警阈值"] = ("Temperature Threshold", "温度しきい値", "告警閾值"),
        ["80°（敏感）"] = ("80°C (Sensitive)", "80°C（敏感）", "80°（敏感）"),
        ["90°（默认 · 红温档）"] = ("90°C (Default)", "90°C（既定）", "90°（預設 · 紅溫檔）"),
        ["95°（宽松）"] = ("95°C (Relaxed)", "95°C（緩め）", "95°（寬鬆）"),
        ["低电量告警（拔电且低于阈值时弹浮条提醒）"] = ("Low Battery Live Alert", "低バッテリーアラート通知", "低電量告警（拔電且低於閾值時彈浮條提醒）"),
        ["低电量告警（拔电且低于阈值时提醒）"] = ("Low Battery Alert When Discharging", "放電中の低バッテリーアラート", "低電量告警（拔電且低於閾值時提醒）"),
        ["低电告警阈值"] = ("Low Battery Threshold", "低バッテリーしきい値", "低電告警閾值"),
        ["外设分级低电提醒（10% 严重 / 5% 紧急）"] = ("Tiered Peripheral Alerts (10% Critical / 5% Emergency)", "周辺機器の段階別低下警告（10% 重度 / 5% 緊急）", "外設分級低電提醒（10% 嚴重 / 5% 緊急）"),
        ["记录电量历史（仅本地，保留 30 天）"] = ("Record Battery History (Local Only, 30 Days)", "バッテリー履歴を記録（ローカルのみ・30 日間）", "記錄電量歷史（僅本機，保留 30 天）"),
        ["严重低电"] = ("Critical Battery", "バッテリー重度低下", "嚴重低電"),
        ["紧急低电"] = ("Emergency Battery", "バッテリー緊急低下", "緊急低電"),
        ["本地 AI 访问（MCP 只读）"] = ("Local AI Access (Read-Only MCP)", "ローカル AI アクセス（読み取り専用 MCP）", "本機 AI 存取（唯讀 MCP）"),
        ["允许本地 AI 客户端只读查询硬件与 AI 额度（默认关闭）"] = ("Allow local AI clients to read hardware & AI quota via --mcp (off by default)", "ローカル AI クライアントの読み取り専用 MCP 照会を許可（既定オフ）", "允許本機 AI 用戶端唯讀查詢硬體與 AI 額度（預設關閉）"),
        ["复制 MCP 配置"] = ("Copy MCP Config", "MCP 設定をコピー", "複製 MCP 設定"),
        ["复制 AI 配置指令"] = ("Copy AI Setup Prompt", "AI 向け設定指示をコピー", "複製 AI 設定指令"),
        ["快捷接入"] = ("Quick Setup", "クイック接続", "快速存取"),
        ["已复制"] = ("Copied", "コピー済み", "已複製"),
        ["20%（默认）"] = ("20% (Default)", "20%（既定）", "20%（預設）"),
        ["全局快捷键与手势速查"] = ("Global Shortcuts & Gestures", "ショートカットとジェスチャー", "全域快速鍵與手勢速查"),
        ["全局快捷键与手势"] = ("Global Shortcuts & Gestures", "ショートカットとジェスチャー", "全域快速鍵與手勢"),
        ["天气"] = ("Weather", "天気", "天氣"),
        ["天气城市"] = ("Weather City", "天気の都市", "天氣城市"),
        ["天气城市（中/英文）"] = ("Weather City", "都市名（英語／日本語／中国語）", "天氣城市（中/英文）"),
        ["留空自动定位"] = ("Auto-locate if empty", "空欄で自動取得", "留空自動定位"),
        ["自动定位（按 IP）"] = ("Auto-Locate (IP)", "自動位置取得 (IP)", "自動定位（依 IP）"),
        ["自定义城市…"] = ("Custom City…", "都市を入力…", "自訂城市…"),
        ["显示项自定义"] = ("Customize Modules", "表示モジュールの編集", "顯示項自訂"),
        ["仪表盘显示项"] = ("Dashboard Modules", "ダッシュボード項目", "儀表板顯示項"),
        ["信息胶囊显示项"] = ("Info Capsule Modules", "情報カプセル項目", "資訊膠囊顯示項"),
        ["监控页显示项"] = ("Monitor Page Modules", "モニターページ項目", "監控頁顯示項"),
        ["剪贴板保留与隐私保护"] = ("Clipboard Retention & Privacy", "クリップボード保持とプライバシー", "剪貼簿保留與隱私保護"),
        ["剪贴板与天气"] = ("Clipboard & Weather", "クリップボードと天気", "剪貼簿與天氣"),
        ["历史保留策略"] = ("Retention Policy", "履歴保持期間", "歷史保留策略"),
        ["剪贴板保留策略"] = ("Clipboard Retention", "履歴保持期間", "剪貼簿保留策略"),
        ["退出时清除（纯内存）"] = ("Session Only (RAM)", "終了時に消去（メモリのみ）", "結束時清除（純記憶體）"),
        ["保留 1 天"] = ("Keep 1 Day", "1日間保持", "保留 1 天"),
        ["保留 7 天"] = ("Keep 7 Days", "7日間保持", "保留 7 天"),
        ["保留 30 天"] = ("Keep 30 Days", "30日間保持", "保留 30 天"),
        ["追加排除进程"] = ("Excluded Processes", "除外プロセス名", "追加排除行程"),

        // 系统与更新、自启、驱动、AI 设置
        ["开机自动启动"] = ("Launch at Login", "ログイン時に自動起動", "開機自動啟動"),
        ["管理员权限自启（免 UAC 弹窗）"] = ("Run as Admin at Login (Skip UAC)", "管理者権限で自動起動（UAC なし）", "管理員權限自啟（免 UAC 彈窗）"),
        ["已启用管理员计划任务：每次开机（及手动双击图标）均自动以管理员运行，免 UAC 弹窗、无需手动切换。"] = ("Admin Task active: launches elevated at login and on desktop icon double-click with zero UAC prompts.", "管理者タスク有効：起動時およびアイコン起動時に UAC なしで自動的に管理者実行されます。", "已啟用管理員工作排程：每次開機（及手動雙擊圖示）均自動以管理員執行，免 UAC 彈窗、無需手動切換。"),
        ["当前为普通权限自启：开机无法直接读取 CPU 温度，建议开启「管理员权限自启」免去每次手动切换。"] = ("Standard auto-start active: enable 'Run as Admin at Login' above to read CPU temps without switching manually.", "現在は通常権限の自動起動です：CPU 温度取得には上の「管理者権限で自動起動」を有効にしてください。", "目前為一般權限自啟：開機無法直接讀取 CPU 溫度，建議開啟「管理員權限自啟」免去每次手動切換。"),
        ["监控网卡"] = ("Network Adapter", "監視ネットワークアダプター", "監控網路卡"),
        ["自动选择"] = ("Auto Select", "自動選択", "自動選擇"),
        ["版本与更新"] = ("Version & Updates", "バージョンと更新", "版本與更新"),
        ["检查更新"] = ("Check for Updates", "更新を確認", "檢查更新"),
        ["检查中…"] = ("Checking…", "確認中…", "檢查中…"),
        ["前往下载"] = ("Download", "ダウンロード", "前往下載"),
        ["查看发布页"] = ("Releases Page", "リリースページ", "檢視發佈頁"),
        ["正在连接 GitHub 检查最新版本…"] = ("Checking GitHub Releases for updates…", "GitHub で最新バージョンを確認中…", "正在連線 GitHub 檢查最新版本…"),
        ["GitHub 接口访问受限（稍后重试或直接打开 Releases 页面查看）"] = ("GitHub API rate-limited (try later or open Releases page)", "GitHub API 制限中（後で再試行するかリリースページを開いてください）", "GitHub 介面存取受限（稍後重試或直接開啟 Releases 頁面檢視）"),
        ["检查更新超时，请检查网络连接"] = ("Update check timed out", "更新確認がタイムアウトしました", "檢查更新逾時，請檢查網路連線"),
        ["权限与免弹窗自启"] = ("Admin Privileges & UAC-Free Startup", "管理者権限と UAC なし自動起動", "權限與免彈窗自啟"),
        ["读取 Intel / AMD CPU 温度需要管理员权限与 PawnIO 驱动。点击下方按钮即可一步提权重启并自动配置「免 UAC 弹窗管理员开机自启」，以后开机或双击图标都将自动以管理员身份运行。"] = ("Reading Intel / AMD CPU temperatures requires Administrator privileges and the signed PawnIO driver. Click below to elevate once and configure UAC-free Admin startup automatically.", "Intel / AMD CPU 温度の取得には管理者権限と PawnIO ドライバが必要です。下のボタンで一度昇格すると、以降は UAC なしで自動起動します。", "讀取 Intel / AMD CPU 溫度需要管理員權限與 PawnIO 驅動。點擊下方按鈕即可一步提權重啟並自動設定「免 UAC 彈窗管理員開機自啟」，以後開機或雙擊圖示都將自動以管理員身分執行。"),
        ["硬件传感器驱动（PawnIO）"] = ("Hardware Sensor Driver (PawnIO)", "ハードウェアセンサードライバ (PawnIO)", "硬體感測器驅動（PawnIO）"),
        ["已通过微软签名的 PawnIO 驱动统一读取 Intel 与 AMD Ryzen CPU 温度/功耗（兼容 Win11 内存完整性，无需手动开关）。"] = ("Uses Microsoft-signed PawnIO driver for Intel & AMD Ryzen CPU temp/power (Win11 Core Isolation compatible).", "Microsoft 署名済み PawnIO ドライバで Intel / AMD CPU の温度・電力を安全に取得します（メモリ整合性対応）。", "已透過微軟簽章的 PawnIO 驅動統一讀取 Intel 與 AMD Ryzen CPU 溫度/功耗（相容 Win11 記憶體完整性）。"),
        ["重新检测"] = ("Re-check", "再検出", "重新偵測"),
        ["下载 PawnIO"] = ("Get PawnIO", "PawnIO を入手", "下載 PawnIO"),
        ["PawnIO 已安装并运行"] = ("PawnIO Installed & Running", "PawnIO 稼働中", "PawnIO 已安裝並執行"),
        ["PawnIO 已安装（服务未启动）"] = ("PawnIO Installed (Service Stopped)", "PawnIO 導入済み（未起動）", "PawnIO 已安裝（服務未啟動）"),
        ["未检测到 PawnIO（CPU 温度需安装）"] = ("PawnIO Not Installed (Required for CPU Temp)", "PawnIO 未検出（CPU温度取得に必要）", "未偵測到 PawnIO（CPU 溫度需安裝）"),
        ["硬件诊断摘要"] = ("Hardware Diagnostics", "ハードウェア診断", "硬體診斷摘要"),
        ["复制诊断信息"] = ("Copy Diagnostics", "診断情報をコピー", "複製診斷資訊"),
        ["AI 额度与统计"] = ("AI Quota & Token Accounting", "AI クォータとトークン統計", "AI 額度與統計"),
        ["自动探测工具"] = ("Auto-Detect Tools", "ツール自動検出", "自動偵測工具"),
        ["+ 添加列"] = ("+ Add Column", "+ 列を追加", "+ 新增欄"),
        ["立即刷新"] = ("Refresh Now", "今すぐ更新", "立即重新整理"),
        ["测试连接"] = ("Test", "接続テスト", "測試連線"),
        ["正在测试…"] = ("Testing…", "テスト中…", "正在測試…"),
        ["配额来源"] = ("Quota Source", "クォータ取得元", "配額來源"),
        ["统计应用"] = ("Session Logs", "統計対象アプリ", "統計應用"),
        ["目标金额"] = ("Budget ($)", "目標金額 ($)", "目標金額"),
        ["API 密钥"] = ("API Key", "API キー", "API 金鑰"),
        ["浏览器凭据"] = ("Web Session", "ブラウザ認証情報", "瀏覽器憑據"),
        ["显示剩余额度（关=已用 / 开=剩余）"] = ("Show Remaining Quota (Off = Used / On = Left)", "残りクォータを表示（オフ＝使用率／オン＝残量）", "顯示剩餘額度（關=已用 / 開=剩餘）"),
        ["收起胶囊嵌套多环（最多 3 层）"] = ("Nested Concentric Rings in Capsule (Up to 3)", "カプセルに同心円リングを表示（最大3重）", "收起膠囊巢狀多環（最多 3 層）"),
        ["环内显示工具首字母"] = ("Show Tool Initial Inside Ring", "リング内にツール頭文字を表示", "環內顯示工具首字母"),

        // 显示器 DDC/CI 控制卡、剪贴板操作提示、模块芯片与 AI 详细配置
        ["正在检测显示器控制通道（WMI / DDC-CI）…"] = ("Detecting display control channels (WMI / DDC-CI)…", "ディスプレイ制御チャンネル (WMI / DDC-CI) を検出中…", "正在偵測顯示器控制通道（WMI / DDC-CI）…"),
        ["当前显示器未开放 WMI / DDC-CI 硬件调光接口（外接显示器可在 OSD 菜单中开启 DDC/CI）"] = ("Display hardware dimming (WMI / DDC-CI) unavailable (enable DDC/CI in monitor OSD)", "WMI / DDC-CI 輝度制御が利用できません（モニター OSD で DDC/CI を有効にしてください）", "目前顯示器未開放 WMI / DDC-CI 硬體調光介面（外接顯示器可在 OSD 選單開啟 DDC/CI）"),
        ["内置笔记本屏幕（已关闭）"] = ("Built-in Laptop Display (Turned Off)", "内蔵ノートPCディスプレイ（オフ）", "內建筆電螢幕（已關閉）"),
        ["已保持关闭 · 可随时点击下方恢复内置屏幕"] = ("Kept off · Click below anytime to restore built-in display", "オフを維持中 · 下のボタンからいつでも復帰できます", "已保持關閉 · 可隨時點擊下方恢復內建螢幕"),
        ["恢复内置屏幕"] = ("Restore Built-in Display", "内蔵ディスプレイを復帰", "恢復內建螢幕"),
        ["保持关闭"] = ("Keep Off", "オフを維持", "保持關閉"),
        ["内置屏幕"] = ("Built-in", "内蔵ディスプレイ", "內建螢幕"),
        ["DDC/CI 外接屏"] = ("DDC/CI External", "DDC/CI 外部モニター", "DDC/CI 外接螢幕"),
        ["亮度"] = ("Brightness", "輝度", "亮度"),
        ["快捷："] = ("Presets:", "クイック:", "快速："),
        ["关闭内置屏幕（仅用外接屏 · 15秒安全确认）"] = ("Turn Off Built-in Display (External-only · 15s safety revert)", "内蔵ディスプレイをオフ（外部のみ・15秒安全復帰）", "關閉內建螢幕（僅用外接螢幕 · 15秒安全確認）"),
        ["亮度范围"] = ("Range", "輝度範囲", "亮度範圍"),
        ["护眼 10–90"] = ("Eye-Care 10–90", "アイケア 10–90", "護眼 10–90"),
        ["窄 20–80"] = ("Narrow 20–80", "狭域 20–80", "窄 20–80"),
        ["对比度"] = ("Contrast", "コントラスト", "對比度"),
        ["自动亮度 · 跟随内建屏"] = ("Auto Brightness · Follow Built-in Display", "自動輝度 · 内蔵ディスプレイに追従", "自動亮度 · 跟隨內建螢幕"),
        ["屏幕音量"] = ("Audio", "モニター音量", "螢幕音量"),
        ["屏幕静音"] = ("Mute Display Audio", "モニター消音", "螢幕靜音"),
        ["› 颜色增益（RGB）与预设"] = ("› RGB Gain & Presets", "› RGB ゲインとプリセット", "› 顏色增益（RGB）與預設"),
        ["⌄ 收起颜色与预设"] = ("⌄ Hide RGB & Presets", "⌄ RGB とプリセットを閉じる", "⌄ 收起顏色與預設"),
        ["红增益"] = ("Red", "赤ゲイン", "紅增益"),
        ["绿增益"] = ("Green", "緑ゲイン", "綠增益"),
        ["蓝增益"] = ("Blue", "青ゲイン", "藍增益"),
        ["重置颜色"] = ("Reset RGB", "色リセット", "重設顏色"),
        ["保存为预设"] = ("Save Preset", "プリセット保存", "儲存為預設"),
        ["更新预设"] = ("Update Preset", "プリセット更新", "更新預設"),
        ["读取中…"] = ("Loading…", "読込中…", "讀取中…"),
        ["读取失败"] = ("Unavailable", "取得失敗", "讀取失敗"),
        ["正在清理…"] = ("Cleaning…", "解放中…", "正在清理…"),
        ["清理失败"] = ("Clean failed", "解放失敗", "清理失敗"),

        // 剪贴板右键与底部提示
        ["复制回剪贴板"] = ("Copy to Clipboard", "クリップボードにコピー", "複製回剪貼簿"),
        ["查看大图预览"] = ("Preview Full Image", "大きな画像をプレビュー", "檢視大圖預覽"),
        ["查看完整详情"] = ("View Full Details", "詳細を表示", "檢視完整詳情"),
        ["取消常驻置顶"] = ("Unpin Item", "ピン留め解除", "取消常駐置頂"),
        ["★ 标记为常驻（不淘汰）"] = ("★ Pin Item (Never Evict)", "★ ピン留め（自動消去しない）", "★ 標記為常駐（不淘汰）"),
        ["删除该条"] = ("Delete Item", "この項目を削除", "刪除該筆"),
        ["剪贴板正被其它程序占用，请稍后重试"] = ("Clipboard busy, please try again", "クリップボードが使用中です", "剪貼簿正被其他程式佔用，請稍後重試"),
        ["已取消常驻"] = ("Unpinned", "ピン留めを解除しました", "已取消常駐"),
        ["★ 已标记为常驻（不随上限淘汰）"] = ("★ Pinned (protected from auto-cleanup)", "★ ピン留めしました（自動消去されません）", "★ 已標記為常駐（不隨上限淘汰）"),
        ["已删除该条剪贴板记录"] = ("Clipboard item deleted", "項目を削除しました", "已刪除該筆剪貼簿記錄"),
        ["已清空非常驻记录（常驻项已保留）"] = ("Cleared unpinned items (pinned items kept)", "ピン留め以外の履歴を消去しました", "已清空非常駐記錄（常駐項已保留）"),
        ["✓ 已导出到下载目录并打开"] = ("✓ Exported to Downloads folder", "✓ ダウンロードフォルダへ書き出しました", "✓ 已匯出至下載資料夾並開啟"),
        ["暂无可导出的剪贴板条目"] = ("No clipboard items to export", "書き出す項目がありません", "暫無可匯出的剪貼簿項目"),
        ["原文件已移动或删除，已从列表移除"] = ("Source file moved or deleted; removed from tray", "元ファイルが見つからないためリストから削除しました", "原檔案已移動或刪除，已從清單移除"),

        // 模块显示项设置芯片与自定义城市弹窗
        ["核心柱"] = ("Core Bars", "コアバー", "核心柱"),
        ["CPU 温度"] = ("CPU Temp", "CPU 温度", "CPU 溫度"),
        ["GPU 温度"] = ("GPU Temp", "GPU 温度", "GPU 溫度"),
        ["GPU 使用率"] = ("GPU Load", "GPU 使用率", "GPU 使用率"),
        ["硬盘活动"] = ("Disk Active", "ディスク稼働", "硬碟活動"),
        ["SSD 温度"] = ("SSD Temp", "SSD 温度", "SSD 溫度"),
        ["电池"] = ("Battery", "バッテリー", "電池"),
        ["网速 ↓↑"] = ("Net Speed ↓↑", "通信速度 ↓↑", "網速 ↓↑"),
        ["资源占用(C/M/G)"] = ("Load Dials (C/M/G)", "負荷リング (C/M/G)", "資源佔用(C/M/G)"),
        ["硬盘占用"] = ("Disk Load", "ディスク負荷", "硬碟佔用"),
        ["硬盘温度"] = ("SSD Temp", "SSD 温度", "硬碟溫度"),
        ["电池状态"] = ("Battery", "バッテリー", "電池狀態"),
        ["网速"] = ("Net Speed", "通信速度", "網速"),
        ["CPU 行"] = ("CPU Row", "CPU 行", "CPU 列"),
        ["内存行"] = ("RAM Row", "メモリ行", "記憶體列"),
        ["GPU 行"] = ("GPU Row", "GPU 行", "GPU 列"),
        ["硬盘行"] = ("Disk Row", "ディスク行", "硬碟列"),
        ["网速行"] = ("Network Row", "ネットワーク行", "網速列"),
        ["功耗/主板行"] = ("Power / Board Row", "電力・マザー行", "功耗/主機板列"),
        ["自定义天气城市"] = ("Custom Weather City", "天気の都市を指定", "自訂天氣城市"),
        ["输入中文或英文城市名（如：成都 / Hangzhou）"] = ("Enter city name in English, Japanese, or Chinese (e.g. Tokyo / Seattle)", "都市名を入力してください（例：Tokyo / 東京 / Taipei）", "輸入中文或英文城市名（如：台北 / Taipei）"),
        ["温度监控"] = ("Thermal Sensors", "温度センサー", "溫度監控"),
        ["正常"] = ("Normal", "正常", "正常"),
        ["偏高"] = ("Warm", "やや高温", "偏高"),
        ["过热"] = ("Hot", "高温", "過熱"),
        ["传感器已禁用"] = ("Sensor Disabled", "センサー無効", "感測器已停用"),
        ["托盘 → 以管理员重启 可读取 CPU/GPU 温度"] = ("Tray → Restart as Admin to enable CPU/GPU temps", "トレイ → 管理者として再起動で CPU/GPU 温度を取得", "系統匣 → 以管理員重啟 可讀取 CPU/GPU 溫度"),

        // AI 额度详细配置卡片
        ["配额显示（按需省电模式）"] = ("Quota Display (On-Demand Power Saving)", "クォータ表示（オンデマンド省電力）", "配額顯示（按需省電模式）"),
        ["仅在查看收起态「AI 额度」胶囊或展开面板「额度」页时刷新（3 分钟冷却），离开后零后台轮询、零额外功耗。API 密钥与登录凭据仅通过 Windows DPAPI 加密保存，绝不写入 settings.json。"] = ("Refreshes only when viewing the AI Quota capsule or tab (3-min cooldown), zero background polling otherwise. API keys & credentials are encrypted locally via Windows DPAPI.", "AI クォータ表示中のみ更新（3分クールダウン）し、バックグラウンド通信はゼロです。API キーは Windows DPAPI でローカル暗号化保存されます。", "僅在檢視收起態「AI 額度」膠囊或展開面板「額度」頁時重新整理（3 分鐘冷卻），離開後零背景輪詢。API 金鑰與登入憑據僅透過 Windows DPAPI 加密儲存。"),
        ["显示剩余额度（关 = 已用比例 / 开 = 剩余比例）"] = ("Show Remaining Quota (Off = Used % / On = Remaining %)", "残りクォータ表示（オフ＝使用率／オン＝残量率）", "顯示剩餘額度（關 = 已用比例 / 開 = 剩餘比例）"),
        ["收起胶囊嵌套多环（外→内按短→长周期，最多 3 环）"] = ("Nested Concentric Rings in Capsule (Up to 3 rings)", "カプセルの同心円マルチリング（最大3重）", "收起膠囊巢狀多環（外→內依短→長週期，最多 3 環）"),
        ["监控列配置（每页并排 4 列，点「编辑」展开单列配置）"] = ("Monitored Columns (4 per page, click 'Edit' to expand)", "監視列の設定（1ページ4列、「編集」で詳細展開）", "監控欄設定（每頁並排 4 欄，點「編輯」展開單欄設定）"),
        ["编辑 ▾"] = ("Edit ▾", "編集 ▾", "編輯 ▾"),
        ["收起 ▴"] = ("Fold ▴", "閉じる ▴", "收起 ▴"),
        ["测试"] = ("Test", "テスト", "測試"),
        ["统计应用（Token & 费用）"] = ("Local Session App (Tokens & Cost)", "ローカル集計アプリ（トークン・費用）", "統計應用（Token & 費用）"),
        ["自定义名称"] = ("Custom Label", "カスタム表示名", "自訂名稱"),
        ["目标金额（可选）"] = ("Budget USD (Optional)", "目標金額 USD（任意）", "目標金額（可選）"),
        ["保存密钥"] = ("Save Key", "キー保存", "儲存金鑰"),
        ["清除"] = ("Clear", "消去", "清除"),
        ["退出登录"] = ("Sign Out", "ログアウト", "登出"),
        ["加密保存凭据"] = ("Save Encrypted", "暗号化して保存", "加密儲存憑據"),
        ["联网获取账户额度（关闭后仅统计本地会话 Token）"] = ("Fetch Online Account Quota (Off = Local session tokens only)", "オンライン残高を取得（オフ＝ローカルトークン集計のみ）", "連線取得帳戶額度（關閉後僅統計本機工作階段 Token）"),
        ["自动探测本机工具"] = ("Auto-Detect Local Tools", "ローカルツールを自動検出", "自動偵測本機工具"),
        ["+ 添加一列"] = ("+ Add Column", "+ 列を追加", "+ 新增一欄"),
        ["自定义模型单价覆盖（每百万 Token / USD）"] = ("Custom Model Pricing Override (USD / 1M Tokens)", "モデル単価のカスタム上書き (USD / 100万トークン)", "自訂模型單價覆蓋（每百萬 Token / USD）"),
        ["内置主流模型官方单价 + 每日静默同步 OpenRouter 公开目录；在此添加的单价具有最高优先级。"] = ("Built-in official pricing + daily OpenRouter catalog sync; custom overrides below take highest priority.", "主要モデルの公式単価＋OpenRouter 公開価格表に優先して適用されます。", "內建主流模型官方單價 + 每日同步 OpenRouter 公開目錄；在此新增的單價具有最高優先順序。"),
        ["添加"] = ("Add", "追加", "新增"),
        ["移除"] = ("Remove", "削除", "移除"),

        // macOS 专属菜单 / 面板 / 二级弹窗 / 设置项
        ["剪贴板图片"] = ("Clipboard Image", "クリップボード画像", "剪貼簿圖片"),
        ["点「存到下载」保存为 PNG 文件"] = ("Click 'Save to Downloads' to export PNG", "「ダウンロードに保存」で PNG を書き出し", "點「存到下載」儲存為 PNG 檔案"),
        ["已复制，去目标应用按 ⌘V 粘贴"] = ("Copied — press ⌘V in target app", "コピーしました（⌘V で貼り付け）", "已複製，前往目標應用按 ⌘V 貼上"),
        ["复制失败："] = ("Copy failed: ", "コピー失敗: ", "複製失敗："),
        ["已保存："] = ("Saved: ", "保存完了: ", "已儲存："),
        ["保存失败："] = ("Save failed: ", "保存失敗: ", "儲存失敗："),
        ["复制时间"] = ("Copied At", "コピー時刻", "複製時間"),
        ["字符数"] = ("Chars", "文字数", "字元數"),
        ["常驻（不按保留期清除）"] = ("Pinned (kept across cleanups)", "ピン留め（自動削除対象外）", "常駐（不依保留期清除）"),
        ["文字"] = ("Text", "テキスト", "文字"),
        ["幽灵"] = ("Ghost", "ゴースト", "幽靈"),
        ["青蛙"] = ("Froggy", "カエル", "青蛙"),
        ["可选如 100"] = ("Optional e.g. 100", "任意（例: 100）", "可選如 100"),
        ["已保存在钥匙串"] = ("Saved in Keychain", "キーチェーン保存済み", "已儲存於鑰匙圈"),
        ["输入官方 API 密钥"] = ("Enter official API key", "公式 API キーを入力", "輸入官方 API 金鑰"),
        ["✓ 已加密保存至系统钥匙串"] = ("✓ Encrypted & saved to macOS Keychain", "✓ macOS キーチェーンに暗号化保存しました", "✓ 已加密儲存至系統鑰匙圈"),
        ["独立浏览器登录"] = ("Isolated Browser Login", "分離ブラウザでログイン", "獨立瀏覽器登入"),
        ["已在独立浏览器打开官网；登录后将凭据粘贴至下方保存。"] = ("Opened in isolated browser; paste token below after signing in.", "分離ブラウザで開きました。ログイン後に下の欄へ貼り付けて保存してください。", "已在獨立瀏覽器開啟官網；登入後將憑據貼上至下方儲存。"),
        ["粘贴登录凭据"] = ("Paste session token", "ログイントークンを貼り付け", "貼上登入憑據"),
        ["✓ 已加密保存"] = ("✓ Saved securely", "✓ 暗号化保存しました", "✓ 已加密儲存"),
        ["通过 agy CLI 读取配额(已检测到 agy)"] = ("Read quota via agy CLI (detected)", "agy CLI でクォータを取得（検出済み）", "透過 agy CLI 讀取配額（已偵測到 agy）"),
        ["允许通过 agy CLI 读取(>=5分)"] = ("Allow agy CLI probe (>=5m)", "agy CLI 取得を許可（5分間隔）", "允許透過 agy CLI 讀取（>=5分）"),
        ["屏幕设置"] = ("Display Settings", "ディスプレイ設定", "螢幕設定"),
        ["关闭内建屏"] = ("Turn Off Built-in Display", "内蔵ディスプレイをオフ", "關閉內建螢幕"),
        ["恢复内建屏"] = ("Restore Built-in Display", "内蔵ディスプレイを復元", "恢復內建螢幕"),
        ["显示器控制"] = ("Display Control", "ディスプレイ制御", "顯示器控制"),
        ["打开屏幕控制面板"] = ("Open Display Panel", "ディスプレイパネルを開く", "開啟螢幕控制面板"),
        ["启动时关闭内建屏"] = ("Turn Off Built-in Display at Launch", "起動時に内蔵ディスプレイをオフ", "啟動時關閉內建螢幕"),
        ["收起态装饰"] = ("Capsule Decor", "カプセル装飾", "收起態裝飾"),
        ["胶囊样式"] = ("Capsule Layout", "カプセルスタイル", "膠囊樣式"),
        ["数字主角"] = ("Bold Readouts", "数値強調", "數字主角"),
        ["经典版（时间同级）"] = ("Classic (Balanced)", "クラシック", "經典版（時間同級）"),
        ["刘海融合造型"] = ("Notch Fusion Shape", "ノッチ融合スタイル", "瀏海融合造型"),
        ["剪贴板保留"] = ("Clipboard Retention", "履歴の保持期間", "剪貼簿保留"),
        ["长期小形象（悬停展开信息）"] = ("Always Pet (Hover to Expand)", "常時ペット表示（ホバー展開）", "長期小形象（懸停展開資訊）"),
        ["电量充足"] = ("Healthy", "良好", "電量充足"),
        ["笔记本屏幕"] = ("Built-in Display", "内蔵ディスプレイ", "筆電螢幕"),
        ["关闭内置屏幕"] = ("Turn Off Built-in Display", "内蔵画面をオフ", "關閉內建螢幕"),
        ["显示器音量"] = ("Monitor Volume", "モニター音量", "顯示器音量"),
        ["设置与预设"] = ("Settings & Presets", "設定とプリセット", "設定與預設"),
        ["清空文件"] = ("Clear Files", "ファイルをクリア", "清空檔案"),
        ["粘贴到当前窗口"] = ("Paste to Active App", "アクティブアプリに貼付", "貼上至目前視窗"),
        ["只复制不粘贴"] = ("Copy Only", "コピーのみ", "僅複製不貼上"),
        ["标记常驻"] = ("Pin Item", "ピン留め", "標記常駐"),
        ["占用"] = ("Usage", "使用率", "使用率"),
        ["温度"] = ("Temps", "温度", "溫度"),
        ["上下速度"] = ("Network Speed", "通信速度", "網路速度"),
        ["下行"] = ("Down", "下り", "下載"),
        ["上行"] = ("Up", "上り", "上傳"),
        ["占用最高 · CPU"] = ("Top Apps · CPU", "上位アプリ · CPU", "使用最高 · CPU"),
        ["占用最高 · 内存"] = ("Top Apps · RAM", "上位アプリ · メモリ", "使用最高 · 記憶體"),
        ["按需省电模式：仅在查看「AI 额度」胶囊或展开「额度」页时刷新（3 分钟冷却），离开零后台开销。密钥与凭据通过 macOS 钥匙串加密保存。"] = ("On-demand power saving: refreshes only while viewing the AI Quota capsule or tab (3-min cooldown), zero background overhead. Keys & credentials are encrypted in macOS Keychain.", "オンデマンド省電力：AI クォータ表示中のみ更新（3分クールダウン）、バックグラウンド負荷ゼロ。認証情報は macOS キーチェーンに暗号化保存されます。", "按需省電模式：僅在檢視「AI 額度」膠囊或展開「額度」頁時重新整理（3 分鐘冷卻），離開零背景開銷。金鑰與憑據透過 macOS 鑰匙圈加密儲存。"),
        ["⌘ + ⌥ + M：展开 / 收起灵动岛\n⌘ + ⌥ + D：循环切换收起胶囊样式\n⌘ + ⌥ + S：循环切换展开页签\n胶囊上双指滚动：切换视图；拖拽文件到灵动岛：暂存至剪贴板页底部中转栏\n左键拖动胶囊或面板顶栏空白区：任意位置自由悬浮，靠近屏幕边缘 24px 内自动磁吸；Esc 取消"] = ("⌘ + ⌥ + M: Expand / Collapse BrimPod\n⌘ + ⌥ + D: Cycle capsule views\n⌘ + ⌥ + S: Cycle expanded tabs\nTwo-finger scroll on capsule: switch view · Drag files onto capsule: stage in File Tray\nLeft-drag the capsule or panel top bar: free-float anywhere, auto-snaps within 24px of screen edges; Esc cancels", "⌘ + ⌥ + M：展開 / 折りたたみ\n⌘ + ⌥ + D：カプセル表示を切替\n⌘ + ⌥ + S：展開タブを切替\nカプセル上で2本指スクロール：表示切替 · ファイルドロップ：トレイに一時保管\nカプセルまたはパネル上端の空き領域を左ドラッグ：任意の位置へ自由配置、画面端 24px 以内で自動吸着；Esc でキャンセル", "⌘ + ⌥ + M：展開 / 收起靈動島\n⌘ + ⌥ + D：循環切換收起膠囊樣式\n⌘ + ⌥ + S：循環切換展開分頁\n膠囊上雙指捲動：切換視圖；拖曳檔案至靈動島：暫存至剪貼簿頁底部中轉欄\n左鍵拖曳膠囊或面板頂欄空白區：任意位置自由懸浮，靠近螢幕邊緣 24px 內自動磁吸；Esc 取消"),
        ["Ctrl + Alt + Space：展开 / 收起灵动岛\nCtrl + Alt + D：循环切换收起胶囊样式（信息胶囊 / 时间胶囊 / 媒体 / 仪表盘）\nCtrl + Alt + S：循环切换展开面板页签\n收起胶囊上滚动滚轮 / 单击鼠标中键：快速切换胶囊视图\n左键拖动胶囊或面板顶栏空白区：任意位置自由悬浮，靠近屏幕边缘 24px 内自动磁吸；Esc 取消\n连续左键三击胶囊：一键进入半透明专注模式"] = ("Ctrl + Alt + Space: Expand / Collapse BrimPod\nCtrl + Alt + D: Cycle capsule views (Info / Clock / Media / Dashboard)\nCtrl + Alt + S: Cycle expanded panel tabs\nScroll wheel / middle-click on the capsule: quickly switch capsule view\nLeft-drag the capsule or panel top bar: free-float anywhere, auto-snaps within 24px of screen edges; Esc cancels\nTriple-click the capsule with the left button: enter translucent focus mode", "Ctrl + Alt + Space：展開 / 折りたたみ\nCtrl + Alt + D：カプセル表示を切替（情報 / 時計 / メディア / ダッシュボード）\nCtrl + Alt + S：展開パネルのタブを切替\nカプセル上でホイール / 中クリック：カプセル表示を素早く切替\nカプセルまたはパネル上端の空き領域を左ドラッグ：任意の位置へ自由配置、画面端 24px 以内で自動吸着；Esc でキャンセル\nカプセルを左クリック3回：半透明のフォーカスモードに切り替え", "Ctrl + Alt + Space：展開 / 收起靈動島\nCtrl + Alt + D：循環切換收起膠囊樣式（資訊膠囊 / 時間膠囊 / 媒體 / 儀表板）\nCtrl + Alt + S：循環切換展開面板分頁\n收起膠囊上捲動滾輪 / 單擊滑鼠中鍵：快速切換膠囊視圖\n左鍵拖曳膠囊或面板頂欄空白區：任意位置自由懸浮，靠近螢幕邊緣 24px 內自動磁吸；Esc 取消\n連續左鍵三擊膠囊：一鍵進入半透明專注模式"),

        // v1.6.0 ~ v1.6.2 行为、系统通知、划词翻译与应用内更新
        ["截图中隐藏（防截图/录屏入镜）"] = ("Hide from Screenshots & Screen Recording", "スクリーンショット・画面収録から隠す", "截圖中隱藏（防截圖/錄影入鏡）"),
        ["顶部胶囊避让窗口关闭按钮"] = ("Avoid Top-Right Window Close Buttons", "上端カプセルをウィンドウの閉じるボタンから避ける", "頂部膠囊避讓視窗關閉按鈕"),
        ["允许拖入底部任务栏空隙吸附（零注入）"] = ("Allow Snapping into Bottom Taskbar Gap (Zero-Injection)", "下部タスクバーの隙間に吸着を許可（非インジェクション）", "允許拖入底部工作列空隙吸附（零注入）"),
        ["逗号分隔的进程名（如 chrome.exe, code.exe），命中时不隐藏"] = ("Comma-separated process names (e.g. chrome.exe, code.exe) to keep visible", "カンマ区切りのプロセス名（例: chrome.exe, code.exe）、一致時は非表示にしない", "逗號分隔的行程名（如 chrome.exe, code.exe），命中時不隱藏"),
        ["全屏隐藏白名单"] = ("Fullscreen Hide Allowlist", "フルスクリーン非表示の除外", "全螢幕隱藏白名單"),
        ["逗号分隔的进程名（如 chrome.exe），命中时不缩成小黑条"] = ("Comma-separated process names (e.g. chrome.exe) that will not shrink", "カンマ区切りのプロセス名（例: chrome.exe）、一致時は縮小しない", "逗號分隔的行程名（如 chrome.exe），命中時不縮成細條"),
        ["最大化缩条白名单"] = ("Maximized Shrink Allowlist", "最大化縮小の除外", "最大化縮條白名單"),
        ["系统通知与划词翻译"] = ("Notifications & Selection Translate", "システム通知と選択テキスト翻訳", "系統通知與劃詞翻譯"),
        ["监听 Windows 通知并汇总到灵动岛（不拦截系统横幅）"] = ("Mirror Windows notifications to BrimPod (non-intrusive)", "Windows 通知を BrimPod に集約（システムバナーは妨げない）", "監聽 Windows 通知並彙總至靈動島（不攔截系統橫幅）"),
        ["留空监听全部应用，否则填逗号分隔的应用名关键字"] = ("Leave blank for all apps, or enter comma-separated app name keywords", "空欄ですべてのアプリを監視、またはカンマ区切りでアプリ名を指定", "留空監聽全部應用，否則填逗號分隔的應用名關鍵字"),
        ["通知应用过滤"] = ("Notification App Filter", "通知アプリフィルター", "通知應用過濾"),
        ["启用划词翻译（拖选文字后光标旁浮出「译」按钮）"] = ("Enable Selection Translate (floating 'Tr' button on text selection)", "選択テキスト翻訳を有効化（選択時に「訳」ボタンを表示）", "啟用劃詞翻譯（拖選文字後游標旁浮出「譯」按鈕）"),
        ["翻译目标语言"] = ("Target Language", "翻訳先の言語", "翻譯目標語言"),
        ["留空使用免费 MyMemory；可填 OpenAI 兼容 HTTPS 接口地址"] = ("Leave blank for free MyMemory, or enter an OpenAI-compatible HTTPS endpoint", "空欄で無料 MyMemory を使用、または OpenAI 互換 HTTPS URL を入力", "留空使用免費 MyMemory；可填 OpenAI 相容 HTTPS 介面網址"),
        ["自定义翻译接口（可选）"] = ("Custom Translate API (Optional)", "カスタム翻訳 API（任意）", "自訂翻譯介面（可選）"),
        ["留空默认 gpt-4o-mini；可填 deepseek-chat / qwen-turbo 等模型名"] = ("Defaults to gpt-4o-mini; e.g. deepseek-chat / qwen-turbo", "空欄時は gpt-4o-mini、deepseek-chat / qwen-turbo 等も指定可", "留空預設 gpt-4o-mini；可填 deepseek-chat / qwen-turbo 等模型名"),
        ["自定义翻译模型（可选）"] = ("Custom Translate Model (Optional)", "カスタム翻訳モデル（任意）", "自訂翻譯模型（可選）"),
        ["API Key 加密保存在系统凭据库，不会明文写入 settings.json"] = ("API key is encrypted in the system credential store, never saved in plaintext", "API キーはシステム資格情報ストアに暗号化保存されます", "API Key 加密儲存在系統憑證庫，不會明文寫入 settings.json"),
        ["翻译 API Key（加密存储）"] = ("Translate API Key (Encrypted)", "翻訳 API キー（暗号化保存）", "翻譯 API Key（加密儲存）"),
        ["划词翻译"] = ("Selection Translate", "選択テキスト翻訳", "劃詞翻譯"),
        ["翻译提示"] = ("Translation Notice", "翻訳ヒント", "翻譯提示"),
        ["翻译失败"] = ("Translation Failed", "翻訳失敗", "翻譯失敗"),
        ["没有可翻译的文本"] = ("No text to translate", "翻訳するテキストがありません", "沒有可翻譯的文字"),
        ["自定义 API"] = ("Custom API", "カスタム API", "自訂 API"),
        ["自定义翻译接口必须使用 HTTPS"] = ("Custom translation endpoint must use HTTPS", "カスタム翻訳 API には HTTPS が必要です", "自訂翻譯介面必須使用 HTTPS"),
        ["无法确定源语言或与目标语言相同，请选择更长的文本或更换目标语言"] = ("Cannot detect source language or it matches target; select longer text or change target language", "原文の言語を判定できないか翻訳先と同一です。長めの文を選ぶか翻訳先を変更してください", "無法確定來源語言或與目標語言相同，請選取更長的文字或更換目標語言"),
        ["翻译超时"] = ("Translation timed out", "翻訳がタイムアウトしました", "翻譯逾時"),
        ["未返回译文"] = ("No translation returned", "翻訳結果が空でした", "未傳回譯文"),
        ["译文解析失败"] = ("Failed to parse translation response", "翻訳結果の解析に失敗しました", "譯文解析失敗"),
        ["无法安全读取选区，请重试"] = ("Could not safely read selection, please retry", "選択テキストを読み取れませんでした。再試行してください", "無法安全讀取選取範圍，請重試"),
        ["通知"] = ("Notification", "通知", "通知"),
        ["未授予系统通知访问权限，请检查 Windows 通知访问设置。"] = ("System notification access not granted. Check Windows Notification Access settings.", "システム通知へのアクセス権がありません。Windows の通知設定を確認してください。", "未授予系統通知存取權限，請檢查 Windows 通知存取設定。"),
        ["下载更新"] = ("Download Update", "更新をダウンロード", "下載更新"),
        ["取消下载"] = ("Cancel Download", "ダウンロード中止", "取消下載"),
        ["立即重启更新"] = ("Restart & Update Now", "今すぐ再起動して更新", "立即重啟更新"),
        ["退出时更新"] = ("Update on Exit", "終了時に更新", "結束時更新"),
        ["已安排在退出时自动更新"] = ("Update scheduled on exit", "終了時の自動更新を予約しました", "已安排在結束時自動更新"),
        ["返回内容为空"] = ("Empty response", "応答が空です", "傳回內容為空"),
        ["响应格式无效"] = ("Invalid response format", "応答形式が無効です", "回應格式無效"),
        ["未读取到有效版本号"] = ("No valid version number found", "有効なバージョン番号が見つかりません", "未讀取到有效版本號"),
        ["解析版本信息失败"] = ("Failed to parse release info", "バージョン情報の解析に失敗しました", "解析版本資訊失敗"),
        ["下载地址不在官方白名单内"] = ("Download URL is not on the official allowlist", "ダウンロード URL が公式許可リストにありません", "下載網址不在官方白名單內"),
        ["拒绝从非官方或非 HTTPS 域名下载更新包"] = ("Refused to download update from non-official or non-HTTPS host", "公式外のホストまたは非 HTTPS からの更新取得を拒否しました", "拒絕從非官方或非 HTTPS 網域下載更新包"),
        ["更新包 SHA-256 校验失败，已自动删除"] = ("Update SHA-256 verification failed; file removed", "更新パッケージの SHA-256 検証に失敗したため削除しました", "更新包 SHA-256 校驗失敗，已自動刪除"),
        ["已取消下载"] = ("Download cancelled", "ダウンロードをキャンセルしました", "已取消下載"),

        // 收起态胶囊、时段、星期、天气与短图标字
        ["译"] = ("Tr", "訳", "譯"),
        ["讯"] = ("N", "報", "訊"),
        ["文"] = ("F", "文", "檔"),
        ["深夜"] = ("Late Night", "深夜", "深夜"),
        ["清晨"] = ("Early Morning", "早朝", "清晨"),
        ["上午"] = ("Morning", "午前", "上午"),
        ["中午"] = ("Noon", "正午", "中午"),
        ["下午"] = ("Afternoon", "午後", "下午"),
        ["傍晚"] = ("Evening", "夕方", "傍晚"),
        ["晚上"] = ("Night", "夜", "晚上"),
        ["周一"] = ("Mon", "月", "週一"),
        ["周二"] = ("Tue", "火", "週二"),
        ["周三"] = ("Wed", "水", "週三"),
        ["周四"] = ("Thu", "木", "週四"),
        ["周五"] = ("Fri", "金", "週五"),
        ["周六"] = ("Sat", "土", "週六"),
        ["周日"] = ("Sun", "日", "週日"),
        ["未检测到无线设备电量（蓝牙/HID）"] = ("No wireless battery detected (BT/HID)", "ワイヤレスデバイスの残量を未検出 (BT/HID)", "未偵測到無線裝置電量（藍牙/HID）"),
        ["充电"] = ("Chg", "充電", "充電"),
        ["剪贴板为空"] = ("Clipboard empty", "クリップボードは空です", "剪貼簿為空"),
        ["桌面"] = ("Desktop", "デスクトップ", "桌面"),
        ["主板"] = ("Motherboard", "マザーボード", "主機板"),
        ["本地"] = ("Local", "現在地", "本機"),
        ["晴"] = ("Clear", "晴れ", "晴"),
        ["少云"] = ("Partly Cloudy", "晴れ時々曇り", "少雲"),
        ["阴"] = ("Overcast", "曇り", "陰"),
        ["雾"] = ("Fog", "霧", "霧"),
        ["毛毛雨"] = ("Drizzle", "霧雨", "毛毛雨"),
        ["雨"] = ("Rain", "雨", "雨"),
        ["冻雨"] = ("Freezing Rain", "凍雨", "凍雨"),
        ["雪"] = ("Snow", "雪", "雪"),
        ["米雪"] = ("Snow Grains", "霧雪", "米雪"),
        ["阵雨"] = ("Showers", "にわか雨", "陣雨"),
        ["阵雪"] = ("Snow Showers", "にわか雪", "陣雪"),
        ["雷暴"] = ("Thunderstorm", "雷雨", "雷暴"),
        ["冰雹雷暴"] = ("Hail Storm", "雹を伴う雷雨", "冰雹雷暴"),
        ["未知"] = ("Unknown", "不明", "未知"),
        ["鼠"] = ("M", "鼠", "鼠"),
        ["键"] = ("K", "鍵", "鍵"),
        ["耳"] = ("H", "耳", "耳"),
        ["柄"] = ("G", "柄", "柄"),
        ["电"] = ("B", "電", "電"),

        // AI 额度模型明细、渠道简介与探针状态
        ["模型明细"] = ("Models", "モデル内訳", "模型明細"),
        ["模型"] = ("Model", "モデル", "模型"),
        ["Token 用量与占比"] = ("Tokens & Share", "トークン使用量と割合", "Token 用量與佔比"),
        ["Token 用量"] = ("Token Usage", "トークン使用量", "Token 用量"),
        ["估算费用"] = ("Est. Cost", "推定費用", "估算費用"),
        ["当前时间范围内暂无该工具的本地会话 Token 记录"] = ("No local session token records in this range", "この期間にローカルのトークン記録はありません", "目前時間範圍內暫無該工具的本機工作階段 Token 記錄"),
        ["仅统计"] = ("Usage only", "集計のみ", "僅統計"),
        ["尚未启用任何 AI 工具列，点击右上角「配置」添加或自动探测"] = ("No AI tool columns enabled — click 'Configure' above to add or auto-detect", "AI ツール列が未設定です。右上の「設定」から追加・自動検出できます", "尚未啟用任何 AI 工具欄，點擊右上角「設定」新增或自動偵測"),
        ["即将重置"] = ("Resetting soon", "まもなくリセット", "即將重設"),
        ["<1分后"] = ("in <1m", "1分未満", "<1分後"),
        ["读取本机 ~/.claude 登录与会话记录，或填写官方凭证"] = ("Reads local ~/.claude login & session logs, or uses an official API key", "ローカルの ~/.claude ログイン・セッション履歴を読むか公式キーを使用", "讀取本機 ~/.claude 登入與工作階段記錄，或填寫官方憑證"),
        ["读取本机 ~/.codex 会话与登录，或填写 OpenAI API Key"] = ("Reads local ~/.codex sessions & login, or uses an OpenAI API key", "ローカルの ~/.codex セッション・ログインを読むか OpenAI API キーを使用", "讀取本機 ~/.codex 工作階段與登入，或填寫 OpenAI API Key"),
        ["读取本机 Kimi Code CLI/桌面/VS Code 登录与会话"] = ("Reads local Kimi Code CLI / Desktop / VS Code login & sessions", "ローカルの Kimi Code CLI / デスクトップ / VS Code 履歴を読み取り", "讀取本機 Kimi Code CLI/桌面/VS Code 登入與工作階段"),
        ["填写 Kimi Code 控制台 API 密钥（sk-kimi- 开头）"] = ("Enter Kimi Code Console API key (starts with sk-kimi-)", "Kimi Code コンソールの API キー（sk-kimi- で始まる）を入力", "填寫 Kimi Code 控制台 API 金鑰（sk-kimi- 開頭）"),
        ["Kimi 开放平台"] = ("Kimi Open Platform", "Kimi オープンプラットフォーム", "Kimi 開放平台"),
        ["填写 Kimi 开放平台按量计费 API 密钥，显示现金/代金券余额"] = ("Enter Kimi Open Platform pay-as-you-go API key to view cash & voucher balance", "Kimi オープンプラットフォームの従量課金 API キーで残高を表示", "填寫 Kimi 開放平台按量計費 API 金鑰，顯示現金/代金券餘額"),
        ["读取本机 opencode.db 令牌用量、费用与 OpenCode Go 订阅额度"] = ("Reads local opencode.db token usage, cost, and OpenCode Go subscription quota", "ローカルの opencode.db トークン量・費用と OpenCode Go 枠を読み取り", "讀取本機 opencode.db Token 用量、費用與 OpenCode Go 訂閱額度"),
        ["填写 OpenCode Console API 密钥（oc_sk_ 开头）"] = ("Enter OpenCode Console API key (starts with oc_sk_)", "OpenCode Console API キー（oc_sk_ で始まる）を入力", "填寫 OpenCode Console API 金鑰（oc_sk_ 開頭）"),
        ["检测运行中的 Antigravity 桌面版/IDE；可按需开启 agy CLI 读取（>=5分钟冷却）"] = ("Detects running Antigravity Desktop / IDE; optional agy CLI probe (>=5m cooldown)", "稼働中の Antigravity デスクトップ / IDE を検出。任意で agy CLI 取得可（5分間隔）", "偵測執行中的 Antigravity 桌面版/IDE；可按需開啟 agy CLI 讀取（>=5分鐘冷卻）"),
        ["读取 Qoder 国际版桌面/CLI/IDE 积分与项目会话统计"] = ("Reads Qoder Global Desktop / CLI / IDE credits and project session stats", "Qoder グローバル版デスクトップ / CLI / IDE のクレジットとセッション統計を取得", "讀取 Qoder 國際版桌面/CLI/IDE 積分與專案工作階段統計"),
        ["读取 Qoder CN 国内版桌面/CLI/IDE 积分与项目会话统计"] = ("Reads Qoder CN Desktop / CLI / IDE credits and project session stats", "Qoder CN 版デスクトップ / CLI / IDE のクレジットとセッション統計を取得", "讀取 Qoder CN 國內版桌面/CLI/IDE 積分與專案工作階段統計"),
        ["独立浏览器登录 www.workbuddy.cn 查询积分；本地读取 ~/.workbuddy 会话"] = ("Sign in to www.workbuddy.cn via isolated browser for credits; reads local ~/.workbuddy sessions", "分離ブラウザで www.workbuddy.cn にログインし残高取得。~/.workbuddy 履歴も集計", "獨立瀏覽器登入 www.workbuddy.cn 查詢積分；本機讀取 ~/.workbuddy 工作階段"),
        ["独立浏览器登录 www.workbuddy.ai 查询积分；本地读取 ~/.workbuddy-ai 会话"] = ("Sign in to www.workbuddy.ai via isolated browser for credits; reads local ~/.workbuddy-ai sessions", "分離ブラウザで www.workbuddy.ai にログインし残高取得。~/.workbuddy-ai 履歴も集計", "獨立瀏覽器登入 www.workbuddy.ai 查詢積分；本機讀取 ~/.workbuddy-ai 工作階段"),
        ["读取 ~/.minimax 本地 Token 统计，并支持 Coding Plan API Key 查询额度"] = ("Reads local ~/.minimax token stats and supports Coding Plan API key quota checks", "ローカルの ~/.minimax トークン集計と Coding Plan API キーによる枠取得に対応", "讀取 ~/.minimax 本機 Token 統計，並支援 Coding Plan API Key 查詢額度"),
        ["读取 ~/.zcode/cli 本地数据库与 rollout 统计，支持登录/API Key 查询额度"] = ("Reads local ~/.zcode/cli DB & rollout stats; supports login / API key quota checks", "ローカルの ~/.zcode/cli DB と統計を読み取り、ログイン／API キー枠取得に対応", "讀取 ~/.zcode/cli 本機資料庫與 rollout 統計，支援登入/API Key 查詢額度"),
        ["无"] = ("None", "なし", "無"),
        ["不读取该项"] = ("Disabled", "取得しない", "不讀取此項"),
        ["仅统计本地用量"] = ("Local usage only", "ローカル集計のみ", "僅統計本機用量"),
        ["已统计"] = ("Tracked", "集計済み", "已統計"),
        ["暂无本地记录"] = ("No local records", "ローカル記録なし", "暫無本機記錄"),
        ["请求异常"] = ("Request error", "リクエスト異常", "請求異常"),
        ["仅本地统计"] = ("Local only", "ローカルのみ", "僅本機統計"),
        ["已取消"] = ("Cancelled", "キャンセル済み", "已取消"),
        ["请求超时或被取消"] = ("Request timed out or cancelled", "リクエストがタイムアウトまたは中止されました", "請求逾時或已取消"),
        ["未配置配额来源"] = ("No quota source configured", "クォータ取得元が未設定です", "未設定配額來源"),
        ["本地模式"] = ("Local Mode", "ローカルモード", "本機模式"),
        ["未联网"] = ("Offline", "オフライン", "未連線"),
        ["已关闭联网读取"] = ("Online quota fetch disabled", "オンライン取得はオフです", "已關閉連線讀取"),
        ["未登录"] = ("Not signed in", "未ログイン", "未登入"),
        ["未检测到 ~/.claude 登录凭据，请登录 Claude Code 或在设置填写凭据"] = ("No ~/.claude credentials found; sign in to Claude Code or enter an API key in Settings", "~/.claude 認証情報が見つかりません。Claude Code にログインするか設定でキーを入力してください", "未偵測到 ~/.claude 登入憑據，請登入 Claude Code 或在設定填寫憑據"),
        ["请求频繁"] = ("Rate limited", "レート制限中", "請求頻繁"),
        ["登录已失效"] = ("Session expired", "ログイン期限切れ", "登入已失效"),
        ["凭据已过期，请重新登录 Claude Code"] = ("Credentials expired; please sign in to Claude Code again", "認証情報の期限が切れました。Claude Code に再ログインしてください", "憑據已過期，請重新登入 Claude Code"),
        ["5 小时"] = ("5-Hour", "5時間", "5 小時"),
        ["5 小时窗口"] = ("5-Hour Window", "5時間枠", "5 小時視窗"),
        ["每日"] = ("Daily", "日次", "每日"),
        ["每周"] = ("Weekly", "週間", "每週"),
        ["每月"] = ("Monthly", "月間", "每月"),
        ["Sonnet 每周"] = ("Sonnet Weekly", "Sonnet 週間", "Sonnet 每週"),
        ["Opus 每周"] = ("Opus Weekly", "Opus 週間", "Opus 每週"),
        ["Claude 账户"] = ("Claude Account", "Claude アカウント", "Claude 帳戶"),
        ["Codex 账户"] = ("Codex Account", "Codex アカウント", "Codex 帳戶"),
        ["无额度项"] = ("No quota items", "クォータ項目なし", "無額度項"),
        ["无额度窗口"] = ("No quota windows", "クォータ枠なし", "無額度視窗"),
        ["已用"] = ("Used", "使用済み", "已用"),
        ["未检测到 ~/.codex/auth.json 登录凭据，请先登录 Codex"] = ("No ~/.codex/auth.json credentials found; please sign in to Codex", "~/.codex/auth.json が見つかりません。先に Codex にログインしてください", "未偵測到 ~/.codex/auth.json 登入憑據，請先登入 Codex"),
        ["Codex 登录已过期，请重新打开 Codex"] = ("Codex login expired; reopen Codex to refresh", "Codex のログイン期限が切れました。Codex を再起動してください", "Codex 登入已過期，請重新開啟 Codex"),
        ["请在设置中填写 Kimi Code API 密钥（sk-kimi- 开头）"] = ("Enter Kimi Code API key (sk-kimi-...) in Settings", "設定で Kimi Code API キー（sk-kimi-...）を入力してください", "請在設定中填寫 Kimi Code API 金鑰（sk-kimi- 開頭）"),
        ["未检测到 Kimi Code 本机登录，请登录或填写 API 密钥"] = ("No local Kimi Code login found; sign in or enter API key", "ローカルの Kimi Code ログイン未検出。ログインまたは API キーを入力してください", "未偵測到 Kimi Code 本機登入，請登入或填寫 API 金鑰"),
        ["未配置凭据"] = ("No credentials", "認証情報なし", "未設定憑據"),
        ["自定义站"] = ("Custom Host", "カスタムホスト", "自訂站"),
        ["登录/密钥失效"] = ("Invalid auth/key", "認証・キー無効", "登入/金鑰失效"),
        ["Kimi 凭据被拒绝，请检查密钥或重新登录"] = ("Kimi credentials rejected; check API key or sign in again", "Kimi 認証情報が拒否されました。キーを確認するか再ログインしてください", "Kimi 憑據被拒絕，請檢查金鑰或重新登入"),
        ["周期额度"] = ("Cycle Quota", "サイクル枠", "週期額度"),
        ["套餐额度"] = ("Plan Quota", "プラン枠", "方案額度"),
        ["未订阅 Kimi Code 套餐"] = ("No active Kimi Code plan", "Kimi Code プラン未契約", "未訂閱 Kimi Code 方案"),
        ["未填密钥"] = ("No API key", "キー未設定", "未填金鑰"),
        ["请在设置中填写 Kimi 开放平台 API 密钥"] = ("Enter Kimi Open Platform API key in Settings", "設定で Kimi オープンプラットフォームの API キーを入力してください", "請在設定中填寫 Kimi 開放平台 API 金鑰"),
        ["账户余额"] = ("Balance", "残高", "帳戶餘額"),
        ["余额不足"] = ("Low balance", "残高不足", "餘額不足"),
        ["可用"] = ("Available", "利用可能", "可用"),
        ["现金余额"] = ("Cash Balance", "現金残高", "現金餘額"),
        ["代金券"] = ("Vouchers", "クーポン", "代金券"),
        ["按量计费"] = ("Pay-as-you-go", "従量課金", "按量計費"),
        ["密钥无效"] = ("Invalid key", "無効なキー", "金鑰無效"),
        ["Kimi 开放平台 API 密钥被拒绝（sk-kimi- 请改选 Kimi Code API）"] = ("Kimi Open Platform key rejected (use Kimi Code API for sk-kimi- keys)", "Kimi 開放プラットフォームのキーが拒否されました（sk-kimi- は Kimi Code API を選択）", "Kimi 開放平台 API 金鑰被拒絕（sk-kimi- 請改選 Kimi Code API）"),
        ["请在设置中填写 OpenCode Console API 密钥（oc_sk_ 开头）"] = ("Enter OpenCode Console API key (oc_sk_...) in Settings", "設定で OpenCode Console API キー（oc_sk_...）を入力してください", "請在設定中填寫 OpenCode Console API 金鑰（oc_sk_ 開頭）"),
        ["未检测到 OpenCode Console 登录；仍可正常统计本机 opencode.db 用量"] = ("No OpenCode Console login; local opencode.db tracking still active", "OpenCode Console 未ログイン（ローカル opencode.db 集計は有効）", "未偵測到 OpenCode Console 登入；仍可正常統計本機 opencode.db 用量"),
        ["未登录 Go"] = ("Go not signed in", "Go 未ログイン", "未登入 Go"),
        ["登录已过期"] = ("Login expired", "ログイン期限切れ", "登入已過期"),
        ["OpenCode Console 登录已过期，打开一次 OpenCode 即可自动续期"] = ("OpenCode Console session expired; open OpenCode to renew", "OpenCode Console の期限切れ。OpenCode を開くと自動更新されます", "OpenCode Console 登入已過期，開啟一次 OpenCode 即可自動續期"),
        ["地址不受信任"] = ("Untrusted URL", "信頼できないURL", "網址不受信任"),
        ["OpenCode 服务器地址必须使用 HTTPS 或本机环回地址"] = ("OpenCode server URL must use HTTPS or localhost", "OpenCode サーバー URL は HTTPS またはローカルホストのみ許可", "OpenCode 伺服器網址必須使用 HTTPS 或本機迴路位址"),
        ["OpenCode 凭据已过期"] = ("OpenCode credentials expired", "OpenCode 認証情報の期限切れ", "OpenCode 憑據已過期"),
        ["未订阅 Go"] = ("No Go plan", "Go 未契約", "未訂閱 Go"),
        ["运行中"] = ("Running", "稼働中", "執行中"),
        ["Antigravity 桌面/IDE"] = ("Antigravity Desktop/IDE", "Antigravity デスクトップ/IDE", "Antigravity 桌面/IDE"),
        ["桌面版状态"] = ("Desktop Status", "デスクトップ状態", "桌面版狀態"),
        ["安装 agy CLI 后自动读取配额"] = ("Install agy CLI to auto-read quota", "agy CLI を導入するとクォータを自動取得", "安裝 agy CLI 後自動讀取配額"),
        ["已关闭 CLI 配额探测"] = ("CLI quota probe disabled", "CLI クォータ取得はオフ", "已關閉 CLI 配額探測"),
        ["桌面版运行中（安装 agy CLI 后自动读取）"] = ("Desktop running (install agy CLI to auto-read)", "デスクトップ稼働中（agy CLI 導入で自動取得）", "桌面版執行中（安裝 agy CLI 後自動讀取）"),
        ["未运行"] = ("Not running", "未起動", "未執行"),
        ["Antigravity 未运行且未检测到 agy CLI"] = ("Antigravity not running and agy CLI not found", "Antigravity 未起動かつ agy CLI 未検出", "Antigravity 未執行且未偵測到 agy CLI"),
        ["未安装 CLI"] = ("CLI not installed", "CLI 未導入", "未安裝 CLI"),
        ["未检测到 agy CLI 可执行文件"] = ("agy CLI executable not found", "agy CLI 実行ファイルが見つかりません", "未偵測到 agy CLI 執行檔"),
        ["CLI 无响应"] = ("CLI timeout", "CLI 無応答", "CLI 無回應"),
        ["未找到 agy 命令或执行超时（请确认已安装 agy CLI）"] = ("agy command not found or timed out (verify agy CLI installation)", "agy コマンドが見つからないかタイムアウトしました", "未找到 agy 指令或執行逾時（請確認已安裝 agy CLI）"),
        ["未解析到配额"] = ("Quota unparsed", "クォータ解析不可", "未解析到配額"),
        ["agy -p /usage 未返回可识别的额度行"] = ("agy -p /usage returned no recognizable quota lines", "agy -p /usage からクォータ行を解析できませんでした", "agy -p /usage 未傳回可識別的額度列"),
        ["未安装"] = ("Not installed", "未インストール", "未安裝"),
        ["积分"] = ("Credits", "クレジット", "積分"),
        ["已登录"] = ("Signed in", "ログイン済み", "已登入"),
        ["本机已登录（积分接口需桌面版/凭据）"] = ("Signed in locally (credits API requires desktop/credentials)", "ローカルログイン済み（残高取得にはデスクトップ/認証が必要）", "本機已登入（積分介面需桌面版/憑據）"),
        ["本地会话"] = ("Local Sessions", "ローカルセッション", "本機工作階段"),
        ["已检测到本机 Qoder，统计已就绪"] = ("Local Qoder detected; stats ready", "ローカルの Qoder を検出、集計準備完了", "已偵測到本機 Qoder，統計已就緒"),
        ["需浏览器登录"] = ("Browser login req.", "ブラウザログイン要", "需瀏覽器登入"),
        ["无可用积分"] = ("No credits available", "利用可能なクレジットなし", "無可用積分"),
        ["请在设置填写 MiniMax Coding Plan API Key（本地 Token 统计不受影响）"] = ("Enter MiniMax Coding Plan API key in Settings (local token tracking still works)", "設定で MiniMax Coding Plan API キーを入力してください（ローカル集計は有効）", "請在設定填寫 MiniMax Coding Plan API Key（本機 Token 統計不受影響）"),
        ["MiniMax Coding Plan API Key 被拒绝"] = ("MiniMax Coding Plan API key rejected", "MiniMax Coding Plan API キーが拒否されました", "MiniMax Coding Plan API Key 被拒絕"),
        ["请在设置填写 ZCode / GLM Coding Plan API Key（本地统计已就绪）"] = ("Enter ZCode / GLM Coding Plan API key in Settings (local stats ready)", "設定で ZCode / GLM API キーを入力してください（ローカル集計準備完了）", "請在設定填寫 ZCode / GLM Coding Plan API Key（本機統計已就緒）"),
        ["ZCode / GLM API Key 被拒绝"] = ("ZCode / GLM API key rejected", "ZCode / GLM API キーが拒否されました", "ZCode / GLM API Key 被拒絕"),
        ["工具调用"] = ("Tool Calls", "ツール呼び出し", "工具呼叫"),
        ["套餐积分"] = ("Plan Credits", "プランクレジット", "方案積分"),
        ["赠送积分"] = ("Bonus Credits", "付与クレジット", "贈送積分"),
        ["加购积分"] = ("Add-on Credits", "追加クレジット", "加購積分"),
        ["奖励积分"] = ("Reward Credits", "報酬クレジット", "獎勵積分"),
        ["可用积分"] = ("Available Credits", "利用可能クレジット", "可用積分"),
        ["点击刷新"] = ("Click to refresh", "クリックして更新", "點擊重新整理"),
        ["拒绝发送非 HTTPS 请求"] = ("Refused non-HTTPS request", "非 HTTPS リクエストを拒否しました", "拒絕傳送非 HTTPS 請求"),

        // Windows 设置中心隐私/AI 密钥/自启/PawnIO/剪贴板预览/控制中心
        ["已默认过滤常见密码管理器（1Password / Bitwarden / KeePassXC 等）及系统剪贴板隐私标记；可在此追加额外排除进程名（逗号分隔）："] = ("Common password managers (1Password / Bitwarden / KeePassXC, etc.) and clipboard privacy flags are excluded by default. Add extra process names below (comma-separated):", "主要なパスワードマネージャー（1Password / Bitwarden / KeePassXC 等）とプライバシーフラグは既定で除外されます。追加の除外プロセス名（カンマ区切り）：", "已預設過濾常見密碼管理器（1Password / Bitwarden / KeePassXC 等）及系統剪貼簿隱私標記；可在此追加額外排除行程名（逗號分隔）："),
        ["如：wechat,dingtalk"] = ("e.g. wechat,dingtalk", "例：wechat,dingtalk", "如：wechat,dingtalk"),
        ["留空使用默认名称"] = ("Leave blank for default name", "空欄で既定名を使用", "留空使用預設名稱"),
        ["如 100"] = ("e.g. 100", "例: 100", "如 100"),
        ["已通过 DPAPI 加密保存；输入新值点击保存即可替换"] = ("Encrypted via DPAPI; enter a new value and click Save to replace", "DPAPI で暗号化保存済み。新しい値を入力して保存すると上書きされます", "已透過 DPAPI 加密儲存；輸入新值點擊儲存即可替換"),
        ["✓ 密钥已通过 DPAPI 加密保存（不写入 settings.json）"] = ("✓ Key encrypted via DPAPI (not written to settings.json)", "✓ キーを DPAPI で暗号化保存しました（settings.json には未保存）", "✓ 金鑰已透過 DPAPI 加密儲存（不寫入 settings.json）"),
        ["已清除本机加密密钥"] = ("Local encrypted key cleared", "ローカルの暗号化キーを消去しました", "已清除本機加密金鑰"),
        ["API 密钥（● 已加密保存，重新输入可替换）"] = ("API Key (● Encrypted; enter a new value to replace)", "API キー（● 暗号化保存済み・再入力で上書き）", "API 金鑰（● 已加密儲存，重新輸入可替換）"),
        ["API 密钥（留空时自动尝试读取本机登录）"] = ("API Key (auto-detects local login if blank)", "API キー（空欄時はローカルログインを自動検出）", "API 金鑰（留空時自動嘗試讀取本機登入）"),
        ["已退出登录并删除本地加密凭据"] = ("Signed out and deleted local encrypted credentials", "ログアウトし、ローカルの暗号化認証情報を削除しました", "已登出並刪除本機加密憑據"),
        ["通过 agy CLI 读取配额（已检测到本机 agy，冷却 >= 5 分钟）"] = ("Read quota via agy CLI (detected locally, >= 5m cooldown)", "agy CLI でクォータを取得（ローカル検出済み、5分以上の間隔）", "透過 agy CLI 讀取配額（已偵測到本機 agy，冷卻 >= 5 分鐘）"),
        ["允许通过 agy CLI 读取配额（需先安装 agy CLI，冷却 >= 5 分钟）"] = ("Allow reading quota via agy CLI (requires agy CLI, >= 5m cooldown)", "agy CLI でのクォータ取得を許可（要 agy CLI、5分以上の間隔）", "允許透過 agy CLI 讀取配額（需先安裝 agy CLI，冷卻 >= 5 分鐘）"),
        ["模型名如 kimi-k3"] = ("Model e.g. kimi-k3", "モデル名 例: kimi-k3", "模型名如 kimi-k3"),
        ["输入$"] = ("In $", "入力$", "輸入$"),
        ["输出$"] = ("Out $", "出力$", "輸出$"),
        ["管理员权限自启"] = ("Admin Auto-Start", "管理者権限で自動起動", "管理員權限自啟"),
        ["已取消 UAC 管理员授权"] = ("UAC administrator prompt cancelled", "UAC 管理者承認がキャンセルされました", "已取消 UAC 管理員授權"),
        ["设置开机自启失败"] = ("Failed to configure auto-start", "自動起動の設定に失敗しました", "設定開機自啟失敗"),
        ["自动定位（IP）"] = ("Auto-Locate (IP)", "自動位置取得 (IP)", "自動定位（IP）"),
        ["自定义…"] = ("Custom…", "カスタム…", "自訂…"),
        ["仅允许使用 HTTPS 官网地址登录"] = ("Only official HTTPS URLs are allowed for login", "ログインには公式 HTTPS アドレスのみ使用できます", "僅允許使用 HTTPS 官網網址登入"),
        ["未检测到 PawnIO 驱动"] = ("PawnIO driver not detected", "PawnIO ドライバ未検出", "未偵測到 PawnIO 驅動"),
        ["PawnIO 驱动服务已被禁用"] = ("PawnIO driver service is disabled", "PawnIO ドライバサービスが無効です", "PawnIO 驅動服務已被停用"),
        ["PawnIO 驱动已就绪（运行中）"] = ("PawnIO driver ready (running)", "PawnIO ドライバ準備完了（稼働中）", "PawnIO 驅動已就緒（執行中）"),
        ["PawnIO 驱动已安装（按需调用）"] = ("PawnIO driver installed (on-demand)", "PawnIO ドライバ導入済み（オンデマンド）", "PawnIO 驅動已安裝（按需呼叫）"),
        ["非 Windows 平台无需 PawnIO"] = ("PawnIO not needed on non-Windows", "Windows 以外では PawnIO 不要", "非 Windows 平台無需 PawnIO"),
        ["已识别硬件："] = ("Detected hardware: ", "検出済みハードウェア：", "已識別硬體："),
        ["等待首次硬件传感器采样…"] = ("Waiting for initial hardware sensor sample…", "初回のセンサー計測を待機中…", "等待首次硬體感測器取樣…"),
        ["剪贴板被占用，请稍后重试"] = ("Clipboard is busy, please try again", "クリップボードが使用中です。しばらくしてから再試行してください", "剪貼簿被佔用，請稍後重試"),
        ["复制失败，剪贴板正被占用"] = ("Copy failed — clipboard is busy", "コピー失敗：クリップボードが使用中です", "複製失敗，剪貼簿正被佔用"),
        ["已打开图片大图预览（按 Esc 关闭）"] = ("Image preview opened (Press Esc to close)", "画像プレビューを開きました（Esc で閉じる）", "已開啟圖片大圖預覽（按 Esc 關閉）"),
        ["该显示器未响应 DDC/CI 控制指令"] = ("Monitor did not respond to DDC/CI command", "モニターが DDC/CI コマンドに応答しません", "該顯示器未回應 DDC/CI 控制指令"),
        ["已清理（0 MB）"] = ("Cleaned (0 MB)", "解放済み (0 MB)", "已清理（0 MB）"),
        ["切换 WLAN 适配器（需管理员确认）"] = ("Toggle WLAN adapter (Admin required)", "WLAN アダプターを切替（管理者承認が必要）", "切換 WLAN 介面卡（需管理員確認）"),
        ["切换 bthserv 蓝牙服务"] = ("Toggle bthserv Bluetooth service", "bthserv Bluetooth サービスを切替", "切換 bthserv 藍牙服務"),
        ["Wi-Fi 状态读取失败，未做改动。"] = ("Failed to read Wi-Fi status; no changes made.", "Wi-Fi 状態の取得に失敗しました（変更なし）。", "Wi-Fi 狀態讀取失敗，未做變動。"),
        ["蓝牙服务运行中"] = ("Bluetooth Service Running", "Bluetooth 稼働中", "藍牙服務執行中"),
        ["蓝牙服务未运行"] = ("Bluetooth Service Stopped", "Bluetooth 停止中", "藍牙服務未執行"),
        ["状态未知"] = ("Unknown", "不明", "狀態未知"),
        ["Wi-Fi 已开启"] = ("Wi-Fi On", "Wi-Fi オン", "Wi-Fi 已開啟"),
        ["Wi-Fi 已关闭"] = ("Wi-Fi Off", "Wi-Fi オフ", "Wi-Fi 已關閉"),
        ["Wi-Fi 状态未知"] = ("Wi-Fi Unknown", "Wi-Fi 不明", "Wi-Fi 狀態未知"),
        ["内置显示器（系统调光）"] = ("Built-in Display (System Dimming)", "内蔵ディスプレイ（システム調光）", "內建顯示器（系統調光）"),
        ["未找到无线适配器，无法开关无线网络"] = ("No Wi-Fi adapter found", "Wi-Fi アダプターが見つかりません", "未找到無線介面卡，無法切換無線網路"),
        ["开关无线网络失败"] = ("Failed to toggle Wi-Fi", "Wi-Fi の切替に失敗しました", "切換無線網路失敗"),
        ["需要管理员权限才能开关无线网络"] = ("Administrator privileges required to toggle Wi-Fi", "Wi-Fi の切替には管理者権限が必要です", "需要管理員權限才能切換無線網路"),
        ["开关蓝牙服务失败：无法连接服务管理器"] = ("Failed to toggle Bluetooth: cannot connect to Service Manager", "Bluetooth 切替失敗：サービスマネージャーに接続できません", "切換藍牙服務失敗：無法連線服務管理員"),
        ["需要管理员权限才能开关蓝牙服务（可改用系统设置）"] = ("Administrator privileges required to toggle Bluetooth service (or use System Settings)", "Bluetooth サービスの切替には管理者権限が必要です（システム設定も利用可）", "需要管理員權限才能切換藍牙服務（可改用系統設定）"),
        ["蓝牙服务已启动"] = ("Bluetooth service started", "Bluetooth サービスを開始しました", "藍牙服務已啟動"),
        ["蓝牙服务已停止"] = ("Bluetooth service stopped", "Bluetooth サービスを停止しました", "藍牙服務已停止"),
        ["蓝牙服务已在运行"] = ("Bluetooth service is already running", "Bluetooth サービスは既に稼働中です", "藍牙服務已在執行"),
        ["自动（聚合所有物理网卡）"] = ("Auto (All physical adapters)", "自動（全物理アダプター統合）", "自動（彙總所有實體網路卡）"),
        ["已充满 · 电源供电"] = ("Full · Plugged in", "フル充電 · 電源接続中", "已充滿 · 電源供電"),
        ["已接通电源"] = ("Plugged in", "電源接続中", "已接通電源"),
        ["蓝牙连接"] = ("Bluetooth", "Bluetooth 接続", "藍牙連線"),
        ["无线接收器"] = ("Wireless Receiver", "ワイヤレスレシーバー", "無線接收器"),
        ["无线耳塞"] = ("Wireless Earbuds", "ワイヤレスイヤホン", "無線耳塞"),
        ["蓝牙设备"] = ("Bluetooth Device", "Bluetooth デバイス", "藍牙裝置"),
        ["2.4G · 充电中"] = ("2.4G · Charging", "2.4G · 充電中", "2.4G · 充電中"),
        ["2.4G · 麦克风静音"] = ("2.4G · Mic Muted", "2.4G · マイクミュート", "2.4G · 麥克風靜音"),
        ["2.4G 无线"] = ("2.4G Wireless", "2.4G ワイヤレス", "2.4G 無線"),
        ["未知的自启模式"] = ("Unknown auto-start mode", "不明な自動起動モード", "未知的自啟模式"),
        ["程序目录是符号链接或联接点，拒绝加固"] = ("App directory is a symlink or junction; hardening refused", "アプリフォルダがシンボリックリンクのため強化を拒否しました", "程式目錄為符號連結或聯接點，拒絕加固"),
        ["程序子目录包含重解析点，拒绝加固"] = ("App subdirectory contains a reparse point; hardening refused", "サブフォルダに再解析ポイントが含まれるため強化を拒否しました", "程式子目錄包含重解析點，拒絕加固"),
        ["程序目录内包含符号链接文件，拒绝加固"] = ("App directory contains a symlink file; hardening refused", "フォルダ内にシンボリックリンクが含まれるため強化を拒否しました", "程式目錄內包含符號連結檔案，拒絕加固"),
        ["需要管理员权限才能创建免 UAC 弹窗的开机自启计划任务"] = ("Administrator privileges required to create UAC-free startup task", "UAC なしの自動起動タスク作成には管理者権限が必要です", "需要管理員權限才能建立免 UAC 彈窗的開機自啟工作排程"),
        ["无法确定自启程序路径（当前不是以 BrimPod.exe 方式运行），未创建计划任务"] = ("Cannot resolve BrimPod.exe path; startup task not created", "BrimPod.exe のパスを特定できないためタスクを作成できません", "無法確定自啟程式路徑（目前並非以 BrimPod.exe 執行），未建立工作排程"),
        ["无法解析程序所在目录"] = ("Cannot resolve application directory", "アプリディレクトリを解決できません", "無法解析程式所在目錄"),
        ["当前所在父目录允许普通权限重命名或替换（如桌面/下载/普通用户子目录），为防止本地提权，请使用安装包安装到 Program Files，或将便携版放到盘符根目录下的独立 BrimPod 文件夹（如 C:\\BrimPod）后再开启管理员自启"] = ("Current parent folder is writable by non-admin users (e.g. Desktop/Downloads). To prevent privilege escalation, install to Program Files or move the portable build to a root folder like C:\\BrimPod before enabling Admin Auto-Start.", "現在の親フォルダは一般権限で変更可能です（デスクトップ／ダウンロード等）。権限昇格防止のため、Program Files へインストールするか C:\\BrimPod 等に移動してから管理者自動起動を有効にしてください。", "目前所在父目錄允許一般權限重新命名或替換（如桌面/下載/一般使用者子目錄），為防止本機提權，請使用安裝包安裝至 Program Files，或將可攜版放至磁碟根目錄的獨立 BrimPod 資料夾（如 C:\\BrimPod）後再開啟管理員自啟"),
        ["加固程序目录管理员权限失败"] = ("Failed to harden app directory ACLs", "アプリフォルダの権限強化に失敗しました", "加固程式目錄管理員權限失敗"),
        ["创建管理员开机自启计划任务失败"] = ("Failed to create Admin startup task", "管理者自動起動タスクの作成に失敗しました", "建立管理員開機自啟工作排程失敗"),
        ["找不到 BrimPod.exe，请以管理员身份运行后再操作"] = ("BrimPod.exe not found; please run as Administrator and retry", "BrimPod.exe が見つかりません。管理者として実行し再試行してください", "找不到 BrimPod.exe，請以管理員身分執行後再操作"),
        ["未授予管理员权限"] = ("Administrator privileges not granted", "管理者権限が付与されていません", "未授予管理員權限"),
        ["修改计划任务超时"] = ("Timed out modifying scheduled task", "スケジュールタスクの変更がタイムアウトしました", "修改工作排程逾時"),
        ["修改计划任务失败"] = ("Failed to modify scheduled task", "スケジュールタスクの変更に失敗しました", "修改工作排程失敗"),
        ["删除已存在的计划任务失败（请以管理员身份运行后再操作）"] = ("Failed to remove existing scheduled task (run as Administrator and retry)", "既存のタスク削除に失敗（管理者として実行し再試行してください）", "刪除已存在的工作排程失敗（請以管理員身分執行後再操作）"),
        ["无法打开注册表 Run 键"] = ("Cannot open Registry Run key", "レジストリの Run キーを開けません", "無法開啟登錄檔 Run 機碼"),
        ["无法确定自启程序路径（当前不是以 BrimPod.exe 方式运行），未写入开机自启"] = ("Cannot resolve BrimPod.exe path; auto-start not configured", "BrimPod.exe のパスを特定できないため自動起動を登録できません", "無法確定自啟程式路徑（目前並非以 BrimPod.exe 執行），未寫入開機自啟"),
        ["当前以脚本内存加载模式运行：请使用仓库根目录的 start-admin.ps1 以管理员身份启动。"] = ("Running in script memory-load mode: please use start-admin.ps1 at the repo root to launch as Administrator.", "スクリプトのメモリ読み込みモードで実行中です。リポジトリ直下の start-admin.ps1 から管理者として起動してください。", "目前以指令碼記憶體載入模式執行：請使用倉庫根目錄的 start-admin.ps1 以管理員身分啟動。"),

        // macOS 设置中心、屏幕控制、自动亮度跟随与监控状态
        ["屏幕顶部"] = ("Top Edge", "画面上端", "螢幕頂部"),
        ["屏幕底部"] = ("Bottom Edge", "画面下端", "螢幕底部"),
        ["屏幕左侧"] = ("Left Edge", "画面左端", "螢幕左側"),
        ["屏幕右侧"] = ("Right Edge", "画面右端", "螢幕右側"),
        ["0.5 秒（高频）"] = ("0.5s (High Freq)", "0.5秒（高頻度）", "0.5 秒（高頻）"),
        ["5 秒（极简）"] = ("5s (Minimal)", "5秒（省電力）", "5 秒（極簡）"),
        ["停靠屏幕边缘"] = ("Dock Screen Edge", "画面端への吸着", "停靠螢幕邊緣"),
        ["监控刷新间隔"] = ("Monitor Refresh Interval", "監視更新間隔", "監控重新整理間隔"),
        ["高温告警（CPU/GPU 超阈值时提醒）"] = ("High Temp Alert (when CPU/GPU exceeds threshold)", "高温アラート（CPU/GPU しきい値超過時に通知）", "高溫告警（CPU/GPU 超閾值時提醒）"),
        ["高温告警阈值"] = ("High Temp Threshold", "高温アラートしきい値", "高溫告警閾值"),
        ["90°C（默认）"] = ("90°C (Default)", "90°C（既定）", "90°C（預設）"),
        ["自动亮度已暂停"] = ("Auto brightness paused", "自動輝度を一時停止中", "自動亮度已暫停"),
        ["自动亮度未开启"] = ("Auto brightness off", "自動輝度オフ", "自動亮度未開啟"),
        ["未找到活动的内建屏，自动亮度已暂停；外接屏保持当前亮度。"] = ("No active built-in display found; auto brightness paused (external displays unchanged).", "有効な内蔵ディスプレイが見つからないため自動輝度を一時停止（外部画面は維持）。", "未找到使用中的內建螢幕，自動亮度已暫停；外接螢幕維持目前亮度。"),
        ["内建屏已关闭或休眠，自动亮度已暂停；外接屏保持当前亮度。"] = ("Built-in display is off or asleep; auto brightness paused (external displays unchanged).", "内蔵ディスプレイがオフまたはスリープのため自動輝度を一時停止（外部画面は維持）。", "內建螢幕已關閉或休眠，自動亮度已暫停；外接螢幕維持目前亮度。"),
        ["无法读取内建屏，已暂停跟随："] = ("Cannot read built-in display; auto-follow paused: ", "内蔵ディスプレイを読み取れず追従を一時停止：", "無法讀取內建螢幕，已暫停跟隨："),
        ["自动亮度有屏暂停："] = ("Auto brightness paused for display: ", "自動輝度が一部の画面で一時停止：", "自動亮度有螢幕暫停："),
        ["自动亮度读取失败，下轮重试"] = ("Auto brightness read failed; retrying next cycle", "自動輝度の取得に失敗、次回再試行", "自動亮度讀取失敗，下輪重試"),
        ["亮度读不到"] = ("brightness unreadable", "輝度を読み取れません", "亮度無法讀取"),
        ["亮度读取失败"] = ("brightness read failed", "輝度の取得に失敗", "亮度讀取失敗"),
        ["写入未确认，已暂停"] = ("write unconfirmed, paused", "書込未確認のため一時停止", "寫入未確認，已暫停"),
        ["写入失败"] = ("write failed", "書き込み失敗", "寫入失敗"),
        ["亮度："] = ("Brightness: ", "輝度：", "亮度："),
        ["对比度："] = ("Contrast: ", "コントラスト：", "對比度："),
        ["已读取当前设置"] = ("Current settings loaded", "現在の設定を取得済み", "已讀取目前設定"),
        ["显示器不支持此项"] = ("Not supported by display", "このディスプレイでは非対応", "顯示器不支援此項"),
        ["显示器响应超时，请检查连接后刷新。"] = ("Display timed out. Check cable and refresh.", "ディスプレイがタイムアウトしました。接続を確認して更新してください。", "顯示器回應逾時，請檢查連線後重新整理。"),
        ["可选控制项暂不可用"] = ("Optional control temporarily unavailable", "オプション制御は一時的に利用不可", "可選控制項暫不可用"),
        ["显示器返回的静音状态无效。"] = ("Display returned an invalid mute state.", "ディスプレイから無効なミュート状態が返されました。", "顯示器傳回的靜音狀態無效。"),
        ["未找到 ddc-helper（随包工具缺失）"] = ("ddc-helper not found (bundled helper missing)", "ddc-helper が見つかりません（同梱ツール欠落）", "未找到 ddc-helper（隨包工具缺失）"),
        ["显示器控制失败，请刷新后重试。"] = ("Display control failed. Refresh and retry.", "ディスプレイ制御に失敗しました。更新して再試行してください。", "顯示器控制失敗，請重新整理後重試。"),
        ["显示器返回格式无效"] = ("Invalid display response format", "ディスプレイの応答形式が無効です", "顯示器傳回格式無效"),
        ["显示器返回的数值无效。"] = ("Display returned an invalid value.", "ディスプレイから無効な数値が返されました。", "顯示器傳回的數值無效。"),
        ["显示器返回格式无法解析"] = ("Unable to parse display response", "ディスプレイの応答を解析できません", "顯示器傳回格式無法解析"),
        ["此项写入已暂停，请检查连接后点\"允许重试\"。"] = ("Writes paused for this control. Check cable and click 'Allow Retry'.", "この項目の書き込みは一時停止中です。接続確認後「再試行を許可」をクリックしてください。", "此項寫入已暫停，請檢查連線後點「允許重試」。"),
        ["显示器未确认目标值。请检查显示器设置或连接后重试。"] = ("Display did not confirm target value. Check OSD settings or cable.", "ディスプレイが目標値を確認できませんでした。設定や接続を確認してください。", "顯示器未確認目標值。請檢查顯示器設定或連線後重試。"),
        ["仅 macOS 支持"] = ("macOS only", "macOS のみ対応", "僅 macOS 支援"),
        ["系统未确认目标亮度，请刷新后检查。"] = ("System did not confirm target brightness. Refresh to verify.", "システムが目標輝度を確認できませんでした。更新して確認してください。", "系統未確認目標亮度，請重新整理後檢查。"),
        ["未找到 screen-guardian（随包工具缺失，请重新安装）"] = ("screen-guardian not found (bundled helper missing; please reinstall)", "screen-guardian が見つかりません（再インストールしてください）", "未找到 screen-guardian（隨包工具缺失，請重新安裝）"),
        ["请先连接并开启一台实体外接显示器，再关闭内建屏。"] = ("Connect and power on a physical external display before turning off the built-in display.", "内蔵ディスプレイをオフにする前に、物理的な外部モニターを接続してオンにしてください。", "請先連接並開啟一台實體外接顯示器，再關閉內建螢幕。"),
        ["无法启动守护进程"] = ("Failed to start guardian process", "保護プロセスを起動できません", "無法啟動守護行程"),
        ["屏幕恢复保护程序无响应，已取消关闭内建屏。"] = ("Display recovery guardian did not respond; cancelled turning off built-in display.", "画面復帰保護プログラムが応答しないため内蔵画面のオフを中止しました。", "螢幕恢復保護程式無回應，已取消關閉內建螢幕。"),
        ["内建屏关闭失败"] = ("Failed to turn off built-in display", "内蔵ディスプレイをオフにできませんでした", "內建螢幕關閉失敗"),
        ["未找到 island-hotkey（随包工具缺失）"] = ("island-hotkey not found (bundled helper missing)", "island-hotkey が見つかりません（同梱ツール欠落）", "未找到 island-hotkey（隨包工具缺失）"),
        ["探针启动失败"] = ("Helper failed to start", "ヘルパーの起動に失敗しました", "探針啟動失敗"),
        ["快捷键注册失败"] = ("Failed to register global hotkeys", "ショートカット登録に失敗しました", "快速鍵註冊失敗"),
        ["全范围 0–100"] = ("Full 0–100", "全範囲 0–100", "全範圍 0–100"),
        ["窄范围 20–80"] = ("Narrow 20–80", "狭域 20–80", "窄範圍 20–80"),
        ["较高"] = ("Elevated", "やや高め", "較高"),
        ["过高"] = ("Critical", "高温", "過高"),
        ["系统媒体控制"] = ("System Media Control", "システムメディア制御", "系統媒體控制"),
        ["打开 Apple Music / Spotify / 浏览器播放音频后自动同步"] = ("Open Apple Music, Spotify, or a browser to sync playback automatically", "Apple Music / Spotify / ブラウザで再生すると自動で連動します", "開啟 Apple Music / Spotify / 瀏覽器播放音訊後自動同步"),
        ["未检测到屏幕控制通道（随包工具缺失或非 Apple Silicon）"] = ("No display control channel detected (helper missing or non-Apple Silicon)", "ディスプレイ制御チャンネル未検出（ツール欠落または非 Apple Silicon）", "未偵測到螢幕控制通道（隨包工具缺失或非 Apple Silicon）"),
        ["不支持"] = ("Unsupported", "非対応", "不支援"),
        ["内建屏（已关闭）"] = ("Built-in Display (Off)", "内蔵ディスプレイ（オフ）", "內建螢幕（已關閉）"),
        ["已保持关闭 · 退出或拔掉外接屏会自动恢复"] = ("Kept off · Auto-restores on quit or when external display is unplugged", "オフを維持 · 終了または外部画面切断で自動復帰", "已保持關閉 · 結束或拔除外接螢幕會自動恢復"),
        ["关闭内置屏幕后，键盘和触控板仍可使用。"] = ("Keyboard and trackpad remain active while the built-in display is off.", "内蔵画面をオフにしてもキーボードとトラックパッドは使えます。", "關閉內建螢幕後，鍵盤與觸控板仍可使用。"),
        ["内置显示器 · 系统调光"] = ("Built-in Display · System Dimming", "内蔵ディスプレイ · システム調光", "內建顯示器 · 系統調光"),
        ["外接显示器 · 硬件调光"] = ("External Display · Hardware Dimming", "外部ディスプレイ · ハードウェア調光", "外接顯示器 · 硬體調光"),
        ["色温"] = ("Color Temp", "色温度", "色溫"),
        ["自动色温"] = ("Auto Temp", "自動色温度", "自動色溫"),
        ["红"] = ("R", "赤", "紅"),
        ["绿"] = ("G", "緑", "綠"),
        ["蓝"] = ("B", "青", "藍"),
        ["写入已暂停：显示器未确认目标值 · 检查连接线与 DDC/CI"] = ("Write paused: display did not confirm target · Check cable & DDC/CI", "書込一時停止：目標値未確認 · ケーブルと DDC/CI を確認", "寫入已暫停：顯示器未確認目標值 · 檢查連接線與 DDC/CI"),
        ["正在读取…"] = ("Reading…", "読み取り中…", "正在讀取…"),
        ["允许重试"] = ("Allow Retry", "再試行を許可", "允許重試"),
        ["恢复预设"] = ("Restore Preset", "プリセット適用", "恢復預設"),
        ["预设"] = ("Preset", "プリセット", "預設"),
        ["保存当前为预设"] = ("Save Current as Preset", "現在値をプリセット保存", "儲存目前為預設"),
        ["保存亮度 / 对比度 / 音量的当前设备值"] = ("Save current brightness, contrast, and volume levels", "現在の輝度・コントラスト・音量を保存", "儲存亮度 / 對比度 / 音量的目前裝置值"),
        ["亮度拖动即生效；对比度、音量同样即时生效。外接屏需在显示器菜单中开启 DDC/CI。"] = ("Brightness, contrast, and volume apply live. Enable DDC/CI in external monitor OSD.", "輝度・コントラスト・音量は即座に反映されます。外部モニターは OSD で DDC/CI を有効にしてください。", "亮度拖曳即生效；對比度、音量同樣即時生效。外接螢幕需在顯示器選單開啟 DDC/CI。"),
        ["支持蓝牙鼠标 / 键盘 / 耳机 / 手柄及本机内置电池"] = ("Supports Bluetooth mice, keyboards, headsets, gamepads & internal battery", "Bluetooth マウス・キーボード・ヘッドセット・ゲームパッド・内蔵バッテリー対応", "支援藍牙滑鼠 / 鍵盤 / 耳機 / 手把及本機內建電池"),
        ["内置"] = ("Built-in", "内蔵", "內建"),
        ["耳机"] = ("Headset", "ヘッドセット", "耳機"),
        ["用户"] = ("User", "ユーザー", "使用者"),
        ["复制文字或拖入文件到灵动岛即可暂存"] = ("Copy text or drop files onto BrimPod to stage them here", "テキストをコピーするかファイルをドロップして一時保管", "複製文字或拖入檔案至靈動島即可暫存"),
        ["工作"] = ("Work", "仕事", "工作"),
        ["导出全部"] = ("Export All", "すべて書き出す", "匯出全部"),
        ["这个分类下暂无记录"] = ("No items in this category", "このカテゴリに履歴はありません", "此分類下暫無記錄"),
        ["磁盘"] = ("Disk", "ディスク", "磁碟"),
        ["未采集（仅监控页读取）"] = ("Idle (sampled on Monitor tab)", "未計測（モニタータブのみ）", "未採集（僅監控頁讀取）"),
        ["暂无高占用应用"] = ("No high-usage apps", "高負荷アプリなし", "暫無高使用率應用"),
        ["尚未读取"] = ("Not sampled yet", "未取得", "尚未讀取"),
        ["首个采样周期"] = ("Initial sample", "初回サンプリング", "首次取樣週期"),
        ["无内置电池"] = ("No internal battery", "内蔵バッテリーなし", "無內建電池"),
        ["读数正常"] = ("Readings normal", "計測正常", "讀數正常"),
        ["已切回显示器标准白点（自动色温）"] = ("Switched back to standard white point (Auto Temp)", "標準ホワイトポイント（自動色温度）に戻しました", "已切回顯示器標準白點（自動色溫）"),
        ["切回标准白点失败，请检查显示器的 DDC/CI 设置"] = ("Failed to reset white point. Check monitor DDC/CI settings.", "標準ホワイトポイントへの切替に失敗。モニターの DDC/CI 設定を確認してください。", "切回標準白點失敗，請檢查顯示器的 DDC/CI 設定"),
        ["已切到「用户」色温（可用下方 RGB 手动微调）"] = ("Switched to 'User' color temp (adjust RGB sliders below)", "「ユーザー」色温度に切替（下の RGB で調整可能）", "已切至「使用者」色溫（可用下方 RGB 手動微調）"),
        ["正在重置颜色…"] = ("Resetting colors…", "色をリセット中…", "正在重設顏色…"),
        ["展开/隐藏面板"] = ("Expand / Hide Panel", "パネルを展開 / 非表示", "展開/隱藏面板"),
        ["切换收起样式"] = ("Switch Capsule View", "カプセル表示を切替", "切換收起樣式"),
        ["切换展开页"] = ("Switch Expanded Tab", "展開タブを切替", "切換展開頁"),
        ["正在检测屏幕（或打开一次屏幕页）…"] = ("Detecting displays (or open the Displays tab once)…", "ディスプレイ検出中（またはディスプレイタブを開いてください）…", "正在偵測螢幕（或開啟一次螢幕頁）…"),
        ["此项写入已暂停，请到屏幕页点\"允许重试\""] = ("Write paused; open Displays tab and click 'Allow Retry'", "書込一時停止中。ディスプレイタブで「再試行を許可」をクリックしてください", "此項寫入已暫停，請至螢幕頁點「允許重試」"),
        ["亮度已调整并读取确认"] = ("Brightness applied and verified", "輝度を適用し確認しました", "亮度已調整並讀取確認"),
        ["写入已暂停：显示器未确认目标值"] = ("Write paused: display did not confirm target value", "書込一時停止：目標値が未確認", "寫入已暫停：顯示器未確認目標值"),
        ["此项写入已暂停"] = ("Write paused for this control", "この項目の書き込みは一時停止中", "此項寫入已暫停"),
        ["写入失败："] = ("Write failed: ", "書き込み失敗：", "寫入失敗："),
        ["请检查连接后重试"] = ("Check connection and retry", "接続を確認して再試行してください", "請檢查連線後重試"),
        ["写入已暂停 · 到屏幕页点\"允许重试\""] = ("Write paused · Click 'Allow Retry' in Displays tab", "書込一時停止 · ディスプレイタブで「再試行を許可」", "寫入已暫停 · 至螢幕頁點「允許重試」"),
        ["已取消静音"] = ("Unmuted", "ミュート解除済み", "已取消靜音"),
        ["静音失败，请检查显示器设置"] = ("Mute failed; check monitor settings", "ミュート切替に失敗。モニター設定を確認してください", "靜音失敗，請檢查顯示器設定"),
        ["全范围 0-100"] = ("Full 0-100", "全範囲 0-100", "全範圍 0-100"),
        ["护眼 10-90"] = ("Eye-Care 10-90", "アイケア 10-90", "護眼 10-90"),
        ["窄范围 20-80"] = ("Narrow 20-80", "狭域 20-80", "窄範圍 20-80"),
        ["当前亮度 "] = ("Brightness ", "現在の輝度 ", "目前亮度 "),
        ["读取中"] = ("Loading", "読込中", "讀取中"),
        ["亮度已实时调整并读取确认"] = ("Brightness updated and verified", "輝度をリアルタイム適用し確認しました", "亮度已即時調整並讀取確認"),
        ["已应用并读取确认"] = ("Applied and verified", "適用して確認しました", "已套用並讀取確認"),
        ["自动跟随设置失败，请重试"] = ("Failed to update auto-follow; please retry", "自動追従の設定に失敗しました。再試行してください", "自動跟隨設定失敗，請重試"),
        ["已允许再次尝试写入，请调整目标值。"] = ("Retry enabled — adjust target value to apply.", "再試行を許可しました。目標値を調整してください。", "已允許再次嘗試寫入，請調整目標值。"),
        ["静音已应用并读取确认"] = ("Mute applied and verified", "ミュートを適用し確認しました", "靜音已套用並讀取確認"),
        ["静音写入未确认"] = ("Mute change unconfirmed", "ミュート変更が未確認", "靜音寫入未確認"),
        ["静音写入失败"] = ("Failed to write mute state", "ミュート書き込み失敗", "靜音寫入失敗"),
        ["预设保存失败，请重试"] = ("Failed to save preset; please retry", "プリセットの保存に失敗しました。再試行してください", "預設儲存失敗，請重試"),
        ["预设恢复失败，请重试"] = ("Failed to restore preset; please retry", "プリセットの復元に失敗しました。再試行してください", "預設恢復失敗，請重試"),
        ["亮度调节完成后才能保存预设。"] = ("Wait for brightness adjustment to finish before saving preset.", "輝度調整が完了してからプリセットを保存してください。", "亮度調整完成後才能儲存預設。"),
        ["当前设备值已保存为此显示器的预设。"] = ("Current values saved as preset for this display.", "現在の設定値をこのディスプレイのプリセットとして保存しました。", "目前裝置值已儲存為此顯示器的預設。"),
        ["预设保存失败。"] = ("Failed to save preset.", "プリセットの保存に失敗しました。", "預設儲存失敗。"),
        ["预设的可用项目与当前设置一致；不可用或暂停的项目已跳过。"] = ("Available preset items already match; unavailable or paused items were skipped.", "有効なプリセット項目は現在値と一致しています（非対応・一時停止項目はスキップ）。", "預設的可用項目與目前設定一致；不可用或暫停的項目已略過。"),
        ["预设已恢复并读取确认"] = ("Preset restored and verified", "プリセットを復元し確認しました", "預設已恢復並讀取確認"),
        ["内建屏开关操作失败："] = ("Built-in display toggle failed: ", "内蔵ディスプレイ切替失敗：", "內建螢幕切換操作失敗："),
        ["关闭失败："] = ("Turn-off failed: ", "オフに失敗：", "關閉失敗："),
        ["文件夹"] = ("Folder", "フォルダ", "資料夾"),
        ["温度探针缺失（island-thermal）"] = ("Thermal probe missing (island-thermal)", "温度プローブ未検出 (island-thermal)", "溫度探針缺失（island-thermal）"),
        ["探针无输出"] = ("No probe output", "プローブ出力なし", "探針無輸出"),
        ["输出无法解析"] = ("Unparseable probe output", "出力を解析できません", "輸出無法解析"),
        ["无法启动子进程"] = ("Failed to start child process", "サブプロセスを起動できません", "無法啟動子行程"),
        ["是"] = ("Yes", "はい", "是"),
        ["否"] = ("No", "いいえ", "否"),

        // v1.7 桌面体验增强：输入法/大写提示、外设低电与三电量、浏览器顶栏避让、AI 额度增强、倒计时/番茄钟、月历与农历
        ["输入法与大写提示"] = ("Input Method & Caps Lock Toast", "IME・Caps Lock 通知", "輸入法與大寫提示"),
        ["切换输入法或 Caps Lock 时弹出轻提示"] = ("Show a brief toast when switching input method or Caps Lock", "入力方式や Caps Lock 切替時に軽い通知を表示", "切換輸入法或 Caps Lock 時彈出輕提示"),
        ["中文"] = ("Chinese", "中国語", "中文"),
        ["英文"] = ("English", "英語", "英文"),
        ["中"] = ("ZH", "中", "中"),
        ["英"] = ("EN", "英", "英"),
        ["大写锁定"] = ("Caps Lock", "Caps Lock", "大寫鎖定"),
        ["大写已开启"] = ("Caps Lock On", "Caps Lock オン", "大寫已開啟"),
        ["大写已关闭"] = ("Caps Lock Off", "Caps Lock オフ", "大寫已關閉"),

        ["外设低电提醒阈值"] = ("Peripheral Low Battery Threshold", "周辺機器の低残量しきい値", "外設低電提醒閾值"),
        ["左"] = ("L", "左", "左"),
        ["右"] = ("R", "右", "右"),
        ["盒"] = ("Case", "ケース", "盒"),

        ["避让浏览器/WPS 标签栏"] = ("Avoid Browser / WPS Tab Bar", "ブラウザ / WPS タブバーを回避", "避讓瀏覽器/WPS 分頁列"),
        ["顶部胶囊避让浏览器/WPS 标签栏"] = ("Top capsule avoids browser & WPS tab bars", "上部カプセルでブラウザ / WPS タブバーを回避", "頂部膠囊避讓瀏覽器/WPS 分頁列"),

        ["额度预警阈值"] = ("Quota Warning Threshold", "クォータ警告しきい値", "額度預警閾值"),
        ["额度告警阈值"] = ("Quota Critical Threshold", "クォータ危険しきい値", "額度告警閾值"),
        ["GLM 套餐"] = ("GLM Plan", "GLM プラン", "GLM 方案"),
        ["MiMo 套餐"] = ("MiMo Plan", "MiMo プラン", "MiMo 方案"),
        ["TRAE CN"] = ("TRAE CN", "TRAE CN", "TRAE CN"),
        ["TRAE"] = ("TRAE", "TRAE", "TRAE"),
        ["Kiro"] = ("Kiro", "Kiro", "Kiro"),
        ["检测本机 TRAE CN 并支持填写 Bearer JWT 令牌查询官方订阅额度"] = ("Detects local TRAE CN and queries official subscription quota with a Bearer JWT token", "ローカル TRAE CN を検出し、Bearer JWT トークンで公式クォータを取得", "偵測本機 TRAE CN 並支援填寫 Bearer JWT 權杖查詢官方訂閱額度"),
        ["检测本机 TRAE 并支持填写 Bearer JWT 令牌查询官方订阅额度"] = ("Detects local TRAE and queries official subscription quota with a Bearer JWT token", "ローカル TRAE を検出し、Bearer JWT トークンで公式クォータを取得", "偵測本機 TRAE 並支援填寫 Bearer JWT 權杖查詢官方訂閱額度"),
        ["只读检测本机 ~/.kiro 与 AWS SSO 登录缓存状态"] = ("Read-only check of local ~/.kiro and AWS SSO session cache", "ローカルの ~/.kiro と AWS SSO キャッシュを読み取り専用で確認", "唯讀偵測本機 ~/.kiro 與 AWS SSO 登入快取狀態"),
        ["填写智谱 GLM Coding Plan API Key 查询套餐额度"] = ("Enter Zhipu GLM Coding Plan API Key to check plan quota", "Zhipu GLM Coding Plan API キーでクォータを確認", "填寫智譜 GLM Coding Plan API Key 查詢方案額度"),
        ["填写小米 MiMo 套餐密钥（tp- 开头）查询额度"] = ("Enter Xiaomi MiMo plan key (starting with tp-) to check quota", "Xiaomi MiMo プランキー（tp- 始まり）でクォータを確認", "填寫小米 MiMo 方案金鑰（tp- 開頭）查詢額度"),
        ["已安装"] = ("Installed", "インストール済み", "已安裝"),
        ["本机已安装"] = ("Installed Locally", "ローカル検出済み", "本機已安裝"),
        ["快速请求"] = ("Fast Requests", "高速リクエスト", "快速請求"),
        ["SSO 会话"] = ("SSO Session", "SSO セッション", "SSO 工作階段"),
        ["SSO 会话有效"] = ("SSO Session Active", "SSO セッション有効", "SSO 工作階段有效"),
        ["令牌失效"] = ("Token Invalid", "トークン無効", "權杖失效"),
        ["密钥格式不符"] = ("Invalid Key Format", "キー形式不一致", "金鑰格式不符"),
        ["解析失败"] = ("Parse Failed", "解析失敗", "解析失敗"),
        ["接口返回格式无法识别"] = ("Unrecognized API response format", "API 応答形式を認識できません", "介面傳回格式無法識別"),
        ["Bearer JWT 令牌已过期或无效，请在设置重新填写"] = ("Bearer JWT token expired or invalid; update it in Settings", "Bearer JWT トークンが期限切れまたは無効です。設定で再入力してください", "Bearer JWT 權杖已過期或無效，請在設定重新填寫"),
        ["已检测到本机安装（已关闭联网读取）"] = ("Local installation detected (online check disabled)", "ローカルインストール検出済み（オンライン取得オフ）", "已偵測到本機安裝（已關閉聯網讀取）"),
        ["已检测到本机目录（可在设置填写 JWT 令牌查额度）"] = ("Local directory detected (add JWT token in Settings for quota)", "ローカル検出済み（設定で JWT を入力するとクォータ表示）", "已偵測到本機目錄（可在設定填寫 JWT 權杖查額度）"),
        ["请在设置填写 TRAE CN 官方 Bearer JWT 令牌"] = ("Enter TRAE CN official Bearer JWT token in Settings", "設定で TRAE CN 公式 Bearer JWT トークンを入力してください", "請在設定填寫 TRAE CN 官方 Bearer JWT 權杖"),
        ["请在设置填写 TRAE 官方 Bearer JWT 令牌"] = ("Enter TRAE official Bearer JWT token in Settings", "設定で TRAE 公式 Bearer JWT トークンを入力してください", "請在設定填寫 TRAE 官方 Bearer JWT 權杖"),
        ["已检测到 ~/.kiro，尚未发现活跃 SSO 会话"] = ("Detected ~/.kiro; no active AWS SSO session found", "~/.kiro を検出しましたが有効な SSO セッションがありません", "已偵測到 ~/.kiro，尚未發現活躍 SSO 工作階段"),
        ["未检测到本机 ~/.kiro 或 AWS SSO 缓存目录"] = ("Local ~/.kiro or AWS SSO cache directory not found", "ローカルの ~/.kiro または AWS SSO キャッシュが見つかりません", "未偵測到本機 ~/.kiro 或 AWS SSO 快取目錄"),
        ["Kiro 本机 AWS SSO 缓存已过期，请重新打开 Kiro 登录"] = ("Kiro local AWS SSO cache expired; reopen Kiro to sign in", "Kiro の AWS SSO キャッシュ期限切れです。Kiro を開いて再ログインしてください", "Kiro 本機 AWS SSO 快取已過期，請重新開啟 Kiro 登入"),
        ["请在设置填写智谱 GLM Coding Plan API Key"] = ("Enter Zhipu GLM Coding Plan API Key in Settings", "設定で GLM Coding Plan API キーを入力してください", "請在設定填寫智譜 GLM Coding Plan API Key"),
        ["GLM 套餐 API Key 被拒绝，请检查密钥"] = ("GLM plan API Key rejected; please check the key", "GLM プラン API キーが拒否されました。キーを確認してください", "GLM 方案 API Key 被拒絕，請檢查金鑰"),
        ["请在设置填写 MiMo 套餐密钥（tp- 开头）"] = ("Enter MiMo plan key (starting with tp-) in Settings", "設定で MiMo プランキー（tp- 始まり）を入力してください", "請在設定填寫 MiMo 方案金鑰（tp- 開頭）"),
        ["MiMo 套餐需填写 tp- 开头的套餐密钥"] = ("MiMo plan requires a key starting with tp-", "MiMo プランには tp- で始まるキーが必要です", "MiMo 方案需填寫 tp- 開頭的方案金鑰"),
        ["MiMo 套餐密钥被拒绝，请确认 tp- 密钥有效"] = ("MiMo plan key rejected; verify your tp- key", "MiMo プランキーが拒否されました。tp- キーを確認してください", "MiMo 方案金鑰被拒絕，請確認 tp- 金鑰有效"),

        ["倒计时"] = ("Countdown", "カウントダウン", "倒數計時"),
        ["番茄钟"] = ("Pomodoro", "ポモドーロ", "番茄鐘"),
        ["开始"] = ("Start", "開始", "開始"),
        ["暂停"] = ("Pause", "一時停止", "暫停"),
        ["继续"] = ("Resume", "再開", "繼續"),
        ["计时结束"] = ("Time's Up", "タイマー終了", "計時結束"),
        ["知道了"] = ("Got It", "了解", "知道了"),
        ["再来一次"] = ("Restart", "もう一度", "再來一次"),
        ["自定义分钟"] = ("Custom Minutes", "カスタム分", "自訂分鐘"),
        ["空闲"] = ("Idle", "待機中", "閒置"),
        ["分钟"] = ("min", "分", "分鐘"),

        ["月历与节假日"] = ("Calendar & Holidays", "カレンダーと祝日", "月曆與節假日"),
        ["月历与倒计时"] = ("Calendar & Timer", "カレンダーとタイマー", "月曆與倒數計時"),
        ["返回"] = ("Back", "戻る", "返回"),
        ["今天"] = ("Today", "今日", "今天"),
        ["回到今天"] = ("Back to Today", "今日へ戻る", "回到今天"),
        ["上个月"] = ("Prev Month", "前月", "上個月"),
        ["下个月"] = ("Next Month", "翌月", "下個月"),
        ["休"] = ("Off", "休", "休"),
        ["班"] = ("Work", "出", "班"),
        ["距离"] = ("Until", "まで", "距離"),
        ["还有 {n} 天"] = ("{n} days left", "あと {n} 日", "還有 {n} 天"),
        ["就是今天"] = ("Today", "今日", "就是今天"),
        ["农历"] = ("Lunar", "旧暦", "農曆"),
        ["节假日"] = ("Holidays", "祝日", "節假日"),
        ["调休"] = ("Adjusted Workday", "振替出勤", "補班"),
        ["一"] = ("Mon", "月", "一"),
        ["二"] = ("Tue", "火", "二"),
        ["三"] = ("Wed", "水", "三"),
        ["四"] = ("Thu", "木", "四"),
        ["五"] = ("Fri", "金", "五"),
        ["六"] = ("Sat", "土", "六"),
        ["日"] = ("Sun", "日", "日"),
        ["元旦"] = ("New Year's Day", "元日", "元旦"),
        ["春节"] = ("Spring Festival", "春節", "春節"),
        ["清明节"] = ("Qingming Festival", "清明節", "清明節"),
        ["劳动节"] = ("Labor Day", "メーデー", "勞動節"),
        ["端午节"] = ("Dragon Boat Festival", "端午節", "端午節"),
        ["中秋节"] = ("Mid-Autumn Festival", "中秋節", "中秋節"),
        ["国庆节"] = ("National Day", "国慶節", "國慶節"),

        // 虚拟宠物陪伴升级：子视图、互动按钮、配饰、设置项、心情标签与轻语气泡
        ["宠物伙伴"] = ("Pet Companion", "ペット相棒", "寵物夥伴"),
        ["宠物"] = ("Pet", "ペット", "寵物"),
        ["好感度"] = ("Affinity", "なかよし度", "好感度"),
        ["亲密度"] = ("Affinity", "親密度", "親密度"),
        ["已满级"] = ("Max Level", "最大レベル", "已滿級"),
        ["今日陪伴"] = ("Today Together", "今日の相棒時間", "今日陪伴"),
        ["今日互动"] = ("Today Interactions", "今日のふれあい", "今日互動"),
        ["累计轻抚"] = ("Total Pets", "累計なでなで", "累計輕撫"),
        ["当前心情"] = ("Mood", "いまの気分", "目前心情"),
        ["配饰"] = ("Accessory", "アクセサリー", "配飾"),
        ["外观与配色"] = ("Style & Color", "スタイル・カラー", "外觀與配色"),
        ["悬停轻抚小形象可触发呼噜互动"] = ("Move pointer back and forth over the pet to pet it", "ペットの上でカーソルを左右に動かしてなでなで", "懸停輕撫小形象可觸發呼嚕互動"),

        ["摸摸头"] = ("Pet", "なでなで", "摸摸頭"),
        ["投喂零食"] = ("Feed", "おやつ", "投餵零食"),
        ["逗一逗"] = ("Play", "あそぶ", "逗一逗"),

        ["无配饰"] = ("None", "なし", "無配飾"),
        ["情境自动"] = ("Auto (Context)", "自動（状況連動）", "情境自動"),
        ["小芽"] = ("Sprout", "ふたば", "小芽"),
        ["蝴蝶结"] = ("Ribbon Bow", "リボン", "蝴蝶結"),
        ["墨镜"] = ("Sunglasses", "サングラス", "墨鏡"),
        ["皇冠"] = ("Crown", "王冠", "皇冠"),
        ["光环"] = ("Halo", "ヘイロー", "光環"),
        ["未解锁"] = ("Locked", "未解放", "未解鎖"),

        ["小形象配饰"] = ("Pet Accessory", "ペットアクセサリー", "小形象配飾"),
        ["小形象情绪气泡"] = ("Pet Mood Bubble", "ペット感情吹き出し", "小形象情緒氣泡"),
        ["互动或情境变化时弹出 1.5 秒轻语气泡"] = ("Show a brief 1.5s mood bubble on interactions or context changes", "ふれあいや状況変化時に1.5秒の吹き出しを表示", "互動或情境變化時彈出 1.5 秒輕語氣泡"),
        ["小形象情境联动"] = ("Pet Context Reactions", "ペット状況連動", "小形象情境聯動"),
        ["跟随听歌、倒计时、电量与负载变化自动切换表情"] = ("React automatically to music, timers, battery, and system load", "音楽・タイマー・バッテリー・負荷に合わせて表情が変化", "跟隨聽歌、倒數計時、電量與負載變化自動切換表情"),

        ["悠闲发呆"] = ("Relaxed", "のんびり", "悠閒發呆"),
        ["呼噜开心"] = ("Purring", "ごろごろ", "呼嚕開心"),
        ["元气满满"] = ("Happy", "ごきげん", "元氣滿滿"),
        ["闪闪发光"] = ("Playful", "きらきら", "閃閃發光"),
        ["庆祝时刻"] = ("Celebrating", "お祝い中", "慶祝時刻"),
        ["呀! 吓一跳"] = ("Surprised", "びっくり", "呀! 嚇一跳"),
        ["哈哈大笑"] = ("Laughing", "にこにこ", "哈哈大笑"),
        ["满心欢喜"] = ("Loving", "メロメロ", "滿心歡喜"),
        ["有点害羞"] = ("Shy", "てれてれ", "有點害羞"),
        ["好热流汗"] = ("Overheated", "あつい", "好熱流汗"),
        ["有点晕眩"] = ("Dizzy", "くらくら", "有點暈眩"),
        ["电量虚弱"] = ("Low Battery", "電池ピンチ", "電量虛弱"),
        ["充电充能"] = ("Charging Up", "充電パワー", "充電充能"),
        ["好奇探头"] = ("Curious Peek", "ちらっ", "好奇探頭"),
        ["专注陪伴"] = ("Focused", "集中モード", "專注陪伴"),
        ["听歌律动"] = ("Grooving", "音楽ノリノリ", "聽歌律動"),
        ["深夜困倦"] = ("Sleepy", "ねむい", "深夜困倦"),

        ["摸摸头 ♥"] = ("Purr ♥", "なでなで ♥", "摸摸頭 ♥"),
        ["真好吃"] = ("Yum!", "おいしい!", "真好吃"),
        ["好开心"] = ("Yay!", "たのしい!", "好開心"),
        ["完成!"] = ("Done!", "完了!", "完成!"),
        ["复制啦"] = ("Copied!", "コピーした!", "複製啦"),
        ["充电中 ⚡"] = ("Charging ⚡", "充電中 ⚡", "充電中 ⚡"),
        ["专注中"] = ("Focusing", "集中中", "專注中"),
        ["好烫!"] = ("So hot!", "あつい!", "好燙!"),
        ["电量告急"] = ("Low batt!", "電池ピンチ!", "電量告急"),
        ["有点晕"] = ("Dizzy...", "くらくら…", "有點暈"),
        ["晚安 zZ"] = ("Sleepy zZ", "おやすみ zZ", "晚安 zZ"),

        // 桌面独立悬浮宠物（双端菜单、设置中心、吸附提示与尺寸档位；注意 "大小" 与输入法徽标 "中" 已在上文定义）
        ["放到桌面"] = ("Float on Desktop", "デスクトップに出す", "放到桌面"),
        ["收回灵动岛"] = ("Dock to Island", "アイランドに戻す", "收回靈動島"),
        ["松手收回灵动岛"] = ("Release to Dock", "離してアイランドに戻す", "放開收回靈動島"),
        ["已在桌面悬浮"] = ("Floating on Desktop", "デスクトップに表示中", "已在桌面懸浮"),
        ["桌面独立小宠"] = ("Floating Desktop Pet", "デスクトップ独立ペット", "桌面獨立小寵"),
        ["可拖出宠物到桌面悬浮（支持 Alt 拖出与拖回吸附）"] = ("Detach the pet to float on your desktop (Alt+drag out & drag back to dock)", "ペットをデスクトップに独立表示できます（Alt ドラッグで取り出し・戻して吸着）", "可拖出寵物到桌面懸浮（支援 Alt 拖出與拖回吸附）"),
        ["桌面宠大小"] = ("Desktop Pet Size", "デスクトップペットのサイズ", "桌面寵大小"),
        ["桌面宠偶尔散步"] = ("Occasional Stroll", "ときどきお散歩", "桌面寵偶爾散步"),
        ["开启后在桌面空闲时偶发小步溜达，默认原地安静陪伴"] = ("Occasionally take short strolls when idle on the desktop; stays still by default", "オンにするとデスクトップ待機時にときどきお散歩します（既定は静かに待機）", "開啟後在桌面閒置時偶發小步溜達，預設原地安靜陪伴"),
        ["桌面宠始终置顶"] = ("Desktop Pet Always on Top", "デスクトップペットを常に最前面", "桌面寵始終置頂"),
        ["桌面宠位置已重置"] = ("Desktop pet position reset", "デスクトップペットの位置をリセットしました", "桌面寵位置已重設"),
        ["小"] = ("Small", "小", "小"),
        ["中等"] = ("Medium", "中", "中等"),
        ["大"] = ("Large", "大", "大"),
        ["小号"] = ("Small", "小", "小號"),
        ["中号"] = ("Medium", "中", "中號"),
        ["大号"] = ("Large", "大", "大號"),
        ["偶尔散步"] = ("Occasional Stroll", "ときどきお散歩", "偶爾散步"),
        ["始终置顶"] = ("Always on Top", "常に最前面", "始終置頂"),
        ["打开宠物伙伴"] = ("Open Pet Companion", "ペット相棒を開く", "開啟寵物夥伴"),
        ["欢迎回来 ♥"] = ("Welcome back ♥", "おかえり ♥", "歡迎回來 ♥"),
        ["按住 Alt 拖出到桌面，或点击按钮释放"] = ("Hold Alt and drag onto the desktop, or click the button to float", "Alt キーを押しながらドラッグ、またはボタンでデスクトップに出す", "按住 Alt 拖出到桌面，或點擊按鈕釋放"),
        ["拖出宠物或点击放到桌面"] = ("Drag the pet out or click Float on Desktop", "ペットを外へドラッグ、または「デスクトップに出す」をクリック", "拖出寵物或點擊放到桌面"),
    };

    // ==================== 繁體中文术语优先替换 + 简繁字表兜底 ====================

    internal static readonly (string Cn, string Tw)[] ZhTwTerms =
    [
        ("内存", "記憶體"), ("显存", "顯存"), ("硬盘", "硬碟"), ("磁盘", "磁碟"),
        ("剪贴板", "剪貼簿"), ("默认", "預設"), ("设置", "設定"), ("网络", "網路"),
        ("网卡", "網路卡"), ("蓝牙", "藍牙"), ("鼠标", "滑鼠"), ("屏幕", "螢幕"),
        ("显示器", "顯示器"), ("程序", "程式"), ("进程", "行程"), ("线程", "執行緒"),
        ("文件", "檔案"), ("文件夹", "資料夾"), ("刷新", "重新整理"), ("自定义", "自訂"),
        ("当前", "目前"), ("权限", "權限"), ("计划任务", "工作排程"), ("休眠", "休眠"),
        ("唤醒", "喚醒"), ("缓存", "快取"), ("复制", "複製"), ("粘贴", "貼上"),
        ("全屏", "全螢幕"), ("窗口", "視窗"), ("软件", "軟體"), ("硬件", "硬體"),
        ("驱动", "驅動"), ("信息", "資訊"), ("数据", "資料"), ("视频", "影片"),
        ("音频", "音訊"), ("在线", "線上"), ("状态", "狀態"), ("激活", "啟用"),
    ];

    // 【2026-12-08 审查 N-1】原 TraditionalChars 比 SimplifiedChars 少 2 字，
    // 且从位置 1804 起整体错位 —— 导致「不适合」→「不選合」、「锁定」→「鋰定」等错字。
    // 现用 OpenCC (s2t) 按简体表逐字重新生成，保证两表等长、逐位对齐。
    // 校验方式：BuildCharMap 依赖逐位对应，长度不等即必然错位。
    private const string SimplifiedChars =
        "万与专业丛东丝丢两严丧个丰临为丽举么义乌乐乔习乡书买乱争于亏云亘亚产亩亲亵亿仅从仑仓仪们价众优伙会伛伞伟传伤伦伪伫体余佣佥侠侣侥侦侧侨侩侪侬俣俦俨俩俪俭债倾傺偻偾偿傥傧储傩儿兑兖党兰关兴兹养兽冁内冈册再冒冕冗写军农冢冲决况冻净凄凉凌减凑凛几凤凫凭凯击凼凿刍划刘则刚创删别刬刭刽刿剀剂剐剑剥剧劝办务劢动励劲劳势勋勐勚匀匦匮区医华协单卖卢卤卧卫却卺厂厅历厉压厌厍厕厢厣厦厨厩厮县参叆叇双发变叙叠叶号叹叽吁后吓吕吗吣吨听启吴呒呓呕呖呗员呙呛呜咏咔咙咛咝咤咴咸哌响哑哒哓哔哕哗哙哜哝哟唛唝唠唡唢唣唤唿啧啬啭啮啰啴啸喷喽喾嗫呵嗳嘘嘤嘱噜噼嚣嚯团园困囱围囵国图圆圣圹场坂坏块坚坛坜坝坞坟坠垄垅垆垒垦垧垩垫垭垯垱垲垴埘埙埚埝埯堑堕塆墙壮声壳壶壸处备复够头夸夹夺奁奂奋奖奥妆妇妈妩妪妫姗姜娄娅娆娇娈娱娲娴婳婴婵婶媪嫒嫔嫱嬷孙学孪宁宝实宠审宪宫宽宾寝对寻导寿将尔尘尝尧尴尸尽层屉届属屡屦屿岁岂岖岗岘岙岚岛岩岭岳岽岿峃峄峡峣峤峥峦崂崃峔崭嵘嵚嵛嵝嵴巅巩巯币帅师帏帐帘帜带帧帮帱帻帼幂幞干并广庄庆庐庑库应庙庞废庼廪开异弃弑巩张弥弪弯弹强归当录彦彻径徕御忆忏忧忾怀态怂怃怄怅怆怜总怼怿恋恳恶恸恹恺恻恼恽悦悫悬悭悯惊惧惨惩惫惬惭惮惯惰想惶惹惺愦慑慕慝慢慧慨虑慰慵庆慷憋憎憔憕憧憨憩憬憷憾懂懈懊懋懑懒懔戏戗战戬户扎扑扦执扩扪扫扬扰抚抛抟抠抡抢护报担拟拢拣拥拦拧拨择挂挚挛挜挝挞挟挠挡挦挣挤挥挼捞损捡换捣据捻掳掴掷掸掺掼揸揽揿搀搁搂搅携摄摅摆摇摈摊撄撑撵撷撸撺擞攒敌敛数斋斓斗斩断无旧时旷旸昙昼昽显晋晒晓晔晕晖暂暧札术朴机杀杂权条来杨杩杰极构枞枢枣枥枧枨枪枫枭柜柠柽栀栅标栈栉栊栋栌栎栏树栖样栾桊桌桎桐桑桓桔桕桠桡桢档桤桥桦桧桨桩梦梼梾检棂椁椟椠椤椭楼榄榇榈榉槛槟槠横樯樱橥橱橹橼檐檩欢欤欧歼殁殇残殒殓殚殡殴毁毂毕毙毡毵氇气氢氩氲汇汉污汤汹沓沟没沣沤沥沦沧沩沪泞泪泶泷泸泺泻泼泽泾洁洒洼浃浅浆浇浈浊测浍济浏浐浑浒浓浔涛涝涞涟涠涡涣涤润涧涨涩渊渌渍渎渐渑渔渖渗温游湾湿溃溅溆溉溏源溜溟溢溥溦溪溯溱溲溴灭滇滋涤滑滓滔滕滗滚滞滟滠满滢滤滥滦滨滩滪漓潇潋潍潜潴澜濑濒灏灭灯灵灶灸灼灾灿炀炉炖炜炝点炼炽烁烂烃烛烟烦烧烨烩烫烬热焕焖焘煅煳熘爱爷牍牦牵牺犊犟状犷犸犹狈狍狝狞独狭狮狯狰狱狲猃猎猕猡猪猫猬献獭玑玙玚玛玮环现玱玺珉珏珐珑珰珲琎琏琐琼瑶瑷璇璎瓒瓮电画畅畲畴疖疗疟疠疡疬疮疯疱疴痈痉痒痖痨痪痫痴瘅瘆瘗瘘瘪瘫瘾瘿癞癣癫皑皱皲盏盐监盖盗盘眍眦眬着睁睐睑瞒瞩矫矶矾矿砀码砖砗砚砜砺砻砾础硁硅硕硖硗硙硚确硷碍碛碜碱碹礼祎祢祯祷祸禀禄禅离秃秆种积称秽秾稆税稣稳穑穷窃窍窑窜窝窥窦窶竖竞笃笋笔笕笺笼笾筑筚筛筜筝筹签简箓箦箧箨箩箪箫篑篓篮篱簖籁籴类籼粜粝粤粪粮糁糇紧絷纟纠纡红纣纤纥约级纨纩纪纫纬纭纮纯纰纱纲纳纴纵纶纷纸纹纺纻纼纽纾线绀绁绂练组绅细织终绉绊绂绌绍绎经绐绑绒结绔绕绖绗绘给绚绛络绝绞统绠绡绢绣绤绥绦继绨绩绪绫绬续绮绯绰绱绲绳维绵绶绷绸绹绺绻综绽绾绿缀缁缂缃缄缅缆缇缈缉缊缋缌缍缎缏缐缑缒缓缔缕编缗缘缙缚缛缜缝缞缟缠缡缢缣缤缥缦缧缨缩缪缫缬缭缮缯缰缱缲缳缴缵罂网罗罚罢罴羁羟羡翘翙翚耢耧耸耻聂聋职聍联聩聪肃肠肤肮肾肿胀胁胄胆胜胧胨胪胫胶脉脍脏脐脑脓脔脚脱脶脸腊腌腘腭腻腼腽腾膑臌舆舍舐铺舜舱舷舵舶舨艘朦艰艳艺节芈芗芜芦苁苇苈苋苌苍苎苏苘苹茎茏茑茔茕茧荆荐荙荚荛荜荞荟荠荡荣荤荥荦荧荨荩荪荫荬荭荮药莅莜莱莲莳莴莶获莸莹莺莼萚萝萤营萦萧萨葱蒇蒉蒋蒌蓝蓟蓠蓣蓥蓦蔷蔹蔺蔼蕲蕴薮藁藉虏虑虫虬虮虽虾虿蚀蚁蚂蚕蚝蚬蛊蛎蛏蛮蛰蛱蛲蛳蛴蜕蜗蜡蝇蝈蝉蝎蝼蝾螀螨蟏衅衔补衬衮袄袅袆袜袭袯装裆裈裢裣裤裥褛褴襁襕见观觃规觅视觇览觉觊觋觌觍觎觏觐觑觞触觯誉誊计订讣认讥讦讧讨让讪讫训议讯记讱讲讳讴讵讶讷许讹论讻讼讽设访诀证诂诃评诅识诇诈诉诊诋诌词诎诏诐译诒诓诔试诖诗诘诙诚诛诜话诞诟诠诡询诣诤该详诧诨诩诪诫诬语诮误诰诱诲诳说诵诶请诸诹诺读诼诽课诿谀谁谂调谄谅谆谇谈谊谋谌谍谎谏谐谑谒谓谔谕谖谗谘谙谚谛谜谝谞谟谠谡谢谣谤谥谦谧谨谩谪谫谬谭谮谯谰谱谲谳谴谵谶谷豮贝贞负贠贡财责贤败账货质贩贪贫贬购贮贯贰贱贲贳贴贵贶贷贸费贺贻贼贽贾贿赀赁赂赃资赅赆赇赈赉赊赋赌赍赎赏赐赑赒赓赔赕赖赗赘赙赚赛赜赝赞赟赠赡赢赣赤赦赧赫走赳赴赵赶起趁趄超越趋趱趸跃跄跖跞践跶跷跸跹跻踊踌踪踬踯蹑蹒蹰蹿躏躜躯车轧轨轩轪轫转轭轮软轰轱轲轳轴轵轶轷轸轹轺轻轼载轾轿辀辁辂较辄辅辆辇辈辉辊辋辌辍辎辏辐辑辒输辔辕辖辗辘辙辚辞辟辩辫边辽达迁过迈运还这进远违连迟迩迳迹适选逊递逦逻遗遥邓邝邬邮邹邺邻郁郄郏郐郑郓郦郧郸酝酦酱酽酾酿释里鉅鉴銮錾钆钇针钉钊钋钌钍钎钏钐钑钒钓钔钕钖钗钘钙钚钛钜钝钞钟钠钡钢钣钤钥钦钧钨钩钪钫钬钭钮钯钰钱钲钳钴钵钶钷钸钹钺钻钼钽钾钿铀铁铂铃铄铅铆铈铉铊铋铍铎铏铐铑铒铕铗铘铙铚铛铜铝铞铟铠铡铢铣铤铥铦铧铨铪铫铬铭铮铯铰铱铲铳铴铵银铷铸铹铺铻铼铽链铿销锁锂锃锄锅锆锇锈锉锊锋锌锍锎锏锐锑锒锓锔锕锖锗错锚锜锠锡锢锣锤锥锦锨锩锫锬锭键锯锰锱锲锳锴锵锶锷锸锹锺锻锼锽锾锿镀镁镂镃镆镇镈镉镊镌镍镎镏镐镑镒镕镖镗镙镚镛镜镝镞镟镡镣镤镥镦镧镨镩镪镫镬镭镮镯镰镱镲镳镴镶长门闩闪闫闬闭问闯闰闱闲闳间闵闶闷闸闹闺闻闼闽闾闿阀阁阂阃阄阅阆阇阈阉阊阋阌阍阎阏阐阑阒阓阔阕阖阗阘阙阚阛队阳阴阵阶际陆陇陈陉陕陧陨险随隐隶隽难雏雠雳雾霁霉霭靓静靥鞑鞒鞯鞴韦韧韂韩韪韫韬韵页顶顷顸项顺须顼顽顾顿颀颁颂颃预颅领颇颈颉颊颋颌颍颎颏颐频颒颓颔颕颖颗题颙颚颛颜额颞颟颠颡颢颣颤颥颦颧风飏飐飑飒飓飔飕飖飗飘飙飚飞飨餍饤饥饦饧饨饩饪饫饬饭饮饯饰饱饲饳饴饵饶饷饸饹饺饻饼饽饾饿馀馁馂馃馄馅馆馇馈馉馊馋馌馍馎馏馐馑馒馓馔馕马驭驮驯驰驱驲驳驴驵驶驷驸驹驺驻驼驽驾驿骀骁骂骃骄骅骆骇骈骉骊骋验骍骎骏骐骑骒骓骔骕骖骗骘骙骚骛骜骝骞骟骠骡骢骣骤骥骦骧髅髋髌鬓魇魉鱼鱽鱾鱿鲀鲁鲂鲄鲅鲆鲇鲈鲉鲊鲋鲌鲍鲎鲏鲐鲑鲒鲓鲔鲕鲖鲗鲘鲙鲚鲛鲜鲝鲞鲟鲠鲡鲢鲣鲤鲥鲦鲧鲨鲩鲪鲫鲬鲭鲮鲯鲰鲱鲲鲳鲴鲵鲶鲷鲸鲹鲺鲻鲼鲽鲾鲿鳀鳁鳂鳃鳄鳅鳆鳇鳈鳉鳊鳋鳌鳍鳎鳏鳐鳑鳒鳓鳔鳕鳖鳗鳘鳙鳛鳜鳝鳞鳟鳠鳡鳢鳣鸟鸠鸡鸢鸣鸤鸥鸦鸧鸨鸩鸪鸫鸬鸭鸮鸯鸰鸱鸲鸳鸴鸵鸶鸷鸸鸹鸺鸻鸼鸽鸾鸿鹀鹁鹂鹃鹄鹅鹆鹇鹈鹉鹊鹋鹌鹍鹎鹏鹐鹑鹒鹓鹔鹕鹗鹘鹚鹛鹜鹝鹞鹟鹠鹡鹢鹣鹤鹥鹦鹧鹨鹩鹪鹫鹬鹭鹯鹰鹱鹲鹳鹴卤咸鹾碱盐麦麸黄黉黩黪黾鼋鼍鼹齐齑齿龀龃龄龅龆龇龈龉龊龋龌龙龚龛龟";

    private const string TraditionalChars =
        "萬與專業叢東絲丟兩嚴喪個豐臨爲麗舉麼義烏樂喬習鄉書買亂爭於虧雲亙亞產畝親褻億僅從侖倉儀們價衆優夥會傴傘偉傳傷倫僞佇體餘傭僉俠侶僥偵側僑儈儕儂俁儔儼倆儷儉債傾傺僂僨償儻儐儲儺兒兌兗黨蘭關興茲養獸囅內岡冊再冒冕冗寫軍農冢衝決況凍淨悽涼凌減湊凜幾鳳鳧憑凱擊凼鑿芻劃劉則剛創刪別剗剄劊劌剴劑剮劍剝劇勸辦務勱動勵勁勞勢勳勐勩勻匭匱區醫華協單賣盧滷臥衛卻巹廠廳歷厲壓厭厙廁廂厴廈廚廄廝縣參靉靆雙發變敘疊葉號嘆嘰籲後嚇呂嗎吣噸聽啓吳嘸囈嘔嚦唄員咼嗆嗚詠咔嚨嚀噝吒咴鹹哌響啞噠嘵嗶噦譁噲嚌噥喲嘜嗊嘮啢嗩唣喚唿嘖嗇囀齧囉嘽嘯噴嘍嚳囁呵噯噓嚶囑嚕噼囂嚯團園困囪圍圇國圖圓聖壙場坂壞塊堅壇壢壩塢墳墜壟壠壚壘墾垧堊墊埡墶壋塏堖塒壎堝埝埯塹墮壪牆壯聲殼壺壼處備復夠頭誇夾奪奩奐奮獎奧妝婦媽嫵嫗嬀姍姜婁婭嬈嬌孌娛媧嫺嫿嬰嬋嬸媼嬡嬪嬙嬤孫學孿寧寶實寵審憲宮寬賓寢對尋導壽將爾塵嘗堯尷屍盡層屜屆屬屢屨嶼歲豈嶇崗峴岙嵐島巖嶺嶽崬巋嶨嶧峽嶢嶠崢巒嶗崍峔嶄嶸嶔嵛嶁嵴巔鞏巰幣帥師幃帳簾幟帶幀幫幬幘幗冪幞幹並廣莊慶廬廡庫應廟龐廢廎廩開異棄弒鞏張彌弳彎彈強歸當錄彥徹徑徠御憶懺憂愾懷態慫憮慪悵愴憐總懟懌戀懇惡慟懨愷惻惱惲悅愨懸慳憫驚懼慘懲憊愜慚憚慣惰想惶惹惺憒懾慕慝慢慧慨慮慰慵慶慷憋憎憔憕憧憨憩憬憷憾懂懈懊懋懣懶懍戲戧戰戩戶扎撲扦執擴捫掃揚擾撫拋摶摳掄搶護報擔擬攏揀擁攔擰撥擇掛摯攣掗撾撻挾撓擋撏掙擠揮挼撈損撿換搗據捻擄摑擲撣摻摜揸攬撳攙擱摟攪攜攝攄擺搖擯攤攖撐攆擷擼攛擻攢敵斂數齋斕鬥斬斷無舊時曠暘曇晝曨顯晉曬曉曄暈暉暫曖札術樸機殺雜權條來楊榪傑極構樅樞棗櫪梘棖槍楓梟櫃檸檉梔柵標棧櫛櫳棟櫨櫟欄樹棲樣欒桊桌桎桐桑桓桔桕椏橈楨檔榿橋樺檜槳樁夢檮棶檢欞槨櫝槧欏橢樓欖櫬櫚櫸檻檳櫧橫檣櫻櫫櫥櫓櫞檐檁歡歟歐殲歿殤殘殞殮殫殯毆毀轂畢斃氈毿氌氣氫氬氳匯漢污湯洶沓溝沒灃漚瀝淪滄潙滬濘淚澩瀧瀘濼瀉潑澤涇潔灑窪浹淺漿澆湞濁測澮濟瀏滻渾滸濃潯濤澇淶漣潿渦渙滌潤澗漲澀淵淥漬瀆漸澠漁瀋滲溫遊灣溼潰濺漵溉溏源溜溟溢溥溦溪溯溱溲溴滅滇滋滌滑滓滔滕潷滾滯灩灄滿瀅濾濫灤濱灘澦漓瀟瀲濰潛瀦瀾瀨瀕灝滅燈靈竈灸灼災燦煬爐燉煒熗點煉熾爍爛烴燭煙煩燒燁燴燙燼熱煥燜燾煅煳熘愛爺牘犛牽犧犢犟狀獷獁猶狽狍獮獰獨狹獅獪猙獄猻獫獵獼玀豬貓蝟獻獺璣璵瑒瑪瑋環現瑲璽珉珏琺瓏璫琿璡璉瑣瓊瑤璦璇瓔瓚甕電畫暢畲疇癤療瘧癘瘍癧瘡瘋皰痾癰痙癢瘂癆瘓癇癡癉瘮瘞瘻癟癱癮癭癩癬癲皚皺皸盞鹽監蓋盜盤瞘眥矓着睜睞瞼瞞矚矯磯礬礦碭碼磚硨硯碸礪礱礫礎硜硅碩硤磽磑礄確礆礙磧磣鹼碹禮禕禰禎禱禍稟祿禪離禿稈種積稱穢穠穭稅穌穩穡窮竊竅窯竄窩窺竇窶豎競篤筍筆筧箋籠籩築篳篩簹箏籌籤簡籙簀篋籜籮簞簫簣簍籃籬籪籟糴類秈糶糲粵糞糧糝餱緊縶糹糾紆紅紂纖紇約級紈纊紀紉緯紜紘純紕紗綱納紝縱綸紛紙紋紡紵紖紐紓線紺紲紱練組紳細織終縐絆紱絀紹繹經紿綁絨結絝繞絰絎繪給絢絳絡絕絞統綆綃絹繡綌綏絛繼綈績緒綾緓續綺緋綽鞝緄繩維綿綬繃綢綯綹綣綜綻綰綠綴緇緙緗緘緬纜緹緲緝縕繢緦綞緞緶線緱縋緩締縷編緡緣縉縛縟縝縫縗縞纏縭縊縑繽縹縵縲纓縮繆繅纈繚繕繒繮繾繰繯繳纘罌網羅罰罷羆羈羥羨翹翽翬耮耬聳恥聶聾職聹聯聵聰肅腸膚骯腎腫脹脅胄膽勝朧腖臚脛膠脈膾髒臍腦膿臠腳脫腡臉臘醃膕齶膩靦膃騰臏臌輿舍舐鋪舜艙舷舵舶舨艘朦艱豔藝節羋薌蕪蘆蓯葦藶莧萇蒼苧蘇苘蘋莖蘢蔦塋煢繭荊薦薘莢蕘蓽蕎薈薺蕩榮葷滎犖熒蕁藎蓀蔭蕒葒葤藥蒞莜萊蓮蒔萵薟獲蕕瑩鶯蓴蘀蘿螢營縈蕭薩蔥蕆蕢蔣蔞藍薊蘺蕷鎣驀薔蘞藺藹蘄蘊藪藁藉虜慮蟲虯蟣雖蝦蠆蝕蟻螞蠶蠔蜆蠱蠣蟶蠻蟄蛺蟯螄蠐蛻蝸蠟蠅蟈蟬蠍螻蠑螿蟎蠨釁銜補襯袞襖嫋褘襪襲襏裝襠褌褳襝褲襉褸襤襁襴見觀覎規覓視覘覽覺覬覡覿覥覦覯覲覷觴觸觶譽謄計訂訃認譏訐訌討讓訕訖訓議訊記訒講諱謳詎訝訥許訛論訩訟諷設訪訣證詁訶評詛識詗詐訴診詆謅詞詘詔詖譯詒誆誄試詿詩詰詼誠誅詵話誕詬詮詭詢詣諍該詳詫諢詡譸誡誣語誚誤誥誘誨誑說誦誒請諸諏諾讀諑誹課諉諛誰諗調諂諒諄誶談誼謀諶諜謊諫諧謔謁謂諤諭諼讒諮諳諺諦謎諞諝謨讜謖謝謠謗諡謙謐謹謾謫譾謬譚譖譙讕譜譎讞譴譫讖谷豶貝貞負貟貢財責賢敗賬貨質販貪貧貶購貯貫貳賤賁貰貼貴貺貸貿費賀貽賊贄賈賄貲賃賂贓資賅贐賕賑賚賒賦賭齎贖賞賜贔賙賡賠賧賴賵贅賻賺賽賾贗贊贇贈贍贏贛赤赦赧赫走赳赴趙趕起趁趄超越趨趲躉躍蹌蹠躒踐躂蹺蹕躚躋踊躊蹤躓躑躡蹣躕躥躪躦軀車軋軌軒軑軔轉軛輪軟轟軲軻轤軸軹軼軤軫轢軺輕軾載輊轎輈輇輅較輒輔輛輦輩輝輥輞輬輟輜輳輻輯轀輸轡轅轄輾轆轍轔辭闢辯辮邊遼達遷過邁運還這進遠違連遲邇逕跡適選遜遞邐邏遺遙鄧鄺鄔郵鄒鄴鄰鬱郄郟鄶鄭鄆酈鄖鄲醞醱醬釅釃釀釋裏鉅鑑鑾鏨釓釔針釘釗釙釕釷釺釧釤鈒釩釣鍆釹鍚釵鈃鈣鈈鈦鉅鈍鈔鍾鈉鋇鋼鈑鈐鑰欽鈞鎢鉤鈧鈁鈥鈄鈕鈀鈺錢鉦鉗鈷鉢鈳鉕鈽鈸鉞鑽鉬鉭鉀鈿鈾鐵鉑鈴鑠鉛鉚鈰鉉鉈鉍鈹鐸鉶銬銠鉺銪鋏鋣鐃銍鐺銅鋁銱銦鎧鍘銖銑鋌銩銛鏵銓鉿銚鉻銘錚銫鉸銥鏟銃鐋銨銀銣鑄鐒鋪鋙錸鋱鏈鏗銷鎖鋰鋥鋤鍋鋯鋨鏽銼鋝鋒鋅鋶鐦鐧銳銻鋃鋟鋦錒錆鍺錯錨錡錩錫錮鑼錘錐錦鍁錈錇錟錠鍵鋸錳錙鍥鍈鍇鏘鍶鍔鍤鍬鍾鍛鎪鍠鍰鎄鍍鎂鏤鎡鏌鎮鎛鎘鑷鐫鎳鎿鎦鎬鎊鎰鎔鏢鏜鏍鏰鏞鏡鏑鏃鏇鐔鐐鏷鑥鐓鑭鐠鑹鏹鐙鑊鐳鐶鐲鐮鐿鑔鑣鑞鑲長門閂閃閆閈閉問闖閏闈閒閎間閔閌悶閘鬧閨聞闥閩閭闓閥閣閡閫鬮閱閬闍閾閹閶鬩閿閽閻閼闡闌闃闠闊闋闔闐闒闕闞闤隊陽陰陣階際陸隴陳陘陝隉隕險隨隱隸雋難雛讎靂霧霽黴靄靚靜靨韃鞽韉鞴韋韌韂韓韙韞韜韻頁頂頃頇項順須頊頑顧頓頎頒頌頏預顱領頗頸頡頰頲頜潁熲頦頤頻頮頹頷頴穎顆題顒顎顓顏額顳顢顛顙顥纇顫顬顰顴風颺颭颮颯颶颸颼颻飀飄飆飈飛饗饜飣飢飥餳飩餼飪飫飭飯飲餞飾飽飼飿飴餌饒餉餄餎餃餏餅餑餖餓餘餒餕餜餛餡館餷饋餶餿饞饁饃餺餾饈饉饅饊饌饢馬馭馱馴馳驅馹駁驢駔駛駟駙駒騶駐駝駑駕驛駘驍罵駰驕驊駱駭駢驫驪騁驗騂駸駿騏騎騍騅騌驌驂騙騭騤騷騖驁騮騫騸驃騾驄驏驟驥驦驤髏髖髕鬢魘魎魚魛魢魷魨魯魴魺鮁鮃鮎鱸鮋鮓鮒鮊鮑鱟鮍鮐鮭鮚鮳鮪鮞鮦鰂鮜鱠鱭鮫鮮鮺鯗鱘鯁鱺鰱鰹鯉鰣鰷鯀鯊鯇鮶鯽鯒鯖鯪鯕鯫鯡鯤鯧鯝鯢鯰鯛鯨鰺鯴鯔鱝鰈鰏鱨鯷鰮鰃鰓鱷鰍鰒鰉鰁鱂鯿鰠鰲鰭鰨鰥鰩鰟鰜鰳鰾鱈鱉鰻鰵鱅鰼鱖鱔鱗鱒鱯鱤鱧鱣鳥鳩雞鳶鳴鳲鷗鴉鶬鴇鴆鴣鶇鸕鴨鴞鴦鴒鴟鴝鴛鷽鴕鷥鷙鴯鴰鵂鴴鵃鴿鸞鴻鵐鵓鸝鵑鵠鵝鵒鷳鵜鵡鵲鶓鵪鵾鵯鵬鵮鶉鶊鵷鷫鶘鶚鶻鷀鶥鶩鷊鷂鶲鶹鶺鷁鶼鶴鷖鸚鷓鷚鷯鷦鷲鷸鷺鸇鷹鸌鸏鸛鸘滷鹹鹺鹼鹽麥麩黃黌黷黲黽黿鼉鼴齊齏齒齔齟齡齙齠齜齦齬齪齲齷龍龔龕龜";

    internal static readonly Dictionary<char, char> SimpToTrad = BuildCharMap();

    private static Dictionary<char, char> BuildCharMap()
    {
        int len = Math.Min(SimplifiedChars.Length, TraditionalChars.Length);
        var map = new Dictionary<char, char>(len);
        for (int i = 0; i < len; i++)
        {
            char s = SimplifiedChars[i], t = TraditionalChars[i];
            if (s != t && !map.ContainsKey(s))
                map[s] = t;
        }
        return map;
    }
    }

    public static string ToTraditionalChinese(string text)
    {
        if (string.IsNullOrEmpty(text)) return text;
        string s = text;
        foreach (var (cn, tw) in Tables.ZhTwTerms)
        {
            if (s.Contains(cn, StringComparison.Ordinal))
                s = s.Replace(cn, tw, StringComparison.Ordinal);
        }
        var sb = new StringBuilder(s.Length);
        for (int i = 0; i < s.Length; i++)
        {
            char c = s[i];
            sb.Append(Tables.SimpToTrad.TryGetValue(c, out char tc) ? tc : c);
        }
        return sb.ToString();
    }
}
