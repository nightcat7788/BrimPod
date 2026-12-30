using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;

namespace Island.Core.Monitoring;

/// <summary>单次采样中某张物理网卡的流量增量与元信息。</summary>
public readonly record struct AdapterTrafficDelta(
    string Id,
    string Name,
    string Kind, // "wifi" | "ethernet" | "other"
    bool IsUp,
    long DeltaDown,
    long DeltaUp);

/// <summary>
/// 跨平台线程安全网络流量持久化账本：
/// - 存放于 Windows <c>%LOCALAPPDATA%/MyIsland/traffic.json</c> / macOS <c>~/Library/Application Support/MyIsland/traffic.json</c>；
/// - 自动平滑迁移旧版 v1 <c>{"date":"yyyy-MM-dd","down":...,"up":...}</c>；
/// - 保留最近 60 天按日记录、物理网卡日分项与当日峰值速率，快照产出最近 30 个连续自然日（升序补零）、7日/30日汇总与网卡分项；
/// - 30 秒节流 + <c>*.tmp.&lt;pid&gt;</c> 原子落盘，<see cref="Reset"/> 立即清零并落盘。
/// </summary>
public sealed class NetworkTrafficLedger
{
    public const int RetentionDays = 60;
    public const int HistoryWindowDays = 30;
    public const long SaveIntervalMs = 30_000;
    private const int CurrentSchemaVersion = 2;

    /// <summary>测试隔离钩子：覆盖落盘目录，避免污染真实用户 <c>traffic.json</c>。</summary>
    public static string? DirectoryOverride { get; set; }

    private sealed class AdapterDayBucket
    {
        public string Name = "";
        public string Kind = "other";
        public long Down;
        public long Up;
    }

    private sealed class DayBucket
    {
        public long Down;
        public long Up;
        public double PeakDown;
        public double PeakUp;
        public readonly Dictionary<string, AdapterDayBucket> Adapters = new(StringComparer.Ordinal);
    }

    private sealed class AdapterSessionState
    {
        public string Name = "";
        public string Kind = "other";
        public bool IsUp;
        public long SessionDown;
        public long SessionUp;
    }

    private readonly object _gate = new();
    private readonly Func<DateTime> _clock;
    private readonly Func<long> _tickProvider;
    private readonly Dictionary<string, DayBucket> _days = new(StringComparer.Ordinal);
    private readonly Dictionary<string, AdapterSessionState> _adapterStates = new(StringComparer.Ordinal);
    private readonly HashSet<string> _seenAdapterIds = new(StringComparer.Ordinal);

    private long _sessionDown;
    private long _sessionUp;
    private DateTime _lastDate;
    private DateTime _latestClockDate;
    private long _lastSaveTick;
    private bool _loaded;
    private bool _dirty;

    public NetworkTrafficLedger(Func<DateTime>? clock = null, Func<long>? tickProvider = null)
    {
        _clock = clock ?? (() => DateTime.Now);
        _tickProvider = tickProvider ?? (() => Environment.TickCount64);
        _lastDate = _clock().Date;
        _latestClockDate = _lastDate;
    }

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

    public static string GetStorageFilePath() => Path.Combine(DefaultDirectory(), "traffic.json");

    /// <summary>从磁盘加载历史账本（自动兼容并迁移旧版 v1 单日 JSON；损坏文件静默降级）。</summary>
    public void Load()
    {
        lock (_gate)
        {
            string path = GetStorageFilePath();
            DateTime today = _clock().Date;
            _lastDate = today;
            try
            {
                if (File.Exists(path))
                {
                    string json = File.ReadAllText(path, Encoding.UTF8);
                    ParseJsonLocked(json);
                }
            }
            catch
            {
                // 损坏或暂不可读文件不阻断采样器启动，保持当前内存状态
            }
            finally
            {
                PruneOldDaysLocked(today);
                _loaded = true;
            }
        }
    }

