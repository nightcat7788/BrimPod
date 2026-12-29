using System.IO;
using System.Windows;
using System.Windows.Media.Imaging;
using static Island.Native.NativeMethods;

namespace Island.App.Services;

/// <summary>仅在应用不提供选区时模拟复制。复制前不清空剪贴板，无法完整备份时保留原内容。</summary>
internal static class SelectionClipboard
{
    internal static DataObject Snapshot(IDataObject source)
    {
        // 剪贴板上的 IDataObject 可能延迟渲染，必须在发送 Ctrl+C 前取出各原生格式。
        var copy = new DataObject();
        foreach (string format in source.GetFormats(autoConvert: false))
        {
            object value = source.GetData(format, autoConvert: false) switch
            {
                string text => text,
                string[] files => files.ToArray(),
                byte[] bytes => bytes.ToArray(),
                MemoryStream stream => new MemoryStream(stream.ToArray()),
                BitmapSource image => new CachedBitmap(image, BitmapCreateOptions.None, BitmapCacheOption.OnLoad),
                _ => throw new NotSupportedException("剪贴板包含无法完整备份的格式"),
            };
            copy.SetData(format, value, autoConvert: false);
        }
        return copy;
    }

    internal static bool CanRestore(uint before, uint copied, uint current, uint sourcePid, uint ownerPid)
        => before != 0 && copied != 0 && before != copied && current == copied
           && sourcePid != 0 && ownerPid == sourcePid;

    internal static async Task<string?> CopyAsync(IntPtr window, CancellationToken ct)
    {
        GetWindowThreadProcessId(window, out uint sourcePid);
        uint before = ClipboardService.GetClipboardSequenceNumber();
        if (before == 0 || sourcePid == 0) return null;
        var original = Clipboard.GetDataObject();
        var backup = original is null ? null : Snapshot(original);
        if (ct.IsCancellationRequested || GetForegroundWindow() != window
            || ClipboardService.GetClipboardSequenceNumber() != before) return null;

        // 抑制剪贴板历史监听（含恢复后 250ms 异步 WM_CLIPBOARDUPDATE 宽限期），防止模拟 Ctrl+C 与恢复备份污染历史
        using var _ = ClipboardService.SuppressRecording();

        keybd_event(VK_CONTROL, 0, 0, UIntPtr.Zero);
        keybd_event(VK_C, 0, 0, UIntPtr.Zero);
        keybd_event(VK_C, 0, KEYEVENTF_KEYUP, UIntPtr.Zero);
        keybd_event(VK_CONTROL, 0, KEYEVENTF_KEYUP, UIntPtr.Zero);

        // 只认第一次变化。即使此时进入全屏，也要先完成本次剪贴板恢复。
        for (int i = 0; i < 25; i++)
        {
            await Task.Delay(15);
            uint copied = ClipboardService.GetClipboardSequenceNumber();
            if (copied == before) continue;
            GetWindowThreadProcessId(ClipboardService.GetClipboardOwner(), out uint ownerPid);
            if (!CanRestore(before, copied, ClipboardService.GetClipboardSequenceNumber(), sourcePid, ownerPid))
                return null;
            string selected;
            try { selected = Clipboard.GetText(); }
            finally
            {
                if (ClipboardService.GetClipboardSequenceNumber() == copied)
                {
                    if (backup is null) Clipboard.Clear();
                    else Clipboard.SetDataObject(backup, copy: true);
                }
                else selected = "";
            }
            return selected;
        }
        return null;
    }
}
