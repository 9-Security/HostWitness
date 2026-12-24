using System.Globalization;
using System.Net;
using System.Net.Sockets;
using WinDFIR.Core.Analysis;
using WinDFIR.Core.Entities;
using WinDFIR.Core.Index;

namespace WinDFIR.Core.Triage;

public enum SuspicionLevel
{
    Low = 0,
    Medium = 1,
    High = 2
}

/// <summary>A running process with the reasons it may deserve a look.</summary>
public sealed class SuspiciousProcess
{
    public required ProcessKey Key { get; init; }
    public required RunningProcessFacts Facts { get; init; }
    public required string Name { get; init; }
    public string UserName { get; init; } = string.Empty;
    public string Publisher { get; init; } = string.Empty;
    public required IReadOnlyList<SuspicionReason> Reasons { get; init; }
    public required ActivityEvent StartEvent { get; init; }
    public int Score => Reasons.Sum(r => r.Weight);
    public SuspicionLevel Level => SuspiciousProcesses.LevelFor(Score);
}

/// <summary>
/// Ranks the processes running at the time of the index (live session or snapshot) by <see cref="SuspicionRules"/>.
/// Running means: the live process provider saw the process start and has not seen it stop. Processes that only ETW
/// or an event log reported are not included, because their image, signature and parent were not recorded. Processes
/// the live cross-view found hidden from the process list get a row of their own.
/// </summary>
public static class SuspiciousProcesses
{
    public const string LiveProcessSource = "LiveProcessProvider";
    public const string NetConnectionSource = "NetConnectionProvider";

    public static SuspicionLevel LevelFor(int score) => score >= 6 ? SuspicionLevel.High : score >= 3 ? SuspicionLevel.Medium : SuspicionLevel.Low;

    public static IReadOnlyList<SuspiciousProcess> Rank(IActivityIndex index, DateTime? observedSince = null) =>
        Rank(index.GetEventsByCategory("Process"), index.GetEventsByCategory("Network"), index.GetEventsByCategory("Anomaly"), observedSince);

