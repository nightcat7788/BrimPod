using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;
using Island.Core.Monitoring;
using System.Text.RegularExpressions;

namespace Island.Avalonia;

/// <summary>
/// 颜色文本解析（依赖 Avalonia 的 Color 类型，故留在本文件；纯逻辑部分见共享 ClipboardCore.cs）。
/// </summary>
public static class ClipColorParser
{
    /// <summary>颜色文本解析为 ARGB（识别失败返回 null）。</summary>
    public static Color? ParseColor(string text)
    {
        string t = text.Trim();
        try
        {
            if (t.StartsWith('#'))
            {
                string h = t[1..];
                return h.Length switch
                {
                    3 => Color.FromRgb(Convert.ToByte(h[0].ToString() + h[0], 16), Convert.ToByte(h[1].ToString() + h[1], 16), Convert.ToByte(h[2].ToString() + h[2], 16)),
                    6 => Color.FromRgb(Convert.ToByte(h[..2], 16), Convert.ToByte(h[2..4], 16), Convert.ToByte(h[4..6], 16)),
                    8 => Color.FromArgb(Convert.ToByte(h[6..8], 16), Convert.ToByte(h[..2], 16), Convert.ToByte(h[2..4], 16), Convert.ToByte(h[4..6], 16)),
                    _ => null,
                };
            }
            var m = Regex.Match(t, @"rgba?\(\s*(\d{1,3})\s*,\s*(\d{1,3})\s*,\s*(\d{1,3})");
            if (m.Success)
                return Color.FromRgb(byte.Parse(m.Groups[1].Value), byte.Parse(m.Groups[2].Value), byte.Parse(m.Groups[3].Value));
        }
        catch { /* 格式合法但数值越界等 */ }
        return null;
    }
}

/// <summary>
/// 剪贴板历史（Avalonia UI 轮询适配器）：轮询 TopLevel.Clipboard，1.5s 一次；
/// 底层内存预算、常驻独立限额、串行原子落盘与退出排空全部委托给共享 <see cref="SharedClipHistoryStore"/>。
/// </summary>
public sealed class ClipboardHistory : IDisposable
{
    private readonly SharedClipHistoryStore _store;
    private DispatcherTimer? _timer;
    private string? _last;
    private byte[]? _lastImg;   // 上一张图片的引用（去重）
    private long? _lastChangeCount; // macOS NSPasteboard.changeCount 缓存，未变时 O(1) 跳过
    private int _polling;

    public ClipboardHistory(string? storeDirOverride = null)
    {
        _store = new SharedClipHistoryStore(storeDirOverride);
        _store.ItemsChanged += () => ItemsChanged?.Invoke();
    }

    public IReadOnlyList<SharedClipItem> Items => _store.Items;
    public string Retention => _store.Retention;
    public void SetRetention(string? retention) => _store.SetRetention(retention);

    public bool Enabled { get; set; } = true;
    /// <summary>新增或变更记录时触发（收起态实时刷新条数）。</summary>
    public event Action? ItemsChanged;

