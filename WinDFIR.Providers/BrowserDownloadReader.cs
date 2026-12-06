using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using WinDFIR.Core.Detection.Hunts;
using WinDFIR.Core.Entities;
using WinDFIR.Core.Normalization;

namespace WinDFIR.Providers;

/// <summary>
/// Reads browser download records (where a file was saved, from which URL, when) from an already-copied history
/// database: Chromium <c>History</c> (<c>downloads</c> + <c>downloads_url_chains</c>) and Firefox
/// <c>places.sqlite</c> (<c>downloads/*</c> annotations). Columns are probed first: they differ across versions.
/// The database comes from the host under investigation, so it is treated as hostile: only real tables are read
/// (a view could hide an endless recursive query), every query has a row limit, text values are cut in SQL, and
/// every loop checks for cancellation.
/// </summary>
internal static class BrowserDownloadReader
{
    private const int MaxRows = 50_000;
    /// <summary>Redirect-chain rows read in total (a chain is normally a handful of links).</summary>
    private const int MaxUrlChainRows = MaxRows * 20;
    /// <summary>Longest path / URL kept (characters); longer values are cut in SQL.</summary>
    private const int MaxText = 8_192;
    /// <summary>Longest Firefox download metadata JSON parsed (it is normally under 200 bytes).</summary>
    private const int MaxMetadataJson = 4_096;
    private static readonly DateTime Earliest = new(2000, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    public sealed record Context(string Browser, string UserProfile, string BrowserProfile, string HistoryPath);

    public static List<ActivityEvent> ReadChromium(SqliteConnection connection, Context context, CancellationToken cancellationToken = default)
    {
        var events = new List<ActivityEvent>();
        var columns = Columns(connection, "downloads");
        if (!columns.Contains("id") || !columns.Contains("start_time") || !(columns.Contains("target_path") || columns.Contains("current_path")))
            return events;

        var urls = FinalUrls(connection, cancellationToken);
        // Column names come from this fixed list only (never from the database), so the SQL cannot be injected.
        string Col(string name) => columns.Contains(name) ? name : "NULL";
        string Text(string name) => columns.Contains(name) ? $"substr({name}, 1, {MaxText})" : "NULL";
        using var command = connection.CreateCommand();
        command.CommandText =
            $"SELECT id, {Text("target_path")}, {Text("current_path")}, start_time, {Col("end_time")}, {Col("received_bytes")}, " +
            $"{Col("state")}, {Col("danger_type")}, {Text("mime_type")}, {Text("referrer")}, {Text("tab_url")} " +
            $"FROM downloads ORDER BY start_time DESC LIMIT {MaxRows}";
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            cancellationToken.ThrowIfCancellationRequested();
            var id = reader.GetInt64(0);
            var path = FirstNonEmpty(StringAt(reader, 1), StringAt(reader, 2));
            if (path.Length == 0 || ChromiumTime(LongAt(reader, 3)) is not { } start)
                continue;
            var end = ChromiumTime(LongAt(reader, 4));
            var url = urls.GetValueOrDefault(id) ?? "";
            events.Add(CreateEvent(context, $"{context.HistoryPath}:downloads:{id}", id, start, path, url, end,
                ChromiumState(LongAt(reader, 6)), ChromiumDanger(LongAt(reader, 7)), StringAt(reader, 8),
                StringAt(reader, 9), StringAt(reader, 10), LongAt(reader, 5)));
        }
        return events;
    }

