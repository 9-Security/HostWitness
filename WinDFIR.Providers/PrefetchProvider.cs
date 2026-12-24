using WinDFIR.Core;
using WinDFIR.Core.Entities;
using WinDFIR.Core.Normalization;
using WinDFIR.Providers.Parsers;

namespace WinDFIR.Providers;

/// <summary>
/// Prefetch provider: reads *.pf execution artifacts. Live mode reads this system's <c>Windows\Prefetch</c>;
/// <see cref="AddFolder"/> instead reads a Prefetch folder collected from any system.
/// </summary>
public class PrefetchProvider : IOfflineSourceProvider
{
    public string Name => "PrefetchProvider";

    /// <summary>Largest .pf file read from a collected folder; real ones are well under 1 MB.</summary>
    internal const long MaxPrefetchFileBytes = 16L * 1024 * 1024;

    /// <summary>Most .pf files read from one collected folder; Windows keeps at most 1,024.</summary>
    internal const int MaxFilesPerFolder = 10_000;

    private readonly List<string> _offlineFolders = new();
    private readonly OfflineFileResultLog _offlineResults = new();
    private CancellationTokenSource? _cancellationTokenSource;
    private Task? _processingTask;

    public event EventHandler<ActivityEvent>? EventProduced;

    /// <inheritdoc />
    public IReadOnlyList<string> OfflineSourcePaths => _offlineFolders.AsReadOnly();

    /// <inheritdoc />
    public Task OfflineCompletion => _offlineFolders.Count > 0 && _processingTask != null ? _processingTask : Task.CompletedTask;

    /// <inheritdoc />
    public IReadOnlyList<OfflineFileResult> OfflineFileResults => _offlineResults.Snapshot();

    /// <summary>Registers a collected Prefetch folder; once any is registered, only these are read.</summary>
    public void AddFolder(string path)
    {
        if (!string.IsNullOrWhiteSpace(path))
            _offlineFolders.Add(path);
    }

    public Task StartAsync(CancellationToken cancellationToken = default)
    {
        if (_processingTask != null && !_processingTask.IsCompleted)
            return Task.CompletedTask;

        _offlineResults.Clear();
        _cancellationTokenSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var token = _cancellationTokenSource.Token;
        _processingTask = Task.Run(() => Process(token), token);

        return Task.CompletedTask;
    }

    /// <summary>Starts and waits for the read to finish (it has a definite end). For on-demand UI loads.</summary>
    public async Task RunToCompletionAsync(CancellationToken cancellationToken = default)
    {
        await StartAsync(cancellationToken);
        if (_processingTask != null)
            await _processingTask;
    }

    public async Task StopAsync(CancellationToken cancellationToken = default)
    {
        _cancellationTokenSource?.Cancel();

        if (_processingTask != null)
        {
            try
            {
                await _processingTask;
            }
            catch (OperationCanceledException)
            {
                // Expected when stopping
            }
        }
    }

    private void Process(CancellationToken cancellationToken)
    {
        if (_offlineFolders.Count == 0)
        {
            ProcessLiveFolder(cancellationToken);
            return;
        }
        foreach (var folder in _offlineFolders.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (cancellationToken.IsCancellationRequested)
                return;
            ProcessCollectedFolder(folder, cancellationToken);
        }
    }

    private void ProcessLiveFolder(CancellationToken cancellationToken)
    {
        var prefetchPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "Prefetch");
        if (!Directory.Exists(prefetchPath))
            return;

        string[] files;
        try
        {
            files = Directory.GetFiles(prefetchPath, "*.pf");
        }
        catch (UnauthorizedAccessException)
        {
            // Prefetch folder access may require admin privileges
            return;
        }

