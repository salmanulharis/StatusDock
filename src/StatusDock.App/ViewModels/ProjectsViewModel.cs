using System.Collections;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Windows.Data;
using System.Windows.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using StatusDock.Core.Common;
using StatusDock.Core.Providers;
using StatusDock.Core.Sessions;

namespace StatusDock.App.ViewModels;

public sealed partial class SessionViewModel : ObservableObject
{
    public SessionViewModel(string id) => Id = id;
    public string Id { get; }
    [ObservableProperty] private string _title = "";
    [ObservableProperty] private string _stateText = "";
    [ObservableProperty] private string _basisText = "";
    [ObservableProperty] private string _basisTooltip = "";
    [ObservableProperty] private Brush _stateBrush = Palette.Unknown;
    [ObservableProperty] private string _detail = "";
    [ObservableProperty] private string _meta = "";
    [ObservableProperty] private string _lastActivity = "";
    [ObservableProperty] private string _lastActivityTooltip = "";
    [ObservableProperty] private bool _isOngoing;
    [ObservableProperty] private string _duration = "";
    [ObservableProperty] private string _background = "";
    [ObservableProperty] private int _backgroundCount;
    [ObservableProperty] private string _backgroundBadge = "";
    [ObservableProperty] private string _backgroundTooltip = "";
    [ObservableProperty] private bool _isLive;
    [ObservableProperty] private string _directory = "";
    public SessionState State { get; private set; }
    /// <summary>Short lowercase category used for project summaries ("running", "busy", "idle"…).</summary>
    public string SummaryKey { get; private set; } = "unknown";
    /// <summary>Priority of this session's displayed state when choosing the project's dot colour.</summary>
    public int DisplayRank { get; private set; }
    public bool IsBackgroundSession { get; private set; }

    public const string BusyTooltip =
        "Claude Code reports a turn in progress for this session. Without the Claude Code integration (hooks), " +
        "StatusDock can't tell whether Claude is working or waiting for your approval.";

