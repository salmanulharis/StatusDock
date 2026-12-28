using StatusDock.Core.Settings;
using StatusDock.Core.Taskbar;

namespace StatusDock.Core.Tests;

public class MultiMonitorTests
{
    private static readonly MonitorDescriptor Primary = new("path-A", @"\\.\DISPLAY2", new(0, 0, 1920, 1080), true, 1.0);
    private static readonly MonitorDescriptor Right = new("path-B", @"\\.\DISPLAY1", new(1920, 0, 5760, 2160), false, 2.0);
    private static readonly MonitorDescriptor Below = new("path-C", @"\\.\DISPLAY3", new(0, 1080, 1920, 2160), false, 1.0);

    [Fact]
    public void Each_mode_picks_its_displays()
    {
        MonitorDescriptor[] all = [Primary, Right, Below];
        List<string> Shown(StripMonitorMode mode, params string[] ids) =>
            all.Where(m => StripMonitors.IsWanted(m, mode, ids, all)).Select(m => m.Id).ToList();
        Assert.Equal(["path-A", "path-B", "path-C"], Shown(StripMonitorMode.All));
        Assert.Equal(["path-A"], Shown(StripMonitorMode.Primary, "path-B"));
        Assert.Equal(["path-B", "path-C"], Shown(StripMonitorMode.Selected, "PATH-B", "path-C"));
    }

    [Fact]
    public void Selected_falls_back_to_the_primary_display_until_a_chosen_one_is_connected_again()
    {
        string[] chosen = ["path-B"];
        Assert.True(StripMonitors.IsWanted(Primary, StripMonitorMode.Selected, chosen, [Primary, Below]));
        Assert.False(StripMonitors.IsWanted(Below, StripMonitorMode.Selected, chosen, [Primary, Below]));
        Assert.False(StripMonitors.IsWanted(Primary, StripMonitorMode.Selected, chosen, [Primary, Right]));
        Assert.True(StripMonitors.IsWanted(Primary, StripMonitorMode.Selected, [], [Primary, Right]));
    }

    [Theory]
    [InlineData(0, 1032, 1920, 1080, "path-A")]    // shown
    [InlineData(0, 1078, 1920, 1126, "path-A")]    // auto-hidden: lies on the display below
    [InlineData(0, 2112, 1920, 2160, "path-C")]
    [InlineData(1920, 2064, 5760, 2160, "path-B")] // 200 %
    public void Taskbar_belongs_to_the_display_whose_edge_it_is_docked_to(int l, int t, int r, int b, string expected)
        => Assert.Equal(expected, StripMonitors.Owner(new(l, t, r, b), [Below, Right, Primary])?.Id);

    [Fact]
    public void Taskbar_outside_every_display_has_no_owner()
        => Assert.Null(StripMonitors.Owner(new(9000, 9000, 9100, 9048), [Primary, Right]));

    [Fact]
    public void Full_screen_is_judged_per_display()
    {
        PxRect barA = new(0, 1032, 1920, 1080), barB = new(1920, 2064, 5760, 2160);
        ZOrderWindow[] order = [new(Right.Bounds, false, true), new(barB, true, false), new(barA, true, false)];
        Assert.True(StripMonitors.IsCovered(Right.Bounds, barB, order));
        Assert.False(StripMonitors.IsCovered(Primary.Bounds, barA, order));
        // Behind the taskbar (a normal maximised borderless window) or not able to cover (cloaked, tool window): not covered.
        Assert.False(StripMonitors.IsCovered(Right.Bounds, barB, order.Reverse()));
        Assert.False(StripMonitors.IsCovered(Right.Bounds, barB, [new(Right.Bounds, false, false), new(barB, true, false)]));
    }

    [Fact]
    public void Primary_taskbar_is_measured_up_to_its_tray_window()
    {
        PxRect bar = new(0, 1032, 1920, 1080);
        var extent = TaskbarContent.Measure(bar, 1630,
        [
            new("Taskbar.TaskbarFrameAutomationPeer", bar, false),
            new("Taskbar.TaskListButtonAutomationPeer", new(600, 1032, 644, 1080), false),
            new("Taskbar.TaskListButtonAutomationPeer", new(644, 1032, 700, 1080), false),
            new("Taskbar.TaskListButtonAutomationPeer", new(700, 1032, 760, 1080), true),
            new("SystemTray.OmniButton", new(1700, 1032, 1800, 1080), false),
        ]);
        Assert.Equal(new TaskbarExtent(700, 1630), extent);
    }

    [Fact]
    public void Secondary_taskbar_ends_at_its_clock_or_at_its_own_edge()
    {
        PxRect bar = new(1920, 1032, 3840, 1080);
        TaskbarElement app = new("Taskbar.TaskListButtonAutomationPeer", new(3301, 1032, 3345, 1080), false);
        Assert.Equal(new TaskbarExtent(3345, 3762), TaskbarContent.Measure(bar, null, [app, new("SystemTray.OmniButton", new(3762, 1032, 3832, 1080), false)]));
        Assert.Equal(new TaskbarExtent(3345, 3840), TaskbarContent.Measure(bar, null, [app]));
        Assert.Null(TaskbarContent.Measure(bar, null, [app with { IsOffscreen = true }]));
    }

    [Fact]
    public void Settings_from_older_versions_show_the_strip_on_every_display_and_keep_everything_else()
    {
        using var dir = new TempDir();
        var path = dir.Combine("settings.json");
        File.WriteAllText(path, """{"schemaVersion":3,"taskbarStripEnabled":true,"taskbarStripItems":[{"id":"sessions","visible":false}]}""");
        var s = AppSettings.Load(path);
        Assert.Equal(StripMonitorMode.All, s.TaskbarStripMonitors);
        Assert.Empty(s.TaskbarStripSelectedMonitors);
        Assert.False(s.TaskbarStripItems.Single(i => i.Id == "sessions").Visible);
    }

    [Fact]
    public void Monitor_settings_are_cleaned_up()
    {
        var s = new AppSettings { TaskbarStripMonitors = (StripMonitorMode)9, TaskbarStripSelectedMonitors = ["a", "A", " ", "b"] }.Normalize();
        Assert.Equal(StripMonitorMode.All, s.TaskbarStripMonitors);
        Assert.Equal(["a", "b"], s.TaskbarStripSelectedMonitors);
    }
}
