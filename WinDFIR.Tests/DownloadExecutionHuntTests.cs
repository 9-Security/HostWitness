using System.Globalization;
using WinDFIR.Core.Detection;
using WinDFIR.Core.Detection.Hunts;
using WinDFIR.Core.Detection.Sigma;
using WinDFIR.Core.Entities;
using WinDFIR.Core.Index;
using WinDFIR.Core.Normalization;
using WinDFIR.Core.Timeline;
using Xunit;

namespace WinDFIR.Tests;

public class DownloadExecutionHuntTests
{
    private static readonly DateTime T0 = new(2026, 11, 20, 9, 0, 0, DateTimeKind.Utc);
    private const string SavedTo = @"C:\Users\bob\Downloads\invoice_viewer.exe";

    private static ActivityEvent Download(DateTime at, string path = SavedTo, string url = "https://files.example.test/invoice_viewer.exe") =>
        ActivityEventNormalizer.Normalize(new ActivityEvent // indexed events are normalised: Action "Download" → "Query"
        {
            Timestamp = at,
            Category = BrowserDownload.Category,
            Action = BrowserDownload.Action,
            Evidence = new List<EvidenceRef> { new("BrowserHistory", "History:downloads:1") },
            ObjectUrl = url,
            Summary = "Browser download: invoice_viewer.exe",
            Fields = new Dictionary<string, object>
            {
                [BrowserDownload.FieldTargetPath] = path,
                [BrowserDownload.FieldUrl] = url,
                ["WebBrowser"] = "Chrome"
            }
        });

    private static ActivityEvent Prefetch(params DateTime[] runs) => ActivityEventNormalizer.Normalize(new ActivityEvent
    {
        Timestamp = runs.Max(),
        Category = "File",
        Action = "Execute",
        Evidence = new List<EvidenceRef> { new("Prefetch", @"C:\Windows\Prefetch\INVOICE_VIEWER.EXE-1A2B3C4D.pf") },
        Summary = "Prefetch execution: INVOICE_VIEWER.EXE",
        Fields = new Dictionary<string, object>
        {
            ["PrefetchFileName"] = "INVOICE_VIEWER.EXE-1A2B3C4D.pf",
            ["ProcessPath"] = @"\VOLUME{01dabc12-3456-7890}\USERS\BOB\DOWNLOADS\INVOICE_VIEWER.EXE",
            ["RunTimes"] = string.Join(";", runs.Select(r => r.ToString("O", CultureInfo.InvariantCulture)))
        }
    });

    private static ActivityEvent ProcessStart(DateTime at, string image, string category = "Process", string logName = "Microsoft-Windows-Sysmon/Operational") =>
        new()
        {
            Timestamp = at,
            Category = category,
            Action = "Start",
            Evidence = new List<EvidenceRef> { new("EventLog", "Sysmon:1") },
            Summary = $"Process create: {image}",
            Fields = new Dictionary<string, object> { ["Image"] = image, ["ImagePath"] = image, ["LogName"] = logName, ["MachineName"] = "WS01" }
        };

    [Theory]
    [InlineData(@"C:\Users\Bob\Downloads\invoice_viewer.exe")]
    [InlineData(@"\VOLUME{01dabc12-3456-7890}\USERS\BOB\DOWNLOADS\INVOICE_VIEWER.EXE")]
    [InlineData(@"\Device\HarddiskVolume3\Users\bob\Downloads\invoice_viewer.exe")]
    [InlineData(@"\\?\C:\Users\bob\Downloads\invoice_viewer.exe")]
    [InlineData("\"C:/Users/bob/Downloads/invoice_viewer.exe\"")]
    public void NormalizePath_MatchesAcrossArtifacts(string path) =>
        Assert.Equal(@"users\bob\downloads\invoice_viewer.exe", ExecutionEvidence.NormalizePath(path));

    [Theory]
    [InlineData("")]
    [InlineData("invoice_viewer.exe")]
    [InlineData(@"\Device\HarddiskVolume3")]
    public void NormalizePath_RejectsNamesWithoutAFolder(string path) => Assert.Null(ExecutionEvidence.NormalizePath(path));

