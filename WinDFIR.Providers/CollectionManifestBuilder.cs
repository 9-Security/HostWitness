using WinDFIR.Core.Settings;
using WinDFIR.Core.Snapshot;

namespace WinDFIR.Providers;

/// <summary>What a host (Agent or UI) knows about a collection when it exports a snapshot.</summary>
public sealed record CollectionManifestInputs
{
    public required HostWitnessSettings Settings { get; init; }

    /// <summary><c>agent_headless</c> or <c>ui_interactive</c>; read by Collection Trust.</summary>
    public required string ExecutionContext { get; init; }

    public required IReadOnlyList<IProvider> Providers { get; init; }

    public required string ToolVersion { get; init; }

    public bool UseVssSnapshots { get; init; }

    /// <summary>Agent collection length; null for the UI.</summary>
    public int? CollectSeconds { get; init; }

    /// <summary>Preflight already shown to the analyst (UI); null to build one.</summary>
    public PreflightReport? Preflight { get; init; }

    /// <summary>Sigma scan summary for the manifest, if a scan ran.</summary>
    public object? SigmaManifest { get; init; }

    /// <summary>Correlation hunt summary for the manifest, if the hunts ran.</summary>
    public object? HuntManifest { get; init; }

    /// <summary>Live Sigma monitor counters, if the host ran one.</summary>
    public object? LiveSigmaManifest { get; init; }

    public IReadOnlyList<OfflineSourceStatus> OfflineSources { get; init; } = Array.Empty<OfflineSourceStatus>();

    /// <summary>Events the full index evicted; null when the index does not track it.</summary>
    public long? IndexEvictedEvents { get; init; }

    /// <summary>Providers abandoned because they did not stop in time; null when the host does not bound stops.</summary>
    public IReadOnlyList<string>? ProvidersAbandoned { get; init; }

    public IReadOnlyList<string> CollectionWarnings { get; init; } = Array.Empty<string>();

    /// <summary>UI-render events dropped under backpressure; null for hosts without a UI queue.</summary>
    public long? UiDroppedEvents { get; init; }
}

/// <summary>
/// Builds the manifest fields every host writes (collection mode, preflight, trust inputs, known limitations), so
/// the Agent and the UI cannot drift apart in what a snapshot records about its own completeness.
/// </summary>
public static class CollectionManifestBuilder
{
    public const string EtwTotalDropsKey = "etwTotalDrops";
    public const string UiBackpressureDroppedKey = "uiBackpressureDroppedTotal";
    public const string KnownLimitationsKey = "knownLimitations";
    /// <summary>One entry per registry hive opened: whether it was dirty and its transaction logs were replayed.</summary>
    public const string HiveTransactionLogsKey = "hiveTransactionLogs";

    /// <summary>Live event-log subscriptions (records received after the initial read), when the host subscribed.</summary>
    public const string EventLogSubscriptionsKey = "eventLogSubscriptions";

    private static readonly string[] BaseKnownLimitations =
    {
        "File locking: VSS snapshot used where possible; fallback to live path. Admin + VSS service required.",
        "Rootkit/API hooking: Results may be affected if raw registry/MFT parsing is not used; live API can be hooked.",
        "ETW throttling: High-frequency events may be dropped; see etwTotalDrops in this manifest if present."
    };

    private const string UiBackpressureLimitation =
        "UI backpressure: when UI queue is saturated, excess UI-render events are dropped; see uiBackpressureDroppedTotal.";

    public static SnapshotExportOptions BuildExportOptions(CollectionManifestInputs inputs, long? sourceEventCount)
    {
        ArgumentNullException.ThrowIfNull(inputs);
        var etw = EtwStats(inputs); // read once so the manifest and the summary agree while ETW is running
        return new SnapshotExportOptions
        {
            ManifestExtras = BuildManifestExtras(inputs, etw),
            SourceEventCount = sourceEventCount,
            CollectionSummaryExtras = BuildCollectionSummaryExtras(inputs, etw)
        };
    }

    public static Dictionary<string, object?> BuildManifestExtras(CollectionManifestInputs inputs) =>
        BuildManifestExtras(inputs ?? throw new ArgumentNullException(nameof(inputs)), EtwStats(inputs));

    public static IReadOnlyDictionary<string, object?> BuildCollectionSummaryExtras(CollectionManifestInputs inputs) =>
        BuildCollectionSummaryExtras(inputs ?? throw new ArgumentNullException(nameof(inputs)), EtwStats(inputs));

