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

/// <summary>What enabling the integration would change, computed without writing anything.</summary>
public sealed record IntegrationPreview(
    bool Success,
    bool Changed,
    string Message,
    string SettingsPath,
    bool FileExists,
    string? OriginalHash,
    string AddedJson,
    string ResultJson,
    IReadOnlyList<string> Changes,
    IReadOnlyList<string> Kept,
    string BackupDir);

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

    /// <summary>
    /// Computes exactly what <see cref="Install"/> would write, without touching any file. Shown to the user for
    /// confirmation; pass <see cref="IntegrationPreview.OriginalHash"/> back to <see cref="Install"/> so that a file
    /// edited after the review is never overwritten.
    /// </summary>
    public IntegrationPreview PreviewInstall(string bridgePath, bool hooks = true, bool statusLine = true)
    {
        var (plan, error) = PlanInstall(bridgePath, hooks, statusLine);
        var indented = new JsonSerializerOptions { WriteIndented = true };
        if (plan is null)
            return new IntegrationPreview(false, false, error ?? "Unknown error", _settingsPath, File.Exists(_settingsPath), null,
                "", "", [], [], _paths.BackupDir);
        return new IntegrationPreview(true, plan.Changed, plan.Changed ? "Changes ready for review." : "Already installed — nothing to change.",
            _settingsPath, plan.Exists, HashOf(plan.Original),
            plan.Added.ToJsonString(indented), plan.Root.ToJsonString(indented),
            plan.Changes, plan.Kept, _paths.BackupDir);
    }

    /// <param name="expectedOriginalHash">When set (from a preview), refuse to write if settings.json changed since.</param>
    public IntegrationResult Install(string bridgePath, bool hooks = true, bool statusLine = true, string? expectedOriginalHash = null)
    {
        var (plan, error) = PlanInstall(bridgePath, hooks, statusLine);
        if (plan is null) return new IntegrationResult(false, false, error!);
        if (expectedOriginalHash is not null && HashOf(plan.Original) != expectedOriginalHash)
            return new IntegrationResult(false, false, "settings.json changed after you reviewed the changes. Nothing was written; please review again.");
        if (!plan.Changed) return new IntegrationResult(true, false, "Already installed.");
        // Preserve the user's status line: the bridge runs it and passes its output through (restored on removal).
        if (plan.ChainJson is not null)
            File.WriteAllText(_paths.StatusLineChainFile, JsonSerializer.Serialize(new ChainConfig(plan.ChainJson), JsonDefaults.Options));
        return Save(plan.Exists, plan.Original, plan.Root, "install");
    }

    private sealed record InstallPlan(bool Exists, string? Original, JsonObject Root, bool Changed, string? ChainJson,
        JsonObject Added, List<string> Changes, List<string> Kept);

    /// <summary>Pure computation of the install: no file is written.</summary>
    private (InstallPlan? plan, string? error) PlanInstall(string bridgePath, bool hooks, bool statusLine)
    {
        var (exists, original, root, error) = Load();
        if (error is not null) return (null, error);

        var changed = false;
        var added = new JsonObject();
        var changes = new List<string>();
        var kept = new List<string>();
        if (!exists) changes.Add($"Create {_settingsPath} (it does not exist yet).");

        if (hooks)
        {
            var hooksObj = root["hooks"] as JsonObject;
            if (root["hooks"] is not null && hooksObj is null)
                return (null, "settings.json has a 'hooks' value of an unexpected shape; not modified.");
            if (hooksObj is null) root["hooks"] = hooksObj = new JsonObject();

            var addedHooks = new JsonObject();
            var replaced = 0;
            var userHookEvents = new List<string>();
            foreach (var ev in HookEvents)
            {
                if (hooksObj[ev] is not null && hooksObj[ev] is not JsonArray)
                    return (null, $"settings.json hooks.{ev} has an unexpected shape; not modified.");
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
                if (groups.OfType<JsonObject>().SelectMany(g => g["hooks"] as JsonArray ?? []).OfType<JsonObject>().Count() > existingOurs.Count)
                    userHookEvents.Add(ev);
                if (existingOurs.Count == 1 && JsonNode.DeepEquals(existingOurs[0], desired)) continue; // already current
                // Replace any previous StatusDock handler (e.g. old path) with the current one.
                replaced += existingOurs.Count;
                RemoveOurHandlers(groups);
                groups.Add(new JsonObject { ["hooks"] = new JsonArray(desired) });
                addedHooks[ev] = new JsonArray(new JsonObject { ["hooks"] = new JsonArray(desired.DeepClone()) });
                changed = true;
            }
            if (addedHooks.Count > 0)
            {
                added["hooks"] = addedHooks;
                changes.Add($"Add a StatusDock hook to {addedHooks.Count} event(s): {string.Join(", ", addedHooks.Select(p => p.Key))}. " +
                            $"Each runs \"{bridgePath} hook\" asynchronously (Claude Code never waits for it) with a 10 s timeout.");
            }
            if (replaced > 0) changes.Add($"Replace {replaced} older StatusDock hook entr{(replaced == 1 ? "y" : "ies")} (e.g. from a previous location).");
            if (userHookEvents.Count > 0)
                kept.Add($"Your own hooks for {string.Join(", ", userHookEvents)} stay exactly as they are; StatusDock's entry is added next to them.");
        }

        string? chainJson = null;
        if (statusLine)
        {
            var existing = root["statusLine"] as JsonObject;
            var cmd = existing?["command"] is JsonValue v && v.TryGetValue<string>(out var c) ? c : null;
            var chained = false;
            if (existing is not null && !IsOurCommand(cmd))
            {
                chained = true;
                chainJson = existing.ToJsonString();
                kept.Add($"Your existing status line (\"{cmd ?? existing.ToJsonString()}\") keeps working: StatusDock runs it and shows its " +
                         "output unchanged. Remove or Restore puts your original statusLine back exactly.");
            }
            else if (existing is not null && IsOurCommand(cmd) && cmd!.Contains("--chain", StringComparison.Ordinal))
            {
                chained = true; // keep chain mode
            }

            var newCommand = ShellPath(bridgePath) + " statusline" + (chained ? " --chain" : "");
            var sl = new JsonObject { ["type"] = "command", ["command"] = newCommand, ["padding"] = 0 };
            if (existing?["padding"] is JsonValue pad) sl["padding"] = pad.DeepClone();
            if (existing?["refreshInterval"] is JsonValue ri) sl["refreshInterval"] = ri.DeepClone();
            if (existing is null || existing.ToJsonString() != sl.ToJsonString())
            {
                root["statusLine"] = sl;
                added["statusLine"] = sl.DeepClone();
                changes.Add(existing is null
                    ? $"Add a statusLine that runs \"{newCommand}\" (reads the usage limits Claude Code reports)."
                    : $"Set statusLine to \"{newCommand}\".");
                changed = true;
            }
        }

        var otherKeys = root.Select(p => p.Key).Where(k => k is not "hooks" and not "statusLine").ToList();
        if (otherKeys.Count > 0) kept.Add($"All other settings stay unchanged ({string.Join(", ", otherKeys)}).");
        return (new InstallPlan(exists, original, root, changed, chainJson, added, changes, kept), null);
    }

    private static string HashOf(string? original) => Hash(original ?? "\0<missing>");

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
