using System.Collections.Concurrent;
using System.Text.RegularExpressions;
using WinDFIR.Core.Detection.Sigma;
using WinDFIR.Core.Entities;
using WinDFIR.Providers;
using Xunit;
using Xunit.Abstractions;

namespace WinDFIR.Tests;

/// <summary>
/// End-to-end check against SigmaHQ's own regression data: each sample is a real .evtx with the rule it must
/// trigger and the expected match count. The .evtx goes through the offline EventLogProvider (the path real
/// evidence takes) and the Sigma engine, so field naming, channel resolution and rule semantics are all
/// tested together.
///
/// Needs a SigmaHQ checkout: set HOSTWITNESS_SIGMAHQ_DIR to the repository root (rules/ and regression_data/).
/// Without it the test returns early: it is a validation harness, not part of the default suite.
/// </summary>
public class SigmaRegressionTests
{
    private static readonly Regex IdLine = new(@"^id:\s*([0-9a-fA-F-]{36})\s*$", RegexOptions.Multiline);
    private static readonly Regex InfoRuleId = new(@"rule_metadata:\s*\n\s*-\s*id:\s*([0-9a-fA-F-]{36})");
    private static readonly Regex InfoMatchCount = new(@"match_count:\s*(\d+)");
    private readonly ITestOutputHelper _output;

    /// <summary>
    /// Samples where SigmaHQ's match_count (1) undercounts: every event in the sample independently satisfies the
    /// rule (checked by hand against the sample JSON, release r2026-07-01), e.g. procdump.exe, procdump64.exe and
    /// procdump64a.exe each end with a listed name. For these the expected count is a lower bound.
    /// </summary>
    private static readonly HashSet<string> MatchCountIsLowerBound = new(StringComparer.OrdinalIgnoreCase)
    {
        "file_event_win_anydesk_artefact.yml",
        "file_event_win_cred_dump_tools_dropped_files.yml",
        "registry_set_change_security_zones.yml",
        "registry_set_disable_administrative_share.yml"
    };

    public SigmaRegressionTests(ITestOutputHelper output) => _output = output;

    [Fact]
    public async Task SigmaHqRegressionSamples_MatchExpectedRules()
    {
        var root = Environment.GetEnvironmentVariable("HOSTWITNESS_SIGMAHQ_DIR");
        if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(Path.Combine(root, "regression_data")))
        {
            _output.WriteLine("HOSTWITNESS_SIGMAHQ_DIR not set; skipped.");
            return;
        }

        var rulesById = Directory.EnumerateFiles(Path.Combine(root, "rules", "windows"), "*.yml", SearchOption.AllDirectories)
            .Select(f => (File: f, Match: IdLine.Match(File.ReadAllText(f))))
            .Where(x => x.Match.Success)
            .ToDictionary(x => x.Match.Groups[1].Value.ToLowerInvariant(), x => x.File);

        int passed = 0, unsupported = 0;
        var failures = new List<string>();
        foreach (var info in Directory.EnumerateFiles(Path.Combine(root, "regression_data", "rules", "windows"), "info.yml", SearchOption.AllDirectories))
        {
            var text = File.ReadAllText(info).Replace("\r\n", "\n");
            var ruleId = InfoRuleId.Match(text).Groups[1].Value.ToLowerInvariant();
            // A few samples omit match_count; those only require at least one match.
            var countMatch = InfoMatchCount.Match(text);
            int? expected = countMatch.Success ? int.Parse(countMatch.Groups[1].Value) : null;
            var evtx = Directory.EnumerateFiles(Path.GetDirectoryName(info)!, "*.evtx").FirstOrDefault();
            if (evtx is null || !rulesById.TryGetValue(ruleId, out var ruleFile))
            {
                failures.Add($"{info}: sample or rule {ruleId} missing");
                continue;
            }

            var (rule, error) = SigmaRuleSet.TryParse(File.ReadAllText(ruleFile), Path.GetFileName(ruleFile), SigmaRuleOrigin.UserFolder);
            if (rule is null)
            {
                unsupported++;
                _output.WriteLine($"UNSUPPORTED {Path.GetFileName(ruleFile)}: {error}");
                continue;
            }

            var events = await ReadEvtxAsync(evtx);
            var result = new SigmaScanner(SigmaRuleSet.FromRules(new[] { rule })).Scan(events);
            var lowerBound = expected is null || MatchCountIsLowerBound.Contains(Path.GetFileName(ruleFile));
            var minimum = expected ?? 1;
            if (lowerBound ? result.Detections.Count >= minimum : result.Detections.Count == minimum)
            {
                passed++;
            }
            else
            {
                failures.Add($"{Path.GetFileName(ruleFile)}: expected {expected?.ToString() ?? ">0"}, got {result.Detections.Count} " +
                             $"({events.Count} events, channel {events.FirstOrDefault()?.Fields.GetValueOrDefault("LogName")})");
            }
        }

        _output.WriteLine($"passed {passed}, unsupported {unsupported}, failed {failures.Count}");
        foreach (var failure in failures)
            _output.WriteLine("FAIL " + failure);
        Assert.True(passed > 0, "no regression samples were evaluated");
        Assert.Empty(failures);
    }

    private static async Task<List<ActivityEvent>> ReadEvtxAsync(string path)
    {
        var events = new ConcurrentQueue<ActivityEvent>();
        var provider = new EventLogProvider();
        provider.AddEvtxFile(path);
        provider.EventProduced += (_, e) => events.Enqueue(e);
        await provider.RunToCompletionAsync();
        return events.ToList();
    }
}
