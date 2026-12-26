using System.IO;
using System.Windows;
using System.Windows.Threading;
using Island.App.Services;

namespace Island.Tests;

internal static class AssistantTests
{
    public static void Run(Action<string, bool> check)
    {
        var gesture = new SelectionGesture();
        var a = new Island.Native.NativeMethods.POINT { X = -520, Y = 70 };
        var b = new Island.Native.NativeMethods.POINT { X = -200, Y = 72 };
        check("划词翻译: 连续快速正反拖选不需要中间轮询，每次只触发一次",
            !gesture.Process(true, a, false) && gesture.Process(false, b, false)
            && !gesture.Process(false, b, false)
            && !gesture.Process(true, b, false) && gesture.Process(false, a, false));
        check("划词翻译: 单击、修饰键拖动和大幅竖向移动不触发",
            !gesture.Process(true, a, false) && !gesture.Process(false, a, false)
            && !gesture.Process(true, a, true) && !gesture.Process(false, b, false)
            && !gesture.Process(true, a, false) && !gesture.Process(false, b, true)
            && !gesture.Process(true, a, false) && !gesture.Process(false, new() { X = 50, Y = 400 }, false));

        check("划词翻译: 只恢复本次复制，用户再次复制、其他进程写入或复制未生效均不写回",
            SelectionClipboard.CanRestore(10, 11, 11, 35, 35)
            && !SelectionClipboard.CanRestore(10, 11, 12, 35, 35)
            && !SelectionClipboard.CanRestore(10, 11, 11, 35, 36)
            && !SelectionClipboard.CanRestore(10, 10, 10, 35, 35));

        // 使用内存 DataObject 和替身，不访问真实剪贴板、通知或系统权限。
        Exception? error = null;
        var thread = new Thread(() =>
        {
            var dispatcher = Dispatcher.CurrentDispatcher;
            dispatcher.BeginInvoke(new Action(async () =>
            {
                try
                {
                    CheckClipboard(check);
                    await CheckNotifications(check, dispatcher);
                }
                catch (Exception ex) { error = ex; }
                finally { dispatcher.BeginInvokeShutdown(DispatcherPriority.Normal); }
            }));
            Dispatcher.Run();
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        if (!thread.Join(TimeSpan.FromSeconds(10))) throw new TimeoutException("窗口线程测试超时");
        if (error is not null) throw new InvalidOperationException(error.ToString(), error);
    }

    private static void CheckClipboard(Action<string, bool> check)
    {
        var source = new DataObject();
        var files = new[] { "a.txt" };
        using var stream = new MemoryStream(new byte[] { 1, 2, 3 });
        source.SetData(DataFormats.UnicodeText, "text", false);
        source.SetData(DataFormats.Html, "<b>text</b>", false);
        source.SetData(DataFormats.FileDrop, files, false);
        source.SetData("CustomStream", stream, false);
        var copy = SelectionClipboard.Snapshot(source);
        files[0] = "changed";
        stream.WriteByte(9);
        check("划词翻译: 纯文本、HTML、文件和自定义流都已独立备份",
            (string)copy.GetData(DataFormats.UnicodeText, false) == "text"
            && (string)copy.GetData(DataFormats.Html, false) == "<b>text</b>"
            && ((string[])copy.GetData(DataFormats.FileDrop, false))[0] == "a.txt"
            && ((MemoryStream)copy.GetData("CustomStream", false)).ReadByte() == 1);
    }

    private static async Task CheckNotifications(Action<string, bool> check, Dispatcher dispatcher)
    {
        using var session = new NotificationSession();
        int requests = 0, failures = 0;
        bool onUi = false;
        var access = new TaskCompletionSource<bool>();
        var started = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<bool> Ask()
        {
            requests++;
            onUi = dispatcher.CheckAccess();
            return access.Task;
        }
        Task Listen(CancellationToken ct)
        {
            if (!dispatcher.CheckAccess()) started.TrySetResult(ct);
            return Task.Delay(Timeout.Infinite, ct);
        }
        session.Failed += _ => failures++;
        session.Configure(true, Ask, Listen);
        session.Configure(true, Ask, Listen);
        check("通知: 在窗口线程只请求一次权限，未授权不轮询", onUi && requests == 1 && !started.Task.IsCompleted);
        session.Configure(false, Ask, Listen);
        access.SetResult(true);
        await Dispatcher.Yield();
        check("通知: 关闭后迟到的授权结果不会启动监听", !started.Task.IsCompleted && failures == 0);
        session.Configure(true, () => Task.FromResult(false), Listen);
        check("通知: 拒绝授权反馈错误，停止轮询", failures == 1 && session.LastError != null && !started.Task.IsCompleted);
        session.Configure(true, () => throw new InvalidOperationException("无包身份"), Listen);
        check("通知: 接口异常允许重新启用", failures == 2 && session.LastError!.Contains("无包身份"));
        session.Configure(true, Ask, Listen);
        var token = await started.Task.WaitAsync(TimeSpan.FromSeconds(3));
        check("通知: 授权成功才开始后台轮询并清除错误", session.LastError == null && !token.IsCancellationRequested);
        session.Configure(false, Ask, Listen);
        check("通知: 关闭开关立即取消轮询", token.IsCancellationRequested);
    }
}
