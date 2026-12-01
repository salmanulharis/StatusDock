using System.Windows;
using System.Windows.Controls;
using StatusDock.App.ViewModels;

namespace StatusDock.App.Views.Pages;

public partial class ConnectionsPage : UserControl
{
    public ConnectionsPage() => InitializeComponent();

    private async void Connect_Click(object sender, RoutedEventArgs e)
    {
        if (DataContext is not MainViewModel vm) return;
        var key = KeyBox.Password;
        if (string.IsNullOrWhiteSpace(key)) { vm.HrmMessage = "Paste your HRM API key first."; return; }
        await vm.ConnectHrmAsync(OriginBox.Text, key);
        if (vm.HrmHasKey) KeyBox.Clear(); // never keep the secret in the UI longer than needed
    }
}
