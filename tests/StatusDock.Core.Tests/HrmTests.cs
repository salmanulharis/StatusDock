using System.Net;
using System.Text.Json.Nodes;
using StatusDock.Core.Hrm;

namespace StatusDock.Core.Tests;

public class HrmTests
{
    private static readonly TimeSpan Ist = TimeSpan.FromHours(5.5);
    private static readonly DateTimeOffset Now = new(2026, 12, 1, 15, 0, 0, Ist);

    private static HrmAttendanceDay Day(int worked, bool onShift, DateTimeOffset? activeIn, DateTimeOffset? firstIn = null, DateTimeOffset? lastOut = null) =>
        new(DateOnly.FromDateTime(Now.DateTime), "PRESENT", worked, null, 0, 0, firstIn, lastOut, activeIn, onShift);

    [Fact]
    public void On_shift_adds_only_the_open_in_period_to_settled_minutes()
    {
        // 09:00–13:00 worked (240), break, back in at 14:00. At 15:00 → 240 + 60.
        var v = AttendanceCalculator.Compute(Day(240, true, Now.AddHours(-1), Now.AddHours(-6), Now.AddHours(-2)), null, null, 480, Now);
        Assert.Equal(300, v.WorkedMinutes);
        Assert.Equal(180, v.RemainingMinutes);
        Assert.Equal(Now.AddMinutes(180), v.ExpectedCompletion);
        Assert.True(v.IsOnShift);
        Assert.Equal(Now.AddHours(-6), v.FirstIn); // first punch is NOT used to compute worked time
    }

    [Fact]
    public void Off_shift_uses_settled_value_and_has_no_eta()
    {
        var v = AttendanceCalculator.Compute(Day(270, false, null), null, null, 480, Now);
        Assert.Equal(270, v.WorkedMinutes);
        Assert.Null(v.ExpectedCompletion);
        Assert.False(v.TargetReached);
    }

    [Fact]
    public void Target_reached_and_progress_clamped()
    {
        var v = AttendanceCalculator.Compute(Day(500, false, null), null, null, 480, Now);
        Assert.True(v.TargetReached);
        Assert.Equal(0, v.RemainingMinutes);
        Assert.Equal(1.0, v.Progress);
    }

    [Fact]
    public void Punch_list_gives_count_and_ignores_voided()
    {
        var d = DateOnly.FromDateTime(Now.DateTime);
        var punches = new List<HrmPunch>
        {
            new(d, "IN", Now.AddHours(-6), "BIOMETRIC", false),
            new(d, "OUT", Now.AddHours(-2), "BIOMETRIC", false),
            new(d, "IN", Now.AddHours(-1), "BIOMETRIC", false),
            new(d, "OUT", Now.AddMinutes(-30), "WEB", true),
        };
        var v = AttendanceCalculator.Compute(Day(240, true, Now.AddHours(-1)), null, punches, 480, Now);
        Assert.Equal(3, v.PunchCount);
        Assert.Equal(Now.AddHours(-2), v.LastOut);
    }

    [Fact]
    public void No_data_view()
    {
        var v = AttendanceCalculator.Compute(null, null, null, 480, Now);
        Assert.False(v.HasData);
    }

    [Fact]
    public void Parses_documented_attendance_shape_in_array_or_wrapped_forms()
    {
        const string day = """
          {"localDate":"2026-05-01","status":"PRESENT","workedMinutes":480,"liveWorkedMinutes":480,"lateMinutes":0,
           "earlyOutMinutes":0,"firstInAt":"2026-05-01T09:00:00.000+05:30","lastOutAt":"2026-05-01T18:00:00.000+05:30",
           "activeInAt":null,"isOnShift":false}
          """;
        foreach (var json in new[] { $"[{day}]", $"{{\"data\":[{day}]}}", $"{{\"items\":[{day}]}}", day })
        {
            var list = HrmAttendanceDay.ParseList(JsonNode.Parse(json));
            var d = Assert.Single(list);
            Assert.Equal(480, d.WorkedMinutes);
            Assert.Equal(TimeSpan.FromHours(5.5), d.FirstInAt!.Value.Offset);
        }
    }

    [Fact]
    public void Parses_status_and_punches()
    {
        var s = HrmPunchStatus.Parse(JsonNode.Parse("""{"status":"IN","lastPunchTime":"2026-07-14T09:30:00.000+05:30","coveredForWfh":false}"""));
        Assert.True(s.IsIn);
        var p = HrmPunch.ParseList(JsonNode.Parse("""[{"punchId":"x","localDate":"2026-07-14","type":"IN","punchedAt":"2026-07-14T09:30:00.000+05:30","source":"BIOMETRIC","note":null,"voided":false}]"""));
        Assert.Equal("IN", Assert.Single(p).Type);
    }

