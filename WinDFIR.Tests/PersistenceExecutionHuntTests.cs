using System.Globalization;
using WinDFIR.Core.Detection;
using WinDFIR.Core.Detection.Hunts;
using WinDFIR.Core.Detection.Sigma;
using WinDFIR.Core.Entities;
using WinDFIR.Providers;
using Xunit;

namespace WinDFIR.Tests;

public class PersistenceExecutionHuntTests
{
    private static readonly DateTime T0 = new(2026, 11, 20, 9, 0, 0, DateTimeKind.Utc);
    private const string Updater = @"C:\Users\bob\AppData\Roaming\Upd\updater.exe";

    private static ActivityEvent OfflineRun(DateTime keyWritten, string command, string query = "User Run", string valueName = "Updater") => new()
    {
        Timestamp = keyWritten,
        Category = "Registry",
        Action = "Query",
        Evidence = new List<EvidenceRef> { new("RegistryHive", @"C:\Users\bob\NTUSER.DAT") },
        Summary = $"{query}: Run\\{valueName}",
        Fields = new Dictionary<string, object>
        {
            ["QueryName"] = query,
            ["Mode"] = "Offline",
            ["HivePath"] = @"C:\Users\bob\NTUSER.DAT",
            ["ValueName"] = valueName,
            ["ValueText"] = command,
            ["ValueData"] = "22 00 43 00" // the hex rendering is cut; ValueText is what the hunt reads
        }
    };

    private static ActivityEvent Prefetch(string devicePath, params DateTime[] runs) => new()
    {
        Timestamp = runs.Max(),
        Category = "File",
        Action = "Execute",
        Evidence = new List<EvidenceRef> { new("Prefetch", @"C:\Windows\Prefetch\X.pf") },
        Summary = "Prefetch execution",
        Fields = new Dictionary<string, object>
        {
            ["PrefetchFileName"] = "X.pf",
            ["ProcessPath"] = devicePath,
            ["RunTimes"] = string.Join(";", runs.Select(r => r.ToString("O", CultureInfo.InvariantCulture)))
        }
    };

    private static ActivityEvent ProcessStart(DateTime at, string image) => new()
    {
        Timestamp = at,
        Category = "Process",
        Action = "Start",
        Evidence = new List<EvidenceRef> { new("EventLog", "Sysmon:1") },
        Summary = $"Process create: {image}",
        Fields = new Dictionary<string, object> { ["Image"] = image, ["LogName"] = "Microsoft-Windows-Sysmon/Operational", ["EventId"] = 1, ["MachineName"] = "WS01" }
    };

    private static ActivityEvent EventLog(DateTime at, string log, int id, Dictionary<string, object> data)
    {
        data["LogName"] = log;
        data["EventId"] = id;
        return new ActivityEvent { Timestamp = at, Category = "System", Action = "Query", Evidence = new List<EvidenceRef> { new("EventLog", log) }, Summary = $"{log} {id}", Fields = data };
    }

    private static ActivityEvent TaskXml(DateTime registered, string name, string command) => new()
    {
        Timestamp = registered,
        Category = "Persistence",
        Action = "ScheduledTask",
        Evidence = new List<EvidenceRef> { new("ScheduledTask", @"C:\Windows\System32\Tasks" + name) },
        Summary = $"Task {name}",
        Fields = new Dictionary<string, object> { ["TaskName"] = name, ["ExecCommand"] = command, ["RegistrationDate"] = registered.ToString("O") }
    };

    private static ActivityEvent TaskCache(string guid, string? path = null, DateTime? created = null)
    {
        var fields = new Dictionary<string, object> { ["TaskCache_Guid"] = guid, ["QueryName"] = "TaskCache", ["Mode"] = "Offline" };
        if (path is not null) fields["TaskCache_Path"] = path;
        if (created is not null) fields["TaskCache_CreatedUtc"] = created.Value.ToString("O");
        return new ActivityEvent { Timestamp = T0, Category = "Registry", Action = "Query", Evidence = new List<EvidenceRef> { new("RegistryHive", "SOFTWARE") }, Summary = "TaskCache", Fields = fields };
    }

