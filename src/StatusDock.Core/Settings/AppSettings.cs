using System.Text.Json;
using StatusDock.Core.Common;
using StatusDock.Core.Taskbar;

namespace StatusDock.Core.Settings;

public enum ThemePreference { System, Light, Dark }
public enum EditorPreference { Cursor, VSCode, Explorer }
public enum StripMode { Compact, Expanded }

/// <summary>All user settings. Stored as JSON in the per-user data folder; secrets are NOT stored here.</summary>
public sealed class AppSettings
{
    /// <summary>2 = the taskbar strip shows weekly usage by default (older files are migrated once in <see cref="Normalize"/>).</summary>
    public int SchemaVersion { get; set; } = CurrentSchema;
    public const int CurrentSchema = 3;
    /// <summary>True when <see cref="Normalize"/> upgraded an older file; the caller saves it once.</summary>
    [System.Text.Json.Serialization.JsonIgnore] public bool Migrated { get; private set; }

    // General
    public bool LaunchAtStartup { get; set; } = true;
    public bool ShowDashboardOnLaunch { get; set; }
    /// <summary>The one-time "keep StatusDock visible on the taskbar" hint was dismissed.</summary>
    public bool TaskbarHintDismissed { get; set; }
    public ThemePreference Theme { get; set; } = ThemePreference.System;
    public bool NotificationsEnabled { get; set; } = true;
    public bool QuietWhenEditorFocused { get; set; }

    // Taskbar / popup
    public bool HoverOpensPopup { get; set; } = true;
    public int HoverDelayMs { get; set; } = 350;
    public bool TrayIconShowsProgress { get; set; } = true;
    public List<WidgetSetting> Widgets { get; set; } =
    [
        new() { Id = "hrm", Visible = true },
        new() { Id = "claude-usage", Visible = true },
        new() { Id = "projects", Visible = true },
    ];

    // Taskbar status strip (live stats next to the system tray)
    public bool TaskbarStripEnabled { get; set; } = true;
    public StripMode TaskbarStripMode { get; set; } = StripMode.Compact;
    /// <summary>The four taskbar strip sections, in display order, each with its own on/off switch. Hiding a section only
    /// affects the strip: monitoring, the popup and the dashboard keep working.</summary>
    public List<WidgetSetting> TaskbarStripItems { get; set; } =
    [
        new() { Id = "hrm", Visible = true },
        new() { Id = "claude-week", Visible = true },
        new() { Id = "codex-week", Visible = true },
        new() { Id = "sessions", Visible = true },
    ];
    /// <summary>hrm: attendance · claude-week / codex-week: weekly usage · sessions: running Claude + Codex sessions.</summary>
    public static readonly string[] StripItemIds = ["hrm", "claude-week", "codex-week", "sessions"];
    /// <summary>Sizes and spacing of the strip (Settings → Taskbar strip → Appearance).</summary>
    public StripAppearance TaskbarStripAppearance { get; set; } = new();
    /// <summary>Displays that show the strip. All = every display that has a Windows taskbar.</summary>
    public StripMonitorMode TaskbarStripMonitors { get; set; } = StripMonitorMode.All;
    /// <summary>Display ids for <see cref="StripMonitorMode.Selected"/>; disconnected displays stay listed.</summary>
    public List<string> TaskbarStripSelectedMonitors { get; set; } = [];


    // HRM
    /// <summary>Your HRM site, e.g. https://hrm.example.com. No default: set when a key is verified in Connections.</summary>
    public string HrmOrigin { get; set; } = "";
    public bool HrmEnabled { get; set; } = true;
    public int HrmTargetMinutes { get; set; } = 8 * 60;
    public int HrmSyncMinutes { get; set; } = 5;
    public int HrmApproachMinutes { get; set; } = 30;
    public bool NotifyShiftStarted { get; set; } = true;
    public bool NotifyShiftEnded { get; set; } = true;
    public bool NotifyTargetReached { get; set; } = true;
    public bool NotifyApproachingTarget { get; set; } = true;
    public bool NotifyHrmAuthExpired { get; set; } = true;
    public bool NotifyHrmSyncErrors { get; set; } = true;

    public bool CodexUsageEnabled { get; set; }
    public bool CodexSessionsEnabled { get; set; }

    // Claude usage
    public bool ClaudeUsageEnabled { get; set; } = true;
    /// <summary>Refresh account usage with Claude Code's local /usage report (no model turn, no tokens).</summary>
    public bool ClaudeUsageAutoRefresh { get; set; } = true;
    public List<int> UsageThresholds { get; set; } = [75, 90];
    public bool NotifyUsageThresholds { get; set; } = true;
    public bool NotifyUsageReset { get; set; }

