namespace StatusDock.Core.Sessions;

/// <summary>
/// Claude Code rewrites a session's status file at the start and end of every turn, and the hooks report the same moment.
/// Running <c>claude agents</c> (about a second of CPU) to learn what a hook already said is redundant. Each turn-boundary
/// hook explains one change of the same process; any further change (for example an interrupt, which has no hook) is not
/// explained and is reconciled as before. Thread-safe.
/// </summary>
public sealed class StatusChangeFilter
{
    /// <summary>A hook and the matching file change arrive within this time of each other, in either order.</summary>
    public static readonly TimeSpan Window = TimeSpan.FromSeconds(2);
    /// <summary>One status change raises several file notifications in quick succession.</summary>
    public static readonly TimeSpan Burst = TimeSpan.FromMilliseconds(600);

    private readonly object _gate = new();
    private readonly Dictionary<int, DateTimeOffset> _hooks = [];
    private readonly Dictionary<int, DateTimeOffset> _explained = [];

    public static bool IsTurnBoundary(string eventName) => eventName is "UserPromptSubmit" or "Stop" or "StopFailure";

    public void OnHook(int? pid, string eventName, DateTimeOffset at)
    {
        if (pid is not { } p || !IsTurnBoundary(eventName)) return;
        lock (_gate) _hooks[p] = at;
    }

    /// <summary>
    /// Judges a change that was noticed at <paramref name="changedAt"/>; call it once <see cref="Window"/> has passed so a
    /// slightly later hook counts too. True = a hook already reported it and nothing needs to be queried.
    /// </summary>
    public bool IsExplained(int pid, DateTimeOffset changedAt)
    {
        lock (_gate)
        {
            if (_explained.TryGetValue(pid, out var last) && (changedAt - last).Duration() <= Burst) return true;
            if (!_hooks.TryGetValue(pid, out var hook) || (changedAt - hook).Duration() > Window) return false;
            _hooks.Remove(pid);
            _explained[pid] = changedAt;
            if (_explained.Count > 64)
                foreach (var old in _explained.Where(e => changedAt - e.Value > TimeSpan.FromMinutes(1)).Select(e => e.Key).ToList())
                    _explained.Remove(old);
            return true;
        }
    }
}