    [Theory]
    [InlineData("\"C:\\Users\\bob\\AppData\\Roaming\\Upd\\updater.exe\" /silent", null, @"users\bob\appdata\roaming\upd\updater.exe")]
    [InlineData(@"C:\Program Files\Vendor App\app.exe --tray", null, @"program files\vendor app\app.exe")]
    [InlineData(@"%APPDATA%\Upd\updater.exe", "bob", @"users\bob\appdata\roaming\upd\updater.exe")]
    [InlineData(@"%LOCALAPPDATA%\Upd\updater.exe", null, @"users\*\appdata\local\upd\updater.exe")]
    [InlineData(@"%SystemRoot%\System32\svchost.exe -k netsvcs", null, @"windows\system32\svchost.exe")]
    [InlineData(@"\SystemRoot\System32\svchost.exe", null, @"windows\system32\svchost.exe")]
    [InlineData(@"system32\svchost.exe -k LocalService", null, @"windows\system32\svchost.exe")]
    [InlineData(@"\??\C:\ProgramData\svc\svc.exe", null, @"programdata\svc\svc.exe")]
    public void CommandTarget_ResolvesTheProgram(string command, string? user, string expected) =>
        Assert.Equal(expected, CommandTarget.Parse(command, user)?.Normalized);

    [Theory]
    [InlineData(@"C:\Users\bob\run.ps1")]                     // script: the process is the interpreter
    [InlineData("updater.exe")]                                // bare name
    [InlineData(@"%WEIRDVAR%\x.exe")]                         // unknown variable
    [InlineData(@"\SystemRoot\System32\drivers\x.sys")]       // driver
    [InlineData("")]
    public void CommandTarget_NothingToMatchOn(string command) => Assert.Null(CommandTarget.Parse(command));

    [Fact]
    public void AnyUserTarget_MatchesExactlyOneProfileFolder()
    {
        var target = CommandTarget.Parse(@"%APPDATA%\Upd\updater.exe")!;
        Assert.True(target.Matches(@"users\bob\appdata\roaming\upd\updater.exe"));
        Assert.False(target.Matches(@"users\bob\x\appdata\roaming\upd\updater.exe"));
        Assert.False(target.Matches(@"users\appdata\roaming\upd\updater.exe"));
        Assert.False(target.Matches(@"programdata\appdata\roaming\upd\updater.exe"));
    }

    [Fact]
    public void RunKeyProgram_RunAfterTheKeyWasWritten_IsDetected()
    {
        var detection = Assert.Single(PersistenceExecutionHunt.Find(new[]
        {
            OfflineRun(T0, "\"" + Updater + "\" /silent"),
            Prefetch(@"\VOLUME{01dabc12-3456}\USERS\BOB\APPDATA\ROAMING\UPD\UPDATER.EXE", T0.AddMinutes(-30), T0.AddMinutes(10), T0.AddHours(5))
        }));

        var record = DetectionRecord.From(detection)!;
        Assert.True(record.IsCorrelation);
        Assert.Equal(PersistenceExecutionHunt.RuleId, record.RuleId);
        Assert.Equal(T0.AddMinutes(10), detection.Timestamp);          // first run at/after set-up
        Assert.Equal(SigmaLevel.Medium.ToString(), detection.Fields[SigmaScanner.FieldRuleLevel]);
        Assert.Contains("attack.t1547.001", (string)detection.Fields[SigmaScanner.FieldRuleTags]);
        Assert.Contains(record.EvidenceChain, c => c.Label == "Persistence" && c.Value == "Run key: HKCU (bob) Run \"Updater\"");
        Assert.Contains(record.EvidenceChain, c => c.Label == "Set-up time from" && c.Value.Contains("may be older"));
        Assert.Contains(record.EvidenceChain, c => c.Label == "Also ran before (UTC)" && c.Value.StartsWith("2026-11-20T08:30"));
        Assert.Contains("updater.exe (run key HKCU (bob) Run \"Updater\"): first recorded run 10m 00s after it was set up", detection.Summary);
    }

    [Fact]
    public void ProgramInATempFolder_IsHigh() =>
        Assert.Equal(SigmaLevel.High, PersistenceExecutionHunt.LevelFor(@"users\bob\appdata\local\temp\x\a.exe"));

