using Microsoft.Data.Sqlite;

namespace Limelton.Core;

/// <summary>Keeps every request and the activity log, so a restart never adds a request twice.</summary>
public sealed class SqliteStore : IEntryStore, IDisposable
{
    private readonly SqliteConnection _db;

    public SqliteStore(string path)
    {
        _db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path }.ToString());
        _db.Open();
        Exec("""
            PRAGMA journal_mode = WAL;
            CREATE TABLE IF NOT EXISTS requests (
                key TEXT PRIMARY KEY,
                show_token TEXT NOT NULL,
                song TEXT NOT NULL,
                singer TEXT NOT NULL,
                requested_at TEXT NOT NULL,
                first_seen TEXT NOT NULL,
                lime_status TEXT NOT NULL,
                state TEXT NOT NULL,
                note TEXT,
                skip_grace INTEGER NOT NULL,
                remove_pending INTEGER NOT NULL,
                cue_id TEXT,
                song_name TEXT,
                added_at TEXT,
                was_visible_before INTEGER NOT NULL,
                original_prev_cue_id TEXT,
                failures INTEGER NOT NULL,
                meta_id TEXT
            );
            CREATE INDEX IF NOT EXISTS requests_show ON requests(show_token);
            CREATE TABLE IF NOT EXISTS log (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                at TEXT NOT NULL,
                message TEXT NOT NULL
            );
            """);
        // Databases from 0.9.0 test builds don't have meta_id yet.
        if (!HasColumn("requests", "meta_id")) Exec("ALTER TABLE requests ADD COLUMN meta_id TEXT");
    }

    private bool HasColumn(string table, string column)
    {
        using var cmd = _db.CreateCommand();
        cmd.CommandText = $"SELECT COUNT(*) FROM pragma_table_info('{table}') WHERE name = $column";
        cmd.Parameters.AddWithValue("$column", column);
        return (long)cmd.ExecuteScalar()! > 0;
    }

    public static SqliteStore InMemory() => new(":memory:");

    public IReadOnlyList<RequestEntry> Load(string showToken)
    {
        using var cmd = _db.CreateCommand();
        cmd.CommandText = "SELECT * FROM requests WHERE show_token = $show";
        cmd.Parameters.AddWithValue("$show", showToken);
        using var r = cmd.ExecuteReader();
        var list = new List<RequestEntry>();
        while (r.Read())
        {
            list.Add(new RequestEntry
            {
                Key = r.GetString(r.GetOrdinal("key")),
                ShowToken = r.GetString(r.GetOrdinal("show_token")),
                Song = r.GetString(r.GetOrdinal("song")),
                Singer = r.GetString(r.GetOrdinal("singer")),
                RequestedAt = DateTimeOffset.Parse(r.GetString(r.GetOrdinal("requested_at"))),
                FirstSeen = DateTimeOffset.Parse(r.GetString(r.GetOrdinal("first_seen"))),
                LimeStatus = r.GetString(r.GetOrdinal("lime_status")),
                State = Enum.Parse<EntryState>(r.GetString(r.GetOrdinal("state"))),
                Note = Text(r, "note"),
                SkipGrace = r.GetInt64(r.GetOrdinal("skip_grace")) != 0,
                RemovePending = r.GetInt64(r.GetOrdinal("remove_pending")) != 0,
                CueId = Text(r, "cue_id"),
                MetaId = Text(r, "meta_id"),
                SongName = Text(r, "song_name"),
                AddedAt = Text(r, "added_at") is { } added ? DateTimeOffset.Parse(added) : null,
                WasVisibleBefore = r.GetInt64(r.GetOrdinal("was_visible_before")) != 0,
                OriginalPrevCueId = Text(r, "original_prev_cue_id"),
                Failures = (int)r.GetInt64(r.GetOrdinal("failures")),
            });
        }
        return list;
    }

    public void Save(RequestEntry e)
    {
        using var cmd = _db.CreateCommand();
        cmd.CommandText = """
            INSERT INTO requests (key, show_token, song, singer, requested_at, first_seen, lime_status, state, note,
                skip_grace, remove_pending, cue_id, song_name, added_at, was_visible_before, original_prev_cue_id,
                failures, meta_id)
            VALUES ($key, $show, $song, $singer, $requested, $seen, $lime, $state, $note,
                $skip, $remove, $cue, $songName, $added, $wasVisible, $prev, $failures, $meta)
            ON CONFLICT(key) DO UPDATE SET lime_status = $lime, state = $state, note = $note, skip_grace = $skip,
                remove_pending = $remove, cue_id = $cue, song_name = $songName, added_at = $added,
                was_visible_before = $wasVisible, original_prev_cue_id = $prev, failures = $failures, meta_id = $meta
            """;
        cmd.Parameters.AddWithValue("$meta", (object?)e.MetaId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$key", e.Key);
        cmd.Parameters.AddWithValue("$show", e.ShowToken);
        cmd.Parameters.AddWithValue("$song", e.Song);
        cmd.Parameters.AddWithValue("$singer", e.Singer);
        cmd.Parameters.AddWithValue("$requested", e.RequestedAt.ToString("O"));
        cmd.Parameters.AddWithValue("$seen", e.FirstSeen.ToString("O"));
        cmd.Parameters.AddWithValue("$lime", e.LimeStatus);
        cmd.Parameters.AddWithValue("$state", e.State.ToString());
        cmd.Parameters.AddWithValue("$note", (object?)e.Note ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$skip", e.SkipGrace ? 1 : 0);
        cmd.Parameters.AddWithValue("$remove", e.RemovePending ? 1 : 0);
        cmd.Parameters.AddWithValue("$cue", (object?)e.CueId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$songName", (object?)e.SongName ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$added", (object?)e.AddedAt?.ToString("O") ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$wasVisible", e.WasVisibleBefore ? 1 : 0);
        cmd.Parameters.AddWithValue("$prev", (object?)e.OriginalPrevCueId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$failures", e.Failures);
        cmd.ExecuteNonQuery();
    }

    public void Log(DateTimeOffset at, string message)
    {
        using var cmd = _db.CreateCommand();
        cmd.CommandText = "INSERT INTO log (at, message) VALUES ($at, $message)";
        cmd.Parameters.AddWithValue("$at", at.ToString("O"));
        cmd.Parameters.AddWithValue("$message", message);
        cmd.ExecuteNonQuery();
    }

    public IReadOnlyList<LogLine> RecentLog(int count)
    {
        using var cmd = _db.CreateCommand();
        cmd.CommandText = "SELECT at, message FROM (SELECT * FROM log ORDER BY id DESC LIMIT $n) ORDER BY id";
        cmd.Parameters.AddWithValue("$n", count);
        using var r = cmd.ExecuteReader();
        var lines = new List<LogLine>();
        while (r.Read()) lines.Add(new LogLine(DateTimeOffset.Parse(r.GetString(0)), r.GetString(1)));
        return lines;
    }

    public void Dispose() => _db.Dispose();

    private void Exec(string sql)
    {
        using var cmd = _db.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    private static string? Text(SqliteDataReader r, string column)
    {
        var i = r.GetOrdinal(column);
        return r.IsDBNull(i) ? null : r.GetString(i);
    }
}
