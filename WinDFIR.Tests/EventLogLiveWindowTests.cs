using System.Diagnostics.Eventing.Reader;
using WinDFIR.Core.Snapshot;
using WinDFIR.Providers;
using Xunit;

namespace WinDFIR.Tests;

/// <summary>Live channels must yield their NEWEST records (they used to yield the oldest 20,000).</summary>
public class EventLogLiveWindowTests
{
    [Theory]
    [InlineData(100L, 20000, null)]              // whole channel fits
    [InlineData(20000L, 20000, null)]
    [InlineData(20001L, 20000, "*[System[EventRecordID>1]]")]
    [InlineData(1234567L, 20000, "*[System[EventRecordID>1214567]]")]
    public void BuildNewestWindowQuery_SelectsNewestRecords(long newest, int cap, string? expected)
    {
        Assert.Equal(expected, EventLogProvider.BuildNewestWindowQuery(newest, cap));
    }

    [Fact]
    public void BuildNewestWindowQuery_EmptyChannel_ReadsAll()
    {
        Assert.Null(EventLogProvider.BuildNewestWindowQuery(null, 20000));
    }

    // Uses the machine's own Application log (readable without elevation). Skips when it is too small to cap.
    [Fact]
    public async Task LiveRead_WithCap_ReturnsNewestRecordsInChronologicalOrder()
    {
        long newestId;
        try
        {
            using var reader = new EventLogReader(new EventLogQuery("Application", PathType.LogName) { ReverseDirection = true });
            using var newest = reader.ReadEvent();
            if (newest?.RecordId is not long id || id < 200)
                return;
            newestId = id;
        }
        catch (Exception)
        {
            return;
        }

        const int cap = 50;
        var provider = new EventLogProvider { LiveMaxEventsPerLog = cap };
        var applicationIds = new List<long>();
        provider.EventProduced += (_, e) =>
        {
            if (Equals(e.Fields.GetValueOrDefault("LogName"), "Application") &&
                long.TryParse(Convert.ToString(e.Fields.GetValueOrDefault("RecordId")), out var rid))
            {
                lock (applicationIds)
                    applicationIds.Add(rid);
            }
        };

        await provider.RunToCompletionAsync();

        Assert.InRange(applicationIds.Count, 1, cap);
        Assert.True(applicationIds.Min() > newestId - cap - 1000, $"oldest read {applicationIds.Min()} vs newest {newestId}: old records were read");
        Assert.Equal(applicationIds.OrderBy(x => x), applicationIds); // chronological (record order) for process linking

        var channel = Assert.Single(provider.LiveChannelReads, r => r.Channel == "Application");
        Assert.True(channel.Truncated);
        Assert.True(channel.Completed);
        Assert.True(provider.LiveReadFinished);
        Assert.Equal(applicationIds.Count, channel.RecordsRead);
    }

    [Fact]
    public void TrustSignal_TruncatedChannel_IsAmber()
    {
        const string manifest = """
        { "complete": true, "eventLogReadComplete": true, "eventLogChannels": [
            { "channel": "Security", "recordsRead": 20000, "recordsInLog": 130000, "truncated": true, "completed": true },
            { "channel": "System", "recordsRead": 900, "recordsInLog": 900, "truncated": false, "completed": true } ] }
        """;
        var signal = Assert.Single(CollectionTrustAssessor.AssessManifestJson(manifest).Signals, s => s.Name == "Event log coverage");
        Assert.Equal(CollectionTrustLevel.Amber, signal.Level);
        Assert.Contains("Security (20,000 of 130,000)", signal.Detail);
        Assert.DoesNotContain("System", signal.Detail);
    }

    [Fact]
    public void TrustSignal_StoppedRead_IsRed()
    {
        const string manifest = """
        { "complete": true, "eventLogReadComplete": false, "eventLogChannels": [
            { "channel": "System", "recordsRead": 489, "recordsInLog": 40727, "truncated": true, "completed": false } ] }
        """;
        var signal = Assert.Single(CollectionTrustAssessor.AssessManifestJson(manifest).Signals, s => s.Name == "Event log coverage");
        Assert.Equal(CollectionTrustLevel.Red, signal.Level);
        Assert.Contains("System (489 read)", signal.Detail);
    }

    [Fact]
    public void TrustSignal_ChannelNotReached_IsRed()
    {
        const string manifest = """{ "complete": true, "eventLogReadComplete": false, "eventLogChannels": [] }""";
        var signal = Assert.Single(CollectionTrustAssessor.AssessManifestJson(manifest).Signals, s => s.Name == "Event log coverage");
        Assert.Equal(CollectionTrustLevel.Red, signal.Level);
    }

