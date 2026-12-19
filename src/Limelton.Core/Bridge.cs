namespace Limelton.Core;

public sealed record BridgeStatus(
    bool LimeDjOk,
    string LimeDjText,
    bool AbleSetOk,
    string AbleSetText,
    LimeShow? Show,
    IReadOnlyList<LimeShow> Shows,
    bool Paused,
    string? CurrentSong,
    string? NextSong,
    IReadOnlyList<RequestEntry> Entries,
    DateTimeOffset Now);

/// <summary>
/// The main loop: polls LimeDJ for requests and AbleSet for its setlist, and applies the engine's changes.
/// If either side is down, Limelton adds nothing and keeps retrying.
/// </summary>
public sealed class Bridge(
    IRequestSource? limeDj,
    IAbleSet ableSet,
    QueueEngine engine,
    LimeltonSettings settings,
    TimeProvider time)
{
    private static readonly TimeSpan Tick = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan ShowsInterval = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan ShowsRetry = TimeSpan.FromSeconds(15);
    /// <summary>How often every page of requests is read; other polls read only the newest page.</summary>
    private static readonly TimeSpan FullScanInterval = TimeSpan.FromSeconds(60);
    /// <summary>The same unexpected error is logged at most this often.</summary>
    private static readonly TimeSpan RepeatErrorInterval = TimeSpan.FromSeconds(60);
    private const int MaxWritesPerTick = 5;

    private readonly object _gate = new();
    private IReadOnlyList<LimeShow> _shows = [];
    private bool _showsLoaded;
    private DateTimeOffset _nextShows = DateTimeOffset.MinValue;
    private DateTimeOffset _nextRequests = DateTimeOffset.MinValue;
    private DateTimeOffset _nextFullScan = DateTimeOffset.MinValue;
    private bool _limeOk;
    private string _limeText = limeDj is null ? "No LimeDJ API key" : "Connecting...";
    private bool _ableOk;
    private string _ableText = "Connecting...";
    private SetlistSnapshot? _lastSetlist;
    private bool _paused;
    private string? _lastError;
    private DateTimeOffset _lastErrorLogged = DateTimeOffset.MinValue;

    public event Action<BridgeStatus>? StatusChanged;

    public bool Paused
    {
        get { lock (_gate) return _paused; }
        set { lock (_gate) _paused = value; Publish(); }
    }

    /// <summary>A show picked by hand. It stays picked for the rest of the show day, across restarts.</summary>
    public void SelectShow(string? showToken)
    {
        lock (_gate)
        {
            settings.ShowToken = showToken;
            settings.ShowPickedOn = ShowDay();
            engine.SelectShow(showToken, time.GetUtcNow());
            _nextRequests = _nextFullScan = DateTimeOffset.MinValue;
        }
        Publish();
    }

    public void Skip(string key) { lock (_gate) engine.Skip(key, time.GetUtcNow()); Publish(); }
    public void AddNow(string key) { lock (_gate) engine.AddNow(key); Publish(); }

    public async Task RunAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(Tick, time);
        do
        {
            try { await TickAsync(ct); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            catch (Exception ex) { LogError($"Unexpected error: {ex.Message}"); }
            Publish();
        } while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false));
    }

    public async Task TickAsync(CancellationToken ct)
    {
        // A LimeDJ problem must not stop AbleSet syncing (removals, playback tracking).
        try { await PollLimeDjAsync(ct); }
        finally { await SyncAbleSetAsync(ct); }
    }

    /// <summary>Logs an unexpected error, but the same one at most once a minute.</summary>
    private void LogError(string message)
    {
        var now = time.GetUtcNow();
        if (message == _lastError && now - _lastErrorLogged < RepeatErrorInterval) return;
        _lastError = message;
        _lastErrorLogged = now;
        lock (_gate) engine.LogMessage(now, message);
    }

    private async Task PollLimeDjAsync(CancellationToken ct)
    {
        if (limeDj is null) return;
        var now = time.GetUtcNow();
        try
        {
            if (now >= _nextShows)
            {
                // Until this succeeds, retry sooner than the normal interval.
                _nextShows = now + ShowsRetry;
                var shows = await limeDj.GetActiveShowsAsync(ct);
                _nextShows = now + ShowsInterval;
                _showsLoaded = true;
                lock (_gate)
                {
                    _shows = shows;
                    var before = engine.ShowToken;
                    engine.SelectShow(PickShow(shows), now);
                    if (engine.ShowToken != before) _nextFullScan = DateTimeOffset.MinValue;
                    settings.ShowToken = engine.ShowToken ?? settings.ShowToken;
                }
            }

            string? token;
            lock (_gate) token = engine.ShowToken;
            if (token is null)
            {
                if (!_showsLoaded) return; // keep showing the last error
                _limeOk = true;
                _limeText = _shows.Count == 0 ? "No active shows" : "Choose a show";
                return;
            }

            if (now < _nextRequests) return;
            _nextRequests = now + TimeSpan.FromSeconds(Math.Max(3, settings.LimeDjPollSeconds));
            // One call for the newest requests every poll; every page once a minute, for status
            // changes on older requests in a very busy show.
            var full = now >= _nextFullScan;
            var requests = await limeDj.GetRequestsAsync(token, full, ct);
            if (full) _nextFullScan = now + FullScanInterval;
            lock (_gate) engine.Ingest(requests, time.GetUtcNow());
            _limeOk = true;
            _limeText = "Connected";
        }
        catch (LimeDjException ex)
        {
            _limeOk = false;
            _limeText = ex.Message;
            if (ex.RetryAfter is { } retry) _nextRequests = _nextShows = retry;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            _limeOk = false;
            _limeText = "Can't reach LimeDJ";
        }
        catch (System.Text.Json.JsonException)
        {
            // E.g. a maintenance web page instead of data.
            _limeOk = false;
            _limeText = "LimeDJ sent an unexpected reply; retrying";
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            _limeOk = false;
            _limeText = $"LimeDJ error: {ex.Message}";
            LogError($"LimeDJ error: {ex.Message}");
        }
    }

    private async Task SyncAbleSetAsync(CancellationToken ct)
    {
        try
        {
            var setlist = await ableSet.GetSetlistAsync(ct);
            for (var writes = 0; ; writes++)
            {
                PlannedAction? action;
                lock (_gate)
                {
                    var now = time.GetUtcNow();
                    engine.ObservePlayback(setlist, now);
                    action = writes < MaxWritesPerTick ? engine.NextAction(setlist, now, _paused) : null;
                }
                if (action is null) break;

                try
                {
                    if (action.MetaMap.Count > 0) await ableSet.ApplyAsync(action.MetaMap, ct);
                    lock (_gate) engine.Complete(action, time.GetUtcNow());
                }
                catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
                {
                    // A timeout counts too, so a write AbleSet never answers ends up Failed, not retried forever.
                    var error = ex is TaskCanceledException ? "AbleSet didn't answer in time" : ex.Message;
                    lock (_gate) engine.Fail(action, error, time.GetUtcNow());
                    break;
                }
                setlist = await ableSet.GetSetlistAsync(ct);
            }
            _lastSetlist = setlist;
            _ableOk = true;
            _ableText = setlist.PlayheadHidden
                ? "Playing a song that's hidden in the setlist; requests wait until it ends"
                : setlist.SetlistName is { Length: > 0 } name ? $"Connected ({name})" : "Connected";
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or System.Text.Json.JsonException
                                   && !ct.IsCancellationRequested)
        {
            _ableOk = false;
            _ableText = "Can't reach AbleSet. Is it running and connected to Live?";
        }
    }

    /// <summary>The show "day" runs 6 AM to 6 AM, so a gig past midnight doesn't jump to tomorrow's show mid-set.</summary>
    private DateOnly ShowDay() => DateOnly.FromDateTime(time.GetLocalNow().DateTime.AddHours(-6));

    /// <summary>
    /// Once per show day, switch to the show dated today if there is exactly one, so a gig needs no
    /// operator. After that the day's choice sticks, including a show picked by hand, even across restarts.
    /// </summary>
    private string? PickShow(IReadOnlyList<LimeShow> shows)
    {
        var today = ShowDay();
        if (settings.ShowPickedOn != today)
        {
            settings.ShowPickedOn = today;
            var todays = shows.Where(s => s.Date == today).ToList();
            if (todays.Count == 1) return todays[0].Token;
        }
        if (!string.IsNullOrEmpty(settings.ShowToken))
            return shows.Any(s => s.Token == settings.ShowToken) ? settings.ShowToken : null;
        return null;
    }

    private void Publish()
    {
        BridgeStatus status;
        lock (_gate)
        {
            var setlist = _lastSetlist;
            string? current = null, next = null;
            if (setlist is not null)
            {
                var i = setlist.PlayheadIndex;
                // On a Stop cue, show the song it belongs to rather than "Stop".
                current = (i >= 0 ? setlist.Visible[i] : setlist.Active)?.Name.TrimEnd('*').Trim();
                if (!setlist.PlayheadHidden && i + 1 < setlist.Visible.Count) next = setlist.Visible[i + 1].Name.TrimEnd('*').Trim();
            }
            var show = _shows.FirstOrDefault(s => s.Token == engine.ShowToken);
            var limeText = engine.ShowToken is not null && show is null && _limeOk ? "Show is not active in LimeDJ" : _limeText;
            status = new BridgeStatus(_limeOk, limeText, _ableOk, _ableText, show, _shows, _paused,
                current, next, engine.Entries, time.GetUtcNow());
        }
        StatusChanged?.Invoke(status);
    }
}
