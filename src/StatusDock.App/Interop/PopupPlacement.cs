using System.Runtime.InteropServices;
using static StatusDock.App.Interop.NativeMethods;

namespace StatusDock.App.Interop;

public enum TaskbarEdge { Bottom, Top, Left, Right }

/// <summary>
/// Computes where to place the popup next to the tray icon, in physical pixels, on whichever monitor
/// hosts the taskbar the icon is on. Handles any taskbar edge, auto-hide taskbars and mixed DPI.
/// </summary>
public static class PopupPlacement
{
    public const int Gap = 12;

    public readonly record struct Placement(int X, int Y, double DpiScale, TaskbarEdge Edge);

    /// <param name="anchor">Icon rect (physical px) or null to anchor at the cursor.</param>
    /// <param name="widthDip">Popup width in DIPs.</param>
    /// <param name="heightDip">Popup height in DIPs.</param>
    public static Placement Compute(RECT? anchor, double widthDip, double heightDip)
    {
        RECT a;
        if (anchor is { } r) a = r;
        else
        {
            GetCursorPos(out var p);
            a = new RECT { Left = p.X, Top = p.Y, Right = p.X + 1, Bottom = p.Y + 1 };
        }

        var mon = MonitorFromRect(ref a, MONITOR_DEFAULTTONEAREST);
        var mi = new MONITORINFO { cbSize = (uint)Marshal.SizeOf<MONITORINFO>() };
        GetMonitorInfo(mon, ref mi);
        var scale = GetDpiForMonitor(mon, 0, out var dpiX, out _) == 0 ? dpiX / 96.0 : 1.0;

        var w = (int)Math.Ceiling(widthDip * scale);
        var h = (int)Math.Ceiling(heightDip * scale);
        var gap = (int)(Gap * scale);
        var work = mi.rcWork;
        var monitor = mi.rcMonitor;

        var edge = DetectEdge(work, monitor, a);
        int x, y;
        var cx = (a.Left + a.Right) / 2;
        var cy = (a.Top + a.Bottom) / 2;
        switch (edge)
        {
            case TaskbarEdge.Top:
                x = cx - w / 2;
                y = Math.Max(work.Top, a.Bottom) + gap;
                break;
            case TaskbarEdge.Left:
                x = Math.Max(work.Left, a.Right) + gap;
                y = cy - h / 2;
                break;
            case TaskbarEdge.Right:
                x = Math.Min(work.Right, a.Left) - w - gap;
                y = cy - h / 2;
                break;
            default:
                x = cx - w / 2;
                y = Math.Min(work.Bottom, a.Top) - h - gap;
                break;
        }

        // Keep fully inside the work area.
        x = Math.Clamp(x, work.Left + gap, Math.Max(work.Left + gap, work.Right - w - gap));
        y = Math.Clamp(y, work.Top + gap, Math.Max(work.Top + gap, work.Bottom - h - gap));
        return new Placement(x, y, scale, edge);
    }

    /// <summary>Height (in DIPs) of the work area on the monitor that holds the anchor, minus the popup gaps.</summary>
    public static double MaxHeightDip(RECT? anchor)
    {
        RECT a;
        if (anchor is { } r) a = r;
        else { GetCursorPos(out var p); a = new RECT { Left = p.X, Top = p.Y, Right = p.X + 1, Bottom = p.Y + 1 }; }
        var mon = MonitorFromRect(ref a, MONITOR_DEFAULTTONEAREST);
        var mi = new MONITORINFO { cbSize = (uint)Marshal.SizeOf<MONITORINFO>() };
        if (!GetMonitorInfo(mon, ref mi)) return double.PositiveInfinity;
        var scale = GetDpiForMonitor(mon, 0, out var dpiX, out _) == 0 ? dpiX / 96.0 : 1.0;
        return Math.Max(240, mi.rcWork.Height / scale - 2 * Gap - 4);
    }

    private static TaskbarEdge DetectEdge(RECT work, RECT monitor, RECT anchor)
    {
        if (work.Bottom < monitor.Bottom) return TaskbarEdge.Bottom;
        if (work.Top > monitor.Top) return TaskbarEdge.Top;
        if (work.Left > monitor.Left) return TaskbarEdge.Left;
        if (work.Right < monitor.Right) return TaskbarEdge.Right;
        // Auto-hide taskbar: infer from where the icon is.
        var cx = (anchor.Left + anchor.Right) / 2;
        var cy = (anchor.Top + anchor.Bottom) / 2;
        var dBottom = monitor.Bottom - cy;
        var dTop = cy - monitor.Top;
        var dLeft = cx - monitor.Left;
        var dRight = monitor.Right - cx;
        var min = Math.Min(Math.Min(dBottom, dTop), Math.Min(dLeft, dRight));
        return min == dTop ? TaskbarEdge.Top : min == dLeft ? TaskbarEdge.Left : min == dRight ? TaskbarEdge.Right : TaskbarEdge.Bottom;
    }

    public static void ApplyWindowChrome(nint hwnd, bool toolWindow, bool dark)
    {
        if (toolWindow)
        {
            var ex = GetWindowLongPtr(hwnd, GWL_EXSTYLE).ToInt64();
            ex = (ex | WS_EX_TOOLWINDOW) & ~WS_EX_APPWINDOW;
            SetWindowLongPtr(hwnd, GWL_EXSTYLE, (nint)ex);
        }
        var round = DWMWCP_ROUND;
        DwmSetWindowAttribute(hwnd, DWMWA_WINDOW_CORNER_PREFERENCE, ref round, sizeof(int));
        var darkFlag = dark ? 1 : 0;
        DwmSetWindowAttribute(hwnd, DWMWA_USE_IMMERSIVE_DARK_MODE, ref darkFlag, sizeof(int));
    }
}