    [Fact]
    public void TrustSignal_UnreadableCoreChannel_IsRedAndNamed()
    {
        const string manifest = """
        { "complete": true, "eventLogReadComplete": true, "eventLogChannels": [
            { "channel": "Security", "recordsRead": 0, "truncated": false, "completed": true, "core": true, "error": "Access denied (run elevated)." } ] }
        """;
        var signal = Assert.Single(CollectionTrustAssessor.AssessManifestJson(manifest).Signals, s => s.Name == "Event log coverage");
        Assert.Equal(CollectionTrustLevel.Red, signal.Level);
        Assert.Contains("Security (Access denied", signal.Detail);
    }

    [Fact]
    public void TrustSignal_OptionalChannelNotInstalled_IsNamedButNotRed()
    {
        const string manifest = """
        { "complete": true, "eventLogReadComplete": true, "eventLogChannels": [
            { "channel": "System", "recordsRead": 9, "recordsInLog": 9, "truncated": false, "completed": true },
            { "channel": "Microsoft-Windows-Sysmon/Operational", "recordsRead": 0, "truncated": false, "completed": true, "notFound": true } ] }
        """;
        var signal = Assert.Single(CollectionTrustAssessor.AssessManifestJson(manifest).Signals, s => s.Name == "Event log coverage");
        Assert.Equal(CollectionTrustLevel.Green, signal.Level);
        Assert.Contains("Not installed: Microsoft-Windows-Sysmon/Operational", signal.Detail);
    }

    [Theory]
    [InlineData("""{ "complete": true, "eventLogChannels": [ { "channel": "System", "recordsRead": 9, "truncated": false, "completed": true } ] }""")]
    [InlineData("""{ "complete": true, "eventLogReadComplete": "true", "eventLogChannels": [ { "channel": "System", "recordsRead": 9, "truncated": false, "completed": true } ] }""")]
    [InlineData("""{ "complete": true, "eventLogReadComplete": true, "eventLogChannels": [] }""")]
    [InlineData("""{ "complete": true, "eventLogReadComplete": true, "eventLogChannels": [ 1 ] }""")]
    public void TrustSignal_MissingOrMalformedCoverage_IsNotGreen(string manifest)
    {
        var signal = Assert.Single(CollectionTrustAssessor.AssessManifestJson(manifest).Signals, s => s.Name == "Event log coverage");
        Assert.NotEqual(CollectionTrustLevel.Green, signal.Level);
    }

    [Fact]
    public void TrustSignal_ChannelWithoutCompletedFlag_IsRed()
    {
        const string manifest = """{ "complete": true, "eventLogReadComplete": true, "eventLogChannels": [ { "channel": "System", "recordsRead": 9, "truncated": false } ] }""";
        var signal = Assert.Single(CollectionTrustAssessor.AssessManifestJson(manifest).Signals, s => s.Name == "Event log coverage");
        Assert.Equal(CollectionTrustLevel.Red, signal.Level);
    }

    [Fact]
    public async Task UnreadableAndMissingChannels_AreRecorded()
    {
        var provider = new EventLogProvider
        {
            CreateEventLogReaderForTest = name => name == "Security"
                ? throw new UnauthorizedAccessException()
                : throw new EventLogNotFoundException()
        };

        await provider.RunToCompletionAsync();

        var reads = provider.LiveChannelReads;
        var security = Assert.Single(reads, r => r.Channel == "Security");
        Assert.StartsWith("Access denied", security.Error);
        Assert.False(security.IsComplete);

        // Missing core channels are errors; optional channels (one entry per group) are only marked not installed.
        var system = Assert.Single(reads, r => r.Channel == "System");
        Assert.True(system.NotFound && system.Core && !system.IsComplete);
        var sysmon = Assert.Single(reads, r => r.Channel == "Microsoft-Windows-Sysmon/Operational");
        Assert.True(sysmon.NotFound && !sysmon.Core && sysmon.IsComplete);
        Assert.DoesNotContain(reads, r => r.Channel == "Sysmon/Operational"); // fallback name not listed separately
        Assert.True(provider.LiveReadFinished);
    }

    [Fact]
    public void TrustSignal_NoTruncation_IsGreen()
    {
        const string manifest = """{ "complete": true, "eventLogReadComplete": true, "eventLogChannels": [ { "channel": "System", "recordsRead": 9, "recordsInLog": 9, "truncated": false, "completed": true } ] }""";
        var signal = Assert.Single(CollectionTrustAssessor.AssessManifestJson(manifest).Signals, s => s.Name == "Event log coverage");
        Assert.Equal(CollectionTrustLevel.Green, signal.Level);
    }
}
