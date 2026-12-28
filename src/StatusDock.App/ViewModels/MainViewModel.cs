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
using StatusDock.Core.Taskbar;

namespace StatusDock.App.ViewModels;

public sealed partial class WidgetViewModel(string id, string title) : ObservableObject
{
    public string Id { get; } = id;
    public string Title { get; } = title;
    [ObservableProperty] private bool _visible = true;
}

/// <summary>One connected display in Settings.</summary>
public sealed record MonitorChoiceViewModel(string Id, string Title, bool Selected, Action<string, bool> Choose)
{
    private bool _selected = Selected;
    // Reacts to the value rather than to a click, so it also works from a screen reader.
    public bool IsSelected
    {
        get => _selected;
        set { if (_selected != value) Choose(Id, _selected = value); }
    }
}

/// <summary>Shared state for the popup and the dashboard. Rebuilt from the monitors on change and on a UI tick.</summary>
public sealed partial class MainViewModel : ObservableObject
{
    private readonly AppHost _host;
    private readonly Action<string> _navigate;
    private IntegrationStatus? _integration;
    private DateTimeOffset _integrationCheckedAt;
    private DateTimeOffset _keyCheckedAt;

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

    // ------------------------------------------------------------------ taskbar strips (one per display, one data source)

    private readonly List<TaskbarStripViewModel> _otherStrips = [];
    private Action<TaskbarStripViewModel>? _updateStrip;
    /// <summary>Where the strip is shown, or why not, for every display (Settings).</summary>
    [ObservableProperty] private string _stripStatusText = "";

    /// <summary>A strip for an additional display. It has its own layout (fit, sizes) but shows the same data as <see cref="Strip"/>.</summary>
    public TaskbarStripViewModel AddStrip()
    {
        var strip = new TaskbarStripViewModel();
        _otherStrips.Add(strip);
        _updateStrip?.Invoke(strip);
        return strip;
    }

    public void RemoveStrip(TaskbarStripViewModel strip) => _otherStrips.Remove(strip);

    /// <summary>Connected displays, for "Selected monitors". Set by the app shell.</summary>
    public Func<IReadOnlyList<MonitorDescriptor>>? ConnectedMonitors { get; set; }
    public ObservableCollection<MonitorChoiceViewModel> StripMonitorChoices { get; } = [];
    public IReadOnlyList<KeyValuePair<StripMonitorMode, string>> StripMonitorModes { get; } =
    [
        new(StripMonitorMode.All, "All monitors"),
        new(StripMonitorMode.Primary, "Primary monitor only"),
        new(StripMonitorMode.Selected, "Selected monitors"),
    ];
    public bool ChoosingStripMonitors => Settings.TaskbarStripMonitors == StripMonitorMode.Selected;

    public void RebuildStripMonitors()
    {
        var monitors = (ConnectedMonitors?.Invoke() ?? []).OrderBy(m => m.DeviceName, StringComparer.OrdinalIgnoreCase).ToList();
        var chosen = Settings.TaskbarStripSelectedMonitors;
        // Switching to "Selected" starts from what is shown now: every connected display.
        if (ChoosingStripMonitors && chosen.Count == 0) chosen.AddRange(monitors.Select(m => m.Id));
        HrmViewModel.Sync(StripMonitorChoices, monitors.ConvertAll(m =>
            new MonitorChoiceViewModel(m.Id, Views.TaskbarStrips.Name(m), chosen.Contains(m.Id, StringComparer.OrdinalIgnoreCase), ChooseStripMonitor)));
        OnPropertyChanged(nameof(ChoosingStripMonitors));
    }

    private void ChooseStripMonitor(string monitorId, bool selected)
    {
        // Displays that are not connected right now keep their place in the list.
        var chosen = Settings.TaskbarStripSelectedMonitors;
        chosen.RemoveAll(id => id.Equals(monitorId, StringComparison.OrdinalIgnoreCase));
        if (selected) chosen.Add(monitorId);
        _host.SaveSettings();
    }

    public void ApplyStripAppearance(StripAppearance appearance)
    {
        Strip.ApplyAppearance(appearance);
        foreach (var s in _otherStrips) s.ApplyAppearance(appearance);
    }

