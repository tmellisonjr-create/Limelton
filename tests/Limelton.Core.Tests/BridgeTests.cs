using Limelton.Core;

namespace Limelton.Core.Tests;

public sealed class FakeLimeDj : IRequestSource
{
    public const string Token = "test-show";
    public List<LimeRequest> Requests { get; } = new();
    public bool Down { get; set; }
    public List<LimeShow> Shows { get; } = [new LimeShow(Token, "Test show", "Venue", "Active", "", null)];

    public Task<IReadOnlyList<LimeShow>> GetActiveShowsAsync(CancellationToken ct) => Down
        ? throw new HttpRequestException("down")
        : Task.FromResult<IReadOnlyList<LimeShow>>(Shows.ToList());

    /// <summary>Answers with a web page instead of JSON, like a maintenance page.</summary>
    public bool Garbage { get; set; }
    /// <summary>Throws an error nobody expected, on every call.</summary>
    public bool Broken { get; set; }
    public int Calls { get; private set; }
    public int FullScans { get; private set; }

    public Task<IReadOnlyList<LimeRequest>> GetRequestsAsync(string showToken, bool allPages, CancellationToken ct)
    {
        if (Down) throw new HttpRequestException("down");
        if (Garbage) throw new System.Text.Json.JsonException("'<' is an invalid start of a value.");
        if (Broken) throw new InvalidOperationException("something odd");
        Calls++;
        if (allPages) FullScans++;
        return Task.FromResult<IReadOnlyList<LimeRequest>>(Requests.ToList());
    }

    public LimeRequest Add(string song, string singer, DateTimeOffset at)
    {
        var r = new LimeRequest(Token, song, singer, LimeStatus.Requested, at, 0);
        Requests.Add(r);
        return r;
    }

    public void SetStatus(LimeRequest r, string status)
    {
        var i = Requests.FindIndex(x => x.Key == r.Key);
        Requests[i] = Requests[i] with { Status = status };
    }
}

/// <summary>End-to-end: fake LimeDJ → Bridge → QueueEngine → fake AbleSet.</summary>
public sealed class BridgeTests : IDisposable
{
    private static readonly DateTimeOffset Start = new(2026, 12, 15, 20, 0, 0, TimeSpan.Zero);

    private readonly FakeTime _time = new(Start);
    private readonly FakeLimeDj _lime = new();
    private readonly FakeAbleSet _able = FakeAbleSet.FromBackup();
    private readonly SqliteStore _store = SqliteStore.InMemory();
    private readonly LimeltonSettings _settings = new() { ShowToken = FakeLimeDj.Token, LimeDjPollSeconds = 5 };
    private QueueEngine _engine;
    private Bridge _bridge;

    public BridgeTests()
    {
        // Karaoke-style setlist: only the current song is visible.
        _able.ShowOnly("Crazy Fingers");
        _able.Play("Crazy Fingers");
        (_engine, _bridge) = NewBridge();
    }

    public void Dispose() => _store.Dispose();

    private (QueueEngine, Bridge) NewBridge()
    {
        var engine = new QueueEngine(_settings.ToEngineOptions(), _store);
        return (engine, new Bridge(_lime, _able, engine, _settings, _time));
    }

    /// <summary>Lets time pass in 5-second ticks, like the real loop (which ticks every second).</summary>
    private async Task Wait(int seconds)
    {
        for (var t = 0; t < seconds; t += 5)
        {
            _time.Advance(TimeSpan.FromSeconds(5));
            await _bridge.TickAsync(CancellationToken.None);
        }
    }

    private LimeRequest Request(string song, string singer) => _lime.Add(song, singer, _time.GetUtcNow());

    private RequestEntry Entry(LimeRequest r) => _engine.Entries.Single(e => e.Key == r.Key);

    private DateOnly LocalToday => DateOnly.FromDateTime(_time.GetLocalNow().DateTime.AddHours(-6));

