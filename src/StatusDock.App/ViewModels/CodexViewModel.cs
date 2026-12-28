using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using StatusDock.App.Services;
using StatusDock.Core.Codex;
using StatusDock.Core.Common;
using StatusDock.Core.Runtime;
using System.Windows;

namespace StatusDock.App.ViewModels;

/// <summary>One Codex quota row in the popup, shaped like the Claude usage rows (same template).</summary>
public sealed record CodexUsageRow(string ShortLabel, string Label, double Percent, System.Windows.Media.Brush BarBrush,
    string PercentText, string ResetText);

public sealed partial class MainViewModel
{
    [ObservableProperty] private CodexUsageRow _codexFiveHourRow = Row("5-hour", "Codex 5-hour usage", null, DateTimeOffset.Now);
    [ObservableProperty] private CodexUsageRow _codexWeeklyRow = Row("Weekly", "Codex weekly usage", null, DateTimeOffset.Now);

    private static CodexUsageRow Row(string shortLabel, string label, CodexQuota? window, DateTimeOffset now)
    {
        if (window is null) return new(shortLabel, label, 0, Palette.Neutral, "—", "Unavailable");
        var reset = window.Reset is not { } at ? "" : at <= now ? "Reset due" : $"Resets in {TimeFormat.Elapsed(at - now)} · {at.ToLocalTime():ddd HH:mm}";
        var stale = window.IsStale(now) ? (reset.Length > 0 ? " · " : "") + "last known value" : "";
        return new(shortLabel, label, Math.Clamp(window.Used, 0, 100), Palette.ForPercent(window.Used), $"{window.Used:0}%", reset + stale);
    }

    [ObservableProperty] private bool _showCodex;
    [ObservableProperty] private string _codexConnection = "";
    [ObservableProperty] private string _codexSessionStatus = "";
    [ObservableProperty] private string _codexWeekly = "";
    [ObservableProperty] private string _codexFiveHour = "";
    [ObservableProperty] private string _codexCredits = "";
    [ObservableProperty] private string _codexSummary = "";
    [ObservableProperty] private string _codexHookMessage = "";
    [ObservableProperty] private string _codexDiagnostics = "";
    [ObservableProperty] private System.Windows.Media.Brush _codexBrush = Palette.Neutral;
    public ObservableCollection<string> CodexExtraLimits { get; } = [];

    public bool CodexCanConfigure => !_host.IsDemo;

    [RelayCommand]
    private void RefreshCodex()
    {
        if (CodexCanConfigure && Settings.CodexUsageEnabled) _host.CodexUsage.Refresh();
    }

    [RelayCommand]
    private void SetCodexHooks(string action)
    {
        if (!CodexCanConfigure) return;
        var remove = action == "remove";
        try
        {
            var integration = _host.CreateCodexHooksIntegration();
            var plan = integration.Preview(remove);
            if (plan.Changes.Length == 0)
            {
                CodexHookMessage = remove ? "No StatusDock hook entries found." :
                    "StatusDock hook entries are present. Review and trust them in Codex if prompted.";
                return;
            }
            var preview = $"{integration.SettingsPath}\n\n{string.Join("\n", plan.Changes)}\n\n" +
                          (plan.Original is null ? "This creates the user hooks file." :
                              $"The current file will be backed up in {integration.BackupDir}.") +
                          (remove ? "" : $"\n\nEach hook runs {_host.Paths.BridgeExe} codex-hook and reports session metadata over the local StatusDock pipe.");
            if (System.Windows.MessageBox.Show(preview, remove ? "Remove Codex hooks" : "Enable Codex hooks",
                    MessageBoxButton.OKCancel, MessageBoxImage.Information, MessageBoxResult.Cancel) != MessageBoxResult.OK)
                return;
            if (!remove && (BridgeDeployer.SourcePath() is null &&
                    typeof(AppHost).Assembly.GetManifestResourceInfo("statusdock-bridge.exe") is null ||
                !BridgeDeployer.Deploy(_host.Paths, _host.Log)))
            {
                CodexHookMessage = "The updated StatusDock bridge is missing. Install a build that includes it.";
                return;
            }
            var result = integration.Apply(plan);
            CodexHookMessage = result.Message;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException or ArgumentException)
        {
            CodexHookMessage = "Could not update Codex hooks. Check the hooks file format and permissions.";
        }
    }

