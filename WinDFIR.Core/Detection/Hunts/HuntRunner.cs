using Stopwatch = System.Diagnostics.Stopwatch;
using System.Globalization;
using System.Text;
using WinDFIR.Core.Detection.Sigma;
using WinDFIR.Core.Entities;
using WinDFIR.Core.Index;

namespace WinDFIR.Core.Detection.Hunts;

/// <summary>Result of running the built-in correlation hunts.</summary>
public sealed class HuntResult
{
    public required IReadOnlyList<ActivityEvent> Detections { get; init; }
    /// <summary>Downloads after merging records of the same file (browser history, MOTW, Sysmon 15).</summary>
    public required int DownloadsExamined { get; init; }
    /// <summary>Persistence entries (Run keys, services, tasks, Startup folders) whose program could be resolved.</summary>
    public int PersistenceExamined { get; init; }
    public required int DuplicatesSkipped { get; init; }
    public required TimeSpan Elapsed { get; init; }
}

/// <summary>
/// Front door for the built-in correlation hunts (UI and Agent), next to the Sigma scan. Hunts look across
/// artifacts (downloads or persistence entries × executions) rather than at one event, and produce detection events with the
/// same rule fields as Sigma matches.
/// </summary>
public static class HuntRunner
{
    public const string ManifestKey = "correlationHunts";

    /// <summary>Summary lines carry attacker-controlled URLs and paths: one line per hit, cut to this length.</summary>
    private const int MaxSummaryLineLength = 300;

    public static HuntResult RunIndex(IActivityIndex index, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(index);
        return Run(index.GetEventsByTimeRange(DateTime.MinValue, DateTime.MaxValue).ToList(), cancellationToken);
    }

    /// <summary>Runs every hunt; detections already among <paramref name="events"/> are not repeated.</summary>
    public static HuntResult Run(IReadOnlyList<ActivityEvent> events, CancellationToken cancellationToken = default)
    {
        var stopwatch = Stopwatch.StartNew();
        var existing = new HashSet<string>(events.Where(DetectionEvents.IsCorrelation).Select(DedupKey), StringComparer.Ordinal);
        cancellationToken.ThrowIfCancellationRequested();

        var persistence = PersistenceEvidence.FromEvents(events, cancellationToken);
        var downloads = DownloadEvidence.Collect(events, cancellationToken);
        var found = DownloadExecutionHunt.Find(events, downloads, cancellationToken)
            .Concat(PersistenceExecutionHunt.Find(events, persistence, cancellationToken))
            .OrderBy(d => d.Timestamp)
            .ToList();
        var detections = new List<ActivityEvent>();
        var duplicates = 0;
        foreach (var detection in found)
        {
            if (existing.Add(DedupKey(detection)))
                detections.Add(detection);
            else
                duplicates++;
        }

        return new HuntResult
        {
            Detections = detections,
            DownloadsExamined = downloads.Values.Sum(list => list.Count),
            PersistenceExamined = persistence.Count,
            DuplicatesSkipped = duplicates,
            Elapsed = stopwatch.Elapsed
        };
    }

    public static Dictionary<string, object?> BuildManifestEntry(HuntResult result) => new()
    {
        ["ranUtc"] = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture),
        ["hunts"] = new[] { DownloadExecutionHunt.RuleId, PersistenceExecutionHunt.RuleId },
        ["downloadsExamined"] = result.DownloadsExamined,
        ["persistenceEntriesExamined"] = result.PersistenceExamined,
        ["detections"] = result.Detections.Count,
        ["duplicatesSkipped"] = result.DuplicatesSkipped
    };

    public static string FormatSummary(HuntResult result)
    {
        var sb = new StringBuilder();
        sb.AppendLine(FormattableString.Invariant(
            $"Correlation hunts: {result.Detections.Count:N0} new detection(s) from {result.DownloadsExamined:N0} download(s) and {result.PersistenceExamined:N0} persistence entries") +
            (result.DuplicatesSkipped > 0 ? FormattableString.Invariant($" ({result.DuplicatesSkipped:N0} already present, not repeated)") : ""));
        foreach (var detection in result.Detections.Take(10))
            sb.AppendLine("  " + WinDFIR.Core.TextSanitizer.ForDisplay(detection.Summary, MaxSummaryLineLength));
        if (result.Detections.Count > 10)
            sb.AppendLine(CultureInfo.InvariantCulture, $"  ... and {result.Detections.Count - 10:N0} more");
        if (result.DownloadsExamined == 0)
            sb.AppendLine("  (no download records: download-then-execute needs Chromium/Firefox history, Mark of the Web or Sysmon 15)");
        return sb.ToString().TrimEnd();
    }

    /// <summary>
    /// What makes two hits the same. A download hit is the download (path, time) and the run; a persistence hit is
    /// the run alone (program path and time): its set-up time and command come from registry key write times and
    /// values that change when anything rewrites the key, so they must not make a re-run report the same run again.
    /// </summary>
    private static string DedupKey(ActivityEvent detection)
    {
        string Text(string key) => DetectionRecord.FieldText(detection.Fields.GetValueOrDefault(key));
        var rule = Text(SigmaScanner.FieldRuleId);
        if (rule == PersistenceExecutionHunt.RuleId)
            return string.Join('\u001f', rule, Text(HuntFields.ExecutionPath).ToLowerInvariant(), Text(HuntFields.ExecutionTime));
        return string.Join('\u001f', rule, Text(HuntFields.DownloadPath).ToLowerInvariant(), Text(HuntFields.DownloadTime),
            Text(HuntFields.ExecutionTime));
    }
}
