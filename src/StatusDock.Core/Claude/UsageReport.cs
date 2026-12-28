using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using StatusDock.Core.Common;

namespace StatusDock.Core.Claude;

/// <summary>What one run of Claude Code's <c>/usage</c> command produced.</summary>
public enum UsageReportOutcome
{
    /// <summary>Plan limits were reported.</summary>
    Values,
    /// <summary>A report was present but had no plan limits (API-key billing, or Claude Code couldn't read them this time).</summary>
    NoLimits,
    /// <summary>No structured report at all. Usually transient (sign-in being renewed, network); repeated misses mean the
    /// installed Claude Code doesn't offer it.</summary>
    NoReport,
    /// <summary>Claude Code says it isn't signed in or its sign-in was rejected.</summary>
    SignInRequired,
    /// <summary>The run was stopped because it wasn't purely the local command (see <see cref="UsageReport.SafetyViolation"/>).</summary>
    SafetyStop,
}

/// <summary>Result of reading Claude Code's structured <c>/usage</c> report.</summary>
/// <param name="Found">A <c>usage_report</c> object was present in the output.</param>
/// <param name="Windows">Plan usage windows, empty when Claude Code couldn't read the plan's usage.</param>
/// <param name="Problem">Why no values were produced (never contains output text).</param>
/// <param name="Fingerprint">
/// Identifies the server response the values came from: the exact <c>resets_at</c> strings carry the fetch's sub-second
/// offset, so the same fingerprint means the same fetch (Claude Code serves its saved copy for about a minute, and when it
/// can't reach the usage service). Newer versions round these times to whole seconds; see <see cref="UsageTracker.ConfirmUnchanged"/>.
/// </param>
/// <param name="CredentialExpiresAt">When Claude Code's sign-in expires (a timestamp only; no credential is ever read).</param>
public sealed record UsageReportResult(bool Found, IReadOnlyList<UsageWindow> Windows, string? Problem,
    UsageReportOutcome Outcome = UsageReportOutcome.NoReport, string? Fingerprint = null, DateTimeOffset? CredentialExpiresAt = null)
{
    public bool HasValues => Windows.Count > 0;
}

/// <summary>
/// Parses the documented <c>usage_report</c> that Claude Code attaches to the result of the local <c>/usage</c> command
/// (<c>claude -p /usage --output-format stream-json --verbose</c>). It runs locally: no model turn, no tokens.
/// Only <c>usage_report.rate_limits.limits</c> and the result's status fields are read. Everything else in the output
/// (the human-readable report lists local projects and request statistics) is ignored and never stored or logged.
/// </summary>
public static partial class UsageReport
{
    /// <summary>
    /// A model name that doesn't exist. <c>/usage</c> is a local command and never uses a model, so this changes nothing
    /// for it, but if anything were ever sent as a prompt, Anthropic's API refuses it (404 unrecognized model) before any
    /// tokens are processed: a background check can never become a paid model request.
    /// </summary>
    public const string ProbeModel = "statusdock-local-command-only";

    /// <summary>
    /// The complete, constant argument list of the usage check:
    /// <list type="bullet">
    /// <item><c>-p /usage</c> with stream-json output: the documented local command, structured result.</item>
    /// <item><c>--no-session-persistence</c>: no transcript is written.</item>
    /// <item><c>--setting-sources ""</c>: none of the user's settings or hooks.</item>
    /// <item><c>--strict-mcp-config</c>: connects no MCP servers (claude.ai connectors would otherwise all be contacted).</item>
    /// <item><c>--tools ""</c>: no tools are loaded.</item>
    /// <item><c>--model</c> <see cref="ProbeModel"/>: the paid-request safeguard.</item>
    /// </list>
    /// Measured with Claude Code 2.1.333: 2.7 s CPU instead of 4.3 s per check.
    /// </summary>
    public static IReadOnlyList<string> ProbeArguments { get; } =
    [
        "-p", "/usage", "--output-format", "stream-json", "--verbose", "--no-session-persistence",
        "--setting-sources", "", "--strict-mcp-config", "--tools", "", "--model", ProbeModel,
    ];