    // Projects
    public bool ProjectsEnabled { get; set; } = true;
    public EditorPreference Editor { get; set; } = EditorPreference.Cursor;
    public List<string> ExcludedPaths { get; set; } = [];
    public int ActivityRetentionHours { get; set; } = 12;
    public int RespondedShownAsIdleAfterMinutes { get; set; } = 30;
    public bool NotifyWaiting { get; set; } = true;
    public bool NotifyResponded { get; set; } = true;
    public bool NotifyCompleted { get; set; } = true;
    public bool NotifyBackgroundCompleted { get; set; } = true;
    public bool NotifyInterrupted { get; set; } = true;
    public bool NotifyDisconnected { get; set; }
    /// <summary>Optional override of the Claude Code executable used for <c>claude agents --json</c>.</summary>
    public string? ClaudeExecutableOverride { get; set; }

    // Updates
    /// <summary>Velopack update feed (URL or folder). Empty = update checks disabled.</summary>
    public string? UpdateFeed { get; set; }

    public static AppSettings Load(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                var s = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(path), JsonDefaults.Options);
                if (s is not null) return s.Normalize();
            }
        }
        catch
        {
            // Corrupt settings: keep a copy for inspection and start from defaults.
            try { File.Copy(path, path + ".corrupt", overwrite: true); } catch { }
        }
        return new AppSettings();
    }

    public void Save(string path) => AtomicFile.WriteAllText(path, JsonSerializer.Serialize(this, JsonDefaults.Options));

    public AppSettings Normalize()
    {
        HoverDelayMs = Math.Clamp(HoverDelayMs, 0, 2000);
        HrmSyncMinutes = Math.Clamp(HrmSyncMinutes, 1, 120);
        HrmTargetMinutes = Math.Clamp(HrmTargetMinutes, 0, 24 * 60);
        HrmApproachMinutes = Math.Clamp(HrmApproachMinutes, 0, 240);
        ActivityRetentionHours = Math.Clamp(ActivityRetentionHours, 1, 24 * 14);
        UsageThresholds = UsageThresholds.Where(t => t is > 0 and <= 100).Distinct().Order().ToList();
        foreach (var id in new[] { "hrm", "claude-usage", "projects" })
            if (Widgets.All(w => w.Id != id)) Widgets.Add(new WidgetSetting { Id = id, Visible = true });
        TaskbarStripItems ??= [];
        if (!Enum.IsDefined(TaskbarStripMonitors)) TaskbarStripMonitors = StripMonitorMode.All;
        TaskbarStripSelectedMonitors = (TaskbarStripSelectedMonitors ?? []).Where(id => !string.IsNullOrWhiteSpace(id))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        TaskbarStripAppearance = (TaskbarStripAppearance ?? new()).Normalize();
        if (SchemaVersion < 3)
        {
            // One-time migration to the four-section strip (weekly usage only, one combined running count).
            // A provider's usage stays visible if any of its windows was shown; the user's other choices are kept.
            bool? Was(string id) => TaskbarStripItems.FirstOrDefault(w => w.Id == id)?.Visible;
            bool Any(params string[] ids) => ids.All(id => Was(id) is null) || ids.Any(id => Was(id) == true);
            TaskbarStripItems =
            [
                new() { Id = "hrm", Visible = Was("hrm") ?? true },
                new() { Id = "claude-week", Visible = Any("claude-week", "claude-5h") },
                new() { Id = "codex-week", Visible = Any("codex-week", "codex-5h") },
                new() { Id = "sessions", Visible = Any("sessions", "codex-sessions") },
            ];
            SchemaVersion = CurrentSchema;
            Migrated = true;
        }
        TaskbarStripItems = TaskbarStripItems.Where(w => StripItemIds.Contains(w.Id)).DistinctBy(w => w.Id).ToList();
        foreach (var id in StripItemIds)
            if (TaskbarStripItems.All(w => w.Id != id)) TaskbarStripItems.Add(new WidgetSetting { Id = id, Visible = true });
        return this;
    }

    public bool IsExcluded(string? path) =>
        path is not null && ExcludedPaths.Any(e => !string.IsNullOrWhiteSpace(e)
            && path.StartsWith(e.TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase));
}

public sealed class WidgetSetting
{
    public string Id { get; set; } = "";
    public bool Visible { get; set; } = true;
}
