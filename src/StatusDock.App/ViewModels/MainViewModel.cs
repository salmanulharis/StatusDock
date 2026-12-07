using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using StatusDock.App.Services;
using StatusDock.Core.Common;
using StatusDock.Core.Runtime;
using StatusDock.Core.Integration;
using StatusDock.Core.Providers;
using StatusDock.Core.Sessions;
using StatusDock.Core.Settings;

namespace StatusDock.App.ViewModels;

public sealed partial class WidgetViewModel(string id, string title) : ObservableObject
{
    public string Id { get; } = id;
    public string Title { get; } = title;
    [ObservableProperty] private bool _visible = true;
}

/// <summary>Shared state for the popup and the dashboard. Rebuilt from the monitors on change and on a UI tick.</summary>
public sealed partial class MainViewModel : ObservableObject
{
    private readonly AppHost _host;
    private readonly Action<string> _navigate;
    private IntegrationStatus? _integration;
    private DateTimeOffset _integrationCheckedAt;

    public MainViewModel(AppHost host, Action<string> navigate)
    {
        _host = host;
        _navigate = navigate;
        Projects = new ProjectsViewModel(path => EditorLauncher.Open(path, _host.Settings.Editor, _host.Log));
        RebuildWidgets();
        RebuildStripItems();
    }

    public AppSettings Settings => _host.Settings;
    public HrmViewModel Hrm { get; } = new();
    public UsageViewModel Usage { get; } = new();
    public ProjectsViewModel Projects { get; }
    public ObservableCollection<WidgetViewModel> Widgets { get; } = [];
    public TaskbarStripViewModel Strip { get; } = new();
    public ObservableCollection<WidgetViewModel> StripItems { get; } = [];
    public IReadOnlyList<StripMode> StripModes { get; } = Enum.GetValues<StripMode>();
    public ObservableCollection<ConnectionRow> Connections { get; } = [];
    public string Version => AppHost.AppVersion;
    public string DataFolder => _host.Paths.Root;
    public string HrmOrigin => _host.Settings.HrmOrigin;
    public IReadOnlyList<ThemePreference> Themes { get; } = Enum.GetValues<ThemePreference>();
    public IReadOnlyList<EditorPreference> Editors { get; } = Enum.GetValues<EditorPreference>();

    public sealed record ConnectionRow(string Name, string Status, Brush Brush, string Detail, string Page);

    [ObservableProperty] private string _overallText = "Starting…";
    [ObservableProperty] private Brush _overallBrush = Palette.Neutral;
    [ObservableProperty] private string _nowText = "";

    // Connections page
    [ObservableProperty] private string _claudeIntegrationText = "";
    [ObservableProperty] private Brush _claudeIntegrationBrush = Palette.Neutral;
    [ObservableProperty] private bool _claudeIntegrationInstalled;
    [ObservableProperty] private string _claudeSettingsPath = "";
    [ObservableProperty] private string _claudeCliText = "";
    [ObservableProperty] private string _claudeSignalsText = "";
    [ObservableProperty] private string _integrationMessage = "";
    [ObservableProperty] private string _hrmConnectionText = "";
    [ObservableProperty] private bool _hrmHasKey;
    [ObservableProperty] private string _hrmMessage = "";
    [ObservableProperty] private bool _hrmBusy;
    [ObservableProperty] private bool _showSetup;
    [ObservableProperty] private bool _showTaskbarHint;
    [ObservableProperty] private string _updateText = "";

    // ------------------------------------------------------------------ refresh

