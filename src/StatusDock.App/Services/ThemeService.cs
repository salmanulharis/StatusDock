using System.Windows;
using Microsoft.Win32;
using StatusDock.Core.Settings;

namespace StatusDock.App.Services;

/// <summary>Applies light/dark tokens (Themes/*.xaml) and WPF's Fluent ThemeMode; follows the system when set to System.</summary>
public static class ThemeService
{
    private static ThemePreference _pref = ThemePreference.System;
    public static bool IsDark { get; private set; }
    private static bool? _applied;
    public static event Action? Changed;

    public static void Initialize(ThemePreference pref)
    {
        _pref = pref;
        Apply();
        SystemEvents.UserPreferenceChanged += (_, e) =>
        {
            if (e.Category is UserPreferenceCategory.General or UserPreferenceCategory.Color && _pref == ThemePreference.System)
                Application.Current?.Dispatcher.BeginInvoke(Apply);
        };
    }

    public static void Set(ThemePreference pref)
    {
        _pref = pref;
        Apply();
    }

    private static void Apply()
    {
        var dark = _pref switch
        {
            ThemePreference.Dark => true,
            ThemePreference.Light => false,
            _ => !AppsUseLightTheme(),
        };
        var app = Application.Current;
        if (app is null) return;
        // Re-applying an unchanged theme re-templates every window (scroll positions reset, list items regenerate),
        // so only act on a real change. Settings saves and frequent system "General" notifications land here.
        if (_applied == dark) return;
        _applied = dark;
        IsDark = dark;
#pragma warning disable WPF0001
        app.ThemeMode = dark ? ThemeMode.Dark : ThemeMode.Light;
#pragma warning restore WPF0001
        // Swap our token dictionary (identified by content, since ThemeMode merges its own dictionaries too).
        var dicts = app.Resources.MergedDictionaries;
        var uri = new Uri(dark ? "Themes/Dark.xaml" : "Themes/Light.xaml", UriKind.Relative);
        var fresh = new ResourceDictionary { Source = uri };
        var existing = dicts.FirstOrDefault(d => d.Contains("SD.Background"));
        if (existing is null) dicts.Add(fresh);
        else dicts[dicts.IndexOf(existing)] = fresh;
        Changed?.Invoke();
    }

    public static bool AppsUseLightTheme()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            return key?.GetValue("AppsUseLightTheme") is not int v || v == 1;
        }
        catch { return true; }
    }
}
