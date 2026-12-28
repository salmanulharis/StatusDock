using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using StatusDock.Core.Hrm;
using StatusDock.Core.Codex;
using StatusDock.Core.Settings;

namespace StatusDock.App.ViewModels;

/// <summary>One section of the taskbar strip. Properties only raise change notifications when values change.</summary>
public sealed partial class StripItemViewModel(string id, StripLook look) : ObservableObject
{
    public string Id { get; } = id;
    /// <summary>Shared sizes for every section (one instance per strip).</summary>
    public StripLook Look { get; } = look;
    /// <summary>Label above the value in the expanded layout ("Attendance", "Claude weekly"…).</summary>
    [ObservableProperty] private string _caption = "";
    /// <summary>What precedes the value: "dot", "warning", "claude", "codex", "play" (see Themes/Strip.xaml).</summary>
    [ObservableProperty] private string _icon = "";
    [ObservableProperty] private string _value = "—";
    [ObservableProperty] private Brush? _valueBrush;
    [ObservableProperty] private Brush _dotBrush = Palette.Neutral;
    [ObservableProperty] private Brush _glyphBrush = Palette.Neutral;
    [ObservableProperty] private double _opacity = 1;
    [ObservableProperty] private string _description = "";
    /// <summary>False when dropped to fit a narrow taskbar gap.</summary>
    [ObservableProperty] private bool _isShown = true;
    /// <summary>1 DIP divider before this section (every shown section except the first).</summary>
    [ObservableProperty] private bool _showSeparator;
    /// <summary>Space around the divider; reduced before any section is dropped.</summary>
    [ObservableProperty] private Thickness _separatorMargin = new(8, 0, 8, 0);
    /// <summary>Punched out: the attendance section is a warning and is the last thing dropped.</summary>
    [ObservableProperty] private bool _isAlert;
}

/// <summary>
/// Rendered sizes for the strip, shared by the taskbar window and the Settings preview (one measurement and
/// rendering implementation). Computed by <see cref="StripMetrics"/> from the user's appearance settings.
/// </summary>
public sealed partial class StripLook : ObservableObject
{
    [ObservableProperty] private double _textSize = 12;
    /// <summary>Whole, even line height for values: removes fractional line boxes, so the text lands on the same
    /// pixel row at every size.</summary>
    [ObservableProperty] private double _lineHeight = 16;
    [ObservableProperty] private double _warningLineHeight = 18;
    [ObservableProperty] private double _captionSize = 10.5;
    [ObservableProperty] private double _claudeSize = 18;
    [ObservableProperty] private double _codexSize = 18;
    [ObservableProperty] private double _dotSize = 7;
    [ObservableProperty] private double _playHeight = 11;
    [ObservableProperty] private double _warningSize = 13;
    [ObservableProperty] private double _separatorHeight = 16;
    /// <summary>Every compact section uses the same whole-DIP row (the usable taskbar height), so all leads, values and
    /// dividers centre on one line instead of on rows of slightly different fractional heights.</summary>
    [ObservableProperty] private double _rowHeight = 40;
    [ObservableProperty] private Thickness _iconMargin = new(0, 0, 5, 0);
    /// <summary>
    /// Upward shift (whole DIPs, render-only so the line box itself stays on whole pixels) that puts the digits'
    /// rendered ink on the row centre the icons use (see <see cref="ExactShift"/>); only the final pixel snap remains,
    /// ±0.5 px for glyphs an odd number of pixels tall. Segoe UI digits sit below the middle of their line box.
    /// </summary>
    [ObservableProperty] private double _textShift = -1;
    [ObservableProperty] private double _warningShift;
    public StripMetrics Metrics { get; private set; }
    private double _textExact, _warningExact;

