using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using WinDFIR.Core.Entities;
using WinDFIR.Core.Index;
using WinDFIR.Core.Settings;
using WinDFIR.Core.Timeline;

namespace WinDFIR.UI.ViewModels;

/// <summary>
/// View model for Timeline view with unified activity event timeline.
/// </summary>
public class TimelineViewModel : BaseViewModel
{
    private IActivityIndex _index;
    private DateTime? _startTime;
    private DateTime? _endTime;
    private string _filterText = string.Empty;
    private string _filterCategory = string.Empty;
    private string _filterAction = string.Empty;
    private string _filterProcessName = string.Empty;
    private string _filterPath = string.Empty;

    public TimelineViewModel(IActivityIndex index)
    {
        _index = index ?? throw new ArgumentNullException(nameof(index));
        Events = _events = new BulkObservableCollection<ActivityEvent>();
        var settings = HostWitnessSettings.Load();
        _useUtcDisplay = string.Equals(settings.Ui?.TimeZoneDisplay?.Trim(), "UTC", StringComparison.OrdinalIgnoreCase);
        foreach (var group in TimelineGroups.Series.Append(TimelineGroup.Detection).Append(TimelineGroup.Anomaly))
            LegendItems.Add(new TimelineLegendItem(group, Refresh));
    }

    private readonly bool _useUtcDisplay;

    /// <summary>When true, timestamps are shown in UTC; otherwise in local time.</summary>
    public bool UseUtcDisplay => _useUtcDisplay;

    /// <summary>Events currently listed, newest first (what the exports write).</summary>
    public ObservableCollection<ActivityEvent> Events { get; }

    /// <summary>The listed events with their timeline layout data; the grid binds to this.</summary>
    public BulkObservableCollection<TimelineRow> Rows { get; } = new();

    /// <summary>Legend chips (series groups, then the Detection and Anomaly markers) with counts and visibility.</summary>
    public ObservableCollection<TimelineLegendItem> LegendItems { get; } = new();

    private readonly BulkObservableCollection<ActivityEvent> _events;
    private TimelineHistogram? _histogram;
    private string _rangeSummary = string.Empty;
    private Dictionary<ActivityEvent, TimelineRow> _rowByEvent = new(ReferenceEqualityComparer.Instance);

    /// <summary>Overview chart data: matching events over time, ignoring the time range (which it highlights).</summary>
    public TimelineHistogram? Histogram
    {
        get => _histogram;
        private set => SetProperty(ref _histogram, value);
    }

    /// <summary>e.g. "1,234 of 98,765 events · 2026-12-05 21:01:14 → 21:11:14".</summary>
    public string RangeSummary
    {
        get => _rangeSummary;
        private set => SetProperty(ref _rangeSummary, value);
    }

    /// <summary>The grid's selection; mirrors <see cref="SelectedEvent"/>.</summary>
    public TimelineRow? SelectedRow
    {
        get => _selectedEvent is null ? null : _rowByEvent.GetValueOrDefault(_selectedEvent);
        set => SelectedEvent = value?.Event;
    }

    /// <summary>Converts an event timestamp to the clock the Timeline shows (UTC or local), like TimeZoneDisplayConverter.</summary>
    public DateTime ToDisplay(DateTime timestamp) =>
        _useUtcDisplay ? timestamp : timestamp.Kind == DateTimeKind.Utc ? timestamp.ToLocalTime() : timestamp;

    private DateTime DisplayNow => _useUtcDisplay ? DateTime.UtcNow : DateTime.Now;

    public DateTime? StartTime
    {
        get => _startTime;
        set
        {
            if (SetProperty(ref _startTime, value))
            {
                Refresh();
            }
        }
    }

    public DateTime? EndTime
    {
        get => _endTime;
        set
        {
            if (SetProperty(ref _endTime, value))
            {
                Refresh();
            }
        }
    }

