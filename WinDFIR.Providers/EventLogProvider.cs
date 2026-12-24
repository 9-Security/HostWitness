using System.Diagnostics.Eventing.Reader;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Xml.Linq;
using WinDFIR.Core.Entities;
using WinDFIR.Core.Normalization;
using WinDFIR.Core.Settings;
using ActivityEvent = WinDFIR.Core.Entities.ActivityEvent;

namespace WinDFIR.Providers;

/// <summary>
/// Event log provider: reads classic logs (Security/System/Application) plus common IR-focused
/// operational channels when present (PowerShell, WMI-Activity, Task Scheduler, Defender, Sysmon).
/// Missing, disabled, or inaccessible channels are skipped without failing the provider.
/// </summary>
public partial class EventLogProvider : IOfflineSourceProvider, IProcessCreateCacheStatsProvider
{
    public string Name => "EventLogProvider";

    private const int MaxEventsPerLog = 20000;

    /// <summary>Per-channel cap for live reads (the newest records are kept). Settable for tests.</summary>
    internal int LiveMaxEventsPerLog { get; set; } = MaxEventsPerLog;

    private readonly System.Collections.Concurrent.ConcurrentQueue<LiveChannelRead> _liveChannelReads = new();

    /// <summary>One entry per live channel that was read in the last run (live mode only).</summary>
    public IReadOnlyList<LiveChannelRead> LiveChannelReads => _liveChannelReads.ToArray();

    /// <summary>
    /// Live mode reads a bounded snapshot of each channel and then ends (it does not subscribe to new events), so a
    /// headless host can wait for it. Completed task in offline mode or before start.
    /// </summary>
    public Task LiveReadCompletion => _evtxFilePaths.Count == 0 && _processingTask != null ? _processingTask : Task.CompletedTask;

    /// <summary>True once a live read went through every channel without being stopped.</summary>
    public bool LiveReadFinished { get; private set; }
    private const int MaxPropertyFields = 20;

    private const string LogPowerShellOperational = "Microsoft-Windows-PowerShell/Operational";
    private const string LogWmiActivityOperational = "Microsoft-Windows-WMI-Activity/Operational";
    private const string LogTaskSchedulerOperational = "Microsoft-Windows-TaskScheduler/Operational";
    private const string LogDefenderOperational = "Microsoft-Windows-Windows Defender/Operational";
    private const string LogSysmonOperationalPrimary = "Microsoft-Windows-Sysmon/Operational";
    private const string LogSysmonOperationalLegacy = "Sysmon/Operational";

    private static readonly string[][] IrHighValueLogChannels =
    {
        new[] { LogPowerShellOperational },
        new[] { LogWmiActivityOperational },
        new[] { LogTaskSchedulerOperational },
        new[] { LogDefenderOperational },
        new[] { LogSysmonOperationalPrimary, LogSysmonOperationalLegacy }
    };

    private CancellationTokenSource? _cancellationTokenSource;
    private Task? _processingTask;
    private readonly List<string> _evtxFilePaths = new();
    private readonly ulong _bootId;
    private readonly Dictionary<uint, (DateTime CreateTime, DateTime LastSeenUtc, bool IsProvisional, bool IsLongLived)> _processCreateTimes = new();
    private readonly object _processCreateLock = new();
    private readonly TimeSpan _provisionalTtl;
    private readonly TimeSpan _authoritativeTtl;
    private readonly TimeSpan _longLivedTtl;
    private readonly int _maxEntries;
    private readonly HashSet<string> _longLivedProcesses;

    public event EventHandler<ActivityEvent>? EventProduced;

    /// <summary>
    /// Test seam: when set, used instead of constructing <see cref="EventLogReader"/> directly.
    /// Return <c>null</c> to simulate an unavailable log; throw <see cref="UnauthorizedAccessException"/>,
    /// <see cref="EventLogNotFoundException"/>, or <see cref="EventLogReadingException"/> to exercise degrade paths.
    /// </summary>
    internal Func<string, EventLogReader?>? CreateEventLogReaderForTest { get; set; }

    /// <summary>
    /// Offline <c>.evtx</c> files to parse instead of the live host's channels. When any are registered the
    /// provider runs in offline-only mode (it does not read the live event logs). Populate via
    /// <see cref="AddEvtxFile"/> before <see cref="StartAsync"/>.
    /// </summary>
    public IReadOnlyList<string> EvtxFilePaths => _evtxFilePaths.AsReadOnly();

    public IReadOnlyList<string> OfflineSourcePaths => _evtxFilePaths.AsReadOnly();

    public Task OfflineCompletion => _evtxFilePaths.Count > 0 && _processingTask != null ? _processingTask : Task.CompletedTask;

