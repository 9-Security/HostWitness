using WinDFIR.Core.Entities;

namespace WinDFIR.Core.Detection.Hunts;

/// <summary>
/// One download of a file to <see cref="Path"/>: when it started, where from, and which artifacts record it.
/// <see cref="Event"/> is the primary record (the browser download when there is one). <see cref="TimeFrom"/> says
/// where the time comes from; only a MOTW file's creation time is approximate.
/// </summary>
public sealed class DownloadObservation
{
    public required DateTime StartUtc { get; init; }
    /// <summary>When the download finished, or <see cref="StartUtc"/> when unknown.</summary>
    public required DateTime EndUtc { get; init; }
    public required string Path { get; init; }
    public required string NormalizedPath { get; init; }
    public required ActivityEvent Event { get; init; }
    public required string TimeFrom { get; init; }
    public required bool FromBrowserHistory { get; init; }
    public string Url { get; set; } = "";
    public string Referrer { get; set; } = "";
    public string Browser { get; init; } = "";
    public List<string> Sources { get; } = new();
}

/// <summary>
/// Downloads from browser history (Chromium, Firefox), Mark of the Web (<c>Zone.Identifier</c> streams read by the
/// MOTW provider) and Sysmon event 15 (a <c>Zone.Identifier</c> stream created). MOTW covers what browser history
/// does not — mail and chat attachments, other browsers, cleared history, files extracted from a downloaded
/// archive — but not downloads by command-line tools (curl, PowerShell, BITS), which write no MOTW. Records of the
/// same file close in time are merged into one download.
/// </summary>
public static class DownloadEvidence
{
    public const string SourceMotw = "MOTW";
    public const string SourceSysmon = "Sysmon 15";

    /// <summary>A MOTW or Sysmon record within this of a browser download (start − slack … end + slack) is that download.</summary>
    public static readonly TimeSpan MergeSlack = TimeSpan.FromMinutes(10);

    /// <summary>MOTW and Sysmon records kept per file; real files have a handful.</summary>
    public const int MaxDownloadsPerPath = 1000;

    /// <summary>Merged downloads by normalised path, each list sorted by start time.</summary>
    public static Dictionary<string, List<DownloadObservation>> Collect(IReadOnlyList<ActivityEvent> events, CancellationToken cancellationToken = default)
    {
        var browser = new Dictionary<string, List<DownloadObservation>>(StringComparer.Ordinal);
        var marks = new List<DownloadObservation>();
        for (var n = 0; n < events.Count; n++)
        {
            if ((n & 0xFFF) == 0)
                cancellationToken.ThrowIfCancellationRequested();
            var e = events[n];
            if (DetectionEvents.IsDetection(e))
                continue;
            if (FromBrowser(e) is { } download)
                Add(browser, download.NormalizedPath, download);
            else if ((FromMotw(e) ?? FromSysmon(e)) is { } mark)
                marks.Add(mark);
        }

        foreach (var list in browser.Values)
            list.Sort((a, b) => a.StartUtc.CompareTo(b.StartUtc));
        // Sysmon's exact times before MOTW creation times, so a merged MOTW-only download keeps the exact time.
        marks.Sort((a, b) => a.Sources[0] == b.Sources[0] ? a.StartUtc.CompareTo(b.StartUtc) : a.Sources[0] == SourceSysmon ? -1 : 1);
        foreach (var mark in marks)
        {
            if (!browser.TryGetValue(mark.NormalizedPath, out var list))
                browser[mark.NormalizedPath] = list = new List<DownloadObservation>();
            if (list.Count >= MaxDownloadsPerPath)
                continue; // a flood of records for one file (hostile log) must not make merging quadratic
            var same = list.FirstOrDefault(d => mark.StartUtc >= d.StartUtc - MergeSlack && mark.StartUtc <= d.EndUtc + MergeSlack);
            if (same is null)
            {
                list.Add(mark);
                list.Sort((a, b) => a.StartUtc.CompareTo(b.StartUtc));
                continue;
            }
            if (!same.Sources.Contains(mark.Sources[0]))
                same.Sources.Add(mark.Sources[0]);
            if (same.Url.Length == 0)
                same.Url = mark.Url;
            if (same.Referrer.Length == 0)
                same.Referrer = mark.Referrer;
        }
        return browser;
    }

