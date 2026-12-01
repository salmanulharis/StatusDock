using System.Windows.Media;
using StatusDock.Core.Providers;
using StatusDock.Core.Sessions;

namespace StatusDock.App.ViewModels;

/// <summary>
/// The single source of status colours, used by code and XAML (<c>{x:Static vm:Palette.X}</c>) alike, chosen to read
/// on both light and dark surfaces. One colour per meaning:
/// Running/Busy green · Waiting amber · Responded blue · Completed violet · Background cyan ·
/// Idle slate · Unknown zinc · Interrupted red · Disconnected/Ended stone.
/// Busy shares Running's green (a turn is in progress); its label says that the exact sub-state is unconfirmed.
/// </summary>
public static class Palette
{
    public static readonly SolidColorBrush Running = Make(0x22, 0xA3, 0x5A);
    public static readonly SolidColorBrush Busy = Running;
    public static readonly SolidColorBrush Background = Make(0x06, 0xB6, 0xD4);
    public static readonly SolidColorBrush BackgroundSoft = MakeA(0x26, 0x06, 0xB6, 0xD4);
    public static readonly SolidColorBrush BackgroundText = Make(0x22, 0xD3, 0xEE);
    public static readonly SolidColorBrush Waiting = Make(0xE5, 0x9E, 0x0B);
    public static readonly SolidColorBrush Responded = Make(0x3B, 0x82, 0xF6);
    public static readonly SolidColorBrush Completed = Make(0x8B, 0x5C, 0xF6);
    public static readonly SolidColorBrush Idle = Make(0x94, 0xA3, 0xB8);
    public static readonly SolidColorBrush Interrupted = Make(0xEF, 0x44, 0x44);
    public static readonly SolidColorBrush Disconnected = Make(0x78, 0x71, 0x6C);
    public static readonly SolidColorBrush Unknown = Make(0xA1, 0xA1, 0xAA);
    public static readonly SolidColorBrush Ok = Running;
    public static readonly SolidColorBrush Warn = Waiting;
    public static readonly SolidColorBrush Bad = Interrupted;
    public static readonly SolidColorBrush Neutral = Idle;
    public static readonly SolidColorBrush Accent = Make(0x3B, 0x82, 0xF6);

    public static SolidColorBrush For(SessionState s) => s switch
    {
        SessionState.Running => Running,
        SessionState.Waiting => Waiting,
        SessionState.Responded => Responded,
        SessionState.Completed => Completed,
        SessionState.Idle => Idle,
        SessionState.Interrupted => Interrupted,
        SessionState.Disconnected => Disconnected,
        SessionState.Ended => Disconnected,
        _ => Unknown,
    };

    public static SolidColorBrush For(ProviderStatus s) => s switch
    {
        ProviderStatus.Connected => Ok,
        ProviderStatus.Connecting => Accent,
        ProviderStatus.Stale => Warn,
        ProviderStatus.Error => Bad,
        _ => Neutral,
    };

    public static SolidColorBrush ForPercent(double pct) => pct >= 90 ? Interrupted : pct >= 75 ? Waiting : Accent;

    private static SolidColorBrush MakeA(byte a, byte r, byte g, byte b)
    {
        var br = new SolidColorBrush(Color.FromArgb(a, r, g, b));
        br.Freeze();
        return br;
    }

    private static SolidColorBrush Make(byte r, byte g, byte b)
    {
        var br = new SolidColorBrush(Color.FromRgb(r, g, b));
        br.Freeze();
        return br;
    }
}
