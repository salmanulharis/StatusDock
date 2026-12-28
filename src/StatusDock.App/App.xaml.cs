using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Threading;
using StatusDock.App.Interop;
using StatusDock.App.Services;
using StatusDock.App.ViewModels;
using StatusDock.App.Views;
using StatusDock.App.Views.Pages;
using StatusDock.Core.Common;
using StatusDock.Core.Sessions;

namespace StatusDock.App;

public partial class App : Application
{
    private readonly SingleInstance _instance;
    private readonly bool _background;
    private AppHost _host = null!;
    private TrayIcon _tray = null!;
    private TrayIconRenderer _renderer = null!;
    private MainViewModel _vm = null!;
    private PopupWindow? _popup;
    private object? _popupOwner;
    private DashboardWindow? _dashboard;
    private TaskbarStrips _strips = null!;
    private readonly TaskbarProbe _probe;
    private DispatcherTimer _uiTimer = null!;
    private DispatcherTimer _hoverTimer = null!;
    private int _refreshQueued;
    private DateTime _lastTrayUpdate = DateTime.MinValue;

    private readonly Core.Runtime.RuntimeProfile _profile;

    public App(SingleInstance instance, bool background, Core.Runtime.RuntimeProfile profile, TaskbarProbe probe)
    {
        _probe = probe;
        _instance = instance;
        _background = background;
        _profile = profile;
    }

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        var log = new FileLog(_profile.Paths.LogsDir);
        HookCrashHandlers(log);

        _host = new AppHost(_profile, log);
        ThemeService.Initialize(_host.Settings.Theme);

        _vm = new MainViewModel(_host, Navigate);
        _vm.ConfirmIntegrationChange = preview =>
        {
            ThemeService.EnsureWindowTheme();
            var dlg = new IntegrationPreviewWindow(preview);
            if (_dashboard is { IsVisible: true }) dlg.Owner = _dashboard;
            else dlg.WindowStartupLocation = WindowStartupLocation.CenterScreen;
            return dlg.ShowDialog() == true;
        };

        _tray = new TrayIcon();
        _renderer = new TrayIconRenderer();
        _host.Notifier = new NotificationService(_tray, () => _host.Settings, log);
        WireTray();

        _host.StateChanged += QueueRefresh;
        ThemeService.Changed += () => { _lastTrayUpdate = DateTime.MinValue; UpdateTray(); };
        // Saved values first, then the tray icon and the strips; everything that syncs or starts helpers runs on background tasks.
        _host.Start();
        _vm.Refresh(details: false);
        UpdateTray(force: true);
        CreateStrips();

        if (_profile.AllowAutostart)
        {
            try { AutoStart.Refresh(_host.Settings.LaunchAtStartup); } catch (Exception ex) { log.Warn("Autostart", ex); }
            // If StatusDock crashes after running ≥60 s, Windows restarts it (in the background).
            NativeMethods.RegisterApplicationRestart("--background", 0);
            _ = Task.Delay(TimeSpan.FromSeconds(30)).ContinueWith(_ => UpdateService.RemoveInstalledPackageCopy(log), TaskScheduler.Default);
        }

        _uiTimer = new DispatcherTimer(DispatcherPriority.Background);
        _uiTimer.Tick += (_, _) => OnUiTick();
        SetHeartbeat();
        _uiTimer.Start();

