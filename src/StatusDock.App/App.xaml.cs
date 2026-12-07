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
    private PopupWindow _popup = null!;
    private DashboardWindow? _dashboard;
    private TaskbarStripWindow _strip = null!;
    private bool _stripRunning;
    private DispatcherTimer _uiTimer = null!;
    private DispatcherTimer _hoverTimer = null!;
    private int _refreshQueued;
    private DateTime _lastTrayUpdate = DateTime.MinValue;

    private readonly Core.Runtime.RuntimeProfile _profile;

    public App(SingleInstance instance, bool background, Core.Runtime.RuntimeProfile profile)
    {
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
            var dlg = new IntegrationPreviewWindow(preview);
            if (_dashboard is { IsVisible: true }) dlg.Owner = _dashboard;
            else dlg.WindowStartupLocation = WindowStartupLocation.CenterScreen;
            return dlg.ShowDialog() == true;
        };
        _popup = new PopupWindow { DataContext = _vm };
        _popup.Opened += () => { _host.UiVisible = true; RefreshNow(); }; // refreshes sessions and, if older than 2 min, usage

        _tray = new TrayIcon();
        _renderer = new TrayIconRenderer();
        _host.Notifier = new NotificationService(_tray, () => _host.Settings, log);
        WireTray();
        CreateStrip();

        _host.StateChanged += QueueRefresh;
        ThemeService.Changed += () => { _lastTrayUpdate = DateTime.MinValue; UpdateTray(); };
        _host.Start();

        if (_profile.AllowAutostart)
        {
            try { AutoStart.Refresh(_host.Settings.LaunchAtStartup); } catch (Exception ex) { log.Warn("Autostart", ex); }
            // If StatusDock crashes after running ≥60 s, Windows restarts it (in the background).
            NativeMethods.RegisterApplicationRestart("--background", 0);
        }

        _uiTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(1) };
        _uiTimer.Tick += (_, _) => OnUiTick();
        _uiTimer.Start();

        _hoverTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(Math.Max(1, _host.Settings.HoverDelayMs)) };
        _hoverTimer.Tick += (_, _) => { _hoverTimer.Stop(); OpenPopupFromHover(); };

        _vm.Refresh();
        UpdateTray(force: true);
        _instance.OnActivationRequested(() => Dispatcher.BeginInvoke(() => Navigate("overview")));
        _instance.OnPopupRequested(() => Dispatcher.BeginInvoke(() =>
        {
            if (_popup.IsOpen) _popup.HideAnimated();
            else _popup.ShowAt(_tray.GetIconRect, pinned: true);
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
            if (!_host.Settings.HoverOpensPopup || _popup.IsOpen) return;
            _hoverTimer.Interval = TimeSpan.FromMilliseconds(Math.Max(1, _host.Settings.HoverDelayMs));
            _hoverTimer.Start();
        };
        _tray.PopupClose += () => _hoverTimer.Stop();
        _tray.Click += () =>
        {
            _hoverTimer.Stop();
            if (_popup.IsOpen && _popup.IsPinned) _popup.HideAnimated();
            else _popup.ShowAt(_tray.GetIconRect, pinned: true);
        };
        _tray.DoubleClick += () => { _popup.HideAnimated(); Navigate("overview"); };
        _tray.ContextMenu += ShowContextMenu;
        _tray.BalloonClicked += () => Navigate(_host.Notifier?.LastNavigateTo ?? "overview");
    }

    // ------------------------------------------------------------------ taskbar strip

    private void CreateStrip()
    {
        _strip = new TaskbarStripWindow(_vm, () => _host.Settings.TaskbarStripEnabled) { Log = _host.Log.Info };
        _strip.HoverOpen += () =>
        {
            if (_host.Settings.HoverOpensPopup && !_popup.IsOpen) _popup.ShowAt(_strip.ContentRect, pinned: false);
        };
        _strip.Clicked += () =>
        {
            if (_popup.IsOpen && _popup.IsPinned) _popup.HideAnimated();
            else _popup.ShowAt(_strip.ContentRect, pinned: true);
        };
        _strip.RightClicked += ShowContextMenu;
        _stripRunning = _host.Settings.TaskbarStripEnabled;
        if (_stripRunning) _strip.Start();
    }

    /// <summary>Follows the setting without a restart.</summary>
    private void SyncStripEnabled()
    {
        var want = _host.Settings.TaskbarStripEnabled;
        if (want == _stripRunning) return;
        _stripRunning = want;
        if (want) _strip.Start(); else _strip.Stop();
    }

    private void OpenPopupFromHover()
    {
        // Only open if the pointer is still on the icon (avoid opening after a quick pass-through).
        // Tolerance of one icon cell: for icons in the ^ overflow flyout Windows can report the rect one row off.
        NativeMethods.GetCursorPos(out var pt);
        if (_tray.GetIconRect() is { } r && !r.Contains(pt, Math.Max(6, Math.Max(r.Width, r.Height)))) return;
        _popup.ShowAt(_tray.GetIconRect, pinned: false);
    }

    private void ShowContextMenu()
    {
        _popup.HideAnimated();
        var menu = new ContextMenu { Placement = PlacementMode.MousePoint };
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
            SyncStripEnabled();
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
            _vm.Refresh();
            UpdateTray();
        }
        catch (Exception ex) { _host.Log.Warn("UI refresh failed", ex); }
    }

    private int _tick;
    private int _hiddenTicks;

    private static void TrimMemory()
    {
        GC.Collect(2, GCCollectionMode.Optimized, blocking: false, compacting: true);
        NativeMethods.K32EmptyWorkingSet(NativeMethods.GetCurrentProcess());
    }

    private void OnUiTick()
    {
        var visible = _popup.IsOpen || (_dashboard?.IsVisible ?? false);
        _host.UiVisible = visible;
        _tick++;
        SyncStripEnabled();
        // Live counters tick every second while a window is open; the taskbar strip (always visible) refreshes every
        // 5 s — state changes from hooks/HRM refresh it immediately anyway; otherwise the tray refreshes every 30 s.
        var stripShown = _stripRunning && _strip.IsVisible;
        if (visible || _tick % 30 == 0 || (stripShown && _tick % 5 == 0)) RefreshNow();
        // Background-only: hand unused pages back to Windows shortly after windows close, then every 10 minutes.
        if (visible) _hiddenTicks = 0;
        else if (++_hiddenTicks is 5 or 600) TrimMemory();
        if (_hiddenTicks >= 600) _hiddenTicks = 6;
    }

    // ------------------------------------------------------------------ navigation

    private void Navigate(string page)
    {
        _popup.HideAnimated();
        if (_dashboard is null)
        {
            _dashboard = new DashboardWindow(_vm, CreatePage);
            if (_host.IsDemo) _dashboard.Title = "StatusDock (demo data)";
            _dashboard.IsVisibleChanged += (_, _) => { if (_dashboard.IsVisible) _host.UiVisible = true; };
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
        _strip?.Close();
        _popup.Close();
        _dashboard?.Hide();
        Shutdown();
    }

    protected override void OnExit(ExitEventArgs e)
    {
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
