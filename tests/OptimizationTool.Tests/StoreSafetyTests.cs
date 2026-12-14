using Microsoft.Data.Sqlite;
using OptimizationTool.Engine;

namespace OptimizationTool.Tests;

/// <summary>
/// The store never loses data when the build and the data don't match (2026-12-04: an old build called a newer database
/// corrupt, moved the main file aside, dropped its write-ahead log and started over; the rows only in the log were lost).
/// Temp folders only.
/// </summary>
public class StoreSafetyTests
{
    private static string NewDir()
    {
        var dir = TestHost.NewDataDir();
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static string DbPath(string dir) => Path.Combine(dir, Store.FileName);

    private static SqliteConnection Connect(string path, bool readOnly = false)
    {
        var conn = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path, Pooling = false, Mode = readOnly ? SqliteOpenMode.ReadOnly : SqliteOpenMode.ReadWriteCreate,
        }.ToString());
        conn.Open();
        return conn;
    }

    private static object? Scalar(SqliteConnection conn, string sql)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        return cmd.ExecuteScalar();
    }

    /// <summary>Closes without the checkpoint SQLite runs on the last close: the log and its index stay beside the file.</summary>
    private static void CloseKeepingTheLog(SqliteConnection conn)
    {
        Assert.Equal(0, SQLitePCL.raw.sqlite3_db_config(conn.Handle, SQLitePCL.raw.SQLITE_DBCONFIG_NO_CKPT_ON_CLOSE, 1, out _));
        conn.Dispose();
    }

    /// <summary>A store at the latest version, then <paramref name="rows"/> events written only to the log (never checkpointed).</summary>
    private static SqliteConnection StoreWithRowsOnlyInTheLog(string dir, int rows, Action<SqliteConnection>? first = null)
    {
        using (Store.Open(dir)) { }
        var conn = Connect(DbPath(dir));
        Scalar(conn, "PRAGMA journal_mode=WAL; PRAGMA wal_autocheckpoint=0;");
        first?.Invoke(conn);
        for (var i = 0; i < rows; i++)
            Scalar(conn, $"INSERT INTO events (stream, seq, type, at, payload) VALUES ('s', {i}, 't', 'now', '{new string('x', 900)}')");
        return conn;
    }

    private static Dictionary<string, byte[]> Snapshot(string dir) =>
        Directory.GetFiles(dir).ToDictionary(f => Path.GetFileName(f), File.ReadAllBytes);

    private static long PageCount(string path) => new FileInfo(path).Length / 4096;

    [Fact]
    public void NewerVersionInTheLogOnly_IsRefused_AndTheFileLogAndIndexAreLeftByteForByte()
    {
        // The incident's shape: the main file's header still says the latest version; page 1 with the newer version is in the log.
        var dir = NewDir();
        var conn = StoreWithRowsOnlyInTheLog(dir, 200);
        Scalar(conn, $"PRAGMA user_version = {Migrations.Latest + 1}");
        CloseKeepingTheLog(conn);
        Assert.True(File.Exists(DbPath(dir) + "-wal") && File.Exists(DbPath(dir) + "-shm"));
        var header = File.ReadAllBytes(DbPath(dir));
        Assert.Equal(Migrations.Latest, (header[60] << 24) | (header[61] << 16) | (header[62] << 8) | header[63]);
        var before = Snapshot(dir);

        var ex = Assert.Throws<DataTooNewException>(() => Store.Open(dir));

        Assert.Equal(Migrations.Latest + 1, ex.Found);
        Assert.Equal(Migrations.Latest, ex.Supported);
        Assert.Equal("data_newer_than_app", DataTooNewException.Code);
        var after = Snapshot(dir);
        Assert.Equal(before.Keys.Order(), after.Keys.Order()); // nothing moved aside, backed up or created
        foreach (var (name, bytes) in before) Assert.True(bytes.AsSpan().SequenceEqual(after[name]), $"{name} changed");
        Directory.Delete(dir, true);
    }

    /// <summary>F-6: on the user's OK, a "newer data" set moves aside as one stamped set (file, log, index), byte for byte;
    /// nothing is deleted, and the next open starts a new database. The moved set still reads as the newer version.</summary>
    [Fact]
    public void SetAsideNewer_MovesTheWholeSetUnderOneStamp_ByteForByte_AndTheNextOpenStartsANewDatabase()
    {
        var dir = NewDir();
        var conn = StoreWithRowsOnlyInTheLog(dir, 50);
        Scalar(conn, $"PRAGMA user_version = {Migrations.Latest + 1}");
        CloseKeepingTheLog(conn);
        var before = Snapshot(dir);
        Assert.Equal(3, before.Count);

        var (movedTo, refusal) = Store.SetAsideNewer(dir);

        Assert.Null(refusal);
        Assert.NotNull(movedTo);
        Assert.Matches(@"state\.db\.newer-\d{17}$", movedTo);
        var after = Snapshot(dir);
        Assert.Equal(new[] { Path.GetFileName(movedTo), Path.GetFileName(movedTo) + "-shm", Path.GetFileName(movedTo) + "-wal" }.Order(), after.Keys.Order());
        Assert.True(before[Store.FileName].AsSpan().SequenceEqual(after[Path.GetFileName(movedTo)]));
        Assert.True(before[Store.FileName + "-wal"].AsSpan().SequenceEqual(after[Path.GetFileName(movedTo) + "-wal"]));
        Assert.True(before[Store.FileName + "-shm"].AsSpan().SequenceEqual(after[Path.GetFileName(movedTo) + "-shm"]));
        Assert.Equal(Migrations.Latest + 1, Store.FileVersion(movedTo!)); // the set still holds the newer data

        using (Store.Open(dir)) { }                                          // a new database beside it
        Assert.Equal(Migrations.Latest, Store.FileVersion(DbPath(dir)));
        Assert.True(File.Exists(movedTo));
        Directory.Delete(dir, true);
    }

    [Fact]
    public void SetAsideNewer_RefusesWhenTheDataIsNotNewer_OrAFileIsInUse_AndMovesNothing()
    {
        var dir = NewDir();
        using (Store.Open(dir)) { }
        var before = Snapshot(dir);
        Assert.Equal((null, "not_newer"), Store.SetAsideNewer(dir));         // this build's own data
        Assert.Equal(before.Keys.Order(), Snapshot(dir).Keys.Order());
        Assert.Equal((null, "not_newer"), Store.SetAsideNewer(NewDir()));    // no data at all

        var conn = StoreWithRowsOnlyInTheLog(dir, 10);
        Scalar(conn, $"PRAGMA user_version = {Migrations.Latest + 1}");
        CloseKeepingTheLog(conn);
        before = Snapshot(dir);
        // Another program holds the log without delete sharing: nothing moves (the main file goes back).
        using (new FileStream(DbPath(dir) + "-wal", FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            Assert.Equal((null, "in_use"), Store.SetAsideNewer(dir));
        var after = Snapshot(dir);
        Assert.Equal(before.Keys.Order(), after.Keys.Order());
        foreach (var (name, bytes) in before) Assert.True(bytes.AsSpan().SequenceEqual(after[name]), $"{name} changed");
        Directory.Delete(dir, true);
    }

    [Fact]
    public void FileVersion_ReadAsBytes_MatchesWhatSQLiteReports()
    {
        var dir = NewDir();
        using (Store.Open(dir)) { }
        Assert.Equal(Migrations.Latest, Store.FileVersion(DbPath(dir)));          // checkpointed: the header
        var conn = StoreWithRowsOnlyInTheLog(dir, 30);
        for (var v = Migrations.Latest + 1; v <= Migrations.Latest + 3; v++) Scalar(conn, $"PRAGMA user_version = {v}");
        Assert.Equal((long)Migrations.Latest + 3, Scalar(conn, "PRAGMA user_version"));
        Assert.Equal(Migrations.Latest + 3, Store.FileVersion(DbPath(dir)));      // the latest committed page 1 in the log
        Scalar(conn, "BEGIN; PRAGMA user_version = 99;");                          // not committed: not the database yet
        Assert.Equal(Migrations.Latest + 3, Store.FileVersion(DbPath(dir)));
        Scalar(conn, "ROLLBACK");
        CloseKeepingTheLog(conn);
        Assert.Equal(0, Store.FileVersion(DbPath(dir) + ".missing"));
        Directory.Delete(dir, true);
    }

    [Fact]
    public void NewerVersion_IsRefused_EvenWhenSQLiteCannotOpenTheMainFile()
    {
        // A newer file this build can't even read (its header damaged here) is still refused, from the copy of page 1 in the log.
        var dir = NewDir();
        var conn = StoreWithRowsOnlyInTheLog(dir, 20);
        Scalar(conn, $"PRAGMA user_version = {Migrations.Latest + 3}");
        CloseKeepingTheLog(conn);
        using (var f = new FileStream(DbPath(dir), FileMode.Open, FileAccess.Write)) f.Write("not a database!!"u8);
        var before = Snapshot(dir);

        var ex = Assert.Throws<DataTooNewException>(() => Store.Open(dir));

        Assert.Equal(Migrations.Latest + 3, ex.Found);
        var after = Snapshot(dir);
        Assert.Equal(before.Keys.Order(), after.Keys.Order());
        foreach (var (name, bytes) in before) Assert.True(bytes.AsSpan().SequenceEqual(after[name]), $"{name} changed");
        Directory.Delete(dir, true);
    }

    [Fact]
    public void PagesOnlyInTheLog_OpenWithTheirData_WhenTheThreeFilesAreCopied()
    {
        var source = NewDir();
        var conn = StoreWithRowsOnlyInTheLog(source, 400);
        CloseKeepingTheLog(conn);
        var path = DbPath(source);
        var walFrames = (new FileInfo(path + "-wal").Length - 32) / (24 + 4096);
        Assert.True(walFrames > PageCount(path), "most of the database lives only in the log"); // pages beyond the main file's end

        foreach (var withIndex in new[] { true, false })
        {
            var dir = NewDir();
            File.Copy(path, DbPath(dir));
            File.Copy(path + "-wal", DbPath(dir) + "-wal");
            if (withIndex) File.Copy(path + "-shm", DbPath(dir) + "-shm");
            using (var store = Store.Open(dir))
            {
                Assert.Null(store.MovedAsidePath);
                Assert.Null(store.WalAsidePath);
                Assert.Equal(400L, store.Read(db => db.Scalar("SELECT COUNT(*) FROM events WHERE stream = 's'")));
            }
            Assert.Empty(Directory.GetFiles(dir, Store.FileName + ".corrupt-*"));
            Directory.Delete(dir, true);
        }
        Directory.Delete(source, true);
    }

    [Fact]
    public void CorruptFileWithALog_IsMovedAsOneSet_NothingDeleted_TheSetStillOpens_AndAFreshDatabaseStartsClean()
    {
        var dir = NewDir();
        var path = DbPath(dir);
        long damagedPage = 0;
        var conn = StoreWithRowsOnlyInTheLog(dir, 300, c =>
        {
            // An index whose pages sit in the main file; it is damaged below, the events stay intact in the log.
            Scalar(c, "CREATE TABLE filler (k INTEGER PRIMARY KEY, v TEXT); CREATE INDEX filler_v ON filler (v);");
            for (var i = 0; i < 50; i++) Scalar(c, $"INSERT INTO filler (v) VALUES ('{i:D4}{new string('f', 200)}')");
            damagedPage = (long)Scalar(c, "SELECT rootpage FROM sqlite_master WHERE name = 'filler_v'")!;
            Scalar(c, "PRAGMA wal_checkpoint(TRUNCATE)");
        });
        CloseKeepingTheLog(conn);
        using (var f = new FileStream(path, FileMode.Open, FileAccess.Write))
        {
            f.Position = (damagedPage - 1) * 4096;
            f.Write(Enumerable.Repeat((byte)0xEE, 4096).ToArray());
        }
        var main = File.ReadAllBytes(path);
        var wal = File.ReadAllBytes(path + "-wal");
        Assert.True(File.Exists(path + "-shm"));

        string aside;
        using (var store = Store.Open(dir))
        {
            aside = store.MovedAsidePath!;
            Assert.NotNull(aside);
            Assert.Null(store.WalAsidePath); // the log went with its file, not on its own
            // The fresh database is empty: it picked up nothing from the old log.
            Assert.Equal(0L, store.Read(db => db.Scalar("SELECT COUNT(*) FROM events")));
            Assert.Null(store.Read(db => db.Scalar("SELECT name FROM sqlite_master WHERE name = 'filler'")));
        }

        // One set under one stamp, nothing deleted, and the bytes as they were found.
        Assert.Equal([Path.GetFileName(aside), Path.GetFileName(aside) + "-shm", Path.GetFileName(aside) + "-wal"],
            Directory.GetFiles(dir, Store.FileName + ".corrupt-*").Select(Path.GetFileName).Order());
        Assert.Empty(Directory.GetFiles(dir, "*.damaged-*"));
        Assert.Equal(main, File.ReadAllBytes(aside));
        Assert.Equal(wal, File.ReadAllBytes(aside + "-wal"));

        // Reassembled under the usual names, the set still has every row that lived only in the log.
        var rescue = NewDir();
        File.Copy(aside, DbPath(rescue));
        File.Copy(aside + "-wal", DbPath(rescue) + "-wal");
        using (var ro = Connect(DbPath(rescue), readOnly: true))
            Assert.Equal(300L, Scalar(ro, "SELECT COUNT(*) FROM events NOT INDEXED WHERE stream = 's'"));
        Directory.Delete(rescue, true);
        Directory.Delete(dir, true);
    }

    [Fact]
    public void LogAndIndexLeftBesideAMissingFile_AreNotPickedUpByTheFreshDatabase()
    {
        // A main file that is gone or moved while its log stays: the next start must not replay that log into a new file.
        var dir = NewDir();
        var conn = StoreWithRowsOnlyInTheLog(dir, 50);
        CloseKeepingTheLog(conn);
        File.Move(DbPath(dir), DbPath(dir) + ".elsewhere");
        var wal = File.ReadAllBytes(DbPath(dir) + "-wal");

        using (var store = Store.Open(dir))
        {
            Assert.Equal(0L, store.Read(db => db.Scalar("SELECT COUNT(*) FROM events")));
            Assert.Equal((long)Migrations.Latest, store.Read(db => db.Scalar("PRAGMA user_version")));
        }
        // The old log is kept, as it was, under one stamp with its index (SQLite would have deleted it).
        var orphanLog = Assert.Single(Directory.GetFiles(dir, Store.FileName + ".orphan-*-wal"));
        Assert.Equal(wal, File.ReadAllBytes(orphanLog));
        Assert.True(File.Exists(orphanLog[..^"-wal".Length] + "-shm"));
        Directory.Delete(dir, true);
    }

    /// <summary>
    /// Copies of the real files from the 2026-12-04 incident, when the checkout has them (they are never committed):
    /// <c>artifacts/db-rescue-20261204</c> in the checkout or a folder above it. The test reads only its own temp copies.
    /// </summary>
    private static string? RescueFolder()
    {
        for (var d = new DirectoryInfo(AppContext.BaseDirectory); d is not null; d = d.Parent)
        {
            var candidate = Path.Combine(d.FullName, "artifacts", "db-rescue-20261204");
            if (Directory.Exists(candidate)) return candidate;
        }
        return null;
    }

    public sealed class RescueFilesFactAttribute : FactAttribute
    {
        public RescueFilesFactAttribute()
        {
            if (RescueFolder() is null) Skip = "The incident's rescue files are not on this PC.";
        }
    }

    [RescueFilesFact]
    public void IncidentFiles_AreHandledSafely_ByThisBuild()
    {
        var source = RescueFolder()!;

        // The file moved aside that day (its log was lost then): unreadable without it, so it is set aside again untouched.
        var corrupt = Directory.GetFiles(source, Store.FileName + ".corrupt-*").Single(f => !f.EndsWith("-wal") && !f.EndsWith("-shm"));
        var dir = NewDir();
        File.Copy(corrupt, DbPath(dir));
        var bytes = File.ReadAllBytes(DbPath(dir));
        Assert.Equal(7, Store.FileVersion(DbPath(dir)));
        using (var store = Store.Open(dir))
        {
            Assert.NotNull(store.MovedAsidePath);
            Assert.Equal(bytes, File.ReadAllBytes(store.MovedAsidePath!));
        }
        Assert.Empty(Directory.GetFiles(dir, Store.FileName + ".v*.bak")); // never migrated
        Directory.Delete(dir, true);

        // The database, log and index in the folder now: opened as they are.
        var current = NewDir();
        foreach (var name in new[] { "", "-wal", "-shm" })
            if (File.Exists(Path.Combine(source, Store.FileName + name)))
                File.Copy(Path.Combine(source, Store.FileName + name), DbPath(current) + name);
        if (Store.FileVersion(DbPath(current)) > Migrations.Latest)
            Assert.Throws<DataTooNewException>(() => Store.Open(current));
        else
            using (var store = Store.Open(current)) Assert.Null(store.MovedAsidePath);
        Directory.Delete(current, true);
    }
}
