using System.Text.Json;
using WinDFIR.Agent;
using WinDFIR.Core;
using WinDFIR.Core.Detection.Hunts;
using WinDFIR.Core.Entities;
using WinDFIR.Core.Index;
using WinDFIR.Core.Settings;
using WinDFIR.Core.Snapshot;
using WinDFIR.Providers;
using WinDFIR.Providers.Parsers;
using WinDFIR.Tests.Validation;
using Xunit;
using Xunit.Abstractions;

namespace WinDFIR.Tests;

public class AmcacheProviderTests
{
    private const string AmcacheRelative = @"Windows\appcompat\Programs\Amcache.hve";
    private static readonly DateTime T0 = new(2026, 3, 1, 10, 0, 0, DateTimeKind.Utc);
    private readonly ITestOutputHelper _output;

    public AmcacheProviderTests(ITestOutputHelper output) => _output = output;

    private static AmcacheEntry FileEntry() => new()
    {
        EntryType = "File",
        KeyPath = @"Root\InventoryApplicationFile\tool.exe|abc",
        Name = "tool.exe",
        Path = @"c:\users\bob\downloads\tool.exe",
        Sha1 = "0123456789abcdef0123456789abcdef01234567",
        Publisher = "Contoso",
        FileSize = 4096,
        LinkDateRaw = "02/28/2026 08:00:00",
        IsOsComponentRaw = "0",
        FileId = "00000123456789abcdef0123456789abcdef01234567",
        ProgramId = "0006abc"
    };

    private static ActivityEvent Build(AmcacheEntry entry) => AmcacheProvider.BuildEvent(entry, T0,
        new List<EvidenceRef> { new(AmcacheProvider.EvidenceSource, @"C:\evidence\Amcache.hve", null, null) },
        "Offline", HiveReplayStatus.Replayed);

    [Fact]
    public void FileEntry_BecomesInventoryEvent_WithPrefixedFields()
    {
        var e = Build(FileEntry());

        Assert.Equal("File", e.Category);
        Assert.Equal(T0, e.Timestamp);
        Assert.Equal("Amcache", e.Fields["Parser"]);
        Assert.Equal("Offline", e.Fields["Mode"]);
        Assert.Equal(@"c:\users\bob\downloads\tool.exe", e.Fields["AmcachePath"]);
        Assert.Equal("0123456789abcdef0123456789abcdef01234567", e.Fields["AmcacheSha1"]);
        Assert.Equal("02/28/2026 08:00:00", e.Fields["AmcacheLinkDate"]);
        Assert.Equal(4096L, e.Fields["AmcacheFileSize"]);
        Assert.Equal("Replayed", e.Fields["AmcacheTransactionLogs"]);
        Assert.Equal("0006abc", e.Fields["AmcacheProgramId"]);
        Assert.Contains("tool.exe", e.Summary);
        Assert.Contains("SHA1 0123", e.Summary);
    }

    [Theory]
    [InlineData("00000123456789abcdef0123456789abcdef01234567", "0123456789abcdef0123456789abcdef01234567")]
    [InlineData("0000 not-a-sha1-at-all-but-44-characters-long", "")]
    [InlineData("0123456789abcdef0123456789abcdef01234567", "")]
    [InlineData("", "")]
    public void Sha1FromFileId_AcceptsOnlyThePrefixedHexForm(string fileId, string expected) =>
        Assert.Equal(expected, AmcacheParser.Sha1FromFileId(fileId));

    [Fact]
    public void ProgramEntry_SummaryNamesProgramVersionAndPublisher()
    {
        var e = Build(new AmcacheEntry { EntryType = "Application", Name = "7-Zip", Version = "23.01", Publisher = "Igor Pavlov" });

        Assert.Equal("Amcache program: 7-Zip 23.01 (Igor Pavlov)", e.Summary);
        Assert.False(e.Fields.ContainsKey("AmcachePath")); // empty values are left out, not stored as ""
    }

