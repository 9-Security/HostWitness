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
/// or an event log reported are not included, because their image, signature and parent were not recorded.
/// </summary>
public static class SuspiciousProcesses
{
    public const string LiveProcessSource = "LiveProcessProvider";
    public const string NetConnectionSource = "NetConnectionProvider";

    public static SuspicionLevel LevelFor(int score) => score >= 6 ? SuspicionLevel.High : score >= 3 ? SuspicionLevel.Medium : SuspicionLevel.Low;

    public static IReadOnlyList<SuspiciousProcess> Rank(IActivityIndex index) =>
        Rank(index.GetEventsByCategory("Process"), index.GetEventsByCategory("Network"), index.GetEventsByCategory("Anomaly"));

    /// <summary>Every running process with at least one reason, highest score first.</summary>
    public static IReadOnlyList<SuspiciousProcess> Rank(IEnumerable<ActivityEvent> processEvents, IEnumerable<ActivityEvent> networkEvents,
        IEnumerable<ActivityEvent> anomalyEvents)
    {
        var remotes = PublicRemotesByPid(networkEvents);
        var crossView = CrossViewKindsByPid(anomalyEvents);
        var ranked = new List<SuspiciousProcess>();
        foreach (var start in RunningStarts(processEvents))
        {
            var facts = Facts(start);
            var reasons = SuspicionRules.Assess(facts,
                remotes.TryGetValue(facts.Pid, out var r) ? r : Array.Empty<string>(),
                crossView.TryGetValue(facts.Pid, out var k) ? k : Array.Empty<string>());
            if (reasons.Count == 0)
                continue;
            ranked.Add(new SuspiciousProcess
            {
                Key = start.SubjectProcess!.Value,
                Facts = facts,
                Name = Text(start, "ProcessName") is { Length: > 0 } n ? n : $"PID {facts.Pid}",
                UserName = Text(start, "UserName"),
                Publisher = Text(start, "AuthenticodePublisher"),
                Reasons = reasons,
                StartEvent = start
            });
        }
        return ranked.OrderByDescending(p => p.Score).ThenBy(p => p.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>How many processes are running by the same definition as <see cref="Rank(IEnumerable{ActivityEvent}, IEnumerable{ActivityEvent}, IEnumerable{ActivityEvent})"/>.</summary>
    public static int CountRunning(IEnumerable<ActivityEvent> processEvents) => RunningStarts(processEvents).Count;

    /// <summary>The live provider's start event of each process it has not seen stop.</summary>
    private static List<ActivityEvent> RunningStarts(IEnumerable<ActivityEvent> processEvents)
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
        return starts.Where(kv => !stopped.Contains(kv.Key)).Select(kv => kv.Value).ToList();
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

    private static Dictionary<int, IReadOnlyCollection<string>> CrossViewKindsByPid(IEnumerable<ActivityEvent> anomalyEvents)
    {
        var byPid = new Dictionary<int, IReadOnlyCollection<string>>();
        foreach (var e in anomalyEvents.Where(e => Text(e, "Analyzer") == LiveCrossView.AnalyzerName))
        {
            if (!int.TryParse(Text(e, "ProcessId"), out var pid) || Text(e, "AnomalyKind") is not { Length: > 0 } kind)
                continue;
            if (!byPid.TryGetValue(pid, out var set))
                byPid[pid] = set = new SortedSet<string>(StringComparer.Ordinal);
            ((SortedSet<string>)set).Add(kind);
        }
        return byPid;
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

    private static bool FromSource(ActivityEvent e, string source) => e.Evidence.Count > 0 && e.Evidence[0].Source == source;

    private static string Text(ActivityEvent e, string field) => e.Fields.TryGetValue(field, out var v) ? v?.ToString() ?? string.Empty : string.Empty;
}
