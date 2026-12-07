namespace WinDFIR.Core.Repository;

/// <summary>
/// Per-client request budget and authentication-failure lockout for the evidence intake. A client (keyed by its
/// network address) gets <see cref="RequestsPerMinute"/> requests per one-minute window; a client that presents
/// a wrong token <see cref="AuthFailuresBeforeBlock"/> times within <see cref="AuthFailureWindow"/> is refused
/// outright for <see cref="BlockDuration"/>, even with the right token, so a token cannot be guessed online.
/// <para>
/// The address is the TCP peer. Behind a reverse proxy every client shares the proxy's address; forwarded
/// headers are deliberately not trusted (a client could forge them), so limits then apply to the proxy as a
/// whole and the proxy should enforce its own per-client limits.
/// </para>
/// </summary>
public sealed class IntakeRateLimiter
{
    /// <summary>Clients tracked at most; idle ones are pruned first, then the stalest (bounds memory under a flood).</summary>
    public const int MaxTrackedClients = 10_000;

    private static readonly TimeSpan Window = TimeSpan.FromMinutes(1);

    private readonly object _lock = new();
    private readonly Dictionary<string, ClientState> _clients = new(StringComparer.OrdinalIgnoreCase);
    private readonly Func<DateTime> _utcNow;

    public IntakeRateLimiter(
        int requestsPerMinute = 1200,
        int authFailuresBeforeBlock = 10,
        TimeSpan? authFailureWindow = null,
        TimeSpan? blockDuration = null,
        Func<DateTime>? utcNow = null)
    {
        if (requestsPerMinute <= 0) throw new ArgumentOutOfRangeException(nameof(requestsPerMinute), "Must be positive.");
        if (authFailuresBeforeBlock <= 0) throw new ArgumentOutOfRangeException(nameof(authFailuresBeforeBlock), "Must be positive.");
        RequestsPerMinute = requestsPerMinute;
        AuthFailuresBeforeBlock = authFailuresBeforeBlock;
        AuthFailureWindow = authFailureWindow ?? TimeSpan.FromMinutes(5);
        BlockDuration = blockDuration ?? TimeSpan.FromMinutes(15);
        if (AuthFailureWindow <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(authFailureWindow), "Must be positive.");
        if (BlockDuration <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(blockDuration), "Must be positive.");
        _utcNow = utcNow ?? (() => DateTime.UtcNow);
    }

    public int RequestsPerMinute { get; }
    public int AuthFailuresBeforeBlock { get; }
    public TimeSpan AuthFailureWindow { get; }
    public TimeSpan BlockDuration { get; }

    /// <summary>
    /// Counts one request from <paramref name="client"/>. Returns false, with how long to wait, when the client is
    /// blocked for failed authentication or has used up this minute's budget.
    /// </summary>
    public bool TryAcquire(string client, out TimeSpan retryAfter)
    {
        var now = _utcNow();
        lock (_lock)
        {
            var state = GetOrAdd(client, now);
            if (state.BlockedUntil > now)
            {
                retryAfter = state.BlockedUntil - now;
                return false;
            }

            if (now - state.WindowStart >= Window)
            {
                state.WindowStart = now;
                state.Requests = 0;
            }
            if (state.Requests >= RequestsPerMinute)
            {
                retryAfter = state.WindowStart + Window - now;
                return false;
            }

            state.Requests++;
            state.LastSeen = now;
            retryAfter = TimeSpan.Zero;
            return true;
        }
    }

    /// <summary>Records a request with a missing or wrong token; returns true if the client is now blocked.</summary>
    public bool RecordAuthFailure(string client)
    {
        var now = _utcNow();
        lock (_lock)
        {
            var state = GetOrAdd(client, now);
            if (now - state.FailureWindowStart >= AuthFailureWindow)
            {
                state.FailureWindowStart = now;
                state.Failures = 0;
            }
            state.Failures++;
            state.LastSeen = now;
            if (state.Failures < AuthFailuresBeforeBlock)
                return false;

            state.BlockedUntil = now + BlockDuration;
            state.Failures = 0;
            return true;
        }
    }

    private ClientState GetOrAdd(string client, DateTime now)
    {
        if (_clients.TryGetValue(client, out var state))
            return state;

        if (_clients.Count >= MaxTrackedClients)
            Prune(now);
        state = new ClientState { WindowStart = now, FailureWindowStart = now, LastSeen = now };
        _clients[client] = state;
        return state;
    }

    private void Prune(DateTime now)
    {
        // Drop clients that are neither blocked nor inside a live window; if that frees nothing, drop the stalest.
        var idle = _clients
            .Where(kv => kv.Value.BlockedUntil <= now && now - kv.Value.LastSeen >= AuthFailureWindow && now - kv.Value.LastSeen >= Window)
            .Select(kv => kv.Key)
            .ToList();
        foreach (var key in idle)
            _clients.Remove(key);

        if (_clients.Count >= MaxTrackedClients)
        {
            foreach (var key in _clients.OrderBy(kv => kv.Value.LastSeen).Take(_clients.Count / 10 + 1).Select(kv => kv.Key).ToList())
                _clients.Remove(key);
        }
    }

    private sealed class ClientState
    {
        public DateTime WindowStart;
        public int Requests;
        public DateTime FailureWindowStart;
        public int Failures;
        public DateTime BlockedUntil;
        public DateTime LastSeen;
    }
}