    public IReadOnlyList<OfflineFileResult> OfflineFileResults => _offlineResults.Snapshot();

    private readonly OfflineFileResultLog _offlineResults = new();

    /// <summary>Counts for one reader pass, so offline files can report how much of them was read.</summary>
    private sealed class ReadStats
    {
        public long Processed;
        public long Skipped;
        public long? LastRecordId;
    }

    /// <summary>True when at least one offline <c>.evtx</c> file has been registered.</summary>
    public bool IsOfflineMode => _evtxFilePaths.Count > 0;

    /// <summary>
    /// Register an exported <c>.evtx</c> file (from a dead box, VSS copy, or another tool) for offline parsing.
    /// Switches the provider to offline-only mode. No-op for blank paths.
    /// </summary>
    public void AddEvtxFile(string filePath)
    {
        if (!string.IsNullOrWhiteSpace(filePath))
            _evtxFilePaths.Add(filePath);
    }

    public EventLogProvider()
    {
        _bootId = BootIdProvider.GetBootId();
        var settings = HostWitnessSettings.Load().ProcessCache;
        _provisionalTtl = TimeSpan.FromMinutes(settings.EventLog.ProvisionalTtlMinutes);
        _authoritativeTtl = TimeSpan.FromMinutes(settings.EventLog.AuthoritativeTtlMinutes);
        _longLivedTtl = TimeSpan.FromMinutes(settings.LongLivedTtlMinutes);
        _maxEntries = settings.EventLog.MaxEntries;
        _longLivedProcesses = new HashSet<string>(settings.LongLivedProcessNames ?? new List<string>(), StringComparer.OrdinalIgnoreCase);
    }

    public Task StartAsync(CancellationToken cancellationToken = default)
    {
        if (_processingTask != null && !_processingTask.IsCompleted)
            return Task.CompletedTask;

        StopSubscriptions();
        _subscriptionStates.Clear();
        _offlineResults.Clear();
        _liveChannelReads.Clear();
        LiveReadFinished = false;
        _cancellationTokenSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        _processingTask = Task.Run(() => ProcessEventLogs(_cancellationTokenSource.Token), _cancellationTokenSource.Token);

        return Task.CompletedTask;
    }

    /// <summary>
    /// Starts the provider and awaits completion. Offline <c>.evtx</c> parsing has a definite end (the files
    /// are drained), unlike live channel monitoring, so on-demand callers can await this to know when all
    /// events have been emitted.
    /// </summary>
    public async Task RunToCompletionAsync(CancellationToken cancellationToken = default)
    {
        await StartAsync(cancellationToken);
        if (_processingTask != null)
            await _processingTask;
    }

    public async Task StopAsync(CancellationToken cancellationToken = default)
    {
        _cancellationTokenSource?.Cancel();
        StopSubscriptions();

        if (_processingTask != null)
        {
            try
            {
                await _processingTask;
            }
            catch (OperationCanceledException)
            {
                // Expected when stopping
            }
        }
    }

    private async Task ProcessEventLogs(CancellationToken cancellationToken)
    {
        // Offline mode: parse the supplied .evtx files only; do not touch the live host's logs.
        if (_evtxFilePaths.Count > 0)
        {
            foreach (var filePath in _evtxFilePaths)
            {
                if (cancellationToken.IsCancellationRequested)
                    return;

                await ProcessEvtxFileIfAvailable(filePath, cancellationToken);
            }

            return;
        }

        var logNames = new[] { "Security", "System", "Application" };

        foreach (var logName in logNames)
        {
            if (cancellationToken.IsCancellationRequested)
                return;

            // A core channel that does not exist is recorded: it is never expected to be missing.
            if (!await ProcessEventLogIfAvailable(logName, cancellationToken) && !HasChannelEntry(logName))
                RecordChannelNotFound(logName, core: true);
        }

        foreach (var channelGroup in IrHighValueLogChannels)
        {
            if (cancellationToken.IsCancellationRequested)
                return;

            var read = false;
            foreach (var logName in channelGroup)
            {
                if (await ProcessEventLogIfAvailable(logName, cancellationToken))
                {
                    read = true;
                    break;
                }
            }

            // Optional channel (e.g. Sysmon) with no installed name: recorded so its absence is visible,
            // since unregistering a channel is also an anti-forensics move.
            if (!read && !channelGroup.Any(HasChannelEntry))
                RecordChannelNotFound(channelGroup[0], core: false);
        }

        LiveReadFinished = !cancellationToken.IsCancellationRequested;
    }

