using System;
using System.Collections.Concurrent;
using System.Threading;
using NAudio.CoreAudioApi;

namespace Island.App.Services;

/// <summary>
/// 音量监听：系统音量/静音变化（含默认播放设备热插拔切换）时触发事件。
/// 所有 CoreAudio 本地 COM 接口（IMMDeviceEnumerator / IAudioEndpointVolume）均绑定在单一后台 MTA 线程访问，
/// 彻底消除 WPF STA 线程跨套间调用抛 E_NOINTERFACE 以及锁内退订 OnVolumeNotification 与 AudioSes.dll 回调互锁死锁。
/// </summary>
public sealed class VolumeService : IDisposable
{
    private readonly object _stateGate = new();
    private MMDeviceEnumerator? _enumerator;
    private MMDevice? _device;
    private AudioEndpointVolume? _endpointVolume;
    private string? _deviceId;
    private Timer? _timer;
    private BlockingCollection<Action>? _workQueue;
    private Thread? _worker;
    private (float vol, bool mute)? _last;
    private volatile int _micMutedState = -1; // -1: unknown/null, 0: unmuted, 1: muted
    private volatile bool _micInUse;
    private volatile bool _disposed;
    private int _pollQueued;

    private MMDeviceEnumerator EnsureEnumeratorOnWorker() => _enumerator ??= new MMDeviceEnumerator();

    public void SetVolume(float v)
    {
        if (_disposed) return;
        float clamped = Math.Clamp(v, 0f, 1f);
        lock (_stateGate)
        {
            if (_last is { } prev) _last = (clamped, prev.mute);
        }
        EnqueueWork(() =>
        {
            try
            {
                var d = EnsureRenderDeviceOnWorker();
                if (d is not null)
                    d.AudioEndpointVolume.MasterVolumeLevelScalar = clamped;
            }
            catch { ResetDeviceOnWorker(); }
        });
    }

    public void SetMute(bool mute)
    {
        if (_disposed) return;
        lock (_stateGate)
        {
            if (_last is { } prev) _last = (prev.vol, mute);
        }
        EnqueueWork(() =>
        {
            try
            {
                var d = EnsureRenderDeviceOnWorker();
                if (d is not null)
                    d.AudioEndpointVolume.Mute = mute;
            }
            catch { ResetDeviceOnWorker(); }
        });
    }

    public (float vol, bool mute)? Current { get { lock (_stateGate) return _last; } }
    public bool IsMutedNow => Current?.mute ?? false;

    public bool? MicMuted => _micMutedState switch
    {
        0 => false,
        1 => true,
        _ => null,
    };

    public bool ToggleMicMute()
    {
        if (_disposed) return false;
        bool next = _micMutedState != 1;
        _micMutedState = next ? 1 : 0;
        EnqueueWork(() =>
        {
            try
            {
                using var ep = GetDefaultCaptureOnWorker();
                if (ep is null) { _micMutedState = -1; return; }
                ep.AudioEndpointVolume.Mute = next;
                _micMutedState = ep.AudioEndpointVolume.Mute ? 1 : 0;
            }
            catch { _micMutedState = -1; }
        });
        return next;
    }

    /// <summary>麦克风是否正在被占用（由后台周期刷新缓存，UI 线程读取零 COM 开销、零锁竞争）。</summary>
    public bool MicInUse => _micInUse;

    private void RefreshMicStateOnWorker()
    {
        if (_disposed) return;
        bool inUse = false;
        int mutedState = -1;
        try
        {
            using var ep = GetDefaultCaptureOnWorker();
            if (ep is not null)
            {
                try { mutedState = ep.AudioEndpointVolume.Mute ? 1 : 0; } catch { }
                var sessions = ep.AudioSessionManager.Sessions;
                for (int i = 0; i < sessions.Count; i++)
                {
                    using var s = sessions[i];
                    if (s.State == NAudio.CoreAudioApi.Interfaces.AudioSessionState.AudioSessionStateActive)
                    {
                        inUse = true;
                        break;
                    }
                }
            }
        }
        catch { }
        _micInUse = inUse;
        _micMutedState = mutedState;
    }

    private MMDevice? GetDefaultCaptureOnWorker()
    {
        var enumerator = EnsureEnumeratorOnWorker();
        try { return enumerator.GetDefaultAudioEndpoint(DataFlow.Capture, Role.Multimedia); }
        catch
        {
            try { return enumerator.GetDefaultAudioEndpoint(DataFlow.Capture, Role.Communications); }
            catch { return null; }
        }
    }

