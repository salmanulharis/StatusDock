using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;
using StatusDock.App.Interop;
using StatusDock.App.ViewModels;
using StatusDock.Core.Taskbar;
using static StatusDock.App.Interop.NativeMethods;

namespace StatusDock.App.Views;

/// <summary>
/// The persistent taskbar status strip: a non-activating, transparent tool window anchored over the free taskbar gap
/// left of the system tray. Uses only public window APIs (no Explorer injection or modification):
///  • placement from <see cref="TaskbarProbe"/> + <see cref="StripLayout"/>, re-checked every second (250 ms with an
///    auto-hide taskbar), so it follows resolution/DPI changes, taskbar content growing, and Explorer restarts;
///  • it stays above the taskbar by re-asserting TOPMOST only when the taskbar has come in front of it;
///  • it hides for full-screen apps, an auto-hidden taskbar, vertical taskbars, or when there is not enough room.
/// </summary>
public partial class TaskbarStripWindow : Window
{
    private static readonly TimeSpan MeasureEvery = TimeSpan.FromSeconds(3);

    private readonly MainViewModel _vm;
    private readonly Func<bool> _enabled;
    private readonly TaskbarProbe _probe = new();
    private readonly DispatcherTimer _tick;
    private readonly DispatcherTimer _hoverTimer;
    private readonly WinEventProc _onForeground; // kept alive for the hook
    private nint _hook;
    private nint _hwnd;
    private DateTime _lastMeasure = DateTime.MinValue;
    private StripPlacement? _placed;

