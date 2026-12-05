using System.Globalization;
using System.Text;
using Microsoft.Data.Sqlite;
using WinDFIR.Core.Entities;
using WinDFIR.Core.Index;

namespace WinDFIR.Core.Snapshot;

/// <summary>
/// Export and load activity index to/from SQLite for offline query and persistence.
/// </summary>
/// <remarks>
/// Read paths never modify the database or create files beside it: <see cref="SqliteExportSource"/> opens it
/// read-only and unpooled (reading a WAL-mode database from a private temp copy), no migration is run, a
/// database written by a newer schema version is refused rather than reinterpreted, and an events table
/// that does not look like an export (generated columns, missing columns, virtual table) is rejected. A
/// legacy (v1) export without the <c>category</c> column is read as-is, with category filtering done in memory.
/// </remarks>
public static class SqliteIndexPersistence
{
    internal const string TableName = "events";
    internal const string MetaTableName = "meta";
    private const string ColId = "id";
    internal const string ColTimestamp = "timestamp";
    internal const string ColCategory = "category";
    internal const string ColData = "data";
    internal const string SchemaVersionKey = "schema_version";

    /// <summary>Schema version written by <see cref="Export"/> and the newest version this build can read.</summary>
    public const int CurrentSchemaVersion = 2;

    /// <summary>Rows per multi-INSERT batch (must keep total bound parameters under SQLite limits).</summary>
    private const int ExportBatchRowCount = 120;

    /// <summary>
    /// Deletes an existing database and its WAL/SHM/journal sidecar files before overwriting. A stale
    /// "-wal"/"-journal" left by a crashed run can otherwise be replayed against the freshly created
    /// database and corrupt it, so they must be removed together with the main file.
    /// </summary>
    private static void DeleteDatabaseFiles(string dbPath)
    {
        foreach (var suffix in new[] { "", "-wal", "-shm", "-journal" })
        {
            var path = dbPath + suffix;
            if (File.Exists(path))
                File.Delete(path);
        }
    }

    private static string BuildConnectionString(string dbPath, SqliteOpenMode mode)
    {
        if (string.IsNullOrWhiteSpace(dbPath) || dbPath.IndexOf(';') >= 0)
            throw new ArgumentException("Invalid database path.", nameof(dbPath));
        return new SqliteConnectionStringBuilder { DataSource = dbPath, Mode = mode }.ConnectionString;
    }

    /// <summary>Exports all events from the index to a SQLite database file. Overwrites existing file.</summary>
    /// <returns>Number of events written.</returns>
    public static int Export(IActivityIndex index, string dbPath)
    {
        var connectionString = BuildConnectionString(dbPath, SqliteOpenMode.ReadWriteCreate);
        DeleteDatabaseFiles(dbPath);

        using var conn = new SqliteConnection(connectionString);
        conn.Open();
        CreateSchema(conn);
        using var tx = conn.BeginTransaction();

        var count = 0;
        var batch = new List<ActivityEvent>(ExportBatchRowCount);
        foreach (var e in index.GetEventsByTimeRange(DateTime.MinValue, DateTime.MaxValue))
        {
            batch.Add(e);
            if (batch.Count < ExportBatchRowCount)
                continue;

            count += ExecuteInsertBatch(conn, tx, batch);
            batch.Clear();
        }

        if (batch.Count > 0)
            count += ExecuteInsertBatch(conn, tx, batch);

        tx.Commit();

        return count;
    }

    /// <summary>
    /// Loads all events from a SQLite database (created by Export). Returns an empty list if the file is
    /// missing or is not a HostWitness export.
    /// </summary>
    /// <exception cref="NotSupportedException">The database was written by a newer, unsupported schema version.</exception>
    /// <exception cref="InvalidDataException">The events table does not have the layout of a HostWitness export.</exception>
    public static List<ActivityEvent> LoadEvents(string dbPath)
    {
        return LoadEventsByTimeRange(dbPath, DateTime.MinValue, DateTime.MaxValue, category: null);
    }

    /// <summary>Loads events from SQLite filtered by category (full time range).</summary>
    /// <exception cref="NotSupportedException">The database was written by a newer, unsupported schema version.</exception>
    /// <exception cref="InvalidDataException">The events table does not have the layout of a HostWitness export.</exception>
    public static List<ActivityEvent> LoadEventsByCategory(string dbPath, string category)
    {
        return LoadEventsByTimeRange(dbPath, DateTime.MinValue, DateTime.MaxValue, category);
    }

