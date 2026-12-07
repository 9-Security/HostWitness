using System.Net;
using System.Net.Http.Json;
using WinDFIR.Core.Snapshot;

namespace WinDFIR.Core.Repository;

/// <summary>
/// Publishes snapshot bundles to a central evidence-intake endpoint over HTTP — the networked counterpart to
/// <see cref="FileSystemArtifactSink"/>, for IR deployments where investigated hosts cannot reach a shared
/// file path but can reach an intake service.
///
/// Same guarantees as the filesystem sink, achieved over the wire:
///  - <b>Integrity-gated</b>: the source bundle is verified against its own hashes.txt before any upload; the
///    server re-verifies the assembled set before finalizing.
///  - <b>Idempotent</b>: a GET status that reports the collection already complete short-circuits to AlreadyPresent.
///  - <b>Resumable</b>: status reports which files are already staged; only missing/differing files are uploaded.
/// </summary>
public sealed class HttpArtifactSink : IArtifactSink
{
    private readonly HttpClient _httpClient;
    private readonly Uri _baseUri;
    private readonly string? _authToken;

    /// <param name="httpClient">Caller-owned client (lifetime and timeouts are the caller's concern).</param>
    /// <param name="baseUrl">Intake base URL, e.g. https://intake.example/.</param>
    /// <param name="authToken">Optional shared secret sent as a bearer token on every request.</param>
    /// <param name="allowPlaintextToken">Allow sending the token over http:// to a host other than this machine.</param>
    /// <exception cref="ArgumentException">A token would travel unencrypted and that was not explicitly allowed.</exception>
    public HttpArtifactSink(HttpClient httpClient, string baseUrl, string? authToken = null, bool allowPlaintextToken = false)
    {
        _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        ArgumentException.ThrowIfNullOrWhiteSpace(baseUrl);
        _baseUri = new Uri(baseUrl.EndsWith('/') ? baseUrl : baseUrl + "/");
        _authToken = authToken;
        if (!allowPlaintextToken && SendsTokenInPlaintext(_baseUri, authToken))
            throw new ArgumentException(
                $"Refusing to send the intake token unencrypted to '{_baseUri.Host}' over http://. Use an https:// intake URL, " +
                "or allow plaintext explicitly (Agent: --repo-allow-plaintext) on a trusted network.");
    }

    /// <summary>True when a token would travel unencrypted: http:// to a host that is not this machine.</summary>
    public static bool SendsTokenInPlaintext(Uri baseUri, string? authToken) =>
        !string.IsNullOrEmpty(authToken) && baseUri.Scheme == Uri.UriSchemeHttp && !baseUri.IsLoopback;

    public string Describe() => $"HTTP evidence intake at '{_baseUri}'";