    /// <summary>
    /// Checks one output line of the usage check as it arrives. Returns why the run must be stopped, or null.
    /// Anything other than the local command is stopped at once: a session using another model, a Claude Code without
    /// <c>/usage</c>, thinking, a model reply, streamed model events, rate-limit events of a model request, or a turn.
    /// </summary>
    public static string? SafetyViolation(string line)
    {
        line = line.Trim();
        if (line.Length == 0 || line[0] != '{') return null;
        JsonObject? o;
        try { o = JsonNode.Parse(line, documentOptions: JsonDefaults.DocumentOptions) as JsonObject; }
        catch { return null; }
        if (o is null) return null;
        var type = Str(o, "type");
        var subtype = Str(o, "subtype");
        switch (type)
        {
            case "system" when subtype == "init":
                if (Str(o, "model") is { } m && m != ProbeModel) return "it didn't accept the safeguard model setting";
                if (o["slash_commands"] is JsonArray cmds && !cmds.Any(c => c is JsonValue v && v.TryGetValue<string>(out var s) && s == "usage"))
                    return "this Claude Code has no /usage command";
                return null;
            case "system" when subtype is "thinking_tokens":
                return "a model request started";
            case "assistant" when o["local_command_run"] is null && o["usage_report"] is null:
                return "a model reply started";
            case "stream_event" or "rate_limit_event":
                return "a model request started";
            case "result" when o["num_turns"] is JsonValue nt && nt.TryGetValue<int>(out var turns) && turns > 0:
                return "a model turn ran";
            default:
                return null;
        }
    }

