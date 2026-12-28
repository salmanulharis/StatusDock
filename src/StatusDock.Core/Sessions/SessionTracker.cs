using System.Text.Json;
using StatusDock.Core.Common;

namespace StatusDock.Core.Sessions;

public sealed record SessionTransition(SessionInfo Session, SessionState From, SessionState To, ActivityKind Kind, string Text);

/// <summary>
/// Tracks Claude Code sessions from three signal sources:
///  1. Hook events (documented, immediate) — primary for transitions.
///  2. <c>claude agents --json --all</c> snapshots (documented) — authoritative for existence and busy/idle/waiting.
///  3. OS process liveness — confirms a session's process is gone.
/// Every state records its <see cref="StateBasis"/>. No state is derived from elapsed time alone.
/// Thread-safe: all public members lock.
/// </summary>
public sealed class SessionTracker
{
    /// <summary>A busy→idle change without a Stop event must persist this long before we infer an interrupt
    /// (hook delivery is asynchronous and can trail the CLI by a few hundred ms).</summary>
    public static readonly TimeSpan InterruptConfirmDelay = TimeSpan.FromSeconds(4);

    private readonly object _gate = new();
    private readonly Dictionary<string, SessionInfo> _sessions = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<ActivityItem> _activity = [];
    private readonly IProjectResolver _resolver;
    private readonly IClock _clock;

    public SessionTracker(IProjectResolver resolver, IClock? clock = null)
    {
        _resolver = resolver;
        _clock = clock ?? SystemClock.Instance;
    }

    public event Action<SessionTransition>? Transition;
    public event Action? Changed;

    public int MaxActivity { get; set; } = 300;
    public TimeSpan HistoryRetention { get; set; } = TimeSpan.FromHours(12);
    public DateTimeOffset? LastHookAt { get; private set; }
    public DateTimeOffset? LastReconcileAt { get; private set; }
    /// <summary>Last evidence of Claude working anywhere (any hook, or a busy/waiting session in the official list).</summary>
    public DateTimeOffset? LastClaudeActivityAt { get; private set; }
    /// <summary>Last time any turn finished (Stop / StopFailure): account usage may have changed since.</summary>
    public DateTimeOffset? LastTurnEndedAt { get; private set; }

    /// <summary>A CLI status this much newer than a hook-based state overrides it (hooks are delivered asynchronously).</summary>
    public static readonly TimeSpan HookGrace = TimeSpan.FromSeconds(3);

    // ---------------------------------------------------------------- queries

    public IReadOnlyList<SessionInfo> Sessions
    {
        get { lock (_gate) return _sessions.Values.ToList(); }
    }

    public IReadOnlyList<ActivityItem> Activity
    {
        get { lock (_gate) return _activity.ToList(); }
    }

    public IReadOnlyList<ProjectInfo> Projects
    {
        get
        {
            lock (_gate)
            {
                var map = new Dictionary<string, ProjectInfo>(StringComparer.OrdinalIgnoreCase);
                foreach (var s in _sessions.Values)
                {
                    if (!map.TryGetValue(s.ProjectKey, out var p))
                        map[s.ProjectKey] = p = new ProjectInfo { Key = s.ProjectKey, Name = s.ProjectName, Path = s.ProjectDir };
                    p.Sessions.Add(s);
                }
                return map.Values.OrderByDescending(p => p.LastActivityAt).ToList();
            }
        }
    }

    // ---------------------------------------------------------------- hook events

