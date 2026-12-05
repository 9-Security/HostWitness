using System.Collections.Concurrent;

namespace WinDFIR.Providers;

/// <summary>
/// A provider that may parse offline evidence files (exported <c>.evtx</c>, <c>SRUDB.dat</c>, <c>qmgr.db</c>,
/// <c>OBJECTS.DATA</c>). Unlike live monitoring, that work has a definite end, so a headless host must wait for it
/// instead of stopping the provider when its collection timer runs out (which silently loses evidence).
/// </summary>
public interface IOfflineSourceProvider : IProvider
{
    /// <summary>Offline files registered for this run; empty when the provider runs in live mode.</summary>
    IReadOnlyList<string> OfflineSourcePaths { get; }

    /// <summary>
    /// Completes when every registered offline file has been parsed and its events emitted. Only meaningful
    /// after <see cref="IProvider.StartAsync"/>; before that it is an already-completed task.
    /// </summary>
    Task OfflineCompletion { get; }

    /// <summary>
    /// One result per offline file the provider finished with (parsed or failed), in processing order. A file
    /// with no entry was never reached (parsing was stopped first).
    /// </summary>
    IReadOnlyList<OfflineFileResult> OfflineFileResults { get; }
}

/// <summary>Outcome of parsing one offline evidence file.</summary>
/// <param name="Path">The file as registered.</param>
/// <param name="Records">Events emitted from the file (also when it failed part-way).</param>
/// <param name="Error">Why the file could not be read completely; null when it was read to the end.</param>
/// <param name="Warning">Read to the end but something was left out (skipped records, a table cap); null if nothing.</param>
/// <param name="RecordsSkipped">Records that could not be decoded and are not in the snapshot.</param>
public sealed record OfflineFileResult(string Path, long Records, string? Error, string? Warning, long RecordsSkipped = 0)
{
    /// <summary>The file was read to its end (records may still have been skipped; see <see cref="IsComplete"/>).</summary>
    public bool Succeeded => Error is null;

    /// <summary>Read to the end with no record lost (a documented table cap aside).</summary>
    public bool IsComplete => Error is null && RecordsSkipped == 0;
}

/// <summary>Thread-safe per-run log of <see cref="OfflineFileResult"/> shared by the offline providers.</summary>
internal sealed class OfflineFileResultLog
{
    private readonly ConcurrentQueue<OfflineFileResult> _results = new();

    public IReadOnlyList<OfflineFileResult> Snapshot() => _results.ToArray();

    public void Clear() => _results.Clear();

    public void Parsed(string path, long records, string? warning = null, long skipped = 0) =>
        _results.Enqueue(new OfflineFileResult(path, records, null, warning, skipped));

    public void Failed(string path, long records, string error) =>
        _results.Enqueue(new OfflineFileResult(path, records, error, null));
}
