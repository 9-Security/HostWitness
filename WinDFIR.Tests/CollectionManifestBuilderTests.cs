using WinDFIR.Core;
using WinDFIR.Core.Entities;
using WinDFIR.Core.Settings;
using WinDFIR.Core.Snapshot;
using WinDFIR.Providers;
using Xunit;

namespace WinDFIR.Tests;

/// <summary>Agent and UI build their manifest through one builder; what each records must not drift.</summary>
public class CollectionManifestBuilderTests
{
    private static CollectionManifestInputs Inputs(string context, params IProvider[] providers) => new()
    {
        Settings = new HostWitnessSettings(),
        ExecutionContext = context,
        Providers = providers,
        ToolVersion = "9.9.9"
    };

    [Fact]
    public void AgentManifest_RecordsTrustInputs()
    {
        var offline = new OfflineSourceStatus("EventLogProvider", new[] { "a.evtx" }, true, false, null, 1,
            new[] { new OfflineFileResult("a.evtx", 3, null, null) });
        var extras = CollectionManifestBuilder.BuildManifestExtras(Inputs("agent_headless") with
        {
            CollectSeconds = 30,
            OfflineSources = new[] { offline },
            IndexEvictedEvents = 0,
            ProvidersAbandoned = Array.Empty<string>(),
            CollectionWarnings = new[] { "SRUM: locked" }
        });

        Assert.Equal("9.9.9", extras["toolVersion"]);
        Assert.True(extras.ContainsKey("preflight"));
        Assert.True(extras.ContainsKey(CollectionTrustAssessor.OfflineSourcesKey));
        Assert.Equal(0L, extras[CollectionTrustAssessor.IndexEvictedEventsKey]);
        Assert.Empty((List<string>)extras[CollectionTrustAssessor.ProvidersAbandonedKey]!);
        Assert.Equal(new[] { "SRUM: locked" }, (List<string>)extras[CollectionTrustAssessor.CollectionWarningsKey]!);
        Assert.True(extras.ContainsKey(CollectionManifestBuilder.KnownLimitationsKey));
        Assert.False(extras.ContainsKey(CollectionManifestBuilder.UiBackpressureDroppedKey)); // no UI queue
    }

    [Fact]
    public void UiManifest_RecordsBackpressureAndOmitsUntrackedFields()
    {
        var extras = CollectionManifestBuilder.BuildManifestExtras(Inputs("ui_interactive") with { UiDroppedEvents = 7 });

        Assert.Equal(7L, extras[CollectionManifestBuilder.UiBackpressureDroppedKey]);
        var limitations = (string[])extras[CollectionManifestBuilder.KnownLimitationsKey]!;
        Assert.Contains(limitations, l => l.StartsWith("UI backpressure"));
        // Not recorded rather than recorded as zero: the UI does not bound provider stops.
        Assert.False(extras.ContainsKey(CollectionTrustAssessor.ProvidersAbandonedKey));
        Assert.False(extras.ContainsKey(CollectionTrustAssessor.CollectionWarningsKey));
    }

    [Fact]
    public void LiveEventLog_IsRecordedAsCoverage()
    {
        var extras = CollectionManifestBuilder.BuildManifestExtras(Inputs("agent_headless", new EventLogProvider()));
        Assert.True(extras.ContainsKey(CollectionTrustAssessor.EventLogChannelsKey));
        Assert.Equal(false, extras[CollectionTrustAssessor.EventLogReadCompleteKey]); // never started
    }

    [Fact]
    public void EtwDrops_AreReadOnce_SoManifestAndSummaryAgree()
    {
        var etw = new CountingEtwProvider();
        var options = CollectionManifestBuilder.BuildExportOptions(Inputs("agent_headless", etw), sourceEventCount: 10);

        Assert.Equal(1, etw.Calls);
        var drops = (Dictionary<string, int>)options.ManifestExtras![CollectionManifestBuilder.EtwTotalDropsKey]!;
        Assert.Equal((long)drops.Values.Sum(), options.CollectionSummaryExtras!["etwDroppedEventTotal"]);
        Assert.Equal(10L, options.SourceEventCount);
    }

    [Fact]
    public void Summary_AlwaysRecordsEtwTotal_AndPreflightCounts()
    {
        var preflight = new PreflightReport { Warnings = new[] { "w" }, Errors = Array.Empty<string>() };
        var summary = CollectionManifestBuilder.BuildCollectionSummaryExtras(Inputs("ui_interactive") with { Preflight = preflight });

        Assert.Equal(0L, summary["etwDroppedEventTotal"]);
        Assert.Equal(1, summary["preflightWarningCount"]);
        Assert.Equal(0, summary["preflightErrorCount"]);
    }