    [Fact]
    public void Summary_DropsControlAndBidiCharacters_FieldsKeepTheRawValue()
    {
        var entry = FileEntry();
        entry.Path = "c:\\users\\bob\\downloads\\report\u202Efdp.exe\r\nFAKE LINE";

        var e = Build(entry);

        Assert.Equal(entry.Path, e.Fields["AmcachePath"]);
        Assert.DoesNotContain('\u202E', e.Summary);
        Assert.DoesNotContain('\n', e.Summary);
    }

    [Fact]
    public async Task Exporter_NeverCopiesADevicePathReference()
    {
        using var dir = new TempDir();
        var evidence = new List<EvidenceRef> { new(AmcacheProvider.EvidenceSource, @"\\?\C:\Windows\appcompat\Programs\Amcache.hve") };
        var index = new InMemoryActivityIndex(10);
        index.AddEvent(AmcacheProvider.BuildEvent(FileEntry(), T0, evidence, "Offline", HiveReplayStatus.Clean));

        await new SnapshotExporter { UseVssSnapshots = false }.ExportAsync(index, dir.Path);

        var snapshot = Directory.GetDirectories(dir.Path, "snapshot_*").Single();
        Assert.False(Directory.Exists(Path.Combine(snapshot, "raw", "amcache")));
    }

    [Fact]
    public void AmcacheEvents_AreNeitherExecutionEvidence_NorSigmaInput()
    {
        var e = Build(FileEntry());

        // Presence in Amcache does not prove the file ran.
        Assert.Empty(ExecutionEvidence.From(e));
        // The Sigma scanner only looks at event-log records (they carry LogName).
        Assert.False(e.Fields.ContainsKey("LogName"));
    }

    [Fact]
    public async Task MissingOfflineHive_IsReportedAsFailed()
    {
        var provider = new AmcacheProvider();
        provider.AddHive(Path.Combine(Path.GetTempPath(), "no-such-" + Guid.NewGuid().ToString("N") + ".hve"));

        await provider.RunToCompletionAsync();

        var result = Assert.Single(provider.OfflineFileResults);
        Assert.False(result.Succeeded);
        Assert.Empty(provider.HiveReplays);
    }

    [Fact]
    public async Task GarbageOfflineHive_IsReportedAsFailed_NotFabricated()
    {
        var file = Path.Combine(Path.GetTempPath(), "garbage-" + Guid.NewGuid().ToString("N") + ".hve");
        File.WriteAllBytes(file, Enumerable.Range(0, 8192).Select(i => (byte)(i * 7)).ToArray());
        try
        {
            var provider = new AmcacheProvider();
            var events = new List<ActivityEvent>();
            provider.EventProduced += (_, e) => events.Add(e);
            provider.AddHive(file);

            await provider.RunToCompletionAsync();

            Assert.Empty(events);
            Assert.False(Assert.Single(provider.OfflineFileResults).Succeeded);
        }
        finally
        {
            File.Delete(file);
        }
    }

    [Fact]
    public void Manifest_RecordsHiveTransactionLogs()
    {
        var reporter = new FakeReporter(new HiveReplayResult(@"C:\Windows\appcompat\Programs\Amcache.hve",
            HiveReplayStatus.DirtyNoLogs, Array.Empty<string>(), "dirty hive"));

        var extras = CollectionManifestBuilder.BuildManifestExtras(new CollectionManifestInputs
        {
            Settings = new HostWitnessSettings(),
            ExecutionContext = "agent_headless",
            Providers = new IProvider[] { reporter },
            ToolVersion = "9.9.9"
        });

        var entry = Assert.Single((List<Dictionary<string, object?>>)extras[CollectionManifestBuilder.HiveTransactionLogsKey]!);
        Assert.Equal("DirtyNoLogs", entry["status"]);
    }

