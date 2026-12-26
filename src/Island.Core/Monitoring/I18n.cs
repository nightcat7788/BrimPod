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

    private static bool TryTranslateDynamic(string s, AppLanguage lang, out string? result)
    {
        result = null;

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
        var mNewVer = Regex.Match(s, @"^发现新版本 v([^\s（(]+)[（(]当前 v([^）)]+)[）)]$");
        if (mNewVer.Success)
        {
            string lat = mNewVer.Groups[1].Value, cur = mNewVer.Groups[2].Value;
            result = ForLang(lang, $"Update available: v{lat} (current v{cur})", $"新バージョン v{lat} があります（現在 v{cur}）", $"發現新版本 v{lat}（目前 v{cur}）");
            return true;
        }
        var mUpToDate = Regex.Match(s, @"^当前已是最新版本[（(]v([^）)]+)[）)]$");
        if (mUpToDate.Success)
        {
            string cur = mUpToDate.Groups[1].Value;
            result = ForLang(lang, $"Up to date (v{cur})", $"最新バージョンです（v{cur}）", $"目前已是最新版本（v{cur}）");
            return true;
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
        var mRw = Regex.Match(s, @"^读\s+(.+?)\s+写\s+(.+)$");
        if (mRw.Success)
        {
            string r = mRw.Groups[1].Value, w = mRw.Groups[2].Value;
            result = ForLang(lang, $"R {r}  W {w}", $"読 {r}  書 {w}", $"讀 {r}  寫 {w}");
            return true;
        }
        var mProc = Regex.Match(s, @"^(\d+)\s*进程\s*·\s*(\d+)\s*线程$");
        if (mProc.Success)
        {
            string p = mProc.Groups[1].Value, t = mProc.Groups[2].Value;
            result = ForLang(lang, $"{p} procs · {t} threads", $"{p} プロセス · {t} スレッド", $"{p} 行程 · {t} 執行緒");
            return true;
        }
        var mConns = Regex.Match(s, @"^(\d+)\s*连接$");
        if (mConns.Success)
        {
            string n = mConns.Groups[1].Value;
            string en = n == "1" ? "1 conn" : $"{n} conns";
            result = ForLang(lang, en, $"{n} 接続", $"{n} 連線");
            return true;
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
        if (Regex.IsMatch(s, @"^(\d+天\s*)?(\d+时\s*)?\d+分$"))
        {
            result = FormatUptimeLocalized(s, lang);
            return true;
        }

        // 3. 设备页汇总与状态
        var mDev = Regex.Match(s, @"^已连接\s*(\d+)\s*台设备(?:\s*·\s*最低电量\s*(\d+)%)?(?:\s*·\s*(\d+)\s*台充电中)?$");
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

        // 4. AI 额度汇总与百分比
        if (s.EndsWith("%余", StringComparison.Ordinal))
        {
            string num = s[..^1];
            result = ForLang(lang, $"{num} left", $"残{num}", $"{num}餘");
            return true;
        }
        var mAiSum = Regex.Match(s, @"^今日\s+(.+?)\s*·\s*7日\s+(.+)$");
        if (mAiSum.Success)
        {
            string d1 = mAiSum.Groups[1].Value, d7 = mAiSum.Groups[2].Value;
            result = ForLang(lang, $"Today {d1} · 7d {d7}", $"今日 {d1} · 7日 {d7}", $"今日 {d1} · 7日 {d7}");
            return true;
        }
        if (s.StartsWith("更新于：", StringComparison.Ordinal) || s.StartsWith("更新于 ", StringComparison.Ordinal))
        {
            string ts = s[4..].TrimStart();
            result = ForLang(lang, $"Updated {ts}", $"更新 {ts}", $"更新於 {ts}");
            return true;
        }

        // 5. 剪贴板相对时间与行数徽章
        var mLines = Regex.Match(s, @"^(\d+)\s*行$");
        if (mLines.Success)
        {
            string n = mLines.Groups[1].Value;
            result = ForLang(lang, $"{n} lines", $"{n} 行", $"{n} 行");
            return true;
        }
        var mRel = Regex.Match(s, @"^(\d+)\s*(秒|分钟|小时|天)前$");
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

        // 6. 内存清理反馈 / 秒数选项
        if (s.StartsWith("已释放 ", StringComparison.Ordinal))
        {
            string mb = s["已释放 ".Length..];
            result = ForLang(lang, $"Freed {mb}", $"{mb} 解放済み", $"已釋放 {mb}");
            return true;
        }
        var mSec = Regex.Match(s, @"^(\d+)\s*秒(?:（默认）)?$");
        if (mSec.Success)
        {
            string n = mSec.Groups[1].Value;
            bool isDef = s.Contains("默认", StringComparison.Ordinal);
            result = isDef
                ? ForLang(lang, $"{n}s (Default)", $"{n}秒（既定）", $"{n} 秒（預設）")
                : ForLang(lang, $"{n}s", $"{n}秒", $"{n} 秒");
            return true;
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
        var mRevert = Regex.Match(s, @"^(\d+)\s*秒后自动恢复\s*·\s*点「保持关闭」确认仅用外接屏$");
        if (mRevert.Success)
        {
            string n = mRevert.Groups[1].Value;
            result = ForLang(lang, $"Restoring in {n}s · Click 'Keep Off' to confirm external-only", $"{n}秒後に自動復帰 · 「オフを維持」で外部ディスプレイのみ使用", $"{n} 秒後自動恢復 · 點「保持關閉」確認僅用外接螢幕");
            return true;
        }
        var mPreset = Regex.Match(s, @"^恢复预设\s*\((\d+)%\)$");
        if (mPreset.Success)
        {
            string pct = mPreset.Groups[1].Value;
            result = ForLang(lang, $"Restore Preset ({pct}%)", $"プリセット適用 ({pct}%)", $"恢復預設 ({pct}%)");
            return true;
        }
        if (s.StartsWith("独立浏览器登录 ", StringComparison.Ordinal))
        {
            string dom = s["独立浏览器登录 ".Length..];
            result = ForLang(lang, $"Isolated Browser Login ({dom})", $"独立ブラウザでログイン ({dom})", $"獨立瀏覽器登入 {dom}");
            return true;
        }

        return false;
    }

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
        ["已暂停"] = ("PAUSED", "一時停止", "已暫停"),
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
        ["已暂停"] = ("Paused", "一時停止", "已暫停"),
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
        ["已复制"] = ("Copied!", "コピー完了", "已複製"),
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
        ["⌘ + ⌥ + M：展开 / 收起灵动岛\n⌘ + ⌥ + D：循环切换收起胶囊样式\n⌘ + ⌥ + S：循环切换展开页签\n胶囊上双指滚动：切换视图；拖拽文件到灵动岛：暂存至剪贴板页底部中转栏\n右键拖动 / Alt + 左键：移动整条胶囊，松手吸附最近边；Esc 取消（悬停展开模式下按住 Option 再移到胶囊上，不会自动展开）"] = ("⌘ + ⌥ + M: Expand / Collapse BrimPod\n⌘ + ⌥ + D: Cycle capsule views\n⌘ + ⌥ + S: Cycle expanded tabs\nTwo-finger scroll on capsule: switch view · Drag files onto capsule: stage in File Tray\nRight-drag / Alt + click: move the whole capsule, snaps to the nearest edge on release · Esc cancels (in hover-to-expand mode, hold Option while moving onto the capsule to keep it collapsed)", "⌘ + ⌥ + M：展開 / 折りたたみ\n⌘ + ⌥ + D：カプセル表示を切替\n⌘ + ⌥ + S：展開タブを切替\nカプセル上で2本指スクロール：表示切替 · ファイルドロップ：トレイに一時保管\n右ドラッグ / Alt + クリック：カプセル全体を移動、離すと最も近い端に吸着 · Esc でキャンセル（ホバー展開モードでは Option を押しながら重ねると自動展開されません）", "⌘ + ⌥ + M：展開 / 收起膠囊\n⌘ + ⌥ + D：循環切換收起膠囊樣式\n⌘ + ⌥ + S：循環切換展開分頁\n膠囊上雙指捲動：切換視圖；拖曳檔案至膠囊：暫存至剪貼簿頁底部中轉欄\n右鍵拖曳 / Alt + 左鍵：移動整條膠囊，放開後吸附最近的邊；Esc 取消（懸停展開模式下按住 Option 再移到膠囊上，不會自動展開）"),
        ["Ctrl + Alt + Space：展开 / 收起灵动岛\nCtrl + Alt + D：循环切换收起胶囊样式（信息胶囊 / 时间胶囊 / 媒体 / 仪表盘）\nCtrl + Alt + S：循环切换展开面板页签\n收起胶囊上滚动滚轮 / 单击鼠标中键：快速切换胶囊视图\n右键拖动 / Alt + 左键：移动整条胶囊，松手吸附最近边；Esc 取消（悬停展开模式下按住 Alt 再移到胶囊上，不会自动展开）\n连续左键三击胶囊：一键进入半透明鼠标穿透专注模式"] = ("Ctrl + Alt + Space: Expand / Collapse BrimPod\nCtrl + Alt + D: Cycle capsule views (Info / Clock / Media / Dashboard)\nCtrl + Alt + S: Cycle expanded panel tabs\nScroll wheel / middle-click on the capsule: quickly switch capsule view\nRight-drag / Alt + click: move the whole capsule, snaps to the nearest edge on release · Esc cancels (in hover-to-expand mode, hold Alt while moving onto the capsule to keep it collapsed)\nTriple-click the capsule with the left button: enter the translucent click-through focus mode", "Ctrl + Alt + Space：展開 / 折りたたみ\nCtrl + Alt + D：カプセル表示を切替（情報 / 時計 / メディア / ダッシュボード）\nCtrl + Alt + S：展開パネルのタブを切替\nカプセル上でホイール / 中クリック：カプセル表示を素早く切替\n右ドラッグ / Alt + クリック：カプセル全体を移動、離すと最も近い端に吸着 · Esc でキャンセル（ホバー展開モードでは Alt を押しながら重ねると自動展開されません）\nカプセルを左クリック3回：半透明のクリック透過フォーカスモードに切り替え", "Ctrl + Alt + Space：展開 / 收起膠囊\nCtrl + Alt + D：循環切換收起膠囊樣式（資訊膠囊 / 時間膠囊 / 媒體 / 儀表板）\nCtrl + Alt + S：循環切換展開面板分頁\n收起膠囊上捲動滾輪 / 單擊滑鼠中鍵：快速切換膠囊視圖\n右鍵拖曳 / Alt + 左鍵：移動整條膠囊，放開後吸附最近的邊；Esc 取消（懸停展開模式下按住 Alt 再移到膠囊上，不會自動展開）\n連續左鍵三擊膠囊：一鍵進入半透明滑鼠穿透專注模式"),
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