    public string FilterText
    {
        get => _filterText;
        set
        {
            if (SetProperty(ref _filterText, value))
                Refresh();
        }
    }

    /// <summary>Filter by Category (e.g. File, Registry). Empty = no filter.</summary>
    public string FilterCategory
    {
        get => _filterCategory;
        set
        {
            if (SetProperty(ref _filterCategory, value ?? string.Empty))
                Refresh();
        }
    }

    /// <summary>Filter by Action (e.g. Create, Write). Empty = no filter.</summary>
    public string FilterAction
    {
        get => _filterAction;
        set
        {
            if (SetProperty(ref _filterAction, value ?? string.Empty))
                Refresh();
        }
    }

    /// <summary>Filter by process name / SubjectProcess string. Empty = no filter.</summary>
    public string FilterProcessName
    {
        get => _filterProcessName;
        set
        {
            if (SetProperty(ref _filterProcessName, value ?? string.Empty))
                Refresh();
        }
    }

    /// <summary>Filter by path (ObjectFile path or Summary). Empty = no filter.</summary>
    public string FilterPath
    {
        get => _filterPath;
        set
        {
            if (SetProperty(ref _filterPath, value ?? string.Empty))
                Refresh();
        }
    }

    private ActivityEvent? _selectedEvent;
    private ProcessKey? _filterByProcessKey;

    public ActivityEvent? SelectedEvent
    {
        get => _selectedEvent;
        set
        {
            if (SetProperty(ref _selectedEvent, value))
                OnPropertyChanged(nameof(SelectedRow));
        }
    }

    /// <summary>When set, timeline shows only events for this process (drill-down from Live Process).</summary>
    public ProcessKey? FilterByProcessKey
    {
        get => _filterByProcessKey;
        set => SetProperty(ref _filterByProcessKey, value);
    }

    /// <summary>Display label when FilterByProcessKey is set (e.g. "Filtered by PID: 1234").</summary>
    public string? ProcessFilterLabel =>
        _filterByProcessKey.HasValue ? $"Filtered by PID: {_filterByProcessKey.Value.ProcessId}" : null;

    public bool HasProcessFilter => _filterByProcessKey.HasValue;

