using System.Security.Cryptography;
using WinDFIR.Providers.Parsers;
using Xunit;
using Xunit.Abstractions;

namespace WinDFIR.Tests;

public class HiveLoaderTests
{
    private const string AmcacheRelative = @"Windows\appcompat\Programs\Amcache.hve";
    private readonly ITestOutputHelper _output;

    public HiveLoaderTests(ITestOutputHelper output) => _output = output;

    [Fact]
    public void RealAmcache_ReplayIsInMemory_EvidenceUnchanged()
    {
        if (KapeSample.Extracted(AmcacheRelative) is not { } hive)
        {
            _output.WriteLine($"{KapeSample.EnvironmentVariable} not set; skipped.");
            return;
        }
        var files = new[] { hive, hive + ".LOG1", hive + ".LOG2" }.Where(File.Exists).ToList();
        var before = files.ToDictionary(f => f, Hash);

        var (loaded, replay) = HiveLoader.Load(hive);

        _output.WriteLine($"status={replay.Status} logs={replay.LogFiles.Count} message={replay.Message}");
        Assert.NotNull(loaded.Root);
        Assert.All(files, f => Assert.Equal(before[f], Hash(f)));
    }

    [Fact]
    public void RealDirtyHive_WithoutLogs_IsReportedAsPossiblyIncomplete()
    {
        if (KapeSample.Extracted(AmcacheRelative) is not { } hive)
            return;
        var (_, original) = HiveLoader.Load(hive);
        if (original.Status == HiveReplayStatus.Clean)
        {
            _output.WriteLine("sample hive is clean; nothing to check.");
            return;
        }

        using var dir = new TempDir();
        var copy = Path.Combine(dir.Path, "Amcache.hve");
        File.Copy(hive, copy);

        var (loaded, replay) = HiveLoader.Load(copy);

        Assert.NotNull(loaded.Root);
        Assert.Equal(HiveReplayStatus.DirtyNoLogs, replay.Status);
        Assert.True(replay.MayBeIncomplete);
        Assert.Contains("recent changes may be missing", replay.Message);
    }

    [Fact]
    public void RealDirtyHive_WithGarbageLog_FallsBackToPrimaryFile()
    {
        if (KapeSample.Extracted(AmcacheRelative) is not { } hive)
            return;
        if (HiveLoader.Load(hive).Replay.Status == HiveReplayStatus.Clean)
            return;

        using var dir = new TempDir();
        var copy = Path.Combine(dir.Path, "Amcache.hve");
        File.Copy(hive, copy);
        File.WriteAllBytes(copy + ".LOG1", Enumerable.Repeat((byte)0x41, 4096).ToArray());

        var (loaded, replay) = HiveLoader.Load(copy);

        // Either the library rejects the log (ReplayFailed) or finds nothing to apply (Replayed, unchanged):
        // the hive must still be read, never thrown away.
        Assert.NotNull(loaded.Root);
        Assert.Contains(replay.Status, new[] { HiveReplayStatus.ReplayFailed, HiveReplayStatus.Replayed });
        if (replay.Status == HiveReplayStatus.ReplayFailed)
            Assert.True(replay.MayBeIncomplete);
    }

    [Fact]
    public void ManifestEntry_ListsLogFileNamesOnly()
    {
        var result = new HiveReplayResult(@"C:\evidence\Amcache.hve", HiveReplayStatus.Replayed,
            new[] { @"C:\evidence\Amcache.hve.LOG1", @"C:\evidence\Amcache.hve.LOG2" }, null);

        var entry = result.ToManifestEntry();

        Assert.Equal("Replayed", entry["status"]);
        Assert.Equal(new[] { "Amcache.hve.LOG1", "Amcache.hve.LOG2" }, (IEnumerable<string?>)entry["logFiles"]!);
        Assert.False(result.MayBeIncomplete);
    }

    private static string Hash(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream));
    }
}