    /// <summary>记入一轮采样增量、瞬时速率（用于更新今日峰值）与各物理网卡增量，并按 30s 节流原子落盘。</summary>
    public void Record(
        long deltaDown,
        long deltaUp,
        double downSpeed,
        double upSpeed,
        IReadOnlyList<AdapterTrafficDelta>? adapters = null)
    {
        long dDown = Math.Max(0, deltaDown);
        long dUp = Math.Max(0, deltaUp);
        double sDown = SanitizeSpeed(downSpeed);
        double sUp = SanitizeSpeed(upSpeed);

        lock (_gate)
        {
            DateTime today = _clock().Date;
            if (today != _lastDate)
            {
                _lastDate = today;
                PruneOldDaysLocked(today);
            }

            _sessionDown += dDown;
            _sessionUp += dUp;

            string todayKey = FormatDate(today);
            bool hasTraffic = dDown > 0 || dUp > 0 || sDown > 0 || sUp > 0;
            DayBucket? todayBucket = null;
            if (hasTraffic || _days.ContainsKey(todayKey))
                todayBucket = GetOrCreateDayLocked(todayKey);

            if (todayBucket is not null)
            {
                if (dDown > 0 || dUp > 0)
                {
                    todayBucket.Down += dDown;
                    todayBucket.Up += dUp;
                    _dirty = true;
                }
                if (sDown > todayBucket.PeakDown)
                {
                    todayBucket.PeakDown = sDown;
                    _dirty = true;
                }
                if (sUp > todayBucket.PeakUp)
                {
                    todayBucket.PeakUp = sUp;
                    _dirty = true;
                }
            }

            if (adapters is not null)
            {
                _seenAdapterIds.Clear();
                for (int i = 0; i < adapters.Count; i++)
                {
                    var item = adapters[i];
                    if (string.IsNullOrWhiteSpace(item.Id)) continue;
                    _seenAdapterIds.Add(item.Id);

                    string kind = NormalizeKind(item.Kind);
                    if (!_adapterStates.TryGetValue(item.Id, out var state))
                    {
                        state = new AdapterSessionState();
                        _adapterStates[item.Id] = state;
                    }
                    if (!string.IsNullOrWhiteSpace(item.Name))
                        state.Name = item.Name.Trim();
                    else if (string.IsNullOrEmpty(state.Name))
                        state.Name = item.Id;
                    state.Kind = kind;
                    state.IsUp = item.IsUp;

                    long ad = Math.Max(0, item.DeltaDown);
                    long au = Math.Max(0, item.DeltaUp);
                    state.SessionDown += ad;
                    state.SessionUp += au;

                    if (ad > 0 || au > 0)
                    {
                        todayBucket ??= GetOrCreateDayLocked(todayKey);
                        if (!todayBucket.Adapters.TryGetValue(item.Id, out var adBucket))
                        {
                            adBucket = new AdapterDayBucket();
                            todayBucket.Adapters[item.Id] = adBucket;
                        }
                        adBucket.Name = state.Name;
                        adBucket.Kind = state.Kind;
                        adBucket.Down += ad;
                        adBucket.Up += au;
                        _dirty = true;
                    }
                }

                foreach (var (id, state) in _adapterStates)
                {
                    if (!_seenAdapterIds.Contains(id))
                        state.IsUp = false;
                }
            }

            long nowTick = _tickProvider();
            if (_loaded && _dirty && (_lastSaveTick == 0 || nowTick - _lastSaveTick >= SaveIntervalMs))
            {
                _lastSaveTick = nowTick;
                SaveLocked();
            }
        }
    }

    /// <summary>落盘当前账本（<paramref name="force"/>=true 时忽略节流与未加载标记，用于退出收尾与单测）。</summary>
    public void Save(bool force = false)
    {
        lock (_gate)
        {
            if (!force && (!_loaded || !_dirty)) return;
            _lastSaveTick = _tickProvider();
            SaveLocked();
        }
    }

