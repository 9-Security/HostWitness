using WinDFIR.Core.Snapshot;
using Xunit;

namespace WinDFIR.Tests;

/// <summary>
/// snapshotFormat versioning: same major loads (newer minor with a caveat), any other major or a
/// non-version value is refused by the importer, and an unversioned (legacy) bundle still loads.
/// </summary>
public class SnapshotFormatTests
{
    private const string OneEventTimeline =
        """{"events":[{"timestamp":"2026-01-01T00:00:00.0000000Z","category":"File","action":"Open","summary":"e1","fields":{},"evidence":[],"confidence":"Medium"}]}""";

    [Theory]
    [InlineData(null, SnapshotFormatCompatibility.Unversioned)]
    [InlineData("", SnapshotFormatCompatibility.Unversioned)]
    [InlineData("1.0", SnapshotFormatCompatibility.Current)]
    [InlineData("1", SnapshotFormatCompatibility.Current)]
    [InlineData(" 1.0 ", SnapshotFormatCompatibility.Current)]
    [InlineData("1.3", SnapshotFormatCompatibility.NewerMinor)]
    [InlineData("2.0", SnapshotFormatCompatibility.Unsupported)]
    [InlineData("0.9", SnapshotFormatCompatibility.Unsupported)]
    [InlineData("1.0.1", SnapshotFormatCompatibility.Unsupported)]
    [InlineData("v1", SnapshotFormatCompatibility.Unsupported)]
    [InlineData("99999999999", SnapshotFormatCompatibility.Unsupported)]
    [InlineData("١.٠", SnapshotFormatCompatibility.Unsupported)]   // Arabic-Indic "1.0"
    [InlineData("１.0", SnapshotFormatCompatibility.Unsupported)]         // full-width "1"
    public void Classify_MapsValuesToCompatibility(string? raw, SnapshotFormatCompatibility expected)
    {
        Assert.Equal(expected, SnapshotFormat.Classify(raw).Compatibility);
    }

    [Fact]
    public void Current_MatchesMajorAndMinor()
    {
        Assert.Equal($"{SnapshotFormat.CurrentMajor}.{SnapshotFormat.CurrentMinor}", SnapshotFormat.Current);
        Assert.Equal(SnapshotFormatCompatibility.Current, SnapshotFormat.Classify(SnapshotFormat.Current).Compatibility);
    }

    [Theory]
    [InlineData("""{ "snapshotFormat": "2.0" }""")]
    [InlineData("""{ "snapshotFormat": "not-a-version" }""")]
    [InlineData("""{ "snapshotFormat": 1 }""")]
    public async Task Importer_RefusesUnsupportedFormat(string manifest)
    {
        var dir = CreateBundle(manifest);
        try
        {
            await Assert.ThrowsAsync<NotSupportedException>(() => SnapshotImporter.LoadFromFolderAsync(dir));
            Assert.Throws<NotSupportedException>(() => SnapshotImporter.LoadFromFolder(dir));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Theory]
    [InlineData("""{ "snapshotFormat": "1.0" }""")]
    [InlineData("""{ "snapshotFormat": "1.4" }""")]
    [InlineData("""{ "complete": true }""")]
    [InlineData("not json")]
    [InlineData(null)]
    public async Task Importer_LoadsSupportedOrUnversionedBundle(string? manifest)
    {
        var dir = CreateBundle(manifest);
        try
        {
            var index = await SnapshotImporter.LoadFromFolderAsync(dir);
            Assert.Equal(1, index.EventCount);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void Importer_ChecksFormatOfResolvedSnapshotSubdirectory()
    {
        var parent = Path.Combine(Path.GetTempPath(), "HostWitness_FormatParent_" + Guid.NewGuid().ToString("N")[..8]);
        var snapshotDir = Path.Combine(parent, "snapshot_20260101_000000");
        Directory.CreateDirectory(snapshotDir);
        try
        {
            File.WriteAllText(Path.Combine(snapshotDir, "timeline.json"), OneEventTimeline);
            File.WriteAllText(Path.Combine(snapshotDir, "manifest.json"), """{ "snapshotFormat": "2.0" }""");

            Assert.Throws<NotSupportedException>(() => SnapshotImporter.LoadFromFolder(parent));
        }
        finally
        {
            Directory.Delete(parent, recursive: true);
        }
    }

    [Fact]
    public void Importer_ReadsUtf16Manifest_TheSameWayAsTheTrustReport()
    {
        var dir = CreateBundle(null);
        try
        {
            // UTF-16 (with BOM) used to be invisible to the format check but readable by the trust report.
            File.WriteAllText(Path.Combine(dir, "manifest.json"), """{ "snapshotFormat": "2.0" }""", System.Text.Encoding.Unicode);
            Assert.Throws<NotSupportedException>(() => SnapshotImporter.LoadFromFolder(dir));

            File.WriteAllText(Path.Combine(dir, "manifest.json"), "{ \"snapshotFormat\": \"١.٠\" }", System.Text.Encoding.Unicode);
            Assert.Throws<NotSupportedException>(() => SnapshotImporter.LoadFromFolder(dir));
            var report = CollectionTrustAssessor.AssessFolder(dir);
            Assert.Equal(CollectionTrustLevel.Red, Assert.Single(report.Signals, s => s.Name == "Snapshot format").Level);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void UnsupportedFormat_MessageIsBounded()
    {
        var dir = CreateBundle(null);
        try
        {
            File.WriteAllText(Path.Combine(dir, "manifest.json"), "{ \"snapshotFormat\": \"" + new string('x', 200_000) + "\" }");
            var ex = Assert.Throws<NotSupportedException>(() => SnapshotImporter.LoadFromFolder(dir));
            Assert.True(ex.Message.Length < 400, $"message length {ex.Message.Length}");
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void TrustReport_AssessesTheBundleTheImporterLoads_NotAParentManifest()
    {
        var parent = Path.Combine(Path.GetTempPath(), "HostWitness_FormatMismatch_" + Guid.NewGuid().ToString("N")[..8]);
        var child = Path.Combine(parent, "snapshot_20260101_000000");
        Directory.CreateDirectory(child);
        try
        {
            File.WriteAllText(Path.Combine(parent, "manifest.json"), """{ "snapshotFormat": "1.0", "complete": true }""");
            File.WriteAllText(Path.Combine(child, "timeline.json"), OneEventTimeline);
            File.WriteAllText(Path.Combine(child, "manifest.json"), """{ "snapshotFormat": "1.7", "complete": false }""");

            Assert.Equal(child, SnapshotBundleLocator.Resolve(parent));
            var report = CollectionTrustAssessor.AssessFolder(parent);

            Assert.Equal(child, report.SnapshotDirectory);
            Assert.Equal(CollectionTrustLevel.Red, Assert.Single(report.Signals, s => s.Name == "Bundle completeness").Level);
            Assert.Equal(CollectionTrustLevel.Amber, Assert.Single(report.Signals, s => s.Name == "Snapshot format").Level);
        }
        finally
        {
            Directory.Delete(parent, recursive: true);
        }
    }

    private static string CreateBundle(string? manifestJson)
    {
        var dir = Path.Combine(Path.GetTempPath(), "HostWitness_Format_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "timeline.json"), OneEventTimeline);
        if (manifestJson != null)
            File.WriteAllText(Path.Combine(dir, "manifest.json"), manifestJson);
        return dir;
    }
}
