using System.Globalization;
using System.Text;
using System.Text.Json;
using StatusDock.Core.Sessions;

namespace StatusDock.Core.Codex;

public enum CodexActivity { Unknown, Idle, Running, Waiting, Responded, Interrupted }

public sealed record CodexSession(string Id, ProjectIdentity Project, CodexActivity State,
    DateTimeOffset StateAt, DateTimeOffset LastActivity, bool IsSubagent);

/// <summary>Latest approval-related hook signal for one thread (metadata only).</summary>
public sealed record CodexApproval(DateTimeOffset At, string? Turn, string? ToolId, string? ToolName, bool Pending);

public static class CodexApprovals
{
    /// <summary>Hook events StatusDock installs. Both run asynchronously, so Codex never waits for them.</summary>
    public static readonly string[] InstalledEvents = ["PermissionRequest", "PostToolUse"];

    /// <summary>Rollout activity this long after the approval request means the request was answered.</summary>
    public static readonly TimeSpan AnsweredAfter = TimeSpan.FromSeconds(1);

    /// <summary>Folds a hook signal into the previous one. Returns null for events that carry no approval meaning.</summary>
    public static CodexApproval? Merge(CodexApproval? previous, string eventName, CodexApproval signal)
    {
        if (eventName is not ("PermissionRequest" or "PostToolUse")) return previous;
        if (previous is null) return signal;
        // Hooks run as separate processes; the bridge timestamp orders them.
        if (previous.At > signal.At) return previous;
        // A different tool finishing (parallel calls) does not answer this request.
        if (eventName == "PostToolUse" && previous.Pending &&
            (previous.ToolId is { } tool ? signal.ToolId != tool : previous.ToolName != signal.ToolName))
            return previous;
        return signal;
    }

    /// <summary>A running turn with an unanswered approval request in the same turn is shown as waiting.</summary>
    public static CodexSession Apply(CodexSession session, string? currentTurn, CodexApproval? approval)
    {
        if (session.State != CodexActivity.Running || approval is not { Pending: true } ||
            approval.At < session.StateAt || (approval.Turn is not null && approval.Turn != currentTurn) ||
            session.LastActivity > approval.At + AnsweredAfter)
            return session;
        return session with { State = CodexActivity.Waiting, StateAt = approval.At,
            LastActivity = session.LastActivity > approval.At ? session.LastActivity : approval.At };
    }
}

/// <summary>
/// Incrementally reads one local rollout file (read-only, shared) and keeps only lifecycle metadata:
/// thread id, working directory, subagent flag, turn start/finish/abort and record timestamps.
/// Message text, tool input and output are never retained.
/// </summary>
public sealed class CodexRolloutReader(string path)
{
    public const int ChunkBytes = 1024 * 1024;
    /// <summary>Bytes processed per <see cref="Read"/> call, so the first read of a long thread finishes in one poll.</summary>
    public const int BudgetBytes = 64 * 1024 * 1024;

    private static readonly byte[] TimestampPrefix = "{\"timestamp\":\""u8.ToArray();
    private static readonly byte[] TypeKey = "\"type\":\""u8.ToArray();
    private static readonly byte[] EventMsg = "\"type\":\"event_msg\""u8.ToArray();
    private static readonly byte[] SessionMeta = "\"type\":\"session_meta\""u8.ToArray();
    private static readonly byte[] ResponseItem = "\"type\":\"response_item\""u8.ToArray();

    private long _offset;
    private bool _discardPartial;

    public string Path => path;
    public string? Turn { get; private set; }
    public bool CaughtUp { get; private set; }
    public CodexSession? Session { get; private set; }

