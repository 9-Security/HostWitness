using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using WinDFIR.Core.Detection;
using WinDFIR.Core.Detection.Sigma;
using WinDFIR.Core.Entities;
using WinDFIR.Core.Index;
using WinDFIR.Core.Settings;

namespace WinDFIR.UI.ViewModels;

/// <summary>
/// Detections view: Sigma hits grouped by rule / level / ATT&amp;CK tactic / technique / host, with the rule
/// metadata and the matched source event. Filtering and grouping live in <see cref="DetectionGrouping"/>.
/// </summary>
public class DetectionsViewModel : BaseViewModel
{
    public const string NoDetectionsReason =
        "No detections yet. Run Advanced ▸ Detection Scan to match the event logs against Sigma rules and run the correlation hunts (download-then-execute) on the live session or the open snapshot.";
    public const string NoMatchReason = "No detections match the current filters.";

    private IActivityIndex _index;
    private List<DetectionRecord> _all = new();
    private DetectionGroupBy _groupBy = DetectionGroupBy.Rule;
    private SigmaLevel? _minLevel;
    private string _filterText = string.Empty;
    private DetectionGroup? _selectedGroup;
    private DetectionRecord? _selectedDetection;
    private ActivityEvent? _sourceEvent;
    private string _detailsText = string.Empty;
    private string _emptyReason = NoDetectionsReason;
    private string _summaryText = string.Empty;
    private Task? _running;
    private volatile bool _refreshPending;