    public void Refresh()
    {
        var now = DateTimeOffset.Now;
        var s = _host.Settings;
        NowText = now.ToString("ddd d MMM · HH:mm");

        if (_integration is null || now - _integrationCheckedAt > TimeSpan.FromSeconds(10))
        {
            try { _integration = _host.IntegrationStatus(); } catch { _integration = null; }
            _integrationCheckedAt = now;
            HrmHasKey = _host.HrmHasKey;
            // Shown until dismissed, and hidden automatically once the user has put the icon on the taskbar.
            ShowTaskbarHint = !s.TaskbarHintDismissed && TrayVisibility.IsIconOnTaskbar() != true;
        }
        var installed = _integration?.HooksInstalled == true;

        Hrm.Update(_host.Hrm, s.HrmEnabled && HrmHasKey, s.HrmTargetMinutes, now);
        var statusLineInstalled = _integration?.StatusLine is StatusLineMode.Ours or StatusLineMode.OursChained;
        var hooksWithoutStatusLine = statusLineInstalled && _host.LastHookAt is { } lh && now - lh < TimeSpan.FromHours(12)
                                     && _host.LastStatusLineAt is null;
        Usage.Update(_host.Usage, _host.Tracker.Sessions, installed || statusLineInstalled, now, hooksWithoutStatusLine,
            new UsageRefreshInfo(_host.UsageAutoRefreshAvailable, _host.UsageLastAttemptAt, _host.UsageProblem, _host.UsageRefreshRunning,
                _host.UsageNextAt, _host.UsageConsecutiveFailures));

        var cli = _host.Cli;
        var projectsHealth = cli.Selected is null && cli.LastError is not null && _host.LastHookAt is null
            ? new ProviderHealth(ProviderStatus.Unavailable, "Claude Code not found")
            : cli.LastSuccessAt is null && _host.LastHookAt is null ? new ProviderHealth(ProviderStatus.Connecting, "Looking for sessions")
            : new ProviderHealth(ProviderStatus.Connected, installed ? "Live (hooks + CLI)" : "CLI only (hooks not enabled)", cli.LastSuccessAt);
        var src = installed
            ? $"Live events from Claude Code hooks, reconciled with 'claude agents'{(cli.LastSuccessAt is { } t ? $" ({TimeFormat.Ago(t, now)})" : "")}."
            : "Using 'claude agents' only — enable the Claude Code integration in Connections for immediate updates and waiting/permission detection.";
        var codexSessions = _host.IsDemo ? DemoData.CodexSessions(now) : _host.CodexSessions.Sessions;
        RefreshCodexDisplay(now, codexSessions);
        Projects.Update(_host.Tracker, now, s.RespondedShownAsIdleAfterMinutes, src, projectsHealth, installed, codexSessions);

        // Connections
        ClaudeSettingsPath = _host.Integration.SettingsPath;
        ClaudeIntegrationInstalled = installed;
        (ClaudeIntegrationText, ClaudeIntegrationBrush) = _integration switch
        {
            null => ("Unknown", Palette.Neutral),
            { SettingsParseable: false } => ($"Claude Code settings.json can't be parsed — not modified ({_integration.ParseError})", Palette.Bad),
            { FullyInstalled: true } => ("Enabled — hooks and status line are active" +
                                         (_integration.StatusLine == StatusLineMode.OursChained ? " (your status line is preserved and chained)" : ""), Palette.Ok),
            { HooksInstalled: true, BridgePathMatches: false } => ("Enabled, but pointing to an old StatusDock location — click Enable to repair", Palette.Warn),
            { HooksInstalled: true } => ($"Partially enabled ({_integration.OurHookEvents}/{_integration.ExpectedHookEvents} hooks)", Palette.Warn),
            _ => ("Not enabled", Palette.Neutral),
        };
        ClaudeCliText = cli.Selected is { } sel
            ? $"{sel.Source} {sel.Version}{(cli.LastDuration is { } d ? $" · last query {d.TotalMilliseconds:0} ms" : "")}"
            : cli.LastError ?? "Searching…";
        ClaudeSignalsText = $"Last hook event: {(_host.LastHookAt is { } h ? TimeFormat.Ago(h, now) : "none yet")} · " +
                            $"last status line: {(_host.LastStatusLineAt is { } l ? TimeFormat.Ago(l, now) : "none yet")}";
        HrmConnectionText = !s.HrmEnabled ? "Disabled" : !HrmHasKey ? "Not connected" : Hrm.Health.Summary;

        var rows = new List<ConnectionRow>
        {
            new("HRM attendance", Hrm.Health.Summary, Palette.For(Hrm.Health.Status), Hrm.SyncText, "attendance"),
            new("Claude usage", Usage.Health.Summary, Palette.For(Usage.Health.Status), Usage.SourceText, "usage"),
            new("Claude Code sessions", Projects.Health.Summary, Palette.For(Projects.Health.Status), ClaudeCliText, "projects"),
        };
        if (ShowCodex)
            rows.Add(new("Codex", CodexConnection, CodexBrush, CodexSessionStatus, "codex"));
        HrmViewModel.Sync(Connections, rows);

        // Freshness is judged per integration: older Claude usage values are labelled on the usage widget itself and never
        // make correctly synchronised attendance or session data look stale.
        var statuses = rows.Select(r => r.Brush).ToList();
        var live = new[] { rows[0].Brush, rows[2].Brush };
        var usageOk = rows[1].Brush == Palette.Ok || Usage.Health.Status == ProviderStatus.Stale;
        if (statuses.Contains(Palette.Bad)) { OverallText = "Needs attention"; OverallBrush = Palette.Bad; }
        else if (live.Contains(Palette.Warn)) { OverallText = "Some data is stale"; OverallBrush = Palette.Warn; }
        else if (live.All(b => b == Palette.Ok) && usageOk) { OverallText = "All connected"; OverallBrush = Palette.Ok; }
        else { OverallText = "Partially connected"; OverallBrush = Palette.Accent; }

        ShowSetup = !installed || !HrmHasKey;
        if (_host.IsDemo)
        {
            // Unmistakable: everything shown is invented demo data from an isolated instance.
            OverallText = "Demo data (isolated)";
            OverallBrush = Palette.Waiting;
            ShowSetup = false;
        }
        Strip.Update(s, Hrm, Usage, Projects, s.HrmEnabled && HrmHasKey, ShowCodex,
            _host.IsDemo ? DemoData.CodexUsage(now) : _host.CodexUsage.Usage, codexSessions, now);
    }

