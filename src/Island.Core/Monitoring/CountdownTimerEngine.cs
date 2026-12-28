namespace Island.Core.Monitoring;

/// <summary>倒计时 / 番茄钟状态机四态。</summary>
public enum CountdownState
{
    Idle = 0,
    Running = 1,
    Paused = 2,
    Finished = 3,
}

/// <summary>倒计时引擎单次轮询 / 查询的不可变快照。</summary>
public readonly record struct CountdownSnapshot(
    CountdownState State,
    TimeSpan TotalDuration,
    TimeSpan Remaining,
    TimeSpan LastPresetDuration,
    double Progress,
    bool JustFinished)
{
    /// <summary>是否处于运行或暂停态（Idle 严格为 false，保证空闲时胶囊零占位）。</summary>
    public bool IsActive => State is CountdownState.Running or CountdownState.Paused;
    public bool IsRunning => State == CountdownState.Running;
    public bool IsPaused => State == CountdownState.Paused;
    public bool IsFinished => State == CountdownState.Finished;

    /// <summary>格式化剩余时间（不足 1 小时为 mm:ss，满 1 小时为 h:mm:ss）。</summary>
    public string FormattedRemaining => CountdownTimerEngine.FormatDuration(Remaining);
}

/// <summary>
/// 线程安全、无睡眠确定性倒计时 / 番茄钟纯状态机（Windows / macOS 共用，零 UI 依赖）。
/// 支持注入 <c>tickMsProvider</c> 用于单元测试；记录 <see cref="LastPresetDuration"/> 供一键「再来一次」；
/// <see cref="PollTick"/> 仅在首次归零时返回 <c>JustFinished = true</c>，绝不重复触发到期事件。
/// </summary>
public sealed class CountdownTimerEngine
{
    public const int MinPresetMinutes = 1;
    public const int MaxPresetMinutes = 180;

    public static readonly int[] DefaultPresetMinutes = { 5, 15, 25, 45 };
    public static readonly TimeSpan DefaultPresetDuration = TimeSpan.FromMinutes(25);
    public static readonly TimeSpan MaxDuration = TimeSpan.FromMinutes(MaxPresetMinutes);

    private readonly object _gate = new();
    private readonly Func<long> _nowMs;

    private CountdownState _state = CountdownState.Idle;
    private TimeSpan _totalDuration = TimeSpan.Zero;
    private TimeSpan _lastPresetDuration;
    private long _remainingMs;
    private long _anchorMs;
    private bool _finishNotified;

    public CountdownTimerEngine(Func<long>? tickMsProvider = null, TimeSpan? defaultPreset = null)
    {
        _nowMs = tickMsProvider ?? (() => Environment.TickCount64);
        _lastPresetDuration = ClampValidPreset(defaultPreset ?? DefaultPresetDuration);
    }

    public CountdownState State
    {
        get { lock (_gate) return PeekStateLocked(_nowMs()).State; }
    }

    public TimeSpan LastPresetDuration
    {
        get { lock (_gate) return _lastPresetDuration; }
    }

    /// <summary>设置上次预设时长（不启动计时，用于启动时从 Settings.LastTimerMinutes 还原）。</summary>
    public bool SetLastPreset(TimeSpan duration)
    {
        if (duration <= TimeSpan.Zero) return false;
        lock (_gate)
        {
            _lastPresetDuration = ClampValidPreset(duration);
            return true;
        }
    }

    public bool SetLastPresetMinutes(int minutes)
    {
        if (minutes <= 0) return false;
        return SetLastPreset(TimeSpan.FromMinutes(Math.Clamp(minutes, MinPresetMinutes, MaxPresetMinutes)));
    }

    /// <summary>按指定时长启动倒计时（自动记录为 LastPresetDuration）。非正时长返回 false。</summary>
    public bool Start(TimeSpan duration)
    {
        if (duration <= TimeSpan.Zero) return false;
        TimeSpan clamped = ClampValidPreset(duration);
        long ms = Math.Max(1L, (long)Math.Round(clamped.TotalMilliseconds));

        lock (_gate)
        {
            _state = CountdownState.Running;
            _totalDuration = clamped;
            _lastPresetDuration = clamped;
            _remainingMs = ms;
            _anchorMs = _nowMs();
            _finishNotified = false;
            return true;
        }
    }

