using WinDFIR.Core.Analysis;
using System.Text.RegularExpressions;
using WinDFIR.Core.Mft;

namespace WinDFIR.Core.Triage;

/// <summary>One reason a running process deserves a look, with the weight it adds to the process's score.</summary>
public sealed record SuspicionReason(string Code, int Weight, string Text);

/// <summary>What is known about one running process, as the live process provider recorded it.</summary>
public sealed record RunningProcessFacts(
    int Pid,
    string ImagePath,
    string CommandLine,
    string ParentImagePath,
    string Integrity,
    string Signature);

/// <summary>
/// The rules behind the "Suspicious now" list. Each is a lead, not a verdict, and says why it fired. Weights only
/// order the list. Unsigned files under the Windows folder or in Store app packages are not counted: those are signed
/// through catalogs or their package, and the live provider checks embedded signatures only.
/// </summary>
public static class SuspicionRules
{
    public const string StagingFolder = "StagingFolder";
    public const string UserFolder = "UserFolder";
    public const string NotSigned = "NotSigned";
    public const string BadSignature = "BadSignature";
    public const string WeakSignature = "WeakSignature";
    public const string Masquerading = "Masquerading";
    public const string OfficeSpawnedShell = "OfficeSpawnedShell";
    public const string SvchostParent = "SvchostParent";
    public const string SuspiciousCommandLine = "SuspiciousCommandLine";
    public const string PrivilegedFromUserFolder = "PrivilegedFromUserFolder";
    public const string PublicConnection = "PublicConnection";
    public const string CrossView = "CrossView";

