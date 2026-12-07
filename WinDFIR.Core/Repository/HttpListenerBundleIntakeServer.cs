using System.Net;
using System.Text.Json;

namespace WinDFIR.Core.Repository;

/// <summary>
/// A dependency-free HTTP front for <see cref="BundleIntakeService"/> built on <see cref="HttpListener"/> (HTTP.sys).
/// It hosts the <see cref="HttpIntakeContract"/> endpoints so a <see cref="HttpArtifactSink"/> on an investigated
/// host can deliver its bundle to a central case repository; <c>HostWitness.Agent.exe intake</c> runs it.
/// <para>
/// Protection (see <see cref="IntakeServerOptions"/>): the constructor refuses an unsafe configuration (no token,
/// or plain http:// on a prefix other machines can reach, unless explicitly allowed); HTTP.sys timeouts bound
/// slow clients; <see cref="IntakeRequestRouter"/> applies the concurrency limit, per-address rate limit and
/// authentication lockout and audits every request; <see cref="BundleIntakeService"/> enforces the storage
/// limits; expired staging is swept periodically.
/// </para>
/// An https:// prefix serves TLS with a certificate bound to the port out-of-band ("netsh http add sslcert").
/// Deployment steps: docs/CaseRepositoryIntake說明.md.
/// </summary>
public sealed class HttpListenerBundleIntakeServer : IDisposable
{
    private readonly HttpListener _listener = new();
    private readonly BundleIntakeService _service;
    private readonly IntakeServerOptions _options;
    private readonly IntakeAuditLog? _audit;
    private readonly string _basePath;
    private readonly CancellationTokenSource _cts = new();
    private Task? _acceptLoop;
    private Task? _sweepLoop;

    /// <exception cref="InvalidOperationException">The options are unsafe or invalid for <paramref name="urlPrefix"/>.</exception>
    public HttpListenerBundleIntakeServer(BundleIntakeService service, string urlPrefix, IntakeServerOptions? options = null)
    {
        _service = service ?? throw new ArgumentNullException(nameof(service));
        ArgumentException.ThrowIfNullOrWhiteSpace(urlPrefix);
        _options = options ?? new IntakeServerOptions();
        var problems = _options.Validate(urlPrefix);
        if (problems.Count > 0)
            throw new InvalidOperationException(string.Join(" ", problems));

        var prefix = urlPrefix.EndsWith('/') ? urlPrefix : urlPrefix + "/";
        _listener.Prefixes.Add(prefix);
        _basePath = PrefixPath(prefix);

        _audit = _options.DisableAuditLog
            ? null
            : new IntakeAuditLog(_options.AuditLogPath ?? IntakeAuditLog.DefaultPath(service.IntakeWorkDirectory),
                ex => RaiseBackgroundError(ex));
        Router = new IntakeRequestRouter(service, _options, auditLog: _audit);
    }

    /// <summary>The request pipeline; subscribe to <see cref="IntakeRequestRouter.RequestHandled"/> to observe requests.</summary>
    public IntakeRequestRouter Router { get; }

    /// <summary>Where requests are audited, or null when the audit log is disabled.</summary>
    public string? AuditLogPath => _audit?.Path;

    /// <summary>An error the server survived (accept failure, audit write failure, sweep failure).</summary>
    public event Action<Exception>? BackgroundError;

    /// <summary>Collections discarded by the staging sweep.</summary>
    public event Action<IReadOnlyList<string>>? StagingExpired;

    public void Start()
    {
        _listener.Start();
        try
        {
            ApplyTimeouts();
        }
        catch
        {
            _listener.Stop();
            throw;
        }
        _acceptLoop = Task.Run(() => AcceptLoopAsync(_cts.Token));
        _sweepLoop = Task.Run(() => SweepLoopAsync(_cts.Token));
    }

    private void ApplyTimeouts()
    {
        // HTTP.sys enforces these per connection, so a client that sends headers or body too slowly (or opens
        // connections and goes quiet) cannot hold the intake's connections and request slots indefinitely.
        var timeouts = _listener.TimeoutManager;
        timeouts.HeaderWait = _options.HeaderTimeout;
        timeouts.IdleConnection = _options.IdleConnectionTimeout;
        timeouts.EntityBody = _options.BodyTimeout;
        timeouts.DrainEntityBody = _options.BodyTimeout;
    }

