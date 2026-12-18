using System;
using System.Collections.Generic;
using System.Globalization;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Island.Core.Monitoring;

/// <summary>单行时间戳歌词（含可选翻译）。</summary>
public sealed record LyricLine(double TimeSec, string Text, string? Translation = null);

/// <summary>当前播放时刻命中的歌词快照。</summary>
public readonly record struct ActiveLyric(string Current, string Translation, string Next, double Progress)
{
    public static readonly ActiveLyric Empty = new("", "", "", 0);
}

/// <summary>
/// LRC 歌词解析器与时间轴同步模型（参考 DotIsle LYRICS-PORT 规则）：
/// - 支持 [mm:ss.xx] / [mm:ss.xxx] / 多标签行；
/// - 1500ms 单调就近对齐翻译文本；
/// - 二分查找返回当前句、译文、下一句及句内进度。
/// </summary>
public sealed class LyricDocument
{
    private static readonly Regex TagRegex = new(@"\[(\d{1,3}):(\d{2})(?:[.:](\d{1,3}))?\]", RegexOptions.Compiled);
    public IReadOnlyList<LyricLine> Lines { get; }

    public LyricDocument(IReadOnlyList<LyricLine> lines) => Lines = lines;

    public static LyricDocument Parse(string? syncedLrc, string? translatedLrc = null)
    {
        var primary = ParseRaw(syncedLrc);
        if (primary.Count == 0) return new LyricDocument(Array.Empty<LyricLine>());

        var secondary = ParseRaw(translatedLrc);
        if (secondary.Count > 0)
        {
            // 按时间点单调匹配译文（1.5 秒容差，不跨句乱配）
            int sIdx = 0;
            for (int i = 0; i < primary.Count; i++)
            {
                double t = primary[i].TimeSec;
                while (sIdx + 1 < secondary.Count && secondary[sIdx + 1].TimeSec <= t)
                    sIdx++;

                int best = -1;
                double bestDiff = 1.5;
                for (int k = Math.Max(0, sIdx - 2); k <= Math.Min(secondary.Count - 1, sIdx + 2); k++)
                {
                    double diff = Math.Abs(secondary[k].TimeSec - t);
                    if (diff <= bestDiff)
                    {
                        bestDiff = diff;
                        best = k;
                    }
                }
                if (best >= 0 && !string.Equals(secondary[best].Text, primary[i].Text, StringComparison.OrdinalIgnoreCase))
                    primary[i] = primary[i] with { Translation = secondary[best].Text };
            }
        }
        return new LyricDocument(primary);
    }

    private static List<LyricLine> ParseRaw(string? raw)
    {
        var list = new List<LyricLine>();
        if (string.IsNullOrWhiteSpace(raw)) return list;

        foreach (string line in raw.Split(new[] { "\r\n", "\n", "\r" }, StringSplitOptions.RemoveEmptyEntries))
        {
            var matches = TagRegex.Matches(line);
            if (matches.Count == 0) continue;

            int textStart = matches[^1].Index + matches[^1].Length;
            string text = textStart < line.Length ? line[textStart..].Trim() : "";
            if (string.IsNullOrWhiteSpace(text)) continue;

            foreach (Match m in matches)
            {
                if (!int.TryParse(m.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int min)) continue;
                if (!int.TryParse(m.Groups[2].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int sec)) continue;
                double frac = 0;
                if (m.Groups[3].Success)
                {
                    string f = m.Groups[3].Value;
                    if (int.TryParse(f, NumberStyles.Integer, CultureInfo.InvariantCulture, out int fv))
                        frac = f.Length == 3 ? fv / 1000.0 : f.Length == 2 ? fv / 100.0 : fv / 10.0;
                }
                list.Add(new LyricLine(min * 60.0 + sec + frac, text));
            }
        }
        list.Sort((a, b) => a.TimeSec.CompareTo(b.TimeSec));
        return list;
    }

    public ActiveLyric ActiveAt(double positionSec)
    {
        if (Lines.Count == 0 || !double.IsFinite(positionSec)) return ActiveLyric.Empty;
        if (positionSec < Lines[0].TimeSec)
            return new ActiveLyric("", "", Lines[0].Text, 0);

        int lo = 0, hi = Lines.Count - 1, hit = 0;
        while (lo <= hi)
        {
            int mid = lo + ((hi - lo) >> 1);
            if (Lines[mid].TimeSec <= positionSec + 0.08)
            {
                hit = mid;
                lo = mid + 1;
            }
            else
            {
                hi = mid - 1;
            }
        }

        var cur = Lines[hit];
        string next = hit + 1 < Lines.Count ? Lines[hit + 1].Text : "";
        double nextT = hit + 1 < Lines.Count ? Lines[hit + 1].TimeSec : cur.TimeSec + 4.0;
        double span = Math.Max(0.4, nextT - cur.TimeSec);
        double prog = Math.Clamp((positionSec - cur.TimeSec) / span, 0.0, 1.0);
        return new ActiveLyric(cur.Text, cur.Translation ?? "", next, prog);
    }
}

