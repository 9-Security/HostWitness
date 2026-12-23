using WinDFIR.Agent;
using WinDFIR.Core.Detection.Hunts;
using WinDFIR.Core.Entities;
using WinDFIR.Core.Mft;
using WinDFIR.Providers;
using Xunit;
using Xunit.Abstractions;

namespace WinDFIR.Tests;

public class MftStagingTests
{
    private static readonly DateTime T0 = new(2026, 3, 1, 10, 0, 0, DateTimeKind.Utc);
    private readonly ITestOutputHelper _output;

    public MftStagingTests(ITestOutputHelper output) => _output = output;

    private static MftEntry Dir(long record, string name, long parent, int seq = 1, int? parentSeq = 1, bool inUse = true) => new()
    {
        RecordIndex = record, FileName = name, ParentRecordIndex = parent, SequenceNumber = seq,
        ParentSequenceNumber = parentSeq, IsDirectory = true, IsInUse = inUse
    };

    private static MftEntry File(long record, string name, long parent, int? parentSeq = 1, bool inUse = true, DateTime? created = null) => new()
    {
        RecordIndex = record, FileName = name, ParentRecordIndex = parent, SequenceNumber = 1, ParentSequenceNumber = parentSeq,
        IsInUse = inUse, CreatedUtc = created ?? T0, CreatedUtcFn = created ?? T0
    };

    /// <summary>\Users\bob\{Downloads, AppData\Local\Temp, Documents}, \Windows\Temp, \Windows\System32, \PerfLogs.</summary>
    private static List<MftEntry> Volume() => new()
    {
        Dir(5, ".", 5, seq: 5, parentSeq: 5),
        Dir(10, "Users", 5, parentSeq: 5),
        Dir(11, "bob", 10),
        Dir(12, "Downloads", 11),
        Dir(13, "AppData", 11),
        Dir(14, "Local", 13),
        Dir(15, "Temp", 14),
        Dir(16, "Documents", 11),
        Dir(20, "Windows", 5, parentSeq: 5),
        Dir(21, "Temp", 20),
        Dir(22, "System32", 20),
        Dir(30, "PerfLogs", 5, parentSeq: 5),
    };

    [Theory]
    [InlineData(@"Users\bob\Downloads\a.exe", @"Users\*\Downloads")]
    [InlineData(@"Users\bob\Downloads\sub\deep\a.exe", @"Users\*\Downloads")]
    [InlineData(@"Users\bob\Desktop\a.lnk", @"Users\*\Desktop")]
    [InlineData(@"Users\bob\AppData\Local\Temp\x\a.ps1", @"Users\*\AppData\Local\Temp")]
    [InlineData(@"Users\Public\a.bat", @"Users\Public")]
    [InlineData(@"Windows\Temp\a.dll", @"Windows\Temp")]
    [InlineData(@"Windows\Tasks\a.exe", @"Windows\Tasks")]
    [InlineData(@"$Recycle.Bin\S-1-5-21\$R1.exe", "$Recycle.Bin")]
    [InlineData(@"PerfLogs\a.exe", "PerfLogs")]
    [InlineData(@"Temp\a.exe", "Temp")]
    [InlineData(@"Users\bob\Documents\a.exe", null)]
    [InlineData(@"Users\bob\AppData\Roaming\a.exe", null)]
    [InlineData(@"Windows\System32\a.exe", null)]
    [InlineData(@"Program Files\App\Desktop\a.exe", null)] // a folder named Desktop is not the user's Desktop
    [InlineData(@"Users\Downloads", null)]                  // the last segment is the file, never a folder
    public void StagingArea_MatchesOnlyTheStagingFolders(string path, string? expected) =>
        Assert.Equal(expected, MftStagingScanner.StagingArea(path.Split('\\')));

    [Theory]
    [InlineData("a.EXE", MftStagingKind.Executable)]
    [InlineData("a.msi", MftStagingKind.Executable)]
    [InlineData("a.ps1", MftStagingKind.Script)]
    [InlineData("a.lnk", MftStagingKind.Script)]
    [InlineData("a.txt", null)]
    [InlineData("exe", null)]
    public void Classify_ByExtension(string name, MftStagingKind? expected) =>
        Assert.Equal(expected, MftStagingScanner.Classify(name));

