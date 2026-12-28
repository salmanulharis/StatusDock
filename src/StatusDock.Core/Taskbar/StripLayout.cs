namespace StatusDock.Core.Taskbar;

/// <summary>A screen rectangle in physical pixels.</summary>
public readonly record struct PxRect(int Left, int Top, int Right, int Bottom)
{
    public int Width => Right - Left;
    public int Height => Bottom - Top;
}

/// <summary>What is known about one display's taskbar right now (each display has its own).</summary>
public sealed record TaskbarSnapshot(
    PxRect Taskbar,
    PxRect Monitor,
    int TrayLeft,
    int? ContentRight,
    double Scale,
    bool AutoHide,
    bool FullScreenAppActive);

public enum StripHiddenReason { None, Disabled, NoTaskbar, VerticalTaskbar, FullScreen, TaskbarHidden, LayoutUnknown, NotEnoughSpace, NoSections, NotSelected }

/// <summary>Where the strip window goes (physical px). The window spans the free gap; content is right-aligned in it.</summary>
public sealed record StripPlacement(bool Visible, StripHiddenReason Reason, int X, int Y, int Width, int Height);

/// <summary>
/// Pure placement logic for the taskbar status strip: the free gap between the taskbar's own content
/// (Start, search, app buttons…) and the system tray. Never overlaps either; hides when there is no room,
/// for vertical or auto-hidden taskbars, and while a full-screen app is active.
/// </summary>
public static class StripLayout
{
    /// <summary>Gap kept free on each side, in DIPs.</summary>
    public const double GapDip = 6;
    /// <summary>The strip never spans more than this, in DIPs (left-aligned taskbars leave a huge gap).</summary>
    public const double MaxWidthDip = 320;

    /// <param name="contentWidthPx">Width the strip's content needs, in physical px.</param>
    public static StripPlacement Compute(TaskbarSnapshot? t, bool enabled, int contentWidthPx)
    {
        if (!enabled) return Hidden(StripHiddenReason.Disabled);
        if (t is null || t.Taskbar.Width <= 0 || t.Taskbar.Height <= 0) return Hidden(StripHiddenReason.NoTaskbar);
        if (t.Taskbar.Height > t.Taskbar.Width) return Hidden(StripHiddenReason.VerticalTaskbar);
        if (t.FullScreenAppActive) return Hidden(StripHiddenReason.FullScreen);

        // Auto-hide: the taskbar slides off the monitor; follow it (visible only while mostly on screen).
        var visibleTop = Math.Max(t.Taskbar.Top, t.Monitor.Top);
        var visibleBottom = Math.Min(t.Taskbar.Bottom, t.Monitor.Bottom);
        if (visibleBottom - visibleTop < t.Taskbar.Height * 0.9) return Hidden(StripHiddenReason.TaskbarHidden);

        if (t.ContentRight is not { } contentRight) return Hidden(StripHiddenReason.LayoutUnknown);
        var gap = (int)Math.Round(GapDip * t.Scale);
        var right = t.TrayLeft - gap;
        var left = Math.Max(contentRight + gap, right - (int)Math.Round(MaxWidthDip * t.Scale));
        var available = right - left;
        if (contentWidthPx <= 0 || available < contentWidthPx) return Hidden(StripHiddenReason.NotEnoughSpace);
        return new StripPlacement(true, StripHiddenReason.None, left, t.Taskbar.Top, available, t.Taskbar.Height);
    }

    public static string Describe(StripHiddenReason r) => r switch
    {
        StripHiddenReason.None => "Shown next to the system tray.",
        StripHiddenReason.Disabled => "Turned off.",
        StripHiddenReason.NoTaskbar => "Hidden: the taskbar could not be found (Explorer restarting?).",
        StripHiddenReason.VerticalTaskbar => "Hidden: vertical taskbars are not supported.",
        StripHiddenReason.FullScreen => "Hidden while a full-screen app is active.",
        StripHiddenReason.TaskbarHidden => "Hidden while the auto-hide taskbar is hidden.",
        StripHiddenReason.LayoutUnknown => "Waiting to measure the taskbar layout…",
        StripHiddenReason.NotEnoughSpace => "Hidden: not enough free space on the taskbar (close some apps or turn off a section).",
        StripHiddenReason.NoSections => "Hidden: every section is turned off (Settings → Taskbar strip).",
        StripHiddenReason.NotSelected => "Not selected for this display.",
        _ => "",
    };

    private static StripPlacement Hidden(StripHiddenReason r) => new(false, r, 0, 0, 0, 0);
}
