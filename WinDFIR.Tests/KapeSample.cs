namespace WinDFIR.Tests;

/// <summary>
/// Locates an optional real KAPE collection for validation tests. Set HOSTWITNESS_KAPE_DIR to a folder holding
/// <c>KAPE_Extracted\C\…</c> (the collected files) and <c>KAPE_Analysis\…</c> (the EZ-tools CSV output used as ground
/// truth). Without it the tests that need it return early: they are a validation harness, not part of the default
/// suite, and no personal path (user name, machine folder) is written into the repository.
/// </summary>
internal static class KapeSample
{
    public const string EnvironmentVariable = "HOSTWITNESS_KAPE_DIR";

    /// <summary>A folder that never exists, so File/Directory.Exists stay false when the sample is not configured.</summary>
    private static readonly string Missing = Path.Combine(Path.GetTempPath(), "hostwitness-kape-sample-not-configured");

    /// <summary>The sample root, or null when the variable is unset or the folder does not exist.</summary>
    public static string? Root
    {
        get
        {
            var root = Environment.GetEnvironmentVariable(EnvironmentVariable);
            return !string.IsNullOrWhiteSpace(root) && Directory.Exists(Path.Combine(root, "KAPE_Extracted")) ? root : null;
        }
    }

    /// <summary>The collected volume (<c>KAPE_Extracted\C</c>); a path that does not exist when the sample is not configured.</summary>
    public static string ExtractedRoot => Root is { } root ? Path.Combine(root, "KAPE_Extracted", "C") : Missing;

    /// <summary>A path under <c>KAPE_Extracted\C</c> (it may not exist).</summary>
    public static string ExtractedPath(string relativePath) => Path.Combine(ExtractedRoot, relativePath);

    /// <summary>Path of a collected file under <c>KAPE_Extracted\C</c>, or null when the sample is not available or lacks it.</summary>
    public static string? Extracted(string relativePath)
    {
        var path = ExtractedPath(relativePath);
        return File.Exists(path) ? path : null;
    }

    /// <summary>
    /// <paramref name="relativePath"/> inside the first user profile of the sample that has it, e.g.
    /// <c>AppData\Roaming\Microsoft\Windows\Recent\AutomaticDestinations</c>; the profile is discovered, not named.
    /// </summary>
    public static string UserPath(string relativePath)
    {
        var users = Path.Combine(ExtractedRoot, "Users");
        if (!Directory.Exists(users))
            return Missing;
        return Directory.EnumerateDirectories(users)
            .Select(u => Path.Combine(u, relativePath))
            .FirstOrDefault(p => Directory.Exists(p) || File.Exists(p)) ?? Missing;
    }

    /// <summary>The first EZ-tools CSV under <c>KAPE_Analysis\&lt;folder&gt;</c> whose name ends with <paramref name="suffix"/>, or null.</summary>
    public static string? Analysis(string folder, string suffix)
    {
        if (Root is not { } root)
            return null;
        var dir = Path.Combine(root, "KAPE_Analysis", folder);
        return Directory.Exists(dir)
            ? Directory.EnumerateFiles(dir, "*.csv").FirstOrDefault(f => f.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
            : null;
    }

    /// <summary>Like <see cref="Analysis"/>, but a path that does not exist instead of null.</summary>
    public static string AnalysisPath(string folder, string suffix) => Analysis(folder, suffix) ?? Missing;
}