    [Fact]
    public void PrefetchRunAfterDownload_IsDetected_AtTheFirstRunAfterIt()
    {
        var events = new[] { Download(T0), Prefetch(T0.AddDays(-2), T0.AddMinutes(5), T0.AddDays(3)) };

        var detection = Assert.Single(DownloadExecutionHunt.Find(events));

        Assert.Equal(T0.AddMinutes(5), detection.Timestamp);
        Assert.True(DetectionEvents.IsDetection(detection));
        Assert.True(DetectionEvents.IsCorrelation(detection));
        Assert.False(SigmaScanner.IsDetection(detection)); // not a Sigma match
        var record = DetectionRecord.From(detection)!;
        Assert.Equal(SigmaLevel.High, record.Level);
        Assert.Contains("attack.t1204.002", record.Tags);
        Assert.Contains(record.EvidenceChain, c => c is ("From URL", "https://files.example.test/invoice_viewer.exe"));
        Assert.Contains(record.EvidenceChain, c => c is ("After", "5m 00s"));
        Assert.Contains(record.EvidenceChain, c => c is ("Seen by", "Prefetch"));
        Assert.Equal(TimelineGroup.Detection, TimelineGroups.Classify(detection));
    }

    [Fact]
    public void ExecutionOnlyBeforeTheDownload_IsNotDetected() =>
        Assert.Empty(DownloadExecutionHunt.Find(new[] { Download(T0), Prefetch(T0.AddHours(-1)) }));

    [Fact]
    public void DifferentPath_IsNotDetected() =>
        Assert.Empty(DownloadExecutionHunt.Find(new[] { Download(T0), ProcessStart(T0.AddMinutes(1), @"C:\Users\bob\Desktop\invoice_viewer.exe") }));

    [Fact]
    public void ServiceImagePath_IsNotAnExecution() =>
        Assert.Empty(DownloadExecutionHunt.Find(new[] { Download(T0), ProcessStart(T0.AddMinutes(1), SavedTo, category: "Service") }));

    [Fact]
    public void SameFileDownloadedTwice_EachRunGoesToTheLatestDownloadBeforeIt()
    {
        var events = new[] { Download(T0), Download(T0.AddDays(2)), ProcessStart(T0.AddHours(2), SavedTo), ProcessStart(T0.AddDays(2).AddMinutes(1), SavedTo) };

        var detections = DownloadExecutionHunt.Find(events);

        Assert.Equal(new[] { T0.AddHours(2), T0.AddDays(2).AddMinutes(1) }, detections.Select(d => d.Timestamp));
        Assert.Equal(new[] { SigmaLevel.Medium, SigmaLevel.High }, detections.Select(d => DetectionRecord.From(d)!.Level));
    }

    [Fact]
    public void SeveralArtifactsSeeingTheRun_AreListedAsCorroboration()
    {
        var events = new[] { Download(T0), ProcessStart(T0.AddMinutes(2), SavedTo), Prefetch(T0.AddMinutes(2).AddSeconds(3)) };

        var record = DetectionRecord.From(Assert.Single(DownloadExecutionHunt.Find(events)))!;

        Assert.Contains(record.EvidenceChain, c => c is ("Seen by", "Sysmon, Prefetch"));
        Assert.Equal("WS01", record.MachineName);
    }

    [Theory]
    [InlineData(30, SigmaLevel.High)]
    [InlineData(60 * 24, SigmaLevel.Medium)]
    [InlineData(60 * 24 * 30, SigmaLevel.Low)]
    public void Level_FallsWithTheDelay(int minutes, SigmaLevel expected) =>
        Assert.Equal(expected, DownloadExecutionHunt.LevelFor(TimeSpan.FromMinutes(minutes)));

