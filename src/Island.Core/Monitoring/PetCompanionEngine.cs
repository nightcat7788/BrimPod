using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Island.Core.Monitoring;

/// <summary>系统情境采样输入（由 Windows / macOS UI 宿主流式传入，零平台依赖）。</summary>
public readonly record struct PetContextInput(
    double? CpuTemp,
    double DiskActive,
    bool IsMediaPlaying,
    bool IsCountdownRunning,
    bool IsCountdownFinished,
    int? BatteryPercent,
    bool IsBatteryCharging,
    int HourOfDay);

/// <summary>纯矢量小配饰元数据。</summary>
public readonly record struct PetAccessoryInfo(
    string Id,
    string Label,
    int UnlockLevel);

/// <summary>宠物手动互动或系统瞬态事件类型。</summary>
public enum PetActionKind
{
    Poke = 0,
    PetStroke = 1,
    Feed = 2,
    Play = 3,
    ClipboardCopy = 4,
    ImeSwitch = 5,
    CountdownDone = 6,
    BatteryPlugged = 7,
}

/// <summary>瞬态情绪气泡快照（1.5s，空闲时 Active=false 零占位）。</summary>
public readonly record struct PetBubbleSnapshot(
    string Text,
    double RemainingSeconds,
    bool Active);

/// <summary>单次触发互动后的即时反馈结果。</summary>
public readonly record struct PetActionResult(
    bool AffinityGained,
    int Delta,
    bool LeveledUp,
    int NewLevel,
    string? BubbleText);

/// <summary>宠物伙伴不可变状态快照（热路径零堆分配，直接供 WPF / Avalonia 渲染）。</summary>
public readonly record struct PetStateSnapshot(
    int Affinity,
    int Level,
    int LevelProgress,
    int LevelSpan,
    bool IsMaxLevel,
    int TotalPets,
    int TotalFeeds,
    int TotalPlays,
    int TodayCompanionMinutes,
    int TodayInteractions,
    string EffectiveMood,
    string EffectiveAccessory,
    PetBubbleSnapshot Bubble,
    int PokeCombo,
    double PurrIntensity,
    double CelebrateIntensity,
    double PeekIntensity);

/// <summary>
/// 宠物配饰与等级静态目录（无压力本地陪伴曲线：只增不减、绝不衰减）。
/// </summary>
public static class PetCompanionCatalog
{
    public const int MaxLevel = 6;

    /// <summary>Lv.1..Lv.6 累计亲密度阈值：Lv.1=0, Lv.2=20, Lv.3=60, Lv.4=120, Lv.5=240, Lv.6=420。</summary>
    public static readonly int[] LevelThresholds = [0, 20, 60, 120, 240, 420];

    /// <summary>全部可选配饰目录（含无配饰与情境自动）。</summary>
    public static readonly PetAccessoryInfo[] Accessories =
    [
        new("none", "无配饰", 1),
        new("auto", "情境自动", 1),
        new("sprout", "小芽", 1),
        new("bow", "蝴蝶结", 1),
        new("headphones", "耳机", 2),
        new("sunglasses", "墨镜", 3),
        new("crown", "皇冠", 4),
        new("halo", "光环", 5),
    ];

    /// <summary>计算当前亲密度对应的等级、本级进度、本级跨度与是否满级。</summary>
    public static (int Level, int CurrentInLevel, int NextLevelSpan, bool IsMax) ComputeLevel(int affinity)
    {
        int a = Math.Max(0, affinity);
        int maxIdx = LevelThresholds.Length - 1;
        if (a >= LevelThresholds[maxIdx])
        {
            int finalSpan = Math.Max(1, LevelThresholds[maxIdx] - LevelThresholds[maxIdx - 1]);
            return (MaxLevel, finalSpan, finalSpan, true);
        }

        for (int i = maxIdx - 1; i >= 0; i--)
        {
            if (a >= LevelThresholds[i])
            {
                int span = Math.Max(1, LevelThresholds[i + 1] - LevelThresholds[i]);
                return (i + 1, a - LevelThresholds[i], span, false);
            }
        }

        return (1, 0, Math.Max(1, LevelThresholds[1] - LevelThresholds[0]), false);
    }

    public static bool TryGetAccessory(string? accessoryId, out PetAccessoryInfo info)
    {
        if (!string.IsNullOrWhiteSpace(accessoryId))
        {
            for (int i = 0; i < Accessories.Length; i++)
            {
                if (string.Equals(Accessories[i].Id, accessoryId, StringComparison.OrdinalIgnoreCase))
                {
                    info = Accessories[i];
                    return true;
                }
            }
        }
        info = default;
        return false;
    }

    public static bool IsAccessoryUnlocked(string? accessoryId, int level)
        => TryGetAccessory(accessoryId, out var info) && level >= info.UnlockLevel;

    /// <summary>将心情标识映射为中文基准文案（供 I18n.T 翻译为四语言）。</summary>
    public static string GetMoodLabel(string? mood) => mood switch
    {
        "purr" => "呼噜开心",
        "happy" => "元气满满",
        "star" => "闪闪发光",
        "celebrate" => "庆祝时刻",
        "surprise" => "呀! 吓一跳",
        "laugh" => "哈哈大笑",
        "love" => "满心欢喜",
        "shy" => "有点害羞",
        "hot" => "好热流汗",
        "dizzy" => "有点晕眩",
        "low_battery" => "电量虚弱",
        "charging" => "充电充能",
        "peek" => "好奇探头",
        "focus" => "专注陪伴",
        "music" => "听歌律动",
        "sleepy" => "深夜困倦",
        _ => "悠闲发呆",
    };
}