    private static HttpResponseMessage Json(string body, HttpStatusCode code = HttpStatusCode.OK) =>
        new(code) { Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json") };

    [Fact]
    public async Task Client_sends_bearer_key_uses_v1_and_only_get()
    {
        var h = new StubHandler(_ => Json("""{"status":"OUT","lastPunchTime":null}"""));
        var c = new HrmClient(new HttpClient(h), new Uri("https://hrm.example.com/some/page"), () => "hrm_abc_secret");
        await c.GetStatusAsync(CancellationToken.None);
        var r = Assert.Single(h.Requests);
        Assert.Equal(HttpMethod.Get, r.Method);
        Assert.Equal("https://hrm.example.com/api/v1/me/status", r.RequestUri!.ToString());
        Assert.Equal("Bearer", r.Headers.Authorization!.Scheme);
        Assert.Equal("hrm_abc_secret", r.Headers.Authorization.Parameter);
    }

    [Fact]
    public void Client_refuses_plain_http()
    {
        Assert.Throws<ArgumentException>(() => new HrmClient(new HttpClient(), new Uri("http://hrm.example.com"), () => "k"));
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, HrmErrorKind.Unauthorized)]
    [InlineData(HttpStatusCode.Forbidden, HrmErrorKind.Forbidden)]
    [InlineData(HttpStatusCode.BadGateway, HrmErrorKind.Server)]
    [InlineData(HttpStatusCode.NotFound, HrmErrorKind.BadResponse)]
    public async Task Client_maps_http_errors(HttpStatusCode code, HrmErrorKind kind)
    {
        var c = new HrmClient(new HttpClient(new StubHandler(_ => Json("{}", code))), new Uri("https://h.example"), () => "k");
        var ex = await Assert.ThrowsAsync<HrmException>(() => c.GetStatusAsync(CancellationToken.None));
        Assert.Equal(kind, ex.Kind);
    }

    [Fact]
    public async Task Client_without_key_is_not_configured()
    {
        var c = new HrmClient(new HttpClient(new StubHandler(_ => Json("{}"))), new Uri("https://h.example"), () => null);
        var ex = await Assert.ThrowsAsync<HrmException>(() => c.GetStatusAsync(CancellationToken.None));
        Assert.Equal(HrmErrorKind.NotConfigured, ex.Kind);
    }

    private sealed class FakeHrm
    {
        public bool In;
        public int Worked = 120;
        public HttpStatusCode StatusCode = HttpStatusCode.OK;
        public HttpStatusCode PunchesCode = HttpStatusCode.OK;
        public int Calls;
        public List<Uri> Uris = [];
        public string? AttendanceBody;
        public string? StatusBody;
        public string PunchesBody = "[]";

        public HttpResponseMessage Respond(HttpRequestMessage r)
        {
            Calls++;
            Uris.Add(r.RequestUri!);
            if (StatusCode != HttpStatusCode.OK) return Json("{}", StatusCode);
            var path = r.RequestUri!.AbsolutePath;
            var date = Now.ToString("yyyy-MM-dd");
            if (path.EndsWith("/me/status"))
                return Json(StatusBody ?? $$"""{"status":"{{(In ? "IN" : "OUT")}}","lastPunchTime":"{{Now.AddHours(-1):O}}"}""");
            if (path.EndsWith("/attendance/punches"))
                return PunchesCode == HttpStatusCode.OK ? Json(PunchesBody) : Json("{}", PunchesCode);
            if (path.EndsWith("/attendance") && AttendanceBody is not null)
                return Json(AttendanceBody);
            if (path.EndsWith("/attendance"))
                return Json($$"""[{"localDate":"{{date}}","status":"PRESENT","workedMinutes":{{Worked}},"isOnShift":{{(In ? "true" : "false")}},"activeInAt":{{(In ? $"\"{Now.AddHours(-1):O}\"" : "null")}}}]""");
            return Json("{}", HttpStatusCode.NotFound);
        }
    }

