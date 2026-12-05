namespace WinDFIR.Core.Snapshot;

/// <summary>
/// Resolves which snapshot bundle directory a user-selected folder refers to. The importer, the integrity
/// verifier and the collection-trust assessor all use this one rule, so they always inspect the same bundle:
/// a manifest in a parent folder can never be assessed while a child bundle's timeline is what gets loaded.
/// </summary>
public static class SnapshotBundleLocator
{
    public const string TimelineFileName = "timeline.json";
    public const string ManifestFileName = "manifest.json";

    /// <summary>
    /// Returns <paramref name="folderPath"/> itself when it contains <c>timeline.json</c>; otherwise the
    /// lexicographically first (ordinal, case-insensitive) <c>snapshot_*</c> child that contains <c>timeline.json</c>.
    /// Returns null when there is no such directory or the folder cannot be enumerated.
    /// </summary>
    public static string? Resolve(string folderPath)
    {
        if (string.IsNullOrWhiteSpace(folderPath))
            return null;

        string directory;
        try
        {
            directory = Path.GetFullPath(folderPath);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }

        if (File.Exists(Path.Combine(directory, TimelineFileName)))
            return directory;

        try
        {
            return Directory.GetDirectories(directory, "snapshot_*")
                .OrderBy(s => s, StringComparer.OrdinalIgnoreCase)
                .FirstOrDefault(sub => File.Exists(Path.Combine(sub, TimelineFileName)));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            return null;
        }
    }

    /// <summary>
    /// Reads a bundle's manifest text. Every manifest reader (format check, trust assessment) goes through here
    /// so they decode the file identically (BOM-detected UTF-8/UTF-16/UTF-32, UTF-8 by default) and cannot be
    /// made to disagree about its contents through encoding tricks.
    /// </summary>
    public static string ReadManifestText(string manifestPath) => File.ReadAllText(manifestPath);
}