    /// <summary>
    /// Every running process with at least one reason, highest score first, plus one row per PID that the live
    /// cross-view found hidden from the process list (those have no start event to attach to).
    /// </summary>
    /// <param name="observedSince">
    /// For the live index: the time the current live session started. Events collected before it (restored from the
    /// last session) are ignored, because no Stop or Disconnect was recorded for them when the program closed. Null
    /// for a snapshot, which is read as a whole.
    /// </param>
    public static IReadOnlyList<SuspiciousProcess> Rank(IEnumerable<ActivityEvent> processEvents, IEnumerable<ActivityEvent> networkEvents,
        IEnumerable<ActivityEvent> anomalyEvents, DateTime? observedSince = null)
    {
        var lifecycle = Lifecycle(InScope(processEvents, observedSince));
        var remotes = PublicRemotesByPid(InScope(networkEvents, observedSince));
        var crossView = CrossViewFindings(InScope(anomalyEvents, observedSince));
        var attached = new HashSet<ActivityEvent>(ReferenceEqualityComparer.Instance);
        var ranked = new List<SuspiciousProcess>();
        foreach (var start in lifecycle.Running)
        {
            var key = start.SubjectProcess!.Value;
            var kinds = new SortedSet<string>(StringComparer.Ordinal);
            foreach (var finding in crossView.Where(f => f.Matches(key)))
            {
                kinds.Add(finding.Kind);
                attached.Add(finding.Event);
            }
            var facts = Facts(start);
            var reasons = SuspicionRules.Assess(facts, remotes.TryGetValue(facts.Pid, out var r) ? r : Array.Empty<string>(), kinds);
            if (reasons.Count > 0)
                ranked.Add(FromStart(start, facts, reasons));
        }
        // Findings about a process that exited since are dropped; the rest describe processes the list cannot show.
        var unmatched = crossView.Where(f => !attached.Contains(f.Event) && !lifecycle.Stopped.Any(f.Matches));
        ranked.AddRange(unmatched.GroupBy(f => f.Pid).Select(FromFindings));
        return ranked.OrderByDescending(p => p.Score).ThenBy(p => p.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>How many processes are running by the same definition as <see cref="Rank(IEnumerable{ActivityEvent}, IEnumerable{ActivityEvent}, IEnumerable{ActivityEvent}, DateTime?)"/>.</summary>
    public static int CountRunning(IEnumerable<ActivityEvent> processEvents, DateTime? observedSince = null) =>
        Lifecycle(InScope(processEvents, observedSince)).Running.Count;

    private sealed record ProcessLifecycle(List<ActivityEvent> Running, List<ProcessKey> Stopped);

    /// <summary>The live provider's start event of each process it has not seen stop, and the keys it saw stop.</summary>
    private static ProcessLifecycle Lifecycle(IEnumerable<ActivityEvent> processEvents)
    {
        var starts = new Dictionary<ProcessKey, ActivityEvent>();
        var stopped = new HashSet<ProcessKey>();
        foreach (var e in processEvents)
        {
            if (e.SubjectProcess is not { } key || !FromSource(e, LiveProcessSource))
                continue;
            if (e.Action == "Start")
                starts.TryAdd(key, e);
            else if (e.Action == "Stop")
                stopped.Add(key);
        }
        var running = starts.Where(kv => !stopped.Contains(kv.Key)).Select(kv => kv.Value).ToList();
        return new ProcessLifecycle(running, stopped.ToList());
    }

    private static IEnumerable<ActivityEvent> InScope(IEnumerable<ActivityEvent> events, DateTime? observedSince) =>
        observedSince is not { } since ? events : events.Where(e => e.Evidence.Count > 0 && e.Evidence[0].CollectedAt is { } at && at >= since);

    private static SuspiciousProcess FromStart(ActivityEvent start, RunningProcessFacts facts, List<SuspicionReason> reasons) => new()
    {
        Key = start.SubjectProcess!.Value,
        Facts = facts,
        Name = Text(start, "ProcessName") is { Length: > 0 } n ? n : $"PID {facts.Pid}",
        UserName = Text(start, "UserName"),
        Publisher = Text(start, "AuthenticodePublisher"),
        Reasons = reasons,
        StartEvent = start
    };

    /// <summary>A row for a PID the process list does not show; Show in Timeline goes to the cross-view finding.</summary>
    private static SuspiciousProcess FromFindings(IGrouping<int, CrossViewFinding> findings)
    {
        var first = findings.OrderByDescending(f => Text(f.Event, "ImagePath").Length > 0).First();
        var kinds = findings.Select(f => f.Kind).ToHashSet(StringComparer.Ordinal);
        var image = Text(first.Event, "ImagePath");
        var facts = new RunningProcessFacts(findings.Key, image, string.Empty, string.Empty, string.Empty, string.Empty);
        return new SuspiciousProcess
        {
            Key = new ProcessKey(0, (uint)findings.Key, first.CreateTimeUtc ?? default),
            Facts = facts,
            Name = image.Length > 0 ? Path.GetFileName(image) : $"PID {findings.Key}",
            Reasons = SuspicionRules.Assess(facts, Array.Empty<string>(), kinds.OrderBy(k => k, StringComparer.Ordinal).ToList()),
            StartEvent = first.Event
        };
    }

    private static RunningProcessFacts Facts(ActivityEvent start) => new(
        (int)start.SubjectProcess!.Value.ProcessId,
        Text(start, "ImagePath"),
        Text(start, "CommandLine"),
        Text(start, "ParentImagePath"),
        Text(start, "Integrity"),
        Text(start, "AuthenticodeStatus"));

    /// <summary>Public remote endpoints of each PID's connections that are established and not closed since.</summary>
    internal static Dictionary<int, IReadOnlyCollection<string>> PublicRemotesByPid(IEnumerable<ActivityEvent> networkEvents)
    {
        var latest = new Dictionary<NetworkFlowKey, ActivityEvent>();
        foreach (var e in networkEvents)
        {
            if (e.ObjectNetworkFlow is not { } flow || !FromSource(e, NetConnectionSource))
                continue;
            if (!latest.TryGetValue(flow, out var seen) || e.Timestamp >= seen.Timestamp)
                latest[flow] = e;
        }
        var byPid = new Dictionary<int, IReadOnlyCollection<string>>();
        foreach (var e in latest.Values.Where(e => e.Action != "Disconnect" && Text(e, "State") == "Established"))
        {
            var remote = Text(e, "RemoteEndpoint");
            if (!int.TryParse(Text(e, "ProcessId"), out var pid) || pid <= 4 || !IsPublic(remote))
                continue;
            if (!byPid.TryGetValue(pid, out var set))
                byPid[pid] = set = new SortedSet<string>(StringComparer.Ordinal);
            ((SortedSet<string>)set).Add(remote);
        }
        return byPid;
    }

    /// <summary>A live cross-view finding about a PID; matched to a process by its creation time when the finding has one.</summary>
    private sealed record CrossViewFinding(ActivityEvent Event, int Pid, string Kind, DateTime? CreateTimeUtc, DateTime ObservedUtc)
    {
        /// <summary>Start times are recorded to the 100 ns tick by both sources; a second covers clock-conversion rounding.</summary>
        private static readonly TimeSpan Tolerance = TimeSpan.FromSeconds(1);

        public bool Matches(ProcessKey key)
        {
            if (key.ProcessId != (uint)Pid)
                return false;
            var created = AsUtc(key.CreateTime);
            // Without a creation time (connection findings), only a process that existed when the finding was made.
            return CreateTimeUtc is { } t ? (created - t).Duration() <= Tolerance : created <= ObservedUtc + Tolerance;
        }
    }

    private static List<CrossViewFinding> CrossViewFindings(IEnumerable<ActivityEvent> anomalyEvents)
    {
        var findings = new List<CrossViewFinding>();
        foreach (var e in anomalyEvents.Where(e => Text(e, "Analyzer") == LiveCrossView.AnalyzerName))
        {
            if (!int.TryParse(Text(e, "ProcessId"), out var pid) || Text(e, "AnomalyKind") is not { Length: > 0 } kind)
                continue;
            DateTime? created = DateTime.TryParse(Text(e, LiveCrossView.FieldProcessCreateTime), CultureInfo.InvariantCulture,
                DateTimeStyles.RoundtripKind, out var c) ? c.ToUniversalTime() : null;
            findings.Add(new CrossViewFinding(e, pid, kind, created, AsUtc(e.Timestamp)));
        }
        return findings;
    }

    /// <summary>An address on the internet: not loopback, private, link-local, carrier-grade NAT or unspecified.</summary>
    internal static bool IsPublic(string endpoint)
    {
        var host = endpoint.StartsWith('[') ? endpoint[1..Math.Max(1, endpoint.IndexOf(']'))] : endpoint[..Math.Max(0, endpoint.LastIndexOf(':'))];
        if (!IPAddress.TryParse(host, out var ip))
            return false;
        if (ip.IsIPv4MappedToIPv6)
            ip = ip.MapToIPv4();
        if (IPAddress.IsLoopback(ip) || ip.Equals(IPAddress.Any) || ip.Equals(IPAddress.IPv6Any))
            return false;
        if (ip.AddressFamily == AddressFamily.InterNetworkV6)
            return !(ip.IsIPv6LinkLocal || ip.IsIPv6SiteLocal || ip.IsIPv6UniqueLocal || ip.IsIPv6Multicast);
        var b = ip.GetAddressBytes();
        return !(b[0] == 10 || (b[0] == 172 && b[1] is >= 16 and <= 31) || (b[0] == 192 && b[1] == 168)
                 || (b[0] == 169 && b[1] == 254) || (b[0] == 100 && b[1] is >= 64 and <= 127) || b[0] >= 224 || b[0] == 0);
    }

    /// <summary>Times read back from a snapshot may have lost their kind; they were written as UTC.</summary>
    private static DateTime AsUtc(DateTime t) => t.Kind switch
    {
        DateTimeKind.Utc => t,
        DateTimeKind.Local => t.ToUniversalTime(),
        _ => DateTime.SpecifyKind(t, DateTimeKind.Utc)
    };

    private static bool FromSource(ActivityEvent e, string source) => e.Evidence.Count > 0 && e.Evidence[0].Source == source;

    private static string Text(ActivityEvent e, string field) => e.Fields.TryGetValue(field, out var v) ? v?.ToString() ?? string.Empty : string.Empty;
}