    [Fact]
    public async Task A_gig_past_midnight_does_not_jump_to_the_next_days_show()
    {
        var late = new FakeTime(new DateTimeOffset(2026, 12, 18, 23, 50, 0, TimeSpan.Zero), TimeZoneInfo.Utc);
        var lime = new FakeLimeDj();
        lime.Shows.Add(new LimeShow("dec18", "Fri gig", "V", "Active", "", new DateOnly(2026, 12, 18)));
        lime.Shows.Add(new LimeShow("dec19", "Sat gig", "V", "Active", "", new DateOnly(2026, 12, 19)));
        var settings = new LimeltonSettings { LimeDjPollSeconds = 5 };
        var engine = new QueueEngine(settings.ToEngineOptions(), _store);
        var bridge = new Bridge(lime, _able, engine, settings, late);

        await bridge.TickAsync(CancellationToken.None);
        Assert.Equal("dec18", engine.ShowToken);

        late.Advance(TimeSpan.FromMinutes(30)); // 00:20 on Dec 19
        await bridge.TickAsync(CancellationToken.None);
        Assert.Equal("dec18", engine.ShowToken);
    }

    [Fact]
    public async Task On_a_show_day_todays_show_replaces_the_one_saved_from_testing()
    {
        _lime.Shows.Add(new LimeShow("gig", "Tonight's gig", "Venue", "Active", "", LocalToday));

        await Wait(5);

        Assert.Equal("gig", _engine.ShowToken);
        Assert.Equal("gig", _settings.ShowToken);
    }

    [Fact]
    public async Task A_show_picked_by_hand_on_the_day_sticks()
    {
        _lime.Shows.Add(new LimeShow("gig", "Tonight's gig", "Venue", "Active", "", LocalToday));
        await Wait(5);

        _bridge.SelectShow(FakeLimeDj.Token);
        await Wait(130); // two show-list refreshes

        Assert.Equal(FakeLimeDj.Token, _engine.ShowToken);
    }

    [Fact]
    public async Task Request_is_added_after_the_veto_window_not_before()
    {
        var r = Request("The Cranberries - Zombie", "Test 1");

        await Wait(20);
        Assert.Equal(EntryState.Waiting, Entry(r).State);
        Assert.Empty(_able.Upcoming(5));

        await Wait(15);
        Assert.Equal(EntryState.Added, Entry(r).State);
        Assert.Equal(["Zombie"], _able.Upcoming(5));
    }

    [Fact]
    public async Task Requests_play_in_the_order_they_came_in()
    {
        Request("The Cranberries - Zombie", "A");
        await Wait(5);
        Request("Oasis - Wonderwall", "B");
        await Wait(5);
        Request("Chris Isaak - Wicked Game", "C");
        await Wait(45);

        Assert.Equal(["Zombie", "Wonderwall", "Wicked Game"], _able.Upcoming(5));
    }

    [Fact]
    public async Task Veto_during_the_window_means_it_is_never_added()
    {
        var r = Request("Radiohead - Creep", "Test4");
        await Wait(10);
        _lime.SetStatus(r, LimeStatus.NotAvailable);
        await Wait(40);

        Assert.Equal(EntryState.Vetoed, Entry(r).State);
        Assert.Empty(_able.Upcoming(5));
        Assert.Equal(0, _able.Writes);
    }

    [Fact]
    public async Task Veto_after_adding_takes_a_hidden_song_back_out()
    {
        var r = Request("Natalie Imbruglia - Torn", "Test5");
        await Wait(35);
        Assert.Equal(["Torn"], _able.Upcoming(5));

        _lime.SetStatus(r, LimeStatus.Deleted);
        await Wait(5);

        Assert.Equal(EntryState.Removed, Entry(r).State);
        Assert.Empty(_able.Upcoming(5));
    }

    [Fact]
    public async Task Veto_after_adding_puts_a_visible_song_back_where_it_was()
    {
        // Full Master Setlist: every song is visible, so "adding" moves it.
        var able = FakeAbleSet.FromBackup();
        able.Play("Crazy Fingers");
        var before = able.VisibleNames;
        var engine = new QueueEngine(_settings.ToEngineOptions(), _store);
        _bridge = new Bridge(_lime, able, engine, _settings, _time);
        _engine = engine;

        var r = Request("The Cranberries - Zombie", "Test 1");
        await Wait(35);
        Assert.Equal("Zombie", able.Upcoming(1).Single());

        _lime.SetStatus(r, LimeStatus.NotAvailable);
        await Wait(5);

        Assert.Equal(EntryState.Removed, Entry(r).State);
        Assert.Equal(before, able.VisibleNames);
    }