    public static List<ActivityEvent> ReadFirefox(SqliteConnection connection, Context context, CancellationToken cancellationToken = default)
    {
        var events = new List<ActivityEvent>();
        if (!Columns(connection, "moz_annos").Contains("content") || !Columns(connection, "moz_anno_attributes").Contains("name")
            || !Columns(connection, "moz_places").Contains("url"))
            return events;

        var metadata = new Dictionary<long, string>();
        using (var meta = connection.CreateCommand())
        {
            meta.CommandText =
                $"SELECT a.place_id, substr(a.content, 1, {MaxMetadataJson + 1}) FROM moz_annos a " +
                "JOIN moz_anno_attributes n ON n.id = a.anno_attribute_id " +
                $"WHERE n.name = 'downloads/metaData' LIMIT {MaxRows}";
            using var reader = meta.ExecuteReader();
            while (reader.Read())
            {
                cancellationToken.ThrowIfCancellationRequested();
                metadata[reader.GetInt64(0)] = StringAt(reader, 1);
            }
        }

        using var command = connection.CreateCommand();
        command.CommandText =
            $"SELECT a.place_id, substr(p.url, 1, {MaxText}), substr(a.content, 1, {MaxText}), a.dateAdded FROM moz_annos a " +
            "JOIN moz_anno_attributes n ON n.id = a.anno_attribute_id JOIN moz_places p ON p.id = a.place_id " +
            $"WHERE n.name = 'downloads/destinationFileURI' ORDER BY a.dateAdded DESC LIMIT {MaxRows}";
        using var rows = command.ExecuteReader();
        while (rows.Read())
        {
            cancellationToken.ThrowIfCancellationRequested();
            var placeId = rows.GetInt64(0);
            var path = FileUriToPath(StringAt(rows, 2));
            // dateAdded is PRTime: microseconds since the Unix epoch.
            if (path.Length == 0 || UnixMicroseconds(LongAt(rows, 3)) is not { } start)
                continue;
            var (end, state, size) = FirefoxMetadata(metadata.GetValueOrDefault(placeId));
            events.Add(CreateEvent(context, $"{context.HistoryPath}:moz_annos:{placeId}", placeId, start, path, StringAt(rows, 1),
                end, state, "", "", "", "", size));
        }
        return events;
    }

    private static ActivityEvent CreateEvent(Context context, string reference, long recordId, DateTime start, string path, string url,
        DateTime? end, string state, string danger, string mime, string referrer, string tabUrl, long? receivedBytes)
    {
        var fileName = Path.GetFileName(path.Replace('/', '\\').Split('\\').Last());
        var host = Uri.TryCreate(url, UriKind.Absolute, out var uri) ? uri.Host : "";
        var fields = new Dictionary<string, object>
        {
            [BrowserDownload.FieldTargetPath] = path,
            [BrowserDownload.FieldUrl] = url,
            [BrowserDownload.FieldState] = state,
            ["Url"] = url,
            ["HistoryDatabase"] = context.HistoryPath,
            ["RecordId"] = recordId,
            ["WebBrowser"] = context.Browser,
            ["UserProfile"] = context.UserProfile,
            ["BrowserProfile"] = context.BrowserProfile
        };
        if (end is { } e)
            fields[BrowserDownload.FieldEndTime] = e.ToString("O", CultureInfo.InvariantCulture);
        if (danger.Length > 0) fields[BrowserDownload.FieldDangerType] = danger;
        if (mime.Length > 0) fields[BrowserDownload.FieldMimeType] = mime;
        if (referrer.Length > 0) fields[BrowserDownload.FieldReferrer] = referrer;
        if (tabUrl.Length > 0) fields[BrowserDownload.FieldTabUrl] = tabUrl;
        if (receivedBytes is { } bytes) fields[BrowserDownload.FieldReceivedBytes] = bytes;

        return new ActivityEvent
        {
            Category = BrowserDownload.Category,
            Action = BrowserDownload.Action,
            Timestamp = start,
            Evidence = new List<EvidenceRef> { new("BrowserHistory", reference, null, start) },
            ObjectUrl = url.Length > 0 ? url : null,
            ObjectFile = KeyGenerator.GenerateFileKey(null, null, path, null),
            Summary = $"Browser download: {fileName}" + (host.Length > 0 ? $" from {host}" : ""),
            Fields = fields,
            Confidence = "High"
        };
    }

