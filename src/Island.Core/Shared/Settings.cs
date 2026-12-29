using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Threading;

namespace Island.App.Services;

/// <summary>
/// 全局设置，存到 %LOCALAPPDATA%\MyIsland\settings.json。原子写入避免损坏。
/// </summary>
public sealed class Settings : IDisposable
{
    public string Theme { get; set; } = "Dark";       // Dark / Light / Auto / 预设名
    public string Language { get; set; } = "auto";    // auto / zh-CN / en / ja / zh-TW
    public string Edge { get; set; } = "top";          // top/bottom/left/right/free
    public double PosAlongEdge { get; set; } = 0.5;    // 0..1
    /// <summary>自由悬浮模式下胶囊中心 X 相对目标显示器工作区的归一化比例（0..1）。</summary>
    public double FreePosX { get; set; } = 0.5;
    /// <summary>自由悬浮模式下胶囊中心 Y 相对目标显示器工作区的归一化比例（0..1）。</summary>
    public double FreePosY { get; set; } = 0.08;
    /// <summary>锁定胶囊位置：开启后禁止左键/右键/顶栏拖动移位，单击、悬停与右键菜单照常。</summary>
    public bool PositionLocked { get; set; } = false;
    /// <summary>目标显示器矩形指纹（"x,y,w,h"），跨重启恢复所在显示器；留空或屏幕已拔出时回退主屏。</summary>
    public string TargetScreenBounds { get; set; } = "";
    public string ExpandMode { get; set; } = "hover";  // hover / always / never
    public string CompactView { get; set; } = "combo"; // 默认信息胶囊（与 Mac 实机截图一致）；combo / clock / dash / media / pet / monitor / devices / clipboard / window
    public bool CompactViewPinned { get; set; } = false;
    public string LastPage { get; set; } = "monitor";
    public bool AutoCloseBuiltin { get; set; } = false;
    public string AutoColorByScreen { get; set; } = "";
    /// <summary>多显示器偏好（范围/跟随内建屏/预设值，JSON 字符串持久化）。</summary>
    public string DisplayPreferences { get; set; } = "";
    public bool AlwaysOnTop { get; set; } = true;
    public bool HideFullscreen { get; set; } = true;
    /// <summary>在截图、录屏与屏幕共享中隐藏灵动岛（Windows WDA_EXCLUDEFROMCAPTURE / macOS NSWindowSharingNone）。</summary>
    public bool HideInScreenshots { get; set; } = false;
    /// <summary>顶部收起态自动避让前台最大化/贴顶窗口右上角的控制按钮（关闭/最大化/最小化）。</summary>
    public bool AvoidWindowButtons { get; set; } = true;
    /// <summary>顶部收起态自动避让贴顶浏览器/WPS 的标签栏与窗口控制按钮。</summary>
    public bool AvoidBrowserTabs { get; set; } = true;
    /// <summary>切换输入法中/英模式或 Caps Lock 状态时，弹出 1.5 秒瞬态轻提示。</summary>
    public bool ImeToastEnabled { get; set; } = true;
    /// <summary>全屏隐藏白名单（逗号分隔的 .exe 进程名，命中时不隐藏）。</summary>
    public string FullscreenWhitelist { get; set; } = "";
    /// <summary>最大化缩成小黑条白名单（逗号分隔的 .exe 进程名，命中时不缩小）。</summary>
    public string MaximizeWhitelist { get; set; } = "";
    /// <summary>监听 Windows 系统通知并汇总到灵动岛浮条（不拦截系统横幅）。</summary>
    public bool NotificationsEnabled { get; set; } = false;
    /// <summary>通知监听应用过滤（留空=全部应用，否则逗号分隔应用名关键字）。</summary>
    public string NotificationsAppFilter { get; set; } = "";
    /// <summary>划词翻译开关（选中文字后在光标旁显示轻触发「译」按钮）。</summary>
    public bool TranslateEnabled { get; set; } = false;
    public string TranslateTargetLang { get; set; } = "zh-CN";
    /// <summary>可选自定义 OpenAI 兼容 HTTPS 翻译接口地址（API Key 加密保存在系统凭据库）。</summary>
    public string TranslateApiUrl { get; set; } = "";
    /// <summary>可选自定义翻译模型名（留空默认 gpt-4o-mini，便于对接 DeepSeek / Qwen / Ollama 等接口）。</summary>
    public string TranslateModel { get; set; } = "";
    /// <summary>允许将底部胶囊拖入任务栏左右空隙停靠（零注入，空间不足自动退回工作区）。</summary>
    public bool TaskbarDockEnabled { get; set; } = true;
    public bool TaskbarDocked { get; set; } = false;
    public string TaskbarSide { get; set; } = "right";
    public string PetStyle { get; set; } = "classic";
    /// <summary>小形象配色主题：vivid（多彩默认，每款专属配色）/ accent（跟随主题色）/ sakura / ice / mint / amber / violet / coral / white。</summary>
    public string PetColor { get; set; } = "vivid";
    /// <summary>收起态小形象是否显示瞬态情绪轻语气泡（1.5s，默认开启）。</summary>
    public bool PetBubbleEnabled { get; set; } = true;
    /// <summary>小形象矢量配饰：auto（情境自动）/ none / sprout / bow / headphones / sunglasses / crown / halo。</summary>
    public string PetAccessory { get; set; } = "auto";
    /// <summary>小形象是否联动系统情境（听歌/专注/高负载/低电/充电/探头/深夜困倦，默认开启）。</summary>
    public bool PetContextReactEnabled { get; set; } = true;
    /// <summary>桌面独立悬浮宠物开关：true 时宠物脱离胶囊独立悬浮在桌面，胶囊自动切回非宠物信息视图。</summary>
    public bool PetDetached { get; set; } = false;
    /// <summary>桌面悬浮宠物在目标显示器工作区内的归一化 X 位置（0..1，默认 0.88）。</summary>
    public double DesktopPetPosX { get; set; } = 0.88;
    /// <summary>桌面悬浮宠物在目标显示器工作区内的归一化 Y 位置（0..1，默认 0.88）。</summary>
    public double DesktopPetPosY { get; set; } = 0.88;
    /// <summary>桌面悬浮宠物所在显示器矩形指纹（"x,y,w,h"），跨重启恢复所在屏幕。</summary>
    public string DesktopPetScreenBounds { get; set; } = "";
    /// <summary>桌面悬浮宠物尺寸档位：small / medium（默认）/ large。</summary>
    public string DesktopPetSize { get; set; } = "medium";
    /// <summary>桌面悬浮宠物偶尔散步开关（默认关闭，开启后仅在平静态空闲时偶发小步溜达）。</summary>
    public bool DesktopPetStroll { get; set; } = false;
    /// <summary>桌面悬浮宠物始终置顶开关（默认开启）。</summary>
    public bool DesktopPetAlwaysOnTop { get; set; } = true;
    public bool IndicatorOnMaximize { get; set; } = true;
    public bool AlwaysVisible { get; set; } = false;
    public string DashItems { get; set; } = "";
    public string ComboItems { get; set; } = "clock,dials,disk,cputemp,gputemp,ssdtemp,battery,net";
    public string MonitorItems { get; set; } = "";
    public bool ClickThrough { get; set; } = false;
    /// <summary>WPF 用软件渲染（默认开）：收起态 CPU 约省三成、私有内存约省六成，见 PERF.md 2026-12-15。个别机器上展开面板不够流畅时，在设置中心关掉后重启，退回硬件渲染。</summary>
    public bool SoftwareRender { get; set; } = true;
    public int MonitorIntervalMs { get; set; } = 1000;
    public bool TempAlertEnabled { get; set; } = true;
    public int TempAlertThreshold { get; set; } = 90;
    public bool BatteryAlertEnabled { get; set; } = true;
    public int BatteryAlertThreshold { get; set; } = 20;
    /// <summary>外设低电提醒阈值（百分比，范围 5..50，默认 20）。</summary>
    public int PeripheralLowBatteryPercent { get; set; } = 20;
    /// <summary>外设达到阈值后，在 10% 严重低电与 5% 紧急低电各再提醒一次。</summary>
    public bool BatteryAlertTiered { get; set; } = true;
    /// <summary>记录本机与外设真实电量历史；仅本地保存，保留 30 天，关闭后停止新增但不清空旧记录。</summary>
    public bool BatteryHistoryEnabled { get; set; } = true;
    public string City { get; set; } = "";
    public string PreferredNetwork { get; set; } = "";
    public string ClipboardExcludedProcesses { get; set; } = "";

