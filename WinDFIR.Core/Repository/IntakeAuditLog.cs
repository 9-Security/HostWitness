using System.Text;
using System.Text.Json;

namespace WinDFIR.Core.Repository;

/// <summary>One intake request as recorded in the audit log. Never holds the token or any other header.</summary>
public sealed record IntakeAuditEntry
{
    public DateTime TimeUtc { get; init; }
    public string Client { get; init; } = "";
    public string Method { get; init; } = "";
    /// <summary>status, files, complete, or the raw path for a request that matched no endpoint.</summary>
    public string Action { get; init; } = "";
    public string? CollectionId { get; init; }
    /// <summary>Bundle-relative path of an uploaded file.</summary>
    public string? File { get; init; }
    public int Status { get; init; }
    /// <summary>Bytes declared for an upload.</summary>
    public long? Bytes { get; init; }
    /// <summary>Why a request was refused, or the result of a completion.</summary>
    public string? Detail { get; init; }
}

/// <summary>
/// Append-only JSON Lines record of every intake request: who sent what, for which collection, and what the
/// intake answered. It is part of the chain of custody for evidence gathered over the network, so files are
/// never deleted: when the current file reaches <see cref="MaxFileBytes"/> it is renamed with a timestamp and a
/// new one is started. A failed write never fails the request; it is reported through the error callback.
/// </summary>
public sealed class IntakeAuditLog
{
    public const long MaxFileBytes = 64L * 1024 * 1024;

    /// <summary>Longest value kept in a field (paths and details come from clients).</summary>
    private const int MaxFieldLength = 512;

    /// <summary>Entries are not written while the log's volume has less than this free (default 256 MiB).</summary>
    public const long DefaultMinFreeBytes = 256L * 1024 * 1024;

    private readonly object _lock = new();
    private readonly Action<Exception>? _onWriteError;
    private readonly long _minFreeBytes;
    private readonly Func<string, long?> _freeSpace;
    private bool _pausedForSpace;

    /// <param name="path">The current log file, e.g. &lt;repo&gt;\.intake\audit\intake-audit.jsonl.</param>
    /// <param name="onWriteError">Told when an entry could not be written, or when writing pauses for lack of disk space.</param>
    /// <param name="minFreeBytes">Free space kept on the log's volume, so the log never fills the disk the evidence is on.</param>
    /// <param name="freeSpaceProbe">Free bytes on the volume holding a path, or null if unknown (tests).</param>
    public IntakeAuditLog(string path, Action<Exception>? onWriteError = null, long minFreeBytes = DefaultMinFreeBytes,
        Func<string, long?>? freeSpaceProbe = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        Path = System.IO.Path.GetFullPath(path);
        _onWriteError = onWriteError;
        _minFreeBytes = minFreeBytes;
        _freeSpace = freeSpaceProbe ?? ProbeFreeSpace;
    }

    public string Path { get; }

    /// <summary>The default location: an <c>audit</c> folder in the intake work directory.</summary>
    public static string DefaultPath(string intakeWorkDirectory) =>
        System.IO.Path.Combine(intakeWorkDirectory, "audit", "intake-audit.jsonl");

    public void Write(IntakeAuditEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        var bounded = entry with
        {
            Client = Bound(entry.Client) ?? "",
            Action = Bound(entry.Action) ?? "",
            CollectionId = Bound(entry.CollectionId),
            File = Bound(entry.File),
            Detail = Bound(entry.Detail)
        };
        // System.Text.Json escapes control characters, so a hostile path cannot forge a log line.
        var line = JsonSerializer.Serialize(bounded, HttpIntakeContract.Json) + "\n";

        lock (_lock)
        {
            if (_freeSpace(Path) is { } free && free < _minFreeBytes)
            {
                if (!_pausedForSpace)
                {
                    _pausedForSpace = true;
                    _onWriteError?.Invoke(new IOException(
                        $"Audit log paused: less than {_minFreeBytes / (1024 * 1024)} MiB free on its volume; entries are not written until space is freed."));
                }
                return;
            }
            _pausedForSpace = false;

            try
            {
                Directory.CreateDirectory(System.IO.Path.GetDirectoryName(Path)!);
                RollIfFull();
                using var stream = new FileStream(Path, FileMode.Append, FileAccess.Write, FileShare.Read);
                var bytes = Encoding.UTF8.GetBytes(line);
                stream.Write(bytes);
                stream.Flush(flushToDisk: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _onWriteError?.Invoke(ex);
            }
        }
    }

    private void RollIfFull()
    {
        var info = new FileInfo(Path);
        if (!info.Exists || info.Length < MaxFileBytes)
            return;

        var stamp = DateTime.UtcNow.ToString("yyyyMMdd'T'HHmmss'Z'");
        var rolled = System.IO.Path.Combine(info.DirectoryName!,
            $"{System.IO.Path.GetFileNameWithoutExtension(Path)}-{stamp}{System.IO.Path.GetExtension(Path)}");
        for (var n = 1; File.Exists(rolled); n++)
            rolled = System.IO.Path.Combine(info.DirectoryName!,
                $"{System.IO.Path.GetFileNameWithoutExtension(Path)}-{stamp}-{n}{System.IO.Path.GetExtension(Path)}");
        File.Move(Path, rolled);
    }

    private static long? ProbeFreeSpace(string path)
    {
        try
        {
            var root = System.IO.Path.GetPathRoot(path);
            return string.IsNullOrEmpty(root) ? null : new DriveInfo(root).AvailableFreeSpace;
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException)
        {
            return null; // e.g. a UNC path: not measurable, so not limited
        }
    }

    private static string? Bound(string? value) =>
        value is null ? null : value.Length <= MaxFieldLength ? value : value[..MaxFieldLength] + "…";
}
