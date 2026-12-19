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

        // ---------- WindowPolicy: 避让右上角窗口控制按钮 ----------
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
        check("UpdateChecker: 忽略非官方域名的 release asset",
            UpdateChecker.SelectPreferredAsset(doc.RootElement, preferPortable: true)?.Name == "BrimPod-Setup-2.0.0.exe");

        // ---------- Translator ----------
        check("Translator: 拒绝非 HTTPS 自定义翻译接口",
            !Translator.IsSafeHttpsEndpoint("http://api.example.com/v1")
            && Translator.IsSafeHttpsEndpoint("https://api.openai.com/v1/chat/completions"));
        var mm = Translator.ParseMyMemoryJson("{\"responseData\":{\"translatedText\":\"你好世界\"}}");
        var oa = Translator.ParseOpenAiJson("{\"choices\":[{\"message\":{\"content\":\"Hello\"}}]}");
        check("Translator: 正确解析 MyMemory 与 OpenAI 兼容响应",
            mm.Success && mm.Text == "你好世界" && oa.Success && oa.Text == "Hello");
    }
}