    public bool DecorNotch { get; set; } = false; // 双端默认纯圆角悬浮胶囊（与 Mac 实机截图一致）
    public bool DecorLetters { get; set; } = true;
    public bool ComboNumericHero { get; set; } = true;
    /// <summary>液态玻璃光学反光档位：soft（默认自然融合）/ subtle（低调微光）/ crystal（晶莹通透）/ off（经典纯色）。</summary>
    public string GlassReflection { get; set; } = "soft";
    public string ClipboardRetention { get; set; } = "session";
    public bool AutoCycleViews { get; set; } = true;
    /// <summary>小形象展示时长（秒，自动轮换模式下生效，范围 3–300）。</summary>
    public int PetPhaseSeconds { get; set; } = 10;
    /// <summary>转化信息胶囊展示时长（秒，自动轮换模式下生效，范围 3–300）。</summary>
    public int InfoPhaseSeconds { get; set; } = 30;
    /// <summary>长期小形象模式：收起态常驻显示小形象，不自动轮换，仅在鼠标悬停时展开信息面板。</summary>
    public bool PetHoverOnly { get; set; } = false;
    public bool CapsuleDefaultV3 { get; set; } = true;

    // AI 开发工具额度与本地统计配置（仅存结构化元数据，严禁明文保存 API 密钥/Cookie/Token）
    public string AiQuotaColumnsJson { get; set; } = "";
    public bool AiQuotaShowRemaining { get; set; } = false;
    public bool AiQuotaNestedRings { get; set; } = true;
    public bool AiQuotaRingLetters { get; set; } = true;
    public string AiQuotaCustomPricesJson { get; set; } = "";
    /// <summary>AI 额度预警阈值（已用百分比，范围 30..95，默认 70）。</summary>
    public int QuotaWarningPercent { get; set; } = 70;
    /// <summary>AI 额度告警阈值（已用百分比，范围 50..99，且高于预警阈值，默认 90）。</summary>
    public int QuotaCriticalPercent { get; set; } = 90;
    /// <summary>上次使用的倒计时/番茄钟分钟数（范围 1..180，默认 25）。</summary>
    public int LastTimerMinutes { get; set; } = 25;
    /// <summary>允许本地 AI 客户端通过 `--mcp` 只读查询硬件状态、AI 额度汇总与近期告警（默认关闭）。</summary>
    public bool McpEnabled { get; set; } = false;

