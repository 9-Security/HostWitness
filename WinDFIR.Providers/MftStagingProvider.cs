using System.Globalization;
using WinDFIR.Core;
using WinDFIR.Core.Entities;
using WinDFIR.Core.IO;
using WinDFIR.Core.Mft;

namespace WinDFIR.Providers;

/// <summary>
/// MFT staging provider: streams a whole <c>$MFT</c> (a collected file, or a live volume read raw) and emits one event
/// per executable or script found in a staging folder (Temp, Downloads, Desktop, Users\Public, Recycle Bin, PerfLogs,
/// Windows\Tasks, Windows\Debug), deleted records included. Only those files reach the index; the full MFT stays in
/// the MFT tab. Opt-in: UI "Load MFT (staging files)", agent <c>--mft=&lt;file|X:&gt;</c>.
/// <para>
/// A file in a staging folder is a lead, not proof of anything: the events carry $STANDARD_INFORMATION and
/// $FILE_NAME times (with the time-stomp flag) and are not execution evidence.
/// </para>
/// </summary>
public sealed class MftStagingProvider : IOfflineSourceProvider
{
    public const string EvidenceSource = "MftFile";

    private readonly List<(string Path, char? Volume, bool Live)> _sources = new();
    private readonly OfflineFileResultLog _offlineResults = new();
    private CancellationTokenSource? _cancellation;
    private Task? _processing;

    public string Name => "MftStagingProvider";

    public event EventHandler<ActivityEvent>? EventProduced;

    /// <summary>Newest matches kept per volume; older ones are dropped with a collection warning.</summary>
    public int MaxFilesPerSource { get; set; } = MftStagingScanner.DefaultMaxFiles;

    public IReadOnlyList<string> OfflineSourcePaths => _sources.Select(s => s.Path).ToList();

    public Task OfflineCompletion => _sources.Count > 0 && _processing != null ? _processing : Task.CompletedTask;

    public IReadOnlyList<OfflineFileResult> OfflineFileResults => _offlineResults.Snapshot();

    /// <summary>
    /// Registers a collected <c>$MFT</c>. <paramref name="volume"/> is the drive letter its paths are shown under;
    /// when omitted, a parent folder named with a single letter (KAPE's <c>...\C\$MFT</c>) is used.
    /// </summary>
    public void AddMftFile(string path, char? volume = null)
    {
        if (string.IsNullOrWhiteSpace(path))
            return;
        _sources.Add((path, volume ?? GuessVolume(path), false));
    }

    /// <summary>Registers a mounted NTFS volume to read raw (administrator rights required).</summary>
    public void AddLiveVolume(char driveLetter)
    {
        var letter = char.ToUpperInvariant(driveLetter);
        if (letter is < 'A' or > 'Z')
            throw new ArgumentOutOfRangeException(nameof(driveLetter));
        _sources.Add(($"{letter}:", letter, true));
    }

    public Task StartAsync(CancellationToken cancellationToken = default)
    {
        if (_processing is { IsCompleted: false })
            return Task.CompletedTask;
        _offlineResults.Clear();
        _cancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var token = _cancellation.Token;
        _processing = Task.Run(() => Process(token), token);
        return Task.CompletedTask;
    }

    /// <summary>Starts and waits for the scan to finish. For on-demand UI loads.</summary>
    public async Task RunToCompletionAsync(CancellationToken cancellationToken = default)
    {
        await StartAsync(cancellationToken);
        if (_processing != null)
            await _processing;
    }

    public async Task StopAsync(CancellationToken cancellationToken = default)
    {
        _cancellation?.Cancel();
        if (_processing != null)
        {
            try
            {
                await _processing;
            }
            catch (OperationCanceledException)
            {
                // Expected when stopping.
            }
        }
    }

