using WinDFIR.Core.Analysis;
using WinDFIR.Core.Entities;

namespace WinDFIR.Core.Detection.Hunts;

/// <summary>
/// One persistence entry that starts a program: how (<see cref="Mechanism"/>, <see cref="Name"/>), what it runs,
/// and when it was set up according to <see cref="TimeSource"/>. <see cref="ExactTime"/> is false when the time
/// only bounds the set-up (a registry key's last write, a file's write time, an author-written date).
/// </summary>
public sealed record PersistenceObservation(
    DateTime SetupUtc,
    bool ExactTime,
    string TimeSource,
    string Mechanism,
    string Technique,
    string Name,
    string Command,
    CommandTarget Target,
    ActivityEvent Event);

/// <summary>
/// Pulls persistence entries out of the events of different artifacts: Run keys (offline hive, live registry,
/// Sysmon 13), services (offline hive, System 7045, Security 4697), scheduled tasks (task XML with the TaskCache
/// creation time, Security 4698) and Startup folders. WMI subscriptions are not included: their consumer command
/// is not parsed.
/// </summary>
public static class PersistenceEvidence
{
    public const string RunKey = "Run key";
    public const string Service = "Service";
    public const string ScheduledTask = "Scheduled task";
    public const string StartupFolder = "Startup folder";

    private const string TechniqueRunKey = "attack.t1547.001";
    private const string TechniqueService = "attack.t1543.003";
    private const string TechniqueTask = "attack.t1053.005";

    /// <summary>Longest task XML searched for its command (characters).</summary>
    private const int MaxTaskXmlLength = 64 * 1024;

    /// <summary>
    /// Every persistence entry in <paramref name="events"/>. Services are gathered per service (the hive gives one
    /// event per value), and a scheduled task's set-up time is the TaskCache creation time when the hive has it.
    /// </summary>
    public static List<PersistenceObservation> FromEvents(IReadOnlyList<ActivityEvent> events, CancellationToken cancellationToken = default)
    {
        var found = new List<PersistenceObservation>();
        var taskCreated = TaskCacheCreationTimes(events);
        for (var n = 0; n < events.Count; n++)
        {
            if ((n & 0xFFF) == 0)
                cancellationToken.ThrowIfCancellationRequested();
            var e = events[n];
            if (DetectionEvents.IsDetection(e))
                continue;
            if (From(e, taskCreated) is { } observation)
                found.Add(observation);
        }
        return found;
    }

    private static PersistenceObservation? From(ActivityEvent e, IReadOnlyDictionary<string, DateTime> taskCreated)
    {
        if (Has(e, "LogName"))
            return FromEventLog(e);

        if (string.Equals(e.Category, "Registry", StringComparison.Ordinal))
            return FromRegistry(e);

        if (string.Equals(e.Category, "Persistence", StringComparison.Ordinal) && e.Evidence.Count > 0)
        {
            switch (e.Evidence[0].Source)
            {
                case "ScheduledTask":
                {
                    var name = Text(e, "TaskName");
                    var command = Text(e, "ExecCommand");
                    if (CommandTarget.Parse(command) is not { } target)
                        return null;
                    if (taskCreated.TryGetValue(name, out var created))
                        return new(created, true, "TaskCache creation time", ScheduledTask, TechniqueTask, name, command, target, e);
                    var (setup, timeFrom) = TaskSetupTime(e);
                    return new(setup, false, timeFrom, ScheduledTask, TechniqueTask, name, command, target, e);
                }
                case "StartupFolder":
                {
                    var command = Text(e, "TargetPath") is { Length: > 0 } lnkTarget ? lnkTarget : Text(e, "EntryPath");
                    if (CommandTarget.Parse(Quote(command), Text(e, "User")) is not { } target)
                        return null;
                    return new(ExecutionEvidence.ToUtc(e.Timestamp), false, "Startup entry last written",
                        StartupFolder, TechniqueRunKey, $"{Text(e, "User")}: {Text(e, "EntryName")}", command, target, e);
                }
            }
        }
        return null;
    }