    /// <summary>Last URL of the redirect chain of each download that will be read.</summary>
    private static Dictionary<long, string> FinalUrls(SqliteConnection connection, CancellationToken cancellationToken)
    {
        var urls = new Dictionary<long, string>();
        var columns = Columns(connection, "downloads_url_chains");
        if (!columns.Contains("id") || !columns.Contains("url") || !columns.Contains("chain_index"))
            return urls;
        using var command = connection.CreateCommand();
        command.CommandText =
            $"SELECT id, substr(url, 1, {MaxText}) FROM downloads_url_chains " +
            $"WHERE id IN (SELECT id FROM downloads ORDER BY start_time DESC LIMIT {MaxRows}) " +
            $"ORDER BY id, chain_index LIMIT {MaxUrlChainRows}";
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (StringAt(reader, 1) is { Length: > 0 } url)
                urls[reader.GetInt64(0)] = url; // ordered by chain_index: the last one wins
        }
        return urls;
    }

    /// <summary>Column names of <paramref name="table"/>; empty unless it is a real table (not a view or missing).</summary>
    private static HashSet<string> Columns(SqliteConnection connection, string table)
    {
        var columns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using (var kind = connection.CreateCommand())
        {
            kind.CommandText = "SELECT type FROM sqlite_master WHERE name = $name";
            kind.Parameters.AddWithValue("$name", table);
            if (!string.Equals(kind.ExecuteScalar() as string, "table", StringComparison.OrdinalIgnoreCase))
                return columns;
        }
        using var command = connection.CreateCommand();
        command.CommandText = $"PRAGMA table_info({table})"; // fixed table names only
        using var reader = command.ExecuteReader();
        while (reader.Read())
            columns.Add(reader.GetString(1));
        return columns;
    }

    /// <summary>Chromium time: microseconds since 1601-01-01 UTC; 0 = not set. Out-of-range values are dropped.</summary>
    internal static DateTime? ChromiumTime(long? microseconds)
    {
        if (microseconds is not > 0)
            return null;
        try
        {
            var time = TimeNormalizer.FromFileTime(checked((ulong)microseconds.Value * 10UL));
            return time >= Earliest ? time : null;
        }
        catch (Exception ex) when (ex is OverflowException or ArgumentOutOfRangeException)
        {
            return null;
        }
    }

    private static DateTime? UnixMicroseconds(long? microseconds)
    {
        if (microseconds is not > 0)
            return null;
        try
        {
            var time = DateTimeOffset.FromUnixTimeMilliseconds(microseconds.Value / 1000).UtcDateTime;
            return time >= Earliest ? time : null;
        }
        catch (ArgumentOutOfRangeException)
        {
            return null;
        }
    }

    private static (DateTime? End, string State, long? Size) FirefoxMetadata(string? json)
    {
        if (string.IsNullOrWhiteSpace(json) || json.Length > MaxMetadataJson)
            return (null, "", null);
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            DateTime? end = null;
            if (root.TryGetProperty("endTime", out var endTime) && endTime.TryGetInt64(out var ms) && ms > 0 && ms < long.MaxValue / 1000)
                end = UnixMicroseconds(ms * 1000);
            var state = root.TryGetProperty("state", out var s) && s.TryGetInt32(out var code)
                ? code switch { 1 => "Complete", 0 => "In progress", 3 => "Cancelled", 4 => "Paused", _ => "Failed" }
                : "";
            long? size = root.TryGetProperty("fileSize", out var f) && f.TryGetInt64(out var bytes) ? bytes : null;
            return (end, state, size);
        }
        catch (JsonException)
        {
            return (null, "", null);
        }
    }

    internal static string FileUriToPath(string uri)
    {
        if (Uri.TryCreate(uri, UriKind.Absolute, out var parsed) && parsed.IsFile)
            return parsed.LocalPath;
        return "";
    }

    private static string ChromiumState(long? state) => state switch
    {
        0 => "In progress",
        1 => "Complete",
        2 => "Cancelled",
        3 or 4 => "Interrupted",
        null => "",
        _ => state.Value.ToString(CultureInfo.InvariantCulture)
    };

    private static string ChromiumDanger(long? danger) => danger switch
    {
        null or 0 => "",
        1 => "Dangerous file",
        2 => "Dangerous URL",
        3 => "Dangerous content",
        4 => "Maybe dangerous content",
        5 => "Uncommon content",
        6 => "User validated",
        7 => "Dangerous host",
        8 => "Potentially unwanted",
        _ => danger.Value.ToString(CultureInfo.InvariantCulture)
    };

    private static string FirstNonEmpty(string a, string b) => a.Length > 0 ? a : b;

    private static string StringAt(SqliteDataReader reader, int ordinal) =>
        reader.IsDBNull(ordinal) ? "" : Convert.ToString(reader.GetValue(ordinal), CultureInfo.InvariantCulture) ?? "";

    private static long? LongAt(SqliteDataReader reader, int ordinal)
    {
        if (reader.IsDBNull(ordinal))
            return null;
        try
        {
            return Convert.ToInt64(reader.GetValue(ordinal), CultureInfo.InvariantCulture);
        }
        catch (Exception ex) when (ex is FormatException or InvalidCastException or OverflowException)
        {
            return null;
        }
    }
}