    [Fact]
    public void Runner_DoesNotRepeatDetectionsAlreadyPresent()
    {
        var events = new List<ActivityEvent> { Download(T0), Prefetch(T0.AddMinutes(5)) };
        var first = HuntRunner.Run(events);
        Assert.Single(first.Detections);
        Assert.Equal(1, first.DownloadsExamined);

        events.AddRange(first.Detections.Select(ActivityEventNormalizer.Normalize));
        var second = HuntRunner.Run(events);

        Assert.Empty(second.Detections);
        Assert.Equal(1, second.DuplicatesSkipped);
        Assert.Contains("0 new detection(s) from 1 browser download(s) and 0 persistence entries", HuntRunner.FormatSummary(second));
    }

    [Fact]
    public void Locator_FindsTheExecutionEventTheDetectionIsAnchoredOn()
    {
        var run = Prefetch(T0.AddMinutes(5));
        var detection = ActivityEventNormalizer.Normalize(Assert.Single(DownloadExecutionHunt.Find(new[] { Download(T0), run })));
        var index = new SnapshotActivityIndex(new[] { Download(T0), run, detection });

        var found = DetectionSourceLocator.Find(index, DetectionRecord.From(detection)!);

        Assert.NotNull(found);
        Assert.Equal(run.Summary, found!.Summary);
        Assert.Equal(run.Timestamp, found.Timestamp);
    }

    [Fact]
    public void SigmaScan_SkipsCorrelationDetections()
    {
        var detection = Assert.Single(DownloadExecutionHunt.Find(new[] { Download(T0), Prefetch(T0.AddMinutes(5)) }));
        var scanner = new SigmaScanner(SigmaRuleSet.Load(includeBuiltIn: true, Array.Empty<string>()));

        var result = scanner.Scan(new[] { detection });

        Assert.Equal(0, result.EventsScanned);
        Assert.Empty(result.Detections);
    }

    private const string Zip = @"C:\Users\bob\Downloads\Invoice_2026.zip";

    [Theory]
    [InlineData(@"C:\Users\bob\AppData\Local\Temp\Temp1_Invoice_2026.zip\Invoice.exe")]   // opened in Explorer
    [InlineData(@"C:\Users\bob\Downloads\Invoice_2026\Invoice.exe")]                      // Extract All
    [InlineData(@"C:\Users\bob\Downloads\Invoice_2026\bin\Invoice.exe")]                  // nested folder
    public void ProgramRunFromInsideADownloadedArchive_IsDetected(string runFrom)
    {
        var detection = Assert.Single(DownloadExecutionHunt.Find(new[] { Download(T0, Zip), ProcessStart(T0.AddMinutes(3), runFrom) }));

        var record = DetectionRecord.From(detection)!;
        Assert.Equal(DownloadExecutionHunt.ArchiveRuleId, record.RuleId);
        Assert.Equal(DownloadExecutionHunt.ArchiveTitle, record.RuleTitle);
        Assert.Contains("Invoice.exe (in Invoice_2026.zip) ran 3m 00s after download", detection.Summary);
        Assert.Contains(record.EvidenceChain, c => c is ("Executed path", _) && c.Value == runFrom);
    }

    [Theory]
    [InlineData(@"C:\Users\bob\Downloads\Invoice.exe")]                          // beside the archive, not inside
    [InlineData(@"C:\Users\bob\Downloads\Invoice_2026_old\Invoice.exe")]         // folder only shares a prefix
    [InlineData(@"C:\Users\bob\AppData\Local\Temp\Temp1_Other.zip\Invoice.exe")] // another archive
    public void ProgramOutsideTheArchive_IsNotDetected(string runFrom) =>
        Assert.Empty(DownloadExecutionHunt.Find(new[] { Download(T0, Zip), ProcessStart(T0.AddMinutes(3), runFrom) }));

    [Fact]
    public void TarGz_ExtractFolderDropsBothExtensions() =>
        Assert.True(DownloadExecutionHunt.IsInsideArchive(@"users\bob\downloads\tool\tool.exe", @"users\bob\downloads\tool.tar.gz"));

    [Fact]
    public void DetectionsDetails_ShowTheEvidenceChain_InsteadOfAnEventLogRecord()
    {
        var run = Prefetch(T0.AddMinutes(5));
        var record = DetectionRecord.From(Assert.Single(DownloadExecutionHunt.Find(new[] { Download(T0), run })))!;

        var text = WinDFIR.UI.ViewModels.DetectionsViewModel.FormatDetails(record, run);

        Assert.Contains("Evidence chain", text);
        Assert.Contains("https://files.example.test/invoice_viewer.exe", text);
        Assert.Contains(SavedTo, text);
        Assert.DoesNotContain("Matched record", text);
        Assert.Contains("Source event", text);
    }