    private static PersistenceObservation? FromRegistry(ActivityEvent e)
    {
        var query = Text(e, "QueryName");
        var scope = CrossSourceRunKeyAnalyzer.MapRunScope(query) ?? (query switch
        {
            "RunOnce" => "HKLM",
            "User RunOnce" => "HKCU",
            _ => null
        });
        if (scope is not null)
        {
            var command = Value(e);
            var user = scope == "HKCU" ? HiveUser(e) : null;
            if (CommandTarget.Parse(command, user) is not { } target)
                return null;
            var once = query.Contains("RunOnce", StringComparison.OrdinalIgnoreCase) ? "RunOnce" : "Run";
            var who = user is null ? scope : $"{scope} ({user})";
            return new(ExecutionEvidence.ToUtc(e.Timestamp), false, "registry key last written",
                RunKey, TechniqueRunKey, $"{who} {once} \"{Text(e, "ValueName")}\"", command, target, e);
        }

        if (string.Equals(query, "Services", StringComparison.OrdinalIgnoreCase)
            && Text(e, "ValueName").Equals("ImagePath", StringComparison.OrdinalIgnoreCase))
        {
            var command = Text(e, "ValueText") is { Length: > 0 } text ? text : OfflineValueDecoder.DecodeUtf16(Text(e, "ServiceImagePath"));
            if (CommandTarget.Parse(command) is not { } target)
                return null;
            return new(ExecutionEvidence.ToUtc(e.Timestamp), false, "service key last written",
                Service, TechniqueService, Text(e, "ServiceName"), command, target, e);
        }
        return null;
    }

