using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using StatusDock.App.Interop;
using StatusDock.App.ViewModels;
using StatusDock.Core.Taskbar;
using static StatusDock.App.Interop.NativeMethods;

namespace StatusDock.App.Views;

/// <summary>What a strip window binds to: the shared templates read <c>DataContext.Strip</c>.</summary>
public sealed record StripContext(TaskbarStripViewModel Strip);

/// <summary>
/// The status strip on one display's taskbar: a non-activating, transparent tool window over the free taskbar gap left of
/// the system tray (or clock). It only draws and positions itself; <see cref="TaskbarStrips"/> decides when and where.
/// </summary>
public partial class TaskbarStripWindow : Window
{
    /// <summary>Vertical margin of the content inside the taskbar (StripContent Margin="0,4").</summary>
    private const double ContentInset = 4;

    private readonly TaskbarStripViewModel _strip;
    private readonly DispatcherTimer _hoverTimer;
    private nint _hwnd;
    private StripPlacement? _placed;
    private string? _loggedKey, _fitSignature;
    private DateTime _fitAt;
    private StripFit? _lastFit;
    private int _lastFitPx;

    public TaskbarStripWindow(TaskbarStripViewModel strip, string monitorId)
    {
        InitializeComponent();
        _strip = strip;
        MonitorId = monitorId;
        DataContext = new StripContext(strip);
        _hoverTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(400) };
        _hoverTimer.Tick += (_, _) => { _hoverTimer.Stop(); if (StripContent.IsMouseOver) HoverOpen?.Invoke(this); };