    /// <summary>立即清零历史日记录、会话累计、网卡分项与今日峰值，并原子写入空账本。</summary>
    public void Reset()
    {
        lock (_gate)
        {
            _sessionDown = 0;
            _sessionUp = 0;
            _days.Clear();
            _adapterStates.Clear();
            _lastDate = _clock().Date;
            _loaded = true;
            _dirty = true;
            _lastSaveTick = _tickProvider();
            SaveLocked();
        }
    }

    /// <summary>构建供 UI 渲染消费的不可变流量统计快照（含 30 个连续自然日补零升序趋势、7日/30日汇总与网卡分项）。</summary>
    public TrafficStatsSnapshot BuildSnapshot(
        AppTrafficStat[]? topApps = null,
        bool appTrafficNeedsAdmin = false,
        bool appTrafficReady = false)
    {
        lock (_gate)
        {
            DateTime today = _clock().Date;
            if (today != _lastDate)
            {
                _lastDate = today;
                PruneOldDaysLocked(today);
            }

            var daily = new DailyTrafficPoint[HistoryWindowDays];
            long days7Down = 0, days7Up = 0;
            long days30Down = 0, days30Up = 0;

            var adapterAgg = new Dictionary<string, AdapterAgg>(StringComparer.Ordinal);
            foreach (var (id, st) in _adapterStates)
            {
                adapterAgg[id] = new AdapterAgg
                {
                    Id = id,
                    Name = st.Name,
                    Kind = st.Kind,
                    IsUp = st.IsUp,
                    SessionDown = st.SessionDown,
                    SessionUp = st.SessionUp,
                };
            }

            string todayKey = FormatDate(today);
            long todayDown = 0, todayUp = 0;
            double peakDown = 0, peakUp = 0;

            for (int i = 0; i < HistoryWindowDays; i++)
            {
                DateTime day = today.AddDays(-(HistoryWindowDays - 1 - i));
                string key = FormatDate(day);
                bool inLast7 = i >= HistoryWindowDays - 7;
                bool isToday = i == HistoryWindowDays - 1;

                if (_days.TryGetValue(key, out var bucket))
                {
                    daily[i] = new DailyTrafficPoint
                    {
                        Date = key,
                        DownBytes = bucket.Down,
                        UpBytes = bucket.Up,
                    };
                    days30Down += bucket.Down;
                    days30Up += bucket.Up;
                    if (inLast7)
                    {
                        days7Down += bucket.Down;
                        days7Up += bucket.Up;
                    }
                    if (isToday)
                    {
                        todayDown = bucket.Down;
                        todayUp = bucket.Up;
                        peakDown = bucket.PeakDown;
                        peakUp = bucket.PeakUp;
                    }

                    foreach (var (adId, adDay) in bucket.Adapters)
                    {
                        if (!adapterAgg.TryGetValue(adId, out var agg))
                        {
                            agg = new AdapterAgg
                            {
                                Id = adId,
                                Name = adDay.Name,
                                Kind = adDay.Kind,
                            };
                            adapterAgg[adId] = agg;
                        }
                        else
                        {
                            if (string.IsNullOrEmpty(agg.Name) && !string.IsNullOrEmpty(adDay.Name))
                                agg.Name = adDay.Name;
                            if (agg.Kind == "other" && adDay.Kind != "other")
                                agg.Kind = adDay.Kind;
                        }

                        agg.Days30Down += adDay.Down;
                        agg.Days30Up += adDay.Up;
                        if (inLast7)
                        {
                            agg.Days7Down += adDay.Down;
                            agg.Days7Up += adDay.Up;
                        }
                        if (isToday)
                        {
                            agg.TodayDown += adDay.Down;
                            agg.TodayUp += adDay.Up;
                        }
                    }
                }
                else
                {
                    daily[i] = new DailyTrafficPoint { Date = key, DownBytes = 0, UpBytes = 0 };
                }
            }

            var adapters = adapterAgg.Values
                .Where(a => a.IsUp || a.SessionDown + a.SessionUp + a.Days30Down + a.Days30Up > 0)
                .OrderByDescending(a => a.Days30Down + a.Days30Up)
                .ThenByDescending(a => a.SessionDown + a.SessionUp)
                .ThenByDescending(a => a.IsUp ? 1 : 0)
                .ThenBy(a => a.Name, StringComparer.OrdinalIgnoreCase)
                .Select(a => new AdapterTrafficStat
                {
                    Id = a.Id,
                    Name = string.IsNullOrEmpty(a.Name) ? a.Id : a.Name,
                    Kind = NormalizeKind(a.Kind),
                    IsUp = a.IsUp,
                    SessionDown = a.SessionDown,
                    SessionUp = a.SessionUp,
                    TodayDown = a.TodayDown,
                    TodayUp = a.TodayUp,
                    Days7Down = a.Days7Down,
                    Days7Up = a.Days7Up,
                    Days30Down = a.Days30Down,
                    Days30Up = a.Days30Up,
                })
                .ToArray();

            return new TrafficStatsSnapshot
            {
                SessionDown = _sessionDown,
                SessionUp = _sessionUp,
                TodayDown = todayDown,
                TodayUp = todayUp,
                Days7Down = days7Down,
                Days7Up = days7Up,
                Days30Down = days30Down,
                Days30Up = days30Up,
                PeakDownSpeed = peakDown,
                PeakUpSpeed = peakUp,
                DailyHistory = daily,
                Adapters = adapters,
                TopApps = topApps ?? Array.Empty<AppTrafficStat>(),
                AppTrafficNeedsAdmin = appTrafficNeedsAdmin,
                AppTrafficReady = appTrafficReady,
            };
        }
    }

