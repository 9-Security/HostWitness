using Microsoft.Data.Sqlite;
using WinDFIR.Core.Entities;
using WinDFIR.Core.Index;
using WinDFIR.Core.Snapshot;
using Xunit;

namespace WinDFIR.Tests;

/// <summary>
/// Hardening of the SQLite read path against untrusted exports: no files created beside the evidence (WAL),
/// no lingering file handles, malformed rows skipped without duplicates, and crafted schemas rejected.
/// </summary>
public class SqliteExportSourceTests : IDisposable
{
    private readonly string _directory =
        Path.Combine(Path.GetTempPath(), "HostWitness_SqliteSource_" + Guid.NewGuid().ToString("N")[..8]);

    public SqliteExportSourceTests() => Directory.CreateDirectory(_directory);

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_directory, recursive: true); } catch { /* ignore */ }
    }

    private string DbPath => Path.Combine(_directory, "evidence.db");

    private static SqliteConnection OpenWriter(string dbPath)
    {
        var conn = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = dbPath, Pooling = false }.ConnectionString);
        conn.Open();
        return conn;
    }

    private static void Execute(SqliteConnection conn, string sql)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    private static void Execute(string dbPath, string sql)
    {
        using var conn = OpenWriter(dbPath);
        Execute(conn, sql);
    }

    private static InMemoryActivityIndex Events(int count)
    {
        var index = new InMemoryActivityIndex(1000);
        var t0 = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        for (var i = 0; i < count; i++)
        {
            index.AddEvent(new ActivityEvent
            {
                Timestamp = t0.AddMinutes(i),
                Category = "File",
                Action = "Open",
                Summary = $"Event {i}",
                Evidence = new List<EvidenceRef>()
            });
        }
        return index;
    }

    private static string Json(int i) => SessionPersistence.SerializeEventToJson(new ActivityEvent
    {
        Timestamp = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddMinutes(i),
        Category = "File",
        Action = "Open",
        Summary = $"Event {i}",
        Evidence = new List<EvidenceRef>()
    }).Replace("'", "''");

    private static string Sha256(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(stream));
    }

    private string[] DirectoryListing() =>
        Directory.GetFiles(_directory).Select(Path.GetFileName).OrderBy(n => n, StringComparer.Ordinal).ToArray()!;

    [Fact]
    public void Load_ReleasesFileHandle_SoEvidenceCanBeMovedOrDeleted()
    {
        SqliteIndexPersistence.Export(Events(3), DbPath);
        SqliteConnection.ClearAllPools();

        Assert.Equal(3, SqliteIndexPersistence.LoadEvents(DbPath).Count);

        // No ClearAllPools here: a pooled read connection used to keep the file locked.
        File.Delete(DbPath);
        Assert.False(File.Exists(DbPath));
    }

    [Fact]
    public void Load_WalModeDatabase_CreatesNoSidecarFiles()
    {
        SqliteIndexPersistence.Export(Events(3), DbPath);
        Execute(DbPath, "PRAGMA journal_mode=WAL;");
        SqliteConnection.ClearAllPools();
        var listing = DirectoryListing();
        var hash = Sha256(DbPath);

        Assert.Equal(3, SqliteIndexPersistence.LoadEvents(DbPath).Count);
        Assert.Equal(3, SqliteIndexPersistence.CountEventsByTimeRange(DbPath, DateTime.MinValue, DateTime.MaxValue));

        Assert.Equal(listing, DirectoryListing());
        Assert.Equal(hash, Sha256(DbPath));
    }

    [Fact]
    public void Load_WalWithUncheckpointedData_ReadsItFromTheCopyWithoutTouchingEvidence()
    {
        SqliteIndexPersistence.Export(Events(2), DbPath);
        using var writer = OpenWriter(DbPath);
        Execute(writer, "PRAGMA journal_mode=WAL; PRAGMA wal_autocheckpoint=0;");
        Execute(writer, $"INSERT INTO [events] ([timestamp],[category],[data]) VALUES ('2026-02-01T00:00:00.0000000Z','File','{Json(99)}');");
        var walHash = Sha256(DbPath + "-wal");
        var dbHash = Sha256(DbPath);

        var loaded = SqliteIndexPersistence.LoadEvents(DbPath);

        Assert.Equal(3, loaded.Count);
        Assert.Contains(loaded, e => e.Summary == "Event 99");
        Assert.Equal(dbHash, Sha256(DbPath));
        Assert.Equal(walHash, Sha256(DbPath + "-wal"));
    }

    [Fact]
    public void Load_SkipsMalformedAndNullRows_WithoutDuplicates()
    {
        Execute(DbPath,
            "CREATE TABLE [events] ([id] INTEGER PRIMARY KEY, [timestamp] TEXT, [category] TEXT, [data]);" +
            $"INSERT INTO [events] ([timestamp],[category],[data]) VALUES " +
            $"('2026-01-01T00:00:00Z','File','{Json(0)}'), ('2026-01-01T00:01:00Z','File','not json')," +
            $"('2026-01-01T00:02:00Z','File',NULL), ('2026-01-01T00:03:00Z','File',x'00ff')," +
            $"('2026-01-01T00:04:00Z','File','{Json(4)}');");

        var loaded = SqliteIndexPersistence.LoadEvents(DbPath);

        Assert.Equal(new[] { "Event 0", "Event 4" }, loaded.Select(e => e.Summary).ToArray());
    }

    [Fact]
    public void Load_GeneratedColumn_IsRejectedBeforeAnyRowIsMaterialized()
    {
        // An 8 KB file whose generated column would expand to hundreds of MB per row on read.
        Execute(DbPath,
            "CREATE TABLE [events] ([id] INTEGER PRIMARY KEY, [timestamp] TEXT, [category] TEXT, " +
            "[data] TEXT GENERATED ALWAYS AS (hex(zeroblob(400000000))) VIRTUAL);" +
            "INSERT INTO [events] ([timestamp],[category]) VALUES ('2026-01-01T00:00:00Z','File');");

        var ex = Assert.Throws<InvalidDataException>(() => SqliteIndexPersistence.LoadEvents(DbPath));
        Assert.Contains("not a HostWitness export", ex.Message);
    }

    [Fact]
    public void Load_MissingRequiredColumn_IsRejected()
    {
        Execute(DbPath, "CREATE TABLE [events] ([id] INTEGER PRIMARY KEY, [timestamp] TEXT);");

        Assert.Throws<InvalidDataException>(() => SqliteIndexPersistence.LoadEvents(DbPath));
    }

    [Fact]
    public void Load_ValueLargerThanCap_FailsInsteadOfAllocating()
    {
        SqliteIndexPersistence.Export(Events(1), DbPath);
        var oversized = SqliteExportSource_MaxValueBytes + 1024;
        Execute(DbPath, $"INSERT INTO [events] ([timestamp],[category],[data]) VALUES ('2026-03-01T00:00:00Z','File', CAST(zeroblob({oversized}) AS TEXT));");

        Assert.ThrowsAny<SqliteException>(() => SqliteIndexPersistence.LoadEvents(DbPath));
    }

    [Fact]
    public void Load_HugeSchemaVersion_MessageIsBounded()
    {
        SqliteIndexPersistence.Export(Events(1), DbPath);
        Execute(DbPath, $"UPDATE [meta] SET [value] = '{new string('x', 100_000)}' WHERE [key] = 'schema_version';");

        var ex = Assert.Throws<NotSupportedException>(() => SqliteIndexPersistence.LoadEvents(DbPath));
        Assert.True(ex.Message.Length < 400, $"message length {ex.Message.Length}");
    }

    // Mirrors SqliteExportSource.MaxValueBytes (internal to Core).
    private const int SqliteExportSource_MaxValueBytes = 16 * 1024 * 1024;
}
