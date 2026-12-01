using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using StatusDock.Core.Common;

namespace StatusDock.Core.Integration;

public enum StatusLineMode { None, Ours, OursChained, Foreign }

public sealed record IntegrationStatus(
    bool SettingsFileExists,
    bool SettingsParseable,
    string? ParseError,
    int OurHookEvents,
    int ExpectedHookEvents,
    StatusLineMode StatusLine,
    bool BridgePathMatches)
{
    public bool HooksInstalled => OurHookEvents > 0;
    public bool FullyInstalled =>
        OurHookEvents == ExpectedHookEvents
        && (StatusLine is StatusLineMode.Ours or StatusLineMode.OursChained)
        && BridgePathMatches;
}

public sealed record IntegrationResult(bool Success, bool Changed, string Message, string? BackupPath = null);

/// <summary>
/// Adds/removes StatusDock's Claude Code hooks and statusLine in the user's settings.json.
/// Guarantees:
///  • Only entries whose command is StatusDock's bridge are ever added or removed — user hooks are untouched.
///  • A timestamped backup is written before every change; a manifest records exactly what was changed.
///  • Writes are atomic and refused if the file changed between read and write.
///  • An existing user statusLine is never discarded: it is chained (run by the bridge) and restored on removal.
///  • Unparseable settings are never overwritten.
/// </summary>
public sealed class ClaudeSettingsIntegration
{
    /// <summary>Minimal event set for reliable state with low overhead (no PreToolUse).</summary>
    public static readonly string[] HookEvents =
    [
        "SessionStart", "SessionEnd", "UserPromptSubmit", "PermissionRequest", "PermissionDenied", "Notification",
        "PostToolUse", "PostToolUseFailure", "Stop", "StopFailure", "SubagentStart", "SubagentStop",
        "TaskCreated", "TaskCompleted",
    ];

    public const string BridgeFileName = "statusdock-bridge.exe";

    private readonly string _settingsPath;
    private readonly AppPaths _paths;

    public ClaudeSettingsIntegration(string settingsPath, AppPaths paths)
    {
        _settingsPath = settingsPath;
        _paths = paths;
    }

    public string SettingsPath => _settingsPath;