    /// <summary>
    /// Rebuilds the list, legend counts and overview chart in one pass. Start/End are in display time
    /// (<see cref="ToDisplay"/>), so "Today" and the date pickers mean the analyst's clock, not raw UTC.
    /// The text and category filters apply to the chart too; the time range only selects which rows are listed.
    /// On a live index a refresh is incremental: with nothing new it does nothing (the grid keeps its state), and
    /// otherwise only new and evicted events are applied to the sorted rows; a filter, range or legend change, or a
    /// cleared index, rebuilds everything.
    /// </summary>
    public void Refresh()
    {
        var currentSelection = _selectedEvent;
        var start = _startTime ?? DateTime.MinValue;
        var end = _endTime ?? DateTime.MaxValue;
        var hidden = new HashSet<TimelineGroup>(LegendItems.Where(l => !l.IsVisible).Select(l => l.Group));
        var viewKey = new ViewKey(start, end, string.Join(",", hidden.OrderBy(g => g)));

        var delta = SyncClassified();
        var viewChanged = _viewKey != viewKey;
        if (!delta.Reloaded && !viewChanged && delta.Added.Count == 0 && delta.Removed.Count == 0)
            return; // live tick with nothing new: leave the grid, chart and selection alone
        _viewKey = viewKey;

        bool InView(Classified c) => !hidden.Contains(c.Group) && c.Display >= start && c.Display <= end;
        List<int>? dirty = null; // null: annotate every row
        if (delta.Reloaded || viewChanged)
        {
            _rows = _classified.Where(InView).Select(c => new TimelineRow(c.Event, c.Display, c.Group)).ToList();
            _rows.Sort(NewestFirst);
            _rowByEvent = new Dictionary<ActivityEvent, TimelineRow>(_rows.Count, ReferenceEqualityComparer.Instance);
            foreach (var row in _rows)
                _rowByEvent[row.Event] = row;
        }
        else
        {
            dirty = ApplyRowDelta(delta, InView);
        }
        var rows = _rows;
        if (dirty is null)
            TimelineRow.Annotate(rows);
        else
            TimelineRow.AnnotateAt(rows, dirty);

        var byGroup = new int[(int)TimelineGroup.Anomaly + 1];
        var points = _points; // reused: rebuilt on every change, so allocating it each tick is pure garbage
        points.Clear();
        var anyHidden = hidden.Count > 0;
        foreach (var c in _classified)
        {
            byGroup[(int)c.Group]++;
            if (!anyHidden || !hidden.Contains(c.Group))
                points.Add((c.Display, c.Group));
        }
        var counts = new int[LegendItems.Count];
        for (var g = 0; g < byGroup.Length; g++)
            counts[LegendIndex((TimelineGroup)g)] += byGroup[g];

        _events.ReplaceAll(rows.Select(r => r.Event));
        Rows.ReplaceAll(rows);
        for (var i = 0; i < LegendItems.Count; i++)
            LegendItems[i].Count = counts[i];
        var (zoomStart, zoomEnd) = ChartZoom();
        Histogram = TimelineHistogram.Build(points, domainStart: zoomStart, domainEnd: zoomEnd);
        RangeSummary = FormatRangeSummary(rows.Count, points.Count);

        // Keep the selection: the same instance if still listed, else an equal event (timestamp + summary).
        ActivityEvent? newSelection = null;
        if (currentSelection is not null)
        {
            newSelection = _rowByEvent.ContainsKey(currentSelection)
                ? currentSelection
                : rows.FirstOrDefault(r => r.Event.Timestamp == currentSelection.Timestamp && r.Event.Summary == currentSelection.Summary)?.Event;
        }
        _selectedEvent = null; // the grid's Reset cleared it; re-raise so the grid shows the kept row
        SelectedEvent = newSelection;

        OnPropertyChanged(nameof(IsEmpty));
    }

    private static readonly Comparison<TimelineRow> NewestFirst = (a, b) => b.DisplayTime.CompareTo(a.DisplayTime);

    /// <summary>An event that passed the text / process filters, with its index id (0 when the index has none).</summary>
    private readonly record struct Classified(long Id, ActivityEvent Event, DateTime Display, TimelineGroup Group);

    private readonly record struct ClassifiedKey(string Text, string Category, string Action, string ProcessName, string Path,
        ProcessKey? Process, IActivityIndex Index, long Generation); // Index: by reference

    private readonly record struct ViewKey(DateTime Start, DateTime End, string Hidden);

    /// <summary>What changed in <see cref="_classified"/> since the last refresh.</summary>
    private sealed record ClassifiedDelta(bool Reloaded, List<Classified> Added, HashSet<ActivityEvent> Removed);

    private List<Classified> _classified = new();
    private ClassifiedKey? _classifiedKey;
    private long _classifiedVersion = -1; // static (versioned) indexes: re-read when the version changes
    private long _feedCursor;              // change-feed indexes: highest id already classified
    private long _feedEvicted;
    private ViewKey? _viewKey;
    private List<TimelineRow> _rows = new();
    private readonly List<(DateTime Time, TimelineGroup Group)> _points = new();

    /// <summary>Number of times the whole index was read and classified (for tests: incremental updates do not count).</summary>
    public int ClassificationScans { get; private set; }

    /// <summary>Number of refreshes that applied only the index's new and evicted events (for tests).</summary>
    public int IncrementalUpdates { get; private set; }

