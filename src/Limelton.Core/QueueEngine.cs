namespace Limelton.Core;

public sealed record EngineOptions
{
    /// <summary>How long a new request waits before it's added, so the band can veto it in LimeDJ.</summary>
    public TimeSpan Grace { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>Requests older than this when Limelton first sees them are ignored.</summary>
    public TimeSpan MaxRequestAge { get; init; } = TimeSpan.FromHours(12);

    /// <summary>Give up on a request after this many failed AbleSet writes.</summary>
    public int MaxFailures { get; init; } = 3;

    /// <summary>Extra request titles mapped to AbleSet song names.</summary>
    public IReadOnlyDictionary<string, string>? Aliases { get; init; }
}

public enum ActionKind { Add, Remove }

/// <summary>A change Limelton wants to make to AbleSet's setlist. An empty map means no write is needed.</summary>
public sealed record PlannedAction(
    ActionKind Kind,
    RequestEntry Entry,
    IReadOnlyList<MetaEntry> MetaMap,
    string Description,
    bool WasVisibleBefore = false,
    string? OriginalPrevCueId = null);

public interface IEntryStore
{
    IReadOnlyList<RequestEntry> Load(string showToken);
    void Save(RequestEntry entry);
    void Log(DateTimeOffset at, string message);
}

public sealed record LogLine(DateTimeOffset At, string Message);

/// <summary>
/// The request queue: auto-add with veto, first in first out, repeats held until the earlier one has played.
/// Not thread-safe; the bridge calls it from one loop.
/// </summary>
public sealed class QueueEngine(EngineOptions options, IEntryStore store)
{
    private readonly Dictionary<string, RequestEntry> _entries = new();
    private string? _lastPlayheadCue;
    private bool _seenPlayhead;

    public event Action<LogLine>? Logged;

    public EngineOptions Options { get; set; } = options;
    public string? ShowToken { get; private set; }

    /// <summary>All requests for the current show, oldest first.</summary>
    public IReadOnlyList<RequestEntry> Entries =>
        _entries.Values.OrderBy(e => e.RequestedAt).ThenBy(e => e.FirstSeen).ToList();

    public void SelectShow(string? showToken, DateTimeOffset now)
    {
        if (showToken == ShowToken) return;
        ShowToken = showToken;
        _entries.Clear();
        if (showToken is null) return;
        foreach (var e in store.Load(showToken)) _entries[e.Key] = e;
        Log(now, $"Watching show {showToken} ({_entries.Count} requests on record)");
    }

    // ---------------------------------------------------------------- LimeDJ side

    public void Ingest(IReadOnlyList<LimeRequest> requests, DateTimeOffset now)
    {
        if (ShowToken is null) return;
        foreach (var r in requests.Where(r => r.ShowToken == ShowToken))
        {
            if (!_entries.TryGetValue(r.Key, out var e))
            {
                e = new RequestEntry
                {
                    Key = r.Key, ShowToken = r.ShowToken, Song = r.Song, Singer = r.Singer,
                    RequestedAt = r.RequestedAt, FirstSeen = now, LimeStatus = r.Status,
                };
                _entries[e.Key] = e;

                if (LimeStatus.IsVeto(r.Status)) Set(e, EntryState.Vetoed, StatusText(r.Status));
                else if (r.Status == LimeStatus.Played) Set(e, EntryState.Ignored, "already played in LimeDJ");
                else if (now - r.RequestedAt > Options.MaxRequestAge) Set(e, EntryState.Ignored, $"older than {Options.MaxRequestAge.TotalHours:0} h");
                else e.Note = null;

                store.Save(e);
                Log(now, $"New request: {Describe(e)}" + (e.State == EntryState.Waiting ? "" : $" ({e.Note})"));
            }
            else if (e.LimeStatus != r.Status)
            {
                var wasVeto = LimeStatus.IsVeto(e.LimeStatus);
                e.LimeStatus = r.Status;
                if (LimeStatus.IsVeto(r.Status)) Veto(e, StatusText(r.Status), now);
                else if (wasVeto && r.Status == LimeStatus.Requested) UndoVeto(e, now);
                store.Save(e);
            }
        }
    }