    public TaskbarStripWindow(MainViewModel vm, Func<bool> enabled)
    {
        InitializeComponent();
        DataContext = vm;
        _vm = vm;
        _enabled = enabled;
        _tick = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(1) };
        _tick.Tick += (_, _) => UpdatePlacement();
        _hoverTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(400) };
        _hoverTimer.Tick += (_, _) => { _hoverTimer.Stop(); if (StripContent.IsMouseOver) HoverOpen?.Invoke(); };
        // A new foreground window usually means an app opened/closed (centred taskbar buttons spread or shrink) or the
        // taskbar was clicked: re-measure soon and make sure the strip is still above the taskbar.
        _onForeground = (_, _, _, _, _, _, _) => Dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
        {
            EnsureAboveTaskbar();
            _lastMeasure = DateTime.UtcNow - MeasureEvery + TimeSpan.FromMilliseconds(400); // measure ~0.4 s later
        });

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
        StripContent.MouseLeftButtonUp += (_, e) => { _hoverTimer.Stop(); Clicked?.Invoke(); e.Handled = true; };
        StripContent.MouseRightButtonUp += (_, e) => { _hoverTimer.Stop(); RightClicked?.Invoke(); e.Handled = true; };
        SizeChanged += (_, _) => { if (IsVisible) UpdatePlacement(); };
        SystemEvents.UserPreferenceChanged += OnUserPreferenceChanged;
        // Appearance changes (Settings sliders) re-measure at once instead of on the next 1 s tick.
        vm.Strip.LookChanged += () => Dispatcher.BeginInvoke(DispatcherPriority.Background, () => { if (_tick.IsEnabled) UpdatePlacement(); });
        ApplyTaskbarTheme();
    }

    public event Action? HoverOpen;
    public event Action? Clicked;
    public event Action? RightClicked;

    public StripHiddenReason Reason { get; private set; } = StripHiddenReason.LayoutUnknown;
    /// <summary>Diagnostics sink: one line whenever the visibility reason changes (no personal data).</summary>
    public Action<string>? Log { get; set; }
    private string? _loggedKey;
    private string? _fitSignature;
    private DateTime _fitAt;
    private StripFit? _lastFit;
    private int _lastFitPx;

    public void Start()
    {
        if (_hook == 0)
            _hook = SetWinEventHook(EVENT_SYSTEM_FOREGROUND, EVENT_SYSTEM_FOREGROUND, 0, _onForeground, 0, 0,
                WINEVENT_OUTOFCONTEXT | WINEVENT_SKIPOWNPROCESS);
        _tick.Start();
        UpdatePlacement();
    }

    public void Stop()
    {
        _tick.Stop();
        if (_hook != 0) { UnhookWinEvent(_hook); _hook = 0; }
        HideStrip(StripHiddenReason.Disabled);
    }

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

    // ------------------------------------------------------------------ placement

    private void UpdatePlacement()
    {
        if (!_enabled()) { HideStrip(StripHiddenReason.Disabled); return; }
        // Every section turned off: no strip (the tray icon, popup and dashboard keep working).
        if (_vm.Strip.Items.Count == 0) { HideStrip(StripHiddenReason.NoSections); return; }

        if (DateTime.UtcNow - _lastMeasure > MeasureEvery)
        {
            _lastMeasure = DateTime.UtcNow;
            _probe.MeasureContentAsync(() => Dispatcher.BeginInvoke(DispatcherPriority.Background, UpdatePlacement));
        }

        var snap = _probe.Snapshot();
        _tick.Interval = snap?.AutoHide == true ? TimeSpan.FromMilliseconds(250) : TimeSpan.FromSeconds(1);

        var scale = snap?.Scale ?? 1.0;
        // Free gap first (content width 1 px = "anything"), then shrink the content until it fits that gap.
        var p = StripLayout.Compute(snap, true, 1);
        // Sizes are DIPs; the taskbar height is physical pixels at the taskbar's scale (no double scaling).
        if (p.Visible) _vm.Strip.SetMaxHeight(p.Height / scale - 2 * ContentInset);
        var (fit, contentPx) = p.Visible ? FitInto(p.Width, p.Height, scale) : (_vm.Strip.Fit, 0);
        if (p.Visible && fit is null) p = StripLayout.Compute(snap, true, int.MaxValue); // even one item doesn't fit

        var logKey = $"{p.Reason}|{fit}";
        if (logKey != _loggedKey)
        {
            _loggedKey = logKey;
            Log?.Invoke($"Taskbar strip: {p.Reason} {fit} (bar {snap?.Taskbar}, trayLeft {snap?.TrayLeft}, contentRight {snap?.ContentRight}, " +
                        $"scale {scale:0.##}, gap {p.Width}px, content {contentPx}px, placed {p.X},{p.Y}, look {_vm.Strip.Look.Describe()})");
        }

        if (!p.Visible) { HideStrip(p.Reason); return; }

        Reason = StripHiddenReason.None;
        var f = fit!.Value;
        _vm.Strip.StatusText = f.Shown < _vm.Strip.Items.Count
            ? $"Shown next to the system tray ({f.Shown} of {_vm.Strip.Items.Count} sections fit the free space; the rest return when there is room)."
            : StripLayout.Describe(Reason) + (f.Tight ? " (narrow layout to fit the free space)" : "");
        if (!IsVisible) Show();
        // Window spans the gap; WPF content is right-aligned, so the stats hug the tray. Position through WPF (in DIPs
        // of the window's current DPI) so WPF doesn't restore its own Left/Top later, then verify the real rect.
        var dpi = VisualTreeHelper.GetDpi(this).DpiScaleX;
        if (_placed != p || !GetWindowRect(_hwnd, out var now) || now.Left != p.X || now.Top != p.Y || now.Width != p.Width || now.Height != p.Height)
        {
            Left = p.X / dpi;
            Top = p.Y / dpi;
            Width = p.Width / dpi;
            Height = p.Height / dpi;
            SetWindowPos(_hwnd, HWND_TOPMOST, p.X, p.Y, p.Width, p.Height, SWP_NOACTIVATE | SWP_SHOWWINDOW);
            _placed = p;
        }
        EnsureAboveTaskbar();
    }

    /// <summary>
    /// Pick the roomiest layout whose content fits <paramref name="availablePx"/>. Re-evaluated only when the gap, the
    /// content or the chosen layout changes (or every 10 s), so a steady strip causes no layout churn.
    /// </summary>
    /// <summary>Vertical margin of the content inside the taskbar (StripContent Margin="0,4").</summary>
    private const double ContentInset = 4;

    private (StripFit? fit, int px) FitInto(int availablePx, int heightPx, double scale)
    {
        var signature = $"{availablePx}|{heightPx}|{_vm.Strip.Summary}|{_vm.Strip.PreferExpanded}|{_vm.Strip.Items.Count}|{_vm.Strip.LookVersion}";
        if (signature == _fitSignature && DateTime.UtcNow - _fitAt < TimeSpan.FromSeconds(10) && _lastFit is { } keep)
            return (keep, _lastFitPx);

        StripFit? chosen = null;
        var px = 0;
        foreach (var level in _vm.Strip.FitLevels())
        {
            _vm.Strip.ApplyFit(level);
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

    private void HideStrip(StripHiddenReason reason)
    {
        Reason = reason;
        _vm.Strip.StatusText = StripLayout.Describe(reason);
        _hoverTimer.Stop();
        if (IsVisible) Hide();
        _placed = null;
    }

    /// <summary>
    /// Clicking the taskbar raises it to the top of the topmost band, which would cover the strip. Only in that case
    /// re-assert TOPMOST (cheap z-order walk; no fighting with other windows that don't overlap the taskbar).
    /// </summary>
    private void EnsureAboveTaskbar()
    {
        if (_hwnd == 0 || !IsVisible) return;
        var taskbar = TaskbarProbe.FindTaskbar();
        if (taskbar == 0) return;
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

    // ------------------------------------------------------------------ appearance

    private void OnUserPreferenceChanged(object? sender, UserPreferenceChangedEventArgs e)
    {
        if (e.Category is UserPreferenceCategory.General or UserPreferenceCategory.Color or UserPreferenceCategory.VisualStyle)
            Dispatcher.BeginInvoke(ApplyTaskbarTheme);
    }

    /// <summary>The taskbar follows the Windows (not app) theme: SystemUsesLightTheme.</summary>
    private void ApplyTaskbarTheme()
    {
        var light = false;
        try
        {
            using var k = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            light = k?.GetValue("SystemUsesLightTheme") is int v && v == 1;
        }
        catch { /* default dark */ }
        _vm.Strip.ApplyTaskbarTheme(light);
    }

    protected override void OnClosed(EventArgs e)
    {
        Stop();
        SystemEvents.UserPreferenceChanged -= OnUserPreferenceChanged;
        base.OnClosed(e);
    }
}
