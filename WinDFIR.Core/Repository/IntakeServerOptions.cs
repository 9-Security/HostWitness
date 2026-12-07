namespace WinDFIR.Core.Repository;

/// <summary>
/// How the HTTP evidence intake protects itself: authentication, transport, request limits, timeouts and the
/// audit log. The defaults are the safe ones: a token is required, plaintext HTTP is refused unless the intake
/// only listens on this machine, and every request is audited.
/// </summary>
public sealed record IntakeServerOptions
{
    /// <summary>Shortest token accepted (a random token of this length cannot be guessed online).</summary>
    public const int MinTokenLength = 32;

    /// <summary>Fewest different characters a token must contain (rejects "aaaa…" style placeholders).</summary>
    public const int MinDistinctTokenChars = 10;

    /// <summary>Shared bearer token every request must carry. Null/empty = no authentication (see <see cref="AllowAnonymous"/>).</summary>
    public string? AuthToken { get; init; }

    /// <summary>Allow running without a token on a prefix reachable from other machines.</summary>
    public bool AllowAnonymous { get; init; }

    /// <summary>Allow http:// on a prefix reachable from other machines (the token and evidence travel unencrypted).</summary>
    public bool AllowPlaintext { get; init; }

    /// <summary>Requests handled at once; more are answered 503 with Retry-After (default 16).</summary>
    public int MaxConcurrentRequests { get; init; } = 16;

    /// <summary>Completions (each re-verifies a whole bundle's hashes) run at once; more get 503 (default 2).</summary>
    public int MaxConcurrentCompletions { get; init; } = 2;

    /// <summary>Requests one client address may make per minute (default 1200: a bundle is one request per file).</summary>
    public int RequestsPerMinutePerClient { get; init; } = 1200;

    /// <summary>Failed authentications from one address, within <see cref="AuthFailureWindow"/>, that block it (default 10).</summary>
    public int AuthFailuresBeforeBlock { get; init; } = 10;

    public TimeSpan AuthFailureWindow { get; init; } = TimeSpan.FromMinutes(5);

    /// <summary>How long a blocked address is refused, even with the right token (default 15 minutes).</summary>
    public TimeSpan AuthBlockDuration { get; init; } = TimeSpan.FromMinutes(15);

    /// <summary>Audit log file; null = <see cref="IntakeAuditLog.DefaultPath"/> under the intake work directory.</summary>
    public string? AuditLogPath { get; init; }

    /// <summary>Turn the audit log off (tests only; an intake that receives evidence should keep it).</summary>
    public bool DisableAuditLog { get; init; }

    /// <summary>Time allowed for a client to send its request headers (HTTP.sys HeaderWait; default 30 s).</summary>
    public TimeSpan HeaderTimeout { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>Time an idle keep-alive connection is kept open (default 120 s).</summary>
    public TimeSpan IdleConnectionTimeout { get; init; } = TimeSpan.FromSeconds(120);

    /// <summary>Time allowed for the request body to arrive (HTTP.sys EntityBody; default 120 s).</summary>
    public TimeSpan BodyTimeout { get; init; } = TimeSpan.FromSeconds(120);

    /// <summary>How often expired staging is swept (default hourly).</summary>
    public TimeSpan StagingSweepInterval { get; init; } = TimeSpan.FromHours(1);

    /// <summary>
    /// Problems that should stop the intake from starting on <paramref name="urlPrefix"/>: a token shorter than
    /// <see cref="MinTokenLength"/>, or, on a prefix reachable from other machines, no token or plain HTTP
    /// unless explicitly allowed, and limits that are not positive.
    /// </summary>
    public IReadOnlyList<string> Validate(string urlPrefix)
    {
        var problems = new List<string>();
        if (!TryParsePrefix(urlPrefix, out var scheme, out var host))
        {
            problems.Add($"'{urlPrefix}' is not an http:// or https:// listener prefix.");
            return problems;
        }

        var loopbackOnly = IsLoopbackHost(host);
        if (!string.IsNullOrEmpty(AuthToken) && (AuthToken.Length < MinTokenLength || AuthToken.Distinct().Count() < MinDistinctTokenChars))
            problems.Add($"The intake token must be at least {MinTokenLength} characters and not repetitive (generate one with 'intake --new-token').");
        if (string.IsNullOrEmpty(AuthToken) && !loopbackOnly && !AllowAnonymous)
            problems.Add("No intake token is set. Set one, or pass --no-auth to accept anyone who can reach the port.");
        if (scheme == "http" && !loopbackOnly && !AllowPlaintext)
            problems.Add("Plain http:// would send the token and the evidence unencrypted. Use an https:// prefix with a bound certificate, or pass --allow-plaintext on a trusted network.");
        if (MaxConcurrentRequests <= 0) problems.Add("MaxConcurrentRequests must be positive.");
        if (MaxConcurrentCompletions <= 0) problems.Add("MaxConcurrentCompletions must be positive.");
        if (RequestsPerMinutePerClient <= 0) problems.Add("RequestsPerMinutePerClient must be positive.");
        if (AuthFailuresBeforeBlock <= 0) problems.Add("AuthFailuresBeforeBlock must be positive.");
        if (AuthFailureWindow <= TimeSpan.Zero || AuthBlockDuration <= TimeSpan.Zero) problems.Add("Authentication lockout times must be positive.");
        if (HeaderTimeout <= TimeSpan.Zero || IdleConnectionTimeout <= TimeSpan.Zero || BodyTimeout <= TimeSpan.Zero)
            problems.Add("Timeouts must be positive.");
        if (StagingSweepInterval <= TimeSpan.Zero) problems.Add("StagingSweepInterval must be positive.");
        return problems;
    }

    /// <summary>Splits an HttpListener prefix (scheme://host:port/path/) into its lower-case scheme and host.</summary>
    internal static bool TryParsePrefix(string? urlPrefix, out string scheme, out string host)
    {
        scheme = host = string.Empty;
        if (string.IsNullOrWhiteSpace(urlPrefix))
            return false;
        var sep = urlPrefix.IndexOf("://", StringComparison.Ordinal);
        if (sep <= 0)
            return false;
        scheme = urlPrefix[..sep].ToLowerInvariant();
        if (scheme is not ("http" or "https"))
            return false;

        var rest = urlPrefix[(sep + 3)..];
        if (rest.StartsWith('['))
        {
            var close = rest.IndexOf(']');
            if (close < 0)
                return false;
            host = rest[..(close + 1)];
        }
        else
        {
            var end = rest.IndexOfAny(new[] { ':', '/' });
            host = end < 0 ? rest : rest[..end];
        }
        return host.Length > 0;
    }

    /// <summary>
    /// True only for hosts that cannot be reached from another machine: the loopback IP literals. Not "localhost":
    /// HTTP.sys matches a host name against the request's Host header, not the interface the connection arrived
    /// on, so a localhost prefix also answers a remote client that sends "Host: localhost". The + and * wildcards
    /// and every other name or address are reachable too.
    /// </summary>
    internal static bool IsLoopbackHost(string host) => host is "127.0.0.1" or "[::1]";
}
