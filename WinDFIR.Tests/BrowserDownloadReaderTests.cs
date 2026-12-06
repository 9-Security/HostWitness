using Microsoft.Data.Sqlite;
using WinDFIR.Core.Detection.Hunts;
using WinDFIR.Providers;
using Xunit;

namespace WinDFIR.Tests;

/// <summary>Download records from minimal Chromium and Firefox history schemas (columns vary across versions).</summary>
public class BrowserDownloadReaderTests
{
    private static readonly BrowserDownloadReader.Context Ctx = new("Chrome", "bob", "Default", @"C:\Users\bob\AppData\Local\Google\Chrome\User Data\Default\History");

    // 2026-11-20 09:00:00 UTC in Chromium time (microseconds since 1601-01-01).
    private static readonly long ChromeStart = (new DateTime(2026, 11, 20, 9, 0, 0, DateTimeKind.Utc).ToFileTimeUtc()) / 10;

    private static SqliteConnection Open(params string[] statements)
    {
        SQLitePCL.Batteries_V2.Init();
        var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();
        foreach (var sql in statements)
        {
            using var command = connection.CreateCommand();
            command.CommandText = sql;
            command.ExecuteNonQuery();
        }
        return connection;
    }

    [Fact]
    public void Chromium_ReadsPathFinalUrlAndState()
    {
        using var db = Open(
            "CREATE TABLE downloads (id INTEGER PRIMARY KEY, current_path TEXT, target_path TEXT, start_time INTEGER, end_time INTEGER, " +
            "received_bytes INTEGER, state INTEGER, danger_type INTEGER, mime_type TEXT, referrer TEXT, tab_url TEXT)",
            "CREATE TABLE downloads_url_chains (id INTEGER, chain_index INTEGER, url TEXT)",
            $"INSERT INTO downloads VALUES (7, 'C:\\Users\\bob\\Downloads\\a.exe.crdownload', 'C:\\Users\\bob\\Downloads\\a.exe', {ChromeStart}, {ChromeStart + 4_000_000}, 1024, 1, 1, 'application/x-msdownload', 'https://ref.test/', 'https://tab.test/')",
            "INSERT INTO downloads_url_chains VALUES (7, 0, 'https://first.test/a'), (7, 1, 'https://cdn.test/a.exe')");

        var download = Assert.Single(BrowserDownloadReader.ReadChromium(db, Ctx));

        Assert.True(BrowserDownload.Is(download));
        Assert.Equal(new DateTime(2026, 11, 20, 9, 0, 0, DateTimeKind.Utc), download.Timestamp);
        Assert.Equal(@"C:\Users\bob\Downloads\a.exe", download.Fields[BrowserDownload.FieldTargetPath]);
        Assert.Equal("https://cdn.test/a.exe", download.Fields[BrowserDownload.FieldUrl]); // last link of the redirect chain
        Assert.Equal("Complete", download.Fields[BrowserDownload.FieldState]);
        Assert.Equal("Dangerous file", download.Fields[BrowserDownload.FieldDangerType]);
        Assert.Equal("2026-11-20T09:00:04.0000000Z", download.Fields[BrowserDownload.FieldEndTime]);
        Assert.Equal("Browser download: a.exe from cdn.test", download.Summary);
    }

    [Fact]
    public void Chromium_OlderSchemaWithoutOptionalColumns_StillReads()
    {
        using var db = Open(
            "CREATE TABLE downloads (id INTEGER PRIMARY KEY, current_path TEXT, start_time INTEGER)",
            $"INSERT INTO downloads VALUES (1, 'C:\\Users\\bob\\Downloads\\b.msi', {ChromeStart})",
            $"INSERT INTO downloads VALUES (2, 'C:\\Users\\bob\\Downloads\\zero.msi', 0)");

        var download = Assert.Single(BrowserDownloadReader.ReadChromium(db, Ctx)); // the row without a start time is skipped

        Assert.Equal(@"C:\Users\bob\Downloads\b.msi", download.Fields[BrowserDownload.FieldTargetPath]);
        Assert.Equal("", download.Fields[BrowserDownload.FieldUrl]);
    }

