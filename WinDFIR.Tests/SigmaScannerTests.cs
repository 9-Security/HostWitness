using WinDFIR.Core.Detection.Sigma;
using WinDFIR.Core.Entities;
using Xunit;
using static WinDFIR.Tests.SigmaEngineTests;

namespace WinDFIR.Tests;

public class SigmaScannerTests
{
    private const string Sysmon = "Microsoft-Windows-Sysmon/Operational";

    internal static SigmaRuleSet SetOf(params SigmaRule[] rules) => SigmaRuleSet.FromRules(rules);

    private static SigmaRule WhoamiRule(string level = "high", string id = "11111111-1111-1111-1111-111111111111") =>
        Rule("  sel:\n    Image|endswith: '\\whoami.exe'\n  condition: sel", level: level, id: id);

    [Fact]
    public void Scan_ProducesDetectionEventWithRuleAndSourceContext()
    {
        var matched = Event(Sysmon, 1, ("Image", "C:\\Windows\\System32\\whoami.exe"));
        var result = new SigmaScanner(SetOf(WhoamiRule())).Scan(new[] { matched, Event(Sysmon, 1, ("Image", "C:\\x\\calc.exe")) });

        var detection = Assert.Single(result.Detections);
        Assert.Equal(SigmaScanner.DetectionCategory, detection.Category);
        Assert.Equal(SigmaScanner.DetectionAction, detection.Action);
        Assert.Equal(matched.Timestamp, detection.Timestamp);
        Assert.StartsWith("[high] Test Rule", detection.Summary);
        Assert.Equal("High", detection.Confidence);
        Assert.Equal("11111111-1111-1111-1111-111111111111", detection.Fields[SigmaScanner.FieldRuleId]);
        Assert.Equal("High", detection.Fields[SigmaScanner.FieldRuleLevel]);
        Assert.Equal(Sysmon, detection.Fields["LogName"]);
        Assert.Equal("42", detection.Fields["RecordId"]);
        Assert.Equal(matched.Evidence, detection.Evidence);
        Assert.Equal(2, result.EventsScanned);
        Assert.Equal(1, result.RulesEvaluated);
    }

    [Fact]
    public void Scan_IgnoresEventsFromOtherProvidersAndExistingDetections()
    {
        var notEventLog = new ActivityEvent
        {
            Timestamp = DateTime.UtcNow,
            Category = "Process",
            Action = "Start",
            Evidence = new List<EvidenceRef>(),
            Fields = new Dictionary<string, object> { ["Image"] = "C:\\whoami.exe" }
        };
        var scanner = new SigmaScanner(SetOf(WhoamiRule()));
        var first = scanner.Scan(new[] { Event(Sysmon, 1, ("Image", "C:\\whoami.exe")) });
        var detection = Assert.Single(first.Detections);

        var second = scanner.Scan(new[] { notEventLog, detection });
        Assert.Empty(second.Detections);
        Assert.Equal(0, second.EventsScanned);
    }

    [Fact]
    public void Rescan_WithExistingDetections_SkipsDuplicates()
    {
        var events = new[] { Event(Sysmon, 1, ("Image", "C:\\whoami.exe")) };
        var scanner = new SigmaScanner(SetOf(WhoamiRule()));
        var first = scanner.Scan(events);

        var second = scanner.Scan(events, first.Detections);
        Assert.Empty(second.Detections);
        Assert.Equal(1, second.DuplicatesSkipped);
    }

    [Fact]
    public void RuleWithTwoMatchingAlternatives_ProducesOneDetection()
    {
        // registry_delete has two alternatives on the same channel; a match must be reported once.
        var rule = Rule("  sel:\n    TargetObject|contains: 'Run'\n  condition: sel",
            "    category: registry_event\n    product: windows");
        var result = new SigmaScanner(SetOf(rule)).Scan(new[] { Event(Sysmon, 12, ("TargetObject", "HKLM\\Run")) });
        Assert.Single(result.Detections);
    }

    [Fact]
    public void Summary_CountsByLevelAndTopRules()
    {
        var high = WhoamiRule("high", "aaaaaaaa-0000-0000-0000-000000000001");
        var medium = Rule("  sel:\n    Image|endswith: '.exe'\n  condition: sel", level: "medium", id: "aaaaaaaa-0000-0000-0000-000000000002");
        var events = Enumerable.Range(0, 3)
            .Select(i => Event(Sysmon, 1, ("Image", i == 0 ? "C:\\whoami.exe" : $"C:\\p{i}.exe"), ("RecordId", (long)i)))
            .ToList();
        var result = new SigmaScanner(SetOf(high, medium)).Scan(events);

        Assert.Equal(1, result.CountByLevel[SigmaLevel.High]);
        Assert.Equal(3, result.CountByLevel[SigmaLevel.Medium]);
        var top = result.TopRules(5);
        Assert.Equal(SigmaLevel.High, top[0].Level);
        Assert.Equal(3, top[1].Count);
    }

