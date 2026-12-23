using System.Globalization;
using WinDFIR.Core;
using WinDFIR.Core.Entities;
using WinDFIR.Core.Snapshot;
using WinDFIR.Providers.Parsers;

namespace WinDFIR.Providers;

/// <summary>
/// Amcache provider: one event per <c>InventoryApplicationFile</c> (a file Windows inventoried: path, SHA1, size,
/// PE link time) and <c>InventoryApplication</c> (an installed program) entry of <c>Amcache.hve</c>, timed by the
/// entry's key last-write time. Live mode reads the system hive through a VSS snapshot when one can be created;
/// offline mode reads hives registered with <see cref="AddHive"/> (UI "Load Amcache", agent <c>--amcache=</c>).
/// Dirty hives have their transaction logs replayed in memory first (<see cref="HiveLoader"/>).
/// <para>
/// Presence in Amcache is <b>not</b> proof of execution: Windows also inventories files it only saw (installers,
/// files on scanned volumes). The events therefore carry inventory fields only and are not execution evidence.
/// </para>
/// </summary>
public sealed class AmcacheProvider : IOfflineSourceProvider, IHiveReplayReporter
{
    public const string EvidenceSource = "AmcacheHive";

    private readonly List<string> _offlineHives = new();
    private readonly OfflineFileResultLog _offlineResults = new();
    private readonly System.Collections.Concurrent.ConcurrentQueue<HiveReplayResult> _replays = new();
    private readonly string _liveHivePath;
    private VssSnapshotService? _snapshotService;
    private CancellationTokenSource? _cancellation;
    private Task? _processing;

