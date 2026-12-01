using StatusDock.Core.Common;

namespace StatusDock.App.Services;

/// <summary>
/// Notices when Claude Code changes a session's status, so StatusDock can re-read the official
/// <c>claude agents --json</c> list within a second or two instead of waiting for the next poll.
/// Claude Code keeps one small file per running session in its config folder and rewrites it only when that session's
/// status changes (measured: no writes while nothing changes). StatusDock never opens or parses these files; a change is
/// only a trigger, and the official command remains the source of truth. Read-only: nothing is written or locked.
/// </summary>
public sealed class ClaudeSessionWatcher : IDisposable
{
    private readonly ILog _log;
    private readonly Action<string> _changed;
    private FileSystemWatcher? _watcher;

    public ClaudeSessionWatcher(ILog log, Action<string> changed)
    {
        _log = log;
        _changed = changed;
    }

    public bool IsActive => _watcher?.EnableRaisingEvents == true;
    public string Folder { get; } = Path.Combine(ConfigDir(), "sessions");

    /// <summary>Claude Code's config folder: CLAUDE_CONFIG_DIR when set, otherwise ~/.claude.</summary>
    public static string ConfigDir() =>
        Environment.GetEnvironmentVariable("CLAUDE_CONFIG_DIR") is { Length: > 0 } d
            ? d
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".claude");

    /// <summary>Start (or restart after the folder appears). Safe to call repeatedly.</summary>
    public void EnsureStarted()
    {
        if (IsActive) return;
        try
        {
            if (!Directory.Exists(Folder)) return; // Claude Code hasn't run yet; retried by the caller's timer
            _watcher?.Dispose();
            _watcher = new FileSystemWatcher(Folder, "*.json")
            {
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size,
                IncludeSubdirectories = false,
                InternalBufferSize = 16 * 1024,
            };
            _watcher.Changed += (_, e) => _changed(e.Name ?? "");
            _watcher.Created += (_, e) => _changed(e.Name ?? "");
            _watcher.Deleted += (_, e) => _changed(e.Name ?? "");
            _watcher.Renamed += (_, e) => _changed(e.Name ?? "");
            _watcher.Error += (_, e) =>
            {
                // Overflow or the folder went away: reconcile once, and let EnsureStarted re-create the watcher.
                _log.Warn("Claude session watcher error; falling back to polling until it restarts", e.GetException());
                try { _watcher!.EnableRaisingEvents = false; } catch { }
                _changed("");
            };
            _watcher.EnableRaisingEvents = true;
            _log.Info("Watching Claude Code session status changes");
        }
        catch (Exception ex)
        {
            _log.Warn("Could not watch Claude Code sessions; using polling only", ex);
        }
    }

    public void Dispose() => _watcher?.Dispose();
}