    public static UsageReportResult Parse(string streamJson, DateTimeOffset observedAt)
    {
        UsageReportResult? found = null;
        DateTimeOffset? credExpires = null;
        var signInProblem = false;
        foreach (var raw in streamJson.Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line[0] != '{') continue;
            var hasReport = line.Contains("\"usage_report\"", StringComparison.Ordinal);
            var isResult = line.Contains("\"type\":\"result\"", StringComparison.Ordinal) || line.Contains("\"type\": \"result\"", StringComparison.Ordinal);
            if (!hasReport && !isResult) continue;
            JsonObject? o;
            try { o = JsonNode.Parse(line, documentOptions: JsonDefaults.DocumentOptions) as JsonObject; }
            catch { continue; }
            if (o is null) continue;
            if (found is null && (o["usage_report"] as JsonObject ?? (o["message"] as JsonObject)?["usage_report"] as JsonObject) is { } report)
                found = FromReport(report, observedAt);
            if (Str(o, "type") == "result")
            {
                if (Str(o, "credential_expires_at") is { } ce && DateTimeOffset.TryParse(ce, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var c))
                    credExpires = c;
                // Classified by pattern only; the text itself is never kept.
                if (o["is_error"] is JsonValue ie && ie.TryGetValue<bool>(out var isErr) && isErr && Str(o, "result") is { } text && SignInText().IsMatch(text))
                    signInProblem = true;
                if (Str(o, "result") is { } t2 && found is null && SignInText().IsMatch(t2) && t2.Length < 400) signInProblem = true;
            }
        }
        if (found is not null) return found with { CredentialExpiresAt = credExpires };
        if (signInProblem)
            return new UsageReportResult(false, [], "Claude Code isn't signed in, or its sign-in has expired. Open Claude Code (Cursor or a terminal) to renew it.",
                UsageReportOutcome.SignInRequired, null, credExpires);
        return new UsageReportResult(false, [], "Claude Code didn't return a usage report.", UsageReportOutcome.NoReport, null, credExpires);
    }

    private static UsageReportResult FromReport(JsonObject report, DateTimeOffset at)
    {
        if (report["rate_limits"] is not JsonObject rl || rl["limits"] is not JsonArray limits)
            return new UsageReportResult(true, [],
                "Claude Code couldn't read plan usage for this sign-in (it's reported only for claude.ai subscription sign-ins).",
                UsageReportOutcome.NoLimits);
        var windows = new List<UsageWindow>();
        var fp = new List<string>();
        foreach (var n in limits)
        {
            if (n is not JsonObject l) continue;
            var key = KeyFor(l);
            if (key is null || windows.Any(w => w.Key == key)) continue;
            double? pct = JsonNum.TryGet(l["percent"], out var p) ? Math.Clamp(p, 0, 100) : null;
            var rawReset = l["resets_at"] is JsonValue rv && rv.TryGetValue<string>(out var rs) ? rs : null;
            DateTimeOffset? resets = rawReset is not null
                                     && DateTimeOffset.TryParse(rawReset, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var r) ? r
                                     : JsonNum.TryGet(l["resets_at"], out var re) ? DateTimeOffset.FromUnixTimeSeconds((long)re) : null;
            if (pct is null) continue;
            windows.Add(new UsageWindow(key, pct, resets, at, UsageSource.UsageReport, LabelFor(l, key)));
            fp.Add($"{key}={pct?.ToString(CultureInfo.InvariantCulture)}@{rawReset ?? resets?.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture) ?? "-"}");
        }
        return windows.Count == 0
            ? new UsageReportResult(true, [], "Claude Code's usage report contained no plan limits.", UsageReportOutcome.NoLimits)
            : new UsageReportResult(true, windows, null, UsageReportOutcome.Values, string.Join('|', fp));
    }

    /// <summary>Maps report kinds onto the status line's window keys so both sources update the same windows.</summary>
    private static string? KeyFor(JsonObject l)
    {
        var kind = Str(l, "kind");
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
        ((l["scope"] as JsonObject)?["model"] as JsonObject) is { } mo ? Str(mo, "display_name") : null;

    private static string Slug(string s) =>
        new string(s.ToLowerInvariant().Select(c => char.IsLetterOrDigit(c) ? c : '_').ToArray()).Trim('_');

    private static string? Str(JsonObject o, string key) => o[key] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    [GeneratedRegex(@"(?i)not logged in|please run /login|/login|invalid api key|oauth token (has )?expired|authentication[_ ]error|401")]
    private static partial Regex SignInText();
}

/// <summary>
/// When to run the usage report. Plan usage is account-wide (Claude in Cursor, a terminal, the desktop app and the browser
/// all count), so it's checked on a fixed cadence rather than only while Claude Code is busy here.
/// Each run is a local command (no model turn, no tokens) that costs a few seconds of CPU in a child process and makes
/// one request to Anthropic's usage service, which is rate-limited per account and shared with Claude Code itself.
/// Claude Code answers from its saved copy for about a minute, so nothing runs more often than <see cref="MinGap"/>.
/// </summary>
public sealed class UsageRefreshPolicy
{
    /// <summary>Regular cadence.</summary>
    public TimeSpan Interval { get; init; } = TimeSpan.FromMinutes(3);
    /// <summary>
    /// Cadence once a check has succeeded after the last Claude activity on this PC and no StatusDock window is open. The
    /// values can then only change through another device, and each check costs about 3 s of CPU.
    /// </summary>
    public TimeSpan IdleInterval { get; init; } = TimeSpan.FromMinutes(6);
    /// <summary>Usage may still settle for a moment after a turn ends, so a check this soon after it doesn't count as final.</summary>
    public TimeSpan IdleAfter { get; init; } = TimeSpan.FromMinutes(2);
    /// <summary>Cadence while the Windows session is locked (nobody is looking; unlocking refreshes at once).</summary>
    public TimeSpan LockedInterval { get; init; } = TimeSpan.FromMinutes(15);
    /// <summary>Claude Code reuses its last usage response for about a minute (measured 40–90 s); running sooner can't be fresher.</summary>
    public TimeSpan MinGap { get; init; } = TimeSpan.FromSeconds(65);
    /// <summary>Opening the popup or dashboard refreshes values older than this.</summary>
    public TimeSpan OnViewMaxAge { get; init; } = TimeSpan.FromMinutes(2);
    public TimeSpan FirstBackoff { get; init; } = TimeSpan.FromMinutes(1);
    public TimeSpan MaxBackoff { get; init; } = TimeSpan.FromMinutes(15);

