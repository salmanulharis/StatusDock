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

        var valid = todaysPunches?.Where(p => !p.Voided).ToList();
        var lastIn = today?.ActiveInAt
                     ?? valid?.LastOrDefault(p => p.Type.Equals("IN", StringComparison.OrdinalIgnoreCase))?.PunchedAt
                     ?? (status?.IsIn == true ? status.LastPunchTime : null);
        var lastOut = today?.LastOutAt
                      ?? valid?.LastOrDefault(p => p.Type.Equals("OUT", StringComparison.OrdinalIgnoreCase))?.PunchedAt;

        return new AttendanceView(true, onShift, worked, targetMinutes, remaining,
            targetMinutes <= 0 ? 0 : Math.Clamp(worked / (double)targetMinutes, 0, 1),
            reached, eta, today?.FirstInAt, lastIn, lastOut, valid?.Count, today?.Status);
    }

    /// <summary>The company-local calendar date, using the offset HRM reports in its timestamps.</summary>
    public static DateOnly CompanyToday(DateTimeOffset now, TimeSpan? companyOffset) =>
        DateOnly.FromDateTime(companyOffset is { } off ? now.ToOffset(off).DateTime : now.DateTime);
}