    private static DownloadObservation? FromBrowser(ActivityEvent e)
    {
        if (!BrowserDownload.Is(e) || e.Fields.ContainsKey("LogName"))
            return null;
        var path = BrowserDownload.Text(e, BrowserDownload.FieldTargetPath);
        if (ExecutionEvidence.NormalizePath(path) is not { } normalized)
            return null;
        var start = ExecutionEvidence.ToUtc(e.Timestamp);
        var end = ExecutionEvidence.ParseUtc(BrowserDownload.Text(e, BrowserDownload.FieldEndTime)) is { } t && t >= start ? t : start;
        var browserName = BrowserDownload.Text(e, "WebBrowser");
        var download = new DownloadObservation
        {
            StartUtc = start,
            EndUtc = end,
            Path = path,
            NormalizedPath = normalized,
            Event = e,
            TimeFrom = "browser history",
            FromBrowserHistory = true,
            Url = BrowserDownload.Text(e, BrowserDownload.FieldUrl) is { Length: > 0 } u ? u : e.ObjectUrl ?? "",
            Referrer = BrowserDownload.Text(e, BrowserDownload.FieldReferrer),
            Browser = browserName
        };
        download.Sources.Add(browserName.Length > 0 ? browserName + " history" : "Browser history");
        return download;
    }

    private static DownloadObservation? FromMotw(ActivityEvent e)
    {
        if (!MarkOfTheWeb.IsMotwEvent(e))
            return null;
        if (!int.TryParse(BrowserDownload.Text(e, MarkOfTheWeb.FieldZoneId), out var zone) || zone < 3)
            return null;
        var path = BrowserDownload.Text(e, MarkOfTheWeb.FieldFilePath);
        return Mark(e, path, ExecutionEvidence.ToUtc(e.Timestamp), SourceMotw, "file creation time (MOTW; approximate)",
            BrowserDownload.Text(e, MarkOfTheWeb.FieldHostUrl), BrowserDownload.Text(e, MarkOfTheWeb.FieldReferrerUrl));
    }

    private static DownloadObservation? FromSysmon(ActivityEvent e)
    {
        if (BrowserDownload.Text(e, "EventId") != "15" || !BrowserDownload.Text(e, "LogName").Contains("Sysmon", StringComparison.OrdinalIgnoreCase))
            return null;
        if (MarkOfTheWeb.FileOfStreamPath(BrowserDownload.Text(e, "TargetFilename")) is not { } path)
            return null;
        if (MarkOfTheWeb.Parse(BrowserDownload.Text(e, "Contents")) is not { IsFromInternet: true } zone)
            return null;
        var writer = BrowserDownload.Text(e, "Image");
        var leaf = writer.Length > 0 ? writer[(writer.LastIndexOfAny(new[] { '\\', '/' }) + 1)..] : "";
        var mark = Mark(e, path, ExecutionEvidence.ToUtc(e.Timestamp), SourceSysmon,
            "Sysmon event 15 (Zone.Identifier written" + (leaf.Length > 0 ? " by " + leaf : "") + ")", zone.HostUrl, zone.ReferrerUrl);
        return mark;
    }

    private static DownloadObservation? Mark(ActivityEvent e, string path, DateTime at, string source, string timeFrom, string url, string referrer)
    {
        if (ExecutionEvidence.NormalizePath(path) is not { } normalized)
            return null;
        var mark = new DownloadObservation
        {
            StartUtc = at,
            EndUtc = at,
            Path = path,
            NormalizedPath = normalized,
            Event = e,
            TimeFrom = timeFrom,
            FromBrowserHistory = false,
            Url = url,
            Referrer = referrer
        };
        mark.Sources.Add(source);
        return mark;
    }

    private static void Add<T>(Dictionary<string, List<T>> map, string key, T value)
    {
        if (!map.TryGetValue(key, out var list))
            map[key] = list = new List<T>();
        list.Add(value);
    }
}
