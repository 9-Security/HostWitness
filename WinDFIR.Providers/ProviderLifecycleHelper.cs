using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace WinDFIR.Providers;

/// <summary>Thrown when provider startup fails after rolling back already-started providers.</summary>
public sealed class ProviderStartException : Exception
{
    public ProviderStartException(Exception startException, IReadOnlyList<Exception> stopExceptions)
        : base(startException.Message, startException)
    {
        StartException = startException ?? throw new ArgumentNullException(nameof(startException));
        StopExceptions = stopExceptions ?? Array.Empty<Exception>();
    }

    public Exception StartException { get; }

    public IReadOnlyList<Exception> StopExceptions { get; }
}

/// <summary>Outcome of waiting for one provider's offline files to be parsed.</summary>
/// <param name="Provider">Provider name.</param>
/// <param name="Sources">Offline files the provider was given.</param>
/// <param name="Completed">True when the provider finished its work before it was stopped (individual files may still have failed; see <see cref="Files"/>).</param>
/// <param name="TimedOut">True when the wait limit (or the caller's cancellation) cut parsing short.</param>
/// <param name="Error">Failure message when parsing faulted or was canceled by the provider itself.</param>
/// <param name="ElapsedSeconds">Seconds from the start of the wait until this provider finished or was given up on.</param>
/// <param name="Files">One result per distinct registered file; a file never reached is reported as failed.</param>
public sealed record OfflineSourceStatus(
    string Provider,
    IReadOnlyList<string> Sources,
    bool Completed,
    bool TimedOut,
    string? Error,
    double ElapsedSeconds,
    IReadOnlyList<OfflineFileResult> Files)
{
    /// <summary>True only when the provider finished and every file was read to the end with no record skipped.</summary>
    public bool AllFilesParsed => Completed && Files.All(f => f.IsComplete);
}

public static class ProviderLifecycleHelper
{
    /// <summary>
    /// Waits until every started provider that has offline files has parsed them all, or until
    /// <paramref name="timeout"/> elapses (<c>null</c> or non-positive = no limit). Never throws for a provider
    /// failure: the outcome of each provider is reported so the caller can record incomplete evidence.
    /// Providers without offline files are not listed.
    /// </summary>
    public static async Task<IReadOnlyList<OfflineSourceStatus>> WaitForOfflineSourcesAsync(
        IEnumerable<IProvider> providers, TimeSpan? timeout, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(providers);

        var offline = providers.OfType<IOfflineSourceProvider>().Where(p => p.OfflineSourcePaths.Count > 0).ToList();
        if (offline.Count == 0)
            return Array.Empty<OfflineSourceStatus>();

        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        if (timeout is { } t && t > TimeSpan.Zero)
            limit.CancelAfter(t);

        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        return await Task.WhenAll(offline.Select(p => WaitForOfflineSourceAsync(p, stopwatch, limit.Token)));
    }

    private static async Task<OfflineSourceStatus> WaitForOfflineSourceAsync(
        IOfflineSourceProvider provider, System.Diagnostics.Stopwatch stopwatch, CancellationToken token)
    {
        var sources = provider.OfflineSourcePaths.ToArray();
        OfflineSourceStatus Result(bool completed, bool timedOut, string? error) =>
            new(provider.Name, sources, completed, timedOut, error, Math.Round(stopwatch.Elapsed.TotalSeconds, 3),
                MergeFileResults(sources, provider.OfflineFileResults, completed));

        try
        {
            await provider.OfflineCompletion.WaitAsync(token);
            return Result(completed: true, timedOut: false, error: null);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            return Result(completed: false, timedOut: true, error: null);
        }
        catch (OperationCanceledException)
        {
            return Result(completed: false, timedOut: false, error: "Parsing was canceled before it finished.");
        }
        catch (Exception ex)
        {
            return Result(completed: false, timedOut: false, error: ex.Message);
        }
    }

