using System.Collections;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Windows.Data;
using System.Windows.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using StatusDock.App.Services;
using StatusDock.Core.Codex;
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
        var codex = s.Provider == "Codex";
        if (codex) Title = $"Codex · {Title}";
        var busyOnly = !codex && s.State == SessionState.Running && s.Basis == StateBasis.Reconciled && s.HookEvents == 0;
        StateText = displayIdle ? $"Idle · {StateLabel(s.State).ToLowerInvariant()} {TimeFormat.Ago(s.StateSince, now)}"
                  : codex && s.State == SessionState.Running ? "In progress"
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
            _ when codex => ("", "Local Codex writer and turn metadata."),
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
                     : s.State == SessionState.Running ? (codex ? $"in progress {since}" : busyOnly ? $"busy {since}" : $"working {since}")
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
    [ObservableProperty] private string _providers = "";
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
        Providers = string.Join(" · ", p.Sessions.Select(s => s.Provider).Distinct());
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
    public string[] Providers { get; } = ["All", "Claude", "Codex"];

    [ObservableProperty] private string _search = "";
    [ObservableProperty] private string _stateFilter = "All";
    [ObservableProperty] private string _sort = "Most recent";
    [ObservableProperty] private string _providerFilter = "All";
    [ObservableProperty] private int _visibleActiveProjects;
    [ObservableProperty] private SessionCounts _visibleCounts = SessionCounts.From([], DateTimeOffset.Now, 10);
    [ObservableProperty] private bool _showClaudeActivity = true;
    [ObservableProperty] private string _visibleRunningLabel = "running";
    [ObservableProperty] private string _visibleRunningTooltip = "";
    [ObservableProperty] private string _emptyTitle = "No Claude Code or Codex sessions yet";
    [ObservableProperty] private string _emptyText = "";
    [ObservableProperty] private string _visibleBackgroundLabel = "background";
    [ObservableProperty] private string _visibleSourceText = "";
    private ProjectInfo[] _claudeProjects = [];
    private ProjectInfo[] _codexProjects = [];
    private DateTimeOffset _projectTime;
    private int _respondedAsIdle;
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
    partial void OnProviderFilterChanged(string value) => UpdateProjectCards();

    public void Update(SessionTracker t, DateTimeOffset now, int respondedAsIdle, string sourceText, ProviderHealth health,
        bool hooksActive, IReadOnlyList<CodexSession> codex)
    {
        var projects = t.Projects;
        _claudeProjects = [.. projects];
        _codexProjects = codex.GroupBy(s => s.Project.Key, StringComparer.OrdinalIgnoreCase).Select(group =>
        {
            var identity = group.First().Project;
            var project = new ProjectInfo { Key = identity.Key, Name = identity.Name, Path = identity.Path };
            foreach (var session in group)
                project.Sessions.Add(new SessionInfo
                {
                    SessionId = "codex-" + session.Id,
                    Provider = "Codex",
                    Name = $"{(session.IsSubagent ? "Subagent" : "Session")} {session.Id[..8]}",
                    ProjectKey = project.Key,
                    ProjectName = project.Name,
                    ProjectDir = project.Path,
                    IsWorktree = session.Project.IsWorktree,
                    Kind = session.IsSubagent && session.State is CodexActivity.Running or CodexActivity.Waiting ? "subagent" : null,
                    State = session.State switch
                    {
                        CodexActivity.Running => SessionState.Running,
                        CodexActivity.Waiting => SessionState.Waiting,
                        CodexActivity.Responded => SessionState.Responded,
                        CodexActivity.Idle => SessionState.Idle,
                        CodexActivity.Interrupted => SessionState.Interrupted,
                        _ => SessionState.Unknown,
                    },
                    StateSince = session.StateAt,
                    LastActivityAt = session.LastActivity,
                    Basis = StateBasis.Reconciled,
                });
            return project;
        }).ToArray();
        _projectTime = now;
        _respondedAsIdle = respondedAsIdle;
        UpdateProjectCards();

        var sessions = t.Sessions;
        var c = UpdateCounts(sessions, now, respondedAsIdle);
        ActiveProjects = projects.Count(p => p.LiveSessions > 0);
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
        UpdateVisibleLabels();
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

    // Whether a project was waiting for the user when it was first seen. It decides if its card starts expanded, and must not
    // depend on when a window is first opened.
    private Dictionary<string, bool> _neededAttention = new(StringComparer.OrdinalIgnoreCase);

    public void NoteProjects(IEnumerable<SessionInfo> claude, IEnumerable<CodexSession> codex)
    {
        var seen = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, waiting) in claude.Select(s => (s.ProjectKey, s.State == SessionState.Waiting))
                     .Concat(codex.Select(s => (s.Project.Key, s.State == CodexActivity.Waiting))))
            seen[key] = _neededAttention.TryGetValue(key, out var first) ? first : waiting || seen.GetValueOrDefault(key);
        _neededAttention = seen;
    }

    /// <summary>The numbers the tray icon and the strips show; everything else is built only for an open window.</summary>
    public SessionCounts UpdateCounts(IReadOnlyList<SessionInfo> sessions, DateTimeOffset now, int respondedAsIdle)
    {
        var c = Counts = SessionCounts.From(sessions, now, respondedAsIdle);
        Running = c.Running;
        Waiting = c.Waiting;
        var allRunningUnconfirmed = sessions.Where(s => s.IsLive && s.State == SessionState.Running).All(s => s.HookEvents == 0 && s.Basis == StateBasis.Reconciled);
        RunningLabel = Running > 0 && allRunningUnconfirmed ? "busy" : "running";
        return c;
    }

    private void UpdateProjectCards()
    {
        IEnumerable<ProjectInfo> source = ProviderFilter switch
        {
            "Claude" => _claudeProjects,
            "Codex" => _codexProjects,
            _ => _claudeProjects.Concat(_codexProjects),
        };
        var projects = source.GroupBy(p => p.Key, StringComparer.OrdinalIgnoreCase)
            .Select(group =>
            {
                var first = group.First();
                var project = new ProjectInfo { Key = first.Key, Name = first.Name, Path = first.Path };
                project.Sessions.AddRange(group.SelectMany(p => p.Sessions));
                return project;
            }).ToList();
        var keys = projects.Select(p => p.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var gone in _all.Where(p => !keys.Contains(p.Key)).ToList()) _all.Remove(gone);
        foreach (var project in projects)
        {
            var vm = _all.FirstOrDefault(x => x.Key.Equals(project.Key, StringComparison.OrdinalIgnoreCase));
            if (vm is null)
            {
                vm = new ProjectViewModel(project.Key, _open) { IsExpanded = _neededAttention.GetValueOrDefault(project.Key, project.NeedsAttention) };
                _all.Add(vm);
            }
            vm.Update(project, _projectTime, _respondedAsIdle);
        }
        VisibleActiveProjects = projects.Count(p => p.LiveSessions > 0);
        VisibleCounts = SessionCounts.From(projects.SelectMany(p => p.Sessions), _projectTime, _respondedAsIdle);
        var activeCodexSubagents = projects.SelectMany(p => p.Sessions)
            .Where(s => s.Provider == "Codex" && s.IsBackgroundSession).ToList();
        VisibleCounts = VisibleCounts with
        {
            Running = VisibleCounts.Running - activeCodexSubagents.Count(s => s.State == SessionState.Running),
            Waiting = VisibleCounts.Waiting - activeCodexSubagents.Count(s => s.State == SessionState.Waiting),
        };
        ShowClaudeActivity = ProviderFilter != "Codex";
        UpdateVisibleLabels();
        View.Refresh();
    }

    private void UpdateVisibleLabels()
    {
        // Claude alone keeps its evidence-based wording; Codex turn state comes from local files ("in progress").
        VisibleRunningLabel = ProviderFilter == "Claude" ? RunningLabel : _codexProjects.Length == 0 && ProviderFilter == "All" ? RunningLabel : "in progress";
        VisibleBackgroundLabel = ProviderFilter == "Codex" ? "background" : BackgroundLabel;
        const string codexSource = "Codex: open chats from local writer locks and turn metadata, checked every 2 s.";
        VisibleSourceText = ProviderFilter switch
        {
            "Claude" => SourceText,
            "Codex" => codexSource + " Waiting for approval needs the optional Codex hooks (Codex usage page).",
            _ => _codexProjects.Length > 0 ? SourceText + " " + codexSource : SourceText,
        };
        VisibleRunningTooltip = ProviderFilter == "Codex" ? "Codex turns in progress, from local turn metadata."
            : VisibleRunningLabel == "in progress" ? RunningTooltip + " Codex: turns in progress, from local turn metadata." : RunningTooltip;
        (EmptyTitle, EmptyText) = ProviderFilter switch
        {
            "Claude" => ("No Claude Code sessions yet",
                "Start Claude Code in Cursor (extension or terminal) and its sessions appear here automatically. Only local metadata is used — never prompts, code or terminal output."),
            "Codex" => ("No open Codex sessions",
                "Enable local Codex session monitoring in Settings, then open a Codex chat in Cursor, VS Code, the CLI or the Codex app. A new chat appears after its first message. Only local metadata is used."),
            _ => ("No Claude Code or Codex sessions yet",
                "Start Claude Code or Codex in Cursor (extension or terminal) and its sessions appear here automatically. Only local metadata is used — never prompts, code or terminal output."),
        };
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