    [Fact]
    public async Task Monitor_detects_shift_changes_and_target_once()
    {
        var clock = new FakeClock(Now);
        var fake = new FakeHrm();
        var http = new HttpClient(new StubHandler(fake.Respond));
        var m = new HrmMonitor(() => new HrmClient(http, new Uri("https://h.example"), () => "k"), clock) { TargetMinutes = 180 };
        var events = new List<HrmEvent>();
        m.Notify += events.Add;

        await m.RefreshAsync(CancellationToken.None);
        Assert.Empty(events); // first sync establishes baseline, no "shift started" spam
        Assert.False(m.View().IsOnShift);

        fake.In = true;
        await m.RefreshAsync(CancellationToken.None);
        Assert.Contains(events, e => e.Kind == HrmEventKind.ShiftStarted);
        Assert.Equal(180, m.View().WorkedMinutes); // 120 settled + 60 open
        Assert.Contains(events, e => e.Kind == HrmEventKind.TargetReached);

        m.Tick(); m.Tick();
        Assert.Single(events, e => e.Kind == HrmEventKind.TargetReached);
    }

    [Fact]
    public async Task Monitor_disables_punch_history_when_scope_missing()
    {
        var fake = new FakeHrm { PunchesCode = HttpStatusCode.Forbidden };
        var http = new HttpClient(new StubHandler(fake.Respond));
        var m = new HrmMonitor(() => new HrmClient(http, new Uri("https://h.example"), () => "k"), new FakeClock(Now));
        await m.RefreshAsync(CancellationToken.None);
        Assert.False(m.PunchesAvailable);
        Assert.True(m.HasData); // main data still works with attendance.read only
        var before = fake.Calls;
        await m.RefreshAsync(CancellationToken.None);
        Assert.Equal(before + 2, fake.Calls); // punches endpoint no longer requested
    }

    [Fact]
    public async Task Monitor_auth_failure_notifies_once_keeps_last_data_and_slows_down()
    {
        var clock = new FakeClock(Now);
        var fake = new FakeHrm();
        var http = new HttpClient(new StubHandler(fake.Respond));
        var m = new HrmMonitor(() => new HrmClient(http, new Uri("https://h.example"), () => "k"), clock);
        var events = new List<HrmEvent>();
        m.Notify += events.Add;
        await m.RefreshAsync(CancellationToken.None);

        fake.StatusCode = HttpStatusCode.Unauthorized;
        await m.RefreshAsync(CancellationToken.None);
        await m.RefreshAsync(CancellationToken.None);
        Assert.Single(events, e => e.Kind == HrmEventKind.AuthExpired);
        Assert.True(m.HasData);
        Assert.Equal(HrmErrorKind.Unauthorized, m.LastErrorKind);
        Assert.True(m.NextDelay >= TimeSpan.FromMinutes(30));
    }

    [Fact]
    public async Task Monitor_network_errors_back_off_and_become_stale()
    {
        var clock = new FakeClock(Now);
        var http = new HttpClient(new StubHandler(_ => throw new HttpRequestException("offline")));
        var m = new HrmMonitor(() => new HrmClient(http, new Uri("https://h.example"), () => "k"), clock);
        var events = new List<HrmEvent>();
        m.Notify += events.Add;
        var delays = new List<TimeSpan>();
        for (var i = 0; i < 4; i++) { await m.RefreshAsync(CancellationToken.None); delays.Add(m.NextDelay); }
        Assert.True(delays.SequenceEqual(delays.Order()));
        Assert.True(delays[^1] <= TimeSpan.FromMinutes(30));
        Assert.Equal(HrmErrorKind.Network, m.LastErrorKind);
        Assert.Single(events, e => e.Kind == HrmEventKind.SyncFailing);
        Assert.True(m.IsStale);
    }

    private static (HrmMonitor m, FakeHrm fake, FakeClock clock, List<HrmEvent> events) NewMonitor(FakeHrm? fake = null, DateTimeOffset? at = null)
    {
        fake ??= new FakeHrm();
        var clock = new FakeClock(at ?? Now);
        var http = new HttpClient(new StubHandler(fake.Respond));
        var m = new HrmMonitor(() => new HrmClient(http, new Uri("https://h.example"), () => "hrm_x_y"), clock);
        var events = new List<HrmEvent>();
        m.Notify += events.Add;
        return (m, fake, clock, events);
    }

    [Fact]
    public async Task Only_the_users_own_attendance_endpoints_are_ever_requested()
    {
        var (m, fake, clock, _) = NewMonitor(new FakeHrm { In = true });
        for (var i = 0; i < 5; i++) { await m.RefreshAsync(CancellationToken.None); clock.Advance(TimeSpan.FromMinutes(20)); }
        Assert.All(fake.Uris, u =>
        {
            Assert.StartsWith("/api/v1/", u.AbsolutePath);
            Assert.Contains(u.AbsolutePath["/api/v1/".Length..], HrmClient.AllowedPaths);
            Assert.DoesNotContain("teams", u.AbsolutePath);
            Assert.DoesNotContain("employee", u.AbsolutePath);
        });
    }

