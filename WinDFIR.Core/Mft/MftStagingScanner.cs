namespace WinDFIR.Core.Mft;

/// <summary>What a staged file is, by extension.</summary>
public enum MftStagingKind
{
    Executable,
    Script
}

/// <summary>An executable or script found in a staging folder: the MFT record, its path from the volume root, and the folder kind.</summary>
public sealed record MftStagingFile(MftEntry Entry, string RootRelativePath, MftStagingKind Kind, string StagingArea);

/// <summary>Outcome of one scan: the files kept (newest first) and the counts an analyst needs to judge coverage.</summary>
public sealed record MftStagingScanResult(
    IReadOnlyList<MftStagingFile> Files,
    long RecordsParsed,
    long Candidates,
    long Matched,
    long UnresolvedDeletedCandidates,
    long CandidatesDropped = 0,
    long FoldersDropped = 0)
{
    /// <summary>More files matched than were kept (the oldest were dropped).</summary>
    public bool Truncated => Matched > Files.Count;

    /// <summary>The volume held more executables/scripts or folders than the scan holds in memory; the excess was not examined.</summary>
    public bool CandidateCapReached => CandidatesDropped > 0 || FoldersDropped > 0;
}

/// <summary>
/// Finds executables and scripts in the folders where droppers and operators usually stage them (Temp, Downloads,
/// Desktop, Users\Public, Recycle Bin, PerfLogs, Windows\Tasks and Windows\Debug), in one pass over an MFT.
/// Only folder records and files with a matching extension are held, so a multi-gigabyte $MFT can be streamed.
/// <para>
/// A path is resolved only when every parent's sequence number matches the reference, so a deleted file whose folder
/// record was reused is never placed in the wrong folder; such files are counted, not guessed.
/// </para>
/// </summary>
public static class MftStagingScanner
{
    public const int DefaultMaxFiles = 50_000;

    /// <summary>Executables/scripts held for path resolution (a real system volume has a few hundred thousand).</summary>
    public const int MaxCandidates = 4_000_000;

    /// <summary>Folders held for path resolution (a real system volume has under a million).</summary>
    public const int MaxFolders = 8_000_000;

    /// <summary>Longest path kept; a longer one keeps its end (the file name) behind a leading "…".</summary>
    public const int MaxPathLength = 4096;

    private const long RootRecord = 5;
    private const int MaxDepth = 256;

