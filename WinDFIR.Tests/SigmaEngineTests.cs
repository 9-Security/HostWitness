using System.Text;
using System.Text.Json;
using WinDFIR.Core.Detection.Sigma;
using WinDFIR.Core.Entities;
using Xunit;

namespace WinDFIR.Tests;

public class SigmaEngineTests
{
    private const string Sysmon = "Microsoft-Windows-Sysmon/Operational";

    internal static ActivityEvent Event(string logName, int eventId, params (string Key, object Value)[] fields)
    {
        var dict = new Dictionary<string, object>
        {
            ["LogName"] = logName,
            ["EventId"] = eventId,
            ["RecordId"] = 42L,
            ["Source"] = "Microsoft-Windows-Sysmon",
            ["MachineName"] = "HOST1"
        };
        foreach (var (key, value) in fields)
            dict[key] = value;
        return new ActivityEvent
        {
            Timestamp = new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc),
            Category = "Process",
            Action = "Start",
            Evidence = new List<EvidenceRef> { new("EventLog", $"{logName}:42", null, DateTime.UtcNow) },
            Summary = "original",
            Fields = dict
        };
    }

    internal static SigmaRule Rule(string detection, string logsource = "    category: process_creation\n    product: windows",
        string level = "high", string id = "11111111-1111-1111-1111-111111111111")
    {
        var yaml = $"title: Test Rule\nid: {id}\nstatus: test\nlevel: {level}\nlogsource:\n{logsource}\ndetection:\n{detection}\n";
        var (rule, error) = SigmaRuleSet.TryParse(yaml, "test.yml", SigmaRuleOrigin.UserFolder);
        Assert.True(rule is not null, error);
        return rule!;
    }

    private static string? RuleError(string detection, string logsource = "    category: process_creation\n    product: windows")
    {
        var yaml = $"title: Test Rule\nid: x\nlogsource:\n{logsource}\ndetection:\n{detection}\n";
        return SigmaRuleSet.TryParse(yaml, "test.yml", SigmaRuleOrigin.UserFolder).Error;
    }

    private static bool Matches(SigmaRule rule, ActivityEvent ev)
    {
        var view = new SigmaEventView(ev, new SigmaScanCounters());
        foreach (var alternative in rule.Target.Alternatives)
        {
            view.FieldMap = alternative.FieldMap;
            if (alternative.Applies(view) && rule.Condition.Evaluate(view))
                return true;
        }
        return false;
    }

    private static ActivityEvent Proc(params (string, object)[] fields) => Event(Sysmon, 1, fields);

    [Theory]
    [InlineData("C:\\Windows\\System32\\cmd.exe", true)]
    [InlineData("c:\\windows\\system32\\CMD.EXE", true)]   // case-insensitive by default
    [InlineData("C:\\Windows\\System32\\cmd.exe.bak", false)]
    public void Endswith_IsCaseInsensitive(string image, bool expected)
    {
        var rule = Rule("  sel:\n    Image|endswith: '\\cmd.exe'\n  condition: sel");
        Assert.Equal(expected, Matches(rule, Proc(("Image", image))));
    }

    [Fact]
    public void Contains_All_RequiresEveryValue()
    {
        var rule = Rule("  sel:\n    CommandLine|contains|all:\n      - ' -enc '\n      - 'bypass'\n  condition: sel");
        Assert.True(Matches(rule, Proc(("CommandLine", "powershell -ep Bypass -enc AAA="))));
        Assert.False(Matches(rule, Proc(("CommandLine", "powershell -enc AAA="))));
    }

    [Fact]
    public void Wildcards_AndEscapes()
    {
        // Sigma escaping: '\*' is a literal asterisk, so a backslash before a wildcard is written '\\*'.
        var rule = Rule("  sel:\n    Image: 'C:\\Users\\\\*\\AppData\\\\?emp\\a.exe'\n  condition: sel");
        Assert.True(Matches(rule, Proc(("Image", "C:\\Users\\bob\\AppData\\Temp\\a.exe"))));
        Assert.False(Matches(rule, Proc(("Image", "C:\\Users\\bob\\AppData\\Temp\\a.exe2"))));

        var literalStar = Rule("  sel:\n    CommandLine: 'a\\*b'\n  condition: sel");
        Assert.True(Matches(literalStar, Proc(("CommandLine", "a*b"))));
        Assert.False(Matches(literalStar, Proc(("CommandLine", "axxb"))));
    }

    [Fact]
    public void Cased_IsCaseSensitive()
    {
        var rule = Rule("  sel:\n    CommandLine|contains|cased: 'Invoke-Mimikatz'\n  condition: sel");
        Assert.True(Matches(rule, Proc(("CommandLine", "x Invoke-Mimikatz y"))));
        Assert.False(Matches(rule, Proc(("CommandLine", "x invoke-mimikatz y"))));
    }

    [Fact]
    public void Regex_DefaultCaseSensitive_IModifierIgnoresCase()
    {
        var sensitive = Rule("  sel:\n    CommandLine|re: 'Net\\s+User'\n  condition: sel");
        Assert.True(Matches(sensitive, Proc(("CommandLine", "Net  User admin"))));
        Assert.False(Matches(sensitive, Proc(("CommandLine", "net user admin"))));

        var insensitive = Rule("  sel:\n    CommandLine|re|i: 'Net\\s+User'\n  condition: sel");
        Assert.True(Matches(insensitive, Proc(("CommandLine", "net user admin"))));
    }

    [Fact]
    public void Windash_MatchesDashVariants()
    {
        var rule = Rule("  sel:\n    CommandLine|windash|contains: ' -urlcache '\n  condition: sel");
        Assert.True(Matches(rule, Proc(("CommandLine", "certutil -urlcache -f x"))));
        Assert.True(Matches(rule, Proc(("CommandLine", "certutil /urlcache /f x"))));
        Assert.True(Matches(rule, Proc(("CommandLine", "certutil \u2013urlcache x"))));
        Assert.False(Matches(rule, Proc(("CommandLine", "certutil urlcache x"))));
    }

    [Fact]
    public void Base64Offset_FindsValueAtAnyAlignment()
    {
        var rule = Rule("  sel:\n    CommandLine|base64offset|contains: 'http://'\n  condition: sel");
        foreach (var prefix in new[] { "", "a", "ab", "abc" })
        {
            var encoded = Convert.ToBase64String(Encoding.UTF8.GetBytes(prefix + "http://evil/x"));
            Assert.True(Matches(rule, Proc(("CommandLine", "powershell -enc " + encoded))), prefix);
        }
    }

    [Fact]
    public void WideBase64Offset_MatchesUtf16Encoding()
    {
        var rule = Rule("  sel:\n    CommandLine|wide|base64offset|contains: 'IEX'\n  condition: sel");
        var encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes("x;IEX (New-Object)"));
        Assert.True(Matches(rule, Proc(("CommandLine", encoded))));
    }

    [Fact]
    public void Base64_ExactEncoding()
    {
        var rule = Rule("  sel:\n    CommandLine|base64|contains: 'whoami'\n  condition: sel");
        Assert.True(Matches(rule, Proc(("CommandLine", "x " + Convert.ToBase64String(Encoding.UTF8.GetBytes("whoami"))))));
    }

    [Theory]
    [InlineData("10.1.2.3", true)]
    [InlineData("10.255.0.1", true)]
    [InlineData("11.0.0.1", false)]
    [InlineData("::ffff:10.0.0.5", true)]
    [InlineData("not-an-ip", false)]
    public void Cidr_MatchesIpv4Network(string ip, bool expected)
    {
        var rule = Rule("  sel:\n    DestinationIp|cidr: '10.0.0.0/8'\n  condition: sel",
            "    category: network_connection\n    product: windows");
        Assert.Equal(expected, Matches(rule, Event(Sysmon, 3, ("DestinationIp", ip))));
    }

    [Fact]
    public void Cidr_Ipv6Prefix()
    {
        var rule = Rule("  sel:\n    DestinationIp|cidr: 'fe80::/10'\n  condition: sel",
            "    category: network_connection\n    product: windows");
        Assert.True(Matches(rule, Event(Sysmon, 3, ("DestinationIp", "fe80::1"))));
        Assert.False(Matches(rule, Event(Sysmon, 3, ("DestinationIp", "2001:db8::1"))));
    }

    [Fact]
    public void Numeric_Comparisons()
    {
        var rule = Rule("  sel:\n    DestinationPort|gte: 1024\n    DestinationPort|lt: 2000\n  condition: sel",
            "    category: network_connection\n    product: windows");
        Assert.True(Matches(rule, Event(Sysmon, 3, ("DestinationPort", "1500"))));
        Assert.False(Matches(rule, Event(Sysmon, 3, ("DestinationPort", "443"))));
        Assert.False(Matches(rule, Event(Sysmon, 3, ("DestinationPort", "x"))));
    }

    [Fact]
    public void Exists_And_Null()
    {
        var exists = Rule("  sel:\n    OriginalFileName|exists: true\n  condition: sel");
        Assert.True(Matches(exists, Proc(("OriginalFileName", "cmd.exe"))));
        Assert.False(Matches(exists, Proc()));

        var nullValue = Rule("  sel:\n    OriginalFileName: null\n  condition: sel");
        Assert.True(Matches(nullValue, Proc()));
        Assert.True(Matches(nullValue, Proc(("OriginalFileName", ""))));
        Assert.False(Matches(nullValue, Proc(("OriginalFileName", "cmd.exe"))));

        var quotedNull = Rule("  sel:\n    OriginalFileName: 'null'\n  condition: sel");
        Assert.True(Matches(quotedNull, Proc(("OriginalFileName", "null"))));
        Assert.False(Matches(quotedNull, Proc()));
    }

    [Fact]
    public void FieldRef_ComparesTwoFields()
    {
        var rule = Rule("  sel:\n    ParentImage|fieldref: Image\n  condition: sel");
        Assert.True(Matches(rule, Proc(("Image", "C:\\a.exe"), ("ParentImage", "c:\\A.exe"))));
        Assert.False(Matches(rule, Proc(("Image", "C:\\a.exe"), ("ParentImage", "C:\\b.exe"))));

        var endswith = Rule("  sel:\n    CommandLine|fieldref|endswith: Image\n  condition: sel");
        Assert.True(Matches(endswith, Proc(("Image", "a.exe"), ("CommandLine", "run a.exe"))));
    }

    [Fact]
    public void Conditions_NotAndOrPrecedence()
    {
        var rule = Rule(
            "  a:\n    Image|endswith: '\\a.exe'\n  b:\n    Image|endswith: '\\b.exe'\n  filter:\n    User: SYSTEM\n" +
            "  condition: a or b and not filter");
        Assert.True(Matches(rule, Proc(("Image", "x\\a.exe"), ("User", "SYSTEM")))); // a or (b and not filter)
        Assert.True(Matches(rule, Proc(("Image", "x\\b.exe"), ("User", "bob"))));
        Assert.False(Matches(rule, Proc(("Image", "x\\b.exe"), ("User", "SYSTEM"))));
    }

    [Fact]
    public void Conditions_QuantifiersAndThem()
    {
        var detection =
            "  selection_img:\n    Image|endswith: '\\a.exe'\n  selection_cli:\n    CommandLine|contains: 'evil'\n" +
            "  _ignored:\n    User: nobody\n";
        var anyOf = Rule(detection + "  condition: 1 of selection_*");
        var allOf = Rule(detection + "  condition: all of selection_*");
        var allThem = Rule(detection + "  condition: all of them");

        var both = Proc(("Image", "x\\a.exe"), ("CommandLine", "evil"));
        var one = Proc(("Image", "x\\a.exe"), ("CommandLine", "ok"));
        Assert.True(Matches(anyOf, one));
        Assert.False(Matches(allOf, one));
        Assert.True(Matches(allOf, both));
        Assert.True(Matches(allThem, both)); // "them" excludes _ignored
    }

    [Fact]
    public void Selection_ListOfMaps_IsOr()
    {
        var rule = Rule("  sel:\n    - Image|endswith: '\\a.exe'\n    - CommandLine|contains: evil\n  condition: sel");
        Assert.True(Matches(rule, Proc(("CommandLine", "so evil"))));
        Assert.False(Matches(rule, Proc(("CommandLine", "fine"))));
    }

    [Fact]
    public void Keywords_SearchAllFieldValues()
    {
        var rule = Rule("  keywords:\n    - 'mimikatz'\n    - 'sekurlsa'\n  condition: keywords",
            "    product: windows\n    service: system");
        Assert.True(Matches(rule, Event("System", 7045, ("ImagePath", "C:\\tmp\\Mimikatz.exe"))));
        Assert.False(Matches(rule, Event("System", 7045, ("ImagePath", "C:\\tmp\\fine.exe"))));
        Assert.False(Matches(rule, Event("Security", 4688, ("ImagePath", "mimikatz")))); // wrong channel
    }

    [Fact]
    public void ConditionList_IsOr()
    {
        var rule = Rule("  a:\n    Image|endswith: '\\a.exe'\n  b:\n    Image|endswith: '\\b.exe'\n  condition:\n    - a\n    - b");
        Assert.True(Matches(rule, Proc(("Image", "x\\b.exe"))));
    }

    [Fact]
    public void SystemFields_AreAliased()
    {
        var rule = Rule("  sel:\n    EventID: 4104\n    Channel: 'Microsoft-Windows-PowerShell/Operational'\n  condition: sel",
            "    product: windows\n    service: powershell");
        Assert.True(Matches(rule, Event("Microsoft-Windows-PowerShell/Operational", 4104)));
        Assert.False(Matches(rule, Event("Microsoft-Windows-PowerShell/Operational", 4103)));
    }

    [Fact]
    public void ProcessCreation_AlsoMatchesSecurity4688WithFieldRenames()
    {
        var rule = Rule("  sel:\n    Image|endswith: '\\whoami.exe'\n    ParentImage|endswith: '\\cmd.exe'\n  condition: sel");
        var security = Event("Security", 4688,
            ("NewProcessName", "C:\\Windows\\System32\\whoami.exe"), ("ParentProcessName", "C:\\Windows\\System32\\cmd.exe"));
        Assert.True(Matches(rule, security));
        Assert.False(Matches(rule, Event("Security", 4689, ("NewProcessName", "C:\\x\\whoami.exe"))));
    }

    [Fact]
    public void RegistryAdd_RequiresCreateKeyEventType()
    {
        var rule = Rule("  sel:\n    TargetObject|contains: '\\Run\\'\n  condition: sel",
            "    category: registry_add\n    product: windows");
        Assert.True(Matches(rule, Event(Sysmon, 12, ("EventType", "CreateKey"), ("TargetObject", "HKLM\\x\\Run\\y"))));
        Assert.False(Matches(rule, Event(Sysmon, 12, ("EventType", "DeleteKey"), ("TargetObject", "HKLM\\x\\Run\\y"))));
        Assert.False(Matches(rule, Event(Sysmon, 13, ("EventType", "CreateKey"), ("TargetObject", "HKLM\\x\\Run\\y"))));
    }

    [Fact]
    public void LegacySysmonChannel_IsAccepted()
    {
        var rule = Rule("  sel:\n    Image|endswith: '\\a.exe'\n  condition: sel");
        Assert.True(Matches(rule, Event("Sysmon/Operational", 1, ("Image", "x\\a.exe"))));
    }

    [Fact]
    public void JsonElementFieldValues_FromSnapshots_AreMatched()
    {
        using var doc = JsonDocument.Parse("{\"img\":\"C:\\\\x\\\\a.exe\",\"id\":1}");
        var ev = Event(Sysmon, 1, ("Image", doc.RootElement.GetProperty("img").Clone()));
        ev.Fields["EventId"] = doc.RootElement.GetProperty("id").Clone();
        var rule = Rule("  sel:\n    Image|endswith: '\\a.exe'\n  condition: sel");
        Assert.True(Matches(rule, ev));
    }

    [Theory]
    [InlineData("  sel:\n    Image|expand: '%x%'\n  condition: sel", "Unsupported modifier")]
    [InlineData("  sel:\n    Image: a\n  condition: sel | count() > 5", "Aggregation")]
    [InlineData("  sel:\n    Image: a\n  condition: sel and missing", "unknown identifier")]
    [InlineData("  sel:\n    Image: a\n  condition: (sel", "Condition ends")]
    [InlineData("  sel:\n    Image: a\n  condition: sel sel", "Unexpected")]
    [InlineData("  sel:\n    Image|re: '(['\n  condition: sel", "Invalid regex")]
    [InlineData("  sel:\n    Ip|cidr: '10.0.0.0/99'\n  condition: sel", "CIDR")]
    [InlineData("  sel:\n    Image|wide: a\n  condition: sel", "base64")]
    [InlineData("  sel:\n    Image|contains|startswith: a\n  condition: sel", "Conflicting")]
    [InlineData("  sel:\n    Image: a", "no condition")]
    public void UnsupportedOrInvalidRules_AreRejectedWithReason(string detection, string expectedReason)
    {
        var error = RuleError(detection);
        Assert.NotNull(error);
        Assert.Contains(expectedReason, error, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("    category: file_access\n    product: windows", "category")]
    [InlineData("    category: process_creation\n    product: linux", "product")]
    [InlineData("    product: windows\n    service: nosuchservice", "service")]
    public void UnmappedLogSources_AreRejected(string logsource, string expected)
    {
        var error = RuleError("  sel:\n    Image: a\n  condition: sel", logsource);
        Assert.NotNull(error);
        Assert.Contains(expected, error, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void DeprecatedAndCorrelationRules_AreRejected()
    {
        var deprecated = "title: t\nstatus: deprecated\nlogsource:\n  product: windows\n  service: system\ndetection:\n  s:\n    a: b\n  condition: s\n";
        Assert.Contains("deprecated", SigmaRuleSet.TryParse(deprecated, "d.yml", SigmaRuleOrigin.UserFolder).Error);

        var correlation = "title: t\ntype: correlation\nlogsource:\n  product: windows\n  service: system\ndetection:\n  s:\n    a: b\n  condition: s\n";
        Assert.Contains("correlation", SigmaRuleSet.TryParse(correlation, "c.yml", SigmaRuleOrigin.UserFolder).Error);
    }

    [Fact]
    public void YamlAliases_AreRejected()
    {
        var yaml = "title: t\nlogsource:\n  product: windows\n  service: system\ndetection:\n  s: &a\n    x: y\n  t: *a\n  condition: s\n";
        var error = SigmaRuleSet.TryParse(yaml, "a.yml", SigmaRuleOrigin.UserFolder).Error;
        Assert.NotNull(error);
        Assert.Contains("YAML", error);
    }

    [Fact]
    public void SelfAliasingMappingKey_IsRejectedBeforeNodesAreBuilt()
    {
        // GHSA-r5w3-c3gf-w53h: YamlDotNet < 18.1.2 overflows the stack hashing a self-aliasing sequence used as a
        // mapping key in YamlStream.Load, which ends the process. The streaming pre-check refuses the anchor first.
        var yaml = "title: t\nlogsource:\n  product: windows\n  service: system\ndetection:\n  s:\n    ? &a [*a]\n    : y\n  condition: s\n";
        var error = SigmaRuleSet.TryParse(yaml, "a.yml", SigmaRuleOrigin.UserFolder).Error;
        Assert.NotNull(error);
        Assert.Contains("YAML", error);
    }

    [Fact]
    public void MalformedYaml_IsRejectedNotThrown()
    {
        var error = SigmaRuleSet.TryParse("title: [unclosed\n  - :", "m.yml", SigmaRuleOrigin.UserFolder).Error;
        Assert.NotNull(error);
    }

    [Fact]
    public void ClassicCatastrophicRegex_RunsInLinearTime()
    {
        // NonBacktracking engine: '^(a+)+$' no longer explodes on a near-miss input.
        var rule = Rule("  sel:\n    CommandLine|re: '^(a+)+$'\n  condition: sel");
        var result = new SigmaScanner(SigmaScannerTests.SetOf(rule)).Scan(new[] { Proc(("CommandLine", new string('a', 5000) + "!")) });
        Assert.Empty(result.Detections);
        Assert.Equal(0, result.RegexTimeouts);
        Assert.True(result.Elapsed < TimeSpan.FromSeconds(5), result.Elapsed.ToString());
    }

    [Fact]
    public void BacktrackingOnlyRegex_TimesOutAndCounts()
    {
        // A backreference forces the backtracking engine; the per-value timeout bounds it and is reported.
        var rule = Rule("  sel:\n    CommandLine|re: '^((a+)+)\\2!$'\n  condition: sel");
        var result = new SigmaScanner(SigmaScannerTests.SetOf(rule)).Scan(new[] { Proc(("CommandLine", new string('a', 40) + "?")) });
        Assert.Empty(result.Detections);
        Assert.Equal(1, result.RegexTimeouts);
    }

    [Fact]
    public void WildcardHeavyPattern_OnLongValue_IsFast()
    {
        var pattern = string.Concat(Enumerable.Repeat("*a", 30)) + "*b";
        var rule = Rule($"  sel:\n    CommandLine|contains: '{pattern}'\n  condition: sel");
        var events = Enumerable.Range(0, 20).Select(_ => Proc(("CommandLine", new string('a', 32_000)))).ToList();
        var result = new SigmaScanner(SigmaScannerTests.SetOf(rule)).Scan(events);
        Assert.Empty(result.Detections);
        Assert.Equal(0, result.RegexTimeouts);
        Assert.True(result.Elapsed < TimeSpan.FromSeconds(5), result.Elapsed.ToString());
    }

    // Hostile rule files must be rejected with a reason, never crash the process (stack overflow cannot be caught).
    [Fact]
    public void DeeplyNestedYaml_IsRejected()
    {
        var nested = new string('[', 5000) + new string(']', 5000);
        var error = RuleError($"  sel:\n    Image: {nested}\n  condition: sel");
        Assert.NotNull(error);
        Assert.Contains("deeper", error);
    }

    [Theory]
    [InlineData("not ", 5_000, "")]
    [InlineData("(", 3_000, "SUFFIX")]
    public void DeeplyNestedCondition_IsRejected(string unit, int repeat, string mode)
    {
        var condition = mode == "SUFFIX"
            ? string.Concat(Enumerable.Repeat(unit, repeat)) + "sel" + new string(')', repeat)
            : string.Concat(Enumerable.Repeat(unit, repeat)) + "sel";
        var error = RuleError($"  sel:\n    Image: a\n  condition: {condition}");
        Assert.NotNull(error);
        Assert.Contains("deeper", error);
    }

    [Fact]
    public void HugeConditionTokenCount_IsRejected()
    {
        var condition = string.Join(" and ", Enumerable.Repeat("sel", 60_000));
        var error = RuleError($"  sel:\n    Image: a\n  condition: {condition}");
        Assert.NotNull(error);
        Assert.Contains("tokens", error);
    }

    [Fact]
    public void LongAndChain_EvaluatesWithoutDeepRecursion()
    {
        var condition = string.Join(" and ", Enumerable.Repeat("sel", 4_000));
        var rule = Rule($"  sel:\n    Image|endswith: '\\a.exe'\n  condition: {condition}");
        Assert.True(Matches(rule, Proc(("Image", "x\\a.exe"))));
    }

    [Fact]
    public void QuantifierPattern_IsGlobMatchedWithoutBacktracking()
    {
        var name = "s" + new string('x', 200);
        var pattern = string.Concat(Enumerable.Repeat("*x", 12)) + "Q";
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var error = RuleError($"  {name}:\n    Image: a\n  condition: 1 of {pattern}");
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(2), watch.Elapsed.ToString());
        Assert.Contains("matches no identifier", error);
    }

    [Theory]
    [InlineData("selection_*", "selection_img", true)]
    [InlineData("*_img", "selection_img", true)]
    [InlineData("sel*img", "selection_img", true)]
    [InlineData("selection_*", "filter_img", false)]
    [InlineData("selection", "selection_img", false)]
    [InlineData("*", "anything", true)]
    public void GlobMatch_Semantics(string pattern, string name, bool expected)
    {
        Assert.Equal(expected, SigmaConditionParser.GlobMatch(pattern, name));
    }

    [Fact]
    public void Sanitize_ReplacesControlCharacters()
    {
        Assert.Equal("a b c d", SigmaDetectionService.Sanitize("a\tb\nc\u001bd"));
        Assert.Equal("", SigmaDetectionService.Sanitize(null));
    }
}
