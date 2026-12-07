using System.Text.Json;
using System.Text.Json.Nodes;
using StatusDock.Core.Codex;
using StatusDock.Core.Integration;
using StatusDock.Core.Ipc;
using StatusDock.Core.Sessions;

namespace StatusDock.Core.Tests;

public class CodexTests
{
    [Fact]
    public void Selects_account_windows_by_duration_and_bucket()
    {
        using var json = JsonDocument.Parse("""
            {
              "rateLimits": {"limitId":"codex","primary":{"usedPercent":2,"windowDurationMins":300}},
              "rateLimitsByLimitId": {
                "codex": {
                  "primary":{"usedPercent":67,"windowDurationMins":10080,"resetsAt":1900000000},
                  "secondary":{"usedPercent":12,"windowDurationMins":300},
                  "credits":{"balance":"43.2","hasCredits":true,"unlimited":false}
                },
                "codex_model": {"primary":{"usedPercent":91,"windowDurationMins":300}}
              },
              "rateLimitResetCredits":{"availableCount":2}
            }
            """);
        var time = DateTimeOffset.FromUnixTimeSeconds(1800000000);
        var data = CodexUsage.Read(json.RootElement, time)!;
        Assert.Equal(12, data.AccountWindow(300)!.Used);
        Assert.Equal(67, data.AccountWindow(10080)!.Used);
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1900000000), data.AccountWindow(10080)!.Reset);
        Assert.Equal(91, Assert.Single(data.Windows, w => w.LimitId == "codex_model").Used);
        Assert.Equal("43.2", data.Credits);
        Assert.Equal(2, data.ResetCredits);
    }

    [Fact]
    public void Notification_updates_only_its_bucket_and_does_not_make_others_fresh()
    {
        using var initial = JsonDocument.Parse("""
            {"rateLimits":{"limitId":"codex","secondary":{"usedPercent":14,"windowDurationMins":10080}}}
            """);
        using var notification = JsonDocument.Parse("""
            {"rateLimits":{"limitId":"codex_model","primary":{"usedPercent":41,"windowDurationMins":300}}}
            """);
        var started = DateTimeOffset.UtcNow;
        var updated = started.AddMinutes(15);
        var first = CodexUsage.Read(initial.RootElement, started)!;
        var data = CodexUsage.Read(notification.RootElement, updated, first)!;
        Assert.True(data.AccountWindow(10080)!.IsStale(updated));
        Assert.Null(data.AccountWindow(300));
        Assert.False(Assert.Single(data.Windows, w => w.LimitId == "codex_model").IsStale(updated));
    }

    [Fact]
    public void Reset_reached_and_invalid_windows_do_not_look_fresh()
    {
        using var json = JsonDocument.Parse("""
            {"rateLimits":{"primary":{"usedPercent":0,"windowDurationMins":300,"resetsAt":1500000000},
                 "secondary":{"usedPercent":"unknown","windowDurationMins":10080}}}
            """);
        var now = DateTimeOffset.UtcNow;
        var data = CodexUsage.Read(json.RootElement, now)!;
        Assert.True(data.AccountWindow(300)!.IsStale(now));
        Assert.Null(data.AccountWindow(10080));
    }

    [Fact]
    public void Hook_filter_drops_prompt_paths_and_tool_payloads()
    {
        var input = JsonNode.Parse("""
            {"session_id":"s","hook_event_name":"PermissionRequest","turn_id":"t","tool_use_id":"call",
             "prompt":"secret","tool_input":{"command":"secret"},"transcript_path":"private"}
            """)!.AsObject();
        var filtered = BridgeProtocol.FilterCodexHook(input);
        Assert.Equal(new[] { "session_id", "hook_event_name", "turn_id", "tool_use_id" }, filtered.Select(x => x.Key));
    }

    [Fact]
    public void Hook_preview_detects_edits_and_removal_preserves_other_hooks()
    {
        var directory = Directory.CreateTempSubdirectory("statusdock-codex-test-");
        try
        {
            var file = Path.Combine(directory.FullName, "hooks.json");
            var backup = Path.Combine(directory.FullName, "backup");
            var integration = new CodexHooksIntegration(file, backup, Path.Combine(directory.FullName, "statusdock-bridge.exe"));
            const string original = """
                {"description":"mine","hooks":{"PermissionRequest":[{"matcher":"Bash","hooks":[{"type":"command","command":"existing"}]}]}}
                """;
            File.WriteAllText(file, original);
            var preview = integration.Preview(remove: false);
            Assert.Equal(original, File.ReadAllText(file));
            Assert.False(Directory.Exists(backup));
            File.AppendAllText(file, "\n");
            Assert.False(integration.Apply(preview).Success);
            var result = integration.Apply(integration.Preview(remove: false));
            Assert.True(result.Success);
            Assert.Equal(original + "\n", File.ReadAllText(result.BackupPath!));
            Assert.Empty(integration.Preview(remove: false).Changes);
            Assert.True(integration.Apply(integration.Preview(remove: true)).Success);
            Assert.True(JsonNode.DeepEquals(JsonNode.Parse(original), JsonNode.Parse(File.ReadAllText(file))));
        }
        finally { directory.Delete(recursive: true); }
    }
    [Fact]
    public void Sparse_notification_keeps_unreported_windows_and_credits()
    {
        using var initial = JsonDocument.Parse("""
            {"rateLimits":{"limitId":"codex","limitName":"Codex",
              "primary":{"usedPercent":40,"windowDurationMins":300},"secondary":{"usedPercent":14,"windowDurationMins":10080},
              "credits":{"balance":"12.5","hasCredits":true,"unlimited":false}},
             "rateLimitResetCredits":{"availableCount":1}}
            """);
        using var update = JsonDocument.Parse("""
            {"rateLimits":{"limitId":"codex","primary":{"usedPercent":55,"windowDurationMins":300},"secondary":null,"credits":null}}
            """);
        var t0 = DateTimeOffset.UtcNow;
        var first = CodexUsage.Read(initial.RootElement, t0)!;
        var merged = CodexUsage.Read(update.RootElement, t0.AddMinutes(1), first)!;
        Assert.Equal(55, merged.AccountWindow(300)!.Used);
        Assert.Equal(14, merged.AccountWindow(10080)!.Used);        // not reported: kept, with its own observation time
        Assert.Equal(t0, merged.AccountWindow(10080)!.Observed);
        Assert.Equal("Codex", merged.AccountWindow(300)!.Name);     // null name does not clear
        Assert.Equal("12.5", merged.Credits);                       // null credits do not clear
        Assert.Equal(1, merged.ResetCredits);
        Assert.Equal(2, merged.Windows.Length);
    }

    [Fact]
    public void Full_read_replaces_windows_that_disappeared()
    {
        using var json = JsonDocument.Parse("""{"rateLimits":{"limitId":"codex","primary":{"usedPercent":3,"windowDurationMins":300}}}""");
        var data = CodexUsage.Read(json.RootElement, DateTimeOffset.UtcNow)!;
        Assert.Single(data.Windows);
        Assert.Null(data.Credits);
    }

    private const string Id = "01a24f34-4959-7430-a196-e97e6bd371dc";

    private sealed class FixedResolver : IProjectResolver
    {
        public ProjectIdentity Resolve(string? cwd) => new(cwd?.ToLowerInvariant() ?? "(unknown)", "statusdock", cwd ?? "", false);
    }

    private static string Line(string time, string type, string payload) =>
        $$"""{"timestamp":"{{time}}","type":"{{type}}","payload":{{payload}}}""" + "\n";

    private static string Meta(string id = Id, string source = "\"vscode\"") =>
        Line("2026-12-07T06:00:00.000Z", "session_meta",
            $$$"""{"id":"{{{id}}}","cwd":"c:\\work\\statusdock","source":{{{source}}},"base_instructions":{"text":"x"}}""");

    private static string Event(string time, string kind, string turn) =>
        Line(time, "event_msg", $$"""{"type":"{{kind}}","turn_id":"{{turn}}"}""");

    [Fact]
    public void Rollout_reader_tracks_turn_lifecycle_incrementally()
    {
        var file = Path.GetTempFileName();
        try
        {
            File.WriteAllText(file, Meta());
            var reader = new CodexRolloutReader(file);
            reader.Read(Id, new FixedResolver());
            Assert.True(reader.CaughtUp);
            Assert.Equal(CodexActivity.Idle, reader.Session!.State);
            Assert.False(reader.Session.IsSubagent);
            Assert.Equal(@"c:\work\statusdock", reader.Session.Project.Path);

            File.AppendAllText(file, Event("2026-12-07T06:01:00.000Z", "task_started", "t1"));
            reader.Read(Id, new FixedResolver());
            Assert.Equal(CodexActivity.Running, reader.Session!.State);
            Assert.Equal("t1", reader.Turn);

            // Model output is not parsed, but it counts as activity.
            File.AppendAllText(file, Line("2026-12-07T06:01:30.000Z", "response_item", """{"type":"message","content":"secret"}"""));
            reader.Read(Id, new FixedResolver());
            Assert.Equal(DateTimeOffset.Parse("2026-12-07T06:01:30Z"), reader.Session!.LastActivity);
            Assert.Equal(DateTimeOffset.Parse("2026-12-07T06:01:00Z"), reader.Session.StateAt);

            // A record still being written is left for the next poll.
            File.AppendAllText(file, """{"timestamp":"2026-12-07T06:02:00.000Z","type":"event_msg","payload":{"type":"task_comp""");
            reader.Read(Id, new FixedResolver());
            Assert.Equal(CodexActivity.Running, reader.Session!.State);
            File.AppendAllText(file, """lete","turn_id":"t1"}}""" + "\n");
            reader.Read(Id, new FixedResolver());
            Assert.Equal(CodexActivity.Responded, reader.Session!.State);

            File.AppendAllText(file, Event("2026-12-07T06:03:00.000Z", "task_started", "t2"));
            File.AppendAllText(file, Event("2026-12-07T06:03:05.000Z", "task_complete", "t1")); // late record of an older turn
            File.AppendAllText(file, Event("2026-12-07T06:03:10.000Z", "turn_aborted", "t2"));
            reader.Read(Id, new FixedResolver());
            Assert.Equal(CodexActivity.Interrupted, reader.Session!.State);
            Assert.Equal(DateTimeOffset.Parse("2026-12-07T06:03:10Z"), reader.Session.StateAt);
        }
        finally { File.Delete(file); }
    }

    [Fact]
    public void Rollout_reader_reads_a_long_thread_in_one_poll_and_flags_subagents()
    {
        var file = Path.GetTempFileName();
        try
        {
            var filler = Line("2026-12-07T06:00:01.000Z", "response_item", "{\"text\":\"" + new string('x', 4000) + "\"}");
            using (var writer = new StreamWriter(file))
            {
                writer.Write(Meta(source: """{"subagent":{"thread_spawn":{"parent_thread_id":"p"}}}"""));
                writer.Write(Event("2026-12-07T06:00:01.000Z", "task_started", "t1"));
                for (var i = 0; i < 1500; i++) writer.Write(filler); // ~6 MB
                writer.Write(new string('y', CodexRolloutReader.ChunkBytes + 10) + "\n"); // oversized record is skipped
                writer.Write(Event("2026-12-07T06:09:00.000Z", "task_complete", "t1"));
            }
            var reader = new CodexRolloutReader(file);
            reader.Read(Id, new FixedResolver());
            Assert.True(reader.CaughtUp);
            Assert.True(reader.Session!.IsSubagent);
            Assert.Equal(CodexActivity.Responded, reader.Session.State);
        }
        finally { File.Delete(file); }
    }

    [Fact]
    public void Rollout_reader_ignores_metadata_of_another_thread()
    {
        var file = Path.GetTempFileName();
        try
        {
            File.WriteAllText(file, Meta(id: "11111111-1111-1111-1111-111111111111"));
            var reader = new CodexRolloutReader(file);
            reader.Read(Id, new FixedResolver());
            Assert.Null(reader.Session);
        }
        finally { File.Delete(file); }
    }

    private static readonly DateTimeOffset T = DateTimeOffset.Parse("2026-12-07T06:00:00Z");
    private static CodexSession Running(DateTimeOffset lastActivity) =>
        new(Id, new("k", "n", "p", false), CodexActivity.Running, T, lastActivity, false);

    [Fact]
    public void Approval_request_shows_waiting_until_answered()
    {
        var request = new CodexApproval(T.AddSeconds(10), "t1", null, "Bash", true);
        var merged = CodexApprovals.Merge(null, "PermissionRequest", request);
        Assert.Equal(CodexActivity.Waiting, CodexApprovals.Apply(Running(T.AddSeconds(9)), "t1", merged).State);
        // Another turn, or a request from before this turn started, does not count.
        Assert.Equal(CodexActivity.Running, CodexApprovals.Apply(Running(T.AddSeconds(9)), "t2", merged).State);
        Assert.Equal(CodexActivity.Running, CodexApprovals.Apply(Running(T) with { StateAt = T.AddSeconds(11) }, "t1", merged).State);
        // The rollout moving again (tool output or a denial) answers it, even without a PostToolUse hook.
        Assert.Equal(CodexActivity.Running, CodexApprovals.Apply(Running(T.AddSeconds(12)), "t1", merged).State);
        // A finished turn is never shown as waiting.
        Assert.Equal(CodexActivity.Responded,
            CodexApprovals.Apply(Running(T.AddSeconds(9)) with { State = CodexActivity.Responded }, "t1", merged).State);
    }

    [Fact]
    public void PostToolUse_answers_only_the_matching_tool_and_order_follows_timestamps()
    {
        var request = new CodexApproval(T.AddSeconds(10), "t1", null, "Bash", true);
        var other = CodexApprovals.Merge(request, "PostToolUse", new(T.AddSeconds(11), "t1", "call-2", "apply_patch", false));
        Assert.Same(request, other);
        var done = CodexApprovals.Merge(request, "PostToolUse", new(T.AddSeconds(12), "t1", "call-1", "Bash", false))!;
        Assert.False(done.Pending);
        var late = CodexApprovals.Merge(done, "PermissionRequest", new(T.AddSeconds(11), "t1", null, "Bash", true));
        Assert.Same(done, late);
        Assert.Same(done, CodexApprovals.Merge(done, "Stop", new(T.AddSeconds(20), "t1", null, null, false)));
    }

    [Fact]
    public void Hooks_install_only_background_approval_events_and_repair_older_entries()
    {
        var directory = Directory.CreateTempSubdirectory("statusdock-codex-test-");
        try
        {
            var file = Path.Combine(directory.FullName, "hooks.json");
            var bridge = Path.Combine(directory.FullName, "statusdock-bridge.exe");
            var integration = new CodexHooksIntegration(file, Path.Combine(directory.FullName, "backup"), bridge);
            Assert.True(integration.Apply(integration.Preview(remove: false)).Success);
            var hooks = JsonNode.Parse(File.ReadAllText(file))!["hooks"]!.AsObject();
            Assert.Equal(CodexApprovals.InstalledEvents, hooks.Select(h => h.Key));
            var handler = hooks["PermissionRequest"]![0]!["hooks"]![0]!;
            Assert.True(handler["async"]!.GetValue<bool>());
            var command = handler["command"]!.GetValue<string>();

            // An older draft's synchronous handler under extra events is updated or removed on repair.
            var legacy = new JsonObject { ["hooks"] = new JsonArray(new JsonObject
                { ["type"] = "command", ["command"] = command, ["timeout"] = 2, ["statusMessage"] = "StatusDock session monitoring" }) };
            hooks["PreModelRequest"] = new JsonArray(legacy.DeepClone());
            hooks["PostToolUse"] = new JsonArray(legacy.DeepClone(),
                new JsonObject { ["hooks"] = new JsonArray(new JsonObject { ["type"] = "command", ["command"] = "mine" }) });
            File.WriteAllText(file, new JsonObject { ["hooks"] = hooks.DeepClone() }.ToJsonString());
            var repair = integration.Preview(remove: false);
            Assert.Contains("Remove StatusDock from PreModelRequest", repair.Changes);
            Assert.Contains("Update StatusDock in PostToolUse", repair.Changes);
            Assert.True(integration.Apply(repair).Success);
            Assert.Empty(integration.Preview(remove: false).Changes);
            var repaired = JsonNode.Parse(File.ReadAllText(file))!["hooks"]!.AsObject();
            Assert.False(repaired.ContainsKey("PreModelRequest"));
            Assert.Equal(2, repaired["PostToolUse"]!.AsArray().Count); // the user's own hook is untouched

            Assert.True(integration.Apply(integration.Preview(remove: true)).Success);
            var removed = JsonNode.Parse(File.ReadAllText(file))!["hooks"]!.AsObject();
            Assert.Equal(["PostToolUse"], removed.Select(h => h.Key));
            Assert.Equal("mine", removed["PostToolUse"]![0]!["hooks"]![0]!["command"]!.GetValue<string>());
        }
        finally { directory.Delete(recursive: true); }
    }
}
