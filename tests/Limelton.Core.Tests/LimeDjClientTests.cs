using System.Net;
using System.Text;
using Limelton.Core;

namespace Limelton.Core.Tests;

public sealed class LimeDjClientTests
{
    /// <summary>Behaves like LimeDJ's server: HTTP 418 without a User-Agent.</summary>
    private sealed class LimeDjLikeHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.Headers.UserAgent.Count == 0)
                return Task.FromResult(new HttpResponseMessage((HttpStatusCode)418));
            const string body = """
                {"data":[{"show_token":"abc","show_name":"Test","show_venue":"V","show_status":"Active","show_url":"u","show_date":"2027-01-23"}],
                 "paging":{"limit":50,"next_cursor":null}}
                """;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") });
        }
    }

    [Fact]
    public async Task Sends_a_user_agent_so_LimeDJ_answers()
    {
        var client = new LimeDjClient(new HttpClient(new LimeDjLikeHandler()), "key");
        var shows = await client.GetActiveShowsAsync(CancellationToken.None);

        var show = Assert.Single(shows);
        Assert.Equal("abc", show.Token);
        Assert.Equal(new DateOnly(2027, 1, 23), show.Date);
    }

    /// <summary>
    /// Behaves like LimeDJ seen live: the ETag ignores status, so a conditional request gets 304
    /// even after a request was marked Not Available.
    /// </summary>
    private sealed class StaleETagHandler : HttpMessageHandler
    {
        public string Status = "requested";
        public string Song = "Radiohead - Creep";

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.Headers.IfNoneMatch.Count > 0 || request.Headers.Contains("If-None-Match"))
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotModified));
            var body = $$$"""
                {"data":[{"show_token":"abc","request_song":"{{{Song}}}","request_name":"Teat11",
                  "request_status":"{{{Status}}}","request_date":"2026-12-15T20:17:52+00:00","votes":0}],
                 "paging":{"limit":25,"next_cursor":null}}
                """;
            var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
            response.Headers.ETag = new System.Net.Http.Headers.EntityTagHeaderValue("\"same\"");
            return Task.FromResult(response);
        }
    }

    [Fact]
    public async Task A_status_change_always_comes_through()
    {
        var handler = new StaleETagHandler();
        var client = new LimeDjClient(new HttpClient(handler), "key");

        Assert.Equal("requested", Assert.Single(await client.GetRequestsAsync("abc", false, CancellationToken.None)).Status);
        handler.Status = "not_available";
        Assert.Equal("not_available", Assert.Single(await client.GetRequestsAsync("abc", false, CancellationToken.None)).Status);
    }

    [Fact]
    public async Task Titles_arrive_HTML_encoded_and_are_decoded()
    {
        // Seen live 2026-12-16: LimeDJ sends apostrophes as &#39;.
        var handler = new StaleETagHandler { Song = "Marvin Gaye - Let&#39;s Get It On" };
        var client = new LimeDjClient(new HttpClient(handler), "key");

        Assert.Equal("Marvin Gaye - Let's Get It On", Assert.Single(await client.GetRequestsAsync("abc", false, CancellationToken.None)).Song);
    }
}