    /// <summary>Loads events from SQLite within the given time range (inclusive). Optional category filter.</summary>
    /// <exception cref="NotSupportedException">The database was written by a newer, unsupported schema version.</exception>
    /// <exception cref="InvalidDataException">The events table does not have the layout of a HostWitness export.</exception>
    public static List<ActivityEvent> LoadEventsByTimeRange(string dbPath, DateTime startUtc, DateTime endUtc, string? category = null)
    {
        return EnumerateEventsByTimeRange(dbPath, startUtc, endUtc, category).ToList();
    }

    /// <summary>
    /// Streams events from SQLite within the given time range (inclusive). Optional category filter.
    /// Use this for large databases to avoid one-shot allocations; it reads everything over one connection.
    /// IMPORTANT: the returned sequence owns an open SQLite connection/reader. Enumerate it fully (e.g.
    /// <c>foreach</c> or <c>ToList()</c>) or dispose the enumerator; abandoning it mid-stream leaks the
    /// connection (and any temporary working copy) until finalization.
    /// </summary>
    /// <exception cref="NotSupportedException">The database was written by a newer, unsupported schema version (thrown on enumeration).</exception>
    /// <exception cref="InvalidDataException">The events table does not have the layout of a HostWitness export (thrown on enumeration).</exception>
    public static IEnumerable<ActivityEvent> EnumerateEventsByTimeRange(string dbPath, DateTime startUtc, DateTime endUtc, string? category = null)
    {
        using var source = SqliteExportSource.Open(dbPath);
        if (source is null)
            yield break;

        foreach (var ev in ReadEvents(source, startUtc, endUtc, category, offset: 0, limit: null))
            yield return ev;
    }

    /// <summary>
    /// Loads a single page from SQLite (ordered by timestamp asc).
    /// </summary>
    /// <remarks>
    /// <paramref name="offset"/> and <paramref name="limit"/> count stored rows, and rows whose JSON cannot be
    /// parsed are dropped, so a page can hold fewer than <paramref name="limit"/> events before the end is
    /// reached. Do not advance the offset by the number of events returned; to read a whole database use
    /// <see cref="EnumerateEventsByTimeRange"/> instead. (For a legacy v1 database with a category filter the
    /// offset counts matching events.)
    /// </remarks>
    /// <exception cref="NotSupportedException">The database was written by a newer, unsupported schema version.</exception>
    /// <exception cref="InvalidDataException">The events table does not have the layout of a HostWitness export.</exception>
    public static List<ActivityEvent> LoadEventsPage(
        string dbPath,
        DateTime startUtc,
        DateTime endUtc,
        int offset,
        int limit,
        string? category = null)
    {
        if (limit <= 0 || offset < 0)
            return new List<ActivityEvent>();

        using var source = SqliteExportSource.Open(dbPath);
        if (source is null)
            return new List<ActivityEvent>();

        return ReadEvents(source, startUtc, endUtc, category, offset, limit).ToList();
    }

    /// <exception cref="NotSupportedException">The database was written by a newer, unsupported schema version.</exception>
    /// <exception cref="InvalidDataException">The events table does not have the layout of a HostWitness export.</exception>
    public static int CountEventsByTimeRange(string dbPath, DateTime startUtc, DateTime endUtc, string? category = null)
    {
        var filter = NormalizeCategoryFilter(category);

        using var source = SqliteExportSource.Open(dbPath);
        if (source is null)
            return 0;

        // Legacy v1 database without a category column: the category is only inside the JSON payload.
        if (filter is not null && !source.HasCategoryColumn)
            return ReadEvents(source, startUtc, endUtc, filter, offset: 0, limit: null).Count();

        var sql = $"SELECT COUNT(1) FROM [{TableName}] WHERE [{ColTimestamp}] >= @start AND [{ColTimestamp}] <= @end AND typeof([{ColData}]) = 'text'";
        if (filter is not null)
            sql += $" AND [{ColCategory}] = @category";

        using var cmd = source.Connection.CreateCommand();
        cmd.CommandText = sql;
        cmd.Parameters.AddWithValue("@start", startUtc.ToString("O"));
        cmd.Parameters.AddWithValue("@end", endUtc.ToString("O"));
        if (filter is not null)
            cmd.Parameters.AddWithValue("@category", filter);
        return Convert.ToInt32(cmd.ExecuteScalar() ?? 0, CultureInfo.InvariantCulture);
    }

    private static string? NormalizeCategoryFilter(string? category) =>
        string.IsNullOrWhiteSpace(category) ? null : category.Trim();

