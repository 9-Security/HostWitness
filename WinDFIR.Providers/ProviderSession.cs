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
    public async Task<ProviderStopResult> StopAsync(TimeSpan stopTimeout)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var result = await ProviderLifecycleHelper.StopProvidersAsync(Providers, stopTimeout).ConfigureAwait(false);
        foreach (var (_, gate, _) in _subscriptions)
            gate.Close();
        foreach (var provider in result.TimedOut)
            _abandoned.Add(provider);
        IsStopped = true;
        return result;
    }

    /// <summary>
    /// Unsubscribes from every provider and disposes the disposable ones, except providers abandoned by
    /// <see cref="StopAsync"/>: their thread may still be blocked, and disposing them could block the host too.
    /// </summary>
    /// <returns>Failures from individual disposals; one failing provider does not stop the others.</returns>
    public IReadOnlyList<Exception> DisposeProviders()
    {
        if (_disposed)
            return Array.Empty<Exception>();
        _disposed = true;

        var failures = new List<Exception>();
        foreach (var (provider, gate, handler) in _subscriptions)
        {
            gate.Close();
            try
            {
                provider.EventProduced -= handler;
                if (!_abandoned.Contains(provider))
                    (provider as IDisposable)?.Dispose();
            }
            catch (Exception ex)
            {
                failures.Add(new InvalidOperationException($"Failed to dispose provider '{provider.Name}'.", ex));
            }
        }
        return failures;
    }

    public void Dispose() => DisposeProviders();
}
