using WinDFIR.Core.Snapshot;

namespace WinDFIR.Core.Repository;

/// <summary>
/// Server-side evidence intake: receives a snapshot bundle's files over any transport into a per-collection
/// staging area, then finalizes the completed set into the case repository. The finalize reuses
/// <see cref="FileSystemArtifactSink"/>, so the same integrity gate (verify against hashes.txt), idempotency
/// (verified destination = no-op), and atomic rename apply identically to HTTP-delivered and file-copied bundles.
/// <para>
/// What clients may stage is bounded by <see cref="IntakeLimits"/> (file size, bundle size and file count, open
/// collections, free disk), collection ids must be GUIDs, and file paths are restricted to plain relative names
/// (no traversal, alternate data streams or device names). Collections staged but never completed expire
/// (<see cref="SweepExpiredStagingAsync"/>). One service instance must own a repository's staging area: the
/// accounting is in memory, so two intake processes on the same repository would not see each other's uploads.
/// </para>
/// This class is transport-agnostic; <see cref="IntakeRequestRouter"/> maps HTTP requests onto it.
/// </summary>
public sealed class BundleIntakeService
{
    private const int CopyBufferBytes = 81920;
    private static readonly TimeSpan ScratchExpiry = TimeSpan.FromDays(1);

    private readonly string _repositoryRoot;
    private readonly string _intakeWork;
    private readonly string _scratchDir;
    private readonly FileSystemArtifactSink _sink;
    private readonly Func<string, long?> _freeSpace;
    private readonly Func<DateTime> _utcNow;

    // Staging accounting, guarded by _usageLock. Lock order: KeyedAsyncLock(staging dir) before _usageLock.
    private readonly object _usageLock = new();
    private readonly Dictionary<string, StagedBundle> _staged = new(StringComparer.OrdinalIgnoreCase);
    private long _inFlightBytes;

    public BundleIntakeService(string repositoryRoot, string? intakeWorkDirectory = null, IntakeLimits? limits = null)
        : this(repositoryRoot, intakeWorkDirectory, limits, freeSpaceProbe: null, utcNow: null)
    {
    }

