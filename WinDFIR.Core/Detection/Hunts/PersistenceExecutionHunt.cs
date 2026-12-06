using System.Globalization;
using WinDFIR.Core.Detection.Sigma;
using WinDFIR.Core.Entities;

namespace WinDFIR.Core.Detection.Hunts;

/// <summary>
/// Persistence-then-execute: a program that a persistence entry starts (Run key, service, scheduled task, Startup
/// folder) and that ran at or after the entry was set up — proof the persistence is live, with when it first ran.
/// Only programs outside the Windows and Program Files folders are considered: those are where dropped payloads
/// live, while nearly every entry pointing into the system folders is Windows or installed software (and a system
/// program such as powershell.exe runs for many reasons, so its run proves nothing about the entry).
/// </summary>
public static class PersistenceExecutionHunt
{
    public const string RuleId = "hostwitness-hunt-persistence-then-execute";
    public const string Title = "Persisted program executed";

    private const string Description =
        "A program started by a persistence entry (Run key, service, scheduled task or Startup folder) outside the " +
        "Windows and Program Files folders ran at or after the entry was set up.";

    private const string FalsePositives =
        "Per-user software that installs into the profile and starts at logon (cloud sync clients, chat apps, " +
        "updaters); portable tools set to start automatically.";

    /// <summary>Folders treated as system or installed software (normalised, see <see cref="ExecutionEvidence.NormalizePath"/>).</summary>
    private static readonly string[] SystemFolders =
    {
        @"windows\", @"program files\", @"program files (x86)\",
        @"programdata\microsoft\windows defender\" // Defender's platform updates install its services here
    };

    /// <summary>Under the system folders but writable by any user or a staging spot: not excluded.</summary>
    private static readonly string[] WritableSystemFolders = { @"windows\temp\", @"windows\tasks\", @"windows\debug\" };

    /// <summary>Folders malware stages in; a persisted program run from here is reported as high.</summary>
    private static readonly string[] StagingMarkers =
    {
        @"\temp\", @"\tmp\", @"\downloads\", @"\desktop\", @"users\public\", @"$recycle.bin\", @"perflogs\", @"windows\temp\",
        @"windows\tasks\", @"windows\debug\", @"\appdata\local\temp\"
    };

    public static IReadOnlyList<ActivityEvent> Find(IReadOnlyList<ActivityEvent> events, CancellationToken cancellationToken = default) =>
        Find(events, PersistenceEvidence.FromEvents(events, cancellationToken), cancellationToken);

    /// <summary>One detection per persisted program, at its first run at or after the earliest set-up time.</summary>
    public static IReadOnlyList<ActivityEvent> Find(IReadOnlyList<ActivityEvent> events, IReadOnlyList<PersistenceObservation> persistence,
        CancellationToken cancellationToken = default)
    {
        var candidates = persistence.Where(p => IsOutsideSystemFolders(p.Target.Normalized)).ToList();
        if (candidates.Count == 0)
            return Array.Empty<ActivityEvent>();

        // Executions by file name: a target (possibly "any user") is then compared with a few paths only.
        var runsByLeaf = new Dictionary<string, List<ExecutionObservation>>(StringComparer.Ordinal);
        for (var n = 0; n < events.Count; n++)
        {
            if ((n & 0xFFF) == 0)
                cancellationToken.ThrowIfCancellationRequested();
            foreach (var run in ExecutionEvidence.From(events[n]))
            {
                var leaf = run.NormalizedPath[(run.NormalizedPath.LastIndexOf('\\') + 1)..];
                if (!runsByLeaf.TryGetValue(leaf, out var list))
                    runsByLeaf[leaf] = list = new List<ExecutionObservation>();
                list.Add(run);
            }
        }

        var detections = new List<ActivityEvent>();
        foreach (var (key, group) in GroupByProgram(candidates, cancellationToken))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var entries = group.OrderBy(p => p.SetupUtc).ToList();
            var target = entries.First(p => p.Target.Normalized == key).Target;
            if (!runsByLeaf.TryGetValue(target.LeafName, out var sameName))
                continue;
            var runs = sameName.Where(r => target.Matches(r.NormalizedPath)).OrderBy(r => r.TimeUtc).ToList();
            var setup = entries[0].SetupUtc;
            var first = runs.FirstOrDefault(r => r.TimeUtc >= setup);
            if (first is null)
                continue;
            var sources = runs.Where(r => r.TimeUtc >= setup && r.NormalizedPath == first.NormalizedPath)
                .Select(r => r.Source).Distinct(StringComparer.Ordinal).Take(8).ToList();
            var earlier = runs.FirstOrDefault(r => r.TimeUtc < setup);
            detections.Add(CreateDetection(entries, first, sources, earlier));
        }
        detections.Sort((a, b) => a.Timestamp.CompareTo(b.Timestamp));
        return detections;
    }