    /// <summary>
    /// Re-reads each provider's per-file results. Call after the providers were stopped: a file that was being
    /// parsed when the wait gave up only gets its result (records read, "stopped before the end") on stop.
    /// </summary>
    public static IReadOnlyList<OfflineSourceStatus> RefreshFileResults(
        IReadOnlyList<OfflineSourceStatus> statuses, IEnumerable<IProvider> providers)
    {
        ArgumentNullException.ThrowIfNull(statuses);
        ArgumentNullException.ThrowIfNull(providers);
        var offline = providers.OfType<IOfflineSourceProvider>().ToList();
        return statuses.Select(status =>
        {
            var provider = offline.FirstOrDefault(p => p.Name == status.Provider);
            return provider is null
                ? status
                : status with { Files = MergeFileResults(status.Sources, provider.OfflineFileResults, status.Completed) };
        }).ToList();
    }

    /// <summary>
    /// One entry per distinct registered file (case-insensitive, first spelling kept): the provider's own result,
    /// or a failure for a file it never reported on.
    /// </summary>
    internal static IReadOnlyList<OfflineFileResult> MergeFileResults(
        IReadOnlyList<string> sources, IReadOnlyList<OfflineFileResult> results, bool completed)
    {
        var byPath = new Dictionary<string, OfflineFileResult>(StringComparer.OrdinalIgnoreCase);
        foreach (var result in results)
            byPath[result.Path] = result;

        var missingReason = completed ? "The provider reported no result for this file." : "Not reached before parsing stopped.";
        return sources
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(path => byPath.TryGetValue(path, out var r) ? r : new OfflineFileResult(path, 0, missingReason, null))
            .ToList();
    }

    public static async Task StartProvidersAsync(IEnumerable<IProvider> providers, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(providers);

        var startedProviders = new List<IProvider>();
        try
        {
            foreach (var provider in providers)
            {
                cancellationToken.ThrowIfCancellationRequested();
                await provider.StartAsync(cancellationToken);
                startedProviders.Add(provider);
            }
        }
        catch (Exception ex)
        {
            // Rollback must complete even if the caller's token is already canceled; otherwise
            // StopProvidersAsync can throw before already-started providers are stopped.
            var stopExceptions = await StopProvidersAsync(startedProviders, CancellationToken.None);
            throw new ProviderStartException(ex, stopExceptions);
        }
    }

    public static async Task<IReadOnlyList<Exception>> StopProvidersAsync(IEnumerable<IProvider> providers, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(providers);

        var stopExceptions = new List<Exception>();
        foreach (var provider in providers.Reverse())
        {
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                await provider.StopAsync(cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                stopExceptions.Add(new InvalidOperationException($"Failed to stop provider '{provider.Name}'.", ex));
            }
        }

        return stopExceptions;
    }
}

/// <summary>The <c>offlineSources</c> manifest entry (read by <c>CollectionTrustAssessor</c>), shared by Agent and UI.</summary>
public static class OfflineSourceManifest
{
    public static List<Dictionary<string, object?>> Build(IEnumerable<OfflineSourceStatus> statuses) =>
        statuses.Select(s => new Dictionary<string, object?>
        {
            ["provider"] = s.Provider,
            ["sources"] = s.Sources,
            ["completed"] = s.Completed,
            ["timedOut"] = s.TimedOut,
            ["error"] = s.Error,
            ["elapsedSeconds"] = s.ElapsedSeconds,
            ["files"] = s.Files.Select(f => new Dictionary<string, object?>
            {
                ["path"] = f.Path,
                ["records"] = f.Records,
                ["recordsSkipped"] = f.RecordsSkipped,
                ["error"] = f.Error,
                ["warning"] = f.Warning
            }).ToList()
        }).ToList();

    /// <summary>Status of a provider run to completion on demand (UI loads): finished, with its per-file results.</summary>
    public static OfflineSourceStatus FromCompletedRun(IOfflineSourceProvider provider) =>
        new(provider.Name, provider.OfflineSourcePaths.ToArray(), Completed: true, TimedOut: false, Error: null, ElapsedSeconds: 0,
            ProviderLifecycleHelper.MergeFileResults(provider.OfflineSourcePaths, provider.OfflineFileResults, completed: true));
}
