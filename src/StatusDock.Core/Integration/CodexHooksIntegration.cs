using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using StatusDock.Core.Common;

namespace StatusDock.Core.Integration;

public sealed class CodexHooksIntegration(string settingsPath, string backupDir, string bridgePath)
{
    private const string Description = "StatusDock session monitoring";
    /// <summary>Every event a StatusDock handler may sit under (including earlier drafts), checked on removal.</summary>
    private static readonly string[] KnownEvents =
    [
        "PreModelRequest", "PostModelRequest", "PreToolUse", "PermissionRequest", "PostToolUse", "PreCompact", "PostCompact",
        "SessionStart", "SessionEnd", "UserPromptSubmit", "SubagentStart", "SubagentStop", "Stop", "Interrupt",
    ];

    public static string CodexHome()
    {
        var custom = Environment.GetEnvironmentVariable("CODEX_HOME");
        return string.IsNullOrWhiteSpace(custom)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".codex")
            : Path.GetFullPath(custom);
    }

    public sealed record Plan(string Hash, byte[]? Original, string Json, string[] Changes, bool Remove);
    public string SettingsPath => settingsPath;
    public string BackupDir => backupDir;

    public Plan Preview(bool remove)
    {
        byte[]? original = File.Exists(settingsPath) ? File.ReadAllBytes(settingsPath) : null;
        var root = original is null ? new JsonObject() :
            JsonNode.Parse(Encoding.UTF8.GetString(original).TrimStart('\uFEFF')) as JsonObject
            ?? throw new InvalidDataException("Codex hooks.json must contain a JSON object.");
        if (root.ContainsKey("hooks") && root["hooks"] is not JsonObject)
            throw new InvalidDataException("Codex hooks.json has an unsupported hooks section.");

        var hooks = root["hooks"] as JsonObject;
        if (hooks is null && !remove) root["hooks"] = hooks = new JsonObject();

        var script = "& '" + bridgePath.Replace("'", "''") + "' codex-hook";
        var encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(script));
        var command = $"powershell.exe -NoProfile -NonInteractive -EncodedCommand {encoded}";
        var definition = new JsonObject
        {
            ["type"] = "command",
            ["command"] = command,
            ["timeout"] = 5,
            // Codex runs the hook in the background and never waits for it; StatusDock never answers a request.
            ["async"] = true,
            ["statusMessage"] = Description,
        };
        var group = new JsonObject { ["hooks"] = new JsonArray(definition) };
        var changes = new List<string>();

        foreach (var name in KnownEvents)
        {
            var wanted = !remove && Codex.CodexApprovals.InstalledEvents.Contains(name);
            if (hooks is null) break;
            if (hooks.ContainsKey(name) && hooks[name] is not JsonArray)
                throw new InvalidDataException($"Unsupported Codex hook format for {name}.");
            if (hooks[name] is not JsonArray entries)
            {
                if (!wanted) continue;
                hooks[name] = entries = new JsonArray();
            }

            // A group StatusDock added holds exactly one handler running this bridge in codex-hook mode.
            var owned = entries.OfType<JsonObject>().Where(entry =>
                entry.Count == 1 && entry["hooks"] is JsonArray { Count: 1 } commands &&
                commands[0] is JsonObject handler && handler["command"] is JsonValue value &&
                value.TryGetValue<string>(out var text) && text == command).ToArray();
            var current = owned.Any(entry => JsonNode.DeepEquals(entry["hooks"]![0], definition));
            if (wanted && owned.Length == 1 && current) continue;
            if (owned.Length > 0)
            {
                foreach (var entry in owned) entries.Remove(entry);
                if (!wanted) changes.Add($"Remove StatusDock from {name}");
            }
            if (wanted)
            {
                entries.Add(group.DeepClone());
                changes.Add(owned.Length > 0 ? $"Update StatusDock in {name}" : $"Add StatusDock to {name} (runs in the background)");
            }
            if (entries.Count == 0) hooks.Remove(name);
        }

        var json = root.ToJsonString(JsonDefaults.Options) + Environment.NewLine;
        return new(Hash(original), original, json, [.. changes], remove);
    }

    public IntegrationResult Apply(Plan reviewed)
    {
        var current = Preview(reviewed.Remove);
        if (current.Hash != reviewed.Hash || current.Json != reviewed.Json)
            return new(false, false, "Codex hooks changed. Review the new preview.");
        if (current.Changes.Length == 0)
            return new(true, false, "Codex hooks are up to date.");

        string? backup = null;
        if (current.Original is not null)
        {
            Directory.CreateDirectory(backupDir);
            backup = Path.Combine(backupDir, $"codex-hooks.{Guid.NewGuid():N}.json");
            File.WriteAllBytes(backup, current.Original);
        }
        var original = File.Exists(settingsPath) ? File.ReadAllBytes(settingsPath) : null;
        if (Hash(original) != reviewed.Hash)
            return new(false, false, "Codex hooks changed. Review the new preview.", backup);
        AtomicFile.WriteAllText(settingsPath, current.Json);
        return new(true, true, current.Remove ? "StatusDock hooks removed." :
            "Hooks saved. Review and trust them in Codex before they can run.", backup);
    }

    private static string Hash(byte[]? contents) =>
        contents is null ? "missing" : Convert.ToHexString(SHA256.HashData(contents));
}