    [Fact]
    public async Task Exporter_BundlesTheHiveAndItsLogs()
    {
        var root = Path.Combine(Path.GetTempPath(), "HostWitness_AmcacheExport_" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            var evidenceDir = Path.Combine(root, "evidence");
            Directory.CreateDirectory(evidenceDir);
            var hive = Path.Combine(evidenceDir, "Amcache.hve");
            File.WriteAllText(hive, "regf");
            File.WriteAllText(hive + ".LOG1", "log1");
            File.WriteAllText(hive + ".LOG2", "log2");
            var evidence = new[] { hive, hive + ".LOG1", hive + ".LOG2" }
                .Select(p => new EvidenceRef(AmcacheProvider.EvidenceSource, p, null, null)).ToList();
            var index = new InMemoryActivityIndex(10);
            index.AddEvent(AmcacheProvider.BuildEvent(FileEntry(), T0, evidence, "Offline", HiveReplayStatus.Replayed));

            await new SnapshotExporter { UseVssSnapshots = false }.ExportAsync(index, root);

            var snapshotDir = Directory.GetDirectories(root).Single(p => Path.GetFileName(p).StartsWith("snapshot_", StringComparison.OrdinalIgnoreCase));
            var copied = Directory.GetFiles(Path.Combine(snapshotDir, "raw", "amcache")).Select(Path.GetFileName).ToList();
            Assert.Equal(3, copied.Count);
            Assert.Contains(copied, f => f!.EndsWith("_Amcache.hve.LOG1"));
            using var manifest = JsonDocument.Parse(File.ReadAllText(Path.Combine(snapshotDir, "manifest.json")));
            Assert.Equal(0, manifest.RootElement.GetProperty("collectionSummary").GetProperty("skippedEvidenceReferenceCount").GetInt32());
        }
        finally
        {
            try { Directory.Delete(root, true); } catch { /* ignore */ }
        }
    }

    [Fact]
    public void AgentArguments_AmcacheFilesAndProviderKey()
    {
        var options = AgentArguments.Parse(new[] { @"--amcache=a.hve,b.hve", "--providers=Amcache" }, _ => null);

        Assert.Equal(new[] { "a.hve", "b.hve" }, options.AmcacheFiles);
        Assert.Contains("Amcache", options.ProviderFilter!);
    }

    /// <summary>
    /// Real sample with its logs, against EZ AmcacheParser (which also replays them): every SHA1 it reports, except
    /// those it recovered from deleted keys (old versions of updated files, not read here). Ours may add file entries
    /// whose ProgramId names no program (EZ drops those orphans; they are real keys, e.g. a tool run from a USB drive).
    /// </summary>
    [Fact]
    public async Task RealAmcache_WithLogs_MatchesAmcacheParser()
    {
        if (RealSample() is not { } sample)
            return;
        var provider = new AmcacheProvider();
        var events = new List<ActivityEvent>();
        provider.EventProduced += (_, e) => events.Add(e);
        provider.AddHive(sample.Hive);

        await provider.RunToCompletionAsync();

        var result = Assert.Single(provider.OfflineFileResults);
        Assert.True(result.Succeeded, result.Error);
        Assert.Equal(HiveReplayStatus.Replayed, Assert.Single(provider.HiveReplays).Status);
        Assert.All(events, e => Assert.Equal(3, e.Evidence.Count)); // hive + .LOG1 + .LOG2

        var ours = events.Where(e => (string)e.Fields["AmcacheEntryType"] == "File")
            .Select(e => e.Fields.GetValueOrDefault("AmcacheSha1") as string)
            .Where(s => s is { Length: 40 }).Select(s => s!).ToHashSet();
        var deletedOnly = DeletedKeySha1s(sample.Hive);
        var lost = sample.Reference.Except(ours).Where(s => !deletedOnly.Contains(s)).ToList();
        var extra = ours.Except(sample.Reference).ToHashSet();
        _output.WriteLine($"ours={ours.Count} amcacheParser={sample.Reference.Count} deletedKeySha1={deletedOnly.Count} lost={lost.Count} extra={extra.Count}");
        var extraEvents = events.Where(e => extra.Contains(e.Fields.GetValueOrDefault("AmcacheSha1") as string ?? "")).ToList();

        Assert.NotEmpty(sample.Reference);
        Assert.Empty(lost);
        Assert.All(extraEvents, e => Assert.DoesNotContain(e.Fields.GetValueOrDefault("AmcacheProgramId") as string ?? "", sample.ProgramIds));
    }