    public AmcacheProvider(string? liveHivePath = null)
    {
        _liveHivePath = liveHivePath ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.Windows), "AppCompat", "Programs", "Amcache.hve");
    }

    public string Name => "AmcacheProvider";

    public event EventHandler<ActivityEvent>? EventProduced;

    public IReadOnlyList<string> OfflineSourcePaths => _offlineHives.AsReadOnly();

    public Task OfflineCompletion => _offlineHives.Count > 0 && _processing != null ? _processing : Task.CompletedTask;

    public IReadOnlyList<OfflineFileResult> OfflineFileResults => _offlineResults.Snapshot();

    public IReadOnlyList<HiveReplayResult> HiveReplays => _replays.ToArray();

    /// <summary>Registers an offline <c>Amcache.hve</c> (its <c>.LOG1</c>/<c>.LOG2</c> next to it are used when present).</summary>
    public void AddHive(string path)
    {
        if (!string.IsNullOrWhiteSpace(path))
            _offlineHives.Add(path);
    }

    /// <summary>Live mode only: read the locked system hive from a VSS snapshot when possible.</summary>
    public void SetSnapshotService(VssSnapshotService snapshotService) => _snapshotService = snapshotService;

    public Task StartAsync(CancellationToken cancellationToken = default)
    {
        if (_processing is { IsCompleted: false })
            return Task.CompletedTask;
        _offlineResults.Clear();
        _replays.Clear();
        _cancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var token = _cancellation.Token;
        _processing = Task.Run(() =>
        {
            if (_offlineHives.Count > 0)
                ProcessOffline(token);
            else
                ProcessLive(token);
        }, token);
        return Task.CompletedTask;
    }

    /// <summary>Starts and waits for the parse to finish (it has a definite end). For on-demand UI loads.</summary>
    public async Task RunToCompletionAsync(CancellationToken cancellationToken = default)
    {
        await StartAsync(cancellationToken);
        if (_processing != null)
            await _processing;
    }

    public async Task StopAsync(CancellationToken cancellationToken = default)
    {
        _cancellation?.Cancel();
        if (_processing != null)
        {
            try
            {
                await _processing;
            }
            catch (OperationCanceledException)
            {
                // Expected when stopping.
            }
        }
    }

    private void ProcessOffline(CancellationToken token)
    {
        foreach (var hive in _offlineHives.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (token.IsCancellationRequested)
                return;
            if (!File.Exists(hive))
            {
                CollectionWarnings.Add($"Amcache: hive not found — {hive}");
                _offlineResults.Failed(hive, 0, "File not found.");
                continue;
            }

            long emitted = 0;
            try
            {
                var outcome = ParseAndEmit(hive, hive, "Offline", token, ref emitted);
                if (token.IsCancellationRequested)
                {
                    _offlineResults.Failed(hive, emitted, "Stopped before all entries were emitted.");
                    return;
                }
                _offlineResults.Parsed(hive, emitted, outcome.Warning, outcome.Skipped);
            }
            catch (Exception ex)
            {
                CollectionWarnings.Add($"Amcache: failed to parse {Path.GetFileName(hive)} — {ex.Message}");
                _offlineResults.Failed(hive, emitted, ex.Message);
            }
        }
    }

    private void ProcessLive(CancellationToken token)
    {
        if (!File.Exists(_liveHivePath))
            return; // Older Windows or a stripped system: nothing to read, nothing to report.

        VssSnapshotContext? snapshot = null;
        try
        {
            snapshot = _snapshotService?.TryCreateContextForPaths(new[] { _liveHivePath }, out _);
            var resolved = snapshot?.ResolvePath(_liveHivePath) ?? _liveHivePath;
            long emitted = 0;
            ParseAndEmit(resolved, _liveHivePath, snapshot is null ? "Live" : "VSS", token, ref emitted);
        }
        catch (Exception ex)
        {
            // Without VSS the live hive is locked by the system; say so instead of returning nothing silently.
            CollectionWarnings.Add($"Amcache: could not read {_liveHivePath} ({ex.Message}). Run as Administrator with the Volume Shadow Copy service, or load a collected copy.");
        }
        finally
        {
            snapshot?.Dispose();
        }
    }

    private (string? Warning, long Skipped) ParseAndEmit(string readPath, string evidencePath, string hiveSource,
        CancellationToken token, ref long emitted)
    {
        var (entries, replay) = AmcacheParser.ParseWithReplay(readPath);
        _replays.Enqueue(replay with { HivePath = evidencePath });
        if (replay.MayBeIncomplete)
            CollectionWarnings.Add($"Amcache: {Path.GetFileName(evidencePath)}: {replay.Message}");

        var evidence = BuildEvidence(evidencePath, readPath);
        long skipped = 0;
        foreach (var entry in entries)
        {
            if (token.IsCancellationRequested)
                break;
            if (entry.LastWriteTimeUtc is not { } time)
            {
                skipped++;
                continue;
            }
            EventProduced?.Invoke(this, BuildEvent(entry, time, evidence, hiveSource, replay.Status));
            emitted++;
        }

        var warning = replay.MayBeIncomplete ? replay.Message : null;
        if (skipped > 0)
            warning = (warning is null ? "" : warning + "; ") + $"{skipped:N0} entr(ies) without a key timestamp not loaded";
        return (warning, skipped);
    }

    /// <summary>The hive, and its transaction logs when present, so an export bundles all three.</summary>
    private static List<EvidenceRef> BuildEvidence(string evidencePath, string readPath)
    {
        var evidence = new List<EvidenceRef> { new(EvidenceSource, evidencePath, null, null) };
        foreach (var suffix in new[] { ".LOG1", ".LOG2" })
        {
            if (File.Exists(readPath + suffix))
                evidence.Add(new EvidenceRef(EvidenceSource, evidencePath + suffix, null, null));
        }
        return evidence;
    }

    internal static ActivityEvent BuildEvent(AmcacheEntry entry, DateTime keyLastWriteUtc, List<EvidenceRef> evidence,
        string hiveSource, HiveReplayStatus replay)
    {
        var isFile = entry.EntryType == "File";
        var fields = new Dictionary<string, object>
        {
            ["Mode"] = hiveSource == "Offline" ? "Offline" : "Live",
            ["Parser"] = "Amcache",
            ["AmcacheEntryType"] = entry.EntryType,
            ["AmcacheKeyLastWriteUtc"] = keyLastWriteUtc.ToString("O", CultureInfo.InvariantCulture),
            ["AmcacheHiveSource"] = hiveSource,
            ["AmcacheTransactionLogs"] = replay.ToString()
        };
        void Put(string key, string value)
        {
            if (!string.IsNullOrWhiteSpace(value))
                fields[key] = value;
        }
        Put("AmcachePath", entry.Path);
        Put("AmcacheName", entry.Name);
        Put("AmcacheSha1", entry.Sha1);
        Put("AmcachePublisher", entry.Publisher);
        Put("AmcacheVersion", entry.Version);
        Put("AmcacheProductName", entry.ProductName);
        Put("AmcacheLinkDate", entry.LinkDateRaw);
        Put("AmcacheIsOsComponent", entry.IsOsComponentRaw);
        Put("AmcacheInstallDate", entry.InstallDateRaw);
        Put("AmcacheFileId", entry.FileId);
        Put("AmcacheProgramId", entry.ProgramId);
        Put("AmcacheKeyPath", entry.KeyPath);
        if (entry.FileSize > 0)
            fields["AmcacheFileSize"] = entry.FileSize;

        // Values come from the hive as stored; the summary gets a copy without control or bidi characters.
        var summary = TextSanitizer.ForDisplay(isFile
            ? $"Amcache file: {Display(entry.Path, entry.Name)}" + (string.IsNullOrEmpty(entry.Sha1) ? "" : $" (SHA1 {entry.Sha1})")
            : $"Amcache program: {Display(entry.Name, entry.Path)}"
              + (string.IsNullOrEmpty(entry.Version) ? "" : $" {entry.Version}")
              + (string.IsNullOrEmpty(entry.Publisher) ? "" : $" ({entry.Publisher})"), 2048);

        return new ActivityEvent
        {
            Category = "File",
            Action = "Query",
            Timestamp = keyLastWriteUtc,
            Evidence = evidence,
            Summary = summary,
            Fields = fields,
            Confidence = "Medium"
        };
    }

    private static string Display(string preferred, string fallback) =>
        !string.IsNullOrWhiteSpace(preferred) ? preferred : (!string.IsNullOrWhiteSpace(fallback) ? fallback : "(unnamed)");
}