    /// <summary>返回当前保留的按日记录条数（供单元测试验证 60 天修剪策略）。</summary>
    public int RetainedDayCount
    {
        get { lock (_gate) return _days.Count; }
    }

    private sealed class AdapterAgg
    {
        public string Id = "";
        public string Name = "";
        public string Kind = "other";
        public bool IsUp;
        public long SessionDown;
        public long SessionUp;
        public long TodayDown;
        public long TodayUp;
        public long Days7Down;
        public long Days7Up;
        public long Days30Down;
        public long Days30Up;
    }

    private DayBucket GetOrCreateDayLocked(string dateKey)
    {
        if (!_days.TryGetValue(dateKey, out var bucket))
        {
            bucket = new DayBucket();
            _days[dateKey] = bucket;
        }
        return bucket;
    }

    private void ParseJsonLocked(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object) return;

        bool isV2 = (root.TryGetProperty("version", out var verEl) && verEl.ValueKind == JsonValueKind.Number && verEl.GetInt32() >= 2)
            || root.TryGetProperty("days", out _);

        if (isV2)
        {
            if (!root.TryGetProperty("days", out var daysEl) || daysEl.ValueKind != JsonValueKind.Array)
                return;

            foreach (var dayEl in daysEl.EnumerateArray())
            {
                if (dayEl.ValueKind != JsonValueKind.Object) continue;
                string dateStr = GetString(dayEl, "date");
                if (!TryParseDate(dateStr, out var dt)) continue;
                string key = FormatDate(dt);

                var bucket = GetOrCreateDayLocked(key);
                bucket.Down += Math.Max(0, GetInt64(dayEl, "down"));
                bucket.Up += Math.Max(0, GetInt64(dayEl, "up"));
                bucket.PeakDown = Math.Max(bucket.PeakDown, SanitizeSpeed(GetDouble(dayEl, "peakDown")));
                bucket.PeakUp = Math.Max(bucket.PeakUp, SanitizeSpeed(GetDouble(dayEl, "peakUp")));

                if (dayEl.TryGetProperty("adapters", out var adsEl) && adsEl.ValueKind == JsonValueKind.Object)
                {
                    foreach (var prop in adsEl.EnumerateObject())
                    {
                        if (string.IsNullOrWhiteSpace(prop.Name) || prop.Value.ValueKind != JsonValueKind.Object)
                            continue;
                        if (!bucket.Adapters.TryGetValue(prop.Name, out var adBucket))
                        {
                            adBucket = new AdapterDayBucket();
                            bucket.Adapters[prop.Name] = adBucket;
                        }
                        string name = GetString(prop.Value, "name");
                        if (!string.IsNullOrWhiteSpace(name)) adBucket.Name = name;
                        string kind = GetString(prop.Value, "kind");
                        if (!string.IsNullOrWhiteSpace(kind)) adBucket.Kind = NormalizeKind(kind);
                        adBucket.Down += Math.Max(0, GetInt64(prop.Value, "down"));
                        adBucket.Up += Math.Max(0, GetInt64(prop.Value, "up"));
                    }
                }
            }
            return;
        }

