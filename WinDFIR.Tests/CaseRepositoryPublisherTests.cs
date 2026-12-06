using WinDFIR.Core.Entities;
using WinDFIR.Core.Index;
using WinDFIR.Core.Repository;
using WinDFIR.Core.Snapshot;
using Xunit;

namespace WinDFIR.Tests;

/// <summary>The publish step both hosts share: outcome, wording, and no exceptions escaping to the host.</summary>
public sealed class CaseRepositoryPublisherTests : IDisposable
{
    private readonly string _workDir = Path.Combine(Path.GetTempPath(), "HostWitness_Publish_" + Guid.NewGuid().ToString("N")[..8]);

    public CaseRepositoryPublisherTests() => Directory.CreateDirectory(_workDir);

    public void Dispose()
    {
        try { Directory.Delete(_workDir, recursive: true); } catch (IOException) { }
    }

    private async Task<string> ExportBundleAsync()
    {
        var index = new InMemoryActivityIndex(10);
        index.AddEvent(new ActivityEvent
        {
            Category = "File", Action = "Open", Timestamp = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc),
            Summary = "e", Evidence = new List<EvidenceRef>()
        });
        var outDir = Path.Combine(_workDir, "out");
        Directory.CreateDirectory(outDir);
        return await new SnapshotExporter { UseVssSnapshots = false }.ExportAsync(index, outDir);
    }

    [Fact]
    public async Task Publish_ThenRepublish_IsPublishedThenAlreadyPresent()
    {
        var bundle = await ExportBundleAsync();
        var repo = Path.Combine(_workDir, "repo");
        string? announced = null;

        var first = await CaseRepositoryPublisher.PublishAsync(repo, null, bundle, onPublishing: d => announced = d);
        Assert.True(first.Succeeded);
        Assert.Equal(BundlePublishStatus.Published, first.Result!.Status);
        Assert.StartsWith("Published to ", first.Summary);
        Assert.NotNull(announced);

        var second = await CaseRepositoryPublisher.PublishAsync(repo, null, bundle);
        Assert.True(second.Succeeded);
        Assert.Equal(BundlePublishStatus.AlreadyPresent, second.Result!.Status);
        Assert.Contains("nothing to do", second.Summary);
    }

    [Fact]
    public async Task MissingBundle_FailsWithIssues()
    {
        var outcome = await CaseRepositoryPublisher.PublishAsync(Path.Combine(_workDir, "repo"), null, Path.Combine(_workDir, "nope"));
        Assert.False(outcome.Succeeded);
        Assert.Equal("Publish failed.", outcome.Summary);
        Assert.NotEmpty(outcome.Issues);
    }

    [Fact]
    public async Task InvalidTarget_IsAFailedOutcome_NotAnException()
    {
        var outcome = await CaseRepositoryPublisher.PublishAsync("   ", null, _workDir);
        Assert.False(outcome.Succeeded);
        Assert.Null(outcome.Result);
        Assert.Single(outcome.Issues);
    }

    [Fact]
    public void FailedResult_IssuesAreSanitizedAndBounded()
    {
        var result = BundlePublishResult.Fail(new[] { "remote said\n[OK] Published\u001b[2J" + new string('x', 2000) });
        var outcome = CaseRepositoryPublisher.FromResult(result);

        var issue = Assert.Single(outcome.Issues);
        Assert.DoesNotContain('\n', issue);
        Assert.DoesNotContain('\u001b', issue);
        Assert.True(issue.Length <= CaseRepositoryPublisher.MaxIssueLength + 1);
    }
}
