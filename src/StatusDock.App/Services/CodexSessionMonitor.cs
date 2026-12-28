using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using StatusDock.Core.Codex;
using StatusDock.Core.Integration;
using StatusDock.Core.Sessions;

namespace StatusDock.App.Services;

/// <summary>Observes local writer ownership and persisted lifecycle records without attaching to a thread.</summary>
public sealed class CodexSessionMonitor
{
    private readonly GitAwareProjectResolver _projects = new();
    private readonly Dictionary<string, CodexRolloutReader> _rollouts = new(StringComparer.OrdinalIgnoreCase);
    private DateTimeOffset _lastDiscovery = DateTimeOffset.MinValue;
    private int _lastUnresolved;

    /// <summary>Finished subagents stay loaded in their host; hide them once they have been quiet this long.</summary>
    public static readonly TimeSpan SubagentLinger = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan HeldRecheck = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan UnheldRecheck = TimeSpan.FromSeconds(60);
    private readonly Dictionary<string, WriterCheck> _writers = new(StringComparer.OrdinalIgnoreCase);
    private volatile bool _enabled;
    private volatile CodexSession[] _sessions = [];
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, CodexApproval> _approvals = new();
    private sealed record WriterCheck(int? Pid, DateTimeOffset CheckedAt);

    public IReadOnlyList<CodexSession> Sessions => _enabled ? _sessions : [];
    public string Status { get; private set; } = "Looking for local Codex threads";
    public event Action? Changed;

    public void Configure(bool enabled)
    {
        if (_enabled == enabled) return;
        _enabled = enabled;
        Wake();
    }

    // With no Codex chat open there is nothing to follow: a new writer lock file wakes the scan, and the slow poll only
    // covers a missed notification. Open chats are read every 2 s, because Codex keeps their files open while writing and
    // Windows doesn't reliably report such writes.
    private static readonly TimeSpan ActivePoll = TimeSpan.FromSeconds(2), QuietPoll = TimeSpan.FromSeconds(15);
    private readonly SemaphoreSlim _wake = new(0, 1);
    private FileSystemWatcher? _lockWatcher;

    private void Wake() { try { _wake.Release(); } catch (SemaphoreFullException) { } }

