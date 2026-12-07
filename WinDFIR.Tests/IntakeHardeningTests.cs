using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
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
/// The evidence intake's protections: storage limits, path and id validation, staging expiry, rate limiting and
/// authentication lockout, the concurrency limit, the audit log, the startup safety checks, and the client's
/// handling of refusals (retry on 429/503, the server's reason in the failure).
/// </summary>
public sealed class IntakeHardeningTests : IDisposable
{
    private readonly string _workDir;

    public IntakeHardeningTests()
    {
        _workDir = Path.Combine(Path.GetTempPath(), "HostWitness_IntakeHardening_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_workDir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_workDir, recursive: true); } catch { /* best effort */ }
    }

    private string RepoRoot => Path.Combine(_workDir, "repo");

    private BundleIntakeService NewService(IntakeLimits? limits = null, Func<string, long?>? freeSpace = null, Func<DateTime>? clock = null) =>
        new(RepoRoot, null, limits, freeSpace ?? (_ => null), clock);

    private static string NewId() => Guid.NewGuid().ToString("D");

    private static async Task<IntakeReceiveStatus> Upload(BundleIntakeService service, string id, string path, string text, long? declared = -1)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        var sha = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
        await using var ms = new MemoryStream(bytes);
        return await service.ReceiveFileAsync(id, path, sha, ms, declared == -1 ? bytes.Length : declared);
    }

    // --- path and id validation ---

    [Theory]
    [InlineData("timeline.json:hidden")]      // alternate data stream
    [InlineData("a:b.txt")]
    [InlineData("CON")]                        // device names
    [InlineData("raw/NUL.txt")]
    [InlineData("raw/com1.evtx")]
    [InlineData("/rooted.txt")]
    [InlineData(@"C:\Windows\evil.txt")]
    [InlineData(@"\\server\share\x.txt")]
    [InlineData("a/../b.txt")]
    [InlineData("./a.txt")]
    [InlineData("a./b.txt")]                   // Windows would trim the dot
    [InlineData("a /b.txt")]                   // ... or the space
    [InlineData(" a/b.txt")]
    [InlineData("a//b.txt")]
    [InlineData("x*.txt")]
    [InlineData("a\tb.txt")]
    [InlineData("a\nb.txt")]
    public async Task Receive_RejectsUnsafePaths(string path)
    {
        var service = NewService();
        Assert.Equal(IntakeReceiveStatus.InvalidRequest, await Upload(service, NewId(), path, "x"));
        Assert.Equal(0, service.OpenBundleCount);
    }

    [Theory]
    [InlineData("raw/evtx/Security.evtx")]
    [InlineData(@"raw\hives\SYSTEM")]
    [InlineData("file name with spaces.txt")]
    [InlineData("Microsoft-Windows-Sysmon%4Operational.evtx")]
    public async Task Receive_AcceptsPlainRelativePaths(string path)
    {
        Assert.Equal(IntakeReceiveStatus.Stored, await Upload(NewService(), NewId(), path, "x"));
    }

    [Fact]
    public async Task Receive_RejectsOverlongAndOverdeepPaths()
    {
        var service = NewService(new IntakeLimits { MaxRelativePathLength = 50, MaxPathDepth = 3 });
        Assert.Equal(IntakeReceiveStatus.InvalidRequest, await Upload(service, NewId(), new string('a', 51), "x"));
        Assert.Equal(IntakeReceiveStatus.InvalidRequest, await Upload(service, NewId(), "a/b/c/d.txt", "x"));
        Assert.Equal(IntakeReceiveStatus.Stored, await Upload(service, NewId(), "a/b/c.txt", "x"));
    }

    [Theory]
    [InlineData("id")]
    [InlineData("..")]
    [InlineData("00000000-0000-0000-0000-000000000000/../x")]
    [InlineData("{6F9619FF-8B86-D011-B42D-00C04FC964FF}")] // braces: not the exporter's format
    public async Task CollectionId_MustBeAGuid(string id)
    {
        var service = NewService();
        Assert.False(BundleIntakeService.IsValidCollectionId(id));
        Assert.Equal(IntakeReceiveStatus.InvalidRequest, await Upload(service, id, "a.txt", "x"));
        await Assert.ThrowsAsync<ArgumentException>(() => service.GetStatusAsync(id));
        await Assert.ThrowsAsync<ArgumentException>(() => service.CompleteAsync(id));
    }