    [Fact]
    public void RunOnlyBeforeTheEntry_IsNotDetected() =>
        Assert.Empty(PersistenceExecutionHunt.Find(new[] { OfflineRun(T0, Updater), ProcessStart(T0.AddMinutes(-5), Updater) }));

    [Theory]
    [InlineData(@"C:\Windows\System32\rundll32.exe C:\Users\bob\x.dll,Start")]
    [InlineData(@"C:\Program Files\Vendor\app.exe")]
    public void ProgramsInSystemFolders_AreNotHunted(string command)
    {
        var program = CommandTarget.Parse(command)!.Path;
        Assert.Empty(PersistenceExecutionHunt.Find(new[] { OfflineRun(T0, command), ProcessStart(T0.AddMinutes(1), program) }));
    }

    [Fact]
    public void WindowsTemp_IsNotTreatedAsASystemFolder()
    {
        var detection = Assert.Single(PersistenceExecutionHunt.Find(new[]
            { OfflineRun(T0, @"C:\Windows\Temp\svc.exe", query: "Run"), ProcessStart(T0.AddMinutes(1), @"C:\Windows\Temp\svc.exe") }));
        Assert.Equal(SigmaLevel.High.ToString(), detection.Fields[SigmaScanner.FieldRuleLevel]);
    }

    [Fact]
    public void ServiceInstalledEvent_GivesAnExactSetupTime()
    {
        var detection = Assert.Single(PersistenceExecutionHunt.Find(new[]
        {
            EventLog(T0, "System", 7045, new() { ["ServiceName"] = "SvcHelper", ["ImagePath"] = @"C:\ProgramData\svc\svc.exe" }),
            ProcessStart(T0.AddSeconds(30), @"C:\ProgramData\svc\svc.exe")
        }));
        var record = DetectionRecord.From(detection)!;
        Assert.Contains(record.EvidenceChain, c => c.Label == "Set-up time from" && c.Value == "System event 7045 (service installed)");
        Assert.Contains("attack.t1543.003", (string)detection.Fields[SigmaScanner.FieldRuleTags]);
        Assert.Equal("WS01", detection.Fields["MachineName"]);
    }

    [Fact]
    public void TaskCreatedEvent_CommandIsReadFromTheTaskXml()
    {
        const string xml = "<Task><Actions><Exec><Command>C:\\Users\\bob\\AppData\\Local\\Temp\\a b\\x.exe</Command>" +
                           "<Arguments>-q &amp; -z</Arguments></Exec></Actions></Task>";
        Assert.Equal("\"C:\\Users\\bob\\AppData\\Local\\Temp\\a b\\x.exe\" -q & -z", PersistenceEvidence.TaskXmlCommand(xml));
        var detection = Assert.Single(PersistenceExecutionHunt.Find(new[]
        {
            EventLog(T0, "Security", 4698, new() { ["TaskName"] = @"\Upd", ["TaskContent"] = xml }),
            ProcessStart(T0.AddMinutes(2), @"C:\Users\bob\AppData\Local\Temp\a b\x.exe")
        }));
        Assert.Equal(SigmaLevel.High.ToString(), detection.Fields[SigmaScanner.FieldRuleLevel]);
    }

    [Fact]
    public void ScheduledTask_UsesTheTaskCacheCreationTime_AndMergesSourcesOfTheSameProgram()
    {
        // The XML's RegistrationDate is author-written (here back-dated a year); TaskCache records the real creation.
        var detection = Assert.Single(PersistenceExecutionHunt.Find(new[]
        {
            TaskXml(T0.AddYears(-1), @"\Upd", @"C:\ProgramData\Upd\upd.exe"),
            TaskCache("{G1}", path: @"\Upd"),
            TaskCache("{G1}", created: T0),
            EventLog(T0.AddSeconds(1), "Security", 4698, new() { ["TaskName"] = @"\Upd", ["TaskContent"] = @"<Command>C:\ProgramData\Upd\upd.exe</Command>" }),
            ProcessStart(T0.AddMinutes(-10), @"C:\ProgramData\Upd\upd.exe"),   // before creation
            ProcessStart(T0.AddMinutes(5), @"C:\ProgramData\Upd\upd.exe")
        }));

        Assert.Equal(T0.AddMinutes(5), detection.Timestamp);
        var record = DetectionRecord.From(detection)!;
        Assert.Contains(record.EvidenceChain, c => c.Label == "Set-up time from" && c.Value == "TaskCache creation time");
        Assert.Contains(record.EvidenceChain, c => c.Label == "Persistence" && c.Value == @"Scheduled task: \Upd");
    }