    public void Update(SessionInfo s, DateTimeOffset now, int respondedAsIdleMinutes)
    {
        State = s.State;
        Title = s.Name ?? $"Session {s.SessionId[..Math.Min(8, s.SessionId.Length)]}";
        var displayIdle = s.State is SessionState.Responded or SessionState.Completed
                          && now - s.StateSince > TimeSpan.FromMinutes(respondedAsIdleMinutes);
        // "busy" from the session list alone proves a turn is in progress, not that Claude is actively working:
        // a permission prompt also counts as busy there. Say only what the evidence supports.
        var busyOnly = s.State == SessionState.Running && s.Basis == StateBasis.Reconciled && s.HookEvents == 0;
        StateText = displayIdle ? $"Idle · {StateLabel(s.State).ToLowerInvariant()} {TimeFormat.Ago(s.StateSince, now)}"
                  : busyOnly ? "Busy"
                  : StateLabel(s.State);
        StateBrush = displayIdle ? Palette.Idle : Palette.For(s.State);
        SummaryKey = displayIdle ? "idle" : busyOnly ? "busy" : StateLabel(s.State).ToLowerInvariant() switch
        {
            "waiting for you" => "waiting",
            var k => k,
        };
        DisplayRank = displayIdle ? 3 : s.State switch
        {
            SessionState.Waiting => 9,
            SessionState.Running => 8,
            SessionState.Interrupted => 7,
            SessionState.Responded => 6,
            SessionState.Completed => 5,
            SessionState.Idle => 3,
            SessionState.Unknown => 2,
            _ => 1,
        };
        (BasisText, BasisTooltip) = s.Basis switch
        {
            StateBasis.Inferred => ("~", "Inferred from other signals — not confirmed by an explicit event."),
            StateBasis.Restored => ("?", "Restored after StatusDock restarted — awaiting confirmation."),
            _ when busyOnly => ("", BusyTooltip),
            StateBasis.Reconciled => ("", "Reported by Claude Code's session list ('claude agents')."),
            _ => ("", "Confirmed by a Claude Code hook event."),
        };
        Detail = s.Detail ?? (busyOnly ? "Turn in progress — working or waiting for approval (enable hooks to tell which)"
                 : s.State == SessionState.Running && s.LastTool is not null ? $"Last tool: {s.LastTool}" : "");
        IsBackgroundSession = s.IsBackgroundSession && s.IsLive;
        BackgroundCount = s.IsLive ? s.BackgroundWork : 0;
        var badge = new List<string>();
        if (s.BackgroundRunning > 0) badge.Add($"{s.BackgroundRunning} background task{(s.BackgroundRunning == 1 ? "" : "s")}");
        if (s.ActiveSubagents.Count > 0) badge.Add($"{s.ActiveSubagents.Count} subagent{(s.ActiveSubagents.Count == 1 ? "" : "s")}");
        BackgroundBadge = BackgroundCount > 0 ? string.Join(" · ", badge) : IsBackgroundSession ? "background session" : "";
        BackgroundTooltip = BackgroundCount > 0
            ? $"Still running in the background when Claude last finished a turn here{(s.BackgroundUpdatedAt is { } bu ? $" ({TimeFormat.Ago(bu, now)})" : "")}. " +
              "Claude Code reports background work when a turn ends; the count updates at the next turn end and clears when the session ends."
            : IsBackgroundSession ? "This session was started as a background agent." : "";
        var parts = new List<string>();
        if (s.Model is not null) parts.Add(s.Model);
        if (s.ContextPercent is { } c) parts.Add($"context {c:0}%");
        if (s.IsWorktree) parts.Add("worktree");
        if (s.Kind is not null && s.Kind != "interactive") parts.Add(s.Kind);
        Meta = string.Join(" · ", parts);
        // Ongoing states show how long they've been going (ticks every second while visible); finished states show when
        // the session was last active. Never a bare "5m ago" for a session that is working right now.
        IsOngoing = s.IsLive && s.State is SessionState.Running or SessionState.Waiting;
        var since = TimeFormat.Elapsed(now - s.StateSince);
        LastActivity = !s.IsLive ? $"ended {TimeFormat.Ago(s.EndedAt ?? s.StateSince, now)}"
                     : s.State == SessionState.Waiting ? $"waiting {since}"
                     : s.State == SessionState.Running ? (busyOnly ? $"busy {since}" : $"working {since}")
                     : $"last active {TimeFormat.Ago(s.LastActivityAt, now)}";
        LastActivityTooltip = $"{StateText} since {s.StateSince.ToLocalTime():HH:mm:ss}. " +
                              $"Last Claude activity {TimeFormat.Ago(s.LastActivityAt, now)} ({s.LastActivityAt.ToLocalTime():HH:mm:ss}).";
        Duration = s.StartedAt is { } st ? TimeFormat.Duration((s.EndedAt ?? now) - st) : "";
        Background = s.TasksCreated > 0 ? $"tasks {s.TasksCompleted}/{s.TasksCreated} done" : "";
        IsLive = s.IsLive;
        Directory = s.Cwd ?? s.ProjectDir;
    }

    public static string StateLabel(SessionState s) => s switch
    {
        SessionState.Running => "Running",
        SessionState.Waiting => "Waiting for you",
        SessionState.Idle => "Idle",
        SessionState.Responded => "Responded",
        SessionState.Completed => "Completed",
        SessionState.Interrupted => "Interrupted",
        SessionState.Disconnected => "Disconnected",
        SessionState.Ended => "Ended",
        _ => "Unknown",
    };
}

public sealed partial class ProjectViewModel : ObservableObject
{
    public ProjectViewModel(string key, Action<string> open)
    {
        Key = key;
        OpenCommand = new RelayCommand(() => open(Path));
    }