    private bool CodexShown => _host.IsDemo || CodexCanConfigure && (Settings.CodexUsageEnabled || Settings.CodexSessionsEnabled);

    private void RefreshCodexDisplay(DateTimeOffset now, IReadOnlyList<CodexSession> sessions)
    {
        var demo = _host.IsDemo; // invented Codex data; the demo never starts or reads Codex
        ShowCodex = CodexShown;
        var monitor = _host.CodexUsage;
        var snapshot = demo ? DemoData.CodexUsage(now) : CodexCanConfigure && Settings.CodexUsageEnabled ? monitor.Usage : null;
        CodexConnection = demo ? "Demo data" : !Settings.CodexUsageEnabled || !CodexCanConfigure ? "Usage monitoring disabled" : monitor.Status;
        if (monitor.LastSuccess is { } synced && snapshot is not null)
            CodexConnection += $" · Last sync {TimeFormat.Ago(synced, now)}";
        else if (snapshot is not null) CodexConnection += $" · Cached {TimeFormat.Ago(snapshot.Observed, now)}";

        CodexBrush = !Settings.CodexUsageEnabled || !CodexCanConfigure ? Palette.Neutral
            : monitor.Status == "Connected" ? Palette.Ok
            : monitor.Status is "Syncing" ? (snapshot is null ? Palette.Neutral : Palette.Ok)
            : Palette.Warn;
        CodexDiagnostics = !Settings.CodexUsageEnabled || !CodexCanConfigure ? "" : string.Join(" · ", new[]
        {
            monitor.Executable is { } exe ? $"Executable {exe}" : null,
            monitor.ServerVersion is { } version ? $"Server {version}" : null,
            monitor.LastAttempt is { } tried ? $"Last attempt {TimeFormat.Ago(tried, now)}" : null,
            monitor.NextAttempt is { } next && next > now ? $"Next check in {TimeFormat.Elapsed(next - now)}" : null,
        }.Where(part => part is not null));
        CodexSessionStatus = Settings.CodexSessionsEnabled && CodexCanConfigure
            ? _host.CodexSessions.Status : "Session monitoring disabled";
        CodexWeekly = FormatQuota("Weekly", snapshot?.AccountWindow(10080), now);
        CodexFiveHour = FormatQuota("5-hour", snapshot?.AccountWindow(300), now);
        CodexFiveHourRow = Row("5-hour", "Codex 5-hour usage", snapshot?.AccountWindow(300), now);
        CodexWeeklyRow = Row("Weekly", "Codex weekly usage", snapshot?.AccountWindow(10080), now);
        HrmViewModel.Sync(CodexExtraLimits, (snapshot?.Windows ?? [])
            .Where(w => w.LimitId != "codex" || w.Minutes is not (300 or 10080))
            .Select(w => FormatQuota($"{w.Name ?? w.LimitId} · {TimeFormat.Duration(TimeSpan.FromMinutes(w.Minutes))}", w, now))
            .ToList());
        CodexCredits = snapshot is null ? "" : $"Credits {snapshot.Credits ?? "unavailable"} · Reset credits {snapshot.ResetCredits?.ToString() ?? "unavailable"}";
        var running = sessions.Count(s => !s.IsSubagent && s.State == CodexActivity.Running);
        var waiting = sessions.Count(s => !s.IsSubagent && s.State == CodexActivity.Waiting);
        var background = sessions.Count(s => s.IsSubagent && s.State is CodexActivity.Running or CodexActivity.Waiting);
        CodexSummary = Settings.CodexSessionsEnabled
            ? $"{running} in progress · {waiting} waiting · {background} background · {sessions.Count(s => !s.IsSubagent)} open"
            : "Session monitoring disabled";
    }

    private static string FormatQuota(string label, CodexQuota? window, DateTimeOffset now)
    {
        if (window is null) return $"{label} · Unavailable";
        var reset = window.Reset is not { } at ? "" : at <= now ? " · Reset due" :
            $" · Resets {at.ToLocalTime():ddd HH:mm} (in {TimeFormat.Elapsed(at - now)})";
        var stale = window.IsStale(now) ? " · Last known value" : "";
        return $"{label} · {window.Used:0}%{reset}{stale}";
    }
}