    [Fact]
    public void Load_UserFolder_LoadsRulesAndReportsIssues()
    {
        var dir = Directory.CreateTempSubdirectory("hw_sigma_").FullName;
        try
        {
            File.WriteAllText(Path.Combine(dir, "good.yml"),
                "title: Good\nid: g-1\nlevel: high\nlogsource:\n  product: windows\n  category: process_creation\n" +
                "detection:\n  s:\n    Image|endswith: '\\x.exe'\n  condition: s\n");
            File.WriteAllText(Path.Combine(dir, "bad.yml"), "title: Bad\nlogsource:\n  product: linux\ndetection:\n  s:\n    a: b\n  condition: s\n");
            File.WriteAllText(Path.Combine(dir, "big.yaml"), new string('#', SigmaRuleSet.MaxRuleFileBytes + 1));
            File.WriteAllText(Path.Combine(dir, "notes.txt"), "ignored");

            var set = SigmaRuleSet.Load(includeBuiltIn: false, new[] { dir, Path.Combine(dir, "missing") });

            var rule = Assert.Single(set.Rules);
            Assert.Equal("g-1", rule.Id);
            Assert.Equal(SigmaRuleOrigin.UserFolder, rule.Origin);
            Assert.Null(set.BuiltIn);
            Assert.Equal(3, set.Issues.Count);
            Assert.Contains(set.Issues, i => i.SourcePath == "bad.yml" && i.Reason.Contains("product"));
            Assert.Contains(set.Issues, i => i.SourcePath == "big.yaml" && i.Reason.Contains("larger"));
            Assert.Contains(set.Issues, i => i.Reason.Contains("does not exist"));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void UserRuleOverridingBuiltIn_IsReportedInSummaryAndManifest()
    {
        var builtIn = SigmaRuleSet.Load(includeBuiltIn: true);
        var target = builtIn.Rules.First();
        var dir = Directory.CreateTempSubdirectory("hw_sigma_override_").FullName;
        try
        {
            File.WriteAllText(Path.Combine(dir, "override.yml"),
                $"title: Never Matches\nid: {target.Id}\nlevel: low\nlogsource:\n  product: windows\n  service: system\n" +
                "detection:\n  s:\n    EventID: -1\n  condition: s\n");
            var set = SigmaRuleSet.Load(includeBuiltIn: true, new[] { dir });

            var overridden = Assert.Single(set.OverriddenBuiltInRules);
            Assert.Equal(target.Id, overridden.Id);
            var result = new SigmaScanner(set).Scan(Array.Empty<ActivityEvent>());
            Assert.Contains("replaced by your rules", SigmaDetectionService.FormatSummary(set, result));
            Assert.Equal(1, SigmaDetectionService.BuildManifestEntry(set, result)["builtInRulesOverridden"]);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void BuiltInRules_AllLoadWithoutIssues()
    {
        var set = SigmaRuleSet.Load(includeBuiltIn: true);

        Assert.NotNull(set.BuiltIn);
        Assert.True(set.Rules.Count > 1000, $"only {set.Rules.Count} built-in rules");
        Assert.Empty(set.Issues);
        Assert.Equal(set.BuiltIn!.RuleCount, set.Rules.Count);
        Assert.All(set.Rules, r => Assert.Equal(SigmaRuleOrigin.BuiltIn, r.Origin));
        Assert.All(set.Rules, r => Assert.True(r.Level >= SigmaLevel.Medium, r.SourcePath));
        Assert.False(string.IsNullOrEmpty(set.BuiltIn.Commit));
        Assert.Contains("DRL", set.BuiltIn.License);
        // DRL 1.1 attribution: every built-in rule links back to its SigmaHQ source and names its author.
        Assert.All(set.Rules, r => Assert.StartsWith("https://github.com/SigmaHQ/sigma/blob/" + set.BuiltIn.Commit + "/rules/windows/", r.Url));
        Assert.All(set.Rules, r => Assert.DoesNotContain('\\', r.Url!));
        Assert.All(set.Rules, r => Assert.False(string.IsNullOrWhiteSpace(r.Author), r.SourcePath));
    }
}
