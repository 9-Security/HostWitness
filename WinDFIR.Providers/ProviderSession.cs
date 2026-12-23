using WinDFIR.Core.Entities;
using WinDFIR.Core.Normalization;

namespace WinDFIR.Providers;

/// <summary>
/// One host's providers for one collection run (Agent and UI): forwards their events, normalized, to the host;
/// starts them with rollback; stops them with a time limit; and detaches and disposes them.
/// <para>
/// Each provider's events pass through its own <see cref="ProviderEventGate"/>, closed when the session stops, so
/// a provider abandoned because its stop never finished (a read blocked in I/O) cannot keep adding events while
/// the host analyses, exports or saves what it collected.
/// </para>
/// </summary>
public sealed class ProviderSession : IDisposable
{
    private readonly List<(IProvider Provider, ProviderEventGate Gate, EventHandler<ActivityEvent> Handler)> _subscriptions = new();
    private readonly HashSet<IProvider> _abandoned = new();
    private bool _disposed;

    /// <param name="providers">The providers; the session subscribes to each.</param>
    /// <param name="onEvent">Receives every forwarded event, already normalized, on the provider's thread.</param>
    public ProviderSession(IReadOnlyList<IProvider> providers, Action<ActivityEvent> onEvent)
    {
        ArgumentNullException.ThrowIfNull(providers);
        ArgumentNullException.ThrowIfNull(onEvent);
        Providers = providers;
        foreach (var provider in providers)
        {
            var gate = new ProviderEventGate();
            EventHandler<ActivityEvent> handler = (_, evt) => gate.TryForward(ActivityEventNormalizer.Normalize(evt), onEvent);
            provider.EventProduced += handler;
            _subscriptions.Add((provider, gate, handler));
        }
    }

    public IReadOnlyList<IProvider> Providers { get; }

    /// <summary>True once <see cref="StopAsync"/> has run: no further event is forwarded.</summary>
    public bool IsStopped { get; private set; }

    /// <summary>Starts every provider; on failure the started ones are stopped again (<see cref="ProviderStartException"/>).</summary>
    public Task StartAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (IsStopped)
            throw new InvalidOperationException("A stopped session cannot be restarted; create a new one.");
        return ProviderLifecycleHelper.StartProvidersAsync(Providers, cancellationToken);
    }

    /// <summary>
    /// Stops every provider, each within <paramref name="stopTimeout"/>, then stops forwarding events from all of
    /// them. Providers that did not stop in time are in <see cref="ProviderStopResult.TimedOut"/>.
    /// </summary>
    /// <param name="totalTimeout">Optional bound on the whole stop (see <see cref="ProviderLifecycleHelper.StopProvidersAsync(IEnumerable{IProvider}, TimeSpan, TimeSpan?, CancellationToken)"/>).</param>
    public async Task<ProviderStopResult> StopAsync(TimeSpan stopTimeout, TimeSpan? totalTimeout = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var result = await ProviderLifecycleHelper.StopProvidersAsync(Providers, stopTimeout, totalTimeout).ConfigureAwait(false);
        foreach (var (_, gate, _) in _subscriptions)
            gate.Close();
        foreach (var provider in result.TimedOut)
            _abandoned.Add(provider);
        IsStopped = true;
        return result;
    }

    /// <summary>Default bound on <see cref="DisposeProviders"/> as a whole.</summary>
    public static readonly TimeSpan DefaultDisposeTimeout = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Unsubscribes from every provider and disposes the disposable ones, except providers abandoned by
    /// <see cref="StopAsync"/>: their thread may still be blocked, and disposing them could block the host too.
    /// Disposal is bounded as a whole by <paramref name="timeout"/> (default <see cref="DefaultDisposeTimeout"/>):
    /// a provider left half torn down by a failed stop can block in Dispose, and the host must still exit. A
    /// provider whose Dispose does not finish in time, and any not reached before the time is up, are reported as
    /// failures and left undisposed.
    /// </summary>
    /// <returns>Failures from individual disposals; one failing provider does not stop the others.</returns>
    public IReadOnlyList<Exception> DisposeProviders(TimeSpan? timeout = null)
    {
        if (_disposed)
            return Array.Empty<Exception>();
        _disposed = true;

        var budget = timeout ?? DefaultDisposeTimeout;
        if (budget <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(timeout), "Dispose timeout must be positive.");
        var deadline = DateTime.UtcNow + budget;
        // Set once a dispose wait times out: that wait used the remaining budget. Re-reading the clock is not enough,
        // because Wait can return a few milliseconds before DateTime.UtcNow reaches the deadline (timer granularity).
        var budgetUsedUp = false;
        var failures = new List<Exception>();
        foreach (var (provider, gate, handler) in _subscriptions)
        {
            gate.Close();
            try
            {
                provider.EventProduced -= handler;
            }
            catch (Exception ex)
            {
                failures.Add(new InvalidOperationException($"Failed to unsubscribe from provider '{provider.Name}'.", ex));
            }
            if (_abandoned.Contains(provider) || provider is not IDisposable disposable)
                continue;

            var remaining = deadline - DateTime.UtcNow;
            if (budgetUsedUp || remaining <= TimeSpan.Zero)
            {
                failures.Add(new TimeoutException($"Provider '{provider.Name}' was not disposed: the dispose time limit ({budget.TotalSeconds:0.#} s) was used up."));
                continue;
            }
            var dispose = Task.Run(disposable.Dispose);
            try
            {
                if (!dispose.Wait(remaining))
                {
                    budgetUsedUp = true;
                    _ = dispose.ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
                    failures.Add(new TimeoutException($"Provider '{provider.Name}' did not finish disposing within the time limit ({budget.TotalSeconds:0.#} s); it was abandoned."));
                }
            }
            catch (AggregateException ex)
            {
                failures.Add(new InvalidOperationException($"Failed to dispose provider '{provider.Name}'.", ex.InnerException ?? ex));
            }
        }
        return failures;
    }

    public void Dispose() => DisposeProviders();
}
