using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;

namespace Limelton.Core;

public interface IRequestSource
{
    Task<IReadOnlyList<LimeShow>> GetActiveShowsAsync(CancellationToken ct);
    /// <summary>
    /// Requests for a show, newest first. <paramref name="allPages"/> false reads only the newest page
    /// (up to <see cref="LimeDjClient.PageSize"/> requests, one API call); true reads every page.
    /// </summary>
    Task<IReadOnlyList<LimeRequest>> GetRequestsAsync(string showToken, bool allPages, CancellationToken ct);
}

public sealed class LimeDjException(string message, HttpStatusCode? status = null, DateTimeOffset? retryAfter = null)
    : Exception(message)
{
    public HttpStatusCode? Status { get; } = status;
    public DateTimeOffset? RetryAfter { get; } = retryAfter;
}

/// <summary>
/// LimeDJ Beta API client (read-only). See docs/limedj-api.md.
/// Rate limit: plan for 20 calls/minute.
/// No ETag/If-None-Match: LimeDJ answers 304 even after a request's status changes (seen live
/// 2026-12-15, a Not Available veto never arrived), and a 304 counts against the rate limit anyway.
/// </summary>
public sealed class LimeDjClient : IRequestSource
{
    public static readonly Uri DefaultBaseUrl = new("https://app.limedj.com/api/");

    private readonly HttpClient _http;

    public LimeDjClient(HttpClient http, string apiKey, Uri? baseUrl = null)
    {
        _http = http;
        _http.BaseAddress = baseUrl ?? DefaultBaseUrl;
        _http.Timeout = TimeSpan.FromSeconds(10);
        _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        _http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        // LimeDJ's server answers HTTP 418 to requests without a User-Agent.
        _http.DefaultRequestHeaders.UserAgent.ParseAdd(UserAgent);
    }

    public static string UserAgent { get; } =
        $"Limelton/{typeof(LimeDjClient).Assembly.GetName().Version?.ToString(3) ?? "0"}";

    public async Task<IReadOnlyList<LimeShow>> GetActiveShowsAsync(CancellationToken ct)
    {
        var shows = new List<LimeShow>();
        string? cursor = null;
        do
        {
            var url = "v1/shows?status=Active&limit=50" + (cursor is null ? "" : "&cursor=" + Uri.EscapeDataString(cursor));
            using var response = await _http.GetAsync(url, ct);
            using var doc = await ReadAsync(response, ct);
            foreach (var s in Data(doc))
            {
                DateOnly? date = DateOnly.TryParse(Str(s, "show_date"), CultureInfo.InvariantCulture, out var d) ? d : null;
                shows.Add(new LimeShow(Str(s, "show_token") ?? "", Text(s, "show_name") ?? "", Text(s, "show_venue") ?? "",
                    Str(s, "show_status") ?? "", Str(s, "show_url") ?? "", date));
            }
            cursor = NextCursor(doc);
        } while (cursor is not null);
        return shows;
    }

    /// <summary>LimeDJ's largest page (it caps limit at 200), so one call covers a whole night.</summary>
    public const int PageSize = 200;

    public async Task<IReadOnlyList<LimeRequest>> GetRequestsAsync(string showToken, bool allPages, CancellationToken ct)
    {
        var requests = new List<LimeRequest>();
        string? cursor = null;
        do
        {
            var url = $"v1/shows/{Uri.EscapeDataString(showToken)}/requests?limit={PageSize}" + (cursor is null ? "" : "&cursor=" + Uri.EscapeDataString(cursor));
            using var message = new HttpRequestMessage(HttpMethod.Get, url);
            // Never serve a cached copy: a status change must always come through.
            message.Headers.CacheControl = new CacheControlHeaderValue { NoCache = true };

            using var response = await _http.SendAsync(message, ct);
            using var doc = await ReadAsync(response, ct);
            foreach (var r in Data(doc))
            {
                if (!DateTimeOffset.TryParse(Str(r, "request_date"), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at))
                    continue;
                requests.Add(new LimeRequest(
                    ShowToken: Str(r, "show_token") ?? showToken,
                    Song: Text(r, "request_song") ?? "",
                    Singer: Text(r, "request_name") ?? "",
                    Status: Str(r, "request_status") ?? LimeStatus.Requested,
                    RequestedAt: at,
                    Votes: int.TryParse(Str(r, "votes"), out var v) ? v : 0));
            }

            cursor = allPages ? NextCursor(doc) : null;
        } while (cursor is not null);
        return requests;
    }

    private static async Task<JsonDocument> ReadAsync(HttpResponseMessage response, CancellationToken ct)
    {
        if (response.StatusCode == (HttpStatusCode)429)
        {
            DateTimeOffset? retry = null;
            if (response.Headers.TryGetValues("X-RateLimit-Reset", out var values)
                && long.TryParse(values.FirstOrDefault(), out var epoch))
                retry = DateTimeOffset.FromUnixTimeSeconds(epoch);
            throw new LimeDjException("LimeDJ rate limit reached", response.StatusCode, retry);
        }
        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            throw new LimeDjException("LimeDJ rejected the API key", response.StatusCode);
        if ((int)response.StatusCode == 418)
            throw new LimeDjException("LimeDJ refused the request (HTTP 418)", response.StatusCode);
        if (!response.IsSuccessStatusCode)
            throw new LimeDjException($"LimeDJ returned HTTP {(int)response.StatusCode}", response.StatusCode);

        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        return await JsonDocument.ParseAsync(stream, cancellationToken: ct);
    }

    private static IEnumerable<JsonElement> Data(JsonDocument doc) =>
        doc.RootElement.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Array
            ? data.EnumerateArray()
            : [];

    private static string? NextCursor(JsonDocument doc) =>
        doc.RootElement.TryGetProperty("paging", out var p) ? Str(p, "next_cursor") is { Length: > 0 } c ? c : null : null;


    /// <summary>Text people typed. LimeDJ sends it HTML-encoded ("Let&#39;s Get It On"); decode it.</summary>
    private static string? Text(JsonElement e, string name) =>
        Str(e, name) is { } s ? System.Net.WebUtility.HtmlDecode(s) : null;
    private static string? Str(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) ? v.ValueKind switch
        {
            JsonValueKind.String => v.GetString(),
            JsonValueKind.Number => v.GetRawText(),
            _ => null,
        } : null;
}
