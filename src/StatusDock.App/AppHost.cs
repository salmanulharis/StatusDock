using System.Net.Http;
using System.Text.Json.Nodes;
using Microsoft.Win32;
using StatusDock.App.Interop;
using StatusDock.App.Services;
using StatusDock.Core.Claude;
using StatusDock.Core.Common;
using StatusDock.Core.Hrm;
using StatusDock.Core.Integration;
using StatusDock.Core.Ipc;
using StatusDock.Core.Providers;
using StatusDock.Core.Sessions;
using StatusDock.Core.Settings;

namespace StatusDock.App;

/// <summary>
/// Composition root and background orchestration. Owns the monitors, the bridge listener, schedulers and
/// persistence. UI layers observe <see cref="StateChanged"/>. Integrations are independent: any of them can be
/// unavailable without affecting the others or the app's ability to start.
/// </summary>
public sealed class AppHost : IAsyncDisposable
{
    private readonly CancellationTokenSource _cts = new();
    private readonly SemaphoreSlim _cliWake = new(0, 1);
    private readonly SemaphoreSlim _hrmWake = new(0, 1);
    private readonly HttpClient _http;
    private Timer? _livenessTimer;
    private Timer? _saveTimer;
    private volatile bool _dirty;
    private DateTimeOffset _lastCliRun = DateTimeOffset.MinValue;

    public AppHost(AppPaths paths, ILog log)
    {
        Paths = paths;
        Log = log;
        Settings = AppSettings.Load(paths.SettingsFile);
        IsFirstRun = !File.Exists(paths.SettingsFile);
        // Portable / development copies never register themselves at sign-in unless the user opts in.
        if (IsFirstRun) Settings.LaunchAtStartup = IsInstalled;

        _http = new HttpClient(new SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(10),
            AutomaticDecompression = System.Net.DecompressionMethods.All,
        }) { Timeout = TimeSpan.FromSeconds(20) };
        _http.DefaultRequestHeaders.UserAgent.ParseAdd($"StatusDock/{AppVersion}");

