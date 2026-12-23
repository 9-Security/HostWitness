using WinDFIR.Core.Snapshot;
using Xunit;

namespace WinDFIR.Tests;

public class CollectionTrustAssessorTests
{
    private static CollectionTrustSignal Signal(CollectionTrustReport report, string name) =>
        Assert.Single(report.Signals, s => s.Name == name);

    [Fact]
    public void CleanForensicManifest_IsGreen()
    {
        const string manifest = """
        {
          "complete": true,
          "snapshotFormat": "1.0",
          "toolVersion": "1.2.0",
          "collectionTime": "2026-06-06T00:00:00Z",
          "registryMode": "offline_only",
          "registryLiveEnabled": false,
          "modeProfile": "forensic_strict",
          "host": { "hostname": "WS01" },
          "collectionSummary": {
            "sourceEventCount": 1000,
            "exportedEventCount": 1000,
            "eventCap": 500000,
            "wasEventCountCapped": false,
            "evidenceReferenceCount": 5,
            "copiedArtifactFileCount": 5,
            "skippedEvidenceReferenceCount": 0,
            "failedEvidenceReferenceCount": 0,
            "wasArtifactCopyIncomplete": false,
            "usedVssSnapshotForArtifactCopy": true,
            "etwDroppedEventTotal": 0,
            "uiBackpressureDroppedTotal": 0
          },
          "preflight": { "isAdministrator": true, "warnings": [], "errors": [] }
        }
        """;

        var report = CollectionTrustAssessor.AssessManifestJson(manifest, SnapshotIntegrityStatus.Verified);

        Assert.True(report.ManifestPresent);
        Assert.Equal(CollectionTrustLevel.Green, report.OverallLevel);
        Assert.Equal("WS01", report.Hostname);
        Assert.Equal(1000, report.ExportedEventCount);
        Assert.All(report.Signals, s => Assert.Equal(CollectionTrustLevel.Green, s.Level));
    }

    [Fact]
    public void CappedEvents_AreRed_WithLostCount()
    {
        const string manifest = """
        {
          "complete": true,
          "collectionSummary": {
            "sourceEventCount": 600000,
            "exportedEventCount": 500000,
            "eventCap": 500000,
            "wasEventCountCapped": true
          }
        }
        """;

        var report = CollectionTrustAssessor.AssessManifestJson(manifest);

        var sig = Signal(report, "Event truncation");
        Assert.Equal(CollectionTrustLevel.Red, sig.Level);
        Assert.Contains("100,000", sig.Detail);
        Assert.Equal(CollectionTrustLevel.Red, report.OverallLevel);
    }

    [Fact]
    public void FailedArtifactCopy_IsRed_SkippedIsAmber()
    {
        const string failed = """
        { "complete": true, "collectionSummary": { "failedEvidenceReferenceCount": 3, "skippedEvidenceReferenceCount": 0 } }
        """;
        var failedReport = CollectionTrustAssessor.AssessManifestJson(failed);
        Assert.Equal(CollectionTrustLevel.Red, Signal(failedReport, "Raw artifact copy").Level);

        const string skipped = """
        { "complete": true, "collectionSummary": { "failedEvidenceReferenceCount": 0, "skippedEvidenceReferenceCount": 2, "wasArtifactCopyIncomplete": true } }
        """;
        var skippedReport = CollectionTrustAssessor.AssessManifestJson(skipped);
        Assert.Equal(CollectionTrustLevel.Amber, Signal(skippedReport, "Raw artifact copy").Level);
    }

    [Fact]
    public void MftReferencesNotBundledByDesign_StayGreen_AndAreNamed()
    {
        const string manifest = """
        { "complete": true, "collectionSummary": { "failedEvidenceReferenceCount": 0, "skippedEvidenceReferenceCount": 0, "notBundledEvidenceReferenceCount": 83 } }
        """;

        var signal = Signal(CollectionTrustAssessor.AssessManifestJson(manifest), "Raw artifact copy");

        Assert.Equal(CollectionTrustLevel.Green, signal.Level);
        Assert.Contains("83", signal.Detail);
        Assert.Contains("$MFT", signal.Detail);
    }

