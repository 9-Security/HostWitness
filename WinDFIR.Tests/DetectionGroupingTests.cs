using WinDFIR.Core.Detection;
using WinDFIR.Core.Detection.Sigma;
using WinDFIR.Core.Entities;
using WinDFIR.Core.Index;
using Xunit;
using static WinDFIR.Tests.SigmaEngineTests;

namespace WinDFIR.Tests;

public class DetectionGroupingTests
{
    private const string Sysmon = "Microsoft-Windows-Sysmon/Operational";
    private static readonly DateTime T0 = new(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc);

    internal static ActivityEvent Detection(string ruleId, string level, string tags, string host = "HOST1",
        string recordId = "42", DateTime? at = null, string title = "")
    {
        return new ActivityEvent
        {
            Timestamp = at ?? T0,
            Category = SigmaScanner.DetectionCategory,
            Action = SigmaScanner.DetectionAction,
            Evidence = new List<EvidenceRef>(),
            Summary = $"[{level}] {title}",
            Fields = new Dictionary<string, object>
            {
                [SigmaScanner.FieldDetector] = SigmaScanner.DetectorSigma,
                [SigmaScanner.FieldRuleId] = ruleId,
                [SigmaScanner.FieldRuleTitle] = title.Length > 0 ? title : "Rule " + ruleId,
                [SigmaScanner.FieldRuleLevel] = level,
                [SigmaScanner.FieldRuleTags] = tags,
                ["LogName"] = Sysmon,
                ["EventId"] = "1",
                ["RecordId"] = recordId,
                ["MachineName"] = host
            }
        };
    }

    [Fact]
    public void AttackTags_SplitsTacticsTechniquesAndGroups()
    {
        var attack = AttackTags.Parse(new[]
        {
            "attack.execution", "attack.t1059.001", "attack.T1059", "attack.defense-evasion", "attack.g0007",
            "attack.s0002", "cve.2021-1675", "detection.threat-hunting", "attack.execution", "attack.t12", "attack."
        });

        Assert.Equal(new[] { "execution", "defense-evasion", "t12" }, attack.Tactics);
        Assert.Equal(new[] { "T1059.001", "T1059" }, attack.Techniques);
        Assert.Equal(new[] { "G0007", "S0002" }, attack.GroupsAndSoftware);
    }

    [Fact]
    public void TacticRank_PlacesAttackV18TacticsWhereDefenseEvasionWas()
    {
        Assert.True(AttackTags.TacticRank("stealth") > AttackTags.TacticRank("privilege-escalation"));
        Assert.True(AttackTags.TacticRank("defense-impairment") < AttackTags.TacticRank("credential-access"));
        Assert.Equal(AttackTags.TacticOrder.Count, AttackTags.TacticRank("made-up-tactic"));
    }

    [Theory]
    [InlineData("defense-evasion", "Defense Evasion")]
    [InlineData("command-and-control", "Command and Control")]
    [InlineData("execution", "Execution")]
    public void TacticDisplayName_IsTitleCase(string tactic, string expected) =>
        Assert.Equal(expected, AttackTags.TacticDisplayName(tactic));

    [Fact]
    public void DetectionRecord_IgnoresNonDetections()
    {
        Assert.Null(DetectionRecord.From(Event(Sysmon, 1)));
        var records = DetectionRecord.FromEvents(new[] { Event(Sysmon, 1), Detection("a", "high", "") });
        Assert.Single(records);
    }

    [Fact]
    public void DetectionRecord_UnknownLevel_FallsBackToMedium()
    {
        Assert.Equal(SigmaLevel.Medium, DetectionRecord.From(Detection("a", "bogus", ""))!.Level);
        Assert.Equal(SigmaLevel.Medium, DetectionRecord.From(Detection("a", "99", ""))!.Level);
        Assert.Equal(SigmaLevel.Critical, DetectionRecord.From(Detection("a", "Critical", ""))!.Level);
    }

    [Fact]
    public void GroupByRule_OrdersBySeverityThenCount()
    {
        var records = DetectionRecord.FromEvents(new[]
        {
            Detection("low-rule", "low", "", recordId: "1"),
            Detection("low-rule", "low", "", recordId: "2"),
            Detection("high-rule", "high", "", recordId: "3"),
            Detection("med-rule", "medium", "", recordId: "4"),
            Detection("med-rule", "medium", "", recordId: "5"),
            Detection("med-rule2", "medium", "", recordId: "6")
        });

        var groups = DetectionGrouping.Group(records, DetectionGroupBy.Rule);

        Assert.Equal(new[] { "high-rule", "med-rule", "med-rule2", "low-rule" }, groups.Select(g => g.Key));
        Assert.Equal(2, groups[1].Count);
    }

    [Fact]
    public void GroupByTactic_PutsMultiTacticHitInEachGroup_KillChainOrder_NoTacticLast()
    {
        var records = DetectionRecord.FromEvents(new[]
        {
            Detection("a", "high", "attack.persistence, attack.privilege-escalation, attack.t1543.003"),
            Detection("b", "medium", "attack.execution, attack.t1059.001", recordId: "7"),
            Detection("c", "low", "detection.threat-hunting", recordId: "8")
        });

        var groups = DetectionGrouping.Group(records, DetectionGroupBy.Tactic);

        Assert.Equal(new[] { "Execution", "Persistence", "Privilege Escalation", DetectionGrouping.NoTacticLabel },
            groups.Select(g => g.Label));
        Assert.Equal(4, groups.Sum(g => g.Count)); // one hit counted under two tactics
    }

