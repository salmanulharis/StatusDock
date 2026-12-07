using System.Text.Json.Nodes;

namespace StatusDock.Core.Sessions;

/// <summary>Per-session state. Project state is never collapsed into one of these.</summary>
public enum SessionState
{
    /// <summary>Insufficient or contradictory information (e.g. just after StatusDock started).</summary>
    Unknown,
    /// <summary>Claude is processing a request or executing tools.</summary>
    Running,
    /// <summary>Claude is blocked on the user: permission prompt, question, elicitation.</summary>
    Waiting,
    /// <summary>Session alive, not processing, no turn information (from the official CLI).</summary>
    Idle,
    /// <summary>The current turn finished (Stop). Says nothing about the overall task.</summary>
    Responded,
    /// <summary>The turn finished and Claude's tracked task list for it is explicitly all completed.</summary>
    Completed,
    /// <summary>Turn ended with an error (StopFailure) or — inferred — stopped without a completion event.</summary>
    Interrupted,
    /// <summary>The process is gone or no longer listed, without a SessionEnd event.</summary>
    Disconnected,
    /// <summary>SessionEnd received.</summary>
    Ended,
}

/// <summary>Where a state came from. Shown in the UI so inferred states are never presented as fact.</summary>
public enum StateBasis
{
    /// <summary>A documented Claude Code hook event.</summary>
    Event,
    /// <summary>The documented <c>claude agents --json</c> CLI or OS process liveness.</summary>
    Reconciled,
    /// <summary>Derived from other signals; displayed with a "~" marker.</summary>
    Inferred,
    /// <summary>Loaded from StatusDock's own persisted state; not yet confirmed.</summary>
    Restored,
}

public enum ActivityKind
{
    SessionStarted, Running, Waiting, Responded, Completed, TaskCompleted, BackgroundCompleted,
    Interrupted, Disconnected, Ended,
}

public sealed record ActivityItem(
    DateTimeOffset At, string SessionId, string ProjectKey, string ProjectName, ActivityKind Kind, string Text);

public sealed class SessionInfo
{
    public required string SessionId { get; init; }
    [System.Text.Json.Serialization.JsonIgnore]
    public string Provider { get; init; } = "Claude";
    public string? Name { get; set; }
    public string ProjectKey { get; set; } = "";
    public string ProjectDir { get; set; } = "";
    public string ProjectName { get; set; } = "";
    public bool IsWorktree { get; set; }
    public string? Cwd { get; set; }
    public string? Kind { get; set; }
    public int? Pid { get; set; }
    public long? PidStartFileTime { get; set; }
    public DateTimeOffset? StartedAt { get; set; }
    public DateTimeOffset LastActivityAt { get; set; }
    public SessionState State { get; set; } = SessionState.Unknown;
    public StateBasis Basis { get; set; } = StateBasis.Restored;
    public DateTimeOffset StateSince { get; set; }
    /// <summary>Short, non-sensitive detail, e.g. "Permission: Bash" or "rate_limit".</summary>
    public string? Detail { get; set; }
    public string? LastTool { get; set; }
    public string? LastEvent { get; set; }
    public string? Model { get; set; }
    public double? ContextPercent { get; set; }
    public double? CostUsd { get; set; }
    public string? CliStatus { get; set; }
    public int TasksCreated { get; set; }
    public int TasksCompleted { get; set; }
    public int TurnTasksCreated { get; set; }
    public int TurnTasksCompleted { get; set; }
    public int BackgroundRunning { get; set; }
    /// <summary>When Claude Code last reported the background task list (hook data only).</summary>
    public DateTimeOffset? BackgroundUpdatedAt { get; set; }
    /// <summary>Background work currently known to be running: background tasks plus active subagents.</summary>
    [System.Text.Json.Serialization.JsonIgnore] public int BackgroundWork => BackgroundRunning + ActiveSubagents.Count;
    /// <summary>A session started as a background agent (not an interactive chat).</summary>
    [System.Text.Json.Serialization.JsonIgnore] public bool IsBackgroundSession => Kind is not null && !Kind.Equals("interactive", StringComparison.OrdinalIgnoreCase);
    public HashSet<string> ActiveSubagents { get; set; } = [];
    public int SubagentsCompleted { get; set; }
    public DateTimeOffset? PendingIdleSince { get; set; }
    public int AbsentCount { get; set; }
    /// <summary>Hook events received for this session (0 = only CLI data; interrupts are then never inferred).</summary>
    public int HookEvents { get; set; }
    public DateTimeOffset? EndedAt { get; set; }
    /// <summary>State before a StatusDock restart; if reconciliation confirms it, its original start time is kept.</summary>
    public SessionState? RestoredFrom { get; set; }
    public DateTimeOffset? RestoredSince { get; set; }

