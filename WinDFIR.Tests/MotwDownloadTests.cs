using System.Globalization;
using System.Text.Json;
using WinDFIR.Core.Detection;
using WinDFIR.Core.Detection.Hunts;
using WinDFIR.Core.Detection.Sigma;
using WinDFIR.Core.Entities;
using WinDFIR.Core.Index;
using WinDFIR.Core.Normalization;
using WinDFIR.Core.Snapshot;
using WinDFIR.Providers;
using Xunit;

namespace WinDFIR.Tests;

public class MotwDownloadTests
{
    private static readonly DateTime T0 = new(2026, 11, 20, 9, 0, 0, DateTimeKind.Utc);
    private const string SavedTo = @"C:\Users\bob\Downloads\invoice_viewer.exe";
    private const string Url = "https://files.example.test/invoice_viewer.exe";
    private const string StreamText = "[ZoneTransfer]\r\nZoneId=3\r\nReferrerUrl=https://mail.example.test/\r\nHostUrl=" + Url + "\r\n";

    private static ActivityEvent Motw(DateTime created, string path = SavedTo, int zone = 3) =>
        ActivityEventNormalizer.Normalize(MotwProvider.BuildEvent(path, "bob", MarkOfTheWeb.Parse(StreamText.Replace("ZoneId=3", $"ZoneId={zone}"))!,
            created, created, 1234));

    private static ActivityEvent Sysmon15(DateTime at, string path = SavedTo, string contents = "[ZoneTransfer]  ZoneId=3  ReferrerUrl=https://www.example.test/  HostUrl=" + Url,
        string image = @"C:\Program Files\Google\Chrome\Application\chrome.exe") => new()
    {
        Timestamp = at,
        Category = "File",
        Action = "Create",
        Evidence = new List<EvidenceRef> { new("EventLog", "Sysmon:15") },
        Summary = "File stream created",
        Fields = new Dictionary<string, object>
        {
            ["LogName"] = "Microsoft-Windows-Sysmon/Operational",
            ["EventId"] = 15,
            ["TargetFilename"] = path + ":Zone.Identifier",
            ["Contents"] = contents,
            ["Image"] = image
        }
    };

    private static ActivityEvent BrowserDownloadEvent(DateTime at, string path = SavedTo) =>
        ActivityEventNormalizer.Normalize(new ActivityEvent
        {
            Timestamp = at,
            Category = BrowserDownload.Category,
            Action = BrowserDownload.Action,
            Evidence = new List<EvidenceRef> { new("BrowserHistory", "History:downloads:1") },
            Summary = "Browser download",
            Fields = new Dictionary<string, object>
            {
                [BrowserDownload.FieldTargetPath] = path,
                [BrowserDownload.FieldUrl] = Url,
                [BrowserDownload.FieldEndTime] = at.AddSeconds(20).ToString("O", CultureInfo.InvariantCulture),
                ["WebBrowser"] = "Chrome"
            }
        });

    private static ActivityEvent ProcessStart(DateTime at, string image) => new()
    {
        Timestamp = at,
        Category = "Process",
        Action = "Start",
        Evidence = new List<EvidenceRef> { new("EventLog", "Sysmon:1") },
        Summary = $"Process create: {image}",
        Fields = new Dictionary<string, object> { ["Image"] = image, ["LogName"] = "Microsoft-Windows-Sysmon/Operational", ["EventId"] = 1 }
    };

    private static string Chain(ActivityEvent detection, string label) =>
        DetectionRecord.From(detection)!.EvidenceChain.Single(c => c.Label == label).Value;

    [Fact]
    public void Parse_ReadsTheStreamAndSysmonsFlattenedForm()
    {
        var file = MarkOfTheWeb.Parse(StreamText + "LastWriterPackageFamilyName=Microsoft.Outlook_8wekyb3d8bbwe\r\n")!;
        Assert.Equal(3, file.ZoneId);
        Assert.Equal(Url, file.HostUrl);
        Assert.Equal("https://mail.example.test/", file.ReferrerUrl);
        Assert.Equal("Microsoft.Outlook_8wekyb3d8bbwe", file.LastWriterPackageFamilyName);
        Assert.True(file.IsFromInternet);

        var flat = MarkOfTheWeb.Parse("[ZoneTransfer]  ZoneId=4  HostUrl=about:internet")!;
        Assert.Equal(4, flat.ZoneId);
        Assert.Equal("about:internet", flat.HostUrl);
    }

