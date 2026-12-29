using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Island.Core.Monitoring;

namespace Island.Native;

/// <summary>
/// Windows 应用级网络流量与活跃连接采样器（纯 P/Invoke <c>iphlpapi.dll</c>，零 NuGet/零内核驱动）：
/// - 仅在监控页展开（<see cref="SamplerDemand.Processes"/>）时按 2.5s 节流采样，收起态零系统调用；
/// - 枚举 IPv4/IPv6 <c>GetExtendedTcpTable</c>（<c>TCP_TABLE_OWNER_PID_ALL</c>）与 <c>GetExtendedUdpTable</c>；
/// - 管理员权限下对 Established TCP 连接启用并差分 <c>GetPerTcpConnectionEStats</c> / <c>GetPerTcp6ConnectionEStats</c>，
///   按连接四元组累计每进程上下行字节与实时速率；
/// - 非管理员返回 <c>ERROR_ACCESS_DENIED (5)</c> 时立即置 <see cref="NeedsAdmin"/>=true 并停止调 EStats，
///   无缝回退统计各进程活跃连接数 <see cref="AppTrafficStat.ActiveConnections"/>。
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class ProcessTrafficSampler
{
    private const uint AfInet = 2;
    private const uint AfInet6 = 23;
    private const int TcpTableOwnerPidAll = 5;
    private const int UdpTableOwnerPid = 1;

    private const uint MibTcpStateClosed = 1;
    private const uint MibTcpStateListen = 2;
    private const uint MibTcpStateEstab = 5;
    private const uint MibTcpStateTimeWait = 11;

    private const uint ErrorSuccess = 0;
    private const uint ErrorAccessDenied = 5;
    private const uint ErrorInsufficientBuffer = 122;

    private const int TcpConnectionEstatsData = 1;
    private const int MaxTableBufferBytes = 16 * 1024 * 1024;
    private const int MaxRetiredAppNames = 256;
    public const long MinSampleIntervalMs = 2500;

    private readonly record struct ConnKey(
        bool IsV6,
        ulong LocalHi,
        ulong LocalLo,
        uint LocalPort,
        ulong RemoteHi,
        ulong RemoteLo,
        uint RemotePort,
        int Pid);

    private struct ConnBaseline
    {
        public ulong LastIn;
        public ulong LastOut;
        public int LastSeenRound;
    }

    private sealed class PidTrafficState
    {
        public string Name = "";
        public string ExePath = "";
        public long SessionDown;
        public long SessionUp;
        public double DownSpeed;
        public double UpSpeed;
        public int ActiveConnections;
        public int LastSeenRound;
    }

    private sealed class RetiredAppTotal
    {
        public string Name = "";
        public string ExePath = "";
        public long SessionDown;
        public long SessionUp;
    }

    private readonly object _gate = new();
    private byte[] _tableBuf = new byte[64 * 1024];
    private readonly Dictionary<ConnKey, ConnBaseline> _connBaselines = new(256);
    private readonly Dictionary<int, PidTrafficState> _pidStates = new(128);
    private readonly Dictionary<string, RetiredAppTotal> _retiredByName = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<int, (long DeltaIn, long DeltaOut)> _roundDeltas = new(64);
    private readonly Dictionary<int, int> _roundConns = new(64);
    private readonly List<ConnKey> _staleConnKeys = new(64);
    private readonly List<int> _stalePids = new(32);

    private long _lastSampleTick;
    private int _roundId;
    private bool _needsAdmin;
    private bool _isReady;
    private AppTrafficStat[] _currentApps = Array.Empty<AppTrafficStat>();

    public bool NeedsAdmin { get { lock (_gate) return _needsAdmin; } }
    public bool IsReady { get { lock (_gate) return _isReady; } }
    public AppTrafficStat[] CurrentApps { get { lock (_gate) return _currentApps; } }

    internal int ActivePidCountForTest { get { lock (_gate) return _pidStates.Count; } }
    internal int RetiredAppCountForTest { get { lock (_gate) return _retiredByName.Count; } }

    internal AppTrafficStat[] FeedRoundForTest(
        IReadOnlyDictionary<int, (long DeltaIn, long DeltaOut, int Conns)> roundInput,
        double elapsedSec,
        Func<int, (string Name, string ExePath)> resolveProcess)
    {
        lock (_gate)
        {
            _roundId++;
            _roundDeltas.Clear();
            _roundConns.Clear();
            foreach (var (pid, v) in roundInput)
            {
                if (v.Conns > 0) _roundConns[pid] = v.Conns;
                if (v.DeltaIn > 0 || v.DeltaOut > 0) _roundDeltas[pid] = (v.DeltaIn, v.DeltaOut);
            }
            RebuildAppStatsLocked(elapsedSec, resolveProcess);
            _isReady = true;
            return _currentApps;
        }
    }

    /// <summary>
    /// 按需执行一轮应用级流量采样（内部按 <see cref="MinSampleIntervalMs"/> 节流）。
    /// </summary>
    public AppTrafficStat[] Sample(Func<int, (string Name, string ExePath)> resolveProcess, bool force = false)
    {
        lock (_gate)
        {
            long nowTick = Environment.TickCount64;
            if (!force && _lastSampleTick != 0 && nowTick - _lastSampleTick < MinSampleIntervalMs)
                return _currentApps;

            double elapsedSec = _lastSampleTick == 0 ? 0 : (nowTick - _lastSampleTick) / 1000.0;
            _lastSampleTick = nowTick;
            _roundId++;

            _roundDeltas.Clear();
            _roundConns.Clear();

            try
            {
                ScanTcp4();
                ScanTcp6();
                ScanUdp4();
                ScanUdp6();
            }
            catch
            {
                // 系统网络表偶发瞬态异常：不中断上层监控循环
            }

            PruneStaleConnectionsLocked();
            RebuildAppStatsLocked(elapsedSec, resolveProcess);
            _isReady = true;
            return _currentApps;
        }
    }

    /// <summary>清零已累计的应用会话流量与连接基线（保留权限判定结果）。</summary>
    public void Reset()
    {
        lock (_gate)
        {
            _connBaselines.Clear();
            _pidStates.Clear();
            _retiredByName.Clear();
            _roundDeltas.Clear();
            _roundConns.Clear();
            _currentApps = Array.Empty<AppTrafficStat>();
            _lastSampleTick = 0;
        }
    }

    private unsafe void ScanTcp4()
    {
        if (!TryQueryTable(isTcp: true, AfInet, out int validBytes) || validBytes < 4)
            return;

        int rowSize = sizeof(MIB_TCPROW_OWNER_PID);
        int rwSize = sizeof(TCP_ESTATS_DATA_RW_v0);
        int rodSize = sizeof(TCP_ESTATS_DATA_ROD_v0);

        fixed (byte* p = _tableBuf)
        {
            uint count = *(uint*)p;
            long maxRows = (validBytes - 4L) / rowSize;
            int n = (int)Math.Min(count, Math.Max(0, maxRows));
            var rows = (MIB_TCPROW_OWNER_PID*)(p + 4);

            for (int i = 0; i < n; i++)
            {
                MIB_TCPROW_OWNER_PID* row = rows + i;
                int pid = (int)row->OwningPid;
                if (pid <= 4) continue;

                uint state = row->State;
                if (state != MibTcpStateClosed && state != MibTcpStateListen && state != MibTcpStateTimeWait)
                    IncrementConnCount(pid);

                if (state != MibTcpStateEstab || _needsAdmin)
                    continue;

                var key = new ConnKey(
                    IsV6: false,
                    LocalHi: 0,
                    LocalLo: row->LocalAddr,
                    LocalPort: row->LocalPort,
                    RemoteHi: 0,
                    RemoteLo: row->RemoteAddr,
                    RemotePort: row->RemotePort,
                    Pid: pid);

                var tcpRow = new MIB_TCPROW
                {
                    State = row->State,
                    LocalAddr = row->LocalAddr,
                    LocalPort = row->LocalPort,
                    RemoteAddr = row->RemoteAddr,
                    RemotePort = row->RemotePort,
                };

                ReadOrEnableTcp4EStats(key, ref tcpRow, pid, (uint)rwSize, (uint)rodSize);
            }
        }
    }

    private unsafe void ScanTcp6()
    {
        if (!TryQueryTable(isTcp: true, AfInet6, out int validBytes) || validBytes < 4)
            return;

        int rowSize = sizeof(MIB_TCP6ROW_OWNER_PID);
        int rwSize = sizeof(TCP_ESTATS_DATA_RW_v0);
        int rodSize = sizeof(TCP_ESTATS_DATA_ROD_v0);

        fixed (byte* p = _tableBuf)
        {
            uint count = *(uint*)p;
            long maxRows = (validBytes - 4L) / rowSize;
            int n = (int)Math.Min(count, Math.Max(0, maxRows));
            var rows = (MIB_TCP6ROW_OWNER_PID*)(p + 4);

            for (int i = 0; i < n; i++)
            {
                MIB_TCP6ROW_OWNER_PID* row = rows + i;
                int pid = (int)row->OwningPid;
                if (pid <= 4) continue;

                uint state = row->State;
                if (state != MibTcpStateClosed && state != MibTcpStateListen && state != MibTcpStateTimeWait)
                    IncrementConnCount(pid);

                if (state != MibTcpStateEstab || _needsAdmin)
                    continue;

                ulong localHi = *(ulong*)row->LocalAddr;
                ulong localLo = *(ulong*)(row->LocalAddr + 8);
                ulong remoteHi = *(ulong*)row->RemoteAddr;
                ulong remoteLo = *(ulong*)(row->RemoteAddr + 8);

                var key = new ConnKey(
                    IsV6: true,
                    LocalHi: localHi,
                    LocalLo: localLo,
                    LocalPort: row->LocalPort,
                    RemoteHi: remoteHi,
                    RemoteLo: remoteLo,
                    RemotePort: row->RemotePort,
                    Pid: pid);

                MIB_TCP6ROW tcp6Row = ToTcp6Row(row);
                ReadOrEnableTcp6EStats(key, ref tcp6Row, pid, (uint)rwSize, (uint)rodSize);
            }
        }
    }

    private unsafe void ScanUdp4()
    {
        if (!TryQueryTable(isTcp: false, AfInet, out int validBytes) || validBytes < 4)
            return;

        int rowSize = sizeof(MIB_UDPROW_OWNER_PID);
        fixed (byte* p = _tableBuf)
        {
            uint count = *(uint*)p;
            long maxRows = (validBytes - 4L) / rowSize;
            int n = (int)Math.Min(count, Math.Max(0, maxRows));
            var rows = (MIB_UDPROW_OWNER_PID*)(p + 4);

            for (int i = 0; i < n; i++)
            {
                int pid = (int)rows[i].OwningPid;
                if (pid > 4) IncrementConnCount(pid);
            }
        }
    }

    private unsafe void ScanUdp6()
    {
        if (!TryQueryTable(isTcp: false, AfInet6, out int validBytes) || validBytes < 4)
            return;

        int rowSize = sizeof(MIB_UDP6ROW_OWNER_PID);
        fixed (byte* p = _tableBuf)
        {
            uint count = *(uint*)p;
            long maxRows = (validBytes - 4L) / rowSize;
            int n = (int)Math.Min(count, Math.Max(0, maxRows));
            var rows = (MIB_UDP6ROW_OWNER_PID*)(p + 4);

            for (int i = 0; i < n; i++)
            {
                int pid = (int)rows[i].OwningPid;
                if (pid > 4) IncrementConnCount(pid);
            }
        }
    }

    private void ReadOrEnableTcp4EStats(in ConnKey key, ref MIB_TCPROW row, int pid, uint rwSize, uint rodSize)
    {
        if (_connBaselines.TryGetValue(key, out var prev))
        {
            var rwOut = default(TCP_ESTATS_DATA_RW_v0);
            var rod = default(TCP_ESTATS_DATA_ROD_v0);
            uint rc = GetPerTcpConnectionEStats(
                ref row, TcpConnectionEstatsData,
                ref rwOut, 0, rwSize,
                IntPtr.Zero, 0, 0,
                ref rod, 0, rodSize);

            if (rc == ErrorAccessDenied)
            {
                _needsAdmin = true;
                return;
            }
            if (rc == ErrorSuccess && rwOut.EnableCollection != 0)
            {
                long dIn = rod.DataBytesIn >= prev.LastIn ? (long)Math.Min(rod.DataBytesIn - prev.LastIn, (ulong)long.MaxValue) : 0;
                long dOut = rod.DataBytesOut >= prev.LastOut ? (long)Math.Min(rod.DataBytesOut - prev.LastOut, (ulong)long.MaxValue) : 0;
                _connBaselines[key] = new ConnBaseline
                {
                    LastIn = rod.DataBytesIn,
                    LastOut = rod.DataBytesOut,
                    LastSeenRound = _roundId,
                };
                if (dIn > 0 || dOut > 0) AddPidDelta(pid, dIn, dOut);
                return;
            }
        }

        // 首次见到该连接或采集未开启：尝试开启并建立基线（不将开启前的历史字节算作首帧瞬时流量）
        var rwEnable = new TCP_ESTATS_DATA_RW_v0 { EnableCollection = 1 };
        uint setRc = SetPerTcpConnectionEStats(ref row, TcpConnectionEstatsData, ref rwEnable, 0, rwSize, 0);
        if (setRc == ErrorAccessDenied)
        {
            _needsAdmin = true;
            return;
        }
        if (setRc != ErrorSuccess) return;

        var rwInit = default(TCP_ESTATS_DATA_RW_v0);
        var rodInit = default(TCP_ESTATS_DATA_ROD_v0);
        uint getRc = GetPerTcpConnectionEStats(
            ref row, TcpConnectionEstatsData,
            ref rwInit, 0, rwSize,
            IntPtr.Zero, 0, 0,
            ref rodInit, 0, rodSize);

        if (getRc == ErrorAccessDenied)
        {
            _needsAdmin = true;
            return;
        }
        if (getRc == ErrorSuccess)
        {
            _connBaselines[key] = new ConnBaseline
            {
                LastIn = rodInit.DataBytesIn,
                LastOut = rodInit.DataBytesOut,
                LastSeenRound = _roundId,
            };
        }
    }

    private void ReadOrEnableTcp6EStats(in ConnKey key, ref MIB_TCP6ROW row, int pid, uint rwSize, uint rodSize)
    {
        if (_connBaselines.TryGetValue(key, out var prev))
        {
            var rwOut = default(TCP_ESTATS_DATA_RW_v0);
            var rod = default(TCP_ESTATS_DATA_ROD_v0);
            uint rc = GetPerTcp6ConnectionEStats(
                ref row, TcpConnectionEstatsData,
                ref rwOut, 0, rwSize,
                IntPtr.Zero, 0, 0,
                ref rod, 0, rodSize);

            if (rc == ErrorAccessDenied)
            {
                _needsAdmin = true;
                return;
            }
            if (rc == ErrorSuccess && rwOut.EnableCollection != 0)
            {
                long dIn = rod.DataBytesIn >= prev.LastIn ? (long)Math.Min(rod.DataBytesIn - prev.LastIn, (ulong)long.MaxValue) : 0;
                long dOut = rod.DataBytesOut >= prev.LastOut ? (long)Math.Min(rod.DataBytesOut - prev.LastOut, (ulong)long.MaxValue) : 0;
                _connBaselines[key] = new ConnBaseline
                {
                    LastIn = rod.DataBytesIn,
                    LastOut = rod.DataBytesOut,
                    LastSeenRound = _roundId,
                };
                if (dIn > 0 || dOut > 0) AddPidDelta(pid, dIn, dOut);
                return;
            }
        }

        var rwEnable = new TCP_ESTATS_DATA_RW_v0 { EnableCollection = 1 };
        uint setRc = SetPerTcp6ConnectionEStats(ref row, TcpConnectionEstatsData, ref rwEnable, 0, rwSize, 0);
        if (setRc == ErrorAccessDenied)
        {
            _needsAdmin = true;
            return;
        }
        if (setRc != ErrorSuccess) return;

        var rwInit = default(TCP_ESTATS_DATA_RW_v0);
        var rodInit = default(TCP_ESTATS_DATA_ROD_v0);
        uint getRc = GetPerTcp6ConnectionEStats(
            ref row, TcpConnectionEstatsData,
            ref rwInit, 0, rwSize,
            IntPtr.Zero, 0, 0,
            ref rodInit, 0, rodSize);

        if (getRc == ErrorAccessDenied)
        {
            _needsAdmin = true;
            return;
        }
        if (getRc == ErrorSuccess)
        {
            _connBaselines[key] = new ConnBaseline
            {
                LastIn = rodInit.DataBytesIn,
                LastOut = rodInit.DataBytesOut,
                LastSeenRound = _roundId,
            };
        }
    }

    private bool TryQueryTable(bool isTcp, uint af, out int validBytes)
    {
        validBytes = 0;
        for (int attempt = 0; attempt < 4; attempt++)
        {
            uint size = (uint)_tableBuf.Length;
            uint rc = isTcp
                ? GetExtendedTcpTable(_tableBuf, ref size, false, af, TcpTableOwnerPidAll, 0)
                : GetExtendedUdpTable(_tableBuf, ref size, false, af, UdpTableOwnerPid, 0);

            if (rc == ErrorSuccess)
            {
                validBytes = (int)Math.Min(size, (uint)_tableBuf.Length);
                return true;
            }
            if (rc != ErrorInsufficientBuffer || size == 0 || size > MaxTableBufferBytes)
                return false;

            int nextLen = (int)Math.Min(MaxTableBufferBytes, Math.Max((long)_tableBuf.Length * 2, (long)size + 4096));
            if (nextLen <= _tableBuf.Length) return false;
            _tableBuf = new byte[nextLen];
        }
        return false;
    }

    private void IncrementConnCount(int pid)
    {
        _roundConns.TryGetValue(pid, out int cur);
        _roundConns[pid] = cur + 1;
    }

    private void AddPidDelta(int pid, long dIn, long dOut)
    {
        _roundDeltas.TryGetValue(pid, out var cur);
        _roundDeltas[pid] = (cur.DeltaIn + dIn, cur.DeltaOut + dOut);
    }

    private void PruneStaleConnectionsLocked()
    {
        if (_connBaselines.Count == 0) return;
        _staleConnKeys.Clear();
        foreach (var (key, b) in _connBaselines)
        {
            if (b.LastSeenRound != _roundId)
                _staleConnKeys.Add(key);
        }
        for (int i = 0; i < _staleConnKeys.Count; i++)
            _connBaselines.Remove(_staleConnKeys[i]);
    }

    private void RebuildAppStatsLocked(double elapsedSec, Func<int, (string Name, string ExePath)> resolveProcess)
    {
        double sec = double.IsFinite(elapsedSec) && elapsedSec >= 0.25 ? elapsedSec : 0;

        foreach (var st in _pidStates.Values)
        {
            st.DownSpeed = 0;
            st.UpSpeed = 0;
            st.ActiveConnections = 0;
        }

        // 合并本轮有连接或有流量增量的 PID
        foreach (var (pid, conns) in _roundConns)
            TouchPidStateLocked(pid, conns, 0, 0, sec, resolveProcess);

        foreach (var (pid, delta) in _roundDeltas)
        {
            if (!_roundConns.ContainsKey(pid))
                TouchPidStateLocked(pid, 0, delta.DeltaIn, delta.DeltaOut, sec, resolveProcess);
            else if (_pidStates.TryGetValue(pid, out var st))
            {
                st.SessionDown += delta.DeltaIn;
                st.SessionUp += delta.DeltaOut;
                if (sec > 0)
                {
                    st.DownSpeed = delta.DeltaIn / sec;
                    st.UpSpeed = delta.DeltaOut / sec;
                }
            }
        }

        // 立即淘汰本轮未见的已退出 PID：将其会话累计折叠进按应用名归档的有界表，
        // 避免 Windows 复用了旧 PID 时把新进程流量错误归属到已退出应用，并防止 _pidStates 无限膨胀
        _stalePids.Clear();
        foreach (var (pid, st) in _pidStates)
        {
            if (st.LastSeenRound != _roundId)
                _stalePids.Add(pid);
        }
        for (int i = 0; i < _stalePids.Count; i++)
        {
            int pid = _stalePids[i];
            if (_pidStates.Remove(pid, out var st)
                && (st.SessionDown > 0 || st.SessionUp > 0)
                && !string.IsNullOrWhiteSpace(st.Name))
            {
                if (!_retiredByName.TryGetValue(st.Name, out var ret))
                {
                    _retiredByName[st.Name] = new RetiredAppTotal
                    {
                        Name = st.Name,
                        ExePath = st.ExePath,
                        SessionDown = st.SessionDown,
                        SessionUp = st.SessionUp,
                    };
                }
                else
                {
                    ret.SessionDown += st.SessionDown;
                    ret.SessionUp += st.SessionUp;
                    if (string.IsNullOrEmpty(ret.ExePath) && !string.IsNullOrEmpty(st.ExePath))
                        ret.ExePath = st.ExePath;
                }
            }
        }

        if (_retiredByName.Count > MaxRetiredAppNames)
        {
            var victims = _retiredByName
                .OrderByDescending(kv => kv.Value.SessionDown + kv.Value.SessionUp)
                .Skip(MaxRetiredAppNames)
                .Select(kv => kv.Key)
                .ToList();
            for (int i = 0; i < victims.Count; i++)
                _retiredByName.Remove(victims[i]);
        }

        // 按应用名聚合多进程（如 chrome / msedge / Code）并汇入已退出进程的会话累计
        var byName = new Dictionary<string, AppAgg>(StringComparer.OrdinalIgnoreCase);
        foreach (var ret in _retiredByName.Values)
        {
            if (ret.SessionDown <= 0 && ret.SessionUp <= 0) continue;
            byName[ret.Name] = new AppAgg
            {
                Pid = 0,
                Name = ret.Name,
                ExePath = ret.ExePath,
                SessionDown = ret.SessionDown,
                SessionUp = ret.SessionUp,
                PrimaryWeight = -1,
            };
        }

        foreach (var (pid, st) in _pidStates)
        {
            if (string.IsNullOrWhiteSpace(st.Name)) continue;
            if (st.ActiveConnections == 0 && st.DownSpeed <= 0 && st.UpSpeed <= 0 && st.SessionDown == 0 && st.SessionUp == 0)
                continue;

            if (!byName.TryGetValue(st.Name, out var agg))
            {
                byName[st.Name] = new AppAgg
                {
                    Pid = pid,
                    Name = st.Name,
                    ExePath = st.ExePath,
                    DownSpeed = st.DownSpeed,
                    UpSpeed = st.UpSpeed,
                    SessionDown = st.SessionDown,
                    SessionUp = st.SessionUp,
                    ActiveConnections = st.ActiveConnections,
                    PrimaryWeight = st.DownSpeed + st.UpSpeed + st.ActiveConnections,
                };
            }
            else
            {
                double weight = st.DownSpeed + st.UpSpeed + st.ActiveConnections;
                if (agg.Pid == 0 || weight > agg.PrimaryWeight)
                {
                    agg.Pid = pid;
                    agg.PrimaryWeight = weight;
                }
                if (string.IsNullOrEmpty(agg.ExePath) && !string.IsNullOrEmpty(st.ExePath))
                    agg.ExePath = st.ExePath;
                agg.DownSpeed += st.DownSpeed;
                agg.UpSpeed += st.UpSpeed;
                agg.SessionDown += st.SessionDown;
                agg.SessionUp += st.SessionUp;
                agg.ActiveConnections += st.ActiveConnections;
            }
        }

        IEnumerable<AppAgg> selected;
        if (_needsAdmin)
        {
            selected = byName.Values
                .Where(a => a.ActiveConnections > 0)
                .OrderByDescending(a => a.ActiveConnections)
                .ThenBy(a => a.Name, StringComparer.OrdinalIgnoreCase)
                .Take(16);
        }
        else
        {
            var topLive = byName.Values
                .OrderByDescending(a => a.DownSpeed + a.UpSpeed)
                .ThenByDescending(a => a.SessionDown + a.SessionUp)
                .ThenByDescending(a => a.ActiveConnections)
                .ThenBy(a => a.Name, StringComparer.OrdinalIgnoreCase)
                .Take(12);
            var topCum = byName.Values
                .OrderByDescending(a => a.SessionDown + a.SessionUp)
                .ThenByDescending(a => a.DownSpeed + a.UpSpeed)
                .ThenBy(a => a.Name, StringComparer.OrdinalIgnoreCase)
                .Take(12);
            selected = topLive.Union(topCum);
        }

        _currentApps = selected
            .Select(a => new AppTrafficStat
            {
                Pid = a.Pid,
                Name = a.Name,
                ExePath = a.ExePath,
                DownSpeed = a.DownSpeed,
                UpSpeed = a.UpSpeed,
                SessionDown = a.SessionDown,
                SessionUp = a.SessionUp,
                ActiveConnections = a.ActiveConnections,
            })
            .ToArray();
    }

    private void TouchPidStateLocked(
        int pid,
        int conns,
        long dIn,
        long dOut,
        double sec,
        Func<int, (string Name, string ExePath)> resolveProcess)
    {
        if (!_pidStates.TryGetValue(pid, out var st))
        {
            var (name, exe) = resolveProcess(pid);
            if (string.IsNullOrWhiteSpace(name)) return;
            st = new PidTrafficState { Name = name, ExePath = exe };
            _pidStates[pid] = st;
        }
        else if (string.IsNullOrEmpty(st.ExePath))
        {
            var (name, exe) = resolveProcess(pid);
            if (!string.IsNullOrWhiteSpace(name)) st.Name = name;
            if (!string.IsNullOrEmpty(exe)) st.ExePath = exe;
        }

        st.ActiveConnections = conns;
        st.SessionDown += dIn;
        st.SessionUp += dOut;
        if (sec > 0 && (dIn > 0 || dOut > 0))
        {
            st.DownSpeed = dIn / sec;
            st.UpSpeed = dOut / sec;
        }
        st.LastSeenRound = _roundId;
    }

    private sealed class AppAgg
    {
        public int Pid;
        public string Name = "";
        public string ExePath = "";
        public double DownSpeed;
        public double UpSpeed;
        public long SessionDown;
        public long SessionUp;
        public int ActiveConnections;
        public double PrimaryWeight;
    }

    private static unsafe MIB_TCP6ROW ToTcp6Row(MIB_TCP6ROW_OWNER_PID* src)
    {
        MIB_TCP6ROW dst = default;
        dst.State = src->State;
        dst.LocalScopeId = src->LocalScopeId;
        dst.LocalPort = src->LocalPort;
        dst.RemoteScopeId = src->RemoteScopeId;
        dst.RemotePort = src->RemotePort;
        Buffer.MemoryCopy(src->LocalAddr, dst.LocalAddr, 16, 16);
        Buffer.MemoryCopy(src->RemoteAddr, dst.RemoteAddr, 16, 16);
        return dst;
    }

    // ==================== Windows iphlpapi.dll 原生结构与 P/Invoke ====================

    [StructLayout(LayoutKind.Sequential)]
    private struct MIB_TCPROW
    {
        public uint State;
        public uint LocalAddr;
        public uint LocalPort;
        public uint RemoteAddr;
        public uint RemotePort;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MIB_TCPROW_OWNER_PID
    {
        public uint State;
        public uint LocalAddr;
        public uint LocalPort;
        public uint RemoteAddr;
        public uint RemotePort;
        public uint OwningPid;
    }

    [StructLayout(LayoutKind.Sequential)]
    private unsafe struct MIB_TCP6ROW
    {
        public uint State;
        public fixed byte LocalAddr[16];
        public uint LocalScopeId;
        public uint LocalPort;
        public fixed byte RemoteAddr[16];
        public uint RemoteScopeId;
        public uint RemotePort;
    }

    [StructLayout(LayoutKind.Sequential)]
    private unsafe struct MIB_TCP6ROW_OWNER_PID
    {
        public fixed byte LocalAddr[16];
        public uint LocalScopeId;
        public uint LocalPort;
        public fixed byte RemoteAddr[16];
        public uint RemoteScopeId;
        public uint RemotePort;
        public uint State;
        public uint OwningPid;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MIB_UDPROW_OWNER_PID
    {
        public uint LocalAddr;
        public uint LocalPort;
        public uint OwningPid;
    }

    [StructLayout(LayoutKind.Sequential)]
    private unsafe struct MIB_UDP6ROW_OWNER_PID
    {
        public fixed byte LocalAddr[16];
        public uint LocalScopeId;
        public uint LocalPort;
        public uint OwningPid;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TCP_ESTATS_DATA_RW_v0
    {
        public byte EnableCollection;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TCP_ESTATS_DATA_ROD_v0
    {
        public ulong DataBytesOut;
        public ulong DataSegsOut;
        public ulong DataBytesIn;
        public ulong DataSegsIn;
        public ulong SegsOut;
        public ulong SegsIn;
        public uint SoftErrors;
        public uint SoftErrorReason;
        public uint SndUna;
        public uint SndNxt;
        public uint SndMax;
        public ulong ThruBytesAcked;
        public uint RcvNxt;
        public ulong ThruBytesReceived;
    }

    [DllImport("iphlpapi.dll", SetLastError = false)]
    private static extern uint GetExtendedTcpTable(
        [Out] byte[] pTcpTable,
        ref uint pdwSize,
        [MarshalAs(UnmanagedType.Bool)] bool bOrder,
        uint ulAf,
        int tableClass,
        uint reserved);

    [DllImport("iphlpapi.dll", SetLastError = false)]
    private static extern uint GetExtendedUdpTable(
        [Out] byte[] pUdpTable,
        ref uint pdwSize,
        [MarshalAs(UnmanagedType.Bool)] bool bOrder,
        uint ulAf,
        int tableClass,
        uint reserved);

    [DllImport("iphlpapi.dll", SetLastError = false)]
    private static extern uint SetPerTcpConnectionEStats(
        ref MIB_TCPROW row,
        int estatsType,
        ref TCP_ESTATS_DATA_RW_v0 rw,
        uint rwVersion,
        uint rwSize,
        uint offset);

    [DllImport("iphlpapi.dll", SetLastError = false)]
    private static extern uint GetPerTcpConnectionEStats(
        ref MIB_TCPROW row,
        int estatsType,
        ref TCP_ESTATS_DATA_RW_v0 rw,
        uint rwVersion,
        uint rwSize,
        IntPtr ros,
        uint rosVersion,
        uint rosSize,
        ref TCP_ESTATS_DATA_ROD_v0 rod,
        uint rodVersion,
        uint rodSize);

    [DllImport("iphlpapi.dll", SetLastError = false)]
    private static extern uint SetPerTcp6ConnectionEStats(
        ref MIB_TCP6ROW row,
        int estatsType,
        ref TCP_ESTATS_DATA_RW_v0 rw,
        uint rwVersion,
        uint rwSize,
        uint offset);

    [DllImport("iphlpapi.dll", SetLastError = false)]
    private static extern uint GetPerTcp6ConnectionEStats(
        ref MIB_TCP6ROW row,
        int estatsType,
        ref TCP_ESTATS_DATA_RW_v0 rw,
        uint rwVersion,
        uint rwSize,
        IntPtr ros,
        uint rosVersion,
        uint rosSize,
        ref TCP_ESTATS_DATA_ROD_v0 rod,
        uint rodVersion,
        uint rodSize);
}