    /// <summary>
    /// Returns true if the log was opened and read (possibly zero events); false if unavailable or failed to open.
    /// </summary>
    private async Task<bool> ProcessEventLogIfAvailable(string logName, CancellationToken cancellationToken)
    {
        try
        {
            EventLogReader? reader;
            if (CreateEventLogReaderForTest != null)
            {
                reader = CreateEventLogReaderForTest(logName);
                if (reader is null)
                    return false;
            }
            else
            {
                return await ProcessLiveChannel(logName, cancellationToken);
            }

            return await ProcessReader(reader, logName, null, cancellationToken);
        }
        catch (UnauthorizedAccessException)
        {
            // Event log access may require admin privileges (Security always does).
            RecordChannelFailure(logName, "Access denied (run elevated).");
        }
        catch (EventLogNotFoundException)
        {
            // Channel not installed or name differs by OS / locale: expected for fallback names, not recorded.
        }
        catch (EventLogReadingException ex)
        {
            RecordChannelFailure(logName, "Unreadable: " + ex.Message);
        }
        catch (Exception ex)
        {
            // Other errors (invalid name, provider not registered, etc.)
            RecordChannelFailure(logName, ex.Message);
        }

        return false;
    }

    private void RecordChannelFailure(string logName, string error) =>
        _liveChannelReads.Enqueue(new LiveChannelRead(logName, 0, null, Truncated: false, Completed: true, Error: error,
            Core: IsCoreChannel(logName)));

    /// <summary>
    /// Reads the newest <see cref="LiveMaxEventsPerLog"/> records of a live channel, oldest of those first. Reading
    /// from the start would return the channel's OLDEST records, missing recent activity on a busy host; reading
    /// backwards would break process-key linking, which needs a process's create event before its later events.
    /// So the newest record ID is looked up first and the channel is read forward from the window's start.
    /// </summary>
    private async Task<bool> ProcessLiveChannel(string logName, CancellationToken cancellationToken)
    {
        var cap = LiveMaxEventsPerLog;
        var stats = new ReadStats();
        string? window = null;
        string? error = null;
        try
        {
            window = BuildNewestWindowQuery(ReadNewestRecordId(logName), cap);
            var query = window is null
                ? new EventLogQuery(logName, PathType.LogName)
                : new EventLogQuery(logName, PathType.LogName, window);
            await ProcessReader(new EventLogReader(query), logName, null, cancellationToken, stats);
        }
        catch (EventLogNotFoundException) when (stats.Processed == 0)
        {
            return false; // not installed; the caller decides whether that is worth recording
        }
        catch (UnauthorizedAccessException)
        {
            error = "Access denied (run elevated).";
        }
        catch (EventLogReadingException ex)
        {
            error = "Unreadable: " + ex.Message;
        }
        catch (Exception ex)
        {
            error = ex.Message;
        }

        // Keep the real count when a read fails part-way: those events were already emitted.
        var inLog = TryGetRecordCount(logName);
        var stopped = cancellationToken.IsCancellationRequested;
        var seen = stats.Processed + stats.Skipped;
        var truncated = stopped || error is not null || (inLog.HasValue ? inLog.Value > seen : window is not null);
        _liveChannelReads.Enqueue(new LiveChannelRead(logName, stats.Processed, inLog, truncated,
            Completed: !stopped, Error: error, RecordsSkipped: stats.Skipped, Core: IsCoreChannel(logName)));
        if (error is null && !stopped)
            Subscribe(logName, stats.LastRecordId, channelWasEmpty: seen == 0, cancellationToken);
        return error is null;
    }

    private static bool IsCoreChannel(string logName) =>
        logName is "Security" or "System" or "Application";

    private bool HasChannelEntry(string logName) =>
        _liveChannelReads.Any(r => string.Equals(r.Channel, logName, StringComparison.OrdinalIgnoreCase));

    private void RecordChannelNotFound(string logName, bool core) =>
        _liveChannelReads.Enqueue(new LiveChannelRead(logName, 0, null, Truncated: false, Completed: true,
            Error: core ? "Channel not found." : null, Core: core, NotFound: true));

    /// <summary>
    /// XPath selecting records newer than <c>newest - cap</c>, or null when the whole channel fits. Record IDs grow
    /// by one per record within a channel, so this keeps at most the newest <paramref name="cap"/> records.
    /// </summary>
    internal static string? BuildNewestWindowQuery(long? newestRecordId, int cap) =>
        newestRecordId is long id && cap > 0 && id > cap
            ? string.Create(CultureInfo.InvariantCulture, $"*[System[EventRecordID>{id - cap}]]")
            : null;

    private static long? ReadNewestRecordId(string logName)
    {
        using var reader = new EventLogReader(new EventLogQuery(logName, PathType.LogName) { ReverseDirection = true });
        using var newest = reader.ReadEvent();
        return newest?.RecordId;
    }