    /// <summary>The veto was undone in LimeDJ (set back to requested): add it after all, or keep it.</summary>
    private void UndoVeto(RequestEntry e, DateTimeOffset now)
    {
        switch (e.State)
        {
            case EntryState.Vetoed or EntryState.Removed when now - e.RequestedAt <= Options.MaxRequestAge:
                Set(e, EntryState.Waiting, null);
                e.SkipGrace = true; // the band already decided; no second veto window
                e.Failures = 0;
                Log(now, $"Veto undone in LimeDJ, adding it again: {Describe(e)}");
                break;
            case EntryState.Added when e.RemovePending:
                e.RemovePending = false;
                e.Note = null;
                Log(now, $"Veto undone in LimeDJ, keeping it: {Describe(e)}");
                break;
        }
    }

    /// <summary>"Skip" in the tray app: same as a veto in LimeDJ.</summary>
    public void Skip(string key, DateTimeOffset now)
    {
        if (_entries.TryGetValue(key, out var e)) { Veto(e, "skipped in Limelton", now); store.Save(e); }
    }

    /// <summary>"Add now" in the tray app: end the veto window early.</summary>
    public void AddNow(string key)
    {
        if (_entries.TryGetValue(key, out var e) && e.State == EntryState.Waiting) { e.SkipGrace = true; store.Save(e); }
    }

    public TimeSpan? GraceRemaining(RequestEntry e, DateTimeOffset now)
    {
        if (e.State != EntryState.Waiting || e.SkipGrace) return null;
        var left = e.FirstSeen + Options.Grace - now;
        return left > TimeSpan.Zero ? left : null;
    }

    private void Veto(RequestEntry e, string reason, DateTimeOffset now)
    {
        switch (e.State)
        {
            case EntryState.Waiting or EntryState.Held:
                Set(e, EntryState.Vetoed, reason);
                Log(now, $"Vetoed before adding: {Describe(e)} ({reason})");
                break;
            case EntryState.Added:
                e.RemovePending = true;
                e.Note = reason;
                Log(now, $"Vetoed after adding, will take it out: {Describe(e)} ({reason})");
                break;
            case EntryState.Playing or EntryState.Done:
                e.Note = $"{reason} (after it started; left alone)";
                break;
        }
    }

    // ---------------------------------------------------------------- AbleSet side

    /// <summary>Tracks which added songs are playing or have played.</summary>
    public void ObservePlayback(SetlistSnapshot setlist, DateTimeOffset now)
    {
        FollowMovedSongs(setlist, now);
        var activeIndex = setlist.PlayheadIndex;
        // Behind the playhead because the band moved on past it, or because the song itself was moved?
        // AbleSet's setlist editor writes back the whole order it loaded when you click ✓, which undoes
        // an add made while it was open.
        var playheadMoved = !_seenPlayhead || setlist.ActiveCueId != _lastPlayheadCue;
        _seenPlayhead = true;
        _lastPlayheadCue = setlist.ActiveCueId;
        foreach (var e in _entries.Values.ToList())
        {
            if (e.State == EntryState.Added)
            {
                var index = setlist.VisibleIndexOf(e.CueId);
                if (e.CueId == setlist.ActiveCueId)
                {
                    e.RemovePending = false;
                    Set(e, EntryState.Playing, null);
                    Log(now, $"Now playing: {Describe(e)}");
                }
                else if (index < 0)
                {
                    Set(e, EntryState.Removed, "taken out of the setlist in AbleSet");
                    Log(now, $"Taken out in AbleSet: {Describe(e)}");
                }
                else if (activeIndex >= 0 && index < activeIndex && playheadMoved)
                {
                    Set(e, EntryState.Done, "skipped past in AbleSet");
                    Log(now, $"Skipped past in AbleSet: {Describe(e)}");
                }
                else if (activeIndex >= 0 && index < activeIndex)
                {
                    Set(e, EntryState.Waiting, null);
                    e.SkipGrace = true;
                    e.Failures = 0;
                    Log(now, $"Moved before the current song by a setlist edit; adding it again: {Describe(e)}");
                }
                else continue;
                store.Save(e);
            }
            else if (e.State == EntryState.Playing && e.CueId != setlist.ActiveCueId)
            {
                Set(e, EntryState.Done, null);
                store.Save(e);
                Log(now, $"Played: {Describe(e)}");
            }
        }
    }