    public bool IsLive => State is not (SessionState.Ended or SessionState.Disconnected);
}

/// <summary>A project groups sessions that share a project root (worktrees grouped under their main repo).</summary>
public sealed class ProjectInfo
{
    public required string Key { get; init; }
    public required string Name { get; init; }
    public required string Path { get; init; }
    public List<SessionInfo> Sessions { get; } = [];
    public DateTimeOffset LastActivityAt => Sessions.Count == 0 ? DateTimeOffset.MinValue : Sessions.Max(s => s.LastActivityAt);
    public int Count(SessionState s) => Sessions.Count(x => x.State == s);
    public int LiveSessions => Sessions.Count(s => s.IsLive);
    public bool NeedsAttention => Sessions.Any(s => s.State == SessionState.Waiting);
}

/// <summary>A filtered hook message as produced by the bridge.</summary>
public sealed record HookMessage(
    string SessionId,
    string EventName,
    DateTimeOffset At,
    string? Cwd = null,
    string? NotificationType = null,
    string? ToolName = null,
    string? Source = null,
    string? Reason = null,
    string? Error = null,
    string? AgentId = null,
    string? AgentType = null,
    bool? IsInterrupt = null,
    string? Model = null,
    IReadOnlyList<string?>? BackgroundTaskStatuses = null,
    int? Pid = null,
    long? PidStart = null)
{
    public static HookMessage? FromJson(JsonObject data, DateTimeOffset at, int? pid, long? pidStart)
    {
        var sid = Str(data, "session_id");
        var ev = Str(data, "hook_event_name");
        if (string.IsNullOrEmpty(sid) || string.IsNullOrEmpty(ev)) return null;
        string? model = data["model"] switch
        {
            JsonValue v when v.TryGetValue<string>(out var s) => s,
            JsonObject o => Str(o, "display_name") ?? Str(o, "id"),
            _ => null,
        };
        List<string?>? bts = null;
        if (data["background_tasks"] is JsonArray arr)
            bts = arr.Select(x => x is JsonObject o ? Str(o, "status") : null).ToList();
        bool? isInterrupt = data["is_interrupt"] is JsonValue iv && iv.TryGetValue<bool>(out var b) ? b : null;
        return new HookMessage(sid, ev, at, Str(data, "cwd"), Str(data, "notification_type"), Str(data, "tool_name"),
            Str(data, "source"), Str(data, "reason"), Str(data, "error"), Str(data, "agent_id"), Str(data, "agent_type"),
            isInterrupt, model, bts, pid, pidStart);
    }

    internal static string? Str(JsonObject o, string key) =>
        o[key] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
}

/// <summary>Session statistics from the statusLine payload.</summary>
public sealed record StatusLineMessage(
    string SessionId, DateTimeOffset At, string? Model, string? ProjectDir, string? Cwd,
    double? ContextPercent, double? CostUsd, JsonObject? RateLimits, int? Pid, long? PidStart)
{
    public static StatusLineMessage? FromJson(JsonObject data, DateTimeOffset at, int? pid, long? pidStart)
    {
        var sid = HookMessage.Str(data, "session_id");
        if (string.IsNullOrEmpty(sid)) return null;
        var ws = data["workspace"] as JsonObject;
        var model = data["model"] is JsonObject mo ? HookMessage.Str(mo, "display_name") ?? HookMessage.Str(mo, "id") : null;
        double? Num(JsonObject? o, string k) => Common.JsonNum.TryGet(o?[k], out var d) ? d : null;
        return new StatusLineMessage(sid, at, model,
            ws is null ? null : HookMessage.Str(ws, "project_dir"),
            (ws is null ? null : HookMessage.Str(ws, "current_dir")) ?? HookMessage.Str(data, "cwd"),
            Num(data["context_window"] as JsonObject, "used_percentage"),
            Num(data["cost"] as JsonObject, "total_cost_usd"),
            data["rate_limits"] as JsonObject, pid, pidStart);
    }
}

