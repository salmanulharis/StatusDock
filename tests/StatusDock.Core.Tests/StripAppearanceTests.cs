using System.Text.Json;
using StatusDock.Core.Common;
using StatusDock.Core.Settings;

namespace StatusDock.Core.Tests;

public class StripAppearanceTests
{
    private static AppSettings Load(string json) => JsonSerializer.Deserialize<AppSettings>(json, JsonDefaults.Options)!.Normalize();

    [Fact]
    public void Defaults_reproduce_the_approved_design()
    {
        var m = StripMetrics.Compute(new StripAppearance(), 40);
        Assert.Equal((12, 18, 18, 7, 11), (m.Text, m.Claude, m.Codex, m.Dot, m.Play));
        Assert.Equal((8, 5, 16), (m.Gap, m.TightGap, m.SeparatorHeight));
        Assert.False(m.Clamped);
    }

    [Fact]
    public void Older_settings_without_appearance_get_defaults_and_keep_everything_else()
    {
        var s = Load("""{"schemaVersion":3,"taskbarStripItems":[{"id":"hrm","visible":false}],"hoverDelayMs":500}""");
        Assert.True(new StripAppearance().SameAs(s.TaskbarStripAppearance));
        Assert.False(s.TaskbarStripItems.Single(i => i.Id == "hrm").Visible);
        Assert.Equal(500, s.HoverDelayMs);
        Assert.False(s.Migrated);
    }

    [Fact]
    public void Out_of_range_or_invalid_values_are_clamped()
    {
        var a = new StripAppearance
        {
            ScalePercent = 400, TextSize = 2, ClaudeIconSize = double.NaN, CodexIconSize = 99,
            AttendanceIconSize = 1, RunningIconSize = 30, Spacing = (StripSpacing)42,
        }.Normalize();
        Assert.Equal(150, a.ScalePercent);
        Assert.Equal(10, a.TextSize);
        Assert.Equal(18, a.ClaudeIconSize);
        Assert.Equal(28, a.CodexIconSize);
        Assert.Equal(5, a.AttendanceIconSize);
        Assert.Equal(18, a.RunningIconSize);
        Assert.Equal(StripSpacing.Normal, a.Spacing);
    }

    [Fact]
    public void Appearance_round_trips_through_the_settings_file()
    {
        var s = new AppSettings();
        s.TaskbarStripAppearance = new StripAppearance { ScalePercent = 125, TextSize = 14.5, ClaudeIconSize = 22, CodexIconSize = 16, Spacing = StripSpacing.Spacious };
        var again = Load(JsonSerializer.Serialize(s, JsonDefaults.Options));
        Assert.True(s.TaskbarStripAppearance.SameAs(again.TaskbarStripAppearance));
    }

    [Fact]
    public void Overall_scale_multiplies_each_individual_size()
    {
        var a = new StripAppearance { ScalePercent = 125, TextSize = 14, ClaudeIconSize = 20, CodexIconSize = 14, AttendanceIconSize = 8, RunningIconSize = 12 };
        var m = StripMetrics.Compute(a, 0);
        Assert.Equal((17.5, 25, 17.5, 10, 15), (m.Text, m.Claude, m.Codex, m.Dot, m.Play));
        Assert.Equal(10, m.Gap);
    }

    [Fact]
    public void Claude_and_Codex_icons_are_sized_independently()
    {
        var m = StripMetrics.Compute(new StripAppearance { ClaudeIconSize = 12, CodexIconSize = 28 }, 40);
        Assert.Equal(12, m.Claude);
        Assert.Equal(28, m.Codex);
    }

    [Fact]
    public void Sizes_too_tall_for_the_taskbar_are_clamped_to_its_height()
    {
        var max = new StripAppearance { ScalePercent = 150, TextSize = 18, ClaudeIconSize = 28, CodexIconSize = 28, AttendanceIconSize = 12, RunningIconSize = 18 };
        var m = StripMetrics.Compute(max, 32); // e.g. a small-icons taskbar: 40 px − 8
        Assert.True(m.Clamped);
        Assert.All(new[] { m.Claude, m.Codex, m.Dot, m.Play, m.SeparatorHeight }, v => Assert.InRange(v, 1, 32));
        Assert.InRange(m.Text * StripMetrics.LineHeightFactor, 1, 32);
        Assert.Equal(18, m.Dot);   // 12 × 1.5 fits, so it is not clamped
    }

    [Theory]
    [InlineData(StripSpacing.Compact, 5, 3)]
    [InlineData(StripSpacing.Normal, 8, 5)]
    [InlineData(StripSpacing.Spacious, 12, 7)]
    public void Tighter_spacing_is_always_available_before_sections_are_dropped(StripSpacing spacing, double gap, double tight)
    {
        var m = StripMetrics.Compute(new StripAppearance { Spacing = spacing }, 40);
        Assert.Equal(gap, m.Gap);
        Assert.Equal(tight, m.TightGap);
        Assert.True(m.TightGap < m.Gap);
    }
}
