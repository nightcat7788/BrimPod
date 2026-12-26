using System.Text.Json;
using Island.Core.Monitoring;

namespace Island.Tests;

internal static class FeatureSuiteTests
{
    public static void Run(Action<string, bool> check)
    {
        // ---------- WindowPolicy: 白名单 ----------
        check("WindowPolicy: 白名单支持带路径/.exe/大小写忽略匹配",
            WindowPolicy.MatchesProcessWhitelist("Chrome", @"C:\Program Files\Code\Code.exe, chrome.exe; msedge")
            && !WindowPolicy.MatchesProcessWhitelist("notepad", "chrome.exe, code.exe")
            && !WindowPolicy.MatchesProcessWhitelist("chrome", ""));

        check("WindowPolicy: 仅全屏隐藏时暂停划词，白名单、退出全屏及关闭隐藏均恢复",
            WindowPolicy.HideForFullscreen(true, true, "game", "editor.exe")
            && !WindowPolicy.HideForFullscreen(true, true, "game", "Game.exe")
            && !WindowPolicy.HideForFullscreen(true, false, "game", "")
            && !WindowPolicy.HideForFullscreen(false, true, "game", ""));

        // ---------- WindowPolicy: 避让右上角窗口控制按钮 ----------
        check("WindowPolicy: 仅最大化或贴右上角窗口参与避让，普通浮窗/左半屏窗口不漂移",
            WindowPolicy.IsButtonAvoidCandidate(isMaximized: true, windowTop: 0, windowRight: 1536, windowWidth: 1536, workTop: 0, workRight: 1536)
            && WindowPolicy.IsButtonAvoidCandidate(isMaximized: false, windowTop: 0, windowRight: 1536, windowWidth: 768, workTop: 0, workRight: 1536)
            && !WindowPolicy.IsButtonAvoidCandidate(isMaximized: false, windowTop: 0, windowRight: 1115, windowWidth: 694, workTop: 0, workRight: 1536)
            && !WindowPolicy.IsButtonAvoidCandidate(isMaximized: false, windowTop: 0, windowRight: 768, windowWidth: 768, workTop: 0, workRight: 1536)
            && !WindowPolicy.IsButtonAvoidCandidate(isMaximized: false, windowTop: 60, windowRight: 1536, windowWidth: 800, workTop: 0, workRight: 1536));

        var noOverlap = WindowPolicy.ComputeButtonAvoidOffset(
            capsuleLeft: 760, capsuleWidth: 260, capsuleTop: 6, capsuleHeight: 36,
            workLeft: 0, workRight: 1920, windowRight: 1920, windowTop: 0, windowNearTop: true);
        check("WindowPolicy: 居中胶囊不与右上角按钮重叠时保持原位",
            noOverlap.OffsetX == 0 && noOverlap.OffsetY == 0);

        var shiftLeft = WindowPolicy.ComputeButtonAvoidOffset(
            capsuleLeft: 1620, capsuleWidth: 260, capsuleTop: 6, capsuleHeight: 36,
            workLeft: 0, workRight: 1920, windowRight: 1920, windowTop: 0, windowNearTop: true);
        check("WindowPolicy: 顶部胶囊重叠关闭按钮时优先向左避让",
            shiftLeft.OffsetX < 0 && shiftLeft.OffsetY == 0
            && (1620 + shiftLeft.OffsetX + 260) <= 1920 - WindowPolicy.DefaultWindowButtonsWidth);

        var shiftDown = WindowPolicy.ComputeButtonAvoidOffset(
            capsuleLeft: 10, capsuleWidth: 280, capsuleTop: 6, capsuleHeight: 36,
            workLeft: 0, workRight: 300, windowRight: 300, windowTop: 0, windowNearTop: true);
        check("WindowPolicy: 横向放不下时下移到标题栏下方",
            shiftDown.OffsetY > 0);

        var restored = WindowPolicy.ComputeButtonAvoidOffset(
            capsuleLeft: 1620, capsuleWidth: 260, capsuleTop: 6, capsuleHeight: 36,
            workLeft: 0, workRight: 1920, windowRight: 1920, windowTop: 120, windowNearTop: false);
        check("WindowPolicy: 前景窗口离开顶部后自动归位",
            restored.OffsetX == 0 && restored.OffsetY == 0);

        // ---------- WindowPolicy: 任务栏空隙停靠与回退 ----------
        var tbFit = WindowPolicy.ComputeTaskbarSlot(
            "right", 220, 34, 1200, 1650, 1032, 48, 0, 1920, 1032);
        check("WindowPolicy: 任务栏空隙充足时垂直居中嵌在右侧空隙内",
            tbFit.DockedInTaskbar && !tbFit.FallbackToWorkArea
            && tbFit.Left >= 1200 && tbFit.Left + 220 <= 1650
            && Math.Abs(tbFit.Top - 1039) < 0.01);

        var tbFb = WindowPolicy.ComputeTaskbarSlot(
            "right", 220, 34, 1200, 1300, 1032, 48, 0, 1920, 1032);
        check("WindowPolicy: 任务栏空隙不足时自动退回同侧工作区上沿",
            !tbFb.DockedInTaskbar && tbFb.FallbackToWorkArea
            && tbFb.Top < 1032 && tbFb.Left + 220 <= 1920);

        // ---------- UpdateChecker: 资产与 SHA-256 ----------
        string fakeHash = new string('a', 64);
        string releaseJson = $@"{{
          ""tag_name"": ""v2.0.0"",
          ""html_url"": ""https://github.com/nightcat7788/BrimPod/releases/tag/v2.0.0"",
          ""body"": ""SHA256:\n{fakeHash}  BrimPod-Setup-2.0.0.exe"",
          ""assets"": [
            {{
              ""name"": ""BrimPod-Setup-2.0.0.exe"",
              ""size"": 64000000,
              ""browser_download_url"": ""https://github.com/nightcat7788/BrimPod/releases/download/v2.0.0/BrimPod-Setup-2.0.0.exe""
            }},
            {{
              ""name"": ""BrimPod-2.0.0-portable.zip"",
              ""size"": 63000000,
              ""browser_download_url"": ""https://github.com/nightcat7788/BrimPod/releases/download/v2.0.0/BrimPod-2.0.0-portable.zip""
            }},
            {{
              ""name"": ""BrimPod-Setup-..\\evil.exe"",
              ""size"": 123,
              ""browser_download_url"": ""https://github.com/nightcat7788/BrimPod/releases/download/v2.0.0/evil.exe""
            }},
            {{
              ""name"": ""evil.exe"",
              ""size"": 123,
              ""browser_download_url"": ""https://evil.example/evil.exe""
            }}
          ]
        }}";
        var parsedRel = UpdateChecker.ParseGitHubReleaseJson(releaseJson, "1.5.9");
        check("UpdateChecker: 正确挑选官方安装资产并解析 SHA-256",
            parsedRel.HasUpdate
            && parsedRel.PreferredAsset is { IsInstaller: true, Name: "BrimPod-Setup-2.0.0.exe" } asset
            && asset.Sha256 == fakeHash
            && !UpdateChecker.IsSafeAssetDownloadUrl("https://evil.example/evil.exe"));

        using var doc = JsonDocument.Parse(releaseJson);
        check("UpdateChecker: 便携模式优先挑便携包并拒绝路径穿越文件名",
            UpdateChecker.SelectPreferredAsset(doc.RootElement, preferPortable: true)?.Name == "BrimPod-2.0.0-portable.zip"
            && UpdateChecker.ParseGitHubReleaseJson(releaseJson, "1.5.9", preferPortable: true).PreferredAsset?.IsInstaller == false);

        var portable = UpdateChecker.BuildUpdateScript(@"C:\O'Brien\包.zip", @"C:\应用", "BrimPod.exe", false, true, 123);
        var setup = UpdateChecker.BuildUpdateScript("setup.exe", "app", "BrimPod.exe", true, false, 123);
        check("UpdateChecker: 等待进程超时抛错，解压失败停止，中文与单引号路径保留",
            portable.Contains("GetProcessById(123)") && portable.Contains("!$old.WaitForExit(60000)) { throw")
            && portable.Contains(@"'C:\O''Brien\包.zip'") && portable.Contains(@"'C:\应用' -Force -ErrorAction Stop")
            && portable.IndexOf("Expand-Archive", StringComparison.Ordinal) < portable.IndexOf("Start-Process", StringComparison.Ordinal)
            && portable.Contains("update.log"));
        check("UpdateChecker: 检查安装器退出码，退出时更新不重启",
            setup.Contains("-Wait -PassThru") && setup.Contains("$setup.ExitCode -ne 0) { throw")
            && !setup.Contains("BrimPod.exe") && !setup.Contains("Expand-Archive"));

        // ---------- Translator ----------
        var jpPair = Translator.ResolveMyMemoryPair("こんにちは世界", "zh-CN");
        var zhPair = Translator.ResolveMyMemoryPair("你好世界", "zh-CN");
        var enPair = Translator.ResolveMyMemoryPair("Hello world", "zh-CN");
        check("Translator: 正确区分日文/中文/英文且不拼出相同语言对",
            jpPair == ("ja", "zh-CN") && zhPair == ("zh-CN", "en") && enPair == ("en", "zh-CN"));
        check("Translator: 韩语与未知语言保留目标语言",
            Translator.ResolveMyMemoryPair("안녕하세요", "en") == ("ko", "en")
            && Translator.ResolveMyMemoryPair("Привет", "zh-TW").Target == "zh-TW"
            && Translator.ResolveMyMemoryPair("Bonjour le monde", "en-US") == ("fr", "en"));
        using var handler = new TranslationHandler();
        using var client = new System.Net.Http.HttpClient(handler);
        var translated = Translator.TranslateAsync("Bonjour le monde", "en", httpClient: client).GetAwaiter().GetResult();
        check("Translator: 实际请求不会把不确定的英文源改成英译中",
            translated.Success && handler.Query.Contains("langpair=fr|en"));
        var unknown = Translator.TranslateAsync("hello", "en", httpClient: client).GetAwaiter().GetResult();
        check("Translator: 源语言与英文目标相同时不反向翻译、不发出重复语言对",
            !unknown.Success && handler.Requests == 1);

        check("Translator: 拒绝非 HTTPS 自定义翻译接口",
            !Translator.IsSafeHttpsEndpoint("http://api.example.com/v1")
            && Translator.IsSafeHttpsEndpoint("https://api.openai.com/v1/chat/completions"));
        var mm = Translator.ParseMyMemoryJson("{\"responseStatus\":200,\"responseData\":{\"translatedText\":\"你好世界\"}}");
        var mmErr = Translator.ParseMyMemoryJson("{\"responseStatus\":429,\"responseDetails\":\"QUOTA EXCEEDED\",\"responseData\":{\"translatedText\":\"MYMEMORY WARNING: YOU USED ALL AVAILABLE FREE TRANSLATIONS\"}}");
        var oa = Translator.ParseOpenAiJson("{\"choices\":[{\"message\":{\"content\":\"Hello\"}}]}");
        check("Translator: 正确解析 MyMemory 与 OpenAI 兼容响应并拦截错误状态码",
            mm.Success && mm.Text == "你好世界" && !mmErr.Success && oa.Success && oa.Text == "Hello");
    }

    private sealed class TranslationHandler : System.Net.Http.HttpMessageHandler
    {
        public string Query { get; private set; } = "";
        public int Requests { get; private set; }
        protected override Task<System.Net.Http.HttpResponseMessage> SendAsync(
            System.Net.Http.HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests++;
            Query = Uri.UnescapeDataString(request.RequestUri!.Query);
            return Task.FromResult(new System.Net.Http.HttpResponseMessage
            {
                Content = new System.Net.Http.StringContent("""{"responseData":{"translatedText":"Hello world"}}""")
            });
        }
    }
}
