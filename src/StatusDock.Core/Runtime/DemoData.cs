using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using StatusDock.Core.Hrm;
using StatusDock.Core.Sessions;
using StatusDock.Core.Settings;

namespace StatusDock.Core.Runtime;

/// <summary>
/// Predefined, invented data for demo mode (screenshots, walkthroughs). Nothing here is derived from the user.
/// The HRM host uses the reserved <c>.invalid</c> top-level domain, so it can never resolve to a real server.
/// </summary>
public static class DemoData
{
    public const string HrmOrigin = "https://hrm.demo.invalid";
    public const string HrmHost = "hrm.demo.invalid";
    private const string DemoKey = "hrm_demo_notarealkey";

    public static ICredentialStore CreateCredentialStore()
    {
        var store = new InMemoryCredentialStore();
        store.Write(HrmCredentials.Target(HrmOrigin), DemoKey);
        return store;
    }

    /// <summary>Demo settings: a demo settings file if valid, otherwise built-in demo defaults. Always sanitised.</summary>
    public static AppSettings LoadSettings(string demoSettingsPath)
    {
        AppSettings s;
        try
        {
            s = File.Exists(demoSettingsPath)
                ? System.Text.Json.JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(demoSettingsPath), Common.JsonDefaults.Options)
                  ?? Defaults()
                : Defaults();
        }
        catch
        {
            s = Defaults(); // a broken demo file means demo defaults — never production settings
        }
        return Sanitize(s.Normalize());
    }

    public static AppSettings Defaults() => Sanitize(new AppSettings
    {
        TaskbarHintDismissed = true,
        NotificationsEnabled = false,
    }.Normalize());

    /// <summary>Settings that could reach real systems are forced to demo values, whatever a demo file says.</summary>
    public static AppSettings Sanitize(AppSettings s)
    {
        s.HrmOrigin = HrmOrigin;
        s.HrmEnabled = true;
        s.LaunchAtStartup = false;
        s.UpdateFeed = null;
        s.ClaudeExecutableOverride = null;
        s.NotificationsEnabled = false;
        return s;
    }

    public static IReadOnlyList<AgentEntry> Sessions()
    {
        var t = DateTimeOffset.Now;
        return
        [
            new("demo-0001", null, @"C:\Projects\acme-storefront", "interactive", t.AddHours(-3), "acme-storefront-checkout", "busy", null, null),
            new("demo-0002", null, @"C:\Projects\acme-storefront", "interactive", t.AddHours(-2), "acme-storefront-tests", "waiting", null, "permission to run npm test"),
            new("demo-0003", null, @"C:\Projects\billing-api", "interactive", t.AddHours(-5), "billing-api-refactor", "idle", null, null),
            new("demo-0004", null, @"C:\Projects\docs-site", "background", t.AddHours(-1), "docs-site-linkcheck", "busy", null, null),
        ];
    }

    /// <summary>Status-line style rate limits for the usage widgets.</summary>
    public static JsonObject RateLimits()
    {
        var now = DateTimeOffset.UtcNow;
        return new JsonObject
        {
            ["five_hour"] = new JsonObject { ["used_percentage"] = 42, ["resets_at"] = now.AddMinutes(133).ToUnixTimeSeconds() },
            ["seven_day"] = new JsonObject { ["used_percentage"] = 34, ["resets_at"] = now.AddDays(3).ToUnixTimeSeconds() },
        };
    }

    // ------------------------------------------------------------------ HRM responses (company time +05:30)

    private static readonly TimeSpan Offset = TimeSpan.FromHours(5.5);
    private static string Iso(DateTimeOffset t) => t.ToOffset(Offset).ToString("yyyy-MM-dd'T'HH:mm:ss.fffzzz");

    internal static string HrmResponse(string path, DateTimeOffset now)
    {
        var local = now.ToOffset(Offset);
        var firstIn = local.AddMinutes(-(6 * 60 + 40));
        var activeIn = local.AddMinutes(-95);
        return path switch
        {
            "me/status" => $$"""{"status":"IN","lastPunchTime":"{{Iso(activeIn)}}","coveredForWfh":false,"webPunchPrivileged":false}""",
            "attendance" => "[" + string.Join(",", Enumerable.Range(0, 7).Select(i =>
            {
                var day = local.Date.AddDays(-i);
                var today = i == 0;
                return $$"""{"localDate":"{{day:yyyy-MM-dd}}","status":"PRESENT","workedMinutes":{{(today ? 305 : 470 + i * 3)}},"liveWorkedMinutes":{{(today ? 400 : 470 + i * 3)}},"lateMinutes":0,"earlyOutMinutes":0,"firstInAt":"{{Iso(today ? firstIn : new DateTimeOffset(day.AddHours(9.5), Offset))}}","lastOutAt":"{{Iso(today ? activeIn.AddMinutes(-30) : new DateTimeOffset(day.AddHours(18), Offset))}}","activeInAt":{{(today ? $"\"{Iso(activeIn)}\"" : "null")}},"isOnShift":{{(today ? "true" : "false")}}}""";
            })) + "]",
            "attendance/punches" => $$"""[{"localDate":"{{local:yyyy-MM-dd}}","type":"IN","punchedAt":"{{Iso(firstIn)}}","source":"BIOMETRIC","voided":false},{"localDate":"{{local:yyyy-MM-dd}}","type":"OUT","punchedAt":"{{Iso(activeIn.AddMinutes(-30))}}","source":"BIOMETRIC","voided":false},{"localDate":"{{local:yyyy-MM-dd}}","type":"IN","punchedAt":"{{Iso(activeIn)}}","source":"BIOMETRIC","voided":false}]""",
            _ => throw new DemoIsolationException("Unknown demo HRM endpoint."),
        };
    }
}

/// <summary>
/// The only HTTP handler demo mode uses. It has no inner handler and no network access: it answers the demo HRM host
/// from <see cref="DemoData"/> and refuses everything else, so a demo can never reach a real server.
/// </summary>
public sealed class DemoHttpHandler : HttpMessageHandler
{
    /// <summary>Every request this handler was asked to send (for tests and diagnostics).</summary>
    public List<Uri> Requests { get; } = [];

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var uri = request.RequestUri ?? throw new DemoIsolationException("Demo mode blocked a request without an address.");
        lock (Requests) Requests.Add(uri);
        if (!uri.Host.Equals(DemoData.HrmHost, StringComparison.OrdinalIgnoreCase) || request.Method != HttpMethod.Get)
            throw new DemoIsolationException($"Demo mode blocked a request to {uri.Host}; only demo data is available.");
        var path = uri.AbsolutePath.TrimStart('/');
        if (!path.StartsWith("api/v1/", StringComparison.Ordinal))
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        var json = DemoData.HrmResponse(path["api/v1/".Length..], DateTimeOffset.Now);
        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") });
    }
}