    private static readonly Typeface ValueFace = new(new FontFamily("Segoe UI"), FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);
    private static readonly Typeface IconFace = new(new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"), FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);

    private const string Digits = "0123456789";
    private const string Warning = "\uE7BA";

    /// <summary>
    /// An even, whole line height near the font's natural one (so the box starts on a whole pixel), choosing between
    /// the two nearest candidates the one whose ink centre needs the least sub-pixel correction.
    /// </summary>
    private static double PickLineHeight(Typeface face, string sample, double fontSize, double rowHeight)
    {
        var natural = fontSize * 1.34;
        var low = Math.Max(2, Math.Floor(natural / 2) * 2);
        var max = rowHeight > 0 ? Math.Floor((rowHeight - 2) / 2) * 2 : double.MaxValue;
        double best = Math.Min(low, max), bestError = double.MaxValue;
        foreach (var lh in new[] { low, low + 2 })
        {
            if (lh > max) continue;
            var exact = ExactShift(face, sample, fontSize, lh);
            var error = Math.Abs(exact - Math.Round(exact, MidpointRounding.AwayFromZero)) + Math.Abs(lh - natural) * 0.01;
            if (error < bestError) { best = lh; bestError = error; }
        }
        return best;
    }

    /// <summary>
    /// Distance from the line box's centre to the centre of the glyphs' ink as WPF really rasterises them (the rows
    /// with clearly visible ink; bounds rather than a weighted centre, so a triangle like ⚠ centres like an icon). Outline geometry is not enough: at small sizes the rendered digits
    /// snap to different rows than their outlines suggest, which left values 1 px low at about 11 DIP. The strip
    /// window is transparent and uses Display text formatting, so it renders grayscale hinted text exactly like this
    /// bitmap (the Settings preview uses the same mode).
    /// </summary>
    private static double ExactShift(Typeface face, string sample, double fontSize, double lineHeight)
    {
        // The same few sizes are measured for every display (and twice per size): rasterise each only once.
        var key = (sample, fontSize, lineHeight);
        if (!Shifts.TryGetValue(key, out var shift)) Shifts[key] = shift = MeasureShift(face, sample, fontSize, lineHeight);
        return shift;
    }

    private static readonly Dictionary<(string, double, double), double> Shifts = []; // UI thread only

    private static double MeasureShift(Typeface face, string sample, double fontSize, double lineHeight)
    {
        try
        {
            var text = new FormattedText(sample, System.Globalization.CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
                face, fontSize, Brushes.White, null, TextFormattingMode.Display, 1.0) { LineHeight = lineHeight };
            const int pad = 4; // room for glyphs that overflow the line box
            var width = (int)Math.Ceiling(text.WidthIncludingTrailingWhitespace) + 4;
            var height = (int)Math.Ceiling(lineHeight) + 2 * pad;
            var visual = new DrawingVisual();
            using (var dc = visual.RenderOpen()) dc.DrawText(text, new Point(2, pad));
            var bitmap = new System.Windows.Media.Imaging.RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
            bitmap.Render(visual);
            var pixels = new byte[width * height * 4];
            bitmap.CopyPixels(pixels, width * 4, 0);
            int top = -1, bottom = -1;
            for (var y = 0; y < height; y++)
                for (var x = 0; x < width; x++)
                    if (pixels[(y * width + x) * 4 + 3] >= 64) // clearly visible ink, not the anti-aliased fringe
                    {
                        if (top < 0) top = y;
                        bottom = y;
                        break;
                    }
            return top < 0 ? 0 : lineHeight / 2 - ((top + bottom + 1) / 2.0 - pad);
        }
        catch { return 0; } // font missing or no rendering available: keep the plain line-box centring
    }

    /// <summary>Line heights and centring shifts, for the diagnostic log.</summary>
    public string Describe() => FormattableString.Invariant(
        $"text {TextSize} lh {LineHeight} shift {TextShift} ({_textExact:0.00}); warn {WarningSize} lh {WarningLineHeight} shift {WarningShift} ({_warningExact:0.00}); row {RowHeight}");

    /// <summary>Returns true when anything changed (the caller re-fits the strip).</summary>
    public bool Apply(StripMetrics m)
    {
        if (m == Metrics) return false;
        Metrics = m;
        TextSize = m.Text;
        LineHeight = PickLineHeight(ValueFace, Digits, m.Text, m.RowHeight);
        CaptionSize = Math.Max(8, Math.Round(m.Text * 0.875 * 2) / 2);
        ClaudeSize = m.Claude;
        CodexSize = m.Codex;
        DotSize = m.Dot;
        PlayHeight = m.Play;
        WarningSize = Math.Round(m.Text * 13 / 12 * 2) / 2;
        SeparatorHeight = m.SeparatorHeight;
        RowHeight = m.RowHeight > 0 ? Math.Floor(m.RowHeight) : double.NaN;
        IconMargin = new Thickness(0, 0, m.LeadGap, 0);
        WarningLineHeight = PickLineHeight(IconFace, Warning, WarningSize, m.RowHeight);
        _textExact = ExactShift(ValueFace, Digits, m.Text, LineHeight);
        _warningExact = ExactShift(IconFace, Warning, WarningSize, WarningLineHeight);
        TextShift = Math.Round(_textExact, MidpointRounding.AwayFromZero);
        WarningShift = Math.Round(_warningExact, MidpointRounding.AwayFromZero);
        return true;
    }
}

/// <summary>How much the strip had to shrink to fit the free taskbar gap.</summary>
public readonly record struct StripFit(bool Expanded, bool Tight, int Shown);

/// <summary>
/// The persistent taskbar status strip: <c>● 3:45 │ [Claude] 2% │ [Codex] 18% │ ▶ 3</c>. Built from the same view
/// models as the popup, so values are always consistent. Unavailable data is shown as "—", never estimated.
/// </summary>
public sealed partial class TaskbarStripViewModel : ObservableObject
{
    public ObservableCollection<StripItemViewModel> Items { get; } = [];
    public StripLook Look { get; } = new();
    /// <summary>Raised when the appearance changed, so the window re-measures at once.</summary>
    public event Action? LookChanged;
    /// <summary>Increments with every appearance change (part of the window's fit cache key).</summary>
    public int LookVersion { get; private set; }
    private StripAppearance _appearance = new();
    private double _maxHeight = 40;
    [ObservableProperty] private bool _isExpanded;
    [ObservableProperty] private Brush _textBrush = Brushes.White;
    [ObservableProperty] private Brush _hoverBrush = new SolidColorBrush(Color.FromArgb(0x1A, 0xFF, 0xFF, 0xFF));
    [ObservableProperty] private Brush _separatorBrush = new SolidColorBrush(Color.FromArgb(0x55, 0xFF, 0xFF, 0xFF));
    /// <summary>Approximates the taskbar behind the strip for the Settings preview.</summary>
    [ObservableProperty] private Brush _previewBackground = new SolidColorBrush(Color.FromRgb(0x20, 0x20, 0x20));
    /// <summary>Punch-out warning colour: the standard amber, darker on a light taskbar for contrast.</summary>
    [ObservableProperty] private Brush _warningBrush = Palette.Waiting;
    [ObservableProperty] private string _summary = "StatusDock";
    [ObservableProperty] private string _statusText = "";