    [Theory]
    [InlineData("ZoneId=3\r\nHostUrl=x")]               // no [ZoneTransfer] section
    [InlineData("[ZoneTransfer]\r\nHostUrl=x")]         // no ZoneId
    [InlineData("[ZoneTransfer]\r\nZoneId=9")]          // not a zone
    [InlineData("[ZoneTransfer]\r\nZoneId=-1")]
    [InlineData("")]
    public void Parse_RejectsWhatIsNotAZoneIdentifier(string text) => Assert.Null(MarkOfTheWeb.Parse(text));

    [Theory]
    [InlineData(@"C:\a\x.exe:Zone.Identifier", @"C:\a\x.exe")]
    [InlineData(@"C:\a\x.exe:zone.identifier:$DATA", @"C:\a\x.exe")]
    [InlineData(@"C:\a\x.exe:SmartScreen", null)]
    [InlineData(@"C:\a\x.exe", null)]
    public void FileOfStreamPath(string streamPath, string? expected) => Assert.Equal(expected, MarkOfTheWeb.FileOfStreamPath(streamPath));

    [Fact]
    public void MotwOnlyDownload_IsLinkedToItsRun()
    {
        var detection = Assert.Single(DownloadExecutionHunt.Find(new[] { Motw(T0), ProcessStart(T0.AddMinutes(4), SavedTo) }));
        Assert.Equal(DownloadExecutionHunt.RuleId, detection.Fields[SigmaScanner.FieldRuleId]);
        Assert.Equal(SigmaLevel.High.ToString(), detection.Fields[SigmaScanner.FieldRuleLevel]);
        Assert.Equal(Url, Chain(detection, "From URL"));
        Assert.Equal("https://mail.example.test/", Chain(detection, "Referrer"));
        Assert.Equal("MOTW — time: file creation time (MOTW; approximate)", Chain(detection, "Download seen by"));
    }

    [Fact]
    public void LocalOrIntranetZone_IsNotADownload() =>
        Assert.Empty(DownloadExecutionHunt.Find(new[] { Motw(T0, zone: 1), ProcessStart(T0.AddMinutes(4), SavedTo) }));

    [Fact]
    public void Sysmon15_IsADownloadWithTheWriterNamed()
    {
        var detection = Assert.Single(DownloadExecutionHunt.Find(new[] { Sysmon15(T0), ProcessStart(T0.AddSeconds(30), SavedTo) }));
        Assert.Equal("Sysmon 15 — time: Sysmon event 15 (Zone.Identifier written by chrome.exe)", Chain(detection, "Download seen by"));
        Assert.Equal(Url, Chain(detection, "From URL"));
    }

    [Theory]
    [InlineData(@"C:\Users\bob\Downloads\invoice_viewer.exe:SmartScreen", "[ZoneTransfer]  ZoneId=3")]
    [InlineData(@"C:\Users\bob\Downloads\invoice_viewer.exe:Zone.Identifier", "[ZoneTransfer]  ZoneId=2")]
    public void Sysmon15_OtherStreamOrTrustedZone_IsIgnored(string target, string contents)
    {
        var e = Sysmon15(T0, contents: contents);
        e.Fields["TargetFilename"] = target;
        Assert.Empty(DownloadExecutionHunt.Find(new[] { e, ProcessStart(T0.AddMinutes(1), SavedTo) }));
    }

