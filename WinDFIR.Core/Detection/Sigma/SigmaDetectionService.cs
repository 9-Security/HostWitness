using System.Globalization;
using System.Text;
using static System.FormattableString;
using WinDFIR.Core.Entities;
using WinDFIR.Core.Index;

namespace WinDFIR.Core.Detection.Sigma;

/// <summary>
/// Front door for the UI and the Agent: load rules, scan an index, describe the result. Keeps the host code
/// to a few calls and gives both hosts identical summaries and manifest metadata.
/// </summary>
public static class SigmaDetectionService
{
    /// <summary>Manifest key under which scan metadata is recorded in a snapshot.</summary>
    public const string ManifestKey = "sigmaScan";

    /// <summary>
    /// Scans every event in <paramref name="index"/>. Detections already in the index are passed to the
    /// scanner so a re-scan does not duplicate them. The returned detections are not added to the index.
    /// </summary>
    public static SigmaScanResult ScanIndex(IActivityIndex index, SigmaScanner scanner, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(index);
        ArgumentNullException.ThrowIfNull(scanner);

        var events = index.GetEventsByTimeRange(DateTime.MinValue, DateTime.MaxValue).ToList();
        var existing = index.GetEventsByCategory(SigmaScanner.DetectionCategory).ToList();
        return scanner.Scan(events, existing, cancellationToken);
    }

    /// <summary>Scan metadata for the snapshot manifest (rule provenance, counts, load issues).</summary>
    public static Dictionary<string, object?> BuildManifestEntry(SigmaRuleSet ruleSet, SigmaScanResult result)
    {
        ArgumentNullException.ThrowIfNull(ruleSet);
        ArgumentNullException.ThrowIfNull(result);

        var entry = new Dictionary<string, object?>
        {
            ["scannedUtc"] = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture),
            ["rulesLoaded"] = ruleSet.Rules.Count,
            ["rulesSkipped"] = ruleSet.Issues.Count,
            ["userRuleFolders"] = ruleSet.Folders.Count,
            ["builtInRulesOverridden"] = ruleSet.OverriddenBuiltInRules.Count,
            ["eventsScanned"] = result.EventsScanned,
            ["detections"] = result.Detections.Count,
            ["duplicatesSkipped"] = result.DuplicatesSkipped,
            ["regexTimeouts"] = result.RegexTimeouts,
            ["byLevel"] = Enum.GetValues<SigmaLevel>()
                .ToDictionary(l => l.ToString().ToLowerInvariant(), l => result.CountByLevel.GetValueOrDefault(l))
        };
        if (ruleSet.BuiltIn is { } builtIn)
        {
            entry["builtInRules"] = new Dictionary<string, object?>
            {
                ["source"] = builtIn.Source,
                ["release"] = builtIn.Release,
                ["commit"] = builtIn.Commit,
                ["license"] = builtIn.License,
                ["ruleCount"] = builtIn.RuleCount
            };
        }
        return entry;
    }

    /// <summary>
    /// Replaces control characters (newlines, tabs, ANSI escapes) in rule-derived text with spaces, so a hostile
    /// rule cannot forge console or tab-separated output lines.
    /// </summary>
    public static string Sanitize(string? text)
    {
        if (string.IsNullOrEmpty(text))
            return string.Empty;
        return string.Create(text.Length, text, static (span, source) =>
        {
            for (var i = 0; i < source.Length; i++)
                span[i] = char.IsControl(source[i]) ? ' ' : source[i];
        });
    }

    /// <summary>Plain-text summary for a dialog or the console.</summary>
    public static string FormatSummary(SigmaRuleSet ruleSet, SigmaScanResult result, int topRules = 10, int maxIssues = 10)
    {
        ArgumentNullException.ThrowIfNull(ruleSet);
        ArgumentNullException.ThrowIfNull(result);

        var sb = new StringBuilder();
        sb.AppendLine(
            Invariant($"Rules: {ruleSet.Rules.Count} loaded, {ruleSet.Issues.Count} skipped") +
            (ruleSet.BuiltIn is { } b ? $" (built-in SigmaHQ {b.Release})" : "") +
            (ruleSet.Folders.Count > 0 ? Invariant($", {ruleSet.Folders.Count} user folder(s)") : ""));
        sb.AppendLine(CultureInfo.InvariantCulture,
            $"Event-log events scanned: {result.EventsScanned:N0} in {result.Elapsed.TotalSeconds:0.0}s");
        sb.AppendLine(Invariant($"New detections: {result.Detections.Count:N0}") +
            (result.DuplicatesSkipped > 0 ? Invariant($" ({result.DuplicatesSkipped:N0} already present, not repeated)") : ""));

        if (result.Detections.Count > 0)
        {
            var levels = result.CountByLevel;
            sb.AppendLine("  " + string.Join("  ", Enum.GetValues<SigmaLevel>().OrderByDescending(l => l)
                .Where(levels.ContainsKey)
                .Select(l => Invariant($"{l}: {levels[l]:N0}"))));
            sb.AppendLine();
            sb.AppendLine("Top rules:");
            foreach (var (_, title, level, count) in result.TopRules(topRules))
                sb.AppendLine(CultureInfo.InvariantCulture, $"  [{level.ToString().ToLowerInvariant()}] {Sanitize(title)} ×{count:N0}");
        }

        if (result.RegexTimeouts > 0)
        {
            sb.AppendLine();
            sb.AppendLine(CultureInfo.InvariantCulture,
                $"Warning: {result.RegexTimeouts:N0} regex evaluation(s) timed out and were treated as no match.");
        }

        if (ruleSet.OverriddenBuiltInRules.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine(Invariant($"Built-in rules replaced by your rules with the same id ({ruleSet.OverriddenBuiltInRules.Count}):"));
            foreach (var rule in ruleSet.OverriddenBuiltInRules.Take(maxIssues))
                sb.AppendLine($"  {Sanitize(rule.Title)} ({rule.Id})");
            if (ruleSet.OverriddenBuiltInRules.Count > maxIssues)
                sb.AppendLine(Invariant($"  ... and {ruleSet.OverriddenBuiltInRules.Count - maxIssues} more"));
        }

        var userIssues = ruleSet.Issues.Where(i => i.Origin == SigmaRuleOrigin.UserFolder).ToList();
        if (userIssues.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine(CultureInfo.InvariantCulture, $"Skipped rule files ({userIssues.Count}):");
            foreach (var issue in userIssues.Take(maxIssues))
                sb.AppendLine($"  {Sanitize(issue.SourcePath)}: {Sanitize(issue.Reason)}");
            if (userIssues.Count > maxIssues)
                sb.AppendLine(CultureInfo.InvariantCulture, $"  ... and {userIssues.Count - maxIssues} more");
        }

        sb.AppendLine();
        sb.Append("Sigma matches are leads, not verdicts: review each against the source event and the rule's false positives.");
        return sb.ToString();
    }
}