    public string Key { get; }
    public IRelayCommand OpenCommand { get; }
    public ObservableCollection<SessionViewModel> Sessions { get; } = [];
    [ObservableProperty] private string _name = "";
    [ObservableProperty] private string _path = "";
    [ObservableProperty] private string _summary = "";
    [ObservableProperty] private Brush _stateBrush = Palette.Unknown;
    [ObservableProperty] private string _lastActivity = "";
    [ObservableProperty] private bool _isExpanded;
    [ObservableProperty] private bool _isWorktreeGroup;
    [ObservableProperty] private string _backgroundBadge = "";
    public int BackgroundCount { get; private set; }
    public DateTimeOffset LastActivityAt { get; private set; }
    public int Urgency { get; private set; }
    public bool HasLive { get; private set; }
    public HashSet<SessionState> States { get; } = [];
    public string SearchText { get; private set; } = "";

    public void Update(ProjectInfo p, DateTimeOffset now, int respondedAsIdle)
    {
        Name = p.Name;
        Path = p.Path;
        LastActivityAt = p.LastActivityAt;
        LastActivity = p.Sessions.Any(s => s.IsLive && s.State is SessionState.Running or SessionState.Waiting)
            ? "active now" : $"last active {TimeFormat.Ago(p.LastActivityAt, now)}";
        IsWorktreeGroup = p.Sessions.Any(s => s.IsWorktree);
        HasLive = p.Sessions.Any(s => s.IsLive);
        States.Clear();
        foreach (var s in p.Sessions) States.Add(s.State);

        Urgency = p.Count(SessionState.Waiting) > 0 ? 3 : p.Count(SessionState.Running) > 0 ? 2 : HasLive ? 1 : 0;
        SearchText = $"{p.Name} {p.Path} {string.Join(' ', p.Sessions.Select(s => s.Name))}";

        var ordered = p.Sessions.OrderByDescending(s => s.IsLive).ThenByDescending(s => s.LastActivityAt).ToList();
        var keep = ordered.Select(s => s.SessionId).ToHashSet();
        foreach (var gone in Sessions.Where(v => !keep.Contains(v.Id)).ToList()) Sessions.Remove(gone);
        for (var i = 0; i < ordered.Count; i++)
        {
            var vm = Sessions.FirstOrDefault(v => v.Id == ordered[i].SessionId);
            if (vm is null) { vm = new SessionViewModel(ordered[i].SessionId); Sessions.Insert(Math.Min(i, Sessions.Count), vm); }
            else if (Sessions.IndexOf(vm) != i) Sessions.Move(Sessions.IndexOf(vm), i);
            vm.Update(ordered[i], now, respondedAsIdle);
        }

        // Summary and dot use the same displayed states as the session rows, so colours are consistent everywhere.
        string[] order = ["waiting", "running", "busy", "responded", "completed", "interrupted", "idle", "unknown", "disconnected", "ended"];
        Summary = string.Join(" · ", Sessions.GroupBy(v => v.SummaryKey)
            .OrderBy(g => Array.IndexOf(order, g.Key) is var i && i < 0 ? 99 : i)
            .Select(g => $"{g.Count()} {g.Key}"));
        var top = Sessions.Where(v => v.IsLive).OrderByDescending(v => v.DisplayRank).FirstOrDefault();
        StateBrush = top?.StateBrush ?? Palette.Disconnected;

        // Same rule as the summary chip and the popup (SessionCounts), so the numbers always agree.
        BackgroundCount = p.Sessions.Sum(SessionCounts.BackgroundOf);
        BackgroundBadge = BackgroundCount > 0 ? $"{BackgroundCount} background" : "";
    }
}

public sealed record ActivityRow(string Time, string Project, string Text, Brush Brush);

public sealed partial class ProjectsViewModel : ObservableObject
{
    private readonly Action<string> _open;
    private readonly ObservableCollection<ProjectViewModel> _all = [];

    public ProjectsViewModel(Action<string> open)
    {
        _open = open;
        View = (ListCollectionView)CollectionViewSource.GetDefaultView(_all);
        View.Filter = Filter;
        View.CustomSort = new Sorter(this);
    }

    public ListCollectionView View { get; }
    public ObservableCollection<ActivityRow> Activity { get; } = [];
    public ObservableCollection<SessionViewModel> Attention { get; } = [];
    public string[] StateFilters { get; } = ["All", "Active", "Running", "Waiting", "Background", "Responded", "Completed", "Idle", "Interrupted", "Unknown", "Disconnected"];
    public string[] SortOptions { get; } = ["Most recent", "Needs attention", "Name"];

