using System.Windows.Threading;

namespace Island.App.Services;

/// <summary>在窗口线程申请权限，成功后才在后台轮询。每次重新开启都使用独立的取消令牌。</summary>
internal sealed class NotificationSession : IDisposable
{
    private readonly Dispatcher _dispatcher = Dispatcher.CurrentDispatcher;
    private CancellationTokenSource? _current;
    private bool _disposed;

    internal event Action<string>? Failed;
    internal string? LastError { get; private set; }

    internal void Configure(bool enabled, Func<Task<bool>> requestAccess, Func<CancellationToken, Task> listen)
    {
        _dispatcher.VerifyAccess();
        if (_disposed || enabled == (_current != null)) return;
        if (!enabled)
        {
            Stop();
            return;
        }
        LastError = null;
        _current = new CancellationTokenSource();
        _ = RunAsync(requestAccess, listen, _current.Token);
    }

    private async Task RunAsync(Func<Task<bool>> requestAccess, Func<CancellationToken, Task> listen, CancellationToken ct)
    {
        string error;
        try
        {
            if (await requestAccess())
            {
                if (!ct.IsCancellationRequested)
                    await Task.Run(() => listen(ct), ct);
                return;
            }
            error = "未授予系统通知访问权限，请检查 Windows 通知访问设置。";
        }
        catch (Exception ex)
        {
            if (ct.IsCancellationRequested) return;
            error = $"无法监听系统通知：{ex.Message}";
        }
        if (ct.IsCancellationRequested) return;
        Stop();
        LastError = error;
        Failed?.Invoke(error);
    }

    private void Stop()
    {
        var old = _current;
        _current = null;
        old?.Cancel();
        old?.Dispose();
    }

    public void Dispose()
    {
        _disposed = true;
        Stop();
    }
}