    /// <summary>~/.claude/settings.json, honouring CLAUDE_CONFIG_DIR when set.</summary>
    public static string DefaultSettingsPath()
    {
        var cfg = Environment.GetEnvironmentVariable("CLAUDE_CONFIG_DIR");
        var dir = !string.IsNullOrWhiteSpace(cfg)
            ? cfg
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".claude");
        return Path.Combine(dir, "settings.json");
    }

    public static bool IsOurCommand(string? command) =>
        command is not null && command.Replace('\\', '/').Contains("/" + BridgeFileName, StringComparison.OrdinalIgnoreCase)
        || command is not null && command.StartsWith(BridgeFileName, StringComparison.OrdinalIgnoreCase);

    // ---------------------------------------------------------------- status

    public IntegrationStatus GetStatus(string bridgePath)
    {
        if (!File.Exists(_settingsPath))
            return new IntegrationStatus(false, true, null, 0, HookEvents.Length, StatusLineMode.None, false);
        JsonObject root;
        try { root = Parse(File.ReadAllText(_settingsPath)); }
        catch (Exception ex) { return new IntegrationStatus(true, false, ex.Message, 0, HookEvents.Length, StatusLineMode.None, false); }

        var ours = 0;
        var pathOk = true;
        if (root["hooks"] is JsonObject hooks)
            foreach (var ev in HookEvents)
                if (hooks[ev] is JsonArray groups && FindOurHandlers(groups).ToList() is { Count: > 0 } handlers)
                {
                    ours++;
                    pathOk &= handlers.All(h => SamePath(h["command"]?.GetValue<string>(), bridgePath));
                }

        var sl = StatusLineMode.None;
        if (root["statusLine"] is JsonObject slo)
        {
            var cmd = slo["command"] is JsonValue v && v.TryGetValue<string>(out var c) ? c : null;
            sl = IsOurCommand(cmd)
                ? (cmd!.Contains("--chain", StringComparison.Ordinal) ? StatusLineMode.OursChained : StatusLineMode.Ours)
                : StatusLineMode.Foreign;
            if (sl != StatusLineMode.Foreign) pathOk &= cmd!.Replace('\\', '/').Contains(bridgePath.Replace('\\', '/'), StringComparison.OrdinalIgnoreCase)
                                                        || cmd.Contains(ShellPath(bridgePath), StringComparison.OrdinalIgnoreCase);
        }
        return new IntegrationStatus(true, true, null, ours, HookEvents.Length, sl, pathOk && ours > 0);
    }

    // ---------------------------------------------------------------- install

    public IntegrationResult Install(string bridgePath, bool hooks = true, bool statusLine = true)
    {
        var (exists, original, root, error) = Load();
        if (error is not null) return new IntegrationResult(false, false, error);

        var changed = false;
        if (hooks)
        {
            var hooksObj = root["hooks"] as JsonObject;
            if (root["hooks"] is not null && hooksObj is null)
                return new IntegrationResult(false, false, "settings.json has a 'hooks' value of an unexpected shape; not modified.");
            if (hooksObj is null) root["hooks"] = hooksObj = new JsonObject();

            foreach (var ev in HookEvents)
            {
                if (hooksObj[ev] is not null && hooksObj[ev] is not JsonArray)
                    return new IntegrationResult(false, false, $"settings.json hooks.{ev} has an unexpected shape; not modified.");
                var groups = hooksObj[ev] as JsonArray;
                if (groups is null) hooksObj[ev] = groups = new JsonArray();
                var desired = new JsonObject
                {
                    ["type"] = "command",
                    ["command"] = bridgePath,
                    ["args"] = new JsonArray("hook"),
                    ["async"] = true,
                    ["timeout"] = 10,
                };
                var existingOurs = FindOurHandlers(groups).ToList();
                if (existingOurs.Count == 1 && JsonNode.DeepEquals(existingOurs[0], desired)) continue; // already current
                // Replace any previous StatusDock handler (e.g. old path) with the current one.
                RemoveOurHandlers(groups);
                groups.Add(new JsonObject { ["hooks"] = new JsonArray(desired) });
                changed = true;
            }
        }

        string? chainedCommand = null;
        if (statusLine)
        {
            var existing = root["statusLine"] as JsonObject;
            var cmd = existing?["command"] is JsonValue v && v.TryGetValue<string>(out var c) ? c : null;
            if (existing is not null && !IsOurCommand(cmd))
            {
                // Preserve the user's status line: the bridge runs it and passes its output through.
                chainedCommand = cmd;
                File.WriteAllText(_paths.StatusLineChainFile, JsonSerializer.Serialize(new ChainConfig(existing.ToJsonString()), JsonDefaults.Options));
            }
            else if (existing is not null && IsOurCommand(cmd) && cmd!.Contains("--chain", StringComparison.Ordinal))
            {
                chainedCommand = "(previously chained)"; // keep chain mode
            }

            var newCommand = ShellPath(bridgePath) + " statusline" + (chainedCommand is not null ? " --chain" : "");
            var sl = new JsonObject { ["type"] = "command", ["command"] = newCommand, ["padding"] = 0 };
            if (existing?["padding"] is JsonValue pad) sl["padding"] = pad.DeepClone();
            if (existing?["refreshInterval"] is JsonValue ri) sl["refreshInterval"] = ri.DeepClone();
            if (existing is null || existing.ToJsonString() != sl.ToJsonString())
            {
                root["statusLine"] = sl;
                changed = true;
            }
        }

        if (!changed) return new IntegrationResult(true, false, "Already installed.");
        return Save(exists, original, root, "install");
    }

    // ---------------------------------------------------------------- uninstall

    public IntegrationResult Uninstall()
    {
        if (!File.Exists(_settingsPath)) return new IntegrationResult(true, false, "Nothing to remove.");
        var (exists, original, root, error) = Load();
        if (error is not null) return new IntegrationResult(false, false, error);

        var changed = false;
        if (root["hooks"] is JsonObject hooks)
        {
            var removedAny = false;
            foreach (var (ev, node) in hooks.ToList())
            {
                if (node is not JsonArray groups || !RemoveOurHandlers(groups)) continue;
                removedAny = true;
                if (groups.Count == 0) hooks.Remove(ev); // only prune containers we emptied
            }
            if (removedAny && hooks.Count == 0) root.Remove("hooks");
            changed |= removedAny;
        }

        if (root["statusLine"] is JsonObject sl && IsOurCommand(sl["command"]?.GetValue<string>()))
        {
            var restored = TryLoadChain();
            if (restored is not null) root["statusLine"] = restored;
            else root.Remove("statusLine");
            changed = true;
        }

        if (!changed) return new IntegrationResult(true, false, "Nothing to remove; settings left untouched.");
        var result = Save(exists, original, root, "uninstall");
        if (result.Success) TryDelete(_paths.StatusLineChainFile);
        return result;
    }

    // ---------------------------------------------------------------- helpers

    private (bool exists, string? original, JsonObject root, string? error) Load()
    {
        if (!File.Exists(_settingsPath)) return (false, null, new JsonObject(), null);
        var text = File.ReadAllText(_settingsPath);
        try { return (true, text, Parse(text), null); }
        catch (Exception ex)
        {
            return (true, text, new JsonObject(), $"Claude Code settings.json could not be parsed ({ex.Message}). It was not modified.");
        }
    }

    private static JsonObject Parse(string text) =>
        string.IsNullOrWhiteSpace(text)
            ? new JsonObject()
            : JsonNode.Parse(text, documentOptions: JsonDefaults.DocumentOptions) as JsonObject
              ?? throw new FormatException("settings.json root is not an object");

    private IntegrationResult Save(bool existed, string? original, JsonObject root, string action)
    {
        Directory.CreateDirectory(_paths.BackupDir);
        string? backup = null;
        if (existed && original is not null)
        {
            // Concurrency guard: refuse if someone edited the file after we read it.
            var current = File.ReadAllText(_settingsPath);
            if (Hash(current) != Hash(original))
                return new IntegrationResult(false, false, "settings.json changed while StatusDock was editing it. Nothing was written; please retry.");
            backup = Path.Combine(_paths.BackupDir, $"claude-settings.{DateTime.Now:yyyyMMdd-HHmmss}.{action}.json");
            File.WriteAllText(backup, original);
        }

        var json = root.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
        AtomicFile.WriteAllText(_settingsPath, json + Environment.NewLine);

        // Verify the write round-trips.
        Parse(File.ReadAllText(_settingsPath));

        var manifest = new IntegrationManifest(action, DateTimeOffset.Now, _settingsPath, backup, existed);
        AtomicFile.WriteAllText(_paths.IntegrationManifestFile, JsonSerializer.Serialize(manifest, JsonDefaults.Options));
        PruneBackups();
        return new IntegrationResult(true, true,
            action == "install" ? "Claude Code integration installed." : "Claude Code integration removed.", backup);
    }

    /// <summary>Restore settings.json from the most recent StatusDock backup (manual rollback).</summary>
    public IntegrationResult RollbackToLastBackup()
    {
        if (!File.Exists(_paths.IntegrationManifestFile)) return new IntegrationResult(false, false, "No StatusDock change has been recorded.");
        var m = JsonSerializer.Deserialize<IntegrationManifest>(File.ReadAllText(_paths.IntegrationManifestFile), JsonDefaults.Options);
        if (m is null) return new IntegrationResult(false, false, "Manifest unreadable.");
        if (!m.FileExisted)
        {
            // The file was created by StatusDock; removing our entries is the faithful rollback.
            return Uninstall();
        }
        if (m.BackupPath is null || !File.Exists(m.BackupPath)) return new IntegrationResult(false, false, "Backup file not found.");
        var safety = Path.Combine(_paths.BackupDir, $"claude-settings.{DateTime.Now:yyyyMMdd-HHmmss}.before-rollback.json");
        if (File.Exists(_settingsPath)) File.Copy(_settingsPath, safety, overwrite: true);
        AtomicFile.WriteAllText(_settingsPath, File.ReadAllText(m.BackupPath));
        return new IntegrationResult(true, true, "settings.json restored from backup.", safety);
    }

    private static IEnumerable<JsonObject> FindOurHandlers(JsonArray groups) =>
        groups.OfType<JsonObject>()
            .SelectMany(g => g["hooks"] as JsonArray ?? [])
            .OfType<JsonObject>()
            .Where(h => IsOurCommand(h["command"] is JsonValue v && v.TryGetValue<string>(out var c) ? c : null));

    private static bool RemoveOurHandlers(JsonArray groups)
    {
        var changed = false;
        foreach (var g in groups.OfType<JsonObject>().ToList())
        {
            if (g["hooks"] is not JsonArray handlers) continue;
            foreach (var h in handlers.OfType<JsonObject>().ToList())
                if (IsOurCommand(h["command"] is JsonValue v && v.TryGetValue<string>(out var c) ? c : null))
                {
                    handlers.Remove(h);
                    changed = true;
                }
            if (handlers.Count == 0) { groups.Remove(g); changed = true; }
        }
        return changed;
    }

    private JsonObject? TryLoadChain()
    {
        try
        {
            if (!File.Exists(_paths.StatusLineChainFile)) return null;
            var c = JsonSerializer.Deserialize<ChainConfig>(File.ReadAllText(_paths.StatusLineChainFile), JsonDefaults.Options);
            return c is null ? null : JsonNode.Parse(c.OriginalStatusLineJson) as JsonObject;
        }
        catch { return null; }
    }

    /// <summary>
    /// statusLine commands run through Git Bash (or PowerShell). A path with forward slashes and no spaces
    /// works in both; paths with spaces are quoted, which Git Bash (the documented default) handles.
    /// </summary>
    public static string ShellPath(string path)
    {
        var p = path.Replace('\\', '/');
        return p.Contains(' ') ? "\"" + p + "\"" : p;
    }

    private static bool SamePath(string? a, string b) =>
        a is not null && string.Equals(a.Replace('\\', '/'), b.Replace('\\', '/'), StringComparison.OrdinalIgnoreCase);

    private void PruneBackups()
    {
        try
        {
            foreach (var f in new DirectoryInfo(_paths.BackupDir).GetFiles("claude-settings.*.json")
                         .OrderByDescending(f => f.CreationTimeUtc).Skip(20))
                f.Delete();
        }
        catch { /* best effort */ }
    }

    private static string Hash(string s) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(s)));
    private static void TryDelete(string p) { try { File.Delete(p); } catch { } }

    public sealed record ChainConfig(string OriginalStatusLineJson);

    public sealed record IntegrationManifest(string Action, DateTimeOffset At, string SettingsPath, string? BackupPath, bool FileExisted);
}