    public void InvalidateIntegration() => _integration = null;

    public void RebuildStripItems()
    {
        StripItems.Clear();
        foreach (var w in _host.Settings.TaskbarStripItems)
            StripItems.Add(new WidgetViewModel(w.Id, w.Id switch
            {
                "hrm" => "HRM attendance",
                "claude-week" => "Claude weekly usage",
                "codex-week" => "Codex weekly usage",
                "sessions" => "Running sessions (Claude + Codex)",
                _ => w.Id,
            }) { Visible = w.Visible });
    }

    [RelayCommand]
    private void MoveStripItem(string arg)
    {
        var parts = arg.Split(':');
        if (parts.Length != 2) return;
        var list = _host.Settings.TaskbarStripItems;
        var i = list.FindIndex(w => w.Id == parts[0]);
        var j = parts[1] == "up" ? i - 1 : i + 1;
        if (i < 0 || j < 0 || j >= list.Count) return;
        (list[i], list[j]) = (list[j], list[i]);
        _host.SaveSettings();
        RebuildStripItems();
        Refresh();
    }

    public void SaveStripVisibility()
    {
        foreach (var w in StripItems)
            if (_host.Settings.TaskbarStripItems.FirstOrDefault(x => x.Id == w.Id) is { } s) s.Visible = w.Visible;
        _host.SaveSettings();
        Refresh();
    }

    public void RebuildWidgets()
    {
        Widgets.Clear();
        foreach (var w in _host.Settings.Widgets)
            Widgets.Add(new WidgetViewModel(w.Id, w.Id switch
            {
                "hrm" => "Attendance",
                "claude-usage" => "Claude usage",
                "projects" => "Projects",
                _ => w.Id,
            }) { Visible = w.Visible });
    }

    // ------------------------------------------------------------------ commands

    [RelayCommand] private void Navigate(string page) => _navigate(page);

    [RelayCommand] private static void OpenTaskbarSettings() => TrayVisibility.OpenTaskbarSettings();

    [RelayCommand]
    private void DismissTaskbarHint()
    {
        _host.Settings.TaskbarHintDismissed = true;
        _host.SaveSettings();
        ShowTaskbarHint = false;
    }

    [RelayCommand]
    private void RefreshAll()
    {
        RefreshCodex();
        _host.RequestHrmRefresh();
        _host.RequestCliRefresh(force: true);
        _host.RequestUsageRefresh(); // a genuine usage check (within Claude Code's ~1-minute reuse window it runs right after)
        InvalidateIntegration();
        Refresh();
    }

    /// <summary>Shows the exact planned change and returns true only if the user confirms. Set by the app shell.</summary>
    public Func<IntegrationPreview, bool>? ConfirmIntegrationChange { get; set; }

