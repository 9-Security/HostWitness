using WinDFIR.Core.Detection;
using WinDFIR.Core.Detection.Sigma;
using WinDFIR.Core.Entities;
using WinDFIR.Core.Index;
using WinDFIR.Providers;
using Xunit;

namespace WinDFIR.Tests;

public class LiveSigmaTests
{
    private static readonly DateTime T0 = new(2026, 12, 24, 9, 0, 0, DateTimeKind.Utc);

    private const string WhoamiPrivRule = """
        title: Whoami privileges
        id: 11111111-1111-1111-1111-111111111111
        status: test
        level: high
        logsource: { product: windows, category: process_creation }
        detection:
          selection_img:
            - Image|endswith: '\whoami.exe'
            - OriginalFileName: 'whoami.exe'
          selection_cli:
            CommandLine|contains: '/priv'
          filter:
            ParentImage|endswith: '\trusted.exe'
          condition: all of selection_* and not filter
        """;

    private const string NeedsCurrentDirectoryRule = """
        title: Needs current directory
        id: 22222222-2222-2222-2222-222222222222
        status: test
        level: medium
        logsource: { product: windows, category: process_creation }
        detection:
          selection:
            Image|endswith: '\cmd.exe'
          filter:
            CurrentDirectory|startswith: 'C:\Windows\'
          condition: selection and not filter
        """;

    private const string ServiceInstallRule = """
        title: Service installed from temp
        id: 33333333-3333-3333-3333-333333333333
        status: test
        level: medium
        logsource: { product: windows, service: system }
        detection:
          selection:
            EventID: 7045
            ImagePath|contains: '\Temp\'
          condition: selection
        """;

    private static SigmaRule Parse(string yaml)
    {
        var (rule, error) = SigmaRuleSet.TryParse(yaml, "test.yml", SigmaRuleOrigin.BuiltIn);
        return rule ?? throw new InvalidOperationException(error);
    }

    private static SigmaRuleSet Rules(params string[] yaml) => SigmaRuleSet.FromRules(yaml.Select(Parse));

    private static ActivityEvent LiveStart(uint pid, string image, string commandLine, string parent = @"C:\Windows\explorer.exe",
        string user = @"HOST\bob", string integrity = "Medium", string originalFileName = "") => new()
    {
        Category = "Process",
        Action = "Start",
        Timestamp = T0,
        SubjectProcess = new ProcessKey(1, pid, T0),
        Evidence = new List<EvidenceRef> { new("LiveProcessProvider", $"PID:{pid}") },
        Summary = $"Process started: x (PID: {pid})",
        Fields = new Dictionary<string, object>
        {
            ["ProcessId"] = (int)pid,
            ["ImagePath"] = image,
            ["CommandLine"] = commandLine,
            ["ParentImagePath"] = parent,
            ["UserName"] = user,
            ["Integrity"] = integrity,
            ["OriginalFileName"] = originalFileName,
            ["Hash"] = new string('a', 64)
        }
    };

    [Fact]
    public void Parser_RecordsCategoryAndEveryFieldTheRuleReads()
    {
        var rule = Parse(WhoamiPrivRule);

        Assert.Equal("process_creation", rule.Category);
        Assert.Equal(new[] { "CommandLine", "Image", "OriginalFileName", "ParentImage" }, rule.Fields.OrderBy(f => f));
    }

    [Fact]
    public void Partition_SkipsRulesThatReadFieldsTheLiveViewLacks()
    {
        var (usable, skipped) = LiveProcessSigma.Partition(Rules(WhoamiPrivRule, NeedsCurrentDirectoryRule, ServiceInstallRule));

        Assert.Equal("Whoami privileges", Assert.Single(usable).Title);
        Assert.Equal("Needs current directory", Assert.Single(skipped).Title); // service rules are in neither list
    }

    [Fact]
    public void ToSigmaEvent_UsesSysmonNames_AndLeavesUnknownValuesOut()
    {
        var view = LiveProcessSigma.ToSigmaEvent(LiveStart(4242, @"C:\Windows\System32\whoami.exe", "whoami /priv",
            user: "Unknown", integrity: "MediumPlus"))!;

        Assert.Equal(LiveProcessSigma.Channel, view.Fields["LogName"]);
        Assert.Equal(@"C:\Windows\System32\whoami.exe", view.Fields["Image"]);
        Assert.Equal(@"C:\Windows\explorer.exe", view.Fields["ParentImage"]);
        Assert.Equal("Medium", view.Fields["IntegrityLevel"]);
        Assert.Equal("SHA256=" + new string('A', 64), view.Fields["Hashes"]);
        Assert.Equal($"4242@{T0.Ticks}", view.Fields["RecordId"]);
        Assert.Equal(Environment.MachineName, view.Fields["MachineName"]);
        Assert.False(view.Fields.ContainsKey("User"));             // "Unknown" is not a user name
        Assert.False(view.Fields.ContainsKey("OriginalFileName")); // empty is left out, so 'exists' and null work
    }

