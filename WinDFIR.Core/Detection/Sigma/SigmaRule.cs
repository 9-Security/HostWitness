namespace WinDFIR.Core.Detection.Sigma;

/// <summary>Sigma rule severity (<c>level</c>). Ordered so a higher value is more severe.</summary>
public enum SigmaLevel
{
    Informational = 0,
    Low = 1,
    Medium = 2,
    High = 3,
    Critical = 4
}

/// <summary>Where a rule was loaded from.</summary>
public enum SigmaRuleOrigin
{
    /// <summary>The curated SigmaHQ set embedded in HostWitness.</summary>
    BuiltIn,

    /// <summary>A rules folder supplied by the analyst.</summary>
    UserFolder
}

/// <summary>
/// A parsed, compiled Sigma rule. Rules are data from untrusted sources (a user-supplied folder may contain
/// anything), so compilation rejects every construct this engine does not implement rather than guessing.
/// </summary>
public sealed class SigmaRule
{
    public required string Id { get; init; }
    public required string Title { get; init; }
    public string? Status { get; init; }
    public string? Description { get; init; }
    public string? Author { get; init; }
    public required SigmaLevel Level { get; init; }
    public IReadOnlyList<string> Tags { get; init; } = Array.Empty<string>();
    public IReadOnlyList<string> References { get; init; } = Array.Empty<string>();
    public IReadOnlyList<string> FalsePositives { get; init; } = Array.Empty<string>();

    /// <summary>Path relative to the rule root (folder or embedded set), used to identify the rule in reports.</summary>
    public required string SourcePath { get; init; }

    public required SigmaRuleOrigin Origin { get; init; }

    /// <summary>Link to the rule's published source (built-in rules), kept in detections for DRL attribution.</summary>
    public string? Url { get; internal set; }

    /// <summary>The log channels/EventIDs (and field renames) this rule applies to.</summary>
    internal SigmaLogSourceTarget Target { get; init; } = null!;

    /// <summary>The compiled detection: true when an event matches.</summary>
    internal SigmaConditionNode Condition { get; init; } = null!;

    /// <summary>The rule's <c>logsource</c> category in lower case (process_creation, ...), or null for service rules.</summary>
    internal string? Category { get; init; }

    /// <summary>Every event field the detection reads; keyword searches read all fields and are not listed.</summary>
    internal IReadOnlySet<string> Fields { get; init; } = new HashSet<string>();
}

/// <summary>A rule file that could not be loaded, with the reason.</summary>
public sealed record SigmaRuleLoadIssue(string SourcePath, SigmaRuleOrigin Origin, string Reason);

/// <summary>Thrown while compiling a rule; the loader turns it into a <see cref="SigmaRuleLoadIssue"/>.</summary>
public sealed class SigmaRuleException : Exception
{
    public SigmaRuleException(string message) : base(message)
    {
    }
}
