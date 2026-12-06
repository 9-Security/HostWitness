namespace WinDFIR.Core.Detection.Hunts;

/// <summary>
/// The program a persistence command starts, normalised like <see cref="ExecutionEvidence.NormalizePath"/>.
/// <see cref="AnyUser"/> marks a path under a user profile whose user is not known (from <c>%APPDATA%</c> and
/// similar): <c>users\*\appdata\roaming\x.exe</c> matches that file in any profile.
/// </summary>
public sealed record CommandTarget(string Path, string Normalized)
{
    public const string AnyUser = "*";

    /// <summary>Longest command line looked at (characters); persistence commands are short.</summary>
    public const int MaxCommandLength = 4096;

    /// <summary>Program types a run is recorded for (Prefetch, BAM, process start). Scripts run through an interpreter.</summary>
    private static readonly string[] ProgramExtensions = { ".exe", ".com", ".scr" };

    private static readonly Dictionary<string, string> SystemVariables = new(StringComparer.OrdinalIgnoreCase)
    {
        ["systemroot"] = @"C:\Windows",
        ["windir"] = @"C:\Windows",
        ["systemdrive"] = @"C:",
        ["programfiles"] = @"C:\Program Files",
        ["programfiles(x86)"] = @"C:\Program Files (x86)",
        ["programw6432"] = @"C:\Program Files",
        ["commonprogramfiles"] = @"C:\Program Files\Common Files",
        ["commonprogramfiles(x86)"] = @"C:\Program Files (x86)\Common Files",
        ["programdata"] = @"C:\ProgramData",
        ["allusersprofile"] = @"C:\ProgramData",
        ["public"] = @"C:\Users\Public"
    };

    private static readonly Dictionary<string, string> UserVariables = new(StringComparer.OrdinalIgnoreCase)
    {
        ["userprofile"] = "",
        ["appdata"] = @"\AppData\Roaming",
        ["localappdata"] = @"\AppData\Local",
        ["temp"] = @"\AppData\Local\Temp",
        ["tmp"] = @"\AppData\Local\Temp"
    };

    /// <summary>
    /// The program of <paramref name="command"/> (quoted or not, with arguments), or null when there is none to
    /// match on: a bare file name, a script, an unknown environment variable, or no program extension.
    /// <paramref name="user"/> fills in user-profile variables when the profile owner is known.
    /// </summary>
    public static CommandTarget? Parse(string? command, string? user = null)
    {
        if (string.IsNullOrWhiteSpace(command))
            return null;
        var text = command.Trim();
        if (text.Length > MaxCommandLength)
            text = text[..MaxCommandLength];

        string program;
        if (text[0] == '"')
        {
            var close = text.IndexOf('"', 1);
            program = close > 1 ? text[1..close] : text[1..];
        }
        else
        {
            program = UnquotedProgram(text);
        }

        if (!ProgramExtensions.Any(ext => program.EndsWith(ext, StringComparison.OrdinalIgnoreCase)))
            return null;
        if (Expand(program, user) is not { } expanded)
            return null;
        var normalized = ExecutionEvidence.NormalizePath(ResolveServiceRelative(expanded));
        return normalized is null ? null : new CommandTarget(expanded, normalized);
    }

    /// <summary>Whether <paramref name="executionPath"/> (normalised) is this target, in any profile for <see cref="AnyUser"/>.</summary>
    public bool Matches(string executionPath)
    {
        var star = Normalized.IndexOf(@"\" + AnyUser + @"\", StringComparison.Ordinal);
        if (star < 0)
            return string.Equals(Normalized, executionPath, StringComparison.Ordinal);
        var prefix = Normalized[..(star + 1)];   // "users\"
        var suffix = Normalized[(star + 2)..];   // "\appdata\roaming\x.exe"
        if (!executionPath.StartsWith(prefix, StringComparison.Ordinal) || !executionPath.EndsWith(suffix, StringComparison.Ordinal))
            return false;
        var middle = executionPath.Length - prefix.Length - suffix.Length;
        return middle > 0 && executionPath.IndexOf('\\', prefix.Length, middle) < 0; // exactly one profile folder
    }

    /// <summary>True for a path in an unknown user's profile (<c>users\*\…</c>).</summary>
    public bool IsAnyUser => Normalized.Contains(@"\" + AnyUser + @"\", StringComparison.Ordinal);

    /// <summary>File name of the target, for indexing executions.</summary>
    public string LeafName => Normalized[(Normalized.LastIndexOf('\\') + 1)..];

    /// <summary>
    /// An unquoted command: the program ends at the earliest program extension (any of them) followed by a space or
    /// the end (<c>C:\Program Files\x\y.exe -a</c>; <c>C:\x\a.scr /s C:\y\b.exe</c> → <c>a.scr</c>), otherwise at
    /// the first space.
    /// </summary>
    private static string UnquotedProgram(string text)
    {
        var earliest = -1;
        foreach (var ext in ProgramExtensions)
        {
            var from = 0;
            while ((from = text.IndexOf(ext, from, StringComparison.OrdinalIgnoreCase)) >= 0)
            {
                var end = from + ext.Length;
                if (end == text.Length || text[end] == ' ' || text[end] == '\t')
                {
                    if (earliest < 0 || end < earliest)
                        earliest = end;
                    break;
                }
                from = end;
            }
        }
        if (earliest > 0)
            return text[..earliest];
        var space = text.IndexOfAny(new[] { ' ', '\t' });
        return space < 0 ? text : text[..space];
    }

    private static string? Expand(string path, string? user)
    {
        var result = new System.Text.StringBuilder();
        var i = 0;
        while (i < path.Length)
        {
            if (path[i] != '%')
            {
                result.Append(path[i++]);
                continue;
            }
            var close = path.IndexOf('%', i + 1);
            if (close < 0)
                return null;
            var name = path[(i + 1)..close];
            if (SystemVariables.TryGetValue(name, out var value))
                result.Append(value);
            else if (UserVariables.TryGetValue(name, out var tail))
                result.Append(@"C:\Users\").Append(string.IsNullOrWhiteSpace(user) ? AnyUser : user.Trim()).Append(tail);
            else
                return null; // unknown variable: the path cannot be known
            i = close + 1;
        }
        return result.ToString();
    }

    /// <summary>Service image paths may be <c>\SystemRoot\…</c> or relative to the Windows folder (<c>system32\…</c>).</summary>
    private static string ResolveServiceRelative(string path)
    {
        if (path.StartsWith(@"\SystemRoot\", StringComparison.OrdinalIgnoreCase))
            return @"C:\Windows\" + path[@"\SystemRoot\".Length..];
        if (path.StartsWith(@"system32\", StringComparison.OrdinalIgnoreCase) || path.StartsWith(@"syswow64\", StringComparison.OrdinalIgnoreCase))
            return @"C:\Windows\" + path;
        return path;
    }
}
