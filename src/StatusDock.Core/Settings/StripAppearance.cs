namespace StatusDock.Core.Settings;

public enum StripSpacing { Compact, Normal, Spacious }

/// <summary>
/// Taskbar strip appearance (Settings → Taskbar strip → Appearance). Sizes are in DIPs before the overall scale.
/// Missing in older settings files → defaults, so the existing look is unchanged after an upgrade.
/// </summary>
public sealed class StripAppearance
{
    public const int MinScale = 75, MaxScale = 150;
    public const double MinText = 10, MaxText = 18, DefaultText = 12;
    public const double MinBrandIcon = 12, MaxBrandIcon = 28, DefaultBrandIcon = 18;
    public const double MinAttendanceIcon = 5, MaxAttendanceIcon = 12, DefaultAttendanceIcon = 7;
    public const double MinRunningIcon = 8, MaxRunningIcon = 18, DefaultRunningIcon = 11;

    public int ScalePercent { get; set; } = 100;
    public double TextSize { get; set; } = DefaultText;
    public double ClaudeIconSize { get; set; } = DefaultBrandIcon;
    public double CodexIconSize { get; set; } = DefaultBrandIcon;
    public double AttendanceIconSize { get; set; } = DefaultAttendanceIcon;
    public double RunningIconSize { get; set; } = DefaultRunningIcon;
    public StripSpacing Spacing { get; set; } = StripSpacing.Normal;

    /// <summary>Clamps every value into its range (hand-edited or corrupt files never produce an unusable strip).</summary>
    public StripAppearance Normalize()
    {
        ScalePercent = Math.Clamp(ScalePercent, MinScale, MaxScale);
        TextSize = Clamp(TextSize, MinText, MaxText, DefaultText);
        ClaudeIconSize = Clamp(ClaudeIconSize, MinBrandIcon, MaxBrandIcon, DefaultBrandIcon);
        CodexIconSize = Clamp(CodexIconSize, MinBrandIcon, MaxBrandIcon, DefaultBrandIcon);
        AttendanceIconSize = Clamp(AttendanceIconSize, MinAttendanceIcon, MaxAttendanceIcon, DefaultAttendanceIcon);
        RunningIconSize = Clamp(RunningIconSize, MinRunningIcon, MaxRunningIcon, DefaultRunningIcon);
        if (!Enum.IsDefined(Spacing)) Spacing = StripSpacing.Normal;
        return this;
    }

    public StripAppearance Copy() => (StripAppearance)MemberwiseClone();

    public bool SameAs(StripAppearance o) =>
        ScalePercent == o.ScalePercent && TextSize == o.TextSize && ClaudeIconSize == o.ClaudeIconSize &&
        CodexIconSize == o.CodexIconSize && AttendanceIconSize == o.AttendanceIconSize &&
        RunningIconSize == o.RunningIconSize && Spacing == o.Spacing;

    private static double Clamp(double v, double min, double max, double fallback) =>
        double.IsFinite(v) ? Math.Clamp(Math.Round(v * 2) / 2, min, max) : fallback;
}

/// <summary>Rendered strip dimensions in DIPs: the user's sizes × overall scale, clamped to the taskbar's height.</summary>
public readonly record struct StripMetrics(
    double Text, double Claude, double Codex, double Dot, double Play,
    double Gap, double TightGap, double LeadGap, double SeparatorHeight, bool Clamped, double RowHeight = 0)
{
    /// <summary>Text needs about this many times its em size in line height (Segoe UI ascent + descent).</summary>
    public const double LineHeightFactor = 1.34;

    /// <param name="maxHeight">Usable content height in DIPs (taskbar height minus padding); 0 or less = no limit.</param>
    public static StripMetrics Compute(StripAppearance a, double maxHeight)
    {
        var s = Math.Clamp(a.ScalePercent, StripAppearance.MinScale, StripAppearance.MaxScale) / 100.0;
        var limit = maxHeight > 0 ? maxHeight : double.PositiveInfinity;
        var clamped = false;
        double Fit(double size, double factor = 1)
        {
            var v = Round(size * s);
            if (v * factor <= limit) return v;
            clamped = true;
            return Math.Floor(limit / factor * 2) / 2; // round down so a clamped size never exceeds the limit
        }
        var text = Fit(a.TextSize, LineHeightFactor);
        var claude = Fit(a.ClaudeIconSize);
        var codex = Fit(a.CodexIconSize);
        var dot = Fit(a.AttendanceIconSize);
        var play = Fit(a.RunningIconSize);
        var gap = a.Spacing switch { StripSpacing.Compact => 5, StripSpacing.Spacious => 12, _ => 8 } * s;
        // Even heights centre exactly on the taskbar's mid-line (which falls between two pixel rows).
        var separator = Math.Min(Math.Round(Math.Max(text * 1.25, 12 * s) / 2) * 2, Math.Floor(limit / 2) * 2);
        return new(text, claude, codex, dot, play, Round(gap), Round(Math.Max(2, gap * 0.6)),
            Round((a.Spacing == StripSpacing.Compact ? 4 : a.Spacing == StripSpacing.Spacious ? 7 : 5) * s),
            separator, clamped, double.IsFinite(limit) ? limit : 0);
    }

    private static double Round(double v) => Math.Round(v * 2) / 2; // half-DIP steps keep edges crisp
}