    /// <summary>
    /// Keeps <see cref="_classified"/> — every event passing the text / process filters, with its display time and
    /// group — in step with the index. Reading and classifying the whole index is the expensive part of a refresh,
    /// so it happens only when the filters or the index change. A live index (<see cref="IActivityIndexChangeFeed"/>)
    /// is then followed incrementally: only events added since the last refresh are classified, and evicted ones are
    /// dropped. Other versioned indexes are re-read when their version changes; unversioned ones every time.
    /// </summary>
    private ClassifiedDelta SyncClassified()
    {
        var feed = _index as IActivityIndexChangeFeed;
        var key = new ClassifiedKey(_filterText, _filterCategory, _filterAction, _filterProcessName, _filterPath,
            _filterByProcessKey, _index, feed?.Generation ?? 0);
        var none = new HashSet<ActivityEvent>(ReferenceEqualityComparer.Instance);
        if (_classifiedKey == key)
        {
            if (feed is not null)
                return FollowFeed(feed, none);
            if (_index is IVersionedActivityIndex versioned && versioned.Version == _classifiedVersion)
                return new ClassifiedDelta(false, new List<Classified>(), none);
        }

        // Full read. The version and eviction count are read before the events, so a change during the read shows
        // up next time; the cursor is the last id actually read, so nothing added after it is skipped.
        _classifiedVersion = (_index as IVersionedActivityIndex)?.Version ?? -1;
        _classified = new List<Classified>();
        if (feed is not null)
        {
            _feedEvicted = feed.EvictedEvents;
            var entries = feed.GetEntriesAfter(0);
            _feedCursor = entries.Count > 0 ? entries[^1].Id : 0;
            _classified.AddRange(Classify(entries.Where(e => MatchesProcess(e.Event))));
        }
        else
        {
            var source = _filterByProcessKey.HasValue
                ? _index.GetEventsByProcess(_filterByProcessKey.Value)
                : _index.GetEventsByTimeRange(DateTime.MinValue, DateTime.MaxValue);
            _classified.AddRange(Classify(source.Select(e => new IndexEntry(0, e))));
        }
        ClassificationScans++;
        _classifiedKey = key;
        return new ClassifiedDelta(true, new List<Classified>(), none);
    }

    /// <summary>New events since the cursor are classified and appended; evicted ones are removed.</summary>
    private ClassifiedDelta FollowFeed(IActivityIndexChangeFeed feed, HashSet<ActivityEvent> removed)
    {
        var evicted = feed.EvictedEvents;
        var entries = feed.GetEntriesAfter(_feedCursor);
        if (entries.Count > 0)
            _feedCursor = entries[^1].Id;
        var added = Classify(entries.Where(e => MatchesProcess(e.Event))).ToList();
        _classified.AddRange(added);

        if (evicted != _feedEvicted)
        {
            _feedEvicted = evicted;
            // Eviction removes the oldest events, i.e. a prefix of _classified (kept in id order).
            var drop = 0;
            while (drop < _classified.Count && !feed.IsActive(_classified[drop].Id))
                removed.Add(_classified[drop++].Event);
            _classified.RemoveRange(0, drop);
        }
        if (added.Count > 0 || removed.Count > 0)
            IncrementalUpdates++;
        return new ClassifiedDelta(false, added, removed);
    }

    private bool MatchesProcess(ActivityEvent e) =>
        !_filterByProcessKey.HasValue || (e.SubjectProcess.HasValue && e.SubjectProcess.Value.Equals(_filterByProcessKey.Value));

    private IEnumerable<Classified> Classify(IEnumerable<IndexEntry> entries)
    {
        var byEvent = entries.ToList();
        var lookup = new Dictionary<ActivityEvent, long>(byEvent.Count, ReferenceEqualityComparer.Instance);
        foreach (var entry in byEvent)
            lookup[entry.Event] = entry.Id;
        foreach (var e in ApplyFilters(byEvent.Select(x => x.Event)))
            yield return new Classified(lookup[e], e, ToDisplay(e.Timestamp), TimelineGroups.Classify(e));
    }

