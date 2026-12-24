using System.Globalization;
using WinDFIR.Providers.Parsers;
using Xunit;
using Xunit.Abstractions;

namespace WinDFIR.Tests.Validation;

/// <summary>
/// Real sample (the Prefetch folder of a KAPE collection, gated by HOSTWITNESS_KAPE_DIR): every <c>.pf</c> file parsed
/// by <see cref="PrefetchParser"/> against PECmd's CSV for the same folder. Both correlation hunts take their run
/// times from Prefetch, so name, run count, run times and the program path must agree.
/// </summary>
public class PrefetchDifferentialTests
{
    private readonly ITestOutputHelper _output;

    public PrefetchDifferentialTests(ITestOutputHelper output) => _output = output;

    [Fact]
    public void PrefetchFiles_AgreeWithPECmd()
    {
        var folder = KapeSample.ExtractedPath(@"Windows\prefetch");
        var csv = KapeSample.Analysis("ProgramExecution", "_PECmd_Output.csv");
        if (!Directory.Exists(folder) || csv is null)
        {
            // PECmd is not part of the KAPE module set used for the sample: run it on the Prefetch folder and put its CSV
            // (PECmd -d <folder> --csv <KAPE_Analysis\ProgramExecution>) next to the other EZ-tools output.
            _output.WriteLine(Directory.Exists(folder)
                ? "no *_PECmd_Output.csv in KAPE_Analysis\\ProgramExecution; skipped."
                : $"{KapeSample.EnvironmentVariable} not set or the sample has no Prefetch folder; skipped.");
            return;
        }

        var truth = ReadPECmd(csv);
        var mismatches = new Dictionary<string, List<string>>
        {
            ["unparsed"] = new(), ["name"] = new(), ["runCount"] = new(), ["runTimes"] = new(),
            ["processPath"] = new(), ["filesLoaded"] = new()
        };
        var compared = 0;
        foreach (var (file, expected) in truth)
        {
            var path = Path.Combine(folder, file);
            if (!File.Exists(path))
                continue;
            compared++;
            var ours = PrefetchParser.Parse(path);
            if (ours is null)
            {
                mismatches["unparsed"].Add(file);
                continue;
            }
            Compare(file, ours, expected, mismatches);
        }

        _output.WriteLine($"PECmd rows={truth.Count} compared={compared} "
                          + string.Join(" ", mismatches.Select(m => $"{m.Key}={m.Value.Count}")));
        foreach (var (kind, list) in mismatches)
        {
            foreach (var line in list.Take(8))
                _output.WriteLine($"{kind}: {line}");
        }

        Assert.True(compared >= 100, $"only {compared} Prefetch files compared");
        foreach (var (kind, list) in mismatches)
            Assert.True(list.Count == 0, $"{list.Count} files differ from PECmd in {kind}: {string.Join(" | ", list.Take(3))}");
    }

    private static void Compare(string file, PrefetchRecord ours, PECmdRow expected, Dictionary<string, List<string>> mismatches)
    {
        if (!string.Equals(ours.ProcessExe, expected.ExecutableName, StringComparison.OrdinalIgnoreCase))
            mismatches["name"].Add($"{file}: ours={ours.ProcessExe} pecmd={expected.ExecutableName}");
        if (ours.RunCount != expected.RunCount)
            mismatches["runCount"].Add($"{file}: ours={ours.RunCount} pecmd={expected.RunCount}");

        // PECmd prints run times to the second, in UTC.
        var ourTimes = ours.RunTimesUtc.Select(t => t.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture))
            .OrderByDescending(t => t, StringComparer.Ordinal).ToList();
        if (!ourTimes.SequenceEqual(expected.RunTimes))
            mismatches["runTimes"].Add($"{file}: ours=[{string.Join(", ", ourTimes)}] pecmd=[{string.Join(", ", expected.RunTimes)}]");

        // PECmd joins the loaded files with ", " (a file name may itself contain ", "), so compare the joined text:
        // same files, same order.
        if (!string.Equals(string.Join(", ", ours.ReferencedFiles), expected.FilesLoaded, StringComparison.OrdinalIgnoreCase))
            mismatches["filesLoaded"].Add($"{file}: ours={ours.ReferencedFiles.Count} files, joined text differs");

        // PECmd has no program-path column; its loaded-file list holds the program's own path.
        var exeSuffix = "\\" + expected.ExecutableName;
        var expectsPath = ours.ReferencedFiles.Any(f => f.EndsWith(exeSuffix, StringComparison.OrdinalIgnoreCase));
        var pathOk = string.IsNullOrEmpty(ours.ProcessPath)
            ? !expectsPath
            : ours.ProcessPath.EndsWith(exeSuffix, StringComparison.OrdinalIgnoreCase)
              && expected.FilesLoaded.Contains(ours.ProcessPath, StringComparison.OrdinalIgnoreCase);
        if (!pathOk)
            mismatches["processPath"].Add($"{file}: ours={ours.ProcessPath} (the loaded files list the program: {expectsPath})");
    }

    private sealed record PECmdRow(string ExecutableName, int RunCount, List<string> RunTimes, string FilesLoaded);

    /// <summary>PECmd rows keyed by Prefetch file name.</summary>
    private static Dictionary<string, PECmdRow> ReadPECmd(string csv)
    {
        var rows = new Dictionary<string, PECmdRow>(StringComparer.OrdinalIgnoreCase);
        foreach (var (headers, fields) in CsvGroundTruth.Stream(csv))
        {
            string Field(string name)
            {
                var i = headers.IndexOf(name);
                return i >= 0 && i < fields.Count ? fields[i].Trim() : string.Empty;
            }

            var runTimes = new[] { "LastRun" }.Concat(Enumerable.Range(0, 7).Select(i => $"PreviousRun{i}"))
                .Select(Field).Where(t => t.Length > 0).OrderByDescending(t => t, StringComparer.Ordinal).ToList();
            rows[Path.GetFileName(Field("SourceFilename"))] = new PECmdRow(
                Field("ExecutableName"), int.TryParse(Field("RunCount"), out var count) ? count : -1, runTimes, Field("FilesLoaded"));
        }
        return rows;
    }
}