/// <summary>
/// 悬停轻抚手势检测器（纯状态机、热路径零堆分配）：
/// 监测鼠标在收起态小形象上方的左右往复轻抚动作，与左键拖拽和单击展开零冲突。
/// 触发条件：1.4s 内至少 2 次水平折返、累计水平位移 &gt;= 28 DIP、垂直漂移 &lt;= 32 DIP，触发后冷却 1.6s。
/// </summary>
public sealed class HoverPettingDetector
{
    public const double WindowSeconds = 1.4;
    public const double MinHorizontalTravel = 28.0;
    public const double MaxVerticalDrift = 32.0;
    public const double CooldownSeconds = 1.6;
    private const double PauseResetSeconds = 0.65;
    private const double MinSegmentForDirection = 3.0;

    private bool _hasSample;
    private double _strokeStartSec;
    private double _lastTimeSec;
    private double _lastX;
    private double _minY;
    private double _maxY;
    private int _direction; // -1 left, 0 unset, +1 right
    private double _segmentX;
    private double _travelX;
    private int _reversals;
    private double _lastTriggerSec = double.NegativeInfinity;

    /// <summary>记录指针在宠物命中区内的移动坐标（DIP）与单调时间戳（秒）。达到轻抚阈值时返回 true。</summary>
    public bool RecordMove(double x, double y, double nowSec)
    {
        if (double.IsNaN(x) || double.IsInfinity(x)
            || double.IsNaN(y) || double.IsInfinity(y)
            || double.IsNaN(nowSec) || double.IsInfinity(nowSec))
        {
            return false;
        }

        if (nowSec - _lastTriggerSec < CooldownSeconds)
        {
            ResetStrokeOnly();
            return false;
        }

        if (!_hasSample
            || nowSec < _lastTimeSec
            || nowSec - _lastTimeSec > PauseResetSeconds
            || nowSec - _strokeStartSec > WindowSeconds)
        {
            StartStroke(x, y, nowSec);
            return false;
        }

        double nextMinY = y < _minY ? y : _minY;
        double nextMaxY = y > _maxY ? y : _maxY;
        if (nextMaxY - nextMinY > MaxVerticalDrift)
        {
            StartStroke(x, y, nowSec);
            return false;
        }

        _minY = nextMinY;
        _maxY = nextMaxY;

        double dx = x - _lastX;
        _lastX = x;
        _lastTimeSec = nowSec;

        if (Math.Abs(dx) < 0.01)
            return false;

        _travelX += Math.Abs(dx);

        if (_direction == 0)
        {
            _segmentX += dx;
            if (Math.Abs(_segmentX) >= MinSegmentForDirection)
                _direction = _segmentX > 0 ? 1 : -1;
        }
        else if ((_direction > 0 && dx > 0) || (_direction < 0 && dx < 0))
        {
            _segmentX = _direction * Math.Max(MinSegmentForDirection, Math.Abs(_segmentX) + Math.Abs(dx));
        }
        else
        {
            // 反向移动：累计反向段位移以滤除 1px 微抖，超过阈值记一次有效折返
            if ((_direction > 0 && _segmentX > 0) || (_direction < 0 && _segmentX < 0))
                _segmentX = dx;
            else
                _segmentX += dx;

            if (Math.Abs(_segmentX) >= MinSegmentForDirection)
            {
                _direction = -_direction;
                _reversals++;
            }
        }

        if (_reversals >= 2 && _travelX >= MinHorizontalTravel)
        {
            _lastTriggerSec = nowSec;
            ResetStrokeOnly();
            return true;
        }

        return false;
    }

    /// <summary>指针离开宠物区域时重置当前划动采样（保留触发冷却）。</summary>
    public void Reset() => ResetStrokeOnly();

    private void StartStroke(double x, double y, double nowSec)
    {
        _hasSample = true;
        _strokeStartSec = nowSec;
        _lastTimeSec = nowSec;
        _lastX = x;
        _minY = y;
        _maxY = y;
        _direction = 0;
        _segmentX = 0.0;
        _travelX = 0.0;
        _reversals = 0;
    }

    private void ResetStrokeOnly()
    {
        _hasSample = false;
        _direction = 0;
        _segmentX = 0.0;
        _travelX = 0.0;
        _reversals = 0;
    }
}

/// <summary>持久化落盘数据结构（%LOCALAPPDATA%\MyIsland\pet.json 或 ~/Library/Application Support/MyIsland/pet.json）。</summary>
public sealed class PetPersistedData
{
    public int SchemaVersion { get; set; } = 1;
    public int Affinity { get; set; }
    public int TotalPets { get; set; }
    public int TotalFeeds { get; set; }
    public int TotalPlays { get; set; }
    public string TodayDate { get; set; } = "";
    public int TodayCompanionMinutes { get; set; }
    public int TodayInteractions { get; set; }