    /// <summary>
    /// Applies a live delta to the listed rows without re-sorting them: removes evicted rows, then merges the new
    /// ones (sorted among themselves) into the newest-first list. Linear in the number of rows.
    /// </summary>
    /// <returns>Positions in the new list whose day break or gap may have changed (next to an added or removed row).</returns>
    private List<int> ApplyRowDelta(ClassifiedDelta delta, Func<Classified, bool> inView)
    {
        var rows = _rows;
        var anyRemoved = false;
        foreach (var gone in delta.Removed)
        {
            if (_rowByEvent.Remove(gone, out var goneRow))
            {
                goneRow.IsRemoved = true; // flagged, so the merge needs no lookup per row
                anyRemoved = true;
            }
        }
        var incoming = delta.Added.Where(inView).Select(c => new TimelineRow(c.Event, c.Display, c.Group)).ToList();
        incoming.Sort(NewestFirst);
        foreach (var row in incoming)
            _rowByEvent[row.Event] = row;

        var dirty = new List<int>();
        var merged = new List<TimelineRow>(rows.Count + incoming.Count);
        var nextIsDirty = false;
        int i = 0, j = 0;
        while (i < rows.Count || j < incoming.Count)
        {
            if (anyRemoved && i < rows.Count && rows[i].IsRemoved)
            {
                i++;
                nextIsDirty = true; // the row now after the gap gets a new neighbour
                if (merged.Count > 0) dirty.Add(merged.Count - 1);
                continue;
            }
            var takeNew = j < incoming.Count && (i >= rows.Count || NewestFirst(incoming[j], rows[i]) < 0);
            var row = takeNew ? incoming[j++] : rows[i++];
            var at = merged.Count;
            merged.Add(row);
            if (takeNew)
            {
                if (at > 0) dirty.Add(at - 1);
                dirty.Add(at);
            }
            else if (nextIsDirty)
            {
                dirty.Add(at);
            }
            nextIsDirty = takeNew;
        }
        _rows = merged;
        return dirty;
    }

    /// <summary>
    /// With a closed time range the chart zooms to it plus 25% context on each side, so selecting a range on the
    /// chart drills down step by step; with no (or a half-open) range it shows all time.
    /// </summary>
    private (DateTime? Start, DateTime? End) ChartZoom()
    {
        if (_startTime is not { } start || _endTime is not { } end || end <= start)
            return (null, null);
        var pad = TimeSpan.FromTicks(Math.Max((end - start).Ticks / 4, TimeSpan.TicksPerMinute));
        var from = start - DateTime.MinValue > pad ? start - pad : DateTime.MinValue;
        var to = DateTime.MaxValue - end > pad ? end + pad : DateTime.MaxValue;
        return (from, to);
    }

    private int LegendIndex(TimelineGroup group)
    {
        for (var i = 0; i < LegendItems.Count; i++)
        {
            if (LegendItems[i].Group == group)
                return i;
        }
        return LegendIndex(TimelineGroup.Other);
    }

