using System.IO;
using System.Text.Json.Nodes;
using Island.App.Services;

namespace Island.Tests;

/// <summary>
/// 设置持久化用例：全部落在 %TEMP% 下的临时目录（Settings.DirectoryOverride），
/// 绝不读写真实用户配置 %LOCALAPPDATA%\MyIsland\settings.json。
/// </summary>
internal static class SettingsTests
{
    /// <summary>临时根目录（本轮用例共用）。</summary>
    private static string _root = "";

    public static void Run(Action<string, bool> check)
    {
        _root = Path.Combine(Path.GetTempPath(), "Island-Tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
        string? saved = Settings.DirectoryOverride;
        try
        {
            Defaults(check);
            RoundTrip(check);
            FreePositionRoundTripAndClamp(check);
            EnhancementsFieldsRoundTripAndClamp(check);
            UnreadableIsolated(check);
            IoFailureNeverOverwrites(check);
            UnknownFieldsKept(check);
            MissingFieldsFallBack(check);
            DebouncedSave(check);
            ImmediateSave(check);
            AtomicWrite(check);
            ConcurrentSave(check);
        }
        finally
        {
            Settings.DirectoryOverride = saved;
            try { Directory.Delete(_root, true); } catch { /* 临时目录残留不影响运行 */ }
        }
    }

    /// <summary>切到一个新的临时子目录（每个场景互不干扰）。</summary>
    private static string NewDir()
    {
        string dir = Path.Combine(_root, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        Settings.DirectoryOverride = dir;
        return dir;
    }

    private static JsonObject ReadJson() =>
        (JsonObject)JsonNode.Parse(File.ReadAllText(Settings.FilePath))!;

    private static void Defaults(Action<string, bool> check)
    {
        var s = new Settings();
        check("默认设置的主题/边缘/视图是出厂值",
            s.Theme == "Dark" && s.Edge == "top" && s.CompactView == "combo"
            && s.ExpandMode == "hover" && s.PetStyle == "classic" && s.GlassReflection == "soft");
        // combo 默认组合：时间 + 读数表盘 + CPU/GPU 温度 + 硬盘占用 + 网速
        // （环组已经画了 C/M/G 占用率，所以 cpu/gpu/mem 三个数字项默认不勾）
        var combo = s.ComboItems.Split(',', StringSplitOptions.RemoveEmptyEntries).ToHashSet();
        check("默认 combo 显示项含时间/表盘/温度/硬盘/网速",
            combo.Contains("clock") && combo.Contains("dials") && combo.Contains("cputemp")
            && combo.Contains("gputemp") && combo.Contains("disk") && combo.Contains("net"));
        check("默认 combo 显示项不与表盘组重复摆 CPU/GPU/内存数字",
            !combo.Contains("cpu") && !combo.Contains("gpu") && !combo.Contains("mem"));
        check("默认设置的开关与阈值是出厂值",
            s.AlwaysOnTop && s.HideFullscreen && s.PetAutoCycle && s.AutoCycleViews && s.IndicatorOnMaximize
            && !s.AlwaysVisible && !s.ClickThrough && s.TempAlertEnabled && s.SoftwareRender
            && s.TempAlertThreshold == 90 && s.BatteryAlertEnabled && s.BatteryAlertThreshold == 20
            && s.BatteryAlertTiered && s.BatteryHistoryEnabled
            && s.MonitorIntervalMs == 1000);
    }

    private static void RoundTrip(Action<string, bool> check)
    {
        NewDir();
        var s = new Settings
        {
            Theme = "Dracula", Edge = "left", PosAlongEdge = 0.25, ExpandMode = "always",
            CompactView = "monitor", PetStyle = "cat", AlwaysOnTop = false, HideFullscreen = false,
            ClickThrough = true, MonitorIntervalMs = 500, TempAlertThreshold = 95,
            BatteryAlertTiered = false, BatteryHistoryEnabled = false,
            City = "杭州", PreferredNetwork = "nic-42", DashItems = "cores,mem", ComboItems = "rings",
            CompactViewPinned = true, LastPage = "clips", AutoColorByScreen = "UUID-1:1,UUID-2:0",
            // 装饰开关逐字段读取验证：每个字段都取「与默认值相反」的值，
            // 读不到该字段时会退回默认值 → 断言失败，确保逐字段读取真的生效。
            // Windows 默认 DecorNotch=false、DecorLetters=true，这里取相反值。
            DecorNotch = true, DecorLetters = false,
            // 胶囊样式默认 true（数字主角），这里设 false 验证逐字段读取真的生效
            ComboNumericHero = false,
            // 剪贴板保留默认 session（退出即清），这里设 7d
            ClipboardRetention = "7d",
            // 自动循环默认 true，这里设 false。
            // （小形象款式由上方第 80 行的 PetStyle = "cat" 覆盖验证，别重复写 ——
            //   重复赋值是 CS1912 编译错误，会让整个测试工程跑不起来。）
            AutoCycleViews = false,
            // 默认软件渲染，这里关掉验证逐字段读取真的生效
            SoftwareRender = false,
            GlassReflection = "subtle",
        };
        s.Save();
        check("保存后文件存在且是合法 JSON 对象",
            File.Exists(Settings.FilePath) && ReadJson() is not null);
        var loaded = Settings.Load();
        check("设置保存后可原样读回",
            loaded.Theme == "Dracula" && loaded.Edge == "left" && Math.Abs(loaded.PosAlongEdge - 0.25) < 1e-9
            && loaded.ExpandMode == "always" && loaded.CompactView == "monitor" && loaded.PetStyle == "cat"
            && !loaded.AlwaysOnTop && !loaded.HideFullscreen && loaded.ClickThrough
            && loaded.MonitorIntervalMs == 500 && loaded.TempAlertThreshold == 95
            && !loaded.BatteryAlertTiered && !loaded.BatteryHistoryEnabled
            && loaded.City == "杭州" && loaded.PreferredNetwork == "nic-42"
            && loaded.DashItems == "cores,mem" && loaded.ComboItems == "rings"
            && loaded.CompactViewPinned && loaded.LastPage == "clips"
            && loaded.AutoColorByScreen == "UUID-1:1,UUID-2:0"
            && loaded.DecorNotch && !loaded.DecorLetters
            && !loaded.ComboNumericHero
            && loaded.ClipboardRetention == "7d"
            && !loaded.AutoCycleViews
            && !loaded.SoftwareRender
            && loaded.GlassReflection == "subtle");
        var badGlass = new Settings { GlassReflection = "invalid-mode" };
        badGlass.ClampValues();
        check("非法的液态玻璃折光档位退回出厂默认 soft", badGlass.GlassReflection == "soft");
    }

    private static void FreePositionRoundTripAndClamp(Action<string, bool> check)
    {
        var def = new Settings();
        check("自由拖动设置默认值：FreePos=(0.5,0.08)、未锁定、目标屏为空且 EdgeValues 包含 free",
            Math.Abs(def.FreePosX - 0.5) < 1e-9
            && Math.Abs(def.FreePosY - 0.08) < 1e-9
            && !def.PositionLocked
            && def.TargetScreenBounds == ""
            && Settings.EdgeValues.Contains("free"));

        NewDir();
        var s = new Settings
        {
            Edge = "free",
            FreePosX = 0.72,
            FreePosY = 0.64,
            PositionLocked = true,
            TargetScreenBounds = "-1920,0,1920,1080",
        };
        s.Save();
        var loaded = Settings.Load();
        check("自由拖动与多屏/锁定字段 JSON 持久化往返完全一致",
            loaded.Edge == "free"
            && Math.Abs(loaded.FreePosX - 0.72) < 1e-9
            && Math.Abs(loaded.FreePosY - 0.64) < 1e-9
            && loaded.PositionLocked
            && loaded.TargetScreenBounds == "-1920,0,1920,1080");

        var nanSettings = new Settings
        {
            FreePosX = double.NaN,
            FreePosY = double.PositiveInfinity,
            TargetScreenBounds = null!,
        };
        nanSettings.ClampValues();
        check("自由坐标 NaN/Infinity 安全回退默认 (0.5, 0.08) 且 null 屏幕指纹归空串",
            Math.Abs(nanSettings.FreePosX - 0.5) < 1e-9
            && Math.Abs(nanSettings.FreePosY - 0.08) < 1e-9
            && nanSettings.TargetScreenBounds == "");

        File.WriteAllText(Settings.FilePath, """
        {
          "Edge": "free",
          "FreePosX": -0.5,
          "FreePosY": 2.4,
          "PositionLocked": true,
          "TargetScreenBounds": "0,0,2560,1440"
        }
        """);
        var clamped = Settings.Load();
        check("磁盘读入越界 FreePosX/FreePosY 自动钳制到 [0, 1] 且保留 free 模式",
            clamped.Edge == "free"
            && Math.Abs(clamped.FreePosX - 0.0) < 1e-9
            && Math.Abs(clamped.FreePosY - 1.0) < 1e-9
            && clamped.PositionLocked
            && clamped.TargetScreenBounds == "0,0,2560,1440");
    }

    private static void EnhancementsFieldsRoundTripAndClamp(Action<string, bool> check)
    {
        var def = new Settings();
        check("新增增强设置默认值：IME提示/浏览器避让开启，低电20%，额度70/90%，倒计时25分",
            def.ImeToastEnabled
            && def.PeripheralLowBatteryPercent == 20
            && def.AvoidBrowserTabs
            && def.QuotaWarningPercent == 70
            && def.QuotaCriticalPercent == 90
            && def.LastTimerMinutes == 25);

        NewDir();
        var custom = new Settings
        {
            ImeToastEnabled = false,
            PeripheralLowBatteryPercent = 15,
            AvoidBrowserTabs = false,
            QuotaWarningPercent = 65,
            QuotaCriticalPercent = 85,
            LastTimerMinutes = 45,
        };
        custom.Save();
        var loaded = Settings.Load();
        check("新增 6 项增强配置持久化往返完全一致",
            !loaded.ImeToastEnabled
            && loaded.PeripheralLowBatteryPercent == 15
            && !loaded.AvoidBrowserTabs
            && loaded.QuotaWarningPercent == 65
            && loaded.QuotaCriticalPercent == 85
            && loaded.LastTimerMinutes == 45);

        File.WriteAllText(Settings.FilePath, """
        {
          "PeripheralLowBatteryPercent": 1,
          "QuotaWarningPercent": 10,
          "QuotaCriticalPercent": 20,
          "LastTimerMinutes": 0
        }
        """);
        var lowClamped = Settings.Load();
        check("新增数值字段过低越界自动钳制到安全下限（5 / 30 / 50 / 1）",
            lowClamped.PeripheralLowBatteryPercent == 5
            && lowClamped.QuotaWarningPercent == 30
            && lowClamped.QuotaCriticalPercent == 50
            && lowClamped.LastTimerMinutes == 1);

        File.WriteAllText(Settings.FilePath, """
        {
          "PeripheralLowBatteryPercent": 90,
          "QuotaWarningPercent": 80,
          "QuotaCriticalPercent": 75,
          "LastTimerMinutes": 500
        }
        """);
        var crossClamped = Settings.Load();
        check("新增数值字段过高越界与预警/告警倒挂自动修正（50 / 80 / 85 / 180）",
            crossClamped.PeripheralLowBatteryPercent == 50
            && crossClamped.QuotaWarningPercent == 80
            && crossClamped.QuotaCriticalPercent == 85
            && crossClamped.LastTimerMinutes == 180);

        File.WriteAllText(Settings.FilePath, """
        {
          "QuotaWarningPercent": 99,
          "QuotaCriticalPercent": 95
        }
        """);
        var topClamped = Settings.Load();
        check("额度预警上限 95 时告警强制高于预警并安全钳制到 99",
            topClamped.QuotaWarningPercent == 95
            && topClamped.QuotaCriticalPercent == 99);
    }

    private static void UnreadableIsolated(Action<string, bool> check)
    {
        string dir = NewDir();
        string broken = "{ \"Theme\": \"Dark\", ";   // 被截断的 JSON
        File.WriteAllText(Settings.FilePath, broken);
        var loaded = Settings.Load();
        var copies = Directory.GetFiles(dir, "settings.unreadable-*.json");
        check("损坏的设置文件被另存为 unreadable 副本",
            copies.Length == 1 && File.ReadAllText(copies[0]) == broken);
        check("读失败时原文件不被覆盖也不被删除",
            File.Exists(Settings.FilePath) && File.ReadAllText(Settings.FilePath) == broken);
        check("读失败时退回默认值而不是丢数据",
            loaded.Theme == "Dark" && loaded.Edge == "top" && loaded.MonitorIntervalMs == 1000);
        loaded.Theme = "Light";
        loaded.Save();
        check("后续保存不会改写 unreadable 副本里的原始内容",
            File.ReadAllText(copies[0]) == broken);
    }

    private static void IoFailureNeverOverwrites(Action<string, bool> check)
    {
        NewDir();
        const string original = "{ \"Theme\": \"Light\", \"Edge\": \"left\", \"FutureField\": 42 }";
        File.WriteAllText(Settings.FilePath, original);

        Settings loaded;
        // FileShare.None 让 Load 遇到真实的临时 I/O 占用；解除占用后旧实现会覆盖原文件。
        using (new FileStream(Settings.FilePath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            loaded = Settings.Load();

        loaded.Theme = "Dark";   // 即使用户改过设置，I/O 失败会话也不能重建未读出的配置。
        loaded.Save();
        check("I/O 读取失败后即使解除锁定也不覆盖原设置",
            File.ReadAllText(Settings.FilePath) == original);
        check("I/O 读取失败后的跳过写盘有可见错误",
            !string.IsNullOrEmpty(Settings.LastSaveError));
    }

    private static void UnknownFieldsKept(Action<string, bool> check)
    {
        NewDir();
        File.WriteAllText(Settings.FilePath, """
        {
          "Theme": "Light",
          "Edge": "bottom",
          "FutureField": 42,
          "FutureObject": { "a": 1, "b": [2, 3] }
        }
        """);
        var loaded = Settings.Load();
        check("未知字段不影响已知字段的读取",
            loaded.Theme == "Light" && loaded.Edge == "bottom");
        loaded.Save();
        var root = ReadJson();
        check("未知字段在保存后仍然保留",
            root["FutureField"] != null && root["FutureField"]!.GetValue<int>() == 42
            && root["FutureObject"] != null);
        check("未知字段的嵌套结构原样写回",
            root["FutureObject"]!["b"]!.AsArray().Count == 2
            && root["FutureObject"]!["a"]!.GetValue<int>() == 1);
        check("已知字段不被未知字段覆盖",
            root["Theme"]!.GetValue<string>() == "Light" && root["Edge"]!.GetValue<string>() == "bottom");
    }

    private static void MissingFieldsFallBack(Action<string, bool> check)
    {
        NewDir();
        File.WriteAllText(Settings.FilePath, "{ \"Theme\": \"Pixel\" }");
        var loaded = Settings.Load();
        check("缺少的字段回落到默认值",
            loaded.Theme == "Pixel" && loaded.Edge == "top" && loaded.CompactView == "combo"
            && loaded.MonitorIntervalMs == 1000 && loaded.TempAlertThreshold == 90
            && loaded.PetAutoCycle && loaded.AutoCycleViews && !loaded.ClickThrough);
        // 旧键 PetAutoCycle 兼容迁移到统一的 AutoCycleViews
        File.WriteAllText(Settings.FilePath, "{ \"PetAutoCycle\": false, \"CapsuleDefaultV3\": true }");
        var legacyCycle = Settings.Load();
        check("旧字段 PetAutoCycle 兼容映射到统一的 AutoCycleViews",
            !legacyCycle.AutoCycleViews && !legacyCycle.PetAutoCycle);
        // 双端默认悬浮圆角信息胶囊（DecorNotch=false）且字母环开启（DecorLetters=true）
        check("装饰默认值：悬浮胶囊且字母环开",
            !loaded.DecorNotch && loaded.DecorLetters);
        // 旧版配置迁移：无 CapsuleDefaultV3 且未固定视图时自动迁到 combo 信息胶囊与悬浮圆角造型
        File.WriteAllText(Settings.FilePath, "{ \"CompactView\": \"clock\", \"CompactViewPinned\": false, \"DecorNotch\": true }");
        var migrated = Settings.Load();
        check("旧版未固定 clock/刘海配置首次升级自动迁移为悬浮信息胶囊",
            migrated.CompactView == "combo" && !migrated.DecorNotch && migrated.MigratedOnLoad);
        migrated.CompactView = "clock";
        migrated.DecorNotch = true;
        migrated.Save();
        var afterUserPick = Settings.Load();
        check("迁移落盘后用户手动切换的视图与刘海造型正常保留",
            afterUserPick.CompactView == "clock" && afterUserPick.DecorNotch && !afterUserPick.MigratedOnLoad);
        // 剪贴板保留策略默认 session（退出即清，隐私最稳）
        check("剪贴板保留默认值：退出时清除",
            loaded.ClipboardRetention == "session");
        // 非白名单的保留策略 → 退回默认，不进 UI 循环
        File.WriteAllText(Settings.FilePath, "{ \"ClipboardRetention\": \"999y\" }");
        var badRet = Settings.Load();
        check("非法的保留策略退回默认",
            badRet.ClipboardRetention == "session");
        // 第六十轮：小形象款式默认 classic、自动循环默认开
        check("小形象款式默认值：经典双眼",
            new Settings().PetStyle == "classic");
        check("自动循环默认值：开",
            new Settings().AutoCycleViews);
        check("小形象与信息胶囊展示时长及长期小形象模式默认值",
            new Settings().PetPhaseSeconds == 10
            && new Settings().InfoPhaseSeconds == 30
            && new Settings().PetHoverOnly == false);
        File.WriteAllText(Settings.FilePath, "{ \"PetPhaseSeconds\": 1, \"InfoPhaseSeconds\": 999, \"PetHoverOnly\": true }");
        var petCfg = Settings.Load();
        petCfg.Save();
        var petRound = Settings.Load();
        check("小形象/信息展示时长越界夹紧且 PetHoverOnly 往返持久化",
            petRound.PetPhaseSeconds == 3 && petRound.InfoPhaseSeconds == 300 && petRound.PetHoverOnly);
        // 非白名单的款式 → 退回 classic（不能让未知 id 画不出东西）
        File.WriteAllText(Settings.FilePath, "{ \"PetStyle\": \"not-a-pet\" }");
        var badPet = Settings.Load();
        check("非法的小形象款式退回 classic",
            badPet.PetStyle == "classic");
        check("小形象配色默认值：vivid 多彩默认",
            new Settings().PetColor == "vivid");
        File.WriteAllText(Settings.FilePath, "{ \"PetColor\": \"sakura\" }");
        var sakuraPet = Settings.Load();
        sakuraPet.Save();
        var sakuraRound = Settings.Load();
        check("小形象配色持久化往返一致",
            sakuraPet.PetColor == "sakura" && sakuraRound.PetColor == "sakura");
        File.WriteAllText(Settings.FilePath, "{ \"PetColor\": \"not-a-color\" }");
        var badPetColor = Settings.Load();
        check("非法的小形象配色退回 vivid",
            badPetColor.PetColor == "vivid");
        File.WriteAllText(Settings.FilePath, "{ \"Edge\": \"diagonal\", \"ExpandMode\": \"teleport\", \"CompactView\": \"invalid-view\" }");
        var badEnums = Settings.Load();
        check("非法的边缘/展开方式/收起视图枚举值退回出厂默认",
            badEnums.Edge == "top" && badEnums.ExpandMode == "hover" && badEnums.CompactView == "combo");
        // 第六十四轮：托盘「启动时关闭内建屏」开关依赖这个字段往返。
        // 该功能 2026-11-25 前只有「用户在屏幕页关过屏」这一条隐式设置路径，
        // 字段从未有过往返断言 —— 开关加上后这个字段开始被显式读写，必须有门禁。
        File.WriteAllText(Settings.FilePath, "{ \"AutoCloseBuiltin\": true }");
        var acOn = Settings.Load();
        acOn.Save();
        var acRound = Settings.Load();
        check("启动自动关内建屏：读取与往返",
            acOn.AutoCloseBuiltin && acRound.AutoCloseBuiltin
            && new Settings().AutoCloseBuiltin == false);   // 默认关（新装机不自动动屏幕）
        // 旧版本留下的、本版本不认识的键同样要留住
        File.WriteAllText(Settings.FilePath, "{ \"Theme\": \"Pixel\", \"LegacyFlag\": true }");
        var loaded2 = Settings.Load();
        loaded2.Save();
        var root = ReadJson();
        check("旧版本遗留的未知键保存后仍在",
            root["LegacyFlag"] != null && root["LegacyFlag"]!.GetValue<bool>()
            && root["Theme"]!.GetValue<string>() == "Pixel");
    }

    private static void DebouncedSave(Action<string, bool> check)
    {
        string boundDir = NewDir();
        using var s = new Settings { Theme = "Cyberpunk" };
        int before = Settings.SaveWriteCount;
        s.RequestSave();
        s.RequestSave();
        s.RequestSave();
        // 即使后续 DirectoryOverride 切到别的目录，已创建的实例也必须写回其构造时绑定的目录（绝不污染真实用户目录）
        string otherDir = NewDir();
        Thread.Sleep(120);
        check("防抖窗口内还没落盘",
            !File.Exists(Path.Combine(boundDir, "settings.json")) && Settings.SaveWriteCount == before);
        Thread.Sleep(700);
        string boundFile = Path.Combine(boundDir, "settings.json");
        check("连续 RequestSave 只落一次盘且绑定到实例原目录",
            Settings.SaveWriteCount == before + 1 && File.Exists(boundFile) && !File.Exists(Path.Combine(otherDir, "settings.json")));
        check("防抖写入的内容正确",
            ((JsonObject)JsonNode.Parse(File.ReadAllText(boundFile))!)["Theme"]!.GetValue<string>() == "Cyberpunk");
        s.CancelPendingSave();
    }

    private static void ImmediateSave(Action<string, bool> check)
    {
        NewDir();
        var s = new Settings { Theme = "NightOwl" };
        s.Save();
        check("Save 立即落盘（不等防抖窗口）",
            File.Exists(Settings.FilePath)
            && ReadJson()["Theme"]!.GetValue<string>() == "NightOwl");
    }

    private static void AtomicWrite(Action<string, bool> check)
    {
        string dir = NewDir();
        new Settings { Theme = "Island" }.Save();
        check("原子写入不留 .tmp 残留",
            !File.Exists(Settings.FilePath + ".tmp") && Directory.GetFiles(dir).Length == 1);
    }

    private static void ConcurrentSave(Action<string, bool> check)
    {
        NewDir();
        var s = new Settings { Theme = "Dark" };
        var tasks = new Task[8];
        for (int i = 0; i < tasks.Length; i++)
        {
            int n = i;
            tasks[i] = Task.Run(() => { s.Theme = n % 2 == 0 ? "Light" : "Dark"; s.Save(); });
        }
        Task.WaitAll(tasks);
        check("并发写盘后文件仍是合法 JSON（写盘串行化）",
            ReadJson() is not null
            && (ReadJson()["Theme"]!.GetValue<string>() == "Light" || ReadJson()["Theme"]!.GetValue<string>() == "Dark"));
    }
}