    [Fact]
    public void RecordsOfTheSameDownload_AreMergedIntoOneHit()
    {
        var detections = DownloadExecutionHunt.Find(new[]
        {
            BrowserDownloadEvent(T0),
            Motw(T0.AddSeconds(1)),
            Sysmon15(T0.AddSeconds(21)),
            ProcessStart(T0.AddMinutes(2), SavedTo)
        });
        var detection = Assert.Single(detections);
        Assert.Equal("Chrome history, Sysmon 15, MOTW", Chain(detection, "Download seen by"));
        Assert.Equal("Chrome", Chain(detection, "Browser"));
        Assert.Equal(T0.ToString("O", CultureInfo.InvariantCulture), detection.Fields[HuntFields.DownloadTime]);

        var runner = HuntRunner.Run(new[] { BrowserDownloadEvent(T0), Motw(T0.AddSeconds(1)), Sysmon15(T0.AddSeconds(21)) });
        Assert.Equal(1, runner.DownloadsExamined);
    }

    [Fact]
    public void MotwLongAfterTheBrowserDownload_IsASecondDownload()
    {
        var detections = DownloadExecutionHunt.Find(new[]
        {
            BrowserDownloadEvent(T0),
            ProcessStart(T0.AddMinutes(2), SavedTo),
            Motw(T0.AddDays(2)),
            ProcessStart(T0.AddDays(2).AddMinutes(1), SavedTo)
        });
        Assert.Equal(2, detections.Count);
    }

    [Fact]
    public void ProgramExtractedFromADownloadedArchive_IsReportedOnceAsTheArchiveHit()
    {
        // Explorer copies the archive's MOTW onto files it extracts, so the extracted program is a "download" too.
        const string zip = @"C:\Users\bob\Downloads\invoice.zip";
        const string extracted = @"C:\Users\bob\AppData\Local\Temp\Temp1_invoice.zip\invoice.exe";
        var detection = Assert.Single(DownloadExecutionHunt.Find(new[]
        {
            BrowserDownloadEvent(T0, zip),
            Motw(T0.AddMinutes(1), extracted),
            ProcessStart(T0.AddMinutes(2), extracted)
        }));
        Assert.Equal(DownloadExecutionHunt.ArchiveRuleId, detection.Fields[SigmaScanner.FieldRuleId]);
    }

    [Fact]
    public void EventLogPayloadShapedLikeAMotwEvent_IsNotADownload()
    {
        var forged = Motw(T0);
        forged.Fields["LogName"] = "Application";
        Assert.Empty(DownloadExecutionHunt.Find(new[] { forged, ProcessStart(T0.AddMinutes(1), SavedTo) }));
    }