    public static PetPersistedData CreateDefault(DateOnly? today = null) => new()
    {
        SchemaVersion = 1,
        Affinity = 0,
        TotalPets = 0,
        TotalFeeds = 0,
        TotalPlays = 0,
        TodayDate = (today ?? DateOnly.FromDateTime(DateTime.Now)).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
        TodayCompanionMinutes = 0,
        TodayInteractions = 0,
    };

    internal PetPersistedData SanitizeCopy() => new()
    {
        SchemaVersion = SchemaVersion <= 0 ? 1 : SchemaVersion,
        Affinity = Math.Max(0, Affinity),
        TotalPets = Math.Max(0, TotalPets),
        TotalFeeds = Math.Max(0, TotalFeeds),
        TotalPlays = Math.Max(0, TotalPlays),
        TodayDate = TodayDate ?? "",
        TodayCompanionMinutes = Math.Max(0, TodayCompanionMinutes),
        TodayInteractions = Math.Max(0, TodayInteractions),
    };
}

/// <summary>
/// 跨平台虚拟宠物伙伴核心状态机（线程安全、零 UI 依赖、无衰减陪伴模型）。
/// </summary>
public sealed class PetCompanionEngine
{
    public const double BubbleDurationSec = 1.5;
    public const double ContextBubbleCooldownSec = 8.0;
    public const double PokeComboWindowSec = 2.5;
    public const double PokeBurstDurationSec = 2.0;
    public const double ManualBurstDurationSec = 2.4;
    public const double CelebrateDurationSec = 3.5;
    public const double ChargingDurationSec = 2.2;
    public const double PeekDurationSec = 1.2;
    public const double LateNightIdleThresholdSec = 30.0;
    public const double HighCpuTempThreshold = 85.0;
    public const double HighDiskActiveThreshold = 95.0;
    public const int LowBatteryThreshold = 20;

    private const double PokeAffinityCooldownSec = 5.0;
    private const double PetStrokeAffinityCooldownSec = 3.0;
    private const double FeedAffinityCooldownSec = 15.0;
    private const double PlayAffinityCooldownSec = 10.0;
    private const double CountdownDoneAffinityCooldownSec = 30.0;
    private const double ManualSameBubbleCooldownSec = 1.2;

    private const int ContextSlotCount = 8;
    private const int SlotCountdownDone = 0;
    private const int SlotHot = 1;
    private const int SlotDizzy = 2;
    private const int SlotLowBattery = 3;
    private const int SlotCharging = 4;
    private const int SlotFocus = 5;
    private const int SlotMusic = 6;
    private const int SlotSleepy = 7;

    private readonly object _gate = new();
    private readonly Func<double> _clockSec;
    private readonly Func<DateOnly> _todayProvider;
    private readonly double[] _contextBubbleLastSec = new double[ContextSlotCount];

    // 持久化状态（仅增不减）
    private int _affinity;
    private int _totalPets;
    private int _totalFeeds;
    private int _totalPlays;
    private DateOnly _todayDate;
    private int _todayCompanionMinutes;
    private int _todayInteractions;
    private int _companionMinutesTowardsAffinity;
    private long _mutationVersion;

    // 运行期瞬态状态
    private bool _contextReactEnabled = true;
    private bool _hasPrevContext;
    private PetContextInput _lastContext;
    private double _lastContextTickSec = double.NegativeInfinity;
    private double _companionAccumSec;

    private string _manualMood = "default";
    private double _manualMoodUntilSec = double.NegativeInfinity;
    private double _manualBurstDurationSec = ManualBurstDurationSec;

    private int _pokeCombo;
    private double _lastPokeSec = double.NegativeInfinity;
    private double _lastInteractionSec = double.NegativeInfinity;

    private double _celebrateUntilSec = double.NegativeInfinity;
    private double _chargingUntilSec = double.NegativeInfinity;
    private double _peekUntilSec = double.NegativeInfinity;

    private string _bubbleText = "";
    private double _bubbleUntilSec = double.NegativeInfinity;
    private double _lastManualBubbleSec = double.NegativeInfinity;

    private double _lastPokeAffinitySec = double.NegativeInfinity;
    private double _lastPetAffinitySec = double.NegativeInfinity;
    private double _lastFeedAffinitySec = double.NegativeInfinity;
    private double _lastPlayAffinitySec = double.NegativeInfinity;
    private double _lastCountdownAffinitySec = double.NegativeInfinity;

    public PetCompanionEngine(Func<double>? clockSec = null, Func<DateOnly>? todayProvider = null)
    {
        _clockSec = clockSec ?? (() => Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency);
        _todayProvider = todayProvider ?? (() => DateOnly.FromDateTime(DateTime.Now));
        _todayDate = _todayProvider();
        Array.Fill(_contextBubbleLastSec, double.NegativeInfinity);
    }

    /// <summary>持久化字段变更时的单调版本号（用于 PetCompanionStore 跳过重复落盘）。</summary>
    public long MutationVersion
    {
        get { lock (_gate) return _mutationVersion; }
    }

    /// <summary>持久化状态变化时触发（锁外调用，宿主可防抖落盘）。</summary>
    public event Action? StateChanged;

