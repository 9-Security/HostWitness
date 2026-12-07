namespace WinDFIR.Core.Repository;

/// <summary>
/// Storage limits the evidence intake enforces on what clients may stage. They keep a misbehaving or hostile
/// client (a stolen token, a runaway script) from filling the case repository's disk or exhausting its staging
/// area; a legitimate snapshot bundle stays far below every default.
/// </summary>
public sealed record IntakeLimits
{
    /// <summary>Largest single file accepted (default 8 GiB: a raw $MFT or a large event log fits).</summary>
    public long MaxFileBytes { get; init; } = 8L * 1024 * 1024 * 1024;

    /// <summary>Largest total size staged for one collection (default 64 GiB).</summary>
    public long MaxBundleBytes { get; init; } = 64L * 1024 * 1024 * 1024;

    /// <summary>Most files staged for one collection (default 20,000).</summary>
    public int MaxFilesPerBundle { get; init; } = 20_000;

    /// <summary>Most collections staged but not yet completed at once (default 100).</summary>
    public int MaxOpenBundles { get; init; } = 100;

    /// <summary>
    /// Most collections one client address may have open at once (default 25), so one client cannot take every
    /// slot of <see cref="MaxOpenBundles"/>. Clients behind one NAT or proxy share it.
    /// </summary>
    public int MaxOpenBundlesPerClient { get; init; } = 25;

    /// <summary>
    /// Slowest average upload rate accepted, after <see cref="UploadGracePeriod"/> (default 16 KiB/s). A client
    /// sending a byte now and then would otherwise hold a request slot indefinitely (HTTP.sys's body timeout only
    /// fires when no data arrives at all).
    /// </summary>
    public long MinUploadBytesPerSecond { get; init; } = 16 * 1024;

    /// <summary>Time every upload is given before the minimum rate applies (default 5 minutes).</summary>
    public TimeSpan UploadGracePeriod { get; init; } = TimeSpan.FromMinutes(5);

    /// <summary>Uploads are refused when they would leave less than this free on the staging volume (default 2 GiB).</summary>
    public long MinFreeDiskBytes { get; init; } = 2L * 1024 * 1024 * 1024;

    /// <summary>Longest bundle-relative file path accepted, in characters (default 240).</summary>
    public int MaxRelativePathLength { get; init; } = 240;

    /// <summary>Deepest bundle-relative path accepted, in segments (default 16).</summary>
    public int MaxPathDepth { get; init; } = 16;

    /// <summary>A collection staged but not completed is discarded after this long without uploads (default 7 days).</summary>
    public TimeSpan StagingExpiry { get; init; } = TimeSpan.FromDays(7);

    /// <summary>Throws if a limit is not positive.</summary>
    public void Validate()
    {
        if (MaxFileBytes <= 0) throw new ArgumentOutOfRangeException(nameof(MaxFileBytes), "Must be positive.");
        if (MaxBundleBytes <= 0) throw new ArgumentOutOfRangeException(nameof(MaxBundleBytes), "Must be positive.");
        if (MaxFilesPerBundle <= 0) throw new ArgumentOutOfRangeException(nameof(MaxFilesPerBundle), "Must be positive.");
        if (MaxOpenBundles <= 0) throw new ArgumentOutOfRangeException(nameof(MaxOpenBundles), "Must be positive.");
        if (MaxOpenBundlesPerClient <= 0) throw new ArgumentOutOfRangeException(nameof(MaxOpenBundlesPerClient), "Must be positive.");
        if (MinUploadBytesPerSecond <= 0) throw new ArgumentOutOfRangeException(nameof(MinUploadBytesPerSecond), "Must be positive.");
        if (UploadGracePeriod <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(UploadGracePeriod), "Must be positive.");
        if (MinFreeDiskBytes < 0) throw new ArgumentOutOfRangeException(nameof(MinFreeDiskBytes), "Must not be negative.");
        if (MaxRelativePathLength <= 0) throw new ArgumentOutOfRangeException(nameof(MaxRelativePathLength), "Must be positive.");
        if (MaxPathDepth <= 0) throw new ArgumentOutOfRangeException(nameof(MaxPathDepth), "Must be positive.");
        if (StagingExpiry <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(StagingExpiry), "Must be positive.");
    }
}

/// <summary>What happened to one uploaded file; the HTTP front maps each to a status code.</summary>
public enum IntakeReceiveStatus
{
    /// <summary>Hash verified and stored in staging.</summary>
    Stored,
    /// <summary>Malformed collectionId or file path (traversal, alternate data stream, reserved name, too long).</summary>
    InvalidRequest,
    /// <summary>The request did not say how large the file is.</summary>
    LengthRequired,
    /// <summary>The received bytes do not match the declared SHA-256, or not as many arrived as declared.</summary>
    HashMismatch,
    /// <summary>The file is larger than <see cref="IntakeLimits.MaxFileBytes"/>, or more bytes arrived than declared.</summary>
    FileTooLarge,
    /// <summary>Storing it would take the collection past <see cref="IntakeLimits.MaxBundleBytes"/>.</summary>
    BundleTooLarge,
    /// <summary>Storing it would take the collection past <see cref="IntakeLimits.MaxFilesPerBundle"/>.</summary>
    TooManyFiles,
    /// <summary>A new collection would exceed <see cref="IntakeLimits.MaxOpenBundles"/> or <see cref="IntakeLimits.MaxOpenBundlesPerClient"/>.</summary>
    TooManyOpenBundles,
    /// <summary>The body arrived slower than <see cref="IntakeLimits.MinUploadBytesPerSecond"/>; nothing was stored.</summary>
    UploadTooSlow,
    /// <summary>Storing it would leave less than <see cref="IntakeLimits.MinFreeDiskBytes"/> free.</summary>
    InsufficientStorage
}