    private static PersistenceObservation? FromEventLog(ActivityEvent e)
    {
        var log = Text(e, "LogName");
        var id = Text(e, "EventId");
        var at = ExecutionEvidence.ToUtc(e.Timestamp);

        if (id == "7045" && log.Equals("System", StringComparison.OrdinalIgnoreCase)
            || id == "4697" && log.Equals("Security", StringComparison.OrdinalIgnoreCase))
        {
            var command = id == "7045" ? Text(e, "ImagePath") : Text(e, "ServiceFileName");
            if (CommandTarget.Parse(command) is not { } target)
                return null;
            return new(at, true, $"{log} event {id} (service installed)", Service, TechniqueService, Text(e, "ServiceName"), command, target, e);
        }

        if (id == "4698" && log.Equals("Security", StringComparison.OrdinalIgnoreCase))
        {
            var command = TaskXmlCommand(Text(e, "TaskContent"));
            if (CommandTarget.Parse(command) is not { } target)
                return null;
            return new(at, true, "Security event 4698 (task created)", ScheduledTask, TechniqueTask, Text(e, "TaskName"), command!, target, e);
        }

        if (id == "13" && log.Contains("Sysmon", StringComparison.OrdinalIgnoreCase))
        {
            var key = Text(e, "TargetObject");
            if (!key.Contains(@"\CurrentVersion\Run\", StringComparison.OrdinalIgnoreCase)
                && !key.Contains(@"\CurrentVersion\RunOnce\", StringComparison.OrdinalIgnoreCase))
                return null;
            var command = Text(e, "Details");
            if (CommandTarget.Parse(command) is not { } target)
                return null;
            return new(at, true, "Sysmon event 13 (registry value set)", RunKey, TechniqueRunKey, key, command, target, e);
        }
        return null;
    }

    /// <summary>
    /// Set-up time of a task without a TaskCache entry. The event time is the RegistrationDate or earliest trigger,
    /// both written by the task's author: a date after the definition file was written (or in the future) would hide
    /// every run, so the earlier of the two is used, and an author date in the future with no file time means unknown.
    /// </summary>
    private static (DateTime SetupUtc, string TimeFrom) TaskSetupTime(ActivityEvent e)
    {
        var authored = ExecutionEvidence.ToUtc(e.Timestamp);
        var what = Text(e, "RegistrationDate").Length > 0 ? "task RegistrationDate (set by the task's author)" : "task trigger date (set by the task's author)";
        if (ExecutionEvidence.ParseUtc(Text(e, "TaskFileWrittenUtc")) is { } written && written <= authored)
            return (written, written == authored ? "task file last written" : "task file last written (the author's date is later)");
        if (!Has(e, "TaskFileWrittenUtc") && authored > DateTime.UtcNow)
            return (UnknownSetup, "unknown (the author's date is in the future)");
        return (authored, what);
    }

    /// <summary>Set-up time when nothing trustworthy is known: any recorded run counts.</summary>
    public static readonly DateTime UnknownSetup = DateTime.SpecifyKind(DateTime.MinValue, DateTimeKind.Utc);

    /// <summary>Task path → creation time from TaskCache (<c>Path</c> and <c>DynamicInfo</c> values of one task key).</summary>
    private static Dictionary<string, DateTime> TaskCacheCreationTimes(IReadOnlyList<ActivityEvent> events)
    {
        var pathByGuid = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var createdByGuid = new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);
        foreach (var e in events)
        {
            if (Text(e, "TaskCache_Guid") is not { Length: > 0 } guid || Has(e, "LogName"))
                continue;
            if (Text(e, "TaskCache_Path") is { Length: > 0 } path)
                pathByGuid[guid] = path;
            if (ExecutionEvidence.ParseUtc(Text(e, "TaskCache_CreatedUtc")) is { } created)
                createdByGuid[guid] = created;
        }
        var byPath = new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);
        foreach (var (guid, path) in pathByGuid)
        {
            if (createdByGuid.TryGetValue(guid, out var created))
                byPath[path] = created;
        }
        return byPath;
    }

    /// <summary>The first <c>&lt;Command&gt;</c> of a task definition (Security 4698 TaskContent), unescaped.</summary>
    internal static string? TaskXmlCommand(string xml)
    {
        if (string.IsNullOrEmpty(xml))
            return null;
        if (xml.Length > MaxTaskXmlLength)
            xml = xml[..MaxTaskXmlLength];
        var start = xml.IndexOf("<Command>", StringComparison.OrdinalIgnoreCase);
        if (start < 0)
            return null;
        start += "<Command>".Length;
        var end = xml.IndexOf("</Command>", start, StringComparison.OrdinalIgnoreCase);
        if (end < 0)
            return null;
        var command = System.Net.WebUtility.HtmlDecode(xml[start..end]).Trim();
        var args = ArgumentsOf(xml);
        return command.Length == 0 ? null : Quote(command) + (args.Length > 0 ? " " + args : "");
    }

    private static string ArgumentsOf(string xml)
    {
        var start = xml.IndexOf("<Arguments>", StringComparison.OrdinalIgnoreCase);
        if (start < 0)
            return "";
        start += "<Arguments>".Length;
        var end = xml.IndexOf("</Arguments>", start, StringComparison.OrdinalIgnoreCase);
        return end < 0 ? "" : System.Net.WebUtility.HtmlDecode(xml[start..end]).Trim();
    }

    /// <summary>A path with no arguments, quoted so spaces stay part of it.</summary>
    private static string Quote(string path) => path.StartsWith('"') ? path : "\"" + path + "\"";

    /// <summary>A Run value's command: the decoded text when the hive provider has it, else the value data.</summary>
    private static string Value(ActivityEvent e) =>
        Text(e, "ValueText") is { Length: > 0 } text ? text : OfflineValueDecoder.DecodeUtf16(Text(e, "ValueData"));

    /// <summary>
    /// Profile folder name of a user hive: the hive provider's <c>HiveUser</c> (it also resolves collected
    /// <c>NTUSER_&lt;SID&gt;.dat</c> files through the ProfileList), else the folder of an <c>NTUSER.DAT</c> path
    /// (<c>C:\Users\bob\NTUSER.DAT</c> → bob).
    /// </summary>
    private static string? HiveUser(ActivityEvent e)
    {
        if (Text(e, "HiveUser") is { Length: > 0 } user)
            return user;
        var hive = Text(e, "HivePath");
        if (!hive.EndsWith("NTUSER.DAT", StringComparison.OrdinalIgnoreCase))
            return null;
        var parts = hive.Split('\\', '/');
        return parts.Length >= 2 && parts[^2].Length > 0 ? parts[^2] : null;
    }

    private static bool Has(ActivityEvent e, string field) => e.Fields.ContainsKey(field);

    private static string Text(ActivityEvent e, string field) => BrowserDownload.Text(e, field);
}