        SourceInitialized += (_, _) =>
        {
            _hwnd = new WindowInteropHelper(this).Handle;
            var ex = GetWindowLongPtr(_hwnd, GWL_EXSTYLE).ToInt64();
            ex = (ex | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE) & ~WS_EX_APPWINDOW;
            SetWindowLongPtr(_hwnd, GWL_EXSTYLE, (nint)ex);
            HwndSource.FromHwnd(_hwnd)?.AddHook(WndProc);
        };
        StripContent.MouseEnter += (_, _) => _hoverTimer.Start();
        StripContent.MouseLeave += (_, _) => _hoverTimer.Stop();
        StripContent.MouseLeftButtonUp += (_, e) => { _hoverTimer.Stop(); Clicked?.Invoke(this); e.Handled = true; };
        StripContent.MouseRightButtonUp += (_, e) => { _hoverTimer.Stop(); RightClicked?.Invoke(); e.Handled = true; };
    }

    public string MonitorId { get; }
    public TaskbarStripViewModel Strip => _strip;
    public event Action<TaskbarStripWindow>? HoverOpen;
    public event Action<TaskbarStripWindow>? Clicked;
    public event Action? RightClicked;
    /// <summary>Diagnostics sink: one line whenever the visibility reason changes (no personal data).</summary>
    public Action<string>? Log { get; set; }

    /// <summary>Screen rect (physical px) of the visible content — the anchor for the summary popup.</summary>
    public RECT? ContentRect()
    {
        if (!IsVisible || _hwnd == 0) return null;
        try
        {
            var tl = StripContent.PointToScreen(new Point(0, 0));
            var br = StripContent.PointToScreen(new Point(StripContent.ActualWidth, StripContent.ActualHeight));
            return new RECT { Left = (int)tl.X, Top = (int)tl.Y, Right = (int)br.X, Bottom = (int)br.Y };
        }
        catch { return null; }
    }

    /// <summary>Fits and places the strip on its taskbar, or hides it.</summary>
    /// <returns>False when the window has to be placed again (it just moved to a display with another scale).</returns>
    public bool Place(TaskbarInfo bar)
    {
        var snap = bar.Snapshot;
        var scale = snap.Scale;
        // Free gap first (content width 1 px = "anything"), then shrink the content until it fits that gap.
        var p = StripLayout.Compute(snap, true, 1);
        // Sizes are DIPs; the taskbar height is physical pixels at the taskbar's scale (no double scaling).
        if (p.Visible) _strip.SetMaxHeight(p.Height / scale - 2 * ContentInset);
        var (fit, contentPx) = p.Visible ? FitInto(p.Width, p.Height, scale) : (_strip.Fit, 0);
        if (p.Visible && fit is null) p = StripLayout.Compute(snap, true, int.MaxValue); // even one item doesn't fit

        var logKey = $"{p.Reason}|{fit}";
        if (logKey != _loggedKey)
        {
            _loggedKey = logKey;
            Log?.Invoke($"Taskbar strip {bar.Monitor.DeviceName}: {p.Reason} {fit} (bar {snap.Taskbar}, trayLeft {snap.TrayLeft}, contentRight {snap.ContentRight}, " +
                        $"scale {scale:0.##}, gap {p.Width}px, content {contentPx}px, placed {p.X},{p.Y}, look {_strip.Look.Describe()})");
        }
        if (!p.Visible) { HideStrip(p.Reason); return true; }

        var f = fit!.Value;
        _strip.StatusText = f.Shown < _strip.Items.Count
            ? $"Shown next to the system tray ({f.Shown} of {_strip.Items.Count} sections fit the free space; the rest return when there is room)."
            : StripLayout.Describe(StripHiddenReason.None) + (f.Tight ? " (narrow layout to fit the free space)" : "");

        // The window spans the gap; WPF content is right-aligned, so the stats hug the tray. It is moved before it is first
        // shown (no flash on another display), and through WPF as well so WPF doesn't restore its own Left/Top later.
        var hwnd = new WindowInteropHelper(this).EnsureHandle();
        if (_placed != p || !IsAt(p))
        {
            SetWindowPos(hwnd, HWND_TOPMOST, p.X, p.Y, p.Width, p.Height, SWP_NOACTIVATE);
            var dpi = VisualTreeHelper.GetDpi(this).DpiScaleX;
            Left = p.X / dpi;
            Top = p.Y / dpi;
            Width = p.Width / dpi;
            Height = p.Height / dpi;
        }
        if (!IsVisible) Show();
        if (_placed != p || !IsAt(p)) SetWindowPos(hwnd, HWND_TOPMOST, p.X, p.Y, p.Width, p.Height, SWP_NOACTIVATE | SWP_SHOWWINDOW);
        _placed = p;
        EnsureAbove(bar.Hwnd);
        return IsAt(p);
    }

    private bool IsAt(StripPlacement p) =>
        GetWindowRect(_hwnd, out var now) && now.Left == p.X && now.Top == p.Y && now.Width == p.Width && now.Height == p.Height;

    /// <summary>
    /// Pick the roomiest layout whose content fits <paramref name="availablePx"/>. Re-evaluated only when the gap, the
    /// content or the appearance changes (and once a minute as a safety net), so a steady strip causes no layout work.
    /// </summary>
    private (StripFit? fit, int px) FitInto(int availablePx, int heightPx, double scale)
    {
        var signature = $"{availablePx}|{heightPx}|{_strip.Summary}|{_strip.PreferExpanded}|{_strip.Items.Count}|{_strip.LookVersion}";
        if (signature == _fitSignature && DateTime.UtcNow - _fitAt < TimeSpan.FromSeconds(60) && _lastFit is { } keep)
            return (keep, _lastFitPx);

        StripFit? chosen = null;
        var px = 0;
        foreach (var level in _strip.FitLevels())
        {
            _strip.ApplyFit(level);
            StripContent.UpdateLayout();
            StripContent.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            px = (int)Math.Ceiling(StripContent.DesiredSize.Width * scale);
            // Compact sizes are already clamped to the taskbar height; the two-line expanded layout may be too tall.
            var tooTall = level.Expanded && StripContent.DesiredSize.Height * scale > heightPx + 0.5; // DesiredSize includes the margin
            if (px <= availablePx && !tooTall) { chosen = level; break; }
        }
        _fitSignature = signature;
        _fitAt = DateTime.UtcNow;
        _lastFit = chosen;
        _lastFitPx = px;
        return (chosen, px);
    }

    public void HideStrip(StripHiddenReason reason)
    {
        _strip.StatusText = StripLayout.Describe(reason);
        _hoverTimer.Stop();
        if (IsVisible) Hide();
        _placed = null;
    }

    /// <summary>
    /// Clicking the taskbar raises it to the top of the topmost band, which would cover the strip. Only in that case
    /// re-assert TOPMOST (cheap z-order walk; no fighting with other windows that don't overlap the taskbar).
    /// </summary>
    public void EnsureAbove(nint taskbar)
    {
        if (_hwnd == 0 || !IsVisible) return;
        for (var h = NativeMethods.GetWindow(_hwnd, GW_HWNDPREV); h != 0; h = NativeMethods.GetWindow(h, GW_HWNDPREV))
        {
            if (h != taskbar) continue;
            SetWindowPos(_hwnd, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
            return;
        }
    }

    private nint WndProc(nint hwnd, int msg, nint wParam, nint lParam, ref bool handled)
    {
        if (msg == WM_MOUSEACTIVATE) { handled = true; return MA_NOACTIVATE; } // never steal focus
        return 0;
    }

    protected override void OnClosed(EventArgs e)
    {
        _hoverTimer.Stop();
        base.OnClosed(e);
    }
}
