using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace WinDFIR.Core.Snapshot;

/// <summary>How a bundle's <c>snapshotFormat</c> relates to the format this build understands.</summary>
public enum SnapshotFormatCompatibility
{
    /// <summary>Same major and minor as this build.</summary>
    Current,

    /// <summary>No <c>snapshotFormat</c> in the manifest (or no readable manifest): a bundle that predates the field.</summary>
    Unversioned,

    /// <summary>Same major, newer minor: readable, but fields added by the newer minor are ignored.</summary>
    NewerMinor,

    /// <summary>Different major, or a value that is not a <c>major.minor</c> version: must not be loaded.</summary>
    Unsupported
}

/// <summary>Result of classifying a bundle's <c>snapshotFormat</c>.</summary>
public readonly record struct SnapshotFormatCheck(SnapshotFormatCompatibility Compatibility, string? RawValue)
{
    public bool CanLoad => Compatibility != SnapshotFormatCompatibility.Unsupported;
}

/// <summary>
/// Snapshot bundle format version, written to <c>manifest.json</c> as <c>snapshotFormat</c> (<c>"major.minor"</c>).
/// </summary>
/// <remarks>
/// Versioning rule: bump the <b>minor</b> for additive, backward-compatible changes (new optional fields or
/// files that older readers can safely ignore). Bump the <b>major</b> when an older reader would misread the
/// bundle (renamed/removed fields, changed meaning or layout). A reader loads its own major at any minor and
/// refuses any other major, so a bundle from a newer, incompatible tool is never silently reinterpreted.
/// </remarks>
public static class SnapshotFormat
{
    public const string ManifestKey = "snapshotFormat";
    public const int CurrentMajor = 1;
    public const int CurrentMinor = 0;

    /// <summary>The format string written by this build, e.g. <c>"1.0"</c>.</summary>
    public static string Current { get; } =
        CurrentMajor.ToString(CultureInfo.InvariantCulture) + "." + CurrentMinor.ToString(CultureInfo.InvariantCulture);

    private static readonly Regex VersionPattern = new(@"^(\d{1,9})(?:\.(\d{1,9}))?$", RegexOptions.CultureInvariant);

    /// <summary>Classifies a raw <c>snapshotFormat</c> value (null or blank = unversioned).</summary>
    public static SnapshotFormatCheck Classify(string? rawValue)
    {
        if (string.IsNullOrWhiteSpace(rawValue))
            return new SnapshotFormatCheck(SnapshotFormatCompatibility.Unversioned, rawValue);

        var match = VersionPattern.Match(rawValue.Trim());
        if (!match.Success)
            return new SnapshotFormatCheck(SnapshotFormatCompatibility.Unsupported, rawValue);

        var major = int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture);
        var minor = match.Groups[2].Success ? int.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture) : 0;

        if (major != CurrentMajor)
            return new SnapshotFormatCheck(SnapshotFormatCompatibility.Unsupported, rawValue);
        if (minor > CurrentMinor)
            return new SnapshotFormatCheck(SnapshotFormatCompatibility.NewerMinor, rawValue);
        return new SnapshotFormatCheck(SnapshotFormatCompatibility.Current, rawValue);
    }

    /// <summary>
    /// Reads <c>snapshotFormat</c> from <c>manifest.json</c> in <paramref name="snapshotDirectory"/> and classifies it.
    /// A missing or unparseable manifest is <see cref="SnapshotFormatCompatibility.Unversioned"/>: integrity and
    /// completeness of the manifest itself are judged by <see cref="SnapshotIntegrityVerifier"/> and the trust report.
    /// A <c>snapshotFormat</c> that is present but not a string is <see cref="SnapshotFormatCompatibility.Unsupported"/>.
    /// </summary>
    public static SnapshotFormatCheck CheckBundle(string snapshotDirectory)
    {
        var manifestPath = Path.Combine(snapshotDirectory, "manifest.json");
        if (!File.Exists(manifestPath))
            return new SnapshotFormatCheck(SnapshotFormatCompatibility.Unversioned, null);

        JsonDocument doc;
        try
        {
            using var stream = File.OpenRead(manifestPath);
            doc = JsonDocument.Parse(stream);
        }
        catch (JsonException)
        {
            return new SnapshotFormatCheck(SnapshotFormatCompatibility.Unversioned, null);
        }

        using (doc)
        {
            if (doc.RootElement.ValueKind != JsonValueKind.Object
                || !doc.RootElement.TryGetProperty(ManifestKey, out var value))
            {
                return new SnapshotFormatCheck(SnapshotFormatCompatibility.Unversioned, null);
            }

            return value.ValueKind == JsonValueKind.String
                ? Classify(value.GetString())
                : new SnapshotFormatCheck(SnapshotFormatCompatibility.Unsupported, value.GetRawText());
        }
    }

    /// <summary>Throws when the bundle in <paramref name="snapshotDirectory"/> has an unsupported format.</summary>
    /// <exception cref="NotSupportedException">The bundle's <c>snapshotFormat</c> is a different major or not a version.</exception>
    public static void EnsureLoadable(string snapshotDirectory)
    {
        var check = CheckBundle(snapshotDirectory);
        if (check.CanLoad)
            return;

        throw new NotSupportedException(
            $"Snapshot format '{check.RawValue}' is not supported by this build of HostWitness " +
            $"(supports {CurrentMajor}.x). Open this bundle with a compatible version of HostWitness.");
    }
}
