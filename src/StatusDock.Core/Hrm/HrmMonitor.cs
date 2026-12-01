using System.Text.Json;
using StatusDock.Core.Common;

namespace StatusDock.Core.Hrm;

public enum HrmEventKind { ShiftStarted, ShiftEnded, TargetReached, ApproachingTarget, AuthExpired, SyncFailing, SyncRecovered }

public sealed record HrmEvent(HrmEventKind Kind, string Text, string DedupeKey);

/// <summary>
/// HRM attendance state: last good data, sync health, stale detection and attendance notifications.
/// Scheduling is done by the caller (see <see cref="NextDelay"/>); this class never loops or retries on its own.
/// </summary>
public sealed class HrmMonitor
{
    private readonly Func<HrmClient?> _client;
    private readonly IClock _clock;
    private readonly Backoff _backoff = new(TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(30));
    private readonly HashSet<string> _firedToday = [];
    private readonly SemaphoreSlim _refreshLock = new(1, 1);
    private bool _authExpiredNotified;
    private bool _syncFailNotified;

    public HrmMonitor(Func<HrmClient?> client, IClock? clock = null)
    {
        _client = client;
        _clock = clock ?? SystemClock.Instance;
    }

    public event Action? Changed;
    public event Action<HrmEvent>? Notify;

    public TimeSpan Interval { get; set; } = TimeSpan.FromMinutes(5);
    public int TargetMinutes { get; set; } = 8 * 60;
    public int ApproachMinutes { get; set; } = 30;
    public TimeSpan StaleAfter => Interval * 3;

    public HrmPunchStatus? Status { get; private set; }
    public HrmAttendanceDay? Today { get; private set; }
    public IReadOnlyList<HrmAttendanceDay> History { get; private set; } = [];
    public IReadOnlyList<HrmPunch>? TodaysPunches { get; private set; }
    /// <summary>null = not yet known; false = key lacks attendance.punches.read.</summary>
    public bool? PunchesAvailable { get; private set; }
    public DateTimeOffset? LastSuccessAt { get; private set; }
    public DateTimeOffset? LastAttemptAt { get; private set; }
    public HrmErrorKind LastErrorKind { get; private set; } = HrmErrorKind.None;
    public string? LastError { get; private set; }
    public TimeSpan? CompanyOffset { get; private set; }

    public bool HasData => LastSuccessAt is not null;
    public bool IsStale => LastSuccessAt is null || _clock.Now - LastSuccessAt > StaleAfter;
    public TimeSpan NextDelay { get; private set; } = TimeSpan.Zero;

    /// <summary>Full 14-day history is re-fetched at most this often; each normal refresh asks for today only.</summary>
    public TimeSpan HistoryInterval { get; set; } = TimeSpan.FromMinutes(30);
    /// <summary>When the key lacked attendance.punches.read, ask again after this long (the user may add the scope).</summary>
    public TimeSpan PunchesRetryAfter { get; set; } = TimeSpan.FromHours(6);
    private DateTimeOffset? _historyFetchedAt;
    private DateOnly _historyFetchedFor;
    private DateTimeOffset? _punchesDeniedAt;

    public AttendanceView View()
    {
        // Cached data from a previous day must never be presented as today's attendance — except an overnight shift
        // that is still open (punched in yesterday, not yet out), which HRM keeps on yesterday's record.
        var today = AttendanceCalculator.CompanyToday(_clock.Now, CompanyOffset);
        if (Today is not null && Today.LocalDate != today && !IsOpenOvernightShift(Today, today))
            return AttendanceCalculator.Compute(null, null, null, TargetMinutes, _clock.Now);
        return AttendanceCalculator.Compute(Today, Status, TodaysPunches, TargetMinutes, _clock.Now);
    }

    private static bool IsOpenOvernightShift(HrmAttendanceDay d, DateOnly today) =>
        d.IsOnShift && d.ActiveInAt is not null && d.LocalDate == today.AddDays(-1);

