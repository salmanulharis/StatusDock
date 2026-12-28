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
    private static bool _windowTheme;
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

    /// <summary>
    /// Loads WPF's Fluent control theme. Called before the first popup, dashboard, dialog or menu: the tray icon and the
    /// strips don't use it, so a normal background start doesn't spend the time and memory on it.
    /// WPF fixes its default font size at first use (14 with Fluent, otherwise 12), so windows and menus set 14 themselves.
    /// </summary>
    public static void EnsureWindowTheme()
    {
        if (_windowTheme) return;
        _windowTheme = true;
        _applied = null;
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
        var changed = _applied is not null || IsDark != dark;
        _applied = dark;
        IsDark = dark;
#pragma warning disable WPF0001
        if (_windowTheme) app.ThemeMode = dark ? ThemeMode.Dark : ThemeMode.Light;
#pragma warning restore WPF0001
        // Swap our token dictionary (identified by content, since ThemeMode merges its own dictionaries too).
        var dicts = app.Resources.MergedDictionaries;
        var uri = new Uri(dark ? "Themes/Dark.xaml" : "Themes/Light.xaml", UriKind.Relative);
        var fresh = new ResourceDictionary { Source = uri };
        var existing = dicts.FirstOrDefault(d => d.Contains("SD.Background"));
        if (existing is null) dicts.Add(fresh);
        else dicts[dicts.IndexOf(existing)] = fresh;
        if (changed) Changed?.Invoke();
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
