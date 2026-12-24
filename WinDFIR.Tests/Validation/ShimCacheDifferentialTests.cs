using System.Globalization;
using WinDFIR.Providers.Parsers;
using Xunit;
using Xunit.Abstractions;

namespace WinDFIR.Tests.Validation;

/// <summary>
/// Real sample (the SYSTEM hive of a KAPE collection, gated by HOSTWITNESS_KAPE_DIR): the <c>AppCompatCache</c> value
/// decoded by <see cref="AppCompatCacheParser"/> against AppCompatCacheParser's CSV for the same hive, entry by entry in
/// cache order: path and last-modified time.
/// </summary>
public class ShimCacheDifferentialTests
{
    private const string CacheKey = @"ControlSet001\Control\Session Manager\AppCompatCache";

    private readonly ITestOutputHelper _output;

    public ShimCacheDifferentialTests(ITestOutputHelper output) => _output = output;

    [Fact]
    public void AppCompatCache_AgreesWithAppCompatCacheParser()
    {
        var hivePath = KapeSample.Extracted(@"Windows\System32\config\SYSTEM");
        var csv = KapeSample.Analysis("ProgramExecution", "_SYSTEM_AppCompatCache.csv");
        if (hivePath is null || csv is null)
        {
            _output.WriteLine($"{KapeSample.EnvironmentVariable} not set, or no SYSTEM hive / *_SYSTEM_AppCompatCache.csv in the sample; skipped.");
            return;
        }

        var truth = ReadAppCompatCacheParser(csv);
        var ours = AppCompatCacheParser.Parse(ReadCacheValue(hivePath), out var stoppedEarly);

        var mismatches = new Dictionary<string, List<string>> { ["path"] = new(), ["lastModified"] = new() };
        var count = Math.Min(ours.Count, truth.Count);
        for (var i = 0; i < count; i++)
        {
            var (expectedPath, expectedTime) = truth[i];
            if (!string.Equals(ours[i].FilePath, expectedPath, StringComparison.Ordinal))
                mismatches["path"].Add($"#{i}: ours={ours[i].FilePath} expected={expectedPath}");
            var ourTime = ours[i].LastModifiedUtc?.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) ?? string.Empty;
            if (ourTime != expectedTime)
                mismatches["lastModified"].Add($"#{i} {expectedPath}: ours={ourTime} expected={expectedTime}");
        }

        _output.WriteLine($"AppCompatCacheParser entries={truth.Count} ours={ours.Count} "
                          + string.Join(" ", mismatches.Select(m => $"{m.Key}={m.Value.Count}")));
        foreach (var (kind, list) in mismatches)
        {
            foreach (var line in list.Take(8))
                _output.WriteLine($"{kind}: {line}");
        }

        Assert.True(truth.Count >= 100, $"only {truth.Count} reference entries");
        Assert.Equal(truth.Count, ours.Count);
        Assert.False(stoppedEarly, "a real cache should be read to its end");
        foreach (var (kind, list) in mismatches)
            Assert.True(list.Count == 0, $"{list.Count} entries differ from AppCompatCacheParser in {kind}: {string.Join(" | ", list.Take(3))}");
    }

    private static byte[] ReadCacheValue(string hivePath)
    {
        var (hive, _) = HiveLoader.Load(hivePath);
        var key = hive.GetKey(CacheKey) ?? throw new InvalidDataException($"{CacheKey} not found in the sample hive");
        var value = key.Values.FirstOrDefault(v => string.Equals(v.ValueName, "AppCompatCache", StringComparison.OrdinalIgnoreCase))
                    ?? throw new InvalidDataException("AppCompatCache value not found in the sample hive");
        return value.ValueDataRaw;
    }

    /// <summary>ControlSet 1 rows in cache order: (Path, LastModifiedTimeUTC as printed, empty when the entry has none).</summary>
    private static List<(string Path, string LastModified)> ReadAppCompatCacheParser(string csv)
    {
        return CsvGroundTruth.Read(csv)
            .Where(r => r["ControlSet"] == "1")
            .OrderBy(r => int.Parse(r["CacheEntryPosition"], CultureInfo.InvariantCulture))
            .Select(r => (r["Path"], r["LastModifiedTimeUTC"]))
            .ToList();
    }
}