        var (_, skipped) = ProcessFiles(files, offline: false, cancellationToken);
        if (skipped.Count > 0)
            CollectionWarnings.Add($"Prefetch: {skipped.Count:N0} file(s) could not be read: {string.Join("; ", skipped.Take(3))}");
    }

    private void ProcessCollectedFolder(string folder, CancellationToken cancellationToken)
    {
        List<string> files;
        try
        {
            // One past the cap tells whether files were left out, without listing a huge folder whole.
            files = Directory.EnumerateFiles(folder, "*.pf").Take(MaxFilesPerFolder + 1).ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            _offlineResults.Failed(folder, 0, ex.Message);
            return;
        }

        var capped = files.Count > MaxFilesPerFolder;
        var (emitted, skipped) = ProcessFiles(files.Take(MaxFilesPerFolder), offline: true, cancellationToken);
        var notes = new List<string>();
        if (skipped.Count > 0)
            notes.Add($"{skipped.Count:N0} file(s) not read: {string.Join("; ", skipped.Take(3))}");
        if (capped)
            notes.Add($"files beyond the first {MaxFilesPerFolder:N0} not read");
        _offlineResults.Parsed(folder, emitted, notes.Count > 0 ? string.Join("; ", notes) : null, skipped.Count + (capped ? 1 : 0));
    }

    /// <summary>Parses each file and emits its event; returns how many were emitted and why the others were not.</summary>
    private (int Emitted, List<string> Skipped) ProcessFiles(IEnumerable<string> files, bool offline,
        CancellationToken cancellationToken)
    {
        var emitted = 0;
        var skipped = new List<string>();
        foreach (var filePath in files)
        {
            if (cancellationToken.IsCancellationRequested)
                break;
            var problem = ProcessPrefetchFile(filePath, offline);
            if (problem is null)
                emitted++;
            else
                skipped.Add($"{TextSanitizer.ForDisplay(Path.GetFileName(filePath), 260)} ({problem})");
        }
        return (emitted, skipped);
    }

    /// <summary>Emits the event for one file; returns null on success, else why it was not read.</summary>
    private string? ProcessPrefetchFile(string filePath, bool offline)
    {
        try
        {
            // A collected folder may hold links to network shares: following one would send the analyst's credentials.
            if (offline && File.GetAttributes(filePath).HasFlag(FileAttributes.ReparsePoint))
                return "a link, not followed";
            if (ReadOnce(filePath) is not { } read)
                return $"larger than {MaxPrefetchFileBytes / (1024 * 1024)} MB";
            var record = PrefetchParser.Parse(read.Bytes, filePath, read.CreatedUtc, read.ModifiedUtc, read.Bytes.LongLength);
            if (record == null)
                return "not a Prefetch file this parser reads";

            EventProduced?.Invoke(this, BuildEvent(record, filePath, read.Sha256, offline));
            return null;
        }
        catch (Exception ex) when (ex is not (OperationCanceledException or OutOfMemoryException))
        {
            return TextSanitizer.ForDisplay(ex.Message, 200);
        }
    }

    /// <summary>
    /// Reads the file in one open that blocks writers, so the size checked, the bytes parsed and the hash recorded are
    /// of the same content; null when it is larger than <see cref="MaxPrefetchFileBytes"/>.
    /// </summary>
    private static (byte[] Bytes, string Sha256, DateTime CreatedUtc, DateTime ModifiedUtc)? ReadOnce(string filePath)
    {
        using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (stream.Length > MaxPrefetchFileBytes)
            return null;
        var bytes = new byte[stream.Length];
        stream.ReadExactly(bytes);
        var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes)).ToLowerInvariant();
        var info = new FileInfo(filePath);
        return (bytes, hash, info.CreationTimeUtc, info.LastWriteTimeUtc);
    }

    internal static ActivityEvent BuildEvent(PrefetchRecord record, string filePath, string hash, bool offline)
    {
        var runTime = record.RunTimesUtc.FirstOrDefault();
        var evidence = new List<EvidenceRef>
        {
            new EvidenceRef("Prefetch", filePath, hash, runTime == default ? (DateTime?)null : runTime)
        };
        var fields = new Dictionary<string, object>
        {
            ["ExecutableName"] = record.ProcessExe,
            ["ProcessPath"] = record.ProcessPath,
            ["PrefetchFileName"] = record.PrefetchFileName,
            ["PrefetchFilePath"] = record.PrefetchFilePath,
            ["RunCount"] = record.RunCount,
            ["LastRunTime"] = runTime == default ? string.Empty : runTime.ToString("O"),
            ["RunTimes"] = string.Join(";", record.RunTimesUtc.Select(t => t.ToString("O"))),
            ["FileSize"] = record.FileSize,
            ["FileCreated"] = record.CreatedTimeUtc.ToString("O"),
            ["FileModified"] = record.ModifiedTimeUtc.ToString("O")
        };
        if (offline)
            fields["Mode"] = "Offline";

        return new ActivityEvent
        {
            Category = "File",
            Action = "Execute",
            Timestamp = runTime == default ? record.ModifiedTimeUtc : runTime,
            Evidence = evidence,
            ObjectFile = KeyGenerator.GenerateFileKey(null, null, filePath, hash),
            Summary = TextSanitizer.ForDisplay($"Prefetch execution: {record.ProcessExe}", 1024),
            Fields = fields,
            Confidence = "High"
        };
    }
}
