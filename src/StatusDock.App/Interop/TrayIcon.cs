using System.Runtime.InteropServices;
using System.Windows.Interop;
using static StatusDock.App.Interop.NativeMethods;

namespace StatusDock.App.Interop;

/// <summary>
/// Native notification-area icon using the supported Shell_NotifyIcon API (NOTIFYICON_VERSION_4).
/// Without NIF_SHOWTIP, Windows sends NIN_POPUPOPEN / NIN_POPUPCLOSE on hover — the documented way to
/// show a custom rich popup instead of the plain tooltip. Survives Explorer restarts (TaskbarCreated).
/// </summary>
public sealed class TrayIcon : IDisposable
{
    private const uint IconId = 1;
    private const int CallbackMessage = WM_USER + 0x55;

    private readonly HwndSource _window;
    private readonly uint _taskbarCreated;
    private nint _hIcon;
    private string _tooltip = "StatusDock";
    private bool _richPopup = true;
    private bool _added;

    public TrayIcon()
    {
        var p = new HwndSourceParameters("StatusDockTrayWindow")
        {
            Width = 0, Height = 0, WindowStyle = 0, ExtendedWindowStyle = (int)WS_EX_TOOLWINDOW,
        };
        _window = new HwndSource(p);
        _window.AddHook(WndProc);
        _taskbarCreated = RegisterWindowMessage("TaskbarCreated");
    }

    public nint Handle => _window.Handle;

    /// <summary>Hover popup requested by the shell (after the system hover delay).</summary>
    public event Action? PopupOpen;
    public event Action? PopupClose;
    public event Action? Click;
    public event Action? DoubleClick;
    public event Action? ContextMenu;
    public event Action? BalloonClicked;

    public void Show(nint hIcon, string tooltip, bool richPopup)
    {
        _hIcon = hIcon;
        _tooltip = Trim(tooltip, 127);
        _richPopup = richPopup;
        Add();
    }

    private void Add()
    {
        var data = Data(NIF_MESSAGE | NIF_ICON | NIF_TIP | (_richPopup ? 0 : NIF_SHOWTIP));
        _added = Shell_NotifyIconW(NIM_ADD, ref data);
        if (!_added)
        {
            // Stale icon from a crashed instance: replace it.
            Shell_NotifyIconW(NIM_DELETE, ref data);
            _added = Shell_NotifyIconW(NIM_ADD, ref data);
        }
        data.uVersion = NOTIFYICON_VERSION_4;
        Shell_NotifyIconW(NIM_SETVERSION, ref data);
    }

    public void Update(nint hIcon, string tooltip, bool richPopup)
    {
        if (_added && hIcon == _hIcon && Trim(tooltip, 127) == _tooltip && richPopup == _richPopup) return; // nothing changed
        var flagsChanged = richPopup != _richPopup;
        _hIcon = hIcon;
        _tooltip = Trim(tooltip, 127);
        _richPopup = richPopup;
        if (!_added) { Add(); return; }
        if (flagsChanged) { Remove(); Add(); return; }
        var data = Data(NIF_ICON | NIF_TIP | (_richPopup ? 0 : NIF_SHOWTIP));
        if (!Shell_NotifyIconW(NIM_MODIFY, ref data)) Add();
    }

    public void ShowBalloon(string title, string text, bool warning = false)
    {
        var data = Data(NIF_INFO);
        data.szInfoTitle = Trim(title, 63);
        data.szInfo = Trim(text, 255);
        data.dwInfoFlags = (warning ? NIIF_WARNING : NIIF_INFO) | NIIF_RESPECT_QUIET_TIME;
        Shell_NotifyIconW(NIM_MODIFY, ref data);
    }

    /// <summary>Icon rectangle in physical screen pixels, if the shell can provide it.</summary>
    public RECT? GetIconRect()
    {
        var id = new NOTIFYICONIDENTIFIER { cbSize = (uint)Marshal.SizeOf<NOTIFYICONIDENTIFIER>(), hWnd = Handle, uID = IconId };
        return Shell_NotifyIconGetRect(ref id, out var r) == 0 && r.Width > 0 ? r : null;
    }

    public void FocusIcon()
    {
        var data = Data(0);
        Shell_NotifyIconW(NIM_SETFOCUS, ref data);
    }

    private NOTIFYICONDATAW Data(uint flags) => new()
    {
        cbSize = (uint)Marshal.SizeOf<NOTIFYICONDATAW>(),
        hWnd = Handle,
        uID = IconId,
        uFlags = flags,
        uCallbackMessage = CallbackMessage,
        hIcon = _hIcon,
        szTip = _tooltip,
        szInfo = "",
        szInfoTitle = "",
    };

    private nint WndProc(nint hwnd, int msg, nint wParam, nint lParam, ref bool handled)
    {
        if (msg == _taskbarCreated && _taskbarCreated != 0)
        {
            _added = false;
            Add(); // Explorer restarted
            return 0;
        }
        if (msg != CallbackMessage) return 0;

        var evt = (int)(lParam.ToInt64() & 0xFFFF);
        switch (evt)
        {
            case NIN_POPUPOPEN: PopupOpen?.Invoke(); break;
            case NIN_POPUPCLOSE: PopupClose?.Invoke(); break;
            case NIN_SELECT:
            case NIN_KEYSELECT: Click?.Invoke(); break;
            case WM_LBUTTONDBLCLK: DoubleClick?.Invoke(); break;
            case WM_CONTEXTMENU: ContextMenu?.Invoke(); break;
            case NIN_BALLOONUSERCLICK: BalloonClicked?.Invoke(); break;
        }
        handled = true;
        return 0;
    }

    private void Remove()
    {
        var data = Data(0);
        Shell_NotifyIconW(NIM_DELETE, ref data);
        _added = false;
    }

    private static string Trim(string s, int max) => s.Length <= max ? s : s[..(max - 1)] + "…";

    public void Dispose()
    {
        Remove();
        _window.RemoveHook(WndProc);
        _window.Dispose();
    }
}