    [ObservableProperty] private string _search = "";
    [ObservableProperty] private string _stateFilter = "All";
    [ObservableProperty] private string _sort = "Most recent";
    [ObservableProperty] private int _activeProjects;
    [ObservableProperty] private int _running;
    [ObservableProperty] private int _waiting;
    [ObservableProperty] private int _responded;
    [ObservableProperty] private int _idle;
    [ObservableProperty] private int _unknown;
    [ObservableProperty] private int _background;
    [ObservableProperty] private string _runningLabel = "running";
    [ObservableProperty] private string _runningTooltip = "";
    [ObservableProperty] private string _backgroundLabel = "background";
    [ObservableProperty] private string _backgroundTooltip = "";
    /// <summary>Popup line, e.g. "1 background task still running · reported 3m ago". Empty when there is none.</summary>
    [ObservableProperty] private string _backgroundText = "";
    [ObservableProperty] private string _activityEmptyText = "";
    public SessionCounts Counts { get; private set; } = SessionCounts.From([], DateTimeOffset.Now, 10);
    [ObservableProperty] private string _sourceText = "";
    [ObservableProperty] private bool _isEmpty = true;
    [ObservableProperty] private ProviderHealth _health = new(ProviderStatus.Connecting, "Starting");

    /// <summary>Capitalised form of <see cref="RunningLabel"/> for tiles ("Running" or "Busy").</summary>
    public string RunningTitle => RunningLabel == "busy" ? "Busy" : "Running";
    partial void OnRunningLabelChanged(string value) => OnPropertyChanged(nameof(RunningTitle));

    partial void OnSearchChanged(string value) => View.Refresh();
    partial void OnStateFilterChanged(string value) => View.Refresh();
    partial void OnSortChanged(string value) => View.Refresh();

