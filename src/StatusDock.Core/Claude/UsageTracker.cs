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

    // Fingerprints of usage-report fetches already applied (oldest first). Claude Code keeps only its latest response, so a
    // fingerprint we've seen is either a repeat of what we show or an older copy: never newer.
    private readonly List<string> _seenReports = [];
    private const int SeenReportsKept = 64;

    /// <summary>When the values last came from a fetch StatusDock hadn't seen before (null if never).</summary>
    public DateTimeOffset? LastFreshReportAt { get; private set; }

    /// <summary>
    /// Apply Claude Code's usage report.
    /// <para>Claude Code saves its last usage response and serves it again for about a minute, and whenever it can't reach
    /// the usage service. A saved copy is recognisable by its <paramref name="fingerprint"/> (the exact reset timestamps carry
    /// the fetch's sub-second offset). A repeat, or any copy seen before, changes nothing: it keeps the original observation
    /// time, so saved values are never presented as just updated, and an older copy can never replace newer values.</para>
    /// <para>A new fetch is authoritative for the report's windows: report windows it no longer lists (an account switch,
    /// a model-specific limit that ended) are removed. Windows observed more recently through the status line are kept.</para>
    /// </summary>
    /// <returns>True when the report was a fetch not seen before.</returns>
    public bool ApplyReport(IReadOnlyList<UsageWindow> windows, string? fingerprint, DateTimeOffset at)
    {
        if (windows.Count == 0) return false;
        fingerprint ??= string.Join('|', windows.Select(w => $"{w.Key}={w.UsedPercentage}@{w.ResetsAt?.ToString("O")}"));
        lock (_gate)
        {
            if (_seenReports.Contains(fingerprint)) return false;
            _seenReports.Add(fingerprint);
            if (_seenReports.Count > SeenReportsKept) _seenReports.RemoveAt(0);

            foreach (var stale in _windows.Values.Where(e => e.Source == UsageSource.UsageReport && e.ObservedAt <= at
                         && windows.All(w => !w.Key.Equals(e.Key, StringComparison.OrdinalIgnoreCase))).Select(e => e.Key).ToList())
                _windows.Remove(stale);
            foreach (var w in windows)
            {
                if (_windows.TryGetValue(w.Key, out var existing) && existing.ObservedAt > at) continue; // newer status line
                _windows[w.Key] = w with { ObservedAt = at, Source = UsageSource.UsageReport };
            }
            if (LastRateLimitsAt is null || at >= LastRateLimitsAt) LastSource = UsageSource.UsageReport;
            LastRateLimitsAt = Max(LastRateLimitsAt, at);
            LastFreshReportAt = Max(LastFreshReportAt, at);
        }
        Changed?.Invoke();
        return true;
    }

    /// <summary>When a check last returned exactly the latest values (see <see cref="ConfirmUnchanged"/>).</summary>
    public DateTimeOffset? LastUnchangedAt { get; private set; }
    /// <summary>The last check that produced or repeated the current values. For scheduling only.</summary>
    public DateTimeOffset? LastCheckedAt => Max(LastRateLimitsAt, LastUnchangedAt);
    /// <summary>Until when the values are known, or can reasonably be taken, to be current.</summary>
    public DateTimeOffset? CurrentAsOf { get { lock (_gate) return Max(LastRateLimitsAt, _confirmedAt); } }
    private DateTimeOffset? _confirmedAt;

    /// <summary>Longest time unchanged values are trusted while Claude is being used on this PC.</summary>
    public static readonly TimeSpan TrustUnchangedWhileActive = TimeSpan.FromMinutes(30);

    /// <summary>
    /// For a report that <see cref="ApplyReport"/> rejected. Newer Claude Code versions (seen with 2.1.358) report reset times
    /// in whole seconds, so a new response with the same percentages looks exactly like the saved copy. Repeating the latest
    /// values is then the normal answer while usage doesn't change, not a failure.
    /// <para>The observation time never moves. The values count as current unless Claude has been used here for a while
    /// without any change, which suggests a saved copy.</para>
    /// </summary>
    /// <returns>False when the report is certainly a saved copy: it carries a known sub-second fetch time, is older than the
    /// latest values, or a reset it lists has already passed.</returns>
    public bool ConfirmUnchanged(IReadOnlyList<UsageWindow> windows, string? fingerprint, DateTimeOffset at, DateTimeOffset? lastActivityAt)
    {
        if (fingerprint is null || windows.Count == 0) return false;
        if (windows.Any(w => w.ResetsAt is { } r && (r <= at || r.Ticks % TimeSpan.TicksPerSecond != 0))) return false;
        lock (_gate)
        {
            if (LastFreshReportAt is not { } fresh || _seenReports.LastOrDefault() != fingerprint) return false;
            LastUnchangedAt = Max(LastUnchangedAt, at);
            if (lastActivityAt is null || lastActivityAt <= fresh || at - fresh <= TrustUnchangedWhileActive) _confirmedAt = Max(_confirmedAt, at);
        }
        Changed?.Invoke();
        return true;
    }

    /// <summary>Compatibility wrapper (tests, demo): a usage report without a known fingerprint.</summary>
    public bool ApplyWindows(IReadOnlyList<UsageWindow> windows, DateTimeOffset at, UsageSource source)
    {
        if (source == UsageSource.UsageReport) return ApplyReport(windows, null, at);
        var fresh = false;
        lock (_gate)
        {
            foreach (var w in windows)
            {
                if (_windows.TryGetValue(w.Key, out var existing) && existing.ObservedAt > w.ObservedAt) continue;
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
            var asOf = w.Source == UsageSource.UsageReport && _confirmedAt > w.ObservedAt ? _confirmedAt.Value : w.ObservedAt;
            var stale = now - asOf > StaleAfter;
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
            return JsonSerializer.Serialize(new Persisted(LastStatusLineAt, LastRateLimitsAt, _windows.Values.ToList(), LastSource,
                _seenReports.ToList(), LastFreshReportAt), JsonDefaults.Options);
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
            // Remember fetches already shown, so Claude Code's saved copy isn't taken as new after a restart.
            foreach (var f in p.SeenReports ?? [])
                if (!_seenReports.Contains(f)) _seenReports.Add(f);
            while (_seenReports.Count > SeenReportsKept) _seenReports.RemoveAt(0);
            LastFreshReportAt = Max(LastFreshReportAt, p.LastFreshReportAt);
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
        UsageSource? LastSource = null, List<string>? SeenReports = null, DateTimeOffset? LastFreshReportAt = null);

    private static DateTimeOffset? Max(DateTimeOffset? a, DateTimeOffset? b) => a is null ? b : b is null ? a : a > b ? a : b;
}
