using System;
using NAudio.CoreAudioApi;

namespace Island.App.Services;

/// <summary>
/// 音量监听：系统音量/静音变化（含默认播放设备热插拔切换）时触发事件。
/// 所有 NAudio COM 对象访问统一加锁，避免 UI 线程与轮询线程并发重入或热插拔后失效。
/// </summary>
public sealed class VolumeService : IDisposable
{
    private readonly object _gate = new();
    private readonly MMDeviceEnumerator _enumerator = new();
    private MMDevice? _device;
    private AudioEndpointVolume? _endpointVolume;
    private string? _deviceId;
    private System.Threading.Timer? _timer;
    private (float vol, bool mute)? _last;
    private volatile bool _micInUse;
    private bool _disposed;

    public void SetVolume(float v)
    {
        lock (_gate)
        {
            if (_disposed) return;
            try
            {
                var d = EnsureRenderDeviceLocked();
                if (d is not null)
                    d.AudioEndpointVolume.MasterVolumeLevelScalar = Math.Clamp(v, 0, 1);
            }
            catch { ResetDeviceLocked(); }
        }
    }

    public void SetMute(bool mute)
    {
        lock (_gate)
        {
            if (_disposed) return;
            try
            {
                var d = EnsureRenderDeviceLocked();
                if (d is not null)
                    d.AudioEndpointVolume.Mute = mute;
            }
            catch { ResetDeviceLocked(); }
        }
    }

    public (float vol, bool mute)? Current { get { lock (_gate) return _last; } }
    public bool IsMutedNow => Current?.mute ?? false;

    public bool? MicMuted
    {
        get
        {
            lock (_gate)
            {
                if (_disposed) return null;
                try
                {
                    using var ep = GetDefaultCaptureLocked();
                    return ep?.AudioEndpointVolume.Mute;
                }
                catch { return null; }
            }
        }
    }

    public bool ToggleMicMute()
    {
        lock (_gate)
        {
            if (_disposed) return false;
            try
            {
                using var ep = GetDefaultCaptureLocked();
                if (ep is null) return false;
                bool next = !ep.AudioEndpointVolume.Mute;
                ep.AudioEndpointVolume.Mute = next;
                return next;
            }
            catch { return false; }
        }
    }

    /// <summary>麦克风是否正在被占用（由后台周期刷新缓存，UI 线程读取零 COM 开销、零锁竞争）。</summary>
    public bool MicInUse => _micInUse;

    private bool ReadMicInUseLocked()
    {
        if (_disposed) return false;
        try
        {
            using var ep = GetDefaultCaptureLocked();
            if (ep is null) return false;
            var sessions = ep.AudioSessionManager.Sessions;
            for (int i = 0; i < sessions.Count; i++)
            {
                using var s = sessions[i];
                if (s.State == NAudio.CoreAudioApi.Interfaces.AudioSessionState.AudioSessionStateActive)
                    return true;
            }
        }
        catch { }
        return false;
    }

    private MMDevice? GetDefaultCaptureLocked()
    {
        try { return _enumerator.GetDefaultAudioEndpoint(DataFlow.Capture, Role.Multimedia); }
        catch
        {
            try { return _enumerator.GetDefaultAudioEndpoint(DataFlow.Capture, Role.Communications); }
            catch { return null; }
        }
    }

    private MMDevice? EnsureRenderDeviceLocked()
    {
        try
        {
            using var currentDefault = _enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
            if (_device is null || !string.Equals(_deviceId, currentDefault.ID, StringComparison.Ordinal))
            {
                ResetDeviceLocked();
                _device = _enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
                _deviceId = _device.ID;
                _endpointVolume = _device.AudioEndpointVolume;
                _endpointVolume.OnVolumeNotification += OnEndpointVolumeNotification;
            }
            return _device;
        }
        catch
        {
            ResetDeviceLocked();
            return null;
        }
    }

    private void OnEndpointVolumeNotification(AudioVolumeNotificationData data)
    {
        (float vol, bool mute)? notify = null;
        lock (_gate)
        {
            if (_disposed) return;
            var cur = (data.MasterVolume, data.Muted);
            if (_last is { } prev && (Math.Abs(cur.Item1 - prev.vol) > 0.002f || cur.Item2 != prev.mute))
                notify = cur;
            _last = cur;
        }
        if (notify is { } n) Changed?.Invoke(n.vol, n.mute);
    }

    private void ResetDeviceLocked()
    {
        if (_endpointVolume is not null)
        {
            try { _endpointVolume.OnVolumeNotification -= OnEndpointVolumeNotification; } catch { }
            _endpointVolume = null;
        }
        try { _device?.Dispose(); } catch { }
        _device = null;
        _deviceId = null;
    }

    public event Action<float, bool>? Changed;

    public void Start()
    {
        lock (_gate)
        {
            if (_disposed || _timer is not null) return;
            try
            {
                var d = EnsureRenderDeviceLocked();
                if (d is not null)
                    _last = (d.AudioEndpointVolume.MasterVolumeLevelScalar, d.AudioEndpointVolume.Mute);
                _micInUse = ReadMicInUseLocked();
            }
            catch { ResetDeviceLocked(); }

            // 音量变化主通道已走事件驱动（OnVolumeNotification 0ms 响应）；
            // 后台 3s 低频巡检仅负责默认设备热插拔检测与麦克风占用状态更新（较原 500ms 轮询降频 6 倍）。
            _timer = new System.Threading.Timer(_ => PollTick(), null, 3000, 3000);
        }
    }

    private void PollTick()
    {
        (float vol, bool mute)? notify = null;
        lock (_gate)
        {
            if (_disposed) return;
            try
            {
                var d = EnsureRenderDeviceLocked();
                if (d is not null)
                {
                    var cur = (d.AudioEndpointVolume.MasterVolumeLevelScalar, d.AudioEndpointVolume.Mute);
                    if (_last is { } prev && (Math.Abs(cur.Item1 - prev.vol) > 0.002f || cur.Item2 != prev.mute))
                        notify = cur;
                    _last = cur;
                }
            }
            catch
            {
                ResetDeviceLocked();
            }
            _micInUse = ReadMicInUseLocked();
        }
        if (notify is { } n) Changed?.Invoke(n.vol, n.mute);
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _timer?.Dispose();
            _timer = null;
            ResetDeviceLocked();
            try { _enumerator.Dispose(); } catch { }
        }
    }
}
