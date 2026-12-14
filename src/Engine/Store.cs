using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;

namespace OptimizationTool.Engine;

/// <summary>A committed event row: one per state change, sequenced per stream (protocol §5).</summary>
public sealed record EventRecord(string Stream, long Seq, string Type, string At, JsonNode Payload)
{
    public JsonObject ToJson() => new()
    {
        ["stream"] = Stream, ["seq"] = Seq, ["type"] = Type, ["at"] = At, ["payload"] = Payload.DeepClone(),
    };
}

/// <summary>
/// The per-user SQLite store. One connection, one writer: every read and write runs under a lock.
/// <see cref="Write{T}"/> runs a transaction; events appended inside it get their stream seq in the same
/// transaction and are published to <see cref="EventCommitted"/> only after commit, in commit order: committed batches
/// are queued under the store lock and one publisher at a time drains the queue outside it, so handlers may call back
/// into the store (a handler's own writes are published by the drain already running, after the current event).
/// </summary>
public sealed class Store : IDisposable
{
    public const string FileName = "state.db";

    private readonly SqliteConnection _conn;
    private readonly Func<string> _now;
    private readonly object _gate = new();

    public event Action<EventRecord>? EventCommitted;

    public string Path { get; }

    /// <summary>Set when the database file could not be read and was moved aside: where it was moved to.</summary>
    public string? MovedAsidePath { get; private init; }

    public static int SchemaVersion => Migrations.Latest;

    private Store(SqliteConnection conn, string path, Func<string> now)
    {
        _conn = conn;
        Path = path;
        _now = now;
    }

    /// <summary>Opens (creating and migrating as needed) the database in <paramref name="dataDir"/>.</summary>
    public static Store Open(string dataDir, Func<string>? now = null)
    {
        now ??= () => Time.Format(DateTimeOffset.UtcNow);
        Directory.CreateDirectory(dataDir);
        Acl.RestrictDirectory(dataDir);
        var path = System.IO.Path.Combine(dataDir, FileName);

        // A file written by a newer build is never moved aside, overwritten or migrated: the version is read first,
        // without writing anything, and a newer one stops the start (2026-12-04: an old build called a newer file
        // corrupt, started over, and the rows that lived only in the write-ahead log were lost).
        if (File.Exists(path) && FileVersion(path) is var found && found > Migrations.Latest)
            throw new DataTooNewException(found, Migrations.Latest);

        string? movedAside = null, walAside = null, shmAside = null;
        var stamp = Stamp(); // one stamp for every file this open sets aside, so they stay one set
        // A log or index with no main file beside it belongs to a file that is gone: SQLite would delete such a log
        // when it creates the new file. It is kept, as a set under one stamp.
        if (!File.Exists(path))
        {
            MoveIfExists(path + "-wal", path + ".orphan-" + stamp + "-wal");
            MoveIfExists(path + "-shm", path + ".orphan-" + stamp + "-shm");
        }
        // A write-ahead log that doesn't belong to the file (stale frames replayed over a newer main file, seen on
        // 2026-11-05) reads as corruption. The check runs read-only first: closing a read-write connection would
        // checkpoint those frames into the main file. If the file is sound without the log, the log is set aside.
        if (File.Exists(path) && !IsSoundReadOnly(path) && File.Exists(path + "-wal"))
        {
            walAside = path + "-wal.damaged-" + stamp;
            File.Move(path + "-wal", walAside);
            if (File.Exists(path + "-shm")) File.Move(path + "-shm", shmAside = path + "-shm.damaged-" + stamp);
        }
        var conn = TryOpenSound(path);
        if (conn is null)
        {
            // An unreadable file is kept for inspection and a fresh database is started. Its log and shared-memory
            // index go with it under the same stamp (named so SQLite finds them when the set is opened as it is),
            // including a log set aside just above: the file was unreadable without it too, so it belongs to the set.
            movedAside = path + ".corrupt-" + stamp;
            File.Move(path, movedAside);
            MoveIfExists(walAside ?? path + "-wal", movedAside + "-wal");
            MoveIfExists(shmAside ?? path + "-shm", movedAside + "-shm");
            walAside = null;
            // Belt and braces: a fresh database must never pick up a log or index left beside it.
            MoveIfExists(path + "-wal", movedAside + "-wal.extra");
            MoveIfExists(path + "-shm", movedAside + "-shm.extra");
            conn = OpenAndMigrate(path);
        }
        return new Store(conn, path, now) { MovedAsidePath = movedAside, WalAsidePath = walAside };
    }

    private static void MoveIfExists(string from, string to)
    {
        if (File.Exists(from)) File.Move(from, to);
    }