    private void Process(CancellationToken token)
    {
        foreach (var source in _sources.DistinctBy(s => s.Path, StringComparer.OrdinalIgnoreCase))
        {
            if (token.IsCancellationRequested)
                return;
            long emitted = 0;
            try
            {
                using var opened = Open(source);
                if (opened.Stream is null)
                {
                    var failure = opened.Failure ?? "Unreadable.";
                    CollectionWarnings.Add($"MFT: {source.Path}: {failure}");
                    _offlineResults.Failed(source.Path, 0, failure);
                    continue;
                }
                // Reads are checked for cancellation too: a stretch with no valid records yields nothing for Scan to check on.
                using var reads = new CancellableReadStream(opened.Stream, token);
                var result = MftStagingScanner.Scan(MftParser.Parse(reads, opened.RecordSize), MaxFilesPerSource, token);
                foreach (var file in result.Files)
                {
                    if (token.IsCancellationRequested)
                        break;
                    EventProduced?.Invoke(this, BuildEvent(file, source.Path, source.Volume, source.Live));
                    emitted++;
                }
                Report(source.Path, result, emitted, opened.MissingBytes, opened.RecordSize, token);
            }
            catch (OperationCanceledException)
            {
                _offlineResults.Failed(source.Path, emitted, "Stopped before the scan finished.");
                return;
            }
            catch (Exception ex)
            {
                CollectionWarnings.Add($"MFT: failed to scan {source.Path} — {ex.Message}");
                _offlineResults.Failed(source.Path, emitted, ex.Message);
            }
        }
    }

    private void Report(string path, MftStagingScanResult result, long emitted, long missingBytes, int recordSize, CancellationToken token)
    {
        if (token.IsCancellationRequested)
        {
            _offlineResults.Failed(path, emitted, "Stopped before all files were emitted.");
            return;
        }
        var notes = new List<string>();
        long skipped = result.Truncated ? result.Matched - result.Files.Count : 0;
        void Warn(string message)
        {
            CollectionWarnings.Add($"MFT: {path}: {message}.");
            notes.Add(message);
        }
        if (missingBytes > 0)
        {
            // Counted as skipped so the source is marked incomplete in offlineSources and Collection Trust.
            var missingRecords = Math.Max(1, missingBytes / Math.Max(1, recordSize));
            skipped += missingRecords;
            Warn($"record 0 describes only part of the $MFT (likely a fragmented table with an $ATTRIBUTE_LIST); the last {missingBytes:N0} bytes (~{missingRecords:N0} records) were not read");
        }
        if (result.CandidateCapReached)
        {
            skipped += result.CandidatesDropped;
            Warn($"more files than the scan holds ({result.CandidatesDropped:N0} executables/scripts and {result.FoldersDropped:N0} folders over the limit were not examined)");
        }
        if (result.Truncated)
            Warn($"{result.Matched:N0} staged files matched; only the newest {result.Files.Count:N0} were loaded");
        if (result.UnresolvedDeletedCandidates > 0)
            notes.Add($"{result.UnresolvedDeletedCandidates:N0} deleted executable/script records whose folder was reused could not be placed and were not loaded");
        _offlineResults.Parsed(path, emitted, notes.Count == 0 ? null : string.Join("; ", notes) + ".", skipped);
    }

    private sealed record OpenedMft(Stream? Stream, int RecordSize, string? Failure, long MissingBytes = 0) : IDisposable
    {
        public void Dispose() => Stream?.Dispose();
    }

    /// <summary>Throws <see cref="OperationCanceledException"/> on the next read once the token is cancelled.</summary>
    private sealed class CancellableReadStream : Stream
    {
        private readonly Stream _inner;
        private readonly CancellationToken _token;

