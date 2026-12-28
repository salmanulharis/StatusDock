using System.Runtime.InteropServices;
using StatusDock.Core.Taskbar;
using static StatusDock.App.Interop.NativeMethods;

namespace StatusDock.App.Interop;

/// <summary>One display's taskbar: its window, its display and what is currently known about its layout.</summary>
public sealed record TaskbarInfo(nint Hwnd, MonitorDescriptor Monitor, TaskbarSnapshot Snapshot);

/// <summary>
/// Read-only measurement of every taskbar using public APIs only (no injection, no Explorer modification):
///  • Win32 (cheap): taskbar and tray rectangles, displays, DPI, auto-hide and full-screen state.
///  • UI Automation (one batched call per taskbar, background thread): where the taskbar's own content (Start, search,
///    app buttons…) ends and, on displays without a tray window, where the clock starts.
/// </summary>
public sealed class TaskbarProbe
{
    private int _probing;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<nint, TaskbarExtent> _extents = new();
    private IReadOnlyList<MonitorDescriptor>? _monitors;

    /// <summary>Raised on a background thread when a measurement found a different layout.</summary>
    public event Action? ContentChanged;

    /// <summary>Connected displays; cached until <see cref="InvalidateMonitors"/>.</summary>
    public IReadOnlyList<MonitorDescriptor> Monitors => _monitors ??= EnumerateMonitors();
    public void InvalidateMonitors() => _monitors = null;

    /// <summary>The primary taskbar first, then one per additional display (when Windows shows taskbars on all displays).</summary>
    public static List<nint> FindTaskbars()
    {
        var list = new List<nint>(4);
        var primary = FindWindow("Shell_TrayWnd", null);
        if (primary != 0) list.Add(primary);
        nint h = 0;
        while ((h = FindWindowEx(0, h, "Shell_SecondaryTrayWnd", null)) != 0 && list.Count < 32)
            if (IsWindowVisible(h)) list.Add(h);
        return list;
    }

    public List<TaskbarInfo> Snapshot()
    {
        var bars = new List<(nint hwnd, PxRect rect, MonitorDescriptor monitor)>(4);
        foreach (var h in FindTaskbars())
            if (GetWindowRect(h, out var r) && StripMonitors.Owner(ToPx(r), Monitors) is { } m && bars.All(b => b.monitor != m))
                bars.Add((h, ToPx(r), m));
        foreach (var gone in _extents.Keys.Where(k => bars.All(b => b.hwnd != k)).ToList()) _extents.TryRemove(gone, out _);
        if (bars.Count == 0) return [];

        var abd = new APPBARDATA { cbSize = (uint)Marshal.SizeOf<APPBARDATA>() };
        var autoHide = ((uint)SHAppBarMessage(ABM_GETSTATE, ref abd) & ABS_AUTOHIDE) != 0;
        var presenting = SHQueryUserNotificationState(out var quns) == 0 && quns == QUNS_PRESENTATION_MODE;
        var order = FrontToBack(bars.ConvertAll(b => b.hwnd));
        return bars.ConvertAll(b =>
        {
            TaskbarExtent? extent = _extents.TryGetValue(b.hwnd, out var e) ? e : null;
            return new TaskbarInfo(b.hwnd, b.monitor, new TaskbarSnapshot(b.rect, b.monitor.Bounds,
                TrayWindowLeft(b.hwnd) ?? extent?.TrayLeft ?? b.rect.Right, extent?.ContentRight, b.monitor.Scale, autoHide,
                presenting || StripMonitors.IsCovered(b.monitor.Bounds, b.rect, order)));
        });
    }

    /// <summary>Re-measure the content of the given taskbars on a background thread (at most one run at a time).</summary>
    /// <returns>False when a run is already in progress; the caller asks again later.</returns>
    public bool MeasureContentAsync(IReadOnlyList<nint> taskbars)
    {
        if (Interlocked.Exchange(ref _probing, 1) == 1) return false;
        Task.Run(() =>
        {
            var any = false;
            try
            {
                foreach (var h in taskbars)
                {
                    try
                    {
                        if (!GetWindowRect(h, out var r)) continue;
                        var measured = TaskbarContent.Measure(ToPx(r), TrayWindowLeft(h),
                            UiaReader.Descendants(h));
                        if (measured is not { } m || _extents.TryGetValue(h, out var old) && old == m) continue;
                        _extents[h] = m;
                        any = true;
                    }
                    catch { /* Explorer restarting or UI Automation unavailable: keep the last value */ }
                }
            }
            finally
            {
                Interlocked.Exchange(ref _probing, 0);
                if (any) ContentChanged?.Invoke();
            }
        });
        return true;
    }