    private sealed class CountingEtwProvider : IProvider, IEtwThrottleStatsProvider
    {
        public int Calls { get; private set; }
        public string Name => "Etw";
        public event EventHandler<ActivityEvent>? EventProduced { add { } remove { } }
        public Task StartAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task StopAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public EtwThrottleStats GetEtwThrottleStats()
        {
            Calls++; // a live ETW session's totals grow between calls
            return new EtwThrottleStats { TotalDrops = new Dictionary<string, int> { ["Process"] = Calls * 100 } };
        }
    }
}

public class SnapshotPreflightGateTests
{
    private static PreflightReport Report(string[]? warnings = null, string[]? errors = null, bool? writable = true,
        long? free = 10L << 30, bool vss = false, bool vssRunning = true, bool admin = true) => new()
    {
        Warnings = warnings ?? Array.Empty<string>(),
        Errors = errors ?? Array.Empty<string>(),
        OutputDirectory = @"C:\out",
        OutputDirectoryWritable = writable,
        AvailableFreeSpaceBytes = free,
        MinimumRecommendedFreeSpaceBytes = 512L * 1024 * 1024,
        UseVssSnapshots = vss,
        VssServiceRunning = vssRunning,
        IsAdministrator = admin
    };

    [Fact]
    public void CleanReport_Proceeds()
    {
        Assert.Equal(SnapshotPreflightGate.Decision.Proceed, SnapshotPreflightGate.Evaluate(Report()).Decision);
    }

    [Fact]
    public void Errors_Block_WithoutContinuePrompt()
    {
        var outcome = SnapshotPreflightGate.Evaluate(Report(errors: new[] { "Output volume missing" }));
        Assert.Equal(SnapshotPreflightGate.Decision.Block, outcome.Decision);
        Assert.Contains("- Output volume missing", outcome.Message);
        Assert.DoesNotContain("Continue export?", outcome.Message);
    }

    [Theory]
    [InlineData(false, 10L << 30, false, true, true, "Output directory is not writable.")]
    [InlineData(true, 100L << 20, false, true, true, "Available free space is below the recommended minimum (100 MB available).")]
    [InlineData(true, 10L << 30, true, false, true, "VSS-backed export is enabled, but the Volume Shadow Copy service is not running.")]
    [InlineData(true, 10L << 30, true, true, false, "Administrator privileges are recommended for VSS-backed export.")]
    public void OperationalProblems_AskToConfirm(bool writable, long free, bool vss, bool vssRunning, bool admin, string expected)
    {
        var outcome = SnapshotPreflightGate.Evaluate(Report(writable: writable, free: free, vss: vss, vssRunning: vssRunning, admin: admin));
        Assert.Equal(SnapshotPreflightGate.Decision.Confirm, outcome.Decision);
        Assert.Contains("- " + expected, outcome.Message);
        Assert.EndsWith("Continue export?", outcome.Message);
        Assert.Contains(@"Output directory: C:\out", outcome.Message);
    }

    [Theory]
    [InlineData(0, "0 B")]
    [InlineData(1536, "1.5 KB")]
    [InlineData(5L << 40, "5 TB")]
    [InlineData(5L << 50, "5120 TB")]
    public void FormatBytes_UsesLargestUnit(long value, string expected)
    {
        Assert.Equal(expected, SnapshotPreflightGate.FormatBytes(value).Replace(',', '.'));
    }
}

public class SessionWarningLogTests
{
    [Fact]
    public void KeepsDistinctMessages_AndCountsOverflow()
    {
        var log = new SessionWarningLog();
        log.AddRange(new[] { "a", "a", " ", "b" });
        Assert.Equal(new[] { "a", "b" }, log.Snapshot());

        log.AddRange(Enumerable.Range(0, CollectionWarnings.MaxMessages + 3).Select(i => $"m{i}"));
        var all = log.Snapshot();
        Assert.Equal(CollectionWarnings.MaxMessages + 1, all.Count);
        Assert.Contains("5 more warning(s) not kept", all[^1]);
    }

    [Fact]
    public void OverflowedMessage_RepeatedOnLaterTicks_IsCountedOnce()
    {
        var log = new SessionWarningLog();
        log.AddRange(Enumerable.Range(0, CollectionWarnings.MaxMessages).Select(i => $"m{i}"));
        for (var tick = 0; tick < 10; tick++)
            log.AddRange(new[] { "locked file", "m1" });

        var all = log.Snapshot();
        Assert.Contains("… 1 more warning(s) not kept", all[^1]);
    }

    [Fact]
    public void DroppedUpstream_IsCountedAsNotKept()
    {
        var log = new SessionWarningLog();
        log.AddRange(new[] { "a" }, droppedUpstream: 7);
        var all = log.Snapshot();
        Assert.Equal("a", all[0]);
        Assert.Contains("7 more warning(s) not kept", all[^1]);
        Assert.Throws<ArgumentOutOfRangeException>(() => log.AddRange(Array.Empty<string>(), -1));
    }
}
