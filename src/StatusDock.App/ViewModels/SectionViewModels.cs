using System.Collections.ObjectModel;
using System.Windows.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using StatusDock.Core.Claude;
using StatusDock.Core.Common;
using StatusDock.Core.Hrm;
using StatusDock.Core.Providers;

namespace StatusDock.App.ViewModels;

public sealed record InfoRow(string Label, string Value);

// ==================================================================== HRM

public sealed partial class HrmViewModel : ObservableObject
{
    [ObservableProperty] private bool _isConfigured;
    [ObservableProperty] private bool _hasData;
    [ObservableProperty] private bool _isOnShift;
    [ObservableProperty] private string _statusText = "Not connected";
    [ObservableProperty] private Brush _statusBrush = Palette.Neutral;
    [ObservableProperty] private string _workedText = "—";
    [ObservableProperty] private string _targetText = "";
    [ObservableProperty] private double _progress;
    [ObservableProperty] private string _remainingText = "";
    [ObservableProperty] private string _etaText = "";
    [ObservableProperty] private string _firstInText = "—";
    [ObservableProperty] private string _lastInText = "—";
    [ObservableProperty] private string _lastOutText = "—";
    [ObservableProperty] private string _punchCountText = "—";
    [ObservableProperty] private string _syncText = "";
    [ObservableProperty] private bool _isStale;
    [ObservableProperty] private string? _errorText;
    [ObservableProperty] private string _punchesNote = "";
    [ObservableProperty] private ProviderHealth _health = new(ProviderStatus.NotConfigured, "Not connected");

    public ObservableCollection<InfoRow> Punches { get; } = [];
    public ObservableCollection<HistoryRow> History { get; } = [];

    public sealed record HistoryRow(string Date, string Status, string Worked, string FirstIn, string LastOut, double Progress);

    public void Update(HrmMonitor m, bool configured, int targetMinutes, DateTimeOffset now)
    {
        IsConfigured = configured;
        var v = m.View();
        HasData = m.HasData && v.HasData;
        IsStale = m.HasData && m.IsStale;
        IsOnShift = v.IsOnShift;
        ErrorText = m.LastErrorKind is HrmErrorKind.None or HrmErrorKind.NotConfigured ? null : m.LastError;

        Health = !configured ? new ProviderHealth(ProviderStatus.NotConfigured, "Not connected")
            : m.LastErrorKind == HrmErrorKind.Unauthorized ? new ProviderHealth(ProviderStatus.Error, "Key rejected — reconnect", m.LastSuccessAt)
            : m.LastErrorKind == HrmErrorKind.Forbidden ? new ProviderHealth(ProviderStatus.Error, "Missing permission", m.LastSuccessAt)
            : !m.HasData ? new ProviderHealth(m.LastError is null ? ProviderStatus.Connecting : ProviderStatus.Stale, m.LastError ?? "Connecting…")
            : m.IsStale ? new ProviderHealth(ProviderStatus.Stale, "Stale", m.LastSuccessAt)
            : new ProviderHealth(ProviderStatus.Connected, "Connected", m.LastSuccessAt);

        if (!configured) { StatusText = "Not connected"; StatusBrush = Palette.Neutral; }
        else if (!HasData) { StatusText = m.LastError is null ? "Connecting…" : "No data"; StatusBrush = Palette.Neutral; }
        else { StatusText = v.IsOnShift ? "On shift" : "Off shift"; StatusBrush = v.IsOnShift ? Palette.Running : Palette.Idle; }

        WorkedText = HasData ? TimeFormat.Minutes(v.WorkedMinutes) : "—";
        TargetText = $"of {TimeFormat.Minutes(targetMinutes)}";
        Progress = HasData ? v.Progress : 0;
        RemainingText = !HasData ? "" : v.TargetReached ? "Target reached" : $"{TimeFormat.Minutes(v.RemainingMinutes)} left";
        EtaText = v.ExpectedCompletion is { } eta ? $"Done ≈ {eta.ToLocalTime():HH:mm}" : HasData && !v.TargetReached && !v.IsOnShift ? "Paused (off shift)" : "";
        FirstInText = Fmt(v.FirstIn);
        LastInText = Fmt(v.LastIn);
        LastOutText = Fmt(v.LastOut);
        PunchCountText = v.PunchCount?.ToString() ?? "—";
        SyncText = m.LastSuccessAt is { } ok
            ? (m.IsStale ? $"Stale · last sync {TimeFormat.Ago(ok, now)}" : $"Synced {TimeFormat.Ago(ok, now)}")
            : configured ? (m.LastError ?? "Waiting for first sync…") : "Add a personal API key in Connections";

        PunchesNote = m.PunchesAvailable == false
            ? "Punch history needs the optional attendance.punches.read scope on your HRM key."
            : m.TodaysPunches is { Count: 0 } ? "No punches recorded today." : "";
        Sync(Punches, (m.PunchesAvailable == true && HasData ? m.TodaysPunches ?? [] : [])
            .Select(p => new InfoRow($"{p.PunchedAt.ToLocalTime():HH:mm}", $"{p.Type}{(p.Voided ? " (voided)" : "")} · {p.Source}")).ToList());
        Sync(History, m.History.OrderByDescending(d => d.LocalDate).Take(14).Select(d => new HistoryRow(
            d.LocalDate.ToString("ddd dd MMM"), d.Status ?? "—", TimeFormat.Minutes(d.WorkedMinutes),
            Fmt(d.FirstInAt), Fmt(d.LastOutAt), targetMinutes > 0 ? Math.Clamp(d.WorkedMinutes / (double)targetMinutes, 0, 1) : 0)).ToList());
    }

