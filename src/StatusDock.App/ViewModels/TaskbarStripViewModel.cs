using System.Collections.ObjectModel;
using System.Windows.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using StatusDock.Core.Hrm;
using StatusDock.Core.Providers;
using StatusDock.Core.Settings;

namespace StatusDock.App.ViewModels;

/// <summary>One statistic in the taskbar strip. Properties only raise change notifications when values change.</summary>
public sealed partial class StripItemViewModel(string id) : ObservableObject
{
    public string Id { get; } = id;
    [ObservableProperty] private bool _isFirst;
    /// <summary>Label above the value in expanded mode ("Attendance", "Claude 5h"…).</summary>
    [ObservableProperty] private string _caption = "";
    /// <summary>Small dim prefix before the value in compact mode ("5h", "7d").</summary>
    [ObservableProperty] private string _prefix = "";
    [ObservableProperty] private string _value = "—";
    [ObservableProperty] private Brush? _valueBrush;
    [ObservableProperty] private bool _showDot;
    [ObservableProperty] private Brush _dotBrush = Palette.Neutral;
    /// <summary>Segoe Fluent Icons glyph shown before the value (empty = none).</summary>
    [ObservableProperty] private string _glyph = "";
    [ObservableProperty] private Brush _glyphBrush = Palette.Neutral;
    /// <summary>Secondary part, e.g. sessions waiting for you (amber).</summary>
    [ObservableProperty] private string _extraGlyph = "";
    [ObservableProperty] private string _extra = "";
    [ObservableProperty] private Brush _extraBrush = Palette.Waiting;
    [ObservableProperty] private double _opacity = 1;
    [ObservableProperty] private string _description = "";
    /// <summary>False when dropped to fit a narrow taskbar gap (lowest-priority items, i.e. last in the user's order, go first).</summary>
    [ObservableProperty] private bool _isShown = true;
    /// <summary>Separator before this item (not for the first shown item, and not in tight mode).</summary>
    [ObservableProperty] private bool _showSeparator;
    /// <summary>Dim prefix ("7d", "5h") identifying a usage value; shown in every layout.</summary>
    [ObservableProperty] private bool _showPrefix;
    /// <summary>Left spacing in tight mode, where there is no separator.</summary>
    [ObservableProperty] private double _tightSpacing;
    /// <summary>The item is a warning badge (punched out): amber background, kept visible before anything else.</summary>
    [ObservableProperty] private bool _isAlert;
    /// <summary>Narrow layout: the badge says "OUT" instead of "PUNCHED OUT".</summary>
    [ObservableProperty] private bool _alertShort;
    public string AlertText => AlertShort ? "OUT" : Value;
    partial void OnAlertShortChanged(bool value) => OnPropertyChanged(nameof(AlertText));
    partial void OnValueChanged(string value) => OnPropertyChanged(nameof(AlertText));
}

/// <summary>How much the strip had to shrink to fit the free taskbar gap.</summary>
public readonly record struct StripFit(bool Expanded, bool Tight, int Shown);

/// <summary>
/// The persistent taskbar status strip: a compact, glanceable summary built from the same view models as the popup,
/// so values are always consistent. Unavailable data is shown as "—", never estimated.
/// </summary>
public sealed partial class TaskbarStripViewModel : ObservableObject
{
    public ObservableCollection<StripItemViewModel> Items { get; } = [];
    [ObservableProperty] private bool _isExpanded;
    [ObservableProperty] private Brush _textBrush = Brushes.White;
    [ObservableProperty] private Brush _hoverBrush = new SolidColorBrush(Color.FromArgb(0x1A, 0xFF, 0xFF, 0xFF));
    [ObservableProperty] private Brush _separatorBrush = new SolidColorBrush(Color.FromArgb(0x55, 0xFF, 0xFF, 0xFF));
    [ObservableProperty] private string _summary = "StatusDock";
    [ObservableProperty] private string _statusText = "";

    /// <summary>The layout the user chose; the strip window may shrink from it to fit (see <see cref="ApplyFit"/>).</summary>
    public bool PreferExpanded { get; private set; }
    public StripFit Fit { get; private set; } = new(false, false, int.MaxValue);

