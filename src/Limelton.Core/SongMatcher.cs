using System.Globalization;
using System.Text;

namespace Limelton.Core;

public sealed record MatchResult(AbleSong? Song, string? Reason)
{
    public bool IsMatch => Song is not null;
}

/// <summary>
/// Matches a LimeDJ request ("Artist - Title") to an AbleSet song.
/// Matching is exact after normalizing case, punctuation and AbleSet's trailing '*' markers,
/// so a request only plays if the title is unambiguous.
/// </summary>
public sealed class SongMatcher
{
    private readonly Dictionary<string, AbleSong?> _byKey = new(); // null value = ambiguous
    private readonly Dictionary<string, string> _aliases = new();  // normalized request text -> normalized AbleSet name

    public SongMatcher(IEnumerable<AbleSong> songs, IReadOnlyDictionary<string, string>? aliases = null)
    {
        foreach (var song in songs.Where(s => s.IsSong))
        {
            var key = Normalize(song.Name);
            if (key.Length == 0) continue;
            _byKey[key] = _byKey.ContainsKey(key) ? null : song;
        }

        if (aliases is not null)
            foreach (var (from, to) in aliases)
                _aliases[Normalize(from)] = Normalize(to);
    }

    public MatchResult Match(string requestSong)
    {
        foreach (var candidate in Candidates(requestSong))
        {
            var key = Normalize(candidate);
            if (_aliases.TryGetValue(key, out var aliased)) key = aliased;
            if (!_byKey.TryGetValue(key, out var song)) continue;
            return song is null
                ? new MatchResult(null, $"\"{candidate.Trim()}\" matches more than one AbleSet song")
                : new MatchResult(song, null);
        }
        return new MatchResult(null, "no AbleSet song with that title");
    }

    /// <summary>The whole text, then the part after each " - " (LimeDJ sends "Artist - Title").</summary>
    private static IEnumerable<string> Candidates(string text)
    {
        yield return text;
        var index = text.IndexOf(" - ", StringComparison.Ordinal);
        while (index >= 0)
        {
            yield return text[(index + 3)..];
            index = text.IndexOf(" - ", index + 3, StringComparison.Ordinal);
        }
    }

    /// <summary>Lowercase letters and digits only; '&amp;' becomes "and"; accents removed.</summary>
    public static string Normalize(string text)
    {
        var decomposed = text.Trim().TrimEnd('*').Replace("&", " and ").Normalize(NormalizationForm.FormD);
        var sb = new StringBuilder(decomposed.Length);
        foreach (var c in decomposed)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(c) == UnicodeCategory.NonSpacingMark) continue;
            if (char.IsLetterOrDigit(c)) sb.Append(char.ToLowerInvariant(c));
        }
        return sb.ToString();
    }
}
