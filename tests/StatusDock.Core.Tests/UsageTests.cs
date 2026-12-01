using System.Text.Json.Nodes;
using StatusDock.Core.Claude;
using StatusDock.Core.Providers;

namespace StatusDock.Core.Tests;

public class UsageTests
{
    private static readonly DateTimeOffset T0 = DateTimeOffset.FromUnixTimeSeconds(1_796_100_000);
    private readonly FakeClock _clock = new(T0);

    private static JsonObject Rl(double five, long fiveReset, double? week = null, long weekReset = 0)
    {
        var o = new JsonObject { ["five_hour"] = new JsonObject { ["used_percentage"] = five, ["resets_at"] = fiveReset } };
        if (week is not null) o["seven_day"] = new JsonObject { ["used_percentage"] = week, ["resets_at"] = weekReset };
        return o;
    }

    [Fact]
    public void No_data_before_anything_is_received()
    {
        var u = new UsageTracker(_clock);
        Assert.Equal(UsageAvailability.NoData, u.View("five_hour").Availability);
        Assert.Null(u.View("five_hour").UsedPercentage);
    }

    [Fact]
    public void Statusline_without_rate_limits_is_not_provided_never_zero()
    {
        var u = new UsageTracker(_clock);
        u.ApplyStatusLine(null, T0);
        var v = u.View("five_hour");
        Assert.Equal(UsageAvailability.NotProvided, v.Availability);
        Assert.Null(v.UsedPercentage);
    }

    [Fact]
    public void Windows_are_independent_and_missing_ones_stay_missing()
    {
        var u = new UsageTracker(_clock);
        u.ApplyStatusLine(Rl(40, T0.ToUnixTimeSeconds() + 3600), T0);
        Assert.Equal(40, u.View("five_hour").UsedPercentage);
        Assert.Equal(UsageAvailability.NotProvided, u.View("seven_day").Availability);
    }

    [Fact]
    public void Passed_reset_is_reported_as_reset_not_as_zero()
    {
        var u = new UsageTracker(_clock);
        u.ApplyStatusLine(Rl(90, T0.ToUnixTimeSeconds() + 60), T0);
        _clock.Advance(TimeSpan.FromMinutes(2));
        var v = u.View("five_hour");
        Assert.Equal(UsageAvailability.ResetPassed, v.Availability);
        Assert.Null(v.UsedPercentage);
    }

    [Fact]
    public void Old_observations_are_stale_and_newest_wins()
    {
        var u = new UsageTracker(_clock);
        u.ApplyStatusLine(Rl(10, T0.ToUnixTimeSeconds() + 18000), T0);
        u.ApplyStatusLine(Rl(5, T0.ToUnixTimeSeconds() + 18000), T0.AddMinutes(-5)); // out of order, older
        Assert.Equal(10, u.View("five_hour").UsedPercentage);
        _clock.Advance(TimeSpan.FromMinutes(45));
        Assert.True(u.View("five_hour").IsStale);
    }

    [Fact]
    public void Unknown_windows_are_kept_with_readable_labels()
    {
        var u = new UsageTracker(_clock);
        var rl = Rl(1, T0.ToUnixTimeSeconds() + 100, 2, T0.ToUnixTimeSeconds() + 1000);
        rl["seven_day_opus"] = new JsonObject { ["used_percentage"] = 3, ["resets_at"] = T0.ToUnixTimeSeconds() + 1000 };
        u.ApplyStatusLine(rl, T0);
        var all = u.AllViews();
        Assert.Equal(["five_hour", "seven_day", "seven_day_opus"], all.Select(v => v.Key));
        Assert.Equal("Weekly (Opus)", all[2].Label);
    }

    [Fact]
    public void Serialize_restore_roundtrip_and_bridge_cache_import()
    {
        var u = new UsageTracker(_clock);
        u.ApplyStatusLine(Rl(33, T0.ToUnixTimeSeconds() + 600), T0);
        var u2 = new UsageTracker(_clock);
        u2.Restore(u.Serialize());
        Assert.Equal(33, u2.View("five_hour").UsedPercentage);

        var u3 = new UsageTracker(_clock);
        var reset = T0.ToUnixTimeSeconds() + 600;
        var cache = "{\"observedAt\":\"" + T0.ToString("O") + "\",\"rate_limits\":{\"five_hour\":{\"used_percentage\":12,\"resets_at\":" + reset + "}}}";
        u3.ImportBridgeCache(cache);
        Assert.Equal(12, u3.View("five_hour").UsedPercentage);
    }

    [Fact]
    public void Threshold_alerts_fire_once_per_threshold_and_period()
    {
        var u = new UsageTracker(_clock);
        u.ApplyStatusLine(Rl(80, T0.ToUnixTimeSeconds() + 600), T0);
        var a1 = UsageAlerts.Evaluate(u.AllViews(), [75, 90]);
        Assert.Single(a1);
        Assert.Contains("-75-", a1[0].DedupeKey);
        u.ApplyStatusLine(Rl(95, T0.ToUnixTimeSeconds() + 600), T0.AddMinutes(1));
        var a2 = UsageAlerts.Evaluate(u.AllViews(), [75, 90]);
        Assert.Contains("-90-", a2[0].DedupeKey);
        Assert.NotEqual(a1[0].DedupeKey, a2[0].DedupeKey);
    }

    [Fact]
    public void Notification_gate_dedupes_and_rate_limits()
    {
        var g = new NotificationGate { DedupeWindow = TimeSpan.FromMinutes(10), MaxPerMinute = 2 };
        Assert.True(g.ShouldSend("a", T0));
        Assert.False(g.ShouldSend("a", T0.AddMinutes(1)));
        Assert.True(g.ShouldSend("b", T0.AddSeconds(1)));
        Assert.False(g.ShouldSend("c", T0.AddSeconds(2))); // rate limit
        Assert.True(g.ShouldSend("c", T0.AddMinutes(2)));
        Assert.True(g.ShouldSend("a", T0.AddMinutes(11)));
    }
}
