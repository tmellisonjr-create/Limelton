using Limelton.Core;

namespace Limelton.Core.Tests;

public sealed class MatcherAndPlannerTests
{
    private readonly SetlistSnapshot _master = Fixtures.MasterSetlist();

    [Theory]
    [InlineData("The Cranberries - Zombie", "Zombie")]
    [InlineData("Matchbox Twenty - 3 AM", "3 AM*")]
    [InlineData("Fountains of Wayne - Stacy's Mom", "Stacys Mom")]
    [InlineData("Joan Jett & the Blackhearts - I Love Rock And Roll", "I Love Rock And Roll")]
    [InlineData("Queen - Fat Bottom Girls (Radio Edit)", "Fat Bottom Girls (Radio Edit)*")]
    [InlineData("zombie", "Zombie")]
    public void Matches_LimeDJ_text_to_AbleSet_songs(string request, string expected)
    {
        var result = new SongMatcher(_master.Songs).Match(request);
        Assert.Equal(expected, result.Song?.Name);
    }

    [Fact]
    public void Ambiguous_and_unknown_titles_do_not_match()
    {
        var matcher = new SongMatcher(_master.Songs);
        Assert.False(matcher.Match("Spice Girls - Stop").IsMatch); // many "Stop" cues in the project
        Assert.False(matcher.Match("Rick Astley - Never Gonna Give You Up").IsMatch);
    }

    [Fact]
    public void Aliases_map_other_titles()
    {
        var matcher = new SongMatcher(_master.Songs, new Dictionary<string, string> { ["Fat Bottom Girls"] = "Fat Bottom Girls (Radio Edit)" });
        Assert.Equal("Fat Bottom Girls (Radio Edit)*", matcher.Match("Queen - Fat Bottom Girls").Song?.Name);
    }

    [Fact]
    public void Parses_the_real_setlist_backup()
    {
        Assert.Equal(124, _master.Visible.Count);
        Assert.Equal("Crazy Fingers", _master.Active?.Name);
        Assert.Equal("Crazy Fingers", _master.Visible[^1].Name); // no order: sorts last
    }

    [Fact]
    public void MoveAfter_puts_the_song_right_after_the_given_one()
    {
        var zombie = _master.Visible.First(s => s.Name == "Zombie");
        var able = new FakeAbleSet(_master);
        able.ApplyAsync(SetlistPlanner.MoveAfter(_master, zombie.CueId, _master.ActiveCueId), CancellationToken.None);

        var visible = able.VisibleNames;
        Assert.Equal(124, visible.Count);
        Assert.Equal(["Crazy Fingers", "Zombie"], visible.TakeLast(2)); // Crazy Fingers is last, so Zombie is after it
    }

    [Fact]
    public void Hide_leaves_the_song_out_of_the_visible_order()
    {
        var zombie = _master.Visible.First(s => s.Name == "Zombie");
        var able = new FakeAbleSet(_master);
        able.ApplyAsync(SetlistPlanner.Hide(_master, zombie.CueId), CancellationToken.None);

        Assert.Equal(123, able.VisibleNames.Count);
        Assert.DoesNotContain("Zombie", able.VisibleNames);
    }

    [Fact]
    public void A_write_lists_only_the_songs_that_change()
    {
        var able = new FakeAbleSet(_master);
        var first = able.Snapshot;
        // Normalize the order once (the backup has a song without an order).
        able.ApplyAsync(SetlistPlanner.MoveAfter(first, first.Visible[^1].CueId, first.Visible[^2].CueId), CancellationToken.None);

        var snap = able.Snapshot;
        var map = SetlistPlanner.MoveAfter(snap, snap.Visible[10].CueId, snap.Visible[12].CueId);

        // Songs 10, 11 and 12 swap places; the other 121 aren't sent, so edits to them in AbleSet survive.
        Assert.Equal(3, map.Count);
        Assert.Equal([snap.Visible[11].MetaId, snap.Visible[12].MetaId, snap.Visible[10].MetaId], map.Select(m => m.Id));
    }
}