    /// <summary>导出当前持久化快照。</summary>
    public PetPersistedData ExportData()
    {
        lock (_gate)
        {
            EnsureTodayLocked();
            return new PetPersistedData
            {
                SchemaVersion = 1,
                Affinity = _affinity,
                TotalPets = _totalPets,
                TotalFeeds = _totalFeeds,
                TotalPlays = _totalPlays,
                TodayDate = _todayDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                TodayCompanionMinutes = _todayCompanionMinutes,
                TodayInteractions = _todayInteractions,
            };
        }
    }

    /// <summary>从持久化数据导入状态（跨日自动仅归零今日统计，保留永久亲密度与累计互动）。</summary>
    public void ImportData(PetPersistedData? data)
    {
        lock (_gate)
        {
            var today = _todayProvider();
            _todayDate = today;
            if (data is null)
            {
                _affinity = 0;
                _totalPets = 0;
                _totalFeeds = 0;
                _totalPlays = 0;
                _todayCompanionMinutes = 0;
                _todayInteractions = 0;
                _companionMinutesTowardsAffinity = 0;
                return;
            }

            var clean = data.SanitizeCopy();
            _affinity = clean.Affinity;
            _totalPets = clean.TotalPets;
            _totalFeeds = clean.TotalFeeds;
            _totalPlays = clean.TotalPlays;

            bool sameDay = DateOnly.TryParseExact(
                clean.TodayDate,
                "yyyy-MM-dd",
                CultureInfo.InvariantCulture,
                DateTimeStyles.None,
                out var savedDay) && savedDay == today;

            _todayCompanionMinutes = sameDay ? clean.TodayCompanionMinutes : 0;
            _todayInteractions = sameDay ? clean.TodayInteractions : 0;
            _companionMinutesTowardsAffinity = 0;
        }
    }

    /// <summary>触发一次手动互动或事件，更新连击/心情/节流亲密度/气泡并返回即时结果。</summary>
    public PetActionResult TriggerAction(PetActionKind kind, string? customHint = null)
    {
        bool changed = false;
        PetActionResult result;

        lock (_gate)
        {
            double now = _clockSec();
            if (EnsureTodayLocked()) changed = true;

            int oldLevel = PetCompanionCatalog.ComputeLevel(_affinity).Level;
            int delta = 0;
            string? emittedBubble = null;
            string? candidateBubble = string.IsNullOrWhiteSpace(customHint) ? null : customHint.Trim();

            switch (kind)
            {
                case PetActionKind.Poke:
                {
                    if (now - _lastPokeSec <= PokeComboWindowSec)
                        _pokeCombo = Math.Min(5, _pokeCombo + 1);
                    else
                        _pokeCombo = 1;
                    _lastPokeSec = now;
                    _lastInteractionSec = now;

                    _manualMood = _pokeCombo switch
                    {
                        1 => "surprise",
                        2 => "laugh",
                        3 => "love",
                        4 => "shy",
                        _ => "dizzy",
                    };
                    _manualBurstDurationSec = PokeBurstDurationSec;
                    _manualMoodUntilSec = now + PokeBurstDurationSec;

                    _todayInteractions++;
                    changed = true;

                    if (now - _lastPokeAffinitySec >= PokeAffinityCooldownSec)
                    {
                        _lastPokeAffinitySec = now;
                        delta = 1;
                    }

                    candidateBubble ??= _pokeCombo >= 5 ? "有点晕" : "好开心";
                    emittedBubble = TryEmitManualBubbleLocked(candidateBubble, now);
                    break;
                }

                case PetActionKind.PetStroke:
                {
                    _lastInteractionSec = now;
                    _manualMood = "purr";
                    _manualBurstDurationSec = ManualBurstDurationSec;
                    _manualMoodUntilSec = now + ManualBurstDurationSec;
                    _totalPets++;
                    _todayInteractions++;
                    changed = true;

                    if (now - _lastPetAffinitySec >= PetStrokeAffinityCooldownSec)
                    {
                        _lastPetAffinitySec = now;
                        delta = 2;
                    }

                    candidateBubble ??= "摸摸头 ♥";
                    emittedBubble = TryEmitManualBubbleLocked(candidateBubble, now);
                    break;
                }

                case PetActionKind.Feed:
                {
                    _lastInteractionSec = now;
                    _manualMood = "happy";
                    _manualBurstDurationSec = ManualBurstDurationSec;
                    _manualMoodUntilSec = now + ManualBurstDurationSec;
                    _totalFeeds++;
                    _todayInteractions++;
                    changed = true;

                    if (now - _lastFeedAffinitySec >= FeedAffinityCooldownSec)
                    {
                        _lastFeedAffinitySec = now;
                        delta = 5;
                    }

                    candidateBubble ??= "真好吃";
                    emittedBubble = TryEmitManualBubbleLocked(candidateBubble, now);
                    break;
                }

                case PetActionKind.Play:
                {
                    _lastInteractionSec = now;
                    _manualMood = "star";
                    _manualBurstDurationSec = ManualBurstDurationSec;
                    _manualMoodUntilSec = now + ManualBurstDurationSec;
                    _totalPlays++;
                    _todayInteractions++;
                    changed = true;

                    if (now - _lastPlayAffinitySec >= PlayAffinityCooldownSec)
                    {
                        _lastPlayAffinitySec = now;
                        delta = 4;
                    }

                    candidateBubble ??= "好开心";
                    emittedBubble = TryEmitManualBubbleLocked(candidateBubble, now);
                    break;
                }

                case PetActionKind.CountdownDone:
                {
                    if (now - _lastCountdownAffinitySec >= CountdownDoneAffinityCooldownSec)
                    {
                        _lastCountdownAffinitySec = now;
                        delta = 8;
                    }

                    if (_contextReactEnabled)
                    {
                        _celebrateUntilSec = Math.Max(_celebrateUntilSec, now + CelebrateDurationSec);
                        candidateBubble ??= "完成!";
                        emittedBubble = TryEmitContextBubbleLocked(SlotCountdownDone, candidateBubble, now, bubbleEnabled: true);
                    }
                    break;
                }

                case PetActionKind.ClipboardCopy:
                {
                    if (_contextReactEnabled)
                    {
                        _peekUntilSec = Math.Max(_peekUntilSec, now + PeekDurationSec);
                        candidateBubble ??= "复制啦";
                        emittedBubble = TryEmitManualBubbleLocked(candidateBubble, now);
                    }
                    break;
                }

                case PetActionKind.ImeSwitch:
                {
                    if (_contextReactEnabled)
                    {
                        _peekUntilSec = Math.Max(_peekUntilSec, now + PeekDurationSec);
                        if (!string.IsNullOrEmpty(candidateBubble))
                            emittedBubble = TryEmitManualBubbleLocked(candidateBubble, now);
                    }
                    break;
                }

                case PetActionKind.BatteryPlugged:
                {
                    if (_contextReactEnabled)
                    {
                        _chargingUntilSec = Math.Max(_chargingUntilSec, now + ChargingDurationSec);
                        candidateBubble ??= "充电中 ⚡";
                        emittedBubble = TryEmitContextBubbleLocked(SlotCharging, candidateBubble, now, bubbleEnabled: true);
                    }
                    break;
                }
            }

            if (delta > 0)
            {
                _affinity += delta;
                changed = true;
            }

            if (changed) _mutationVersion++;

            int newLevel = PetCompanionCatalog.ComputeLevel(_affinity).Level;
            result = new PetActionResult(
                AffinityGained: delta > 0,
                Delta: delta,
                LeveledUp: newLevel > oldLevel,
                NewLevel: newLevel,
                BubbleText: emittedBubble);
        }

        if (changed) StateChanged?.Invoke();
        return result;
    }

