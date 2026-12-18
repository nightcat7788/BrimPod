using System.IO;
using System.Text;
using Island.Core.Monitoring;

namespace Island.Tests;

internal static class JsonPluginEngineTests
{
    public static void Run(Action<string, bool> check)
    {
        check("JsonPluginEngine 校验合法与危险 ID",
            JsonPluginEngine.IsValidPluginId("cpu.temp-watch")
            && !JsonPluginEngine.IsValidPluginId("../escape")
            && !JsonPluginEngine.IsValidPluginId("BadUpperCase")
            && !JsonPluginEngine.IsValidPluginId(""));

        string root = Path.Combine(Path.GetTempPath(), "MyIslandPluginTests_" + Guid.NewGuid().ToString("N"));
        try
        {
            string okDir = Path.Combine(root, "pomodoro");
            Directory.CreateDirectory(okDir);
            File.WriteAllText(Path.Combine(okDir, "manifest.json"), """
            {
              "apiVersion": 1,
              "id": "demo.pomodoro",
              "name": "专注番茄钟",
              "version": "1.2.0",
              "views": {
                "island": [
                  { "kind": "metric", "label": "专注", "text": "{remaining}", "value": "{progress}" }
                ],
                "overview": [
                  { "kind": "text", "text": "状态：{status}" },
                  { "kind": "progress", "label": "本轮进度", "value": "{progress}" },
                  { "kind": "divider" }
                ]
              }
            }
            """, Encoding.UTF8);
            File.WriteAllText(Path.Combine(okDir, "state.json"), """
            {
              "remaining": "18:20",
              "status": "进行中",
              "progress": 0.65
            }
            """, Encoding.UTF8);

            string badDir = Path.Combine(root, "legacy");
            Directory.CreateDirectory(badDir);
            File.WriteAllText(Path.Combine(badDir, "manifest.json"), """
            { "apiVersion": 99, "id": "legacy.v99", "name": "Bad" }
            """, Encoding.UTF8);

            var cards = JsonPluginEngine.LoadAll(root);
            check("JsonPluginEngine 加载插件列表：合法卡片解析状态占位符，不兼容版本返回错误卡",
                cards.Count == 2);

            var ok = cards.FirstOrDefault(c => c.Id == "demo.pomodoro");
            check("JsonPluginEngine 正确渲染 island 与 overview 积木及进度裁剪",
                ok is not null && string.IsNullOrEmpty(ok.Error)
                && ok.IslandBlocks.Count == 1
                && ok.IslandBlocks[0].Kind == PluginBlockKind.Metric
                && ok.IslandBlocks[0].Text == "18:20"
                && ok.ExpandedBlocks.Count == 3
                && ok.ExpandedBlocks[0].Text == "状态：进行中"
                && Math.Abs(ok.ExpandedBlocks[1].Value - 0.65) < 1e-6);

            var bad = cards.FirstOrDefault(c => !string.IsNullOrEmpty(c.Error));
            check("JsonPluginEngine 对不支持 apiVersion 输出安全错误卡片", bad is not null && bad.Error!.Contains("99"));

            string bindDir = Path.Combine(root, "kebab-bind");
            Directory.CreateDirectory(bindDir);
            File.WriteAllText(Path.Combine(bindDir, "manifest.json"), """
            {
              "apiVersion": 1,
              "id": "demo.kebab-bind",
              "name": "绑定与路径测试",
              "views": {
                "island": [
                  { "kind": "metric", "label": "负载", "text": "{items.0.name}", "bind": "cpu-load" }
                ]
              }
            }
            """, Encoding.UTF8);
            File.WriteAllText(Path.Combine(bindDir, "state.json"), """
            {
              "cpu-load": 0.42,
              "items": [ { "name": "Node-A" } ]
            }
            """, Encoding.UTF8);

            // 重复 ID 目录应被去重，不能产生同 ID 双卡片
            string dupDir = Path.Combine(root, "z-duplicate");
            Directory.CreateDirectory(dupDir);
            File.WriteAllText(Path.Combine(dupDir, "manifest.json"), """
            { "apiVersion": 1, "id": "demo.kebab-bind", "name": "Duplicate" }
            """, Encoding.UTF8);

            long stamp1 = JsonPluginEngine.ComputeDirectoryStamp(root);
            var cards2 = JsonPluginEngine.LoadAll(root);
            var boundCard = cards2.FirstOrDefault(c => c.Id == "demo.kebab-bind");
            check("JsonPluginEngine 支持 metric bind、kebab-case/数组索引路径解析及重复 ID 去重",
                cards2.Count == 3
                && stamp1 != 0
                && boundCard is not null
                && boundCard.IslandBlocks.Count == 1
                && boundCard.IslandBlocks[0].Text == "Node-A"
                && Math.Abs(boundCard.IslandBlocks[0].Value - 0.42) < 1e-6);
        }
        finally
        {
            try { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); } catch { }
        }
    }
}
