using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using StatusDock.App.Interop;
using StatusDock.App.Services;
using StatusDock.App.Views.Pages;

namespace StatusDock.App.Views;

/// <summary>Full dashboard. Closing hides it to the tray; pages are created lazily and cached
/// until the app releases the hidden window (see <see cref="Release"/>).</summary>
public partial class DashboardWindow : Window
{
    private readonly Dictionary<string, FrameworkElement> _pages = new();
    private readonly Func<string, FrameworkElement> _factory;

    public DashboardWindow(object viewModel, Func<string, FrameworkElement> factory)
    {
        InitializeComponent();
        DataContext = viewModel;
        _factory = factory;
        // Fit the work area at high display scaling (e.g. 150 % on 1080p leaves ~688 DIPs of height).
        var wa = SystemParameters.WorkArea;
        if (MinHeight > wa.Height - 24) MinHeight = Math.Max(360, wa.Height - 24);
        if (MinWidth > wa.Width - 24) MinWidth = Math.Max(560, wa.Width - 24);
        if (Height > wa.Height - 24) Height = Math.Max(MinHeight, wa.Height - 24);
        if (Width > wa.Width - 24) Width = Math.Max(MinWidth, wa.Width - 24);
        SourceInitialized += (_, _) => ApplyChrome();
        ThemeService.Changed += OnThemeChanged;
    }

    private void OnThemeChanged() => Dispatcher.BeginInvoke(ApplyChrome);

    private bool _release;

    /// <summary>Closes for real, freeing the window and its pages. Opening the dashboard again creates a new one.</summary>
    public void Release()
    {
        _release = true;
        Close();
    }

    protected override void OnClosed(EventArgs e)
    {
        ThemeService.Changed -= OnThemeChanged;
        PageHost.Content = null;
        _pages.Clear();
        DataContext = null;
        base.OnClosed(e);
    }

    public string CurrentPage { get; private set; } = "";

    private void ApplyChrome()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd != 0) PopupPlacement.ApplyWindowChrome(hwnd, toolWindow: false, dark: ThemeService.IsDark);
    }

    public void Navigate(string page)
    {
        foreach (ListBoxItem item in Nav.Items)
            if ((string)item.Tag == page) { Nav.SelectedItem = item; break; }
        ShowPage(page);
    }

    private void Nav_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (Nav.SelectedItem is ListBoxItem { Tag: string page }) ShowPage(page);
    }

    private void ShowPage(string page)
    {
        if (CurrentPage == page && PageHost.Content is not null) return;
        if (!_pages.TryGetValue(page, out var el)) _pages[page] = el = _factory(page);
        CurrentPage = page;
        PageHost.Content = el;
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        // Minimize-to-tray behaviour: the app keeps running; Exit is in the tray menu.
        if (_release) { base.OnClosing(e); return; }
        e.Cancel = true;
        Hide();
    }
}