    /// <summary>按分钟数启动倒计时（超上限自动钳制到 180 分钟，非正数返回 false）。</summary>
    public bool StartMinutes(int minutes)
    {
        if (minutes <= 0) return false;
        int clamped = Math.Clamp(minutes, MinPresetMinutes, MaxPresetMinutes);
        return Start(TimeSpan.FromMinutes(clamped));
    }

    /// <summary>暂停运行中的倒计时；若调用瞬间已归零则转为 Finished 并返回 false。</summary>
    public bool Pause()
    {
        lock (_gate)
        {
            if (_state != CountdownState.Running)
                return false;

            long elapsed = Math.Max(0L, _nowMs() - _anchorMs);
            long rem = _remainingMs - elapsed;
            if (rem <= 0)
            {
                _remainingMs = 0;
                _state = CountdownState.Finished;
                return false;
            }

            _remainingMs = rem;
            _state = CountdownState.Paused;
            return true;
        }
    }

    /// <summary>恢复已暂停的倒计时。</summary>
    public bool Resume()
    {
        lock (_gate)
        {
            if (_state != CountdownState.Paused || _remainingMs <= 0)
                return false;

            _anchorMs = _nowMs();
            _state = CountdownState.Running;
            return true;
        }
    }

    /// <summary>在 Running 与 Paused 之间切换；其他状态无操作并返回 false。</summary>
    public bool TogglePauseResume()
    {
        lock (_gate)
        {
            if (_state == CountdownState.Running) return Pause();
            if (_state == CountdownState.Paused) return Resume();
            return false;
        }
    }

    /// <summary>复位回 Idle（保留 LastPresetDuration 供随时重启）。</summary>
    public CountdownSnapshot Reset()
    {
        lock (_gate)
        {
            _state = CountdownState.Idle;
            _totalDuration = TimeSpan.Zero;
            _remainingMs = 0;
            _finishNotified = false;
            return new CountdownSnapshot(
                State: CountdownState.Idle,
                TotalDuration: TimeSpan.Zero,
                Remaining: TimeSpan.Zero,
                LastPresetDuration: _lastPresetDuration,
                Progress: 0.0,
                JustFinished: false);
        }
    }

    /// <summary>到期后点击「知道了」确认并复位回 Idle。</summary>
    public CountdownSnapshot Acknowledge() => Reset();

    /// <summary>按上次预设时长一键「再来一次」。</summary>
    public CountdownSnapshot RestartLast()
    {
        lock (_gate)
        {
            TimeSpan preset = ClampValidPreset(_lastPresetDuration);
            long ms = Math.Max(1L, (long)Math.Round(preset.TotalMilliseconds));
            _state = CountdownState.Running;
            _totalDuration = preset;
            _lastPresetDuration = preset;
            _remainingMs = ms;
            _anchorMs = _nowMs();
            _finishNotified = false;

            return new CountdownSnapshot(
                State: CountdownState.Running,
                TotalDuration: _totalDuration,
                Remaining: _totalDuration,
                LastPresetDuration: _lastPresetDuration,
                Progress: 0.0,
                JustFinished: false);
        }
    }

    /// <summary>
    /// 推进并轮询当前状态。仅在倒计时首次归零时返回 <c>JustFinished = true</c>，
    /// 后续继续调用 <see cref="PollTick"/> 保持 <c>State = Finished</c> 且 <c>JustFinished = false</c>。
    /// </summary>
    public CountdownSnapshot PollTick()
    {
        lock (_gate)
        {
            long now = _nowMs();
            if (_state == CountdownState.Running)
            {
                long elapsed = Math.Max(0L, now - _anchorMs);
                long rem = _remainingMs - elapsed;
                if (rem <= 0)
                {
                    _remainingMs = 0;
                    _state = CountdownState.Finished;
                    bool justFinished = !_finishNotified;
                    _finishNotified = true;
                    return new CountdownSnapshot(
                        State: CountdownState.Finished,
                        TotalDuration: _totalDuration,
                        Remaining: TimeSpan.Zero,
                        LastPresetDuration: _lastPresetDuration,
                        Progress: 1.0,
                        JustFinished: justFinished);
                }

                return new CountdownSnapshot(
                    State: CountdownState.Running,
                    TotalDuration: _totalDuration,
                    Remaining: TimeSpan.FromMilliseconds(rem),
                    LastPresetDuration: _lastPresetDuration,
                    Progress: ComputeProgress(_totalDuration, rem),
                    JustFinished: false);
            }

            if (_state == CountdownState.Finished)
            {
                bool justFinished = !_finishNotified;
                _finishNotified = true;
                return new CountdownSnapshot(
                    State: CountdownState.Finished,
                    TotalDuration: _totalDuration,
                    Remaining: TimeSpan.Zero,
                    LastPresetDuration: _lastPresetDuration,
                    Progress: 1.0,
                    JustFinished: justFinished);
            }

            if (_state == CountdownState.Paused)
            {
                return new CountdownSnapshot(
                    State: CountdownState.Paused,
                    TotalDuration: _totalDuration,
                    Remaining: TimeSpan.FromMilliseconds(_remainingMs),
                    LastPresetDuration: _lastPresetDuration,
                    Progress: ComputeProgress(_totalDuration, _remainingMs),
                    JustFinished: false);
            }

            return new CountdownSnapshot(
                State: CountdownState.Idle,
                TotalDuration: TimeSpan.Zero,
                Remaining: TimeSpan.Zero,
                LastPresetDuration: _lastPresetDuration,
                Progress: 0.0,
                JustFinished: false);
        }
    }

