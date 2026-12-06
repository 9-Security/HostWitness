using WinDFIR.Core.Entities;

namespace WinDFIR.Core.Detection.Hunts;

/// <summary>Parsed <c>Zone.Identifier</c> stream (Mark of the Web).</summary>
public sealed record ZoneIdentifier(int ZoneId, string HostUrl, string ReferrerUrl, string LastWriterPackageFamilyName)
{
    /// <summary>Zone 3 (Internet) or 4 (Restricted sites): the file came from outside the machine and intranet.</summary>
    public bool IsFromInternet => ZoneId >= 3;
}

/// <summary>
/// Mark of the Web: the <c>Zone.Identifier</c> alternate data stream Windows and browsers, mail and chat clients and
/// archive tools write on files that came from the internet. Field names of a MOTW event (written by the MOTW
/// provider) and the parser shared with the hunts, which also read it from Sysmon event 15 (<c>Contents</c>).
/// </summary>
public static class MarkOfTheWeb
{
    public const string StreamName = "Zone.Identifier";
    public const string EvidenceSource = "Motw";

    /// <summary>The file the stream is on (full local path, no stream suffix).</summary>
    public const string FieldFilePath = "MotwFilePath";
    public const string FieldZoneId = "MotwZoneId";
    public const string FieldHostUrl = "MotwHostUrl";
    public const string FieldReferrerUrl = "MotwReferrerUrl";
    public const string FieldWriter = "MotwLastWriterPackageFamilyName";

    /// <summary>Longest stream read (bytes); real ones are a few hundred.</summary>
    public const int MaxStreamBytes = 64 * 1024;

    /// <summary>Longest URL kept (characters).</summary>
    public const int MaxUrlLength = 8192;

    private static readonly char[] Separators = { '\r', '\n', ' ', '\t' };

    /// <summary>
    /// Parses stream text (<c>[ZoneTransfer]</c> then <c>Key=Value</c> lines) or Sysmon's flattened form, where
    /// line breaks became spaces. Null without a valid ZoneId. URLs never contain raw whitespace.
    /// </summary>
    public static ZoneIdentifier? Parse(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return null;
        if (text.Length > MaxStreamBytes)
            text = text[..MaxStreamBytes];
        if (text.IndexOf("[ZoneTransfer]", StringComparison.OrdinalIgnoreCase) < 0)
            return null;

        int? zone = null;
        string host = "", referrer = "", writer = "";
        foreach (var token in text.Split(Separators, StringSplitOptions.RemoveEmptyEntries))
        {
            var eq = token.IndexOf('=');
            if (eq <= 0)
                continue;
            var key = token[..eq];
            var value = token[(eq + 1)..];
            if (value.Length > MaxUrlLength)
                value = value[..MaxUrlLength];
            if (key.Equals("ZoneId", StringComparison.OrdinalIgnoreCase))
                zone ??= int.TryParse(value, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var z) && z <= 4 ? z : null;
            else if (key.Equals("HostUrl", StringComparison.OrdinalIgnoreCase) && host.Length == 0)
                host = value;
            else if (key.Equals("ReferrerUrl", StringComparison.OrdinalIgnoreCase) && referrer.Length == 0)
                referrer = value;
            else if (key.Equals("LastWriterPackageFamilyName", StringComparison.OrdinalIgnoreCase) && writer.Length == 0)
                writer = value;
        }
        return zone is null ? null : new ZoneIdentifier(zone.Value, host, referrer, writer);
    }

    /// <summary>A MOTW provider event (recognised by its evidence source, not by field names an event log could carry).</summary>
    public static bool IsMotwEvent(ActivityEvent e) =>
        e.Evidence.Count > 0 && e.Evidence[0].Source == EvidenceSource && !e.Fields.ContainsKey("LogName")
        && BrowserDownload.Text(e, FieldFilePath).Length > 0;

    /// <summary>The file a stream path names (<c>C:\x\a.exe:Zone.Identifier</c> → <c>C:\x\a.exe</c>), or null for another stream.</summary>
    public static string? FileOfStreamPath(string path)
    {
        const string suffix = ":" + StreamName;
        if (path.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
            return path[..^suffix.Length];
        if (path.EndsWith(suffix + ":$DATA", StringComparison.OrdinalIgnoreCase))
            return path[..^(suffix.Length + 6)];
        return null;
    }
}