/// <summary>One entry of <c>claude agents --json --all</c>. Unknown fields are tolerated.</summary>
public sealed record AgentEntry(
    string SessionId, int? Pid, string? Cwd, string? Kind, DateTimeOffset? StartedAt, string? Name,
    string? Status, string? State, string? WaitingFor)
{
    public static IReadOnlyList<AgentEntry> ParseList(string json)
    {
        var list = new List<AgentEntry>();
        var root = JsonNode.Parse(json, documentOptions: Common.JsonDefaults.DocumentOptions);
        if (root is not JsonArray arr) throw new FormatException("agents --json did not return an array");
        foreach (var n in arr)
        {
            if (n is not JsonObject o) continue;
            var sid = HookMessage.Str(o, "sessionId") ?? HookMessage.Str(o, "session_id") ?? HookMessage.Str(o, "id");
            if (string.IsNullOrEmpty(sid)) continue;
            int? pid = Common.JsonNum.TryGet(o["pid"], out var pd) ? (int)pd : null;
            DateTimeOffset? started = Common.JsonNum.TryGet(o["startedAt"], out var ms)
                ? DateTimeOffset.FromUnixTimeMilliseconds((long)ms) : null;
            string? waitingFor = o["waitingFor"] switch
            {
                JsonValue v when v.TryGetValue<string>(out var s) => s,
                JsonObject wo => HookMessage.Str(wo, "type") ?? HookMessage.Str(wo, "kind") ?? HookMessage.Str(wo, "tool"),
                _ => null,
            };
            string? state = o["state"] is JsonValue stv && stv.TryGetValue<string>(out var st) ? st : null;
            list.Add(new AgentEntry(sid, pid, HookMessage.Str(o, "cwd"), HookMessage.Str(o, "kind"), started,
                HookMessage.Str(o, "name"), HookMessage.Str(o, "status"), state, waitingFor));
        }
        return list;
    }
}

/// <summary>
/// The single source of every session count shown anywhere (summary chips, filters, project rows, popup, taskbar strip),
/// so they can never contradict one another. Each live session is counted in exactly one primary state. Background work
/// is counted separately as tasks/agents, not as sessions: a session can have finished its turn ("Responded") while a
/// background task it started is still running.
/// </summary>
public sealed record SessionCounts(
    int Live, int Running, int Waiting, int Responded, int Idle, int Interrupted, int Unknown,
    int BackgroundTasks, int Subagents, int BackgroundAgents, int SessionsWithBackground, DateTimeOffset? BackgroundReportedAt)
{
    /// <summary>Background tasks (reported at turn end), live subagents, and sessions started as background agents.</summary>
    public int Background => BackgroundTasks + Subagents + BackgroundAgents;

    /// <summary>A response older than the configured threshold is shown (and counted) as idle.</summary>
    public static bool ShownIdle(SessionInfo s, DateTimeOffset now, int respondedAsIdleMinutes) =>
        s.State is SessionState.Responded or SessionState.Completed && now - s.StateSince > TimeSpan.FromMinutes(respondedAsIdleMinutes);

    /// <summary>Background work attributed to a live session: tasks and subagents it reported, plus itself if it is a background agent.</summary>
    public static int BackgroundOf(SessionInfo s) => !s.IsLive ? 0 : s.BackgroundWork + (s.IsBackgroundSession ? 1 : 0);

    public static SessionCounts From(IEnumerable<SessionInfo> sessions, DateTimeOffset now, int respondedAsIdleMinutes)
    {
        var live = sessions.Where(s => s.IsLive).ToList();
        var withBg = live.Where(s => s.BackgroundWork > 0).ToList();
        return new SessionCounts(
            live.Count,
            live.Count(s => s.State == SessionState.Running),
            live.Count(s => s.State == SessionState.Waiting),
            live.Count(s => s.State is SessionState.Responded or SessionState.Completed && !ShownIdle(s, now, respondedAsIdleMinutes)),
            live.Count(s => s.State == SessionState.Idle || ShownIdle(s, now, respondedAsIdleMinutes)),
            live.Count(s => s.State == SessionState.Interrupted),
            live.Count(s => s.State == SessionState.Unknown),
            live.Sum(s => s.BackgroundRunning),
            live.Sum(s => s.ActiveSubagents.Count),
            live.Count(s => s.IsBackgroundSession),
            withBg.Count,
            live.Where(s => s.BackgroundRunning > 0).Select(s => s.BackgroundUpdatedAt).Where(t => t is not null).Min());
    }
}