    /// <summary>
    /// F-6: the way out of a "newer data" refusal the user believes is wrong. Only on the user's explicit OK, and only
    /// while no host uses <paramref name="dataDir"/> (the caller holds its <c>SingleHostLock</c>). The database, its
    /// write-ahead log and its shared-memory index move together under one stamp, as one set
    /// (<c>state.db.newer-&lt;stamp&gt;</c>, <c>…-wal</c>, <c>…-shm</c>), named so SQLite finds them when the set is
    /// opened as it is; the next start begins a new database. Nothing is deleted. Refused (and nothing moved) when the
    /// files no longer read as newer than this build (<c>not_newer</c>) or one of them can't be moved (<c>in_use</c>: any
    /// file already moved is moved back).
    /// </summary>
    public static (string? MovedTo, string? Refusal) SetAsideNewer(string dataDir)
    {
        var path = System.IO.Path.Combine(dataDir, FileName);
        if (!(File.Exists(path) || File.Exists(path + "-wal")) || FileVersion(path) <= Migrations.Latest) return (null, "not_newer");
        var to = path + ".newer-" + Stamp();
        var moved = new List<(string From, string To)>();
        try
        {
            foreach (var (from, dest) in new[] { (path, to), (path + "-wal", to + "-wal"), (path + "-shm", to + "-shm") })
            {
                if (!File.Exists(from)) continue;
                File.Move(from, dest);
                moved.Add((from, dest));
            }
            return (to, null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            foreach (var (from, dest) in Enumerable.Reverse(moved))
            {
                try { File.Move(dest, from); }
                catch (Exception back) when (back is IOException or UnauthorizedAccessException) { } // left under the stamp, never lost
            }
            return (null, "in_use");
        }
    }

    private static string Stamp() => DateTime.UtcNow.ToString("yyyyMMddHHmmssfff", System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>
    /// The database's schema version (PRAGMA user_version), read as bytes so nothing is written: the newest committed
    /// copy of page 1 in the write-ahead log, else the main file's header (offset 60). Page 1 often lives only in the
    /// log, so the header alone can be older than the database. Not through SQLite: even a read-only connection writes
    /// the log's shared-memory index (-shm), and a file SQLite can't open must still be checked.
    /// </summary>
    internal static int FileVersion(string path) => Math.Max(HeaderVersion(path), WalPage1Version(path + "-wal"));

    private static readonly byte[] HeaderMagic = "SQLite format 3\0"u8.ToArray();

    /// <summary>user_version from a database page 1 (big-endian at offset 60); 0 when it isn't a SQLite page 1.</summary>
    private static int Page1Version(ReadOnlySpan<byte> page) =>
        page.Length >= 64 && page[..16].SequenceEqual(HeaderMagic)
            ? (int)Math.Min(System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(page[60..]), int.MaxValue)
            : 0;

    private static int HeaderVersion(string path)
    {
        try
        {
            using var f = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var head = new byte[100];
            return Page1Version(head.AsSpan(0, f.ReadAtLeast(head, head.Length, throwOnEndOfStream: false)));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return 0; }
    }

    /// <summary>
    /// user_version from the last copy of page 1 in the log's current generation (frames whose salts match the log
    /// header) up to its last commit frame. Checksums aren't verified: a torn frame can only make this read high,
    /// which refuses rather than discards. 0 when there is no log or no page 1 in it.
    /// </summary>
    private static int WalPage1Version(string walPath)
    {
        try
        {
            if (!File.Exists(walPath)) return 0;
            using var f = new FileStream(walPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var header = new byte[32];
            if (f.ReadAtLeast(header, 32, throwOnEndOfStream: false) < 32) return 0;
            var magic = System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(header);
            if (magic is not (0x377f0682 or 0x377f0683)) return 0;
            var pageSize = (int)System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(8));
            if (pageSize == 1) pageSize = 65536;
            if (pageSize < 512 || pageSize > 65536 || (pageSize & (pageSize - 1)) != 0) return 0;
            var salts = header.AsSpan(16, 8).ToArray();
            var frame = new byte[24 + pageSize];
            int committed = 0, pending = 0;
            while (f.ReadAtLeast(frame, frame.Length, throwOnEndOfStream: false) == frame.Length)
            {
                if (!frame.AsSpan(8, 8).SequenceEqual(salts)) break; // an older generation's leftovers
                if (System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(frame) == 1)
                    pending = Page1Version(frame.AsSpan(24));
                if (System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(frame.AsSpan(4)) != 0)
                    committed = Math.Max(committed, pending); // a commit frame: what came before it is in the database
            }
            return committed;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return 0; }
    }

    /// <summary>quick_check over a read-only connection, which never writes the log back into the file.</summary>
    private static bool IsSoundReadOnly(string path)
    {
        try
        {
            using var ro = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = path, Mode = SqliteOpenMode.ReadOnly, Pooling = false,
            }.ToString());
            ro.Open();
            return QuickCheck(ro);
        }
        catch (SqliteException ex) when (ex.SqliteErrorCode is 11 or 26) { return false; }
        catch (SqliteException) { return true; } // can't tell read-only (e.g. busy): let the normal open decide
    }