    public void Update(SessionTracker t, DateTimeOffset now, int respondedAsIdle, string sourceText, ProviderHealth health, bool hooksActive)
    {
        var projects = t.Projects;
        var keys = projects.Select(p => p.Key).ToHashSet();
        foreach (var gone in _all.Where(p => !keys.Contains(p.Key)).ToList()) _all.Remove(gone);
        foreach (var p in projects)
        {
            var vm = _all.FirstOrDefault(x => x.Key == p.Key);
            if (vm is null) { vm = new ProjectViewModel(p.Key, _open) { IsExpanded = p.NeedsAttention }; _all.Add(vm); }
            vm.Update(p, now, respondedAsIdle);
        }
        View.Refresh();

        var sessions = t.Sessions;
        var c = Counts = SessionCounts.From(sessions, now, respondedAsIdle);
        ActiveProjects = projects.Count(p => p.LiveSessions > 0);
        Running = c.Running;
        Waiting = c.Waiting;
        Responded = c.Responded;
        Idle = c.Idle;
        Unknown = c.Unknown;
        Background = c.Background;
        var bgParts = new List<string>();
        if (c.BackgroundTasks > 0) bgParts.Add($"{c.BackgroundTasks} background task{(c.BackgroundTasks == 1 ? "" : "s")}");
        if (c.Subagents > 0) bgParts.Add($"{c.Subagents} subagent{(c.Subagents == 1 ? "" : "s")}");
        if (c.BackgroundAgents > 0) bgParts.Add($"{c.BackgroundAgents} background agent{(c.BackgroundAgents == 1 ? "" : "s")}");
        BackgroundText = bgParts.Count == 0 ? ""
            : string.Join(" · ", bgParts) + " still running" +
              (c.BackgroundTasks > 0 && c.BackgroundReportedAt is { } br ? $" · tasks reported {TimeFormat.Ago(br, now)}" : "");
        var allRunningUnconfirmed = sessions.Where(s => s.IsLive && s.State == SessionState.Running).All(s => s.HookEvents == 0 && s.Basis == StateBasis.Reconciled);
        RunningLabel = Running > 0 && allRunningUnconfirmed ? "busy" : "running";
        RunningTooltip = RunningLabel == "busy" ? SessionViewModel.BusyTooltip : "Claude is processing a prompt or running tools.";
        BackgroundLabel = hooksActive ? "background" : "background (needs hooks)";
        BackgroundTooltip = hooksActive
            ? "Background tasks and subagents (counted as tasks, not sessions) that Claude Code reported still running when a turn ended, " +
              "plus sessions started as background agents. A session can have finished responding while its background task keeps running."
            : "Background tasks are reported only through Claude Code hooks. Enable the integration in Connections to see them; " +
              "until then only background agent sessions are counted.";
        ActivityEmptyText = hooksActive
            ? "No Claude activity yet. Sessions starting, finishing a response, waiting for you, completing tasks and background work appear here as they happen."
            : "Activity appears here once the Claude Code integration is enabled (Connections). Without it StatusDock only sees which sessions are busy or idle, so there are no events to list.";
        IsEmpty = projects.Count == 0;
        SourceText = sourceText;
        Health = health;

        var attention = sessions.Where(s => s.IsLive)
            .OrderByDescending(s => s.State == SessionState.Waiting)
            .ThenByDescending(s => s.State == SessionState.Running)
            .ThenByDescending(s => s.LastActivityAt)
            .Take(3)
            .ToList();
        while (Attention.Count > attention.Count) Attention.RemoveAt(Attention.Count - 1);
        for (var i = 0; i < attention.Count; i++)
        {
            if (i >= Attention.Count) Attention.Add(new SessionViewModel(attention[i].SessionId));
            var vm = Attention[i];
            if (vm.Id != attention[i].SessionId) { Attention[i] = vm = new SessionViewModel(attention[i].SessionId); }
            vm.Update(attention[i], now, respondedAsIdle);
            vm.Title = attention[i].ProjectName;
        }

        HrmViewModel.Sync(Activity, t.Activity
            .Where(a => a.Kind is not ActivityKind.Running)
            .Reverse().Take(40)
            .Select(a => new ActivityRow(a.At.ToLocalTime().ToString("HH:mm"), a.ProjectName, a.Text, a.Kind switch
            {
                ActivityKind.Waiting => Palette.Waiting,
                ActivityKind.Responded => Palette.Responded,
                ActivityKind.Completed or ActivityKind.TaskCompleted or ActivityKind.BackgroundCompleted => Palette.Completed,
                ActivityKind.Interrupted => Palette.Interrupted,
                ActivityKind.SessionStarted => Palette.Running,
                _ => Palette.Disconnected,
            })).ToList());
    }

    private bool Filter(object o)
    {
        if (o is not ProjectViewModel p) return false;
        if (!string.IsNullOrWhiteSpace(Search) && !p.SearchText.Contains(Search.Trim(), StringComparison.OrdinalIgnoreCase)) return false;
        return StateFilter switch
        {
            "Active" => p.HasLive,
            "Running" => p.States.Contains(SessionState.Running),
            "Waiting" => p.States.Contains(SessionState.Waiting),
            "Background" => p.BackgroundCount > 0,
            "Unknown" => p.States.Contains(SessionState.Unknown),
            "Responded" => p.States.Contains(SessionState.Responded),
            "Completed" => p.States.Contains(SessionState.Completed),
            "Idle" => p.States.Contains(SessionState.Idle),
            "Interrupted" => p.States.Contains(SessionState.Interrupted),
            "Disconnected" => p.States.Contains(SessionState.Disconnected) || p.States.Contains(SessionState.Ended),
            _ => true,
        };
    }

    private sealed class Sorter(ProjectsViewModel owner) : IComparer
    {
        public int Compare(object? x, object? y)
        {
            if (x is not ProjectViewModel a || y is not ProjectViewModel b) return 0;
            return owner.Sort switch
            {
                "Name" => string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase),
                "Needs attention" => b.Urgency != a.Urgency ? b.Urgency.CompareTo(a.Urgency) : b.LastActivityAt.CompareTo(a.LastActivityAt),
                _ => b.LastActivityAt.CompareTo(a.LastActivityAt),
            };
        }
    }
}