    [Fact]
    public void EtwDrops_AreAmber_ButUiBackpressureNotedAsNonDataLoss()
    {
        const string manifest = """
        {
          "complete": true,
          "collectionSummary": { "etwDroppedEventTotal": 1500, "uiBackpressureDroppedTotal": 200 }
        }
        """;

        var report = CollectionTrustAssessor.AssessManifestJson(manifest);

        var etw = Signal(report, "ETW completeness");
        Assert.Equal(CollectionTrustLevel.Amber, etw.Level);
        Assert.Contains("1,500", etw.Detail);

        var ui = Signal(report, "UI render backpressure");
        Assert.Equal(CollectionTrustLevel.Amber, ui.Level);
        Assert.Contains("unaffected", ui.Detail);
    }

    [Fact]
    public void NotComplete_IsRed()
    {
        var report = CollectionTrustAssessor.AssessManifestJson("""{ "complete": false }""");
        Assert.Equal(CollectionTrustLevel.Red, Signal(report, "Bundle completeness").Level);
        Assert.Equal(CollectionTrustLevel.Red, report.OverallLevel);
    }

    [Fact]
    public void NonAdminAndLiveRegistry_AreAmber()
    {
        const string manifest = """
        {
          "complete": true,
          "registryMode": "live_non_forensic",
          "preflight": { "isAdministrator": false, "warnings": [], "errors": [] }
        }
        """;

        var report = CollectionTrustAssessor.AssessManifestJson(manifest);
        Assert.Equal(CollectionTrustLevel.Amber, Signal(report, "Privilege").Level);
        Assert.Equal(CollectionTrustLevel.Amber, Signal(report, "Registry mode").Level);
        Assert.Equal(CollectionTrustLevel.Amber, report.OverallLevel);
    }

    [Fact]
    public void PreflightErrors_AreRed()
    {
        const string manifest = """
        { "complete": true, "preflight": { "isAdministrator": true, "errors": ["Output directory preflight failed: access denied"], "warnings": [] } }
        """;
        var report = CollectionTrustAssessor.AssessManifestJson(manifest);
        Assert.Equal(CollectionTrustLevel.Red, Signal(report, "Preflight").Level);
    }

    [Fact]
    public void MissingFields_AreUnknownAndTreatedAsAmber()
    {
        // Minimal manifest: most signals cannot be determined -> Unknown -> Amber aggregation.
        var report = CollectionTrustAssessor.AssessManifestJson("""{ }""");

        Assert.True(report.ManifestPresent);
        var etw = Signal(report, "ETW completeness");
        Assert.True(etw.IsUnknown);
        Assert.Equal(CollectionTrustLevel.Amber, etw.Level);
        Assert.Equal(CollectionTrustLevel.Amber, report.OverallLevel);
    }

    [Fact]
    public void InvalidJson_ReportsMissingManifestRed()
    {
        var report = CollectionTrustAssessor.AssessManifestJson("not json {");
        Assert.False(report.ManifestPresent);
        Assert.Equal(CollectionTrustLevel.Red, report.OverallLevel);
    }

    [Fact]
    public void IntegrityFailure_DrivesOverallRed_EvenWithCleanSummary()
    {
        const string manifest = """{ "complete": true, "preflight": { "isAdministrator": true } }""";
        var report = CollectionTrustAssessor.AssessManifestJson(manifest, SnapshotIntegrityStatus.Failed);
        Assert.Equal(CollectionTrustLevel.Red, Signal(report, "Integrity").Level);
        Assert.Equal(CollectionTrustLevel.Red, report.OverallLevel);
    }

    [Fact]
    public void KnownLimitations_AreReadFromObjectOrArray()
    {
        const string asObject = """
        { "complete": true, "knownLimitations": { "etw": "throttling may drop events", "rootkit": "not detected" } }
        """;
        var objReport = CollectionTrustAssessor.AssessManifestJson(asObject);
        Assert.Equal(2, objReport.KnownLimitations.Count);

        const string asArray = """
        { "complete": true, "knownLimitations": ["a", "b", "c"] }
        """;
        var arrReport = CollectionTrustAssessor.AssessManifestJson(asArray);
        Assert.Equal(3, arrReport.KnownLimitations.Count);
    }

