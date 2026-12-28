using StatusDock.Core.Claude;

namespace StatusDock.Core.Tests;

/// <summary>Claude Code 2.1.358 reports whole-second reset times, so an unchanged answer can't be told from its saved copy.</summary>
public class UsageUnchangedTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 28, 7, 0, 0, TimeSpan.Zero);
    private readonly FakeClock _clock = new(T0);
    private readonly UsageTracker _u;

    public UsageUnchangedTests() => _u = new UsageTracker(_clock) { StaleAfter = TimeSpan.FromMinutes(12) };

    private static UsageReportResult Report(DateTimeOffset at, int pct, string fraction = "") => UsageReport.Parse(
        """{"type":"assistant","usage_report":{"rate_limits":{"limits":[{"kind":"session","percent":PCT,"resets_at":"2026-12-28T10:00:00FRAC+00:00"}]}}}"""
            .Replace("PCT", pct.ToString()).Replace("FRAC", fraction), at);

    private (bool Fresh, bool Unchanged) Check(double minute, int pct, DateTimeOffset? activity = null, string fraction = "")
    {
        _clock.Now = T0.AddMinutes(minute);
        var r = Report(_clock.Now, pct, fraction);
        return _u.ApplyReport(r.Windows, r.Fingerprint, _clock.Now) ? (true, false)
            : (false, _u.ConfirmUnchanged(r.Windows, r.Fingerprint, _clock.Now, activity));
    }

    [Fact]
    public void Unchanged_values_stay_current_while_idle_but_keep_their_observation_time()
    {
        Assert.Equal((true, false), Check(0, 28));
        for (var m = 6; m <= 90; m += 6) Assert.Equal((false, true), Check(m, 28, T0.AddMinutes(-5)));
        Assert.False(_u.View("five_hour").IsStale);
        Assert.Equal(T0, _u.View("five_hour").ObservedAt);
        Assert.Equal(T0, _u.LastRateLimitsAt);
        Assert.Equal(T0.AddMinutes(90), _u.LastCheckedAt);
        _clock.Advance(TimeSpan.FromMinutes(13)); // checks stopped
        Assert.True(_u.View("five_hour").IsStale);
        Assert.Equal((true, false), Check(104, 29));
    }

    [Fact]
    public void Values_that_never_move_while_claude_is_used_become_stale()
    {
        Check(0, 28);
        for (var m = 3; m <= 48; m += 3) Assert.True(Check(m, 28, T0.AddMinutes(m - 1)).Unchanged);
        Assert.True(_u.View("five_hour").IsStale);
    }

    [Fact]
    public void Certain_saved_copies_are_still_failures()
    {
        Check(0, 28);
        Assert.Equal((true, false), Check(3, 29));
        Assert.Equal((false, false), Check(6, 28));    // older than the latest values
        Assert.Equal((false, false), Check(181, 29));  // its reset has passed: a new response would list the next window
    }

    [Fact]
    public void Exact_fetch_times_are_still_told_apart()
    {
        Check(0, 28, fraction: ".444672");
        Assert.Equal((false, false), Check(3, 28, fraction: ".444672"));
        Assert.Equal((true, false), Check(6, 28, fraction: ".111111"));
    }

    [Fact]
    public void An_unchanged_check_does_not_cause_another_one_at_once_while_a_window_is_open()
    {
        Check(0, 28);
        Check(10, 28);
        var i = new UsageRefreshPolicy.Inputs(T0.AddMinutes(11.5), T0.AddMinutes(10), 0, _u.LastCheckedAt, UiVisible: true, _u.EarliestResetAt);
        Assert.False(new UsageRefreshPolicy().ShouldRefresh(i, out _));
    }
}
