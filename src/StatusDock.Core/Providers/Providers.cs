namespace StatusDock.Core.Providers;

public enum ProviderStatus
{
    /// <summary>Not set up yet (e.g. no API key, integration not installed).</summary>
    NotConfigured,
    /// <summary>Configured, waiting for first data.</summary>
    Connecting,
    /// <summary>Fresh data.</summary>
    Connected,
    /// <summary>Showing last known data; refresh is failing or overdue.</summary>
    Stale,
    /// <summary>Authentication or configuration problem the user must fix.</summary>
    Error,
    /// <summary>The integration cannot work on this machine (e.g. Claude Code not installed).</summary>
    Unavailable,
    Disabled,
}

public sealed record ProviderHealth(ProviderStatus Status, string Summary, DateTimeOffset? LastSuccess = null, string? Detail = null);

/// <summary>
/// A monitored service. Each provider owns its connection, retrieval, state, error handling and notifications;
/// the shell only hosts it. New integrations (GitHub, cloud, system stats…) implement this interface and
/// register a widget + detail page; nothing else in the app has to change.
/// </summary>
public interface IStatusProvider : IAsyncDisposable
{
    string Id { get; }
    string DisplayName { get; }
    ProviderHealth Health { get; }
    event Action? Changed;
    Task StartAsync(CancellationToken ct);
    /// <summary>Refresh now. <paramref name="userInitiated"/> requests bypass soft rate limits.</summary>
    Task RefreshAsync(bool userInitiated, CancellationToken ct);
}

/// <summary>Notification request raised by a provider; the shell applies user preferences and de-duplication.</summary>
public sealed record ProviderNotification(string ProviderId, string Category, string Title, string Body, string DedupeKey, string? NavigateTo = null);

/// <summary>De-duplicates and rate-limits notifications. Pure logic, unit tested.</summary>
public sealed class NotificationGate
{
    private readonly Dictionary<string, DateTimeOffset> _sent = new();
    private readonly Queue<DateTimeOffset> _recent = new();

    public TimeSpan DedupeWindow { get; init; } = TimeSpan.FromMinutes(30);
    public int MaxPerMinute { get; init; } = 6;

    public bool ShouldSend(string dedupeKey, DateTimeOffset now)
    {
        if (_sent.TryGetValue(dedupeKey, out var last) && now - last < DedupeWindow) return false;
        while (_recent.Count > 0 && now - _recent.Peek() > TimeSpan.FromMinutes(1)) _recent.Dequeue();
        if (_recent.Count >= MaxPerMinute) return false;
        _sent[dedupeKey] = now;
        _recent.Enqueue(now);
        if (_sent.Count > 2000)
            foreach (var k in _sent.Where(kv => now - kv.Value > DedupeWindow).Select(kv => kv.Key).ToList()) _sent.Remove(k);
        return true;
    }
}