    [Fact]
    public void GroupByTechnique_And_Level_And_Host()
    {
        var records = DetectionRecord.FromEvents(new[]
        {
            Detection("a", "high", "attack.t1059.001", host: "H1"),
            Detection("b", "critical", "attack.t1059.001, attack.t1105", host: "H2", recordId: "2"),
            Detection("c", "low", "", host: "", recordId: "3")
        });

        var byTechnique = DetectionGrouping.Group(records, DetectionGroupBy.Technique);
        Assert.Equal(new[] { "T1059.001", "T1105", "" }, byTechnique.Select(g => g.Key));
        Assert.Equal(SigmaLevel.Critical, byTechnique[0].MaxLevel);
        Assert.Equal(2, byTechnique[0].RuleCount);

        var byLevel = DetectionGrouping.Group(records, DetectionGroupBy.Level);
        Assert.Equal(new[] { "critical", "high", "low" }, byLevel.Select(g => g.Label));

        var byHost = DetectionGrouping.Group(records, DetectionGroupBy.Host);
        Assert.Contains(byHost, g => g.Label == DetectionGrouping.UnknownHostLabel);
    }

    [Fact]
    public void Group_RecordsAreNewestFirst_WithFirstAndLastSeen()
    {
        var records = DetectionRecord.FromEvents(new[]
        {
            Detection("a", "high", "", recordId: "1", at: T0),
            Detection("a", "high", "", recordId: "2", at: T0.AddHours(2)),
            Detection("a", "high", "", recordId: "3", at: T0.AddHours(1))
        });

        var group = Assert.Single(DetectionGrouping.Group(records, DetectionGroupBy.Rule));
        Assert.Equal(new[] { "2", "3", "1" }, group.Records.Select(r => r.RecordId));
        Assert.Equal(T0, group.FirstSeen);
        Assert.Equal(T0.AddHours(2), group.LastSeen);
    }

    [Fact]
    public void Filter_ByMinLevelAndText()
    {
        var records = DetectionRecord.FromEvents(new[]
        {
            Detection("a", "low", "attack.discovery", title: "Whoami Execution"),
            Detection("b", "high", "attack.t1003.001", title: "LSASS Access", recordId: "2"),
            Detection("c", "critical", "", host: "DC01", title: "Mimikatz", recordId: "3")
        });

        Assert.Equal(new[] { "b", "c" }, DetectionGrouping.Filter(records, SigmaLevel.High, null).Select(r => r.RuleId));
        Assert.Equal(new[] { "b" }, DetectionGrouping.Filter(records, null, "t1003").Select(r => r.RuleId));
        Assert.Equal(new[] { "c" }, DetectionGrouping.Filter(records, null, "dc01").Select(r => r.RuleId));
        Assert.Equal(new[] { "a" }, DetectionGrouping.Filter(records, null, "whoami").Select(r => r.RuleId));
        Assert.Empty(DetectionGrouping.Filter(records, SigmaLevel.Critical, "whoami"));
    }

    [Fact]
    public void SourceLocator_FindsMatchedRecordFromRealScan()
    {
        var matched = Event(Sysmon, 1, ("Image", "C:\\Windows\\System32\\whoami.exe"));
        var otherRecord = Event(Sysmon, 1, ("Image", "C:\\x\\calc.exe")) with
        {
            Fields = new Dictionary<string, object>(matched.Fields) { ["RecordId"] = 43L }
        };
        var rule = Rule("  sel:\n    Image|endswith: '\\whoami.exe'\n  condition: sel");
        var detection = Assert.Single(new SigmaScanner(SigmaRuleSet.FromRules(new[] { rule })).Scan(new[] { matched }).Detections);

        var index = new SnapshotActivityIndex(new[] { otherRecord, detection, matched });
        var record = DetectionRecord.From(detection)!;

        Assert.Same(matched, DetectionSourceLocator.Find(index, record));
    }

    [Fact]
    public void SourceLocator_ReturnsNullWhenSourceMissingOrDifferentHost()
    {
        var detection = Detection("a", "high", "", host: "HOST1");
        var sameRecordOtherHost = Event(Sysmon, 1) with
        {
            Fields = new Dictionary<string, object>(Event(Sysmon, 1).Fields) { ["MachineName"] = "HOST2" }
        };
        var record = DetectionRecord.From(detection)!;

        Assert.Null(DetectionSourceLocator.Find(new SnapshotActivityIndex(new[] { detection }), record));
        Assert.Null(DetectionSourceLocator.Find(new SnapshotActivityIndex(new[] { detection, sameRecordOtherHost }), record));
    }

    [Fact]
    public void SourceLocator_WithoutRecordId_RequiresExactTimestamp()
    {
        var source = Event(Sysmon, 1);
        source.Fields.Remove("RecordId");
        var near = source with { Timestamp = source.Timestamp.AddMilliseconds(500) };
        var detection = Detection("a", "high", "", recordId: "");
        detection.Fields.Remove("RecordId");
        var record = DetectionRecord.From(detection)!;

        Assert.Null(DetectionSourceLocator.Find(new SnapshotActivityIndex(new[] { near }), record));
        Assert.Same(source, DetectionSourceLocator.Find(new SnapshotActivityIndex(new[] { near, source }), record));
    }
}