    public DetectionsViewModel(IActivityIndex index)
    {
        _index = index ?? throw new ArgumentNullException(nameof(index));
        UseUtcDisplay = string.Equals(HostWitnessSettings.Load().Ui?.TimeZoneDisplay?.Trim(), "UTC", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>When true, timestamps are shown in UTC; otherwise in local time (same setting as the Timeline).</summary>
    public bool UseUtcDisplay { get; }

    public ObservableCollection<DetectionGroup> Groups { get; } = new();
    public ObservableCollection<DetectionRecord> Detections { get; } = new();

    private static readonly DetectionGroupBy[] AllGroupByOptions = Enum.GetValues<DetectionGroupBy>();
    public IReadOnlyList<DetectionGroupBy> GroupByOptions => AllGroupByOptions;

    public DetectionGroupBy GroupBy
    {
        get => _groupBy;
        set
        {
            if (SetProperty(ref _groupBy, value))
                Regroup();
        }
    }

    /// <summary>Hide detections below this level; null shows all.</summary>
    public SigmaLevel? MinLevel
    {
        get => _minLevel;
        set
        {
            if (SetProperty(ref _minLevel, value))
                Regroup();
        }
    }

    public string FilterText
    {
        get => _filterText;
        set
        {
            if (SetProperty(ref _filterText, value ?? string.Empty))
                Regroup();
        }
    }

    public DetectionGroup? SelectedGroup
    {
        get => _selectedGroup;
        set
        {
            if (SetProperty(ref _selectedGroup, value))
                ShowGroup(value, _selectedDetection?.Event);
        }
    }

    public DetectionRecord? SelectedDetection
    {
        get => _selectedDetection;
        set
        {
            if (!SetProperty(ref _selectedDetection, value))
                return;
            SourceEvent = value is null ? null : DetectionSourceLocator.Find(_index, value);
            DetailsText = value is null ? string.Empty : FormatDetails(value, SourceEvent);
        }
    }

    /// <summary>The event-log event the selected detection matched, when it is in the index.</summary>
    public ActivityEvent? SourceEvent
    {
        get => _sourceEvent;
        private set
        {
            if (SetProperty(ref _sourceEvent, value))
                OnPropertyChanged(nameof(HasSourceEvent));
        }
    }

    public bool HasSourceEvent => _sourceEvent is not null;

    public string DetailsText
    {
        get => _detailsText;
        private set => SetProperty(ref _detailsText, value);
    }

    /// <summary>Empty-state overlay text; empty when there is something to show.</summary>
    public string EmptyReason
    {
        get => _emptyReason;
        private set => SetProperty(ref _emptyReason, value);
    }

    /// <summary>One-line totals for the filtered set, e.g. "12 detections · 3 rules · 1 host · 2 critical, 10 high".</summary>
    public string SummaryText
    {
        get => _summaryText;
        private set => SetProperty(ref _summaryText, value);
    }

    /// <summary>Switch to another index (open/close snapshot) and reload.</summary>
    public void SetIndex(IActivityIndex index)
    {
        _index = index ?? throw new ArgumentNullException(nameof(index));
        Refresh();
    }

    public void Refresh() => _ = RefreshAsync();

    /// <summary>
    /// Re-reads detections from the index off the UI thread, then regroups on the caller's context. A call made
    /// while a refresh is running queues one more pass and returns the running task, which completes after it.
    /// </summary>
    public Task RefreshAsync()
    {
        if (_running is { IsCompleted: false })
        {
            _refreshPending = true;
            return _running;
        }
        return _running = RefreshLoopAsync();
    }

    private async Task RefreshLoopAsync()
    {
        do
        {
            _refreshPending = false;
            var index = _index;
            _all = await Task.Run(() =>
                DetectionRecord.FromEvents(index.GetEventsByCategory(SigmaScanner.DetectionCategory).ToList()));
            Regroup();
        } while (_refreshPending);
    }

    public void ClearFilters()
    {
        _minLevel = null;
        _filterText = string.Empty;
        OnPropertyChanged(nameof(MinLevel));
        OnPropertyChanged(nameof(FilterText));
        Regroup();
    }

    /// <summary>Rebuilds groups from the cached detections, keeping the selected group and detection when they survive.</summary>
    private void Regroup()
    {
        var keepGroupKey = _selectedGroup?.Key;
        var keepEvent = _selectedDetection?.Event;
        var filtered = DetectionGrouping.Filter(_all, _minLevel, _filterText);
        var groups = DetectionGrouping.Group(filtered, _groupBy);

        Groups.Clear();
        foreach (var group in groups)
            Groups.Add(group);

        EmptyReason = _all.Count == 0 ? NoDetectionsReason : filtered.Count == 0 ? NoMatchReason : string.Empty;
        SummaryText = FormatSummary(filtered);

        // Groups and records are rebuilt on every regroup, so match the old selection by group key and event:
        // same group if it still holds the selected detection, else any group holding it (e.g. after a Group-by
        // change), else the same group, else the top one.
        bool SameKey(DetectionGroup g) => string.Equals(g.Key, keepGroupKey, StringComparison.OrdinalIgnoreCase);
        bool HoldsKept(DetectionGroup g) => keepEvent is not null && g.Records.Any(r => ReferenceEquals(r.Event, keepEvent));
        _selectedGroup = groups.FirstOrDefault(g => SameKey(g) && HoldsKept(g))
                         ?? groups.FirstOrDefault(HoldsKept)
                         ?? groups.FirstOrDefault(SameKey)
                         ?? groups.FirstOrDefault();
        OnPropertyChanged(nameof(SelectedGroup));
        ShowGroup(_selectedGroup, keepEvent);
    }

    /// <summary>Lists the group's detections and selects the one for <paramref name="preferredEvent"/>, else the newest.</summary>
    private void ShowGroup(DetectionGroup? group, ActivityEvent? preferredEvent)
    {
        Detections.Clear();
        foreach (var record in group?.Records ?? Array.Empty<DetectionRecord>())
            Detections.Add(record);
        SelectedDetection = Detections.FirstOrDefault(r => ReferenceEquals(r.Event, preferredEvent)) ?? Detections.FirstOrDefault();
    }

    internal static string FormatSummary(IReadOnlyCollection<DetectionRecord> records)
    {
        if (records.Count == 0)
            return string.Empty;
        static string Plural(int n, string word) => n == 1 ? $"1 {word}" : $"{n} {word}s";
        var rules = records.Select(r => r.RuleId).Distinct(StringComparer.OrdinalIgnoreCase).Count();
        var hosts = records.Select(r => r.MachineName).Where(h => h.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).Count();
        var levels = records.GroupBy(r => r.Level).OrderByDescending(g => g.Key)
            .Select(g => $"{g.Count()} {g.Key.ToString().ToLowerInvariant()}");
        return $"{Plural(records.Count, "detection")} · {Plural(rules, "rule")} · {Plural(hosts, "host")} · {string.Join(", ", levels)}";
    }

    private const int MaxDetailValueLength = 2048;

    internal static string FormatDetails(DetectionRecord detection, ActivityEvent? source)
    {
        var text = new StringBuilder();
        void Line(string label, string value)
        {
            // Values come from the evidence (rule files, event payloads, browser databases): no control or
            // bidi characters, so a value cannot forge extra lines such as a fake "Executed path:".
            if (!string.IsNullOrWhiteSpace(value))
                text.AppendLine($"{label,-15} {WinDFIR.Core.TextSanitizer.ForDisplay(value, MaxDetailValueLength)}");
        }

        text.AppendLine("Rule");
        Line("  Title:", detection.RuleTitle);
        Line("  Level:", detection.LevelText);
        Line("  Status:", detection.RuleStatus);
        Line("  Id:", detection.RuleId);
        Line("  Tactics:", string.Join(", ", detection.Attack.Tactics.Select(AttackTags.TacticDisplayName)));
        Line("  Techniques:", string.Join(", ", detection.Attack.Techniques));
        Line("  Tags:", string.Join(", ", detection.Tags));
        Line("  Description:", detection.RuleDescription);
        Line("  False pos.:", detection.RuleFalsePositives);
        // DRL 1.1 attribution for SigmaHQ rules: author and link to the rule.
        Line("  Author:", detection.RuleAuthor);
        Line("  Reference:", detection.RuleUrl);
        Line("  Rule file:", detection.RuleSource);
        Line("  Origin:", detection.RuleOrigin);

        text.AppendLine();
        if (detection.IsCorrelation)
        {
            // A hunt links events from different artifacts: show the chain (downloaded → saved to → executed).
            text.AppendLine("Evidence chain");
            foreach (var (label, value) in detection.EvidenceChain)
                Line($"  {label}:", value);
            Line("  Host:", detection.MachineName);
        }
        else
        {
            text.AppendLine("Matched record");
            Line("  Time (UTC):", detection.Timestamp.ToUniversalTime().ToString("yyyy-MM-dd HH:mm:ss.fff"));
            Line("  Host:", detection.MachineName);
            Line("  Log:", detection.LogName);
            Line("  Event ID:", detection.EventId);
            Line("  Record ID:", detection.RecordId);
            Line("  Provider:", detection.Source);
        }

        text.AppendLine();
        if (source is null)
        {
            text.AppendLine("Source event: not in the current index (it may have been evicted from the live session, " +
                            "or was not loaded with this snapshot).");
            return text.ToString();
        }

        text.AppendLine("Source event");
        Line("  Summary:", source.Summary ?? "");
        Line("  Process:", source.SubjectProcess?.ToString() ?? "");
        Line("  User:", source.SubjectUser?.ToString() ?? "");
        foreach (var field in source.Fields.OrderBy(f => f.Key, StringComparer.OrdinalIgnoreCase))
            Line($"  {field.Key}:", DetectionRecord.FieldText(field.Value));
        return text.ToString();
    }
}
