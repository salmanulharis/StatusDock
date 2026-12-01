namespace StatusDock.Core.Claude;

public sealed record UsageAlert(string Key, string Text, string DedupeKey);

/// <summary>Threshold alerts for subscription windows. One alert per (window, threshold, reset period).</summary>
public static class UsageAlerts
{
    public static IReadOnlyList<UsageAlert> Evaluate(IEnumerable<UsageWindowView> views, IReadOnlyList<int> thresholds)
    {
        var alerts = new List<UsageAlert>();
        foreach (var v in views)
        {
            if (v.Availability != UsageAvailability.Available || v.UsedPercentage is not { } pct || v.IsStale) continue;
            var crossed = thresholds.Where(t => pct >= t).DefaultIfEmpty(-1).Max();
            if (crossed < 0) continue;
            var period = v.ResetsAt?.ToUnixTimeSeconds().ToString() ?? "na";
            alerts.Add(new UsageAlert(v.Key,
                $"{v.Label} usage at {pct:0}%{(v.ResetsAt is { } r ? $" — resets {r.ToLocalTime():ddd HH:mm}" : "")}",
                $"usage-{v.Key}-{crossed}-{period}"));
        }
        return alerts;
    }
}
