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

    private readonly HashSet<uint> _seenIds = new();
    private Timer? _timer;
    private volatile bool _enabled;
    private volatile string _filterRaw = "";
    private volatile bool _disposed;
    private int _polling;
    private bool _accessRequested;

    public void Configure(bool enabled, string? appFilter)
    {
        _filterRaw = appFilter ?? "";
        if (_enabled == enabled) return;
        _enabled = enabled;
        if (enabled && !_disposed)
        {
            _timer ??= new Timer(_ => _ = PollAsync(), null, 0, 2000);
        }
        else
        {
            _timer?.Dispose();
            _timer = null;
            lock (_seenIds) _seenIds.Clear();
        }
    }

    private async Task PollAsync()
    {
        if (!_enabled || _disposed || Interlocked.Exchange(ref _polling, 1) != 0) return;
        try
        {
            var listener = UserNotificationListener.Current;
            if (!_accessRequested)
            {
                _accessRequested = true;
                var access = await listener.RequestAccessAsync();
                if (access != UserNotificationListenerAccessStatus.Allowed)
                {
                    _enabled = false;
                    return;
                }
            }
            var items = await listener.GetNotificationsAsync(NotificationKinds.Toast);
            if (items is null || items.Count == 0) return;

            bool firstSeed;
            lock (_seenIds) firstSeed = _seenIds.Count == 0;

            var activeIds = new HashSet<uint>(items.Count);
            var newItems = new List<ToastDigest>();
            foreach (var n in items)
            {
                activeIds.Add(n.Id);
                bool isNew;
                lock (_seenIds) isNew = _seenIds.Add(n.Id);
                if (!isNew || firstSeed) continue;

                string app = n.AppInfo?.DisplayInfo?.DisplayName ?? "";
                if (!MatchesAppFilter(app, _filterRaw)) continue;

                var binding = n.Notification?.Visual?.GetBinding(KnownNotificationBindings.ToastGeneric);
                var texts = binding?.GetTextElements()?.Select(t => t.Text?.Trim() ?? "").Where(s => s.Length > 0).ToArray()
                            ?? Array.Empty<string>();
                if (texts.Length == 0) continue;

                string title = texts[0];
                string body = texts.Length > 1 ? string.Join(" · ", texts.Skip(1)) : "";
                newItems.Add(new ToastDigest(n.Id, string.IsNullOrWhiteSpace(app) ? "通知" : app, title, body));
            }

            lock (_seenIds) _seenIds.IntersectWith(activeIds);

            foreach (var d in newItems)
                NotificationReceived?.Invoke(d);
        }
        catch { }
        finally
        {
            Volatile.Write(ref _polling, 0);
        }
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

    public void Dispose()
    {
        _disposed = true;
        _enabled = false;
        _timer?.Dispose();
        _timer = null;
    }
}
