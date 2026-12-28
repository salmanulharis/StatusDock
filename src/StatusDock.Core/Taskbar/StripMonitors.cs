namespace StatusDock.Core.Taskbar;

/// <summary>Which displays show the taskbar strip.</summary>
public enum StripMonitorMode { All, Primary, Selected }

/// <summary>A connected display. <paramref name="Id"/> is stable across restarts and re-ordering (device interface path).</summary>
public sealed record MonitorDescriptor(string Id, string DeviceName, PxRect Bounds, bool IsPrimary, double Scale);

/// <summary>A top-level window as seen in the z-order walk, front to back.</summary>
public readonly record struct ZOrderWindow(PxRect Rect, bool IsTaskbar, bool CanCover);

/// <summary>Pure decisions for showing the strip on several displays.</summary>
public static class StripMonitors
{
    /// <summary>
    /// Whether the strip belongs on <paramref name="monitor"/>. If none of the selected displays is connected (or none is
    /// selected) the primary display is used, so the strip never disappears because a monitor was unplugged.
    /// </summary>
    public static bool IsWanted(MonitorDescriptor monitor, StripMonitorMode mode, IReadOnlyCollection<string> selected,
        IEnumerable<MonitorDescriptor> connected) => mode switch
    {
        StripMonitorMode.Primary => monitor.IsPrimary,
        StripMonitorMode.Selected => connected.Any(m => Contains(selected, m.Id)) ? Contains(selected, monitor.Id) : monitor.IsPrimary,
        _ => true,
    };

    private static bool Contains(IReadOnlyCollection<string> ids, string id) => ids.Contains(id, StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// The display a taskbar belongs to. "Nearest monitor" is wrong for an auto-hidden taskbar when another display sits
    /// below or above: the hidden bar then lies almost entirely on the neighbour. The bar always crosses, or ends at, the
    /// docking edge of its own display, so that edge decides.
    /// </summary>
    public static MonitorDescriptor? Owner(PxRect bar, IReadOnlyList<MonitorDescriptor> monitors)
    {
        var inColumn = monitors.Where(m => bar.Left >= m.Bounds.Left && bar.Right <= m.Bounds.Right).ToList();
        return inColumn.FirstOrDefault(m => m.Bounds.Bottom > bar.Top && m.Bounds.Bottom <= bar.Bottom)
            ?? inColumn.FirstOrDefault(m => m.Bounds.Top >= bar.Top && m.Bounds.Top < bar.Bottom)
            ?? monitors.OrderByDescending(m => Overlap(bar, m.Bounds)).FirstOrDefault(m => Overlap(bar, m.Bounds) > 0);
    }

    /// <summary>
    /// True when a full-screen window is in front of the taskbar on this display. Judged per display, so a full-screen video
    /// on one monitor doesn't hide the strip on the others.
    /// </summary>
    /// <param name="frontToBack">Top-level windows from the front; may end once every taskbar has been seen.</param>
    public static bool IsCovered(PxRect monitor, PxRect taskbar, IEnumerable<ZOrderWindow> frontToBack)
    {
        foreach (var w in frontToBack)
        {
            if (w.IsTaskbar && w.Rect == taskbar) return false;
            if (w.CanCover && w.Rect.Left <= monitor.Left && w.Rect.Top <= monitor.Top &&
                w.Rect.Right >= monitor.Right && w.Rect.Bottom >= monitor.Bottom) return true;
        }
        return false;
    }

    private static long Overlap(PxRect a, PxRect b)
    {
        long w = Math.Min(a.Right, b.Right) - Math.Max(a.Left, b.Left), h = Math.Min(a.Bottom, b.Bottom) - Math.Max(a.Top, b.Top);
        return w > 0 && h > 0 ? w * h : 0;
    }
}