    private string FormatRangeSummary(int listed, int matchedTotal)
    {
        var text = $"{listed:N0} of {matchedTotal:N0} events";
        if (_startTime is null && _endTime is null)
            return text + " · all time";
        string Format(DateTime? value) => value is null ? "…" : value.Value.ToString("yyyy-MM-dd HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture);
        return $"{text} · {Format(_startTime)} → {Format(_endTime)}";
    }

    /// <summary>Text, category, action, process-name and path filters (everything except time and group).</summary>
    private IEnumerable<ActivityEvent> ApplyFilters(IEnumerable<ActivityEvent> events)
    {
        if (!string.IsNullOrWhiteSpace(_filterText))
        {
            var needle = _filterText.Trim();
            bool Has(string? value) => value?.Contains(needle, StringComparison.OrdinalIgnoreCase) == true;
            events = events.Where(e => Has(e.Summary) || Has(e.Category) || Has(e.Action) || e.Fields.Values.Any(v => Has(v?.ToString())));
        }
        if (!string.IsNullOrWhiteSpace(_filterCategory))
        {
            var category = _filterCategory.Trim();
            events = events.Where(e => e.Category?.Contains(category, StringComparison.OrdinalIgnoreCase) == true);
        }
        if (!string.IsNullOrWhiteSpace(_filterAction))
        {
            var action = _filterAction.Trim();
            events = events.Where(e => e.Action?.Contains(action, StringComparison.OrdinalIgnoreCase) == true);
        }
        if (!string.IsNullOrWhiteSpace(_filterProcessName))
        {
            var process = _filterProcessName.Trim();
            events = events.Where(e =>
                (e.SubjectProcess.HasValue && e.SubjectProcess.Value.ToString().Contains(process, StringComparison.OrdinalIgnoreCase)) ||
                e.Summary?.Contains(process, StringComparison.OrdinalIgnoreCase) == true);
        }
        if (!string.IsNullOrWhiteSpace(_filterPath))
        {
            var path = _filterPath.Trim();
            events = events.Where(e =>
                (e.ObjectFile.HasValue && (e.ObjectFile.Value.Path?.Contains(path, StringComparison.OrdinalIgnoreCase) == true ||
                                           e.ObjectFile.Value.ToString().Contains(path, StringComparison.OrdinalIgnoreCase))) ||
                e.Summary?.Contains(path, StringComparison.OrdinalIgnoreCase) == true);
        }
        return events;
    }

    /// <summary>Sets both ends of the time range (display time) with one refresh; null clears that end.</summary>
    public void SetTimeRange(DateTime? start, DateTime? end)
    {
        _startTime = start;
        _endTime = end;
        OnPropertyChanged(nameof(StartTime));
        OnPropertyChanged(nameof(EndTime));
        Refresh();
    }

    /// <summary>Shows every matching event regardless of time.</summary>
    public void ClearTimeRange() => SetTimeRange(null, null);

    /// <summary>Shows every activity group again (legend chips all ticked).</summary>
    public void ShowAllGroups()
    {
        ResetLegend(clearCounts: false);
        Refresh();
    }

    /// <summary>Ticks every legend chip again without a refresh; optionally zeroes the counts (empty view).</summary>
    private void ResetLegend(bool clearCounts)
    {
        foreach (var item in LegendItems)
        {
            item.ResetVisible();
            if (clearCounts)
                item.Count = 0;
        }
    }

    /// <summary>True when current filter result has no events. For empty-state UI.</summary>
    public bool IsEmpty => Events.Count == 0;

    public void ClearFilters()
    {
        ResetLegend(clearCounts: false); // hidden activity groups are a filter too
        StartTime = null;
        EndTime = null;
        FilterText = string.Empty;
        FilterCategory = string.Empty;
        FilterAction = string.Empty;
        FilterProcessName = string.Empty;
        FilterPath = string.Empty;
        Refresh();
    }

    /// <summary>
    /// Shows <paramref name="target"/> with <paramref name="context"/> of surrounding activity on each side: clears
    /// every other filter, sets the time range, refreshes once and selects the event (e.g. a detection's source).
    /// </summary>
    public void FocusEvent(ActivityEvent target, TimeSpan context)
    {
        ArgumentNullException.ThrowIfNull(target);
        var at = ToDisplay(target.Timestamp);
        _startTime = at - DateTime.MinValue > context ? at - context : DateTime.MinValue;
        _endTime = DateTime.MaxValue - at > context ? at + context : DateTime.MaxValue;
        _filterText = string.Empty;
        _filterCategory = string.Empty;
        _filterAction = string.Empty;
        _filterProcessName = string.Empty;
        _filterPath = string.Empty;
        _filterByProcessKey = null;
        ResetLegend(clearCounts: false);
        foreach (var name in new[]
                 {
                     nameof(StartTime), nameof(EndTime), nameof(FilterText), nameof(FilterCategory), nameof(FilterAction),
                     nameof(FilterProcessName), nameof(FilterPath), nameof(FilterByProcessKey), nameof(ProcessFilterLabel),
                     nameof(HasProcessFilter)
                 })
            OnPropertyChanged(name);

        Refresh();
        // Refresh re-selects by timestamp + summary; select the exact instance when it is listed.
        SelectedEvent = Events.FirstOrDefault(e => ReferenceEquals(e, target)) ?? SelectedEvent;
    }

    /// <summary>Clear process drill-down filter and refresh.</summary>
    public void ClearProcessFilter()
    {
        if (!_filterByProcessKey.HasValue)
            return;
        _filterByProcessKey = null;
        OnPropertyChanged(nameof(FilterByProcessKey));
        OnPropertyChanged(nameof(ProcessFilterLabel));
        OnPropertyChanged(nameof(HasProcessFilter));
        Refresh();
    }

    /// <summary>Apply drill-down filter by process (e.g. from Live Process selection).</summary>
    public void ApplyProcessFilter(ProcessKey processKey)
    {
        _filterByProcessKey = processKey;
        OnPropertyChanged(nameof(FilterByProcessKey));
        OnPropertyChanged(nameof(ProcessFilterLabel));
        OnPropertyChanged(nameof(HasProcessFilter));
        Refresh();
    }

    /// <summary>Switch the timeline to use a different index (e.g. loaded snapshot). Call Refresh after if needed.</summary>
    public void SetIndex(IActivityIndex index)
    {
        _index = index ?? throw new ArgumentNullException(nameof(index));
        Refresh();
    }

    /// <summary>Set time range to today (local midnight to end of day).</summary>
    public void SetTimeRangeToday()
    {
        var now = DisplayNow;
        SetTimeRange(now.Date, now.Date.AddDays(1).AddTicks(-1));
    }

    /// <summary>Set time range to last 24 hours from now.</summary>
    public void SetTimeRangeLast24Hours()
    {
        var now = DisplayNow;
        SetTimeRange(now.AddHours(-24), now);
    }

    /// <summary>Set time range to last 7 days from now.</summary>
    public void SetTimeRangeLast7Days()
    {
        var now = DisplayNow;
        SetTimeRange(now.AddDays(-7), now);
    }

    /// <summary>Suggested export filename including date range when StartTime/EndTime are set (e.g. timeline_2025-03-01_2025-03-05.csv).</summary>
    public string GetSuggestedExportFileName(string extension)
    {
        var ext = extension?.TrimStart('.').ToLowerInvariant() ?? "csv";
        if (_startTime.HasValue && _endTime.HasValue)
        {
            var from = _startTime.Value.ToString("yyyy-MM-dd");
            var to = _endTime.Value.ToString("yyyy-MM-dd");
            return $"timeline_{from}_{to}.{ext}";
        }
        return $"timeline_export.{ext}";
    }

    /// <summary>Export current Events (filtered list) to CSV. Returns error message or null on success.</summary>
    public string? ExportToCsv(string filePath)
    {
        try
        {
            using var writer = new StreamWriter(filePath, false, Encoding.UTF8);
            if (_startTime.HasValue && _endTime.HasValue)
                writer.WriteLine("# TimeRange (UTC),{0},{1}", FormatUtc(_startTime.Value), FormatUtc(_endTime.Value));
            writer.WriteLine("Timestamp,Category,Action,Summary,SubjectProcess,SubjectUser,ObjectFile,ObjectUrl,Confidence");
            foreach (var e in Events)
            {
                writer.WriteLine(string.Join(",",
                    CsvEscape(e.Timestamp.ToString("O")),
                    CsvEscape(e.Category),
                    CsvEscape(e.Action),
                    CsvEscape(e.Summary ?? ""),
                    CsvEscape(e.SubjectProcess?.ToString() ?? ""),
                    CsvEscape(e.SubjectUser?.ToString() ?? ""),
                    CsvEscape(e.ObjectFile?.ToString() ?? ""),
                    CsvEscape(e.ObjectUrl ?? ""),
                    CsvEscape(e.Confidence ?? "")));
            }
            return null;
        }
        catch (Exception ex)
        {
            return ex.Message;
        }
    }

    /// <summary>
    /// The range is held in display time; exports state it in UTC ("Z") so it is unambiguous next to the event
    /// timestamps (written raw, normally UTC) whatever the analyst's time zone.
    /// </summary>
    public DateTime DisplayToUtc(DateTime display) =>
        _useUtcDisplay ? DateTime.SpecifyKind(display, DateTimeKind.Utc) : DateTime.SpecifyKind(display, DateTimeKind.Local).ToUniversalTime();

    private string FormatUtc(DateTime display) =>
        DisplayToUtc(display).ToString("yyyy-MM-ddTHH:mm:ss.fffZ", System.Globalization.CultureInfo.InvariantCulture);

    private static string CsvEscape(string s)
    {
        if (string.IsNullOrEmpty(s)) return "\"\"";
        if (s.IndexOfAny(new[] { ',', '"', '\r', '\n' }) >= 0)
            return "\"" + s.Replace("\"", "\"\"") + "\"";
        return s;
    }

    /// <summary>Export current Events to JSON. Returns error message or null on success.</summary>
    public string? ExportToJson(string filePath)
    {
        try
        {
            var meta = _startTime.HasValue && _endTime.HasValue
                ? new { timeRangeStart = FormatUtc(_startTime.Value), timeRangeEnd = FormatUtc(_endTime.Value) }
                : (object?)null;
            var list = Events.Select(e => new
            {
                timestamp = e.Timestamp.ToString("O"),
                category = e.Category,
                action = e.Action,
                summary = e.Summary,
                subjectProcess = e.SubjectProcess?.ToString(),
                subjectUser = e.SubjectUser?.ToString(),
                objectFile = e.ObjectFile?.ToString(),
                objectUrl = e.ObjectUrl,
                confidence = e.Confidence
            }).ToList();
            var root = meta != null ? new { meta, events = list } : (object)list;
            var json = JsonSerializer.Serialize(root, new JsonSerializerOptions { WriteIndented = true });
            File.WriteAllText(filePath, json, Encoding.UTF8);
            return null;
        }
        catch (Exception ex)
        {
            return ex.Message;
        }
    }

    public void ClearView()
    {
        _startTime = null;
        _endTime = null;
        _filterText = string.Empty;
        _filterCategory = string.Empty;
        _filterAction = string.Empty;
        _filterProcessName = string.Empty;
        _filterPath = string.Empty;
        _filterByProcessKey = null;
        ResetLegend(clearCounts: true);
        _classified = new List<Classified>();
        _classifiedKey = null;
        SelectedEvent = null;
        Events.Clear();
        Rows.Clear();
        _rowByEvent = new Dictionary<ActivityEvent, TimelineRow>(ReferenceEqualityComparer.Instance);
        Histogram = null;
        RangeSummary = string.Empty;
        OnPropertyChanged(nameof(StartTime));
        OnPropertyChanged(nameof(EndTime));
        OnPropertyChanged(nameof(FilterText));
        OnPropertyChanged(nameof(FilterCategory));
        OnPropertyChanged(nameof(FilterAction));
        OnPropertyChanged(nameof(FilterProcessName));
        OnPropertyChanged(nameof(FilterPath));
        OnPropertyChanged(nameof(FilterByProcessKey));
        OnPropertyChanged(nameof(ProcessFilterLabel));
        OnPropertyChanged(nameof(HasProcessFilter));
    }
}