        // 旧版 v1 单日格式平滑迁移：{"date":"yyyy-MM-dd","down":...,"up":...}
        string legacyDate = GetString(root, "date");
        if (TryParseDate(legacyDate, out var legacyDt))
        {
            string key = FormatDate(legacyDt);
            var bucket = GetOrCreateDayLocked(key);
            bucket.Down += Math.Max(0, GetInt64(root, "down"));
            bucket.Up += Math.Max(0, GetInt64(root, "up"));
            _dirty = true;
        }
    }

    private void PruneOldDaysLocked(DateTime today)
    {
        // 运行期时钟回拨时保留已见最新日期作为未来上界；否则正常的近期记录会被误删。
        // 新实例加载文件时该上界仍是当前日期，因此磁盘里异常的未来记录照旧会被清理。
        if (today > _latestClockDate) _latestClockDate = today;
        if (_days.Count == 0) return;
        DateTime oldest = today.AddDays(-(RetentionDays - 1));
        DateTime newest = _latestClockDate.AddDays(1);
        List<string>? toRemove = null;
        foreach (string key in _days.Keys)
        {
            if (!TryParseDate(key, out var dt) || dt < oldest || dt > newest)
            {
                toRemove ??= new List<string>(8);
                toRemove.Add(key);
            }
        }
        if (toRemove is not null)
        {
            foreach (string key in toRemove) _days.Remove(key);
            _dirty = true;
        }
    }

    private void SaveLocked()
    {
        string path = GetStorageFilePath();
        string tmp = $"{path}.tmp.{Environment.ProcessId}";
        try
        {
            string? dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

            PruneOldDaysLocked(_clock().Date);

            using (var ms = new MemoryStream(1024))
            {
                using (var writer = new Utf8JsonWriter(ms))
                {
                    writer.WriteStartObject();
                    writer.WriteNumber("version", CurrentSchemaVersion);
                    writer.WritePropertyName("days");
                    writer.WriteStartArray();
                    foreach (var kv in _days.OrderBy(p => p.Key, StringComparer.Ordinal))
                    {
                        var b = kv.Value;
                        writer.WriteStartObject();
                        writer.WriteString("date", kv.Key);
                        writer.WriteNumber("down", b.Down);
                        writer.WriteNumber("up", b.Up);
                        if (b.PeakDown > 0) writer.WriteNumber("peakDown", Math.Round(b.PeakDown, 1));
                        if (b.PeakUp > 0) writer.WriteNumber("peakUp", Math.Round(b.PeakUp, 1));
                        if (b.Adapters.Count > 0)
                        {
                            writer.WritePropertyName("adapters");
                            writer.WriteStartObject();
                            foreach (var ad in b.Adapters)
                            {
                                writer.WritePropertyName(ad.Key);
                                writer.WriteStartObject();
                                writer.WriteString("name", ad.Value.Name);
                                writer.WriteString("kind", ad.Value.Kind);
                                writer.WriteNumber("down", ad.Value.Down);
                                writer.WriteNumber("up", ad.Value.Up);
                                writer.WriteEndObject();
                            }
                            writer.WriteEndObject();
                        }
                        writer.WriteEndObject();
                    }
                    writer.WriteEndArray();
                    writer.WriteEndObject();
                }

                File.WriteAllBytes(tmp, ms.ToArray());
            }

            if (!OperatingSystem.IsWindows())
            {
                try { File.SetUnixFileMode(tmp, UnixFileMode.UserRead | UnixFileMode.UserWrite); } catch { }
            }
            File.Move(tmp, path, overwrite: true);
            _dirty = false;
        }
        catch
        {
            // 写盘失败不影响内存中累计与下次节流重试
        }
        finally
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
        }
    }

    private static string FormatDate(DateTime dt) => dt.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    private static bool TryParseDate(string s, out DateTime dt) =>
        DateTime.TryParseExact(s, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out dt);

    private static string NormalizeKind(string? kind)
    {
        if (string.Equals(kind, "wifi", StringComparison.OrdinalIgnoreCase)) return "wifi";
        if (string.Equals(kind, "ethernet", StringComparison.OrdinalIgnoreCase)) return "ethernet";
        return "other";
    }

    private static double SanitizeSpeed(double v) => double.IsFinite(v) && v > 0 ? v : 0;

    private static string GetString(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var el) && el.ValueKind == JsonValueKind.String ? el.GetString() ?? "" : "";

    private static long GetInt64(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var el) && el.ValueKind == JsonValueKind.Number && el.TryGetInt64(out long v) ? v : 0;

    private static double GetDouble(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var el) && el.ValueKind == JsonValueKind.Number && el.TryGetDouble(out double v) ? v : 0;
}