    /// <summary>Real sample without its logs: the primary file lacks the newest entries, which only the replay adds.</summary>
    [Fact]
    public void RealAmcache_PrimaryFileOnly_LacksEntriesTheReplayAdds()
    {
        if (RealSample() is not { } sample)
            return;
        using var dir = new TempDir();
        var primaryOnly = Path.Combine(dir.Path, "Amcache.hve");
        File.Copy(sample.Hive, primaryOnly);

        var (primaryEntries, primaryReplay) = AmcacheParser.ParseWithReplay(primaryOnly);
        var (replayedEntries, replay) = AmcacheParser.ParseWithReplay(sample.Hive);

        Assert.Equal(HiveReplayStatus.DirtyNoLogs, primaryReplay.Status);
        Assert.Equal(HiveReplayStatus.Replayed, replay.Status);
        var onlyInLogs = FileSha1s(replayedEntries).Except(FileSha1s(primaryEntries)).ToList();
        _output.WriteLine($"primary={FileSha1s(primaryEntries).Count} replayed={FileSha1s(replayedEntries).Count} onlyInLogs={onlyInLogs.Count}");
        Assert.NotEmpty(onlyInLogs);
        Assert.All(onlyInLogs, sha1 => Assert.Contains(sha1, sample.Reference)); // EZ AmcacheParser saw them too
    }

    private sealed record Sample(string Hive, HashSet<string> Reference, HashSet<string> ProgramIds);

    private Sample? RealSample()
    {
        var hive = KapeSample.Extracted(AmcacheRelative);
        var associated = KapeSample.Analysis("ProgramExecution", "_Amcache_AssociatedFileEntries.csv");
        var unassociated = KapeSample.Analysis("ProgramExecution", "_Amcache_UnassociatedFileEntries.csv");
        if (hive is null || associated is null || unassociated is null)
        {
            _output.WriteLine($"{KapeSample.EnvironmentVariable} not set; skipped.");
            return null;
        }
        var rows = new[] { associated, unassociated }.SelectMany(CsvGroundTruth.Read).ToList();
        var reference = rows.Select(r => r.GetValueOrDefault("SHA1", "").Trim().ToLowerInvariant()).Where(s => s.Length == 40).ToHashSet();
        var programIds = rows.Select(r => r.GetValueOrDefault("ProgramId", "").Trim()).Where(s => s.Length > 0).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return new Sample(hive, reference, programIds);
    }

    /// <summary>SHA1s found only in deleted (free-cell) file keys, as EZ AmcacheParser recovers them.</summary>
    private static HashSet<string> DeletedKeySha1s(string hivePath)
    {
        var hive = new Registry.RegistryHive(hivePath) { RecoverDeleted = true };
        hive.ParseHive();
        return hive.DeletedRegistryKeys
            .SelectMany(k => k.Values.Where(v => v.ValueName == "FileId"))
            .Select(v => AmcacheParser.Sha1FromFileId(v.ValueData?.ToString() ?? ""))
            .Where(s => s.Length == 40).ToHashSet();
    }

    private static HashSet<string> FileSha1s(IEnumerable<AmcacheEntry> entries) =>
        entries.Where(e => e.EntryType == "File" && e.Sha1.Length == 40).Select(e => e.Sha1).ToHashSet();

    private sealed class FakeReporter : IProvider, IHiveReplayReporter
    {
        public FakeReporter(params HiveReplayResult[] replays) => HiveReplays = replays;
        public string Name => "Fake";
        public IReadOnlyList<HiveReplayResult> HiveReplays { get; }
#pragma warning disable CS0067 // never raised: the fake only reports replays
        public event EventHandler<ActivityEvent>? EventProduced;
#pragma warning restore CS0067
        public Task StartAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task StopAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
    }
}
