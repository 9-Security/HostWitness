using System.Globalization;
using WinDFIR.Core.Detection.Sigma;
using WinDFIR.Core.Entities;

namespace WinDFIR.Core.Detection.Hunts;

/// <summary>
/// Download-then-execute: a downloaded file (browser history, Mark of the Web, Sysmon 15 — see
/// <see cref="DownloadEvidence"/>) that later runs (Prefetch, BAM, process start), either from
/// the path it was saved to, or — for a downloaded archive — from inside it: Explorer runs a program opened in a
/// zip from <c>%TEMP%\Temp1_&lt;archive&gt;\</c>, and "Extract All" / 7-Zip "extract to folder" put it in
/// <c>&lt;download folder&gt;\&lt;archive name&gt;\</c>. One detection per download, at the first execution after
/// it; a file downloaded again starts a new window, so each execution goes to the latest download before it.
/// </summary>
public static class DownloadExecutionHunt
{
    public const string RuleId = "hostwitness-hunt-download-then-execute";
    public const string Title = "Downloaded file executed";
    public const string ArchiveRuleId = "hostwitness-hunt-download-archive-then-execute";
    public const string ArchiveTitle = "Program from a downloaded archive executed";

    private static readonly HashSet<string> ArchiveExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".zip", ".7z", ".rar", ".tar", ".tgz", ".gz", ".cab"
    };

    /// <summary>Executed within this delay of the download: high; within <see cref="MediumWithin"/>: medium; later: low.</summary>
    public static readonly TimeSpan HighWithin = TimeSpan.FromHours(1);
    public static readonly TimeSpan MediumWithin = TimeSpan.FromDays(7);

    private const string Tags = "attack.execution, attack.t1204.002, attack.command-and-control, attack.t1105";
    private const string Description =
        "A file downloaded from the internet (browser history, Mark of the Web or Sysmon 15) was executed. Initial access often looks like " +
        "this: a user runs a lure (installer, archive payload, fake update) right after downloading it.";
    private const string FalsePositives =
        "Software the user installed or updated on purpose; developer tools run from the Downloads folder; programs " +
        "from installers or archives that keep the Mark of the Web.";

    /// <summary>Folder depth indexed per execution path when looking for archive extract folders.</summary>
    private const int MaxIndexedDepth = 32;

    /// <remarks>
    /// Linear in the number of events: executions are grouped by path, archive matches are dictionary lookups on
    /// the distinct execution paths (by <c>Temp1_</c> name and by folder), and each download window is found by
    /// binary search — the input comes from a possibly hostile host, so nothing may be quadratic.
    /// </remarks>
    public static IReadOnlyList<ActivityEvent> Find(IReadOnlyList<ActivityEvent> events, CancellationToken cancellationToken = default) =>
        Find(events, DownloadEvidence.Collect(events, cancellationToken), cancellationToken);

    /// <param name="downloads">From <see cref="DownloadEvidence.Collect"/> over the same events.</param>
    public static IReadOnlyList<ActivityEvent> Find(IReadOnlyList<ActivityEvent> events,
        IReadOnlyDictionary<string, List<DownloadObservation>> downloads, CancellationToken cancellationToken = default)
    {
        var executions = new Dictionary<string, List<ExecutionObservation>>(StringComparer.Ordinal);
        for (var n = 0; n < events.Count; n++)
        {
            if ((n & 0xFFF) == 0)
                cancellationToken.ThrowIfCancellationRequested();
            foreach (var execution in ExecutionEvidence.From(events[n]))
                Add(executions, execution.NormalizedPath, execution);
        }
        foreach (var runs in executions.Values)
            runs.Sort((a, b) => a.TimeUtc.CompareTo(b.TimeUtc));
        var (byTemp1Name, byFolder) = IndexExecutionPaths(executions.Keys, cancellationToken);

        var detections = new List<ActivityEvent>();
        foreach (var (path, pathDownloads) in downloads)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var isArchive = ArchiveExtensions.Contains(Path.GetExtension(path));
            List<ExecutionObservation> runs;
            if (isArchive)
            {
                var (fileName, folder) = ArchiveKeys(path);
                var paths = new HashSet<string>(StringComparer.Ordinal);
                if (byTemp1Name.TryGetValue(fileName, out var inTemp))
                    paths.UnionWith(inTemp);
                if (folder is not null && byFolder.TryGetValue(folder, out var inFolder))
                    paths.UnionWith(inFolder);
                runs = paths.SelectMany(p => executions[p]).OrderBy(r => r.TimeUtc).ToList();
            }
            else if (!executions.TryGetValue(path, out runs!))
            {
                continue;
            }
            if (runs.Count == 0)
                continue;

            for (var i = 0; i < pathDownloads.Count; i++)
            {
                var download = pathDownloads[i];
                var windowEnd = i + 1 < pathDownloads.Count ? pathDownloads[i + 1].StartUtc : DateTime.MaxValue;
                var firstIndex = FirstAtOrAfter(runs, download.StartUtc);
                if (firstIndex >= runs.Count || runs[firstIndex].TimeUtc >= windowEnd)
                    continue;
                var first = runs[firstIndex];
                var sameFile = new List<string>();
                for (var k = firstIndex; k < runs.Count && runs[k].TimeUtc < windowEnd && sameFile.Count < 8; k++)
                {
                    if (runs[k].NormalizedPath == first.NormalizedPath && !sameFile.Contains(runs[k].Source))
                        sameFile.Add(runs[k].Source);
                }
                detections.Add(CreateDetection(download, first, sameFile, isArchive));
            }
        }
        return OnePerExecution(detections);
    }

    /// <summary>
    /// One detection per execution: a program extracted from a downloaded archive keeps the archive's MOTW, so the same
    /// run can match both the archive and the extracted file. The archive hit is kept (it names the download), then
    /// the one with browser history.
    /// </summary>
    private static List<ActivityEvent> OnePerExecution(List<ActivityEvent> detections)
    {
        string Text(ActivityEvent d, string key) => BrowserDownload.Text(d, key);
        var kept = detections
            .GroupBy(d => (Text(d, HuntFields.ExecutionPath).ToLowerInvariant(), Text(d, HuntFields.ExecutionTime)))
            .Select(g => g.OrderBy(d => Text(d, SigmaScanner.FieldRuleId) == ArchiveRuleId ? 0 : 1)
                .ThenBy(d => Text(d, HuntFields.DownloadBrowser).Length > 0 ? 0 : 1)
                .First())
            .ToList();
        kept.Sort((a, b) => a.Timestamp.CompareTo(b.Timestamp));
        return kept;
    }

    /// <summary>Distinct execution paths by the archive name of each <c>temp1_&lt;name&gt;</c> segment and by each ancestor folder.</summary>
    private static (Dictionary<string, List<string>> ByTemp1Name, Dictionary<string, List<string>> ByFolder) IndexExecutionPaths(
        IEnumerable<string> paths, CancellationToken cancellationToken)
    {
        var byTemp1Name = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        var byFolder = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        var n = 0;
        foreach (var path in paths)
        {
            if ((n++ & 0xFFF) == 0)
                cancellationToken.ThrowIfCancellationRequested();
            var segments = path.Split('\\');
            var depth = Math.Min(segments.Length - 1, MaxIndexedDepth);
            var prefixLength = 0;
            for (var k = 0; k < depth; k++)
            {
                prefixLength += segments[k].Length + 1;
                Add(byFolder, path[..prefixLength], path);
                if (segments[k].StartsWith("temp1_", StringComparison.Ordinal) && segments[k].Length > 6)
                    Add(byTemp1Name, segments[k][6..], path);
            }
        }
        return (byTemp1Name, byFolder);
    }

    /// <summary>The archive's file name and the folder an extract would create next to it (<c>dir\name\</c>), or null.</summary>
    private static (string FileName, string? Folder) ArchiveKeys(string archivePath)
    {
        var separator = archivePath.LastIndexOf('\\');
        var fileName = archivePath[(separator + 1)..];
        var stem = Path.GetFileNameWithoutExtension(fileName);
        if (stem.EndsWith(".tar", StringComparison.Ordinal))
            stem = stem[..^4]; // x.tar.gz
        var folder = stem.Length == 0 ? null : (separator > 0 ? archivePath[..separator] + "\\" : "") + stem + "\\";
        return (fileName, folder);
    }

    /// <summary>
    /// A program run from inside a downloaded archive: Explorer's <c>\Temp1_&lt;archive file name&gt;\</c> folder, or the
    /// folder named after the archive next to it (<c>&lt;dir&gt;\&lt;archive name without extension&gt;\</c>). Both paths
    /// are normalised (<see cref="ExecutionEvidence.NormalizePath"/>).
    /// </summary>
    public static bool IsInsideArchive(string executionPath, string archivePath)
    {
        var (fileName, folder) = ArchiveKeys(archivePath);
        return executionPath.Contains("\\temp1_" + fileName + "\\", StringComparison.Ordinal)
            || (folder is not null && executionPath.StartsWith(folder, StringComparison.Ordinal));
    }

    /// <summary>Index of the first run at or after <paramref name="time"/> in a time-sorted list (binary search).</summary>
    private static int FirstAtOrAfter(List<ExecutionObservation> runs, DateTime time)
    {
        int lo = 0, hi = runs.Count;
        while (lo < hi)
        {
            var mid = (lo + hi) >>> 1;
            if (runs[mid].TimeUtc < time)
                lo = mid + 1;
            else
                hi = mid;
        }
        return lo;
    }

    public static SigmaLevel LevelFor(TimeSpan delay) =>
        delay <= HighWithin ? SigmaLevel.High : delay <= MediumWithin ? SigmaLevel.Medium : SigmaLevel.Low;

    private static ActivityEvent CreateDetection(DownloadObservation observed, ExecutionObservation run,
        IReadOnlyList<string> corroboratingSources, bool fromArchive)
    {
        var title = fromArchive ? ArchiveTitle : Title;
        var download = observed.Event;
        var downloadPath = observed.Path;
        var downloadUtc = observed.StartUtc;
        var delay = run.TimeUtc - downloadUtc;
        var level = LevelFor(delay);
        var url = observed.Url;
        var fileName = LeafName(downloadPath);
        var seenBy = string.Join(", ", observed.Sources) + (observed.FromBrowserHistory ? "" : " — time: " + observed.TimeFrom);
        var source = run.Event;

        var fields = new Dictionary<string, object>
        {
            [SigmaScanner.FieldDetector] = DetectionEvents.DetectorCorrelation,
            [SigmaScanner.FieldRuleId] = fromArchive ? ArchiveRuleId : RuleId,
            [SigmaScanner.FieldRuleTitle] = title,
            [SigmaScanner.FieldRuleLevel] = level.ToString(),
            [SigmaScanner.FieldRuleStatus] = "experimental",
            [SigmaScanner.FieldRuleTags] = Tags,
            [SigmaScanner.FieldRuleAuthor] = "HostWitness",
            [SigmaScanner.FieldRuleOrigin] = "Correlation hunt",
            [SigmaScanner.FieldRuleDescription] = Description,
            [SigmaScanner.FieldRuleFalsePositives] = FalsePositives,
            [HuntFields.DownloadTime] = downloadUtc.ToString("O", CultureInfo.InvariantCulture),
            [HuntFields.DownloadUrl] = url,
            [HuntFields.DownloadPath] = downloadPath,
            [HuntFields.DownloadBrowser] = observed.Browser,
            [HuntFields.DownloadSources] = seenBy,
            [HuntFields.ExecutionTime] = run.TimeUtc.ToString("O", CultureInfo.InvariantCulture),
            [HuntFields.ExecutionPath] = run.Path,
            [HuntFields.ExecutionSources] = string.Join(", ", corroboratingSources),
            [HuntFields.Delay] = HuntFields.FormatDelay(delay)
        };
        if (observed.Referrer.Length > 0)
            fields[HuntFields.DownloadReferrer] = observed.Referrer;
        HuntFields.SetSource(fields, source);
        if (BrowserDownload.Text(source, "MachineName") is { Length: > 0 } machine)
            fields["MachineName"] = machine;

        return new ActivityEvent
        {
            Timestamp = run.TimeUtc,
            Category = SigmaScanner.DetectionCategory,
            Action = SigmaScanner.DetectionAction,
            Evidence = download.Evidence.Concat(source.Evidence).ToList(),
            SubjectProcess = source.SubjectProcess,
            SubjectUser = source.SubjectUser ?? download.SubjectUser,
            ObjectFile = source.ObjectFile ?? download.ObjectFile,
            ObjectUrl = url.Length > 0 ? url : null,
            Summary = $"[{level.ToString().ToLowerInvariant()}] {title} — " +
                      (fromArchive ? $"{LeafName(run.Path)} (in {fileName})" : fileName) +
                      $" ran {HuntFields.FormatDelay(delay)} after download" +
                      (url.Length > 0 ? $" from {(url.Length > 200 ? url[..200] + "…" : url)}" : ""),
            Fields = fields,
            Confidence = level >= SigmaLevel.High ? "High" : "Medium"
        };
    }

    /// <summary>File name of a Windows or URI-style path (works on any OS, unlike Path.GetFileName).</summary>
    private static string LeafName(string path) => path.Split('\\', '/').Last();

    private static void Add<T>(Dictionary<string, List<T>> map, string key, T value)
    {
        if (!map.TryGetValue(key, out var list))
            map[key] = list = new List<T>();
        list.Add(value);
    }
}