    private static long? TryGetRecordCount(string logName)
    {
        try
        {
            return EventLogSession.GlobalSession.GetLogInformation(logName, PathType.LogName).RecordCount;
        }
        catch (Exception)
        {
            return null; // count unavailable; truncation is then inferred from hitting the cap
        }
    }

    /// <summary>Manifest entry describing the live channels read (key <c>eventLogChannels</c>).</summary>
    public static List<Dictionary<string, object?>> BuildChannelManifest(IEnumerable<LiveChannelRead> reads) =>
        reads.Select(r => new Dictionary<string, object?>
        {
            ["channel"] = r.Channel,
            ["recordsRead"] = r.RecordsRead,
            ["recordsInLog"] = r.RecordsInLog,
            ["truncated"] = r.Truncated,
            ["completed"] = r.Completed,
            ["error"] = r.Error,
            ["recordsSkipped"] = r.RecordsSkipped,
            ["core"] = r.Core,
            ["notFound"] = r.NotFound
        }).ToList();

    /// <summary>
    /// Parses one offline <c>.evtx</c> file via <see cref="PathType.FilePath"/>. The per-record channel name
    /// is resolved from the record itself (falling back to the file name), so a <c>Security.evtx</c> still
    /// maps event ID 4688 to Process/Start. Offline files are read to the end (no per-log cap): the analyst chose
    /// them, and a cap would drop the newest records. Every outcome is recorded in <see cref="OfflineFileResults"/>.
    /// Returns false if the file is missing or unreadable.
    /// </summary>
    private async Task<bool> ProcessEvtxFileIfAvailable(string filePath, CancellationToken cancellationToken)
    {
        var stats = new ReadStats();
        string error;
        try
        {
            if (!File.Exists(filePath))
            {
                _offlineResults.Failed(filePath, 0, "File not found.");
                return false;
            }

            var reader = new EventLogReader(new EventLogQuery(filePath, PathType.FilePath));
            await ProcessReader(reader, null, filePath, cancellationToken, stats);
            if (cancellationToken.IsCancellationRequested)
            {
                _offlineResults.Failed(filePath, stats.Processed, "Stopped before the end of the file.");
                return false;
            }

            _offlineResults.Parsed(filePath, stats.Processed,
                stats.Skipped > 0 ? $"{stats.Skipped:N0} record(s) could not be decoded and were skipped." : null,
                stats.Skipped);
            return true;
        }
        catch (UnauthorizedAccessException ex)
        {
            error = "Access denied (elevation may be required): " + ex.Message;
        }
        catch (EventLogNotFoundException ex)
        {
            error = "Not a readable .evtx file: " + ex.Message;
        }
        catch (EventLogReadingException ex)
        {
            error = "Corrupt or unreadable .evtx: " + ex.Message;
        }
        catch (Exception ex)
        {
            error = ex.Message;
        }

        _offlineResults.Failed(filePath, stats.Processed, error);
        return false;
    }

    /// <summary>
    /// Shared read loop for live and offline sources. When <paramref name="fixedLogName"/> is null the channel
    /// name is resolved per record (offline mode); <paramref name="offlineSource"/> tags events with their
    /// source file. Returns true once the reader was drained (possibly zero events).
    /// </summary>
    private async Task<bool> ProcessReader(EventLogReader reader, string? fixedLogName, string? offlineSource,
        CancellationToken cancellationToken, ReadStats? stats = null)
    {
        // Live channels are capped per log; offline files (offlineSource set) are read to the end.
        var cap = offlineSource is null ? LiveMaxEventsPerLog : int.MaxValue;
        using (reader)
        {
            EventRecord? record;
            var processed = 0;

            while ((record = reader.ReadEvent()) != null && !cancellationToken.IsCancellationRequested)
            {
                try
                {
                    var logName = fixedLogName ?? ResolveOfflineLogName(record, offlineSource);
                    lock (_recordLock)
                        ProcessEventRecord(record, logName, offlineSource);
                    processed++;
                    if (stats != null)
                    {
                        stats.Processed++;
                        stats.LastRecordId = record.RecordId;
                    }
                    if (processed >= cap)
                        break;
                }
                catch
                {
                    // Skip records we can't process (counted for offline files).
                    if (stats != null)
                        stats.Skipped++;
                }
                finally
                {
                    record.Dispose();
                }

                await Task.Yield(); // Allow cancellation
            }

            return true;
        }
    }

    private static string ResolveOfflineLogName(EventRecord record, string? filePath)
    {
        string? channel = null;
        try
        {
            channel = record.LogName;
        }
        catch
        {
            // Some records do not expose a channel; fall back to the file name.
        }

        if (!string.IsNullOrWhiteSpace(channel))
            return channel!;

        return DeriveLogNameFromEvtxPath(filePath);
    }

