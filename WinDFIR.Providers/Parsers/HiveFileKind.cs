using System.Globalization;
using System.Text;
using WinDFIR.Core;
using System.Text.RegularExpressions;

namespace WinDFIR.Providers.Parsers;

/// <summary>
/// Tells which offline-hive query set a registry hive file gets, and whose hive a user hive is. Collectors rename
/// hives (Evidence Workbench saves <c>NTUSER_&lt;SID&gt;.dat</c>, other tools add extensions), so the file name is tried
/// first and the name Windows wrote into the hive's base block second.
/// </summary>
public static class HiveFileKind
{
    public const string System = "SYSTEM";
    public const string Software = "SOFTWARE";
    public const string NtUser = "NTUSER.DAT";
    public const string UsrClass = "USRCLASS.DAT";

    /// <summary>The base block keeps the last 32 UTF-16 characters of the hive's path at 0x30.</summary>
    private const int BaseBlockNameOffset = 0x30;
    private const int BaseBlockNameBytes = 64;

    private static readonly Regex SidPattern = new(@"S-1-\d+(?:-\d+){1,14}", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    /// <summary><see cref="System"/>, <see cref="Software"/>, <see cref="NtUser"/>, <see cref="UsrClass"/>, or null for any other file.</summary>
    public static string? Classify(string path) => FromName(Path.GetFileName(path)) ?? FromName(ReadBaseBlockName(path));

    /// <summary>The kind for a file name or a base-block path tail (<c>\??\C:\Users\bob\ntuser.dat</c>).</summary>
    internal static string? FromName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
            return null;
        var n = name.Trim().ToUpperInvariant();
        var slash = n.LastIndexOfAny(new[] { '\\', '/' });
        if (slash >= 0)
            n = n[(slash + 1)..];
        if (n is System or Software)
            return n;
        if (n.StartsWith("NTUSER", StringComparison.Ordinal) && n.EndsWith(".DAT", StringComparison.Ordinal))
            return NtUser;
        if (n.StartsWith("USRCLASS", StringComparison.Ordinal) && n.EndsWith(".DAT", StringComparison.Ordinal))
            return UsrClass;
        return null;
    }

    /// <summary>The path tail stored in a <c>regf</c> base block; null when the file is not a hive or cannot be read.</summary>
    internal static string? ReadBaseBlockName(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            var header = new byte[BaseBlockNameOffset + BaseBlockNameBytes];
            if (stream.ReadAtLeast(header, header.Length, throwOnEndOfStream: false) < header.Length)
                return null;
            if (header[0] != (byte)'r' || header[1] != (byte)'e' || header[2] != (byte)'g' || header[3] != (byte)'f')
                return null;
            return Encoding.Unicode.GetString(header, BaseBlockNameOffset, BaseBlockNameBytes).Split('\0')[0];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>A SID in a user hive's file name (Evidence Workbench: <c>NTUSER_S-1-5-21-…dat</c>); null if none.</summary>
    public static string? SidFromName(string path)
    {
        var match = SidPattern.Match(Path.GetFileName(path));
        return match.Success ? match.Value.ToUpperInvariant() : null;
    }

    /// <summary>
    /// The profile folder of a user hive kept at its original place: <c>…\Users\bob\NTUSER.DAT</c> and
    /// <c>…\Users\bob\AppData\Local\Microsoft\Windows\UsrClass.dat</c> give <c>bob</c>; anything else gives null.
    /// </summary>
    public static string? ProfileFolderFromPath(string path)
    {
        var parts = path.Split('\\', '/');
        var name = parts[^1];
        if (name.Equals(NtUser, StringComparison.OrdinalIgnoreCase))
            return parts.Length >= 2 ? ProfileFolderName(parts[^2]) : null;
        if (name.Equals(UsrClass, StringComparison.OrdinalIgnoreCase) && parts.Length >= 6
            && parts[^5].Equals("AppData", StringComparison.OrdinalIgnoreCase))
            return ProfileFolderName(parts[^6]);
        return null;
    }

    /// <summary>
    /// A profile folder name from evidence (a path segment or the tail of a <c>ProfileImagePath</c>), kept only when
    /// it is a plain folder name: it ends up inside a path pattern and in summaries, so separators, dot names and hidden characters are refused.
    /// </summary>
    public static string? ProfileFolderName(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;
        var tail = value.TrimEnd('\\', '/', '\0', ' ');
        var slash = tail.LastIndexOfAny(new[] { '\\', '/' });
        if (slash >= 0)
            tail = tail[(slash + 1)..];
        if (tail.Length is 0 or > 256 || tail is "." or ".." || tail.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            return null;
        // It is shown in detection summaries: bidi, line-separator and invisible format characters could disguise it.
        if (tail.Any(c => TextSanitizer.IsUnsafe(c) || char.GetUnicodeCategory(c) == UnicodeCategory.Format))
            return null;
        return tail;
    }
}