    /// <summary>
    /// 消费一帧系统情境快照，检测边沿切换、按分钟累加陪伴时长并返回最新不可变宠物快照。
    /// </summary>
    public PetStateSnapshot UpdateContext(
        in PetContextInput input,
        bool contextReactEnabled,
        bool bubbleEnabled,
        string configuredAccessory)
    {
        bool changed = false;
        PetStateSnapshot snapshot;

        lock (_gate)
        {
            double now = _clockSec();
            if (EnsureTodayLocked()) changed = true;

            _contextReactEnabled = contextReactEnabled;

            // 累加今日陪伴时长（每 1 分钟计入 TodayCompanionMinutes，每满 5 分钟温和 +1 亲密度）
            if (!double.IsNegativeInfinity(_lastContextTickSec))
            {
                double dt = now - _lastContextTickSec;
                if (dt > 0.0)
                {
                    // 单步上限 120s，避免系统休眠唤醒瞬间误计长时间陪伴
                    _companionAccumSec += Math.Min(dt, 120.0);
                    while (_companionAccumSec >= 60.0)
                    {
                        _companionAccumSec -= 60.0;
                        _todayCompanionMinutes++;
                        _companionMinutesTowardsAffinity++;
                        if (_companionMinutesTowardsAffinity >= 5)
                        {
                            _companionMinutesTowardsAffinity -= 5;
                            _affinity++;
                        }
                        changed = true;
                    }
                }
            }
            _lastContextTickSec = now;

            if (_hasPrevContext && contextReactEnabled)
            {
                // 1) 倒计时完工边沿
                if (!_lastContext.IsCountdownFinished && input.IsCountdownFinished)
                {
                    _celebrateUntilSec = Math.Max(_celebrateUntilSec, now + CelebrateDurationSec);
                    if (now - _lastCountdownAffinitySec >= CountdownDoneAffinityCooldownSec)
                    {
                        _lastCountdownAffinitySec = now;
                        _affinity += 8;
                        changed = true;
                    }
                    TryEmitContextBubbleLocked(SlotCountdownDone, "完成!", now, bubbleEnabled);
                }

                // 2) 高温跨阈值边沿
                bool prevHot = _lastContext.CpuTemp is double pt && pt >= HighCpuTempThreshold;
                bool curHot = input.CpuTemp is double ct && ct >= HighCpuTempThreshold;
                if (!prevHot && curHot)
                    TryEmitContextBubbleLocked(SlotHot, "好烫!", now, bubbleEnabled);

                // 3) 磁盘高负载边沿
                if (_lastContext.DiskActive < HighDiskActiveThreshold && input.DiskActive >= HighDiskActiveThreshold)
                    TryEmitContextBubbleLocked(SlotDizzy, "有点晕", now, bubbleEnabled);

                // 4) 低电量告警边沿
                bool prevLowBatt = _lastContext.BatteryPercent is int pb && pb <= LowBatteryThreshold && !_lastContext.IsBatteryCharging;
                bool curLowBatt = input.BatteryPercent is int cb && cb <= LowBatteryThreshold && !input.IsBatteryCharging;
                if (!prevLowBatt && curLowBatt)
                    TryEmitContextBubbleLocked(SlotLowBattery, "电量告急", now, bubbleEnabled);

                // 5) 插电充电边沿
                if (!_lastContext.IsBatteryCharging && input.IsBatteryCharging)
                {
                    _chargingUntilSec = Math.Max(_chargingUntilSec, now + ChargingDurationSec);
                    TryEmitContextBubbleLocked(SlotCharging, "充电中 ⚡", now, bubbleEnabled);
                }

                // 6) 倒计时开始专注边沿
                if (!_lastContext.IsCountdownRunning && input.IsCountdownRunning)
                    TryEmitContextBubbleLocked(SlotFocus, "专注中", now, bubbleEnabled);

                // 7) 媒体开始播放边沿
                if (!_lastContext.IsMediaPlaying && input.IsMediaPlaying)
                    TryEmitContextBubbleLocked(SlotMusic, "♪", now, bubbleEnabled);

                // 8) 深夜进入困倦边沿
                bool prevLate = IsLateNightHour(_lastContext.HourOfDay);
                bool curLate = IsLateNightHour(input.HourOfDay);
                if (!prevLate && curLate && now - _lastInteractionSec > LateNightIdleThresholdSec)
                    TryEmitContextBubbleLocked(SlotSleepy, "晚安 zZ", now, bubbleEnabled);
            }

            _lastContext = input;
            _hasPrevContext = true;

            if (changed) _mutationVersion++;
            snapshot = BuildSnapshotLocked(now, bubbleEnabled, configuredAccessory);
        }

        if (changed) StateChanged?.Invoke();
        return snapshot;
    }

