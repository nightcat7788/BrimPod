using System.Net;
using System.Net.Http;
using System.Text;
using Island.Core.Monitoring;

namespace Island.Tests;

internal static class LyricsEngineTests
{
    private sealed class StubHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        public int CallCount { get; private set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            CallCount++;
            return Task.FromResult(responder(request));
        }
    }

    public static void Run(Action<string, bool> check)
    {
        // 1. LRC 时间轴解析与 1.5s 翻译对齐
        string lrc = "[00:10.50]First line\n[00:15.250]Second line\n[00:22.00]Third line";
        string trans = "[00:10.70]第一行\n[00:15.10]第二行";
        var doc = LyricDocument.Parse(lrc, trans);
        check("LRC 解析 3 行且完成时间容差翻译匹配",
            doc.Lines.Count == 3
            && doc.Lines[0].Translation == "第一行"
            && doc.Lines[1].Translation == "第二行"
            && doc.Lines[2].Translation is null);

        var a0 = doc.ActiveAt(5.0);
        check("LRC 前奏时刻返回下一句预告", string.IsNullOrEmpty(a0.Current) && a0.Next == "First line");

        var a1 = doc.ActiveAt(16.0);
        check("LRC 二分查找命当前句与下一句",
            a1.Current == "Second line" && a1.Translation == "第二行" && a1.Next == "Third line");

        // 2. Apple Music "歌手 — 专辑" 拆分
        var split = MediaMetadataHelper.SplitArtistAlbum("周杰伦 — 范特西", "");
        check("MediaMetadataHelper 正确拆出歌手与专辑", split.Artist == "周杰伦" && split.Album == "范特西");

        // 3. SMTC 多标签切歌 1.5s 防抖
        var deb = new TrackDebounce();
        var t0 = new DateTimeOffset(2026, 11, 29, 12, 0, 0, TimeSpan.Zero);
        check("TrackDebounce 首次播放立即接受", deb.ShouldAccept("Song A", "Artist", true, 35.0, t0));
        check("TrackDebounce 播到一半突发 0.8s 异歌拒绝抢占", !deb.ShouldAccept("Ad Blip", "Browser", true, 12.0, t0.AddSeconds(0.5)));
        check("TrackDebounce 稳定持续超过 1.5s 后放行切歌", deb.ShouldAccept("Ad Blip", "Browser", true, 13.5, t0.AddSeconds(2.1)));
        check("TrackDebounce 从零起点新歌直接放行", deb.ShouldAccept("Song B", "Artist", true, 0.4, t0.AddSeconds(3.0)));

        // 4. LyricsClient HTTPS 查询与内存 LRU 缓存
        var handler = new StubHttpHandler(req =>
        {
            if (req.RequestUri!.AbsolutePath == "/api/get")
            {
                string json = """{"syncedLyrics":"[00:02.00]Hello LRCLIB\n[00:08.00]Bye"}""";
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(json, Encoding.UTF8, "application/json"),
                };
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });
        using var client = new LyricsClient(handler);
        var fetched = client.FetchAsync("TestTrack", "TestArtist", "TestAlbum", 180, CancellationToken.None).GetAwaiter().GetResult();
        var cached = client.FetchAsync("TestTrack", "TestArtist", "TestAlbum", 180, CancellationToken.None).GetAwaiter().GetResult();
        check("LyricsClient 解析 LRCLIB JSON 并命中 LRU 缓存",
            fetched is not null && fetched.Lines.Count == 2 && cached is not null && handler.CallCount == 1);

        // 5. 瞬时网络异常不写入负缓存，且 /api/search 中 0 时长条目不会压过精确时长条目
        bool failFirst = true;
        var searchHandler = new StubHttpHandler(req =>
        {
            if (failFirst)
            {
                failFirst = false;
                throw new HttpRequestException("transient network glitch");
            }
            if (req.RequestUri!.AbsolutePath == "/api/get")
                return new HttpResponseMessage(HttpStatusCode.NotFound);

            string arr = """
            [
              {"duration":0,"syncedLyrics":"[00:01.00]Wrong zero-duration entry"},
              {"duration":201,"syncedLyrics":"[00:01.00]Exact duration match"}
            ]
            """;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(arr, Encoding.UTF8, "application/json"),
            };
        });
        using var searchClient = new LyricsClient(searchHandler);
        var transientMiss = searchClient.FetchAsync("RetrySong", "RetryArtist", "", 200, CancellationToken.None).GetAwaiter().GetResult();
        var retryHit = searchClient.FetchAsync("RetrySong", "RetryArtist", "", 200, CancellationToken.None).GetAwaiter().GetResult();
        check("LyricsClient 瞬时异常不污染缓存且搜索优先选择真实时长匹配项",
            transientMiss is { Lines.Count: 0 }
            && retryHit is not null
            && retryHit.Lines.Count == 1
            && retryHit.Lines[0].Text == "Exact duration match");
    }
}