    [Fact]
    public async Task Repeat_request_waits_until_the_first_one_has_played()
    {
        var first = Request("The Cranberries - Zombie", "Test 1");
        await Wait(5);
        var second = Request("The Cranberries - Zombie", "Test6");
        await Wait(5);
        var other = Request("Oasis - Wonderwall", "Test 2");
        await Wait(40);

        Assert.Equal(EntryState.Added, Entry(first).State);
        Assert.Equal(EntryState.Held, Entry(second).State);
        Assert.Equal(EntryState.Added, Entry(other).State);
        Assert.Equal(["Zombie", "Wonderwall"], _able.Upcoming(5));

        _able.Play("Zombie");
        await Wait(5);
        Assert.Equal(EntryState.Playing, Entry(first).State);
        Assert.Equal(EntryState.Held, Entry(second).State);

        _able.Play("Wonderwall");
        await Wait(5);
        Assert.Equal(EntryState.Done, Entry(first).State);
        Assert.Equal(EntryState.Added, Entry(second).State);
        Assert.Equal(["Zombie"], _able.Upcoming(5));
    }

    [Fact]
    public async Task Request_for_the_song_playing_now_waits_until_it_ends()
    {
        var r = Request("Grateful Dead - Crazy Fingers", "Test7");
        await Wait(35);
        Assert.Equal(EntryState.Held, Entry(r).State);

        // The band moves on to another song; now the request can be queued.
        var next = Request("Oasis - Wonderwall", "Test8");
        await Wait(35);
        _able.Play("Wonderwall");
        await Wait(5);

        Assert.Equal(EntryState.Added, Entry(r).State);
        Assert.Equal(["Crazy Fingers"], _able.Upcoming(5));
        Assert.Equal(EntryState.Playing, Entry(next).State);
    }

    [Fact]
    public async Task Paused_adds_nothing_until_resumed()
    {
        _bridge.Paused = true;
        var r = Request("The Cranberries - Zombie", "Test 1");
        await Wait(60);
        Assert.Equal(EntryState.Waiting, Entry(r).State);
        Assert.Equal(0, _able.Writes);

        _bridge.Paused = false;
        await Wait(5);
        Assert.Equal(EntryState.Added, Entry(r).State);
    }

    [Fact]
    public async Task Restart_does_not_add_a_request_twice()
    {
        Request("The Cranberries - Zombie", "Test 1");
        await Wait(35);
        Assert.Equal(1, _able.Writes);

        (_engine, _bridge) = NewBridge(); // same database, fresh app
        await Wait(60);

        Assert.Equal(1, _able.Writes);
        Assert.Equal(["Zombie"], _able.Upcoming(5));
    }

    [Fact]
    public async Task Old_and_already_played_requests_are_ignored()
    {
        var old = _lime.Add("The Cranberries - Zombie", "Yesterday", Start.AddHours(-13));
        var played = Request("Oasis - Wonderwall", "Done");
        _lime.SetStatus(played, LimeStatus.Played);
        await Wait(60);

        Assert.Equal(EntryState.Ignored, Entry(old).State);
        Assert.Equal(EntryState.Ignored, Entry(played).State);
        Assert.Equal(0, _able.Writes);
    }

    [Fact]
    public async Task Unknown_song_is_unmatched_and_does_not_block_others()
    {
        var unknown = Request("Rick Astley - Never Gonna Give You Up", "Test9");
        var known = Request("Oasis - Wonderwall", "Test 2");
        await Wait(35);

        Assert.Equal(EntryState.Unmatched, Entry(unknown).State);
        Assert.Equal(EntryState.Added, Entry(known).State);
    }

    [Fact]
    public async Task AbleSet_refusing_writes_gives_up_after_three_tries()
    {
        _able.FailWrites = true;
        var r = Request("The Cranberries - Zombie", "Test 1");
        await Wait(60);

        Assert.Equal(EntryState.Failed, Entry(r).State);
    }

    [Fact]
    public async Task LimeDJ_outage_adds_nothing_and_recovers()
    {
        _lime.Down = true;
        Request("The Cranberries - Zombie", "Test 1");
        await Wait(60);
        Assert.Equal(0, _able.Writes);

        _lime.Down = false;
        await Wait(95); // shows list refreshes every 60 s, then the 30 s window
        Assert.Equal(["Zombie"], _able.Upcoming(5));
    }

