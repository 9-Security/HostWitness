using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using WinDFIR.Core.Entities;
using WinDFIR.Core.Index;
using WinDFIR.Core.Repository;
using WinDFIR.Core.Snapshot;
using Xunit;

namespace WinDFIR.Tests;

/// <summary>
/// Tests for the HTTP evidence-intake path (P5 multi-host): the <see cref="HttpArtifactSink"/> client and the
/// <see cref="BundleIntakeService"/> server. Client/server are exercised end-to-end over an in-process transport
/// (deterministic, no sockets), the server's safety logic is tested directly, and one smoke test runs the real
/// <see cref="HttpListenerBundleIntakeServer"/> over a loopback socket (self-skipping if it needs a URL ACL).
/// </summary>
public sealed class HttpArtifactSinkTests : IDisposable
{
    private readonly string _workDir;

    public HttpArtifactSinkTests()
    {
        _workDir = Path.Combine(Path.GetTempPath(), "HostWitness_HttpSinkTests_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_workDir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_workDir, recursive: true); } catch { /* best effort */ }
    }

    [Fact]
    public async Task Publish_UploadsAndFinalizes_OverHttp()
    {
        var collectionId = Guid.NewGuid().ToString("D");
        var bundle = await CreateBundleAsync("c1", collectionId);
        var repoRoot = Path.Combine(_workDir, "repo");
        var service = new BundleIntakeService(repoRoot);
        using var http = NewInProcessClient(service);
        var sink = new HttpArtifactSink(http, "http://intake.test/");

        var result = await sink.PublishBundleAsync(bundle);

        Assert.Equal(BundlePublishStatus.Published, result.Status);
        Assert.Equal(collectionId, result.CollectionId);
        Assert.True(result.FilesCopied > 0);

        var dest = Path.Combine(repoRoot, Environment.MachineName, collectionId);
        var verify = await SnapshotIntegrityVerifier.VerifyFolderAsync(dest);
        Assert.Equal(SnapshotIntegrityStatus.Verified, verify.Status);
    }

    [Fact]
    public async Task Publish_IsIdempotent_OnSecondCall()
    {
        var collectionId = Guid.NewGuid().ToString("D");
        var bundle = await CreateBundleAsync("c1", collectionId);
        var repoRoot = Path.Combine(_workDir, "repo");
        var service = new BundleIntakeService(repoRoot);
        using var http = NewInProcessClient(service);
        var sink = new HttpArtifactSink(http, "http://intake.test/");

        var first = await sink.PublishBundleAsync(bundle);
        var second = await sink.PublishBundleAsync(bundle);

        Assert.Equal(BundlePublishStatus.Published, first.Status);
        Assert.Equal(BundlePublishStatus.AlreadyPresent, second.Status);
        Assert.Equal(0, second.FilesCopied);
    }

    [Fact]
    public async Task Publish_Resumes_WhenServerAlreadyHasSomeFiles()
    {
        var collectionId = Guid.NewGuid().ToString("D");
        var bundle = await CreateBundleAsync("c1", collectionId);
        var repoRoot = Path.Combine(_workDir, "repo");
        var service = new BundleIntakeService(repoRoot);

        // Pre-stage one identical file (manifest.json) as if a prior upload was interrupted after sending it.
        var manifestPath = Path.Combine(bundle, "manifest.json");
        var manifestSha = await Sha256Hex(manifestPath);
        await using (var fs = File.OpenRead(manifestPath))
        {
            var stored = await service.ReceiveFileAsync(collectionId, "manifest.json", manifestSha, fs, fs.Length);
            Assert.Equal(IntakeReceiveStatus.Stored, stored);
        }

        using var http = NewInProcessClient(service);
        var sink = new HttpArtifactSink(http, "http://intake.test/");
        var result = await sink.PublishBundleAsync(bundle);

        Assert.Equal(BundlePublishStatus.Published, result.Status);
        Assert.True(result.FilesSkipped >= 1, $"expected the pre-staged file to be skipped, got {result.FilesSkipped}");
    }

    [Fact]
    public async Task Publish_Fails_WhenSourceTampered_WithoutContactingServer()
    {
        var collectionId = Guid.NewGuid().ToString("D");
        var bundle = await CreateBundleAsync("c1", collectionId);
        var repoRoot = Path.Combine(_workDir, "repo");
        var service = new BundleIntakeService(repoRoot);
        using var http = NewInProcessClient(service);
        var sink = new HttpArtifactSink(http, "http://intake.test/");

        await File.AppendAllTextAsync(Path.Combine(bundle, "timeline.json"), "\n/* tampered */");

        var result = await sink.PublishBundleAsync(bundle);

        Assert.Equal(BundlePublishStatus.Failed, result.Status);
        Assert.False(Directory.Exists(Path.Combine(repoRoot, Environment.MachineName, collectionId)));
    }

    [Fact]
    public async Task Publish_Succeeds_WhenTokenMatches()
    {
        var collectionId = Guid.NewGuid().ToString("D");
        var bundle = await CreateBundleAsync("c1", collectionId);
        var repoRoot = Path.Combine(_workDir, "repo");
        var service = new BundleIntakeService(repoRoot);
        using var http = NewInProcessClient(service, expectedToken: "s3cret");
        var sink = new HttpArtifactSink(http, "http://intake.test/", authToken: "s3cret", allowPlaintextToken: true);

        var result = await sink.PublishBundleAsync(bundle);

        Assert.Equal(BundlePublishStatus.Published, result.Status);
    }

    [Theory]
    [InlineData("wrong-token")]
    [InlineData(null)]
    public async Task Publish_Fails_WhenTokenMissingOrWrong(string? presentedToken)
    {
        var collectionId = Guid.NewGuid().ToString("D");
        var bundle = await CreateBundleAsync("c1", collectionId);
        var repoRoot = Path.Combine(_workDir, "repo");
        var service = new BundleIntakeService(repoRoot);
        using var http = NewInProcessClient(service, expectedToken: "s3cret");
        var sink = new HttpArtifactSink(http, "http://intake.test/", authToken: presentedToken, allowPlaintextToken: true);

        var result = await sink.PublishBundleAsync(bundle);

        Assert.Equal(BundlePublishStatus.Failed, result.Status);
        Assert.NotEmpty(result.Issues);
        // A rejected client must not have created any repository entry.
        Assert.False(Directory.Exists(Path.Combine(repoRoot, Environment.MachineName, collectionId)));
    }

    [Theory]
    [InlineData(null, null, true)]          // auth disabled -> always allowed
    [InlineData("", "anything", true)]       // empty expected -> auth disabled
    [InlineData("tok", null, false)]         // required but none presented
    [InlineData("tok", "Bearer wrong", false)]
    [InlineData("tok", "Bearer tok", true)]
    [InlineData("tok", "bearer tok", true)]  // scheme is case-insensitive
    [InlineData("tok", "tok", false)]        // missing scheme prefix
    public void IntakeAuth_IsAuthorized_Cases(string? expected, string? header, bool allowed)
    {
        Assert.Equal(allowed, IntakeAuth.IsAuthorized(header, expected));
    }

    [Fact]
    public async Task ReceiveFile_RejectsPathTraversal_AndHashMismatch()
    {
        var repoRoot = Path.Combine(_workDir, "repo");
        var service = new BundleIntakeService(repoRoot);
        var bytes = Encoding.UTF8.GetBytes("payload");
        var goodSha = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes)).ToLowerInvariant();

