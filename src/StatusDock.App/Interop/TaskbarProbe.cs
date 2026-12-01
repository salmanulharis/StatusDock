using System.Runtime.InteropServices;
using System.Windows.Automation;
using StatusDock.Core.Taskbar;
using static StatusDock.App.Interop.NativeMethods;

namespace StatusDock.App.Interop;

/// <summary>
/// Read-only measurement of the primary taskbar using public APIs only (no injection, no Explorer modification):
///  • Win32 (cheap, every tick): taskbar and tray rectangles, monitor, DPI, auto-hide and full-screen state.
///  • UI Automation (≈15 ms, background thread, every few seconds): where the taskbar's own content (Start, search,
///    app buttons…) ends, so the strip never covers it. Windows 11 draws these in XAML, so Win32 rects don't say.
/// </summary>
public sealed class TaskbarProbe
{
    private int _probing;
    private nint _probedFor;

    /// <summary>Right edge (physical px) of the taskbar's own content left of the tray; null until first measured.</summary>
    public int? ContentRight { get; private set; }
    public DateTime ContentMeasuredAt { get; private set; }

    public static nint FindTaskbar() => FindWindow("Shell_TrayWnd", null);

    public TaskbarSnapshot? Snapshot()
    {
        var tb = FindTaskbar();
        if (tb == 0 || !GetWindowRect(tb, out var r)) return null;
        if (tb != _probedFor) { ContentRight = null; } // Explorer restarted: re-measure
        var tray = FindWindowEx(tb, 0, "TrayNotifyWnd", null);
        var trayLeft = tray != 0 && GetWindowRect(tray, out var tr) && tr.Width > 0 ? tr.Left : r.Right - 200;

        var mon = MonitorFromWindow(tb, MONITOR_DEFAULTTONEAREST);
        var mi = new MONITORINFO { cbSize = (uint)Marshal.SizeOf<MONITORINFO>() };
        GetMonitorInfo(mon, ref mi);
        var scale = GetDpiForMonitor(mon, 0, out var dpiX, out _) == 0 ? dpiX / 96.0 : 1.0;

        var abd = new APPBARDATA { cbSize = (uint)Marshal.SizeOf<APPBARDATA>() };
        var autoHide = ((uint)SHAppBarMessage(ABM_GETSTATE, ref abd) & ABS_AUTOHIDE) != 0;
        var fullScreen = SHQueryUserNotificationState(out var quns) == 0 && quns is 2 or 3 or 4;

        return new TaskbarSnapshot(
            new PxRect(r.Left, r.Top, r.Right, r.Bottom),
            new PxRect(mi.rcMonitor.Left, mi.rcMonitor.Top, mi.rcMonitor.Right, mi.rcMonitor.Bottom),
            trayLeft, ContentRight, scale, autoHide, fullScreen);
    }

    /// <summary>Re-measure the taskbar content extent on a background thread (at most one probe at a time).</summary>
    public void MeasureContentAsync(Action? done = null)
    {
        if (Interlocked.Exchange(ref _probing, 1) == 1) return;
        var tb = FindTaskbar();
        Task.Run(() =>
        {
            try
            {
                if (tb == 0) return;
                var right = MeasureContentRight(tb);
                _probedFor = tb;
                if (right is not null) { ContentRight = right; ContentMeasuredAt = DateTime.UtcNow; }
            }
            catch { /* Explorer restarting or UIA unavailable: keep the last value */ }
            finally
            {
                Interlocked.Exchange(ref _probing, 0);
                done?.Invoke();
            }
        });
    }

    private static int? MeasureContentRight(nint taskbar)
    {
        if (!GetWindowRect(taskbar, out var bar)) return null;
        var tray = FindWindowEx(taskbar, 0, "TrayNotifyWnd", null);
        var trayLeft = tray != 0 && GetWindowRect(tray, out var tr) && tr.Width > 0 ? tr.Left : bar.Right;
        var root = AutomationElement.FromHandle(taskbar);
        var all = root.FindAll(TreeScope.Descendants, Condition.TrueCondition);
        int? right = null;
        foreach (AutomationElement e in all)
        {
            AutomationElement.AutomationElementInformation c;
            try { c = e.Current; } catch { continue; }
            if (c.IsOffscreen || c.ClassName?.StartsWith("SystemTray.", StringComparison.Ordinal) == true) continue;
            var b = c.BoundingRectangle;
            if (b.IsEmpty || b.Width <= 0 || b.Height <= 0) continue;
            if (b.Width > bar.Width / 2.0) continue;                          // containers spanning the bar
            if (b.Right > trayLeft + 1 || b.Left < bar.Left - 1) continue;    // tray or outside the bar
            var r = (int)Math.Ceiling(b.Right);
            if (right is null || r > right) right = r;
        }
        return right ?? bar.Left; // empty taskbar: everything up to the tray is free
    }
}
