using StatusDock.Core.Sessions;

namespace StatusDock.Core.Tests;

public class SessionTrackerTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 1, 10, 0, 0, TimeSpan.FromHours(5.5));
    private readonly FakeClock _clock = new(T0);
    private readonly SessionTracker _t;
    private readonly List<SessionTransition> _transitions = [];

    public SessionTrackerTests()
    {
        _t = new SessionTracker(new FakeResolver(), _clock);
        _t.Transition += _transitions.Add;
    }

    private void Hook(string sid, string ev, string cwd = @"C:\work\alpha", string? notif = null, string? tool = null,
        string? error = null, bool? interrupt = null, IReadOnlyList<string?>? bg = null, int? pid = null)
        => _t.ApplyHook(new HookMessage(sid, ev, _clock.Now, cwd, notif, tool, null, null, error, null, null, interrupt, null, bg, pid));

    private SessionInfo S(string sid) => _t.Sessions.Single(s => s.SessionId == sid);

    [Fact]
    public void Full_turn_with_permission_prompt_goes_running_waiting_running_responded()
    {
        Hook("a", "SessionStart");
        Assert.Equal(SessionState.Idle, S("a").State);
        Hook("a", "UserPromptSubmit");
        Assert.Equal(SessionState.Running, S("a").State);
        Hook("a", "PermissionRequest", tool: "Bash");
        Assert.Equal(SessionState.Waiting, S("a").State);
        Assert.Equal("Permission: Bash", S("a").Detail);
        Hook("a", "PostToolUse", tool: "Bash");
        Assert.Equal(SessionState.Running, S("a").State);
        Hook("a", "Stop");
        Assert.Equal(SessionState.Responded, S("a").State);
        Assert.Equal(StateBasis.Event, S("a").Basis);
    }

    [Fact]
    public void Notification_permission_prompt_and_elicitation_mean_waiting_but_idle_prompt_does_not()
    {
        Hook("a", "UserPromptSubmit");
        Hook("a", "Notification", notif: "permission_prompt");
        Assert.Equal(SessionState.Waiting, S("a").State);
        Hook("a", "PostToolUse");
        Hook("a", "Stop");
        Hook("a", "Notification", notif: "idle_prompt");
        Assert.Equal(SessionState.Responded, S("a").State);
        Hook("a", "Notification", notif: "elicitation_dialog");
        Assert.Equal(SessionState.Waiting, S("a").State);
    }

    [Fact]
    public void Responded_is_not_completed_unless_the_turn_task_list_is_explicitly_done()
    {
        Hook("a", "UserPromptSubmit");
        Hook("a", "TaskCreated");
        Hook("a", "TaskCreated");
        Hook("a", "TaskCompleted");
        Hook("a", "Stop");
        Assert.Equal(SessionState.Responded, S("a").State); // 1 of 2 done

        Hook("a", "UserPromptSubmit");
        Hook("a", "TaskCreated");
        Hook("a", "TaskCompleted");
        Hook("a", "Stop");
        Assert.Equal(SessionState.Completed, S("a").State);

        Hook("a", "UserPromptSubmit");
        Hook("a", "Stop"); // no tasks at all: a finished response is NOT a completed task
        Assert.Equal(SessionState.Responded, S("a").State);
    }

    [Fact]
    public void Running_background_tasks_prevent_completed_and_are_reported()
    {
        Hook("a", "UserPromptSubmit");
        Hook("a", "TaskCreated");
        Hook("a", "TaskCompleted");
        Hook("a", "Stop", bg: ["running"]);
        Assert.Equal(SessionState.Responded, S("a").State);
        Assert.Equal(1, S("a").BackgroundRunning);
        Assert.Contains("background", S("a").Detail);
    }

    [Fact]
    public void StopFailure_is_an_event_based_interrupt()
    {
        Hook("a", "UserPromptSubmit");
        Hook("a", "StopFailure", error: "rate_limit");
        Assert.Equal(SessionState.Interrupted, S("a").State);
        Assert.Equal(StateBasis.Event, S("a").Basis);
        Assert.Equal("rate_limit", S("a").Detail);
    }

    [Fact]
    public void Tool_interrupt_flag_marks_interrupted()
    {
        Hook("a", "UserPromptSubmit");
        Hook("a", "PostToolUseFailure", interrupt: true);
        Assert.Equal(SessionState.Interrupted, S("a").State);
    }

    [Fact]
    public void Multiple_sessions_in_one_project_keep_independent_states()
    {
        Hook("a", "UserPromptSubmit", cwd: @"C:\work\alpha");
        Hook("b", "UserPromptSubmit", cwd: @"C:\work\alpha");
        Hook("b", "PermissionRequest", cwd: @"C:\work\alpha");
        Hook("c", "Stop", cwd: @"C:\work\beta");

        var projects = _t.Projects;
        var alpha = projects.Single(p => p.Name == "alpha");
        Assert.Equal(2, alpha.Sessions.Count);
        Assert.Equal(1, alpha.Count(SessionState.Running));
        Assert.Equal(1, alpha.Count(SessionState.Waiting));
        Assert.True(alpha.NeedsAttention);
        Assert.Equal(2, projects.Count);
    }

    [Fact]
    public void Cli_busy_to_idle_without_stop_infers_interrupt_only_after_confirmation_delay()
    {
        Hook("a", "UserPromptSubmit");
        var idle = new[] { new AgentEntry("a", 100, @"C:\work\alpha", "interactive", null, null, "idle", null, null) };

        _t.ApplyAgentsSnapshot(idle, _ => true);
        Assert.Equal(SessionState.Running, S("a").State); // first observation only starts the timer

        _clock.Advance(TimeSpan.FromSeconds(2));
        _t.ApplyAgentsSnapshot(idle, _ => true);
        Assert.Equal(SessionState.Running, S("a").State); // still inside the grace window

        _clock.Advance(TimeSpan.FromSeconds(3));
        _t.ApplyAgentsSnapshot(idle, _ => true);
        Assert.Equal(SessionState.Interrupted, S("a").State);
        Assert.Equal(StateBasis.Inferred, S("a").Basis);
    }

    [Fact]
    public void Late_stop_event_after_inferred_interrupt_wins()
    {
        Hook("a", "UserPromptSubmit");
        var idle = new[] { new AgentEntry("a", 100, @"C:\work\alpha", "interactive", null, null, "idle", null, null) };
        _t.ApplyAgentsSnapshot(idle, _ => true);
        _clock.Advance(TimeSpan.FromSeconds(5));
        _t.ApplyAgentsSnapshot(idle, _ => true);
        Assert.Equal(SessionState.Interrupted, S("a").State);
        Hook("a", "Stop");
        Assert.Equal(SessionState.Responded, S("a").State);
        Assert.Equal(StateBasis.Event, S("a").Basis);
    }

    [Fact]
    public void Stop_arriving_within_grace_window_prevents_false_interrupt()
    {
        Hook("a", "UserPromptSubmit");
        var idle = new[] { new AgentEntry("a", 100, @"C:\work\alpha", "interactive", null, null, "idle", null, null) };
        _t.ApplyAgentsSnapshot(idle, _ => true);
        _clock.Advance(TimeSpan.FromMilliseconds(500));
        Hook("a", "Stop");
        _clock.Advance(TimeSpan.FromSeconds(10));
        _t.ApplyAgentsSnapshot(idle, _ => true);
        Assert.Equal(SessionState.Responded, S("a").State);
    }

    [Fact]
    public void Missed_events_are_recovered_from_the_cli()
    {
        // No hooks ever arrived (e.g. StatusDock started mid-turn).
        _t.ApplyAgentsSnapshot([
            new AgentEntry("x", 1, @"C:\work\gamma", "interactive", T0, "gamma-1", "busy", null, null),
            new AgentEntry("y", 2, @"C:\work\gamma", "interactive", T0, "gamma-2", "waiting", null, "permission"),
            new AgentEntry("z", 3, @"C:\work\delta", "interactive", T0, "delta-1", "idle", null, null),
        ], _ => true);
        Assert.Equal(SessionState.Running, S("x").State);
        Assert.Equal(SessionState.Waiting, S("y").State);
        Assert.Equal("Waiting for permission", S("y").Detail);
        Assert.Equal(SessionState.Idle, S("z").State);
        Assert.All(_t.Sessions, s => Assert.Equal(StateBasis.Reconciled, s.Basis));
    }

    [Fact]
    public void Cli_only_session_never_gets_an_inferred_interrupt()
    {
        // No hooks installed: busy → idle could be a normal finish or an interrupt; neither is claimed.
        _t.ApplyAgentsSnapshot([new AgentEntry("q", 1, @"C:\work\q", null, null, null, "busy", null, null)], _ => true);
        Assert.Equal(SessionState.Running, S("q").State);
        var idle = new[] { new AgentEntry("q", 1, @"C:\work\q", null, null, null, "idle", null, null) };
        _t.ApplyAgentsSnapshot(idle, _ => true);
        _clock.Advance(TimeSpan.FromSeconds(10));
        _t.ApplyAgentsSnapshot(idle, _ => true);
        Assert.Equal(SessionState.Idle, S("q").State);
        Assert.DoesNotContain(_transitions, x => x.To == SessionState.Interrupted);
    }

    [Fact]
    public void Missing_session_with_dead_process_becomes_disconnected_immediately()
    {
        Hook("a", "UserPromptSubmit", pid: 4242);
        _t.ApplyAgentsSnapshot([], s => s.Pid == 4242 ? false : null);
        Assert.Equal(SessionState.Disconnected, S("a").State);
        Assert.Equal(StateBasis.Reconciled, S("a").Basis);
    }

    [Fact]
    public void Missing_session_with_unknown_pid_needs_two_consecutive_absences()
    {
        Hook("a", "UserPromptSubmit");
        _t.ApplyAgentsSnapshot([], _ => null);
        Assert.Equal(SessionState.Running, S("a").State);
        _t.ApplyAgentsSnapshot([], _ => null);
        Assert.Equal(SessionState.Disconnected, S("a").State);
    }

    [Fact]
    public void Missing_session_with_live_process_is_kept()
    {
        Hook("a", "UserPromptSubmit", pid: 7);
        _t.ApplyAgentsSnapshot([], _ => true);
        _t.ApplyAgentsSnapshot([], _ => true);
        Assert.Equal(SessionState.Running, S("a").State);
    }

    [Fact]
    public void Liveness_sweep_detects_killed_process()
    {
        Hook("a", "UserPromptSubmit", pid: 7);
        _t.CheckLiveness(_ => false);
        Assert.Equal(SessionState.Disconnected, S("a").State);
    }

    [Fact]
    public void Long_running_turn_stays_running_while_cli_reports_busy()
    {
        Hook("a", "UserPromptSubmit");
        var busy = new[] { new AgentEntry("a", 1, @"C:\work\alpha", null, null, null, "busy", null, null) };
        for (var i = 0; i < 100; i++)
        {
            _clock.Advance(TimeSpan.FromMinutes(1));
            _t.ApplyAgentsSnapshot(busy, _ => true);
        }
        Assert.Equal(SessionState.Running, S("a").State);
    }

    [Fact]
    public void Events_after_session_end_are_ignored()
    {
        Hook("a", "SessionStart");
        Hook("a", "SessionEnd");
        Hook("a", "UserPromptSubmit");
        Assert.Equal(SessionState.Ended, S("a").State);
    }

    [Fact]
    public void Restore_marks_live_sessions_unknown_until_confirmed()
    {
        Hook("a", "UserPromptSubmit");
        Hook("b", "SessionEnd");
        var json = _t.Serialize();

        var t2 = new SessionTracker(new FakeResolver(), _clock);
        t2.Restore(json);
        var a = t2.Sessions.Single(s => s.SessionId == "a");
        Assert.Equal(SessionState.Unknown, a.State);
        Assert.Equal(StateBasis.Restored, a.Basis);
        Assert.Equal(SessionState.Ended, t2.Sessions.Single(s => s.SessionId == "b").State);

        t2.ApplyAgentsSnapshot([new AgentEntry("a", 1, @"C:\work\alpha", null, null, null, "busy", null, null)], _ => true);
        Assert.Equal(SessionState.Running, t2.Sessions.Single(s => s.SessionId == "a").State);
    }

    [Fact]
    public void Old_ended_sessions_are_pruned_after_retention()
    {
        _t.HistoryRetention = TimeSpan.FromHours(1);
        Hook("a", "SessionEnd");
        _clock.Advance(TimeSpan.FromHours(2));
        _t.CheckLiveness(_ => true);
        Assert.Empty(_t.Sessions);
    }

    [Fact]
    public void Transitions_are_raised_once_per_state_change()
    {
        Hook("a", "UserPromptSubmit");
        Hook("a", "PostToolUse");
        Hook("a", "PostToolUse");
        Hook("a", "Stop");
        Assert.Equal([SessionState.Running, SessionState.Responded], _transitions.Select(t => t.To));
    }

    [Fact]
    public void Subagents_are_tracked_and_completion_logged()
    {
        Hook("a", "UserPromptSubmit");
        _t.ApplyHook(new HookMessage("a", "SubagentStart", _clock.Now, AgentId: "sub1"));
        Assert.Single(S("a").ActiveSubagents);
        _t.ApplyHook(new HookMessage("a", "SubagentStop", _clock.Now, AgentId: "sub1", AgentType: "Explore"));
        Assert.Empty(S("a").ActiveSubagents);
        Assert.Contains(_t.Activity, x => x.Kind == ActivityKind.BackgroundCompleted);
    }
}
