using WinDFIR.Core.Detection.Sigma;
using WinDFIR.Core.Entities;

namespace WinDFIR.Core.Timeline;

/// <summary>
/// Activity groups the Timeline colours and stacks by. The first eight members are the chart series, in the
/// fixed categorical order the colours are assigned in (a group keeps its colour whatever is filtered).
/// <see cref="Detection"/> and <see cref="Anomaly"/> are not series: they are drawn as status markers, because
/// a detection repeats an event that is already counted.
/// </summary>
public enum TimelineGroup
{
    Execution = 0,
    Persistence = 1,
    File = 2,
    Network = 3,
    Browser = 4,
    Logon = 5,
    System = 6,
    Other = 7,
    Detection = 8,
    Anomaly = 9
}

public static class TimelineGroups
{
    /// <summary>Number of stacked series (<see cref="TimelineGroup.Execution"/> … <see cref="TimelineGroup.Other"/>).</summary>
    public const int SeriesCount = 8;

    public static IReadOnlyList<TimelineGroup> Series { get; } =
        Enumerable.Range(0, SeriesCount).Select(i => (TimelineGroup)i).ToArray();

    private static readonly Dictionary<string, TimelineGroup> ByCategory = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Process"] = TimelineGroup.Execution,
        ["Image"] = TimelineGroup.Execution,
        ["PowerShell"] = TimelineGroup.Execution,
        ["Registry"] = TimelineGroup.Persistence,
        ["RunKey"] = TimelineGroup.Persistence,
        ["Persistence"] = TimelineGroup.Persistence,
        ["Service"] = TimelineGroup.Persistence,
        ["ScheduledTask"] = TimelineGroup.Persistence,
        ["WMI"] = TimelineGroup.Persistence,
        ["File"] = TimelineGroup.File,
        ["Network"] = TimelineGroup.Network,
        ["Browser"] = TimelineGroup.Browser,
        ["Logon"] = TimelineGroup.Logon,
        ["Security"] = TimelineGroup.Logon,
        ["System"] = TimelineGroup.System,
        ["Application"] = TimelineGroup.System,
        ["Antimalware"] = TimelineGroup.System,
        ["Anomaly"] = TimelineGroup.Anomaly
    };

    public static TimelineGroup Classify(ActivityEvent activityEvent)
    {
        if (WinDFIR.Core.Detection.DetectionEvents.IsDetection(activityEvent))
            return TimelineGroup.Detection;
        return ByCategory.TryGetValue(activityEvent.Category ?? "", out var group) ? group : TimelineGroup.Other;
    }

    public static bool IsSeries(TimelineGroup group) => (int)group < SeriesCount;

    public static string Label(TimelineGroup group) => group switch
    {
        TimelineGroup.Execution => "Execution",
        TimelineGroup.Persistence => "Registry / persistence",
        TimelineGroup.File => "File",
        TimelineGroup.Network => "Network",
        TimelineGroup.Browser => "Browser",
        TimelineGroup.Logon => "Logon / security",
        TimelineGroup.System => "System / app logs",
        TimelineGroup.Other => "Other",
        TimelineGroup.Detection => "Detection",
        TimelineGroup.Anomaly => "Anomaly",
        _ => group.ToString()
    };
}
