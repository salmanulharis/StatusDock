using System.ComponentModel;
using System.Windows.Interop;
using System.Windows.Threading;
using Microsoft.Win32;
using StatusDock.App.Interop;
using StatusDock.App.ViewModels;
using StatusDock.Core.Settings;
using StatusDock.Core.Taskbar;
using static StatusDock.App.Interop.NativeMethods;

namespace StatusDock.App.Views;

/// <summary>
/// Shows the strip on every wanted display. There is one set of monitored data and one set of Windows notifications for all
/// displays; each display only adds a small window. Everything is event-driven:
///  • foreground changes and taskbar moves (auto-hide, resizing) re-check placement at once;
///  • windows opening or closing re-measure the taskbar buttons shortly after;
///  • display changes and Explorer restarts re-discover the taskbars.
/// <see cref="Tick"/> is only the safety net for anything Windows doesn't announce.
/// </summary>
public sealed class TaskbarStrips : IDisposable
{
    private static readonly TimeSpan MeasureFallback = TimeSpan.FromSeconds(30); // one measurement costs about 30 ms of CPU
    private static readonly TimeSpan MonitorFallback = TimeSpan.FromSeconds(30);
    private const int HSHELL_WINDOWCREATED = 1, HSHELL_WINDOWDESTROYED = 2, HSHELL_WINDOWREPLACED = 13;

    private readonly MainViewModel _vm;
    private readonly Func<AppSettings> _settings;
    private readonly Action<string> _log;
    private readonly TaskbarProbe _probe;
    private readonly Dispatcher _dispatcher = Dispatcher.CurrentDispatcher;
    private readonly Dictionary<string, TaskbarStripWindow> _windows = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<nint> _watched = [];
    private readonly DispatcherTimer _measureSoon;
    private readonly WinEventProc _onWinEvent; // kept alive for the hooks
    private readonly uint _taskbarCreated = RegisterWindowMessage("TaskbarCreated");
    private readonly uint _shellHook = RegisterWindowMessage("SHELLHOOK");
    private HwndSource? _messages;
    private nint _foregroundHook, _moveHook;
    private uint _hookedThread;
    private bool _running, _queued, _light;
    private DateTime _measuredAt = DateTime.MinValue, _monitorsAt = DateTime.UtcNow;