    [Fact]
    public void Scan_KeepsStagedExecutablesAndScripts_AndSkipsTheRest()
    {
        var entries = Volume();
        entries.Add(File(100, "dropper.exe", 12));        // Downloads
        entries.Add(File(101, "stage.ps1", 15));          // user Temp
        entries.Add(File(102, "readme.txt", 12));         // wrong extension
        entries.Add(File(103, "report.exe", 16));         // Documents: not staging
        entries.Add(File(104, "svc.dll", 22));            // System32: not staging
        entries.Add(File(105, "x.bat", 21));              // Windows\Temp
        entries.Add(File(106, "perf.exe", 30));           // PerfLogs

        var result = MftStagingScanner.Scan(entries);

        Assert.Equal(entries.Count, result.RecordsParsed);
        Assert.Equal(6, result.Candidates);
        Assert.False(result.Truncated);
        Assert.Equal(new[] { @"PerfLogs\perf.exe", @"Users\bob\AppData\Local\Temp\stage.ps1", @"Users\bob\Downloads\dropper.exe", @"Windows\Temp\x.bat" },
            result.Files.Select(f => f.RootRelativePath).OrderBy(p => p, StringComparer.Ordinal));
        Assert.Equal(MftStagingKind.Script, result.Files.Single(f => f.Entry.FileName == "stage.ps1").Kind);
    }

    [Fact]
    public void Scan_ResolvesAFileSeenBeforeItsFolder()
    {
        var entries = new List<MftEntry> { File(100, "early.exe", 12) };
        entries.AddRange(Volume());

        var file = Assert.Single(MftStagingScanner.Scan(entries).Files);

        Assert.Equal(@"Users\bob\Downloads\early.exe", file.RootRelativePath);
    }

    [Fact]
    public void Scan_DeletedFileWhoseFolderRecordWasReused_IsCountedNotMisplaced()
    {
        var entries = Volume();
        entries.RemoveAll(e => e.RecordIndex == 12);
        entries.Add(Dir(12, "Downloads", 11, seq: 3));                 // record 12 reused: now sequence 3
        entries.Add(File(100, "old.exe", 12, parentSeq: 1, inUse: false)); // it expected sequence 1

        var result = MftStagingScanner.Scan(entries);

        Assert.Empty(result.Files);
        Assert.Equal(1, result.UnresolvedDeletedCandidates);
    }

    [Fact]
    public void Scan_DeletedFileInADeletedFolder_AcceptsTheFreedFoldersBumpedSequence()
    {
        var entries = Volume();
        entries.Add(Dir(40, "payload", 15, seq: 2, inUse: false));             // freed: sequence bumped 1 -> 2
        entries.Add(File(100, "p.exe", 40, parentSeq: 1, inUse: false));

        var file = Assert.Single(MftStagingScanner.Scan(entries).Files);

        Assert.Equal(@"Users\bob\AppData\Local\Temp\payload\p.exe", file.RootRelativePath);
        Assert.False(file.Entry.IsInUse);
    }

    [Fact]
    public void Scan_ParentCycle_DoesNotHang()
    {
        var entries = new List<MftEntry> { Dir(50, "a", 51), Dir(51, "b", 50), File(100, "x.exe", 50) };

        var result = MftStagingScanner.Scan(entries);

        Assert.Empty(result.Files);
    }

    [Fact]
    public void Scan_OverTheCap_KeepsTheNewest_AndSaysSo()
    {
        var entries = Volume();
        for (var i = 0; i < 10; i++)
            entries.Add(File(100 + i, $"f{i}.exe", 12, created: T0.AddDays(i)));

        var result = MftStagingScanner.Scan(entries, maxFiles: 3);

        Assert.True(result.Truncated);
        Assert.Equal(10, result.Matched);
        Assert.Equal(new[] { "f9.exe", "f8.exe", "f7.exe" }, result.Files.Select(f => f.Entry.FileName));
    }

