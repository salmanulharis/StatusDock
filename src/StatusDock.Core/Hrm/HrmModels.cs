using System.Globalization;
using System.Text.Json.Nodes;

namespace StatusDock.Core.Hrm;

/// <summary>GET /api/v1/me/status (scope attendance.read).</summary>
public sealed record HrmPunchStatus(bool IsIn, DateTimeOffset? LastPunchTime)
{
    public static HrmPunchStatus Parse(JsonNode? node)
    {
        var o = Unwrap(node) as JsonObject ?? throw new FormatException("Unexpected /me/status response");
        var status = Str(o, "status") ?? Str(o, "punchStatus");
        return new HrmPunchStatus(string.Equals(status, "IN", StringComparison.OrdinalIgnoreCase), Time(o, "lastPunchTime"));
    }

    internal static JsonNode? Unwrap(JsonNode? n) =>
        n is JsonObject o && o["data"] is JsonNode d && o.Count <= 3 ? d : n;

    internal static string? Str(JsonObject o, string k) => o[k] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    internal static int? Int(JsonObject o, string k) => Common.JsonNum.TryGet(o[k], out var d) ? (int)Math.Round(d) : null;

    internal static bool? Bool(JsonObject o, string k) => o[k] is JsonValue v && v.TryGetValue<bool>(out var b) ? b : null;

    internal static DateTimeOffset? Time(JsonObject o, string k) =>
        Str(o, k) is { } s && DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.None, out var t) ? t : null;
}

/// <summary>One day from GET /api/v1/attendance (scope attendance.read). Times are company-local with offset.</summary>
public sealed record HrmAttendanceDay(
    DateOnly LocalDate,
    string? Status,
    int WorkedMinutes,
    int? LiveWorkedMinutes,
    int? LateMinutes,
    int? EarlyOutMinutes,
    DateTimeOffset? FirstInAt,
    DateTimeOffset? LastOutAt,
    DateTimeOffset? ActiveInAt,
    bool IsOnShift)
{
    public static IReadOnlyList<HrmAttendanceDay> ParseList(JsonNode? node)
    {
        node = HrmPunchStatus.Unwrap(node);
        JsonArray? arr = node switch
        {
            JsonArray a => a,
            JsonObject o when o["items"] is JsonArray a => a,
            JsonObject o when o["days"] is JsonArray a => a,
            JsonObject o when o["data"] is JsonArray a => a,
            _ => null,
        };
        if (arr is null && node is JsonObject single && single["localDate"] is not null)
            arr = [single.DeepClone()];
        if (arr is null) throw new FormatException("Unexpected /attendance response");
        var list = new List<HrmAttendanceDay>();
        foreach (var n in arr)
            if (n is JsonObject o && TryParse(o, out var d)) list.Add(d);
        return list.OrderBy(d => d.LocalDate).ToList();
    }

    private static bool TryParse(JsonObject o, out HrmAttendanceDay day)
    {
        day = null!;
        if (!DateOnly.TryParseExact(HrmPunchStatus.Str(o, "localDate") ?? "", "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
            return false;
        day = new HrmAttendanceDay(date,
            HrmPunchStatus.Str(o, "status"),
            HrmPunchStatus.Int(o, "workedMinutes") ?? 0,
            HrmPunchStatus.Int(o, "liveWorkedMinutes"),
            HrmPunchStatus.Int(o, "lateMinutes"),
            HrmPunchStatus.Int(o, "earlyOutMinutes"),
            HrmPunchStatus.Time(o, "firstInAt"),
            HrmPunchStatus.Time(o, "lastOutAt"),
            HrmPunchStatus.Time(o, "activeInAt"),
            HrmPunchStatus.Bool(o, "isOnShift") ?? false);
        return true;
    }
}

/// <summary>One punch from GET /api/v1/attendance/punches (optional scope attendance.punches.read).</summary>
public sealed record HrmPunch(DateOnly LocalDate, string Type, DateTimeOffset PunchedAt, string? Source, bool Voided)
{
    public static IReadOnlyList<HrmPunch> ParseList(JsonNode? node)
    {
        node = HrmPunchStatus.Unwrap(node);
        var arr = node as JsonArray ?? (node as JsonObject)?["items"] as JsonArray
                  ?? throw new FormatException("Unexpected /attendance/punches response");
        var list = new List<HrmPunch>();
        foreach (var n in arr)
        {
            if (n is not JsonObject o) continue;
            var at = HrmPunchStatus.Time(o, "punchedAt");
            if (at is null) continue;
            DateOnly.TryParseExact(HrmPunchStatus.Str(o, "localDate") ?? "", "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d);
            list.Add(new HrmPunch(d, HrmPunchStatus.Str(o, "type") ?? "?", at.Value, HrmPunchStatus.Str(o, "source"),
                HrmPunchStatus.Bool(o, "voided") ?? false));
        }
        return list.OrderBy(p => p.PunchedAt).ToList();
    }
}

public enum HrmErrorKind { None, NotConfigured, Unauthorized, Forbidden, Network, Server, BadResponse }

public sealed class HrmException(HrmErrorKind kind, string message, Exception? inner = null) : Exception(message, inner)
{
    public HrmErrorKind Kind { get; } = kind;
}