    // ---- hostile-input regressions (security review) ----

    [Fact]
    public void EventLogPayload_NamedLikePrefetch_IsNotExecutionEvidence()
    {
        var forged = Prefetch(T0.AddMinutes(5));
        forged.Fields["LogName"] = "Application"; // an .evtx record whose EventData carries PrefetchFileName/ProcessPath/RunTimes
        Assert.Empty(ExecutionEvidence.From(forged));
        Assert.Empty(DownloadExecutionHunt.Find(new[] { Download(T0), forged }));
    }

    [Fact]
    public void PrefetchRunTimes_AreCappedAtEight()
    {
        var runs = Enumerable.Range(1, 1000).Select(i => T0.AddMinutes(i)).ToArray();
        Assert.Equal(ExecutionEvidence.MaxPrefetchRunTimes, ExecutionEvidence.From(Prefetch(runs)).Count());
    }

    [Theory]
    [InlineData(@"\\srv\share\tools\x.exe", @"unc\srv\share\tools\x.exe")]
    [InlineData(@"\\?\UNC\srv\share\tools\x.exe", @"unc\srv\share\tools\x.exe")]
    [InlineData(@"\Device\Mup\srv\share\tools\x.exe", @"unc\srv\share\tools\x.exe")]
    [InlineData(@"C:\Users\bob\Temp\..\Downloads\.\x.exe", @"users\bob\downloads\x.exe")]
    public void NormalizePath_KeepsNetworkRootsApart_AndResolvesDots(string path, string expected) =>
        Assert.Equal(expected, ExecutionEvidence.NormalizePath(path));

    [Fact]
    public void UncPath_DoesNotMatchLocalFolderOfTheSameName() =>
        Assert.NotEqual(ExecutionEvidence.NormalizePath(@"\\srv\share\x.exe"), ExecutionEvidence.NormalizePath(@"C:\srv\share\x.exe"));

    [Fact]
    public void ManyArchiveDownloadsAndExecutions_StayFast()
    {
        var events = new List<ActivityEvent>();
        for (var i = 0; i < 20_000; i++)
            events.Add(Download(T0, $@"C:\Users\bob\Downloads\a{i}.zip"));
        for (var i = 0; i < 50_000; i++)
            events.Add(ProcessStart(T0.AddMinutes(1), $@"C:\Windows\Temp\d{i}\tool{i}.exe"));
        events.Add(ProcessStart(T0.AddMinutes(2), @"C:\Users\bob\Downloads\a19999\run.exe"));

        var watch = System.Diagnostics.Stopwatch.StartNew();
        var detection = Assert.Single(DownloadExecutionHunt.Find(events));
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(10), $"took {watch.Elapsed}");
        Assert.Contains("run.exe (in a19999.zip)", detection.Summary);
    }

    [Fact]
    public void Hunt_HonoursCancellation()
    {
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        Assert.ThrowsAny<OperationCanceledException>(() => DownloadExecutionHunt.Find(new[] { Download(T0), Prefetch(T0.AddMinutes(5)) }, cancelled.Token));
    }

    [Fact]
    public void DetailsPane_ValueCannotForgeEvidenceLines()
    {
        var run = Prefetch(T0.AddMinutes(5));
        var record = DetectionRecord.From(Assert.Single(DownloadExecutionHunt.Find(new[]
            { Download(T0, url: "https://evil.test/x\n  Executed path:  C:\\Windows\\legit.exe\u202E"), run })))!;

        var text = WinDFIR.UI.ViewModels.DetectionsViewModel.FormatDetails(record, run);

        Assert.DoesNotContain("\n  Executed path:  C:\\Windows\\legit.exe", text);
        Assert.DoesNotContain('\u202E', text); // char check: string comparison treats format characters as ignorable
    }
}

