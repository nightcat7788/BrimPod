using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Island.Core.Monitoring;

namespace Island.Avalonia;

/// <summary>macOS 系统媒体会话快照（对齐 Windows 版 MediaSnapshot）。</summary>
public sealed record MacMediaSnapshot
{
    public bool HasMedia { get; init; }
    public bool IsPlaying { get; init; }
    public string Title { get; init; } = "";
    public string Artist { get; init; } = "";
    public string Album { get; init; } = "";
    public string AppName { get; init; } = "";
    public double PositionSeconds { get; init; }
    public double DurationSeconds { get; init; }
    public string LyricCurrent { get; init; } = "";
    public string LyricTrans { get; init; } = "";
    public string LyricNext { get; init; } = "";
    /// <summary>专辑封面原始图片字节（按曲目缓存，换曲时自动刷新）。</summary>
    public byte[]? ArtworkBytes { get; init; }
}

/// <summary>
/// macOS 媒体控制与律动频谱服务（对齐 Windows 版 MediaService）：
/// - 在 macOS 上通过后台 osascript 按需轮询 Apple Music / Spotify 播放状态并提取真实专辑封面；
/// - 支持播放/暂停、上一曲、下一曲控制；
/// - 播放中驱动 16 段平滑音频律动条（无录音权限弹窗打扰）。
/// </summary>
public sealed class MacMediaService : IDisposable
{
    private static readonly HttpClient ArtworkHttp = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = true,
        MaxAutomaticRedirections = 3,
        PooledConnectionLifetime = TimeSpan.FromMinutes(10),
    })
    {
        Timeout = TimeSpan.FromSeconds(2.5),
        MaxResponseContentBufferSize = 4 * 1024 * 1024,
    };
    private readonly object _gate = new();
    private MacMediaSnapshot _current = new();
    private string _activePlayer = "";
    private string _artworkTrackKey = "";
    private int _artworkMissCount;
    private string? _artworkPendingKey;
    private byte[]? _artworkCache;
    private readonly LyricsClient _lyrics = new();
    private LyricDocument _lyricDoc = new(Array.Empty<LyricLine>());
    private string _lyricTrackKey = "";
    private CancellationTokenSource? _lyricCts;
    private const int ActivePollMs = 1500;
    private const int BackoffPollMs = 4500;

    private Timer? _pollTimer;
    private bool _wanted;
    private bool _activeView = true;
    private int _currentIntervalMs = ActivePollMs;
    private bool _disposed;
    private int _polling;
    private double _phase;

    public event Action<MacMediaSnapshot>? Updated;

    public MacMediaSnapshot Current { get { lock (_gate) return _current; } }

    /// <summary>
    /// 控制媒体轮询开关与退避模式：
    /// 媒体/展开视图且正在播放时保持 1.5s 轮询（流畅进度条与歌词）；
    /// 暂停态或仅因宠物情境联动需要（<paramref name="activeView"/>=false）时退避至 4.5s，降低 osascript 子进程频率。
    /// </summary>
    public void SetWanted(bool wanted, bool activeView = true)
    {
        lock (_gate)
        {
            if (_disposed) return;
            if (!wanted)
            {
                if (!_wanted) return;
                _wanted = false;
                _activeView = activeView;
                _pollTimer?.Dispose();
                _pollTimer = null;
                return;
            }
            bool wasWanted = _wanted;
            bool becameActiveView = activeView && !_activeView;
            _wanted = true;
            _activeView = activeView;
            int desiredMs = (_activeView && _current.IsPlaying) ? ActivePollMs : BackoffPollMs;
            if (!wasWanted)
            {
                _currentIntervalMs = desiredMs;
                _pollTimer = new Timer(_ => Poll(), null, 0, desiredMs);
            }
            else if (becameActiveView)
            {
                _currentIntervalMs = desiredMs;
                _pollTimer?.Change(0, desiredMs);
            }
            else if (_currentIntervalMs != desiredMs)
            {
                _currentIntervalMs = desiredMs;
                _pollTimer?.Change(desiredMs, desiredMs);
            }
        }
    }

    public void CopyBars(double[] dest)
    {
        bool playing = Current.IsPlaying;
        _phase += playing ? 0.24 : 0.05;
        for (int i = 0; i < dest.Length; i++)
        {
            if (!playing)
            {
                dest[i] = dest[i] * 0.8 + 0.12 * 0.2;
                continue;
            }
            double wave = 0.48
                + 0.28 * Math.Sin(_phase * 1.15 + i * 0.62)
                + 0.18 * Math.Cos(_phase * 1.73 - i * 0.41);
            double target = Math.Clamp(wave, 0.14, 0.98);
            dest[i] = dest[i] * 0.55 + target * 0.45;
        }
    }

    public void TogglePlayPause() => RunPlayerCommand("playpause");
    public void NextTrack() => RunPlayerCommand("next track");
    public void PreviousTrack() => RunPlayerCommand("previous track");

    public void SeekTo(double seconds)
    {
        if (!OperatingSystem.IsMacOS()) return;
        double clamped = Math.Max(0, seconds);
        string app;
        lock (_gate) app = _activePlayer;
        if (string.IsNullOrEmpty(app)) app = "Music";
        _ = Task.Run(() =>
        {
            string secStr = clamped.ToString("F1", CultureInfo.InvariantCulture);
            RunOsascript($"tell application \"{app}\" to set player position to {secStr}");
            Thread.Sleep(150);
            Poll();
        });
    }

    private void RunPlayerCommand(string verb)
    {
        if (!OperatingSystem.IsMacOS()) return;
        string app;
        lock (_gate) app = _activePlayer;
        if (string.IsNullOrEmpty(app)) app = "Music";
        _ = Task.Run(() =>
        {
            RunOsascript($"tell application \"{app}\" to {verb}");
            Thread.Sleep(180);
            Poll();
        });
    }

    private void Poll()
    {
        if (!OperatingSystem.IsMacOS() || _disposed) return;
        if (Interlocked.CompareExchange(ref _polling, 1, 0) != 0) return;
        try
        {
            // 先通过 NSRunningApplication 进程内 O(1) 判断播放器是否运行，未运行时实现零 osascript 子进程
            MacMediaSnapshot? snap = null;
            if (MacInterop.IsAppRunningByBundleId("com.apple.Music"))
                snap = QueryAppleScriptPlayer("Music", "Apple Music");
            if (snap is null && MacInterop.IsAppRunningByBundleId("com.spotify.client"))
                snap = QueryAppleScriptPlayer("Spotify", "Spotify");
            snap ??= new MacMediaSnapshot();

            bool changed;
            lock (_gate)
            {
                if (_disposed) return;
                changed = _current != snap;
                _current = snap;
                int nextMs = (_activeView && snap.IsPlaying) ? ActivePollMs : BackoffPollMs;
                if (_wanted && _pollTimer is not null && nextMs != _currentIntervalMs)
                {
                    _currentIntervalMs = nextMs;
                    _pollTimer.Change(nextMs, nextMs);
                }
            }
            if (changed) Updated?.Invoke(snap);
        }
        catch { }
        finally { Volatile.Write(ref _polling, 0); }
    }

    private MacMediaSnapshot? QueryAppleScriptPlayer(string appId, string displayName)
    {
        string script =
            $"if application \"{appId}\" is running then\n" +
            $"  set sep to ASCII character 31\n" +
            $"  tell application \"{appId}\"\n" +
            $"    set st to player state as string\n" +
            $"    if st is \"playing\" or st is \"paused\" then\n" +
            $"      set tName to name of current track\n" +
            $"      set tArt to artist of current track\n" +
            $"      set pPos to player position\n" +
            $"      set tDur to duration of current track\n" +
            $"      return st & sep & tName & sep & tArt & sep & pPos & sep & tDur\n" +
            $"    end if\n" +
            $"  end tell\n" +
            $"end if\n" +
            $"return \"\"";
        string? output = RunOsascript(script);
        if (string.IsNullOrWhiteSpace(output)) return null;
        string[] parts = output.Trim().Split('\u001f');
        if (parts.Length < 3) return null;

        bool playing = parts[0].Equals("playing", StringComparison.OrdinalIgnoreCase);
        double pos = parts.Length >= 4 && double.TryParse(parts[3], System.Globalization.NumberStyles.Float,
            System.Globalization.CultureInfo.InvariantCulture, out var pv) ? pv : 0;
        double dur = parts.Length >= 5 && double.TryParse(parts[4], System.Globalization.NumberStyles.Float,
            System.Globalization.CultureInfo.InvariantCulture, out var dv) ? dv : 0;
        // Spotify AppleScript track duration 恒为毫秒（此前 dur > 36000 守卫会让 <=36 秒短曲目被当成 30000 秒显示为 8 小时）
        if (appId == "Spotify") dur /= 1000.0;

        lock (_gate) _activePlayer = appId;
        string title = parts[1].Trim();
        (string artist, string album) = MediaMetadataHelper.SplitArtistAlbum(parts[2].Trim(), "");

        string lyricKey = title + "|" + artist;
        CancellationTokenSource? oldCts = null;
        CancellationTokenSource? newCts = null;
        LyricDocument lyricDocSnapshot;
        lock (_gate)
        {
            if (!string.Equals(lyricKey, _lyricTrackKey, StringComparison.Ordinal))
            {
                _lyricTrackKey = lyricKey;
                _lyricDoc = new LyricDocument(Array.Empty<LyricLine>());
                oldCts = _lyricCts;
                _lyricCts = null;
                if (!string.IsNullOrEmpty(title) && !_disposed)
                {
                    newCts = new CancellationTokenSource();
                    _lyricCts = newCts;
                }
            }
            lyricDocSnapshot = _lyricDoc;
        }
        if (oldCts is not null)
        {
            try { oldCts.Cancel(); } catch { }
            try { oldCts.Dispose(); } catch { }
        }
        if (newCts is not null)
        {
            var cts = newCts;
            var token = cts.Token;
            string fetchKey = lyricKey;
            _ = Task.Run(async () =>
            {
                try
                {
                    var doc = await _lyrics.FetchAsync(title, artist, album, dur, token).ConfigureAwait(false);
                    if (doc is not null && !token.IsCancellationRequested)
                    {
                        lock (_gate)
                        {
                            if (!_disposed && _lyricTrackKey == fetchKey)
                                _lyricDoc = doc;
                        }
                    }
                }
                catch { }
            });
        }
        var activeLyric = lyricDocSnapshot.ActiveAt(Math.Max(0, pos));

        byte[]? art = FetchArtworkCached(appId, title, artist);
        return new MacMediaSnapshot
        {
            HasMedia = true,
            IsPlaying = playing,
            Title = title,
            Artist = artist,
            Album = album,
            AppName = displayName,
            PositionSeconds = Math.Max(0, pos),
            DurationSeconds = Math.Max(0, dur),
            LyricCurrent = activeLyric.Current,
            LyricTrans = activeLyric.Translation,
            LyricNext = activeLyric.Next,
            ArtworkBytes = art,
        };
    }

    private byte[]? FetchArtworkCached(string appId, string title, string artist)
    {
        string key = $"{appId}|{title}|{artist}";
        lock (_gate)
        {
            if (string.Equals(_artworkTrackKey, key, StringComparison.Ordinal))
                return _artworkCache;
        }

        byte[]? bytes = null;
        try
        {
            if (appId == "Music")
            {
                string cacheDir = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MyIsland");
                Directory.CreateDirectory(cacheDir);
                string tmp = Path.Combine(cacheDir, $"mac-artwork-{Guid.NewGuid():N}.img");
                string safePath = tmp.Replace("\\", "\\\\").Replace("\"", "\\\"");
                string script =
                    $"tell application \"Music\"\n" +
                    $"  if (count of artworks of current track) > 0 then\n" +
                    $"    set rawData to raw data of artwork 1 of current track\n" +
                    $"    set fRef to open for access (POSIX file \"{safePath}\") with write permission\n" +
                    $"    set eof of fRef to 0\n" +
                    $"    write rawData to fRef\n" +
                    $"    close access fRef\n" +
                    $"    return \"ok\"\n" +
                    $"  end if\n" +
                    $"end tell\n" +
                    $"return \"\"";
                if (RunOsascript(script)?.Trim() == "ok" && File.Exists(tmp))
                {
                    var fi = new FileInfo(tmp);
                    if (fi.Length is > 32 and <= 4 * 1024 * 1024)
                        bytes = File.ReadAllBytes(tmp);
                }
                try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
            }
            else if (appId == "Spotify")
            {
                string? url = RunOsascript("tell application \"Spotify\" to return artwork url of current track")?.Trim();
                if (!string.IsNullOrEmpty(url) && Uri.TryCreate(url, UriKind.Absolute, out var uri)
                    && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp))
                {
                    var data = ArtworkHttp.GetByteArrayAsync(uri).GetAwaiter().GetResult();
                    if (data.Length is > 32 and <= 4 * 1024 * 1024)
                        bytes = data;
                }
            }
        }
        catch { }

        lock (_gate)
        {
            if (_artworkPendingKey != key)
            {
                _artworkPendingKey = key;
                _artworkMissCount = 0;
            }
            if (bytes is not null)
            {
                _artworkTrackKey = key;
                _artworkCache = bytes;
                _artworkMissCount = 0;
            }
            else
            {
                // 切歌首拍播放器封面可能尚未就绪：允许再重试 2 轮，之后再锁存空结果避免每拍重复请求
                _artworkMissCount++;
                if (_artworkMissCount >= 3)
                {
                    _artworkTrackKey = key;
                    _artworkCache = null;
                }
            }
        }
        return bytes;
    }

    private static string? RunOsascript(string script)
    {
        try
        {
            var psi = new ProcessStartInfo("osascript")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            psi.ArgumentList.Add("-e");
            psi.ArgumentList.Add(script);
            using var proc = Process.Start(psi);
            if (proc is null) return null;
            // 并发排空 stdout/stderr，防止 stderr 满缓冲或 osascript 阻塞导致永久卡死
            var outTask = proc.StandardOutput.ReadToEndAsync();
            var errTask = proc.StandardError.ReadToEndAsync();
            if (!proc.WaitForExit(1500))
            {
                try { proc.Kill(true); } catch { }
                try { proc.WaitForExit(300); } catch { }
                return null;
            }
            string stdout = outTask.Wait(300) ? outTask.Result : "";
            errTask.Wait(100);
            return proc.ExitCode == 0 ? stdout : null;
        }
        catch { return null; }
    }

    public void Dispose()
    {
        CancellationTokenSource? cts;
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _pollTimer?.Dispose();
            _pollTimer = null;
            cts = _lyricCts;
            _lyricCts = null;
        }
        try { cts?.Cancel(); cts?.Dispose(); } catch { }
        try { _lyrics.Dispose(); } catch { }
    }
}
