using Microsoft.Data.Sqlite;

namespace BackupDancer.Core;

// Path is relative to the mirrored folder. Size, ModifiedTicks and Md5 describe the local file as it was uploaded.
public sealed record SyncEntry(string Path, string DriveId, bool IsDirectory, long Size = 0, long ModifiedTicks = 0, string? Md5 = null);
// What is already in the cloud service, so the mirror never has to list it to find out.
// Keys are upper-cased paths, so lookups ignore case like Windows does, past ASCII too.
public sealed class SyncState : IDisposable
{
    private readonly SqliteConnection _db;
    private readonly Lock _lock = new();

    public SyncState(string file)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(file))!);
        _db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = file, Pooling = false }.ToString());
        _db.Open();
        Execute("""
            PRAGMA journal_mode = WAL;
            CREATE TABLE IF NOT EXISTS roots (pair TEXT PRIMARY KEY, drive_id TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS due (pair TEXT PRIMARY KEY, ticks INTEGER NOT NULL);
            CREATE TABLE IF NOT EXISTS items (
                pair TEXT NOT NULL, key TEXT NOT NULL, path TEXT NOT NULL, drive_id TEXT NOT NULL,
                is_dir INTEGER NOT NULL, size INTEGER NOT NULL, modified INTEGER NOT NULL, md5 TEXT,
                PRIMARY KEY (pair, key));
            """);
    }

    private static string Key(string path) => path.ToUpperInvariant();

    public string? RootId(string pair)
    {
        lock (_lock)
            return (string?)Command("SELECT drive_id FROM roots WHERE pair = $pair", ("$pair", pair)).ExecuteScalar();
    }

    public void SetRoot(string pair, string driveId)
    {
        lock (_lock)
            Command("INSERT OR REPLACE INTO roots (pair, drive_id) VALUES ($pair, $id)", ("$pair", pair), ("$id", driveId)).ExecuteNonQuery();
    }

    // When a scheduled folder's next full check is owed (UTC). In the past while one is running or has failed.
    public DateTime? Due(string pair)
    {
        lock (_lock)
        {
            using var command = Command("SELECT ticks FROM due WHERE pair = $pair", ("$pair", pair));
            return command.ExecuteScalar() is long ticks ? new DateTime(ticks, DateTimeKind.Utc) : null;
        }
    }

    public void SetDue(string pair, DateTime utc)
    {
        lock (_lock)
        {
            using var command = Command("INSERT OR REPLACE INTO due (pair, ticks) VALUES ($pair, $ticks)", ("$pair", pair), ("$ticks", utc.Ticks));
            command.ExecuteNonQuery();
        }
    }

    // Forgets the folder and everything in it. The service itself is not touched.
    public void Forget(string pair)
    {
        lock (_lock)
        {
            using var transaction = _db.BeginTransaction();
            Command("DELETE FROM roots WHERE pair = $pair", ("$pair", pair)).ExecuteNonQuery();
            Command("DELETE FROM items WHERE pair = $pair", ("$pair", pair)).ExecuteNonQuery();
            transaction.Commit();
        }
    }

    public SyncEntry? Get(string pair, string path)
    {
        lock (_lock) return Read(Command("SELECT * FROM items WHERE pair = $pair AND key = $key", ("$pair", pair), ("$key", Key(path)))).FirstOrDefault();
    }

    // The path itself and everything under it. "" is the whole folder.
    public List<SyncEntry> Under(string pair, string path)
    {
        lock (_lock) return UnderLocked(pair, path);
    }

    private List<SyncEntry> UnderLocked(string pair, string path)
    {
        if (path == "") return Read(Command("SELECT * FROM items WHERE pair = $pair", ("$pair", pair)));
        var key = Key(path);
        return Read(Command("SELECT * FROM items WHERE pair = $pair AND (key = $key OR instr(key, $prefix) = 1)",
            ("$pair", pair), ("$key", key), ("$prefix", key + Path.DirectorySeparatorChar)));
    }

    public void Put(string pair, SyncEntry entry)
    {
        lock (_lock) PutLocked(pair, entry);
    }

    private void PutLocked(string pair, SyncEntry entry) =>
        Command("INSERT OR REPLACE INTO items (pair, key, path, drive_id, is_dir, size, modified, md5) VALUES ($pair, $key, $path, $id, $dir, $size, $modified, $md5)",
            ("$pair", pair), ("$key", Key(entry.Path)), ("$path", entry.Path), ("$id", entry.DriveId), ("$dir", entry.IsDirectory ? 1 : 0),
            ("$size", entry.Size), ("$modified", entry.ModifiedTicks), ("$md5", entry.Md5)).ExecuteNonQuery();

    // Removes the path and everything under it.
    public void Remove(string pair, string path)
    {
        lock (_lock)
        {
            using var transaction = _db.BeginTransaction();
            foreach (var entry in UnderLocked(pair, path))
                Command("DELETE FROM items WHERE pair = $pair AND key = $key", ("$pair", pair), ("$key", Key(entry.Path))).ExecuteNonQuery();
            transaction.Commit();
        }
    }

    // Renames the path and everything under it. Ids is set when the drive's IDs are paths (Koofr), so
    // they change along with the names.
    public void Move(string pair, string from, string to, (string From, string To)? ids = null)
    {
        lock (_lock)
        {
            using var transaction = _db.BeginTransaction();
            var entries = UnderLocked(pair, from);
            foreach (var entry in entries)
                Command("DELETE FROM items WHERE pair = $pair AND key = $key", ("$pair", pair), ("$key", Key(entry.Path))).ExecuteNonQuery();
            foreach (var entry in entries)
                PutLocked(pair, entry with
                {
                    Path = to + entry.Path[from.Length..],
                    DriveId = ids is { } i ? Rewrite(entry.DriveId, i.From, i.To) : entry.DriveId
                });
            transaction.Commit();
        }
    }

    // A folder whose ID is a path moved in the drive, so every ID inside it changes too.
    public void ReplaceIds(string pair, string from, string to)
    {
        lock (_lock)
        {
            using var transaction = _db.BeginTransaction();
            foreach (var entry in UnderLocked(pair, ""))
                if (Rewrite(entry.DriveId, from, to) is var id && id != entry.DriveId) PutLocked(pair, entry with { DriveId = id });
            transaction.Commit();
        }
    }

    // Every ID any folder is using.
    public HashSet<string> TrackedIds()
    {
        lock (_lock)
        {
            using var command = Command("SELECT drive_id FROM items UNION SELECT drive_id FROM roots");
            using var reader = command.ExecuteReader();
            var ids = new HashSet<string>();
            while (reader.Read()) ids.Add(reader.GetString(0));
            return ids;
        }
    }

    // One copy of a duplicate was removed; whatever pointed at it now points at the one kept.
    public void Repoint(string from, string to)
    {
        lock (_lock)
            Command("UPDATE items SET drive_id = $to WHERE drive_id = $from; UPDATE roots SET drive_id = $to WHERE drive_id = $from",
                ("$from", from), ("$to", to)).ExecuteNonQuery();
    }

    // Koofr ignores case in paths, so this does too.
    private static string Rewrite(string id, string from, string to) =>
        string.Equals(id, from, StringComparison.OrdinalIgnoreCase) ? to
        : id.StartsWith(from + "/", StringComparison.OrdinalIgnoreCase) ? to + id[from.Length..]
        : id;

    private SqliteCommand Command(string sql, params (string Name, object? Value)[] parameters)
    {
        var command = _db.CreateCommand();
        command.CommandText = sql;
        foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        return command;
    }

    private void Execute(string sql)
    {
        using var command = Command(sql);
        command.ExecuteNonQuery();
    }

    private static List<SyncEntry> Read(SqliteCommand command)
    {
        using (command)
        using (var reader = command.ExecuteReader())
        {
            var entries = new List<SyncEntry>();
            while (reader.Read())
                entries.Add(new SyncEntry(reader.GetString(reader.GetOrdinal("path")), reader.GetString(reader.GetOrdinal("drive_id")),
                    reader.GetInt64(reader.GetOrdinal("is_dir")) != 0, reader.GetInt64(reader.GetOrdinal("size")),
                    reader.GetInt64(reader.GetOrdinal("modified")),
                    reader.IsDBNull(reader.GetOrdinal("md5")) ? null : reader.GetString(reader.GetOrdinal("md5"))));
            return entries;
        }
    }

    public void Dispose()
    {
        lock (_lock) _db.Dispose();
    }
}