    [Fact]
    public void ToSigmaEvent_IgnoresStartsFromOtherSources()
    {
        var etw = LiveStart(1, @"C:\x.exe", "x");
        etw.Evidence[0] = new EvidenceRef("ETW", "x");
        Assert.Null(LiveProcessSigma.ToSigmaEvent(etw));
    }

    [Fact]
    public void Inspect_MatchesANewProcess_OnceOnly_AndPointsAtTheOriginalStartEvent()
    {
        using var monitor = new LiveSigmaMonitor();
        monitor.UseRules(Rules(WhoamiPrivRule));
        var start = LiveStart(4242, @"C:\Windows\System32\whoami.exe", "whoami /priv");

        var detection = Assert.Single(monitor.Inspect(start));
        Assert.Empty(monitor.Inspect(start));

        Assert.Equal("Whoami privileges", detection.Fields[SigmaScanner.FieldRuleTitle]);
        Assert.Equal(start.SubjectProcess, detection.SubjectProcess);
        var index = new InMemoryActivityIndex(0);
        index.AddEvent(start);
        index.AddEvent(detection);
        var source = DetectionSourceLocator.Find(index, DetectionRecord.From(detection)!);
        Assert.NotNull(source);
        Assert.Equal("Start", source!.Action);
        Assert.Equal(start.SubjectProcess, source.SubjectProcess); // the live start event, not the presented copy
        Assert.False(source.Fields.ContainsKey("LogName"));
    }

    [Fact]
    public void Inspect_FilterOnARecordedFieldStillClearsTheProcess()
    {
        using var monitor = new LiveSigmaMonitor();
        monitor.UseRules(Rules(WhoamiPrivRule));

        Assert.Empty(monitor.Inspect(LiveStart(1, @"C:\Windows\System32\whoami.exe", "whoami /priv", parent: @"C:\Tools\trusted.exe")));
        Assert.Empty(monitor.Inspect(LiveStart(2, @"C:\Windows\System32\whoami.exe", "whoami /all")));
    }

    [Fact]
    public void Inspect_EventLogRecordsUseTheFullRuleSet_AndReportedMatchesAreNotRaisedAgain()
    {
        using var monitor = new LiveSigmaMonitor();
        monitor.UseRules(Rules(ServiceInstallRule));
        var record = new ActivityEvent
        {
            Category = "Persistence",
            Action = "Create",
            Timestamp = T0,
            Evidence = new List<EvidenceRef> { new("EventLog", "System:77") },
            Fields = new Dictionary<string, object>
            {
                ["LogName"] = "System", ["EventId"] = 7045, ["RecordId"] = 77L, ["ImagePath"] = @"C:\Users\bob\AppData\Local\Temp\svc.exe"
            }
        };
        var fromEarlierScan = new SigmaScanner(Rules(ServiceInstallRule)).Scan(new[] { record }).Detections;

        monitor.MarkReported(fromEarlierScan);

        Assert.Single(fromEarlierScan);
        Assert.Empty(monitor.Inspect(record));
        Assert.Empty(monitor.Inspect(Assert.Single(fromEarlierScan))); // detections are never scanned
    }

    [Fact]
    public async Task Worker_ScansPostedEventsAfterLoadingRules()
    {
        using var monitor = new LiveSigmaMonitor();
        var found = new TaskCompletionSource<IReadOnlyList<ActivityEvent>>(TaskCreationOptions.RunContinuationsAsynchronously);
        monitor.DetectionsFound += d => found.TrySetResult(d);

        monitor.Post(LiveStart(4242, @"C:\Windows\System32\whoami.exe", "whoami /priv")); // queued before rules load
        monitor.Start(() => Rules(WhoamiPrivRule));

        var detections = await found.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Single(detections);
        Assert.True(monitor.Stats.RulesLoaded);
        Assert.Equal(1, monitor.Stats.ProcessRules);
    }

