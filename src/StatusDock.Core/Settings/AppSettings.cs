using System.Text.Json;
using StatusDock.Core.Common;

namespace StatusDock.Core.Settings;

public enum ThemePreference { System, Light, Dark }
public enum EditorPreference { Cursor, VSCode, Explorer }
public enum StripMode { Compact, Expanded }
public enum StripUsage { Weekly, FiveHour, Both, None }

/// <summary>All user settings. Stored as JSON in the per-user data folder; secrets are NOT stored here.</summary>
public sealed class AppSettings
{
    /// <summary>2 = the taskbar strip shows weekly usage by default (older files are migrated once in <see cref="Normalize"/>).</summary>
    public int SchemaVersion { get; set; } = CurrentSchema;
    public const int CurrentSchema = 2;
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
    public List<WidgetSetting> TaskbarStripItems { get; set; } =
    [
        new() { Id = "hrm", Visible = true },
        new() { Id = "claude-week", Visible = true },
        new() { Id = "sessions", Visible = true },
        new() { Id = "claude-5h", Visible = false },
    ];
    public static readonly string[] StripItemIds = ["hrm", "claude-week", "sessions", "claude-5h"];

    /// <summary>Which Claude usage window(s) the taskbar strip shows (a view over <see cref="TaskbarStripItems"/>; not stored).
    /// Both windows always stay in the popup and dashboard.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public StripUsage TaskbarStripUsage
    {
        get
        {
            bool V(string id) => TaskbarStripItems.FirstOrDefault(i => i.Id == id)?.Visible == true;
            return (V("claude-week"), V("claude-5h")) switch
            {
                (true, true) => StripUsage.Both,
                (false, true) => StripUsage.FiveHour,
                (false, false) => StripUsage.None,
                _ => StripUsage.Weekly,
            };
        }
        set
        {
            var week = TaskbarStripItems.FirstOrDefault(i => i.Id == "claude-week");
            var five = TaskbarStripItems.FirstOrDefault(i => i.Id == "claude-5h");
            if (week is null || five is null) return;
            // Switching between single windows keeps the usage slot where the user put it.
            var (from, to) = value switch
            {
                StripUsage.Weekly => (five, week),
                StripUsage.FiveHour => (week, five),
                _ => (null, null),
            };
            if (from is { Visible: true } && to is { Visible: false })
            {
                var i = TaskbarStripItems.IndexOf(week);
                var j = TaskbarStripItems.IndexOf(five);
                (TaskbarStripItems[i], TaskbarStripItems[j]) = (TaskbarStripItems[j], TaskbarStripItems[i]);
            }
            week.Visible = value is StripUsage.Weekly or StripUsage.Both;
            five.Visible = value is StripUsage.FiveHour or StripUsage.Both;
        }
    }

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
        TaskbarStripItems = (TaskbarStripItems ?? []).Where(w => StripItemIds.Contains(w.Id)).DistinctBy(w => w.Id).ToList();
        foreach (var id in StripItemIds)
            if (TaskbarStripItems.All(w => w.Id != id)) TaskbarStripItems.Add(new WidgetSetting { Id = id, Visible = id != "claude-5h" });
        if (SchemaVersion < 2)
        {
            // One-time migration: the strip now shows weekly usage by default. A strip that showed only the 5-hour
            // window switches to weekly in the same position; any other choice is left as the user made it.
            if (TaskbarStripUsage == StripUsage.FiveHour) TaskbarStripUsage = StripUsage.Weekly;
            SchemaVersion = 2;
            Migrated = true;
        }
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
