using WinDFIR.Providers;
using Xunit;

namespace WinDFIR.Tests;

/// <summary>Per-file results of the offline providers and the Agent's pre-collection file check.</summary>
public class OfflineSourceTests : IDisposable
{
    private const string Case004 = @"D:\cursor\IR_script\DFIR_analyic\upload_file_example\CASE004_ZEN9YA0_20251202_171352_Temp";
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "HostWitness_Offline_" + Guid.NewGuid().ToString("N"));

    public OfflineSourceTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    private string WriteFile(string name, byte[] content)
    {
        var path = Path.Combine(_dir, name);
        File.WriteAllBytes(path, content);
        return path;
    }

    [Fact]
    public async Task EventLog_MissingFile_IsReportedAsFailed()
    {
        var missing = Path.Combine(_dir, "nope.evtx");
        var provider = new EventLogProvider();
        provider.AddEvtxFile(missing);

        await provider.RunToCompletionAsync();

        var result = Assert.Single(provider.OfflineFileResults);
        Assert.False(result.Succeeded);
        Assert.Equal("File not found.", result.Error);
    }

    [Fact]
    public async Task EventLog_GarbageFile_IsReportedAsFailed()
    {
        var garbage = WriteFile("garbage.evtx", Enumerable.Range(0, 4096).Select(i => (byte)(i * 7)).ToArray());
        var provider = new EventLogProvider();
        provider.AddEvtxFile(garbage);

        await provider.RunToCompletionAsync();

        var result = Assert.Single(provider.OfflineFileResults);
        Assert.False(result.Succeeded);
        Assert.Equal(0, result.Records);
    }

    // Offline files used to be capped at 20,000 records like live channels, silently dropping the newest records.
    [Fact]
    public async Task EventLog_LargeOfflineFile_IsReadPastLiveCap()
    {
        var security = Path.Combine(Case004, "Security.evtx");
        if (!File.Exists(security))
            return;

        var provider = new EventLogProvider();
        provider.AddEvtxFile(security);
        long emitted = 0;
        provider.EventProduced += (_, _) => Interlocked.Increment(ref emitted);

        await provider.RunToCompletionAsync();

        var result = Assert.Single(provider.OfflineFileResults);
        Assert.True(result.Succeeded, result.Error);
        Assert.True(result.Records > 20_000, $"only {result.Records} records read");
        Assert.Equal(emitted, result.Records);
    }

    [Fact]
    public async Task Srum_MissingFile_IsReportedAsFailed()
    {
        var provider = new SrumProvider(new[] { Path.Combine(_dir, "SRUDB.dat") });
        await provider.RunToCompletionAsync();
        Assert.False(Assert.Single(provider.OfflineFileResults).Succeeded);
    }

    [Fact]
    public async Task Bits_GarbageFile_IsReportedAsFailedOrEmpty()
    {
        var garbage = WriteFile("qmgr.db", new byte[8192]);
        var provider = new BitsProvider(new[] { garbage });
        await provider.RunToCompletionAsync();
        var result = Assert.Single(provider.OfflineFileResults);
        Assert.Equal(0, result.Records);
    }

    [Fact]
    public async Task Restart_ClearsPreviousResults()
    {
        var provider = new WmiProvider(new[] { Path.Combine(_dir, "OBJECTS.DATA") });
        await provider.RunToCompletionAsync();
        await provider.RunToCompletionAsync();
        Assert.Single(provider.OfflineFileResults);
    }

    [Fact]
    public void Preflight_ReportsMissingFolderAndEmptyFiles()
    {
        var empty = WriteFile("empty.evtx", Array.Empty<byte>());
        var ok = WriteFile("ok.evtx", new byte[] { 1 });

        var problems = OfflineSourcePreflight.Check(
            new[] { ok, empty, Path.Combine(_dir, "missing.evtx") }, new[] { _dir }, Array.Empty<string>(), Array.Empty<string>());

        Assert.Equal(3, problems.Count);
        Assert.Contains(problems, p => p.StartsWith("--evtx") && p.Contains("empty.evtx") && p.EndsWith("file is empty."));
        Assert.Contains(problems, p => p.Contains("missing.evtx") && p.EndsWith("file not found."));
        Assert.Contains(problems, p => p.StartsWith("--srum") && p.Contains("is a folder"));
    }

    [Fact]
    public void Preflight_LockedFile_IsReportedWithCopyAdvice()
    {
        var locked = WriteFile("locked.evtx", new byte[] { 1, 2, 3 });
        using var holder = new FileStream(locked, FileMode.Open, FileAccess.ReadWrite, FileShare.None);

        var problem = OfflineSourcePreflight.CheckReadable(locked);

        Assert.NotNull(problem);
        Assert.Contains("copied first", problem);
    }

    [Fact]
    public void Preflight_EsePageSizeConflict_IsReported()
    {
        var srum = WriteFile("SRUDB.dat", EseHeader(32 * 1024));
        var bits = WriteFile("qmgr.db", EseHeader(8 * 1024));

        var problems = OfflineSourcePreflight.Check(Array.Empty<string>(), new[] { srum }, new[] { bits }, Array.Empty<string>());

        var problem = Assert.Single(problems);
        Assert.Contains("page sizes", problem);
        Assert.Contains("32 KB", problem);
        Assert.Contains("8 KB", problem);
    }

    [Fact]
    public void Preflight_SamePageSize_IsFine()
    {
        var a = WriteFile("a.dat", EseHeader(32 * 1024));
        var b = WriteFile("b.dat", EseHeader(32 * 1024));
        Assert.Empty(OfflineSourcePreflight.Check(Array.Empty<string>(), new[] { a }, new[] { b }, Array.Empty<string>()));
    }

    private static byte[] EseHeader(int pageSize)
    {
        var header = new byte[512];
        BitConverter.GetBytes(pageSize).CopyTo(header, 236);
        return header;
    }
}