    /// <summary>
    /// Fit levels from roomiest to smallest: expanded (if chosen) → compact → tight (no separators/prefixes) →
    /// tight with fewer items, dropping from the end of the user's order. The window measures each until one fits.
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
        // When items must be dropped: warnings are kept above all, unavailable ones ("—") go first, then the last in
        // the user's order.
        var keep = Items.Select((it, i) => (it, i))
            .OrderBy(x => x.it.IsAlert ? 0 : x.it.Value == "—" ? 2 : 1).ThenBy(x => x.i)
            .Take(Math.Max(1, f.Shown)).Select(x => x.it).ToHashSet();
        var first = true;
        foreach (var it in Items)
        {
            it.IsShown = keep.Contains(it);
            it.ShowSeparator = it.IsShown && !first && !f.Tight;
            it.ShowPrefix = false; // the strip shows the bare percentage; labels live in the popup and dashboard
            it.TightSpacing = it.IsShown && !first && f.Tight ? 9 : 0;
            it.AlertShort = f.Tight;
            if (it.IsShown) first = false;
        }
    }

    public void ApplyTaskbarTheme(bool lightTaskbar)
    {
        TextBrush = lightTaskbar ? new SolidColorBrush(Color.FromRgb(0x1A, 0x1A, 0x1A)) : Brushes.White;
        HoverBrush = new SolidColorBrush(lightTaskbar ? Color.FromArgb(0x14, 0, 0, 0) : Color.FromArgb(0x1A, 0xFF, 0xFF, 0xFF));
        SeparatorBrush = new SolidColorBrush(lightTaskbar ? Color.FromArgb(0x40, 0, 0, 0) : Color.FromArgb(0x55, 0xFF, 0xFF, 0xFF));
    }

    public void Update(AppSettings s, HrmViewModel hrm, UsageViewModel usage, ProjectsViewModel projects, bool hrmConfigured)
    {
        PreferExpanded = s.TaskbarStripMode == StripMode.Expanded;

        var wanted = s.TaskbarStripItems.Where(i => i.Visible).Select(i => i.Id).ToList();
        if (!Items.Select(i => i.Id).SequenceEqual(wanted))
        {
            Items.Clear();
            foreach (var id in wanted) Items.Add(new StripItemViewModel(id));
            ApplyFit(new StripFit(PreferExpanded, false, Items.Count)); // the window re-fits on its next tick
        }

        var parts = new List<string>();
        for (var i = 0; i < Items.Count; i++)
        {
            var it = Items[i];
            it.IsFirst = i == 0;
            switch (it.Id)
            {
                case "hrm": Hrm(it, hrm, hrmConfigured); break;
                case "claude-5h": Usage(it, usage.FiveHour, "5h", "5-hour"); break;
                case "claude-week": Usage(it, usage.Weekly, "7d", "Weekly"); break;
                case "sessions": Sessions(it, projects); break;
            }
            it.ShowPrefix = false;
            parts.Add(it.Description);
        }
        Summary = "StatusDock: " + string.Join("; ", parts);
    }

    private static void Hrm(StripItemViewModel it, HrmViewModel h, bool configured)
    {
        it.ShowDot = true;
        it.IsAlert = false;
        switch (configured ? h.StripState : AttendanceStripState.NotConnected)
        {
            case AttendanceStripState.NotConnected:
                it.Caption = "HRM"; it.Value = "—"; it.DotBrush = Palette.Neutral; it.Opacity = 0.75;
                it.Description = "HRM not connected";
                return;
            case AttendanceStripState.Unavailable:
                it.Caption = "HRM"; it.Value = "—"; it.DotBrush = Palette.Neutral; it.Opacity = 0.75;
                it.Description = "Attendance unavailable";
                return;
            case AttendanceStripState.NoPunchesToday:
                // Not a warning: a day off, or not in yet. Neutral, like missing data.
                it.Caption = "HRM"; it.Value = "—"; it.DotBrush = Palette.Neutral; it.Opacity = 0.75;
                it.Description = "No punches today";
                return;
            case AttendanceStripState.PunchedOut:
                // Replaces the whole section (no worked hours) with a steady amber badge — no flashing.
                it.IsAlert = true;
                it.ShowDot = false;
                it.Caption = "HRM";
                it.Value = "PUNCHED OUT";
                it.Opacity = h.IsStale ? 0.6 : 1;
                it.Description = $"Punched out{(h.IsStale ? " (stale)" : "")}; {h.WorkedText} worked today";
                return;
            default:
                it.Caption = "On shift";
                it.Value = Compact(h.WorkedText);
                it.DotBrush = Palette.Running;
                it.Opacity = h.IsStale ? 0.6 : 1;                // stale data is dimmed, never hidden or invented
                it.Description = $"On shift, {h.WorkedText} worked today{(h.IsStale ? " (stale)" : "")}";
                return;
        }
    }

    private static void Usage(StripItemViewModel it, UsageWindowViewModel w, string prefix, string caption)
    {
        it.Prefix = prefix;
        it.Caption = caption;
        it.Value = w.HasValue ? w.PercentText : "—";
        it.ValueBrush = w.HasValue && w.Percent >= 75 ? Palette.ForPercent(w.Percent) : null;
        it.Opacity = !w.HasValue ? 0.75 : w.IsStale ? 0.6 : 1;
        it.Description = w.HasValue ? $"{caption} usage {w.PercentText}{(w.IsStale ? " (stale)" : "")}" : $"{caption} usage unavailable";
    }

    private static void Sessions(StripItemViewModel it, ProjectsViewModel p)
    {
        it.Caption = "Claude";
        it.Glyph = ""; // Play
        it.GlyphBrush = p.Running > 0 ? Palette.Running : Palette.Neutral;
        it.Value = p.Running.ToString();
        it.ExtraGlyph = p.Waiting > 0 ? "" : ""; // Pause = waiting for you
        it.Extra = p.Waiting > 0 ? p.Waiting.ToString() : "";
        it.ExtraBrush = Palette.Waiting;
        it.Opacity = 1;
        it.Description = $"{p.Running} Claude session{(p.Running == 1 ? "" : "s")} {p.RunningLabel}" +
                         (p.Waiting > 0 ? $", {p.Waiting} waiting for you" : "");
    }

    /// <summary>"4h 12m" → "4h12m" keeps the strip narrow; minutes-only stays as is.</summary>
    private static string Compact(string worked) => worked.Replace(" ", "");
}