    private static string Fmt(DateTimeOffset? t) => t is { } x ? x.ToLocalTime().ToString("HH:mm") : "—";

    internal static void Sync<T>(ObservableCollection<T> target, IReadOnlyList<T> items)
    {
        if (target.SequenceEqual(items)) return;
        target.Clear();
        foreach (var i in items) target.Add(i);
    }
}

// ==================================================================== Claude usage

public sealed partial class UsageWindowViewModel : ObservableObject
{
    [ObservableProperty] private string _key = "";
    [ObservableProperty] private string _label = "";
    [ObservableProperty] private string _shortLabel = "";
    [ObservableProperty] private double _percent;
    [ObservableProperty] private string _percentText = "—";
    [ObservableProperty] private string _resetText = "";
    [ObservableProperty] private string _note = "";
    [ObservableProperty] private bool _hasValue;
    [ObservableProperty] private bool _isStale;
    [ObservableProperty] private Brush _barBrush = Palette.Accent;

    public void Update(UsageWindowView v, DateTimeOffset now)
    {
        Key = v.Key;
        Label = v.Label;
        ShortLabel = v.Key switch { "five_hour" => "5-hour", "seven_day" => "Weekly", _ => v.Label };
        HasValue = v.Availability == UsageAvailability.Available && v.UsedPercentage is not null;
        IsStale = v.IsStale;
        Percent = HasValue ? Math.Clamp(v.UsedPercentage!.Value, 0, 100) : 0;
        PercentText = HasValue ? $"{v.UsedPercentage:0}%" : "—";
        BarBrush = HasValue ? Palette.ForPercent(Percent) : Palette.Neutral;
        ResetText = v.ResetsAt is { } r && r > now
            ? $"Resets in {TimeFormat.Duration(r - now)} · {r.ToLocalTime():ddd HH:mm}"
            : v.Availability == UsageAvailability.ResetPassed ? "Window reset — awaiting fresh data" : "";
        Note = v.Availability switch
        {
            UsageAvailability.NoData => "No data from Claude Code yet",
            UsageAvailability.NotProvided => "Not reported by Claude Code for this account/session",
            UsageAvailability.ResetPassed => "Reset passed",
            _ when v.IsStale && v.ObservedAt is { } o => $"Last updated {TimeFormat.Ago(o, now)}",
            _ when v.ObservedAt is { } o => $"Updated {TimeFormat.Ago(o, now)}",
            _ => "",
        };
    }
}

public sealed partial class UsageViewModel : ObservableObject
{
    [ObservableProperty] private string _sourceText = "";
    [ObservableProperty] private bool _hasAnyData;
    [ObservableProperty] private ProviderHealth _health = new(ProviderStatus.NotConfigured, "Not set up");

    public UsageWindowViewModel FiveHour { get; } = new();
    public UsageWindowViewModel Weekly { get; } = new();
    public ObservableCollection<UsageWindowViewModel> Windows { get; } = [];
    public ObservableCollection<SessionStatRow> SessionStats { get; } = [];

    public sealed record SessionStatRow(string Project, string Session, string Model, string Context, string Cost);

    public void Update(UsageTracker u, IEnumerable<Core.Sessions.SessionInfo> sessions, bool integrationInstalled, DateTimeOffset now)
    {
        FiveHour.Update(u.View("five_hour"), now);
        Weekly.Update(u.View("seven_day"), now);
        var views = u.AllViews();
        while (Windows.Count > views.Count) Windows.RemoveAt(Windows.Count - 1);
        for (var i = 0; i < views.Count; i++)
        {
            if (i >= Windows.Count) Windows.Add(new UsageWindowViewModel());
            Windows[i].Update(views[i], now);
        }
        HasAnyData = u.LastRateLimitsAt is not null;
        SourceText = u.LastRateLimitsAt is { } at
            ? $"From Claude Code's status line · last received {TimeFormat.Ago(at, now)}"
            : u.LastStatusLineAt is not null
                ? "Claude Code is reporting sessions but no subscription limits (they appear for Pro/Max sign-ins after the first response)."
                : integrationInstalled
                    ? "Waiting for Claude Code to report usage (it does so after a response in any session)."
                    : "Enable the Claude Code integration in Connections to receive usage.";
        Health = !integrationInstalled && u.LastStatusLineAt is null ? new ProviderHealth(ProviderStatus.NotConfigured, "Integration not enabled")
            : u.LastRateLimitsAt is null ? new ProviderHealth(ProviderStatus.Connecting, "Waiting for data")
            : now - u.LastRateLimitsAt > u.StaleAfter ? new ProviderHealth(ProviderStatus.Stale, "Stale", u.LastRateLimitsAt)
            : new ProviderHealth(ProviderStatus.Connected, "Live", u.LastRateLimitsAt);

        HrmViewModel.Sync(SessionStats, sessions
            .Where(s => s.IsLive && (s.Model is not null || s.ContextPercent is not null || s.CostUsd is not null))
            .OrderByDescending(s => s.LastActivityAt)
            .Select(s => new SessionStatRow(s.ProjectName, s.Name ?? s.SessionId[..Math.Min(8, s.SessionId.Length)],
                s.Model ?? "—", s.ContextPercent is { } c ? $"{c:0}%" : "—", s.CostUsd is { } d ? $"${d:0.00}" : "—"))
            .ToList());
    }
}
