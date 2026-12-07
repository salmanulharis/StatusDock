using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace StatusDock.Core.Ipc;

/// <summary>
/// Wire protocol between statusdock-bridge.exe (invoked by Claude Code hooks / statusLine)
/// and the StatusDock app. Shared by both projects (the bridge links this file).
///
/// Privacy: only allowlisted metadata ever leaves the bridge process. Prompts, tool inputs,
/// tool outputs, assistant messages and task descriptions are dropped before sending.
/// </summary>
public static class BridgeProtocol
{
    public const int Version = 1;
    public const string KindHook = "hook";
    public const string KindStatusLine = "statusline";
    public const string KindCodexHook = "codex-hook";

    public static JsonObject FilterCodexHook(JsonObject payload)
    {
        var result = new JsonObject();
        foreach (var field in new[] { "session_id", "hook_event_name", "turn_id", "tool_use_id", "tool_name" })
            CopyScalar(payload, result, field, 128);
        return result;
    }

    /// <summary>Per-user pipe name. The pipe is additionally created with CurrentUserOnly.</summary>
    public static string PipeName(string userSid)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(userSid ?? "unknown"));
        return "StatusDock.Bridge." + Convert.ToHexString(hash, 0, 8);
    }

    private static readonly string[] HookScalarFields =
    [
        "session_id", "hook_event_name", "cwd", "permission_mode", "agent_id", "agent_type",
        "source", "reason", "error", "notification_type", "tool_name", "is_interrupt",
        "task_id", "stop_hook_active", "duration_ms",
    ];

    /// <summary>Reduce a hook payload to the allowlisted metadata fields.</summary>
    public static JsonObject FilterHook(JsonObject p)
    {
        var o = new JsonObject();
        foreach (var f in HookScalarFields) CopyScalar(p, o, f, f == "cwd" ? 1024 : 128);

        // model may be a string or { id, display_name }
        if (p["model"] is JsonValue mv && mv.TryGetValue<string>(out var ms)) o["model"] = Trim(ms, 128);
        else if (p["model"] is JsonObject mo) CopyModel(mo, o);

        if (p["background_tasks"] is JsonArray bt)
        {
            var arr = new JsonArray();
            foreach (var item in bt)
            {
                var t = new JsonObject();
                if (item is JsonObject bo)
                {
                    CopyScalar(bo, t, "status", 32);
                    CopyScalar(bo, t, "type", 32);
                    CopyScalar(bo, t, "id", 64);
                }
                arr.Add((JsonNode)t);
                if (arr.Count >= 50) break;
            }
            o["background_tasks"] = arr;
        }
        return o;
    }

    /// <summary>Reduce a statusLine payload to allowlisted numeric/identity fields.</summary>
    public static JsonObject FilterStatusLine(JsonObject p)
    {
        var o = new JsonObject();
        CopyScalar(p, o, "session_id", 128);
        CopyScalar(p, o, "version", 32);
        CopyScalar(p, o, "cwd", 1024);
        CopyScalar(p, o, "exceeds_200k_tokens", 8);
        if (p["model"] is JsonObject mo) CopyModel(mo, o);

        if (p["workspace"] is JsonObject ws)
        {
            var w = new JsonObject();
            CopyScalar(ws, w, "project_dir", 1024);
            CopyScalar(ws, w, "current_dir", 1024);
            CopyScalar(ws, w, "git_worktree", 1024);
            o["workspace"] = w;
        }

        if (p["rate_limits"] is JsonObject rl)
        {
            var r = new JsonObject();
            foreach (var (key, value) in rl)
            {
                if (value is not JsonObject win || key.Length > 64) continue;
                var w = new JsonObject();
                foreach (var (k, v) in win)
                {
                    if (Common.JsonNum.TryGet(v, out var d)) w[k] = d;
                    else if (k == "period" && v is JsonValue pv && pv.TryGetValue<string>(out var ps)) w[k] = Trim(ps, 16);
                }
                r[key] = w;
            }
            o["rate_limits"] = r;
        }

        if (p["context_window"] is JsonObject cw)
        {
            var c = new JsonObject();
            foreach (var f in new[] { "used_percentage", "remaining_percentage", "context_window_size", "total_input_tokens", "total_output_tokens" })
                CopyNumber(cw, c, f);
            o["context_window"] = c;
        }

        if (p["cost"] is JsonObject cost)
        {
            var c = new JsonObject();
            foreach (var f in new[] { "total_cost_usd", "total_duration_ms", "total_api_duration_ms", "total_lines_added", "total_lines_removed" })
                CopyNumber(cost, c, f);
            o["cost"] = c;
        }
        return o;
    }

    public static JsonObject Envelope(string kind, JsonObject data, int? claudePid, long? claudePidStartFileTime) => new()
    {
        ["v"] = Version,
        ["kind"] = kind,
        ["ts"] = DateTimeOffset.UtcNow.ToString("O"),
        ["pid"] = claudePid,
        ["pidStart"] = claudePidStartFileTime,
        ["data"] = data,
    };

    private static void CopyModel(JsonObject mo, JsonObject o)
    {
        var m = new JsonObject();
        CopyScalar(mo, m, "id", 128);
        CopyScalar(mo, m, "display_name", 128);
        o["model"] = m;
    }

    private static void CopyScalar(JsonObject src, JsonObject dst, string field, int maxLen)
    {
        if (src[field] is not JsonValue v) return;
        if (v.TryGetValue<string>(out var s)) dst[field] = Trim(s, maxLen);
        else if (v.TryGetValue<bool>(out var b)) dst[field] = b;
        else if (Common.JsonNum.TryGet(v, out var d)) dst[field] = d;
    }

    private static void CopyNumber(JsonObject src, JsonObject dst, string field)
    {
        if (Common.JsonNum.TryGet(src[field], out var d)) dst[field] = d;
    }

    private static string Trim(string s, int max) => s.Length <= max ? s : s[..max];
}
