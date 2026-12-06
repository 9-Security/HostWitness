using WinDFIR.Core.Detection.Sigma;
using WinDFIR.Core.Entities;

namespace WinDFIR.Core.Detection.Hunts;

/// <summary>
/// Field names of a browser download event (<c>Category = Browser</c>), written by the browser history provider
/// and read by the hunts. A download is recognised by <see cref="FieldTargetPath"/>, not by its Action: actions are
/// normalised when indexed ("Download" becomes "Query").
/// </summary>
public static class BrowserDownload
{
    public const string Category = "Browser";
    public const string Action = "Download";

    /// <summary>Where the browser saved the file (full local path).</summary>
    public const string FieldTargetPath = "DownloadTargetPath";
    /// <summary>Final URL of the download (after redirects).</summary>
    public const string FieldUrl = "DownloadUrl";
    public const string FieldReferrer = "DownloadReferrer";
    public const string FieldTabUrl = "DownloadTabUrl";
    /// <summary>When the download finished (ISO-8601 UTC); the event timestamp is when it started.</summary>
    public const string FieldEndTime = "DownloadEndTime";
    public const string FieldState = "DownloadState";
    public const string FieldDangerType = "DownloadDangerType";
    public const string FieldMimeType = "DownloadMimeType";
    public const string FieldReceivedBytes = "DownloadReceivedBytes";

    public static bool Is(ActivityEvent activityEvent) =>
        string.Equals(activityEvent.Category, Category, StringComparison.Ordinal)
        && !string.IsNullOrWhiteSpace(Text(activityEvent, FieldTargetPath));

    public static string Text(ActivityEvent activityEvent, string field) =>
        SigmaEventView.ToText(activityEvent.Fields.GetValueOrDefault(field))?.Trim() ?? "";
}
