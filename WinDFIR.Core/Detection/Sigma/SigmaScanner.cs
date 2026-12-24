using System.Globalization;
using WinDFIR.Core.Entities;
using WinDFIR.Core.Detection;
using Stopwatch = System.Diagnostics.Stopwatch;

namespace WinDFIR.Core.Detection.Sigma;

/// <summary>Result of one Sigma scan.</summary>
public sealed class SigmaScanResult
{
    public required IReadOnlyList<ActivityEvent> Detections { get; init; }

    /// <summary>Event-log events examined (events from other providers are skipped).</summary>
    public required int EventsScanned { get; init; }

    public required int RulesEvaluated { get; init; }

    /// <summary>Matches skipped because an identical detection (same rule, channel, record) was already present.</summary>
    public required int DuplicatesSkipped { get; init; }

    /// <summary>Regex evaluations abandoned after <see cref="SigmaFieldMatcher.RegexTimeout"/>; such values count as no match.</summary>
    public required int RegexTimeouts { get; init; }

    public required TimeSpan Elapsed { get; init; }

    public IReadOnlyDictionary<SigmaLevel, int> CountByLevel =>
        Detections.GroupBy(d => ParseLevel(d.Fields.GetValueOrDefault(SigmaScanner.FieldRuleLevel)))
            .ToDictionary(g => g.Key, g => g.Count());

    /// <summary>Rules ordered by severity, then hit count.</summary>
    public IReadOnlyList<(string RuleId, string Title, SigmaLevel Level, int Count)> TopRules(int take) =>
        Detections
            .GroupBy(d => SigmaEventView.ToText(d.Fields.GetValueOrDefault(SigmaScanner.FieldRuleId)) ?? "")
            .Select(g => (
                RuleId: g.Key,
                Title: SigmaEventView.ToText(g.First().Fields.GetValueOrDefault(SigmaScanner.FieldRuleTitle)) ?? g.Key,
                Level: ParseLevel(g.First().Fields.GetValueOrDefault(SigmaScanner.FieldRuleLevel)),
                Count: g.Count()))
            .OrderByDescending(r => r.Level).ThenByDescending(r => r.Count).ThenBy(r => r.Title, StringComparer.OrdinalIgnoreCase)
            .Take(take)
            .ToList();

    private static SigmaLevel ParseLevel(object? value) =>
        Enum.TryParse<SigmaLevel>(SigmaEventView.ToText(value), ignoreCase: true, out var level) ? level : SigmaLevel.Medium;
}

/// <summary>
/// Evaluates a <see cref="SigmaRuleSet"/> against event-log <see cref="ActivityEvent"/>s and produces one
/// <c>Detection</c> event per (rule, matched record). Rules are bucketed by channel so each event is only
/// tested against rules that can apply to it.
/// </summary>
public sealed class SigmaScanner
{
    public const string DetectionCategory = "Detection";
    /// <summary>Detections use the normalized action vocabulary (the index normalizer maps unknown actions to Query).</summary>
    public const string DetectionAction = "Query";
    public const string FieldDetector = "Detector";
    public const string DetectorSigma = "Sigma";
    public const string FieldRuleId = "RuleId";
    public const string FieldRuleTitle = "RuleTitle";
    public const string FieldRuleLevel = "RuleLevel";
    public const string FieldRuleStatus = "RuleStatus";
    public const string FieldRuleTags = "RuleTags";
    public const string FieldRuleAuthor = "RuleAuthor";
    public const string FieldRuleSource = "RuleSource";
    public const string FieldRuleOrigin = "RuleOrigin";
    public const string FieldRuleUrl = "RuleUrl";
    public const string FieldRuleDescription = "RuleDescription";
    public const string FieldRuleFalsePositives = "RuleFalsePositives";

    /// <summary>Rules bound to one EventID of a channel (most rules): key is channel + EventID.</summary>
    private readonly Dictionary<(string Channel, int EventId), List<(SigmaRule Rule, SigmaLogSourceAlternative Alt)>> _byChannelEvent =
        new(new ChannelEventComparer());

