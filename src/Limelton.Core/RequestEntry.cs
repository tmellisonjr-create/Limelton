namespace Limelton.Core;

public enum EntryState
{
    /// <summary>In the veto window, not yet in AbleSet.</summary>
    Waiting,
    /// <summary>Ready, but the same song is already queued or playing; added once that one has played.</summary>
    Held,
    /// <summary>In the AbleSet setlist, not yet played.</summary>
    Added,
    /// <summary>AbleSet is playing it now.</summary>
    Playing,
    /// <summary>Has played.</summary>
    Done,
    /// <summary>Vetoed in LimeDJ (or skipped in Limelton) before it was added.</summary>
    Vetoed,
    /// <summary>Was added, then vetoed or removed, and taken back out.</summary>
    Removed,
    /// <summary>No AbleSet song matches the request.</summary>
    Unmatched,
    /// <summary>Ignored: already played in LimeDJ or too old when first seen.</summary>
    Ignored,
    /// <summary>AbleSet kept refusing the change.</summary>
    Failed,
}

/// <summary>Limelton's record of one LimeDJ request.</summary>
public sealed class RequestEntry
{
    public required string Key { get; init; }
    public required string ShowToken { get; init; }
    public required string Song { get; init; }
    public required string Singer { get; init; }
    public required DateTimeOffset RequestedAt { get; init; }
    public required DateTimeOffset FirstSeen { get; init; }

    public string LimeStatus { get; set; } = Core.LimeStatus.Requested;
    public EntryState State { get; set; } = EntryState.Waiting;
    public string? Note { get; set; }

    /// <summary>Set by "Add now" in the tray app: skip the rest of the veto window.</summary>
    public bool SkipGrace { get; set; }

    /// <summary>Vetoed after it was added; Limelton must take it back out.</summary>
    public bool RemovePending { get; set; }

    public string? CueId { get; set; }
    /// <summary>AbleSet's id for the song (internalMeta.id). Unlike the cue id, it survives edits to the Live set.</summary>
    public string? MetaId { get; set; }
    public string? SongName { get; set; }
    public DateTimeOffset? AddedAt { get; set; }

    /// <summary>Where the song was before Limelton moved it, so a veto can put it back.</summary>
    public bool WasVisibleBefore { get; set; }
    public string? OriginalPrevCueId { get; set; }

    public int Failures { get; set; }

    public bool IsOpen => State is EntryState.Waiting or EntryState.Held or EntryState.Added or EntryState.Playing;
}
