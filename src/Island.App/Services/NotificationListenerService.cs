using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Windows.UI.Notifications;
using Windows.UI.Notifications.Management;

namespace Island.App.Services;

public sealed record ToastDigest(uint Id, string AppName, string Title, string Body);

/// <summary>
/// Windows 通知监听服务（基于 WinRT UserNotificationListener，不拦截系统横幅）。
/// 按需启用，按通知 Id 去重，并支持按应用名关键字过滤。
/// </summary>
public sealed class NotificationListenerService : IDisposable
{
    public event Action<ToastDigest>? NotificationReceived;

    private readonly NotificationSession _session = new();
    private volatile string _filterRaw = "";
    public string? LastError => _session.LastError;
    public event Action<string>? Failed
    {
        add => _session.Failed += value;
        remove => _session.Failed -= value;
    }

    public void Configure(bool enabled, string? appFilter)
    {
        _filterRaw = appFilter ?? "";
        _session.Configure(enabled, RequestAccessAsync, ListenAsync);
    }

    private static async Task<bool> RequestAccessAsync()
        => await UserNotificationListener.Current.RequestAccessAsync() == UserNotificationListenerAccessStatus.Allowed;

    private async Task ListenAsync(CancellationToken ct)
    {
        var listener = UserNotificationListener.Current;
        HashSet<uint>? seenIds = null;
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(2));
        do
        {
            ct.ThrowIfCancellationRequested();
            if (listener.GetAccessStatus() != UserNotificationListenerAccessStatus.Allowed)
                throw new UnauthorizedAccessException("系统通知访问权限已被撤销。");
            var items = await listener.GetNotificationsAsync(NotificationKinds.Toast);
            ct.ThrowIfCancellationRequested();
            var activeIds = new HashSet<uint>(items.Count);
            foreach (var n in items)
            {
                // 初次只建立快照。空快照也算初始化完成，以免漏掉第一条新通知。
                if (!activeIds.Add(n.Id) || seenIds is null || seenIds.Contains(n.Id)) continue;
                string app = n.AppInfo?.DisplayInfo?.DisplayName ?? "";
                if (!MatchesAppFilter(app, _filterRaw)) continue;
                var binding = n.Notification?.Visual?.GetBinding(KnownNotificationBindings.ToastGeneric);
                var texts = binding?.GetTextElements()?.Select(t => t.Text?.Trim() ?? "").Where(s => s.Length > 0).ToArray()
                            ?? Array.Empty<string>();
                if (texts.Length == 0) continue;
                string body = texts.Length > 1 ? string.Join(" · ", texts.Skip(1)) : "";
                ct.ThrowIfCancellationRequested();
                NotificationReceived?.Invoke(new ToastDigest(n.Id, string.IsNullOrWhiteSpace(app) ? "通知" : app, texts[0], body));
            }
            seenIds = activeIds;
        } while (await timer.WaitForNextTickAsync(ct));
    }

    private static bool MatchesAppFilter(string appName, string filterRaw)
    {
        if (string.IsNullOrWhiteSpace(filterRaw)) return true;
        foreach (string part in filterRaw.Split(new[] { ',', ';', '\r', '\n' },
                     StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (appName.Contains(part, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    public void Dispose() => _session.Dispose();
}