    [Fact]
    public async Task Client_rejects_any_non_personal_path()
    {
        var c = new HrmClient(new HttpClient(new StubHandler(_ => Json("[]"))), new Uri("https://h.example"), () => "hrm_x_y");
        var m = typeof(HrmClient).GetMethod("GetJsonAsync", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
        await Assert.ThrowsAsync<InvalidOperationException>(() => (Task<JsonNode?>)m.Invoke(c, ["teams/attendance", CancellationToken.None])!);
    }

    [Fact]
    public async Task Rate_limit_is_a_retryable_server_condition()
    {
        var c = new HrmClient(new HttpClient(new StubHandler(_ => Json("{}", HttpStatusCode.TooManyRequests))), new Uri("https://h.example"), () => "hrm_x_y");
        var ex = await Assert.ThrowsAsync<HrmException>(() => c.GetStatusAsync(CancellationToken.None));
        Assert.Equal(HrmErrorKind.Server, ex.Kind);
    }

    [Fact]
    public async Task Full_history_is_fetched_rarely_and_each_refresh_asks_only_for_yesterday_and_today()
    {
        var (m, fake, clock, _) = NewMonitor();
        await m.RefreshAsync(CancellationToken.None);
        Assert.Contains(fake.Uris, u => u.AbsolutePath.EndsWith("/attendance") && u.Query.Contains("from=2026-11-18"));
        fake.Uris.Clear();
        clock.Advance(TimeSpan.FromMinutes(5));
        await m.RefreshAsync(CancellationToken.None);
        Assert.Contains(fake.Uris, u => u.AbsolutePath.EndsWith("/attendance") && u.Query.Contains("from=2026-11-30"));
        fake.Uris.Clear();
        clock.Advance(TimeSpan.FromMinutes(30));
        await m.RefreshAsync(CancellationToken.None);
        Assert.Contains(fake.Uris, u => u.AbsolutePath.EndsWith("/attendance") && u.Query.Contains("from=2026-11-18"));
        Assert.NotEmpty(m.History);
    }

    [Fact]
    public async Task Overnight_shift_still_open_counts_settled_plus_open_period()
    {
        // 01:00 on 2 Dec; punched in at 22:00 on 1 Dec, 60 min settled earlier that evening.
        var at = new DateTimeOffset(2026, 12, 2, 1, 0, 0, Ist);
        var fake = new FakeHrm
        {
            StatusBody = """{"status":"IN","lastPunchTime":"2026-12-01T22:00:00.000+05:30"}""",
            AttendanceBody = """[{"localDate":"2026-12-01","status":"PRESENT","workedMinutes":60,"firstInAt":"2026-12-01T20:00:00.000+05:30","activeInAt":"2026-12-01T22:00:00.000+05:30","isOnShift":true}]""",
        };
        var (m, _, _, _) = NewMonitor(fake, at);
        await m.RefreshAsync(CancellationToken.None);
        var v = m.View();
        Assert.True(v.HasData);
        Assert.True(v.IsOnShift);
        Assert.Equal(60 + 180, v.WorkedMinutes); // never "time since first punch-in" (that would be 300)
    }

    [Fact]
    public void Latest_punch_out_comes_from_status_when_off_shift_without_punch_scope()
    {
        var day = Day(240, false, null, firstIn: Now.AddHours(-6));
        var status = new HrmPunchStatus(false, Now.AddMinutes(-30));
        var v = AttendanceCalculator.Compute(day, status, null, 480, Now);
        Assert.Equal(Now.AddMinutes(-30), v.LastOut);
        Assert.Null(v.LastIn); // unknown without punch rows — never invented
        Assert.Equal(240, v.WorkedMinutes);
    }

    [Fact]
    public void Yesterdays_punch_out_is_not_reported_as_today()
    {
        var status = new HrmPunchStatus(false, Now.AddDays(-1));
        var v = AttendanceCalculator.Compute(null, status, null, 480, Now);
        Assert.Null(v.LastOut);
    }

    [Fact]
    public async Task Missing_attendance_read_scope_is_reported_once_and_retried_rarely()
    {
        var (m, fake, _, events) = NewMonitor(new FakeHrm { StatusCode = HttpStatusCode.Forbidden });
        await m.RefreshAsync(CancellationToken.None);
        await m.RefreshAsync(CancellationToken.None);
        Assert.Equal(HrmErrorKind.Forbidden, m.LastErrorKind);
        Assert.Single(events, e => e.Kind == HrmEventKind.AuthExpired && e.Text.Contains("attendance.read"));
        Assert.True(m.NextDelay >= TimeSpan.FromMinutes(30));
    }

    [Fact]
    public async Task Punch_history_is_asked_again_later_in_case_the_scope_was_added()
    {
        var (m, fake, clock, _) = NewMonitor(new FakeHrm { PunchesCode = HttpStatusCode.Forbidden });
        await m.RefreshAsync(CancellationToken.None);
        Assert.False(m.PunchesAvailable);
        fake.PunchesCode = HttpStatusCode.OK;
        clock.Advance(TimeSpan.FromHours(7));
        await m.RefreshAsync(CancellationToken.None);
        Assert.True(m.PunchesAvailable);
    }

    [Fact]
    public async Task Disconnect_forgets_cached_attendance_and_network_restore_retries_immediately()
    {
        var (m, fake, _, _) = NewMonitor();
        await m.RefreshAsync(CancellationToken.None);
        Assert.True(m.HasData);
        m.ResetForNewKey(clearData: true);
        Assert.False(m.HasData);
        Assert.Empty(m.History);
        Assert.Null(m.PunchesAvailable);

        var offline = new HrmMonitor(() => new HrmClient(new HttpClient(new StubHandler(_ => throw new HttpRequestException("offline"))),
            new Uri("https://h.example"), () => "hrm_x_y"), new FakeClock(Now));
        await offline.RefreshAsync(CancellationToken.None);
        Assert.True(offline.NextDelay > TimeSpan.Zero);
        Assert.True(offline.OnNetworkRestored());
        Assert.Equal(TimeSpan.Zero, offline.NextDelay);
    }

    private static AttendanceView ViewOf(HrmAttendanceDay? day, HrmPunchStatus? status) =>
        AttendanceCalculator.Compute(day, status, null, 480, Now);

    [Fact]
    public void Strip_shows_punched_out_only_when_hrm_says_out_after_a_punch_today()
    {
        // Punched in this morning, now OUT → warning.
        var outDay = Day(300, false, null, firstIn: Now.AddHours(-6), lastOut: Now.AddMinutes(-20));
        var outStatus = new HrmPunchStatus(false, Now.AddMinutes(-20));
        Assert.Equal(AttendanceStripState.PunchedOut,
            AttendanceCalculator.StripState(true, true, ViewOf(outDay, outStatus), outStatus, Now));

        // On shift → normal.
        var inDay = Day(120, true, Now.AddHours(-1), firstIn: Now.AddHours(-3));
        var inStatus = new HrmPunchStatus(true, Now.AddHours(-1));
        Assert.Equal(AttendanceStripState.OnShift,
            AttendanceCalculator.StripState(true, true, ViewOf(inDay, inStatus), inStatus, Now));
    }

    [Fact]
    public void Missing_data_or_a_day_without_punches_is_never_punched_out()
    {
        Assert.Equal(AttendanceStripState.NotConnected,
            AttendanceCalculator.StripState(false, false, ViewOf(null, null), null, Now));
        Assert.Equal(AttendanceStripState.Unavailable,
            AttendanceCalculator.StripState(true, false, ViewOf(null, null), null, Now));

        // OUT with the last punch yesterday and no record today (day off / not in yet) → neutral.
        var status = new HrmPunchStatus(false, Now.AddDays(-1));
        Assert.Equal(AttendanceStripState.NoPunchesToday,
            AttendanceCalculator.StripState(true, true, ViewOf(null, status), status, Now));

        // A record for today without any punch → neutral.
        var empty = Day(0, false, null);
        var noPunch = new HrmPunchStatus(false, null);
        Assert.Equal(AttendanceStripState.NoPunchesToday,
            AttendanceCalculator.StripState(true, true, ViewOf(empty, noPunch), noPunch, Now));
    }

    [Fact]
    public async Task Cached_data_from_yesterday_is_not_shown_as_today()
    {
        var clock = new FakeClock(Now);
        var fake = new FakeHrm { In = false, Worked = 300 };
        var http = new HttpClient(new StubHandler(fake.Respond));
        var m = new HrmMonitor(() => new HrmClient(http, new Uri("https://h.example"), () => "k"), clock);
        await m.RefreshAsync(CancellationToken.None);
        var json = m.Serialize();

        var m2 = new HrmMonitor(() => null, new FakeClock(Now.AddDays(1)));
        m2.Restore(json);
        Assert.False(m2.View().HasData);
    }
}
