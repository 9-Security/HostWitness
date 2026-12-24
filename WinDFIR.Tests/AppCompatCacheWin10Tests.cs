using System.Text;
using WinDFIR.Providers;
using WinDFIR.Providers.Parsers;
using Xunit;

namespace WinDFIR.Tests;

/// <summary>
/// Synthetic Windows 10/11 AppCompatCache values (<c>10ts</c> entries). The real-hive check against AppCompatCacheParser
/// is <c>ShimCacheDifferentialTests</c>.
/// </summary>
public class AppCompatCacheWin10Tests
{
    private const string PackagedApp = "00000009\t0001659c004f0000\t0000000000000000\t8664\tMicrosoftWindows.CrossDevice\tcw5n1h2txyewy\t";

    [Theory]
    [InlineData(0x34)]
    [InlineData(0x30)]
    public void Parse_Win10Entries_KeepsPathAndTime_AndAPackagedAppWithoutTime(int headerSize)
    {
        var modified = new DateTime(2026, 3, 11, 14, 47, 54, DateTimeKind.Utc);
        var blob = Build(headerSize, (@"C:\Users\Public\tool.exe", modified), (PackagedApp, null));

        var entries = AppCompatCacheParser.Parse(blob, out var stoppedEarly);

        Assert.False(stoppedEarly);
        Assert.Equal(2, entries.Count);
        Assert.Equal(@"C:\Users\Public\tool.exe", entries[0].FilePath);
        Assert.Equal(modified, entries[0].LastModifiedUtc);
        Assert.Equal(PackagedApp, entries[1].FilePath);
        Assert.Null(entries[1].LastModifiedUtc);
        Assert.All(entries, e => Assert.Equal("Win10", e.ParseFormat));
    }

    [Fact]
    public void Parse_EntryRunningPastTheEnd_KeepsTheEntriesBeforeIt()
    {
        var blob = Build(0x34, (@"C:\a.exe", DateTime.UnixEpoch), (@"C:\b.exe", DateTime.UnixEpoch));
        var cut = blob[..^6];

        var entry = Assert.Single(AppCompatCacheParser.Parse(cut, out var stoppedEarly));
        Assert.Equal(@"C:\a.exe", entry.FilePath);
        Assert.True(stoppedEarly);
    }

    [Fact]
    public void Parse_ForgedEntrySize_StopsTheWalk()
    {
        var blob = Build(0x34, (@"C:\a.exe", DateTime.UnixEpoch), (@"C:\b.exe", DateTime.UnixEpoch));
        var second = 0x34 + 12 + BitConverter.ToInt32(blob, 0x34 + 8);
        BitConverter.GetBytes(int.MaxValue).CopyTo(blob, second + 8);

        var entry = Assert.Single(AppCompatCacheParser.Parse(blob, out var stoppedEarly));
        Assert.Equal(@"C:\a.exe", entry.FilePath);
        Assert.True(stoppedEarly);
    }

    [Fact]
    public void Provider_CacheNotReadToItsEnd_IsRecordedOnTheRawEvent()
    {
        var blob = Build(0x34, (@"C:\a.exe", DateTime.UnixEpoch), (@"C:\b.exe", DateTime.UnixEpoch))[..^6];

        var events = BuildEvents(blob);

        Assert.Equal(2, events.Count);
        Assert.Contains("stopped before the end", events[0].Fields["ShimCache_Truncated"]?.ToString(), StringComparison.Ordinal);
        Assert.False(events[1].Fields.ContainsKey("ShimCache_Truncated"));
    }

    [Fact]
    public void Provider_PathWithABidiOverride_IsCleanedInTheSummary_AndKeptInTheField()
    {
        const string path = "C:\\Users\\Public\\invoice\u202Etxt.exe";
        var blob = Build(0x34, (path, DateTime.UnixEpoch));

        var row = BuildEvents(blob).Skip(1).Single();

        Assert.DoesNotContain('\u202E', row.Summary);
        Assert.Equal(path, row.Fields["ShimCache_FilePath"]);
    }

    [Fact]
    public void Provider_DecodeFailure_IsRecordedOnTheRawEvent()
    {
        var blob = Build(0x34, (@"C:\a.exe", DateTime.UnixEpoch));

        var events = BuildEvents(blob, _ => throw new InvalidDataException("bad cache"));

        var raw = Assert.Single(events);
        Assert.Equal("bad cache", raw.Fields["ShimCache_DecodeError"]);
    }

    private static List<WinDFIR.Core.Entities.ActivityEvent> BuildEvents(byte[] blob, Func<byte[], IReadOnlyList<ShimCacheEntry>>? parser = null)
    {
        var baseFields = new Dictionary<string, object>
        {
            ["HiveName"] = "SYSTEM",
            ["QueryName"] = "AppCompatCache",
            ["Mode"] = "Offline",
            ["Parser"] = "Registry"
        };
        return OfflineHiveRegistryProvider.BuildOfflineRegistryValueEventsForTest(
            baseFields,
            @"SYSTEM\ControlSet001\Control\Session Manager\AppCompatCache",
            new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc),
            "AppCompatCache",
            @"ControlSet001\Control\Session Manager\AppCompatCache",
            "AppCompatCache",
            "Binary",
            "(binary)",
            blob,
            @"C:\Cases\Evidence\SYSTEM",
            parser);
    }

    /// <summary>A header of <paramref name="headerSize"/> bytes, then one <c>10ts</c> entry per item (4 bytes of data each).</summary>
    private static byte[] Build(int headerSize, params (string Path, DateTime? Modified)[] items)
    {
        using var ms = new MemoryStream();
        using var w = new BinaryWriter(ms);
        w.Write(headerSize);
        w.Write(new byte[headerSize - 4]);
        foreach (var (path, modified) in items)
        {
            var pathBytes = Encoding.Unicode.GetBytes(path);
            var data = new byte[] { 1, 2, 3, 4 };
            w.Write(Encoding.ASCII.GetBytes("10ts"));
            w.Write(0);
            w.Write(2 + pathBytes.Length + 8 + 4 + data.Length);
            w.Write((ushort)pathBytes.Length);
            w.Write(pathBytes);
            w.Write(modified?.ToFileTimeUtc() ?? 0L);
            w.Write(data.Length);
            w.Write(data);
        }
        return ms.ToArray();
    }
}
