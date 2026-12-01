using System.Text.Json;
using System.Text.Json.Nodes;
using StatusDock.Core.Common;

namespace StatusDock.Core.Claude;

/// <summary>Where a usage value came from. Both are documented Claude Code outputs.</summary>
public enum UsageSource
{
    /// <summary>The status line's <c>rate_limits</c> (only terminal sessions run the status line).</summary>
    StatusLine,
    /// <summary>The local <c>/usage</c> command's structured <c>usage_report</c> (no model turn, no tokens).</summary>
    UsageReport,
}

/// <summary>One subscription rate-limit window exactly as Claude Code reported it.</summary>
public sealed record UsageWindow(string Key, double? UsedPercentage, DateTimeOffset? ResetsAt, DateTimeOffset ObservedAt,
    UsageSource Source = UsageSource.StatusLine, string? Label = null);

public enum UsageAvailability
{
    /// <summary>Nothing has ever been received from Claude Code.</summary>
    NoData,
    /// <summary>Claude Code sent session data but no rate_limits (API-key billing, or before the first response).</summary>
    NotProvided,
    /// <summary>Value available.</summary>
    Available,
    /// <summary>The window's reset time passed; the old percentage no longer applies.</summary>
    ResetPassed,
}

public sealed record UsageWindowView(
    string Key, string Label, UsageAvailability Availability, double? UsedPercentage,
    DateTimeOffset? ResetsAt, DateTimeOffset? ObservedAt, bool IsStale, UsageSource? Source = null);

/// <summary>
/// Subscription usage (claude.ai Pro/Max plan limits) from the documented statusLine <c>rate_limits</c> object.
/// These are account-wide, so the most recent observation from any session wins.
/// Never fabricates values: missing windows stay missing, and passed resets are shown as such, not as 0%.
/// This is distinct from API spend (cost.total_cost_usd) and context-window use.
/// </summary>
public sealed class UsageTracker
{
    private readonly object _gate = new();
    private readonly Dictionary<string, UsageWindow> _windows = new(StringComparer.OrdinalIgnoreCase);
    private readonly IClock _clock;

    public UsageTracker(IClock? clock = null) => _clock = clock ?? SystemClock.Instance;

    public event Action? Changed;

    public TimeSpan StaleAfter { get; set; } = TimeSpan.FromMinutes(30);
    public DateTimeOffset? LastStatusLineAt { get; private set; }
    public DateTimeOffset? LastRateLimitsAt { get; private set; }
    /// <summary>Source of the most recent values.</summary>
    public UsageSource? LastSource { get; private set; }

    /// <summary>Earliest future-or-past reset among the known windows (a passed one means the values are outdated).</summary>
    public DateTimeOffset? EarliestResetAt
    {
        get { lock (_gate) return _windows.Values.Where(w => w.ResetsAt is not null).Select(w => w.ResetsAt).Min(); }
    }

    /// <summary>
    /// Apply windows from Claude Code's usage report. Newer observations per window win.
    /// Claude Code caches its usage response and serves the cached copy again (also when offline). A cached copy is
    /// recognisable: same percentage and the exact same reset timestamp (which carries the fetch's sub-second offset).
    /// Such a repeat keeps its original observation time, so cached values are never presented as just updated.
    /// </summary>
    /// <returns>True when at least one window carried a fresh observation.</returns>
    public bool ApplyWindows(IReadOnlyList<UsageWindow> windows, DateTimeOffset at, UsageSource source)
    {
        if (windows.Count == 0) return false;
        var fresh = false;
        lock (_gate)
        {
            foreach (var w in windows)
            {
                if (_windows.TryGetValue(w.Key, out var existing))
                {
                    if (existing.ObservedAt > w.ObservedAt) continue;
                    if (source == UsageSource.UsageReport && existing.Source == UsageSource.UsageReport
                        && existing.ResetsAt == w.ResetsAt && existing.UsedPercentage == w.UsedPercentage) continue; // cached repeat
                }
                _windows[w.Key] = w;
                fresh = true;
            }
            if (fresh)
            {
                if (LastRateLimitsAt is null || at >= LastRateLimitsAt) LastSource = source;
                LastRateLimitsAt = Max(LastRateLimitsAt, at);
            }
        }
        if (fresh) Changed?.Invoke();
        return fresh;
    }

    public static string LabelFor(string key) => key switch
    {
        _ when key.StartsWith("seven_day_", StringComparison.Ordinal) && key is not ("seven_day_opus" or "seven_day_sonnet" or "seven_day_overage_included")
            => $"Weekly ({char.ToUpperInvariant(key[10])}{key[11..].Replace('_', ' ')})",
        "five_hour" => "5-hour session",
        "seven_day" => "Weekly (all models)",
        "seven_day_opus" => "Weekly (Opus)",
        "seven_day_sonnet" => "Weekly (Sonnet)",
        "seven_day_overage_included" => "Weekly (incl. extra usage)",
        "spend_limit" => "Spend limit",
        _ => key.Replace('_', ' '),
    };

