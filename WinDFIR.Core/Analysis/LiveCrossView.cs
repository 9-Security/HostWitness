using System.Globalization;
using WinDFIR.Core.Entities;

namespace WinDFIR.Core.Analysis;

/// <summary>A process found by opening its PID directly, not through the process list.</summary>
public sealed record ProbedProcess(int Pid, long CreateTime, string ImagePath);

/// <summary>A listed process with the image path Windows reports for it, and whether that file is gone from disk.</summary>
public sealed record ProcessImage(int Pid, long CreateTime, string ImagePath, bool MissingOnDisk);

/// <summary>
/// A TCP or UDP endpoint with the PID the connection table says owns it. <paramref name="TcpState"/> is the
/// MIB_TCP_STATE value (0 for UDP).
/// </summary>
public sealed record OwnedConnection(string Protocol, string Endpoints, int Pid, int TcpState = 0);

/// <summary>One look at the running system through several independent paths.</summary>
public sealed class LiveViewSnapshot
{
    /// <summary>PIDs in the process list (NtQuerySystemInformation).</summary>
    public required IReadOnlySet<int> ListedPids { get; init; }

    /// <summary>Processes that are running when their PID is opened directly (exit code still active).</summary>
    public IReadOnlyList<ProbedProcess> RunningByPid { get; init; } = Array.Empty<ProbedProcess>();

    public IReadOnlyList<ProcessImage> Images { get; init; } = Array.Empty<ProcessImage>();

    public IReadOnlyList<OwnedConnection> Connections { get; init; } = Array.Empty<OwnedConnection>();
}

/// <summary>A discrepancy between two live views of the same running system.</summary>
/// <param name="CreateTime">The process's creation FILETIME when the finding is about a process that opened; 0 otherwise.</param>
/// <param name="ImagePath">The process's executable when known; empty for connection findings.</param>
public sealed record LiveCrossViewFinding(string Kind, int Pid, string Identity, string Display, string Detail, long CreateTime = 0,
    string ImagePath = "");

/// <summary>
/// Compares what the running system reports through independent paths: the process list against processes opened by
/// PID, a process's image path against the file system, and the connection table's owners against the process list.
/// A finding is reported only when two looks taken some time apart both show it, so a process that starts or exits
/// between the reads is not reported. These are tripwires: a kernel implant can lie to every user-mode path, and
/// benign causes exist (see each kind's detail).
/// </summary>
public static class LiveCrossView
{
    public const string HiddenFromProcessList = "HiddenFromProcessList";
    public const string ImageMissingOnDisk = "ImageMissingOnDisk";
    public const string ImageInAlternateStream = "ImageInAlternateStream";
    public const string ConnectionOwnerNotListed = "ConnectionOwnerNotListed";
    public const string AnalyzerName = "LiveCrossView";

    /// <summary>PID 0 (Idle) and 4 (System) are not ordinary processes and own kernel connections.</summary>
    private const int FirstOrdinaryPid = 8;

    /// <summary>The discrepancies in one look.</summary>
    public static List<LiveCrossViewFinding> Findings(LiveViewSnapshot view)
    {
        var findings = new List<LiveCrossViewFinding>();
        foreach (var p in view.RunningByPid.Where(p => p.Pid >= FirstOrdinaryPid && !view.ListedPids.Contains(p.Pid)))
        {
            findings.Add(new LiveCrossViewFinding(HiddenFromProcessList, p.Pid, Time(p.CreateTime), Name(p.ImagePath, p.Pid),
                "This process is running and opens by its PID, but the process list does not show it. Removing a process "
                + "from that list is a rootkit technique. Investigate it, for example with a memory image.", p.CreateTime, p.ImagePath));
        }
        foreach (var image in view.Images.Where(i => i.Pid >= FirstOrdinaryPid))
        {
            if (ImageFinding(image) is { } finding)
                findings.Add(finding);
        }
        foreach (var c in view.Connections.Where(c => c.Pid >= FirstOrdinaryPid && OwnerMustBeRunning(c) && !view.ListedPids.Contains(c.Pid)))
        {
            findings.Add(new LiveCrossViewFinding(ConnectionOwnerNotListed, c.Pid, c.Protocol + "|" + c.Endpoints,
                $"{c.Protocol} {c.Endpoints} (PID {c.Pid})",
                "The connection table says this PID owns the connection, but the process list does not show the PID. "
                + "A hidden process can cause this. Check whether the PID opens directly and what it is."));
        }
        return findings;
    }