    public async Task<BundlePublishResult> PublishBundleAsync(
        string bundleDirectory,
        IProgress<BundlePublishProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(bundleDirectory);

        var sourceDir = BundleLayout.ResolveBundleDirectory(bundleDirectory);
        if (sourceDir is null)
            return BundlePublishResult.Fail($"No snapshot bundle (timeline.json) found under '{bundleDirectory}'.");

        // Gate: never upload a bundle we cannot prove is complete and intact.
        var sourceIntegrity = await SnapshotIntegrityVerifier.VerifyFolderAsync(sourceDir, cancellationToken);
        if (sourceIntegrity.Status != SnapshotIntegrityStatus.Verified)
        {
            return BundlePublishResult.Fail(
                sourceIntegrity.Issues.Count > 0
                    ? sourceIntegrity.Issues
                    : new[] { $"Source bundle integrity status: {sourceIntegrity.Status}." });
        }

        var (collectionId, hostname) = await BundleLayout.ReadIdentityAsync(sourceDir, cancellationToken);
        if (string.IsNullOrWhiteSpace(collectionId))
            return BundlePublishResult.Fail(
                "manifest.json has no collectionId; cannot key the bundle in the repository.", hostname: hostname);

        // Status, uploads, and finalize all talk to the intake. Server-side rejections and transport errors
        // (4xx/5xx, dropped connection, request timeout) are an expected failure mode for a sink, so they
        // surface as a Failed result rather than an unhandled throw — matching the filesystem sink's contract.
        // Caller-requested cancellation (cancellationToken) still propagates as OperationCanceledException.
        try
        {
            // 1. Status: short-circuit if already present, otherwise learn what is already staged (resume).
            var status = await GetStatusAsync(collectionId!, cancellationToken);
            if (status.Complete)
            {
                return new BundlePublishResult
                {
                    Status = BundlePublishStatus.AlreadyPresent,
                    DestinationPath = status.DestinationPath,
                    CollectionId = collectionId,
                    Hostname = hostname
                };
            }

            // 2/3. Upload the files the server lacks, then complete.
            var files = Directory.GetFiles(sourceDir, "*", SearchOption.AllDirectories);
            var filesCopied = 0;
            var filesSkipped = 0;
            long bytesCopied = 0;

            for (var i = 0; i < files.Length; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var src = files[i];
                var relative = BundleLayout.RelativeKey(sourceDir, src);
                var sha = await BundleLayout.Sha256Async(src, cancellationToken);

                progress?.Report(new BundlePublishProgress
                {
                    CurrentFile = relative,
                    FilesProcessed = i,
                    TotalFiles = files.Length
                });

                if (status.StagedFiles.TryGetValue(relative, out var stagedSha)
                    && string.Equals(stagedSha, sha, StringComparison.OrdinalIgnoreCase))
                {
                    filesSkipped++;
                    continue;
                }

                await UploadFileAsync(collectionId!, relative, sha, src, cancellationToken);
                filesCopied++;
                bytesCopied += new FileInfo(src).Length;
            }

            var bundleBytes = files.Sum(f => new FileInfo(f).Length);
            var complete = await CompleteAsync(collectionId!, bundleBytes, cancellationToken);
            if (!Enum.TryParse<BundlePublishStatus>(complete.Status, out var finalStatus))
                finalStatus = BundlePublishStatus.Failed;

            if (finalStatus == BundlePublishStatus.Failed)
            {
                return BundlePublishResult.Fail(
                    complete.Issues.Count > 0 ? complete.Issues : new[] { "Intake server reported publish failure." },
                    collectionId, hostname);
            }

            return new BundlePublishResult
            {
                Status = finalStatus,
                DestinationPath = complete.DestinationPath,
                CollectionId = collectionId,
                Hostname = hostname,
                FilesCopied = filesCopied,
                FilesSkipped = filesSkipped,
                BytesCopied = bytesCopied
            };
        }
        catch (IntakeUnauthorizedException)
        {
            return BundlePublishResult.Fail(
                "Intake rejected the credentials (HTTP 401). Check the configured intake token.", collectionId, hostname);
        }
        catch (HttpRequestException ex)
        {
            return BundlePublishResult.Fail($"Intake transfer failed: {ex.Message}", collectionId, hostname);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // An OperationCanceledException (incl. TaskCanceledException) raised while the caller's token is
            // NOT signalled is a request timeout (this sink's size-based limit, or the HttpClient's own), not a
            // user cancel. Surface it as a transport failure so the "errors -> Failed, not throw" contract holds.
            return BundlePublishResult.Fail(
                "Intake transfer timed out. Check connectivity to the intake; a re-run resumes where it stopped.",
                collectionId, hostname);
        }
    }

    /// <summary>Attempts per request when the intake answers 429 (rate limited) or 503 (busy).</summary>
    internal const int MaxAttempts = 5;

    /// <summary>Longest wait honoured from a Retry-After header.</summary>
    internal static readonly TimeSpan MaxRetryDelay = TimeSpan.FromSeconds(60);

    // Request time limits scale with the data moved, so a large file on a slow link is not cut off while a dead
    // connection is still given up on. The upload floor (64 KiB/s) is deliberately low: a stall is caught sooner
    // by the intake's own body timeout, which closes the connection.
    private static readonly TimeSpan StatusTimeout = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan UploadBaseTimeout = TimeSpan.FromMinutes(5);
    private const double UploadFloorBytesPerSecond = 64 * 1024;
    private static readonly TimeSpan CompleteBaseTimeout = TimeSpan.FromMinutes(30);
    private const double VerifyFloorBytesPerSecond = 20 * 1024 * 1024;

    /// <summary>Waits between retries (replaceable in tests).</summary>
    internal Func<TimeSpan, CancellationToken, Task> Delay { get; set; } = Task.Delay;

    private async Task<BundleStatusResponse> GetStatusAsync(string collectionId, CancellationToken cancellationToken)
    {
        using var response = await SendAsync(
            () => new HttpRequestMessage(HttpMethod.Get, new Uri(_baseUri, HttpIntakeContract.StatusPath(collectionId))),
            StatusTimeout, cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound)
            return new BundleStatusResponse();
        await ThrowIfFailedAsync(response, "status request", cancellationToken);

        var status = await response.Content.ReadFromJsonAsync<BundleStatusResponse>(HttpIntakeContract.Json, cancellationToken)
               ?? new BundleStatusResponse();
        // A body with an explicit "stagedFiles": null overwrites the property initializer with null; guard so the
        // resume loop's StagedFiles.TryGetValue cannot NRE (which would escape the catch blocks as an unhandled throw).
        status.StagedFiles ??= new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        return status;
    }