    /// <summary>The layout the user chose; the strip window may shrink from it to fit (see <see cref="ApplyFit"/>).</summary>
    public bool PreferExpanded { get; private set; }
    public StripFit Fit { get; private set; } = new(false, false, int.MaxValue);

    public TaskbarStripViewModel() => Look.Apply(StripMetrics.Compute(_appearance, _maxHeight));

    /// <summary>
    /// Fit levels from roomiest to smallest: expanded (if chosen) → compact → compact with less spacing →
    /// fewer sections. The window measures each until one fits.
    /// </summary>
    public IEnumerable<StripFit> FitLevels()
    {
        var n = Items.Count;
        if (PreferExpanded) yield return new(true, false, n);
        yield return new(false, false, n);
        yield return new(false, true, n);
        for (var k = n - 1; k >= 1; k--) yield return new(false, true, k);
    }

    public void ApplyFit(StripFit f)
    {
        Fit = f;
        IsExpanded = f.Expanded;
        // When sections must be dropped: the punch-out warning is kept above all, unavailable ones ("—") go first,
        // then an idle running count (0), then from the end of the user's order.
        var keep = Items.Select((it, i) => (it, i))
            .OrderBy(x => x.it.IsAlert ? 0 : x.it.Value == "—" ? 3 : x.it.Id == "sessions" && x.it.Value == "0" ? 2 : 1)
            .ThenBy(x => x.i)
            .Take(Math.Max(1, f.Shown)).Select(x => x.it).ToHashSet();
        var space = f.Tight ? Look.Metrics.TightGap : Look.Metrics.Gap;
        var margin = new Thickness(space, 0, space, 0);
        var first = true;
        foreach (var it in Items)
        {
            it.IsShown = keep.Contains(it);
            it.ShowSeparator = it.IsShown && !first;
            if (it.SeparatorMargin != margin) it.SeparatorMargin = margin;
            if (it.IsShown) first = false;
        }
    }

