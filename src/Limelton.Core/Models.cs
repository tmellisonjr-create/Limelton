namespace Limelton.Core;

/// <summary>A LimeDJ show, as returned by GET /api/v1/shows.</summary>
public sealed record LimeShow(string Token, string Name, string Venue, string Status, string Url, DateOnly? Date);

/// <summary>A LimeDJ song request, as returned by GET /api/v1/shows/{token}/requests.</summary>
public sealed record LimeRequest(
    string ShowToken,
    string Song,
    string Singer,
    string Status,
    DateTimeOffset RequestedAt,
    int Votes)
{
    /// <summary>
    /// LimeDJ requests have no ID. The timestamp stays the same through status changes,
    /// so show + timestamp + singer + song identifies a request.
    /// </summary>
    public string Key => $"{ShowToken}|{RequestedAt.ToUniversalTime():yyyy-MM-ddTHH:mm:ssZ}|{Singer}|{Song}";
}

public static class LimeStatus
{
    public const string Requested = "requested";
    public const string NotAvailable = "not_available";
    public const string Deleted = "deleted";
    public const string PlayingNow = "playing_now";
    public const string Played = "played";

    /// <summary>Not Available and Deleted are the band's veto.</summary>
    public static bool IsVeto(string status) => status is NotAvailable or Deleted;
}

/// <summary>One cue in AbleSet's setlist (GET /api/setlist songs[]).</summary>
/// <param name="CueId">AbleSet's cue id (the song's start time in beats, as a string). Used for activeSongId.</param>
/// <param name="MetaId">internalMeta.id (a UUID). Used in setCueMeta.</param>
/// <param name="ArrayIndex">Position in the API's songs array, used to break ties when sorting.</param>
public sealed record AbleSong(
    string CueId,
    string MetaId,
    double Time,
    string Name,
    bool? Skipped,
    double? Order,
    bool IsSong,
    int ArrayIndex)
{
    public bool IsVisible => Skipped != true;
}

/// <summary>A snapshot of AbleSet's setlist.</summary>
public sealed class SetlistSnapshot
{
    public SetlistSnapshot(IReadOnlyList<AbleSong> songs, string? activeCueId, string? setlistName)
    {
        Songs = songs;
        ActiveCueId = string.IsNullOrEmpty(activeCueId) ? null : activeCueId;
        SetlistName = setlistName;
        // AbleSet keeps songs without an order at the end; ties keep the API's array order.
        Visible = songs
            .Where(s => s.IsVisible)
            .OrderBy(s => s.Order ?? double.MaxValue)
            .ThenBy(s => s.ArrayIndex)
            .ToList();
        PlayheadIndex = FindPlayhead(out var hidden);
        PlayheadHidden = hidden;
    }

    /// <summary>
    /// The visible song the playhead is at: the active song, or, when the active cue is a hidden marker
    /// (a Stop or End cue), the song that marker belongs to. -1 when nothing is active or the playhead is
    /// in a song that's hidden in the setlist.
    /// </summary>
    public int PlayheadIndex { get; }

    /// <summary>A song that's hidden in the setlist is playing, so there's no place to queue after.</summary>
    public bool PlayheadHidden { get; }

    private int FindPlayhead(out bool hidden)
    {
        hidden = false;
        if (ActiveCueId is null) return -1;
        var index = VisibleIndexOf(ActiveCueId);
        if (index >= 0) return index;

        var active = Find(ActiveCueId);
        if (active is not null && IsMarker(active))
        {
            // A marker belongs to the song that starts before it.
            var owner = Songs.Where(s => s.Time < active.Time && !IsMarker(s)).MaxBy(s => s.Time);
            index = owner is null ? -1 : VisibleIndexOf(owner.CueId);
            if (index >= 0) return index;
        }
        hidden = true;
        return -1;
    }

    /// <summary>
    /// Stop and End cues are hidden "songs" whose name is used many times in the Live set; a real song's
    /// name appears once.
    /// </summary>
    private bool IsMarker(AbleSong cue) => !cue.IsSong || Songs.Count(s => s.Name == cue.Name) > 1;

    public IReadOnlyList<AbleSong> Songs { get; }
    public string? ActiveCueId { get; }
    public string? SetlistName { get; }

    /// <summary>The songs shown in the setlist, in play order.</summary>
    public IReadOnlyList<AbleSong> Visible { get; }

    public int VisibleIndexOf(string? cueId)
    {
        if (cueId is null) return -1;
        for (var i = 0; i < Visible.Count; i++)
            if (Visible[i].CueId == cueId) return i;
        return -1;
    }

    public AbleSong? Find(string cueId) => Songs.FirstOrDefault(s => s.CueId == cueId);

    public AbleSong? Active => ActiveCueId is null ? null : Find(ActiveCueId);
}

/// <summary>One entry of the metaMap sent to POST /api/setlist/setCueMeta.</summary>
public sealed record MetaEntry(double Time, string Id, bool? Skipped, int Order);
