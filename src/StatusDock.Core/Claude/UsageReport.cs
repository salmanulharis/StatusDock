using System.Globalization;
using System.Text.Json.Nodes;
using StatusDock.Core.Common;

namespace StatusDock.Core.Claude;

/// <summary>Result of reading Claude Code's structured <c>/usage</c> report.</summary>
/// <param name="Found">A <c>usage_report</c> object was present in the output.</param>
/// <param name="Windows">Plan usage windows, empty when Claude Code couldn't read the plan's usage.</param>
/// <param name="Problem">Why no values were produced (never contains output text).</param>
public sealed record UsageReportResult(bool Found, IReadOnlyList<UsageWindow> Windows, string? Problem)
{
    public bool HasValues => Windows.Count > 0;
}

/// <summary>
/// Parses the documented <c>usage_report</c> that Claude Code attaches to the result of the local <c>/usage</c> command
/// (<c>claude -p /usage --output-format stream-json --verbose</c>). It runs locally: no model turn, no tokens.
/// Only <c>usage_report.rate_limits.limits</c> is read. Everything else in the output (the human-readable report lists
/// local projects and request statistics) is ignored and never stored or logged.
/// </summary>
public static class UsageReport
{
    public static UsageReportResult Parse(string streamJson, DateTimeOffset observedAt)
    {
        foreach (var raw in streamJson.Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line[0] != '{' || !line.Contains("\"usage_report\"", StringComparison.Ordinal)) continue;
            JsonObject? o;
            try { o = JsonNode.Parse(line, documentOptions: JsonDefaults.DocumentOptions) as JsonObject; }
            catch { continue; }
            var report = o?["usage_report"] as JsonObject ?? (o?["message"] as JsonObject)?["usage_report"] as JsonObject;
            if (report is null) continue;
            return FromReport(report, observedAt);
        }
        return new UsageReportResult(false, [], "This Claude Code version doesn't provide a usage report to other programs.");
    }

    private static UsageReportResult FromReport(JsonObject report, DateTimeOffset at)
    {
        if (report["rate_limits"] is not JsonObject rl || rl["limits"] is not JsonArray limits)
            return new UsageReportResult(true, [],
                "Claude Code couldn't read plan usage for this sign-in (it's reported only for claude.ai subscription sign-ins).");
        var windows = new List<UsageWindow>();
        foreach (var n in limits)
        {
            if (n is not JsonObject l) continue;
            var key = KeyFor(l);
            if (key is null || windows.Any(w => w.Key == key)) continue;
            double? pct = JsonNum.TryGet(l["percent"], out var p) ? Math.Clamp(p, 0, 100) : null;
            DateTimeOffset? resets = l["resets_at"] is JsonValue rv && rv.TryGetValue<string>(out var rs)
                                     && DateTimeOffset.TryParse(rs, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var r) ? r
                                     : JsonNum.TryGet(l["resets_at"], out var re) ? DateTimeOffset.FromUnixTimeSeconds((long)re) : null;
            if (pct is null) continue;
            windows.Add(new UsageWindow(key, pct, resets, at, UsageSource.UsageReport, LabelFor(l, key)));
        }
        return windows.Count == 0
            ? new UsageReportResult(true, [], "Claude Code's usage report contained no plan limits.")
            : new UsageReportResult(true, windows, null);
    }

    /// <summary>Maps report kinds onto the status line's window keys so both sources update the same windows.</summary>
    private static string? KeyFor(JsonObject l)
    {
        var kind = HookStr(l, "kind");
        return kind switch
        {
            "session" => "five_hour",
            "weekly_all" => "seven_day",
            "weekly_scoped" => ModelName(l) is { } m ? "seven_day_" + Slug(m) : null,
            null or "" => null,
            _ => Slug(kind),
        };
    }

    private static string? LabelFor(JsonObject l, string key) =>
        key.StartsWith("seven_day_", StringComparison.Ordinal) && ModelName(l) is { } m ? $"Weekly ({m})" : null;

    private static string? ModelName(JsonObject l) =>
        ((l["scope"] as JsonObject)?["model"] as JsonObject) is { } mo ? HookStr(mo, "display_name") : null;

    private static string Slug(string s) =>
        new string(s.ToLowerInvariant().Select(c => char.IsLetterOrDigit(c) ? c : '_').ToArray()).Trim('_');

    private static string? HookStr(JsonObject o, string key) => o[key] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
}

/// <summary>
/// When to run the usage report. It costs a few seconds of CPU in a child process and calls Claude's usage service
/// (which can rate-limit), so it runs only when the answer may have changed: while Claude is being used, when you look,
/// after a turn ends, and when a window resets. Never more often than <see cref="MinGap"/>.
/// </summary>
public sealed class UsageRefreshPolicy
{
    public TimeSpan MinGap { get; init; } = TimeSpan.FromMinutes(2);
    public TimeSpan ActiveInterval { get; init; } = TimeSpan.FromMinutes(10);
    public TimeSpan IdleInterval { get; init; } = TimeSpan.FromMinutes(25); // below UsageTracker.StaleAfter (30 min)
    public TimeSpan ActiveWindow { get; init; } = TimeSpan.FromMinutes(15);
    public TimeSpan OnViewMaxAge { get; init; } = TimeSpan.FromMinutes(2);
    public TimeSpan AfterTurnMaxAge { get; init; } = TimeSpan.FromMinutes(3);
    public TimeSpan MaxBackoff { get; init; } = TimeSpan.FromMinutes(60);

    public sealed record Inputs(
        DateTimeOffset Now,
        DateTimeOffset? LastAttemptAt,
        int ConsecutiveFailures,
        DateTimeOffset? DataAt,
        DateTimeOffset? LastClaudeActivityAt,
        DateTimeOffset? LastTurnEndedAt,
        bool UiVisible,
        DateTimeOffset? EarliestResetAt);

    public bool ShouldRefresh(Inputs i, out string reason)
    {
        reason = "";
        if (i.LastAttemptAt is { } last)
        {
            var gap = TimeSpan.FromTicks(Math.Min(MaxBackoff.Ticks, MinGap.Ticks * (1L << Math.Min(i.ConsecutiveFailures, 6))));
            if (i.Now - last < gap) return false;
        }
        var age = i.DataAt is { } d ? i.Now - d : TimeSpan.MaxValue;
        if (i.DataAt is null) { reason = "no data yet"; return true; }
        if (i.EarliestResetAt is { } r && r <= i.Now && i.DataAt < r) { reason = "a usage window reset"; return true; }
        if (i.UiVisible && age > OnViewMaxAge) { reason = "StatusDock is open"; return true; }
        if (i.LastTurnEndedAt is { } t && t > i.DataAt && age > AfterTurnMaxAge) { reason = "a Claude turn finished"; return true; }
        var active = i.LastClaudeActivityAt is { } a && i.Now - a < ActiveWindow;
        if (age > (active ? ActiveInterval : IdleInterval)) { reason = active ? "Claude is in use" : "periodic check"; return true; }
        return false;
    }
}