    /// <summary>Forget everything learned from the previous key (called when a key is connected or removed).</summary>
    public void ResetForNewKey(bool clearData)
    {
        PunchesAvailable = null;
        _punchesDeniedAt = null;
        _authExpiredNotified = _syncFailNotified = false;
        _backoff.Reset();
        _historyFetchedAt = null;
        if (clearData)
        {
            Status = null; Today = null; History = []; TodaysPunches = null;
            LastSuccessAt = null; LastErrorKind = HrmErrorKind.None; LastError = null;
            _firedToday.Clear();
        }
        Changed?.Invoke();
    }

    /// <summary>Network came back: retry promptly instead of waiting out the backoff.</summary>
    public bool OnNetworkRestored()
    {
        if (LastErrorKind is not (HrmErrorKind.Network or HrmErrorKind.Server)) return false;
        _backoff.Reset();
        NextDelay = TimeSpan.Zero;
        return true;
    }

    public async Task RefreshAsync(CancellationToken ct)
    {
        if (!await _refreshLock.WaitAsync(0, ct)) return; // a refresh is already in flight
        try
        {
            await RefreshCoreAsync(ct);
        }
        finally
        {
            _refreshLock.Release();
            Changed?.Invoke();
        }
    }

    private async Task RefreshCoreAsync(CancellationToken ct)
    {
        var client = _client();
        LastAttemptAt = _clock.Now;
        if (client is null)
        {
            LastErrorKind = HrmErrorKind.NotConfigured;
            LastError = "Not connected. Add a personal HRM API key in Connections.";
            NextDelay = Interval;
            return;
        }

        var wasOnShift = HasData ? (bool?)(Today?.IsOnShift ?? Status?.IsIn) : null;
        try
        {
            var status = await client.GetStatusAsync(ct);
            CompanyOffset = status.LastPunchTime?.Offset ?? CompanyOffset;
            var today = AttendanceCalculator.CompanyToday(_clock.Now, CompanyOffset);

            // Full history only every HistoryInterval (or on a new day); otherwise just yesterday+today, which is
            // enough for live values and for an overnight shift that started yesterday.
            var needHistory = _historyFetchedAt is null || _clock.Now - _historyFetchedAt >= HistoryInterval || _historyFetchedFor != today;
            var days = await client.GetAttendanceAsync(needHistory ? today.AddDays(-13) : today.AddDays(-1), today, ct);
            CompanyOffset ??= days.Select(d => d.FirstInAt?.Offset).FirstOrDefault(o => o is not null);
            today = AttendanceCalculator.CompanyToday(_clock.Now, CompanyOffset);
            if (needHistory) { _historyFetchedAt = _clock.Now; _historyFetchedFor = today; }

            IReadOnlyList<HrmPunch>? punches = null;
            if (PunchesAvailable == false && _punchesDeniedAt is { } denied && _clock.Now - denied >= PunchesRetryAfter)
                PunchesAvailable = null; // the scope may have been added to the key since
            if (PunchesAvailable != false)
            {
                try
                {
                    punches = await client.GetPunchesAsync(today.AddDays(-1), today, ct);
                    PunchesAvailable = true;
                    _punchesDeniedAt = null;
                }
                catch (HrmException ex) when (ex.Kind == HrmErrorKind.Forbidden)
                {
                    PunchesAvailable = false; // optional scope not granted — stop asking for a while
                    _punchesDeniedAt = _clock.Now;
                }
            }

            Status = status;
            var current = days.LastOrDefault(d => d.LocalDate == today);
            // Overnight shift: still punched in on yesterday's record and nothing recorded for today yet.
            if (current is null && days.LastOrDefault(d => d.LocalDate == today.AddDays(-1)) is { } y && IsOpenOvernightShift(y, today))
                current = y;
            Today = current;
            History = needHistory
                ? days
                : History.Where(d => days.All(n => n.LocalDate != d.LocalDate)).Concat(days).OrderBy(d => d.LocalDate).ToList();
            TodaysPunches = punches?.Where(p => p.LocalDate == (current?.LocalDate ?? today) || p.LocalDate == default).ToList();
            LastSuccessAt = _clock.Now;
            LastErrorKind = HrmErrorKind.None;
            LastError = null;
            _backoff.Reset();
            NextDelay = Interval;

            if (_syncFailNotified) Raise(HrmEventKind.SyncRecovered, "HRM sync recovered.", "sync-ok-" + _clock.Now.Ticks);
            _authExpiredNotified = _syncFailNotified = false;

            var onShift = Today?.IsOnShift ?? Status.IsIn;
            if (wasOnShift is not null && wasOnShift != onShift)
                Raise(onShift ? HrmEventKind.ShiftStarted : HrmEventKind.ShiftEnded,
                    onShift ? "Shift started — you're punched in." : "Shift ended — you're punched out.",
                    $"shift-{onShift}-{status.LastPunchTime?.ToUnixTimeSeconds()}");
            Tick();
        }
        catch (HrmException ex)
        {
            LastErrorKind = ex.Kind;
            LastError = ex.Message;
            if (ex.Kind is HrmErrorKind.Unauthorized or HrmErrorKind.Forbidden)
            {
                // Retrying can't fix a revoked key or a missing scope: check rarely and tell the user once.
                NextDelay = TimeSpan.FromMinutes(30);
                if (!_authExpiredNotified)
                {
                    _authExpiredNotified = true;
                    Raise(HrmEventKind.AuthExpired, ex.Kind == HrmErrorKind.Unauthorized
                        ? "HRM rejected the API key (expired, revoked or invalid). Reconnect in StatusDock › Connections."
                        : "The HRM API key is missing the attendance.read permission. Create a key with attendance.read and reconnect.",
                        "auth");
                }
            }
            else
            {
                NextDelay = _backoff.NextDelay();
                if (_backoff.Failures >= 3 && !_syncFailNotified)
                {
                    _syncFailNotified = true;
                    Raise(HrmEventKind.SyncFailing, "HRM sync is failing: " + ex.Message, "syncfail");
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            LastErrorKind = HrmErrorKind.BadResponse;
            LastError = "Unexpected HRM response: " + ex.Message;
            NextDelay = _backoff.NextDelay();
        }
    }

    /// <summary>Evaluate time-based attendance notifications (call about once a minute).</summary>
    public void Tick()
    {
        if (!HasData) return;
        var v = View();
        var dateKey = AttendanceCalculator.CompanyToday(_clock.Now, CompanyOffset).ToString("yyyy-MM-dd");
        if (v.TargetReached)
            RaiseOnce($"target-{dateKey}", HrmEventKind.TargetReached,
                $"Daily target reached: {TimeFormat.Minutes(v.WorkedMinutes)} worked.");
        else if (v.IsOnShift && ApproachMinutes > 0 && v.RemainingMinutes <= ApproachMinutes)
            RaiseOnce($"approach-{dateKey}", HrmEventKind.ApproachingTarget,
                $"{v.RemainingMinutes} min left to reach today's target.");
    }

    private void RaiseOnce(string key, HrmEventKind kind, string text)
    {
        if (_firedToday.Add(key)) Raise(kind, text, key);
    }

    private void Raise(HrmEventKind kind, string text, string key) => Notify?.Invoke(new HrmEvent(kind, text, key));

    // ---------------------------------------------------------------- cache (shown as stale after restart)

    public string Serialize() => JsonSerializer.Serialize(
        new Cache(Status, Today, History, TodaysPunches, PunchesAvailable, LastSuccessAt, CompanyOffset?.TotalMinutes, [.. _firedToday]),
        JsonDefaults.Options);

    public void Restore(string json)
    {
        var c = JsonSerializer.Deserialize<Cache>(json, JsonDefaults.Options);
        if (c is null) return;
        Status = c.Status; Today = c.Today; History = c.History ?? []; TodaysPunches = c.Punches;
        PunchesAvailable = c.PunchesAvailable; LastSuccessAt = c.LastSuccessAt;
        CompanyOffset = c.OffsetMinutes is { } m ? TimeSpan.FromMinutes(m) : null;
        foreach (var k in c.Fired ?? []) _firedToday.Add(k);
        Changed?.Invoke();
    }

    private sealed record Cache(HrmPunchStatus? Status, HrmAttendanceDay? Today, IReadOnlyList<HrmAttendanceDay>? History,
        IReadOnlyList<HrmPunch>? Punches, bool? PunchesAvailable, DateTimeOffset? LastSuccessAt, double? OffsetMinutes, List<string>? Fired);
}
