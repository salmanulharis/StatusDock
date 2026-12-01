namespace StatusDock.Core.Hrm;

public sealed record AttendanceView(
    bool HasData,
    bool IsOnShift,
    int WorkedMinutes,
    int TargetMinutes,
    int RemainingMinutes,
    double Progress,
    bool TargetReached,
    DateTimeOffset? ExpectedCompletion,
    DateTimeOffset? FirstIn,
    DateTimeOffset? LastIn,
    DateTimeOffset? LastOut,
    int? PunchCount,
    string? Status);

/// <summary>What the taskbar strip's attendance section should show.</summary>
public enum AttendanceStripState
{
    /// <summary>HRM not connected.</summary>
    NotConnected,
    /// <summary>Connected but no data (first sync pending, errors) — neutral, never a warning.</summary>
    Unavailable,
    /// <summary>No punch recorded today (day off, or not in yet) — neutral, never a warning.</summary>
    NoPunchesToday,
    OnShift,
    /// <summary>HRM says OUT and there was a punch today: show the amber warning.</summary>
    PunchedOut,
}

/// <summary>
/// Mirrors HRM's own live calculation: settled <c>workedMinutes</c> (completed IN→OUT pairs, so breaks and
/// multiple punches are already accounted for by HRM) plus time elapsed since the currently open IN punch.
/// Never assumes the whole period since the first punch was working time.
/// </summary>
public static class AttendanceCalculator
{
    public static AttendanceView Compute(HrmAttendanceDay? today, HrmPunchStatus? status,
        IReadOnlyList<HrmPunch>? todaysPunches, int targetMinutes, DateTimeOffset now)
    {
        if (today is null && status is null)
            return new AttendanceView(false, false, 0, targetMinutes, targetMinutes, 0, false, null, null, null, null, null, null);

        var onShift = today?.IsOnShift ?? status?.IsIn ?? false;
        var worked = today?.WorkedMinutes ?? 0;
        // Off shift, the settled workedMinutes is authoritative. On shift, add the open IN period.
        if (onShift && today?.ActiveInAt is { } activeIn && now > activeIn)
            worked += (int)Math.Floor((now - activeIn).TotalMinutes);

        var remaining = Math.Max(0, targetMinutes - worked);
        var reached = targetMinutes > 0 && worked >= targetMinutes;
        DateTimeOffset? eta = onShift && !reached ? now.AddMinutes(remaining) : null;

        // Latest IN / OUT: actual punch rows when permitted (most precise, voided punches ignored), then the
        // attendance record (open IN, last OUT), then /me/status, whose lastPunchTime is the latest punch of the
        // current state (an IN when punched in, an OUT when punched out).
        var valid = todaysPunches?.Where(p => !p.Voided).ToList();
        var lastIn = valid?.LastOrDefault(p => p.Type.Equals("IN", StringComparison.OrdinalIgnoreCase))?.PunchedAt
                     ?? today?.ActiveInAt
                     ?? (status?.IsIn == true ? status.LastPunchTime : null);
        var lastOut = valid?.LastOrDefault(p => p.Type.Equals("OUT", StringComparison.OrdinalIgnoreCase))?.PunchedAt
                      ?? Latest(today?.LastOutAt, status is { IsIn: false, LastPunchTime: { } lp } && SameLocalDay(lp, now) ? lp : null);
        if (lastOut is { } lo && today?.FirstInAt is { } fi && lo < fi) lastOut = null; // yesterday's punch-out is not today's

        return new AttendanceView(true, onShift, worked, targetMinutes, remaining,
            targetMinutes <= 0 ? 0 : Math.Clamp(worked / (double)targetMinutes, 0, 1),
            reached, eta, today?.FirstInAt, lastIn, lastOut, valid?.Count, today?.Status);
    }

    /// <summary>
    /// Punched out only on real evidence: HRM's punch state is OUT (from <c>/me/status</c>, or the attendance record when
    /// the status is unavailable) <b>and</b> there was a punch today. Missing data or a day without punches is not
    /// "punched out".
    /// </summary>
    public static AttendanceStripState StripState(bool configured, bool hasData, AttendanceView v, HrmPunchStatus? status, DateTimeOffset now)
    {
        if (!configured) return AttendanceStripState.NotConnected;
        if (!hasData || !v.HasData) return AttendanceStripState.Unavailable;
        if (v.IsOnShift) return AttendanceStripState.OnShift;
        var statusSaysOut = status is null || !status.IsIn;
        var punchedToday = v.FirstIn is not null || v.LastOut is not null
                           || (status?.LastPunchTime is { } lp && SameLocalDay(lp, now));
        return statusSaysOut && punchedToday ? AttendanceStripState.PunchedOut : AttendanceStripState.NoPunchesToday;
    }

    private static bool SameLocalDay(DateTimeOffset t, DateTimeOffset now) =>
        DateOnly.FromDateTime(t.DateTime) == DateOnly.FromDateTime(now.ToOffset(t.Offset).DateTime);

    private static DateTimeOffset? Latest(DateTimeOffset? a, DateTimeOffset? b) =>
        a is null ? b : b is null ? a : a > b ? a : b;

    /// <summary>The company-local calendar date, using the offset HRM reports in its timestamps.</summary>
    public static DateOnly CompanyToday(DateTimeOffset now, TimeSpan? companyOffset) =>
        DateOnly.FromDateTime(companyOffset is { } off ? now.ToOffset(off).DateTime : now.DateTime);
}
