using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.Win32;
using static StatusDock.App.Interop.NativeMethods;

namespace StatusDock.App.Interop;

public sealed record TrayIconState(double? Progress, bool OnShift, Color? Badge, bool Problem);

/// <summary>
/// Renders the dynamic tray icon: an attendance progress ring plus a small status badge
/// (amber = a session needs you, green = running, red = integration problem). This is the
/// closest supported equivalent to always-visible taskbar text on Windows 11.
/// </summary>
public sealed class TrayIconRenderer : IDisposable
{
    private nint _current;
    private TrayIconState? _lastState;
    private int _lastSize;
    private bool _lastLight;

    public nint Render(TrayIconState state)
    {
        var dpi = GetDpiForWindow(GetForegroundWindow());
        if (dpi == 0) dpi = 96;
        var size = Math.Max(16, GetSystemMetricsForDpi(SM_CXSMICON, dpi));
        var light = TaskbarIsLight();
        if (_current != 0 && state == _lastState && size == _lastSize && light == _lastLight) return _current;

        var dv = new DrawingVisual();
        using (var dc = dv.RenderOpen()) Draw(dc, state, size, light);
        var bmp = new RenderTargetBitmap(size, size, 96, 96, PixelFormats.Pbgra32);
        bmp.Render(dv);

        var icon = ToHIcon(bmp, size);
        if (_current != 0) DestroyIcon(_current);
        _current = icon;
        _lastState = state;
        _lastSize = size;
        _lastLight = light;
        return icon;
    }

    private static void Draw(DrawingContext dc, TrayIconState s, double size, bool light)
    {
        var c = size / 2;
        var fg = light ? Color.FromRgb(0x1F, 0x29, 0x37) : Color.FromRgb(0xF3, 0xF4, 0xF6);
        var track = Color.FromArgb(light ? (byte)55 : (byte)80, fg.R, fg.G, fg.B);
        var accent = s.OnShift ? Color.FromRgb(0x22, 0xC5, 0x5E) : Color.FromRgb(0x60, 0xA5, 0xFA);
        var ringWidth = Math.Max(2, size * 0.13);
        var r = c - ringWidth / 2 - size * 0.02;

        // Track ring.
        dc.DrawEllipse(null, new Pen(new SolidColorBrush(track), ringWidth), new Point(c, c), r, r);

        // Progress arc (attendance), or full accent ring when no HRM data.
        var progress = s.Progress ?? 0;
        if (s.Progress is null)
        {
            dc.DrawEllipse(null, new Pen(new SolidColorBrush(Color.FromArgb(160, accent.R, accent.G, accent.B)), ringWidth), new Point(c, c), r, r);
        }
        else if (progress > 0.001)
        {
            var pen = new Pen(new SolidColorBrush(accent), ringWidth) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round };
            if (progress >= 0.999) dc.DrawEllipse(null, pen, new Point(c, c), r, r);
            else dc.DrawGeometry(null, pen, Arc(c, r, progress));
        }

        // Centre glyph: three small bars (StatusDock mark).
        var bar = new SolidColorBrush(fg);
        var bw = size * 0.11;
        var baseY = c + size * 0.17;
        double[] heights = [0.22, 0.32, 0.18];
        for (var i = 0; i < 3; i++)
        {
            var h = size * heights[i];
            var x = c + (i - 1) * bw * 1.6 - bw / 2;
            dc.DrawRoundedRectangle(bar, null, new Rect(x, baseY - h, bw, h), bw / 2, bw / 2);
        }

        // Badge.
        Color? badge = s.Problem ? Color.FromRgb(0xEF, 0x44, 0x44) : s.Badge;
        if (badge is { } b)
        {
            var br = size * 0.2;
            var center = new Point(size - br - 0.5, br + 0.5);
            dc.DrawEllipse(new SolidColorBrush(b), new Pen(new SolidColorBrush(light ? Colors.White : Color.FromRgb(0x20, 0x20, 0x20)), Math.Max(1, size * 0.05)), center, br, br);
        }
    }

    private static Geometry Arc(double c, double r, double progress)
    {
        var angle = progress * 360;
        var start = new Point(c, c - r);
        var rad = (angle - 90) * Math.PI / 180;
        var end = new Point(c + r * Math.Cos(rad), c + r * Math.Sin(rad));
        var fig = new PathFigure { StartPoint = start, IsClosed = false };
        fig.Segments.Add(new ArcSegment(end, new Size(r, r), 0, angle > 180, SweepDirection.Clockwise, true));
        var g = new PathGeometry([fig]);
        g.Freeze();
        return g;
    }

    private static nint ToHIcon(BitmapSource bmp, int size)
    {
        var stride = size * 4;
        var pixels = new byte[stride * size];
        bmp.CopyPixels(pixels, stride, 0);
        // Pbgra32 is premultiplied; icons expect straight alpha.
        for (var i = 0; i < pixels.Length; i += 4)
        {
            var a = pixels[i + 3];
            if (a is 0 or 255) continue;
            pixels[i] = (byte)Math.Min(255, pixels[i] * 255 / a);
            pixels[i + 1] = (byte)Math.Min(255, pixels[i + 1] * 255 / a);
            pixels[i + 2] = (byte)Math.Min(255, pixels[i + 2] * 255 / a);
        }

        var bi = new BITMAPINFOHEADER
        {
            biSize = (uint)Marshal.SizeOf<BITMAPINFOHEADER>(),
            biWidth = size,
            biHeight = -size, // top-down
            biPlanes = 1,
            biBitCount = 32,
        };
        var color = CreateDIBSection(0, ref bi, 0, out var bits, 0, 0);
        Marshal.Copy(pixels, 0, bits, pixels.Length);
        var mask = CreateBitmap(size, size, 1, 1, 0);
        var info = new ICONINFO { fIcon = true, hbmColor = color, hbmMask = mask };
        var icon = CreateIconIndirect(ref info);
        DeleteObject(color);
        DeleteObject(mask);
        return icon;
    }

    public static bool TaskbarIsLight()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            return key?.GetValue("SystemUsesLightTheme") is int v && v == 1;
        }
        catch { return false; }
    }

    public void Dispose()
    {
        if (_current != 0) DestroyIcon(_current);
        _current = 0;
    }
}
