using WinDFIR.Core.Entities;
using WinDFIR.Core.Index;
using WinDFIR.Core.Snapshot;
using Xunit;

namespace WinDFIR.Tests;

/// <summary>Opening a snapshot: verify, import and assess trust against one resolved bundle folder.</summary>
public sealed class SnapshotOpenServiceTests : IDisposable
{
    private readonly string _workDir = Path.Combine(Path.GetTempPath(), "HostWitness_Open_" + Guid.NewGuid().ToString("N")[..8]);

    public SnapshotOpenServiceTests() => Directory.CreateDirectory(_workDir);

    public void Dispose()
    {
        try { Directory.Delete(_workDir, recursive: true); } catch (IOException) { }
    }

    private async Task<string> ExportBundleAsync(int events)
    {
        var index = new InMemoryActivityIndex(100);
        for (var i = 0; i < events; i++)
        {
            index.AddEvent(new ActivityEvent
            {
                Category = "File", Action = "Open", Timestamp = new DateTime(2026, 1, 1, 0, 0, i, DateTimeKind.Utc),
                Summary = $"e{i}", Evidence = new List<EvidenceRef>()
            });
        }
        return await new SnapshotExporter { UseVssSnapshots = false }.ExportAsync(index, _workDir);
    }

    [Fact]
    public async Task VerifiedBundle_OpensWithTrustReport_FromParentFolder()
    {
        var bundle = await ExportBundleAsync(3);

        var verified = await SnapshotOpenService.VerifyAsync(_workDir); // parent: resolves to the snapshot_* child
        Assert.Equal(Path.GetFullPath(bundle), Path.GetFullPath(verified.FolderPath));
        Assert.False(verified.NeedsConfirmation);
        Assert.Null(SnapshotOpenService.BuildIntegrityPrompt(verified.Integrity));

        var loaded = await SnapshotOpenService.LoadAsync(verified);
        Assert.False(loaded.IsEmpty);
        Assert.Equal(3, loaded.Index!.EventCount);
        Assert.NotNull(loaded.TrustReport);
    }

    [Fact]
    public async Task TamperedBundle_NeedsConfirmation_AndTrustSeesTheFailure()
    {
        var bundle = await ExportBundleAsync(2);
        await File.AppendAllTextAsync(Path.Combine(bundle, "timeline.json"), " ");

        var verified = await SnapshotOpenService.VerifyAsync(bundle);
        Assert.True(verified.NeedsConfirmation);
        var prompt = SnapshotOpenService.BuildIntegrityPrompt(verified.Integrity)!;
        Assert.Equal("Snapshot Integrity Failed", prompt.Title);
        Assert.EndsWith("Open snapshot anyway?", prompt.Message);

        var loaded = await SnapshotOpenService.LoadAsync(verified);
        Assert.Contains(loaded.TrustReport!.Signals, s => s.Level == CollectionTrustLevel.Red);
    }

    [Fact]
    public async Task EmptyBundle_IsReportedEmpty_WithoutTrustReport()
    {
        var bundle = await ExportBundleAsync(0);
        var loaded = await SnapshotOpenService.LoadAsync(await SnapshotOpenService.VerifyAsync(bundle));
        Assert.True(loaded.IsEmpty);
        Assert.Null(loaded.TrustReport);
    }

    [Fact]
    public void Prompt_ListsAtMostFiveIssues_AndStripsControlCharacters()
    {
        var integrity = new SnapshotIntegrityVerificationResult
        {
            Status = SnapshotIntegrityStatus.Unverified,
            Issues = Enumerable.Range(0, 8).Select(i => $"bad{i}‮\u001b").ToList()
        };
        var prompt = SnapshotOpenService.BuildIntegrityPrompt(integrity)!;

        Assert.Equal("Snapshot Not Verified", prompt.Title);
        Assert.Contains("bad4", prompt.Message);
        Assert.DoesNotContain("bad5", prompt.Message);
        Assert.Contains("...and 3 more issue(s).", prompt.Message);
        Assert.DoesNotContain('‮', prompt.Message);
        Assert.DoesNotContain('\u001b', prompt.Message);
    }
}