    private TimeSpan NextPoll(string home)
    {
        if (!_enabled) { _lockWatcher?.Dispose(); _lockWatcher = null; return Timeout.InfiniteTimeSpan; }
        if (_writers.Count > 0) return ActivePoll;
        if (_lockWatcher is null)
        {
            var locks = Path.Combine(home, "thread-writer-locks");
            if (!Directory.Exists(locks)) return QuietPoll;
            try
            {
                var watcher = new FileSystemWatcher(locks, "*.lock") { NotifyFilter = NotifyFilters.FileName };
                watcher.Created += (_, _) => Wake();
                watcher.Renamed += (_, _) => Wake();
                watcher.Error += (_, _) => { watcher.Dispose(); if (_lockWatcher == watcher) _lockWatcher = null; Wake(); };
                watcher.EnableRaisingEvents = true;
                _lockWatcher = watcher;
                return ActivePoll; // once more, in case a chat opened just before the watcher started
            }
            catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException) { return ActivePoll; }
        }
        return QuietPoll;
    }

    /// <summary>Returns a short description of an accepted approval signal (for the log), or null when ignored.</summary>
    public string? OnHook(BridgeEnvelope envelope)
    {
        if (!_enabled) return null;
        string? Get(string key) => envelope.Data[key] is System.Text.Json.Nodes.JsonValue value &&
            value.TryGetValue<string>(out var text) ? text : null;
        var id = Get("session_id");
        if (!Guid.TryParseExact(id, "D", out _)) return null;
        var name = Get("hook_event_name");
        if (name is not ("PermissionRequest" or "PostToolUse")) return null;
        var signal = new CodexApproval(envelope.At, Get("turn_id"), Get("tool_use_id"), Get("tool_name"), name == "PermissionRequest");
        _approvals.AddOrUpdate(id!, signal, (_, previous) => CodexApprovals.Merge(previous, name, signal) ?? signal);
        var open = _sessions.Any(s => s.Id.Equals(id, StringComparison.OrdinalIgnoreCase));
        return $"Codex {name} for {id![..8]}{(open ? "" : " (not an open thread)")}";
    }

    public async Task RunAsync(CancellationToken stop)
    {
        var home = CodexHooksIntegration.CodexHome();
        try
        {
            do
            {
                if (!_enabled)
                {
                    _rollouts.Clear();
                    _writers.Clear();
                    _approvals.Clear();
                    _sessions = [];
                    await _wake.WaitAsync(NextPoll(home), stop);
                    continue;
                }

                CodexSession[] current;
                string status;
                try
                {
                    current = Scan(home);
                    status = Directory.Exists(Path.Combine(home, "thread-writer-locks"))
                        ? "Local writer and turn metadata" : "Local writer metadata unavailable";
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    current = [];
                    status = "Local Codex metadata unavailable";
                }
                if (status != Status || !_sessions.SequenceEqual(current))
                {
                    _sessions = current;
                    Status = status;
                    Changed?.Invoke();
                }
                await _wake.WaitAsync(NextPoll(home), stop);
            } while (true);
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        finally { _lockWatcher?.Dispose(); }
    }

    private CodexSession[] Scan(string home)
    {
        var locks = Path.Combine(home, "thread-writer-locks");
        if (!Directory.Exists(locks)) return [];
        var active = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var now = DateTimeOffset.UtcNow;
        foreach (var path in Directory.EnumerateFiles(locks, "*.lock"))
        {
            var id = Path.GetFileNameWithoutExtension(path);
            if (!Guid.TryParseExact(id, "D", out _)) continue;
            seen.Add(id);
            // A Restart Manager query costs ~100 ms of CPU, so it runs once for each new lock file and then rarely.
            // Codex deletes a thread's lock file when the thread closes, and the owner's exit is caught by the cheap
            // liveness check on every poll. The slow rechecks only cover files Codex left behind.
            if (!_writers.TryGetValue(id, out var check) ||
                now - check.CheckedAt >= (check.Pid is null ? UnheldRecheck : HeldRecheck) ||
                (check.Pid is { } pid && !IsCodexProcess(pid)))
                _writers[id] = check = new(FindWriter(path), now);
            if (check.Pid is not null) active.Add(id);
        }
        foreach (var removed in _writers.Keys.Where(id => !seen.Contains(id)).ToArray())
            _writers.Remove(removed);
        foreach (var expired in _rollouts.Keys.Where(id => !active.Contains(id)).ToArray())
        {
            _rollouts.Remove(expired);
            _approvals.TryRemove(expired, out _);
        }
        foreach (var (id, signal) in _approvals)
            if (!active.Contains(id) && now - signal.At > TimeSpan.FromSeconds(30))
                _approvals.TryRemove(new KeyValuePair<string, CodexApproval>(id, signal));

        var unresolved = active.Where(id => !_rollouts.ContainsKey(id)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var root = Path.Combine(home, "sessions");
        // A thread can hold its writer before its rollout exists; rescan the tree only when the set changes or every 10 s.
        if (unresolved.Count > 0 && Directory.Exists(root) &&
            (unresolved.Count != _lastUnresolved || now - _lastDiscovery >= TimeSpan.FromSeconds(10)))
        {
            _lastDiscovery = now;
            foreach (var file in Directory.EnumerateFiles(root, "rollout-*.jsonl",
                new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true }))
            {
                var name = Path.GetFileNameWithoutExtension(file);
                if (name.Length < 36 || !unresolved.Remove(name[^36..])) continue;
                _rollouts[name[^36..]] = new CodexRolloutReader(file);
                if (unresolved.Count == 0) break;
            }
        }
        _lastUnresolved = unresolved.Count;

        var current = new List<CodexSession>();
        foreach (var (id, rollout) in _rollouts.OrderBy(pair => pair.Key, StringComparer.Ordinal))
        {
            try
            {
                rollout.Read(id, _projects);
                if (rollout.Session is not { } session || !rollout.CaughtUp) continue;
                session = CodexApprovals.Apply(session, rollout.Turn, _approvals.GetValueOrDefault(id));
                if (session.IsSubagent && session.State is not (CodexActivity.Running or CodexActivity.Waiting) &&
                    now - session.LastActivity > SubagentLinger)
                    continue;
                current.Add(session);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // The writer can close or move a rollout while the scan runs.
            }
        }
        return [.. current];
    }

    // Restart Manager reports processes holding the writer file open. The file itself
    // can survive a crash. Opening it exclusively or acquiring its byte lock could race Codex.
    private static int? FindWriter(string path)
    {
        if (RmStartSession(out var session, 0, new StringBuilder(33)) != 0) return null;
        try
        {
            if (RmRegisterResources(session, 1, [path], 0, IntPtr.Zero, 0, IntPtr.Zero) != 0) return null;
            uint count = 0, reasons = 0;
            if (RmGetList(session, out var needed, ref count, null, ref reasons) != 234 || needed > 32)
                return null;
            count = needed;
            var list = new ProcessInfo[count];
            if (RmGetList(session, out _, ref count, list, ref reasons) != 0) return null;
            foreach (var owner in list.Take((int)count))
                if (IsCodexProcess(owner.Pid)) return owner.Pid;
            return null;
        }
        finally { RmEndSession(session); }
    }

    // Called for every open writer on every 2 s poll, so it must stay cheap: Process.GetProcessById snapshots
    // the whole process list on Windows. OpenProcess + image name touches only this process.
    private static bool IsCodexProcess(int pid)
    {
        var handle = OpenProcess(0x1000 /* PROCESS_QUERY_LIMITED_INFORMATION */, false, pid);
        if (handle == IntPtr.Zero) return false;
        try
        {
            if (!GetExitCodeProcess(handle, out var code) || code != 259 /* STILL_ACTIVE */) return false;
            var name = new StringBuilder(1024);
            var size = name.Capacity;
            return QueryFullProcessImageName(handle, 0, name, ref size) &&
                   Path.GetFileName(name.ToString()).Equals("codex.exe", StringComparison.OrdinalIgnoreCase);
        }
        finally { CloseHandle(handle); }
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint access, bool inherit, int pid);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetExitCodeProcess(IntPtr process, out uint code);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool QueryFullProcessImageName(IntPtr process, int flags, StringBuilder name, ref int size);
    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(IntPtr handle);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ProcessInfo
    {
        public int Pid;
        public System.Runtime.InteropServices.ComTypes.FILETIME StartTime;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string AppName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string ServiceName;
        public uint Type, Status, Session;
        [MarshalAs(UnmanagedType.Bool)] public bool Restartable;
    }

    [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode)]
    private static extern int RmStartSession(out uint session, int flags, StringBuilder key);
    [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode)]
    private static extern int RmRegisterResources(uint session, uint files, string[] paths,
        uint apps, IntPtr processes, uint services, IntPtr names);
    [DllImport("rstrtmgr.dll")]
    private static extern int RmGetList(uint session, out uint needed, ref uint count,
        [In, Out] ProcessInfo[]? list, ref uint reasons);
    [DllImport("rstrtmgr.dll")]
    private static extern int RmEndSession(uint session);
}
