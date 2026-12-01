using StatusDock.Core.Common;
using StatusDock.Core.Providers;
using StatusDock.Core.Settings;
using StatusDock.App.Interop;

namespace StatusDock.App.Services;

/// <summary>
/// Delivers notifications as Windows notifications through the tray icon (shown as toasts on
/// Windows 10/11, honouring Focus Assist / Do Not Disturb). Applies the user's switches,
/// de-duplication and a rate limit. Clicking a notification opens the related dashboard page.
/// </summary>
public sealed class NotificationService
{
    private readonly TrayIcon _tray;
    private readonly Func<AppSettings> _settings;
    private readonly NotificationGate _gate = new() { DedupeWindow = TimeSpan.FromMinutes(20), MaxPerMinute = 5 };
    private readonly ILog _log;
    private readonly object _lock = new();

    public NotificationService(TrayIcon tray, Func<AppSettings> settings, ILog log)
    {
        _tray = tray;
        _settings = settings;
        _log = log;
    }

    public string? LastNavigateTo { get; private set; }

    public void Send(ProviderNotification n, bool enabledByUser)
    {
        if (!_settings().NotificationsEnabled || !enabledByUser) return;
        lock (_lock)
        {
            if (!_gate.ShouldSend(n.DedupeKey, DateTimeOffset.Now)) return;
        }
        LastNavigateTo = n.NavigateTo;
        _log.Info($"Notify [{n.Category}] {n.Title}");
        System.Windows.Application.Current?.Dispatcher.BeginInvoke(() =>
            _tray.ShowBalloon(n.Title, n.Body, warning: n.Category is "error" or "auth"));
    }
}