    /// <summary>获取当前不可变状态快照（热路径零堆分配）。</summary>
    public PetStateSnapshot GetSnapshot(bool bubbleEnabled, string configuredAccessory)
    {
        lock (_gate)
        {
            double now = _clockSec();
            return BuildSnapshotLocked(now, bubbleEnabled, configuredAccessory);
        }
    }

    private PetStateSnapshot BuildSnapshotLocked(double now, bool bubbleEnabled, string configuredAccessory)
    {
        var (level, progress, span, isMax) = PetCompanionCatalog.ComputeLevel(_affinity);
        string effectiveMood = ResolveMoodLocked(now);
        string effectiveAccessory = ResolveAccessoryLocked(configuredAccessory, level, effectiveMood);

        PetBubbleSnapshot bubble;
        if (bubbleEnabled && !string.IsNullOrEmpty(_bubbleText) && _bubbleUntilSec > now)
        {
            bubble = new PetBubbleSnapshot(_bubbleText, _bubbleUntilSec - now, true);
        }
        else
        {
            bubble = new PetBubbleSnapshot("", 0.0, false);
        }

        int activeCombo = (now - _lastPokeSec <= PokeComboWindowSec) ? _pokeCombo : 0;

        double purrIntensity = (_manualMood == "purr" && _manualMoodUntilSec > now)
            ? Math.Clamp((_manualMoodUntilSec - now) / Math.Max(0.1, _manualBurstDurationSec), 0.0, 1.0)
            : 0.0;

        double celebrateIntensity = !_contextReactEnabled
            ? 0.0
            : (_celebrateUntilSec > now
                ? Math.Clamp((_celebrateUntilSec - now) / CelebrateDurationSec, 0.0, 1.0)
                : (_lastContext.IsCountdownFinished ? 1.0 : 0.0));

        double peekIntensity = (_contextReactEnabled && _peekUntilSec > now)
            ? Math.Clamp((_peekUntilSec - now) / PeekDurationSec, 0.0, 1.0)
            : 0.0;

        return new PetStateSnapshot(
            Affinity: _affinity,
            Level: level,
            LevelProgress: progress,
            LevelSpan: span,
            IsMaxLevel: isMax,
            TotalPets: _totalPets,
            TotalFeeds: _totalFeeds,
            TotalPlays: _totalPlays,
            TodayCompanionMinutes: _todayCompanionMinutes,
            TodayInteractions: _todayInteractions,
            EffectiveMood: effectiveMood,
            EffectiveAccessory: effectiveAccessory,
            Bubble: bubble,
            PokeCombo: activeCombo,
            PurrIntensity: purrIntensity,
            CelebrateIntensity: celebrateIntensity,
            PeekIntensity: peekIntensity);
    }

    private string ResolveMoodLocked(double now)
    {
        // 1. 手动互动反馈（最高优先级）
        if (_manualMoodUntilSec > now)
            return _manualMood;

        if (!_contextReactEnabled)
            return "default";

        // 2. 倒计时完成庆祝（3.5s 脉冲或保持完成态）
        if (_celebrateUntilSec > now || _lastContext.IsCountdownFinished)
            return "celebrate";

        // 3. 高温流汗 / 磁盘满载晕眩
        if (_lastContext.CpuTemp is double t && t >= HighCpuTempThreshold)
            return "hot";
        if (_lastContext.DiskActive >= HighDiskActiveThreshold)
            return "dizzy";

        // 4. 低电量虚弱（<=20% 且未插电）
        if (_lastContext.BatteryPercent is int pct && pct <= LowBatteryThreshold && !_lastContext.IsBatteryCharging)
            return "low_battery";

        // 5. 插电充电瞬态（2.2s）
        if (_chargingUntilSec > now)
            return "charging";

        // 6. 剪贴板复制 / 输入法切换探头瞬态（1.2s）
        if (_peekUntilSec > now)
            return "peek";

        // 7. 倒计时专注
        if (_lastContext.IsCountdownRunning)
            return "focus";

        // 8. 媒体播放律动
        if (_lastContext.IsMediaPlaying)
            return "music";

        // 9. 深夜困倦（23:00-05:59 且空闲 > 30s）
        if (_hasPrevContext && IsLateNightHour(_lastContext.HourOfDay)
            && now - _lastInteractionSec > LateNightIdleThresholdSec)
        {
            return "sleepy";
        }

        // 10. 默认待机
        return "default";
    }

