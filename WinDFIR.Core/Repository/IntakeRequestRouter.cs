using System.Net;

namespace WinDFIR.Core.Repository;

/// <summary>One intake request, independent of the HTTP stack that received it.</summary>
public sealed record IntakeRequest
{
    public required string Method { get; init; }
    /// <summary>The request path below the listener prefix, still percent-encoded (e.g. bundles/{id}/status).</summary>
    public required string Path { get; init; }
    /// <summary>The decoded <c>path</c> query value of a file upload.</summary>
    public string? FilePath { get; init; }
    public string? Authorization { get; init; }
    public string? ContentSha256 { get; init; }
    public long? ContentLength { get; init; }
    public Stream Body { get; init; } = Stream.Null;
    /// <summary>The client's network address (the TCP peer).</summary>
    public required string Client { get; init; }
}

/// <summary>The answer to an <see cref="IntakeRequest"/>: a status code, an optional JSON body, and Retry-After.</summary>
public sealed record IntakeResponse(int StatusCode, object? Body = null, TimeSpan? RetryAfter = null);

/// <summary>Body of an error response.</summary>
public sealed record IntakeErrorBody(string Error);

/// <summary>
/// The intake's request pipeline, shared by <see cref="HttpListenerBundleIntakeServer"/> and in-process tests:
/// concurrency limit, per-client rate limit and authentication lockout, bearer-token check, routing onto
/// <see cref="BundleIntakeService"/>, and one audit-log entry per request. Error responses carry a short
/// reason for the client; internal exception details are never sent.
/// </summary>
public sealed class IntakeRequestRouter
{
    private static readonly TimeSpan BusyRetryAfter = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan FullRetryAfter = TimeSpan.FromSeconds(60);

    private readonly BundleIntakeService _service;
    private readonly IntakeServerOptions _options;
    private readonly IntakeRateLimiter _rateLimiter;
    private readonly IntakeAuditLog? _audit;
    // Not disposed: a SemaphoreSlim whose wait handle is never used holds no unmanaged resource, and handlers
    // still finishing during shutdown must be able to release it.
    private readonly SemaphoreSlim _concurrency;
    private readonly SemaphoreSlim _completions;

    // Refusals made before authentication (busy, rate limited) are audited once per client per minute, with a
    // count of those not written, so an unauthenticated flood cannot grow the audit log without bound.
    private static readonly TimeSpan RefusalLogWindow = TimeSpan.FromMinutes(1);
    private const int MaxRefusalLogClients = 10_000;
    private readonly object _refusalLock = new();
    private readonly Dictionary<string, (DateTime WindowStart, int Suppressed)> _refusalLog = new(StringComparer.OrdinalIgnoreCase);

    public IntakeRequestRouter(
        BundleIntakeService service, IntakeServerOptions options,
        IntakeRateLimiter? rateLimiter = null, IntakeAuditLog? auditLog = null)
    {
        _service = service ?? throw new ArgumentNullException(nameof(service));
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _rateLimiter = rateLimiter ?? new IntakeRateLimiter(
            options.RequestsPerMinutePerClient, options.AuthFailuresBeforeBlock,
            options.AuthFailureWindow, options.AuthBlockDuration);
        _audit = options.DisableAuditLog
            ? null
            : auditLog ?? new IntakeAuditLog(options.AuditLogPath ?? IntakeAuditLog.DefaultPath(service.IntakeWorkDirectory));
        _concurrency = new SemaphoreSlim(options.MaxConcurrentRequests, options.MaxConcurrentRequests);
        _completions = new SemaphoreSlim(options.MaxConcurrentCompletions, options.MaxConcurrentCompletions);
    }

    /// <summary>Raised after each request with what was written to the audit log (e.g. for console output).</summary>
    public event Action<IntakeAuditEntry>? RequestHandled;

