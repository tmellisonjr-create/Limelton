using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Limelton.Core;

public interface IAbleSet
{
    Task<SetlistSnapshot> GetSetlistAsync(CancellationToken ct);
    Task ApplyAsync(IReadOnlyList<MetaEntry> metaMap, CancellationToken ct);
}

/// <summary>
/// Talks to AbleSet's own local web server, the same calls its web app makes.
/// Undocumented: see docs/ableset-probe.md.
/// </summary>
public sealed class AbleSetClient : IAbleSet
{
    private readonly HttpClient _http;
    private readonly string? _password;

    public AbleSetClient(HttpClient http, Uri baseUrl, string? password = null)
    {
        _http = http;
        _http.BaseAddress = baseUrl;
        _http.Timeout = TimeSpan.FromSeconds(5);
        _password = string.IsNullOrEmpty(password) ? null : password;
    }

    public async Task<SetlistSnapshot> GetSetlistAsync(CancellationToken ct)
    {
        using var response = await _http.GetAsync("api/setlist", ct);
        response.EnsureSuccessStatusCode();
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
        return Parse(doc.RootElement);
    }

    public async Task ApplyAsync(IReadOnlyList<MetaEntry> metaMap, CancellationToken ct)
    {
        var map = new JsonArray();
        foreach (var e in metaMap)
        {
            var entry = new JsonObject { ["time"] = e.Time, ["id"] = e.Id };
            if (e.Skipped is not null) entry["skipped"] = e.Skipped.Value;
            entry["order"] = e.Order;
            map.Add(entry);
        }

        using var request = new HttpRequestMessage(HttpMethod.Post, "api/setlist/setCueMeta")
        {
            Content = JsonContent.Create(new JsonObject { ["metaMap"] = map }),
        };
        request.Headers.Add("X-UUID", Guid.NewGuid().ToString("N"));
        if (_password is not null)
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _password);

        using var response = await _http.SendAsync(request, ct);
        response.EnsureSuccessStatusCode();
    }

    /// <summary>Parses a GET /api/setlist response. Public so tests can use saved snapshots.</summary>
    public static SetlistSnapshot Parse(JsonElement root)
    {
        var songs = new List<AbleSong>();
        if (root.TryGetProperty("songs", out var array) && array.ValueKind == JsonValueKind.Array)
        {
            var index = 0;
            foreach (var s in array.EnumerateArray())
            {
                var i = index++;
                if (!s.TryGetProperty("internalMeta", out var meta) || meta.ValueKind != JsonValueKind.Object) continue;
                var metaId = Str(meta, "id");
                var cueId = Str(s, "id");
                if (metaId is null || cueId is null) continue;

                var name = s.TryGetProperty("meta", out var m) ? Str(m, "name") : null;
                songs.Add(new AbleSong(
                    CueId: cueId,
                    MetaId: metaId,
                    Time: Num(s, "time") ?? Num(meta, "time") ?? 0,
                    Name: name ?? Str(meta, "lastKnownName") ?? "",
                    Skipped: Bool(meta, "skipped"),
                    Order: Num(meta, "order"),
                    IsSong: Str(s, "songType") == "song",
                    ArrayIndex: i));
            }
        }
        return new SetlistSnapshot(songs, Str(root, "activeSongId"), Str(root, "setlistName"));
    }

    private static string? Str(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) ? v.ValueKind switch
        {
            JsonValueKind.String => v.GetString(),
            JsonValueKind.Number => v.GetRawText(),
            _ => null,
        } : null;

    private static double? Num(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : null;

    private static bool? Bool(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) ? v.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            _ => null,
        } : null;
}
