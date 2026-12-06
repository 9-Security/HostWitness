using WinDFIR.Core.Detection.Sigma;
using WinDFIR.Core.Entities;
using WinDFIR.Core.Index;

namespace WinDFIR.Core.Detection;

/// <summary>
/// Finds the event-log event a detection was raised on. The scanner copies the matched record's
/// LogName / EventId / RecordId / MachineName and its timestamp, which together identify the record.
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
        if (detection.LogName.Length == 0)
            return null;

        ActivityEvent? best = null;
        foreach (var candidate in index.GetEventsByTimeRange(detection.Timestamp - Slack, detection.Timestamp + Slack))
        {
            if (SigmaScanner.IsDetection(candidate) || !IsSameRecord(candidate, detection))
                continue;
            if (candidate.Timestamp == detection.Timestamp)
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