    public void ApplyHook(HookMessage m)
    {
        var transitions = new List<SessionTransition>();
        lock (_gate)
        {
            LastHookAt = m.At;
            LastClaudeActivityAt = MaxN(LastClaudeActivityAt, m.At);
            if (m.EventName is "Stop" or "StopFailure") LastTurnEndedAt = MaxN(LastTurnEndedAt, m.At);
            var s = GetOrCreate(m.SessionId, m.Cwd, m.At, StateBasis.Event);
            if (m.Pid is not null) { s.Pid = m.Pid; s.PidStartFileTime = m.PidStart ?? s.PidStartFileTime; }
            if (!string.IsNullOrEmpty(m.Model)) s.Model = m.Model;
            s.LastActivityAt = Max(s.LastActivityAt, m.At);
            s.LastEvent = m.EventName;
            s.HookEvents++;
            s.AbsentCount = 0;
            if (s.State == SessionState.Ended && m.EventName != "SessionStart") return; // late event after end
            if (m.BackgroundTaskStatuses is { } bts)
            {
                // Any hook that reports background tasks gives the current picture (not only Stop).
                s.BackgroundRunning = bts.Count(IsRunningStatus);
                s.BackgroundUpdatedAt = m.At;
            }

            switch (m.EventName)
            {
                case "SessionStart":
                    s.EndedAt = null;
                    s.StartedAt ??= m.At;
                    Set(s, SessionState.Idle, StateBasis.Event, m.At, null, ActivityKind.SessionStarted,
                        $"Session started ({m.Source ?? "startup"})", transitions);
                    break;

                case "UserPromptSubmit":
                    s.TurnTasksCreated = s.TurnTasksCompleted = 0;
                    s.PendingIdleSince = null;
                    Set(s, SessionState.Running, StateBasis.Event, m.At, null, ActivityKind.Running, "Working", transitions);
                    break;

                case "PermissionRequest":
                    Set(s, SessionState.Waiting, StateBasis.Event, m.At, Detail("Permission", m.ToolName),
                        ActivityKind.Waiting, $"Needs permission{(m.ToolName is null ? "" : $" for {m.ToolName}")}", transitions);
                    break;

                case "Notification":
                    HandleNotification(s, m, transitions);
                    break;

                case "PostToolUse":
                case "PostToolUseFailure":
                case "PermissionDenied":
                    if (m.ToolName is not null) s.LastTool = m.ToolName;
                    if (m.EventName == "PostToolUseFailure" && m.IsInterrupt == true)
                    {
                        Set(s, SessionState.Interrupted, StateBasis.Event, m.At, "Interrupted during tool use",
                            ActivityKind.Interrupted, "Interrupted", transitions);
                    }
                    else if (s.State is SessionState.Waiting or SessionState.Unknown or SessionState.Idle or SessionState.Interrupted)
                    {
                        // Tool activity proves Claude is working again (e.g. after a permission prompt).
                        s.PendingIdleSince = null;
                        Set(s, SessionState.Running, StateBasis.Event, m.At, null, ActivityKind.Running, "Working", transitions);
                    }
                    break;

                case "Stop":
                    s.PendingIdleSince = null;
                    if (s.TurnTasksCreated > 0 && s.TurnTasksCompleted >= s.TurnTasksCreated && s.BackgroundRunning == 0)
                        Set(s, SessionState.Completed, StateBasis.Event, m.At, $"{s.TurnTasksCompleted} task(s) completed",
                            ActivityKind.Completed, "Finished responding — task list completed", transitions);
                    else
                        Set(s, SessionState.Responded, StateBasis.Event, m.At,
                            s.BackgroundRunning > 0 ? $"{s.BackgroundRunning} background task(s) running" : null,
                            ActivityKind.Responded, "Finished responding", transitions);
                    break;

                case "StopFailure":
                    s.PendingIdleSince = null;
                    Set(s, SessionState.Interrupted, StateBasis.Event, m.At, m.Error ?? "error",
                        ActivityKind.Interrupted, $"Stopped with error: {m.Error ?? "unknown"}", transitions);
                    break;

                case "SubagentStart":
                    if (m.AgentId is not null) s.ActiveSubagents.Add(m.AgentId);
                    break;

                case "SubagentStop":
                    if (m.AgentId is not null) s.ActiveSubagents.Remove(m.AgentId);
                    s.SubagentsCompleted++;
                    Log(s, m.At, ActivityKind.BackgroundCompleted, $"Subagent finished{(m.AgentType is null ? "" : $" ({m.AgentType})")}", transitions, s.State);
                    break;

                case "TaskCreated":
                    s.TasksCreated++;
                    s.TurnTasksCreated++;
                    break;

                case "TaskCompleted":
                    s.TasksCompleted++;
                    s.TurnTasksCompleted++;
                    Log(s, m.At, ActivityKind.TaskCompleted, "Task completed", transitions, s.State);
                    break;

                case "SessionEnd":
                    s.EndedAt = m.At;
                    s.ActiveSubagents.Clear();
                    Set(s, SessionState.Ended, StateBasis.Event, m.At, m.Reason, ActivityKind.Ended,
                        $"Session ended ({m.Reason ?? "other"})", transitions);
                    break;
            }
        }
        Publish(transitions);
    }

