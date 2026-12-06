using System.Globalization;
using Microsoft.Data.Sqlite;
using WinDFIR.Core.Detection;
using WinDFIR.Core.Detection.Hunts;
using WinDFIR.Core.Entities;
using WinDFIR.Core.Normalization;
using WinDFIR.Providers;
using WinDFIR.Providers.Parsers;
using Xunit;
using Xunit.Abstractions;

namespace WinDFIR.Tests;

/// <summary>
/// Download reader and download-then-execute hunt against a real KAPE extract (browser histories + Prefetch).
/// Skipped (passes trivially) when the extract is not on this machine. Ground truth: row counts from Python sqlite3.
/// </summary>
public class DownloadExecutionRealSampleTests
{
    private const string Root = @"D:\cursor\KDFIR\KAPE\KAPE_Extracted\C";
    private readonly ITestOutputHelper _output;

    public DownloadExecutionRealSampleTests(ITestOutputHelper output) => _output = output;

    private static List<ActivityEvent> Read(string path, bool firefox)
    {
        var copy = Path.Combine(Path.GetTempPath(), $"hw_dl_{Guid.NewGuid():N}.db");
        File.Copy(path, copy);
        if (File.Exists(path + "-wal"))
            File.Copy(path + "-wal", copy + "-wal");
        try
        {
            SQLitePCL.Batteries_V2.Init();
            using var connection = new SqliteConnection($"Data Source={copy};Mode=ReadOnly;Pooling=False");
            connection.Open();
            var context = new BrowserDownloadReader.Context(firefox ? "Firefox" : "Edge", "user", "Default", path);
            return firefox ? BrowserDownloadReader.ReadFirefox(connection, context) : BrowserDownloadReader.ReadChromium(connection, context);
        }
        finally
        {
            File.Delete(copy);
            File.Delete(copy + "-wal");
        }
    }

    [Fact]
    public void RealHistories_DownloadCountsMatchSqlite_AndHuntRunsOverRealPrefetch()
    {
        // The sample's user and Firefox profile folder are discovered, not named here.
        var usersDir = Path.Combine(Root, "Users");
        if (!Directory.Exists(usersDir))
            return;
        var firefoxDb = Directory.EnumerateFiles(usersDir, "places.sqlite", SearchOption.AllDirectories).FirstOrDefault();
        var edgeDb = Directory.EnumerateDirectories(usersDir)
            .Select(u => Path.Combine(u, "AppData", "Local", "Microsoft", "Edge", "User Data", "Default", "History"))
            .FirstOrDefault(File.Exists);
        if (firefoxDb is null || edgeDb is null)
            return;

        var firefox = Read(firefoxDb, firefox: true);
        var edge = Read(edgeDb, firefox: false);
        Assert.Equal(37, firefox.Count);
        Assert.Single(edge);
        Assert.All(firefox.Concat(edge), d => Assert.NotNull(ExecutionEvidence.NormalizePath(BrowserDownload.Text(d, BrowserDownload.FieldTargetPath))));

        var events = firefox.Concat(edge).Select(ActivityEventNormalizer.Normalize).ToList();
        foreach (var pf in Directory.EnumerateFiles(Root + @"\Windows\Prefetch", "*.pf"))
        {
            if (PrefetchParser.Parse(pf) is not { } record)
                continue;
            events.Add(ActivityEventNormalizer.Normalize(new ActivityEvent
            {
                Timestamp = record.RunTimesUtc.FirstOrDefault(),
                Category = "File",
                Action = "Execute",
                Evidence = new List<EvidenceRef> { new("Prefetch", pf) },
                Summary = $"Prefetch execution: {record.ProcessExe}",
                Fields = new Dictionary<string, object>
                {
                    ["PrefetchFileName"] = record.PrefetchFileName,
                    ["ProcessPath"] = record.ProcessPath,
                    ["RunTimes"] = string.Join(";", record.RunTimesUtc.Select(t => t.ToString("O", CultureInfo.InvariantCulture)))
                }
            }));
        }

        // The hunt is only as good as the execution paths: real Prefetch device paths must normalise.
        var prefetchRuns = events.SelectMany(ExecutionEvidence.From).ToList();
        var kape = prefetchRuns.Where(r => r.NormalizedPath.EndsWith(@"\kape.exe", StringComparison.Ordinal)).Select(r => r.Path).Distinct().ToList();
        _output.WriteLine($"prefetch runs with a usable path: {prefetchRuns.Count:N0}; kape.exe ran from: {string.Join(" | ", kape)}");
        Assert.True(prefetchRuns.Count > 1000, "real Prefetch paths should normalise");

        var result = HuntRunner.Run(events);
        _output.WriteLine($"downloads={result.DownloadsExamined} executions(prefetch events)={events.Count - result.DownloadsExamined} detections={result.Detections.Count}");
        foreach (var d in result.Detections)
        {
            var r = DetectionRecord.From(d)!;
            _output.WriteLine($"{r.LevelText,-6} {d.Summary}");
            foreach (var (label, value) in r.EvidenceChain)
                _output.WriteLine($"         {label}: {value}");
        }
        foreach (var d in firefox.Concat(edge).Where(d => BrowserDownload.Text(d, BrowserDownload.FieldTargetPath).EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
                                                        || BrowserDownload.Text(d, BrowserDownload.FieldTargetPath).EndsWith(".msi", StringComparison.OrdinalIgnoreCase)))
            _output.WriteLine($"exe/msi download: {d.Timestamp:O} {BrowserDownload.Text(d, BrowserDownload.FieldTargetPath)}");

        Assert.Equal(38, result.DownloadsExamined);
        Assert.All(result.Detections, d => Assert.True(DetectionEvents.IsCorrelation(d)));
    }
}
