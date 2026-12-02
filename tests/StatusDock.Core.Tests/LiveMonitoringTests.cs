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
    public void Missing_usage_report_is_classified_not_treated_as_permanent()
    {
        var r = UsageReport.Parse(Stream("""{"type":"assistant","message":{"content":[{"type":"text","text":"usage_report"}]}}"""), T0);
        Assert.False(r.Found);
        Assert.Empty(r.Windows);
        Assert.Equal(UsageReportOutcome.NoReport, r.Outcome);
    }

    [Fact]
    public void Sign_in_problem_is_recognised_without_keeping_the_text()
    {
        var r = UsageReport.Parse("""
            {"type":"system","subtype":"init"}
            {"type":"result","subtype":"success","is_error":true,"result":"Not logged in · Please run /login","credential_expires_at":"2026-12-01T10:00:00Z"}
            """, T0);
        Assert.Equal(UsageReportOutcome.SignInRequired, r.Outcome);
        Assert.DoesNotContain("Please run", r.Problem);
        Assert.Equal(new DateTimeOffset(2026, 12, 1, 10, 0, 0, TimeSpan.Zero), r.CredentialExpiresAt);
    }

    [Fact]
    public void Report_values_carry_a_fetch_fingerprint_and_credential_expiry()
    {
        var withExpiry = Stream(ReportLine).Replace("\"total_cost_usd\":0}", "\"total_cost_usd\":0,\"credential_expires_at\":\"2026-12-31T03:31:47.730Z\"}");
        var r = UsageReport.Parse(withExpiry, T0);
        Assert.Equal(UsageReportOutcome.Values, r.Outcome);
        Assert.Contains("17:30:00.444672", r.Fingerprint);
        Assert.NotNull(r.CredentialExpiresAt);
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

    private static UsageReportResult Report(string line, DateTimeOffset at) => UsageReport.Parse(Stream(line), at);

    [Fact]
    public void An_older_saved_copy_never_replaces_newer_values()
    {
        var u = new UsageTracker(new FakeClock(T0));
        var a = Report(ReportLine, T0);                                                               // fetch A: 40 %
        var bLine = ReportLine.Replace("17:30:00.444672", "17:30:00.111111").Replace("\"percent\":40", "\"percent\":45");
        var b = Report(bLine, T0.AddMinutes(3));                                                      // fetch B: 45 %
        Assert.True(u.ApplyReport(a.Windows, a.Fingerprint, T0));
        Assert.True(u.ApplyReport(b.Windows, b.Fingerprint, T0.AddMinutes(3)));
        // Later, Claude Code (offline) hands back the older copy A: ignored, values and time stay from B.
        var aAgain = Report(ReportLine, T0.AddMinutes(6));
        Assert.False(u.ApplyReport(aAgain.Windows, aAgain.Fingerprint, T0.AddMinutes(6)));
        Assert.Equal(45, u.View("five_hour").UsedPercentage);
        Assert.Equal(T0.AddMinutes(3), u.View("five_hour").ObservedAt);
    }

    [Fact]
    public void Saved_copy_is_still_recognised_after_a_restart()
    {
        var u = new UsageTracker(new FakeClock(T0));
        var a = Report(ReportLine, T0);
        u.ApplyReport(a.Windows, a.Fingerprint, T0);
        var restarted = new UsageTracker(new FakeClock(T0.AddMinutes(20)));
        restarted.Restore(u.Serialize());
        var again = Report(ReportLine, T0.AddMinutes(20));
        Assert.False(restarted.ApplyReport(again.Windows, again.Fingerprint, T0.AddMinutes(20)));
        Assert.Equal(T0, restarted.LastRateLimitsAt);
        Assert.Equal(T0, restarted.LastFreshReportAt);
    }

    [Fact]
    public void A_new_fetch_replaces_report_windows_it_no_longer_lists_but_keeps_a_newer_status_line()
    {
        var u = new UsageTracker(new FakeClock(T0));
        var a = Report(ReportLine, T0);
        u.ApplyReport(a.Windows, a.Fingerprint, T0);
        Assert.Equal(4, u.View("seven_day_fable").UsedPercentage);
        // A terminal session's status line reports the 5-hour window after the next fetch was requested but before it was applied.
        u.ApplyStatusLine(System.Text.Json.Nodes.JsonNode.Parse("""{"five_hour":{"used_percentage":55,"resets_at":1796146200}}""")!.AsObject(), T0.AddMinutes(4));
        // Account switched: the new fetch has no model-specific weekly limit.
        var other = """{"type":"assistant","usage_report":{"rate_limits":{"limits":[{"kind":"session","percent":2,"resets_at":"2026-12-01T18:00:00.123456+00:00"},{"kind":"weekly_all","percent":10,"resets_at":"2026-12-05T08:00:00.123456+00:00"}]}}}""";
        var b = Report(other, T0.AddMinutes(3));
        Assert.True(u.ApplyReport(b.Windows, b.Fingerprint, T0.AddMinutes(3)));
        Assert.Equal(UsageAvailability.NotProvided, u.View("seven_day_fable").Availability);
        Assert.Equal(10, u.View("seven_day").UsedPercentage);
        Assert.Equal(55, u.View("five_hour").UsedPercentage); // the newer status line value is kept
    }

    // ------------------------------------------------------------------ refresh policy

    private static readonly UsageRefreshPolicy P = new();

    private static UsageRefreshPolicy.Inputs In(TimeSpan? dataAge = null, TimeSpan? sinceAttempt = null, int failures = 0,
        bool ui = false, TimeSpan? resetIn = null, bool locked = false, TimeSpan? manualAgo = null) =>
        new(T0, sinceAttempt is { } a ? T0 - a : null, failures, dataAge is { } d ? T0 - d : null, ui,
            resetIn is { } r ? T0 + r : null, locked, manualAgo is { } m ? T0 - m : null);

    [Fact]
    public void Policy_refreshes_when_there_is_no_data() => Assert.True(P.ShouldRefresh(In(), out _));

    [Fact]
    public void Policy_checks_every_three_minutes_regardless_of_local_activity()
    {
        // Plan usage is account-wide (browser, other machines), so the cadence doesn't depend on local Claude activity.
        Assert.False(P.ShouldRefresh(In(dataAge: TimeSpan.FromMinutes(2.5), sinceAttempt: TimeSpan.FromMinutes(2.5)), out _));
        Assert.True(P.ShouldRefresh(In(dataAge: TimeSpan.FromMinutes(3), sinceAttempt: TimeSpan.FromMinutes(3)), out var r));
        Assert.Equal("scheduled", r);
        Assert.Equal(T0.AddMinutes(1), P.NextPlanned(In(dataAge: TimeSpan.FromMinutes(2), sinceAttempt: TimeSpan.FromMinutes(2))));
    }

    [Fact]
    public void Policy_slows_down_while_windows_is_locked()
    {
        Assert.False(P.ShouldRefresh(In(dataAge: TimeSpan.FromMinutes(10), sinceAttempt: TimeSpan.FromMinutes(10), locked: true), out _));
        Assert.True(P.ShouldRefresh(In(dataAge: TimeSpan.FromMinutes(15), sinceAttempt: TimeSpan.FromMinutes(15), locked: true), out _));
    }

    [Fact]
    public void Policy_never_runs_inside_claude_codes_reuse_window()
    {
        // Claude Code answers from its saved copy for about a minute: a sooner run can't be fresher.
        Assert.False(P.ShouldRefresh(In(dataAge: TimeSpan.FromHours(5), sinceAttempt: TimeSpan.FromSeconds(30), ui: true, manualAgo: TimeSpan.FromSeconds(1)), out _));
        Assert.True(P.ShouldRefresh(In(dataAge: TimeSpan.FromHours(5), sinceAttempt: TimeSpan.FromSeconds(66), ui: true), out _));
    }

    [Fact]
    public void Policy_backs_off_1_2_4_8_15_minutes_after_failures()
    {
        Assert.Equal(new[] { 1, 2, 4, 8, 15, 15 }, Enumerable.Range(1, 6).Select(f => (int)P.Backoff(f).TotalMinutes));
        Assert.False(P.ShouldRefresh(In(dataAge: TimeSpan.FromMinutes(9), sinceAttempt: TimeSpan.FromMinutes(3), failures: 3), out _)); // gap 4 min
        Assert.True(P.ShouldRefresh(In(dataAge: TimeSpan.FromMinutes(9), sinceAttempt: TimeSpan.FromMinutes(4), failures: 3), out var r));
        Assert.Equal("retrying", r);
        Assert.False(P.ShouldRefresh(In(sinceAttempt: TimeSpan.FromMinutes(14), failures: 20), out _)); // capped at 15 min
        Assert.True(P.ShouldRefresh(In(sinceAttempt: TimeSpan.FromMinutes(15), failures: 20), out _));
    }

    [Fact]
    public void Refresh_button_runs_a_genuine_check_without_waiting_out_the_backoff()
    {
        // Ten failures => 15-minute backoff, but pressing Refresh tries again once the ~1-minute reuse window has passed.
        Assert.True(P.ShouldRefresh(In(dataAge: TimeSpan.FromMinutes(30), sinceAttempt: TimeSpan.FromMinutes(2), failures: 10, manualAgo: TimeSpan.FromSeconds(5)), out var r));
        Assert.Equal("Refresh pressed", r);
        // Pressed within the reuse window: planned for right after it, not dropped.
        var i = In(dataAge: TimeSpan.FromSeconds(20), sinceAttempt: TimeSpan.FromSeconds(20), manualAgo: TimeSpan.FromSeconds(1));
        Assert.False(P.ShouldRefresh(i, out _));
        Assert.Equal(T0.AddSeconds(45), P.NextPlanned(i));
        Assert.True(P.ShouldRefresh(i with { Now = T0.AddSeconds(46) }, out _));
    }

    [Fact]
    public void Policy_refreshes_on_view_and_after_a_reset()
    {
        Assert.False(P.ShouldRefresh(In(dataAge: TimeSpan.FromMinutes(1.5), sinceAttempt: TimeSpan.FromMinutes(1.5), ui: true), out _));
        Assert.True(P.ShouldRefresh(In(dataAge: TimeSpan.FromMinutes(2.5), sinceAttempt: TimeSpan.FromMinutes(2.5), ui: true), out var r1));
        Assert.Contains("open", r1);
        Assert.True(P.ShouldRefresh(In(dataAge: TimeSpan.FromMinutes(2), sinceAttempt: TimeSpan.FromMinutes(2), resetIn: TimeSpan.FromSeconds(-10)), out var r2));
        Assert.Contains("reset", r2);
        Assert.False(P.ShouldRefresh(In(dataAge: TimeSpan.FromMinutes(2), sinceAttempt: TimeSpan.FromMinutes(2), resetIn: TimeSpan.FromHours(1)), out _));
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