    /// <summary>
    /// 只读查看当前快照（不消费 <c>JustFinished</c> 标志，适合渲染线程随时读取）。
    /// </summary>
    public CountdownSnapshot GetSnapshot()
    {
        lock (_gate)
            return PeekStateLocked(_nowMs());
    }

    /// <summary>
    /// 格式化剩余时长：正值向上取整到整秒（避免剩余 0.4 秒提前显示 00:00）；
    /// 不足 1 小时返回 <c>mm:ss</c>，满 1 小时返回 <c>h:mm:ss</c>。
    /// </summary>
    public static string FormatDuration(TimeSpan remaining)
    {
        if (remaining <= TimeSpan.Zero) return "00:00";
        long totalSeconds = (long)Math.Ceiling(remaining.TotalSeconds);
        long hours = totalSeconds / 3600;
        long minutes = (totalSeconds % 3600) / 60;
        long seconds = totalSeconds % 60;
        return hours > 0
            ? $"{hours}:{minutes:D2}:{seconds:D2}"
            : $"{minutes:D2}:{seconds:D2}";
    }

    private CountdownSnapshot PeekStateLocked(long now)
    {
        if (_state == CountdownState.Running)
        {
            long elapsed = Math.Max(0L, now - _anchorMs);
            long rem = _remainingMs - elapsed;
            if (rem <= 0)
            {
                return new CountdownSnapshot(
                    State: CountdownState.Finished,
                    TotalDuration: _totalDuration,
                    Remaining: TimeSpan.Zero,
                    LastPresetDuration: _lastPresetDuration,
                    Progress: 1.0,
                    JustFinished: false);
            }
            return new CountdownSnapshot(
                State: CountdownState.Running,
                TotalDuration: _totalDuration,
                Remaining: TimeSpan.FromMilliseconds(rem),
                LastPresetDuration: _lastPresetDuration,
                Progress: ComputeProgress(_totalDuration, rem),
                JustFinished: false);
        }

        if (_state == CountdownState.Paused)
        {
            return new CountdownSnapshot(
                State: CountdownState.Paused,
                TotalDuration: _totalDuration,
                Remaining: TimeSpan.FromMilliseconds(_remainingMs),
                LastPresetDuration: _lastPresetDuration,
                Progress: ComputeProgress(_totalDuration, _remainingMs),
                JustFinished: false);
        }

        if (_state == CountdownState.Finished)
        {
            return new CountdownSnapshot(
                State: CountdownState.Finished,
                TotalDuration: _totalDuration,
                Remaining: TimeSpan.Zero,
                LastPresetDuration: _lastPresetDuration,
                Progress: 1.0,
                JustFinished: false);
        }

        return new CountdownSnapshot(
            State: CountdownState.Idle,
            TotalDuration: TimeSpan.Zero,
            Remaining: TimeSpan.Zero,
            LastPresetDuration: _lastPresetDuration,
            Progress: 0.0,
            JustFinished: false);
    }

    private static double ComputeProgress(TimeSpan total, long remainingMs)
    {
        double totalMs = total.TotalMilliseconds;
        if (totalMs <= 0) return 0.0;
        return Math.Clamp(1.0 - (remainingMs / totalMs), 0.0, 1.0);
    }

    private static TimeSpan ClampValidPreset(TimeSpan duration)
    {
        if (duration <= TimeSpan.Zero) return DefaultPresetDuration;
        if (duration > MaxDuration) return MaxDuration;
        return duration;
    }
}