    /// <summary>Rules for every EventID of a channel (service rules).</summary>
    private readonly Dictionary<string, List<(SigmaRule Rule, SigmaLogSourceAlternative Alt)>> _byChannel =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Rules whose log source covers every channel (product-only rules).</summary>
    private readonly List<(SigmaRule Rule, SigmaLogSourceAlternative Alt)> _anyChannel = new();

    public SigmaScanner(SigmaRuleSet ruleSet)
        : this(ruleSet, ruleSet.Rules.SelectMany(rule => rule.Target.Alternatives.Select(alt => (rule, alt))))
    {
    }

    /// <summary>A scanner over explicit (rule, log source) pairs, e.g. rules re-targeted at a non event-log source.</summary>
    internal SigmaScanner(SigmaRuleSet ruleSet, IEnumerable<(SigmaRule Rule, SigmaLogSourceAlternative Alt)> targets)
    {
        RuleSet = ruleSet;
        foreach (var (rule, alternative) in targets)
        {
            if (alternative.Channels is null)
            {
                _anyChannel.Add((rule, alternative));
                continue;
            }
            foreach (var channel in alternative.Channels)
            {
                if (alternative.EventIds is null)
                {
                    Bucket(_byChannel, channel).Add((rule, alternative));
                    continue;
                }
                foreach (var eventId in alternative.EventIds)
                    Bucket(_byChannelEvent, (channel, eventId)).Add((rule, alternative));
            }
        }
    }

    public SigmaRuleSet RuleSet { get; }

    private static List<(SigmaRule, SigmaLogSourceAlternative)> Bucket<TKey>(
        Dictionary<TKey, List<(SigmaRule, SigmaLogSourceAlternative)>> buckets, TKey key) where TKey : notnull
    {
        if (!buckets.TryGetValue(key, out var list))
            buckets[key] = list = new List<(SigmaRule, SigmaLogSourceAlternative)>();
        return list;
    }

    private IEnumerable<(SigmaRule Rule, SigmaLogSourceAlternative Alt)> Candidates(SigmaEventView view)
    {
        if (view.EventId is { } eventId && _byChannelEvent.TryGetValue((view.Channel!, eventId), out var forEvent))
        {
            foreach (var candidate in forEvent)
                yield return candidate;
        }
        if (_byChannel.TryGetValue(view.Channel!, out var forChannel))
        {
            foreach (var candidate in forChannel)
                yield return candidate;
        }
        foreach (var candidate in _anyChannel)
            yield return candidate;
    }

    private sealed class ChannelEventComparer : IEqualityComparer<(string Channel, int EventId)>
    {
        public bool Equals((string Channel, int EventId) x, (string Channel, int EventId) y) =>
            x.EventId == y.EventId && string.Equals(x.Channel, y.Channel, StringComparison.OrdinalIgnoreCase);

        public int GetHashCode((string Channel, int EventId) key) =>
            HashCode.Combine(StringComparer.OrdinalIgnoreCase.GetHashCode(key.Channel), key.EventId);
    }

    /// <param name="events">Events to scan; non event-log events and existing detections are ignored.</param>
    /// <param name="existingDetections">Detections already present (e.g. from an earlier scan), used to avoid duplicates.</param>
    public SigmaScanResult Scan(IEnumerable<ActivityEvent> events, IEnumerable<ActivityEvent>? existingDetections = null,
        CancellationToken cancellationToken = default)
    {
        var stopwatch = Stopwatch.StartNew();
        var counters = new SigmaScanCounters();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (existingDetections is not null)
        {
            foreach (var existing in existingDetections)
            {
                if (IsDetection(existing))
                    seen.Add(DetectionKey(existing));
            }
        }

        var detections = new List<ActivityEvent>();
        var scanned = 0;
        var duplicates = 0;
        foreach (var activityEvent in events)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (DetectionEvents.IsDetection(activityEvent)) // Sigma matches and correlation hunts alike
                continue;

            var view = new SigmaEventView(activityEvent, counters);
            if (view.Channel is null)
                continue;
            scanned++;

            HashSet<SigmaRule>? matchedRules = null;
            foreach (var (rule, alternative) in Candidates(view))
            {
                if (matchedRules is not null && matchedRules.Contains(rule))
                    continue; // already matched through another alternative of the same rule
                view.FieldMap = alternative.FieldMap;
                if (!alternative.Applies(view) || !rule.Condition.Evaluate(view))
                    continue;

                (matchedRules ??= new HashSet<SigmaRule>(ReferenceEqualityComparer.Instance)).Add(rule);
                var detection = CreateDetection(rule, activityEvent);
                if (!seen.Add(DetectionKey(detection)))
                {
                    duplicates++;
                    continue;
                }
                detections.Add(detection);
            }
            view.FieldMap = null;
        }