    public TaskbarStrips(MainViewModel vm, Func<AppSettings> settings, TaskbarProbe probe, Action<string> log)
    {
        _vm = vm;
        _settings = settings;
        _probe = probe;
        _log = log;
        _measureSoon = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(400) };
        _measureSoon.Tick += (_, _) => { _measureSoon.Stop(); _measuredAt = DateTime.MinValue; Update(); };
        _onWinEvent = OnWinEvent;
        _probe.ContentChanged += OnContentChanged;
        SystemEvents.UserPreferenceChanged += OnUserPreferenceChanged;
        ReadTaskbarTheme();
        Watch(vm.Strip);
    }

    public event Action<TaskbarStripWindow>? HoverOpen;
    public event Action<TaskbarStripWindow>? Clicked;
    public event Action? RightClicked;

    public bool AnyVisible => _windows.Values.Any(w => w.IsVisible);
    public IReadOnlyList<MonitorDescriptor> Monitors => _probe.Monitors;

    /// <summary>Follows the on/off setting; safe to call repeatedly.</summary>
    public void Sync()
    {
        var want = _settings().TaskbarStripEnabled;
        if (want == _running) return;
        _running = want;
        if (want) Start(); else Stop();
    }

    private void Start()
    {
        _messages = new HwndSource(new HwndSourceParameters("StatusDockStripEvents") { Width = 0, Height = 0, WindowStyle = 0, ExtendedWindowStyle = (int)WS_EX_TOOLWINDOW });
        _messages.AddHook(OnMessage);
        RegisterShellHookWindow(_messages.Handle);
        _foregroundHook = SetWinEventHook(EVENT_SYSTEM_FOREGROUND, EVENT_SYSTEM_FOREGROUND, 0, _onWinEvent, 0, 0, WINEVENT_OUTOFCONTEXT | WINEVENT_SKIPOWNPROCESS);
        Update();
    }

    private void Stop()
    {
        _measureSoon.Stop();
        if (_foregroundHook != 0) { UnhookWinEvent(_foregroundHook); _foregroundHook = 0; }
        if (_moveHook != 0) { UnhookWinEvent(_moveHook); _moveHook = 0; _hookedThread = 0; }
        if (_messages is not null)
        {
            DeregisterShellHookWindow(_messages.Handle);
            _messages.RemoveHook(OnMessage);
            _messages.Dispose();
            _messages = null;
        }
        foreach (var id in _windows.Keys.ToList()) Remove(id);
        _vm.Strip.StatusText = _vm.StripStatusText = StripLayout.Describe(StripHiddenReason.Disabled);
    }

    /// <summary>Safety net, called by the app's single UI timer.</summary>
    public void Tick()
    {
        Sync();
        if (_running) Update();
    }

    // ------------------------------------------------------------------ notifications

    private void OnWinEvent(nint hook, uint evt, nint hwnd, int idObject, int idChild, uint thread, uint time)
    {
        if (evt == EVENT_SYSTEM_FOREGROUND || idObject == 0 && _watched.Contains(hwnd)) QueueUpdate();
    }

    private nint OnMessage(nint hwnd, int msg, nint wParam, nint lParam, ref bool handled)
    {
        if (msg == _shellHook && _shellHook != 0)
        {
            // Taskbar buttons appear and disappear with windows. Title changes (the most frequent message) are ignored.
            if ((int)wParam is HSHELL_WINDOWCREATED or HSHELL_WINDOWDESTROYED or HSHELL_WINDOWREPLACED) MeasureSoon();
            else if ((int)wParam is 0x35 or 0x36) QueueUpdate(); // an app entered or left full screen
        }
        else if (msg is WM_DISPLAYCHANGE or WM_SETTINGCHANGE || msg == _taskbarCreated && _taskbarCreated != 0)
        {
            _probe.InvalidateMonitors();
            QueueUpdate();
            MeasureSoon();
        }
        return 0;
    }

    private void OnContentChanged() => _dispatcher.BeginInvoke(DispatcherPriority.Normal, () =>
    {
        if (!_running) return;
        Update();
        MeasureSoon(); // the buttons may still be moving: measure until the layout is steady
    });

    private void MeasureSoon() { if (!_measureSoon.IsEnabled) _measureSoon.Start(); }

    public void QueueUpdate()
    {
        if (_queued || !_running) return;
        _queued = true;
        _dispatcher.BeginInvoke(DispatcherPriority.Background, () => { _queued = false; Update(); });
    }

    // ------------------------------------------------------------------ placement

    private void Update()
    {
        if (!_running) return;
        var now = DateTime.UtcNow;
        if (now - _monitorsAt > MonitorFallback) { _monitorsAt = now; _probe.InvalidateMonitors(); }
        var settings = _settings();
        var bars = _probe.Snapshot();
        WatchTaskbars(bars);

        var wanted = _vm.Strip.Items.Count == 0 ? [] : bars.Where(b => StripMonitors.IsWanted(b.Monitor, settings.TaskbarStripMonitors,
            settings.TaskbarStripSelectedMonitors, bars.Select(x => x.Monitor))).ToList();
        foreach (var id in _windows.Keys.Where(id => wanted.All(b => b.Monitor.Id != id)).ToList()) Remove(id);

        // A hidden or covered taskbar has nothing useful to measure (its elements are off screen).
        var measurable = wanted.Where(b => StripLayout.Compute(b.Snapshot with { ContentRight = 0 }, true, 1).Reason
            is StripHiddenReason.None or StripHiddenReason.NotEnoughSpace).ToList();
        if (measurable.Count > 0 && (now - _measuredAt > MeasureFallback || measurable.Any(b => b.Snapshot.ContentRight is null) && now - _measuredAt > TimeSpan.FromSeconds(1)) &&
            _probe.MeasureContentAsync(measurable.ConvertAll(b => b.Hwnd)))
            _measuredAt = now;

        var again = false;
        foreach (var bar in wanted) again |= !WindowFor(bar.Monitor).Place(bar);
        if (again) QueueUpdate();
        UpdateStatus(bars, wanted);
    }

    private TaskbarStripWindow WindowFor(MonitorDescriptor monitor)
    {
        if (_windows.TryGetValue(monitor.Id, out var w))
        {
            // The primary display changed: that strip and the shared preview strip must swap.
            if (ReferenceEquals(w.Strip, _vm.Strip) == monitor.IsPrimary) return w;
            Remove(monitor.Id);
        }
        if (monitor.IsPrimary)
            foreach (var id in _windows.Where(x => ReferenceEquals(x.Value.Strip, _vm.Strip)).Select(x => x.Key).ToList()) Remove(id);
        var strip = monitor.IsPrimary ? _vm.Strip : _vm.AddStrip();
        if (!monitor.IsPrimary) { strip.ApplyTaskbarTheme(_light); Watch(strip); }
        w = new TaskbarStripWindow(strip, monitor.Id) { Log = _log };
        w.HoverOpen += x => HoverOpen?.Invoke(x);
        w.Clicked += x => Clicked?.Invoke(x);
        w.RightClicked += () => RightClicked?.Invoke();
        return _windows[monitor.Id] = w;
    }

    private void Remove(string id)
    {
        if (!_windows.Remove(id, out var w)) return;
        w.Close();
        if (ReferenceEquals(w.Strip, _vm.Strip)) return;
        Unwatch(w.Strip);
        _vm.RemoveStrip(w.Strip);
    }

    /// <summary>Follow the taskbars' own window moves; re-hooked when Explorer restarts.</summary>
    private void WatchTaskbars(List<TaskbarInfo> bars)
    {
        _watched.Clear();
        foreach (var b in bars)
        {
            _watched.Add(b.Hwnd);
            if (FindWindowEx(b.Hwnd, 0, "TrayNotifyWnd", null) is var tray and not 0) _watched.Add(tray);
        }
        var thread = bars.Count == 0 ? 0 : GetWindowThreadProcessId(bars[0].Hwnd, out _);
        if (thread == _hookedThread) return;
        if (_moveHook != 0) UnhookWinEvent(_moveHook);
        _hookedThread = thread;
        _moveHook = 0;
        if (thread == 0) return;
        GetWindowThreadProcessId(bars[0].Hwnd, out var pid);
        _moveHook = SetWinEventHook(EVENT_OBJECT_LOCATIONCHANGE, EVENT_OBJECT_LOCATIONCHANGE, 0, _onWinEvent, pid, thread, WINEVENT_OUTOFCONTEXT);
    }

    private void UpdateStatus(List<TaskbarInfo> bars, List<TaskbarInfo> wanted)
    {
        if (_vm.Strip.Items.Count == 0) { _vm.StripStatusText = StripLayout.Describe(StripHiddenReason.NoSections); return; }
        if (bars.Count == 0) { _vm.StripStatusText = StripLayout.Describe(StripHiddenReason.NoTaskbar); return; }
        var lines = wanted.Select(b => (Name: Name(b.Monitor), Text: _windows[b.Monitor.Id].Strip.StatusText)).ToList();
        var text = lines.Count == 1 ? lines[0].Text : string.Join(Environment.NewLine, lines.Select(l => $"{l.Name}: {l.Text}"));
        if (_probe.Monitors.Count > bars.Count)
            text += Environment.NewLine + "Displays without a Windows taskbar can't show the strip (Windows Settings → Personalisation → Taskbar → Taskbar behaviours → Show my taskbar on all displays).";
        _vm.StripStatusText = text;
    }

    /// <summary>"Display 2 (primary), 1920 × 1080".</summary>
    public static string Name(MonitorDescriptor m) =>
        $"Display {m.DeviceName.Replace(@"\\.\DISPLAY", "")}{(m.IsPrimary ? " (primary)" : "")}, {m.Bounds.Width} × {m.Bounds.Height}";

    // ------------------------------------------------------------------ content and appearance changes

    private void Watch(TaskbarStripViewModel s) { s.PropertyChanged += OnStripChanged; s.LookChanged += QueueUpdate; }
    private void Unwatch(TaskbarStripViewModel s) { s.PropertyChanged -= OnStripChanged; s.LookChanged -= QueueUpdate; }

    private void OnStripChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(TaskbarStripViewModel.Summary)) QueueUpdate(); // the content may need more or less room
    }

    private void OnUserPreferenceChanged(object? sender, UserPreferenceChangedEventArgs e)
    {
        if (e.Category is UserPreferenceCategory.General or UserPreferenceCategory.Color or UserPreferenceCategory.VisualStyle)
            _dispatcher.BeginInvoke(ReadTaskbarTheme);
    }

    /// <summary>The taskbar follows the Windows (not app) theme: SystemUsesLightTheme.</summary>
    private void ReadTaskbarTheme()
    {
        _light = TrayIconRenderer.TaskbarIsLight();
        _vm.Strip.ApplyTaskbarTheme(_light);
        foreach (var w in _windows.Values) if (!ReferenceEquals(w.Strip, _vm.Strip)) w.Strip.ApplyTaskbarTheme(_light);
    }

    public void Dispose()
    {
        _running = false;
        Stop();
        _probe.ContentChanged -= OnContentChanged;
        SystemEvents.UserPreferenceChanged -= OnUserPreferenceChanged;
        Unwatch(_vm.Strip);
    }
}
