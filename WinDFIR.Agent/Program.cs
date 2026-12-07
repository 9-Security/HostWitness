using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using WinDFIR.Core;
using WinDFIR.Core.Analysis;
using WinDFIR.Core.Detection.Hunts;
using WinDFIR.Core.Detection.Sigma;
using WinDFIR.Core.Entities;
using WinDFIR.Core.Index;
using WinDFIR.Core.Normalization;
using WinDFIR.Core.Repository;
using WinDFIR.Core.Settings;
using WinDFIR.Core.Snapshot;
using WinDFIR.Providers;

namespace WinDFIR.Agent;

/// <summary>
/// Headless agent: runs the same collectors as the UI app and exports a snapshot to disk.
/// For remote deployment: copy HostWitness.Agent.exe to target, run with output path, copy back the snapshot folder.
/// Optionally pass --repo=&lt;target&gt; to publish the finished bundle into a central case repository so
/// collections from many investigated hosts gather in one place. The target is either a filesystem path
/// (shared folder / mounted bucket) or an http(s):// URL of an evidence-intake server. For an HTTP intake
/// that requires authentication, pass --repo-token-file=&lt;file&gt; (or set HOSTWITNESS_INTAKE_TOKEN; --repo-token=&lt;secret&gt;
/// also works but is visible in the process list); the token is sent as a bearer token.
///
/// <c>HostWitness.Agent.exe intake ...</c> instead runs the HTTP evidence intake itself (see <see cref="IntakeCommand"/>).
///
/// Pass --sigma to scan collected event-log events with the built-in SigmaHQ rules (matches become
/// Detection events in the snapshot), or --sigma=&lt;dir&gt;[,&lt;dir&gt;] to add rule folders. --sigma-check=&lt;dir&gt;
/// only validates a rule folder and exits without collecting.
///
/// Offline files (--evtx, --srum, --bits, --wmi) are parsed to the end even when that takes longer than the
/// collection seconds; --offline-timeout=&lt;seconds&gt; (default 1800, 0 = no limit) bounds the wait. They are checked
/// before collection starts (exit 1 when one is missing or unreadable). The result for every file is listed under
/// <c>offlineSources</c> in the manifest and reported by the collection trust check.
///
/// Exit codes: 0 = success, 1 = export/general failure, 2 = provider stop failure, 3 = repository publish failure,
/// 4 = --sigma-check found rules that cannot be loaded, 5 = snapshot exported (and published, if requested) but bounded
/// evidence is incomplete: a --evtx/--srum/--bits/--wmi file failed, was not reached, or hit --offline-timeout, or the
/// live event log read was stopped by --offline-timeout before every channel was read.
/// </summary>
internal static class Program
{
    private const int DefaultCollectSeconds = 30;
    private const int DefaultOfflineTimeoutSeconds = 1800;
    private const int ExitEvidenceIncomplete = 5;
    private const int StopTimeoutSeconds = 60;
    private const int MaxOfflineTimeoutSeconds = 4_000_000; // timer limit is about 49.7 days