    public sealed record Inputs(
        DateTimeOffset Now,
        DateTimeOffset? LastAttemptAt,
        int ConsecutiveFailures,
        DateTimeOffset? DataAt,
        bool UiVisible,
        DateTimeOffset? EarliestResetAt,
        bool Locked = false,
        DateTimeOffset? ManualRequestAt = null,
        DateTimeOffset? LastActivityAt = null);

    /// <summary>The regular cadence for the current situation.</summary>
    public TimeSpan Cadence(Inputs i) => i.Locked ? LockedInterval
        : !i.UiVisible && i.LastActivityAt is { } active && i.DataAt is { } data && data - active > IdleAfter ? IdleInterval
        : Interval;

    /// <summary>Wait after <paramref name="failures"/> consecutive failures: 1, 2, 4, 8, then 15 minutes.</summary>
    public TimeSpan Backoff(int failures) => failures <= 0 ? TimeSpan.Zero
        : TimeSpan.FromTicks(Math.Min(MaxBackoff.Ticks, FirstBackoff.Ticks * (1L << Math.Min(failures - 1, 10))));

    /// <summary>The earliest time another attempt is allowed.</summary>
    public DateTimeOffset EarliestNext(Inputs i)
    {
        // Refresh pressed: one user-initiated attempt after the minimum gap, without waiting out the failure backoff.
        var manual = i.ManualRequestAt is { } m && (i.LastAttemptAt is null || m > i.LastAttemptAt);
        var gap = manual ? MinGap : TimeSpan.FromTicks(Math.Max(MinGap.Ticks, Backoff(i.ConsecutiveFailures).Ticks));
        return i.LastAttemptAt is { } last ? last + gap : DateTimeOffset.MinValue;
    }

    /// <summary>When the next attempt is planned if nothing else happens (for display).</summary>
    public DateTimeOffset NextPlanned(Inputs i)
    {
        var earliest = EarliestNext(i);
        var manual = i.ManualRequestAt is { } m && (i.LastAttemptAt is null || m > i.LastAttemptAt);
        if (manual || i.ConsecutiveFailures > 0 || i.LastAttemptAt is null || i.DataAt is null) return earliest;
        if (i.EarliestResetAt is { } r && i.DataAt < r && r > earliest && r < i.LastAttemptAt.Value + Cadence(i)) return r;
        var periodic = i.LastAttemptAt.Value + Cadence(i);
        return periodic > earliest ? periodic : earliest;
    }

    public bool ShouldRefresh(Inputs i, out string reason)
    {
        reason = "";
        if (i.Now < EarliestNext(i)) return false;
        if (i.ManualRequestAt is { } m && (i.LastAttemptAt is null || m > i.LastAttemptAt)) { reason = "Refresh pressed"; return true; }
        if (i.DataAt is null) { reason = "no data yet"; return true; }
        if (i.EarliestResetAt is { } r && r <= i.Now && i.DataAt < r) { reason = "a usage window reset"; return true; }
        if (i.ConsecutiveFailures > 0) { reason = "retrying"; return true; }
        var age = i.Now - i.DataAt.Value;
        if (i.UiVisible && age > OnViewMaxAge) { reason = "StatusDock is open"; return true; }
        var sinceAttempt = i.LastAttemptAt is { } la ? i.Now - la : TimeSpan.MaxValue;
        if (sinceAttempt >= Cadence(i)) { reason = "scheduled"; return true; }
        return false;
    }
}
