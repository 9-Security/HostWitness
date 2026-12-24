using System.Globalization;
using System.Text;
using WinDFIR.Core.Detection.Hunts;
using WinDFIR.Core.Entities;
using WinDFIR.Providers;
using WinDFIR.Providers.Parsers;
using Xunit;
using Xunit.Abstractions;

namespace WinDFIR.Tests;

/// <summary>
/// Registry hives and Prefetch folders collected from another system (File ▸ Load Registry Hives / Load Prefetch
/// Folder). The real-sample checks use the KAPE collection named by HOSTWITNESS_KAPE_DIR.
/// </summary>
public class CollectedEvidenceTests
{
    private static readonly DateTime T0 = new(2026, 11, 20, 9, 0, 0, DateTimeKind.Utc);
    private readonly ITestOutputHelper _output;

    public CollectedEvidenceTests(ITestOutputHelper output) => _output = output;

    [Theory]
    [InlineData("SYSTEM", HiveFileKind.System)]
    [InlineData("software", HiveFileKind.Software)]
    [InlineData("NTUSER.DAT", HiveFileKind.NtUser)]
    [InlineData("NTUSER_S-1-5-21-1-2-3-1001.dat", HiveFileKind.NtUser)]
    [InlineData("UsrClass_S-1-5-21-1-2-3-1001.dat", HiveFileKind.UsrClass)]
    [InlineData(@"\??\C:\Users\bob\ntuser.dat", HiveFileKind.NtUser)]
    [InlineData(@"emRoot\System32\Config\SYSTEM", HiveFileKind.System)]
    [InlineData("SAM", null)]
    [InlineData("Amcache.hve", null)]
    [InlineData("NTUSER.DAT.LOG1", null)]
    public void FromName_KnowsTheHivesItDecodes(string name, string? expected) =>
        Assert.Equal(expected, HiveFileKind.FromName(name));

    [Fact]
    public void Classify_RenamedHive_UsesTheNameStoredInTheHive()
    {
        using var dir = new TempDir();
        var renamed = Path.Combine(dir.Path, "user-hive-export.bin");
        File.WriteAllBytes(renamed, BaseBlock(@"\??\C:\Users\bob\ntuser.dat"));
        var notAHive = Path.Combine(dir.Path, "notes.bin");
        File.WriteAllBytes(notAHive, new byte[256]);

        Assert.Equal(HiveFileKind.NtUser, HiveFileKind.Classify(renamed));
        Assert.Null(HiveFileKind.Classify(notAHive));
    }

    [Theory]
    [InlineData(@"C:\Users\bob\NTUSER.DAT", "bob")]
    [InlineData(@"E:\KAPE\C\Users\alice\AppData\Local\Microsoft\Windows\UsrClass.dat", "alice")]
    [InlineData(@"E:\Case\Registry\NTUSER_S-1-5-21-1-2-3-1001.dat", null)]
    [InlineData(@"C:\Users\..\NTUSER.DAT", null)]
    public void ProfileFolderFromPath_OnlyForHivesAtTheirOriginalPlace(string path, string? expected) =>
        Assert.Equal(expected, HiveFileKind.ProfileFolderFromPath(path));

