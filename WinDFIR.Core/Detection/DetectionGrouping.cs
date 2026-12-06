using WinDFIR.Core.Detection.Sigma;

namespace WinDFIR.Core.Detection;

/// <summary>How the Detections view groups hits.</summary>
public enum DetectionGroupBy
{
    Rule,
    Level,
    Tactic,
    Technique,
    Host
}

/// <summary>One group of detections (one rule, one level, one ATT&amp;CK tactic, ...).</summary>
public sealed class DetectionGroup
{
    public required string Key { get; init; }
    public required string Label { get; init; }
    public required IReadOnlyList<DetectionRecord> Records { get; init; }

    public int Count => Records.Count;
    public SigmaLevel MaxLevel => Records.Max(r => r.Level);
    public string MaxLevelText => MaxLevel.ToString().ToLowerInvariant();
    public int RuleCount => Records.Select(r => r.RuleId).Distinct(StringComparer.OrdinalIgnoreCase).Count();
    public int HostCount => Records.Select(r => r.MachineName).Distinct(StringComparer.OrdinalIgnoreCase).Count();
    public DateTime FirstSeen => Records.Min(r => r.Timestamp);
    public DateTime LastSeen => Records.Max(r => r.Timestamp);
}

/// <summary>Filtering and grouping for the Detections view. Pure functions, so the view model stays thin.</summary>
public static class DetectionGrouping
{
    public const string NoTacticLabel = "(no ATT&CK tactic)";
    public const string NoTechniqueLabel = "(no ATT&CK technique)";
    public const string UnknownHostLabel = "(unknown host)";

    /// <param name="minLevel">Drop detections below this level; null keeps all.</param>
    /// <param name="text">Free-text search (<see cref="DetectionRecord.Matches"/>); empty keeps all.</param>
    public static List<DetectionRecord> Filter(IEnumerable<DetectionRecord> records, SigmaLevel? minLevel, string? text) =>
        records.Where(r => (minLevel is null || r.Level >= minLevel) && r.Matches(text ?? "")).ToList();

    /// <summary>
    /// Groups <paramref name="records"/>. A detection with several ATT&amp;CK tactics (or techniques) appears in each
    /// of those groups, so group counts can add up to more than the number of detections. Records inside a group
    /// are newest first.
    /// </summary>
    public static List<DetectionGroup> Group(IEnumerable<DetectionRecord> records, DetectionGroupBy groupBy)
    {
        var buckets = new Dictionary<string, (string Label, List<DetectionRecord> Records)>(StringComparer.OrdinalIgnoreCase);
        foreach (var record in records)
        {
            foreach (var (key, label) in KeysOf(record, groupBy))
            {
                if (!buckets.TryGetValue(key, out var bucket))
                    buckets[key] = bucket = (label, new List<DetectionRecord>());
                bucket.Records.Add(record);
            }
        }

        var groups = buckets.Select(kv => new DetectionGroup
        {
            Key = kv.Key,
            Label = kv.Value.Label,
            Records = kv.Value.Records.OrderByDescending(r => r.Timestamp).ToList()
        });
        return Order(groups, groupBy).ToList();
    }

    private static IEnumerable<(string Key, string Label)> KeysOf(DetectionRecord record, DetectionGroupBy groupBy)
    {
        switch (groupBy)
        {
            case DetectionGroupBy.Rule:
                yield return (record.RuleId.Length > 0 ? record.RuleId : record.RuleTitle, record.RuleTitle);
                break;
            case DetectionGroupBy.Level:
                yield return (record.LevelText, record.LevelText);
                break;
            case DetectionGroupBy.Tactic:
                if (record.Attack.Tactics.Count == 0)
                    yield return ("", NoTacticLabel);
                foreach (var tactic in record.Attack.Tactics)
                    yield return (tactic, AttackTags.TacticDisplayName(tactic));
                break;
            case DetectionGroupBy.Technique:
                if (record.Attack.Techniques.Count == 0)
                    yield return ("", NoTechniqueLabel);
                foreach (var technique in record.Attack.Techniques)
                    yield return (technique, technique);
                break;
            case DetectionGroupBy.Host:
                yield return (record.MachineName, record.MachineName.Length > 0 ? record.MachineName : UnknownHostLabel);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(groupBy), groupBy, null);
        }
    }

    private static IEnumerable<DetectionGroup> Order(IEnumerable<DetectionGroup> groups, DetectionGroupBy groupBy) => groupBy switch
    {
        DetectionGroupBy.Level => groups.OrderByDescending(g => g.MaxLevel),
        // Kill-chain order; the "no tactic" bucket (empty key) last.
        DetectionGroupBy.Tactic => groups.OrderBy(g => g.Key.Length == 0)
            .ThenBy(g => AttackTags.TacticRank(g.Key)).ThenBy(g => g.Key, StringComparer.OrdinalIgnoreCase),
        DetectionGroupBy.Technique => groups.OrderBy(g => g.Key.Length == 0)
            .ThenByDescending(g => g.MaxLevel).ThenByDescending(g => g.Count).ThenBy(g => g.Key, StringComparer.OrdinalIgnoreCase),
        _ => groups.OrderByDescending(g => g.MaxLevel).ThenByDescending(g => g.Count)
            .ThenBy(g => g.Label, StringComparer.OrdinalIgnoreCase)
    };
}
