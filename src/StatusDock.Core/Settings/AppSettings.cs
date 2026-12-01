using System.Text.Json;
using StatusDock.Core.Common;

namespace StatusDock.Core.Settings;

public enum ThemePreference { System, Light, Dark }
public enum EditorPreference { Cursor, VSCode, Explorer }

/// <summary>All user settings. Stored as JSON in the per-user data folder; secrets are NOT stored here.</summary>
public sealed class AppSettings
{
    public int SchemaVersion { get; set; } = 1;

    // General
    public bool LaunchAtStartup { get; set; } = true;
    public bool ShowDashboardOnLaunch { get; set; }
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

    // HRM
    public string HrmOrigin { get; set; } = "https://hrm.example.com";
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
