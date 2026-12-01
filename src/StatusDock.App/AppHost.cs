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
using StatusDock.Core.Runtime;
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
    private readonly SemaphoreSlim _usageWake = new(0, 1);
    private readonly UsageRefreshPolicy _usagePolicy = new();
    private ClaudeSessionWatcher? _sessionWatcher;
    private readonly HttpClient _http;
    private Timer? _livenessTimer;
    private Timer? _saveTimer;
    private volatile bool _dirty;
    private DateTimeOffset _lastCliRun = DateTimeOffset.MinValue;

    public AppHost(RuntimeProfile profile, ILog log)
    {
        Profile = profile;
        Paths = profile.Paths;
        Log = log;
        _credentials = profile.Credentials;
        // Demo: demo settings or demo defaults, sanitised — never the real settings file.
        Settings = profile.LoadSettings();
        IsFirstRun = !profile.IsDemo && !File.Exists(Paths.SettingsFile);
        if (Settings.Migrated && !IsFirstRun && !profile.IsDemo)
            try { Settings.Save(Paths.SettingsFile); } catch { /* retried on the next save */ }
        // Portable / development copies never register themselves at sign-in unless the user opts in.
        if (IsFirstRun) Settings.LaunchAtStartup = IsInstalled;

        // Demo: the demo handler serves invented data and refuses every other request (no network at all).
        _http = new HttpClient(profile.HrmHandler ?? new SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(10),
            AutomaticDecompression = System.Net.DecompressionMethods.All,
        }) { Timeout = TimeSpan.FromSeconds(20) };
        _http.DefaultRequestHeaders.UserAgent.ParseAdd($"StatusDock/{AppVersion}");

        Tracker = new SessionTracker(new GitAwareProjectResolver()) { HistoryRetention = TimeSpan.FromHours(Settings.ActivityRetentionHours) };
        Usage = new UsageTracker();
        Hrm = new HrmMonitor(CreateHrmClient);
        Cli = new ClaudeCli(log) { Override = Settings.ClaudeExecutableOverride, DemoSource = profile.SessionSource };
        Bridge = new BridgeServer(log);
        ProbeDir = Path.Combine(Paths.Root, "claude-probe");
        Integration = new ClaudeSettingsIntegration(profile.ClaudeSettingsPath, Paths);
        ApplySettingsToMonitors();
    }

    private readonly ICredentialStore _credentials;
    public RuntimeProfile Profile { get; }
    public bool IsDemo => Profile.IsDemo;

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
    private bool _uiVisible;
    /// <summary>The popup or dashboard is open. Becoming visible refreshes data that's older than a couple of minutes.</summary>
    public bool UiVisible
    {
        get => _uiVisible;
        set
        {
            if (value && !_uiVisible) { RequestCliRefresh(); WakeUsage(); }
            _uiVisible = value;
        }
    }

    /// <summary>StatusDock's own working folder for the usage report; sessions there are never tracked.</summary>
    public string ProbeDir { get; }
    public bool SessionWatcherActive => _sessionWatcher?.IsActive == true;

    // Usage report state (shown in the UI; never contains Claude output).
    public DateTimeOffset? UsageLastAttemptAt { get; private set; }
    public string? UsageProblem { get; private set; }
    public bool UsageRefreshRunning { get; private set; }
    public bool UsageAutoRefreshAvailable => !IsDemo && Settings.ClaudeUsageEnabled && Settings.ClaudeUsageAutoRefresh;
    private int _usageFailures;
    private DateTimeOffset _usageUnsupportedUntil = DateTimeOffset.MinValue;

    /// <summary>Raised (on any thread) when monitored state changes.</summary>
    public event Action? StateChanged;

    // ================================================================ lifecycle

    public void Start()
    {
        Paths.EnsureCreated();
        RestoreState();
        // Demo: no bridge copy and no pipe listener, so real Claude Code hook events can never reach a demo.
        BridgeAvailable = Profile.AllowBridge && BridgeDeployer.Deploy(Paths, Log);
        if (IsDemo) Usage.ApplyStatusLine(DemoData.RateLimits(), DateTimeOffset.Now);

        Tracker.Changed += () => { _dirty = true; StateChanged?.Invoke(); };
        Tracker.Transition += OnSessionTransition;
        Usage.Changed += () => { _dirty = true; StateChanged?.Invoke(); };
        Hrm.Changed += () => { _dirty = true; StateChanged?.Invoke(); };
        Hrm.Notify += OnHrmEvent;
        Bridge.Received += OnBridgeMessage;
        if (Profile.AllowBridge) Bridge.Start();

        SystemEvents.PowerModeChanged += OnPowerModeChanged;
        System.Net.NetworkInformation.NetworkChange.NetworkAvailabilityChanged += OnNetworkAvailabilityChanged;
        SystemEvents.SessionEnding += (_, _) => SaveState();

        _livenessTimer = new Timer(_ => SafeRun(() =>
        {
            Tracker.CheckLiveness(s => ProcessLiveness.IsAlive(s.Pid, s.PidStartFileTime, s.StartedAt));
            _sessionWatcher?.EnsureStarted();
            Hrm.Tick();
            EvaluateUsageAlerts();
        }), null, TimeSpan.FromSeconds(15), TimeSpan.FromSeconds(15));
        _saveTimer = new Timer(_ => { if (_dirty) SafeRun(SaveState); }, null, TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(1));

        if (!IsDemo)
        {
            // Event-driven reconciliation: a session status change triggers the official 'claude agents' list.
            _sessionWatcher = new ClaudeSessionWatcher(Log, OnClaudeSessionFileChanged);
            _sessionWatcher.EnsureStarted();
        }
        _ = Task.Run(() => CliLoop(_cts.Token));
        _ = Task.Run(() => UsageLoop(_cts.Token));
        _ = Task.Run(() => HrmLoop(_cts.Token));
        Log.Info(IsDemo ? $"StatusDock {AppVersion} started in DEMO mode (isolated: demo data only, no credentials, network, hooks or settings of the real app)" : $"StatusDock {AppVersion} started");
    }

    public async ValueTask DisposeAsync()
    {
        SystemEvents.PowerModeChanged -= OnPowerModeChanged;
        System.Net.NetworkInformation.NetworkChange.NetworkAvailabilityChanged -= OnNetworkAvailabilityChanged;
        _cts.Cancel();
        _livenessTimer?.Dispose();
        _saveTimer?.Dispose();
        _sessionWatcher?.Dispose();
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
        if (Profile.AllowAutostart)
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

    public string HrmCredentialTarget => HrmCredentials.Target(Settings.HrmOrigin);
    public bool HrmHasKey => !string.IsNullOrEmpty(_credentials.Read(HrmCredentialTarget));

    private HrmClient? CreateHrmClient()
    {
        if (!Settings.HrmEnabled) return null;
        if (!Uri.TryCreate(Settings.HrmOrigin, UriKind.Absolute, out var origin) || origin.Scheme != Uri.UriSchemeHttps) return null;
        var target = HrmCredentialTarget;
        if (string.IsNullOrEmpty(_credentials.Read(target))) return null;
        return new HrmClient(_http, origin, () => _credentials.Read(target));
    }

    /// <summary>Validate a key against HRM (read-only GET) before storing it.</summary>
    public async Task<(bool ok, string message)> ConnectHrmAsync(string origin, string apiKey)
    {
        if (!Uri.TryCreate(origin.Trim(), UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps)
            return (false, "The HRM address must start with https://");
        apiKey = apiKey.Trim();
        if (apiKey.Length < 10 || !apiKey.StartsWith("hrm_", StringComparison.Ordinal) || apiKey.Any(char.IsWhiteSpace))
            return (false, "That doesn't look like an HRM API key. Paste the full key shown once by HRM (it starts with hrm_).");
        try
        {
            var client = new HrmClient(_http, uri, () => apiKey);
            var status = await client.GetStatusAsync(_cts.Token);
            var today = AttendanceCalculator.CompanyToday(DateTimeOffset.Now, status.LastPunchTime?.Offset);
            await client.GetAttendanceAsync(today, today, _cts.Token);
            UpdateSettings(s => { s.HrmOrigin = uri.GetLeftPart(UriPartial.Authority); s.HrmEnabled = true; });
            _credentials.Write(HrmCredentialTarget, apiKey);
            Hrm.ResetForNewKey(clearData: false);
            Log.Info("HRM key verified and stored in Windows Credential Manager"); // never the key itself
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
        _credentials.Delete(HrmCredentialTarget);
        // Also forget the cached attendance so nothing personal stays on disk after disconnecting.
        Hrm.ResetForNewKey(clearData: true);
        try { File.Delete(Paths.HrmCacheFile); } catch { /* best effort */ }
        Log.Info("HRM disconnected; key and cached attendance removed");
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
        // Each `claude agents` call costs ~0.4–1.2 s of CPU in a child process (measured), so poll only as often as
        // the evidence requires. With hooks, events arrive instantly and the CLI is just a safety net.
        var busy = sessions.Any(s => s.State is SessionState.Running or SessionState.Waiting);
        var live = sessions.Any(s => s.IsLive);
        TimeSpan d;
        if (sessions.Any(s => s.PendingIdleSince is not null)) d = TimeSpan.FromSeconds(5);   // confirming a possible interrupt
        // Status changes trigger an immediate reconcile through the session watcher (or hooks), so polling is only a
        // safety net for missed events.
        else if (hooksActive || SessionWatcherActive) d = TimeSpan.FromSeconds(busy ? 60 : live ? 180 : 300);
        else d = TimeSpan.FromSeconds(busy ? 30 : live ? 60 : 120);
        // Without hooks the CLI is the only signal: refresh faster while the user is actually looking.
        if (!hooksActive && !SessionWatcherActive && UiVisible) d = TimeSpan.FromSeconds(Math.Min(d.TotalSeconds, 10));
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
                        var filtered = list.Where(e => !Settings.IsExcluded(e.Cwd) && !IsProbeDir(e.Cwd)).ToList();
                        Tracker.ApplyAgentsSnapshot(filtered, s => ProcessLiveness.IsAlive(s.Pid, s.PidStartFileTime, s.StartedAt));
                    }
                    else StateChanged?.Invoke();
                }
                catch (OperationCanceledException) { return; }
                catch (Exception ex) { Log.Warn("Session reconcile failed", ex); }
            }
            try
            {
                if (await _cliWake.WaitAsync(CliDelay(), ct))
                {
                    // Woken by a change: let a burst of writes settle, and never run more often than every 1.5 s.
                    await Task.Delay(TimeSpan.FromMilliseconds(250), ct);
                    var since = DateTimeOffset.Now - _lastCliRun;
                    if (since < CliMinGap) await Task.Delay(CliMinGap - since, ct);
                }
            }
            catch (OperationCanceledException) { return; }
        }
    }

    private static readonly TimeSpan CliMinGap = TimeSpan.FromSeconds(1.5);

    private bool IsProbeDir(string? dir) =>
        dir is not null && dir.TrimEnd('\\', '/').Equals(ProbeDir, StringComparison.OrdinalIgnoreCase);

    private void OnClaudeSessionFileChanged(string name)
    {
        // The usage report's own short-lived session file is not a user session.
        if (Cli.UsageProbePid is { } pid && name.StartsWith(pid + ".", StringComparison.Ordinal)) return;
        try { _cliWake.Release(); } catch (SemaphoreFullException) { }
    }

    // ================================================================ Claude usage (local /usage report)

    public void WakeUsage() { try { _usageWake.Release(); } catch (SemaphoreFullException) { } }

    private async Task UsageLoop(CancellationToken ct)
    {
        try { await Task.Delay(TimeSpan.FromSeconds(20), ct); } catch (OperationCanceledException) { return; }
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var now = DateTimeOffset.Now;
                if (UsageAutoRefreshAvailable && now >= _usageUnsupportedUntil
                    && _usagePolicy.ShouldRefresh(new UsageRefreshPolicy.Inputs(now, UsageLastAttemptAt, _usageFailures,
                        Usage.LastRateLimitsAt, Tracker.LastClaudeActivityAt, Tracker.LastTurnEndedAt, UiVisible, Usage.EarliestResetAt), out var reason))
                    await RefreshUsageAsync(reason, ct);
            }
            catch (OperationCanceledException) { return; }
            catch (Exception ex) { Log.Warn("Usage refresh crashed", ex); }
            try { await _usageWake.WaitAsync(TimeSpan.FromSeconds(30), ct); }
            catch (OperationCanceledException) { return; }
        }
    }

    private async Task RefreshUsageAsync(string reason, CancellationToken ct)
    {
        UsageRefreshRunning = true;
        UsageLastAttemptAt = DateTimeOffset.Now;
        StateChanged?.Invoke();
        try
        {
            var (result, error, took) = await Cli.RunUsageReportAsync(ProbeDir, ct);
            if (result is { HasValues: true })
            {
                UsageProblem = null;
                if (Usage.ApplyWindows(result.Windows, result.Windows[0].ObservedAt, UsageSource.UsageReport))
                {
                    _usageFailures = 0;
                    EvaluateUsageAlerts();
                    Log.Info($"Claude usage refreshed from the /usage report ({reason}; {took.TotalSeconds:0.0} s)");
                }
                else
                {
                    // Claude Code answered from its cache (e.g. offline): keep the original update time, retry later.
                    _usageFailures = Math.Min(_usageFailures + 1, 3);
                    Log.Info($"Claude usage report unchanged: Claude Code served its cached copy ({reason}; {took.TotalSeconds:0.0} s)");
                }
            }
            else if (result is { Found: false } && error is null)
            {
                // This Claude Code version doesn't offer the report: stop trying for a day (or until an update).
                _usageUnsupportedUntil = DateTimeOffset.Now.AddHours(24);
                UsageProblem = result.Problem;
                Log.Info("Claude usage report not available from this Claude Code version");
            }
            else
            {
                _usageFailures++;
                UsageProblem = result?.Problem ?? $"Couldn't run Claude Code's usage report ({error})";
                Log.Warn($"Claude usage refresh failed ({reason}): {result?.Problem ?? error}");
            }
        }
        finally
        {
            UsageRefreshRunning = false;
            StateChanged?.Invoke();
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
                if (m is null || Settings.IsExcluded(m.Cwd) || IsProbeDir(m.Cwd)) return;
                Tracker.ApplyHook(m);
                if (m.EventName is "Stop" or "StopFailure") WakeUsage(); // usage may have changed (the policy decides)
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
        // Diagnostics only: ids and states, never prompts or content.
        if (t.From != t.To)
            Log.Info($"Session {t.Session.SessionId[..Math.Min(8, t.Session.SessionId.Length)]} {t.From} -> {t.To} ({t.Session.Basis})");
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

    private void OnNetworkAvailabilityChanged(object? sender, System.Net.NetworkInformation.NetworkAvailabilityEventArgs e)
    {
        if (!e.IsAvailable) return;
        // Retry HRM soon after reconnecting instead of waiting out the backoff (give DNS/VPN a moment).
        _ = Task.Run(async () =>
        {
            await Task.Delay(TimeSpan.FromSeconds(5));
            if (Hrm.OnNetworkRestored()) { Log.Info("Network available again; retrying HRM"); RequestHrmRefresh(); }
        });
    }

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

    private static readonly IntegrationResult DemoRefused =
        new(false, false, "Not available in demo mode: demo mode never changes Claude Code settings.");

    /// <summary>What enabling would change in Claude Code's settings. Writes nothing.</summary>
    public IntegrationPreview PreviewIntegration() => Profile.AllowClaudeIntegrationChanges
        ? Integration.PreviewInstall(Paths.BridgeExe)
        : new IntegrationPreview(false, false, DemoRefused.Message, Profile.ClaudeSettingsPath, false, null, "", "", [], [], Paths.BackupDir);

    /// <param name="reviewedHash">Hash of settings.json as shown in the preview; the install is refused if it changed since.</param>
    public IntegrationResult InstallIntegration(string? reviewedHash)
    {
        if (!Profile.AllowClaudeIntegrationChanges) return DemoRefused;
        if (!BridgeDeployer.Deploy(Paths, Log) || !File.Exists(Paths.BridgeExe))
            return new IntegrationResult(false, false, "The StatusDock bridge executable is missing; reinstall StatusDock.");
        var r = Integration.Install(Paths.BridgeExe, expectedOriginalHash: reviewedHash);
        Log.Info("Integration install: " + r.Message);
        StateChanged?.Invoke();
        return r;
    }

    public IntegrationResult RemoveIntegration()
    {
        if (!Profile.AllowClaudeIntegrationChanges) return DemoRefused;
        var r = Integration.Uninstall();
        Log.Info("Integration remove: " + r.Message);
        StateChanged?.Invoke();
        return r;
    }

    public IntegrationResult RollbackIntegration()
    {
        if (!Profile.AllowClaudeIntegrationChanges) return DemoRefused;
        var r = Integration.RollbackToLastBackup();
        Log.Info("Integration rollback: " + r.Message);
        StateChanged?.Invoke();
        return r;
    }
}
