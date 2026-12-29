using System;
using System.Collections.Generic;
using System.Linq;
using Island.Core.Monitoring;

namespace Island.App.Services;

/// <summary>一条暂存文件。</summary>
public sealed record FileTrayItem(DateTime At, string Name, string Path, long Bytes);

/// <summary>
/// 文件中转：记录拖入文件的路径（不复制文件本身），供"再拖出/打开所在目录"。
/// 纯本地、退出即清。底层列表管理委托给共享核心 <see cref="FileTrayStore"/>（最多 20 条）。
/// </summary>
public static class FileTrayService
{
    private static readonly FileTrayStore _store = new();

    public static List<FileTrayItem> Items
        => _store.Items.Select(f => new FileTrayItem(f.At, f.Name, f.FullPath, f.Bytes)).ToList();

    public static int Count => _store.Count;

    /// <summary>暂存一批文件路径（规范化路径去重并置顶最新拖入项）。</summary>
    public static void Add(IEnumerable<string> paths) => _store.Add(paths, allowDirectories: false);

    public static void Remove(string path) => _store.Remove(path);

    public static void Clear() => _store.Clear();

    public static string FormatBytes(long b) => FileTrayStore.FormatBytes(b);
}