    [Fact]
    public async Task Receive_RejectsMalformedSha()
    {
        var service = NewService();
        await using var ms = new MemoryStream(new byte[] { 1 });
        Assert.Equal(IntakeReceiveStatus.InvalidRequest, await service.ReceiveFileAsync(NewId(), "a.txt", "deadbeef", ms, 1));
    }

    // --- size limits ---

    [Fact]
    public async Task Receive_RequiresDeclaredLength()
    {
        Assert.Equal(IntakeReceiveStatus.LengthRequired, await Upload(NewService(), NewId(), "a.txt", "abc", declared: null));
    }

    [Fact]
    public async Task Receive_RefusesOversizedFile_WithoutReadingIt()
    {
        var service = NewService(new IntakeLimits { MaxFileBytes = 10 });
        var sha = new string('0', 64);
        var result = await service.ReceiveFileAsync(NewId(), "a.txt", sha, new ThrowingStream(), declaredLength: 11);
        Assert.Equal(IntakeReceiveStatus.FileTooLarge, result);
    }

    [Fact]
    public async Task Receive_StopsReading_WhenBodyExceedsDeclaredLength()
    {
        var service = NewService();
        var id = NewId();
        Assert.Equal(IntakeReceiveStatus.FileTooLarge, await Upload(service, id, "a.txt", "0123456789", declared: 4));
        Assert.Equal(IntakeReceiveStatus.HashMismatch, await Upload(service, id, "b.txt", "0123", declared: 10)); // truncated
        Assert.Equal(0, service.OpenBundleCount);
        Assert.False(Directory.Exists(Path.Combine(RepoRoot, ".intake", id)));
    }

    [Fact]
    public async Task Receive_EnforcesBundleSize_AndReplacementIsNotCountedTwice()
    {
        var service = NewService(new IntakeLimits { MaxBundleBytes = 10 });
        var id = NewId();
        Assert.Equal(IntakeReceiveStatus.Stored, await Upload(service, id, "a.txt", "123456"));
        Assert.Equal(IntakeReceiveStatus.BundleTooLarge, await Upload(service, id, "b.txt", "123456"));
        Assert.Equal(IntakeReceiveStatus.Stored, await Upload(service, id, "a.txt", "654321")); // replaces a.txt
        Assert.Equal(IntakeReceiveStatus.Stored, await Upload(service, id, "b.txt", "1234"));
    }

    [Fact]
    public async Task Receive_EnforcesFileCount()
    {
        var service = NewService(new IntakeLimits { MaxFilesPerBundle = 2 });
        var id = NewId();
        Assert.Equal(IntakeReceiveStatus.Stored, await Upload(service, id, "a.txt", "a"));
        Assert.Equal(IntakeReceiveStatus.Stored, await Upload(service, id, "b.txt", "b"));
        Assert.Equal(IntakeReceiveStatus.TooManyFiles, await Upload(service, id, "c.txt", "c"));
        Assert.Equal(IntakeReceiveStatus.Stored, await Upload(service, id, "a.txt", "A")); // replacing is fine
    }

    [Fact]
    public async Task Receive_EnforcesOpenCollections_AndARefusalHoldsNoSlot()
    {
        var service = NewService(new IntakeLimits { MaxOpenBundles = 1 });
        Assert.Equal(IntakeReceiveStatus.Stored, await Upload(service, NewId(), "a.txt", "a"));
        Assert.Equal(IntakeReceiveStatus.TooManyOpenBundles, await Upload(service, NewId(), "a.txt", "a"));
        Assert.Equal(1, service.OpenBundleCount);
    }

    [Fact]
    public async Task Receive_KeepsMinimumFreeDiskSpace()
    {
        var service = NewService(new IntakeLimits { MinFreeDiskBytes = 100 }, freeSpace: _ => 105);
        var id = NewId();
        Assert.Equal(IntakeReceiveStatus.InsufficientStorage, await Upload(service, id, "a.txt", "0123456789"));
        Assert.Equal(IntakeReceiveStatus.Stored, await Upload(service, id, "a.txt", "0123"));
    }