    [Fact]
    public void EventLogPayload_NamedLikeARegistryRunValue_IsNotPersistenceEvidence()
    {
        var forged = OfflineRun(T0, Updater);
        forged.Fields["LogName"] = "Application";
        Assert.Empty(PersistenceEvidence.FromEvents(new[] { forged }));
    }

    [Fact]
    public void Runner_RunsBothHunts_AndDoesNotRepeatAHit()
    {
        var events = new List<ActivityEvent> { OfflineRun(T0, Updater), ProcessStart(T0.AddMinutes(1), Updater) };
        var first = HuntRunner.Run(events);
        Assert.Single(first.Detections);
        Assert.Equal(1, first.PersistenceExamined);

        events.AddRange(first.Detections);
        var second = HuntRunner.Run(events);
        Assert.Empty(second.Detections);
        Assert.Equal(1, second.DuplicatesSkipped);
        Assert.Contains("and 1 persistence entries", HuntRunner.FormatSummary(second));
    }

    [Fact]
    public void LocatorFindsTheExecutionTheHitIsAnchoredOn()
    {
        var run = ProcessStart(T0.AddMinutes(1), Updater);
        var index = new WinDFIR.Core.Index.SnapshotActivityIndex(new[] { OfflineRun(T0, Updater), run });
        var record = DetectionRecord.From(Assert.Single(HuntRunner.RunIndex(index).Detections))!;
        Assert.Same(run, DetectionSourceLocator.Find(index, record));
    }

    [Fact]
    public void OfflineHive_KeepsTheWholeServiceImagePath_NotTheCutHex()
    {
        const string longPath = @"C:\ProgramData\Some Vendor Name\Service Host\bin\x64\service-host.exe -k run";
        var raw = System.Text.Encoding.Unicode.GetBytes(longPath + "\0");
        var hex = BitConverter.ToString(raw).Replace("-", " ");
        var display = hex[..200] + "...";
        var events = OfflineHiveRegistryProvider.BuildOfflineRegistryValueEventsForTest(
            new Dictionary<string, object> { ["QueryName"] = "Services", ["Mode"] = "Offline" },
            @"SYSTEM\ControlSet001\Services\SvcHost", T0, "Services", @"ControlSet001\Services\SvcHost", "ImagePath", "RegExpandSz",
            display, raw, @"C:\Windows\System32\config\SYSTEM", valueText: OfflineHiveRegistryProvider.DecodedText("RegExpandSz", longPath));

        var e = Assert.Single(events);
        Assert.Equal(longPath, e.Fields["ValueText"]);
        Assert.Equal(longPath, e.Fields["ServiceImagePath"]);
        Assert.Null(OfflineHiveRegistryProvider.DecodedText("RegBinary", "01 02"));
    }

    [Theory]
    [InlineData(@"C:\Users\Public\evil.scr /s C:\Windows\notepad.exe", @"users\public\evil.scr")]
    [InlineData(@"C:\Users\Public\a.com C:\x\b.exe", @"users\public\a.com")]
    [InlineData(@"C:\Users\Public\tool.exe -c C:\x\b.scr", @"users\public\tool.exe")]
    public void CommandTarget_UnquotedProgram_IsTheEarliestProgram(string command, string expected) =>
        Assert.Equal(expected, CommandTarget.Parse(command)?.Normalized);

    [Theory]
    [InlineData(@"temp\svc.exe")]
    [InlineData(@"tmp\x\svc.exe")]
    [InlineData(@"downloads\svc.exe")]
    [InlineData(@"users\public\svc.exe")]
    [InlineData(@"users\bob\appdata\local\temp\svc.exe")]
    public void StagingFolders_AtTheRootOrNested_AreHigh(string target) =>
        Assert.Equal(SigmaLevel.High, PersistenceExecutionHunt.LevelFor(target));

    [Theory]
    [InlineData(@"programdata\vendor\agent.exe")]
    [InlineData(@"tools\temporary\x.exe")]
    public void OtherFolders_AreMedium(string target) =>
        Assert.Equal(SigmaLevel.Medium, PersistenceExecutionHunt.LevelFor(target));