    public void Read(string id, IProjectResolver resolver)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete, 4096, FileOptions.SequentialScan);
        if (stream.Length < _offset)
        {
            _offset = 0;
            Session = null;
            Turn = null;
            _discardPartial = false;
        }
        if (stream.Length == _offset)
        {
            CaughtUp = true; // the common case on every poll: nothing new, no allocation
            return;
        }
        var buffer = System.Buffers.ArrayPool<byte>.Shared.Rent(ChunkBytes);
        try { ReadNew(stream, buffer, id, resolver); }
        finally { System.Buffers.ArrayPool<byte>.Shared.Return(buffer); }
    }

    private void ReadNew(FileStream stream, byte[] buffer, string id, IProjectResolver resolver)
    {
        long processed = 0;
        while (_offset < stream.Length && processed < BudgetBytes)
        {
            stream.Position = _offset;
            var unread = stream.Length - _offset;
            var count = stream.ReadAtLeast(buffer.AsSpan(0, ChunkBytes), (int)Math.Min(unread, ChunkBytes), throwOnEndOfStream: false);
            if (count == 0) break;
            var start = 0;
            while (start < count)
            {
                var newline = Array.IndexOf(buffer, (byte)'\n', start, count - start);
                if (newline < 0) break;
                Apply(buffer.AsSpan(start, newline - start), id, resolver);
                start = newline + 1;
            }
            if (start == 0)
            {
                if (count < ChunkBytes) break; // a record still being written: wait for its newline
                // Skip an oversized record without publishing its contents or losing the following record.
                _offset += count;
                processed += count;
                _discardPartial = true;
                continue;
            }
            _offset += start;
            processed += start;
        }
        // Anything left is either a record still being written or work deferred by the budget.
        CaughtUp = processed < BudgetBytes || _offset >= stream.Length;
    }

    private void Apply(ReadOnlySpan<byte> line, string id, IProjectResolver resolver)
    {
        if (_discardPartial)
        {
            _discardPartial = false;
            return;
        }
        var prefix = line[..Math.Min(line.Length, 256)];
        var structured = prefix.IndexOf(EventMsg) >= 0 || prefix.IndexOf(SessionMeta) >= 0 || prefix.IndexOf(TypeKey) < 0;
        if (!structured)
        {
            // Model output and tool results: only their timestamp matters (the turn is moving again).
            if (Session is { } open && prefix.IndexOf(ResponseItem) >= 0 && LeadingTimestamp(prefix) is { } at && at > open.LastActivity)
                Session = open with { LastActivity = at };
            return;
        }
        try
        {
            var reader = new Utf8JsonReader(line);
            using var json = JsonDocument.ParseValue(ref reader);
            var record = json.RootElement;
            var data = record.Field("payload");
            if (!DateTimeOffset.TryParse(record.Field("timestamp").String(), CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal, out var time)) return;
            var type = record.Field("type").String();
            if (type == "session_meta" && Session is null &&
                string.Equals(data.Field("id").String(), id, StringComparison.OrdinalIgnoreCase))
            {
                var directory = data.Field("cwd").String();
                var localDirectory = directory is { Length: >= 3 } && char.IsAsciiLetter(directory[0]) &&
                    directory[1] == ':' && directory[2] is '\\' or '/' ? directory : null;
                Session = new(id, resolver.Resolve(localDirectory), CodexActivity.Idle,
                    time, time, data.Field("source").Field("subagent").ValueKind != JsonValueKind.Undefined);
            }
            if (Session is not { } current || type != "event_msg") return;
            var kind = data.Field("type").String();
            var turn = data.Field("turn_id").String();
            var state = current.State;
            if (kind == "task_started")
            {
                Turn = turn;
                state = CodexActivity.Running;
            }
            else if (turn is null || Turn is null || turn == Turn)
            {
                state = kind switch
                {
                    "task_complete" => CodexActivity.Responded,
                    "turn_aborted" => CodexActivity.Interrupted,
                    _ => state,
                };
            }
            Session = current with
            {
                State = state,
                StateAt = state == current.State ? current.StateAt : time,
                LastActivity = time > current.LastActivity ? time : current.LastActivity,
            };
        }
        catch (JsonException) { }
    }

    private static DateTimeOffset? LeadingTimestamp(ReadOnlySpan<byte> prefix)
    {
        if (!prefix.StartsWith(TimestampPrefix)) return null;
        var rest = prefix[TimestampPrefix.Length..];
        var end = rest.IndexOf((byte)'"');
        return end > 0 && DateTimeOffset.TryParse(Encoding.ASCII.GetString(rest[..end]), CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal, out var at) ? at : null;
    }
}
