using System.Globalization;
using WinDFIR.Core.Detection.Hunts;
using WinDFIR.Core.Detection.Sigma;
using WinDFIR.Core.Entities;
using WinDFIR.Core.Normalization;
using WinDFIR.Providers.Parsers;
using WinDFIR.Providers;
using Xunit;
using Xunit.Abstractions;

namespace WinDFIR.Tests;

/// <summary>
/// Persistence-then-execute over a real KAPE extract: registry hives (Run keys, services, TaskCache), task XML,
/// Startup folders and Prefetch, as the providers read them. Gated on the sample being present.
/// </summary>
public class PersistenceExecutionRealSampleTests
{
    private const string Root = @"D:\cursor\KDFIR\KAPE\KAPE_Extracted\C";
    private readonly ITestOutputHelper _output;

    public PersistenceExecutionRealSampleTests(ITestOutputHelper output) => _output = output;

    [Fact]
    public async Task RealExtract_PersistenceEntriesResolve_AndTheHuntRuns()
    {
        var config = Path.Combine(Root, "Windows", "System32", "config");
        if (!File.Exists(Path.Combine(config, "SOFTWARE")))
            return;

        var events = new List<ActivityEvent>();
        var gate = new object();
        void Collect(object? _, ActivityEvent e) { lock (gate) events.Add(ActivityEventNormalizer.Normalize(e)); }

        var hives = new OfflineHiveRegistryProvider();
        hives.AddHivePath(Path.Combine(config, "SYSTEM"));
        hives.AddHivePath(Path.Combine(config, "SOFTWARE"));
        foreach (var ntuser in Directory.EnumerateDirectories(Path.Combine(Root, "Users"))
                     .Select(u => Path.Combine(u, "NTUSER.DAT")).Where(File.Exists))
            hives.AddHivePath(ntuser);
        hives.EventProduced += Collect;
        await hives.StartAsync();
        await WaitForQuietAsync(() => { lock (gate) return events.Count; }, TimeSpan.FromSeconds(240));
        await hives.StopAsync();

        var tasks = new ScheduledTaskProvider(Path.Combine(Root, "Windows", "System32", "Tasks"));
        tasks.EventProduced += Collect;
        var startupFolders = Directory.EnumerateDirectories(Path.Combine(Root, "Users"))
            .Select(u => Path.Combine(u, @"AppData\Roaming\Microsoft\Windows\Start Menu\Programs\Startup"))
            .Append(Path.Combine(Root, @"ProgramData\Microsoft\Windows\Start Menu\Programs\StartUp"))
            .Where(Directory.Exists).ToList();
        var startup = new StartupFolderProvider(startupFolders);
        startup.EventProduced += Collect;
        await tasks.StartAsync();
        await startup.StartAsync();
        await WaitForQuietAsync(() => { lock (gate) return events.Count; }, TimeSpan.FromSeconds(60));
        await tasks.StopAsync();
        await startup.StopAsync();

        foreach (var pf in Directory.EnumerateFiles(Path.Combine(Root, "Windows", "Prefetch"), "*.pf"))
        {
            if (PrefetchParser.Parse(pf) is not { } record)
                continue;
            events.Add(ActivityEventNormalizer.Normalize(new ActivityEvent
            {
                Timestamp = record.RunTimesUtc.FirstOrDefault(),
                Category = "File",
                Action = "Execute",
                Evidence = new List<EvidenceRef> { new("Prefetch", pf) },
                Summary = $"Prefetch execution: {record.ProcessExe}",
                Fields = new Dictionary<string, object>
                {
                    ["PrefetchFileName"] = record.PrefetchFileName,
                    ["ProcessPath"] = record.ProcessPath,
                    ["RunTimes"] = string.Join(";", record.RunTimesUtc.Select(t => t.ToString("O", CultureInfo.InvariantCulture)))
                }
            }));
        }

        var persistence = PersistenceEvidence.FromEvents(events);
        foreach (var group in persistence.GroupBy(p => p.Mechanism))
            _output.WriteLine($"{group.Key}: {group.Count()} entries, outside system folders: " +
                              $"{group.Count(p => PersistenceExecutionHunt.IsOutsideSystemFolders(p.Target.Normalized))}");
        foreach (var p in persistence.Where(p => PersistenceExecutionHunt.IsOutsideSystemFolders(p.Target.Normalized)))
            _output.WriteLine($"  candidate {p.Mechanism} | {p.Name} | {p.Target.Normalized} | set up {p.SetupUtc:O} ({p.TimeSource})");

        var result = HuntRunner.Run(events);
        foreach (var d in result.Detections)
            _output.WriteLine($"HIT {d.Fields[SigmaScanner.FieldRuleLevel]} {d.Summary}");
        _output.WriteLine($"events={events.Count:N0} persistence={result.PersistenceExamined} detections={result.Detections.Count} in {result.Elapsed.TotalMilliseconds:N0} ms");

        Assert.Contains(persistence, p => p.Mechanism == PersistenceEvidence.Service);
        Assert.Contains(persistence, p => p.Mechanism == PersistenceEvidence.ScheduledTask);
        Assert.Contains(persistence, p => p.Mechanism == PersistenceEvidence.RunKey);
        // Real service image paths are long: they must survive the offline hive provider whole.
        Assert.Contains(persistence, p => p.Mechanism == PersistenceEvidence.Service && p.Command.Length > 40);
    }

    /// <summary>Waits until the count stops growing for 3 s (the providers have no completion signal), bounded.</summary>
    private static async Task WaitForQuietAsync(Func<int> count, TimeSpan timeout)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var last = -1;
        var stableSince = sw.Elapsed;
        while (sw.Elapsed < timeout)
        {
            var now = count();
            if (now != last)
            {
                last = now;
                stableSince = sw.Elapsed;
            }
            else if (now > 0 && sw.Elapsed - stableSince > TimeSpan.FromSeconds(3))
            {
                return;
            }
            await Task.Delay(200);
        }
    }
}
