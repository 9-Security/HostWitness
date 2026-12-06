using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Globalization;
using WinDFIR.Core.Detection;
using WinDFIR.Core.Detection.Sigma;
using WinDFIR.Core.Entities;
using WinDFIR.Core.Timeline;

namespace WinDFIR.UI.ViewModels;

/// <summary>ObservableCollection that can swap its whole content with a single Reset notification.</summary>
public sealed class BulkObservableCollection<T> : ObservableCollection<T>
{
    public void ReplaceAll(IEnumerable<T> items)
    {
        CheckReentrancy();
        Items.Clear();
        foreach (var item in items)
            Items.Add(item);
        OnPropertyChanged(new PropertyChangedEventArgs(nameof(Count)));
        OnPropertyChanged(new PropertyChangedEventArgs("Item[]"));
        OnCollectionChanged(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
    }
}

/// <summary>
/// One Timeline row: the event plus what the timeline layout needs (display time split into date and time,
/// whether the row starts a new day, the gap to the previous event, its activity group).
/// </summary>
public sealed class TimelineRow
{
    /// <summary>A quiet period at least this long is called out in the gap column.</summary>
    public static readonly TimeSpan LongGap = TimeSpan.FromHours(1);

    public TimelineRow(ActivityEvent activityEvent, DateTime displayTime, TimelineGroup group)
    {
        Event = activityEvent;
        DisplayTime = displayTime;
        Group = group;
        if (group == TimelineGroup.Detection)
        {
            DetectionLevel = DetectionRecord.FieldText(activityEvent.Fields.GetValueOrDefault(SigmaScanner.FieldRuleLevel))
                .ToLowerInvariant();
        }
    }

    public ActivityEvent Event { get; }
    public DateTime DisplayTime { get; }
    public TimelineGroup Group { get; }
    /// <summary>The activity group's name, as in the legend (matches the row's colour).</summary>
    public string GroupLabel => TimelineGroups.Label(Group);

    /// <summary>The event's own category (e.g. "Security" inside "Logon / security").</summary>
    public string CategoryText => Event.Category;
    public string DateText => DisplayTime.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
    public string TimeText => DisplayTime.ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture);

    /// <summary>First (newest) row of its calendar day in the newest-first list.</summary>
    public bool IsNewDay { get; internal set; }

    /// <summary>Time since the previous (older) event; null for the oldest row.</summary>
    public TimeSpan? Gap { get; internal set; }

    /// <summary>Time since the previous (older) event, e.g. "+3m 05s"; empty for the oldest row. Formatted when
    /// shown (only rows on screen), not for every row on each live refresh.</summary>
    public string GapText => Gap is { } gap ? FormatGap(gap) : "";

    public bool IsLongGap { get; internal set; }

    /// <summary>Set when the row's event left the index (eviction), until the next merge drops it.</summary>
    internal bool IsRemoved { get; set; }
    public bool IsDetection => Group == TimelineGroup.Detection;
    public bool IsAnomaly => Group == TimelineGroup.Anomaly;

    /// <summary>Sigma level of a detection row ("high", "critical", …); empty otherwise.</summary>
    public string DetectionLevel { get; } = "";

    public string Summary => Event.Summary ?? "";

    /// <summary>Sets <see cref="IsNewDay"/> and the gap columns for a newest-first list.</summary>
    public static void Annotate(IReadOnlyList<TimelineRow> newestFirst)
    {
        for (var i = 0; i < newestFirst.Count; i++)
        {
            var row = newestFirst[i];
            row.IsNewDay = i == 0 || row.DisplayTime.Date != newestFirst[i - 1].DisplayTime.Date;
            if (i + 1 < newestFirst.Count)
            {
                var gap = row.DisplayTime - newestFirst[i + 1].DisplayTime;
                row.Gap = gap;
                row.IsLongGap = gap >= LongGap;
            }
            else
            {
                row.Gap = null;
                row.IsLongGap = false;
            }
        }
    }

    /// <summary>Like <see cref="Annotate"/> for the given positions only (after a live merge).</summary>
    public static void AnnotateAt(IReadOnlyList<TimelineRow> newestFirst, IEnumerable<int> positions)
    {
        foreach (var i in positions)
        {
            if (i < 0 || i >= newestFirst.Count)
                continue;
            var row = newestFirst[i];
            row.IsNewDay = i == 0 || row.DisplayTime.Date != newestFirst[i - 1].DisplayTime.Date;
            if (i + 1 < newestFirst.Count)
            {
                var gap = row.DisplayTime - newestFirst[i + 1].DisplayTime;
                row.Gap = gap;
                row.IsLongGap = gap >= LongGap;
            }
            else
            {
                row.Gap = null;
                row.IsLongGap = false;
            }
        }
    }

    public static string FormatGap(TimeSpan gap)
    {
        if (gap < TimeSpan.Zero)
            gap = TimeSpan.Zero;
        if (gap.TotalSeconds < 1)
            return gap.Ticks == 0 ? "+0" : $"+{(int)gap.TotalMilliseconds}ms";
        if (gap.TotalMinutes < 1)
            return $"+{(int)gap.TotalSeconds}s";
        if (gap.TotalHours < 1)
            return $"+{gap.Minutes}m {gap.Seconds:00}s";
        if (gap.TotalDays < 1)
            return $"+{gap.Hours}h {gap.Minutes:00}m";
        return $"+{(int)gap.TotalDays}d {gap.Hours}h";
    }
}

/// <summary>One legend chip: an activity group with its count; unticking it hides the group.</summary>
public sealed class TimelineLegendItem : BaseViewModel
{
    private readonly Action _visibilityChanged;
    private bool _isVisible = true;
    private int _count;

    public TimelineLegendItem(TimelineGroup group, Action visibilityChanged)
    {
        Group = group;
        _visibilityChanged = visibilityChanged;
    }

    public TimelineGroup Group { get; }
    public string Label => TimelineGroups.Label(Group);
    public bool IsMarker => !TimelineGroups.IsSeries(Group);

    public int Count
    {
        get => _count;
        set
        {
            if (SetProperty(ref _count, value))
                OnPropertyChanged(nameof(CountText));
        }
    }

    public string CountText => _count.ToString("N0", CultureInfo.CurrentCulture);

    public bool IsVisible
    {
        get => _isVisible;
        set
        {
            if (SetProperty(ref _isVisible, value))
                _visibilityChanged();
        }
    }

    /// <summary>Sets visibility without triggering a refresh (used when resetting filters).</summary>
    internal void ResetVisible()
    {
        _isVisible = true;
        OnPropertyChanged(nameof(IsVisible));
    }
}