/// <summary>
/// macOS <c>nettop -P -x -L 1 -J bytes_in,bytes_out</c> 纯文本解析与进程级差分累计器。
/// 放在 <c>Island.Core.Monitoring</c> 以便跨平台共享及在 Windows 单元测试工程中完整回归。
/// </summary>
public sealed class NettopTrafficTracker
{
    public readonly record struct RawRow(int Pid, string Name, long BytesIn, long BytesOut);

    private sealed class PidState
    {
        public string Name = "";
        public long LastIn;
        public long LastOut;
        public long SessionIn;
        public long SessionOut;
        public double DownSpeed;
        public double UpSpeed;
        public bool SeenThisRound;
    }

    private const int MaxRetiredNames = 256;

    private readonly object _gate = new();
    private readonly Dictionary<int, PidState> _byPid = new(64);
    private readonly Dictionary<string, (long In, long Out)> _retiredByName = new(StringComparer.OrdinalIgnoreCase);
    private AppTrafficStat[] _current = Array.Empty<AppTrafficStat>();
    private bool _ready;

    public AppTrafficStat[] CurrentApps { get { lock (_gate) return _current; } }
    public bool IsReady { get { lock (_gate) return _ready; } }

    /// <summary>测试用：当前活跃 PID 槽位数（验证已退出 PID 立即回收不泄漏）。</summary>
    internal int ActivePidCountForTest { get { lock (_gate) return _byPid.Count; } }

    /// <summary>测试用：已归档的退出进程名数量（验证上限 256 裁剪）。</summary>
    internal int RetiredNameCountForTest { get { lock (_gate) return _retiredByName.Count; } }