    public static async Task<int> Main(string[] args)
    {
        if (args.Length > 0 && args[0].Equals("intake", StringComparison.OrdinalIgnoreCase))
            return await IntakeCommand.RunAsync(args[1..]);

        try
        {
        var options = ParseArgs(args);
        if (options.SigmaCheckFolder is not null)
            return CheckSigmaFolder(options.SigmaCheckFolder);

        var (outputDir, collectSeconds, enableEtw, providerFilter, evtxFiles, srumFiles, bitsFiles, wmiFiles, repoPath, repoToken) =
            (options.OutputDir, options.CollectSeconds, options.EnableEtw, options.ProviderFilter, options.EvtxFiles,
             options.SrumFiles, options.BitsFiles, options.WmiFiles, options.RepoPath, options.RepoToken);

        // Load Sigma rules before collecting so a bad --sigma folder is reported up front, not after the wait.
        SigmaRuleSet? sigmaRules = null;
        if (options.SigmaEnabled)
        {
            sigmaRules = SigmaRuleSet.Load(includeBuiltIn: true, options.SigmaFolders);
            Console.WriteLine($"Sigma: {sigmaRules.Rules.Count} rules loaded, {sigmaRules.Issues.Count} skipped.");
            foreach (var issue in sigmaRules.Issues.Where(i => i.Origin == SigmaRuleOrigin.UserFolder).Take(20))
                Console.Error.WriteLine($"  Sigma rule skipped: {SigmaDetectionService.Sanitize(issue.SourcePath)}: {SigmaDetectionService.Sanitize(issue.Reason)}");
        }

        if (string.IsNullOrEmpty(outputDir))
        {
            outputDir = Path.Combine(Environment.CurrentDirectory, "AgentOutput");
            Console.WriteLine($"No output path given; using: {outputDir}");
        }

        Directory.CreateDirectory(outputDir);

        HostWitnessSettings.EnsureSettingsFile();
        var settings = HostWitnessSettings.Load();
        var maxEvents = settings.Index?.MaxEvents ?? 200_000;
        var index = new InMemoryActivityIndex(maxEvents == 0 ? 0 : maxEvents);
        var exporter = new SnapshotExporter { UseVssSnapshots = true };

        // Check offline files before collecting, so a wrong path or locked file fails now rather than after the run.
        var offlineProblems = OfflineSourcePreflight.Check(evtxFiles, srumFiles, bitsFiles, wmiFiles);
        if (offlineProblems.Count > 0)
        {
            Console.Error.WriteLine("Offline source check failed; collection not started:");
            foreach (var problem in offlineProblems)
                Console.Error.WriteLine("  - " + S(problem));
            return 1;
        }

        var providers = BuildProviders(settings, enableEtw, providerFilter, evtxFiles, srumFiles, bitsFiles, wmiFiles);
        _ = CollectionWarnings.SnapshotAndClear();

        using var cts = new CancellationTokenSource();
        // The session stops forwarding events once providers are stopped, so a provider abandoned with its thread
        // still running cannot add events while the index is analysed and exported.
        var session = new ProviderSession(providers, index.AddEvent);
        // Disposal is bounded (a provider half torn down by a failed stop must not keep the Agent from exiting with
        // its exit code); report what was not disposed instead of dropping it.
        using var sessionTeardown = new DisposeAction(() =>
        {
            foreach (var ex in session.DisposeProviders())
                Console.Error.WriteLine($"WARNING: {S(ex.Message)}");
        });

        Console.WriteLine("Starting providers...");
        try
        {
            await session.StartAsync(cts.Token);
        }
        catch (ProviderStartException ex)
        {
            Console.Error.WriteLine($"Provider start failed: {S(ex.StartException.Message)}");
            foreach (var stopEx in ex.StopExceptions)
                Console.Error.WriteLine($"Provider rollback stop failed: {S(stopEx.Message)}");
            return 1;
        }

        Console.WriteLine($"Collecting for {collectSeconds} seconds...");
        // Offline files have a definite end: parse them fully instead of cutting them off at the collection timer.
        // The live event log read is a bounded snapshot too (newest records per channel), so it is waited for as well.
        var boundedTimeout = options.OfflineTimeoutSeconds > 0 ? TimeSpan.FromSeconds(options.OfflineTimeoutSeconds) : (TimeSpan?)null;
        var offlineWait = ProviderLifecycleHelper.WaitForOfflineSourcesAsync(providers, boundedTimeout);
        var liveEventLogWait = WaitForLiveEventLogAsync(providers, boundedTimeout);
        await Task.Delay(TimeSpan.FromSeconds(collectSeconds), cts.Token);
        if (!offlineWait.IsCompleted || !liveEventLogWait.IsCompleted)
            Console.WriteLine("Waiting for event log / offline sources to finish reading...");
        var offlineSources = await offlineWait;
        await liveEventLogWait;

        Console.WriteLine("Stopping providers...");
        cts.Cancel();
        var stopResult = await session.StopAsync(TimeSpan.FromSeconds(StopTimeoutSeconds));
        if (stopResult.Failures.Count > 0)
        {
            foreach (var ex in stopResult.Failures)
                Console.Error.WriteLine($"Provider stop failed: {S(ex.Message)}");
            Console.Error.WriteLine("Export skipped because one or more providers failed to stop cleanly.");
            return 2;
        }
        var abandoned = stopResult.TimedOut.Select(p => p.Name).ToHashSet(StringComparer.Ordinal);
        foreach (var name in abandoned)
            Console.Error.WriteLine($"WARNING: provider {name} did not stop within {StopTimeoutSeconds} s (a read is probably blocked in I/O); " +
                "it was abandoned and nothing it produces from now on is kept.");

        // A file cut off by the timeout records how far it got only when its provider stops, so report after stop.
        offlineSources = ProviderLifecycleHelper.RefreshFileResults(offlineSources, providers)
            .Select(s => abandoned.Contains(s.Provider)
                ? s with { Completed = false, Error = $"Did not stop within {StopTimeoutSeconds} s (read blocked); abandoned." }
                : s)
            .ToList();
        ReportOfflineSources(offlineSources, options.OfflineTimeoutSeconds);
        ReportLiveEventLog(providers);

        // Provider warnings (locked/missing files, table caps) and index evictions are otherwise invisible headless.
        var collectionWarnings = CollectionWarnings.SnapshotAndClear().Distinct().ToList();
        foreach (var warning in collectionWarnings)
            Console.Error.WriteLine("WARNING: " + warning);
        var evictedEvents = index.EvictedEvents;
        if (evictedEvents > 0)
            Console.Error.WriteLine($"WARNING: the event index was full; {evictedEvents:N0} oldest event(s) were evicted and are NOT in the snapshot " +
                "(raise Index.MaxEvents in settings.json, or 0 for no limit).");

        // Cross-source anomaly check (P6): compare the live API view against the raw/offline view and fold any
        // discrepancies into the snapshot as advisory indicators. No-op when a source pair is absent.
        try
        {
            var anomalies = new List<ActivityEvent>();
            anomalies.AddRange(CrossSourceServiceAnalyzer.Analyze(index));
            anomalies.AddRange(CrossSourceTaskAnalyzer.Analyze(index));
            anomalies.AddRange(CrossSourceRunKeyAnalyzer.Analyze(index));
            foreach (var a in anomalies)
                index.AddEvent(ActivityEventNormalizer.Normalize(a));
            if (anomalies.Count > 0)
                Console.WriteLine($"Cross-source anomalies (live vs offline): {anomalies.Count} (advisory — review).");
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Cross-source analysis skipped: {S(ex.Message)}");
        }

        Dictionary<string, object?>? sigmaManifest = null;
        if (sigmaRules is not null)
        {
            try
            {
                var scan = SigmaDetectionService.ScanIndex(index, new SigmaScanner(sigmaRules));
                foreach (var detection in scan.Detections)
                    index.AddEvent(ActivityEventNormalizer.Normalize(detection));
                sigmaManifest = SigmaDetectionService.BuildManifestEntry(sigmaRules, scan);
                Console.WriteLine(SigmaDetectionService.FormatSummary(sigmaRules, scan));
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"Sigma scan skipped: {S(ex.Message)}");
            }
        }

        // Correlation hunts (download-then-execute, ...) run with the Sigma scan: they need no rules.
        Dictionary<string, object?>? huntManifest = null;
        if (sigmaRules is not null)
        {
            try
            {
                // Hostile evidence must not stall the collection: the hunts get a time budget, then export goes on.
                using var huntBudget = new CancellationTokenSource(TimeSpan.FromMinutes(10));
                var hunts = HuntRunner.RunIndex(index, huntBudget.Token);
                foreach (var detection in hunts.Detections)
                    index.AddEvent(ActivityEventNormalizer.Normalize(detection));
                huntManifest = HuntRunner.BuildManifestEntry(hunts);
                Console.WriteLine(HuntRunner.FormatSummary(hunts));
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine(ex is OperationCanceledException
                    ? "Correlation hunts stopped after 10 minutes; exporting without their results."
                    : $"Correlation hunts skipped: {S(ex.Message)}");
            }
        }

        long sourceEventCount = index.EventCount;
        Console.WriteLine($"Exporting snapshot to {outputDir} (events: {index.EventCount})...");
        string bundlePath;
        try
        {
            var exportOptions = CollectionManifestBuilder.BuildExportOptions(
                new CollectionManifestInputs
                {
                    Settings = settings,
                    ExecutionContext = "agent_headless",
                    Providers = providers,
                    ToolVersion = ToolVersionProvider.GetCurrentVersion(typeof(Program)),
                    UseVssSnapshots = exporter.UseVssSnapshots,
                    CollectSeconds = collectSeconds,
                    SigmaManifest = sigmaManifest,
                    HuntManifest = huntManifest,
                    OfflineSources = offlineSources,
                    IndexEvictedEvents = evictedEvents,
                    ProvidersAbandoned = abandoned.ToList(),
                    CollectionWarnings = collectionWarnings
                },
                sourceEventCount);
            bundlePath = await exporter.ExportAsync(index, outputDir, exportOptions);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Export failed: {S(ex.Message)}");
            return 1;
        }

        Console.WriteLine("Done. Snapshot folder: " + bundlePath);

        // Optional: publish the finished, hash-verified bundle into a central case repository so an analyst
        // can gather collections from many investigated hosts in one shared location. Export already
        // succeeded above, so a publish failure is reported distinctly (exit 3) — the local bundle is intact.
        if (!string.IsNullOrEmpty(repoPath))
        {
            var publish = await CaseRepositoryPublisher.PublishAsync(
                repoPath, repoToken, bundlePath, options.RepoAllowPlaintext,
                onPublishing: destination => Console.WriteLine($"Publishing bundle to {destination}..."));
            if (!publish.Succeeded)
            {
                Console.Error.WriteLine(publish.Summary);
                foreach (var issue in publish.Issues)
                    Console.Error.WriteLine($"  - {issue}");
                return 3;
            }
            Console.WriteLine(publish.Summary);
        }

        // Warnings raised during export (raw artifact copies, VSS) come after the manifest was written.
        foreach (var warning in CollectionWarnings.SnapshotAndClear())
            Console.Error.WriteLine("WARNING: " + warning);

        var incomplete = IncompleteEvidenceReasons(offlineSources, providers, evictedEvents, sourceEventCount);
        incomplete.AddRange(abandoned.Select(name => $"provider {name} did not stop within {StopTimeoutSeconds} s and was abandoned; its remaining evidence is missing."));
        if (incomplete.Count > 0)
        {
            Console.Error.WriteLine($"Evidence is INCOMPLETE (exit code {ExitEvidenceIncomplete}); the snapshot was still exported:");
            foreach (var reason in incomplete)
                Console.Error.WriteLine("  - " + reason);
            return ExitEvidenceIncomplete;
        }

        return 0;
        }
        catch (Exception ex)
        {
            // Keep the documented exit-code contract authoritative: any unexpected failure (bad path,
            // settings load, provider construction, etc.) maps to 1 with a one-line stderr message
            // rather than an undocumented runtime exit code plus a raw stack trace.
            Console.Error.WriteLine($"Agent failed: {S(ex.Message)}");
            return 1;
        }
    }

    private sealed class AgentOptions
    {
        public string? OutputDir { get; set; }
        public int CollectSeconds { get; set; } = DefaultCollectSeconds;
        public bool EnableEtw { get; set; }
        public HashSet<string>? ProviderFilter { get; set; }
        public List<string> EvtxFiles { get; } = new();
        public List<string> SrumFiles { get; } = new();
        public List<string> BitsFiles { get; } = new();
        public List<string> WmiFiles { get; } = new();
        public string? RepoPath { get; set; }
        public string? RepoToken { get; set; }
        public bool RepoAllowPlaintext { get; set; }
        public bool SigmaEnabled { get; set; }
        public List<string> SigmaFolders { get; } = new();
        public string? SigmaCheckFolder { get; set; }
        public int OfflineTimeoutSeconds { get; set; } = DefaultOfflineTimeoutSeconds;
    }

    /// <summary>Waits (bounded) for the live event log provider's one-shot read; never throws.</summary>
    private static async Task WaitForLiveEventLogAsync(IEnumerable<IProvider> providers, TimeSpan? timeout)
    {
        var live = providers.OfType<EventLogProvider>().FirstOrDefault(p => !p.IsOfflineMode);
        if (live is null)
            return;
        try
        {
            await (timeout is { } t ? live.LiveReadCompletion.WaitAsync(t) : live.LiveReadCompletion);
        }
        catch (Exception)
        {
            // Timeout or read failure: reported after stop from LiveReadFinished / LiveChannelReads.
        }
    }

    /// <summary>
    /// Why the exported snapshot is missing evidence it should hold (exit code 5): offline files failed, skipped
    /// records or were not reached; the live event log read stopped, a core channel could not be read or records
    /// could not be decoded; the index evicted events; or the export hit its event cap.
    /// </summary>
    private static List<string> IncompleteEvidenceReasons(IReadOnlyList<OfflineSourceStatus> offlineSources,
        IEnumerable<IProvider> providers, long evictedEvents, long sourceEventCount)
    {
        var reasons = new List<string>();
        foreach (var status in offlineSources.Where(s => !s.AllFilesParsed))
            reasons.Add($"offline source {status.Provider}: {status.Files.Count(f => !f.IsComplete)} file(s) incomplete (offlineSources in manifest.json).");

        var live = providers.OfType<EventLogProvider>().FirstOrDefault(p => !p.IsOfflineMode);
        if (live is not null)
        {
            if (!live.LiveReadFinished)
                reasons.Add("live event log read was stopped before every channel was read.");
            foreach (var read in live.LiveChannelReads.Where(r => !r.IsComplete && (r.Core || r.Error is null)))
                reasons.Add($"event log channel {S(read.Channel)}: {S(read.Error ?? (read.Completed ? $"{read.RecordsSkipped:N0} record(s) not decoded" : "read stopped")).TrimEnd('.')}.");
        }

        if (evictedEvents > 0)
            reasons.Add($"{evictedEvents:N0} event(s) evicted from the full index (raise Index.MaxEvents).");
        if (sourceEventCount > SnapshotExporter.ExportMaxEvents)
            reasons.Add($"{sourceEventCount - SnapshotExporter.ExportMaxEvents:N0} event(s) over the export cap of {SnapshotExporter.ExportMaxEvents:N0} were not exported.");
        return reasons;
    }

    /// <summary>Untrusted text (host file names, exception messages, channel names) made safe for the console.</summary>
    private static string S(string? text) => TextSanitizer.ForDisplay(text, 1000);

    private sealed class DisposeAction(Action action) : IDisposable
    {
        public void Dispose() => action();
    }

    private static void ReportLiveEventLog(IEnumerable<IProvider> providers)
    {
        var live = providers.OfType<EventLogProvider>().FirstOrDefault(p => !p.IsOfflineMode);
        if (live is null)
            return;
        var reads = live.LiveChannelReads;
        if (!live.LiveReadFinished)
            Console.Error.WriteLine("WARNING: live event log reading was stopped before every channel was read " +
                "(raise --offline-timeout, which also bounds this read); recent events may be missing.");
        foreach (var read in reads.Where(r => r.Error is not null))
            Console.Error.WriteLine($"WARNING: event log channel {S(read.Channel)} could not be read: {S(read.Error)}");
        foreach (var read in reads.Where(r => !r.Completed))
            Console.Error.WriteLine($"  INCOMPLETE channel {S(read.Channel)}: stopped after {read.RecordsRead:N0} record(s).");
        foreach (var read in reads.Where(r => r.RecordsSkipped > 0))
            Console.Error.WriteLine($"  INCOMPLETE channel {S(read.Channel)}: {read.RecordsSkipped:N0} record(s) could not be decoded.");
        foreach (var read in reads.Where(r => r.NotFound && !r.Core))
            Console.WriteLine($"Event log {S(read.Channel)}: not installed.");
        foreach (var read in reads.Where(r => r.Completed && r.Truncated && r.Error is null))
            Console.WriteLine($"Event log {S(read.Channel)}: newest {read.RecordsRead:N0} of {read.RecordsInLog?.ToString("N0") ?? "more"} records read (per-channel cap).");
    }

    private static void ReportOfflineSources(IReadOnlyList<OfflineSourceStatus> statuses, int timeoutSeconds)
    {
        foreach (var status in statuses)
        {
            if (status.AllFilesParsed)
                Console.WriteLine($"Offline source {status.Provider}: {status.Files.Count} file(s), " +
                    $"{status.Files.Sum(f => f.Records):N0} event(s), parsed in {status.ElapsedSeconds:0.#} s.");
            else if (status.TimedOut)
                Console.Error.WriteLine($"WARNING: offline source {status.Provider} is INCOMPLETE: parsing did not finish within --offline-timeout={timeoutSeconds}.");
            else if (!status.Completed)
                Console.Error.WriteLine($"WARNING: offline source {status.Provider} is INCOMPLETE: {S(status.Error)}");

            foreach (var file in status.Files)
            {
                if (!file.Succeeded)
                    Console.Error.WriteLine($"  INCOMPLETE {S(file.Path)}: {S(file.Error)} ({file.Records:N0} event(s) read)");
                else if (file.RecordsSkipped > 0)
                    Console.Error.WriteLine($"  INCOMPLETE {S(file.Path)}: {S(file.Warning)}");
                else if (file.Warning is not null)
                    Console.Error.WriteLine($"  WARNING {S(file.Path)}: {S(file.Warning)}");
                else if (!status.AllFilesParsed)
                    Console.WriteLine($"  ok {S(file.Path)} ({file.Records:N0} event(s))");
            }
        }
    }

    private static string[] SplitList(string arg, string prefix) =>
        arg.Substring(prefix.Length).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private static AgentOptions ParseArgs(string[] args)
    {
        var options = new AgentOptions();
        var positional = new List<string>();
        foreach (var a in args)
        {
            var arg = a.Trim();
            if (string.IsNullOrEmpty(arg)) continue;
            if (arg.Equals("--etw", StringComparison.OrdinalIgnoreCase))
            {
                options.EnableEtw = true;
                continue;
            }
            if (arg.StartsWith("--providers=", StringComparison.OrdinalIgnoreCase))
            {
                options.ProviderFilter = new HashSet<string>(SplitList(arg, "--providers="), StringComparer.OrdinalIgnoreCase);
                continue;
            }
            if (arg.StartsWith("--evtx=", StringComparison.OrdinalIgnoreCase))
            {
                options.EvtxFiles.AddRange(SplitList(arg, "--evtx="));
                continue;
            }
            if (arg.StartsWith("--srum=", StringComparison.OrdinalIgnoreCase))
            {
                options.SrumFiles.AddRange(SplitList(arg, "--srum="));
                continue;
            }
            if (arg.StartsWith("--bits=", StringComparison.OrdinalIgnoreCase))
            {
                options.BitsFiles.AddRange(SplitList(arg, "--bits="));
                continue;
            }
            if (arg.StartsWith("--wmi=", StringComparison.OrdinalIgnoreCase))
            {
                options.WmiFiles.AddRange(SplitList(arg, "--wmi="));
                continue;
            }
            if (arg.StartsWith("--repo=", StringComparison.OrdinalIgnoreCase))
            {
                var value = arg.Substring("--repo=".Length).Trim().Trim('"');
                if (!string.IsNullOrEmpty(value))
                    options.RepoPath = value;
                continue;
            }
            if (arg.StartsWith("--repo-token=", StringComparison.OrdinalIgnoreCase))
            {
                var value = arg.Substring("--repo-token=".Length).Trim().Trim('"');
                if (!string.IsNullOrEmpty(value))
                    options.RepoToken = value;
                continue;
            }
            if (arg.Equals("--repo-allow-plaintext", StringComparison.OrdinalIgnoreCase))
            {
                options.RepoAllowPlaintext = true;
                continue;
            }
            if (arg.StartsWith("--repo-token-file=", StringComparison.OrdinalIgnoreCase))
            {
                // Preferred over --repo-token: a token in a file is not visible in the process list.
                var file = arg.Substring("--repo-token-file=".Length).Trim().Trim('"');
                var value = File.ReadAllText(file).Trim();
                if (value.Length == 0)
                    throw new ArgumentException($"The token file '{file}' is empty.");
                options.RepoToken = value;
                continue;
            }
            if (arg.StartsWith("--offline-timeout=", StringComparison.OrdinalIgnoreCase))
            {
                if (!int.TryParse(arg.Substring("--offline-timeout=".Length), out var timeout) || timeout < 0 || timeout > MaxOfflineTimeoutSeconds)
                    throw new ArgumentException($"Invalid {arg}: expected 0 (no limit) to {MaxOfflineTimeoutSeconds} seconds.");
                options.OfflineTimeoutSeconds = timeout;
                continue;
            }
            if (arg.Equals("--sigma", StringComparison.OrdinalIgnoreCase))
            {
                options.SigmaEnabled = true;
                continue;
            }
            if (arg.StartsWith("--sigma=", StringComparison.OrdinalIgnoreCase))
            {
                options.SigmaEnabled = true;
                options.SigmaFolders.AddRange(SplitList(arg, "--sigma=").Select(f => f.Trim('"')));
                continue;
            }
            if (arg.StartsWith("--sigma-check=", StringComparison.OrdinalIgnoreCase))
            {
                var value = arg.Substring("--sigma-check=".Length).Trim().Trim('"');
                if (!string.IsNullOrEmpty(value))
                    options.SigmaCheckFolder = value;
                continue;
            }
            positional.Add(arg);
        }

        if (options.RepoToken is null && options.RepoPath is not null && ArtifactSinkFactory.IsHttpTarget(options.RepoPath))
        {
            var fromEnvironment = Environment.GetEnvironmentVariable(IntakeCommand.TokenEnvironmentVariable)?.Trim();
            if (!string.IsNullOrEmpty(fromEnvironment))
                options.RepoToken = fromEnvironment;
        }

        if (positional.Count > 0)
            options.OutputDir = positional[0];
        if (positional.Count > 1 && int.TryParse(positional[1], out var sec) && sec > 0)
            options.CollectSeconds = sec;

        return options;
    }

    /// <summary>
    /// Validates a Sigma rule folder without collecting: one tab-separated <c>SKIP</c> line per rule file that
    /// cannot be loaded, then a summary. Returns 0 when every file loads, 4 otherwise.
    /// </summary>
    private static int CheckSigmaFolder(string folder)
    {
        var set = SigmaRuleSet.Load(includeBuiltIn: false, new[] { folder });
        foreach (var issue in set.Issues)
            Console.WriteLine($"SKIP\t{SigmaDetectionService.Sanitize(issue.SourcePath)}\t{SigmaDetectionService.Sanitize(issue.Reason)}");
        Console.WriteLine($"Sigma check: {set.Rules.Count} rules loadable, {set.Issues.Count} skipped ({folder}).");
        return set.Issues.Count == 0 ? 0 : 4;
    }

    private static bool IncludeProvider(string key, HashSet<string>? filter)
    {
        if (filter == null) return true;
        return filter.Contains(key);
    }

    private static List<IProvider> BuildProviders(HostWitnessSettings settings, bool enableEtw, HashSet<string>? providerFilter, List<string>? evtxFiles = null, List<string>? srumFiles = null, List<string>? bitsFiles = null, List<string>? wmiFiles = null)
    {
        var providers = new List<IProvider>();
        var hasOfflineEvtx = evtxFiles != null && evtxFiles.Count > 0;
        var hasSrum = srumFiles != null && srumFiles.Count > 0;
        var hasBits = bitsFiles != null && bitsFiles.Count > 0;
        var hasWmi = wmiFiles != null && wmiFiles.Count > 0;

        if (IncludeProvider("Process", providerFilter))
            providers.Add(new LiveProcessProvider());
        if (IncludeProvider("Service", providerFilter))
            providers.Add(new LiveServiceProvider());
        if (IncludeProvider("ProcessCrossCheck", providerFilter))
            providers.Add(new ProcessApiCrossCheckProvider());
        if (IncludeProvider("Net", providerFilter))
            providers.Add(new NetConnectionProvider());
        // --evtx implies EventLog: offline .evtx parsing supersedes live-channel reading.
        if (IncludeProvider("EventLog", providerFilter) || hasOfflineEvtx)
        {
            var eventLogProvider = new EventLogProvider();
            if (hasOfflineEvtx)
            {
                foreach (var file in evtxFiles!)
                    eventLogProvider.AddEvtxFile(file);
            }
            providers.Add(eventLogProvider);
        }
        if (IncludeProvider("RecentLnk", providerFilter))
            providers.Add(new RecentLnkProvider());
        if (IncludeProvider("JumpList", providerFilter))
            providers.Add(new JumpListProvider());
        if (IncludeProvider("BrowserHistory", providerFilter))
            providers.Add(new BrowserHistoryProvider());
        if (IncludeProvider("ScheduledTask", providerFilter))
            providers.Add(new ScheduledTaskProvider());
        if (IncludeProvider("PowerShellHistory", providerFilter))
            providers.Add(new PowerShellHistoryProvider());
        if (IncludeProvider("StartupFolder", providerFilter))
            providers.Add(new StartupFolderProvider());
        if (IncludeProvider("Motw", providerFilter))
            providers.Add(new MotwProvider());
        // SRUM is opt-in (high-volume historical data); --srum supplies the database path(s).
        if (hasSrum)
        {
            var srumProvider = new SrumProvider();
            foreach (var file in srumFiles!)
                srumProvider.AddDatabase(file);
            providers.Add(srumProvider);
        }
        // BITS is opt-in; --bits supplies the qmgr.db path(s).
        if (hasBits)
        {
            var bitsProvider = new BitsProvider();
            foreach (var file in bitsFiles!)
                bitsProvider.AddDatabase(file);
            providers.Add(bitsProvider);
        }
        // WMI persistence is opt-in; --wmi supplies the OBJECTS.DATA path(s).
        if (hasWmi)
        {
            var wmiProvider = new WmiProvider();
            foreach (var file in wmiFiles!)
                wmiProvider.AddRepository(file);
            providers.Add(wmiProvider);
        }

        var allowLiveRegistry = RegistryLivePolicy.IsLiveRegistryEnabled(settings);
        if (!allowLiveRegistry && IncludeProvider("Registry", providerFilter))
            Console.WriteLine("Registry provider skipped: live registry disabled by policy (forensic default).");
        if (allowLiveRegistry && IncludeProvider("Registry", providerFilter))
        {
            var registryProvider = new RegistrySearchProvider();
            registryProvider.AddDefaultQueries();
            providers.Add(registryProvider);
        }

        if (IncludeProvider("OfflineHive", providerFilter))
        {
            var offlineHiveProvider = new OfflineHiveRegistryProvider();
            offlineHiveProvider.AddDefaultHivePaths();
            offlineHiveProvider.SetSnapshotService(new VssSnapshotService());
            providers.Add(offlineHiveProvider);
        }

        // ETW is opt-in via --etw unless an explicit --providers= list includes ETW.
        if (enableEtw || (providerFilter != null && providerFilter.Contains("ETW")))
            providers.Add(new ETWMonitorProvider());

        return providers;
    }
}