    /// <summary>当前应用语义化版本号（从程序集 InformationalVersion 读取，避免手写版本号漂移）。</summary>
    public static string AppVersion { get; } = ReadAppVersion();

    private static string ReadAppVersion()
    {
        try
        {
            var attr = typeof(Settings).Assembly
                .GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false)
                .OfType<System.Reflection.AssemblyInformationalVersionAttribute>()
                .FirstOrDefault()?.InformationalVersion;
            if (!string.IsNullOrWhiteSpace(attr))
            {
                int plus = attr.IndexOf('+');
                return plus > 0 ? attr[..plus] : attr;
            }
            var v = typeof(Settings).Assembly.GetName().Version;
            if (v is not null) return $"{v.Major}.{v.Minor}.{Math.Max(0, v.Build)}";
        }
        catch { }
        return "1.1.8";
    }

    /// <summary>标记旧版 settings.json 在首次升级加载时是否执行了默认时间胶囊造型迁移。</summary>
    [JsonIgnore]
    internal bool MigratedOnLoad { get; private set; }

    public static readonly string[] PetStyleValues =
        { "classic", "mono", "cat", "robot", "pixel", "alien", "ghost", "frog" };

    public static readonly string[] PetColorValues =
        { "vivid", "accent", "sakura", "ice", "mint", "amber", "violet", "coral", "white" };

    public static readonly string[] PetAccessoryValues =
        { "auto", "none", "sprout", "bow", "headphones", "sunglasses", "crown", "halo" };

    public static readonly string[] DesktopPetSizeValues = { "small", "medium", "large" };

    public static readonly string[] GlassReflectionValues = { "soft", "subtle", "crystal", "off" };

    public static readonly string[] ClipboardHistoryRetentionValues = { "session", "1d", "7d", "30d" };

    public static readonly string[] EdgeValues = { "top", "bottom", "left", "right", "free" };
    public static readonly string[] ExpandModeValues = { "hover", "always", "never" };
    public static readonly string[] CompactViewValues =
        { "clock", "combo", "dash", "ai", "media", "pet", "monitor", "devices", "clipboard", "window" };

    private const int MonitorIntervalMinMs = 250;
    private const int MonitorIntervalMaxMs = 10000;
    private const int TempAlertMinC = 30;
    private const int TempAlertMaxC = 120;

    /// <summary>把数值与枚举字符串夹到合法范围（就地修正）。</summary>
    public void ClampValues()
    {
        MonitorIntervalMs = Math.Clamp(MonitorIntervalMs, MonitorIntervalMinMs, MonitorIntervalMaxMs);
        TempAlertThreshold = Math.Clamp(TempAlertThreshold, TempAlertMinC, TempAlertMaxC);
        BatteryAlertThreshold = Math.Clamp(BatteryAlertThreshold, 5, 60);
        PeripheralLowBatteryPercent = Math.Clamp(PeripheralLowBatteryPercent, 5, 50);
        QuotaWarningPercent = Math.Clamp(QuotaWarningPercent, 30, 95);
        int minCritical = Math.Min(99, Math.Max(50, QuotaWarningPercent + 5));
        QuotaCriticalPercent = Math.Clamp(QuotaCriticalPercent, minCritical, 99);
        LastTimerMinutes = Math.Clamp(LastTimerMinutes, 1, 180);
        PetPhaseSeconds = Math.Clamp(PetPhaseSeconds, 3, 300);
        InfoPhaseSeconds = Math.Clamp(InfoPhaseSeconds, 3, 300);
        if (double.IsNaN(PosAlongEdge) || double.IsInfinity(PosAlongEdge)) PosAlongEdge = 0.5;
        else PosAlongEdge = Math.Clamp(PosAlongEdge, 0.0, 1.0);
        if (double.IsNaN(FreePosX) || double.IsInfinity(FreePosX)) FreePosX = 0.5;
        else FreePosX = Math.Clamp(FreePosX, 0.0, 1.0);
        if (double.IsNaN(FreePosY) || double.IsInfinity(FreePosY)) FreePosY = 0.08;
        else FreePosY = Math.Clamp(FreePosY, 0.0, 1.0);
        TargetScreenBounds ??= "";
        if (!EdgeValues.Contains(Edge)) Edge = "top";
        if (!ExpandModeValues.Contains(ExpandMode)) ExpandMode = "hover";
        if (!CompactViewValues.Contains(CompactView)) CompactView = "combo";
        if (!PetStyleValues.Contains(PetStyle)) PetStyle = "classic";
        if (!PetColorValues.Contains(PetColor)) PetColor = "vivid";
        if (!PetAccessoryValues.Contains(PetAccessory)) PetAccessory = "auto";
        if (double.IsNaN(DesktopPetPosX) || double.IsInfinity(DesktopPetPosX)) DesktopPetPosX = 0.88;
        else DesktopPetPosX = Math.Clamp(DesktopPetPosX, 0.0, 1.0);
        if (double.IsNaN(DesktopPetPosY) || double.IsInfinity(DesktopPetPosY)) DesktopPetPosY = 0.88;
        else DesktopPetPosY = Math.Clamp(DesktopPetPosY, 0.0, 1.0);
        DesktopPetScreenBounds ??= "";
        if (!DesktopPetSizeValues.Contains(DesktopPetSize)) DesktopPetSize = "medium";
        if (!GlassReflectionValues.Contains(GlassReflection)) GlassReflection = "soft";
        Language = Island.Core.Monitoring.I18n.NormalizeSettingCode(Language);
    }

    private static readonly TimeSpan SaveDebounce = TimeSpan.FromMilliseconds(400);
    private static readonly object WriteGate = new();
    internal static readonly object CrashLogGate = new();

    private static readonly HashSet<string> KnownKeys = new(
        JsonSerializer.SerializeToNode(new Settings(skipDirCapture: true))!.AsObject().Select(p => p.Key),
        StringComparer.Ordinal);

    private static readonly HashSet<string> DeprecatedKeys = new(StringComparer.Ordinal)
    {
        "DecorRings",
        "DecorBars",
        "PetAutoCycle",
    };

    private JsonObject _unknown = new();
    private bool _readFailed;
    private bool _allowOverwriteAfterReadFailure;
    private string? _readError;
    private Timer? _saveTimer;
    private bool _disposed;
    private readonly object _timerGate = new();

    /// <summary>实例创建时绑定的目标目录（防止测试清理还原 DirectoryOverride 后后台防抖计时器误写真实用户目录）。</summary>
    private readonly string _instanceDir;

    public Settings()
    {
        _instanceDir = Dir;
    }

    private Settings(bool skipDirCapture)
    {
        _instanceDir = skipDirCapture ? "" : Dir;
    }

    /// <summary>测试钩子：把设置目录指向别处（测试用；null = 真实用户目录）。</summary>
    internal static string? DirectoryOverride { get; set; }

    /// <summary>已完成的写盘次数（测试用：验证防抖只落一次盘）。</summary>
    internal static int SaveWriteCount;

    private static string Dir => DirectoryOverride ?? Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MyIsland");
    public static string FilePath => Path.Combine(Dir, "settings.json");

    private string TargetDir => string.IsNullOrEmpty(_instanceDir) ? Dir : _instanceDir;
    private string TargetFilePath => Path.Combine(TargetDir, "settings.json");

    public static Settings Load()
    {
        var settings = new Settings();
        string filePath = settings.TargetFilePath;
        string dir = settings.TargetDir;
        try
        {
            if (!File.Exists(filePath)) return settings;

            string json;
            try
            {
                json = ReadAllTextSharedWithRetry(filePath);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                LogToDir(dir, $"读取设置文件失败（{ex.GetType().Name}: {ex.Message}）；本次会话使用默认值且不覆盖原文件");
                settings._readFailed = true;
                settings._readError = "设置文件无法读取（可能被占用或无权限），本次会话使用默认值且不会覆盖原文件";
                return settings;
            }

            JsonNode? node;
            try
            {
                node = JsonNode.Parse(json);
            }
            catch (JsonException ex)
            {
                LogToDir(dir, $"设置文件 JSON 解析失败：{ex.Message}");
                settings._allowOverwriteAfterReadFailure = KeepUnreadable(dir, filePath);
                settings._readFailed = true;
                settings._readError = settings._allowOverwriteAfterReadFailure
                    ? "设置文件内容损坏，已另存为 unreadable 副本，本次会话使用默认值"
                    : "设置文件内容损坏且备份失败，本次会话使用默认值且不会覆盖原文件";
                return settings;
            }

            if (node is not JsonObject root)
            {
                settings._allowOverwriteAfterReadFailure = KeepUnreadable(dir, filePath);
                LogToDir(dir, settings._allowOverwriteAfterReadFailure
                    ? "设置文件根节点不是对象，已另存为 unreadable 副本"
                    : "设置文件根节点不是对象，且 unreadable 副本创建失败");
                settings._readFailed = true;
                settings._readError = settings._allowOverwriteAfterReadFailure
                    ? "设置文件内容损坏，已另存为 unreadable 副本，本次会话使用默认值"
                    : "设置文件内容损坏且备份失败，本次会话使用默认值且不会覆盖原文件";
                return settings;
            }

            settings.ApplyFields(root);
            settings.ClampValues();
            foreach (var pair in root)
                if (!KnownKeys.Contains(pair.Key) && !DeprecatedKeys.Contains(pair.Key))
                    settings._unknown[pair.Key] = pair.Value?.DeepClone();
            return settings;
        }
        catch (Exception ex)
        {
            LogToDir(dir, $"读取设置文件失败：{ex}");
            settings._allowOverwriteAfterReadFailure = KeepUnreadable(dir, filePath);
            settings._readFailed = true;
            settings._readError = settings._allowOverwriteAfterReadFailure
                ? "设置文件读取失败，已另存 unreadable 副本，本次会话使用默认值"
                : "设置文件读取失败且无法备份，本次会话使用默认值且不会覆盖原文件";
            return settings;
        }
    }

    private void ApplyFields(JsonObject root)
    {
        if (TryReadField(root, nameof(Theme), out string theme) && !string.IsNullOrWhiteSpace(theme)) Theme = theme;
        if (TryReadField(root, nameof(Language), out string lang)) Language = Island.Core.Monitoring.I18n.NormalizeSettingCode(lang);
        if (TryReadField(root, nameof(Edge), out string edge) && EdgeValues.Contains(edge)) Edge = edge;
        if (TryReadField(root, nameof(PosAlongEdge), out double pos)) PosAlongEdge = pos;
        if (TryReadField(root, nameof(FreePosX), out double freePosX)) FreePosX = freePosX;
        if (TryReadField(root, nameof(FreePosY), out double freePosY)) FreePosY = freePosY;
        if (TryReadField(root, nameof(PositionLocked), out bool positionLocked)) PositionLocked = positionLocked;
        if (TryReadField(root, nameof(TargetScreenBounds), out string targetScreenBounds)) TargetScreenBounds = targetScreenBounds;
        if (TryReadField(root, nameof(ExpandMode), out string expandMode) && ExpandModeValues.Contains(expandMode)) ExpandMode = expandMode;
        if (TryReadField(root, nameof(CompactView), out string compactView) && CompactViewValues.Contains(compactView)) CompactView = compactView;
        if (TryReadField(root, nameof(CompactViewPinned), out bool cvPinned)) CompactViewPinned = cvPinned;
        if (TryReadField(root, nameof(LastPage), out string lastPage)) LastPage = lastPage;
        if (TryReadField(root, nameof(AutoCloseBuiltin), out bool autoClose)) AutoCloseBuiltin = autoClose;
        if (TryReadField(root, nameof(AutoColorByScreen), out string autoColor)) AutoColorByScreen = autoColor;
        if (TryReadField(root, nameof(DisplayPreferences), out string dispPref)) DisplayPreferences = dispPref;
        if (TryReadField(root, nameof(AlwaysOnTop), out bool alwaysOnTop)) AlwaysOnTop = alwaysOnTop;
        if (TryReadField(root, nameof(HideFullscreen), out bool hideFullscreen)) HideFullscreen = hideFullscreen;
        if (TryReadField(root, nameof(HideInScreenshots), out bool hideShot)) HideInScreenshots = hideShot;
        if (TryReadField(root, nameof(AvoidWindowButtons), out bool avoidBtn)) AvoidWindowButtons = avoidBtn;
        if (TryReadField(root, nameof(AvoidBrowserTabs), out bool avoidTabs)) AvoidBrowserTabs = avoidTabs;
        if (TryReadField(root, nameof(ImeToastEnabled), out bool imeToast)) ImeToastEnabled = imeToast;
        if (TryReadField(root, nameof(FullscreenWhitelist), out string fsWl)) FullscreenWhitelist = fsWl;
        if (TryReadField(root, nameof(MaximizeWhitelist), out string maxWl)) MaximizeWhitelist = maxWl;
        if (TryReadField(root, nameof(NotificationsEnabled), out bool notifOn)) NotificationsEnabled = notifOn;
        if (TryReadField(root, nameof(NotificationsAppFilter), out string notifFilter)) NotificationsAppFilter = notifFilter;
        if (TryReadField(root, nameof(TranslateEnabled), out bool transOn)) TranslateEnabled = transOn;
        if (TryReadField(root, nameof(TranslateTargetLang), out string transLang)) TranslateTargetLang = transLang;
        if (TryReadField(root, nameof(TranslateApiUrl), out string transUrl)) TranslateApiUrl = transUrl;
        if (TryReadField(root, nameof(TranslateModel), out string transModel)) TranslateModel = transModel;
        if (TryReadField(root, nameof(TaskbarDockEnabled), out bool tbOn)) TaskbarDockEnabled = tbOn;
        if (TryReadField(root, nameof(TaskbarDocked), out bool tbDocked)) TaskbarDocked = tbDocked;
        if (TryReadField(root, nameof(TaskbarSide), out string tbSide)) TaskbarSide = tbSide == "left" ? "left" : "right";
        if (TryReadField(root, nameof(PetStyle), out string petStyle)
            && PetStyleValues.Contains(petStyle)) PetStyle = petStyle;
        if (TryReadField(root, nameof(PetColor), out string petColor)
            && PetColorValues.Contains(petColor)) PetColor = petColor;
        if (TryReadField(root, nameof(PetBubbleEnabled), out bool petBubble)) PetBubbleEnabled = petBubble;
        if (TryReadField(root, nameof(PetAccessory), out string petAccessory)
            && PetAccessoryValues.Contains(petAccessory)) PetAccessory = petAccessory;
        if (TryReadField(root, nameof(PetContextReactEnabled), out bool petContextReact)) PetContextReactEnabled = petContextReact;
        if (TryReadField(root, nameof(PetDetached), out bool petDetached)) PetDetached = petDetached;
        if (TryReadField(root, nameof(DesktopPetPosX), out double dpetX)) DesktopPetPosX = dpetX;
        if (TryReadField(root, nameof(DesktopPetPosY), out double dpetY)) DesktopPetPosY = dpetY;
        if (TryReadField(root, nameof(DesktopPetScreenBounds), out string dpetBounds)) DesktopPetScreenBounds = dpetBounds;
        if (TryReadField(root, nameof(DesktopPetSize), out string dpetSize)
            && DesktopPetSizeValues.Contains(dpetSize)) DesktopPetSize = dpetSize;
        if (TryReadField(root, nameof(DesktopPetStroll), out bool dpetStroll)) DesktopPetStroll = dpetStroll;
        if (TryReadField(root, nameof(DesktopPetAlwaysOnTop), out bool dpetTop)) DesktopPetAlwaysOnTop = dpetTop;
        if (TryReadField(root, nameof(AutoCycleViews), out bool autoCycle)) AutoCycleViews = autoCycle;
        else if (TryReadField(root, "PetAutoCycle", out bool petAutoCycle)) AutoCycleViews = petAutoCycle;
        if (TryReadField(root, nameof(PetPhaseSeconds), out int petSec)) PetPhaseSeconds = petSec;
        if (TryReadField(root, nameof(InfoPhaseSeconds), out int infoSec)) InfoPhaseSeconds = infoSec;
        if (TryReadField(root, nameof(PetHoverOnly), out bool petHoverOnly)) PetHoverOnly = petHoverOnly;
        if (TryReadField(root, nameof(IndicatorOnMaximize), out bool indicator)) IndicatorOnMaximize = indicator;
        if (TryReadField(root, nameof(AlwaysVisible), out bool alwaysVisible)) AlwaysVisible = alwaysVisible;
        if (TryReadField(root, nameof(DashItems), out string dashItems)) DashItems = dashItems;
        if (TryReadField(root, nameof(ComboItems), out string comboItems)) ComboItems = comboItems;
        if (TryReadField(root, nameof(MonitorItems), out string monitorItems)) MonitorItems = monitorItems;
        if (TryReadField(root, nameof(ClickThrough), out bool clickThrough)) ClickThrough = clickThrough;
        if (TryReadField(root, nameof(SoftwareRender), out bool softwareRender)) SoftwareRender = softwareRender;
        if (TryReadField(root, nameof(MonitorIntervalMs), out int interval)) MonitorIntervalMs = interval;
        if (TryReadField(root, nameof(TempAlertEnabled), out bool tempAlert)) TempAlertEnabled = tempAlert;
        if (TryReadField(root, nameof(TempAlertThreshold), out int threshold)) TempAlertThreshold = threshold;
        if (TryReadField(root, nameof(BatteryAlertEnabled), out bool battAlert)) BatteryAlertEnabled = battAlert;
        if (TryReadField(root, nameof(BatteryAlertThreshold), out int battThreshold)) BatteryAlertThreshold = battThreshold;
        if (TryReadField(root, nameof(PeripheralLowBatteryPercent), out int periphLow)) PeripheralLowBatteryPercent = periphLow;
        if (TryReadField(root, nameof(BatteryAlertTiered), out bool battTiered)) BatteryAlertTiered = battTiered;
        if (TryReadField(root, nameof(BatteryHistoryEnabled), out bool battHistory)) BatteryHistoryEnabled = battHistory;
        if (TryReadField(root, nameof(City), out string city)) City = city;
        if (TryReadField(root, nameof(PreferredNetwork), out string nic)) PreferredNetwork = nic;
        if (TryReadField(root, nameof(ClipboardExcludedProcesses), out string clip)) ClipboardExcludedProcesses = clip;
        if (TryReadField(root, nameof(DecorNotch), out bool decorNotch)) DecorNotch = decorNotch;
        if (TryReadField(root, nameof(DecorLetters), out bool decorLetters)) DecorLetters = decorLetters;
        if (TryReadField(root, nameof(ComboNumericHero), out bool comboNumericHero)) ComboNumericHero = comboNumericHero;
        if (TryReadField(root, nameof(GlassReflection), out string glassRefl)
            && GlassReflectionValues.Contains(glassRefl)) GlassReflection = glassRefl;
        if (TryReadField(root, nameof(ClipboardRetention), out string clipRetention)
            && ClipboardHistoryRetentionValues.Contains(clipRetention)) ClipboardRetention = clipRetention;
        if (TryReadField(root, nameof(CapsuleDefaultV3), out bool capV3)) CapsuleDefaultV3 = capV3;
        if (TryReadField(root, nameof(AiQuotaColumnsJson), out string aiCols)) AiQuotaColumnsJson = aiCols;
        if (TryReadField(root, nameof(AiQuotaShowRemaining), out bool aiRem)) AiQuotaShowRemaining = aiRem;
        if (TryReadField(root, nameof(AiQuotaNestedRings), out bool aiNested)) AiQuotaNestedRings = aiNested;
        if (TryReadField(root, nameof(AiQuotaRingLetters), out bool aiLetters)) AiQuotaRingLetters = aiLetters;
        if (TryReadField(root, nameof(AiQuotaCustomPricesJson), out string aiPrices)) AiQuotaCustomPricesJson = aiPrices;
        if (TryReadField(root, nameof(QuotaWarningPercent), out int quotaWarn)) QuotaWarningPercent = quotaWarn;
        if (TryReadField(root, nameof(QuotaCriticalPercent), out int quotaCrit)) QuotaCriticalPercent = quotaCrit;
        if (TryReadField(root, nameof(LastTimerMinutes), out int lastTimer)) LastTimerMinutes = lastTimer;
        if (TryReadField(root, nameof(McpEnabled), out bool mcpEnabled)) McpEnabled = mcpEnabled;

        // 一次性平滑迁移：对齐悬浮圆角信息胶囊（03:08 [C]% [M]% [G]% [D]% │ [C]° [G]° [B]% │ ↓ ↑），
        // 仅在未手动固定视图时迁移，避免覆盖用户明确锁定的视图选择。
        if (!root.ContainsKey(nameof(CapsuleDefaultV3)))
        {
            if (!CompactViewPinned) CompactView = "combo";
            DecorNotch = false;
            CapsuleDefaultV3 = true;
            MigratedOnLoad = true;
        }
        // 旧版默认 ComboItems 自动补入硬盘温度与电池状态环（仅匹配历史默认串，不干扰用户自定义）
        if (ComboItems is "clock,dials,cputemp,gputemp,disk,net"
            or "clock,dials,cputemp,gputemp,disk,battery,net"
            or "clock,dials,disk,cputemp,gputemp,battery,net")
        {
            ComboItems = "clock,dials,disk,cputemp,gputemp,ssdtemp,battery,net";
        }
    }

    internal static bool TryReadField<T>(JsonObject root, string name, out T value)
    {
        value = default!;
        if (root is null || string.IsNullOrEmpty(name)) return false;
        if (!root.TryGetPropertyValue(name, out JsonNode? node) || node is null) return false;
        try
        {
            if (node.GetValueKind() == JsonValueKind.Null) return false;
            T? parsed = node.Deserialize<T>();
            if (parsed is null) return false;
            value = parsed;
            return true;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or FormatException)
        {
            return false;
        }
    }

    private bool DiffersFromDefaults()
    {
        var mine = JsonSerializer.SerializeToNode(this)?.AsObject();
        var def = JsonSerializer.SerializeToNode(new Settings(skipDirCapture: true))?.AsObject();
        if (mine is null || def is null) return true;
        foreach (var pair in def)
        {
            if (!mine.TryGetPropertyValue(pair.Key, out JsonNode? v)) return true;
            if (!JsonNode.DeepEquals(v, pair.Value)) return true;
        }
        return false;
    }

    public static string? LastSaveError { get; private set; }

    public void Save()
    {
        string dir = TargetDir;
        string filePath = TargetFilePath;
        try
        {
            CancelPendingSave();
            lock (WriteGate)
            {
                ClampValues();
                if (_readFailed && (!_allowOverwriteAfterReadFailure || !DiffersFromDefaults()))
                {
                    LastSaveError = _readError ?? "设置文件读取失败，已跳过写盘以保留原文件";
                    LogToDir(dir, "读盘失败且未满足安全重建条件：跳过写盘，避免覆盖用户原文件");
                    return;
                }
                Directory.CreateDirectory(dir);
                var own = JsonSerializer.SerializeToNode(this)!.AsObject();
                foreach (var pair in _unknown)
                    if (!own.ContainsKey(pair.Key))
                        own[pair.Key] = pair.Value?.DeepClone();
                string json = own.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
                string tmp = $"{filePath}.tmp.{Environment.ProcessId}.{Guid.NewGuid():N}";
                try
                {
                    File.WriteAllText(tmp, json);
                    File.Move(tmp, filePath, true);
                    // 原子重建成功后清除历史读盘失败态，避免后续用户改回默认值时仍被误拦写盘
                    _readFailed = false;
                    _allowOverwriteAfterReadFailure = false;
                    _readError = null;
                }
                finally
                {
                    try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
                }
            }
            LastSaveError = null;
            Interlocked.Increment(ref SaveWriteCount);
        }
        catch (Exception ex)
        {
            LastSaveError = $"保存设置失败：{ex.Message}";
            LogToDir(dir, $"保存设置失败：{ex}");
        }
    }

    public void RequestSave()
    {
        lock (_timerGate)
        {
            if (_disposed) return;
            _saveTimer ??= new Timer(_ => Save(), null, Timeout.Infinite, Timeout.Infinite);
            _saveTimer.Change(SaveDebounce, Timeout.InfiniteTimeSpan);
        }
    }

    private static string ReadAllTextSharedWithRetry(string filePath)
    {
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var sr = new StreamReader(fs, System.Text.Encoding.UTF8);
                return sr.ReadToEnd();
            }
            catch (IOException) when (attempt < 2)
            {
                Thread.Sleep(20);
            }
        }
    }

    internal void CancelPendingSave()
    {
        lock (_timerGate)
        {
            if (_saveTimer is not null && !_disposed)
            {
                try { _saveTimer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan); }
                catch (ObjectDisposedException) { }
            }
        }
    }

    public void Dispose()
    {
        lock (_timerGate)
        {
            if (_disposed) return;
            _disposed = true;
            _saveTimer?.Dispose();
            _saveTimer = null;
        }
    }

    private const long LogLimit = 1_048_576;

    private static void LogToDir(string dir, string text)
    {
        try
        {
            lock (CrashLogGate)
            {
                Directory.CreateDirectory(dir);
                string path = Path.Combine(dir, "crash.log");
                var info = new FileInfo(path);
                if (info.Exists && info.Length > LogLimit) File.Delete(path);
                File.AppendAllText(path, $"[{DateTime.Now}] {text}\n");
            }
        }
        catch { }
    }

    private static bool KeepUnreadable(string dir, string filePath)
    {
        try
        {
            if (!File.Exists(filePath)) return false;
            string stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
            string name = $"settings.unreadable-{stamp}.json";
            string target = Path.Combine(dir, name);
            for (int i = 1; File.Exists(target); i++)
            {
                name = $"settings.unreadable-{stamp}-{i}.json";
                target = Path.Combine(dir, name);
            }
            File.Copy(filePath, target);
            return File.Exists(target);
        }
        catch { return false; }
    }
}
