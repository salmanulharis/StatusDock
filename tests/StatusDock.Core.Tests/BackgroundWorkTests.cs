using StatusDock.Core.Claude;
using StatusDock.Core.Sessions;

namespace StatusDock.Core.Tests;

/// <summary>Work that is skipped must really be redundant.</summary>
public class BackgroundWorkTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 20, 10, 0, 0, TimeSpan.Zero);

    [Fact]
    public void A_status_change_reported_by_a_turn_hook_needs_no_query()
    {
        var f = new StatusChangeFilter();
        f.OnHook(7, "Stop", T0);
        Assert.True(f.IsExplained(7, T0.AddMilliseconds(300)));
        Assert.True(f.IsExplained(7, T0.AddMilliseconds(600)));   // same burst
        Assert.False(f.IsExplained(7, T0.AddMilliseconds(1700))); // a further change, e.g. an interrupt
    }

    [Fact]
    public void Unrelated_late_or_non_turn_hooks_explain_nothing()
    {
        var f = new StatusChangeFilter();
        Assert.False(f.IsExplained(7, T0));
        f.OnHook(8, "Stop", T0);
        f.OnHook(7, "PostToolUse", T0);
        f.OnHook(null, "Stop", T0);
        Assert.False(f.IsExplained(7, T0));
        f.OnHook(7, "UserPromptSubmit", T0);
        Assert.False(f.IsExplained(7, T0.AddSeconds(3)));
        Assert.True(f.IsExplained(7, T0.AddSeconds(-1))); // the hook may arrive after the file change
    }

    [Fact]
    public void Usage_is_checked_less_often_only_after_a_check_that_followed_the_last_activity()
    {
        var p = new UsageRefreshPolicy();
        UsageRefreshPolicy.Inputs In(DateTimeOffset now, DateTimeOffset data, DateTimeOffset? active, bool ui = false, bool locked = false) =>
            new(Now: now, DataAt: data, LastAttemptAt: data, ConsecutiveFailures: 0, UiVisible: ui, EarliestResetAt: null, Locked: locked, LastActivityAt: active);

        var idle = In(T0.AddMinutes(4), T0, T0.AddMinutes(-3));
        Assert.Equal(p.IdleInterval, p.Cadence(idle));
        Assert.False(p.ShouldRefresh(idle, out _));
        Assert.Equal(T0 + p.IdleInterval, p.NextPlanned(idle));
        Assert.True(p.ShouldRefresh(idle with { Now = T0.AddMinutes(6) }, out _));

        // Activity after, or shortly before, the last check; an open window; no known activity: normal cadence.
        Assert.Equal(p.Interval, p.Cadence(In(T0.AddMinutes(4), T0, T0.AddMinutes(1))));
        Assert.Equal(p.Interval, p.Cadence(In(T0.AddMinutes(4), T0, T0.AddMinutes(-1))));
        Assert.Equal(p.Interval, p.Cadence(idle with { UiVisible = true }));
        Assert.Equal(p.Interval, p.Cadence(idle with { LastActivityAt = null }));
        Assert.Equal(p.LockedInterval, p.Cadence(idle with { Locked = true }));
    }

    [Fact]
    public void Liveness_check_without_a_change_publishes_nothing()
    {
        var clock = new FakeClock(T0);
        var t = new SessionTracker(new FakeResolver(), clock);
        t.ApplyHook(new HookMessage("a", "UserPromptSubmit", T0, @"C:\work\alpha", null, null, null, null, null, null, null, null, null, null, 42));
        var changes = 0;
        t.Changed += () => changes++;
        t.CheckLiveness(_ => true);
        Assert.Equal(0, changes);
        t.CheckLiveness(_ => false);
        Assert.Equal(1, changes);
        t.CheckLiveness(_ => false);
        Assert.Equal(1, changes);
    }
}