    public void Start(TopLevel top)
    {
        _timer?.Stop();
        _timer = new DispatcherTimer(DispatcherPriority.Normal) { Interval = TimeSpan.FromSeconds(1.5) };
        _timer.Tick += async (_, _) =>
        {
            if (!Enabled) return;
            if (System.Threading.Interlocked.CompareExchange(ref _polling, 1, 0) != 0) return;
            try
            {
                // macOS 优化：先用 O(1) NSPasteboard.changeCount 判断剪贴板是否变化，
                // 彻底避免截图留在剪贴板时每 1.5s 在 UI 线程重复拷贝大图片字节。
                long? cc = MacInterop.GetPasteboardChangeCount();
                if (cc.HasValue)
                {
                    if (_lastChangeCount == cc.Value) return;
                    _lastChangeCount = cc.Value;
                }

                var clip = top.Clipboard;
                if (clip is null) return;
                // 先查格式再读内容：密码管理器标记 Concealed/Transient 时绝不触发延迟读取或 Handoff 拉取
                try
                {
                    var fmts = await clip.GetFormatsAsync();
                    if (fmts.Any(f => f.Contains("Concealed", StringComparison.OrdinalIgnoreCase)
                                   || f.Contains("Transient", StringComparison.OrdinalIgnoreCase)
                                   || f.Contains("ExcludeClipboardContentFromMonitorProcessing", StringComparison.OrdinalIgnoreCase)
                                   || f.Contains("ClipboardViewerIgnore", StringComparison.OrdinalIgnoreCase)))
                    {
                        return;
                    }
                    string imgFmt = fmts.Contains("public.png") ? "public.png"
                        : fmts.Contains("image/png") ? "image/png" : "";
                    if (imgFmt.Length > 0)
                    {
                        var data = await clip.GetDataAsync(imgFmt);
                        byte[]? png;
                        if (data is System.IO.MemoryStream ms2)
                        {
                            png = ms2.ToArray();
                            ms2.Dispose();
                        }
                        else if (data is byte[] b)
                        {
                            png = b;
                        }
                        else if (data is global::Avalonia.Media.Imaging.Bitmap bmp)
                        {
                            using (bmp) png = EncodePng(bmp);
                        }
                        else
                        {
                            png = null;
                        }
                        if (png is { Length: > 0 })
                        {
                            if (png.Length > SharedClipRetention.MaxSingleImageBytes) return;
                            if (_lastImg is null || !_lastImg.AsSpan().SequenceEqual(png))
                            {
                                _lastImg = png;
                                _store.InsertCapturedImage(png);
                            }
                            return;
                        }
                    }
                }
                catch { /* 图片格式不认识就按文本走 */ }
                string? text = await clip.GetTextAsync();
                if (string.IsNullOrWhiteSpace(text) || text == _last) return;
                _lastImg = null;   // 来了新文本，图片指纹作废
                _last = text;
                _store.InsertCapturedText(text);
            }
            catch (Exception ex) { Console.Error.WriteLine($"[clipboard] {ex.Message}"); }
            finally { System.Threading.Interlocked.Exchange(ref _polling, 0); }
        };
        _timer.Start();
    }

    public void StopPolling() => _timer?.Stop();

    public void Remove(string text, DateTime at) => _store.Remove(text, at);

    public void ClearAll() => _store.ClearAll();

    public void Add(SharedClipItem item) => _store.Add(item);

    public void TogglePin(string text, DateTime at) => _store.TogglePin(text, at);

    /// <summary>把一条记录写回剪贴板。记录自己写入的指纹，避免下一轮把它当成新条目重复记录。</summary>
    public async Task PickAsync(TopLevel top, SharedClipItem item)
    {
        try
        {
            var clip = top.Clipboard;
            if (clip is null) return;
            if (item.Kind == SharedClipKind.Image && item.Image is { } png)
            {
                _lastImg = png;   // 自己写的，下一轮跳过
                var dobj = new global::Avalonia.Input.DataObject();
                dobj.Set("public.png", png);
                dobj.Set("image/png", png);
                await clip.SetDataObjectAsync(dobj);
            }
            else
            {
                _last = item.Text;   // 自己写的，下一轮跳过
                await clip.SetTextAsync(item.Text);
            }
        }
        catch (Exception ex) { Console.Error.WriteLine($"[clipboard] pick: {ex.Message}"); }
    }

    private static byte[] EncodePng(global::Avalonia.Media.Imaging.Bitmap bmp)
    {
        using var ms = new System.IO.MemoryStream();
        bmp.Save(ms);
        return ms.ToArray();
    }

    public static string[] RetentionOptions => SharedClipRetention.RetentionOptions;
    public static int RetentionDays(string retention) => SharedClipRetention.RetentionDays(retention);
    public static string RetentionLabel(string retention) => SharedClipRetention.RetentionLabel(retention);
    public static string StoreDir => SharedClipHistoryStore.DefaultStoreDir;

    public void Save(string? retention = null) => _store.Save(retention);
    public bool FlushAndSave(string? retention = null, int timeoutMs = 3000) => _store.FlushAndSave(retention, timeoutMs);
    public void Load(string retention) => _store.Load(retention);
    public int ApplyRetention(string? retention = null) => _store.ApplyRetention(retention);

    public void Dispose()
    {
        _timer?.Stop();
        _store.Dispose();
    }
}