    [Fact]
    public void FloodOfSysmonRecordsForOneFile_IsBounded()
    {
        var events = Enumerable.Range(0, 5000).Select(i => Sysmon15(T0.AddHours(i))).Append(ProcessStart(T0.AddMinutes(1), SavedTo)).ToList();
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var downloads = DownloadEvidence.Collect(events);
        Assert.Equal(DownloadEvidence.MaxDownloadsPerPath, downloads.Values.Single().Count);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task Provider_ReadsZoneIdentifierStreams_InProfileDownloadFolders()
    {
        var root = Path.Combine(Path.GetTempPath(), "HostWitness_Motw_" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            var downloads = Directory.CreateDirectory(Path.Combine(root, "bob", "Downloads", "sub")).Parent!.FullName;
            var marked = Path.Combine(downloads, "sub", "tool.exe");
            File.WriteAllText(marked, "MZ");
            File.WriteAllText(marked + ":Zone.Identifier", StreamText);
            File.WriteAllText(Path.Combine(downloads, "plain.exe"), "MZ");                    // no stream
            var other = Directory.CreateDirectory(Path.Combine(root, "bob", "Music")).FullName;  // not scanned
            File.WriteAllText(Path.Combine(other, "x.exe"), "MZ");
            File.WriteAllText(Path.Combine(other, "x.exe") + ":Zone.Identifier", StreamText);

            var events = new List<ActivityEvent>();
            var provider = new MotwProvider(root);
            provider.EventProduced += (_, e) => { lock (events) events.Add(e); };
            await provider.StartAsync();
            await provider.Completion.WaitAsync(TimeSpan.FromSeconds(30));

            var e = Assert.Single(events);
            Assert.Equal(marked, e.Fields[MarkOfTheWeb.FieldFilePath]);
            Assert.Equal(3, e.Fields[MarkOfTheWeb.FieldZoneId]);
            Assert.Equal(Url, e.Fields[MarkOfTheWeb.FieldHostUrl]);
            Assert.Equal("bob", e.Fields["User"]);
            Assert.Equal(marked + ":Zone.Identifier", e.Evidence[0].Reference);
            Assert.Equal(File.GetCreationTimeUtc(marked), e.Timestamp);
        }
        finally
        {
            try { Directory.Delete(root, true); } catch { /* ignore */ }
        }
    }

    [Fact]
    public async Task Exporter_CopiesTheStreamIntoAPlainRawFile()
    {
        var root = Path.Combine(Path.GetTempPath(), "HostWitness_MotwExport_" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            Directory.CreateDirectory(root);
            var file = Path.Combine(root, "tool.exe");
            File.WriteAllText(file, "MZ");
            File.WriteAllText(file + ":Zone.Identifier", StreamText);
            var index = new InMemoryActivityIndex(10);
            index.AddEvent(MotwProvider.BuildEvent(file, "bob", MarkOfTheWeb.Parse(StreamText)!, T0, T0, 2));

            await new SnapshotExporter { UseVssSnapshots = false }.ExportAsync(index, root);

            var snapshotDir = Directory.GetDirectories(root).Single(p => Path.GetFileName(p).StartsWith("snapshot_", StringComparison.OrdinalIgnoreCase));
            var copied = Assert.Single(Directory.GetFiles(Path.Combine(snapshotDir, "raw", "motw")));
            Assert.EndsWith("tool.exe_Zone.Identifier", copied);
            Assert.Equal(StreamText, File.ReadAllText(copied));
            Assert.DoesNotContain(':', new FileInfo(copied).Name);

            using var manifest = JsonDocument.Parse(File.ReadAllText(Path.Combine(snapshotDir, "manifest.json")));
            var summary = manifest.RootElement.GetProperty("collectionSummary");
            Assert.Equal(0, summary.GetProperty("skippedEvidenceReferenceCount").GetInt32());
            Assert.Equal(0, summary.GetProperty("failedEvidenceReferenceCount").GetInt32());
        }
        finally
        {
            try { Directory.Delete(root, true); } catch { /* ignore */ }
        }
    }

}

[Collection("CollectionWarnings")] // static warning queue
public class MotwProviderCapTests
{
    [Theory]
    [InlineData(3, 3, false)] // exactly the cap: everything checked, no warning
    [InlineData(4, 3, true)]  // one more: one file left unchecked, warned
    public async Task FileCap_WarnsOnlyWhenAFileIsLeftUnchecked(int files, int cap, bool warned)
    {
        var user = "capuser" + Guid.NewGuid().ToString("N")[..6];
        var root = Path.Combine(Path.GetTempPath(), "HostWitness_MotwCap_" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            var downloads = Directory.CreateDirectory(Path.Combine(root, user, "Downloads")).FullName;
            for (var i = 0; i < files; i++)
            {
                var file = Path.Combine(downloads, $"f{i}.exe");
                File.WriteAllText(file, "MZ");
                File.WriteAllText(file + ":Zone.Identifier", "[ZoneTransfer]\r\nZoneId=3\r\n");
            }
            WinDFIR.Core.CollectionWarnings.SnapshotAndClear();
            var events = new List<ActivityEvent>();
            var provider = new MotwProvider(root, cap);
            provider.EventProduced += (_, e) => { lock (events) events.Add(e); };
            await provider.StartAsync();
            await provider.Completion.WaitAsync(TimeSpan.FromSeconds(30));

            Assert.Equal(Math.Min(files, cap), events.Count);
            var warnings = WinDFIR.Core.CollectionWarnings.SnapshotAndClear();
            Assert.Equal(warned, warnings.Any(w => w.Contains(user, StringComparison.Ordinal)));
        }
        finally
        {
            try { Directory.Delete(root, true); } catch { /* ignore */ }
        }
    }
}