    /// <summary>The findings that both looks show for the same process (same PID and start time) or connection.</summary>
    public static List<LiveCrossViewFinding> Confirmed(LiveViewSnapshot first, LiveViewSnapshot second)
    {
        var again = Findings(second).Select(Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return Findings(first).Where(f => again.Contains(Key(f))).ToList();
    }

    /// <summary>The timeline event for a confirmed finding.</summary>
    public static ActivityEvent ToEvent(LiveCrossViewFinding finding, DateTime observedUtc)
    {
        var category = finding.Kind == ConnectionOwnerNotListed ? "Network" : "Process";
        var display = TextSanitizer.ForDisplay(finding.Display, 1024);
        return new ActivityEvent
        {
            Category = "Anomaly",
            Action = "CrossSource",
            Timestamp = observedUtc,
            Evidence = new List<EvidenceRef> { new("CrossSourceAnalysis", $"{finding.Kind}:{finding.Pid}", null, observedUtc) },
            Summary = $"[{finding.Kind}] {display}. Investigate.",
            Fields = new Dictionary<string, object>
            {
                ["AnomalyKind"] = finding.Kind,
                ["AnomalyCategory"] = category,
                ["ProcessId"] = finding.Pid,
                ["Display"] = finding.Display,
                ["Analyzer"] = AnalyzerName,
                ["Detail"] = finding.Detail
            }.WithProcess(finding.CreateTime, finding.ImagePath),
            Confidence = finding.Kind == HiddenFromProcessList ? "Medium" : "Low"
        };
    }

    private static LiveCrossViewFinding? ImageFinding(ProcessImage image)
    {
        var identity = Time(image.CreateTime) + "|" + image.ImagePath;
        var name = Name(image.ImagePath, image.Pid);
        if (IsPendingDelete(image.ImagePath))
        {
            return new LiveCrossViewFinding(ImageMissingOnDisk, image.Pid, identity, name,
                "This process's executable was deleted while it runs: Windows keeps the file under $Extend\\$Deleted until "
                + "the process exits, and it may still be readable there now. Self-deleting malware does this. Dump the process "
                + "memory, and copy the file while it is still there.", image.CreateTime, image.ImagePath);
        }
        if (image.MissingOnDisk)
        {
            return new LiveCrossViewFinding(ImageMissingOnDisk, image.Pid, identity, name,
                "This process is running, but its executable is no longer on disk. Malware often deletes its file after "
                + "starting; an updater that replaced its own files, or a removed drive, can do the same. Dump the process "
                + "memory to keep a copy.", image.CreateTime, image.ImagePath);
        }
        if (IsAlternateStream(image.ImagePath))
        {
            return new LiveCrossViewFinding(ImageInAlternateStream, image.Pid, identity, name,
                "This process runs from an alternate data stream (a hidden stream attached to another file), a known way to "
                + "hide a program. Legitimate software does not do this.", image.CreateTime, image.ImagePath);
        }
        return null;
    }

    /// <summary>Field holding the process creation time (UTC, round-trip format) when the finding has one.</summary>
    public const string FieldProcessCreateTime = "ProcessCreateTimeUtc";

    private static Dictionary<string, object> WithProcess(this Dictionary<string, object> fields, long createTime, string imagePath)
    {
        if (createTime > 0)
            fields[FieldProcessCreateTime] = DateTime.FromFileTimeUtc(createTime).ToString("O", CultureInfo.InvariantCulture);
        if (!string.IsNullOrEmpty(imagePath))
            fields["ImagePath"] = imagePath;
        return fields;
    }

    /// <summary>Where NTFS keeps a file deleted with POSIX semantics while it is still open or mapped.</summary>
    internal static bool IsPendingDelete(string path) =>
        path.Length > 3 && path[1] == ':' && path.AsSpan(2).StartsWith(@"\$Extend\$Deleted\", StringComparison.OrdinalIgnoreCase);

    /// <summary>A path naming a stream of a file (<c>C:\dir\file.txt:payload.exe</c>).</summary>
    internal static bool IsAlternateStream(string path) =>
        path.Length > 3 && path[1] == ':' && path.IndexOf(':', 2) >= 0;

    /// <summary>
    /// TCP rows whose state needs a running owner: LISTEN, SYN_SENT, SYN_RCVD, ESTABLISHED and CLOSE_WAIT. After the
    /// owner closes the socket and exits, a row in FIN_WAIT, CLOSING, LAST_ACK or TIME_WAIT keeps the old PID until
    /// the connection finishes closing. UDP rows have no such states.
    /// </summary>
    internal static bool OwnerMustBeRunning(OwnedConnection c) =>
        !c.Protocol.Equals("TCP", StringComparison.OrdinalIgnoreCase) || c.TcpState is 2 or 3 or 4 or 5 or 8;

    private static string Key(LiveCrossViewFinding f) => $"{f.Kind}|{f.Pid}|{f.Identity}";

    private static string Time(long createTime) => createTime.ToString(CultureInfo.InvariantCulture);

    private static string Name(string imagePath, int pid) =>
        string.IsNullOrWhiteSpace(imagePath) ? $"PID {pid}" : $"{imagePath} (PID {pid})";
}