    /// <summary>
    /// Shared query over an open source. Only rows whose <c>data</c> is text are read (NULL or non-text rows
    /// are skipped, not fatal). Category filtering and paging run in SQL when the database has a category
    /// column; for a legacy v1 database both run in memory over the parsed events.
    /// </summary>
    private static IEnumerable<ActivityEvent> ReadEvents(
        SqliteExportSource source,
        DateTime startUtc,
        DateTime endUtc,
        string? category,
        int offset,
        int? limit)
    {
        var filter = NormalizeCategoryFilter(category);
        var filterInMemory = filter is not null && !source.HasCategoryColumn;
        var pageInSql = limit.HasValue && !filterInMemory;

        var sql = new StringBuilder(
            $"SELECT [{ColData}] FROM [{TableName}] WHERE [{ColTimestamp}] >= @start AND [{ColTimestamp}] <= @end AND typeof([{ColData}]) = 'text'");
        if (filter is not null && source.HasCategoryColumn)
            sql.Append($" AND [{ColCategory}] = @category");
        sql.Append($" ORDER BY [{ColTimestamp}]");
        if (pageInSql)
            sql.Append(" LIMIT @limit OFFSET @offset");

        using var cmd = source.Connection.CreateCommand();
        cmd.CommandText = sql.ToString();
        cmd.Parameters.AddWithValue("@start", startUtc.ToString("O"));
        cmd.Parameters.AddWithValue("@end", endUtc.ToString("O"));
        if (filter is not null && source.HasCategoryColumn)
            cmd.Parameters.AddWithValue("@category", filter);
        if (pageInSql)
        {
            cmd.Parameters.AddWithValue("@limit", limit!.Value);
            cmd.Parameters.AddWithValue("@offset", offset);
        }

        var skipped = 0;
        var taken = 0;
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            if (reader.IsDBNull(0))
                continue;

            var ev = SnapshotImporter.ParseEventFromJson(reader.GetString(0));
            if (ev is null)
                continue;

            if (filterInMemory)
            {
                if (!string.Equals(ev.Category, filter, StringComparison.Ordinal))
                    continue;
                if (skipped < offset)
                {
                    skipped++;
                    continue;
                }
                if (limit.HasValue && taken >= limit.Value)
                    yield break;
            }

            taken++;
            yield return ev;
        }
    }

    private static int ExecuteInsertBatch(SqliteConnection conn, SqliteTransaction tx, List<ActivityEvent> batch)
    {
        if (batch.Count == 0)
            return 0;

        var sb = new StringBuilder(batch.Count * 64);
        sb.Append($"INSERT INTO [{TableName}] ([{ColTimestamp}], [{ColCategory}], [{ColData}]) VALUES ");
        for (var i = 0; i < batch.Count; i++)
        {
            if (i > 0)
                sb.Append(',');
            sb.Append($"(@ts{i},@cat{i},@data{i})");
        }

        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = sb.ToString();
        for (var i = 0; i < batch.Count; i++)
        {
            var e = batch[i];
            cmd.Parameters.AddWithValue($"@ts{i}", e.Timestamp.ToString("O"));
            cmd.Parameters.AddWithValue($"@cat{i}", e.Category ?? string.Empty);
            cmd.Parameters.AddWithValue($"@data{i}", SessionPersistence.SerializeEventToJson(e));
        }

        cmd.ExecuteNonQuery();
        return batch.Count;
    }


    private static void UpsertMeta(SqliteConnection conn, string key, string value)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = $"INSERT INTO [{MetaTableName}]([key],[value]) VALUES(@key,@value) ON CONFLICT([key]) DO UPDATE SET [value]=excluded.[value]";
        cmd.Parameters.AddWithValue("@key", key);
        cmd.Parameters.AddWithValue("@value", value);
        cmd.ExecuteNonQuery();
    }

    private static void CreateSchema(SqliteConnection conn)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = $@"
CREATE TABLE IF NOT EXISTS [{MetaTableName}] (
  [key] TEXT NOT NULL PRIMARY KEY,
  [value] TEXT NOT NULL
);
CREATE TABLE IF NOT EXISTS [{TableName}] (
  [{ColId}] INTEGER NOT NULL PRIMARY KEY AUTOINCREMENT,
  [{ColTimestamp}] TEXT NOT NULL,
  [{ColCategory}] TEXT NOT NULL,
  [{ColData}] TEXT NOT NULL
);
CREATE INDEX IF NOT EXISTS [idx_events_timestamp] ON [{TableName}] ([{ColTimestamp}]);
CREATE INDEX IF NOT EXISTS [idx_events_category_timestamp] ON [{TableName}] ([{ColCategory}], [{ColTimestamp}]);
";
        cmd.ExecuteNonQuery();
        UpsertMeta(conn, SchemaVersionKey, CurrentSchemaVersion.ToString(CultureInfo.InvariantCulture));
    }
}
