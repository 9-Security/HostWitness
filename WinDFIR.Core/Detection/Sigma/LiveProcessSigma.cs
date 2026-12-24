using System.Globalization;
using WinDFIR.Core.Entities;

namespace WinDFIR.Core.Detection.Sigma;

/// <summary>
/// Presents the live process provider's start events to Sigma <c>process_creation</c> rules, so those rules run on
/// every new process without Sysmon or process-creation auditing. The provider polls, so a process that lives
/// shorter than its interval is never seen.
/// </summary>
/// <remarks>
/// A rule is used only when every field it reads is one the provider records. A rule's filters usually name the
/// fields that clear a benign case (ParentCommandLine, CurrentDirectory, ...); evaluated against an event without
/// such a field, the filter cannot clear anything and the rule fires falsely. Rules that read other fields are
/// skipped and counted instead.
/// </remarks>
public static class LiveProcessSigma
{
    /// <summary>Channel name given to the presented events; not a real event log.</summary>
    public const string Channel = "HostWitness/LiveProcess";
    public const int EventId = 1;
    private const string ProcessCreation = "process_creation";
    private const string LiveProcessSource = "LiveProcessProvider";

    /// <summary>Sigma field → live process field it is read from.</summary>
    private static readonly (string Sigma, string Source)[] FieldSources =
    {
        ("Image", "ImagePath"),
        ("CommandLine", "CommandLine"),
        ("ParentImage", "ParentImagePath"),
        ("ParentCommandLine", "ParentCommandLine"),
        ("User", "UserName"),
        ("ProcessId", "ProcessId"),
        ("ParentProcessId", "ParentProcessId"),
        ("Company", "Company"),
        ("Product", "Product"),
        ("Description", "FileDescription"),
        ("OriginalFileName", "OriginalFileName")
    };

    /// <summary>
    /// Fields a presented event can carry; <c>IntegrityLevel</c> and <c>Hashes</c> are derived. <c>Hashes</c> holds
    /// SHA256 only, so rules matching another algorithm (<c>Hashes.IMPHASH</c>, see the rule parser) are skipped.
    /// </summary>
    public static readonly IReadOnlySet<string> AvailableFields = new HashSet<string>(
        FieldSources.Select(f => f.Sigma).Concat(new[] { "IntegrityLevel", "Hashes", "Hashes.SHA256" }), StringComparer.OrdinalIgnoreCase);

    /// <summary>Process-creation rules this source can evaluate, and those skipped because they read other fields.</summary>
    public static (IReadOnlyList<SigmaRule> Usable, IReadOnlyList<SigmaRule> Skipped) Partition(SigmaRuleSet ruleSet)
    {
        var usable = new List<SigmaRule>();
        var skipped = new List<SigmaRule>();
        foreach (var rule in ruleSet.Rules.Where(r => r.Category == ProcessCreation))
            (rule.Fields.All(AvailableFields.Contains) ? usable : skipped).Add(rule);
        return (usable, skipped);
    }

    internal static SigmaScanner CreateScanner(IReadOnlyList<SigmaRule> usable)
    {
        var target = new SigmaLogSourceAlternative
        {
            Channels = new HashSet<string>(new[] { Channel }, StringComparer.OrdinalIgnoreCase),
            EventIds = new HashSet<int> { EventId }
        };
        return new SigmaScanner(SigmaRuleSet.FromRules(usable), usable.Select(rule => (rule, target)));
    }

    public static bool IsLiveProcessStart(ActivityEvent e) =>
        e.Category == "Process" && e.Action == "Start" && e.SubjectProcess is not null
        && e.Evidence.Count > 0 && e.Evidence[0].Source == LiveProcessSource;

    /// <summary>The start event under Sigma field names, or null when it is not a live process start.</summary>
    public static ActivityEvent? ToSigmaEvent(ActivityEvent start)
    {
        if (!IsLiveProcessStart(start))
            return null;
        var key = start.SubjectProcess!.Value;
        var fields = new Dictionary<string, object>
        {
            ["LogName"] = Channel,
            ["EventId"] = EventId,
            ["RecordId"] = string.Create(CultureInfo.InvariantCulture, $"{key.ProcessId}@{key.CreateTime.Ticks}"),
            ["Source"] = LiveProcessSource,
            // The live provider only sees the host it runs on; the Detections view groups and counts by host.
            ["MachineName"] = Environment.MachineName
        };
        foreach (var (sigma, source) in FieldSources)
        {
            if (Text(start, source) is { Length: > 0 } value && value != "Unknown")
                fields[sigma] = value;
        }
        if (IntegrityLevel(Text(start, "Integrity")) is { } integrity)
            fields["IntegrityLevel"] = integrity;
        if (Text(start, "Hash") is { Length: 64 } sha256)
            fields["Hashes"] = "SHA256=" + sha256.ToUpperInvariant();

        return new ActivityEvent
        {
            Timestamp = start.Timestamp,
            Category = start.Category,
            Action = start.Action,
            Evidence = start.Evidence.ToList(),
            SubjectProcess = start.SubjectProcess,
            SubjectUser = start.SubjectUser,
            Summary = start.Summary,
            Fields = fields,
            Confidence = start.Confidence
        };
    }

    /// <summary>Sysmon's names: Medium Plus is reported as Medium; unknown labels are left out.</summary>
    private static string? IntegrityLevel(string label) => label switch
    {
        "Untrusted" or "Low" or "Medium" or "High" or "System" => label,
        "MediumPlus" => "Medium",
        _ => null
    };

    private static string Text(ActivityEvent e, string field) =>
        SigmaEventView.ToText(e.Fields.GetValueOrDefault(field))?.Trim() ?? string.Empty;
}