    [Fact]
    public void Scan_DecoysWithForgedFutureSiTimes_DoNotPushOutTheRealFile()
    {
        var entries = Volume();
        entries.Add(File(100, "real.exe", 12, created: T0.AddDays(30)));
        for (var i = 0; i < 5; i++)
        {
            // SetFileTime moves $STANDARD_INFORMATION into the future; $FILE_NAME keeps the real (older) time.
            entries.Add(File(200 + i, $"decoy{i}.exe", 12, created: T0) with { CreatedUtc = T0.AddYears(5), ModifiedUtc = T0.AddYears(5) });
        }

        var result = MftStagingScanner.Scan(entries, maxFiles: 3);

        Assert.True(result.Truncated);
        Assert.Contains(result.Files, f => f.Entry.FileName == "real.exe");
        Assert.Equal("real.exe", result.Files[0].Entry.FileName); // newest first
    }

    [Fact]
    public void Scan_VeryLongPath_KeepsItsEndWithinTheLimit()
    {
        var entries = Volume();
        long parent = 12, record = 1000;
        for (var i = 0; i < 40; i++, record++)
        {
            entries.Add(Dir(record, new string('d', 200) + i, parent));
            parent = record;
        }
        entries.Add(File(100, "deep.exe", parent));

        var file = Assert.Single(MftStagingScanner.Scan(entries).Files);

        Assert.True(file.RootRelativePath.Length <= MftStagingScanner.MaxPathLength);
        Assert.StartsWith("…\\", file.RootRelativePath);
        Assert.EndsWith(@"\deep.exe", file.RootRelativePath);
    }