    [Fact]
    public void BuiltInRules_ManyProcessRulesRunLive_AndNoneReadsAMissingField()
    {
        var (usable, skipped) = LiveProcessSigma.Partition(SigmaRuleSet.Load(includeBuiltIn: true));

        Assert.True(usable.Count > 300, $"only {usable.Count} usable");
        Assert.True(skipped.Count > 0);
        Assert.All(usable, rule => Assert.All(rule.Fields, field => Assert.Contains(field, LiveProcessSigma.AvailableFields)));
    }

    [Fact]
    public void StatusLine_ShowsLoadingCountsDropsAndFailures()
    {
        var loading = new LiveSigmaStats(false, 0, 0, 0, 0, 0, 0, 0, 0, null);
        var running = new LiveSigmaStats(true, 2088, 1028, 14, 63635, 5, 7, 0, 2, null, "an event could not be scanned: x");
        var stopped = new LiveSigmaStats(true, 2088, 1028, 14, 10, 0, 0, 0, 0, "rules failed\r\nforged line");
        var stoppedAfterFailures = new LiveSigmaStats(true, 2088, 1028, 14, 10, 0, 3, 0, 4, "worker died", "an event could not be scanned: x");

        Assert.Equal("Live Sigma: loading rules...", WinDFIR.UI.MainWindow.FormatLiveSigmaStatus(loading, 0));
        Assert.Equal("Live Sigma: 7 detection(s), 3 high or critical · 63,635 events scanned · 5 not scanned (queue full) · 2 failed to scan",
            WinDFIR.UI.MainWindow.FormatLiveSigmaStatus(running, 3));
        Assert.DoesNotContain('\n', WinDFIR.UI.MainWindow.FormatLiveSigmaStatus(stopped, 0));
        Assert.StartsWith("Live Sigma: stopped (worker died)", WinDFIR.UI.MainWindow.FormatLiveSigmaStatus(stoppedAfterFailures, 0));
    }

    [Fact]
    public void Post_CountsEventsDroppedByAFullQueue()
    {
        using var monitor = new LiveSigmaMonitor(queueCapacity: 1); // not started: nothing drains the queue

        for (var i = 0; i < 10; i++)
            monitor.Post(LiveStart((uint)(100 + i), @"C:\Windows\System32\whoami.exe", "whoami"));

        Assert.Equal(9, monitor.Stats.EventsDropped);
    }

    [Fact]
    public async Task Worker_KeepsRunningWhenTheDetectionHandlerThrows()
    {
        using var monitor = new LiveSigmaMonitor();
        var calls = 0;
        var second = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        monitor.DetectionsFound += _ =>
        {
            if (Interlocked.Increment(ref calls) == 1)
                throw new InvalidOperationException("UI gone");
            second.TrySetResult();
        };
        monitor.Start(() => Rules(WhoamiPrivRule));

        monitor.Post(LiveStart(1, @"C:\Windows\System32\whoami.exe", "whoami /priv"));
        monitor.Post(LiveStart(2, @"C:\Windows\System32\whoami.exe", "whoami /priv"));

        await second.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.False(monitor.Stats.Stopped);
        Assert.Equal(1, monitor.Stats.EventsFailed);
        Assert.Contains("could not be delivered", monitor.Stats.LastEventError);
    }

    [Fact]
    public void Partition_SkipsRulesMatchingAHashTheLiveViewDoesNotCompute()
    {
        var (usable, skipped) = LiveProcessSigma.Partition(Rules(Sha256Rule, ImphashRule));

        Assert.Equal("SHA256 rule", Assert.Single(usable).Title);
        Assert.Equal("Imphash rule", Assert.Single(skipped).Title);
    }

    private const string Sha256Rule = """
        title: SHA256 rule
        id: 33333333-3333-3333-3333-333333333333
        status: test
        level: high
        logsource: { product: windows, category: process_creation }
        detection:
          selection:
            Hashes|contains: 'SHA256=AAAA'
          condition: selection
        """;

    private const string ImphashRule = """
        title: Imphash rule
        id: 44444444-4444-4444-4444-444444444444
        status: test
        level: high
        logsource: { product: windows, category: process_creation }
        detection:
          selection:
            Hashes|contains:
              - 'IMPHASH=BBBB'
              - 'SHA256=CCCC'
          condition: selection
        """;

    [Fact]
    public void RecordQuery_SelectsTheLastRecordReadForItsBookmark() =>
        Assert.Equal("*[System[EventRecordID=1234]]", EventLogProvider.BuildRecordQuery(1234));
}
