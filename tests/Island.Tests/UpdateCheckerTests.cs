using Island.Core.Monitoring;

namespace Island.Tests;

internal static class UpdateCheckerTests
{
    public static void Run(Action<string, bool> check)
    {
        check("UpdateChecker: 规范化版本号去除 v 前缀与构建元数据",
            UpdateChecker.NormalizeVersionString("v1.3.5+b0a45c2") == "1.3.5"
            && UpdateChecker.NormalizeVersionString("1.3.6-beta.1") == "1.3.6");

        check("UpdateChecker: 语义化版本大小比较准确",
            UpdateChecker.CompareSemVer("1.3.5", "1.3.6") < 0
            && UpdateChecker.CompareSemVer("1.3.5", "v1.3.5") == 0
            && UpdateChecker.CompareSemVer("1.4.0", "1.3.9") > 0);

        const string newerJson = """
        {
          "tag_name": "v1.4.0",
          "html_url": "https://github.com/nightcat7788/MyIsland/releases/tag/v1.4.0"
        }
        """;
        var newer = UpdateChecker.ParseGitHubReleaseJson(newerJson, "1.3.5");
        check("UpdateChecker: 检测到更高版本时返回 HasUpdate=true 与安全链接",
            newer.Success && newer.HasUpdate && newer.LatestVersion == "1.4.0"
            && newer.ReleaseUrl == "https://github.com/nightcat7788/MyIsland/releases/tag/v1.4.0");

        var same = UpdateChecker.ParseGitHubReleaseJson(newerJson, "1.4.0");
        check("UpdateChecker: 版本相同时返回 HasUpdate=false",
            same.Success && !same.HasUpdate);

        const string untrustedUrlJson = """
        {
          "tag_name": "v1.5.0",
          "html_url": "https://evil.example.com/MyIsland.exe"
        }
        """;
        var fallback = UpdateChecker.ParseGitHubReleaseJson(untrustedUrlJson, "1.3.5");
        check("UpdateChecker: 非官方仓库链接强制回退至官方 Releases 页面",
            fallback.Success && fallback.HasUpdate
            && fallback.ReleaseUrl == UpdateChecker.ReleasesPageUrl
            && !UpdateChecker.IsSafeOfficialReleaseUrl("javascript:alert(1)"));
        check("UpdateChecker: 同时信任新仓库 BrimPod 与历史仓库 MyIsland 官方链接",
            UpdateChecker.IsSafeOfficialReleaseUrl("https://github.com/nightcat7788/BrimPod/releases/tag/v1.4.0")
            && UpdateChecker.IsSafeOfficialReleaseUrl("https://github.com/nightcat7788/MyIsland/releases/tag/v1.3.7"));

        check("UpdateChecker: 预发布后缀版本低于同号正式版，空或非数字 tag_name 返回失败",
            UpdateChecker.CompareSemVer("1.5.8-rc.1", "1.5.8") < 0
            && UpdateChecker.CompareSemVer("1.5.8", "1.5.8-beta.2") > 0
            && !UpdateChecker.ParseGitHubReleaseJson("""{"tag_name":"","html_url":"https://github.com/nightcat7788/BrimPod/releases"}""", "1.5.7").Success
            && !UpdateChecker.ParseGitHubReleaseJson("""{"message":"API rate limit exceeded"}""", "1.5.7").Success);
    }
}
