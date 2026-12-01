using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using StatusDock.App.Interop;
using StatusDock.App.Services;
using StatusDock.App.ViewModels;
using static StatusDock.App.Interop.NativeMethods;

namespace StatusDock.App.Views;

public sealed class WidgetTemplateSelector : DataTemplateSelector
{
    public override DataTemplate? SelectTemplate(object item, DependencyObject container) =>
        item is WidgetViewModel w && container is FrameworkElement fe ? fe.TryFindResource("Widget." + w.Id) as DataTemplate : null;
}

/// <summary>
/// The compact taskbar popup. Two modes:
///  • Hover (opened by NIN_POPUPOPEN): not activated, closes shortly after the pointer leaves icon and popup.
///  • Pinned (opened by click, or after interacting): activated, closes on Esc or when focus moves away.
/// </summary>
public partial class PopupWindow : Window
{
    private readonly DispatcherTimer _leaveTimer;
    private Func<RECT?> _iconRect = () => null;
    private DateTime _outsideSince = DateTime.MaxValue;

    public PopupWindow()
    {
        InitializeComponent();
        _leaveTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(120) };
        _leaveTimer.Tick += (_, _) => CheckPointer();
        SourceInitialized += (_, _) => PopupPlacement.ApplyWindowChrome(new WindowInteropHelper(this).Handle, toolWindow: true, dark: ThemeService.IsDark);
        Deactivated += (_, _) => { if (IsPinned) HideAnimated(); };
        PreviewKeyDown += (_, e) => { if (e.Key == Key.Escape) HideAnimated(); };
        PreviewMouseDown += (_, _) => Pin();
    }

    public bool IsPinned { get; private set; }
    public bool IsOpen => IsVisible;
    public event Action? Opened;

    public void ShowAt(Func<RECT?> iconRect, bool pinned)
    {
        _iconRect = iconRect;
        IsPinned = pinned;
        ShowActivated = pinned;
        // Never taller than the work area of the taskbar's monitor (matters at 175–200 % scaling); widgets scroll.
        MaxHeight = PopupPlacement.MaxHeightDip(iconRect());
        if (!IsVisible)
        {
            Opacity = 0;
            Left = -10000;
            Top = -10000;
            Show();
            UpdateLayout();
        }
        Reposition();
        Opened?.Invoke();
        if (pinned) { Activate(); Focus(); }
        var fade = new DoubleAnimation(Opacity, 1, TimeSpan.FromMilliseconds(130)) { EasingFunction = new QuadraticEase() };
        BeginAnimation(OpacityProperty, fade);
        _outsideSince = DateTime.MaxValue;
        if (!pinned) _leaveTimer.Start(); else _leaveTimer.Stop();
    }

    public void Reposition()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == 0) return;
        var p = PopupPlacement.Compute(_iconRect(), ActualWidth > 0 ? ActualWidth : Width, ActualHeight > 0 ? ActualHeight : 400);
        SetWindowPos(hwnd, HWND_TOPMOST, p.X, p.Y, 0, 0, SWP_NOSIZE | SWP_NOACTIVATE | SWP_SHOWWINDOW);
        // After a DPI change WPF resizes the window; recompute once so we stay anchored correctly.
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
        {
            var p2 = PopupPlacement.Compute(_iconRect(), ActualWidth, ActualHeight);
            if (p2.X != p.X || p2.Y != p.Y) SetWindowPos(hwnd, HWND_TOPMOST, p2.X, p2.Y, 0, 0, SWP_NOSIZE | SWP_NOACTIVATE);
        });
    }

    public void Pin()
    {
        if (IsPinned) return;
        IsPinned = true;
        _leaveTimer.Stop();
        Activate();
    }

    public void HideAnimated()
    {
        if (!IsVisible) return;
        _leaveTimer.Stop();
        var fade = new DoubleAnimation(Opacity, 0, TimeSpan.FromMilliseconds(90));
        fade.Completed += (_, _) => { if (Opacity < 0.05) Hide(); };
        BeginAnimation(OpacityProperty, fade);
        IsPinned = false;
    }

    /// <summary>Hover mode: close when the pointer has been outside both icon and popup for a short grace period.</summary>
    private void CheckPointer()
    {
        if (!IsVisible || IsPinned) { _leaveTimer.Stop(); return; }
        GetCursorPos(out var pt);
        var hwnd = new WindowInteropHelper(this).Handle;
        GetWindowRect(hwnd, out var me);
        var over = me.Contains(pt, 6) || (_iconRect() is { } ir && ir.Contains(pt, 4)) || IsBridgeBetween(pt, me);
        if (over) { _outsideSince = DateTime.MaxValue; return; }
        if (_outsideSince == DateTime.MaxValue) _outsideSince = DateTime.UtcNow;
        else if (DateTime.UtcNow - _outsideSince > TimeSpan.FromMilliseconds(450)) HideAnimated();
    }

    /// <summary>Allow the pointer to travel across the gap between the icon and the popup.</summary>
    private bool IsBridgeBetween(POINT pt, RECT popup)
    {
        if (_iconRect() is not { } icon) return false;
        var bounds = new RECT
        {
            Left = Math.Min(icon.Left, popup.Left), Right = Math.Max(icon.Right, popup.Right),
            Top = Math.Min(icon.Top, popup.Top), Bottom = Math.Max(icon.Bottom, popup.Bottom),
        };
        if (!bounds.Contains(pt)) return false;
        const int slack = 24;
        var inIconColumn = pt.X >= icon.Left - slack && pt.X <= icon.Right + slack; // horizontal taskbars
        var inIconRow = pt.Y >= icon.Top - slack && pt.Y <= icon.Bottom + slack;     // vertical taskbars
        return inIconColumn || inIconRow;
    }
}
