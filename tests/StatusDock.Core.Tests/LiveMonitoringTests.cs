using StatusDock.Core.Claude;
using StatusDock.Core.Sessions;

namespace StatusDock.Core.Tests;

/// <summary>Live-monitoring fixes: /usage report parsing, refresh policy, reconciliation and consistent counts.</summary>
public class LiveMonitoringTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 1, 20, 0, 0, TimeSpan.FromHours(5.5));

    // Same structure as Claude Code 2.1.333's stream-json output for `claude -p /usage` (values invented).
    private const string ReportLine =
        """{"type":"assistant","message":{"content":[]},"local_command_source":"<local-command-stdout>Trim c:\\private\\project\\AGENTS.md · 38k tokens</local-command-stdout>","usage_report":{"session":{"total_cost_usd":0},"rate_limits":{"limits":[{"kind":"session","group":"session","percent":40,"resets_at":"2026-12-01T17:30:00.444672+00:00","scope":null,"severity":"normal","is_active":true},{"kind":"weekly_all","group":"weekly","percent":39,"resets_at":"2026-12-07T08:00:00+00:00","scope":null,"severity":"normal","is_active":false},{"kind":"weekly_scoped","group":"weekly","percent":4,"resets_at":"2026-12-07T08:00:00+00:00","scope":{"model":{"display_name":"Fable"},"surface":null},"severity":"normal","is_active":false}],"extra_usage":{"is_enabled":false}}}}""";

    private static string Stream(params string[] lines) =>
        string.Join("\n", ["""{"type":"system","subtype":"init"}""", .. lines, """{"type":"result","subtype":"success","num_turns":0,"total_cost_usd":0}"""]);

    // ------------------------------------------------------------------ usage report

    [Fact]
    public void Usage_report_maps_windows_onto_status_line_keys()
    {
        var r = UsageReport.Parse(Stream(ReportLine), T0);
        Assert.True(r.Found);
        Assert.Null(r.Problem);
        var five = r.Windows.Single(w => w.Key == "five_hour");
        Assert.Equal(40, five.UsedPercentage);
        Assert.Equal(new DateTimeOffset(2026, 12, 1, 17, 30, 0, TimeSpan.Zero), five.ResetsAt!.Value.AddTicks(-(five.ResetsAt.Value.Ticks % TimeSpan.TicksPerSecond)));
        Assert.Equal(39, r.Windows.Single(w => w.Key == "seven_day").UsedPercentage);
        var scoped = r.Windows.Single(w => w.Key == "seven_day_fable");
        Assert.Equal("Weekly (Fable)", scoped.Label);
        Assert.All(r.Windows, w => Assert.Equal(UsageSource.UsageReport, w.Source));
    }

    [Fact]
    public void Usage_report_never_keeps_the_human_readable_output()
    {
        var r = UsageReport.Parse(Stream(ReportLine), T0);
        var everything = string.Join("|", r.Windows.Select(w => $"{w.Key} {w.Label} {w.UsedPercentage}")) + r.Problem;
        Assert.DoesNotContain("private", everything);
        Assert.DoesNotContain("AGENTS", everything);
    }

    [Fact]
    public void Usage_report_without_plan_limits_is_reported_not_invented()
    {
        var r = UsageReport.Parse(Stream("""{"type":"assistant","usage_report":{"session":{},"rate_limits":null}}"""), T0);
        Assert.True(r.Found);
        Assert.Empty(r.Windows);
        Assert.NotNull(r.Problem);
    }

    [Fact]
    public void Missing_usage_report_means_unsupported_version()
    {
        var r = UsageReport.Parse(Stream("""{"type":"assistant","message":{"content":[{"type":"text","text":"usage_report"}]}}"""), T0);
        Assert.False(r.Found);
        Assert.Empty(r.Windows);
    }

    [Fact]
    public void Report_values_update_tracker_and_newer_observation_wins()
    {
        var u = new UsageTracker(new FakeClock(T0));
        u.ApplyStatusLine(System.Text.Json.Nodes.JsonNode.Parse("""{"five_hour":{"used_percentage":12,"resets_at":1796146200},"seven_day":{"used_percentage":34,"resets_at":1796630400}}""")!.AsObject(), T0.AddHours(-1));
        Assert.Equal(UsageSource.StatusLine, u.LastSource);
        u.ApplyWindows(UsageReport.Parse(Stream(ReportLine), T0).Windows, T0, UsageSource.UsageReport);
        Assert.Equal(40, u.View("five_hour").UsedPercentage);
        Assert.Equal(39, u.View("seven_day").UsedPercentage);
        Assert.Equal(UsageSource.UsageReport, u.LastSource);
        Assert.Equal("Weekly (Fable)", u.View("seven_day_fable").Label);
        // An older status line observation arriving late must not overwrite the newer report.
        u.ApplyStatusLine(System.Text.Json.Nodes.JsonNode.Parse("""{"five_hour":{"used_percentage":12,"resets_at":1796146200}}""")!.AsObject(), T0.AddMinutes(-30));
        Assert.Equal(40, u.View("five_hour").UsedPercentage);
        // Survives persistence with its source.
        var restored = new UsageTracker(new FakeClock(T0));
        restored.Restore(u.Serialize());
        Assert.Equal(UsageSource.UsageReport, restored.View("five_hour").Source);
        Assert.Equal(UsageSource.UsageReport, restored.LastSource);
    }

    [Fact]
    public void Cached_report_repeat_is_not_presented_as_fresh()
    {
        var u = new UsageTracker(new FakeClock(T0));
        Assert.True(u.ApplyWindows(UsageReport.Parse(Stream(ReportLine), T0).Windows, T0, UsageSource.UsageReport));
        // Ten minutes later Claude Code serves the same cached copy (e.g. offline): identical values and reset timestamps.
        var later = T0.AddMinutes(10);
        Assert.False(u.ApplyWindows(UsageReport.Parse(Stream(ReportLine), later).Windows, later, UsageSource.UsageReport));
        Assert.Equal(T0, u.LastRateLimitsAt);
        Assert.Equal(T0, u.View("five_hour").ObservedAt);
        // A real re-fetch carries a new reset timestamp (sub-second offset) or a new percentage, and is fresh.
        var refetched = ReportLine.Replace("17:30:00.444672", "17:29:59.638828").Replace("\"percent\":40", "\"percent\":41");
        Assert.True(u.ApplyWindows(UsageReport.Parse(Stream(refetched), later).Windows, later, UsageSource.UsageReport));
        Assert.Equal(later, u.View("five_hour").ObservedAt);
        Assert.Equal(41, u.View("five_hour").UsedPercentage);
        Assert.Equal(later, u.LastRateLimitsAt);
    }

    // ------------------------------------------------------------------ refresh policy

    private static readonly UsageRefreshPolicy P = new();

    private static UsageRefreshPolicy.Inputs In(TimeSpan? dataAge = null, TimeSpan? sinceAttempt = null, int failures = 0,
        TimeSpan? sinceActivity = null, TimeSpan? sinceTurnEnd = null, bool ui = false, TimeSpan? resetIn = null) =>
        new(T0, sinceAttempt is { } a ? T0 - a : null, failures, dataAge is { } d ? T0 - d : null,
            sinceActivity is { } s ? T0 - s : null, sinceTurnEnd is { } t ? T0 - t : null, ui, resetIn is { } r ? T0 + r : null);

    [Fact]
    public void Policy_refreshes_when_there_is_no_data() => Assert.True(P.ShouldRefresh(In(), out _));

    [Fact]
    public void Policy_never_runs_more_often_than_the_minimum_gap()
    {
        Assert.False(P.ShouldRefresh(In(dataAge: TimeSpan.FromHours(5), sinceAttempt: TimeSpan.FromSeconds(30), ui: true), out _));
        Assert.True(P.ShouldRefresh(In(dataAge: TimeSpan.FromHours(5), sinceAttempt: TimeSpan.FromMinutes(3), ui: true), out _));
    }

    [Fact]
    public void Policy_backs_off_after_failures_up_to_an_hour()
    {
        Assert.False(P.ShouldRefresh(In(sinceAttempt: TimeSpan.FromMinutes(5), failures: 2), out _));  // gap 8 min
        Assert.True(P.ShouldRefresh(In(sinceAttempt: TimeSpan.FromMinutes(9), failures: 2), out _));
        Assert.False(P.ShouldRefresh(In(sinceAttempt: TimeSpan.FromMinutes(59), failures: 20), out _)); // capped at 60 min
        Assert.True(P.ShouldRefresh(In(sinceAttempt: TimeSpan.FromMinutes(61), failures: 20), out _));
    }

    [Fact]
    public void Policy_refreshes_when_viewed_after_a_turn_and_on_schedule()
    {
        var fresh = TimeSpan.FromMinutes(1);
        Assert.False(P.ShouldRefresh(In(dataAge: fresh, ui: true), out _));
        Assert.True(P.ShouldRefresh(In(dataAge: TimeSpan.FromMinutes(3), ui: true), out var r1));
        Assert.Contains("open", r1);
        Assert.True(P.ShouldRefresh(In(dataAge: TimeSpan.FromMinutes(4), sinceTurnEnd: TimeSpan.FromMinutes(1)), out var r2));
        Assert.Contains("turn", r2);
        Assert.False(P.ShouldRefresh(In(dataAge: TimeSpan.FromMinutes(4), sinceTurnEnd: TimeSpan.FromMinutes(5)), out _)); // turn ended before the data
        Assert.False(P.ShouldRefresh(In(dataAge: TimeSpan.FromMinutes(8), sinceActivity: TimeSpan.FromMinutes(1)), out _));
        Assert.True(P.ShouldRefresh(In(dataAge: TimeSpan.FromMinutes(11), sinceActivity: TimeSpan.FromMinutes(1)), out _));
        Assert.False(P.ShouldRefresh(In(dataAge: TimeSpan.FromMinutes(20), sinceActivity: TimeSpan.FromHours(2)), out _));
        Assert.True(P.ShouldRefresh(In(dataAge: TimeSpan.FromMinutes(26), sinceActivity: TimeSpan.FromHours(2)), out _));
    }

    [Fact]
    public void Policy_refreshes_once_a_window_resets()
    {
        Assert.True(P.ShouldRefresh(In(dataAge: TimeSpan.FromMinutes(5), resetIn: TimeSpan.FromSeconds(-10)), out var r));
        Assert.Contains("reset", r);
        Assert.False(P.ShouldRefresh(In(dataAge: TimeSpan.FromMinutes(5), resetIn: TimeSpan.FromHours(1)), out _));
    }

    // ------------------------------------------------------------------ reconciliation

    private static (SessionTracker t, FakeClock c) Tracker()
    {
        var c = new FakeClock(T0);
        return (new SessionTracker(new FakeResolver(), c), c);
    }

    private static void Hook(SessionTracker t, FakeClock c, string sid, string ev, IReadOnlyList<string?>? bg = null) =>
        t.ApplyHook(new HookMessage(sid, ev, c.Now, @"C:\work\p", null, null, null, null, null, null, null, null, null, bg));

    private static void Cli(SessionTracker t, string sid, string status, string? waitingFor = null) =>
        t.ApplyAgentsSnapshot([new AgentEntry(sid, 1, @"C:\work\p", "interactive", T0, null, status, null, waitingFor)], _ => true);

    [Fact]
    public void Answered_permission_prompt_returns_to_running_without_a_tool_event()
    {
        var (t, c) = Tracker();
        Hook(t, c, "a", "UserPromptSubmit");
        Hook(t, c, "a", "PermissionRequest");
        c.Advance(TimeSpan.FromSeconds(1));
        Cli(t, "a", "busy"); // hooks are asynchronous: within the grace period the event wins
        Assert.Equal(SessionState.Waiting, t.Sessions.Single().State);
        c.Advance(TimeSpan.FromSeconds(5));
        Cli(t, "a", "busy"); // Claude Code's own list says the prompt was answered
        Assert.Equal(SessionState.Running, t.Sessions.Single().State);
    }

    [Fact]
    public void Missed_permission_hook_is_caught_by_reconciliation()
    {
        var (t, c) = Tracker();
        Hook(t, c, "a", "Stop");
        Cli(t, "a", "waiting", "permission prompt");
        var s = t.Sessions.Single();
        Assert.Equal(SessionState.Waiting, s.State);
        Assert.Equal("Waiting for permission prompt", s.Detail);
    }

    [Fact]
    public void Tracker_records_activity_and_turn_end_for_usage_refresh()
    {
        var (t, c) = Tracker();
        Assert.Null(t.LastClaudeActivityAt);
        Hook(t, c, "a", "UserPromptSubmit");
        Assert.Equal(T0, t.LastClaudeActivityAt);
        Assert.Null(t.LastTurnEndedAt);
        c.Advance(TimeSpan.FromMinutes(1));
        Hook(t, c, "a", "Stop");
        Assert.Equal(T0.AddMinutes(1), t.LastTurnEndedAt);
        c.Advance(TimeSpan.FromMinutes(1));
        Cli(t, "b", "busy");
        Assert.Equal(T0.AddMinutes(2), t.LastClaudeActivityAt);
    }

    // ------------------------------------------------------------------ consistent counts

    [Fact]
    public void Background_task_is_counted_as_a_task_not_a_running_session()
    {
        var (t, c) = Tracker();
        Hook(t, c, "a", "UserPromptSubmit");
        Hook(t, c, "a", "Stop", bg: ["running"]); // turn finished, its background shell still running
        var n = SessionCounts.From(t.Sessions, c.Now, 10);
        Assert.Equal(0, n.Running);
        Assert.Equal(1, n.Responded);
        Assert.Equal(1, n.BackgroundTasks);
        Assert.Equal(1, n.Background);
        Assert.Equal(1, n.SessionsWithBackground);
        Assert.Equal(c.Now, n.BackgroundReportedAt);
        // Project rows use the same rule, so the per-project numbers add up to the summary.
        Assert.Equal(n.Background, t.Sessions.Sum(SessionCounts.BackgroundOf));
        // The next turn end reports the task as finished.
        Hook(t, c, "a", "Stop", bg: []);
        Assert.Equal(0, SessionCounts.From(t.Sessions, c.Now, 10).Background);
    }

    [Fact]
    public void Every_live_session_is_counted_in_exactly_one_state()
    {
        var (t, c) = Tracker();
        Hook(t, c, "run", "UserPromptSubmit");
        Hook(t, c, "wait", "PermissionRequest");
        Hook(t, c, "resp", "Stop");
        Hook(t, c, "old", "Stop");
        Hook(t, c, "idle", "SessionStart");
        Hook(t, c, "gone", "SessionEnd");
        c.Advance(TimeSpan.FromMinutes(5));
        Hook(t, c, "resp", "UserPromptSubmit");
        Hook(t, c, "resp", "Stop"); // recent response
        var n = SessionCounts.From(t.Sessions, c.Now, respondedAsIdleMinutes: 3);
        Assert.Equal(5, n.Live);
        Assert.Equal((1, 1, 1, 2), (n.Running, n.Waiting, n.Responded, n.Idle)); // "old" response shown as idle
        Assert.Equal(n.Live, n.Running + n.Waiting + n.Responded + n.Idle + n.Interrupted + n.Unknown);
    }

    [Fact]
    public void Live_subagents_are_counted_separately_from_reported_tasks()
    {
        var (t, c) = Tracker();
        Hook(t, c, "a", "Stop", bg: ["running"]);
        t.ApplyHook(new HookMessage("a", "SubagentStart", c.Now, @"C:\work\p", AgentId: "x1"));
        t.ApplyHook(new HookMessage("a", "SubagentStart", c.Now, @"C:\work\p", AgentId: "x2"));
        var n = SessionCounts.From(t.Sessions, c.Now, 10);
        Assert.Equal((1, 2, 3), (n.BackgroundTasks, n.Subagents, n.Background));
        t.ApplyHook(new HookMessage("a", "SubagentStop", c.Now, @"C:\work\p", AgentId: "x1"));
        Assert.Equal(1, SessionCounts.From(t.Sessions, c.Now, 10).Subagents);
        Assert.Equal(2, t.Sessions.Sum(SessionCounts.BackgroundOf));
    }

    [Fact]
    public void Restart_keeps_the_real_start_of_a_confirmed_state()
    {
        var (t, c) = Tracker();
        Hook(t, c, "a", "UserPromptSubmit");               // working since T0
        var json = t.Serialize();
        c.Advance(TimeSpan.FromMinutes(12));                // StatusDock restarts 12 min later
        var (t2, _) = (new SessionTracker(new FakeResolver(), c), c);
        t2.Restore(json);
        Assert.Equal(SessionState.Unknown, t2.Sessions.Single().State);
        Cli(t2, "a", "busy");
        Assert.Equal(SessionState.Running, t2.Sessions.Single().State);
        Assert.Equal(T0, t2.Sessions.Single().StateSince); // "working 12m", not "since StatusDock started"
        // A different confirmed state starts now.
        var (t3, _) = (new SessionTracker(new FakeResolver(), c), c);
        t3.Restore(json);
        Cli(t3, "a", "waiting", "permission prompt");
        Assert.Equal(c.Now, t3.Sessions.Single().StateSince);
    }

    [Fact]
    public void Ended_sessions_contribute_no_background_work()
    {
        var (t, c) = Tracker();
        Hook(t, c, "a", "Stop", bg: ["running", "running"]);
        Hook(t, c, "a", "SessionEnd");
        Assert.Equal(0, SessionCounts.From(t.Sessions, c.Now, 10).Background);
        Assert.Equal(0, t.Sessions.Sum(SessionCounts.BackgroundOf));
    }
}
