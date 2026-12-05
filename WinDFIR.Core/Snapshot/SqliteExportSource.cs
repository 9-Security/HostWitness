using System.Globalization;
using Microsoft.Data.Sqlite;
using SQLitePCL;

namespace WinDFIR.Core.Snapshot;

/// <summary>
/// A validated, read-only connection to a HostWitness SQLite export that never touches the evidence file or its
/// directory.
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item>Connections are unpooled, so no handle (and no file lock) outlives the read.</item>
/// <item>A WAL-mode database, or one with a <c>-wal</c> file beside it, is read from a private temp copy of
/// the database and its <c>-wal</c>: SQLite creates <c>-shm</c>/<c>-wal</c> sidecars next to a WAL database
/// even when it is opened read-only, which would contaminate the evidence directory.</item>
/// <item>The <c>events</c> table must be an ordinary table with the expected columns and no generated
/// columns (a generated column can make an 8 KB file expand to hundreds of MB on read), and every string or
/// blob is capped at <see cref="MaxValueBytes"/>.</item>
/// </list>
/// </remarks>
internal sealed class SqliteExportSource : IDisposable
{
    /// <summary>Largest single string/blob SQLite may materialize on these connections.</summary>
    internal const int MaxValueBytes = 16 * 1024 * 1024;

    private const int SqliteHeaderLength = 100;
    private static readonly byte[] SqliteMagic = "SQLite format 3\0"u8.ToArray();

    private readonly string? _workingDirectory;

    private SqliteExportSource(SqliteConnection connection, bool hasCategoryColumn, string? workingDirectory)
    {
        Connection = connection;
        HasCategoryColumn = hasCategoryColumn;
        _workingDirectory = workingDirectory;
    }

    public SqliteConnection Connection { get; }

    /// <summary>False for a legacy v1 export, whose category exists only inside each row's JSON.</summary>
    public bool HasCategoryColumn { get; }

    /// <summary>
    /// Opens <paramref name="dbPath"/> for reading. Returns null when the file is missing or has no <c>events</c>
    /// table (not a HostWitness export).
    /// </summary>
    /// <exception cref="NotSupportedException">The schema version is newer than supported or unrecognized.</exception>
    /// <exception cref="InvalidDataException">The <c>events</c> table does not have the layout of an export.</exception>
    public static SqliteExportSource? Open(string dbPath)
    {
        if (!File.Exists(dbPath))
            return null;

        string? workingDirectory = null;
        SqliteConnection? connection = null;
        try
        {
            var openPath = dbPath;
            if (NeedsWorkingCopy(dbPath))
                (workingDirectory, openPath) = CreateWorkingCopy(dbPath);

            connection = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = openPath,
                Mode = SqliteOpenMode.ReadOnly,
                Pooling = false
            }.ConnectionString);
            connection.Open();
            raw.sqlite3_limit(connection.Handle, raw.SQLITE_LIMIT_LENGTH, MaxValueBytes);

            if (!IsOrdinaryTable(connection, SqliteIndexPersistence.TableName))
            {
                connection.Dispose();
                DeleteWorkingDirectory(workingDirectory);
                return null;
            }

