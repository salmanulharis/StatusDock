namespace StatusDock.Core.Taskbar;

/// <summary>One UI element of a taskbar.</summary>
public readonly record struct TaskbarElement(string ClassName, PxRect Bounds, bool IsOffscreen);

/// <summary>The free gap's edges on one taskbar, in physical pixels.</summary>
public readonly record struct TaskbarExtent(int ContentRight, int TrayLeft);

/// <summary>Works out where a taskbar's own buttons end and its tray (or clock) begins.</summary>
public static class TaskbarContent
{
    /// <param name="knownTrayLeft">The tray window's left edge (primary taskbar), or null when it has no tray window:
    /// taskbars on other displays show only a clock, or nothing, which is found among the elements.</param>
    /// <returns>Null when nothing could be measured (the taskbar is hidden or Explorer is still building it).</returns>
    public static TaskbarExtent? Measure(PxRect bar, int? knownTrayLeft, IEnumerable<TaskbarElement> elements)
    {
        var visible = elements.Where(e => !e.IsOffscreen && e.Bounds.Width > 0 && e.Bounds.Height > 0).ToList();
        if (visible.Count == 0) return null;
        var trayLeft = knownTrayLeft ?? visible.Where(e => IsTray(e.ClassName) && e.Bounds.Left >= bar.Left && e.Bounds.Right <= bar.Right + 1)
            .Select(e => e.Bounds.Left).DefaultIfEmpty(bar.Right).Min();
        var right = visible.Where(e => !IsTray(e.ClassName)
                && e.Bounds.Width <= bar.Width / 2.0                                  // containers spanning the bar
                && e.Bounds.Right <= trayLeft + 1 && e.Bounds.Left >= bar.Left - 1)   // tray or outside the bar
            .Select(e => e.Bounds.Right).DefaultIfEmpty(bar.Left).Max();
        return new TaskbarExtent(right, trayLeft);
    }

    /// <summary>Windows 11 "SystemTray.*" elements; Windows 10's clock on secondary taskbars.</summary>
    private static bool IsTray(string className) => className.StartsWith("SystemTray.", StringComparison.Ordinal)
        || className is "TrayNotifyWnd" or "ClockButton" or "TrayClockWClass" or "TrayShowDesktopButtonWClass";
}