    private void HandleNotification(SessionInfo s, HookMessage m, List<SessionTransition> t)
    {
        switch (m.NotificationType)
        {
            case "permission_prompt":
                Set(s, SessionState.Waiting, StateBasis.Event, m.At, Detail("Permission", m.ToolName),
                    ActivityKind.Waiting, "Needs permission", t);
                break;
            case "elicitation_dialog":
            case "elicitation_url_dialog":
            case "agent_needs_input":
                Set(s, SessionState.Waiting, StateBasis.Event, m.At, "Needs your input",
                    ActivityKind.Waiting, "Waiting for your input", t);
                break;
            case "agent_completed":
                Log(s, m.At, ActivityKind.BackgroundCompleted, "Background agent completed", t, s.State);
                break;
            // idle_prompt: Claude has been waiting for the next prompt; it does not change state.
        }
    }

    // ---------------------------------------------------------------- statusLine

    public void ApplyStatusLine(StatusLineMessage m)
    {
        lock (_gate)
        {
            var s = GetOrCreate(m.SessionId, m.ProjectDir ?? m.Cwd, m.At, StateBasis.Event);
            if (m.Pid is not null) { s.Pid = m.Pid; s.PidStartFileTime = m.PidStart ?? s.PidStartFileTime; }
            if (m.Model is not null) s.Model = m.Model;
            if (m.ContextPercent is not null) s.ContextPercent = m.ContextPercent;
            if (m.CostUsd is not null) s.CostUsd = m.CostUsd;
        }
        Changed?.Invoke();
    }

    // ---------------------------------------------------------------- reconciliation

