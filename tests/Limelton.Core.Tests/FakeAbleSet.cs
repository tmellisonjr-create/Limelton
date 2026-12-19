using System.Text.Json;
using Limelton.Core;

namespace Limelton.Core.Tests;

/// <summary>
/// An in-memory AbleSet that applies setCueMeta the way the real one did in testing:
/// listed songs get the given order and skipped flag; songs left out keep theirs.
/// </summary>
public sealed class FakeAbleSet : IAbleSet
{
    private readonly Dictionary<string, AbleSong> _byMetaId;
    private readonly List<AbleSong> _songs;

    public FakeAbleSet(SetlistSnapshot initial)
    {
        _songs = initial.Songs.ToList();
        _byMetaId = _songs.ToDictionary(s => s.MetaId);
        ActiveCueId = initial.ActiveCueId;
    }

    public string? ActiveCueId { get; set; }
    public int Writes { get; private set; }
    public bool FailWrites { get; set; }
    /// <summary>Writes time out (HttpClient throws TaskCanceledException).</summary>
    public bool HangWrites { get; set; }
    /// <summary>Called just before a write is applied, to simulate a change made in AbleSet at the same moment.</summary>
    public Action? BeforeWrite { get; set; }

    public static FakeAbleSet FromBackup() => new(Fixtures.MasterSetlist());

    public SetlistSnapshot Snapshot => new(_songs.ToList(), ActiveCueId, "Master Setlist");

    public Task<SetlistSnapshot> GetSetlistAsync(CancellationToken ct) => Task.FromResult(Snapshot);

    public Task ApplyAsync(IReadOnlyList<MetaEntry> metaMap, CancellationToken ct)
    {
        if (FailWrites) throw new HttpRequestException("AbleSet said no");
        if (HangWrites) throw new TaskCanceledException("timed out");
        BeforeWrite?.Invoke();
        Writes++;
        foreach (var e in metaMap)
        {
            var song = _byMetaId[e.Id];
            var updated = song with { Order = e.Order, Skipped = e.Skipped ?? song.Skipped };
            _byMetaId[e.Id] = updated;
            _songs[_songs.IndexOf(song)] = updated;
        }
        return Task.CompletedTask;
    }

    /// <summary>Hides every song: a karaoke-style empty setlist with only the given songs visible.</summary>
    public void ShowOnly(params string[] names)
    {
        for (var i = 0; i < _songs.Count; i++)
        {
            var s = _songs[i];
            var index = Array.FindIndex(names, n => n == s.Name.TrimEnd('*'));
            var updated = s with { Skipped = index < 0, Order = index < 0 ? s.Order : index };
            _byMetaId[s.MetaId] = updated;
            _songs[i] = updated;
        }
    }

    public string CueOf(string name) => _songs.First(s => s.IsSong && s.Name.TrimEnd('*') == name).CueId;

    public void Play(string name) => ActiveCueId = CueOf(name);

    /// <summary>
    /// AbleSet's setlist editor: it loads the setlist when opened and, on ✓, writes back the whole order
    /// it loaded (plus the user's own edits), undoing anything changed in between.
    /// </summary>
    public void EditorSave(SetlistSnapshot loaded)
    {
        var visible = loaded.Visible.Select(s => s.MetaId).ToList();
        var map = loaded.Songs.Select(s => visible.IndexOf(s.MetaId) is var i and >= 0
            ? new MetaEntry(s.Time, s.MetaId, false, i)
            : new MetaEntry(s.Time, s.MetaId, true, (int)(s.Order ?? 0))).ToList();
        ApplyAsync(map, CancellationToken.None);
    }

    /// <summary>The playhead rests on the first marker cue (Stop/End) after the named song.</summary>
    public void StopAfter(string name)
    {
        var song = _songs.First(s => s.CueId == CueOf(name));
        ActiveCueId = _songs.Where(s => s.Name == "Stop" && s.Time > song.Time).MinBy(s => s.Time)!.CueId;
    }

    /// <summary>Moves a song in the Live set: its cue id (start time) changes, its AbleSet id doesn't.</summary>
    public void MoveInLive(string name, double newTime)
    {
        var song = _songs.First(s => s.CueId == CueOf(name));
        var moved = song with { Time = newTime, CueId = newTime.ToString(System.Globalization.CultureInfo.InvariantCulture) };
        _byMetaId[song.MetaId] = moved;
        _songs[_songs.IndexOf(song)] = moved;
    }

    public void Hide(string name)
    {
        var song = _songs.First(s => s.CueId == CueOf(name));
        var hidden = song with { Skipped = true };
        _byMetaId[song.MetaId] = hidden;
        _songs[_songs.IndexOf(song)] = hidden;
    }

    public IReadOnlyList<string> VisibleNames => Snapshot.Visible.Select(s => s.Name.TrimEnd('*')).ToList();

    /// <summary>The visible songs after the current one.</summary>
    public IReadOnlyList<string> Upcoming(int count)
    {
        var snap = Snapshot;
        var i = snap.VisibleIndexOf(snap.ActiveCueId);
        return snap.Visible.Skip(i + 1).Take(count).Select(s => s.Name.TrimEnd('*')).ToList();
    }
}

public static class Fixtures
{
    public static SetlistSnapshot MasterSetlist()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Fixtures", "master-setlist.json");
        using var doc = JsonDocument.Parse(File.ReadAllText(path));
        return AbleSetClient.Parse(doc.RootElement);
    }
}

public sealed class FakeTime(DateTimeOffset start, TimeZoneInfo? zone = null) : TimeProvider
{
    private DateTimeOffset _now = start;
    public override TimeZoneInfo LocalTimeZone => zone ?? base.LocalTimeZone;
    public override DateTimeOffset GetUtcNow() => _now;
    public void Advance(TimeSpan by) => _now += by;
}