    private static readonly HashSet<string> ExecutableExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".exe", ".dll", ".sys", ".scr", ".com", ".cpl", ".ocx", ".msi"
    };

    private static readonly HashSet<string> ScriptExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".ps1", ".psm1", ".bat", ".cmd", ".vbs", ".vbe", ".js", ".jse", ".wsf", ".hta", ".jar", ".lnk"
    };

    private static readonly HashSet<string> UserStagingFolders = new(StringComparer.OrdinalIgnoreCase) { "Downloads", "Desktop" };
    private static readonly HashSet<string> WindowsStagingFolders = new(StringComparer.OrdinalIgnoreCase) { "Temp", "Tasks", "Debug" };
    private static readonly HashSet<string> RootStagingFolders = new(StringComparer.OrdinalIgnoreCase) { "PerfLogs", "$Recycle.Bin", "Temp", "Tmp" };

    private readonly record struct FolderNode(string Name, long Parent, int? ParentSequence, int Sequence, bool InUse);

    /// <summary>The kind of file by extension, or null when it is neither an executable nor a script.</summary>
    public static MftStagingKind? Classify(string fileName)
    {
        var extension = Path.GetExtension(fileName);
        if (ExecutableExtensions.Contains(extension))
            return MftStagingKind.Executable;
        if (ScriptExtensions.Contains(extension))
            return MftStagingKind.Script;
        return null;
    }

    /// <summary>
    /// The staging folder a file sits under, given its path segments from the volume root (last segment = file name),
    /// or null when it is not in one.
    /// </summary>
    public static string? StagingArea(IReadOnlyList<string> segments)
    {
        string? Folder(int index) => index < segments.Count - 1 ? segments[index] : null;
        bool Is(int index, string name) => string.Equals(Folder(index), name, StringComparison.OrdinalIgnoreCase);

        if (Is(0, "Users"))
        {
            if (Is(1, "Public"))
                return @"Users\Public";
            if (Folder(1) is not null && Folder(2) is { } userFolder && UserStagingFolders.Contains(userFolder))
                return @"Users\*\" + userFolder;
            if (Folder(1) is not null && Is(2, "AppData") && Is(3, "Local") && Is(4, "Temp"))
                return @"Users\*\AppData\Local\Temp";
            return null;
        }
        if (Is(0, "Windows"))
            return Folder(1) is { } windowsFolder && WindowsStagingFolders.Contains(windowsFolder) ? @"Windows\" + windowsFolder : null;
        return Folder(0) is { } rootFolder && RootStagingFolders.Contains(rootFolder) ? rootFolder : null;
    }

    /// <summary>
    /// Scans parsed MFT records; keeps the newest <paramref name="maxFiles"/> matches, newest by $FILE_NAME time
    /// (which a user cannot set the way they can set $STANDARD_INFORMATION times), so decoys with forged future
    /// times cannot push real files out of the kept set.
    /// </summary>
    public static MftStagingScanResult Scan(IEnumerable<MftEntry> entries, int maxFiles = DefaultMaxFiles, CancellationToken cancellationToken = default)
    {
        if (maxFiles < 0)
            throw new ArgumentOutOfRangeException(nameof(maxFiles));

        var folders = new Dictionary<long, FolderNode>();
        var candidates = new List<(MftEntry Entry, MftStagingKind Kind)>();
        long parsed = 0, candidatesDropped = 0, foldersDropped = 0;
        foreach (var entry in entries)
        {
            if ((++parsed & 0xFFF) == 0)
                cancellationToken.ThrowIfCancellationRequested();
            if (entry.IsDirectory)
            {
                if (folders.Count < MaxFolders || folders.ContainsKey(entry.RecordIndex))
                    folders[entry.RecordIndex] = new FolderNode(entry.FileName, entry.ParentRecordIndex ?? -1,
                        entry.ParentSequenceNumber, entry.SequenceNumber, entry.IsInUse);
                else
                    foldersDropped++;
            }
            else if (Classify(entry.FileName) is { } kind)
            {
                if (candidates.Count < MaxCandidates)
                    candidates.Add((entry, kind));
                else
                    candidatesDropped++;
            }
        }
        cancellationToken.ThrowIfCancellationRequested();

        // Only the kept files get a path string; the heap holds at most maxFiles (min-heap on the ordering time).
        var kept = new PriorityQueue<(MftEntry Entry, MftStagingKind Kind, string Area, List<string> Segments), DateTime>();
        long matched = 0, unresolvedDeleted = 0;
        foreach (var (entry, kind) in candidates)
        {
            if (!TryResolveSegments(entry, folders, out var segments))
            {
                if (!entry.IsInUse)
                    unresolvedDeleted++;
                continue;
            }
            if (StagingArea(segments) is not { } area)
                continue;
            matched++;
            var time = OrderingTime(entry);
            if (kept.Count < maxFiles)
                kept.Enqueue((entry, kind, area, segments), time);
            else if (maxFiles > 0 && kept.TryPeek(out _, out var oldest) && time > oldest)
                kept.EnqueueDequeue((entry, kind, area, segments), time);
        }

        var files = new List<MftStagingFile>(kept.Count);
        while (kept.TryDequeue(out var item, out _))
            files.Add(new MftStagingFile(item.Entry, JoinPath(item.Segments), item.Kind, item.Area));
        files.Reverse(); // newest first
        return new MftStagingScanResult(files, parsed, candidates.Count + candidatesDropped, matched, unresolvedDeleted,
            candidatesDropped, foldersDropped);
    }

    /// <summary>The newest of a record's creation and modification times, used to keep the most recent files under a cap.</summary>
    public static DateTime NewestTime(MftEntry entry)
    {
        var newest = DateTime.MinValue;
        foreach (var time in new[] { entry.CreatedUtc, entry.ModifiedUtc, entry.CreatedUtcFn, entry.ModifiedUtcFn })
        {
            if (time is { } t && t > newest)
                newest = t;
        }
        return newest;
    }

    /// <summary>$FILE_NAME times when present (kernel-maintained), otherwise the $STANDARD_INFORMATION ones.</summary>
    private static DateTime OrderingTime(MftEntry entry)
    {
        var fn = Max(entry.CreatedUtcFn, entry.ModifiedUtcFn);
        return fn != DateTime.MinValue ? fn : Max(entry.CreatedUtc, entry.ModifiedUtc);

        static DateTime Max(DateTime? a, DateTime? b) =>
            (a ?? DateTime.MinValue) > (b ?? DateTime.MinValue) ? a ?? DateTime.MinValue : b ?? DateTime.MinValue;
    }

    private static string JoinPath(List<string> segments)
    {
        var path = string.Join('\\', segments);
        if (path.Length <= MaxPathLength)
            return path;
        var tail = path[^(MaxPathLength - 2)..];
        var cut = tail.IndexOf('\\');
        return "…\\" + (cut >= 0 ? tail[(cut + 1)..] : tail);
    }

    private static bool TryResolveSegments(MftEntry entry, Dictionary<long, FolderNode> folders, out List<string> segments)
    {
        segments = new List<string> { entry.FileName };
        var parent = entry.ParentRecordIndex ?? -1;
        var expected = entry.ParentSequenceNumber;
        for (var depth = 0; depth < MaxDepth; depth++)
        {
            if (parent == RootRecord)
                return true;
            if (!folders.TryGetValue(parent, out var folder) || !SequenceMatches(folder, expected))
                return false;
            segments.Insert(0, folder.Name);
            parent = folder.Parent;
            expected = folder.ParentSequence;
        }
        return false;
    }

    /// <summary>
    /// The folder record is the one the reference meant. NTFS bumps a record's sequence number when it is freed, so a
    /// deleted folder may be one ahead of what its (also deleted) children recorded.
    /// </summary>
    private static bool SequenceMatches(FolderNode folder, int? expected) =>
        expected is not { } seq || seq == 0 || folder.Sequence == seq || (!folder.InUse && folder.Sequence == seq + 1);
}