        _hoverTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(Math.Max(1, _host.Settings.HoverDelayMs)) };
        _hoverTimer.Tick += (_, _) => { _hoverTimer.Stop(); OpenPopupFromHover(); };

        _instance.OnActivationRequested(() => Dispatcher.BeginInvoke(() => Navigate("overview")));
        _instance.OnPopupRequested(() => Dispatcher.BeginInvoke(() =>
        {
            if (PopupOpen) _popup!.HideAnimated();
            else ShowPopup(_tray, _tray.GetIconRect, pinned: true);
        }));

        if (!_background && (_host.IsFirstRun || _host.Settings.ShowDashboardOnLaunch))
            Navigate(_host.IsFirstRun ? "connections" : "overview");
        if (_host.IsFirstRun) _host.SaveSettings(); // create settings.json so the next start is not "first run"
    }

    // ------------------------------------------------------------------ tray

    private void WireTray()
    {
        _tray.PopupOpen += () =>
        {
            if (!_host.Settings.HoverOpensPopup || PopupOpen) return;
            _hoverTimer.Interval = TimeSpan.FromMilliseconds(Math.Max(1, _host.Settings.HoverDelayMs));
            _hoverTimer.Start();
        };
        _tray.PopupClose += () => _hoverTimer.Stop();
        _tray.Click += () =>
        {
            _hoverTimer.Stop();
            TogglePopup(_tray, _tray.GetIconRect);
        };
        _tray.DoubleClick += () => { _popup?.HideAnimated(); Navigate("overview"); };
        _tray.ContextMenu += ShowContextMenu;
        _tray.BalloonClicked += () => Navigate(_host.Notifier?.LastNavigateTo ?? "overview");
    }

    // ------------------------------------------------------------------ taskbar strip

    private void CreateStrips()
    {
        _strips = new TaskbarStrips(_vm, () => _host.Settings, _probe, _host.Log.Info);
        _strips.HoverOpen += strip =>
        {
            // Hovering another display's strip moves an open hover popup there; a pinned popup stays where it is.
            if (_host.Settings.HoverOpensPopup && (!PopupOpen || !_popup!.IsPinned && _popupOwner != strip))
                ShowPopup(strip, strip.ContentRect, pinned: false);
        };
        _strips.Clicked += strip => TogglePopup(strip, strip.ContentRect);
        _strips.RightClicked += ShowContextMenu;
        _vm.ConnectedMonitors = () => _strips.Monitors;
        _strips.Sync();
    }

    // ------------------------------------------------------------------ popup

    private bool PopupOpen => _popup is { IsOpen: true };
    private bool WindowOpen => PopupOpen || _dashboard is { IsVisible: true };

    /// <param name="owner">The tray icon or strip it was opened from; the popup opens on that display.</param>
    private void ShowPopup(object owner, Func<NativeMethods.RECT?> anchor, bool pinned)
    {
        if (_popup is null)
        {
            ThemeService.EnsureWindowTheme();
            _popup = new PopupWindow { DataContext = _vm };
            _popup.Opened += OnWindowOpened; // refreshes sessions and, if older than 2 min, usage
        }
        _popupOwner = owner;
        _vm.Refresh(); // complete before the first frame is drawn
        _popup.ShowAt(anchor, pinned);
    }

    private void TogglePopup(object owner, Func<NativeMethods.RECT?> anchor)
    {
        if (PopupOpen && _popup!.IsPinned && _popupOwner == owner) _popup.HideAnimated();
        else ShowPopup(owner, anchor, pinned: true);
    }

    private void OnWindowOpened()
    {
        _hiddenSince = null;
        _host.UiVisible = true;
        SetHeartbeat();
        RefreshNow();
    }

    private void OpenPopupFromHover()
    {
        // Only open if the pointer is still on the icon (avoid opening after a quick pass-through).
        // Tolerance of one icon cell: for icons in the ^ overflow flyout Windows can report the rect one row off.
        NativeMethods.GetCursorPos(out var pt);
        if (_tray.GetIconRect() is { } r && !r.Contains(pt, Math.Max(6, Math.Max(r.Width, r.Height)))) return;
        ShowPopup(_tray, _tray.GetIconRect, pinned: false);
    }

    private void ShowContextMenu()
    {
        _popup?.HideAnimated();
        ThemeService.EnsureWindowTheme();
        var menu = new ContextMenu { Placement = PlacementMode.MousePoint, FontSize = 14 };
        void Add(string header, Action action)
        {
            var item = new MenuItem { Header = header };
            item.Click += (_, _) => action();
            menu.Items.Add(item);
        }
        Add("Open dashboard", () => Navigate("overview"));
        Add("Projects", () => Navigate("projects"));
        Add("Refresh now", () => _vm.RefreshAllCommand.Execute(null));
        menu.Items.Add(new Separator());
        Add("Connections", () => Navigate("connections"));
        Add("Settings", () => Navigate("settings"));
        Add(_host.Settings.TaskbarStripEnabled ? "Hide taskbar strip" : "Show taskbar strip", () =>
        {
            _host.UpdateSettings(s => s.TaskbarStripEnabled = !s.TaskbarStripEnabled);
            _strips.Sync();
            SetHeartbeat();
        });
        menu.Items.Add(new Separator());
        Add("Exit StatusDock", ExitApp);
        NativeMethods.SetForegroundWindow(_tray.Handle);
        menu.IsOpen = true;
    }

    private void UpdateTray(bool force = false)
    {
        if (!force && DateTime.UtcNow - _lastTrayUpdate < TimeSpan.FromSeconds(2)) return;
        _lastTrayUpdate = DateTime.UtcNow;
        var hrm = _vm.Hrm;
        var p = _vm.Projects;
        var showProgress = _host.Settings.TrayIconShowsProgress;
        var state = new TrayIconState(
            showProgress && hrm.HasData ? hrm.Progress : null,
            hrm.HasData && hrm.IsOnShift,
            !showProgress ? null : p.Waiting > 0 ? System.Windows.Media.Color.FromRgb(0xF5, 0x9E, 0x0B)
                : p.Running > 0 ? System.Windows.Media.Color.FromRgb(0x22, 0xC5, 0x5E) : null,
            showProgress && hrm.Health.Status == Core.Providers.ProviderStatus.Error);

        var tip = new StringBuilder(_host.IsDemo ? "StatusDock (demo data)" : "StatusDock");
        if (hrm.HasData) tip.Append($"\n{hrm.StatusText} · {hrm.WorkedText} {hrm.TargetText}");
        if (_vm.Usage.FiveHour.HasValue || _vm.Usage.Weekly.HasValue)
            tip.Append($"\nClaude 5h {_vm.Usage.FiveHour.PercentText} · week {_vm.Usage.Weekly.PercentText}");
        if (p.Running + p.Waiting > 0) tip.Append($"\n{p.Running} {p.RunningLabel} · {p.Waiting} waiting");

        var icon = _renderer.Render(state);
        _tray.Update(icon, tip.ToString(), richPopup: _host.Settings.HoverOpensPopup);
    }

    // ------------------------------------------------------------------ refresh loop

    private void QueueRefresh()
    {
        if (Interlocked.Exchange(ref _refreshQueued, 1) == 1) return;
        Dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
        {
            Interlocked.Exchange(ref _refreshQueued, 0);
            RefreshNow();
        });
    }

    private void RefreshNow()
    {
        try
        {
            _vm.Refresh(details: WindowOpen);
            UpdateTray();
            _strips?.QueueUpdate(); // settings may have changed
        }
        catch (Exception ex) { _host.Log.Warn("UI refresh failed", ex); }
    }

    private static readonly TimeSpan DashboardLinger = TimeSpan.FromMinutes(1), PopupLinger = TimeSpan.FromMinutes(10);
    private DateTime? _hiddenSince;
    private DateTime _refreshedAt;
    private bool _startupCleaned;
    private readonly DateTime _startedAt = DateTime.UtcNow;

    /// <summary>
    /// The only periodic UI timer. Live counters tick every second while a window is open. In the background state changes
    /// arrive as events, so it is just the safety net for the strips and moves the clock-like values on (worked time,
    /// "stale" marks); with the strips off only the tray icon is left to update.
    /// </summary>
    private void SetHeartbeat()
    {
        var want = TimeSpan.FromSeconds(WindowOpen ? 1 : _host.Settings.TaskbarStripEnabled ? 2 : 15);
        if (_uiTimer.Interval != want) _uiTimer.Interval = want;
    }

    private void OnUiTick()
    {
        var visible = WindowOpen;
        _host.UiVisible = visible;
        SetHeartbeat();
        _strips.Tick();
        var now = DateTime.UtcNow;
        if (visible || now - _refreshedAt >= TimeSpan.FromSeconds(_strips.AnyVisible ? 4 : 15))
        {
            _refreshedAt = now;
            RefreshNow();
        }
        if (visible) _hiddenSince = null;
        else ReleaseUnusedWindows(now);
    }

    /// <summary>
    /// Gives back what closed windows used: the dashboard after a minute, the popup (opened far more often) after ten. The
    /// collection runs only when something large was really freed: once after startup and once per released window.
    /// </summary>
    private void ReleaseUnusedWindows(DateTime now)
    {
        _hiddenSince ??= now;
        var hidden = now - _hiddenSince.Value;
        var released = false;
        if (_dashboard is not null && hidden > DashboardLinger) { _dashboard.Release(); _dashboard = null; released = true; }
        if (_popup is not null && hidden > PopupLinger) { _popup.Close(); _popup = null; _popupOwner = null; released = true; }
        if (!_startupCleaned && now - _startedAt > TimeSpan.FromSeconds(12)) _startupCleaned = released = true;
        // After the window's own shutdown work has run.
        if (released) Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, () => GC.Collect(2, GCCollectionMode.Aggressive, blocking: true, compacting: true));
    }

    // ------------------------------------------------------------------ navigation

    private void Navigate(string page)
    {
        _popup?.HideAnimated();
        if (_dashboard is null)
        {
            ThemeService.EnsureWindowTheme();
            _dashboard = new DashboardWindow(_vm, CreatePage);
            if (_host.IsDemo) _dashboard.Title = "StatusDock (demo data)";
            _dashboard.IsVisibleChanged += (_, e) => { if (e.NewValue is true) OnWindowOpened(); };
        }
        _dashboard.Navigate(page);
        if (!_dashboard.IsVisible) _dashboard.Show();
        if (_dashboard.WindowState == WindowState.Minimized) _dashboard.WindowState = WindowState.Normal;
        _dashboard.Activate();
        _vm.InvalidateIntegration();
        RefreshNow();
    }

    private FrameworkElement CreatePage(string page) => page switch
    {
        "attendance" => new AttendancePage(),
        "usage" => new UsagePage(),
        "codex" => new CodexPage(),
        "projects" => new ProjectsPage(),
        "connections" => new ConnectionsPage(),
        "settings" => new SettingsPage(_host),
        _ => new OverviewPage(),
    };

    // ------------------------------------------------------------------ lifecycle

    private void ExitApp()
    {
        _uiTimer.Stop();
        _strips.Dispose();
        _popup?.Close();
        _dashboard?.Hide();
        Shutdown();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _uiTimer?.Stop();
        try { _host.DisposeAsync().AsTask().Wait(TimeSpan.FromSeconds(3)); } catch { }
        _tray?.Dispose();
        _renderer?.Dispose();
        base.OnExit(e);
    }

    private void HookCrashHandlers(ILog log)
    {
        DispatcherUnhandledException += (_, e) =>
        {
            log.Error("Unhandled UI exception", e.Exception);
            e.Handled = true; // keep the tray app alive; the failing action is abandoned
        };
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            log.Error("Fatal exception", e.ExceptionObject as Exception);
            try { _host?.SaveState(); } catch { }
        };
        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            log.Warn("Unobserved task exception", e.Exception);
            e.SetObserved();
        };
    }
}