    /// <summary>The next setlist change to make, or null if there's nothing to do.</summary>
    public PlannedAction? NextAction(SetlistSnapshot setlist, DateTimeOffset now, bool paused)
    {
        if (paused || ShowToken is null) return null;

        var removal = PlanRemoval(setlist, now);
        if (removal is not null) return removal;

        MatchNew(setlist, now);

        // A song that's hidden in the setlist is playing: there's no safe place to queue after it
        // (a request put at the top would be behind the playhead). Wait until it ends.
        if (setlist.PlayheadHidden) return null;

        var open = _entries.Values
            .Where(e => e.State is EntryState.Waiting or EntryState.Held && e.CueId is not null)
            .OrderBy(e => e.RequestedAt).ThenBy(e => e.FirstSeen)
            .ToList();

        foreach (var e in open)
        {
            if (e.State == EntryState.Waiting && !e.SkipGrace && now < e.FirstSeen + Options.Grace)
                continue;

            if (setlist.Find(e.CueId!) is null)
            {
                Set(e, EntryState.Unmatched, "song is no longer in AbleSet");
                store.Save(e);
                continue;
            }

            if (IsBlocked(e, setlist, open))
            {
                if (e.State != EntryState.Held)
                {
                    Set(e, EntryState.Held, $"waiting for the earlier {e.SongName} to play");
                    store.Save(e);
                    Log(now, $"Holding repeat: {Describe(e)}");
                }
                continue;
            }

            var after = LastQueuedCue(setlist, e)
                        ?? (setlist.PlayheadIndex >= 0 ? setlist.Visible[setlist.PlayheadIndex].CueId : null);
            var index = setlist.VisibleIndexOf(e.CueId);
            var afterIndex = setlist.VisibleIndexOf(after);
            var map = index >= 0 && index == afterIndex + 1 && after is not null
                ? (IReadOnlyList<MetaEntry>)[]
                : SetlistPlanner.MoveAfter(setlist, e.CueId!, after);
            var afterName = after is null ? "the top of the setlist" : setlist.Find(after)?.Name ?? after;

            return new PlannedAction(ActionKind.Add, e, map, $"Add {Describe(e)} after {afterName}",
                WasVisibleBefore: index >= 0,
                OriginalPrevCueId: index > 0 ? setlist.Visible[index - 1].CueId : null);
        }
        return null;
    }

    public void Complete(PlannedAction action, DateTimeOffset now)
    {
        var e = action.Entry;
        e.Failures = 0;
        if (action.Kind == ActionKind.Add)
        {
            e.WasVisibleBefore = action.WasVisibleBefore;
            e.OriginalPrevCueId = action.OriginalPrevCueId;
            e.AddedAt = now;
            Set(e, EntryState.Added, null);
            Log(now, action.Description.Replace("Add ", "Added ", StringComparison.Ordinal));
        }
        else
        {
            e.RemovePending = false;
            Set(e, EntryState.Removed, e.Note);
            Log(now, $"Took out: {Describe(e)}");
        }
        store.Save(e);
    }

    public void Fail(PlannedAction action, string error, DateTimeOffset now)
    {
        var e = action.Entry;
        e.Failures++;
        Log(now, $"AbleSet refused \"{action.Description}\" ({error}), attempt {e.Failures} of {Options.MaxFailures}");
        if (e.Failures >= Options.MaxFailures)
        {
            if (action.Kind == ActionKind.Add) Set(e, EntryState.Failed, error);
            else { e.RemovePending = false; e.Note = $"could not take it out: {error}"; }
        }
        store.Save(e);
    }

    private PlannedAction? PlanRemoval(SetlistSnapshot setlist, DateTimeOffset now)
    {
        foreach (var e in _entries.Values.Where(e => e.State == EntryState.Added && e.RemovePending).OrderBy(e => e.RequestedAt))
        {
            if (setlist.VisibleIndexOf(e.CueId) < 0)
            {
                e.RemovePending = false;
                Set(e, EntryState.Removed, e.Note);
                store.Save(e);
                continue;
            }

            IReadOnlyList<MetaEntry> map;
            if (!e.WasVisibleBefore)
                map = SetlistPlanner.Hide(setlist, e.CueId!);
            else
            {
                // Put it back where it was; if that neighbor is gone, at the end.
                var prev = e.OriginalPrevCueId;
                if (prev is not null && (prev == e.CueId || setlist.VisibleIndexOf(prev) < 0))
                    prev = setlist.Visible.LastOrDefault(s => s.CueId != e.CueId)?.CueId;
                map = SetlistPlanner.MoveAfter(setlist, e.CueId!, prev);
            }
            return new PlannedAction(ActionKind.Remove, e, map, $"Take out {Describe(e)}");
        }
        return null;
    }

