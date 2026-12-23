using WinDFIR.Core.Mft;
using Xunit;
using Xunit.Abstractions;

namespace WinDFIR.Tests.Validation;

/// <summary>
/// Real sample ($MFT of a KAPE collection, gated by HOSTWITNESS_KAPE_DIR): the staging-folder executables and scripts
/// found by <see cref="MftStagingScanner"/> against the same rule applied to MFTECmd's full output.
/// </summary>
public class MftStagingDifferentialTests
{
    private readonly ITestOutputHelper _output;

    public MftStagingDifferentialTests(ITestOutputHelper output) => _output = output;

    [Fact]
    public void StagingFiles_AgreeWithMftECmd()
    {
        var mft = KapeSample.Extracted("$MFT");
        var csv = KapeSample.Analysis("FileSystem", "_MFTECmd_$MFT_Output.csv");
        if (mft is null || csv is null)
        {
            _output.WriteLine($"{KapeSample.EnvironmentVariable} not set; skipped.");
            return;
        }

        MftStagingScanResult result;
        using (var stream = new FileStream(mft, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20))
            result = MftStagingScanner.Scan(MftParser.Parse(stream, 1024), int.MaxValue);
        var ours = result.Files.ToDictionary(f => (f.Entry.RecordIndex, f.Entry.SequenceNumber), f => f.RootRelativePath);
        var theirs = ReadMftECmdStagingFiles(csv);

        var missing = theirs.Keys.Except(ours.Keys).ToList();
        var extra = ours.Keys.Except(theirs.Keys).ToList();
        var pathDiffers = ours.Keys.Intersect(theirs.Keys)
            .Where(k => !theirs[k].Contains(ours[k], StringComparer.OrdinalIgnoreCase)).ToList();
        _output.WriteLine($"records={result.RecordsParsed:N0} candidates={result.Candidates:N0} ours={ours.Count:N0} mftecmd={theirs.Count:N0} "
                          + $"missing={missing.Count} extra={extra.Count} pathDiffers={pathDiffers.Count} unresolvedDeleted={result.UnresolvedDeletedCandidates}");
        foreach (var k in missing.Take(10))
            _output.WriteLine($"missing {k}: {string.Join(" | ", theirs[k])}");
        foreach (var k in extra.Take(10))
            _output.WriteLine($"extra {k}: {ours[k]}");
        foreach (var k in pathDiffers.Take(10))
            _output.WriteLine($"path {k}: ours={ours[k]} mftecmd={string.Join(" | ", theirs[k])}");

        // On this sample Desktop/Downloads are redirected to another volume, so the C: matches are all user Temp.
        Assert.True(theirs.Count >= 50, "sample should hold staged files");
        Assert.True(missing.Count <= theirs.Count / 200, $"{missing.Count} staged files MFTECmd found are missing");
        Assert.True(extra.Count <= theirs.Count / 200, $"{extra.Count} staged files MFTECmd did not place there");
        Assert.True(pathDiffers.Count <= theirs.Count / 200, $"{pathDiffers.Count} paths differ");
    }

    /// <summary>MFTECmd rows (one per file name; hard links give several) under a staging folder, keyed by entry and sequence.</summary>
    private static Dictionary<(long, int), List<string>> ReadMftECmdStagingFiles(string csv)
    {
        var rows = new Dictionary<(long, int), List<string>>();
        int entry = -1, sequence = -1, parentPath = -1, fileName = -1, isDirectory = -1, isAds = -1, needed = 0;
        foreach (var (headers, fields) in CsvGroundTruth.Stream(csv))
        {
            if (entry < 0)
            {
                entry = headers.IndexOf("EntryNumber");
                sequence = headers.IndexOf("SequenceNumber");
                parentPath = headers.IndexOf("ParentPath");
                fileName = headers.IndexOf("FileName");
                isDirectory = headers.IndexOf("IsDirectory");
                isAds = headers.IndexOf("IsAds");
                needed = new[] { entry, sequence, parentPath, fileName, isDirectory, isAds }.Max() + 1;
            }
            if (fields.Count < needed || fields[isDirectory] == "True" || fields[isAds] == "True")
                continue;
            var name = fields[fileName];
            if (MftStagingScanner.Classify(name) is null)
                continue;
            var segments = fields[parentPath].TrimStart('.').Split('\\', StringSplitOptions.RemoveEmptyEntries).Append(name).ToList();
            if (MftStagingScanner.StagingArea(segments) is null)
                continue;
            var key = (long.Parse(fields[entry]), int.Parse(fields[sequence]));
            if (!rows.TryGetValue(key, out var paths))
                rows[key] = paths = new List<string>();
            paths.Add(string.Join('\\', segments));
        }
        return rows;
    }
}