    private string ResolveAccessoryLocked(string? configuredAccessory, int level, string effectiveMood)
    {
        if (string.IsNullOrWhiteSpace(configuredAccessory)
            || string.Equals(configuredAccessory, "none", StringComparison.OrdinalIgnoreCase))
        {
            return "none";
        }

        if (string.Equals(configuredAccessory, "auto", StringComparison.OrdinalIgnoreCase))
        {
            if (effectiveMood == "celebrate" && PetCompanionCatalog.IsAccessoryUnlocked("crown", level))
                return "crown";
            if (_lastContext.IsMediaPlaying)
                return "headphones";
            if (_lastContext.IsCountdownRunning)
                return PetCompanionCatalog.IsAccessoryUnlocked("halo", level) ? "halo" : "sprout";
            return "none";
        }

        if (PetCompanionCatalog.TryGetAccessory(configuredAccessory, out var info)
            && level >= info.UnlockLevel)
        {
            return info.Id;
        }

        return "none";
    }

    private string? TryEmitManualBubbleLocked(string text, double now)
    {
        if (string.IsNullOrEmpty(text)) return null;
        if (text == _bubbleText && now - _lastManualBubbleSec < ManualSameBubbleCooldownSec)
            return null;

        _bubbleText = text;
        _bubbleUntilSec = now + BubbleDurationSec;
        _lastManualBubbleSec = now;
        return text;
    }

    private string? TryEmitContextBubbleLocked(int slot, string text, double now, bool bubbleEnabled)
    {
        if (!bubbleEnabled || string.IsNullOrEmpty(text)) return null;
        if (now - _contextBubbleLastSec[slot] < ContextBubbleCooldownSec)
            return null;

        _contextBubbleLastSec[slot] = now;
        _bubbleText = text;
        _bubbleUntilSec = now + BubbleDurationSec;
        return text;
    }

    private bool EnsureTodayLocked()
    {
        var today = _todayProvider();
        if (today == _todayDate) return false;
        _todayDate = today;
        _todayCompanionMinutes = 0;
        _todayInteractions = 0;
        return true;
    }

    private static bool IsLateNightHour(int hourOfDay)
    {
        int h = ((hourOfDay % 24) + 24) % 24;
        return h >= 23 || h < 6;
    }
}

/// <summary>
/// 虚拟宠物本地持久化存储（pet.json）：
/// - 存放于 Windows <c>%LOCALAPPDATA%\MyIsland\pet.json</c> / macOS <c>~/Library/Application Support/MyIsland/pet.json</c>；
/// - 提供 <see cref="DirectoryOverride"/> 严格隔离测试目录；
/// - 256 KB 文件硬上限、损坏/空文件/符号链接静默回退默认 Lv.1；
/// - <see cref="SemaphoreSlim"/> 串行写盘 + 单调版本号防乱序回滚 + 唯一 <c>pet.json.tmp.&lt;pid&gt;.&lt;guid&gt;</c> 原子替换 + 退出 <see cref="FlushAndSave(int)"/>。
/// </summary>
public sealed class PetCompanionStore : IDisposable
{
    public const long MaxJsonFileBytes = 256L * 1024;
    private const string FileName = "pet.json";

    private static readonly JsonSerializerOptions WriteJsonOpts = new() { WriteIndented = true };

    /// <summary>测试隔离钩子：覆盖落盘目录，严禁污染真实用户配置。</summary>
    public static string? DirectoryOverride { get; set; }

    private readonly string _storeDir;
    private readonly SemaphoreSlim _saveGate = new(1, 1);
    private readonly object _stateGate = new();

    private PetPersistedData? _latestData;
    private long _latestVersion;
    private long _savedVersion = -1;
    private volatile bool _disposed;

    public PetCompanionStore(string? directory = null)
    {
        _storeDir = string.IsNullOrWhiteSpace(directory) ? DefaultDirectory() : directory!;
    }

    public string FilePath => Path.Combine(_storeDir, FileName);