    /// <summary>
    /// Opens, checks, then migrates; null when the file (with its log) reads as corrupt or isn't a database. The check
    /// runs before any migration, and until the file has passed it closing the connection doesn't checkpoint, so a
    /// file found unreadable is set aside exactly as it was found, its log still beside it.
    /// </summary>
    private static SqliteConnection? TryOpenSound(string path)
    {
        var isNew = !File.Exists(path);
        bool hadWal = File.Exists(path + "-wal"), hadShm = File.Exists(path + "-shm");
        var conn = Connect(path);
        try
        {
            NoCheckpointOnClose(conn, true);
            Exec(conn, "PRAGMA journal_mode=WAL; PRAGMA synchronous=NORMAL;");
            if (!QuickCheck(conn))
            {
                Unsound(conn, path, hadWal, hadShm);
                return null;
            }
            Migrate(conn, path, isNew);
            NoCheckpointOnClose(conn, false);
            return conn;
        }
        catch (SqliteException ex) when (ex.SqliteErrorCode is 11 or 26) // SQLITE_CORRUPT, SQLITE_NOTADB
        {
            Unsound(conn, path, hadWal, hadShm);
            return null;
        }
        catch
        {
            conn.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Closes a connection to a file found unreadable. An empty log and its index that this connection created (there
    /// were none before) hold nothing and go; anything that was there before stays for the set aside.
    /// </summary>
    private static void Unsound(SqliteConnection conn, string path, bool hadWal, bool hadShm)
    {
        conn.Dispose();
        try
        {
            var wal = new FileInfo(path + "-wal");
            if (hadWal || (wal.Exists && wal.Length > 0)) return;
            if (wal.Exists) wal.Delete();
            if (!hadShm && File.Exists(path + "-shm")) File.Delete(path + "-shm");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* left for the set aside */ }
    }

    /// <summary>SQLITE_DBCONFIG_NO_CKPT_ON_CLOSE: when on, closing the last connection leaves the log as it is.</summary>
    private static void NoCheckpointOnClose(SqliteConnection conn, bool on)
    {
        var rc = SQLitePCL.raw.sqlite3_db_config(conn.Handle, SQLitePCL.raw.SQLITE_DBCONFIG_NO_CKPT_ON_CLOSE, on ? 1 : 0, out _);
        if (rc != 0) throw new SqliteException($"sqlite3_db_config(NO_CKPT_ON_CLOSE) failed ({rc})", rc);
    }

    /// <summary>PRAGMA quick_check: true when it reports "ok". A read that itself fails as corrupt counts as false.</summary>
    private static bool QuickCheck(SqliteConnection conn)
    {
        try
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "PRAGMA quick_check(1)";
            return cmd.ExecuteScalar() is string s && s == "ok";
        }
        catch (SqliteException ex) when (ex.SqliteErrorCode is 11 or 26) { return false; }
    }

    /// <summary>Copies the write-ahead log into the main file and empties it, so the file stands on its own.</summary>
    private static void Checkpoint(SqliteConnection conn)
    {
        try { Exec(conn, "PRAGMA wal_checkpoint(TRUNCATE);"); }
        catch (SqliteException) { /* busy or closing: the log stays valid and is replayed on the next open */ }
    }

    private static SqliteConnection OpenAndMigrate(string path)
    {
        var isNew = !File.Exists(path);
        var conn = Connect(path);
        try
        {
            Exec(conn, "PRAGMA journal_mode=WAL; PRAGMA synchronous=NORMAL;");
            Migrate(conn, path, isNew);
            return conn;
        }
        catch
        {
            conn.Dispose();
            throw;
        }
    }

    private static void Migrate(SqliteConnection conn, string path, bool isNew)
    {
        if (isNew) Acl.RestrictFile(path);
        var before = Migrations.CurrentVersion(conn);
        Migrations.Upgrade(conn, path, Migrations.Latest);
        Exec(conn, Migrations.ResearchTables); // m9 §6: idempotent; covers a v8 file created before the research tables were appended
        Exec(conn, Migrations.ScriptTables); // m9 §5: the same for script_runs and the script nonce bindings
        Exec(conn, Migrations.CommandTables); // m9 §21 phase 1: the command trail
        if (before != Migrations.Latest) Checkpoint(conn); // a migrated file carries its new version itself
    }

    internal static SqliteConnection Connect(string path)
    {
        var conn = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path, Mode = SqliteOpenMode.ReadWriteCreate, Pooling = false,
        }.ToString());
        conn.Open();
        return conn;
    }

