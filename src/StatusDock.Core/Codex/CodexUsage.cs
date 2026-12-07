using System.Text.Json;

namespace StatusDock.Core.Codex;

public sealed record CodexQuota(string LimitId, string? Name, int Minutes, double Used, DateTimeOffset? Reset, DateTimeOffset Observed)
{
    public bool IsStale(DateTimeOffset now) =>
        now - Observed >= TimeSpan.FromMinutes(12) || Reset <= now;
}

public sealed record CodexUsage(DateTimeOffset Observed, CodexQuota[] Windows, string? Credits, int? ResetCredits)
{
    public CodexQuota? AccountWindow(int minutes) =>
        Windows.FirstOrDefault(w => w.LimitId == "codex" && w.Minutes == minutes);

    public static CodexUsage? Read(JsonElement payload, DateTimeOffset observed, CodexUsage? previous = null)
    {
        var limits = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        var single = payload.Field("rateLimits");
        if (single.ValueKind == JsonValueKind.Object)
            limits[single.Field("limitId").String() ?? "codex"] = single;
        var map = payload.Field("rateLimitsByLimitId");
        if (map.ValueKind == JsonValueKind.Object)
            foreach (var entry in map.EnumerateObject())
                if (entry.Value.ValueKind == JsonValueKind.Object)
                    limits[entry.Value.Field("limitId").String() ?? entry.Name] = entry.Value;
        if (limits.Count == 0) return null;

        // A full read (no previous) replaces everything. An update notification is sparse: it only replaces the
        // windows it reports, and null metadata never clears a previously observed value.
        var windows = previous?.Windows.ToList() ?? [];
        var reported = new List<CodexQuota>();
        var credits = previous?.Credits;
        foreach (var (id, limit) in limits)
        {
            var name = limit.Field("limitName").String() ?? windows.FirstOrDefault(w => w.LimitId == id)?.Name;
            foreach (var slot in new[] { "primary", "secondary" })
            {
                var window = limit.Field(slot);
                var duration = window.Field("windowDurationMins");
                var used = window.Field("usedPercent");
                if (duration.ValueKind != JsonValueKind.Number || !duration.TryGetInt32(out var minutes) || minutes <= 0 ||
                    used.ValueKind != JsonValueKind.Number || !used.TryGetDouble(out var percent) ||
                    !double.IsFinite(percent) || percent < 0)
                    continue;
                var reset = window.Field("resetsAt");
                DateTimeOffset? resetAt = reset.ValueKind == JsonValueKind.Number && reset.TryGetInt64(out var unix) &&
                    unix is >= 0 and <= 253402300799 ? DateTimeOffset.FromUnixTimeSeconds(unix) : null;
                if (!reported.Any(w => w.LimitId == id && w.Minutes == minutes))
                    reported.Add(new(id, name, minutes, percent, resetAt, observed));
            }

            var credit = limit.Field("credits");
            if (id == "codex" && credit.ValueKind == JsonValueKind.Object)
                credits = credit.Field("unlimited").ValueKind == JsonValueKind.True ? "Unlimited"
                    : credit.Field("balance").String() ?? credits;
        }
        windows.RemoveAll(w => reported.Any(r => r.LimitId == w.LimitId && r.Minutes == w.Minutes));
        windows.AddRange(reported);
        if (windows.Count == 0) return null;

        var count = payload.Field("rateLimitResetCredits").Field("availableCount");
        return new(observed, [.. windows], credits, count.ValueKind == JsonValueKind.Number &&
            count.TryGetInt32(out var available) && available >= 0 ? available : previous?.ResetCredits);
    }
}

public static class CodexJson
{
    public static JsonElement Field(this JsonElement value, string name) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out var field) ? field : default;

    public static string? String(this JsonElement value) =>
        value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}

