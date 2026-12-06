using WinDFIR.Core.Detection.Sigma;
using WinDFIR.Core.Entities;
using WinDFIR.Core.Index;

namespace WinDFIR.Core.Detection;

/// <summary>
/// Finds the event a detection was raised on. The Sigma scanner copies the matched record's
/// LogName / EventId / RecordId / MachineName and its timestamp, which together identify the record; a correlation
/// hunt copies its anchor event's timestamp, category and summary (<see cref="Hunts.HuntFields"/>).
/// </summary>
public static class DetectionSourceLocator
{
    /// <summary>Search window around the detection timestamp; covers sub-second precision lost in a round trip.</summary>
    private static readonly TimeSpan Slack = TimeSpan.FromSeconds(1);

    /// <summary>
    /// The source event, or null when it is not in <paramref name="index"/> (e.g. evicted from a live index, or
    /// the detection was loaded without its source events).
    /// </summary>
    public static ActivityEvent? Find(IActivityIndex index, DetectionRecord detection)
    {
        if (detection.SourceTimestamp.Length > 0)
            return FindHuntSource(index, detection);
        if (detection.LogName.Length == 0)
            return null;

        ActivityEvent? best = null;
        foreach (var candidate in index.GetEventsByTimeRange(detection.Timestamp - Slack, detection.Timestamp + Slack))
        {
            if (DetectionEvents.IsDetection(candidate) || !IsSameRecord(candidate, detection))
                continue;
            if (candidate.Timestamp == detection.Timestamp)
                return candidate;
            best ??= candidate;
        }
        return best;
    }

    private static ActivityEvent? FindHuntSource(IActivityIndex index, DetectionRecord detection)
    {
        if (Hunts.ExecutionEvidence.ParseUtc(detection.SourceTimestamp) is not { } at)
            return null;
        ActivityEvent? best = null;
        foreach (var candidate in index.GetEventsByTimeRange(at - Slack, at + Slack))
        {
            if (DetectionEvents.IsDetection(candidate)
                || !string.Equals(candidate.Category, detection.SourceCategory, StringComparison.Ordinal)
                || !string.Equals(candidate.Summary ?? "", detection.SourceSummary, StringComparison.Ordinal))
                continue;
            if (Hunts.ExecutionEvidence.ToUtc(candidate.Timestamp) == at)
                return candidate;
            best ??= candidate;
        }
        return best;
    }

    private static bool IsSameRecord(ActivityEvent candidate, DetectionRecord detection)
    {
        string Text(string key) => SigmaEventView.ToText(candidate.Fields.GetValueOrDefault(key))?.Trim() ?? "";

        if (!string.Equals(Text("LogName"), detection.LogName, StringComparison.OrdinalIgnoreCase))
            return false;
        if (detection.EventId.Length > 0 && Text("EventId") != detection.EventId)
            return false;
        if (detection.MachineName.Length > 0 && Text("MachineName") is { Length: > 0 } machine
            && !string.Equals(machine, detection.MachineName, StringComparison.OrdinalIgnoreCase))
            return false;
        // Without a RecordId only an exact timestamp is trusted (Find returns exact matches first; a near match is
        // accepted only when the record id agrees).
        if (detection.RecordId.Length == 0)
            return candidate.Timestamp == detection.Timestamp;
        return Text("RecordId") == detection.RecordId;
    }
}
