using System.Globalization;
using WinDFIR.Core.Entities;

namespace WinDFIR.Core.Detection.Hunts;

/// <summary>One observed execution of a file: when, which path, and which artifact says so.</summary>
public sealed record ExecutionObservation(DateTime TimeUtc, string Path, string NormalizedPath, string Source, ActivityEvent Event);

/// <summary>
/// Pulls "this file ran at this time" out of the events of different artifacts, and normalises file paths so the
/// same file matches across them (a Prefetch device path, a Sysmon image path and a browser target path).
/// </summary>
public static class ExecutionEvidence
{
    /// <summary>A Prefetch file holds at most 8 run times; more in a field is not a real Prefetch record.</summary>
    public const int MaxPrefetchRunTimes = 8;

    /// <summary>
    /// Every execution an event records. Prefetch gives up to 8 run times; BAM the last run; process-start events
    /// (live process list, ETW, Sysmon 1, Security 4688) one. Other events — including service configuration,
    /// which also has an ImagePath — give none.
    /// </summary>
    public static IEnumerable<ExecutionObservation> From(ActivityEvent e)
    {
        if (DetectionEvents.IsDetection(e))
            yield break;

        // Artifact type is decided by who produced the event, not only by field names: event-log payloads are
        // attacker-controlled and could carry a field called PrefetchFileName. Event-log events always have LogName.
        var fromEventLog = Has(e, "LogName");

        if (!fromEventLog && Has(e, "PrefetchFileName") && string.Equals(e.Category, "File", StringComparison.Ordinal)
            && e.Evidence.Count > 0 && e.Evidence[0].Source == "Prefetch")
        {
            var path = Text(e, "ProcessPath");
            var normalized = NormalizePath(path);
            if (normalized is null)
                yield break;
            var times = Text(e, "RunTimes").Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Take(MaxPrefetchRunTimes)
                .Select(ParseUtc).Where(t => t is not null).Select(t => t!.Value).ToList();
            if (times.Count == 0)
                times.Add(ToUtc(e.Timestamp));
            foreach (var time in times.Distinct())
                yield return new ExecutionObservation(time, path, normalized, "Prefetch", e);
            yield break;
        }

        if (!fromEventLog && Has(e, "BamExecutablePath") && string.Equals(e.Category, "Registry", StringComparison.Ordinal))
        {
            var path = Text(e, "BamExecutablePath");
            if (NormalizePath(path) is { } normalized)
                yield return new ExecutionObservation(ParseUtc(Text(e, "BamLastExecutionUtc")) ?? ToUtc(e.Timestamp), path, normalized, "BAM", e);
            yield break;
        }

        if (string.Equals(e.Category, "Process", StringComparison.Ordinal) && string.Equals(e.Action, "Start", StringComparison.Ordinal))
        {
            foreach (var key in new[] { "ImagePath", "Image", "NewProcessName", "ImageName" })
            {
                var path = Text(e, key);
                if (NormalizePath(path) is { } normalized)
                {
                    yield return new ExecutionObservation(ToUtc(e.Timestamp), path, normalized, SourceName(e), e);
                    yield break;
                }
            }
        }
    }

    /// <summary>
    /// Volume-independent, case-insensitive form of a Windows path: drive letter, <c>\\?\</c>, <c>\Device\HarddiskVolumeN</c>
    /// and <c>\VOLUME{guid}</c> prefixes are dropped, slashes unified, e.g. <c>users\bob\downloads\setup.exe</c>.
    /// Network paths keep a <c>unc\</c> root (<c>\\srv\share</c>, <c>\\?\UNC\</c>, <c>\Device\Mup\</c>) so they never
    /// collide with a local folder of the same name; <c>.</c> and <c>..</c> segments are resolved.
    /// Null for empty input, a bare file name (a name alone is too weak to correlate on) or an over-long path.
    /// </summary>
    public static string? NormalizePath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || path.Length > MaxPathLength)
            return null;
        var p = path.Trim().Trim('"').Replace('/', '\\').ToLowerInvariant();
        foreach (var prefix in new[] { @"\\?\", @"\??\", @"\\.\" })
        {
            if (p.StartsWith(prefix, StringComparison.Ordinal))
                p = p[prefix.Length..];
        }

        string root;
        if (p.StartsWith(@"\device\mup\", StringComparison.Ordinal))
        {
            root = @"unc\";
            p = p[@"\device\mup\".Length..];
        }
        else if (p.StartsWith(@"unc\", StringComparison.Ordinal) || p.StartsWith(@"\\", StringComparison.Ordinal))
        {
            root = @"unc\";
            p = p.TrimStart('\\')[(p.StartsWith(@"unc\", StringComparison.Ordinal) ? 4 : 0)..];
        }
        else
        {
            root = "";
            if (p.StartsWith(@"\device\", StringComparison.Ordinal) || p.StartsWith(@"\volume{", StringComparison.Ordinal)
                || p.StartsWith(@"volume{", StringComparison.Ordinal))
            {
                // \Device\HarddiskVolume3\Users\... or \VOLUME{01d...-guid}\USERS\...: drop the volume part.
                var start = p.StartsWith(@"\device\", StringComparison.Ordinal) ? p.IndexOf('\\', @"\device\".Length) : p.IndexOf('\\', 1);
                if (start < 0)
                    return null;
                p = p[start..];
            }
            else if (p.Length >= 2 && p[1] == ':' && char.IsAsciiLetter(p[0]))
            {
                p = p[2..];
            }
        }

        var segments = new List<string>();
        foreach (var segment in p.Split('\\', StringSplitOptions.RemoveEmptyEntries))
        {
            if (segment == ".")
                continue;
            if (segment == "..")
            {
                if (segments.Count > 0)
                    segments.RemoveAt(segments.Count - 1);
                continue;
            }
            segments.Add(segment);
        }
        return segments.Count >= 2 ? root + string.Join('\\', segments) : null;
    }

    /// <summary>Paths longer than this (Windows' extended-length limit) are not real and are ignored.</summary>
    public const int MaxPathLength = 32_767;

    public static DateTime ToUtc(DateTime time) => time.Kind switch
    {
        DateTimeKind.Utc => time,
        DateTimeKind.Local => time.ToUniversalTime(),
        _ => DateTime.SpecifyKind(time, DateTimeKind.Utc) // providers store UTC; an unspecified kind is UTC
    };

    public static DateTime? ParseUtc(string text) =>
        DateTime.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var t)
            ? DateTime.SpecifyKind(t, DateTimeKind.Utc)
            : null;

    private static string SourceName(ActivityEvent e)
    {
        var log = Text(e, "LogName");
        if (log.Contains("Sysmon", StringComparison.OrdinalIgnoreCase))
            return "Sysmon";
        if (log.Equals("Security", StringComparison.OrdinalIgnoreCase))
            return "Security 4688";
        if (log.Contains("Kernel-Process", StringComparison.OrdinalIgnoreCase))
            return "ETW";
        return e.Evidence.Count > 0 && e.Evidence[0].Source is { Length: > 0 } source ? source : "Process start";
    }

    private static bool Has(ActivityEvent e, string field) => e.Fields.ContainsKey(field);

    private static string Text(ActivityEvent e, string field) => BrowserDownload.Text(e, field);
}
