using WinDFIR.Providers.Parsers;

namespace WinDFIR.Providers;

/// <summary>
/// Checks offline evidence files before collection starts, so a wrong path, an unreadable file or an impossible
/// combination is reported up front instead of being discovered (or silently skipped) after the collection run.
/// </summary>
public static class OfflineSourcePreflight
{
    /// <summary>
    /// Returns one message per problem; empty when every file can be opened for reading and the ESE databases
    /// (SRUM and BITS) share a page size.
    /// </summary>
    public static IReadOnlyList<string> Check(
        IEnumerable<string> evtxFiles, IEnumerable<string> srumFiles, IEnumerable<string> bitsFiles, IEnumerable<string> wmiFiles,
        IEnumerable<string>? amcacheFiles = null, IEnumerable<string>? mftFiles = null)
    {
        var problems = new List<string>();
        var srum = srumFiles.ToList();
        var bits = bitsFiles.ToList();

        foreach (var (kind, path) in evtxFiles.Select(p => ("--evtx", p))
                     .Concat(srum.Select(p => ("--srum", p)))
                     .Concat(bits.Select(p => ("--bits", p)))
                     .Concat(wmiFiles.Select(p => ("--wmi", p)))
                     .Concat((amcacheFiles ?? Array.Empty<string>()).Select(p => ("--amcache", p)))
                     .Concat((mftFiles ?? Array.Empty<string>()).Select(p => ("--mft", p))))
        {
            var problem = CheckReadable(path);
            if (problem is not null)
                problems.Add($"{kind} {path}: {problem}");
        }

        if (problems.Count == 0)
            problems.AddRange(CheckEsePageSizes(srum.Select(p => ("--srum", p)).Concat(bits.Select(p => ("--bits", p)))));
        return problems;
    }

    /// <summary>Null when the file exists and can be opened for reading; otherwise the reason.</summary>
    public static string? CheckReadable(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return "empty path.";
        if (Directory.Exists(path))
            return "is a folder; give the file itself.";
        if (!File.Exists(path))
            return "file not found.";

        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return stream.Length == 0 ? "file is empty." : null;
        }
        catch (UnauthorizedAccessException)
        {
            return "access denied (run elevated, or copy the file first).";
        }
        catch (IOException ex)
        {
            return $"cannot be opened ({ex.Message.Trim()}). A file in use by Windows must be copied first (VSS, KAPE, or wevtutil epl for event logs).";
        }
    }

    private static IEnumerable<string> CheckEsePageSizes(IEnumerable<(string Kind, string Path)> databases)
    {
        var sized = databases
            .Select(d => (d.Kind, d.Path, PageSize: EseDatabaseReader.ReadDatabasePageSize(d.Path)))
            .Where(d => d.PageSize > 0)
            .ToList();
        if (sized.Select(d => d.PageSize).Distinct().Count() <= 1)
            yield break;

        yield return "ESE databases with different page sizes cannot be read in one run (" +
                     string.Join(", ", sized.Select(d => $"{d.Kind} {Path.GetFileName(d.Path)} = {d.PageSize / 1024} KB")) +
                     "). Run the Agent once per page size.";
    }
}