    // ------------------------------------------------------------------ refresh

    public void Refresh() => Refresh(details: true);

    /// <param name="details">False while only the tray icon and the strips are on screen: skips everything that only the popup
    /// and the dashboard show (project cards, history, connection texts, settings and registry checks).</param>
    public void Refresh(bool details)
    {
        var now = DateTimeOffset.Now;
        var s = _host.Settings;
        NowText = now.ToString("ddd d MMM · HH:mm");

        if (details || now - _keyCheckedAt > TimeSpan.FromMinutes(5))
        {
            _keyCheckedAt = now;
            HrmHasKey = _host.HrmHasKey;
        }
        if (details && (_integration is null || now - _integrationCheckedAt > TimeSpan.FromSeconds(10)))
        {
            try { _integration = _host.IntegrationStatus(); } catch { _integration = null; }
            _integrationCheckedAt = now;
            // Shown until dismissed, and hidden automatically once the user has put the icon on the taskbar.
            ShowTaskbarHint = !s.TaskbarHintDismissed && TrayVisibility.IsIconOnTaskbar() != true;
        }
        var installed = _integration?.HooksInstalled == true;

        Hrm.Update(_host.Hrm, s.HrmEnabled && HrmHasKey, s.HrmTargetMinutes, now, details);
        var statusLineInstalled = _integration?.StatusLine is StatusLineMode.Ours or StatusLineMode.OursChained;
        var hooksWithoutStatusLine = statusLineInstalled && _host.LastHookAt is { } lh && now - lh < TimeSpan.FromHours(12)
                                     && _host.LastStatusLineAt is null;
        Usage.Update(_host.Usage, _host.Tracker.Sessions, installed || statusLineInstalled, now, hooksWithoutStatusLine,
            new UsageRefreshInfo(_host.UsageAutoRefreshAvailable, _host.UsageLastAttemptAt, _host.UsageProblem, _host.UsageRefreshRunning,
                _host.UsageNextAt, _host.UsageConsecutiveFailures), details);

        var cli = _host.Cli;
        var projectsHealth = cli.Selected is null && cli.LastError is not null && _host.LastHookAt is null
            ? new ProviderHealth(ProviderStatus.Unavailable, "Claude Code not found")
            : cli.LastSuccessAt is null && _host.LastHookAt is null ? new ProviderHealth(ProviderStatus.Connecting, "Looking for sessions")
            : new ProviderHealth(ProviderStatus.Connected, installed ? "Live (hooks + CLI)" : "CLI only (hooks not enabled)", cli.LastSuccessAt);
        var src = installed
            ? $"Live events from Claude Code hooks, reconciled with 'claude agents'{(cli.LastSuccessAt is { } t ? $" ({TimeFormat.Ago(t, now)})" : "")}."
            : "Using 'claude agents' only — enable the Claude Code integration in Connections for immediate updates and waiting/permission detection.";
        var codexSessions = _host.IsDemo ? DemoData.CodexSessions(now) : _host.CodexSessions.Sessions;
        Projects.NoteProjects(_host.Tracker.Sessions, codexSessions);
        if (!details)
        {
            ShowCodex = CodexShown;
            Projects.UpdateCounts(_host.Tracker.Sessions, now, s.RespondedShownAsIdleAfterMinutes);
            UpdateStrips(s, codexSessions, now);
            return;
        }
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
        UpdateStrips(s, codexSessions, now);
    }

    private void UpdateStrips(AppSettings s, IReadOnlyList<Core.Codex.CodexSession> codexSessions, DateTimeOffset now)
    {
        var usage = _host.IsDemo ? DemoData.CodexUsage(now) : _host.CodexUsage.Usage;
        _updateStrip = strip => strip.Update(s, Hrm, Usage, Projects, s.HrmEnabled && HrmHasKey, ShowCodex, usage, codexSessions, now);
        _updateStrip(Strip);
        foreach (var strip in _otherStrips) _updateStrip(strip);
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
        _ = _host.Cli.SelectAsync(CancellationToken.None, force: true).ContinueWith(_ => Application.Current.Dispatcher.BeginInvoke(() => Refresh()));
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