    [Fact]
    public void TaskWithAFutureAuthorDate_UsesTheFileWriteTime_AndIsStillReported()
    {
        var task = TaskXml(new DateTime(2099, 1, 1, 0, 0, 0, DateTimeKind.Utc), @"\Upd", @"C:\ProgramData\Upd\upd.exe");
        task.Fields["TaskFileWrittenUtc"] = T0.ToString("O", CultureInfo.InvariantCulture);
        var detection = Assert.Single(PersistenceExecutionHunt.Find(new[] { task, ProcessStart(T0.AddMinutes(5), @"C:\ProgramData\Upd\upd.exe") }));
        var record = DetectionRecord.From(detection)!;
        Assert.Contains(record.EvidenceChain, c => c.Label == "Set-up time from" && c.Value.StartsWith("task file last written (the author's date is later)"));
        Assert.Equal(T0.ToString("O", CultureInfo.InvariantCulture), detection.Fields[HuntFields.PersistenceTime]);
    }

    [Fact]
    public void TaskWithAFutureAuthorDate_AndNoFileTime_HasAnUnknownSetupTime_AndIsStillReported()
    {
        var task = TaskXml(new DateTime(2099, 1, 1, 0, 0, 0, DateTimeKind.Utc), @"\Upd", @"C:\ProgramData\Upd\upd.exe");
        var detection = Assert.Single(PersistenceExecutionHunt.Find(new[] { task, ProcessStart(T0, @"C:\ProgramData\Upd\upd.exe") }));
        Assert.Equal("unknown", detection.Fields[HuntFields.PersistenceTime]);
        Assert.Equal("unknown", detection.Fields[HuntFields.Delay]);
        Assert.Contains("ran (set-up time unknown)", detection.Summary);
    }

    [Fact]
    public void SameProgram_ViaAnyUserAndConcreteUserPaths_GivesOneDetection()
    {
        // Offline NTUSER Run (%APPDATA% with user bob) and Sysmon 13 for the same value (user unknown).
        var sysmon13 = EventLog(T0.AddSeconds(-5), "Microsoft-Windows-Sysmon/Operational", 13, new()
        {
            ["TargetObject"] = @"HKU\S-1-5-21-1\Software\Microsoft\Windows\CurrentVersion\Run\Updater",
            ["Details"] = @"%APPDATA%\Upd\updater.exe"
        });
        var detection = Assert.Single(PersistenceExecutionHunt.Find(new[]
        {
            OfflineRun(T0, @"%APPDATA%\Upd\updater.exe"),
            sysmon13,
            ProcessStart(T0.AddMinutes(1), Updater)
        }));
        var record = DetectionRecord.From(detection)!;
        Assert.Contains(record.EvidenceChain, c => c.Label == "Set-up time from" && c.Value.StartsWith("Sysmon event 13"));
        Assert.Contains(record.EvidenceChain, c => c.Label == "Persistence" && c.Value.Contains("HKCU (bob) Run") && c.Value.Contains("CurrentVersion\\Run\\Updater"));
    }

    [Fact]
    public void Runner_RewrittenRunKey_DoesNotReportTheSameRunAgain()
    {
        var run = ProcessStart(T0.AddMinutes(5), Updater);
        var first = HuntRunner.Run(new[] { OfflineRun(T0, Updater), run });
        var detection = Assert.Single(first.Detections);

        // Re-collected later: another app rewrote the key (new last-write time) and the value gained an argument.
        var second = HuntRunner.Run(new[] { OfflineRun(T0.AddMinutes(1), Updater + " /tray"), run, detection });
        Assert.Empty(second.Detections);
        Assert.Equal(1, second.DuplicatesSkipped);
    }

    [Theory]
    [InlineData("512", "0x00000200")]
    [InlineData("0x200", "0x200")]
    [InlineData("00 02 00 00", "00 02 00 00")]
    [InlineData("18446744073709551615", "0xFFFFFFFFFFFFFFFF")]
    public void IfeoFlags_AreShownInHex(string value, string expected) =>
        Assert.Equal(expected, WinDFIR.Providers.Parsers.OfflineRegistryPersistenceEnrichment.AsFlags(value));
}