    [RelayCommand]
    private void EnableClaudeIntegration()
    {
        // 1. Compute the change without writing anything.
        var preview = _host.PreviewIntegration();
        if (!preview.Success) { IntegrationMessage = "Not changed: " + preview.Message; return; }
        if (!preview.Changed) { IntegrationMessage = "Already enabled — nothing to change."; InvalidateIntegration(); Refresh(); return; }

        // 2. Show it; Cancel (or no confirmation UI) leaves every file untouched.
        if (ConfirmIntegrationChange?.Invoke(preview) != true)
        {
            IntegrationMessage = "Cancelled — nothing was changed.";
            return;
        }

        // 3. Apply exactly what was reviewed (refused if settings.json changed in the meantime).
        var r = _host.InstallIntegration(preview.OriginalHash);
        IntegrationMessage = r.Success
            ? r.Changed ? $"{r.Message} Backup: {r.BackupPath ?? "(new file)"}. New Claude Code sessions pick this up automatically; already-open sessions may need a restart."
                        : r.Message
            : "Not changed: " + r.Message;
        InvalidateIntegration();
        Refresh();
    }

    [RelayCommand]
    private void DisableClaudeIntegration()
    {
        var r = _host.RemoveIntegration();
        IntegrationMessage = r.Success ? r.Message + (r.BackupPath is null ? "" : $" Backup: {r.BackupPath}") : "Not changed: " + r.Message;
        InvalidateIntegration();
        Refresh();
    }

    [RelayCommand]
    private void RollbackClaudeIntegration()
    {
        var r = _host.RollbackIntegration();
        IntegrationMessage = r.Success ? r.Message : "Rollback failed: " + r.Message;
        InvalidateIntegration();
        Refresh();
    }

    [RelayCommand]
    private void RescanClaude()
    {
        _host.RequestCliRefresh(force: true);
        _ = _host.Cli.SelectAsync(CancellationToken.None, force: true).ContinueWith(_ => Application.Current.Dispatcher.BeginInvoke(Refresh));
    }

    public async Task ConnectHrmAsync(string origin, string key)
    {
        HrmBusy = true;
        HrmMessage = "Checking the key with HRM (read-only)…";
        try
        {
            var (ok, msg) = await _host.ConnectHrmAsync(origin, key);
            HrmMessage = msg;
            if (ok) { HrmHasKey = true; OnPropertyChanged(nameof(HrmOrigin)); }
        }
        finally
        {
            HrmBusy = false;
            InvalidateIntegration();
            Refresh();
        }
    }

    [RelayCommand]
    private void DisconnectHrm()
    {
        _host.DisconnectHrm();
        HrmHasKey = false;
        HrmMessage = "HRM key removed from Windows Credential Manager.";
        Refresh();
    }

    [RelayCommand]
    private void OpenHrmWebsite() => OpenHrmPage("");

    [RelayCommand]
    private void OpenHrmApiKeys() => OpenHrmPage("/account/integrations");

    private void OpenHrmPage(string path)
    {
        if (!Uri.TryCreate(_host.Settings.HrmOrigin, UriKind.Absolute, out var origin) || origin.Scheme != Uri.UriSchemeHttps)
        {
            HrmMessage = "Enter your HRM address (https://…) and verify a key first.";
            return;
        }
        OpenUrl(origin.GetLeftPart(UriPartial.Authority) + path);
    }

    [RelayCommand]
    private void OpenDataFolder() => OpenUrl(_host.Paths.Root);

    [RelayCommand]
    private void OpenLogs() => OpenUrl(_host.Paths.LogsDir);

    [RelayCommand]
    private void MoveWidget(string arg)
    {
        var parts = arg.Split(':');
        if (parts.Length != 2) return;
        var list = _host.Settings.Widgets;
        var i = list.FindIndex(w => w.Id == parts[0]);
        var j = parts[1] == "up" ? i - 1 : i + 1;
        if (i < 0 || j < 0 || j >= list.Count) return;
        (list[i], list[j]) = (list[j], list[i]);
        _host.SaveSettings();
        RebuildWidgets();
    }

    public void SaveWidgetVisibility()
    {
        foreach (var w in Widgets)
        {
            var s = _host.Settings.Widgets.FirstOrDefault(x => x.Id == w.Id);
            if (s is not null) s.Visible = w.Visible;
        }
        _host.SaveSettings();
    }

    private void OpenUrl(string target)
    {
        try { Process.Start(new ProcessStartInfo(target) { UseShellExecute = true }); }
        catch (Exception ex) { _host.Log.Warn("Open failed", ex); }
    }
}