    /// <summary>Applies appearance settings immediately (no-op when nothing changed).</summary>
    public void ApplyAppearance(StripAppearance appearance)
    {
        _appearance = appearance.Copy().Normalize();
        Recompute();
    }

    /// <summary>Usable content height in DIPs, from the taskbar's real height; larger sizes are clamped to it.</summary>
    public void SetMaxHeight(double dips)
    {
        if (dips <= 0 || Math.Abs(dips - _maxHeight) < 0.25) return;
        _maxHeight = dips;
        Recompute();
    }

    private void Recompute()
    {
        if (!Look.Apply(StripMetrics.Compute(_appearance, _maxHeight))) return;
        LookVersion++;
        ApplyFit(Fit); // new spacing; the window then re-measures (LookChanged)
        LookChanged?.Invoke();
    }

    private bool? _lightTaskbar;

    public void ApplyTaskbarTheme(bool lightTaskbar)
    {
        if (_lightTaskbar == lightTaskbar) return;
        _lightTaskbar = lightTaskbar;
        TextBrush = lightTaskbar ? new SolidColorBrush(Color.FromRgb(0x1A, 0x1A, 0x1A)) : Brushes.White;
        HoverBrush = new SolidColorBrush(lightTaskbar ? Color.FromArgb(0x14, 0, 0, 0) : Color.FromArgb(0x1A, 0xFF, 0xFF, 0xFF));
        SeparatorBrush = new SolidColorBrush(lightTaskbar ? Color.FromArgb(0x40, 0, 0, 0) : Color.FromArgb(0x55, 0xFF, 0xFF, 0xFF));
        PreviewBackground = new SolidColorBrush(lightTaskbar ? Color.FromRgb(0xEE, 0xEE, 0xEE) : Color.FromRgb(0x20, 0x20, 0x20));
        WarningBrush = lightTaskbar ? LightWarning : Palette.Waiting;
        foreach (var it in Items.Where(i => i.IsAlert)) it.ValueBrush = WarningBrush;
    }

    private static readonly SolidColorBrush LightWarning = Freeze(new SolidColorBrush(Color.FromRgb(0xB4, 0x53, 0x09)));
    private static SolidColorBrush Freeze(SolidColorBrush b) { b.Freeze(); return b; }

    public void Update(AppSettings s, HrmViewModel hrm, UsageViewModel usage, ProjectsViewModel projects, bool hrmConfigured,
        bool showCodex, CodexUsage? codexUsage, IReadOnlyList<CodexSession> codexSessions, DateTimeOffset now)
    {
        PreferExpanded = s.TaskbarStripMode == StripMode.Expanded;
        if (!s.TaskbarStripAppearance.SameAs(_appearance)) ApplyAppearance(s.TaskbarStripAppearance);

        // Hiding a section only affects the strip; the running count always includes both providers.
        var wanted = s.TaskbarStripItems
            .Where(i => i.Visible && (i.Id != "codex-week" || showCodex && s.CodexUsageEnabled))
            .Select(i => i.Id).ToList();
        if (!Items.Select(i => i.Id).SequenceEqual(wanted))
        {
            Items.Clear();
            foreach (var id in wanted) Items.Add(new StripItemViewModel(id, Look));
            ApplyFit(new StripFit(PreferExpanded, false, Items.Count)); // the window re-fits on its next tick
        }

        var parts = new List<string>();
        foreach (var it in Items)
        {
            switch (it.Id)
            {
                case "hrm": Hrm(it, hrm, hrmConfigured); break;
                case "claude-week": Usage(it, usage.Weekly); break;
                case "codex-week": CodexWeekly(it, codexUsage?.AccountWindow(10080), now); break;
                case "sessions": Running(it, projects, codexSessions); break;
            }
            parts.Add(it.Description);
        }
        Summary = parts.Count == 0 ? "StatusDock" : "StatusDock: " + string.Join("; ", parts);
    }

