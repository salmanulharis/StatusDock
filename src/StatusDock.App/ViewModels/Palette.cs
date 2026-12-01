using System.Windows.Media;
using StatusDock.Core.Providers;
using StatusDock.Core.Sessions;

namespace StatusDock.App.ViewModels;

/// <summary>Status colours chosen to read on both light and dark surfaces (used for dots, bars and chips).</summary>
public static class Palette
{
    public static readonly SolidColorBrush Running = Make(0x22, 0xA3, 0x5A);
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

    private static SolidColorBrush Make(byte r, byte g, byte b)
    {
        var br = new SolidColorBrush(Color.FromRgb(r, g, b));
        br.Freeze();
        return br;
    }
}