    [Fact]
    public void AssessFolder_MissingManifest_IsRed()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "HostWitness_TrustNoManifest_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var report = CollectionTrustAssessor.AssessFolder(tempDir);
            Assert.False(report.ManifestPresent);
            Assert.Equal(CollectionTrustLevel.Red, report.OverallLevel);
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void AssessFolder_ReadsManifestFromSnapshotSubdirectory()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "HostWitness_TrustFolder_" + Guid.NewGuid().ToString("N"));
        var snapshotDir = Path.Combine(tempDir, "snapshot_20260606_000000");
        Directory.CreateDirectory(snapshotDir);
        try
        {
            File.WriteAllText(Path.Combine(snapshotDir, "manifest.json"),
                """{ "complete": true, "collectionSummary": { "wasEventCountCapped": false }, "preflight": { "isAdministrator": true } }""");

            var report = CollectionTrustAssessor.AssessFolder(tempDir);
            Assert.True(report.ManifestPresent);
            Assert.Equal(snapshotDir, report.SnapshotDirectory);
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Theory]
    [InlineData("""{ "complete": true, "snapshotFormat": "1.0" }""", CollectionTrustLevel.Green, false)]
    [InlineData("""{ "complete": true, "snapshotFormat": "1.7" }""", CollectionTrustLevel.Amber, false)]
    [InlineData("""{ "complete": true }""", CollectionTrustLevel.Amber, true)]
    [InlineData("""{ "complete": true, "snapshotFormat": "2.0" }""", CollectionTrustLevel.Red, false)]
    [InlineData("""{ "complete": true, "snapshotFormat": "garbage" }""", CollectionTrustLevel.Red, false)]
    [InlineData("""{ "complete": true, "snapshotFormat": 1 }""", CollectionTrustLevel.Red, false)]
    public void SnapshotFormat_SignalReflectsCompatibility(string manifest, CollectionTrustLevel expected, bool expectUnknown)
    {
        var report = CollectionTrustAssessor.AssessManifestJson(manifest);
        var signal = Signal(report, "Snapshot format");
        Assert.Equal(expected, signal.Level);
        Assert.Equal(expectUnknown, signal.IsUnknown);
    }

    [Fact]
    public void OfflineSources_AbsentFromManifest_AddsNoSignal()
    {
        var report = CollectionTrustAssessor.AssessManifestJson("""{ "complete": true }""");
        Assert.DoesNotContain(report.Signals, s => s.Name == "Offline sources");
    }

    [Fact]
    public void OfflineSources_AllCompleted_IsGreen()
    {
        const string manifest = """
        { "complete": true, "offlineSources": [ { "provider": "EventLogProvider", "completed": true, "timedOut": false,
            "files": [ { "path": "a.evtx", "records": 5, "recordsSkipped": 0, "error": null, "warning": null } ] } ] }
        """;
        Assert.Equal(CollectionTrustLevel.Green, Signal(CollectionTrustAssessor.AssessManifestJson(manifest), "Offline sources").Level);
    }

    [Fact]
    public void OfflineSources_Incomplete_IsRedAndNamesProvider()
    {
        const string manifest = """
        { "complete": true, "offlineSources": [
            { "provider": "EventLogProvider", "completed": false, "timedOut": true, "files": [] },
            { "provider": "SrumProvider", "completed": true, "files": [ { "path": "SRUDB.dat", "records": 9 } ] } ] }
        """;
        var report = CollectionTrustAssessor.AssessManifestJson(manifest);
        var signal = Signal(report, "Offline sources");
        Assert.Equal(CollectionTrustLevel.Red, signal.Level);
        Assert.Contains("EventLogProvider (timed out)", signal.Detail);
        Assert.DoesNotContain("SrumProvider", signal.Detail);
        Assert.Equal(CollectionTrustLevel.Red, report.OverallLevel);
    }

    [Fact]
    public void OfflineSources_Malformed_IsUnknown()
    {
        var signal = Signal(CollectionTrustAssessor.AssessManifestJson("""{ "complete": true, "offlineSources": "yes" }"""), "Offline sources");
        Assert.True(signal.IsUnknown);
    }

    [Fact]
    public void OfflineSources_FileErrorWithinCompletedProvider_IsRed()
    {
        const string manifest = """
        { "complete": true, "offlineSources": [ { "provider": "EventLogProvider", "completed": true, "files": [
            { "path": "C:\\case\\Security.evtx", "records": 100, "error": null },
            { "path": "C:\\case\\System.evtx", "records": 0, "error": "File not found." } ] } ] }
        """;
        var signal = Signal(CollectionTrustAssessor.AssessManifestJson(manifest), "Offline sources");
        Assert.Equal(CollectionTrustLevel.Red, signal.Level);
        Assert.Contains("System.evtx: File not found.", signal.Detail);
    }

    [Fact]
    public void OfflineSources_FileWarningOnly_IsAmber()
    {
        const string manifest = """
        { "complete": true, "offlineSources": [ { "provider": "SrumProvider", "completed": true, "files": [
            { "path": "SRUDB.dat", "records": 20000, "error": null, "warning": "1 table(s) truncated" } ] } ] }
        """;
        Assert.Equal(CollectionTrustLevel.Amber, Signal(CollectionTrustAssessor.AssessManifestJson(manifest), "Offline sources").Level);
    }

    [Theory]
    [InlineData("0", CollectionTrustLevel.Green)]
    [InlineData("1500", CollectionTrustLevel.Red)]
    public void IndexEviction_IsReported(string evicted, CollectionTrustLevel expected)
    {
        var manifest = "{ \"complete\": true, \"indexEvictedEvents\": " + evicted + " }";
        Assert.Equal(expected, Signal(CollectionTrustAssessor.AssessManifestJson(manifest), "Index eviction").Level);
    }

    [Fact]
    public void IndexEviction_AbsentFromManifest_AddsNoSignal()
    {
        var report = CollectionTrustAssessor.AssessManifestJson("""{ "complete": true }""");
        Assert.DoesNotContain(report.Signals, s => s.Name == "Index eviction");
    }

    // Tampered or truncated manifests must not read as "complete" (fail closed).
    [Theory]
    [InlineData("""{ "complete": true, "offlineSources": [] }""")]
    [InlineData("""{ "complete": true, "offlineSources": [ "x" ] }""")]
    [InlineData("""{ "complete": true, "offlineSources": [ { "provider": "P", "completed": true } ] }""")]
    public void OfflineSources_MissingOrMalformedParts_AreNotGreen(string manifest)
    {
        Assert.NotEqual(CollectionTrustLevel.Green, Signal(CollectionTrustAssessor.AssessManifestJson(manifest), "Offline sources").Level);
    }

    [Theory]
    [InlineData("""{ "error": 1 }""")]
    [InlineData("""{ "error": { "x": 1 } }""")]
    [InlineData("""{ "recordsSkipped": 3 }""")]
    [InlineData("\"not an object\"")]
    public void OfflineSources_WrongTypedFileProblems_AreRed(string file)
    {
        var manifest = "{ \"complete\": true, \"offlineSources\": [ { \"provider\": \"P\", \"completed\": true, \"files\": [ " + file + " ] } ] }";
        Assert.Equal(CollectionTrustLevel.Red, Signal(CollectionTrustAssessor.AssessManifestJson(manifest), "Offline sources").Level);
    }

    [Fact]
    public void HeadlessManifest_WithoutEvictionCount_IsUnknown()
    {
        const string manifest = """{ "complete": true, "preflight": { "executionContext": "agent_headless" } }""";
        Assert.True(Signal(CollectionTrustAssessor.AssessManifestJson(manifest), "Index eviction").IsUnknown);
    }

    [Fact]
    public void ManifestStrings_CannotForgeLinesInSignalDetail()
    {
        const string manifest = """
        { "complete": true, "offlineSources": [ { "provider": "P", "completed": true, "files": [
            { "path": "a.evtx", "records": 1, "error": "bad\n[GREEN] Integrity: verified\u001b[2J\u202e" } ] } ] }
        """;
        var detail = Signal(CollectionTrustAssessor.AssessManifestJson(manifest), "Offline sources").Detail;
        Assert.DoesNotContain('\n', detail);
        Assert.DoesNotContain('\u001b', detail);
        Assert.DoesNotContain('\u202e', detail);
    }

    [Fact]
    public void CollectionWarnings_AreAmber()
    {
        const string manifest = """{ "complete": true, "collectionWarnings": [ "SRUM: failed to parse SRUDB.dat — locked" ] }""";
        Assert.Equal(CollectionTrustLevel.Amber, Signal(CollectionTrustAssessor.AssessManifestJson(manifest), "Collection warnings").Level);
    }
}