    [Theory]
    [InlineData(@"C:\Users\bob", "bob")]
    [InlineData(@"%SystemDrive%\Users\bob\", "bob")]
    [InlineData(@"C:\Users\..", null)]
    [InlineData("bad|name", null)]
    [InlineData("bob\u202Eexe.gpj", null)]   // right-to-left override
    [InlineData("bob\u200B", null)]          // zero-width space
    [InlineData("bo\u2028b", null)]          // line separator
    [InlineData("", null)]
    public void ProfileFolderName_KeepsOnlyAPlainFolderName(string value, string? expected) =>
        Assert.Equal(expected, HiveFileKind.ProfileFolderName(value));

    [Theory]
    [InlineData(@"ROOT\ControlSet001\Control\Session Manager\AppCompatCache", "ControlSet001")]
    [InlineData(@"ControlSet002\Control\Session Manager\AppCompatCache", "ControlSet002")]
    [InlineData(@"ROOT\Select", "")]
    public void ControlSet_IsFoundBehindTheRootKeyName(string keyPath, string expected) =>
        Assert.Equal(expected, OfflineHiveRegistryProvider.ExtractControlSetFromKeyPath(keyPath));

    private sealed record Node(string Name, List<Node> Children);

    [Fact]
    public void Traverse_VisitsParentsFirstInStoredOrder()
    {
        var tree = new Node("a", new() { new("b", new() { new("c", new()) }), new("d", new()) });
        var limit = new OfflineHiveRegistryProvider.TraversalLimit();

        var names = OfflineHiveRegistryProvider.Traverse(tree, n => n.Children, limit).Select(n => n.Name);

        Assert.Equal(new[] { "a", "b", "c", "d" }, names);
        Assert.Equal(0, limit.TooDeep);
    }

    [Fact]
    public void Traverse_ForgedDeepNesting_StopsAtTheWindowsLimitWithoutOverflowingTheStack()
    {
        // Far deeper than any stack could recurse; Windows itself stops at 512 levels.
        var root = new Node("0", new());
        var node = root;
        for (var i = 1; i <= 200_000; i++)
        {
            var child = new Node(i.ToString(CultureInfo.InvariantCulture), new());
            node.Children.Add(child);
            node = child;
        }
        var limit = new OfflineHiveRegistryProvider.TraversalLimit();

        var count = OfflineHiveRegistryProvider.Traverse(root, n => n.Children, limit).Count();

        Assert.Equal(OfflineHiveRegistryProvider.MaxKeyDepth + 1, count);
        Assert.Equal(1, limit.TooDeep);
    }

    [Fact]
    public void PrefetchParser_PathLongerThanWindowsAllows_IsNotTakenAsTheProgramPath()
    {
        var bytes = PrefetchParserTests.Header(31, 0x128);
        var forged = new string('A', PrefetchParser.MaxPathChars + 10) + "\\TOOL.EXE\0\\VOLUME{1}\\TOOL.EXE\0";
        var strings = Encoding.Unicode.GetBytes(forged);
        Array.Resize(ref bytes, 0x200 + strings.Length);
        strings.CopyTo(bytes, 0x200);
        BitConverter.GetBytes(0x200).CopyTo(bytes, 0x64);
        BitConverter.GetBytes(strings.Length).CopyTo(bytes, 0x68);

        var record = PrefetchParser.Parse(bytes, "TOOL.EXE-1.pf", T0, T0, bytes.Length)!;

        Assert.Equal("\\VOLUME{1}\\TOOL.EXE", record.ProcessPath);
    }

    [Fact]
    public void PrefetchParser_StringSectionPastTheEndThroughIntegerOverflow_IsIgnored()
    {
        var bytes = PrefetchParserTests.Header(31, 0x128);
        BitConverter.GetBytes(0x7FFFFFF0).CopyTo(bytes, 0x64);
        BitConverter.GetBytes(0x20).CopyTo(bytes, 0x68);

        var record = PrefetchParser.Parse(bytes, "TOOL.EXE-1.pf", T0, T0, bytes.Length)!;

        Assert.Empty(record.ProcessPath);
    }

    [Fact]
    public void PrefetchParser_CompressedFileDeclaringAHugeSize_IsNotDecompressed()
    {
        var bytes = new byte[64];
        Encoding.ASCII.GetBytes("MAM").CopyTo(bytes, 0);
        bytes[3] = 0x04; // Xpress Huffman
        BitConverter.GetBytes(PrefetchParser.MaxDecompressedBytes + 1).CopyTo(bytes, 4);

        Assert.Null(PrefetchParser.Parse(bytes, "X.pf", T0, T0, bytes.Length));
    }

    [Fact]
    public void SidFromName_ReadsAnEvidenceWorkbenchUserHiveName() =>
        Assert.Equal("S-1-5-21-1-2-3-1001", HiveFileKind.SidFromName(@"X:\Registry\NTUSER_S-1-5-21-1-2-3-1001.dat"));

    [Fact]
    public async Task CollectedHive_OfAKindNotDecoded_IsReportedAsFailed()
    {
        using var dir = new TempDir();
        var sam = Path.Combine(dir.Path, "SAM");
        File.WriteAllBytes(sam, new byte[256]);
        var provider = new OfflineHiveRegistryProvider();
        provider.AddCollectedHive(sam);
        var events = 0;
        provider.EventProduced += (_, _) => events++;

        await provider.RunToCompletionAsync();

        var result = Assert.Single(provider.OfflineFileResults);
        Assert.False(result.Succeeded);
        Assert.Contains("not a hive this tool decodes", result.Error);
        Assert.Equal(0, events);
        Assert.Equal(new[] { sam }, provider.OfflineSourcePaths);
    }

    [Fact]
    public void RunKeyOfAUserHiveSavedUnderASid_IsNamedByHiveUser()
    {
        var run = new ActivityEvent
        {
            Timestamp = T0,
            Category = "Registry",
            Action = "Query",
            Evidence = new List<EvidenceRef> { new("RegistryHive", @"E:\Case\Registry\NTUSER_S-1-5-21-1-2-3-1001.dat") },
            Summary = "User Run: Run\\Updater",
            Fields = new Dictionary<string, object>
            {
                ["QueryName"] = "User Run",
                ["Mode"] = "Offline",
                ["HivePath"] = @"E:\Case\Registry\NTUSER_S-1-5-21-1-2-3-1001.dat",
                ["HiveUser"] = "bob",
                ["HiveUserSid"] = "S-1-5-21-1-2-3-1001",
                ["ValueName"] = "Updater",
                ["ValueText"] = @"%APPDATA%\Upd\updater.exe"
            }
        };
        var prefetch = new ActivityEvent
        {
            Timestamp = T0.AddMinutes(10),
            Category = "File",
            Action = "Execute",
            Evidence = new List<EvidenceRef> { new("Prefetch", @"E:\Case\Prefetch\UPDATER.EXE-1.pf") },
            Fields = new Dictionary<string, object>
            {
                ["PrefetchFileName"] = "UPDATER.EXE-1.pf",
                ["ProcessPath"] = @"\VOLUME{01dabc12-3456}\USERS\BOB\APPDATA\ROAMING\UPD\UPDATER.EXE",
                ["RunTimes"] = T0.AddMinutes(10).ToString("O", CultureInfo.InvariantCulture)
            }
        };

        var detection = Assert.Single(PersistenceExecutionHunt.Find(new[] { run, prefetch }));

        Assert.Contains("HKCU (bob) Run \"Updater\"", detection.Summary);
    }

    [Fact]
    public async Task PrefetchFolder_ReadsItsFiles_AndReportsTheOnesItCannot()
    {
        using var dir = new TempDir();
        WritePrefetch(dir.Path, "TOOL.EXE-11111111.pf", T0);
        WritePrefetch(dir.Path, "TOOL.EXE-22222222.pf", T0.AddHours(1));
        File.WriteAllBytes(Path.Combine(dir.Path, "JUNK.EXE-33333333.pf"), Encoding.ASCII.GetBytes("not prefetch"));
        using (var big = File.Create(Path.Combine(dir.Path, "BIG.EXE-44444444.pf")))
            big.SetLength(PrefetchProvider.MaxPrefetchFileBytes + 1);

        var (events, provider) = await LoadPrefetchFolder(dir.Path);

        Assert.Equal(2, events.Count);
        Assert.All(events, e => Assert.Equal("Offline", e.Fields["Mode"]));
        Assert.All(events, e => Assert.Equal("Prefetch", e.Evidence[0].Source));
        var result = Assert.Single(provider.OfflineFileResults);
        Assert.True(result.Succeeded);
        Assert.Equal(2, result.Records);
        Assert.Equal(2, result.RecordsSkipped);
        Assert.Contains("JUNK.EXE-33333333.pf (not a Prefetch file", result.Warning);
        Assert.Contains("BIG.EXE-44444444.pf (larger than 16 MB)", result.Warning);
    }

    [Fact]
    public async Task PrefetchFolder_ThatDoesNotExist_IsReportedAsFailed()
    {
        using var dir = new TempDir();
        var (events, provider) = await LoadPrefetchFolder(Path.Combine(dir.Path, "missing"));

        Assert.Empty(events);
        Assert.False(Assert.Single(provider.OfflineFileResults).Succeeded);
    }

    [Fact]
    public async Task RealSample_PrefetchFolder_LoadsEveryFile()
    {
        var folder = KapeSample.ExtractedPath(@"Windows\prefetch");
        if (!Directory.Exists(folder))
        {
            _output.WriteLine($"{KapeSample.EnvironmentVariable} not set or the sample has no Prefetch folder; skipped.");
            return;
        }

        var (events, provider) = await LoadPrefetchFolder(folder);

        var result = Assert.Single(provider.OfflineFileResults);
        _output.WriteLine($"events={events.Count} skipped={result.RecordsSkipped} warning={result.Warning}");
        Assert.Equal(Directory.GetFiles(folder, "*.pf").Length, events.Count);
        Assert.Equal(0, result.RecordsSkipped);
    }

    [Fact]
    public async Task RealSample_CollectedHives_UnderCollectorNames_AreDecodedAndTheUserIsNamed()
    {
        var system = KapeSample.Extracted(@"Windows\System32\config\SYSTEM");
        var software = KapeSample.Extracted(@"Windows\System32\config\SOFTWARE");
        var users = KapeSample.ExtractedPath("Users");
        var ntuser = Directory.Exists(users)
            ? Directory.EnumerateDirectories(users).Select(d => Path.Combine(d, "NTUSER.DAT")).FirstOrDefault(File.Exists)
            : null;
        if (system is null || software is null || ntuser is null)
        {
            _output.WriteLine($"{KapeSample.EnvironmentVariable} not set or the sample lacks SYSTEM/SOFTWARE/NTUSER.DAT; skipped.");
            return;
        }
        var folder = Path.GetFileName(Path.GetDirectoryName(ntuser))!;
        var sid = SidOfProfile(software, folder);
        Assert.NotNull(sid);

        // Save the user hive the way Evidence Workbench does: Registry\NTUSER_<SID>.dat, with its logs.
        using var dir = new TempDir();
        var renamed = Path.Combine(dir.Path, $"NTUSER_{sid}.dat");
        File.Copy(ntuser, renamed);
        foreach (var log in new[] { ".LOG1", ".LOG2" }.Where(s => File.Exists(ntuser + s)))
            File.Copy(ntuser + log, renamed + log);

        var provider = new OfflineHiveRegistryProvider();
        foreach (var hive in new[] { system, renamed, software })
            provider.AddCollectedHive(hive);
        var events = new List<ActivityEvent>();
        provider.EventProduced += (_, e) => { lock (events) events.Add(e); };
        await provider.RunToCompletionAsync();

        foreach (var r in provider.OfflineFileResults)
            _output.WriteLine($"{Path.GetFileName(r.Path)}: records={r.Records} error={r.Error} warning={r.Warning}");
        Assert.Equal(3, provider.OfflineFileResults.Count);
        Assert.All(provider.OfflineFileResults, r => Assert.True(r.Succeeded, r.Error));
        Assert.All(events, e => Assert.Equal("Collected", e.Fields["OfflineHiveSource"]));
        Assert.Equal(1024, events.Count(e => Equals(e.Fields.GetValueOrDefault("OfflineHiveDecoded"), "ShimCache")
                                             && Equals(e.Fields.GetValueOrDefault("ShimCache_ControlSet"), "ControlSet001")));
        var userEvents = events.Where(e => Equals(e.Fields["HiveName"], HiveFileKind.NtUser)).ToList();
        Assert.NotEmpty(userEvents);
        Assert.All(userEvents, e => Assert.Equal(folder, e.Fields["HiveUser"]));
        Assert.All(userEvents, e => Assert.Equal(sid, e.Fields["HiveUserSid"]));
        Assert.All(userEvents, e => Assert.Equal("ProfileList", e.Fields["HiveUserSource"]));

        // Two SOFTWARE hives in one load may be from two systems: the user is then not named, and the result says why.
        var secondSoftware = Path.Combine(dir.Path, "SOFTWARE");
        File.Copy(software, secondSoftware);
        var twice = new OfflineHiveRegistryProvider();
        foreach (var hive in new[] { renamed, software, secondSoftware })
            twice.AddCollectedHive(hive);
        var twiceEvents = new List<ActivityEvent>();
        twice.EventProduced += (_, e) => { lock (twiceEvents) twiceEvents.Add(e); };
        await twice.RunToCompletionAsync();

        Assert.DoesNotContain(twiceEvents, e => e.Fields.ContainsKey("HiveUser"));
        Assert.Contains("load exactly one SOFTWARE hive", twice.OfflineFileResults.Single(r => r.Path == renamed).Warning);
    }

    private static string? SidOfProfile(string softwareHive, string folder)
    {
        var (hive, _) = HiveLoader.Load(softwareHive);
        var list = hive.GetKey(@"Microsoft\Windows NT\CurrentVersion\ProfileList");
        return list?.SubKeys.FirstOrDefault(k => k.Values.Any(v =>
            v.ValueName.Equals("ProfileImagePath", StringComparison.OrdinalIgnoreCase)
            && HiveFileKind.ProfileFolderName(v.ValueData?.ToString()) == folder))?.KeyName;
    }

    private static async Task<(List<ActivityEvent> Events, PrefetchProvider Provider)> LoadPrefetchFolder(string folder)
    {
        var provider = new PrefetchProvider();
        provider.AddFolder(folder);
        var events = new List<ActivityEvent>();
        provider.EventProduced += (_, e) => { lock (events) events.Add(e); };
        await provider.RunToCompletionAsync();
        return (events, provider);
    }

    private static void WritePrefetch(string folder, string name, DateTime run)
    {
        var bytes = PrefetchParserTests.Header(31, 0x128);
        BitConverter.GetBytes(run.ToFileTimeUtc()).CopyTo(bytes, 0x80);
        BitConverter.GetBytes(1).CopyTo(bytes, 0xC8);
        File.WriteAllBytes(Path.Combine(folder, name), bytes);
    }

    /// <summary>The first bytes of a hive: <c>regf</c> and the path tail Windows keeps at 0x30.</summary>
    private static byte[] BaseBlock(string storedName)
    {
        var bytes = new byte[512];
        Encoding.ASCII.GetBytes("regf").CopyTo(bytes, 0);
        Encoding.Unicode.GetBytes(storedName).CopyTo(bytes, 0x30);
        return bytes;
    }
}
