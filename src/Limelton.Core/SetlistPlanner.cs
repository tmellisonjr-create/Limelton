namespace Limelton.Core;

/// <summary>
/// Builds the metaMap for AbleSet's setCueMeta call. Pure functions, so they can be tested
/// against real setlist snapshots.
/// The map lists the visible setlist in order; songs left out keep their current state.
/// </summary>
public static class SetlistPlanner
{
    /// <summary>
    /// Moves (or un-hides) <paramref name="cueId"/> so it plays right after <paramref name="afterCueId"/>.
    /// If <paramref name="afterCueId"/> is null or not in the visible setlist, the song goes first.
    /// </summary>
    public static IReadOnlyList<MetaEntry> MoveAfter(SetlistSnapshot setlist, string cueId, string? afterCueId)
    {
        var target = setlist.Find(cueId) ?? throw new ArgumentException($"Cue {cueId} is not in the setlist.", nameof(cueId));
        var list = setlist.Visible.Where(s => s.CueId != cueId).ToList();
        var afterIndex = afterCueId is null ? -1 : list.FindIndex(s => s.CueId == afterCueId);
        list.Insert(afterIndex + 1, target);
        return ToMap(list, shown: cueId);
    }

    /// <summary>Takes <paramref name="cueId"/> out of the visible setlist.</summary>
    public static IReadOnlyList<MetaEntry> Hide(SetlistSnapshot setlist, string cueId)
    {
        var target = setlist.Find(cueId) ?? throw new ArgumentException($"Cue {cueId} is not in the setlist.", nameof(cueId));
        var list = setlist.Visible.Where(s => s.CueId != cueId).ToList();
        var map = ToMap(list, shown: null).ToList();
        map.Add(new MetaEntry(target.Time, target.MetaId, true, list.Count));
        return map;
    }

    /// <summary>
    /// Only songs whose order or hidden flag actually changes are listed (songs left out keep theirs), so
    /// a change made in AbleSet at the same moment to other songs isn't overwritten.
    /// </summary>
    private static IReadOnlyList<MetaEntry> ToMap(List<AbleSong> ordered, string? shown)
    {
        var map = new List<MetaEntry>();
        for (var i = 0; i < ordered.Count; i++)
        {
            var s = ordered[i];
            var unhide = s.CueId == shown && s.Skipped == true;
            if (!unhide && s.Order == i) continue;
            map.Add(new MetaEntry(s.Time, s.MetaId, unhide ? false : s.Skipped, i));
        }
        return map;
    }
}