    /// <summary>
    /// Entries by program. An "any user" target (<c>users\*\appdata\…</c>, from <c>%APPDATA%</c> with no known user)
    /// is folded into each concrete-user target it matches, so one program in one profile gives one detection.
    /// </summary>
    private static Dictionary<string, List<PersistenceObservation>> GroupByProgram(List<PersistenceObservation> candidates,
        CancellationToken cancellationToken)
    {
        var groups = candidates.GroupBy(p => p.Target.Normalized, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal);
        var anyUser = groups.Where(g => g.Value[0].Target.IsAnyUser).ToList();
        if (anyUser.Count == 0)
            return groups;
        var concrete = groups.Where(g => !g.Value[0].Target.IsAnyUser).ToList();
        foreach (var (key, entries) in anyUser)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var target = entries[0].Target;
            var merged = false;
            foreach (var (otherKey, otherEntries) in concrete)
            {
                if (target.Matches(otherKey))
                {
                    otherEntries.AddRange(entries);
                    merged = true;
                }
            }
            if (merged)
                groups.Remove(key);
        }
        return groups;
    }

    internal static bool IsOutsideSystemFolders(string normalized) =>
        WritableSystemFolders.Any(f => normalized.StartsWith(f, StringComparison.Ordinal))
        || !SystemFolders.Any(f => normalized.StartsWith(f, StringComparison.Ordinal));

    /// <summary>High when the program runs from a staging folder (temp, downloads, public, recycle bin, …), else medium.</summary>
    public static SigmaLevel LevelFor(string normalizedTarget)
    {
        // Normalised paths start at the volume root without a separator ("temp\x.exe" for C:\Temp\x.exe): prefix
        // one so "\temp\" matches at the root too, and root-anchored markers ("users\public\") match after it.
        var rooted = "\\" + normalizedTarget;
        return StagingMarkers.Any(m => rooted.Contains(m.StartsWith('\\') ? m : "\\" + m, StringComparison.Ordinal))
            ? SigmaLevel.High
            : SigmaLevel.Medium;
    }

    private static ActivityEvent CreateDetection(IReadOnlyList<PersistenceObservation> entries, ExecutionObservation run,
        IReadOnlyList<string> sources, ExecutionObservation? earlier)
    {
        var anchor = entries[0];
        var level = LevelFor(anchor.Target.Normalized);
        var delay = run.TimeUtc - anchor.SetupUtc;
        var known = anchor.SetupUtc != PersistenceEvidence.UnknownSetup;
        var source = run.Event;
        var mechanisms = entries.Select(p => $"{p.Mechanism}: {p.Name}").Distinct(StringComparer.OrdinalIgnoreCase).Take(8).ToList();
        var tags = new[] { "attack.persistence" }.Concat(entries.Select(p => p.Technique)).Distinct(StringComparer.Ordinal);

        var fields = new Dictionary<string, object>
        {
            [SigmaScanner.FieldDetector] = DetectionEvents.DetectorCorrelation,
            [SigmaScanner.FieldRuleId] = RuleId,
            [SigmaScanner.FieldRuleTitle] = Title,
            [SigmaScanner.FieldRuleLevel] = level.ToString(),
            [SigmaScanner.FieldRuleStatus] = "experimental",
            [SigmaScanner.FieldRuleTags] = string.Join(", ", tags),
            [SigmaScanner.FieldRuleAuthor] = "HostWitness",
            [SigmaScanner.FieldRuleOrigin] = "Correlation hunt",
            [SigmaScanner.FieldRuleDescription] = Description,
            [SigmaScanner.FieldRuleFalsePositives] = FalsePositives,
            [HuntFields.Persistence] = string.Join("; ", mechanisms),
            [HuntFields.PersistenceCommand] = anchor.Command,
            [HuntFields.PersistenceTime] = known ? anchor.SetupUtc.ToString("O", CultureInfo.InvariantCulture) : "unknown",
            [HuntFields.PersistenceTimeSource] = anchor.TimeSource + (anchor.ExactTime ? "" : " — the entry may be older"),
            [HuntFields.ExecutionTime] = run.TimeUtc.ToString("O", CultureInfo.InvariantCulture),
            [HuntFields.ExecutionPath] = run.Path,
            [HuntFields.ExecutionSources] = string.Join(", ", sources),
            [HuntFields.Delay] = known ? HuntFields.FormatDelay(delay) : "unknown"
        };
        if (earlier is not null)
            fields[HuntFields.EarlierRun] = earlier.TimeUtc.ToString("O", CultureInfo.InvariantCulture) + $" ({earlier.Source})";
        HuntFields.SetSource(fields, source);
        if (BrowserDownload.Text(source, "MachineName") is { Length: > 0 } machine)
            fields["MachineName"] = machine;

        var program = anchor.Target.LeafName;
        return new ActivityEvent
        {
            Timestamp = run.TimeUtc,
            Category = SigmaScanner.DetectionCategory,
            Action = SigmaScanner.DetectionAction,
            Evidence = anchor.Event.Evidence.Concat(source.Evidence).ToList(),
            SubjectProcess = source.SubjectProcess,
            SubjectUser = source.SubjectUser ?? anchor.Event.SubjectUser,
            ObjectFile = source.ObjectFile ?? anchor.Event.ObjectFile,
            Summary = $"[{level.ToString().ToLowerInvariant()}] {Title} — {program} ({anchor.Mechanism.ToLowerInvariant()} " +
                      $"{Cut(anchor.Name, 120)}): " + (known ? $"first recorded run {HuntFields.FormatDelay(delay)} after it was set up" : "ran (set-up time unknown)"),
            Fields = fields,
            Confidence = level >= SigmaLevel.High ? "High" : "Medium"
        };
    }

    private static string Cut(string text, int max) => text.Length > max ? text[..max] + "…" : text;
}