    private void MatchNew(SetlistSnapshot setlist, DateTimeOffset now)
    {
        SongMatcher? matcher = null;
        foreach (var e in _entries.Values.Where(e => e.State is EntryState.Waiting or EntryState.Held && e.CueId is null))
        {
            matcher ??= new SongMatcher(setlist.Songs, Options.Aliases);
            var result = matcher.Match(e.Song);
            if (result.IsMatch)
            {
                e.CueId = result.Song!.CueId;
                e.MetaId = result.Song.MetaId;
                e.SongName = result.Song.Name.TrimEnd('*').Trim();
            }
            else
            {
                Set(e, EntryState.Unmatched, result.Reason);
                Log(now, $"No match: {Describe(e)} ({result.Reason})");
            }
            store.Save(e);
        }
    }

    /// <summary>
    /// Cue ids are song start times, so they change when a song is moved in the Live set. Follow each open
    /// request's song by its AbleSet id (internalMeta.id), or by its name if that's gone too.
    /// </summary>
    private void FollowMovedSongs(SetlistSnapshot setlist, DateTimeOffset now)
    {
        SongMatcher? matcher = null;
        foreach (var e in _entries.Values.Where(e => e.IsOpen && e.CueId is not null))
        {
            var current = setlist.Find(e.CueId!);
            if (current is not null && (e.MetaId is null || current.MetaId == e.MetaId)) continue;

            var song = e.MetaId is null ? null : setlist.Songs.FirstOrDefault(s => s.MetaId == e.MetaId);
            if (song is null && e.SongName is not null)
            {
                matcher ??= new SongMatcher(setlist.Songs, Options.Aliases);
                song = matcher.Match(e.SongName).Song;
            }
            if (song is null || song.CueId == e.CueId) continue; // really gone: handled as before

            e.CueId = song.CueId;
            e.MetaId = song.MetaId;
            store.Save(e);
            Log(now, $"{Describe(e)} moved in the Live set; following it");
        }
    }

    /// <summary>
    /// A song can be in AbleSet's setlist only once. A request waits if its song is playing,
    /// already queued, or requested earlier by someone who hasn't been added yet.
    /// </summary>
    private bool IsBlocked(RequestEntry e, SetlistSnapshot setlist, List<RequestEntry> open)
    {
        if (e.CueId == setlist.ActiveCueId) return true;
        if (_entries.Values.Any(o => o != e && o.CueId == e.CueId && o.State is EntryState.Added or EntryState.Playing))
            return true;
        foreach (var o in open)
        {
            if (o == e) return false;
            if (o.CueId == e.CueId) return true;
        }
        return false;
    }

    /// <summary>
    /// The queued (added, not yet playing) song furthest down the setlist, after the current song, among
    /// requests made before this one. A request being added again after a setlist edit goes back to its
    /// first-in, first-out place rather than to the end.
    /// </summary>
    private string? LastQueuedCue(SetlistSnapshot setlist, RequestEntry entry)
    {
        var activeIndex = setlist.PlayheadIndex;
        string? best = null;
        var bestIndex = -1;
        foreach (var e in _entries.Values.Where(e => e.State == EntryState.Added && !e.RemovePending
                     && (e.RequestedAt, e.FirstSeen).CompareTo((entry.RequestedAt, entry.FirstSeen)) < 0))
        {
            var index = setlist.VisibleIndexOf(e.CueId);
            if (index > activeIndex && index > bestIndex) { best = e.CueId; bestIndex = index; }
        }
        return best;
    }

    private static void Set(RequestEntry e, EntryState state, string? note)
    {
        e.State = state;
        e.Note = note;
    }

    private static string StatusText(string status) => status switch
    {
        LimeStatus.NotAvailable => "marked Not Available in LimeDJ",
        LimeStatus.Deleted => "deleted in LimeDJ",
        _ => status,
    };

    private static string Describe(RequestEntry e) =>
        $"{e.SongName ?? e.Song}" + (string.IsNullOrWhiteSpace(e.Singer) ? "" : $" ({e.Singer})");

    public void LogMessage(DateTimeOffset now, string message) => Log(now, message);

    private void Log(DateTimeOffset now, string message)
    {
        store.Log(now, message);
        Logged?.Invoke(new LogLine(now, message));
    }
}