/// <summary>Apple Music 在缺失独立专辑名时，按首个 " — " 拆出歌手与专辑。</summary>
public static class MediaMetadataHelper
{
    public static (string Artist, string Album) SplitArtistAlbum(string artist, string album)
    {
        string a = (artist ?? "").Trim();
        string al = (album ?? "").Trim();
        if (al.Length == 0 && a.Length > 0)
        {
            int idx = a.IndexOf(" — ", StringComparison.Ordinal);
            if (idx > 0 && idx + 3 < a.Length)
                return (a[..idx].Trim(), a[(idx + 3)..].Trim());
        }
        return (a, al);
    }
}

/// <summary>
/// 浏览器多标签 SMTC 切歌 1.5s 防抖器（参考 DotIsle / BrimDeck）：
/// 避免网页广告或后台标签抢占媒体会话导致正在听的歌曲闪烁中断。
/// </summary>
public sealed class TrackDebounce
{
    private string _currentKey = "";
    private bool _wasPlaying;
    private string _pendingKey = "";
    private DateTimeOffset _pendingSince;

    public bool ShouldAccept(string title, string artist, bool isPlaying, double positionSec, DateTimeOffset now)
    {
        string key = $"{title?.Trim()}|{artist?.Trim()}";
        if (string.IsNullOrEmpty(title?.Trim()))
        {
            _currentKey = "";
            _wasPlaying = false;
            _pendingKey = "";
            return true;
        }

        if (_currentKey.Length == 0 || string.Equals(key, _currentKey, StringComparison.OrdinalIgnoreCase))
        {
            _currentKey = key;
            _wasPlaying = isPlaying;
            _pendingKey = "";
            return true;
        }

        // 新曲目且从头开始播放，或当前并非播放状态：立即接受
        if (!_wasPlaying || positionSec <= 2.5)
        {
            _currentKey = key;
            _wasPlaying = isPlaying;
            _pendingKey = "";
            return true;
        }

        // 正在播放中突发异歌且进度非起点：观察 1.5 秒仍稳定才切换
        if (!string.Equals(_pendingKey, key, StringComparison.OrdinalIgnoreCase))
        {
            _pendingKey = key;
            _pendingSince = now;
            return false;
        }
        if ((now - _pendingSince).TotalSeconds >= 1.5)
        {
            _currentKey = key;
            _wasPlaying = isPlaying;
            _pendingKey = "";
            return true;
        }
        return false;
    }
}

/// <summary>
/// 跨平台在线歌词客户端（LRCLIB 公开 HTTPS API + 内存 LRU 缓存，无网络依赖或超时时优雅退回空文档）。
/// </summary>
public sealed class LyricsClient : IDisposable
{
    private readonly HttpClient _http;
    private readonly bool _ownsHttp;
    private readonly object _cacheGate = new();
    private readonly Dictionary<string, LyricDocument> _cache = new(StringComparer.OrdinalIgnoreCase);
    private readonly Queue<string> _order = new();
    private const int MaxCachedTracks = 48;

    public LyricsClient(HttpMessageHandler? handler = null)
    {
        if (handler is not null)
        {
            _http = new HttpClient(handler, disposeHandler: false) { Timeout = TimeSpan.FromSeconds(4) };
            _ownsHttp = true;
        }
        else
        {
            var sockets = new SocketsHttpHandler
            {
                AllowAutoRedirect = false,
                PooledConnectionLifetime = TimeSpan.FromMinutes(10),
            };
            _http = new HttpClient(sockets, disposeHandler: true)
            {
                Timeout = TimeSpan.FromSeconds(4),
                MaxResponseContentBufferSize = 2 * 1024 * 1024,
            };
            // UA 用当前产品名、动态程序集版本与仓库地址
            _http.DefaultRequestHeaders.UserAgent.ParseAdd($"BrimPod/{AiQuotaEngine.CoreVersionString} (https://github.com/nightcat7788/BrimPod)");
            _ownsHttp = true;
        }
    }