    private sealed class IntakeUnauthorizedException : Exception;

    private async Task UploadFileAsync(string collectionId, string relative, string sha, string filePath, CancellationToken cancellationToken)
    {
        var length = new FileInfo(filePath).Length;
        var timeout = UploadBaseTimeout + TimeSpan.FromSeconds(length / UploadFloorBytesPerSecond);
        using var response = await SendAsync(() =>
        {
            // A fresh stream per attempt: a retried request must send the file from the start.
            var content = new StreamContent(File.OpenRead(filePath));
            content.Headers.Add(HttpIntakeContract.Sha256Header, sha);
            content.Headers.ContentLength = length; // the intake refuses uploads that do not state their size
            return new HttpRequestMessage(HttpMethod.Put, new Uri(_baseUri, HttpIntakeContract.FilesPath(collectionId, relative)))
            {
                Content = content
            };
        }, timeout, cancellationToken);
        await ThrowIfFailedAsync(response, $"file '{relative}'", cancellationToken);
    }

    private async Task<BundleCompleteResponse> CompleteAsync(string collectionId, long bundleBytes, CancellationToken cancellationToken)
    {
        // The intake re-verifies every file's hash before finalizing, so allow time for that.
        var timeout = CompleteBaseTimeout + TimeSpan.FromSeconds(bundleBytes / VerifyFloorBytesPerSecond);
        using var response = await SendAsync(
            () => new HttpRequestMessage(HttpMethod.Post, new Uri(_baseUri, HttpIntakeContract.CompletePath(collectionId)))
            {
                Content = new StringContent(string.Empty)
            },
            timeout, cancellationToken);
        await ThrowIfFailedAsync(response, "completion", cancellationToken);
        return await response.Content.ReadFromJsonAsync<BundleCompleteResponse>(HttpIntakeContract.Json, cancellationToken)
               ?? new BundleCompleteResponse { Issues = { "Intake returned an empty completion response." } };
    }

    /// <summary>
    /// Sends a request built by <paramref name="createRequest"/>, retrying when the intake answers 429 or 503 (it is
    /// rate limiting or busy), after the Retry-After it gives (at most <see cref="MaxRetryDelay"/>).
    /// </summary>
    private async Task<HttpResponseMessage> SendAsync(
        Func<HttpRequestMessage> createRequest, TimeSpan timeout, CancellationToken cancellationToken)
    {
        for (var attempt = 1; ; attempt++)
        {
            using var request = createRequest();
            AddAuth(request);
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(timeout);

            var response = await _httpClient.SendAsync(request, timeoutCts.Token);
            if (attempt >= MaxAttempts || response.StatusCode is not (HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable))
                return response;

            var wait = RetryDelay(response, attempt);
            response.Dispose();
            await Delay(wait, cancellationToken);
        }
    }

    private static TimeSpan RetryDelay(HttpResponseMessage response, int attempt)
    {
        var retryAfter = response.Headers.RetryAfter;
        var wait = retryAfter?.Delta
                   ?? (retryAfter?.Date is { } date ? date - DateTimeOffset.UtcNow : (TimeSpan?)null)
                   ?? TimeSpan.FromSeconds(Math.Pow(2, attempt));
        if (wait < TimeSpan.Zero)
            wait = TimeSpan.Zero;
        return wait > MaxRetryDelay ? MaxRetryDelay : wait;
    }

    /// <summary>Throws for a failed response, with the intake's own reason when it gave one.</summary>
    private static async Task ThrowIfFailedAsync(HttpResponseMessage response, string what, CancellationToken cancellationToken)
    {
        if (response.StatusCode == HttpStatusCode.Unauthorized)
            throw new IntakeUnauthorizedException();
        if (response.IsSuccessStatusCode)
            return;

        string? reason = null;
        try
        {
            var body = await response.Content.ReadFromJsonAsync<IntakeErrorBody>(HttpIntakeContract.Json, cancellationToken);
            reason = body?.Error;
        }
        catch (Exception ex) when (ex is System.Text.Json.JsonException or NotSupportedException or InvalidOperationException)
        {
            // not an intake error body (e.g. a proxy's HTML page)
        }

        var message = $"Intake rejected {what} (HTTP {(int)response.StatusCode})";
        throw new HttpRequestException(string.IsNullOrWhiteSpace(reason) ? message + "." : $"{message}: {reason}");
    }

    private void AddAuth(HttpRequestMessage request)
    {
        if (!string.IsNullOrEmpty(_authToken))
            request.Headers.TryAddWithoutValidation(IntakeAuth.HeaderName, IntakeAuth.BuildHeaderValue(_authToken));
    }
}
