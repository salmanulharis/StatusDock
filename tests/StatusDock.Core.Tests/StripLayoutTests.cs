using StatusDock.Core.Settings;
using StatusDock.Core.Taskbar;

namespace StatusDock.Core.Tests;

public class StripLayoutTests
{
    // Measured on the development PC: 1920×1080 at 100 %, bottom taskbar 48 px, app buttons end at 1447, tray starts at 1630.
    private static TaskbarSnapshot Bar(int contentRight = 1447, int trayLeft = 1630, double scale = 1, bool autoHide = false,
        bool fullScreen = false, PxRect? taskbar = null) =>
        new(taskbar ?? new PxRect(0, 1032, 1920, 1080), new PxRect(0, 0, 1920, 1080), trayLeft, contentRight, scale, autoHide, fullScreen);

    [Fact]
    public void Placed_in_the_gap_left_of_the_tray_without_touching_buttons_or_tray()
    {
        var p = StripLayout.Compute(Bar(), true, 150);
        Assert.True(p.Visible);
        Assert.Equal(1447 + 6, p.X);                 // starts after the last app button + gap
        Assert.Equal(1630 - 6, p.X + p.Width);       // ends before the tray - gap
        Assert.Equal(1032, p.Y);
        Assert.Equal(48, p.Height);                  // matches the taskbar height
    }

    [Fact]
    public void Hides_when_content_does_not_fit_instead_of_overlapping()
    {
        var p = StripLayout.Compute(Bar(contentRight: 1560), true, 150);
        Assert.False(p.Visible);
        Assert.Equal(StripHiddenReason.NotEnoughSpace, p.Reason);
    }

    [Fact]
    public void Wide_gap_is_capped_so_the_strip_stays_next_to_the_tray()
    {
        var p = StripLayout.Compute(Bar(contentRight: 400), true, 150); // left-aligned taskbar
        Assert.True(p.Visible);
        Assert.Equal(320, p.Width);
        Assert.Equal(1630 - 6, p.X + p.Width);
    }

    [Fact]
    public void Scales_gaps_with_dpi()
    {
        var p = StripLayout.Compute(Bar(scale: 1.5, taskbar: new PxRect(0, 1008, 1920, 1080), contentRight: 1300, trayLeft: 1600), true, 200);
        Assert.True(p.Visible);
        Assert.Equal(1600 - 9, p.X + p.Width);
        Assert.Equal(72, p.Height);
    }

    [Theory]
    [InlineData(false, false, StripHiddenReason.Disabled)]
    [InlineData(true, true, StripHiddenReason.FullScreen)]
    public void Disabled_or_full_screen_hides(bool enabled, bool fullScreen, StripHiddenReason reason)
    {
        var p = StripLayout.Compute(Bar(fullScreen: fullScreen), enabled, 100);
        Assert.False(p.Visible);
        Assert.Equal(reason, p.Reason);
    }

    [Fact]
    public void Auto_hidden_taskbar_hides_the_strip_and_it_returns_with_the_taskbar()
    {
        var hidden = StripLayout.Compute(Bar(autoHide: true, taskbar: new PxRect(0, 1078, 1920, 1126)), true, 100);
        Assert.Equal(StripHiddenReason.TaskbarHidden, hidden.Reason);
        var shown = StripLayout.Compute(Bar(autoHide: true), true, 100);
        Assert.True(shown.Visible);
    }

    [Fact]
    public void Missing_or_vertical_taskbar_or_unknown_layout_hides()
    {
        Assert.Equal(StripHiddenReason.NoTaskbar, StripLayout.Compute(null, true, 100).Reason);
        Assert.Equal(StripHiddenReason.VerticalTaskbar,
            StripLayout.Compute(Bar(taskbar: new PxRect(0, 0, 48, 1080)), true, 100).Reason);
        Assert.Equal(StripHiddenReason.LayoutUnknown,
            StripLayout.Compute(Bar() with { ContentRight = null }, true, 100).Reason);
    }

    [Fact]
    public void Settings_always_contain_every_strip_item_once_with_defaults()
    {
        var s = new AppSettings { TaskbarStripItems = [new() { Id = "sessions" }, new() { Id = "sessions" }, new() { Id = "bogus" }] }.Normalize();
        Assert.Equal(AppSettings.StripItemIds.Order(), s.TaskbarStripItems.Select(i => i.Id).Order());
        Assert.Equal("sessions", s.TaskbarStripItems[0].Id); // user order kept
        Assert.True(new AppSettings().TaskbarStripEnabled);
    }

    [Fact]
    public void New_settings_show_weekly_usage_on_the_strip_by_default()
    {
        var s = new AppSettings().Normalize();
        Assert.Equal(StripUsage.Weekly, s.TaskbarStripUsage);
        Assert.Equal(["hrm", "claude-week", "sessions"], s.TaskbarStripItems.Where(i => i.Visible).Select(i => i.Id));
        Assert.False(s.Migrated);
    }

    [Fact]
    public void Existing_configuration_showing_5_hour_is_migrated_once_to_weekly_in_the_same_position()
    {
        const string v1 = """
        { "schemaVersion": 1, "taskbarStripMode": "Expanded", "hoverDelayMs": 420,
          "taskbarStripItems": [ {"id":"hrm","visible":true}, {"id":"claude-5h","visible":true},
                                 {"id":"sessions","visible":true}, {"id":"claude-week","visible":false} ] }
        """;
        var s = System.Text.Json.JsonSerializer.Deserialize<AppSettings>(v1, Common.JsonDefaults.Options)!.Normalize();
        Assert.True(s.Migrated);
        Assert.Equal(AppSettings.CurrentSchema, s.SchemaVersion);
        Assert.Equal(["hrm", "claude-week", "sessions"], s.TaskbarStripItems.Where(i => i.Visible).Select(i => i.Id));
        Assert.Equal(StripMode.Expanded, s.TaskbarStripMode);   // other settings untouched
        Assert.Equal(420, s.HoverDelayMs);

        // Saved and reloaded: no second migration, and a later user choice of 5-hour sticks.
        s.TaskbarStripUsage = StripUsage.FiveHour;
        var again = System.Text.Json.JsonSerializer.Deserialize<AppSettings>(
            System.Text.Json.JsonSerializer.Serialize(s, Common.JsonDefaults.Options), Common.JsonDefaults.Options)!.Normalize();
        Assert.False(again.Migrated);
        Assert.Equal(StripUsage.FiveHour, again.TaskbarStripUsage);
        Assert.Equal(["hrm", "claude-5h", "sessions"], again.TaskbarStripItems.Where(i => i.Visible).Select(i => i.Id));
    }

    [Fact]
    public void Usage_choice_both_and_none_and_back()
    {
        var s = new AppSettings().Normalize();
        s.TaskbarStripUsage = StripUsage.Both;
        Assert.Equal(StripUsage.Both, s.TaskbarStripUsage);
        s.TaskbarStripUsage = StripUsage.None;
        Assert.Equal(StripUsage.None, s.TaskbarStripUsage);
        s.TaskbarStripUsage = StripUsage.Weekly;
        Assert.Equal(StripUsage.Weekly, s.TaskbarStripUsage);
    }

    [Fact]
    public void A_user_who_already_chose_both_or_weekly_is_not_changed_by_the_migration()
    {
        var s = new AppSettings { SchemaVersion = 1 };
        s.TaskbarStripUsage = StripUsage.Both;
        s.Normalize();
        Assert.Equal(StripUsage.Both, s.TaskbarStripUsage);
    }
}