    /// <summary>
    /// Derives a channel name from an exported <c>.evtx</c> file name. Exported operational channels encode
    /// the <c>/</c> separator as <c>%4</c> (e.g. <c>Microsoft-Windows-PowerShell%4Operational.evtx</c>).
    /// </summary>
    internal static string DeriveLogNameFromEvtxPath(string? filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath))
            return "OfflineEvtx";

        var name = Path.GetFileNameWithoutExtension(filePath);
        if (string.IsNullOrEmpty(name))
            return "OfflineEvtx";

        return name.Replace("%4", "/");
    }

    private void ProcessEventRecord(EventRecord record, string logName, string? offlineSource = null)
    {
        var timestamp = record.TimeCreated?.ToUniversalTime() ?? DateTime.UtcNow;
        var eventId = record.Id;
        var level = ResolveLevelName(record);
        var source = record.ProviderName ?? "Unknown";

        // Map common event IDs to categories and actions
        var (category, action) = MapEventToCategoryAction(eventId, logName);

        var evidence = new List<EvidenceRef>
        {
            offlineSource != null
                // Point at the source .evtx file (rooted) so the export can bundle it into raw/; the specific
                // record is identified by the RecordId field below.
                ? new EvidenceRef("EvtxFile", offlineSource, null, timestamp)
                : new EvidenceRef("EventLog", $"{logName}:{record.RecordId}", null, timestamp)
        };

        var fields = new Dictionary<string, object>
        {
            ["EventId"] = eventId,
            ["Level"] = level,
            ["Source"] = source,
            ["LogName"] = logName,
            ["RecordId"] = record.RecordId ?? 0,
            ["MachineName"] = record.MachineName ?? Environment.MachineName
        };
        if (offlineSource != null)
        {
            fields["Mode"] = "Offline";
            fields["OfflineSource"] = offlineSource;
        }

        // Extract process information from event properties
        ProcessKey? processKey = null;
        UserKey? userKey = null;

        if (record.Properties != null)
        {
            var limit = Math.Min(record.Properties.Count, MaxPropertyFields);
            for (var i = 0; i < limit; i++)
            {
                var prop = record.Properties[i];
                var propValue = prop.Value?.ToString() ?? string.Empty;
                fields[$"Property_{i}"] = propValue;

                if (userKey is null && propValue.StartsWith("S-1-", StringComparison.OrdinalIgnoreCase))
                {
                    userKey = TryCreateUserKey(propValue);
                }
            }
        }

        TryExtractFromXml(record, timestamp, fields, ref processKey, ref userKey);

        // Special handling for Security log Event ID 4688 (Process Creation)
        if (logName == "Security" && eventId == 4688)
        {
            category = "Process";
            action = "Start";
            // Would extract ProcessKey from event data
        }

        var activityEvent = new ActivityEvent
        {
            Category = category,
            Action = action,
            Timestamp = timestamp,
            Evidence = evidence,
            SubjectProcess = processKey,
            SubjectUser = userKey,
            Summary = $"{logName} Event {eventId}: {level} from {source}",
            Fields = fields,
            Confidence = logName == "Security" ? "High" : "Medium"
        };

        EventProduced?.Invoke(this, activityEvent);

        if (category == "Process" && action == "Stop")
        {
            if (processKey.HasValue)
            {
                RemoveProcessCreateTime(processKey.Value.ProcessId);
            }
            else if ((TryGetField(fields, "ProcessId", out var pidValue) ||
                      TryGetField(fields, "ProcessID", out pidValue) ||
                      TryGetField(fields, "NewProcessId", out pidValue)) &&
                     TryParsePid(pidValue, out var pid))
            {
                RemoveProcessCreateTime(pid);
            }
        }
    }

    /// <summary>
    /// Fields the provider sets from the record's System section. Event payloads are attacker-influenced, so a
    /// payload value with one of these names must not replace them (it could re-route an event to another
    /// channel or EventID, or collide a RecordId); it is kept under an <c>EventData_</c> prefix instead.
    /// </summary>
    private static readonly HashSet<string> ReservedFieldNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "EventId", "Level", "Source", "LogName", "RecordId", "MachineName", "Mode", "OfflineSource", "ExecutionProcessId"
    };

    internal static string EventDataFieldName(string name) =>
        ReservedFieldNames.Contains(name) || name.StartsWith("Property_", StringComparison.OrdinalIgnoreCase)
            ? "EventData_" + name
            : name;

    /// <summary>
    /// The record's level name. <see cref="EventRecord.LevelDisplayName"/> needs the event provider's metadata on
    /// this machine and throws when it is missing, which is normal for offline evidence (e.g. a Sysmon .evtx read
    /// on a workstation without Sysmon); fall back to the standard level names so the record is still kept.
    /// </summary>
    private static string ResolveLevelName(EventRecord record)
    {
        try
        {
            var displayName = record.LevelDisplayName;
            if (!string.IsNullOrWhiteSpace(displayName))
                return displayName;
        }
        catch (EventLogException)
        {
            // Provider metadata not installed here.
        }

        return StandardLevelName(record.Level);
    }

    /// <summary>Windows standard event levels (winmeta.xml).</summary>
    internal static string StandardLevelName(byte? level) => level switch
    {
        null => "Unknown",
        0 => "Information", // LogAlways; Event Viewer shows it as Information
        1 => "Critical",
        2 => "Error",
        3 => "Warning",
        4 => "Information",
        5 => "Verbose",
        _ => level.Value.ToString(System.Globalization.CultureInfo.InvariantCulture)
    };

    private static (string category, string action) MapEventToCategoryAction(int eventId, string logName)
    {
        return logName switch
        {
            "Security" => eventId switch
            {
                4624 => ("Logon", "Start"),
                4625 => ("Logon", "Failed"),
                4634 => ("Logon", "Stop"),
                4648 => ("Logon", "Start"),
                4672 => ("Logon", "Start"),
                4688 => ("Process", "Start"),
                4689 => ("Process", "Stop"),
                // 4697 service install / 4698–4701 scheduled-task audit: avoid mislabeling as service runtime Start/Stop.
                4697 => ("Service", "Query"),
                4698 or 4699 or 4700 or 4701 => ("ScheduledTask", "Query"),
                _ => ("Security", "Query")
            },
            "System" => eventId switch
            {
                6005 => ("System", "Start"),
                6006 => ("System", "Stop"),
                6008 => ("System", "Stop"),
                6009 => ("System", "Start"),
                1074 => ("System", "Stop"),
                _ => ("System", "Query")
            },
            "Application" => ("Application", "Query"),
            LogPowerShellOperational => eventId switch
            {
                4103 => ("PowerShell", "Module"),
                4104 => ("PowerShell", "ScriptBlock"),
                _ => ("PowerShell", "Query")
            },
            LogWmiActivityOperational => ("WMI", "Query"),
            LogTaskSchedulerOperational => eventId switch
            {
                106 or 129 => ("ScheduledTask", "Register"),
                140 => ("ScheduledTask", "Modify"),
                141 or 102 => ("ScheduledTask", "Delete"),
                200 => ("ScheduledTask", "Start"),
                201 => ("ScheduledTask", "Stop"),
                _ => ("ScheduledTask", "Query")
            },
            LogDefenderOperational => eventId switch
            {
                1116 or 1118 => ("Antimalware", "Detection"),
                1117 => ("Antimalware", "Action"),
                5007 => ("Antimalware", "ConfigChange"),
                _ => ("Antimalware", "Query")
            },
            LogSysmonOperationalPrimary or LogSysmonOperationalLegacy => eventId switch
            {
                1 => ("Process", "Start"),
                5 => ("Process", "Stop"),
                3 => ("Network", "Query"),
                7 => ("Image", "Load"),
                11 => ("File", "Create"),
                22 => ("DNS", "Query"),
                23 => ("File", "Delete"),
                _ => ("Sysmon", "Query")
            },
            _ => ("Log", "Query")
        };
    }

    internal static (string Category, string Action) MapEventToCategoryActionForTest(int eventId, string logName) =>
        MapEventToCategoryAction(eventId, logName);

    private void TryExtractFromXml(EventRecord record, DateTime timestamp, Dictionary<string, object> fields,
        ref ProcessKey? processKey, ref UserKey? userKey)
    {
        try
        {
            var xml = record.ToXml();
            var doc = XDocument.Parse(xml);
            // Event XML lives in the http://schemas.microsoft.com/win/2004/08/events/event namespace; element
            // lookups must be namespace-qualified or they silently match nothing.
            var ns = doc.Root?.Name.Namespace ?? XNamespace.None;

            var execution = doc.Descendants(ns + "Execution").FirstOrDefault();
            var executionPid = execution?.Attribute("ProcessID")?.Value;
            uint? execPidValue = null;
            if (TryParseUInt(executionPid, out var execPid))
            {
                execPidValue = execPid;
                fields["ExecutionProcessId"] = execPid;
            }

            foreach (var data in doc.Descendants(ns + "EventData").Elements(ns + "Data"))
            {
                var name = data.Attribute("Name")?.Value;
                var value = data.Value ?? string.Empty;

                if (string.IsNullOrWhiteSpace(name))
                    fields[$"EventData_{fields.Count}"] = value;
                else
                    fields[EventDataFieldName(name)] = value;
            }

            // Some events (e.g. Security 1102 log cleared) carry their payload in a provider-specific UserData
            // element instead; keep its leaf values under their element names without overwriting anything.
            foreach (var leaf in doc.Descendants(ns + "UserData").Descendants().Where(e => !e.HasElements))
            {
                var name = leaf.Name.LocalName;
                if (!fields.ContainsKey(name))
                    fields[name] = leaf.Value ?? string.Empty;
            }

            if (processKey is null)
            {
                if (TryGetField(fields, "NewProcessId", out var pidValue) && TryParsePid(pidValue, out var pid))
                {
                    processKey = ResolveProcessKey(pid, timestamp, fields);
                }
                else if ((TryGetField(fields, "ProcessId", out pidValue) ||
                          TryGetField(fields, "ProcessID", out pidValue)) &&
                         TryParsePid(pidValue, out pid))
                {
                    processKey = ResolveProcessKey(pid, timestamp, fields);
                }
                else if (execPidValue.HasValue)
                {
                    processKey = ResolveProcessKey(execPidValue.Value, timestamp, fields);
                }
            }

            if (userKey is null)
            {
                // LogonGuid is a GUID, not an "S-1-..." SID, so it could never satisfy TryGetSid — drop it.
                var sid = TryGetSid(fields, "SubjectUserSid")
                          ?? TryGetSid(fields, "TargetUserSid");
                if (!string.IsNullOrWhiteSpace(sid))
                    userKey = TryCreateUserKey(sid);
            }
        }
        catch
        {
            // Ignore XML parsing errors
        }
    }

    private ProcessKey ResolveProcessKey(uint pid, DateTime eventTimestamp, Dictionary<string, object> fields)
    {
        var createTime = TryGetProcessCreateTime(fields);
        if (createTime.HasValue)
        {
            CacheProcessCreateTime(pid, createTime.Value, eventTimestamp, false, IsLongLivedProcess(fields));
            return KeyGenerator.GenerateProcessKey(_bootId, pid, createTime.Value);
        }

        var cached = GetCachedProcessCreateTime(pid, eventTimestamp);
        if (cached.HasValue)
            return KeyGenerator.GenerateProcessKey(_bootId, pid, cached.Value);

        CacheProcessCreateTime(pid, eventTimestamp, eventTimestamp, true, IsLongLivedProcess(fields));
        return KeyGenerator.GenerateProcessKey(_bootId, pid, eventTimestamp);
    }

    private DateTime? GetCachedProcessCreateTime(uint pid, DateTime eventTimestamp)
    {
        lock (_processCreateLock)
        {
            if (_processCreateTimes.TryGetValue(pid, out var cached))
            {
                var ttl = cached.IsLongLived
                    ? _longLivedTtl
                    : cached.IsProvisional ? _provisionalTtl : _authoritativeTtl;
                if (eventTimestamp - cached.LastSeenUtc > ttl)
                {
                    _processCreateTimes.Remove(pid);
                    return null;
                }

                _processCreateTimes[pid] = (cached.CreateTime, eventTimestamp, cached.IsProvisional, cached.IsLongLived);
                return cached.CreateTime;
            }
        }

        return null;
    }

    private void CacheProcessCreateTime(uint pid, DateTime createTime, DateTime eventTimestamp, bool isProvisional, bool isLongLived)
    {
        lock (_processCreateLock)
        {
            _processCreateTimes[pid] = (createTime, eventTimestamp, isProvisional, isLongLived);
            EnforceCacheLimit();
        }
    }

    private void RemoveProcessCreateTime(uint pid)
    {
        lock (_processCreateLock)
        {
            _processCreateTimes.Remove(pid);
        }
    }

    private void EnforceCacheLimit()
    {
        if (_maxEntries <= 0 || _processCreateTimes.Count <= _maxEntries)
            return;

        var removeCount = _processCreateTimes.Count - _maxEntries;
        foreach (var entry in _processCreateTimes.OrderBy(kvp => kvp.Value.LastSeenUtc).Take(removeCount).ToList())
        {
            _processCreateTimes.Remove(entry.Key);
        }
    }

    private bool IsLongLivedProcess(Dictionary<string, object> fields)
    {
        if (_longLivedProcesses.Count == 0)
            return false;

        if (TryGetField(fields, "ProcessName", out var processName) ||
            TryGetField(fields, "ImageName", out processName))
        {
            var name = Path.GetFileName(processName);
            return _longLivedProcesses.Contains(name);
        }

        return false;
    }

    public ProcessCreateCacheStats GetProcessCreateCacheStats()
    {
        lock (_processCreateLock)
        {
            var total = _processCreateTimes.Count;
            var provisional = _processCreateTimes.Count(kvp => kvp.Value.IsProvisional);
            var longLived = _processCreateTimes.Count(kvp => kvp.Value.IsLongLived);
            return new ProcessCreateCacheStats
            {
                ProviderName = Name,
                TotalEntries = total,
                ProvisionalEntries = provisional,
                LongLivedEntries = longLived,
                MaxEntries = _maxEntries,
                ProvisionalTtl = _provisionalTtl,
                AuthoritativeTtl = _authoritativeTtl,
                LongLivedTtl = _longLivedTtl
            };
        }
    }

    internal ProcessKey ResolveProcessKeyForTest(uint pid, DateTime eventTimestamp, Dictionary<string, object> fields)
    {
        return ResolveProcessKey(pid, eventTimestamp, fields);
    }

    internal void ClearProcessCreateCacheForTest()
    {
        lock (_processCreateLock)
        {
            _processCreateTimes.Clear();
        }
    }

    private static DateTime? TryGetProcessCreateTime(Dictionary<string, object> fields)
    {
        var keys = new[]
        {
            "CreationUtcTime",
            "ProcessStartTime",
            "ProcessStartTimeUtc",
            "ProcessCreationTime",
            "StartTime",
            "CreateTime"
        };

        foreach (var key in keys)
        {
            if (TryGetField(fields, key, out var value))
            {
                var parsed = TryParseTimestamp(value);
                if (parsed.HasValue)
                    return parsed.Value;
            }
        }

        return null;
    }

    private static DateTime? TryParseTimestamp(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;

        if (long.TryParse(value, out var numeric))
        {
            if (numeric > 116444736000000000L)
                return TimeNormalizer.FromFileTime((ulong)numeric);

            if (numeric >= 1000000000000L && numeric <= 32503680000000L)
                return TimeNormalizer.FromUnixTimeMilliseconds(numeric);

            if (numeric >= 1000000000L && numeric <= 32503680000L)
                return TimeNormalizer.FromUnixTimeSeconds(numeric);
        }

        if (DateTime.TryParse(value, CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsed))
            return TimeNormalizer.NormalizeToUtc(parsed);

        return null;
    }

    private static bool TryGetField(Dictionary<string, object> fields, string name, out string value)
    {
        if (fields.TryGetValue(name, out var raw) && raw != null)
        {
            value = raw.ToString() ?? string.Empty;
            return true;
        }

        value = string.Empty;
        return false;
    }

    private static string? TryGetSid(Dictionary<string, object> fields, string name)
    {
        if (TryGetField(fields, name, out var value) && value.StartsWith("S-1-", StringComparison.OrdinalIgnoreCase))
            return value;
        return null;
    }

    private static bool TryParseUInt(string? value, out uint result)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            result = 0;
            return false;
        }

        return uint.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out result);
    }

    private static bool TryParsePid(string value, out uint result)
    {
        result = 0;
        if (string.IsNullOrWhiteSpace(value))
            return false;

        var trimmed = value.Trim();
        if (trimmed.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
        {
            return uint.TryParse(trimmed[2..], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out result);
        }

        return uint.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out result);
    }

    private static UserKey? TryCreateUserKey(string sid)
    {
        try
        {
            return KeyGenerator.GenerateUserKey(sid);
        }
        catch
        {
            return null;
        }
    }

}

