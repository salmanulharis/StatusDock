using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using StatusDock.Core.Codex;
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

    /// <summary>Demo scenarios for screenshots and UI checks (<c>--demo-scenario</c>).</summary>
    public static readonly string[] Scenarios = ["default", "punched-out", "busy", "empty"];

    /// <summary>default: on shift, moderate usage · punched-out · busy: high usage, many running · empty: no data, nothing running.</summary>
    public static string Scenario { get; set; } = "default";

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
        s.CodexUsageEnabled = true;      // shown from invented data below; the demo never starts Codex
        s.CodexSessionsEnabled = true;
        return s;
    }

    public static IReadOnlyList<AgentEntry> Sessions()
    {
        var t = DateTimeOffset.Now;
        if (Scenario == "empty")
            return [new("demo-0003", null, @"C:\Projects\billing-api", "interactive", t.AddHours(-5), "billing-api-refactor", "idle", null, null)];
        if (Scenario == "busy")
            return
            [
                new("demo-0001", null, @"C:\Projects\acme-storefront", "interactive", t.AddHours(-3), "acme-storefront-checkout", "busy", null, null),
                new("demo-0005", null, @"C:\Projects\billing-api", "interactive", t.AddHours(-2), "billing-api-migrations", "busy", null, null),
                new("demo-0006", null, @"C:\Projects\docs-site", "interactive", t.AddHours(-1), "docs-site-search", "busy", null, null),
                new("demo-0002", null, @"C:\Projects\acme-storefront", "interactive", t.AddHours(-2), "acme-storefront-tests", "waiting", null, "permission to run npm test"),
            ];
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
        if (Scenario == "empty") return new JsonObject();
        var busy = Scenario == "busy";
        return new JsonObject
        {
            ["five_hour"] = new JsonObject { ["used_percentage"] = busy ? 88 : 42, ["resets_at"] = now.AddMinutes(133).ToUnixTimeSeconds() },
            ["seven_day"] = new JsonObject { ["used_percentage"] = busy ? 92 : 34, ["resets_at"] = now.AddDays(3).ToUnixTimeSeconds() },
        };
    }

    /// <summary>Codex quotas as the App Server would report them (null in the "empty" scenario).</summary>
    public static CodexUsage? CodexUsage(DateTimeOffset now)
    {
        if (Scenario == "empty") return null;
        var busy = Scenario == "busy";
        return new CodexUsage(now,
        [
            new CodexQuota("codex", null, 300, busy ? 64 : 12, now.AddMinutes(171), now),
            new CodexQuota("codex", null, 10080, busy ? 81 : 18, now.AddDays(4).AddHours(2), now),
        ], "0", 2);
    }

    /// <summary>Open Codex chats: one running in the default scenario, two in "busy", none running in "empty".</summary>
    public static IReadOnlyList<CodexSession> CodexSessions(DateTimeOffset now)
    {
        static ProjectIdentity P(string name) => new(@"c:\projects\" + name, name, @"C:\Projects\" + name, false);
        var running = Scenario switch { "busy" => 2, "empty" => 0, _ => 1 };
        var list = new List<CodexSession>();
        if (running >= 1) list.Add(new("demo-cx-01", P("acme-storefront"), CodexActivity.Running, now.AddMinutes(-2), now, false));
        if (running >= 2) list.Add(new("demo-cx-02", P("mobile-app"), CodexActivity.Running, now.AddMinutes(-6), now, false));
        list.Add(new("demo-cx-03", P("billing-api"), CodexActivity.Responded, now.AddMinutes(-25), now.AddMinutes(-25), false));
        return list;
    }

    // ------------------------------------------------------------------ HRM responses (company time +05:30)

    private static readonly TimeSpan Offset = TimeSpan.FromHours(5.5);
    private static string Iso(DateTimeOffset t) => t.ToOffset(Offset).ToString("yyyy-MM-dd'T'HH:mm:ss.fffzzz");

    internal static string HrmResponse(string path, DateTimeOffset now)
    {
        var local = now.ToOffset(Offset);
        var firstIn = local.AddMinutes(-(6 * 60 + 40));
        var activeIn = local.AddMinutes(-95);
        if (Scenario == "punched-out") return PunchedOutResponse(path, local, firstIn, activeIn.AddMinutes(-30));
        if (Scenario == "empty") return path switch
        {
            "me/status" => $$"""{"status":"OUT","lastPunchTime":"{{Iso(local.AddDays(-1).AddHours(-4))}}","coveredForWfh":false,"webPunchPrivileged":false}""",
            "attendance" => "[]",
            "attendance/punches" => "[]",
            _ => throw new DemoIsolationException("Unknown demo HRM endpoint."),
        };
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

    private static string PunchedOutResponse(string path, DateTimeOffset local, DateTimeOffset firstIn, DateTimeOffset lastOut) => path switch
    {
        "me/status" => $$"""{"status":"OUT","lastPunchTime":"{{Iso(lastOut)}}","coveredForWfh":false,"webPunchPrivileged":false}""",
        "attendance" => $$"""[{"localDate":"{{local:yyyy-MM-dd}}","status":"PRESENT","workedMinutes":305,"liveWorkedMinutes":305,"lateMinutes":0,"earlyOutMinutes":0,"firstInAt":"{{Iso(firstIn)}}","lastOutAt":"{{Iso(lastOut)}}","activeInAt":null,"isOnShift":false}]""",
        "attendance/punches" => $$"""[{"localDate":"{{local:yyyy-MM-dd}}","type":"IN","punchedAt":"{{Iso(firstIn)}}","source":"BIOMETRIC","voided":false},{"localDate":"{{local:yyyy-MM-dd}}","type":"OUT","punchedAt":"{{Iso(lastOut)}}","source":"BIOMETRIC","voided":false}]""",
        _ => throw new DemoIsolationException("Unknown demo HRM endpoint."),
    };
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