        return new SigmaScanResult
        {
            Detections = detections,
            EventsScanned = scanned,
            RulesEvaluated = RuleSet.Rules.Count,
            DuplicatesSkipped = duplicates,
            RegexTimeouts = counters.RegexTimeouts,
            Elapsed = stopwatch.Elapsed
        };
    }

    /// <summary>True for a detection produced by this scanner (also after a snapshot round trip).</summary>
    public static bool IsDetection(ActivityEvent activityEvent) =>
        string.Equals(activityEvent.Category, DetectionCategory, StringComparison.Ordinal)
        && string.Equals(SigmaEventView.ToText(activityEvent.Fields.GetValueOrDefault(FieldDetector)), DetectorSigma, StringComparison.Ordinal);

    private static ActivityEvent CreateDetection(SigmaRule rule, ActivityEvent matched)
    {
        var fields = new Dictionary<string, object>
        {
            [FieldDetector] = DetectorSigma,
            [FieldRuleId] = rule.Id,
            [FieldRuleTitle] = rule.Title,
            [FieldRuleLevel] = rule.Level.ToString(),
            [FieldRuleStatus] = rule.Status ?? "",
            [FieldRuleTags] = string.Join(", ", rule.Tags),
            [FieldRuleAuthor] = rule.Author ?? "",
            [FieldRuleSource] = rule.SourcePath,
            [FieldRuleOrigin] = rule.Origin.ToString()
        };
        if (!string.IsNullOrWhiteSpace(rule.Url))
            fields[FieldRuleUrl] = rule.Url;
        if (!string.IsNullOrWhiteSpace(rule.Description))
            fields[FieldRuleDescription] = rule.Description;
        if (rule.FalsePositives.Count > 0)
            fields[FieldRuleFalsePositives] = string.Join("; ", rule.FalsePositives);

        foreach (var key in new[] { "LogName", "EventId", "RecordId", "MachineName", "Source" })
        {
            if (matched.Fields.TryGetValue(key, out var value) && value is not null)
                fields[key] = SigmaEventView.ToText(value) ?? "";
        }

        return new ActivityEvent
        {
            Timestamp = matched.Timestamp,
            Category = DetectionCategory,
            Action = DetectionAction,
            Evidence = matched.Evidence.ToList(),
            SubjectProcess = matched.SubjectProcess,
            SubjectUser = matched.SubjectUser,
            ObjectFile = matched.ObjectFile,
            ObjectRegistry = matched.ObjectRegistry,
            ObjectNetworkFlow = matched.ObjectNetworkFlow,
            Summary = $"[{rule.Level.ToString().ToLowerInvariant()}] {rule.Title}"
                + (string.IsNullOrWhiteSpace(matched.Summary) ? "" : " — " + matched.Summary),
            Fields = fields,
            Confidence = rule.Level >= SigmaLevel.High ? "High" : "Medium"
        };
    }

    /// <summary>Rule + channel + record identifies a match; timestamp is the fallback when RecordId is missing.</summary>
    public static string DetectionKey(ActivityEvent detection)
    {
        string Text(string key) => SigmaEventView.ToText(detection.Fields.GetValueOrDefault(key)) ?? "";
        var record = Text("RecordId");
        if (record.Length == 0)
            record = "t" + detection.Timestamp.Ticks.ToString(CultureInfo.InvariantCulture);
        return string.Join('', Text(FieldRuleId), Text("MachineName"), Text("LogName"), record, Text("EventId"));
    }
}