    internal static void Exec(SqliteConnection conn, string sql)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    public T Read<T>(Func<Db, T> read)
    {
        T result;
        lock (_gate) result = read(new Db(_conn, null, _now));
        Publish(); // only does work when a write nested in a read left events queued
        return result;
    }

    public T Write<T>(Func<Db, T> write)
    {
        T result;
        List<EventRecord> events;
        lock (_gate)
        {
            using var tx = _conn.BeginTransaction();
            var db = new Db(_conn, tx, _now);
            result = write(db);
            tx.Commit();
            events = db.Appended;
            // Queued in commit order while the store lock is still held; published below, outside it.
            if (events.Count > 0) lock (_queueGate) foreach (var e in events) _unpublished.Enqueue(e);
            if (++_writesSinceCheckpoint >= CheckpointEvery) { _writesSinceCheckpoint = 0; Checkpoint(_conn); }
        }
        Publish();
        return result;
    }

    private readonly object _queueGate = new();   // guards _unpublished only; no other lock is taken while it is held
    private readonly object _publishGate = new(); // one publisher at a time; never taken while holding _gate
    private readonly Queue<EventRecord> _unpublished = new();

    /// <summary>
    /// Publishes queued events in commit order. A thread that still holds the store lock (a write nested in a read) or
    /// is already publishing (a handler that wrote) leaves them queued for the drain in progress or the next one.
    /// Otherwise, when this returns, every event committed before the call has been published.
    /// </summary>
    private void Publish()
    {
        if (Monitor.IsEntered(_gate) || Monitor.IsEntered(_publishGate)) return;
        lock (_queueGate) if (_unpublished.Count == 0) return;
        lock (_publishGate)
        {
            while (true)
            {
                EventRecord? e;
                lock (_queueGate) if (!_unpublished.TryDequeue(out e)) return;
                EventCommitted?.Invoke(e);
            }
        }
    }

    public void Write(Action<Db> write) => Write(db => { write(db); return 0; });

    /// <summary>Set when a damaged write-ahead log was set aside and the main file kept: where the log was moved to.</summary>
    public string? WalAsidePath { get; private init; }

    /// <summary>Folds the log into the main file (and empties it) every few hundred writes and on close.</summary>
    private int _writesSinceCheckpoint;
    private const int CheckpointEvery = 200;

    public void Dispose()
    {
        lock (_gate)
        {
            Checkpoint(_conn);
            _conn.Dispose();
        }
    }
}

/// <summary>Thin command helper bound to the store connection (and transaction, for writes).</summary>
public sealed class Db(SqliteConnection conn, SqliteTransaction? tx, Func<string> now)
{
    internal List<EventRecord> Appended { get; } = [];

    public string Now() => now();

    private SqliteCommand Command(string sql, (string Name, object? Value)[] args)
    {
        var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = sql;
        foreach (var (name, value) in args) cmd.Parameters.AddWithValue(name, value ?? DBNull.Value);
        return cmd;
    }

    public int Exec(string sql, params (string, object?)[] args)
    {
        using var cmd = Command(sql, args);
        return cmd.ExecuteNonQuery();
    }

    public object? Scalar(string sql, params (string, object?)[] args)
    {
        using var cmd = Command(sql, args);
        var value = cmd.ExecuteScalar();
        return value is DBNull ? null : value;
    }

    public List<T> Query<T>(string sql, Func<SqliteDataReader, T> map, params (string, object?)[] args)
    {
        using var cmd = Command(sql, args);
        using var reader = cmd.ExecuteReader();
        var rows = new List<T>();
        while (reader.Read()) rows.Add(map(reader));
        return rows;
    }

    /// <summary>Appends an event with the stream's next seq inside the current transaction.</summary>
    public EventRecord AppendEvent(string stream, string type, JsonObject payload)
    {
        if (tx is null) throw new InvalidOperationException("Events can only be appended in a write transaction.");
        var seq = LastSeq(stream) + 1;
        var at = Now();
        Exec("INSERT INTO events (stream, seq, type, at, payload) VALUES ($s, $q, $t, $a, $p)",
            ("$s", stream), ("$q", seq), ("$t", type), ("$a", at), ("$p", Json.Write(payload)));
        var record = new EventRecord(stream, seq, type, at, payload);
        Appended.Add(record);
        return record;
    }

    public long LastSeq(string stream) =>
        (long)Scalar("SELECT COALESCE(MAX(seq), 0) FROM events WHERE stream = $s", ("$s", stream))!;
}