    public async Task<LyricDocument?> FetchAsync(string title, string artist, string album, double durationSec, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(title)) return null;
        string key = $"{title.Trim()}|{artist.Trim()}|{Math.Round(durationSec)}";
        lock (_cacheGate)
        {
            if (_cache.TryGetValue(key, out var cached)) return cached;
        }

        LyricDocument? doc = null;
        bool definitiveResponse = false;
        try
        {
            string url = $"https://lrclib.net/api/get?track_name={Uri.EscapeDataString(title.Trim())}&artist_name={Uri.EscapeDataString(artist.Trim())}";
            if (!string.IsNullOrWhiteSpace(album))
                url += $"&album_name={Uri.EscapeDataString(album.Trim())}";
            if (durationSec > 5)
                url += $"&duration={Math.Round(durationSec).ToString(CultureInfo.InvariantCulture)}";

            using var resp = await _http.GetAsync(url, ct).ConfigureAwait(false);
            if (resp.IsSuccessStatusCode)
            {
                definitiveResponse = true;
                string json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                doc = ParseLrclibItem(json);
            }

            if (doc is null || doc.Lines.Count == 0)
            {
                string q = string.IsNullOrWhiteSpace(artist) ? title.Trim() : $"{title.Trim()} {artist.Trim()}";
                string searchUrl = $"https://lrclib.net/api/search?q={Uri.EscapeDataString(q)}";
                using var sResp = await _http.GetAsync(searchUrl, ct).ConfigureAwait(false);
                if (sResp.IsSuccessStatusCode)
                {
                    definitiveResponse = true;
                    string sJson = await sResp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                    doc = ParseLrclibSearch(sJson, durationSec);
                }
                else if (sResp.StatusCode == System.Net.HttpStatusCode.NotFound)
                {
                    definitiveResponse = true;
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch { }

        doc ??= new LyricDocument(Array.Empty<LyricLine>());
        // 仅在真正拿到歌词或服务端明确返回无匹配时才缓存；瞬时断网/超时不写入空歌词永久负缓存
        if (doc.Lines.Count > 0 || definitiveResponse)
        {
            lock (_cacheGate)
            {
                if (!_cache.ContainsKey(key))
                {
                    _cache[key] = doc;
                    _order.Enqueue(key);
                    while (_order.Count > MaxCachedTracks && _order.TryDequeue(out var old))
                        _cache.Remove(old);
                }
            }
        }
        return doc;
    }

    private static LyricDocument? ParseLrclibItem(string json)
    {
        try
        {
            using var j = JsonDocument.Parse(json);
            if (j.RootElement.ValueKind != JsonValueKind.Object) return null;
            string? synced = j.RootElement.TryGetProperty("syncedLyrics", out var sl) ? sl.GetString() : null;
            if (string.IsNullOrWhiteSpace(synced)) return null;
            return LyricDocument.Parse(synced);
        }
        catch { return null; }
    }

    private static LyricDocument? ParseLrclibSearch(string json, double durationSec)
    {
        try
        {
            using var j = JsonDocument.Parse(json);
            if (j.RootElement.ValueKind != JsonValueKind.Array) return null;
            string? bestSynced = null;
            double bestDiff = double.MaxValue;
            foreach (var item in j.RootElement.EnumerateArray())
            {
                string? synced = item.TryGetProperty("syncedLyrics", out var sl) ? sl.GetString() : null;
                if (string.IsNullOrWhiteSpace(synced)) continue;
                double d = item.TryGetProperty("duration", out var dur) && dur.ValueKind == JsonValueKind.Number
                    ? dur.GetDouble() : 0;
                double diff;
                if (durationSec > 5)
                {
                    if (d <= 5)
                    {
                        diff = 600.0; // 无时长条目降为低优兜底，绝不能以 diff=0 抢占后面时长精确匹配的真曲目
                    }
                    else
                    {
                        diff = Math.Abs(d - durationSec);
                        if (diff > 25.0) continue; // 时长偏差超 25 秒（如 DJ 串烧 / Live 长版）跳过
                    }
                }
                else
                {
                    diff = 0;
                }
                if (diff < bestDiff)
                {
                    bestDiff = diff;
                    bestSynced = synced;
                    if (diff < 2.0) break;
                }
            }
            return bestSynced is not null ? LyricDocument.Parse(bestSynced) : null;
        }
        catch { return null; }
    }

    public void Dispose()
    {
        if (_ownsHttp) _http.Dispose();
    }
}