        Tracker = new SessionTracker(new GitAwareProjectResolver()) { HistoryRetention = TimeSpan.FromHours(Settings.ActivityRetentionHours) };
        Usage = new UsageTracker();
        Hrm = new HrmMonitor(CreateHrmClient);
        Cli = new ClaudeCli(log) { Override = Settings.ClaudeExecutableOverride };
        Bridge = new BridgeServer(log);
        Integration = new ClaudeSettingsIntegration(ClaudeSettingsIntegration.DefaultSettingsPath(), paths);
        ApplySettingsToMonitors();
    }

    public static string AppVersion => typeof(AppHost).Assembly.GetName().Version?.ToString(3) ?? "0.0.0";

    /// <summary>True when running from a Velopack installation (…\StatusDock\current\StatusDock.exe).</summary>
    public static bool IsInstalled { get; } = DetectInstalled();

    private static bool DetectInstalled()
    {
        try
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory.TrimEnd('\\', '/'));
            return dir.Name.Equals("current", StringComparison.OrdinalIgnoreCase)
                   && dir.Parent is not null && File.Exists(Path.Combine(dir.Parent.FullName, "Update.exe"));
        }
        catch { return false; }
    }

    public AppPaths Paths { get; }
    public ILog Log { get; }
    public AppSettings Settings { get; private set; }
    public bool IsFirstRun { get; }
    public SessionTracker Tracker { get; }
    public UsageTracker Usage { get; }
    public HrmMonitor Hrm { get; }
    public ClaudeCli Cli { get; }
    public BridgeServer Bridge { get; }
    public ClaudeSettingsIntegration Integration { get; }
    public NotificationService? Notifier { get; set; }
    public bool BridgeAvailable { get; private set; }
    public DateTimeOffset? LastHookAt => Tracker.LastHookAt;
    public DateTimeOffset? LastStatusLineAt => Usage.LastStatusLineAt;
    public bool UiVisible { get; set; }

    /// <summary>Raised (on any thread) when monitored state changes.</summary>
    public event Action? StateChanged;

    // ================================================================ lifecycle

    public void Start()
    {
        Paths.EnsureCreated();
        RestoreState();
        BridgeAvailable = BridgeDeployer.Deploy(Paths, Log);

        Tracker.Changed += () => { _dirty = true; StateChanged?.Invoke(); };
        Tracker.Transition += OnSessionTransition;
        Usage.Changed += () => { _dirty = true; StateChanged?.Invoke(); };
        Hrm.Changed += () => { _dirty = true; StateChanged?.Invoke(); };
        Hrm.Notify += OnHrmEvent;
        Bridge.Received += OnBridgeMessage;
        Bridge.Start();

        SystemEvents.PowerModeChanged += OnPowerModeChanged;
        SystemEvents.SessionEnding += (_, _) => SaveState();

        _livenessTimer = new Timer(_ => SafeRun(() =>
        {
            Tracker.CheckLiveness(s => ProcessLiveness.IsAlive(s.Pid, s.PidStartFileTime, s.StartedAt));
            Hrm.Tick();
            EvaluateUsageAlerts();
        }), null, TimeSpan.FromSeconds(15), TimeSpan.FromSeconds(15));
        _saveTimer = new Timer(_ => { if (_dirty) SafeRun(SaveState); }, null, TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(1));

        _ = Task.Run(() => CliLoop(_cts.Token));
        _ = Task.Run(() => HrmLoop(_cts.Token));
        Log.Info($"StatusDock {AppVersion} started");
    }

    public async ValueTask DisposeAsync()
    {
        SystemEvents.PowerModeChanged -= OnPowerModeChanged;
        _cts.Cancel();
        _livenessTimer?.Dispose();
        _saveTimer?.Dispose();
        SaveState();
        Bridge.Dispose();
        _http.Dispose();
        await Task.CompletedTask;
    }

    // ================================================================ settings

    public void UpdateSettings(Action<AppSettings> change)
    {
        change(Settings);
        Settings.Normalize();
        Settings.Save(Paths.SettingsFile);
        ApplySettingsToMonitors();
        try { AutoStart.Refresh(Settings.LaunchAtStartup); } catch (Exception ex) { Log.Warn("Autostart update failed", ex); }
        StateChanged?.Invoke();
    }

    public void SaveSettings() => UpdateSettings(_ => { });

    private void ApplySettingsToMonitors()
    {
        Hrm.Interval = TimeSpan.FromMinutes(Settings.HrmSyncMinutes);
        Hrm.TargetMinutes = Settings.HrmTargetMinutes;
        Hrm.ApproachMinutes = Settings.HrmApproachMinutes;
        Tracker.HistoryRetention = TimeSpan.FromHours(Settings.ActivityRetentionHours);
        Cli.Override = Settings.ClaudeExecutableOverride;
    }

    // ================================================================ HRM

    public string HrmCredentialTarget => CredentialStore.HrmTarget(Settings.HrmOrigin);
    public bool HrmHasKey => !string.IsNullOrEmpty(CredentialStore.Read(HrmCredentialTarget));

    private HrmClient? CreateHrmClient()
    {
        if (!Settings.HrmEnabled) return null;
        if (!Uri.TryCreate(Settings.HrmOrigin, UriKind.Absolute, out var origin) || origin.Scheme != Uri.UriSchemeHttps) return null;
        var target = HrmCredentialTarget;
        if (string.IsNullOrEmpty(CredentialStore.Read(target))) return null;
        return new HrmClient(_http, origin, () => CredentialStore.Read(target));
    }

    /// <summary>Validate a key against HRM (read-only GET) before storing it.</summary>
    public async Task<(bool ok, string message)> ConnectHrmAsync(string origin, string apiKey)
    {
        if (!Uri.TryCreate(origin.Trim(), UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps)
            return (false, "The HRM address must start with https://");
        apiKey = apiKey.Trim();
        if (apiKey.Length < 10) return (false, "That doesn't look like an HRM API key (expected hrm_<prefix>_<secret>).");
        try
        {
            var client = new HrmClient(_http, uri, () => apiKey);
            var status = await client.GetStatusAsync(_cts.Token);
            var today = AttendanceCalculator.CompanyToday(DateTimeOffset.Now, status.LastPunchTime?.Offset);
            await client.GetAttendanceAsync(today, today, _cts.Token);
            UpdateSettings(s => { s.HrmOrigin = uri.GetLeftPart(UriPartial.Authority); s.HrmEnabled = true; });
            CredentialStore.Write(HrmCredentialTarget, apiKey);
            RequestHrmRefresh();
            return (true, "Connected. Attendance data is readable with this key.");
        }
        catch (HrmException ex)
        {
            return (false, ex.Kind switch
            {
                HrmErrorKind.Unauthorized => "HRM rejected this key (invalid or revoked).",
                HrmErrorKind.Forbidden => "The key works but lacks the attendance.read scope (or your account lacks permission).",
                _ => ex.Message,
            });
        }
        catch (Exception ex)
        {
            return (false, "Could not verify the key: " + ex.Message);
        }
    }

    public void DisconnectHrm()
    {
        CredentialStore.Delete(HrmCredentialTarget);
        StateChanged?.Invoke();
        RequestHrmRefresh();
    }

    public void RequestHrmRefresh() { try { _hrmWake.Release(); } catch (SemaphoreFullException) { } }

    private async Task HrmLoop(CancellationToken ct)
    {
        await Task.Delay(TimeSpan.FromSeconds(2), ct).ConfigureAwait(false);
        while (!ct.IsCancellationRequested)
        {
            try { await Hrm.RefreshAsync(ct); }
            catch (OperationCanceledException) { return; }
            catch (Exception ex) { Log.Warn("HRM refresh crashed", ex); }

            var delay = Hrm.NextDelay <= TimeSpan.Zero ? Hrm.Interval : Hrm.NextDelay;
            try { await _hrmWake.WaitAsync(delay, ct); }
            catch (OperationCanceledException) { return; }
        }
    }

    // ================================================================ Claude Code sessions

    public void RequestCliRefresh(bool force = false)
    {
        if (!force && DateTimeOffset.Now - _lastCliRun < TimeSpan.FromSeconds(5)) return;
        try { _cliWake.Release(); } catch (SemaphoreFullException) { }
    }

    private TimeSpan CliDelay()
    {
        var sessions = Tracker.Sessions;
        var hooksActive = LastHookAt is { } h && DateTimeOffset.Now - h < TimeSpan.FromHours(12);
        TimeSpan d;
        if (sessions.Any(s => s.PendingIdleSince is not null)) d = TimeSpan.FromSeconds(5);
        else if (sessions.Any(s => s.State is SessionState.Running or SessionState.Waiting)) d = TimeSpan.FromSeconds(15);
        else if (sessions.Any(s => s.IsLive)) d = TimeSpan.FromSeconds(60);
        else d = TimeSpan.FromSeconds(120);
        if (!hooksActive && UiVisible) d = TimeSpan.FromSeconds(Math.Min(d.TotalSeconds, 10));
        return d;
    }

    private async Task CliLoop(CancellationToken ct)
    {
        await Task.Delay(TimeSpan.FromSeconds(1), ct).ConfigureAwait(false);
        while (!ct.IsCancellationRequested)
        {
            if (Settings.ProjectsEnabled)
            {
                try
                {
                    _lastCliRun = DateTimeOffset.Now;
                    var list = await Cli.ListSessionsAsync(ct);
                    if (list is not null)
                    {
                        var filtered = list.Where(e => !Settings.IsExcluded(e.Cwd)).ToList();
                        Tracker.ApplyAgentsSnapshot(filtered, s => ProcessLiveness.IsAlive(s.Pid, s.PidStartFileTime, s.StartedAt));
                    }
                    else StateChanged?.Invoke();
                }
                catch (OperationCanceledException) { return; }
                catch (Exception ex) { Log.Warn("Session reconcile failed", ex); }
            }
            try { await _cliWake.WaitAsync(CliDelay(), ct); }
            catch (OperationCanceledException) { return; }
        }
    }

    private void OnBridgeMessage(BridgeEnvelope e)
    {
        SafeRun(() =>
        {
            if (e.Kind == BridgeProtocol.KindHook)
            {
                if (!Settings.ProjectsEnabled) return;
                var m = HookMessage.FromJson(e.Data, e.At, e.Pid, e.PidStart);
                if (m is null || Settings.IsExcluded(m.Cwd)) return;
                Tracker.ApplyHook(m);
                // SessionEnd/Stop can race with the CLI; a quick reconcile settles the state.
                if (m.EventName is "SessionStart" or "SessionEnd") RequestCliRefresh();
            }
            else if (e.Kind == BridgeProtocol.KindStatusLine)
            {
                var m = StatusLineMessage.FromJson(e.Data, e.At, e.Pid, e.PidStart);
                if (m is null) return;
                if (Settings.ClaudeUsageEnabled) Usage.ApplyStatusLine(m.RateLimits, e.At);
                if (Settings.ProjectsEnabled && !Settings.IsExcluded(m.ProjectDir ?? m.Cwd)) Tracker.ApplyStatusLine(m);
                EvaluateUsageAlerts();
            }
        });
    }

    // ================================================================ notifications

    private void OnSessionTransition(SessionTransition t)
    {
        var s = Settings;
        var project = t.Session.ProjectName;
        if (s.QuietWhenEditorFocused && EditorLauncher.EditorFocusedOn(project)) return;
        var restored = t.From == SessionState.Unknown && t.Session.Basis != StateBasis.Event;
        var key = $"{t.Session.SessionId}-{t.Kind}-{t.Session.StateSince.ToUnixTimeSeconds()}";
        ProviderNotification? n = t.Kind switch
        {
            ActivityKind.Waiting => new("projects", "attention", $"{project} needs your input",
                t.Session.Detail ?? "Claude is waiting for you.", key, "projects"),
            ActivityKind.Responded when t.From == SessionState.Running => new("projects", "responded", "Claude finished responding",
                $"Claude finished responding in {project}.", key, "projects"),
            ActivityKind.Completed => new("projects", "completed", "Task list completed",
                $"Claude completed its task list in {project}.", key, "projects"),
            ActivityKind.BackgroundCompleted => new("projects", "background", "Background task finished",
                $"A background task finished in {project}.", key, "projects"),
            ActivityKind.Interrupted when !restored => new("projects", "interrupted",
                t.Session.Basis == StateBasis.Inferred ? "Claude session stopped" : "Claude session interrupted",
                t.Session.Basis == StateBasis.Inferred
                    ? $"Claude in {project} stopped without a completion event (likely interrupted)."
                    : $"Claude in {project} stopped: {t.Session.Detail}.", key, "projects"),
            ActivityKind.Disconnected => new("projects", "disconnected", "Claude session disconnected",
                $"A Claude session in {project} is no longer running.", key, "projects"),
            _ => null,
        };
        if (n is null) return;
        var enabled = n.Category switch
        {
            "attention" => s.NotifyWaiting,
            "responded" => s.NotifyResponded,
            "completed" => s.NotifyCompleted,
            "background" => s.NotifyBackgroundCompleted,
            "interrupted" => s.NotifyInterrupted,
            "disconnected" => s.NotifyDisconnected,
            _ => false,
        };
        Notifier?.Send(n, enabled);
    }

    private void OnHrmEvent(HrmEvent e)
    {
        var s = Settings;
        var (enabled, title, category) = e.Kind switch
        {
            HrmEventKind.ShiftStarted => (s.NotifyShiftStarted, "Shift started", "hrm"),
            HrmEventKind.ShiftEnded => (s.NotifyShiftEnded, "Shift ended", "hrm"),
            HrmEventKind.TargetReached => (s.NotifyTargetReached, "Daily target reached", "hrm"),
            HrmEventKind.ApproachingTarget => (s.NotifyApproachingTarget, "Almost there", "hrm"),
            HrmEventKind.AuthExpired => (s.NotifyHrmAuthExpired, "HRM connection expired", "auth"),
            HrmEventKind.SyncFailing => (s.NotifyHrmSyncErrors, "HRM sync problem", "error"),
            HrmEventKind.SyncRecovered => (s.NotifyHrmSyncErrors, "HRM sync recovered", "hrm"),
            _ => (false, "", ""),
        };
        Notifier?.Send(new ProviderNotification("hrm", category, title, e.Text, "hrm-" + e.DedupeKey,
            e.Kind is HrmEventKind.AuthExpired or HrmEventKind.SyncFailing ? "connections" : "attendance"), enabled);
    }

    private void EvaluateUsageAlerts()
    {
        if (!Settings.ClaudeUsageEnabled || !Settings.NotifyUsageThresholds) return;
        foreach (var a in UsageAlerts.Evaluate(Usage.AllViews(), Settings.UsageThresholds))
            Notifier?.Send(new ProviderNotification("claude-usage", "usage", "Claude usage", a.Text, a.DedupeKey, "usage"), true);
    }

    // ================================================================ power / persistence

    private void OnPowerModeChanged(object? sender, PowerModeChangedEventArgs e)
    {
        if (e.Mode == PowerModes.Suspend) SafeRun(SaveState);
        if (e.Mode != PowerModes.Resume) return;
        Log.Info("Resumed from sleep");
        _ = Task.Run(async () =>
        {
            await Task.Delay(TimeSpan.FromSeconds(8)); // let the network come back
            RequestCliRefresh(force: true);
            RequestHrmRefresh();
        });
    }

    private void RestoreState()
    {
        TryLoad(Paths.SessionsFile, Tracker.Restore);
        TryLoad(Path.Combine(Paths.DataDir, "claude-usage-state.json"), Usage.Restore);
        TryLoad(Paths.UsageCacheFile, Usage.ImportBridgeCache); // written by the bridge while we were not running
        TryLoad(Paths.HrmCacheFile, Hrm.Restore);
    }

    private void TryLoad(string file, Action<string> restore)
    {
        try { if (File.Exists(file)) restore(File.ReadAllText(file)); }
        catch (Exception ex) { Log.Warn($"Could not restore {Path.GetFileName(file)}", ex); }
    }

    public void SaveState()
    {
        try
        {
            AtomicFile.WriteAllText(Paths.SessionsFile, Tracker.Serialize());
            AtomicFile.WriteAllText(Path.Combine(Paths.DataDir, "claude-usage-state.json"), Usage.Serialize());
            if (Hrm.HasData) AtomicFile.WriteAllText(Paths.HrmCacheFile, Hrm.Serialize());
            _dirty = false;
        }
        catch (Exception ex) { Log.Warn("Saving state failed", ex); }
    }

    private void SafeRun(Action a)
    {
        try { a(); } catch (Exception ex) { Log.Warn("Background task failed", ex); }
    }

    // ================================================================ Claude integration management

    public IntegrationStatus IntegrationStatus() => Integration.GetStatus(Paths.BridgeExe);

    public IntegrationResult InstallIntegration()
    {
        if (!BridgeDeployer.Deploy(Paths, Log) || !File.Exists(Paths.BridgeExe))
            return new IntegrationResult(false, false, "The StatusDock bridge executable is missing; reinstall StatusDock.");
        var r = Integration.Install(Paths.BridgeExe);
        Log.Info("Integration install: " + r.Message);
        StateChanged?.Invoke();
        return r;
    }

    public IntegrationResult RemoveIntegration()
    {
        var r = Integration.Uninstall();
        Log.Info("Integration remove: " + r.Message);
        StateChanged?.Invoke();
        return r;
    }

    public IntegrationResult RollbackIntegration()
    {
        var r = Integration.RollbackToLastBackup();
        Log.Info("Integration rollback: " + r.Message);
        StateChanged?.Invoke();
        return r;
    }
}