    // --- restart and expiry ---

    [Fact]
    public async Task Restart_ReloadsStaging_ForLimitsAndResume()
    {
        var id = NewId();
        var first = NewService(new IntakeLimits { MaxBundleBytes = 10 });
        Assert.Equal(IntakeReceiveStatus.Stored, await Upload(first, id, "raw/a.txt", "123456"));

        var second = NewService(new IntakeLimits { MaxBundleBytes = 10 });
        Assert.Equal(1, second.OpenBundleCount);
        var status = await second.GetStatusAsync(id);
        Assert.Equal(Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("123456"))).ToLowerInvariant(),
            status.StagedFiles["raw/a.txt"]);
        Assert.Equal(IntakeReceiveStatus.BundleTooLarge, await Upload(second, id, "b.txt", "123456"));
    }

    [Fact]
    public async Task Sweep_DiscardsOnlyExpiredStaging()
    {
        var now = new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);
        var service = NewService(new IntakeLimits { StagingExpiry = TimeSpan.FromDays(7) }, clock: () => now);
        var stale = NewId();
        var fresh = NewId();
        Assert.Equal(IntakeReceiveStatus.Stored, await Upload(service, stale, "a.txt", "a"));
        now = now.AddDays(6);
        Assert.Equal(IntakeReceiveStatus.Stored, await Upload(service, fresh, "a.txt", "a"));
        now = now.AddDays(2); // stale: 8 days idle, fresh: 2 days

        var removed = await service.SweepExpiredStagingAsync();

        Assert.Equal(new[] { stale }, removed);
        Assert.False(Directory.Exists(Path.Combine(RepoRoot, ".intake", stale)));
        Assert.True(Directory.Exists(Path.Combine(RepoRoot, ".intake", fresh)));
        Assert.Equal(1, service.OpenBundleCount);
    }

    // --- rate limiting and authentication lockout ---

    [Fact]
    public void RateLimiter_LimitsRequestsPerMinute()
    {
        var now = new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);
        var limiter = new IntakeRateLimiter(requestsPerMinute: 3, utcNow: () => now);
        for (var i = 0; i < 3; i++)
            Assert.True(limiter.TryAcquire("10.0.0.1", out _));
        Assert.False(limiter.TryAcquire("10.0.0.1", out var retry));
        Assert.True(retry > TimeSpan.Zero && retry <= TimeSpan.FromMinutes(1));
        Assert.True(limiter.TryAcquire("10.0.0.2", out _)); // other clients are unaffected

        now = now.AddMinutes(1);
        Assert.True(limiter.TryAcquire("10.0.0.1", out _));
    }

    [Fact]
    public void RateLimiter_BlocksAfterRepeatedAuthFailures()
    {
        var now = new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);
        var limiter = new IntakeRateLimiter(authFailuresBeforeBlock: 3, blockDuration: TimeSpan.FromMinutes(15), utcNow: () => now);
        Assert.False(limiter.RecordAuthFailure("10.0.0.1"));
        Assert.False(limiter.RecordAuthFailure("10.0.0.1"));
        Assert.True(limiter.RecordAuthFailure("10.0.0.1"));

        Assert.False(limiter.TryAcquire("10.0.0.1", out var retry));
        Assert.Equal(TimeSpan.FromMinutes(15), retry);
        now = now.AddMinutes(16);
        Assert.True(limiter.TryAcquire("10.0.0.1", out _));
    }

    [Fact]
    public async Task Router_BlocksAddress_EvenWithTheRightToken_AfterRepeatedFailures()
    {
        const string token = "right-token-0123456789abcdefghijklmnop";
        var router = new IntakeRequestRouter(NewService(),
            new IntakeServerOptions { AuthToken = token, AuthFailuresBeforeBlock = 2, DisableAuditLog = true });
        var id = NewId();

        Assert.Equal(401, (await router.HandleAsync(Status(id, "Bearer wrong"))).StatusCode);
        Assert.Equal(401, (await router.HandleAsync(Status(id, "Bearer wrong"))).StatusCode);
        var blocked = await router.HandleAsync(Status(id, "Bearer " + token));
        Assert.Equal(429, blocked.StatusCode);
        Assert.NotNull(blocked.RetryAfter);

        // Another address is not affected.
        Assert.Equal(200, (await router.HandleAsync(Status(id, "Bearer " + token) with { Client = "10.0.0.9" })).StatusCode);
    }

    [Fact]
    public async Task Router_RefusesBeyondConcurrencyLimit_WithRetryAfter()
    {
        var router = new IntakeRequestRouter(NewService(), new IntakeServerOptions { MaxConcurrentRequests = 1, DisableAuditLog = true });
        var gate = new BlockingStream();
        var id = NewId();
        var upload = router.HandleAsync(new IntakeRequest
        {
            Method = "PUT", Path = $"bundles/{id}/files", FilePath = "a.txt", ContentSha256 = new string('0', 64),
            ContentLength = 1, Body = gate, Client = "10.0.0.1"
        });
        await gate.Started.Task.WaitAsync(TimeSpan.FromSeconds(10));

        var busy = await router.HandleAsync(Status(id, null));
        Assert.Equal(503, busy.StatusCode);
        Assert.NotNull(busy.RetryAfter);

        gate.Release.SetResult();
        await upload;
        Assert.Equal(200, (await router.HandleAsync(Status(id, null))).StatusCode);
    }

    [Theory]
    [InlineData("GET", "bundles/{id}/files", 405)]
    [InlineData("DELETE", "bundles/{id}/status", 405)]
    [InlineData("GET", "bundles/{id}/other", 404)]
    [InlineData("GET", "admin", 404)]
    [InlineData("GET", "bundles/not-a-guid/status", 400)]
    [InlineData("GET", "bundles/{id}/status/extra", 404)]
    public async Task Router_AnswersUnknownOrMalformedRequests(string method, string path, int expected)
    {
        var router = new IntakeRequestRouter(NewService(), new IntakeServerOptions { DisableAuditLog = true });
        var response = await router.HandleAsync(new IntakeRequest
        {
            Method = method, Path = path.Replace("{id}", NewId()), Client = "10.0.0.1"
        });
        Assert.Equal(expected, response.StatusCode);
        Assert.IsType<IntakeErrorBody>(response.Body);
    }

    [Fact]
    public async Task Router_MapsRefusalsToStatusCodes()
    {
        var service = NewService(new IntakeLimits { MaxFileBytes = 4 });
        var router = new IntakeRequestRouter(service, new IntakeServerOptions { DisableAuditLog = true });
        var id = NewId();
        IntakeRequest Put(long? length) => new()
        {
            Method = "PUT", Path = $"bundles/{id}/files", FilePath = "a.txt", ContentSha256 = new string('0', 64),
            ContentLength = length, Body = new MemoryStream(new byte[] { 1, 2, 3 }), Client = "10.0.0.1"
        };

        Assert.Equal(411, (await router.HandleAsync(Put(null))).StatusCode);
        var tooLarge = await router.HandleAsync(Put(5));
        Assert.Equal(413, tooLarge.StatusCode);
        Assert.Contains("per-file limit", ((IntakeErrorBody)tooLarge.Body!).Error);
        Assert.Equal(400, (await router.HandleAsync(Put(3))).StatusCode); // hash mismatch
    }

    // --- audit log ---

    [Fact]
    public async Task AuditLog_RecordsEveryRequest_WithoutTheToken()
    {
        const string token = "audit-secret-token-0123456789abcdefghij";
        var auditPath = Path.Combine(_workDir, "audit", "intake-audit.jsonl");
        var router = new IntakeRequestRouter(NewService(), new IntakeServerOptions { AuthToken = token, AuditLogPath = auditPath });
        var id = NewId();

        await router.HandleAsync(Status(id, "Bearer " + token));
        await router.HandleAsync(Status(id, "Bearer wrong"));
        await router.HandleAsync(new IntakeRequest
        {
            Method = "PUT", Path = $"bundles/{id}/files", FilePath = "evil\nline.txt", ContentSha256 = new string('0', 64),
            ContentLength = 1, Body = new MemoryStream(new byte[] { 1 }), Authorization = "Bearer " + token, Client = "10.0.0.1"
        });

        var lines = await File.ReadAllLinesAsync(auditPath);
        Assert.Equal(3, lines.Length); // the newline in the path did not split a record
        Assert.DoesNotContain(token, string.Join("\n", lines));
        using var first = System.Text.Json.JsonDocument.Parse(lines[0]);
        Assert.Equal("status", first.RootElement.GetProperty("action").GetString());
        Assert.Equal(id, first.RootElement.GetProperty("collectionId").GetString());
        Assert.Equal(200, first.RootElement.GetProperty("status").GetInt32());
        Assert.Contains("authentication failed", lines[1]);
        Assert.Contains("InvalidRequest", lines[2]);
    }

    // --- startup safety checks ---

    [Theory]
    [InlineData("https://+:8443/", "long", false, false, true)]
    [InlineData("https://+:8443/", null, false, false, false)]   // no token on a reachable prefix
    [InlineData("https://+:8443/", null, true, false, true)]     // ... unless --no-auth
    [InlineData("http://+:8080/", "long", false, false, false)]  // plaintext on a reachable prefix
    [InlineData("http://+:8080/", "long", false, true, true)]    // ... unless --allow-plaintext
    [InlineData("http://*:8080/", "long", false, false, false)]
    [InlineData("http://intake.example:8080/", "long", false, false, false)]
    [InlineData("http://localhost:8080/", null, false, false, false)] // HTTP.sys answers "Host: localhost" from any interface
    [InlineData("http://localhost:8080/", "long", false, false, false)]
    [InlineData("http://127.0.0.1:8080/", null, false, false, true)]
    [InlineData("http://[::1]:8080/", null, false, false, true)]
    [InlineData("https://+:8443/", "short", false, false, false)] // token too short
    [InlineData("https://+:8443/", "repetitive", false, false, false)]
    [InlineData("ftp://host/", "long", false, false, false)]
    public void ServerOptions_Validate(string prefix, string? token, bool allowAnonymous, bool allowPlaintext, bool ok)
    {
        var options = new IntakeServerOptions
        {
            AuthToken = token switch
            {
                "long" => GoodToken,
                "short" => "s3cret",
                "repetitive" => new string('t', 64),
                _ => null
            },
            AllowAnonymous = allowAnonymous,
            AllowPlaintext = allowPlaintext
        };
        Assert.Equal(ok, options.Validate(prefix).Count == 0);
    }

    [Fact]
    public void Server_RefusesUnsafeConfiguration_AtConstruction()
    {
        var ex = Assert.Throws<InvalidOperationException>(() =>
            new HttpListenerBundleIntakeServer(NewService(), "http://+:8080/",
                new IntakeServerOptions { AuthToken = GoodToken }));
        Assert.Contains("unencrypted", ex.Message);
    }

    // --- client behaviour ---

    [Fact]
    public async Task Client_RetriesAfter429And503_ThenPublishes()
    {
        var bundle = await CreateBundleAsync(NewId());
        var service = NewService();
        var inner = InProcessIntakeHandler.For(service);
        using var http = new HttpClient(new FlakyHandler(inner, HttpStatusCode.TooManyRequests, HttpStatusCode.ServiceUnavailable));
        var waits = new List<TimeSpan>();
        var sink = new HttpArtifactSink(http, "http://intake.test/")
        {
            Delay = (wait, _) => { waits.Add(wait); return Task.CompletedTask; }
        };

        var result = await sink.PublishBundleAsync(bundle);

        Assert.Equal(BundlePublishStatus.Published, result.Status);
        Assert.Equal(new[] { TimeSpan.FromSeconds(7), TimeSpan.FromSeconds(7) }, waits);
    }

    [Fact]
    public async Task Client_GivesUp_AfterMaxAttempts()
    {
        var bundle = await CreateBundleAsync(NewId());
        var always = Enumerable.Repeat(HttpStatusCode.ServiceUnavailable, 100).ToArray();
        using var http = new HttpClient(new FlakyHandler(InProcessIntakeHandler.For(NewService()), always));
        var sink = new HttpArtifactSink(http, "http://intake.test/") { Delay = (_, _) => Task.CompletedTask };

        var result = await sink.PublishBundleAsync(bundle);

        Assert.Equal(BundlePublishStatus.Failed, result.Status);
        Assert.Contains("HTTP 503", result.Issues.Single());
    }

    [Fact]
    public async Task Client_ReportsTheIntakesReason_ForARefusedFile()
    {
        var bundle = await CreateBundleAsync(NewId());
        var service = NewService(new IntakeLimits { MaxFileBytes = 16 });
        using var http = new HttpClient(InProcessIntakeHandler.For(service));
        var sink = new HttpArtifactSink(http, "http://intake.test/");

        var result = await sink.PublishBundleAsync(bundle);

        Assert.Equal(BundlePublishStatus.Failed, result.Status);
        var issue = result.Issues.Single();
        Assert.Contains("HTTP 413", issue);
        Assert.Contains("per-file limit", issue);
    }

    // --- review fixes: completion checks, per-client limits, slow uploads, audit volume, plaintext tokens ---

    [Fact]
    public async Task Complete_Refuses_WhenManifestNamesAnotherCollection()
    {
        var realId = NewId();
        var bundle = await CreateBundleAsync(realId);
        var service = NewService();
        var uploadedUnder = NewId();
        await StageAsync(service, bundle, uploadedUnder);

        var result = await service.CompleteAsync(uploadedUnder);

        Assert.Equal(nameof(BundlePublishStatus.Failed), result.Status);
        Assert.Contains("does not match", result.Issues.Single());
        Assert.False((await service.GetStatusAsync(realId)).Complete);
        Assert.False(Directory.Exists(Path.Combine(RepoRoot, Environment.MachineName, realId)));
    }

    [Fact]
    public async Task Complete_ReportsARepositoryRelativePath_AndStatusThenSaysComplete()
    {
        var id = NewId();
        var service = NewService();
        await StageAsync(service, await CreateBundleAsync(id), id);

        var result = await service.CompleteAsync(id);

        Assert.Equal(nameof(BundlePublishStatus.Published), result.Status);
        Assert.Equal($"{Environment.MachineName}/{id}", result.DestinationPath);
        var status = await service.GetStatusAsync(id);
        Assert.True(status.Complete);
        Assert.Equal(result.DestinationPath, status.DestinationPath);
        Assert.True((await service.GetStatusAsync(id)).Complete); // second call answers from the verification cache
    }

    [Fact]
    public async Task Complete_KeepsMinimumFreeDiskSpace_ForTheFinalCopy()
    {
        long free = long.MaxValue;
        var service = NewService(new IntakeLimits { MinFreeDiskBytes = 1000 }, freeSpace: _ => free);
        var id = NewId();
        await StageAsync(service, await CreateBundleAsync(id), id);
        free = 1001; // enough for the reserve, not for a copy of the bundle on top of it

        var result = await service.CompleteAsync(id);

        Assert.Equal(nameof(BundlePublishStatus.Failed), result.Status);
        Assert.Contains("free disk space", result.Issues.Single());
        Assert.Equal(1, service.OpenBundleCount); // still staged; completes once space is freed
        free = long.MaxValue;
        Assert.Equal(nameof(BundlePublishStatus.Published), (await service.CompleteAsync(id)).Status);
    }

    [Fact]
    public async Task Receive_LimitsOpenCollectionsPerClient()
    {
        var service = NewService(new IntakeLimits { MaxOpenBundlesPerClient = 1 });
        Assert.Equal(IntakeReceiveStatus.Stored, await UploadFrom(service, "10.0.0.1", NewId()));
        Assert.Equal(IntakeReceiveStatus.TooManyOpenBundles, await UploadFrom(service, "10.0.0.1", NewId()));
        Assert.Equal(IntakeReceiveStatus.Stored, await UploadFrom(service, "10.0.0.2", NewId()));
    }

    [Fact]
    public async Task Receive_RefusesUploadsBelowTheMinimumRate()
    {
        var service = NewService(new IntakeLimits
        {
            UploadGracePeriod = TimeSpan.FromMilliseconds(200),
            MinUploadBytesPerSecond = 1_000_000
        });
        var id = NewId();
        var result = await service.ReceiveFileAsync(id, "a.bin", new string('0', 64), new TrickleStream(), declaredLength: 10);

        Assert.Equal(IntakeReceiveStatus.UploadTooSlow, result);
        Assert.Equal(0, service.OpenBundleCount);
        var scratch = Path.Combine(RepoRoot, ".intake", ".tmp");
        Assert.True(!Directory.Exists(scratch) || !Directory.EnumerateFiles(scratch).Any());
    }

    [Fact]
    public async Task Router_AuditsRepeatedPreAuthRefusals_OncePerMinute()
    {
        var auditPath = Path.Combine(_workDir, "audit", "refusals.jsonl");
        var router = new IntakeRequestRouter(NewService(),
            new IntakeServerOptions { RequestsPerMinutePerClient = 1, AuditLogPath = auditPath });
        var id = NewId();

        Assert.Equal(200, (await router.HandleAsync(Status(id, null))).StatusCode);
        for (var i = 0; i < 20; i++)
            Assert.Equal(429, (await router.HandleAsync(Status(id, null))).StatusCode);

        var lines = await File.ReadAllLinesAsync(auditPath);
        Assert.Equal(2, lines.Length);
        using var refusal = System.Text.Json.JsonDocument.Parse(lines[1]);
        Assert.Equal(429, refusal.RootElement.GetProperty("status").GetInt32());
        Assert.Equal("-", refusal.RootElement.GetProperty("action").GetString()); // no client-chosen path before auth
    }

    [Fact]
    public async Task Router_DoesNotRecordThePath_OfUnauthenticatedRequests()
    {
        var auditPath = Path.Combine(_workDir, "audit", "unauth.jsonl");
        var router = new IntakeRequestRouter(NewService(), new IntakeServerOptions { AuthToken = GoodToken, AuditLogPath = auditPath });

        await router.HandleAsync(new IntakeRequest { Method = "GET", Path = new string('x', 400), Client = "10.0.0.1" });

        var line = Assert.Single(await File.ReadAllLinesAsync(auditPath));
        Assert.DoesNotContain("xxxx", line);
    }

    [Fact]
    public async Task Router_LimitsConcurrentCompletions()
    {
        var id = NewId();
        var service = NewService();
        await StageAsync(service, await CreateBundleAsync(id), id);
        var router = new IntakeRequestRouter(service, new IntakeServerOptions { MaxConcurrentCompletions = 1, DisableAuditLog = true });
        var complete = new IntakeRequest { Method = "POST", Path = $"bundles/{id}/complete", Client = "10.0.0.1" };

        var responses = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(() => router.HandleAsync(complete))));

        Assert.All(responses, r => Assert.True(r.StatusCode is 200 or 503));
        Assert.Contains(responses, r => r.StatusCode == 200);
        Assert.True((await service.GetStatusAsync(id)).Complete);
    }

    [Fact]
    public void AuditLog_PausesWhenItsVolumeIsLowOnSpace()
    {
        var path = Path.Combine(_workDir, "audit", "low.jsonl");
        var errors = new List<Exception>();
        long free = 10;
        var log = new IntakeAuditLog(path, errors.Add, minFreeBytes: 100, freeSpaceProbe: _ => free);

        log.Write(new IntakeAuditEntry { Client = "a" });
        log.Write(new IntakeAuditEntry { Client = "b" });
        Assert.False(File.Exists(path));
        Assert.Single(errors); // reported once, not per entry

        free = 1000;
        log.Write(new IntakeAuditEntry { Client = "c" });
        Assert.Single(File.ReadAllLines(path));
    }

    [Theory]
    [InlineData("http://intake.example/", true)]
    [InlineData("http://192.168.1.10:8080/", true)]
    [InlineData("https://intake.example/", false)]
    [InlineData("http://127.0.0.1:8080/", false)]
    [InlineData("http://localhost:8080/", false)] // the client's own connection to localhost stays on this machine
    public void Client_RefusesToSendTheTokenUnencrypted_ToAnotherMachine(string url, bool refused)
    {
        using var http = new HttpClient();
        if (refused)
        {
            var ex = Assert.Throws<ArgumentException>(() => new HttpArtifactSink(http, url, GoodToken));
            Assert.Contains("unencrypted", ex.Message);
            _ = new HttpArtifactSink(http, url, GoodToken, allowPlaintextToken: true); // explicit consent
            _ = new HttpArtifactSink(http, url); // no token, nothing to leak
        }
        else
        {
            _ = new HttpArtifactSink(http, url, GoodToken);
        }
        Assert.Equal(refused, ArtifactSinkFactory.SendsTokenInPlaintext(url, GoodToken));
    }

    [Fact]
    public async Task Publisher_ReportsThePlaintextRefusal_AsAFailedOutcome()
    {
        var outcome = await CaseRepositoryPublisher.PublishAsync("http://intake.example/", GoodToken, _workDir);
        Assert.False(outcome.Succeeded);
        Assert.Contains("unencrypted", outcome.Issues.Single());
    }

    // --- helpers ---

    private const string GoodToken = "Zq3-vK8_pL2mN9xR4tY7wB1cD6fH0jS5gA";

    private static async Task<IntakeReceiveStatus> UploadFrom(BundleIntakeService service, string client, string id)
    {
        var bytes = Encoding.UTF8.GetBytes("x");
        await using var ms = new MemoryStream(bytes);
        return await service.ReceiveFileAsync(id, "a.txt", Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant(),
            ms, bytes.Length, client);
    }

    /// <summary>Uploads every file of a bundle to the service under <paramref name="id"/>.</summary>
    private static async Task StageAsync(BundleIntakeService service, string bundleDir, string id)
    {
        foreach (var file in Directory.GetFiles(bundleDir, "*", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(bundleDir, file).Replace('\\', '/');
            var sha = Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(file))).ToLowerInvariant();
            await using var stream = File.OpenRead(file);
            Assert.Equal(IntakeReceiveStatus.Stored, await service.ReceiveFileAsync(id, relative, sha, stream, stream.Length));
        }
    }

    private static IntakeRequest Status(string id, string? authorization) => new()
    {
        Method = "GET", Path = $"bundles/{id}/status", Authorization = authorization, Client = "10.0.0.1"
    };

    private async Task<string> CreateBundleAsync(string collectionId)
    {
        var index = new InMemoryActivityIndex(100);
        index.AddEvent(new ActivityEvent
        {
            Timestamp = DateTime.UtcNow, Category = "Process", Action = "Start", Summary = "intake test",
            Evidence = new List<EvidenceRef>()
        });
        var outDir = Path.Combine(_workDir, "out", collectionId);
        Directory.CreateDirectory(outDir);
        var exporter = new SnapshotExporter { UseVssSnapshots = false };
        return await exporter.ExportAsync(index, outDir, new SnapshotExportOptions
        {
            ManifestExtras = new Dictionary<string, object?> { ["collectionId"] = collectionId }
        });
    }

    /// <summary>Answers the first requests with the given refusals (Retry-After 7 s), then passes through.</summary>
    private sealed class FlakyHandler : DelegatingHandler
    {
        private readonly Queue<HttpStatusCode> _refusals;

        public FlakyHandler(HttpMessageHandler inner, params HttpStatusCode[] refusals) : base(inner) =>
            _refusals = new Queue<HttpStatusCode>(refusals);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (_refusals.TryDequeue(out var status))
            {
                var refused = new HttpResponseMessage(status);
                refused.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromSeconds(7));
                return Task.FromResult(refused);
            }
            return base.SendAsync(request, cancellationToken);
        }
    }

    /// <summary>A body that delivers one byte every half second (honouring cancellation).</summary>
    private sealed class TrickleStream : MemoryStream
    {
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await Task.Delay(500, cancellationToken);
            buffer.Span[0] = (byte)'x';
            return 1;
        }
    }

    /// <summary>A body that must never be read.</summary>
    private sealed class ThrowingStream : MemoryStream
    {
        public override int Read(byte[] buffer, int offset, int count) => throw new InvalidOperationException("read");
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("read");
    }

    /// <summary>A body whose first read waits until released, to hold a request in progress.</summary>
    private sealed class BlockingStream : MemoryStream
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Started.TrySetResult();
            await Release.Task;
            return 0;
        }
    }
}