    [Fact]
    public void Chromium_NoDownloadsTable_ReadsNothing()
    {
        using var db = Open("CREATE TABLE urls (id INTEGER)");
        Assert.Empty(BrowserDownloadReader.ReadChromium(db, Ctx));
    }

    [Fact]
    public void Firefox_ReadsDestinationAnnotationAndMetadata()
    {
        var addedMicros = new DateTimeOffset(2026, 11, 20, 9, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds() * 1000;
        var endMillis = addedMicros / 1000 + 2000;
        using var db = Open(
            "CREATE TABLE moz_places (id INTEGER PRIMARY KEY, url TEXT)",
            "CREATE TABLE moz_anno_attributes (id INTEGER PRIMARY KEY, name TEXT)",
            "CREATE TABLE moz_annos (id INTEGER PRIMARY KEY, place_id INTEGER, anno_attribute_id INTEGER, content TEXT, dateAdded INTEGER)",
            "INSERT INTO moz_places VALUES (3, 'https://dl.test/tool%20x.exe')",
            "INSERT INTO moz_anno_attributes VALUES (1, 'downloads/destinationFileURI'), (2, 'downloads/metaData')",
            $"INSERT INTO moz_annos VALUES (1, 3, 1, 'file:///C:/Users/bob/Downloads/tool%20x.exe', {addedMicros})",
            $"INSERT INTO moz_annos VALUES (2, 3, 2, '{{\"state\":1,\"endTime\":{endMillis},\"fileSize\":2048}}', {addedMicros})");

        var download = Assert.Single(BrowserDownloadReader.ReadFirefox(db, Ctx with { Browser = "Firefox" }));

        Assert.Equal(@"C:\Users\bob\Downloads\tool x.exe", download.Fields[BrowserDownload.FieldTargetPath]);
        Assert.Equal("https://dl.test/tool%20x.exe", download.Fields[BrowserDownload.FieldUrl]);
        Assert.Equal("Complete", download.Fields[BrowserDownload.FieldState]);
        Assert.Equal(2048L, download.Fields[BrowserDownload.FieldReceivedBytes]);
        Assert.Equal("2026-11-20T09:00:02.0000000Z", download.Fields[BrowserDownload.FieldEndTime]);
    }

    [Theory]
    [InlineData(-1L)]
    [InlineData(long.MaxValue)]
    [InlineData(1L)] // 1601: before 2000, treated as unset
    public void ChromiumTime_OutOfRange_IsDropped(long value) => Assert.Null(BrowserDownloadReader.ChromiumTime(value));

    [Fact]
    public void Chromium_DownloadsAsAView_IsNotRead()
    {
        // A hostile History could make "downloads" an endless recursive view; only real tables are read.
        using var db = Open(
            "CREATE TABLE real_downloads (id INTEGER PRIMARY KEY, current_path TEXT, start_time INTEGER)",
            $"INSERT INTO real_downloads VALUES (1, 'C:\\Users\\bob\\Downloads\\b.msi', {ChromeStart})",
            "CREATE VIEW downloads AS SELECT * FROM real_downloads");

        Assert.Empty(BrowserDownloadReader.ReadChromium(db, Ctx));
    }

    [Fact]
    public void Chromium_OverlongPath_IsCutInSql()
    {
        using var db = Open(
            "CREATE TABLE downloads (id INTEGER PRIMARY KEY, current_path TEXT, start_time INTEGER)",
            $"INSERT INTO downloads VALUES (1, 'C:\\' || printf('%.*c', 100000, 'a') || '.exe', {ChromeStart})");

        var download = Assert.Single(BrowserDownloadReader.ReadChromium(db, Ctx));
        Assert.True(((string)download.Fields[BrowserDownload.FieldTargetPath]).Length <= 8_192);
    }
}