    private async Task AcceptLoopAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            HttpListenerContext context;
            try
            {
                context = await _listener.GetContextAsync();
            }
            catch when (cancellationToken.IsCancellationRequested || !_listener.IsListening)
            {
                break; // listener stopped/disposed — normal shutdown
            }
            catch (Exception ex)
            {
                // A failed accept (e.g. a client that reset mid-handshake) must not end the intake.
                RaiseBackgroundError(ex);
                await Task.Delay(100, CancellationToken.None);
                continue;
            }

            _ = Task.Run(() => HandleAsync(context, cancellationToken));
        }
    }

    private async Task HandleAsync(HttpListenerContext context, CancellationToken cancellationToken)
    {
        try
        {
            var request = context.Request;
            var path = request.Url!.AbsolutePath;
            if (path.StartsWith(_basePath, StringComparison.OrdinalIgnoreCase))
                path = path[_basePath.Length..];

            var response = await Router.HandleAsync(new IntakeRequest
            {
                Method = request.HttpMethod,
                Path = path,
                FilePath = request.QueryString["path"],
                Authorization = request.Headers[IntakeAuth.HeaderName],
                ContentSha256 = request.Headers[HttpIntakeContract.Sha256Header],
                ContentLength = request.ContentLength64 >= 0 ? request.ContentLength64 : null,
                Body = request.InputStream,
                Client = request.RemoteEndPoint?.Address.ToString() ?? "unknown"
            }, cancellationToken);

            // A refused upload's body was not read; close the connection instead of draining it.
            if (response.StatusCode != (int)HttpStatusCode.OK && request.HasEntityBody)
                context.Response.KeepAlive = false;
            await WriteAsync(context.Response, response);
        }
        catch
        {
            try
            {
                context.Response.StatusCode = (int)HttpStatusCode.InternalServerError;
                context.Response.Close();
            }
            catch
            {
                // connection gone
            }
        }
    }

    private static async Task WriteAsync(HttpListenerResponse http, IntakeResponse response)
    {
        http.StatusCode = response.StatusCode;
        if (response.RetryAfter is { } retry)
            http.Headers["Retry-After"] = Math.Max(1, (int)Math.Ceiling(retry.TotalSeconds)).ToString(System.Globalization.CultureInfo.InvariantCulture);

        if (response.Body is not null)
        {
            var bytes = JsonSerializer.SerializeToUtf8Bytes(response.Body, response.Body.GetType(), HttpIntakeContract.Json);
            http.ContentType = "application/json";
            http.ContentLength64 = bytes.Length;
            await http.OutputStream.WriteAsync(bytes);
        }
        http.Close();
    }

    private async Task SweepLoopAsync(CancellationToken cancellationToken)
    {
        using var timer = new PeriodicTimer(_options.StagingSweepInterval);
        try
        {
            do
            {
                await SweepOnceAsync(cancellationToken);
            }
            while (await timer.WaitForNextTickAsync(cancellationToken));
        }
        catch (OperationCanceledException)
        {
            // shutdown
        }
    }

    private async Task SweepOnceAsync(CancellationToken cancellationToken)
    {
        try
        {
            var removed = await _service.SweepExpiredStagingAsync(cancellationToken);
            foreach (var id in removed)
            {
                _audit?.Write(new IntakeAuditEntry
                {
                    TimeUtc = DateTime.UtcNow, Client = "intake", Method = "-", Action = "expire", CollectionId = id,
                    Detail = $"staged collection discarded after {_service.Limits.StagingExpiry.TotalDays:0.#} days without uploads"
                });
            }
            if (removed.Count > 0)
                StagingExpired?.Invoke(removed);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            RaiseBackgroundError(ex);
        }
    }

    private void RaiseBackgroundError(Exception ex)
    {
        try
        {
            BackgroundError?.Invoke(ex);
        }
        catch
        {
            // an observer must not take the intake down
        }
    }

    /// <summary>The path part of a listener prefix ("/" or "/intake/"), against which request paths are resolved.</summary>
    private static string PrefixPath(string prefix)
    {
        var afterScheme = prefix.IndexOf("://", StringComparison.Ordinal) + 3;
        var slash = prefix.IndexOf('/', afterScheme);
        return slash < 0 ? "/" : prefix[slash..];
    }

    public void Dispose()
    {
        try { _cts.Cancel(); } catch { /* ignore */ }
        try { if (_listener.IsListening) _listener.Stop(); } catch { /* ignore */ }
        try { _listener.Close(); } catch { /* ignore */ }
        try { Task.WaitAll(new[] { _acceptLoop, _sweepLoop }.OfType<Task>().ToArray(), TimeSpan.FromSeconds(2)); } catch { /* ignore */ }
        _cts.Dispose();
    }
}