    /// <param name="freeSpaceProbe">Free bytes on the volume holding a directory, or null if unknown (tests).</param>
    /// <param name="utcNow">Clock (tests).</param>
    internal BundleIntakeService(
        string repositoryRoot, string? intakeWorkDirectory, IntakeLimits? limits,
        Func<string, long?>? freeSpaceProbe, Func<DateTime>? utcNow)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(repositoryRoot);
        Limits = limits ?? new IntakeLimits();
        Limits.Validate();
        _repositoryRoot = Path.GetFullPath(repositoryRoot);
        // Staging defaults to a dot-prefixed subdir so it is skipped when scanning the repo for published hosts.
        _intakeWork = Path.GetFullPath(intakeWorkDirectory ?? Path.Combine(_repositoryRoot, ".intake"));
        _scratchDir = Path.Combine(_intakeWork, ".tmp");
        _sink = new FileSystemArtifactSink(_repositoryRoot);
        _freeSpace = freeSpaceProbe ?? ProbeFreeSpace;
        _utcNow = utcNow ?? (() => DateTime.UtcNow);
        LoadExistingStaging();
    }

    public IntakeLimits Limits { get; }

    /// <summary>The directory holding staging and scratch files (and, by default, the audit log).</summary>
    public string IntakeWorkDirectory => _intakeWork;

    /// <summary>Collections staged but not yet completed.</summary>
    public int OpenBundleCount
    {
        get { lock (_usageLock) return _staged.Count; }
    }

    /// <summary>A collection id is a GUID (the exporter mints one per collection); anything else is refused.</summary>
    public static bool IsValidCollectionId(string? collectionId) =>
        !string.IsNullOrEmpty(collectionId) && Guid.TryParseExact(collectionId, "D", out _);

    /// <summary>Whether the repository holds a verified bundle for the collection, and what is already staged (for resume).</summary>
    /// <exception cref="ArgumentException">The collection id is not a GUID.</exception>
    public async Task<BundleStatusResponse> GetStatusAsync(string collectionId, CancellationToken cancellationToken = default)
    {
        var id = RequireCollectionId(collectionId);

        var published = FindPublished(id);
        if (published is not null && await IsVerifiedAsync(published, cancellationToken))
            return new BundleStatusResponse { Complete = true, DestinationPath = RepositoryRelative(published) };

        List<KeyValuePair<string, StagedFile>> files;
        lock (_usageLock)
            files = _staged.TryGetValue(id, out var bundle) ? bundle.Files.ToList() : new();

        // Hashes of files received in this process are known; files found on disk at startup are hashed once here.
        var stagingDir = StagingDir(id);
        var staged = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, file) in files)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var sha = file.Sha256;
            if (sha is null)
            {
                var path = Path.Combine(stagingDir, key.Replace('/', Path.DirectorySeparatorChar));
                if (!File.Exists(path))
                    continue;
                sha = await BundleLayout.Sha256Async(path, cancellationToken);
                lock (_usageLock)
                    file.Sha256 = sha;
            }
            staged[key] = sha;
        }

        return new BundleStatusResponse { Complete = false, StagedFiles = staged };
    }

    /// <summary>
    /// Stores one uploaded file into staging once its size and hash are verified. Nothing is stored unless the
    /// result is <see cref="IntakeReceiveStatus.Stored"/>.
    /// </summary>
    /// <param name="declaredLength">The size the client declared (Content-Length); required, and enforced while reading.</param>
    /// <param name="client">The client's address, for <see cref="IntakeLimits.MaxOpenBundlesPerClient"/>.</param>
    public async Task<IntakeReceiveStatus> ReceiveFileAsync(
        string collectionId, string? relativePath, string? expectedSha256, Stream content, long? declaredLength,
        string? client = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(content);
        if (!IsValidCollectionId(collectionId) || !IsSha256Hex(expectedSha256))
            return IntakeReceiveStatus.InvalidRequest;
        if (declaredLength is null)
            return IntakeReceiveStatus.LengthRequired;
        if (declaredLength < 0)
            return IntakeReceiveStatus.InvalidRequest;
        if (declaredLength > Limits.MaxFileBytes)
            return IntakeReceiveStatus.FileTooLarge;

        var id = collectionId;
        var stagingDir = StagingDir(id);
        if (!TryResolveUploadPath(stagingDir, relativePath, out var dest, out var key))
            return IntakeReceiveStatus.InvalidRequest;

        var reservation = TryReserve(id, key, declaredLength.Value, client ?? string.Empty, out var refusal);
        if (reservation is null)
            return refusal;

        // Receive into a uniquely-named temp file in a separate scratch dir (never inside the bundle staging
        // dir), verify size and hash, then atomically move it into place. Because temps live outside staging, an
        // interrupted, cancelled, or rejected upload can never leave an orphan that the integrity gate's
        // "undeclared file" check would later reject — only verified, complete files ever land in staging.
        Directory.CreateDirectory(_scratchDir);
        var temp = Path.Combine(_scratchDir, Guid.NewGuid().ToString("N") + ".part");
        try
        {
            // The body must arrive at the minimum average rate: a trickle would otherwise hold a request slot.
            long received;
            using (var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
            {
                deadline.CancelAfter(UploadDeadline(declaredLength.Value));
                try
                {
                    await using var fs = File.Create(temp);
                    received = await CopyBoundedAsync(content, fs, declaredLength.Value, deadline.Token);
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    return IntakeReceiveStatus.UploadTooSlow;
                }
            }

            if (received > declaredLength.Value)
                return IntakeReceiveStatus.FileTooLarge;
            if (received < declaredLength.Value)
                return IntakeReceiveStatus.HashMismatch; // truncated body

            var actual = await BundleLayout.Sha256Async(temp, cancellationToken);
            if (!string.Equals(actual, expectedSha256, StringComparison.OrdinalIgnoreCase))
                return IntakeReceiveStatus.HashMismatch;

            // Serialize the move-into-staging against CompleteAsync and the expiry sweep (same key) so a late file
            // cannot land in staging midway through finalize — which would either trip the integrity gate's
            // "undeclared file" check or be silently discarded when staging is deleted.
            using (await KeyedAsyncLock.AcquireAsync(stagingDir, cancellationToken))
            {
                Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                File.Move(temp, dest, overwrite: true);
                Commit(id, key, received, actual);
            }
            return IntakeReceiveStatus.Stored;
        }
        finally
        {
            Release(reservation);
            TryDeleteFile(temp); // no-op once moved into place; cleans up on rejection/cancellation/error
        }
    }

    /// <summary>Finalizes the staged set into the repository (integrity-gated) and clears staging on success.</summary>
    /// <exception cref="ArgumentException">The collection id is not a GUID.</exception>
    public async Task<BundleCompleteResponse> CompleteAsync(string collectionId, CancellationToken cancellationToken = default)
    {
        var id = RequireCollectionId(collectionId);
        var stagingDir = StagingDir(id);

        if (!Directory.Exists(stagingDir))
            return new BundleCompleteResponse { Issues = { "No staged files were received for this collection." } };

        // Hold the staging key across publish + cleanup so a concurrent ReceiveFileAsync (same key) cannot
        // mutate staging mid-finalize. The sink locks on its own destination key, not this one, so no deadlock.
        BundlePublishResult result;
        using (await KeyedAsyncLock.AcquireAsync(stagingDir, cancellationToken))
        {
            var refusal = await CheckCompletableAsync(id, stagingDir, cancellationToken);
            if (refusal is not null)
                return new BundleCompleteResponse { CollectionId = id, Issues = { refusal } };

            result = await _sink.PublishBundleAsync(stagingDir, null, cancellationToken);
            if (result.IsSuccess)
            {
                // Forget the collection only once its staging is really gone; otherwise its bytes would leave the
                // accounting while still on disk, and the sweep would never retry the delete.
                var deleted = TryDeleteDirectory(stagingDir);
                lock (_usageLock)
                {
                    if (deleted)
                        _staged.Remove(id);
                    else if (_staged.TryGetValue(id, out var bundle))
                        bundle.LastActivityUtc = DateTime.MinValue; // expire at the next sweep
                }
            }
        }

        return new BundleCompleteResponse
        {
            Status = result.Status.ToString(),
            DestinationPath = result.DestinationPath is null ? null : RepositoryRelative(result.DestinationPath),
            CollectionId = result.CollectionId,
            Hostname = result.Hostname,
            Issues = result.Issues.ToList()
        };
    }

    /// <summary>
    /// Discards collections staged but not uploaded to for <see cref="IntakeLimits.StagingExpiry"/>, and scratch
    /// files left by a crashed process. A collection with an upload in progress is never discarded.
    /// </summary>
    /// <returns>The collection ids discarded.</returns>
    public async Task<IReadOnlyList<string>> SweepExpiredStagingAsync(CancellationToken cancellationToken = default)
    {
        var now = _utcNow();
        List<string> candidates;
        lock (_usageLock)
        {
            candidates = _staged
                .Where(kv => kv.Value.InFlightFiles == 0 && now - kv.Value.LastActivityUtc > Limits.StagingExpiry)
                .Select(kv => kv.Key)
                .ToList();
        }

        var removed = new List<string>();
        foreach (var id in candidates)
        {
            var stagingDir = StagingDir(id);
            using (await KeyedAsyncLock.AcquireAsync(stagingDir, cancellationToken))
            {
                lock (_usageLock)
                {
                    // Re-check: an upload may have started since the candidates were picked.
                    if (!_staged.TryGetValue(id, out var bundle) || bundle.InFlightFiles > 0
                        || now - bundle.LastActivityUtc <= Limits.StagingExpiry)
                        continue;
                }
                if (!TryDeleteDirectory(stagingDir))
                    continue; // still on disk: keep accounting for it, retry at the next sweep
                lock (_usageLock)
                    _staged.Remove(id);
                removed.Add(id);
            }
        }

        if (Directory.Exists(_scratchDir))
        {
            foreach (var part in Directory.EnumerateFiles(_scratchDir, "*.part"))
            {
                if (now - File.GetLastWriteTimeUtc(part) > ScratchExpiry)
                    TryDeleteFile(part);
            }
        }

        return removed;
    }

    /// <summary>
    /// Resolves an uploaded file's bundle-relative path into staging. Only plain relative names pass: no rooted
    /// paths, "." or ".." segments, alternate data streams (':'), wildcard or control characters, Windows device
    /// names, or segments Windows would silently trim (trailing dot or space), within the length and depth limits.
    /// </summary>
    internal bool TryResolveUploadPath(string stagingDir, string? relativePath, out string fullPath, out string key)
    {
        fullPath = key = string.Empty;
        if (string.IsNullOrWhiteSpace(relativePath) || relativePath.Length > Limits.MaxRelativePathLength)
            return false;
        if (relativePath.Any(c => char.IsControl(c) || ForbiddenPathChars.Contains(c)))
            return false;
        if (Path.IsPathRooted(relativePath))
            return false;

        var segments = relativePath.Split('/', '\\');
        if (segments.Length > Limits.MaxPathDepth)
            return false;
        foreach (var segment in segments)
        {
            if (segment.Length == 0 || segment == "." || segment == "..")
                return false;
            if (segment.StartsWith(' ') || segment.EndsWith(' ') || segment.EndsWith('.'))
                return false;
            if (BundleLayout.IsReservedDeviceName(segment))
                return false;
        }

        fullPath = Path.GetFullPath(Path.Combine(stagingDir, string.Join(Path.DirectorySeparatorChar, segments)));
        if (!BundleLayout.IsWithinDirectory(fullPath, stagingDir))
            return false;
        key = BundleLayout.RelativeKey(stagingDir, fullPath);
        return true;
    }

    private static readonly char[] ForbiddenPathChars = { ':', '*', '?', '"', '<', '>', '|' };

    private TimeSpan UploadDeadline(long bytes)
    {
        var seconds = Limits.UploadGracePeriod.TotalSeconds + (double)bytes / Limits.MinUploadBytesPerSecond;
        return TimeSpan.FromSeconds(Math.Min(seconds, int.MaxValue / 1000.0)); // CancelAfter's limit (~24.8 days)
    }

    private Reservation? TryReserve(string id, string key, long bytes, string client, out IntakeReceiveStatus refusal)
    {
        lock (_usageLock)
        {
            refusal = IntakeReceiveStatus.Stored;
            if (!_staged.TryGetValue(id, out var bundle))
            {
                if (_staged.Count >= Limits.MaxOpenBundles
                    || _staged.Values.Count(b => string.Equals(b.Owner, client, StringComparison.OrdinalIgnoreCase)) >= Limits.MaxOpenBundlesPerClient)
                {
                    refusal = IntakeReceiveStatus.TooManyOpenBundles;
                    return null;
                }
                bundle = new StagedBundle(_utcNow()) { Owner = client };
                _staged[id] = bundle;
            }

            // Replacing a staged file frees its old size; a new path adds one file.
            var replaced = bundle.Files.TryGetValue(key, out var existing);
            var newFiles = replaced ? 0 : 1;
            var free = _freeSpace(_intakeWork);

            if (bundle.CommittedBytes - (existing?.Size ?? 0) + bundle.InFlightBytes + bytes > Limits.MaxBundleBytes)
                refusal = IntakeReceiveStatus.BundleTooLarge;
            else if (bundle.Files.Count + bundle.InFlightFiles + newFiles > Limits.MaxFilesPerBundle)
                refusal = IntakeReceiveStatus.TooManyFiles;
            else if (free is { } freeBytes && freeBytes - _inFlightBytes - bytes < Limits.MinFreeDiskBytes)
                refusal = IntakeReceiveStatus.InsufficientStorage;

            if (refusal != IntakeReceiveStatus.Stored)
            {
                DropIfEmpty(id, bundle);
                return null;
            }

            bundle.InFlightBytes += bytes;
            bundle.InFlightFiles++;
            bundle.LastActivityUtc = _utcNow();
            _inFlightBytes += bytes;
            return new Reservation(id, bundle, bytes);
        }
    }

    private void Release(Reservation reservation)
    {
        lock (_usageLock)
        {
            reservation.Bundle.InFlightBytes -= reservation.Bytes;
            reservation.Bundle.InFlightFiles--;
            _inFlightBytes -= reservation.Bytes;
            DropIfEmpty(reservation.Id, reservation.Bundle);
        }
    }

    private void Commit(string id, string key, long size, string sha256)
    {
        lock (_usageLock)
        {
            // The bundle may have been completed or swept while this file was in flight; it is on disk again now,
            // so track it (and let the sweep expire it) rather than lose sight of it.
            if (!_staged.TryGetValue(id, out var bundle))
            {
                bundle = new StagedBundle(_utcNow());
                _staged[id] = bundle;
            }
            if (bundle.Files.TryGetValue(key, out var old))
                bundle.CommittedBytes -= old.Size;
            bundle.Files[key] = new StagedFile(size, sha256);
            bundle.CommittedBytes += size;
            bundle.LastActivityUtc = _utcNow();
        }
    }

    private void DropIfEmpty(string id, StagedBundle bundle)
    {
        if (bundle.Files.Count == 0 && bundle.InFlightFiles == 0
            && _staged.TryGetValue(id, out var current) && ReferenceEquals(current, bundle))
        {
            _staged.Remove(id);
        }
    }

    /// <summary>Rebuilds the staging accounting from disk, so limits and expiry also cover what a previous run left.</summary>
    private void LoadExistingStaging()
    {
        if (!Directory.Exists(_intakeWork))
            return;

        foreach (var dir in Directory.GetDirectories(_intakeWork))
        {
            var id = Path.GetFileName(dir);
            if (!IsValidCollectionId(id))
                continue; // .tmp, the audit log folder, or anything else that is not a collection

            var bundle = new StagedBundle(Directory.GetLastWriteTimeUtc(dir));
            foreach (var file in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
            {
                var info = new FileInfo(file);
                bundle.Files[BundleLayout.RelativeKey(dir, file)] = new StagedFile(info.Length, sha256: null);
                bundle.CommittedBytes += info.Length;
                if (info.LastWriteTimeUtc > bundle.LastActivityUtc)
                    bundle.LastActivityUtc = info.LastWriteTimeUtc;
            }
            _staged[id] = bundle;
        }
    }

    private static async Task<long> CopyBoundedAsync(Stream source, Stream destination, long limit, CancellationToken cancellationToken)
    {
        // Stops as soon as one byte more than declared arrives, so an oversized body never fills the disk.
        var buffer = new byte[CopyBufferBytes];
        long total = 0;
        while (true)
        {
            var read = await source.ReadAsync(buffer, cancellationToken);
            if (read == 0)
                return total;
            total += read;
            if (total > limit)
                return total;
            await destination.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
        }
    }

    private static bool IsSha256Hex(string? value) =>
        value is { Length: 64 } && value.All(Uri.IsHexDigit);

    private static string RequireCollectionId(string collectionId) =>
        IsValidCollectionId(collectionId)
            ? collectionId
            : throw new ArgumentException("The collection id must be a GUID.", nameof(collectionId));

    private static long? ProbeFreeSpace(string directory)
    {
        try
        {
            var root = Path.GetPathRoot(Path.GetFullPath(directory));
            return string.IsNullOrEmpty(root) ? null : new DriveInfo(root).AvailableFreeSpace;
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException)
        {
            return null; // e.g. a UNC repository: DriveInfo cannot measure it, so the free-space limit is not applied
        }
    }

    private string StagingDir(string collectionId) => Path.Combine(_intakeWork, collectionId);

    private string? FindPublished(string collectionId)
    {
        if (!Directory.Exists(_repositoryRoot))
            return null;

        // Repository layout is <repo>/<host>/<collectionId>. Search across hosts for this collectionId,
        // skipping dot-prefixed control dirs (e.g. the .intake staging area).
        foreach (var hostDir in Directory.GetDirectories(_repositoryRoot))
        {
            if (Path.GetFileName(hostDir).StartsWith('.'))
                continue;

            var candidate = Path.Combine(hostDir, collectionId);
            if (Directory.Exists(candidate))
                return candidate;
        }

        return null;
    }

    private static void TryDeleteFile(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { /* best effort */ }
    }

    private static bool TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
                Directory.Delete(path, recursive: true);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>
    /// Why the staged set must not be finalized, or null. The manifest must name the collection it was uploaded
    /// under: otherwise a client could stage a bundle under one id whose manifest claims another collection's id,
    /// and the repository would then report that other collection as already present. Finalizing copies the whole
    /// set, so the free-disk reserve must also hold for that copy.
    /// </summary>
    private async Task<string?> CheckCompletableAsync(string id, string stagingDir, CancellationToken cancellationToken)
    {
        string? manifestId;
        try
        {
            (manifestId, _) = await BundleLayout.ReadIdentityAsync(stagingDir, cancellationToken);
        }
        catch (Exception ex) when (ex is System.Text.Json.JsonException or IOException)
        {
            return "The staged manifest.json cannot be read.";
        }
        if (!string.Equals(manifestId, id, StringComparison.OrdinalIgnoreCase))
            return "The collectionId in manifest.json does not match the collection it was uploaded under.";

        long bytes;
        long inFlight;
        lock (_usageLock)
        {
            bytes = _staged.TryGetValue(id, out var bundle) ? bundle.CommittedBytes : 0;
            inFlight = _inFlightBytes;
        }
        if (_freeSpace(_repositoryRoot) is { } free && free - inFlight - bytes < Limits.MinFreeDiskBytes)
            return "The intake does not have enough free disk space to finalize this collection.";
        return null;
    }

    /// <summary>
    /// Whether a published bundle verifies. The result is cached against the folder's file count, total size and
    /// newest write time, so repeated status requests do not re-hash a large bundle each time.
    /// </summary>
    private async Task<bool> IsVerifiedAsync(string publishedDir, CancellationToken cancellationToken)
    {
        var signature = FolderSignature(publishedDir);
        lock (_usageLock)
        {
            if (_verifiedPublished.TryGetValue(publishedDir, out var cached) && cached == signature)
                return true;
        }

        var verify = await SnapshotIntegrityVerifier.VerifyFolderAsync(publishedDir, cancellationToken);
        if (verify.Status != SnapshotIntegrityStatus.Verified)
            return false;
        lock (_usageLock)
        {
            if (_verifiedPublished.Count >= MaxVerifiedCacheEntries)
                _verifiedPublished.Clear();
            _verifiedPublished[publishedDir] = signature;
        }
        return true;
    }

    private const int MaxVerifiedCacheEntries = 10_000;
    private readonly Dictionary<string, string> _verifiedPublished = new(StringComparer.OrdinalIgnoreCase);

    private static string FolderSignature(string dir)
    {
        long count = 0, bytes = 0, newest = 0;
        foreach (var file in new DirectoryInfo(dir).EnumerateFiles("*", SearchOption.AllDirectories))
        {
            count++;
            bytes += file.Length;
            newest = Math.Max(newest, file.LastWriteTimeUtc.Ticks);
        }
        return $"{count}:{bytes}:{newest}";
    }

    /// <summary>A repository path as clients see it: relative to the repository root, never the server's absolute path.</summary>
    private string RepositoryRelative(string path) =>
        Path.GetRelativePath(_repositoryRoot, path).Replace(Path.DirectorySeparatorChar, '/');

    private sealed class StagedBundle
    {
        public StagedBundle(DateTime lastActivityUtc) => LastActivityUtc = lastActivityUtc;

        public Dictionary<string, StagedFile> Files { get; } = new(StringComparer.OrdinalIgnoreCase);
        /// <summary>Address of the client that opened the collection ("" for one reloaded from disk).</summary>
        public string Owner { get; init; } = string.Empty;
        public long CommittedBytes { get; set; }
        public long InFlightBytes { get; set; }
        public int InFlightFiles { get; set; }
        public DateTime LastActivityUtc { get; set; }
    }

    private sealed class StagedFile
    {
        public StagedFile(long size, string? sha256)
        {
            Size = size;
            Sha256 = sha256;
        }

        public long Size { get; }
        public string? Sha256 { get; set; }
    }

    private sealed record Reservation(string Id, StagedBundle Bundle, long Bytes);
}