    private static int? TrayWindowLeft(nint taskbar)
    {
        var tray = FindWindowEx(taskbar, 0, "TrayNotifyWnd", null);
        return tray != 0 && GetWindowRect(tray, out var r) && r.Width > 0 ? r.Left : null;
    }

    /// <summary>Visible top-level windows from the front, up to the last taskbar (normally only a few topmost windows).</summary>
    private static List<ZOrderWindow> FrontToBack(List<nint> taskbars)
    {
        var list = new List<ZOrderWindow>();
        var remaining = taskbars.Count;
        var h = GetTopWindow(0);
        for (var i = 0; h != 0 && remaining > 0 && i < 4096; i++, h = NativeMethods.GetWindow(h, GW_HWNDNEXT))
        {
            if (taskbars.Contains(h))
            {
                remaining--;
                if (GetWindowRect(h, out var tb)) list.Add(new ZOrderWindow(ToPx(tb), true, false));
            }
            else if (IsWindowVisible(h) && GetWindowRect(h, out var r) && r.Width >= 640 && r.Height >= 480 && IsAppWindow(h))
                list.Add(new ZOrderWindow(ToPx(r), false, true));
        }
        return list;
    }

    /// <summary>Overlays (click-through, non-activating, tool windows) and the shell's own full-size surfaces never count as full-screen apps.</summary>
    private static bool IsAppWindow(nint h)
    {
        var ex = GetWindowLongPtr(h, GWL_EXSTYLE).ToInt64();
        if ((ex & (WS_EX_TRANSPARENT | WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW)) != 0 || IsIconic(h)) return false;
        if (DwmGetWindowAttribute(h, DWMWA_CLOAKED, out var cloaked, sizeof(int)) == 0 && cloaked != 0) return false;
        var name = new char[64];
        var cls = new string(name, 0, GetClassName(h, name, name.Length));
        return cls is not ("Progman" or "WorkerW" or "Windows.UI.Core.CoreWindow" or "XamlExplorerHostIslandWindow" or "MultitaskingViewFrame" or "ForegroundStaging");
    }

    private static unsafe IReadOnlyList<MonitorDescriptor> EnumerateMonitors()
    {
        var list = new List<MonitorDescriptor>();
        for (uint i = 0; ; i++)
        {
            var adapter = new DISPLAY_DEVICE { cb = (uint)Marshal.SizeOf<DISPLAY_DEVICE>() };
            if (!EnumDisplayDevices(null, i, ref adapter, 0)) break;
            if ((adapter.StateFlags & DISPLAY_DEVICE_ATTACHED_TO_DESKTOP) == 0) continue;
            var mode = new DEVMODE { dmSize = (ushort)Marshal.SizeOf<DEVMODE>() };
            if (!EnumDisplaySettings(adapter.DeviceName, ENUM_CURRENT_SETTINGS, ref mode)) continue;
            // The monitor handle gives exact bounds in this process's (per-monitor aware) coordinates.
            var handle = MonitorFromPoint(new POINT { X = mode.dmPositionX, Y = mode.dmPositionY }, 0);
            var info = new MONITORINFO { cbSize = (uint)Marshal.SizeOf<MONITORINFO>() };
            if (handle == 0 || !GetMonitorInfo(handle, ref info)) continue;
            var bounds = ToPx(info.rcMonitor);
            if (list.Any(m => m.Bounds == bounds)) continue; // mirrored displays share one desktop area
            var monitor = new DISPLAY_DEVICE { cb = (uint)Marshal.SizeOf<DISPLAY_DEVICE>() };
            var id = EnumDisplayDevices(adapter.DeviceName, 0, ref monitor, EDD_GET_DEVICE_INTERFACE_NAME) && monitor.DeviceID.Length > 0
                ? monitor.DeviceID : adapter.DeviceName;
            var scale = GetDpiForMonitor(handle, 0, out var dpi, out _) == 0 ? dpi / 96.0 : 1.0;
            list.Add(new MonitorDescriptor(id, adapter.DeviceName, bounds, (info.dwFlags & MONITORINFOF_PRIMARY) != 0, scale));
        }
        return list;
    }

    private static PxRect ToPx(RECT r) => new(r.Left, r.Top, r.Right, r.Bottom);
}