        public CancellableReadStream(Stream inner, CancellationToken token)
        {
            _inner = inner;
            _token = token;
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => _inner.Length;

        public override long Position
        {
            get => _inner.Position;
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            _token.ThrowIfCancellationRequested();
            return _inner.Read(buffer, offset, count);
        }

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private static OpenedMft Open((string Path, char? Volume, bool Live) source)
    {
        if (source.Live)
        {
            var live = RawDiskReader.OpenMftStream(source.Volume!.Value);
            return new OpenedMft(live.Stream, live.RecordSize, live.FailureReason,
                live.RunsIncomplete ? live.LogicalSizeBytes - live.RunBytes : 0);
        }
        if (!File.Exists(source.Path))
            return new OpenedMft(null, 0, "File not found.");

        var stream = new FileStream(source.Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 1 << 20);
        try
        {
            var sample = new byte[(int)Math.Min(stream.Length, 8L << 20)];
            stream.ReadExactly(sample);
            stream.Position = 0;
            var detected = MftParser.DetectRecordSize(sample);
            if (detected.ParsedEntryCount == 0)
            {
                stream.Dispose();
                return new OpenedMft(null, 0, "No MFT FILE records found; not an $MFT.");
            }
            return new OpenedMft(stream, detected.RecordSize, null);
        }
        catch
        {
            stream.Dispose();
            throw;
        }
    }

    internal static ActivityEvent BuildEvent(MftStagingFile file, string sourcePath, char? volume, bool live)
    {
        var entry = file.Entry;
        var path = volume is { } v ? $@"{v}:\{file.RootRelativePath}" : @"\" + file.RootRelativePath;
        var fields = new Dictionary<string, object>
        {
            ["Mode"] = live ? "Live" : "Offline",
            ["Parser"] = "MFT",
            ["MftPath"] = path,
            ["MftFileName"] = entry.FileName,
            ["MftStagingArea"] = file.StagingArea,
            ["MftKind"] = file.Kind.ToString(),
            ["MftRecord"] = entry.RecordIndex,
            ["MftSequence"] = entry.SequenceNumber,
            ["MftInUse"] = entry.IsInUse,
            ["MftTimeStompSuspect"] = entry.TimeStompSuspect
        };
        // A right-to-left override or other bidi mark can make "x\u202Egpj.exe" read as "xexe.jpg": keep the raw
        // name in the fields, flag it, and show a cleaned copy in the summary.
        var hiddenCharacters = path.Any(TextSanitizer.IsUnsafe);
        if (hiddenCharacters)
            fields["MftNameHasHiddenCharacters"] = true;
        void PutTime(string key, DateTime? value)
        {
            if (value is { } t)
                fields[key] = t.ToString("O", CultureInfo.InvariantCulture);
        }
        PutTime("MftSiCreatedUtc", entry.CreatedUtc);
        PutTime("MftSiModifiedUtc", entry.ModifiedUtc);
        PutTime("MftFnCreatedUtc", entry.CreatedUtcFn);
        PutTime("MftFnModifiedUtc", entry.ModifiedUtcFn);

        var summary = $"MFT staged {(file.Kind == MftStagingKind.Executable ? "executable" : "script")}: {TextSanitizer.ForDisplay(path)}"
                      + (entry.IsInUse ? "" : " (deleted)")
                      + (entry.TimeStompSuspect ? " [$SI/$FN times differ]" : "")
                      + (hiddenCharacters ? " [name has hidden/bidi characters]" : "");
        return new ActivityEvent
        {
            Category = "File",
            Action = "Query",
            Timestamp = entry.CreatedUtc ?? MftStagingScanner.NewestTime(entry),
            Evidence = new List<EvidenceRef> { new(EvidenceSource, sourcePath) },
            Summary = summary,
            Fields = fields,
            Confidence = entry.IsInUse ? "Medium" : "Low"
        };
    }

    /// <summary>KAPE and similar tools keep each volume under a folder named after its letter (<c>...\C\$MFT</c>).</summary>
    internal static char? GuessVolume(string mftPath)
    {
        var parent = Path.GetFileName(Path.GetDirectoryName(Path.GetFullPath(mftPath)) ?? "");
        return parent.Length == 1 && char.IsAsciiLetter(parent[0]) ? char.ToUpperInvariant(parent[0]) : null;
    }
}