        var id = Guid.NewGuid().ToString("D");
        var wrongSha = new string('0', 64);

        await using (var ms = new MemoryStream(bytes))
            Assert.Equal(IntakeReceiveStatus.InvalidRequest, await service.ReceiveFileAsync(id, @"..\..\evil.txt", goodSha, ms, ms.Length));

        await using (var ms = new MemoryStream(bytes))
            Assert.Equal(IntakeReceiveStatus.HashMismatch, await service.ReceiveFileAsync(id, "ok.txt", wrongSha, ms, ms.Length));

        await using (var ms = new MemoryStream(bytes))
            Assert.Equal(IntakeReceiveStatus.Stored, await service.ReceiveFileAsync(id, "raw/ok.txt", goodSha, ms, ms.Length));
    }

    [Fact]
    public async Task Publish_ReturnsFailed_NotThrows_WhenServerErrorsOnComplete()
    {
        var collectionId = Guid.NewGuid().ToString("D");
        var bundle = await CreateBundleAsync("c1", collectionId);
        using var http = new HttpClient(new CompleteErrorHandler()) { BaseAddress = new Uri("http://intake.test/") };
        var sink = new HttpArtifactSink(http, "http://intake.test/");

        var result = await sink.PublishBundleAsync(bundle); // must not throw

        Assert.Equal(BundlePublishStatus.Failed, result.Status);
        Assert.NotEmpty(result.Issues);
    }

    [Fact]
    public async Task ReceiveFile_LeavesNoOrphan_OnHashMismatch()
    {
        var repoRoot = Path.Combine(_workDir, "repo");
        var service = new BundleIntakeService(repoRoot);
        var bytes = Encoding.UTF8.GetBytes("payload");

        var id = Guid.NewGuid().ToString("D");

        await using (var ms = new MemoryStream(bytes))
            Assert.Equal(IntakeReceiveStatus.HashMismatch,
                await service.ReceiveFileAsync(id, "raw/x.bin", new string('0', 64), ms, ms.Length));

        // Nothing landed in the per-collection staging dir...
        var stagingDir = Path.Combine(repoRoot, ".intake", id);
        Assert.True(!Directory.Exists(stagingDir)
            || !Directory.EnumerateFiles(stagingDir, "*", SearchOption.AllDirectories).Any());
        // ...and the scratch temp was cleaned up.
        var scratch = Path.Combine(repoRoot, ".intake", ".tmp");
        Assert.True(!Directory.Exists(scratch) || !Directory.EnumerateFiles(scratch).Any());
    }

    [Fact]
    public async Task Complete_Fails_WhenStagedSetIsIncomplete()
    {
        var collectionId = Guid.NewGuid().ToString("D");
        var bundle = await CreateBundleAsync("c1", collectionId);
        var repoRoot = Path.Combine(_workDir, "repo");
        var service = new BundleIntakeService(repoRoot);

        // Stage only the manifest (no timeline.json / hashes.txt) — the integrity gate must reject it.
        var manifestPath = Path.Combine(bundle, "manifest.json");
        await using (var fs = File.OpenRead(manifestPath))
            await service.ReceiveFileAsync(collectionId, "manifest.json", await Sha256Hex(manifestPath), fs, fs.Length);

        var result = await service.CompleteAsync(collectionId);

        Assert.Equal(nameof(BundlePublishStatus.Failed), result.Status);
        Assert.NotEmpty(result.Issues);
    }

    [Fact]
    public async Task Publish_OverRealLoopbackSocket()
    {
        var collectionId = Guid.NewGuid().ToString("D");
        var bundle = await CreateBundleAsync("c1", collectionId);
        var repoRoot = Path.Combine(_workDir, "repo");
        var service = new BundleIntakeService(repoRoot);

        var prefix = $"http://127.0.0.1:{GetFreePort()}/";
        HttpListenerBundleIntakeServer server;
        try
        {
            server = new HttpListenerBundleIntakeServer(service, prefix);
            server.Start();
        }
        catch (HttpListenerException)
        {
            return; // No URL ACL for this prefix on this machine (needs netsh/admin); skip the socket smoke test.
        }

        using (server)
        using (var http = new HttpClient())
        {
            var sink = new HttpArtifactSink(http, prefix);
            var result = await sink.PublishBundleAsync(bundle);

            Assert.Equal(BundlePublishStatus.Published, result.Status);
            // The intake reports where it stored the bundle relative to the repository, never its own absolute path.
            Assert.False(Path.IsPathRooted(result.DestinationPath));
            var verify = await SnapshotIntegrityVerifier.VerifyFolderAsync(Path.Combine(repoRoot, result.DestinationPath!));
            Assert.Equal(SnapshotIntegrityStatus.Verified, verify.Status);
        }
    }

    [Fact]
    public async Task RealSocket_EnforcesToken()
    {
        var collectionId = Guid.NewGuid().ToString("D");
        var bundle = await CreateBundleAsync("c1", collectionId);
        var repoRoot = Path.Combine(_workDir, "repo");
        var service = new BundleIntakeService(repoRoot);

        var prefix = $"http://127.0.0.1:{GetFreePort()}/";
        HttpListenerBundleIntakeServer server;
        try
        {
            server = new HttpListenerBundleIntakeServer(service, prefix, new IntakeServerOptions { AuthToken = SocketToken });
            server.Start();
        }
        catch (HttpListenerException)
        {
            return; // needs a URL ACL on this machine; skip the socket test
        }

        using (server)
        using (var http = new HttpClient())
        {
            var wrong = await new HttpArtifactSink(http, prefix, authToken: "nope-" + SocketToken).PublishBundleAsync(bundle);
            Assert.Equal(BundlePublishStatus.Failed, wrong.Status);
            Assert.False(Directory.Exists(Path.Combine(repoRoot, Environment.MachineName, collectionId)));

            var right = await new HttpArtifactSink(http, prefix, authToken: SocketToken).PublishBundleAsync(bundle);
            Assert.Equal(BundlePublishStatus.Published, right.Status);
        }
    }

    // --- helpers ---

    private const string SocketToken = "test-token-0123456789abcdefghijklmnopqrstuvwxyz";

    private static HttpClient NewInProcessClient(BundleIntakeService service, string? expectedToken = null) =>
        new(InProcessIntakeHandler.For(service, expectedToken)) { BaseAddress = new Uri("http://intake.test/") };

    private static int GetFreePort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    private static async Task<string> Sha256Hex(string filePath)
    {
        await using var stream = File.OpenRead(filePath);
        var hash = await System.Security.Cryptography.SHA256.HashDataAsync(stream);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    private async Task<string> CreateBundleAsync(string label, string collectionId)
    {
        var caseDir = Path.Combine(_workDir, label);
        var artifactDir = Path.Combine(caseDir, "artifacts");
        Directory.CreateDirectory(artifactDir);
        var artifactPath = Path.Combine(artifactDir, "recent.lnk");
        await File.WriteAllTextAsync(artifactPath, "artifact-bytes-" + label);

        var index = new InMemoryActivityIndex(100);
        index.AddEvent(new ActivityEvent
        {
            Timestamp = DateTime.UtcNow,
            Category = "File",
            Action = "Open",
            Summary = "http sink test",
            Evidence = new List<EvidenceRef> { new("RecentLnk", artifactPath) }
        });

        var outDir = Path.Combine(caseDir, "out");
        Directory.CreateDirectory(outDir);
        var exporter = new SnapshotExporter { UseVssSnapshots = false };
        var options = new SnapshotExportOptions
        {
            ManifestExtras = new Dictionary<string, object?> { ["collectionId"] = collectionId }
        };
        return await exporter.ExportAsync(index, outDir, options);
    }

    /// <summary>Serves valid status/file responses but a 500 on complete, to prove the client returns Failed (not throws).</summary>
    private sealed class CompleteErrorHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            HttpResponseMessage response;
            if (path.EndsWith("/status", StringComparison.Ordinal))
            {
                var bytes = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new BundleStatusResponse(), HttpIntakeContract.Json);
                response = new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(bytes) { Headers = { ContentType = new("application/json") } }
                };
            }
            else if (path.EndsWith("/files", StringComparison.Ordinal))
            {
                response = new HttpResponseMessage(HttpStatusCode.OK);
            }
            else if (path.EndsWith("/complete", StringComparison.Ordinal))
            {
                response = new HttpResponseMessage(HttpStatusCode.InternalServerError);
            }
            else
            {
                response = new HttpResponseMessage(HttpStatusCode.NotFound);
            }

            return Task.FromResult(response);
        }
    }
}
