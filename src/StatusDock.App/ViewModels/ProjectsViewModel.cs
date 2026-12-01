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
    [ObservableProperty] private string _duration = "";
    [ObservableProperty] private string _background = "";
    [ObservableProperty] private bool _isLive;
    [ObservableProperty] private string _directory = "";
    public SessionState State { get; private set; }

    public void Update(SessionInfo s, DateTimeOffset now, int respondedAsIdleMinutes)
    {
        State = s.State;
        Title = s.Name ?? $"Session {s.SessionId[..Math.Min(8, s.SessionId.Length)]}";
        var displayIdle = s.State is SessionState.Responded or SessionState.Completed
                          && now - s.StateSince > TimeSpan.FromMinutes(respondedAsIdleMinutes);
        StateText = displayIdle ? $"Idle · {StateLabel(s.State).ToLowerInvariant()} {TimeFormat.Ago(s.StateSince, now)}" : StateLabel(s.State);
        StateBrush = displayIdle ? Palette.Idle : Palette.For(s.State);
        (BasisText, BasisTooltip) = s.Basis switch
        {
            StateBasis.Inferred => ("~", "Inferred from other signals — not confirmed by an explicit event."),
            StateBasis.Restored => ("?", "Restored after StatusDock restarted — awaiting confirmation."),
            StateBasis.Reconciled => ("", "Confirmed by Claude Code's session list ('claude agents')."),
            _ => ("", "Confirmed by a Claude Code hook event."),
        };
        Detail = s.Detail ?? (s.State == SessionState.Running && s.LastTool is not null ? $"Last tool: {s.LastTool}" : "");
        var parts = new List<string>();
        if (s.Model is not null) parts.Add(s.Model);
        if (s.ContextPercent is { } c) parts.Add($"context {c:0}%");
        if (s.IsWorktree) parts.Add("worktree");
        if (s.Kind is not null && s.Kind != "interactive") parts.Add(s.Kind);
        Meta = string.Join(" · ", parts);
        LastActivity = TimeFormat.Ago(s.LastActivityAt, now);
        Duration = s.StartedAt is { } st ? TimeFormat.Duration((s.EndedAt ?? now) - st) : "";
        var bg = new List<string>();
        if (s.BackgroundRunning > 0) bg.Add($"{s.BackgroundRunning} background task(s)");
        if (s.ActiveSubagents.Count > 0) bg.Add($"{s.ActiveSubagents.Count} subagent(s) running");
        if (s.TasksCreated > 0) bg.Add($"tasks {s.TasksCompleted}/{s.TasksCreated} done");
        Background = string.Join(" · ", bg);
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
        LastActivity = TimeFormat.Ago(p.LastActivityAt, now);
        IsWorktreeGroup = p.Sessions.Any(s => s.IsWorktree);
        HasLive = p.Sessions.Any(s => s.IsLive);
        States.Clear();
        foreach (var s in p.Sessions) States.Add(s.State);

        var counts = new List<string>();
        void C(SessionState st, string label) { var n = p.Count(st); if (n > 0) counts.Add($"{n} {label}"); }
        C(SessionState.Running, "running");
        C(SessionState.Waiting, "waiting");
        C(SessionState.Responded, "responded");
        C(SessionState.Completed, "completed");
        C(SessionState.Idle, "idle");
        C(SessionState.Interrupted, "interrupted");
        C(SessionState.Unknown, "unknown");
        C(SessionState.Disconnected, "disconnected");
        C(SessionState.Ended, "ended");
        Summary = string.Join(" · ", counts);

        Urgency = p.Count(SessionState.Waiting) > 0 ? 3 : p.Count(SessionState.Running) > 0 ? 2 : HasLive ? 1 : 0;
        StateBrush = Urgency switch { 3 => Palette.Waiting, 2 => Palette.Running, 1 => Palette.Responded, _ => Palette.Disconnected };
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
    public string[] StateFilters { get; } = ["All", "Active", "Running", "Waiting", "Responded", "Completed", "Idle", "Interrupted", "Disconnected"];
    public string[] SortOptions { get; } = ["Most recent", "Needs attention", "Name"];

    [ObservableProperty] private string _search = "";
    [ObservableProperty] private string _stateFilter = "All";
    [ObservableProperty] private string _sort = "Most recent";
    [ObservableProperty] private int _activeProjects;
    [ObservableProperty] private int _running;
    [ObservableProperty] private int _waiting;
    [ObservableProperty] private int _responded;
    [ObservableProperty] private int _idle;
    [ObservableProperty] private string _sourceText = "";
    [ObservableProperty] private bool _isEmpty = true;
    [ObservableProperty] private ProviderHealth _health = new(ProviderStatus.Connecting, "Starting");

    partial void OnSearchChanged(string value) => View.Refresh();
    partial void OnStateFilterChanged(string value) => View.Refresh();
    partial void OnSortChanged(string value) => View.Refresh();

    public void Update(SessionTracker t, DateTimeOffset now, int respondedAsIdle, string sourceText, ProviderHealth health)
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
        ActiveProjects = projects.Count(p => p.LiveSessions > 0);
        Running = sessions.Count(s => s.State == SessionState.Running);
        Waiting = sessions.Count(s => s.State == SessionState.Waiting);
        Responded = sessions.Count(s => s.State is SessionState.Responded or SessionState.Completed);
        Idle = sessions.Count(s => s.State == SessionState.Idle);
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
