using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Threading;
using StatusDock.App.Services;
using StatusDock.App.ViewModels;
using StatusDock.Core.Settings;

namespace StatusDock.App.Views.Pages;

/// <summary>Binds directly to <see cref="AppSettings"/>; any edit is persisted and applied (debounced).</summary>
public partial class SettingsPage : UserControl
{
    private readonly AppHost _host;
    private readonly DispatcherTimer _saveDebounce;

    public SettingsPage(AppHost host)
    {
        _host = host;
        InitializeComponent();
        ThemeCombo.ItemsSource = Enum.GetValues<ThemePreference>();
        EditorCombo.ItemsSource = Enum.GetValues<EditorPreference>();
        StripModeCombo.ItemsSource = Enum.GetValues<StripMode>();
        SpacingCombo.ItemsSource = Enum.GetValues<StripSpacing>();
        _saveDebounce = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(400) };
        _saveDebounce.Tick += (_, _) => { _saveDebounce.Stop(); Persist(); };

        // Any checkbox / combo / text change inside the page schedules a save.
        AddHandler(ToggleButton.CheckedEvent, new RoutedEventHandler((_, _) => ScheduleSave()));
        AddHandler(ToggleButton.UncheckedEvent, new RoutedEventHandler((_, _) => ScheduleSave()));
        AddHandler(Selector.SelectionChangedEvent, new SelectionChangedEventHandler((_, e) =>
        {
            if (e.OriginalSource == SpacingCombo) ApplyAppearance();
            if (e.OriginalSource == StripMonitorsCombo && IsLoaded && DataContext is MainViewModel vm) vm.RebuildStripMonitors();
            ScheduleSave();
        }));
        // Appearance sliders: the strip and the preview update on every step; saving is debounced (ScheduleSave).
        // Only sliders: the page's own scroll bar is a RangeBase too.
        AddHandler(RangeBase.ValueChangedEvent, new RoutedPropertyChangedEventHandler<double>((_, e) =>
        {
            if (e.OriginalSource is not Slider) return;
            ApplyAppearance();
            ScheduleSave();
        }));
        AddHandler(LostFocusEvent, new RoutedEventHandler((_, e) => { if (e.OriginalSource is TextBox) ScheduleSave(); }));
        Loaded += (_, _) =>
        {
            LoadFreeText();
            (DataContext as MainViewModel)?.RebuildStripMonitors();
        };
    }

    private void LoadFreeText()
    {
        ThresholdBox.Text = string.Join(", ", _host.Settings.UsageThresholds);
        ExcludedBox.Text = string.Join(Environment.NewLine, _host.Settings.ExcludedPaths);
    }

    private void ApplyAppearance()
    {
        if (IsLoaded && DataContext is MainViewModel vm) vm.ApplyStripAppearance(_host.Settings.TaskbarStripAppearance);
    }

    private void ResetAppearance_Click(object sender, RoutedEventArgs e)
    {
        _host.Settings.TaskbarStripAppearance = new StripAppearance();
        AppearancePanel.DataContext = _host.Settings.TaskbarStripAppearance; // rebinds the sliders to the defaults
        ApplyAppearance();
        ScheduleSave();
    }

    private void ScheduleSave()
    {
        if (!IsLoaded) return;
        _saveDebounce.Stop();
        _saveDebounce.Start();
    }

    private void Persist()
    {
        _host.SaveSettings();
        ThemeService.Set(_host.Settings.Theme);
    }

    private void Thresholds_LostFocus(object sender, RoutedEventArgs e)
    {
        var values = ThresholdBox.Text.Split([',', ';', ' '], StringSplitOptions.RemoveEmptyEntries)
            .Select(s => int.TryParse(s.Trim().TrimEnd('%'), out var v) ? v : -1).Where(v => v is > 0 and <= 100).ToList();
        _host.UpdateSettings(s => s.UsageThresholds = values);
        ThresholdBox.Text = string.Join(", ", _host.Settings.UsageThresholds);
    }

    private void Excluded_LostFocus(object sender, RoutedEventArgs e)
    {
        var paths = ExcludedBox.Text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).Select(p => p.Trim()).Where(p => p.Length > 0).ToList();
        _host.UpdateSettings(s => s.ExcludedPaths = paths);
    }

    private void WidgetVisibility_Click(object sender, RoutedEventArgs e)
    {
        if (DataContext is MainViewModel vm) vm.SaveWidgetVisibility();
    }

    private void StripItemVisibility_Click(object sender, RoutedEventArgs e)
    {
        if (DataContext is MainViewModel vm) vm.SaveStripVisibility();
    }

    private async void CheckUpdates_Click(object sender, RoutedEventArgs e)
    {
        if (!_host.Profile.AllowUpdates) { UpdateStatus.Text = "Not available in demo mode."; return; }
        UpdateStatus.Text = "Checking…";
        UpdateStatus.Text = await UpdateService.CheckAndOfferAsync(_host.Settings.UpdateFeed, _host.Log);
    }
}