    private static Dictionary<string, object?> BuildManifestExtras(CollectionManifestInputs inputs, EtwThrottleStats? etw)
    {
        var extras = CollectionMetadataBuilder.BuildBaseManifestExtras(
            inputs.Settings,
            inputs.ExecutionContext,
            inputs.UseVssSnapshots,
            enabledProviders: inputs.Providers.Select(p => p.GetType().Name),
            collectSeconds: inputs.CollectSeconds,
            preflightReport: inputs.Preflight);
        extras["toolVersion"] = inputs.ToolVersion;

        if (inputs.SigmaManifest is not null)
            extras[Core.Detection.Sigma.SigmaDetectionService.ManifestKey] = inputs.SigmaManifest;
        if (inputs.HuntManifest is not null)
            extras[Core.Detection.Hunts.HuntRunner.ManifestKey] = inputs.HuntManifest;
        if (inputs.LiveSigmaManifest is not null)
            extras[Core.Detection.Sigma.LiveSigmaMonitor.ManifestKey] = inputs.LiveSigmaManifest;
        if (inputs.OfflineSources.Count > 0)
            extras[CollectionTrustAssessor.OfflineSourcesKey] = OfflineSourceManifest.Build(inputs.OfflineSources);
        if (inputs.IndexEvictedEvents is { } evicted)
            extras[CollectionTrustAssessor.IndexEvictedEventsKey] = evicted;
        if (inputs.ProvidersAbandoned is { } abandoned)
            extras[CollectionTrustAssessor.ProvidersAbandonedKey] = abandoned.ToList();
        if (inputs.CollectionWarnings.Count > 0)
            extras[CollectionTrustAssessor.CollectionWarningsKey] = inputs.CollectionWarnings.ToList();

        // Dirty hives whose logs could not be replayed are also collection warnings (amber in Collection Trust).
        var hiveReplays = inputs.Providers.OfType<Parsers.IHiveReplayReporter>().SelectMany(p => p.HiveReplays).ToList();
        if (hiveReplays.Count > 0)
            extras[HiveTransactionLogsKey] = hiveReplays.Select(r => r.ToManifestEntry()).ToList();

        // A live event log read still running (UI) or stopped (Agent) at export time is marked incomplete.
        var liveEventLog = inputs.Providers.OfType<EventLogProvider>().FirstOrDefault(p => !p.IsOfflineMode);
        if (liveEventLog is not null)
        {
            extras[CollectionTrustAssessor.EventLogChannelsKey] = EventLogProvider.BuildChannelManifest(liveEventLog.LiveChannelReads);
            extras[CollectionTrustAssessor.EventLogReadCompleteKey] = liveEventLog.LiveReadFinished;
            if (liveEventLog.LiveSubscriptions is { Count: > 0 } subscriptions)
                extras[EventLogSubscriptionsKey] = subscriptions.Select(s => new Dictionary<string, object?>
                {
                    ["channel"] = s.Channel,
                    ["recordsReceived"] = s.RecordsReceived,
                    ["recordsFailed"] = s.RecordsFailed,
                    ["error"] = s.Error
                }).ToList();
        }

        var etwDrops = etw?.TotalDrops;
        if (etwDrops is { Count: > 0 })
            extras[EtwTotalDropsKey] = etwDrops;

        var limitations = BaseKnownLimitations.ToList();
        if (inputs.UiDroppedEvents is { } uiDropped)
        {
            extras[UiBackpressureDroppedKey] = uiDropped;
            limitations.Add(UiBackpressureLimitation);
        }
        extras[KnownLimitationsKey] = limitations.ToArray();
        return extras;
    }

    private static IReadOnlyDictionary<string, object?> BuildCollectionSummaryExtras(CollectionManifestInputs inputs, EtwThrottleStats? etw)
    {
        var extras = new Dictionary<string, object?>();
        if (inputs.UiDroppedEvents is { } uiDropped)
            extras[UiBackpressureDroppedKey] = uiDropped;
        if (inputs.Preflight is { } preflight)
        {
            extras["preflightWarningCount"] = preflight.Warnings.Length;
            extras["preflightErrorCount"] = preflight.Errors.Length;
        }

        // Always emit the total (even 0) so a reader can distinguish "0 drops" from "not recorded".
        extras["etwDroppedEventTotal"] = etw?.TotalDrops.Values.Sum(static value => (long)value) ?? 0L;
        return extras;
    }

    private static EtwThrottleStats? EtwStats(CollectionManifestInputs inputs) =>
        inputs.Providers.OfType<IEtwThrottleStatsProvider>().FirstOrDefault()?.GetEtwThrottleStats();
}