    [Fact]
    public async Task Add_now_skips_the_rest_of_the_window()
    {
        var r = Request("The Cranberries - Zombie", "Test 1");
        await Wait(5);
        _bridge.AddNow(r.Key);
        await Wait(5);

        Assert.Equal(EntryState.Added, Entry(r).State);
    }

    // ---------------------------------------------------------------- review fixes (2026-12-15)

    private BridgeStatus Status()
    {
        BridgeStatus? status = null;
        void Capture(BridgeStatus s) => status = s;
        _bridge.StatusChanged += Capture;
        _bridge.Paused = _bridge.Paused; // publishes
        _bridge.StatusChanged -= Capture;
        return status!;
    }

    [Fact]
    public async Task Polling_reads_one_page_and_every_page_only_once_a_minute()
    {
        await Wait(120);

        // A poll every 5 s is 24 calls in 2 minutes; only 2 or 3 of them read every page.
        Assert.InRange(_lime.Calls, 22, 25);
        Assert.InRange(_lime.FullScans, 2, 3);
    }

    [Fact]
    public async Task Undoing_a_veto_in_LimeDJ_adds_the_request_after_all()
    {
        var r = Request("The Cranberries - Zombie", "Test 1");
        await Wait(10);
        _lime.SetStatus(r, LimeStatus.NotAvailable);
        await Wait(10);
        Assert.Equal(EntryState.Vetoed, Entry(r).State);

        _lime.SetStatus(r, LimeStatus.Requested);
        await Wait(10);
        Assert.Equal(EntryState.Added, Entry(r).State);
        Assert.Equal(["Zombie"], _able.Upcoming(5));
    }

    [Fact]
    public async Task Undoing_a_veto_after_it_was_taken_out_puts_it_back()
    {
        var r = Request("The Cranberries - Zombie", "Test 1");
        await Wait(35);
        _lime.SetStatus(r, LimeStatus.Deleted);
        await Wait(10);
        Assert.Empty(_able.Upcoming(5));

        _lime.SetStatus(r, LimeStatus.Requested);
        await Wait(10);
        Assert.Equal(["Zombie"], _able.Upcoming(5));
    }

    [Fact]
    public async Task Playhead_on_a_stop_cue_queues_after_the_song_it_belongs_to()
    {
        _able.ShowOnly("Amber");
        _able.StopAfter("Amber"); // the song ended; the playhead rests on its Stop cue
        var r = Request("The Cranberries - Zombie", "Test 1");
        await Wait(35);

        Assert.Equal(EntryState.Added, Entry(r).State);
        Assert.Equal(["Amber", "Zombie"], _able.VisibleNames);
    }

    [Fact]
    public async Task A_hidden_song_playing_holds_requests_instead_of_losing_them()
    {
        _able.Play("Wicked Game"); // hidden in the karaoke setlist
        var r = Request("The Cranberries - Zombie", "Test 1");
        await Wait(60);
        Assert.Equal(EntryState.Waiting, Entry(r).State);
        Assert.Equal(0, _able.Writes);

        _able.Play("Crazy Fingers");
        await Wait(5);
        Assert.Equal(EntryState.Added, Entry(r).State);
        Assert.Equal(["Zombie"], _able.Upcoming(5));
    }

    [Fact]
    public async Task LimeDJ_sending_garbage_shows_an_error_and_AbleSet_keeps_syncing()
    {
        var r = Request("The Cranberries - Zombie", "Test 1");
        await Wait(35);
        _lime.Garbage = true;
        _able.Play("Zombie");
        await Wait(10);

        var status = Status();
        Assert.False(status.LimeDjOk);
        Assert.Contains("unexpected reply", status.LimeDjText);
        Assert.Equal(EntryState.Playing, Entry(r).State); // playback tracking kept going
    }

    [Fact]
    public async Task AbleSet_write_timeouts_give_up_after_three_tries()
    {
        _able.HangWrites = true;
        var r = Request("The Cranberries - Zombie", "Test 1");
        await Wait(60);

        Assert.Equal(EntryState.Failed, Entry(r).State);
        Assert.Contains("didn't answer", Entry(r).Note);
    }