    public async Task<IntakeResponse> HandleAsync(IntakeRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var audit = new IntakeAuditEntry
        {
            TimeUtc = DateTime.UtcNow,
            Client = request.Client,
            Method = request.Method,
            Action = "-" // the path is recorded only once the request is authenticated
        };

        IntakeResponse response;
        if (!await _concurrency.WaitAsync(0, cancellationToken))
        {
            response = Error(HttpStatusCode.ServiceUnavailable, "The intake is busy; retry shortly.", BusyRetryAfter);
            RecordRefusal(audit with { Status = response.StatusCode, Detail = "concurrency limit" });
            return response;
        }

        try
        {
            (response, audit) = await RouteAsync(request, audit, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            response = Error(HttpStatusCode.ServiceUnavailable, "The intake is shutting down.", BusyRetryAfter);
            audit = audit with { Detail = "cancelled" };
        }
        catch (Exception ex)
        {
            // The client gets a generic reason; the exception type goes to the audit log for the operator.
            response = Error(HttpStatusCode.InternalServerError, "The intake failed to process the request.");
            audit = audit with { Detail = "error: " + ex.GetType().Name };
        }
        finally
        {
            _concurrency.Release();
        }

        audit = audit with { Status = response.StatusCode };
        if (response.StatusCode == (int)HttpStatusCode.TooManyRequests)
            RecordRefusal(audit);
        else
            Record(audit);
        return response;
    }

    private async Task<(IntakeResponse, IntakeAuditEntry)> RouteAsync(
        IntakeRequest request, IntakeAuditEntry audit, CancellationToken cancellationToken)
    {
        if (!_rateLimiter.TryAcquire(request.Client, out var wait))
            return (Error(HttpStatusCode.TooManyRequests, "Too many requests from this address; retry later.", wait),
                audit with { Detail = "rate limited" });

        if (!IntakeAuth.IsAuthorized(request.Authorization, _options.AuthToken))
        {
            var blocked = _rateLimiter.RecordAuthFailure(request.Client);
            return (Error(HttpStatusCode.Unauthorized, "Missing or wrong intake token."),
                audit with { Detail = blocked ? "authentication failed; address blocked" : "authentication failed" });
        }

        audit = audit with { Action = request.Path.Length <= 128 ? request.Path : request.Path[..128] + "…" };
        var segments = request.Path.Trim('/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length != 3 || !segments[0].Equals("bundles", StringComparison.OrdinalIgnoreCase))
            return (Error(HttpStatusCode.NotFound, "Unknown endpoint."), audit);

        var collectionId = Uri.UnescapeDataString(segments[1]);
        var action = segments[2].ToLowerInvariant();
        audit = audit with { Action = action, CollectionId = collectionId };
        if (!BundleIntakeService.IsValidCollectionId(collectionId))
            return (Error(HttpStatusCode.BadRequest, "The collection id must be a GUID."), audit);

        switch (action)
        {
            case "status" when request.Method == "GET":
                return (new IntakeResponse(200, await _service.GetStatusAsync(collectionId, cancellationToken)), audit);

            case "files" when request.Method == "PUT":
                audit = audit with { File = request.FilePath, Bytes = request.ContentLength };
                if (string.IsNullOrEmpty(request.FilePath) || string.IsNullOrEmpty(request.ContentSha256))
                    return (Error(HttpStatusCode.BadRequest, $"A file upload needs a path and the {HttpIntakeContract.Sha256Header} header."), audit);
                var received = await _service.ReceiveFileAsync(
                    collectionId, request.FilePath, request.ContentSha256, request.Body, request.ContentLength,
                    request.Client, cancellationToken);
                var response = MapReceive(received);
                return (response, received == IntakeReceiveStatus.Stored ? audit : audit with { Detail = received.ToString() });

            case "complete" when request.Method == "POST":
                // Completion re-hashes the whole bundle, so few run at once whatever the request limit.
                if (!await _completions.WaitAsync(0, cancellationToken))
                    return (Error(HttpStatusCode.ServiceUnavailable, "The intake is finalizing other collections; retry shortly.", BusyRetryAfter),
                        audit with { Detail = "completion limit" });
                BundleCompleteResponse result;
                try
                {
                    result = await _service.CompleteAsync(collectionId, cancellationToken);
                }
                finally
                {
                    _completions.Release();
                }
                var detail = result.Issues.Count == 0 ? result.Status : $"{result.Status}: {string.Join("; ", result.Issues)}";
                return (new IntakeResponse(200, result), audit with { Detail = detail });

            case "status" or "files" or "complete":
                return (Error(HttpStatusCode.MethodNotAllowed, "Method not allowed for this endpoint."), audit);

            default:
                return (Error(HttpStatusCode.NotFound, "Unknown endpoint."), audit);
        }
    }

    private IntakeResponse MapReceive(IntakeReceiveStatus status)
    {
        var limits = _service.Limits;
        return status switch
        {
            IntakeReceiveStatus.Stored => new IntakeResponse(200),
            IntakeReceiveStatus.InvalidRequest => Error(HttpStatusCode.BadRequest,
                "Invalid file path or SHA-256 (paths must be plain relative names without '..', ':' or device names)."),
            IntakeReceiveStatus.LengthRequired => Error(HttpStatusCode.LengthRequired, "The upload must state its Content-Length."),
            IntakeReceiveStatus.HashMismatch => Error(HttpStatusCode.BadRequest, "The received content does not match its declared size and SHA-256."),
            IntakeReceiveStatus.FileTooLarge => Error(HttpStatusCode.RequestEntityTooLarge,
                $"The file exceeds the intake's per-file limit ({FormatBytes(limits.MaxFileBytes)})."),
            IntakeReceiveStatus.BundleTooLarge => Error(HttpStatusCode.RequestEntityTooLarge,
                $"The collection exceeds the intake's per-collection limit ({FormatBytes(limits.MaxBundleBytes)})."),
            IntakeReceiveStatus.TooManyFiles => Error(HttpStatusCode.RequestEntityTooLarge,
                $"The collection exceeds the intake's limit of {limits.MaxFilesPerBundle:N0} files."),
            IntakeReceiveStatus.TooManyOpenBundles => Error(HttpStatusCode.ServiceUnavailable,
                "The intake has too many collections in progress; retry later.", FullRetryAfter),
            IntakeReceiveStatus.UploadTooSlow => Error(HttpStatusCode.RequestTimeout,
                $"The upload arrived slower than the intake's minimum rate ({limits.MinUploadBytesPerSecond / 1024:N0} KiB/s)."),
            IntakeReceiveStatus.InsufficientStorage => Error(HttpStatusCode.InsufficientStorage,
                "The intake does not have enough free disk space for this file."),
            _ => Error(HttpStatusCode.InternalServerError, "The intake failed to process the request.")
        };
    }

    private void RecordRefusal(IntakeAuditEntry entry)
    {
        int suppressed;
        lock (_refusalLock)
        {
            var now = entry.TimeUtc;
            if (_refusalLog.TryGetValue(entry.Client, out var state) && now - state.WindowStart < RefusalLogWindow)
            {
                _refusalLog[entry.Client] = (state.WindowStart, state.Suppressed + 1);
                return;
            }
            if (_refusalLog.Count >= MaxRefusalLogClients)
                _refusalLog.Clear();
            suppressed = state.Suppressed;
            _refusalLog[entry.Client] = (now, 0);
        }
        Record(suppressed == 0 ? entry : entry with { Detail = $"{entry.Detail} ({suppressed} similar refusals not logged)" });
    }

    private void Record(IntakeAuditEntry entry)
    {
        _audit?.Write(entry);
        try
        {
            RequestHandled?.Invoke(entry);
        }
        catch (Exception)
        {
            // An observer (console output) must not turn a handled request into a failure.
        }
    }

    private static IntakeResponse Error(HttpStatusCode status, string message, TimeSpan? retryAfter = null) =>
        new((int)status, new IntakeErrorBody(message), retryAfter);

    private static string FormatBytes(long bytes) =>
        bytes >= 1L << 30 ? $"{bytes / (double)(1L << 30):0.#} GiB" : $"{bytes / (double)(1L << 20):0.#} MiB";

}