    private MMDevice? EnsureRenderDeviceOnWorker()
    {
        try
        {
            var enumerator = EnsureEnumeratorOnWorker();
            using var currentDefault = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
            if (_device is null || !string.Equals(_deviceId, currentDefault.ID, StringComparison.Ordinal))
            {
                ResetDeviceOnWorker();
                _device = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
                _deviceId = _device.ID;
                _endpointVolume = _device.AudioEndpointVolume;
                _endpointVolume.OnVolumeNotification += OnEndpointVolumeNotification;
            }
            return _device;
        }
        catch
        {
            ResetDeviceOnWorker();
            return null;
        }
    }

    private void OnEndpointVolumeNotification(AudioVolumeNotificationData data)
    {
        if (_disposed) return;
        (float vol, bool mute)? notify = null;
        lock (_stateGate)
        {
            if (_disposed) return;
            var cur = (data.MasterVolume, data.Muted);
            if (_last is { } prev && (Math.Abs(cur.Item1 - prev.vol) > 0.002f || cur.Item2 != prev.mute))
                notify = cur;
            _last = cur;
        }
        if (notify is { } n) Changed?.Invoke(n.vol, n.mute);
    }

    // 注意：必须在未持有 _stateGate 时执行退订与 Dispose，防止 AudioSes.dll 回调线程等待 _stateGate 形成 AB-BA 死锁
    private void ResetDeviceOnWorker()
    {
        var epv = _endpointVolume;
        _endpointVolume = null;
        if (epv is not null)
        {
            try { epv.OnVolumeNotification -= OnEndpointVolumeNotification; } catch { }
        }
        var dev = _device;
        _device = null;
        _deviceId = null;
        try { dev?.Dispose(); } catch { }
    }

    public event Action<float, bool>? Changed;

    public void Start()
    {
        lock (_stateGate)
        {
            if (_disposed || _worker is not null) return;
            var queue = new BlockingCollection<Action>(new ConcurrentQueue<Action>());
            _workQueue = queue;
            var worker = new Thread(() => RunWorkerLoop(queue))
            {
                Name = "BrimPod.CoreAudio",
                IsBackground = true,
            };
            try { worker.SetApartmentState(ApartmentState.MTA); } catch { }
            worker.Start();
            _worker = worker;
            _timer = new Timer(_ => QueuePoll(), null, 0, 3000);
        }
    }

    private void EnqueueWork(Action action)
    {
        if (_disposed) return;
        var q = _workQueue;
        if (q is null || q.IsAddingCompleted) return;
        try { q.Add(action); } catch { }
    }

    private void QueuePoll()
    {
        if (_disposed) return;
        if (Interlocked.Exchange(ref _pollQueued, 1) != 0) return;
        EnqueueWork(() =>
        {
            try { PollTickOnWorker(); }
            finally { Volatile.Write(ref _pollQueued, 0); }
        });
    }

    private void RunWorkerLoop(BlockingCollection<Action> queue)
    {
        try
        {
            foreach (var work in queue.GetConsumingEnumerable())
            {
                if (_disposed) break;
                try { work(); } catch { }
            }
        }
        catch { }
        finally
        {
            ResetDeviceOnWorker();
            try { _enumerator?.Dispose(); } catch { }
            _enumerator = null;
        }
    }

    private void PollTickOnWorker()
    {
        if (_disposed) return;
        (float vol, bool mute)? notify = null;
        try
        {
            var d = EnsureRenderDeviceOnWorker();
            if (d is not null)
            {
                var cur = (d.AudioEndpointVolume.MasterVolumeLevelScalar, d.AudioEndpointVolume.Mute);
                lock (_stateGate)
                {
                    if (!_disposed)
                    {
                        if (_last is { } prev && (Math.Abs(cur.Item1 - prev.vol) > 0.002f || cur.Item2 != prev.mute))
                            notify = cur;
                        _last = cur;
                    }
                }
            }
        }
        catch
        {
            ResetDeviceOnWorker();
        }
        RefreshMicStateOnWorker();
        if (notify is { } n) Changed?.Invoke(n.vol, n.mute);
    }

    public void Dispose()
    {
        Timer? timer;
        BlockingCollection<Action>? queue;
        lock (_stateGate)
        {
            if (_disposed) return;
            _disposed = true;
            timer = _timer;
            _timer = null;
            queue = _workQueue;
            _workQueue = null;
        }
        try { timer?.Dispose(); } catch { }
        try { queue?.CompleteAdding(); } catch { }
    }
}