    /// <summary>Windows programs malware names itself after; they belong in System32 (or SysWOW64).</summary>
    private static readonly HashSet<string> SystemProgramNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "svchost.exe", "lsass.exe", "csrss.exe", "services.exe", "smss.exe", "winlogon.exe", "wininit.exe",
        "lsaiso.exe", "spoolsv.exe", "taskhostw.exe", "dllhost.exe", "conhost.exe", "rundll32.exe", "regsvr32.exe"
    };

    private static readonly HashSet<string> DocumentPrograms = new(StringComparer.OrdinalIgnoreCase)
    {
        "winword.exe", "excel.exe", "powerpnt.exe", "outlook.exe", "onenote.exe", "msaccess.exe", "mspub.exe",
        "visio.exe", "acrord32.exe", "acrobat.exe"
    };

    /// <summary>Shells, script hosts and system tools that document programs have no reason to start.</summary>
    private static readonly HashSet<string> ShellPrograms = new(StringComparer.OrdinalIgnoreCase)
    {
        "cmd.exe", "powershell.exe", "pwsh.exe", "wscript.exe", "cscript.exe", "mshta.exe", "rundll32.exe",
        "regsvr32.exe", "certutil.exe", "bitsadmin.exe", "msbuild.exe", "installutil.exe", "schtasks.exe"
    };

    private static readonly HashSet<string> BadSignatureStates = new(StringComparer.OrdinalIgnoreCase)
    {
        "BadSignature", "NotTrusted", "ExplicitDistrust", "Revoked"
    };

    /// <summary>Cross-view kinds where the process itself is hidden from the process list weigh more than file findings.</summary>
    private static int CrossViewWeight(string kind) =>
        kind is LiveCrossView.HiddenFromProcessList or LiveCrossView.ConnectionOwnerNotListed ? 6 : 5;

    private static readonly Regex CommandLinePattern = new(
        @"\s-(e|ec|enc|encodedcommand)\s+[A-Za-z0-9+/=]{20,}|\s-(w|windowstyle)\s+h(idden)?\b|downloadstring|downloadfile|"
        + @"invoke-webrequest|\biwr\s|\biex\b|invoke-expression|frombase64string|\bnet\.webclient\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(200));

    /// <summary>The reasons that apply to a process; empty when nothing stands out.</summary>
    public static List<SuspicionReason> Assess(RunningProcessFacts p, IReadOnlyCollection<string> publicRemotes,
        IReadOnlyCollection<string> crossViewKinds)
    {
        var reasons = new List<SuspicionReason>();
        AddLocationReasons(p, reasons);
        AddSignatureReasons(p, reasons);
        AddLineageReasons(p, reasons);
        if (MatchesCommandLine(p.CommandLine))
            reasons.Add(new(SuspiciousCommandLine, 2, "Command line hides or downloads code (encoded command, hidden window, download cradle)"));
        if (publicRemotes.Count > 0)
            reasons.Add(new(PublicConnection, 1, $"Connected to {string.Join(", ", publicRemotes.Take(3))}{(publicRemotes.Count > 3 ? $" and {publicRemotes.Count - 3} more" : "")}"));
        if (crossViewKinds.Count > 0)
            reasons.Add(new(CrossView, crossViewKinds.Max(CrossViewWeight), $"Live cross-view: {string.Join(", ", crossViewKinds)}"));
        return reasons;
    }

    private static void AddLocationReasons(RunningProcessFacts p, List<SuspicionReason> reasons)
    {
        var segments = Segments(p.ImagePath);
        if (segments is null)
            return;
        var staging = MftStagingScanner.StagingArea(segments);
        var userFolder = staging is null && IsUserWritable(segments);
        if (staging is not null)
            reasons.Add(new(StagingFolder, 3, $"Runs from a staging folder ({staging})"));
        else if (userFolder)
            reasons.Add(new(UserFolder, 1, "Runs from a user profile or ProgramData folder, outside Program Files"));
        if ((staging is not null || IsUnderUsers(segments)) && p.Integrity is "High" or "System")
            reasons.Add(new(PrivilegedFromUserFolder, 2, $"Runs with {p.Integrity} integrity from a folder users can write to"));
        var name = segments[^1];
        if (SystemProgramNames.Contains(name) && !IsSystemFolder(segments))
            reasons.Add(new(Masquerading, 4, $"Has the name of a Windows program ({name}) but does not run from System32"));
    }

    private static void AddSignatureReasons(RunningProcessFacts p, List<SuspicionReason> reasons)
    {
        if (BadSignatureStates.Contains(p.Signature))
        {
            reasons.Add(new(BadSignature, 4, $"Signature is broken or not trusted ({p.Signature})"));
            return;
        }
        // Catalog- and package-signed files report no embedded signature; only files elsewhere are counted.
        if (Segments(p.ImagePath) is not { } segments || IsUnderWindows(segments) || IsStorePackage(segments))
            return;
        if (p.Signature is "NotSigned" or "UnknownFormat")
            reasons.Add(new(NotSigned, 2, "Not signed, outside the Windows folder"));
        else if (p.Signature == "Expired")
            reasons.Add(new(WeakSignature, 2, "Signed with a certificate that has expired, and the signature has no timestamp"));
        else if (p.Signature.StartsWith("CheckFailed", StringComparison.Ordinal))
            reasons.Add(new(WeakSignature, 1, $"Signature could not be verified ({p.Signature})"));
    }

    private static void AddLineageReasons(RunningProcessFacts p, List<SuspicionReason> reasons)
    {
        var name = Leaf(p.ImagePath);
        var parent = Leaf(p.ParentImagePath);
        if (parent.Length == 0)
            return;
        if (DocumentPrograms.Contains(parent) && ShellPrograms.Contains(name))
            reasons.Add(new(OfficeSpawnedShell, 4, $"Started by {parent}: documents have no reason to start {name}"));
        if (name.Equals("svchost.exe", StringComparison.OrdinalIgnoreCase) && !parent.Equals("services.exe", StringComparison.OrdinalIgnoreCase))
            reasons.Add(new(SvchostParent, 3, $"svchost.exe started by {parent}, not by services.exe"));
    }

    internal static bool MatchesCommandLine(string commandLine)
    {
        if (string.IsNullOrWhiteSpace(commandLine))
            return false;
        try
        {
            return CommandLinePattern.IsMatch(" " + commandLine);
        }
        catch (RegexMatchTimeoutException)
        {
            return false;
        }
    }

    /// <summary>Folders below the drive root, file name last; null for a path that is not on a drive.</summary>
    private static string[]? Segments(string path)
    {
        if (path.StartsWith(@"\\?\", StringComparison.Ordinal))
            path = path[4..];
        if (path.Length < 4 || path[1] != ':' || path[2] != '\\')
            return null;
        return path[3..].Split('\\', StringSplitOptions.RemoveEmptyEntries) is { Length: > 0 } parts ? parts : null;
    }

    private static bool IsUnderWindows(string[] s) => s.Length > 1 && s[0].Equals("Windows", StringComparison.OrdinalIgnoreCase);

    private static bool IsSystemFolder(string[] s) =>
        s.Length == 3 && IsUnderWindows(s) && (s[1].Equals("System32", StringComparison.OrdinalIgnoreCase) || s[1].Equals("SysWOW64", StringComparison.OrdinalIgnoreCase));

    /// <summary>A user profile, or ProgramData outside its Microsoft folder (which only administrators can write).</summary>
    private static bool IsUserWritable(string[] s) =>
        IsUnderUsers(s)
        || (s.Length > 1 && s[0].Equals("ProgramData", StringComparison.OrdinalIgnoreCase)
            && !(s.Length > 2 && s[1].Equals("Microsoft", StringComparison.OrdinalIgnoreCase)));

    /// <summary>Store (MSIX) apps are signed through their package, not inside each file.</summary>
    private static bool IsStorePackage(string[] s) =>
        s.Length > 2 && s[0].Equals("Program Files", StringComparison.OrdinalIgnoreCase) && s[1].Equals("WindowsApps", StringComparison.OrdinalIgnoreCase);

    private static bool IsUnderUsers(string[] s) => s.Length > 2 && s[0].Equals("Users", StringComparison.OrdinalIgnoreCase);

    private static string Leaf(string path) => path.Length == 0 ? string.Empty : path[(path.LastIndexOfAny(new[] { '\\', '/' }) + 1)..];
}