    /// <summary>
    /// Reconcile with an official <c>claude agents --json --all</c> snapshot.
    /// <paramref name="isProcessAlive"/> confirms liveness for sessions missing from the list.
    /// </summary>
    public void ApplyAgentsSnapshot(IReadOnlyList<AgentEntry> entries, Func<SessionInfo, bool?> isProcessAlive)
    {
        var now = _clock.Now;
        var transitions = new List<SessionTransition>();
        lock (_gate)
        {
            LastReconcileAt = now;
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var e in entries)
            {
                seen.Add(e.SessionId);
                var s = GetOrCreate(e.SessionId, e.Cwd, now, StateBasis.Reconciled);
                s.AbsentCount = 0;
                if (e.Pid is not null && e.Pid != s.Pid) { s.Pid = e.Pid; s.PidStartFileTime = null; }
                if (e.Name is not null) s.Name = e.Name;
                if (e.Kind is not null) s.Kind = e.Kind;
                if (e.StartedAt is not null) s.StartedAt = e.StartedAt;
                s.CliStatus = e.State ?? e.Status;
                ReconcileStatus(s, e, now, transitions);
            }

            foreach (var s in _sessions.Values)
            {
                if (seen.Contains(s.SessionId) || s.State is SessionState.Ended or SessionState.Disconnected) continue;
                s.AbsentCount++;
                var alive = isProcessAlive(s);
                if (alive == false || (alive is null && s.AbsentCount >= 2))
                {
                    s.ActiveSubagents.Clear();
                    Set(s, SessionState.Disconnected, StateBasis.Reconciled, now,
                        alive == false ? "Process exited without an end event" : "No longer listed by Claude Code",
                        ActivityKind.Disconnected, "Session disconnected", transitions);
                }
            }
            Prune(now);
        }
        Publish(transitions);
    }

    private void ReconcileStatus(SessionInfo s, AgentEntry e, DateTimeOffset now, List<SessionTransition> t)
    {
        var status = (e.State ?? e.Status ?? "").ToLowerInvariant();
        switch (status)
        {
            case "busy" or "running" or "working" or "shell":
                s.PendingIdleSince = null;
                s.LastActivityAt = Max(s.LastActivityAt, now); // a turn is in progress right now
                LastClaudeActivityAt = MaxN(LastClaudeActivityAt, now);
                if (s.State is not (SessionState.Running or SessionState.Waiting))
                    Set(s, SessionState.Running, StateBasis.Reconciled, now, null, ActivityKind.Running, "Working", t);
                else if (s.State == SessionState.Waiting && (s.Basis != StateBasis.Event || now - s.StateSince > HookGrace))
                    // The prompt was answered: Claude Code's own list now says busy, and it's newer than the waiting event
                    // (e.g. a permission granted without a tool event yet, or a missed hook).
                    Set(s, SessionState.Running, StateBasis.Reconciled, now, null, ActivityKind.Running, "Working", t);
                break;

            case "waiting" or "blocked" or "needs_input" or "awaiting_input":
                s.PendingIdleSince = null;
                LastClaudeActivityAt = MaxN(LastClaudeActivityAt, now);
                if (s.State != SessionState.Waiting) s.LastActivityAt = Max(s.LastActivityAt, now);
                var detail = string.IsNullOrWhiteSpace(e.WaitingFor) ? "Needs your input" : $"Waiting for {Clip(e.WaitingFor, 40)}";
                if (s.State != SessionState.Waiting)
                    Set(s, SessionState.Waiting, StateBasis.Reconciled, now, detail, ActivityKind.Waiting, "Waiting for your input", t);
                else if (string.IsNullOrEmpty(s.Detail)) s.Detail = detail;
                break;

            case "idle" or "ready":
                if (s.State is SessionState.Running or SessionState.Waiting)
                {
                    s.LastActivityAt = Max(s.LastActivityAt, now); // the turn ended between the last poll and now
                    if (s.HookEvents == 0)
                    {
                        // No hook data for this session (integration not enabled): a finished turn and an interrupt look
                        // identical from the CLI, so claim neither — just report what is known.
                        s.PendingIdleSince = null;
                        Set(s, SessionState.Idle, StateBasis.Reconciled, now, "Turn ended",
                            ActivityKind.Running, "Idle", t, log: false);
                    }
                    else if (s.PendingIdleSince is null) s.PendingIdleSince = now;
                    else if (now - s.PendingIdleSince >= InterruptConfirmDelay)
                    {
                        s.PendingIdleSince = null;
                        // Documented: Stop does not fire on user interrupt. busy→idle with no Stop ⇒ most likely interrupted.
                        Set(s, SessionState.Interrupted, StateBasis.Inferred, now, "Stopped without a completion event",
                            ActivityKind.Interrupted, "Stopped without completing (likely interrupted)", t);
                    }
                }
                else if (s.State is SessionState.Unknown or SessionState.Disconnected)
                {
                    Set(s, SessionState.Idle, StateBasis.Reconciled, now, null, ActivityKind.Running, "Idle", t, log: false);
                }
                break;

            case "completed" or "done" or "ended" or "exited" or "finished" or "stopped":
                if (s.State != SessionState.Ended)
                {
                    s.EndedAt ??= now;
                    Set(s, SessionState.Ended, StateBasis.Reconciled, now, status, ActivityKind.Ended, "Session ended", t);
                }
                break;

            case "failed" or "error":
                if (s.State != SessionState.Interrupted)
                    Set(s, SessionState.Interrupted, StateBasis.Reconciled, now, status, ActivityKind.Interrupted, "Session reported an error", t);
                break;

            default:
                // A status StatusDock does not understand (or none at all) establishes nothing. Only states that came
                // from the session list itself are downgraded; a hook event is newer, more specific evidence.
                s.PendingIdleSince = null;
                if (s.Basis != StateBasis.Event && s.State is not (SessionState.Unknown or SessionState.Ended or SessionState.Disconnected))
                    Set(s, SessionState.Unknown, StateBasis.Reconciled, now,
                        status.Length == 0 ? "Claude Code reported no status" : $"Claude Code reported \"{Clip(status, 24)}\"",
                        ActivityKind.Running, "Unknown", t, log: false);
                break;
        }
    }

    /// <summary>Periodic liveness sweep (cheap: OS process lookups only).</summary>
    public void CheckLiveness(Func<SessionInfo, bool?> isProcessAlive)
    {
        var now = _clock.Now;
        var transitions = new List<SessionTransition>();
        int before, after;
        lock (_gate)
        {
            before = _sessions.Count;
            foreach (var s in _sessions.Values)
            {
                if (!s.IsLive || s.Pid is null) continue;
                if (isProcessAlive(s) == false)
                {
                    s.ActiveSubagents.Clear();
                    Set(s, SessionState.Disconnected, StateBasis.Reconciled, now, "Process exited without an end event",
                        ActivityKind.Disconnected, "Session disconnected", transitions);
                }
            }
            Prune(now);
            after = _sessions.Count;
        }
        // This runs every few seconds: only a real change may refresh the UI and rewrite the state file.
        if (transitions.Count > 0 || before != after) Publish(transitions);
    }

    // ---------------------------------------------------------------- persistence

    public string Serialize()
    {
        lock (_gate)
        {
            var dto = new PersistedState(_sessions.Values.ToList(), _activity.ToList());
            return JsonSerializer.Serialize(dto, JsonDefaults.Compact);
        }
    }

    /// <summary>Restore after a restart/crash. Every live session becomes Unknown/Restored until confirmed.</summary>
    public void Restore(string json)
    {
        var dto = JsonSerializer.Deserialize<PersistedState>(json, JsonDefaults.Options);
        if (dto is null) return;
        lock (_gate)
        {
            var now = _clock.Now;
            foreach (var s in dto.Sessions)
            {
                if (s.IsLive)
                {
                    s.RestoredFrom = s.State;
                    s.RestoredSince = s.StateSince;
                    s.State = SessionState.Unknown;
                    s.Basis = StateBasis.Restored;
                    s.Detail = "Awaiting confirmation after restart";
                    s.PendingIdleSince = null;
                }
                _sessions[s.SessionId] = s;
            }
            _activity.Clear();
            _activity.AddRange(dto.Activity.TakeLast(MaxActivity));
            Prune(now);
        }
        Changed?.Invoke();
    }

    private sealed record PersistedState(List<SessionInfo> Sessions, List<ActivityItem> Activity);

    // ---------------------------------------------------------------- helpers

    private SessionInfo GetOrCreate(string sessionId, string? dir, DateTimeOffset at, StateBasis basis)
    {
        if (_sessions.TryGetValue(sessionId, out var s))
        {
            if (!string.IsNullOrEmpty(dir) && (string.IsNullOrEmpty(s.Cwd) || s.ProjectKey == "(unknown)"))
                ApplyIdentity(s, dir);
            return s;
        }
        s = new SessionInfo { SessionId = sessionId, LastActivityAt = at, StateSince = at, Basis = basis };
        ApplyIdentity(s, dir);
        _sessions[sessionId] = s;
        return s;
    }

    private void ApplyIdentity(SessionInfo s, string? dir)
    {
        var id = _resolver.Resolve(dir);
        s.Cwd = string.IsNullOrEmpty(dir) ? s.Cwd : GitAwareProjectResolver.Normalize(dir);
        s.ProjectKey = id.Key;
        s.ProjectName = id.Name;
        s.ProjectDir = id.Path;
        s.IsWorktree = id.IsWorktree;
    }

    private void Set(SessionInfo s, SessionState to, StateBasis basis, DateTimeOffset at, string? detail,
        ActivityKind kind, string text, List<SessionTransition> t, bool log = true)
    {
        var from = s.State;
        if (to is SessionState.Ended or SessionState.Disconnected)
        {
            // Background work belongs to the session process; nothing can still be running once it is gone.
            s.BackgroundRunning = 0;
            s.ActiveSubagents.Clear();
        }
        var changed = from != to || s.Basis != basis || s.Detail != detail;
        s.Basis = basis;
        s.Detail = detail;
        if (from == to && !changed) return;
        if (from != to)
        {
            // Confirming the state a session had before StatusDock restarted keeps its real start time
            // (e.g. "working 12m", not "working since StatusDock started").
            s.StateSince = from == SessionState.Unknown && s.RestoredFrom == to && s.RestoredSince is { } rs ? rs : at;
            s.RestoredFrom = null;
            s.RestoredSince = null;
        }
        s.State = to;
        if (from != to && log) Log(s, at, kind, text, t, from);
    }

    private void Log(SessionInfo s, DateTimeOffset at, ActivityKind kind, string text, List<SessionTransition> t, SessionState from)
    {
        _activity.Add(new ActivityItem(at, s.SessionId, s.ProjectKey, s.ProjectName, kind, text));
        if (_activity.Count > MaxActivity) _activity.RemoveRange(0, _activity.Count - MaxActivity);
        t.Add(new SessionTransition(s, from, s.State, kind, text));
    }

    private void Prune(DateTimeOffset now)
    {
        var dead = _sessions.Values
            .Where(s => !s.IsLive && now - s.StateSince > HistoryRetention)
            .Select(s => s.SessionId).ToList();
        foreach (var id in dead) _sessions.Remove(id);
    }

    private void Publish(List<SessionTransition> transitions)
    {
        foreach (var t in transitions) Transition?.Invoke(t);
        Changed?.Invoke();
    }

    private static bool IsRunningStatus(string? status) =>
        // Only an explicit running-type status counts; a missing or unrecognised status is not assumed to be running.
        status is not null && (status.Equals("running", StringComparison.OrdinalIgnoreCase)
                               || status.Equals("pending", StringComparison.OrdinalIgnoreCase)
                               || status.Equals("in_progress", StringComparison.OrdinalIgnoreCase)
                               || status.Equals("started", StringComparison.OrdinalIgnoreCase));

    private static string Detail(string prefix, string? tool) => tool is null ? prefix : $"{prefix}: {tool}";
    private static string Clip(string s, int n) => s.Length <= n ? s : s[..n] + "…";
    private static DateTimeOffset Max(DateTimeOffset a, DateTimeOffset b) => a > b ? a : b;
    private static DateTimeOffset? MaxN(DateTimeOffset? a, DateTimeOffset b) => a is { } x && x > b ? x : b;
}
