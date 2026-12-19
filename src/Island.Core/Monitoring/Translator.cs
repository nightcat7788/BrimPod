using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace Island.Core.Monitoring;

public sealed record TranslationResult(bool Success, string Text, string SourceLabel, string? Error = null);

/// <summary>
/// 轻量跨平台翻译核心（Windows / macOS 共用）：
/// - 默认走 MyMemory 免费只读接口（无需 Key，限制长度与 1 MiB 响应上限）；
/// - 若用户配置了自定义 OpenAI 兼容 HTTPS 接口与 API Key，则优先走自定义接口。
/// </summary>
public static class Translator
{
    public const int MaxInputChars = 1200;

    private static readonly Lazy<HttpClient> SharedHttp = new(() =>
    {
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            PooledConnectionLifetime = TimeSpan.FromMinutes(10),
        };
        var client = new HttpClient(handler, disposeHandler: true)
        {
            Timeout = TimeSpan.FromSeconds(10),
            MaxResponseContentBufferSize = 1024 * 1024,
        };
        client.DefaultRequestHeaders.UserAgent.ParseAdd($"BrimPod-Translate/{AiQuotaEngine.CoreVersionString}");
        return client;
    });

    public static bool IsSafeHttpsEndpoint(string? url)
        => !string.IsNullOrWhiteSpace(url)
           && Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri)
           && uri.Scheme == Uri.UriSchemeHttps
           && !string.IsNullOrWhiteSpace(uri.Host);

    public static async Task<TranslationResult> TranslateAsync(
        string text,
        string targetLang = "zh-CN",
        string? customApiUrl = null,
        string? customApiKey = null,
        HttpClient? httpClient = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(text))
            return new TranslationResult(false, "", "", "没有可翻译的文本");

        string trimmed = text.Trim();
        if (trimmed.Length > MaxInputChars)
            trimmed = trimmed[..MaxInputChars];

        string target = NormalizeTargetLang(targetLang);
        var client = httpClient ?? SharedHttp.Value;

        if (!string.IsNullOrWhiteSpace(customApiUrl) && !string.IsNullOrWhiteSpace(customApiKey))
        {
            if (!IsSafeHttpsEndpoint(customApiUrl))
                return new TranslationResult(false, "", "自定义 API", "自定义翻译接口必须使用 HTTPS");
            return await TranslateViaOpenAiAsync(client, customApiUrl.Trim(), customApiKey.Trim(), trimmed, target, ct)
                .ConfigureAwait(false);
        }

        return await TranslateViaMyMemoryAsync(client, trimmed, target, ct).ConfigureAwait(false);
    }

    public static string NormalizeTargetLang(string? lang) => (lang ?? "").Trim().ToLowerInvariant() switch
    {
        "en" or "en-us" or "en-gb" => "en",
        "ja" or "ja-jp" => "ja",
        "zh-tw" or "zh-hant" => "zh-TW",
        _ => "zh-CN",
    };

    private static async Task<TranslationResult> TranslateViaMyMemoryAsync(
        HttpClient client, string text, string target, CancellationToken ct)
    {
        try
        {
            string source = LooksMostlyCjk(text) && target.StartsWith("zh", StringComparison.OrdinalIgnoreCase)
                ? "zh-CN"
                : (LooksMostlyCjk(text) ? "auto" : "en");
            // MyMemory 不接受 auto，英文源与中文互译最稳；混合文本回退 autodetect
            if (source == "auto") source = "autodetect";
            string url = $"https://api.mymemory.translated.net/get?q={Uri.EscapeDataString(text)}&langpair={Uri.EscapeDataString(source)}|{Uri.EscapeDataString(target)}";
            using var resp = await client.GetAsync(url, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
                return new TranslationResult(false, "", "MyMemory", $"HTTP {(int)resp.StatusCode}");
            string json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            return ParseMyMemoryJson(json);
        }
        catch (TaskCanceledException)
        {
            return new TranslationResult(false, "", "MyMemory", "翻译超时");
        }
        catch (Exception ex)
        {
            return new TranslationResult(false, "", "MyMemory", ex.Message);
        }
    }

    private static async Task<TranslationResult> TranslateViaOpenAiAsync(
        HttpClient client, string endpoint, string apiKey, string text, string target, CancellationToken ct)
    {
        try
        {
            string url = endpoint.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase)
                ? endpoint
                : endpoint.TrimEnd('/') + "/chat/completions";
            string payload = JsonSerializer.Serialize(new
            {
                model = "gpt-4o-mini",
                temperature = 0.1,
                messages = new object[]
                {
                    new { role = "system", content = $"Translate the user text into {target}. Return only the translation." },
                    new { role = "user", content = text },
                },
            });
            using var req = new HttpRequestMessage(HttpMethod.Post, url)
            {
                Content = new StringContent(payload, Encoding.UTF8, "application/json"),
            };
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
            using var resp = await client.SendAsync(req, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
                return new TranslationResult(false, "", "自定义 API", $"HTTP {(int)resp.StatusCode}");
            string json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            return ParseOpenAiJson(json);
        }
        catch (TaskCanceledException)
        {
            return new TranslationResult(false, "", "自定义 API", "翻译超时");
        }
        catch (Exception ex)
        {
            return new TranslationResult(false, "", "自定义 API", ex.Message);
        }
    }

    public static TranslationResult ParseMyMemoryJson(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.TryGetProperty("responseData", out var data)
                && data.ValueKind == JsonValueKind.Object
                && data.TryGetProperty("translatedText", out var tt)
                && tt.ValueKind == JsonValueKind.String)
            {
                string val = (tt.GetString() ?? "").Trim();
                if (val.Length > 0)
                    return new TranslationResult(true, val, "MyMemory");
            }
            return new TranslationResult(false, "", "MyMemory", "未返回译文");
        }
        catch (JsonException)
        {
            return new TranslationResult(false, "", "MyMemory", "译文解析失败");
        }
    }

    public static TranslationResult ParseOpenAiJson(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.TryGetProperty("choices", out var choices)
                && choices.ValueKind == JsonValueKind.Array
                && choices.GetArrayLength() > 0)
            {
                var msg = choices[0].GetProperty("message");
                if (msg.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.String)
                {
                    string val = (content.GetString() ?? "").Trim();
                    if (val.Length > 0)
                        return new TranslationResult(true, val, "自定义 API");
                }
            }
            return new TranslationResult(false, "", "自定义 API", "未返回译文");
        }
        catch (Exception)
        {
            return new TranslationResult(false, "", "自定义 API", "译文解析失败");
        }
    }

    private static bool LooksMostlyCjk(string s)
    {
        int cjk = 0, total = 0;
        foreach (char c in s)
        {
            if (char.IsWhiteSpace(c) || char.IsPunctuation(c)) continue;
            total++;
            if (c is >= '\u4E00' and <= '\u9FFF' or >= '\u3040' and <= '\u30FF') cjk++;
        }
        return total > 0 && cjk * 2 >= total;
    }
}
