using WinDFIR.Core.Detection.Sigma;
using WinDFIR.Core.Entities;

namespace WinDFIR.Core.Detection;

/// <summary>
/// Read-only view of one detection event (<see cref="DetectionEvents.IsDetection"/>: a Sigma match or a correlation
/// hunt), with the rule metadata and the key of the matched record parsed out of <see cref="ActivityEvent.Fields"/>. Field values are
/// read as text because a snapshot round trip can change their CLR types (e.g. long → string).
/// </summary>
public sealed class DetectionRecord
{
    private DetectionRecord(ActivityEvent detection)
    {
        Event = detection;
        RuleId = Text(SigmaScanner.FieldRuleId);
        RuleTitle = Text(SigmaScanner.FieldRuleTitle) is { Length: > 0 } title ? title : RuleId;
        Level = ParseLevel(Text(SigmaScanner.FieldRuleLevel));
        RuleStatus = Text(SigmaScanner.FieldRuleStatus);
        Tags = Text(SigmaScanner.FieldRuleTags)
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        Attack = AttackTags.Parse(Tags);
        RuleAuthor = Text(SigmaScanner.FieldRuleAuthor);
        RuleUrl = Text(SigmaScanner.FieldRuleUrl);
        RuleDescription = Text(SigmaScanner.FieldRuleDescription);
        RuleFalsePositives = Text(SigmaScanner.FieldRuleFalsePositives);
        RuleSource = Text(SigmaScanner.FieldRuleSource);
        RuleOrigin = Text(SigmaScanner.FieldRuleOrigin);
        LogName = Text("LogName");
        EventId = Text("EventId");
        RecordId = Text("RecordId");
        MachineName = Text("MachineName");
        Source = Text("Source");
        IsCorrelation = DetectionEvents.IsCorrelation(detection);
        EvidenceChain = Hunts.HuntFields.Chain
            .Select(c => (c.Label, Value: Text(c.Field)))
            .Where(c => c.Value.Length > 0)
            .ToList();
        SourceTimestamp = Text(Hunts.HuntFields.SourceTimestamp);
        SourceCategory = Text(Hunts.HuntFields.SourceCategory);
        SourceSummary = Text(Hunts.HuntFields.SourceSummary);
    }

    /// <summary>Raised by a built-in correlation hunt rather than a Sigma rule.</summary>
    public bool IsCorrelation { get; }

    /// <summary>A hunt's evidence (e.g. downloaded from / saved to / executed after), label and value; empty for Sigma.</summary>
    public IReadOnlyList<(string Label, string Value)> EvidenceChain { get; }

    // Key of the event a hunt detection is anchored on (the execution), copied by the hunt.
    public string SourceTimestamp { get; }
    public string SourceCategory { get; }
    public string SourceSummary { get; }

    public ActivityEvent Event { get; }
    public DateTime Timestamp => Event.Timestamp;
    public string Summary => Event.Summary ?? "";

    public string RuleId { get; }
    public string RuleTitle { get; }
    public SigmaLevel Level { get; }
    public string RuleStatus { get; }
    public IReadOnlyList<string> Tags { get; }
    public AttackTags Attack { get; }
    public string RuleAuthor { get; }
    /// <summary>Link to the rule (SigmaHQ). Shown with <see cref="RuleAuthor"/> for DRL 1.1 attribution.</summary>
    public string RuleUrl { get; }
    public string RuleDescription { get; }
    public string RuleFalsePositives { get; }
    public string RuleSource { get; }
    public string RuleOrigin { get; }

    // Key of the matched event-log record, copied by the scanner.
    public string LogName { get; }
    public string EventId { get; }
    public string RecordId { get; }
    public string MachineName { get; }
    public string Source { get; }

    /// <summary>Lower-case level, as Sigma writes it.</summary>
    public string LevelText => Level.ToString().ToLowerInvariant();

    /// <summary>Returns null when <paramref name="activityEvent"/> is not a Sigma detection.</summary>
    public static DetectionRecord? From(ActivityEvent activityEvent) =>
        DetectionEvents.IsDetection(activityEvent) ? new DetectionRecord(activityEvent) : null;

    /// <summary>All detections of <paramref name="events"/>, other events skipped.</summary>
    public static List<DetectionRecord> FromEvents(IEnumerable<ActivityEvent> events)
    {
        var records = new List<DetectionRecord>();
        foreach (var activityEvent in events)
        {
            if (From(activityEvent) is { } record)
                records.Add(record);
        }
        return records;
    }

    /// <summary>Case-insensitive search over rule, tags, host, channel and summary.</summary>
    public bool Matches(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return true;
        var needle = text.Trim();
        bool Has(string value) => value.Contains(needle, StringComparison.OrdinalIgnoreCase);
        return Has(RuleTitle) || Has(RuleId) || Has(Summary) || Has(MachineName) || Has(LogName) || Has(EventId)
            || Has(LevelText) || Tags.Any(Has) || EvidenceChain.Any(c => Has(c.Value));
    }

    /// <summary>A field value as display text, whatever its stored type (string, number, JSON element after a round trip).</summary>
    public static string FieldText(object? value) => SigmaEventView.ToText(value) ?? "";

    private string Text(string key) => FieldText(Event.Fields.GetValueOrDefault(key)).Trim();

    private static SigmaLevel ParseLevel(string value) =>
        Enum.TryParse<SigmaLevel>(value, ignoreCase: true, out var level) && Enum.IsDefined(level) ? level : SigmaLevel.Medium;
}
