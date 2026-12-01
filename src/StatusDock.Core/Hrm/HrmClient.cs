using System.Net;
using System.Net.Http.Headers;
using System.Text.Json.Nodes;
using StatusDock.Core.Common;

namespace StatusDock.Core.Hrm;

/// <summary>
/// Read-only client for the HRM public REST API (<c>{origin}/api/v1</c>) using a personal API key
/// (<c>Authorization: Bearer hrm_&lt;prefix&gt;_&lt;secret&gt;</c>). Only GET requests exist in this class by design.
/// </summary>
public sealed class HrmClient
{
    private readonly HttpClient _http;
    private readonly Func<string?> _apiKey;

    public HrmClient(HttpClient http, Uri origin, Func<string?> apiKey)
    {
        _http = http;
        _apiKey = apiKey;
        if (origin.Scheme != Uri.UriSchemeHttps)
            throw new ArgumentException("HRM origin must use HTTPS.", nameof(origin));
        BaseUri = new Uri(origin.GetLeftPart(UriPartial.Authority) + "/api/v1/");
    }

    public Uri BaseUri { get; }

    public async Task<HrmPunchStatus> GetStatusAsync(CancellationToken ct) =>
        HrmPunchStatus.Parse(await GetJsonAsync("me/status", ct));

    public async Task<IReadOnlyList<HrmAttendanceDay>> GetAttendanceAsync(DateOnly from, DateOnly to, CancellationToken ct) =>
        HrmAttendanceDay.ParseList(await GetJsonAsync($"attendance?from={from:yyyy-MM-dd}&to={to:yyyy-MM-dd}", ct));

    public async Task<IReadOnlyList<HrmPunch>> GetPunchesAsync(DateOnly from, DateOnly to, CancellationToken ct) =>
        HrmPunch.ParseList(await GetJsonAsync($"attendance/punches?from={from:yyyy-MM-dd}&to={to:yyyy-MM-dd}", ct));

    private async Task<JsonNode?> GetJsonAsync(string relative, CancellationToken ct)
    {
        var key = _apiKey();
        if (string.IsNullOrWhiteSpace(key))
            throw new HrmException(HrmErrorKind.NotConfigured, "No HRM API key configured.");

        using var req = new HttpRequestMessage(HttpMethod.Get, new Uri(BaseUri, relative));
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key.Trim());
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        HttpResponseMessage resp;
        try
        {
            resp = await _http.SendAsync(req, HttpCompletionOption.ResponseContentRead, ct);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new HrmException(HrmErrorKind.Network, "HRM request timed out.");
        }
        catch (HttpRequestException ex)
        {
            throw new HrmException(HrmErrorKind.Network, "Cannot reach HRM: " + ex.Message, ex);
        }

        using (resp)
        {
            switch (resp.StatusCode)
            {
                case HttpStatusCode.Unauthorized:
                    throw new HrmException(HrmErrorKind.Unauthorized, "HRM rejected the API key (invalid or revoked).");
                case HttpStatusCode.Forbidden:
                    throw new HrmException(HrmErrorKind.Forbidden, $"HRM denied '{relative.Split('?')[0]}': the key is missing a scope or permission.");
            }
            if ((int)resp.StatusCode >= 500)
                throw new HrmException(HrmErrorKind.Server, $"HRM server error ({(int)resp.StatusCode}).");
            if (!resp.IsSuccessStatusCode)
                throw new HrmException(HrmErrorKind.BadResponse, $"HRM returned {(int)resp.StatusCode}.");

            var text = await resp.Content.ReadAsStringAsync(ct);
            try { return JsonNode.Parse(text, documentOptions: JsonDefaults.DocumentOptions); }
            catch (Exception ex) { throw new HrmException(HrmErrorKind.BadResponse, "HRM returned invalid JSON.", ex); }
        }
    }
}