            EnsureSupportedSchemaVersion(ReadSchemaVersion(connection), dbPath);
            var hasCategoryColumn = ValidateEventsTable(connection, dbPath);
            return new SqliteExportSource(connection, hasCategoryColumn, workingDirectory);
        }
        catch
        {
            connection?.Dispose();
            DeleteWorkingDirectory(workingDirectory);
            throw;
        }
    }

    public void Dispose()
    {
        Connection.Dispose();
        DeleteWorkingDirectory(_workingDirectory);
    }

    /// <summary>True for a WAL-mode database (header bytes 18/19 = 2) or when a <c>-wal</c> file sits beside it.</summary>
    private static bool NeedsWorkingCopy(string dbPath)
    {
        if (File.Exists(dbPath + "-wal"))
            return true;

        var header = new byte[SqliteHeaderLength];
        int read;
        using (var stream = new FileStream(dbPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            read = stream.ReadAtLeast(header, SqliteHeaderLength, throwOnEndOfStream: false);

        if (read < SqliteHeaderLength || !header.AsSpan(0, SqliteMagic.Length).SequenceEqual(SqliteMagic))
            return false; // Not a SQLite database: the open fails cleanly without creating anything.

        return header[18] == 2 || header[19] == 2;
    }

    private static (string WorkingDirectory, string OpenPath) CreateWorkingCopy(string dbPath)
    {
        var workingDirectory = Path.Combine(Path.GetTempPath(), "HostWitness_sqlite_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(workingDirectory);
        try
        {
            var openPath = Path.Combine(workingDirectory, "export.db");
            CopyShared(dbPath, openPath);
            if (File.Exists(dbPath + "-wal"))
                CopyShared(dbPath + "-wal", openPath + "-wal");
            return (workingDirectory, openPath);
        }
        catch
        {
            DeleteWorkingDirectory(workingDirectory);
            throw;
        }
    }

    /// <summary>Copies while allowing other readers/writers, so a file another tool holds open can still be read.</summary>
    private static void CopyShared(string source, string destination)
    {
        using var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        input.CopyTo(output);
    }

    private static void DeleteWorkingDirectory(string? workingDirectory)
    {
        if (workingDirectory is null)
            return;
        try
        {
            Directory.Delete(workingDirectory, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Best effort: a leftover temp copy is harmless and never touches the evidence location.
        }
    }

    private static bool IsOrdinaryTable(SqliteConnection connection, string tableName)
    {
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT [sql] FROM sqlite_master WHERE type='table' AND name=@name LIMIT 1";
        cmd.Parameters.AddWithValue("@name", tableName);
        var sql = cmd.ExecuteScalar() as string;
        return sql is not null && !sql.TrimStart().StartsWith("CREATE VIRTUAL", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Returns whether a category column exists; throws when the table cannot be an export.</summary>
    private static bool ValidateEventsTable(SqliteConnection connection, string dbPath)
    {
        var columns = ReadColumns(connection, SqliteIndexPersistence.TableName);
        var generated = columns.FirstOrDefault(c => c.Hidden != 0);
        if (generated.Name is not null)
            throw NotAnExport(dbPath, $"column '{SnapshotFormat.DescribeForMessage(generated.Name)}' is generated or hidden");

        foreach (var required in new[] { SqliteIndexPersistence.ColTimestamp, SqliteIndexPersistence.ColData })
        {
            if (!columns.Any(c => string.Equals(c.Name, required, StringComparison.OrdinalIgnoreCase)))
                throw NotAnExport(dbPath, $"required column '{required}' is missing");
        }

        return columns.Any(c => string.Equals(c.Name, SqliteIndexPersistence.ColCategory, StringComparison.OrdinalIgnoreCase));
    }

    private static List<(string? Name, long Hidden)> ReadColumns(SqliteConnection connection, string tableName)
    {
        var columns = new List<(string? Name, long Hidden)>();
        using var cmd = connection.CreateCommand();
        // table_xinfo also lists generated columns; its last column "hidden" is 0 for ordinary columns.
        cmd.CommandText = $"PRAGMA table_xinfo([{tableName}])";
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            var name = reader.IsDBNull(1) ? null : reader.GetString(1);
            var hidden = reader.IsDBNull(6) ? 0 : reader.GetInt64(6);
            columns.Add((name, hidden));
        }
        return columns;
    }

    private static string? ReadSchemaVersion(SqliteConnection connection)
    {
        var meta = SqliteIndexPersistence.MetaTableName;
        if (!IsOrdinaryTable(connection, meta))
            return null;
        if (ReadColumns(connection, meta).Any(c => c.Hidden != 0))
            throw new NotSupportedException("SQLite database has an unexpected meta table (generated columns); it was not created by HostWitness.");

        using var cmd = connection.CreateCommand();
        cmd.CommandText = $"SELECT [value] FROM [{meta}] WHERE [key]=@key LIMIT 1";
        cmd.Parameters.AddWithValue("@key", SqliteIndexPersistence.SchemaVersionKey);
        var value = cmd.ExecuteScalar();
        return value is null or DBNull ? null : Convert.ToString(value, CultureInfo.InvariantCulture);
    }

    private static void EnsureSupportedSchemaVersion(string? rawVersion, string dbPath)
    {
        // A missing version means a legacy export written before the meta table existed.
        if (string.IsNullOrWhiteSpace(rawVersion))
            return;

        var fileName = Path.GetFileName(dbPath);
        if (!int.TryParse(rawVersion.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var version))
        {
            throw new NotSupportedException(
                $"SQLite database '{fileName}' has an unrecognized schema version '{SnapshotFormat.DescribeForMessage(rawVersion)}'. " +
                "It was not created by a compatible version of HostWitness.");
        }

        if (version > SqliteIndexPersistence.CurrentSchemaVersion)
        {
            throw new NotSupportedException(
                $"SQLite database '{fileName}' uses schema version {version}, which is newer than this build of " +
                $"HostWitness supports (up to {SqliteIndexPersistence.CurrentSchemaVersion}). Open it with a newer version of HostWitness.");
        }
    }

    private static InvalidDataException NotAnExport(string dbPath, string reason) =>
        new($"SQLite database '{Path.GetFileName(dbPath)}' is not a HostWitness export: {reason}.");
}