    [Fact]
    public void Event_NameWithABidiOverride_IsFlagged_AndTheSummaryIsCleaned()
    {
        var name = "invoice\u202Efdp.exe";
        var file = new MftStagingFile(File(100, name, 12), @"Users\bob\Downloads\" + name, MftStagingKind.Executable, @"Users\*\Downloads");

        var e = MftStagingProvider.BuildEvent(file, "x", 'C', live: false);

        Assert.Equal(true, e.Fields["MftNameHasHiddenCharacters"]);
        Assert.Contains(name, (string)e.Fields["MftPath"]); // raw value kept
        Assert.DoesNotContain('\u202E', e.Summary);
        Assert.Contains("hidden/bidi", e.Summary);
    }

    [Fact]
    public void Event_CarriesBothTimeSets_AndIsNeitherExecutionEvidenceNorSigmaInput()
    {
        var entry = File(100, "dropper.exe", 12, inUse: false) with
        {
            SequenceNumber = 4, CreatedUtcFn = T0.AddYears(-3), TimeStompSuspect = true
        };
        var file = new MftStagingFile(entry, @"Users\bob\Downloads\dropper.exe", MftStagingKind.Executable, @"Users\*\Downloads");

        var e = MftStagingProvider.BuildEvent(file, @"E:\case\C\$MFT", 'C', live: false);

        Assert.Equal(@"C:\Users\bob\Downloads\dropper.exe", e.Fields["MftPath"]);
        Assert.Equal(T0, e.Timestamp);
        Assert.Equal(false, e.Fields["MftInUse"]);
        Assert.Equal(true, e.Fields["MftTimeStompSuspect"]);
        Assert.Equal(4, e.Fields["MftSequence"]);
        Assert.True(e.Fields.ContainsKey("MftFnCreatedUtc"));
        Assert.Contains("(deleted)", e.Summary);
        Assert.Contains("$SI/$FN", e.Summary);
        Assert.Equal("Low", e.Confidence);
        Assert.Equal(MftStagingProvider.EvidenceSource, Assert.Single(e.Evidence).Source);
        Assert.Empty(ExecutionEvidence.From(e));
        Assert.False(e.Fields.ContainsKey("LogName"));
    }

    [Fact]
    public async Task Exporter_DoesNotBundleTheMft_AndDoesNotCountItAsSkipped()
    {
        using var dir = new TempDir();
        var mft = Path.Combine(dir.Path, "$MFT");
        System.IO.File.WriteAllBytes(mft, new byte[1024]);
        var file = new MftStagingFile(File(100, "a.exe", 12), @"Users\bob\Downloads\a.exe", MftStagingKind.Executable, @"Users\*\Downloads");
        var index = new WinDFIR.Core.Index.InMemoryActivityIndex(10);
        index.AddEvent(MftStagingProvider.BuildEvent(file, mft, 'C', live: false));

        await new WinDFIR.Core.Snapshot.SnapshotExporter { UseVssSnapshots = false }.ExportAsync(index, dir.Path);

        var snapshot = Directory.GetDirectories(dir.Path, "snapshot_*").Single();
        Assert.False(Directory.Exists(Path.Combine(snapshot, "raw", "other")));
        using var manifest = System.Text.Json.JsonDocument.Parse(System.IO.File.ReadAllText(Path.Combine(snapshot, "manifest.json")));
        var summary = manifest.RootElement.GetProperty("collectionSummary");
        Assert.Equal(0, summary.GetProperty("skippedEvidenceReferenceCount").GetInt32());
        Assert.Equal(1, summary.GetProperty("notBundledEvidenceReferenceCount").GetInt32());
    }

    [Theory]
    [InlineData(@"E:\case\KAPE_Extracted\C\$MFT", 'C')]
    [InlineData(@"E:\case\d\$MFT", 'D')]
    [InlineData(@"E:\case\mft\$MFT", null)]
    public void GuessVolume_FromAKapeStyleFolder(string path, char? expected) =>
        Assert.Equal(expected, MftStagingProvider.GuessVolume(path));

    [Fact]
    public async Task MissingAndGarbageFiles_AreReportedAsFailed()
    {
        using var dir = new TempDir();
        var garbage = Path.Combine(dir.Path, "$MFT");
        System.IO.File.WriteAllBytes(garbage, Enumerable.Range(0, 65536).Select(i => (byte)(i * 13)).ToArray());
        var provider = new MftStagingProvider();
        var events = new List<ActivityEvent>();
        provider.EventProduced += (_, e) => events.Add(e);
        provider.AddMftFile(Path.Combine(dir.Path, "missing", "$MFT"));
        provider.AddMftFile(garbage);

        await provider.RunToCompletionAsync();

        Assert.Empty(events);
        Assert.Equal(2, provider.OfflineFileResults.Count);
        Assert.All(provider.OfflineFileResults, r => Assert.False(r.Succeeded));
    }

    [Fact]
    public void AgentArguments_MftTakesFilesAndVolumes()
    {
        var options = AgentArguments.Parse(new[] { @"--mft=E:\case\C\$MFT,c:,D:\" }, _ => null);

        Assert.Equal(new[] { @"E:\case\C\$MFT" }, options.MftFiles);
        Assert.Equal(new[] { 'C', 'D' }, options.MftVolumes);
    }

    /// <summary>Real sample: the provider streams the 2+ GB $MFT and emits the staged files under the KAPE volume letter.</summary>
    [Fact]
    public async Task RealMft_EmitsStagedFilesUnderTheVolumeLetter()
    {
        if (KapeSample.Extracted("$MFT") is not { } mft)
        {
            _output.WriteLine($"{KapeSample.EnvironmentVariable} not set; skipped.");
            return;
        }
        var provider = new MftStagingProvider();
        var events = new List<ActivityEvent>();
        provider.EventProduced += (_, e) => events.Add(e);
        provider.AddMftFile(mft);

        await provider.RunToCompletionAsync();

        var result = Assert.Single(provider.OfflineFileResults);
        _output.WriteLine($"events={events.Count} warning={result.Warning}");
        Assert.True(result.Succeeded, result.Error);
        Assert.NotEmpty(events);
        Assert.All(events, e => Assert.StartsWith(@"C:\", (string)e.Fields["MftPath"]));
    }
}