    /// <summary>解析 <c>nettop -P -x -L 1 -J bytes_in,bytes_out</c> 原始 CSV 输出。</summary>
    public static List<RawRow> ParseOutput(string? output)
    {
        var rows = new List<RawRow>(32);
        if (string.IsNullOrWhiteSpace(output)) return rows;

        int procIdx = 0;
        int inIdx = 1;
        int outIdx = 2;

        using var reader = new StringReader(output);
        string? line;
        while ((line = reader.ReadLine()) is not null)
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            string[] cols = line.Split(',');
            if (cols.Length < 3) continue;

            // 识别表头行（如 ",bytes_in,bytes_out," 或 "time,,bytes_in,bytes_out,"）
            int headerIn = FindColumn(cols, "bytes_in");
            int headerOut = FindColumn(cols, "bytes_out");
            if (headerIn >= 0 && headerOut >= 0)
            {
                inIdx = headerIn;
                outIdx = headerOut;
                procIdx = headerIn >= 2 && cols[0].Trim().Equals("time", StringComparison.OrdinalIgnoreCase) ? 1 : Math.Max(0, headerIn - 1);
                continue;
            }

            if (procIdx >= cols.Length || inIdx >= cols.Length || outIdx >= cols.Length) continue;
            string procCol = cols[procIdx].Trim();
            if (procCol.Length == 0) continue;

            int dot = procCol.LastIndexOf('.');
            if (dot <= 0 || dot >= procCol.Length - 1) continue;
            if (!int.TryParse(procCol.AsSpan(dot + 1), NumberStyles.Integer, CultureInfo.InvariantCulture, out int pid) || pid <= 0)
                continue;

            string name = procCol[..dot].Trim();
            if (name.Length == 0) continue;

            if (!long.TryParse(cols[inIdx].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out long bytesIn))
                bytesIn = 0;
            if (!long.TryParse(cols[outIdx].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out long bytesOut))
                bytesOut = 0;

            rows.Add(new RawRow(pid, name, Math.Max(0, bytesIn), Math.Max(0, bytesOut)));
        }