    private void Hrm(StripItemViewModel it, HrmViewModel h, bool configured)
    {
        it.Caption = "Attendance";
        it.IsAlert = false;
        it.ValueBrush = null;
        it.Icon = "dot";
        switch (configured ? h.StripState : AttendanceStripState.NotConnected)
        {
            case AttendanceStripState.NotConnected:
                it.Value = "—"; it.DotBrush = Palette.Neutral; it.Opacity = 0.75;
                it.Description = "HRM not connected";
                return;
            case AttendanceStripState.Unavailable:
                it.Value = "—"; it.DotBrush = Palette.Neutral; it.Opacity = 0.75;
                it.Description = "Attendance unavailable";
                return;
            case AttendanceStripState.NoPunchesToday:
                // Not a warning: a day off, or not in yet. Neutral, like missing data.
                it.Value = "—"; it.DotBrush = Palette.Neutral; it.Opacity = 0.75;
                it.Description = "No punches today";
                return;
            case AttendanceStripState.PunchedOut:
                // Replaces the section (no duration) with a steady amber warning: no background, no animation.
                it.IsAlert = true;
                it.Icon = "warning";
                it.Value = "OUT";
                it.ValueBrush = WarningBrush;
                it.Opacity = h.IsStale ? 0.6 : 1;
                it.Description = $"Punched out{(h.IsStale ? " (stale)" : "")}; {h.WorkedText} worked today";
                return;
            default:
                it.Value = h.WorkedClock;
                it.DotBrush = Palette.Running;
                it.Opacity = h.IsStale ? 0.6 : 1; // stale data is dimmed, never hidden or invented
                it.Description = $"On shift, {h.WorkedText} worked today{(h.IsStale ? " (stale)" : "")}";
                return;
        }
    }

    private static void Usage(StripItemViewModel it, UsageWindowViewModel w)
    {
        it.Caption = "Claude weekly";
        it.Icon = "claude";
        it.Value = w.HasValue ? w.PercentText : "—";
        it.ValueBrush = w.HasValue && w.Percent >= 75 ? Palette.ForPercent(w.Percent) : null;
        it.Opacity = !w.HasValue ? 0.75 : w.IsStale ? 0.6 : 1;
        it.Description = w.HasValue ? $"Claude weekly usage {w.PercentText}{(w.IsStale ? " (stale)" : "")}" : "Claude weekly usage unavailable";
    }

    private static void CodexWeekly(StripItemViewModel it, CodexQuota? quota, DateTimeOffset now)
    {
        it.Caption = "Codex weekly";
        it.Icon = "codex";
        it.Value = quota is null ? "—" : $"{quota.Used:0}%";
        it.Opacity = quota is null ? 0.75 : quota.IsStale(now) ? 0.6 : 1;
        it.ValueBrush = quota is { Used: >= 75 } ? Palette.ForPercent(quota.Used) : null;
        it.Description = quota is null ? "Codex weekly usage unavailable" :
            $"Codex weekly usage {it.Value}{(quota.IsStale(now) ? " (stale)" : "")}";
    }

    /// <summary>Claude and Codex sessions currently running (foreground turns only; waiting and idle are not counted).</summary>
    private static void Running(StripItemViewModel it, ProjectsViewModel p, IReadOnlyList<CodexSession> codexSessions)
    {
        var codex = codexSessions.Count(c => !c.IsSubagent && c.State == CodexActivity.Running);
        var total = p.Running + codex;
        it.Caption = "Running";
        it.Icon = "play";
        it.GlyphBrush = total > 0 ? Palette.Running : Palette.Neutral;
        it.Value = total.ToString();
        it.ValueBrush = null;
        it.Opacity = 1;
        it.Description = $"{total} session{(total == 1 ? "" : "s")} running ({p.Running} Claude, {codex} Codex)";
    }
}
