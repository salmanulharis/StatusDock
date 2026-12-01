using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using StatusDock.App.Interop;
using StatusDock.App.Services;
using StatusDock.App.Views.Pages;

namespace StatusDock.App.Views;

/// <summary>Full dashboard. Closing hides it to the tray; pages are created lazily and cached.</summary>
public partial class DashboardWindow : Window
{
    private readonly Dictionary<string, FrameworkElement> _pages = new();
    private readonly Func<string, FrameworkElement> _factory;

    public DashboardWindow(object viewModel, Func<string, FrameworkElement> factory)
    {
        InitializeComponent();
        DataContext = viewModel;
        _factory = factory;
        SourceInitialized += (_, _) => ApplyChrome();
        ThemeService.Changed += () => Dispatcher.BeginInvoke(ApplyChrome);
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
        e.Cancel = true;
        Hide();
    }
}