/// <summary>How much of one live event log channel was read.</summary>
/// <param name="Channel">Channel name.</param>
/// <param name="RecordsRead">Records emitted (the newest ones, up to the per-channel cap).</param>
/// <param name="RecordsInLog">Records the channel held at read time; null when the count was unavailable.</param>
/// <param name="Truncated">True when records exist that were not read (older than the cap, or cut off by a stop).</param>
/// <param name="Completed">False when reading was stopped before the end of the channel's window.</param>
/// <param name="Error">Why the channel could not be read completely (access denied, unreadable, core channel missing); null when it was read.</param>
/// <param name="RecordsSkipped">Records in the window that could not be decoded (not in the snapshot).</param>
/// <param name="Core">Security, System or Application, which every Windows host has.</param>
/// <param name="NotFound">The channel (or, for optional channels, every alternative name) is not installed.</param>
public sealed record LiveChannelRead(string Channel, long RecordsRead, long? RecordsInLog, bool Truncated,
    bool Completed = true, string? Error = null, long RecordsSkipped = 0, bool Core = false, bool NotFound = false)
{
    /// <summary>False when events of this channel that should be in the snapshot are missing (cap aside).</summary>
    public bool IsComplete => Completed && RecordsSkipped == 0 && (Error is null || NotFound && !Core);
}
