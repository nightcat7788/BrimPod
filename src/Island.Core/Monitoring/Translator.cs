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
        CancellationToken ct = default,
        string? customModel = null)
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
            string model = string.IsNullOrWhiteSpace(customModel) ? "gpt-4o-mini" : customModel.Trim();
            return await TranslateViaOpenAiAsync(client, customApiUrl.Trim(), customApiKey.Trim(), model, trimmed, target, ct)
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

    /// <summary>保留中日文同语种时的反向翻译。拉丁字母不足以确定英文源，不能因此改写英文目标。</summary>
    public static (string Source, string Target) ResolveMyMemoryPair(string text, string targetLang)
    {
        string target = NormalizeTargetLang(targetLang);
        if (LooksJapanese(text)) return ("ja", target == "ja" ? "en" : target);
        if (text.Any(c => c is >= '\uAC00' and <= '\uD7A3' or >= '\u1100' and <= '\u11FF' or >= '\u3130' and <= '\u318F'))
            return ("ko", target);
        if (LooksMostlyHan(text)) return ("zh-CN", target == "zh-CN" ? "en" : target);

        // ELS 在很短的问候语上容易混淆相近语言，优先使用明确的单词线索。
        var words = text.AsSpan().TrimStart();
        int end = 0;
        while (end < words.Length && char.IsLetter(words[end])) end++;
        string? source = (text.Length <= 64 ? words[..end].ToString().ToLowerInvariant() : "") switch
        {
            "bonjour" or "bonsoir" or "merci" or "salut" => "fr",
            "hola" or "gracias" => "es",
            "ciao" or "grazie" => "it",
            "danke" => "de",
            "hello" or "thanks" => "en",
            _ => WindowsLanguageDetector.Detect(text),
        };
        if (source is null && target != "en" && text.Any(char.IsAsciiLetter)
            && !text.Any(c => char.IsLetter(c) && !char.IsAsciiLetter(c)))
            source = "en";
        // 不把未知源当作英语反向翻译，也不向 MyMemory 发送非标准语言代码或重复语言对。
        return (source is null || source == target ? "" : source, target);
    }

    private static async Task<TranslationResult> TranslateViaMyMemoryAsync(
        HttpClient client, string text, string target, CancellationToken ct)
    {
        try
        {
            var (source, effTarget) = await Task.Run(() => ResolveMyMemoryPair(text, target), ct).ConfigureAwait(false);
            if (source.Length == 0)
                return new TranslationResult(false, "", "MyMemory", "无法确定源语言或与目标语言相同，请选择更长的文本或更换目标语言");
            string url = $"https://api.mymemory.translated.net/get?q={Uri.EscapeDataString(text)}&langpair={Uri.EscapeDataString(source)}|{Uri.EscapeDataString(effTarget)}";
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
        HttpClient client, string endpoint, string apiKey, string model, string text, string target, CancellationToken ct)
    {
        try
        {
            string url = endpoint.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase)
                ? endpoint
                : endpoint.TrimEnd('/') + "/chat/completions";
            string payload = JsonSerializer.Serialize(new
            {
                model,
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
            int? respStatus = null;
            if (root.TryGetProperty("responseStatus", out var stProp))
            {
                if (stProp.ValueKind == JsonValueKind.Number && stProp.TryGetInt32(out int code))
                    respStatus = code;
                else if (stProp.ValueKind == JsonValueKind.String && int.TryParse(stProp.GetString(), out int sCode))
                    respStatus = sCode;
            }
            string details = root.TryGetProperty("responseDetails", out var detProp) && detProp.ValueKind == JsonValueKind.String
                ? (detProp.GetString() ?? "").Trim()
                : "";
            if (respStatus is int rs && rs != 200)
                return new TranslationResult(false, "", "MyMemory", details.Length > 0 ? details : $"翻译接口错误 ({rs})");

            if (root.TryGetProperty("responseData", out var data)
                && data.ValueKind == JsonValueKind.Object
                && data.TryGetProperty("translatedText", out var tt)
                && tt.ValueKind == JsonValueKind.String)
            {
                string val = (tt.GetString() ?? "").Trim();
                if (val.StartsWith("MYMEMORY WARNING:", StringComparison.OrdinalIgnoreCase)
                    || val.StartsWith("PLEASE SELECT TWO DISTINCT LANGUAGES", StringComparison.OrdinalIgnoreCase))
                    return new TranslationResult(false, "", "MyMemory", val);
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

    private static bool LooksJapanese(string s)
    {
        foreach (char c in s)
        {
            if (c is >= '\u3040' and <= '\u30FF') return true;
        }
        return false;
    }

    private static bool LooksMostlyHan(string s)
    {
        int han = 0, total = 0;
        foreach (char c in s)
        {
            if (char.IsWhiteSpace(c) || char.IsPunctuation(c)) continue;
            total++;
            if (c is >= '\u4E00' and <= '\u9FFF') han++;
        }
        return total > 0 && han * 2 >= total;
    }
}