    public static string DefaultDirectory()
    {
        if (!string.IsNullOrWhiteSpace(DirectoryOverride))
            return DirectoryOverride!;

        if (OperatingSystem.IsMacOS())
        {
            string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (!string.IsNullOrWhiteSpace(home))
                return Path.Combine(home, "Library", "Application Support", "MyIsland");
        }

        string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrWhiteSpace(local)) local = Path.GetTempPath();
        return Path.Combine(local, "MyIsland");
    }

    public static string GetStorageFilePath() => Path.Combine(DefaultDirectory(), FileName);

    /// <summary>读取 pet.json；缺失、空文件、损坏、符号链接或超过 256 KB 时静默返回干净的 Lv.1 默认状态。</summary>
    public PetPersistedData Load()
    {
        bool entered = false;
        try
        {
            if (_disposed) return PetPersistedData.CreateDefault();
            entered = _saveGate.Wait(Timeout.Infinite);

            var fi = new FileInfo(FilePath);
            if (!fi.Exists || (fi.Attributes & FileAttributes.ReparsePoint) != 0)
                return PetPersistedData.CreateDefault();
            if (fi.Length <= 0 || fi.Length > MaxJsonFileBytes)
                return PetPersistedData.CreateDefault();

            string json = File.ReadAllText(fi.FullName, Encoding.UTF8);
            if (string.IsNullOrWhiteSpace(json))
                return PetPersistedData.CreateDefault();

            var parsed = JsonSerializer.Deserialize<PetPersistedData>(json);
            if (parsed is null)
                return PetPersistedData.CreateDefault();

            return parsed.SanitizeCopy();
        }
        catch
        {
            return PetPersistedData.CreateDefault();
        }
        finally
        {
            if (entered)
            {
                try { _saveGate.Release(); } catch (ObjectDisposedException) { }
            }
        }
    }

    /// <summary>加载磁盘数据并导入指定引擎。</summary>
    public void LoadInto(PetCompanionEngine engine)
    {
        if (engine is null) return;
        engine.ImportData(Load());
    }

    /// <summary>将引擎当前快照排队并原子落盘。</summary>
    public bool Save(PetCompanionEngine engine)
    {
        if (engine is null) return false;
        return Save(engine.ExportData());
    }

    /// <summary>将指定数据以单调版本号 + 原子替换落盘。</summary>
    public bool Save(PetPersistedData data)
    {
        if (data is null || _disposed) return false;
        EnqueueSnapshot(data);
        return FlushCore(Timeout.Infinite);
    }

    /// <summary>异步将引擎最新快照串行落盘（高并发安全，绝不乱序回滚旧快照）。</summary>
    public Task<bool> SaveAsync(PetCompanionEngine engine)
    {
        if (engine is null || _disposed) return Task.FromResult(false);
        EnqueueSnapshot(engine.ExportData());
        return Task.Run(() => FlushCore(Timeout.Infinite));
    }

    /// <summary>退出前同步等待在途写入完成并确保最新快照已落盘。</summary>
    public bool FlushAndSave(int timeoutMs = 2000)
        => FlushCore(timeoutMs);

    /// <summary>退出前捕获引擎最终状态并同步等待落盘完成。</summary>
    public bool FlushAndSave(PetCompanionEngine engine, int timeoutMs = 2000)
    {
        if (engine is null || _disposed) return false;
        EnqueueSnapshot(engine.ExportData());
        return FlushCore(timeoutMs);
    }

    private void EnqueueSnapshot(PetPersistedData data)
    {
        var copy = data.SanitizeCopy();
        lock (_stateGate)
        {
            _latestData = copy;
            _latestVersion++;
        }
    }

    private bool FlushCore(int timeoutMs)
    {
        bool entered = false;
        try
        {
            if (_disposed) return false;
            entered = _saveGate.Wait(timeoutMs);
            if (!entered) return false;

            PetPersistedData? snap;
            long snapVer;
            bool alreadySaved;
            lock (_stateGate)
            {
                snap = _latestData;
                snapVer = _latestVersion;
                alreadySaved = snap is null || snapVer <= _savedVersion;
            }

            if (snap is null) return true;
            if (alreadySaved && File.Exists(FilePath)) return true;

            Directory.CreateDirectory(_storeDir);
            SetOwnerOnlyPermissions(_storeDir, isDir: true);

            string json = JsonSerializer.Serialize(snap, WriteJsonOpts);
            if (Encoding.UTF8.GetByteCount(json) > MaxJsonFileBytes)
                return false;

            string tmp = $"{FilePath}.tmp.{Environment.ProcessId}.{Guid.NewGuid():N}";
            try
            {
                File.WriteAllText(tmp, json, Encoding.UTF8);
                SetOwnerOnlyPermissions(tmp, isDir: false);
                File.Move(tmp, FilePath, overwrite: true);
            }
            finally
            {
                TryDeleteFile(tmp);
            }

            SweepStaleTempFiles(_storeDir);

            lock (_stateGate)
            {
                if (snapVer > _savedVersion)
                    _savedVersion = snapVer;
            }
            return true;
        }
        catch (ObjectDisposedException)
        {
            return false;
        }
        catch
        {
            return false;
        }
        finally
        {
            if (entered)
            {
                try { _saveGate.Release(); } catch (ObjectDisposedException) { }
            }
        }
    }

    private static void SweepStaleTempFiles(string dir)
    {
        try
        {
            if (!Directory.Exists(dir)) return;
            foreach (string tmp in Directory.EnumerateFiles(dir, $"{FileName}.tmp.*"))
                TryDeleteFile(tmp);
        }
        catch { }
    }

    private static void SetOwnerOnlyPermissions(string path, bool isDir)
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

    private static void TryDeleteFile(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); }
        catch { }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { _saveGate.Dispose(); } catch { }
    }
}
