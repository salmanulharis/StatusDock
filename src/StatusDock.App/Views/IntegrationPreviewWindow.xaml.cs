using System.Windows;
using System.Windows.Interop;
using StatusDock.App.Interop;
using StatusDock.App.Services;
using StatusDock.Core.Integration;

namespace StatusDock.App.Views;

/// <summary>
/// Shows the exact change the Claude Code integration would make (computed without writing anything) and asks for
/// confirmation. DialogResult is true only when the user clicks "Enable integration"; Cancel/Esc/close leave everything untouched.
/// </summary>
public partial class IntegrationPreviewWindow : Window
{
    public IntegrationPreviewWindow(IntegrationPreview preview)
    {
        InitializeComponent();
        FileText.Text = preview.FileExists ? preview.SettingsPath : $"{preview.SettingsPath} (does not exist yet; it will be created)";
        ChangesList.ItemsSource = preview.Changes;
        KeptList.ItemsSource = preview.Kept;
        KeptTitle.Visibility = KeptList.Visibility = preview.Kept.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        BackupText.Text = preview.FileExists
            ? $"Before writing, the current file is copied unchanged to {preview.BackupDir}\\claude-settings.<date-time>.install.json. " +
              "Connections › Remove later takes out only StatusDock's entries; Restore last backup puts the file back byte for byte. " +
              "If settings.json changes after you open this window, nothing is written and you are asked to review again."
            : $"There is no file to back up. Connections › Remove later takes StatusDock's entries out again. Backups of later changes go to {preview.BackupDir}.";
        AddedBox.Text = preview.AddedJson;
        ResultBox.Text = preview.ResultJson;
        SourceInitialized += (_, _) =>
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd != 0) PopupPlacement.ApplyWindowChrome(hwnd, toolWindow: false, dark: ThemeService.IsDark);
        };
        Loaded += (_, _) => CancelButton.Focus();
    }

    private void Confirm_Click(object sender, RoutedEventArgs e) => DialogResult = true;
    private void Cancel_Click(object sender, RoutedEventArgs e) => DialogResult = false;
}
