using System;
using System.Collections.Generic;
using System.Diagnostics;
using Island.Core.Monitoring;

namespace Island.Avalonia;

/// <summary>
/// macOS 拖拽文件中转架（委托共享 <see cref="FileTrayStore"/> 管理暂存列表，保留 OS 访达/资源管理器定位）：
/// 拖入灵动岛即可暂存路径，点击在 Finder 中定位，支持单条移除与一键清空。
/// </summary>
public sealed class MacFileTray
{
    private readonly FileTrayStore _store = new();

    public event Action? Changed
    {
        add => _store.Changed += value;
        remove => _store.Changed -= value;
    }

    public IReadOnlyList<StagedFileItem> Items => _store.Items;

    public void Add(IEnumerable<string> paths) => _store.Add(paths, allowDirectories: true);

    public void Remove(string fullPath) => _store.Remove(fullPath);

    public void Clear() => _store.Clear();

    public static void Reveal(string fullPath)
    {
        try
        {
            if (OperatingSystem.IsMacOS())
            {
                var psi = new ProcessStartInfo("open") { UseShellExecute = false, CreateNoWindow = true };
                psi.ArgumentList.Add("-R");
                psi.ArgumentList.Add(fullPath);
                using var _ = Process.Start(psi);
            }
            else if (OperatingSystem.IsWindows())
            {
                using var _ = Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{fullPath}\"") { UseShellExecute = true });
            }
        }
        catch { }
    }
}