        return rows;
    }

    /// <summary>消费一轮 <c>nettop</c> 文本输出，按 PID 差分计算瞬时速率与会话累计，并按应用名聚合 Top 12。</summary>
    public AppTrafficStat[] Update(string? output, double elapsedSeconds, Func<int, string>? exePathResolver = null)
    {
        var parsed = ParseOutput(output);
        double sec = double.IsFinite(elapsedSeconds) && elapsedSeconds > 0.1 ? elapsedSeconds : 0;

        lock (_gate)
        {
            foreach (var st in _byPid.Values)
            {
                st.SeenThisRound = false;
                st.DownSpeed = 0;
                st.UpSpeed = 0;
            }

            foreach (var row in parsed)
            {
                if (_byPid.TryGetValue(row.Pid, out var st)
                    && string.Equals(st.Name, row.Name, StringComparison.OrdinalIgnoreCase))
                {
                    long dIn = row.BytesIn >= st.LastIn ? row.BytesIn - st.LastIn : 0;
                    long dOut = row.BytesOut >= st.LastOut ? row.BytesOut - st.LastOut : 0;
                    st.LastIn = row.BytesIn;
                    st.LastOut = row.BytesOut;
                    st.SessionIn += dIn;
                    st.SessionOut += dOut;
                    st.DownSpeed = sec > 0 ? dIn / sec : 0;
                    st.UpSpeed = sec > 0 ? dOut / sec : 0;
                    st.SeenThisRound = true;
                }
                else
                {
                    // PID 被新进程复用时先归档旧进程会话累计，再以新进程当前计数为基线
                    if (st is not null && (st.SessionIn > 0 || st.SessionOut > 0))
                        RetireToNameLocked(st.Name, st.SessionIn, st.SessionOut);

                    _byPid[row.Pid] = new PidState
                    {
                        Name = row.Name,
                        LastIn = row.BytesIn,
                        LastOut = row.BytesOut,
                        SeenThisRound = true,
                    };
                }
            }

            // 凡本轮消失的 PID 立即归档会话流量并移出 _byPid，防止长期运行 PID 泄漏或后续 PID 复用串账
            List<int>? exitedPids = null;
            foreach (var (pid, st) in _byPid)
            {
                if (!st.SeenThisRound)
                {
                    if (st.SessionIn > 0 || st.SessionOut > 0)
                        RetireToNameLocked(st.Name, st.SessionIn, st.SessionOut);
                    exitedPids ??= new List<int>(8);
                    exitedPids.Add(pid);
                }
            }
            if (exitedPids is not null)
            {
                foreach (int pid in exitedPids) _byPid.Remove(pid);
            }
            TrimRetiredLocked();

            // 按应用名聚合多进程（含已归档的退出进程会话累计）
            var byName = new Dictionary<string, (int Pid, double DownSpd, double UpSpd, long SessDown, long SessUp, int Conns)>(
                StringComparer.OrdinalIgnoreCase);
            foreach (var (name, tot) in _retiredByName)
            {
                if (tot.In + tot.Out <= 0) continue;
                byName[name] = (0, 0, 0, tot.In, tot.Out, 0);
            }
            foreach (var (pid, st) in _byPid)
            {
                if (st.DownSpeed <= 0 && st.UpSpeed <= 0 && st.SessionIn + st.SessionOut == 0) continue;

                if (byName.TryGetValue(st.Name, out var acc))
                {
                    int primaryPid = acc.Pid == 0 || st.DownSpeed + st.UpSpeed > acc.DownSpd + acc.UpSpd ? pid : acc.Pid;
                    byName[st.Name] = (
                        primaryPid,
                        acc.DownSpd + st.DownSpeed,
                        acc.UpSpd + st.UpSpeed,
                        acc.SessDown + st.SessionIn,
                        acc.SessUp + st.SessionOut,
                        acc.Conns + 1);
                }
                else
                {
                    byName[st.Name] = (pid, st.DownSpeed, st.UpSpeed, st.SessionIn, st.SessionOut, 1);
                }
            }

            var topLive = byName
                .OrderByDescending(kv => kv.Value.DownSpd + kv.Value.UpSpd)
                .ThenByDescending(kv => kv.Value.SessDown + kv.Value.SessUp)
                .ThenBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase)
                .Take(12);
            var topCum = byName
                .OrderByDescending(kv => kv.Value.SessDown + kv.Value.SessUp)
                .ThenByDescending(kv => kv.Value.DownSpd + kv.Value.UpSpd)
                .ThenBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase)
                .Take(12);

            _current = topLive
                .Concat(topCum)
                .DistinctBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase)
                .Select(kv => new AppTrafficStat
                {
                    Pid = kv.Value.Pid,
                    Name = kv.Key,
                    ExePath = kv.Value.Pid > 0 ? (exePathResolver?.Invoke(kv.Value.Pid) ?? "") : "",
                    DownSpeed = kv.Value.DownSpd,
                    UpSpeed = kv.Value.UpSpd,
                    SessionDown = kv.Value.SessDown,
                    SessionUp = kv.Value.SessUp,
                    ActiveConnections = kv.Value.Conns,
                })
                .ToArray();

            _ready = true;
            return _current;
        }
    }

    public void Reset()
    {
        lock (_gate)
        {
            _byPid.Clear();
            _retiredByName.Clear();
            _current = Array.Empty<AppTrafficStat>();
        }
    }

    private void RetireToNameLocked(string name, long sessionIn, long sessionOut)
    {
        if (string.IsNullOrWhiteSpace(name)) return;
        if (_retiredByName.TryGetValue(name, out var prev))
            _retiredByName[name] = (prev.In + sessionIn, prev.Out + sessionOut);
        else
            _retiredByName[name] = (sessionIn, sessionOut);
    }

    private void TrimRetiredLocked()
    {
        if (_retiredByName.Count <= MaxRetiredNames) return;
        var kept = _retiredByName
            .OrderByDescending(kv => kv.Value.In + kv.Value.Out)
            .ThenBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase)
            .Take(MaxRetiredNames)
            .ToArray();
        _retiredByName.Clear();
        foreach (var kv in kept)
            _retiredByName[kv.Key] = kv.Value;
    }

    private static int FindColumn(string[] cols, string name)
    {
        for (int i = 0; i < cols.Length; i++)
        {
            if (cols[i].Trim().Equals(name, StringComparison.OrdinalIgnoreCase))
                return i;
        }
        return -1;
    }
}
