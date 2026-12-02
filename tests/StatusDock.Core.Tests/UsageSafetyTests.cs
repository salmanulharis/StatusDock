using StatusDock.Core.Claude;

namespace StatusDock.Core.Tests;

/// <summary>
/// The background usage check must only ever run Claude Code's local /usage command: never a model request.
/// Line shapes are those of Claude Code 2.1.333's stream-json output (content invented).
/// </summary>
public class UsageSafetyTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 2, 10, 0, 0, TimeSpan.FromHours(5.5));

    private static string Init(string model, params string[] commands) =>
        $$"""{"type":"system","subtype":"init","model":"{{model}}","slash_commands":[{{string.Join(",", commands.Select(c => $"\"{c}\""))}}]}""";

    private const string LocalReply =
        """{"type":"assistant","local_command_run":true,"message":{"content":[{"type":"text","text":"Current session: 7% used"}]},"usage_report":{"rate_limits":{"limits":[{"kind":"session","percent":7,"resets_at":"2026-12-02T09:10:00.004522+00:00"}]}}}""";

    [Fact]
    public void Probe_arguments_are_constant_and_carry_every_safeguard()
    {
        var a = UsageReport.ProbeArguments;
        Assert.Equal(["-p", "/usage"], a.Take(2));
        Assert.Contains("--no-session-persistence", a);
        Assert.Contains("--strict-mcp-config", a);
        var model = a.ToList().IndexOf("--model");
        Assert.True(model > 0);
        Assert.Equal(UsageReport.ProbeModel, a[model + 1]);
        Assert.Equal("", a[a.ToList().IndexOf("--tools") + 1]);
        Assert.Equal("", a[a.ToList().IndexOf("--setting-sources") + 1]);
    }

    [Fact]
    public void The_local_command_passes_the_safety_check()
    {
        Assert.Null(UsageReport.SafetyViolation(Init(UsageReport.ProbeModel, "usage", "clear")));
        Assert.Null(UsageReport.SafetyViolation(LocalReply));
        Assert.Null(UsageReport.SafetyViolation("""{"type":"system","subtype":"ui_invalidate"}"""));
        Assert.Null(UsageReport.SafetyViolation("""{"type":"result","subtype":"success","num_turns":0,"total_cost_usd":0}"""));
        Assert.Null(UsageReport.SafetyViolation("not json"));
    }

    [Fact]
    public void Replay_of_the_accidental_model_turn_is_stopped_at_its_first_model_line()
    {
        // 2 Dec 2026: Git Bash rewrote "/usage" into a path, so Claude Code sent it as a prompt. That run produced exactly
        // this sequence. The check stops it at the thinking line, before any reply, and in any case the safeguard model
        // makes the API refuse the request.
        string[] lines =
        [
            Init(UsageReport.ProbeModel, "usage"),
            """{"type":"system","subtype":"thinking_tokens","estimated_tokens":12}""",
            """{"type":"assistant","message":{"model":"claude-opus-5-5","content":[{"type":"text","text":"It looks like you typed..."}]}}""",
            """{"type":"rate_limit_event","rate_limit_info":{"status":"allowed"}}""",
            """{"type":"result","subtype":"success","num_turns":1,"total_cost_usd":0.1}""",
        ];
        Assert.Null(UsageReport.SafetyViolation(lines[0]));
        Assert.All(lines.Skip(1), l => Assert.NotNull(UsageReport.SafetyViolation(l)));
    }

    [Fact]
    public void A_session_on_a_real_model_or_without_usage_command_is_stopped_at_init()
    {
        Assert.NotNull(UsageReport.SafetyViolation(Init("claude-opus-5-5", "usage")));
        Assert.NotNull(UsageReport.SafetyViolation(Init(UsageReport.ProbeModel, "clear", "help")));
    }

    [Fact]
    public void A_changed_percentage_within_the_same_reset_window_is_always_new()
    {
        // Even if the service returned the identical reset timestamp, a different percentage is a different response.
        var u = new UsageTracker(new FakeClock(T0));
        var a = UsageReport.Parse(LocalReply, T0);
        Assert.True(u.ApplyReport(a.Windows, a.Fingerprint, T0));
        var b = UsageReport.Parse(LocalReply.Replace("\"percent\":7", "\"percent\":8"), T0.AddMinutes(3));
        Assert.True(u.ApplyReport(b.Windows, b.Fingerprint, T0.AddMinutes(3)));
        Assert.Equal(8, u.View("five_hour").UsedPercentage);
        Assert.Equal(T0.AddMinutes(3), u.View("five_hour").ObservedAt);
    }

    [Fact]
    public void Same_percentage_from_a_new_fetch_is_fresh()
    {
        // Measured: every fetch carries its own sub-second offset (10:36 and 10:39 fetches, both 15 %, differed).
        var u = new UsageTracker(new FakeClock(T0));
        var a = UsageReport.Parse(LocalReply, T0);
        u.ApplyReport(a.Windows, a.Fingerprint, T0);
        var b = UsageReport.Parse(LocalReply.Replace("09:10:00.004522", "09:10:00.244954"), T0.AddMinutes(3));
        Assert.True(u.ApplyReport(b.Windows, b.Fingerprint, T0.AddMinutes(3)));
        Assert.Equal(T0.AddMinutes(3), u.LastRateLimitsAt);
    }

    [Fact]
    public void Whenever_the_planned_time_has_come_a_check_runs()
    {
        // The scheduler sleeps until NextPlanned; if that time could arrive without ShouldRefresh agreeing, it would spin.
        var p = new UsageRefreshPolicy();
        var rnd = new Random(42);
        TimeSpan? Ago(int maxMin) => rnd.Next(4) == 0 ? null : TimeSpan.FromSeconds(rnd.Next(0, maxMin * 60));
        for (var n = 0; n < 20000; n++)
        {
            var attempt = Ago(40);
            var data = Ago(60);
            var i = new UsageRefreshPolicy.Inputs(T0, T0 - attempt, rnd.Next(5) == 0 ? rnd.Next(1, 8) : 0, T0 - data,
                rnd.Next(2) == 0, rnd.Next(3) == 0 ? T0 + TimeSpan.FromMinutes(rnd.Next(-20, 20)) : null, rnd.Next(4) == 0,
                rnd.Next(4) == 0 ? T0 - TimeSpan.FromSeconds(rnd.Next(0, 300)) : null);
            var planned = p.NextPlanned(i);
            var at = planned > T0 ? planned : T0;
            Assert.True(p.ShouldRefresh(i with { Now = at }, out _), $"planned {planned:HH:mm:ss} but no check: {i}");
        }
    }

    [Fact]
    public void Persistent_failures_never_pause_longer_than_fifteen_minutes()
    {
        var p = new UsageRefreshPolicy();
        foreach (var failures in new[] { 3, 10, 1000 })
        {
            var i = new UsageRefreshPolicy.Inputs(T0, T0.AddMinutes(-15), failures, T0.AddHours(-5), false, null);
            Assert.True(p.ShouldRefresh(i, out _));
            Assert.True(p.NextPlanned(i with { LastAttemptAt = T0 }) <= T0.AddMinutes(15));
        }
    }
}