    [Fact]
    public async Task A_show_picked_by_hand_survives_a_restart_on_the_day()
    {
        _lime.Shows.Add(new LimeShow("gig", "Tonight's gig", "Venue", "Active", "", LocalToday));
        await Wait(5);
        _bridge.SelectShow(FakeLimeDj.Token);

        (_engine, _bridge) = NewBridge(); // Save in Settings, or restarting Limelton
        await Wait(5);

        Assert.Equal(FakeLimeDj.Token, _engine.ShowToken);
    }

    [Fact]
    public async Task A_repeating_error_is_logged_once_a_minute_not_every_poll()
    {
        _lime.Broken = true;
        for (var i = 0; i < 24; i++) // 2 minutes, through the real loop's error handling
        {
            _time.Advance(TimeSpan.FromSeconds(5));
            try { await _bridge.TickAsync(CancellationToken.None); } catch (InvalidOperationException) { }
        }

        var lines = _store.RecentLog(500).Count(l => l.Message.Contains("something odd"));
        Assert.InRange(lines, 1, 3);
    }

    [Fact]
    public async Task Moving_a_song_in_the_Live_set_keeps_its_requests()
    {
        _able.ShowOnly("Crazy Fingers");
        var r = Request("The Cranberries - Zombie", "Test 1");
        await Wait(35);
        Assert.Equal(EntryState.Added, Entry(r).State);

        _able.MoveInLive("Zombie", 99999);
        await Wait(5);
        Assert.Equal(EntryState.Added, Entry(r).State); // not "taken out"
        Assert.Equal("99999", Entry(r).CueId);

        _able.ActiveCueId = "99999";
        await Wait(5);
        Assert.Equal(EntryState.Playing, Entry(r).State);
    }

    // ---------------------------------------------------------------- band feedback on 0.9.1 (2026-12-16)

    /// <summary>Every song visible, like the Master Setlist the band tested with.</summary>
    private void ShowEverySong() =>
        _able.ShowOnly(Fixtures.MasterSetlist().Visible.Select(s => s.Name.TrimEnd('*')).ToArray());

    [Fact]
    public async Task A_request_undone_by_the_setlist_editor_is_added_again()
    {
        ShowEverySong();
        var editorLoaded = _able.Snapshot; // someone opens AbleSet's setlist editor
        var r = Request("The Killers - Mr. Brightside", "Singer");
        await Wait(35);
        Assert.Equal(["Mr. Brightside"], _able.Upcoming(5));

        _able.EditorSave(editorLoaded); // ...and clicks ✓, putting Mr. Brightside back where it was
        await Wait(5);

        Assert.Equal(EntryState.Added, Entry(r).State);
        Assert.Equal(["Mr. Brightside"], _able.Upcoming(5));
    }

    [Fact]
    public async Task A_request_added_again_keeps_its_first_in_first_out_place()
    {
        ShowEverySong();
        _able.Play("Amber");
        var editorLoaded = _able.Snapshot;
        var first = Request("Matchbox Twenty - 3 AM", "One");     // 3 AM is just before Amber
        await Wait(1);
        var second = Request("The Cranberries - Zombie", "Two");  // Zombie is far after it
        await Wait(35);
        Assert.Equal(["3 AM", "Zombie"], _able.Upcoming(2));

        _able.EditorSave(editorLoaded); // 3 AM goes back behind Amber; Zombie back to its old spot, still ahead
        await Wait(5);

        Assert.Equal(EntryState.Added, Entry(first).State);
        Assert.Equal(EntryState.Added, Entry(second).State);
        Assert.Equal("3 AM", _able.Upcoming(1)[0]); // still before Zombie, not after it
    }

    [Fact]
    public async Task A_request_the_band_jumps_past_is_marked_skipped()
    {
        ShowEverySong();
        _able.Play("Amber");
        var r = Request("The Cranberries - Zombie", "Test 1");
        await Wait(35);
        var upcoming = _able.Upcoming(2);
        Assert.Equal("Zombie", upcoming[0]);

        _able.Play(upcoming[1]); // the band jumps over it
        await Wait(5);

        Assert.Equal(EntryState.Done, Entry(r).State);
        Assert.Equal("skipped past in AbleSet", Entry(r).Note);
    }

    [Fact]
    public async Task An_apostrophe_in_a_title_matches_the_song()
    {
        var r = Request("Marvin Gaye - Let's Get It On", "Singer");
        await Wait(35);

        Assert.Equal(EntryState.Added, Entry(r).State);
    }
}
