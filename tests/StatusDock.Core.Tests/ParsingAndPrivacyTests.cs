using System.Text.Json.Nodes;
using StatusDock.Core.Ipc;
using StatusDock.Core.Sessions;

namespace StatusDock.Core.Tests;

public class ParsingAndPrivacyTests
{
    [Fact]
    public void Hook_filter_drops_prompt_tool_io_and_messages()
    {
        var payload = JsonNode.Parse("""
        {
          "session_id": "s1", "hook_event_name": "Stop", "cwd": "C:\\work\\alpha", "transcript_path": "C:\\secret.jsonl",
          "prompt": "SECRET PROMPT", "tool_input": {"command": "SECRET"}, "tool_response": {"stdout": "SECRET"},
          "last_assistant_message": "SECRET", "message": "SECRET", "task_description": "SECRET", "task_subject": "SECRET",
          "tool_name": "Bash", "background_tasks": [{"id": "b1", "status": "running", "description": "SECRET"}],
          "model": {"id": "claude-x", "display_name": "X"}
        }
        """)!.AsObject();
        var filtered = BridgeProtocol.FilterHook(payload).ToJsonString();
        Assert.DoesNotContain("SECRET", filtered);
        Assert.DoesNotContain("transcript", filtered);
        Assert.Contains("\"tool_name\":\"Bash\"", filtered);
        Assert.Contains("running", filtered);
    }

    [Fact]
    public void Statusline_filter_keeps_numbers_and_identity_only()
    {
        var payload = JsonNode.Parse("""
        {
          "session_id": "s1", "transcript_path": "C:\\t.jsonl", "version": "2.1.333",
          "model": {"id": "m", "display_name": "Opus"},
          "workspace": {"current_dir": "C:\\w", "project_dir": "C:\\w", "added_dirs": ["C:\\SECRETDIR"]},
          "rate_limits": {"five_hour": {"used_percentage": 42.5, "resets_at": 1796110000},
                          "seven_day": {"used_percentage": 18, "resets_at": 1796500000, "note": "SECRET"}},
          "context_window": {"used_percentage": 31, "context_window_size": 200000, "current_usage": {"input_tokens": 5}},
          "cost": {"total_cost_usd": 1.25},
          "output_style": {"name": "SECRET-STYLE"}
        }
        """)!.AsObject();
        var f = BridgeProtocol.FilterStatusLine(payload);
        var s = f.ToJsonString();
        Assert.DoesNotContain("SECRET", s);
        Assert.Equal(42.5, f["rate_limits"]!["five_hour"]!["used_percentage"]!.GetValue<double>());
        Assert.Equal(1796500000d, f["rate_limits"]!["seven_day"]!["resets_at"]!.GetValue<double>());
        Assert.Equal(31d, f["context_window"]!["used_percentage"]!.GetValue<double>());
    }

    [Fact]
    public void Pipe_name_is_stable_and_user_specific()
    {
        Assert.Equal(BridgeProtocol.PipeName("S-1-5-21-1"), BridgeProtocol.PipeName("S-1-5-21-1"));
        Assert.NotEqual(BridgeProtocol.PipeName("S-1-5-21-1"), BridgeProtocol.PipeName("S-1-5-21-2"));
        Assert.StartsWith("StatusDock.Bridge.", BridgeProtocol.PipeName("x"));
    }

    [Fact]
    public void Agents_json_parses_observed_shape_and_tolerates_extra_fields()
    {
        // Shape observed on a real machine with Claude Code 2.1.333 (values anonymised).
        var json = """
        [
          {"pid":20200,"cwd":"c:\\work\\a","kind":"interactive","startedAt":1796099345823,"sessionId":"s-a","name":"a-b2","status":"idle"},
          {"pid":19964,"cwd":"c:\\work\\b","kind":"interactive","startedAt":1796102316174,"sessionId":"s-b","name":"b-a7","status":"busy"},
          {"pid":1,"cwd":"c:\\work\\c","sessionId":"s-c","status":"waiting","waitingFor":{"type":"permission","tool":"Bash"},"future":"x"},
          {"pid":2,"cwd":"c:\\work\\d","sessionId":"s-d","status":"waiting","waitingFor":"input"},
          {"nonsense":true}
        ]
        """;
        var list = AgentEntry.ParseList(json);
        Assert.Equal(4, list.Count);
        Assert.Equal(20200, list[0].Pid);
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(1796099345823), list[0].StartedAt);
        Assert.Equal("permission", list[2].WaitingFor);
        Assert.Equal("input", list[3].WaitingFor);
    }

    [Fact]
    public void Agents_json_rejects_non_array()
    {
        Assert.Throws<FormatException>(() => AgentEntry.ParseList("{\"error\":\"x\"}"));
    }

    [Fact]
    public void Hook_message_parses_filtered_payload()
    {
        var data = BridgeProtocol.FilterHook(JsonNode.Parse("""
            {"session_id":"s","hook_event_name":"Notification","notification_type":"permission_prompt","cwd":"C:\\x"}
            """)!.AsObject());
        var m = HookMessage.FromJson(data, DateTimeOffset.UnixEpoch, 5, 6);
        Assert.NotNull(m);
        Assert.Equal("Notification", m!.EventName);
        Assert.Equal("permission_prompt", m.NotificationType);
        Assert.Equal(5, m.Pid);
    }

    [Fact]
    public void Hook_message_without_session_is_rejected()
    {
        Assert.Null(HookMessage.FromJson(new JsonObject { ["hook_event_name"] = "Stop" }, DateTimeOffset.UnixEpoch, null, null));
    }

    [Fact]
    public void Project_resolver_groups_linked_worktrees_under_main_repo()
    {
        using var tmp = new TempDir();
        var main = tmp.Combine("repo");
        Directory.CreateDirectory(Path.Combine(main, ".git", "worktrees", "feature"));
        var wt = tmp.Combine("repo-feature");
        Directory.CreateDirectory(wt);
        File.WriteAllText(Path.Combine(wt, ".git"), $"gitdir: {Path.Combine(main, ".git", "worktrees", "feature")}\n");
        var sub = Path.Combine(main, "src", "deep");
        Directory.CreateDirectory(sub);

        var r = new GitAwareProjectResolver();
        var a = r.Resolve(main);
        var b = r.Resolve(wt);
        var c = r.Resolve(sub);
        Assert.Equal(a.Key, b.Key);
        Assert.Equal(a.Key, c.Key);
        Assert.True(b.IsWorktree);
        Assert.False(a.IsWorktree);
        Assert.Equal("repo", a.Name);
    }

    [Fact]
    public void Project_resolver_handles_non_git_and_missing_dirs()
    {
        var r = new GitAwareProjectResolver();
        var p = r.Resolve(@"Z:\does\not\exist\proj");
        Assert.Equal("proj", p.Name);
        Assert.Equal("Unknown project", r.Resolve(null).Name);
    }
}
