using System.Globalization;
using WinDFIR.Core.Entities;

namespace WinDFIR.Core.Detection.Hunts;

/// <summary>
/// Fields a correlation detection carries besides the rule fields: the evidence chain (<c>Hunt*</c>) and the key
/// of the event it is anchored on (<c>Source*</c>), used to jump back to that event.
/// </summary>
public static class HuntFields
{
    public const string Prefix = "Hunt";
    public const string DownloadTime = "HuntDownloadTime";
    public const string DownloadUrl = "HuntDownloadUrl";
    public const string DownloadPath = "HuntDownloadPath";
    public const string DownloadBrowser = "HuntDownloadBrowser";
    public const string DownloadReferrer = "HuntDownloadReferrer";
    public const string DownloadSources = "HuntDownloadSources";
    public const string Persistence = "HuntPersistence";
    public const string PersistenceCommand = "HuntPersistenceCommand";
    public const string PersistenceTime = "HuntPersistenceTime";
    public const string PersistenceTimeSource = "HuntPersistenceTimeSource";
    public const string EarlierRun = "HuntEarlierRun";
    public const string ExecutionTime = "HuntExecutionTime";
    public const string ExecutionPath = "HuntExecutionPath";
    public const string ExecutionSources = "HuntExecutionSources";
    public const string Delay = "HuntDelay";

    public const string SourceTimestamp = "SourceTimestamp";
    public const string SourceCategory = "SourceCategory";
    public const string SourceSummary = "SourceSummary";

    /// <summary>Labels of the evidence-chain fields, in the order the Detections view shows them.</summary>
    public static readonly IReadOnlyList<(string Field, string Label)> Chain = new[]
    {
        (DownloadTime, "Downloaded (UTC)"),
        (DownloadUrl, "From URL"),
        (DownloadPath, "Saved to"),
        (DownloadBrowser, "Browser"),
        (DownloadReferrer, "Referrer"),
        (DownloadSources, "Download seen by"),
        (Persistence, "Persistence"),
        (PersistenceCommand, "Command"),
        (PersistenceTime, "Set up (UTC)"),
        (PersistenceTimeSource, "Set-up time from"),
        (ExecutionTime, "Executed (UTC)"),
        (ExecutionPath, "Executed path"),
        (ExecutionSources, "Seen by"),
        (Delay, "After"),
        (EarlierRun, "Also ran before (UTC)")
    };

    internal static void SetSource(Dictionary<string, object> fields, ActivityEvent source)
    {
        fields[SourceTimestamp] = source.Timestamp.ToString("O", CultureInfo.InvariantCulture);
        fields[SourceCategory] = source.Category;
        fields[SourceSummary] = source.Summary ?? "";
    }

    /// <summary>"45s", "3m 05s", "2h 10m", "3d 4h".</summary>
    public static string FormatDelay(TimeSpan delay)
    {
        if (delay < TimeSpan.Zero)
            delay = TimeSpan.Zero;
        if (delay < TimeSpan.FromMinutes(1))
            return $"{(int)delay.TotalSeconds}s";
        if (delay < TimeSpan.FromHours(1))
            return $"{(int)delay.TotalMinutes}m {delay.Seconds:00}s";
        if (delay < TimeSpan.FromDays(1))
            return $"{(int)delay.TotalHours}h {delay.Minutes:00}m";
        return $"{(int)delay.TotalDays}d {delay.Hours}h";
    }
}