    /// <summary>Record that a statusLine payload arrived (with or without rate_limits).</summary>
    public void ApplyStatusLine(JsonObject? rateLimits, DateTimeOffset at)
    {
        lock (_gate)
        {
            LastStatusLineAt = Max(LastStatusLineAt, at);
            if (rateLimits is not null && rateLimits.Count > 0)
            {
                if (LastRateLimitsAt is null || at >= LastRateLimitsAt) LastSource = UsageSource.StatusLine;
                LastRateLimitsAt = Max(LastRateLimitsAt, at);
                foreach (var (key, node) in rateLimits)
                {
                    if (node is not JsonObject w) continue;
                    double? pct = JsonNum.TryGet(w["used_percentage"], out var p) ? p : null;
                    DateTimeOffset? resets = JsonNum.TryGet(w["resets_at"], out var r)
                        ? DateTimeOffset.FromUnixTimeSeconds((long)r) : null;
                    if (_windows.TryGetValue(key, out var existing) && existing.ObservedAt > at) continue;
                    _windows[key] = new UsageWindow(key, pct, resets, at);
                }
            }
        }
        Changed?.Invoke();
    }

    public UsageWindowView View(string key)
    {
        lock (_gate)
        {
            var now = _clock.Now;
            if (!_windows.TryGetValue(key, out var w))
            {
                var availability = LastStatusLineAt is null ? UsageAvailability.NoData : UsageAvailability.NotProvided;
                return new UsageWindowView(key, LabelFor(key), availability, null, null, null, false);
            }
            if (w.ResetsAt is not null && w.ResetsAt <= now)
                return new UsageWindowView(key, w.Label ?? LabelFor(key), UsageAvailability.ResetPassed, null, w.ResetsAt, w.ObservedAt, true, w.Source);
            var stale = now - w.ObservedAt > StaleAfter;
            return new UsageWindowView(key, w.Label ?? LabelFor(key), UsageAvailability.Available, w.UsedPercentage, w.ResetsAt, w.ObservedAt, stale, w.Source);
        }
    }

    /// <summary>All windows Claude Code has reported, primary ones first.</summary>
    public IReadOnlyList<UsageWindowView> AllViews()
    {
        List<string> keys;
        lock (_gate) keys = _windows.Keys.ToList();
        foreach (var k in new[] { "seven_day", "five_hour" })
            if (!keys.Contains(k, StringComparer.OrdinalIgnoreCase)) keys.Insert(0, k);
        var order = new[] { "five_hour", "seven_day" };
        return keys.OrderBy(k => Array.IndexOf(order, k) is var i && i >= 0 ? i : 99).ThenBy(k => k).Select(View).ToList();
    }

    // ---------------------------------------------------------------- persistence (shared with the bridge cache)

    public string Serialize()
    {
        lock (_gate)
            return JsonSerializer.Serialize(new Persisted(LastStatusLineAt, LastRateLimitsAt, _windows.Values.ToList(), LastSource), JsonDefaults.Options);
    }

    public void Restore(string json)
    {
        var p = JsonSerializer.Deserialize<Persisted>(json, JsonDefaults.Options);
        if (p is null) return;
        lock (_gate)
        {
            LastStatusLineAt = Max(LastStatusLineAt, p.LastStatusLineAt);
            if (p.LastRateLimitsAt is not null && (LastRateLimitsAt is null || p.LastRateLimitsAt >= LastRateLimitsAt)) LastSource = p.LastSource ?? LastSource;
            LastRateLimitsAt = Max(LastRateLimitsAt, p.LastRateLimitsAt);
            foreach (var w in p.Windows)
                if (!_windows.TryGetValue(w.Key, out var e) || e.ObservedAt < w.ObservedAt) _windows[w.Key] = w;
        }
        Changed?.Invoke();
    }

    /// <summary>Import the cache file the bridge writes when StatusDock is not running.</summary>
    public void ImportBridgeCache(string json)
    {
        var node = JsonNode.Parse(json, documentOptions: JsonDefaults.DocumentOptions) as JsonObject;
        if (node is null) return;
        if (node["observedAt"] is JsonValue v && v.TryGetValue<string>(out var s) && DateTimeOffset.TryParse(s, out var at))
            ApplyStatusLine(node["rate_limits"] as JsonObject, at);
    }

    private sealed record Persisted(DateTimeOffset? LastStatusLineAt, DateTimeOffset? LastRateLimitsAt, List<UsageWindow> Windows,
        UsageSource? LastSource = null);

    private static DateTimeOffset? Max(DateTimeOffset? a, DateTimeOffset? b) => a is null ? b : b is null ? a : a > b ? a : b;
}
