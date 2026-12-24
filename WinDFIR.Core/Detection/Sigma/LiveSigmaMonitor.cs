using System.Threading.Channels;
using WinDFIR.Core.Detection.Hunts;
using WinDFIR.Core.Entities;

namespace WinDFIR.Core.Detection.Sigma;

/// <summary>Counters of a <see cref="LiveSigmaMonitor"/>, read for the status bar and the export manifest.</summary>
public sealed record LiveSigmaStats(
    bool RulesLoaded,
    int EventLogRules,
    int ProcessRules,
    int ProcessRulesSkipped,
    long EventsScanned,
    long EventsDropped,
    long Detections,
    long RegexTimeouts,
    long EventsFailed,
    string? Error,
    string? LastEventError = null)
{
    /// <summary>The worker ended: nothing posted from now on is scanned. <see cref="Error"/> says why.</summary>
    public bool Stopped => Error is not null;
}

/// <summary>
/// Runs Sigma on events as they arrive in a live session: event-log records with every loaded rule, and live
/// process starts with the process-creation rules <see cref="LiveProcessSigma"/> can evaluate. Events are queued
/// and scanned on one worker; a full queue drops events and counts them. Detections are raised through
/// <see cref="DetectionsFound"/> and are never scanned again.
/// </summary>
/// <remarks>
/// A scan runs outside <c>_lock</c> (under <c>_scanLock</c>), so reading <see cref="Stats"/> or calling
/// <see cref="MarkReported"/> from the UI thread never waits for a slow regex on a crafted value.
/// </remarks>
public sealed class LiveSigmaMonitor : IDisposable
{
    public const int DefaultQueueCapacity = 100_000;

    /// <summary>Manifest key under which the live monitor's counters are recorded in an export.</summary>
    public const string ManifestKey = "liveSigma";

    private readonly object _lock = new();
    private readonly object _scanLock = new();
    private readonly HashSet<string> _seen = new(StringComparer.OrdinalIgnoreCase);
    private readonly Channel<ActivityEvent> _queue;
    private readonly CancellationTokenSource _stop = new();
    private SigmaScanner? _eventLogScanner;
    private SigmaScanner? _processScanner;
    private int _processRulesSkipped;
    private long _scanned;
    private long _dropped;
    private long _detections;
    private long _regexTimeouts;
    private long _failed;
    private string? _lastFailure;
    private string? _error;
    private Task? _worker;

    public LiveSigmaMonitor(int queueCapacity = DefaultQueueCapacity)
    {
        // With DropWrite, TryWrite still returns true for a dropped item: only the callback sees the drop.
        _queue = Channel.CreateBounded<ActivityEvent>(new BoundedChannelOptions(queueCapacity)
        {
            FullMode = BoundedChannelFullMode.DropWrite,
            SingleReader = true
        }, _ => Interlocked.Increment(ref _dropped));
    }

    /// <summary>Raised on the worker thread with the detections found in one event.</summary>
    public event Action<IReadOnlyList<ActivityEvent>>? DetectionsFound;

    /// <summary>Loads the rules on the worker, then scans queued events; events posted before that wait in the queue.</summary>
    public void Start(Func<SigmaRuleSet> loadRules)
    {
        if (_worker is not null)
            throw new InvalidOperationException("The monitor is already running.");
        _worker = Task.Run(() => RunAsync(loadRules, _stop.Token));
    }

    /// <summary>Queues an event for scanning. Detections and events of other kinds are ignored cheaply.</summary>
    public void Post(ActivityEvent e)
    {
        if (DetectionEvents.IsDetection(e) || !IsScannable(e))
            return;
        if (!_queue.Writer.TryWrite(e))
            Interlocked.Increment(ref _dropped); // the queue was completed (shutting down)
    }

    public LiveSigmaStats Stats
    {
        get
        {
            lock (_lock)
            {
                return new LiveSigmaStats(_eventLogScanner is not null, _eventLogScanner?.RuleSet.Rules.Count ?? 0,
                    _processScanner?.RuleSet.Rules.Count ?? 0, _processRulesSkipped, Interlocked.Read(ref _scanned),
                    Interlocked.Read(ref _dropped), Interlocked.Read(ref _detections), Interlocked.Read(ref _regexTimeouts),
                    _failed, _error, _lastFailure);
            }
        }
    }

    /// <summary>Sets the rules directly (tests, or a host that loaded them already).</summary>
    public void UseRules(SigmaRuleSet ruleSet)
    {
        var (usable, skipped) = LiveProcessSigma.Partition(ruleSet);
        var eventLog = new SigmaScanner(ruleSet);
        var process = LiveProcessSigma.CreateScanner(usable);
        lock (_lock)
        {
            _eventLogScanner = eventLog;
            _processScanner = process;
            _processRulesSkipped = skipped.Count;
        }
    }

    /// <summary>Scans one event now and returns its new detections (already-reported matches are left out).</summary>
    public IReadOnlyList<ActivityEvent> Inspect(ActivityEvent e)
    {
        SigmaScanner? eventLogScanner, processScanner;
        lock (_lock)
        {
            eventLogScanner = _eventLogScanner;
            processScanner = _processScanner;
        }
        if (eventLogScanner is null || processScanner is null || DetectionEvents.IsDetection(e))
            return Array.Empty<ActivityEvent>();

        var processView = LiveProcessSigma.ToSigmaEvent(e);
        var scanner = processView is null ? eventLogScanner : processScanner;
        SigmaScanResult result;
        lock (_scanLock)
            result = scanner.Scan(new[] { processView ?? e });
        Interlocked.Add(ref _scanned, result.EventsScanned);
        Interlocked.Add(ref _regexTimeouts, result.RegexTimeouts);

        var found = new List<ActivityEvent>();
        lock (_lock)
        {
            foreach (var detection in result.Detections)
            {
                if (_seen.Add(SigmaScanner.DetectionKey(detection)))
                    found.Add(detection);
            }
        }
        if (processView is not null)
        {
            foreach (var detection in found)
                HuntFields.SetSource(detection.Fields, e); // locates the original start event, not the presented copy
        }
        Interlocked.Add(ref _detections, found.Count);
        return found;
    }

    /// <summary>Marks matches already in the index (an earlier scan) as reported, so they are not raised again.</summary>
    public void MarkReported(IEnumerable<ActivityEvent> detections)
    {
        lock (_lock)
        {
            foreach (var detection in detections.Where(SigmaScanner.IsDetection))
                _seen.Add(SigmaScanner.DetectionKey(detection));
        }
    }

    private async Task RunAsync(Func<SigmaRuleSet> loadRules, CancellationToken token)
    {
        try
        {
            UseRules(loadRules());
            await foreach (var e in _queue.Reader.ReadAllAsync(token))
                ScanQueued(e);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            lock (_lock)
                _error = ex.Message;
            CollectionWarnings.Add("Live Sigma detection stopped: " + ex.Message);
        }
    }

    /// <summary>One queued event; a failure is counted and the worker goes on, so one bad event cannot end detection.</summary>
    private void ScanQueued(ActivityEvent e)
    {
        IReadOnlyList<ActivityEvent> found;
        try
        {
            found = Inspect(e);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            RecordFailure("an event could not be scanned: " + ex.Message);
            return;
        }
        if (found.Count == 0)
            return;
        try
        {
            DetectionsFound?.Invoke(found);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            RecordFailure("detections could not be delivered: " + ex.Message);
        }
    }

    private void RecordFailure(string message)
    {
        lock (_lock)
        {
            _failed++;
            _lastFailure = message;
        }
    }

    /// <summary>Counters for the export manifest.</summary>
    public static Dictionary<string, object?> BuildManifestEntry(LiveSigmaStats stats) => new()
    {
        ["rulesLoaded"] = stats.RulesLoaded,
        ["eventLogRules"] = stats.EventLogRules,
        ["processRules"] = stats.ProcessRules,
        ["processRulesSkipped"] = stats.ProcessRulesSkipped,
        ["eventsScanned"] = stats.EventsScanned,
        ["eventsDropped"] = stats.EventsDropped,
        ["detections"] = stats.Detections,
        ["regexTimeouts"] = stats.RegexTimeouts,
        ["eventsFailed"] = stats.EventsFailed,
        ["error"] = stats.Error,
        ["lastEventError"] = stats.LastEventError
    };

    /// <summary>Event-log records (they carry a channel) and live process starts; nothing else can match.</summary>
    private static bool IsScannable(ActivityEvent e) =>
        e.Fields.ContainsKey("LogName") || LiveProcessSigma.IsLiveProcessStart(e);

    public void Dispose()
    {
        _stop.Cancel();
        _queue.Writer.TryComplete();
        try
        {
            _worker?.Wait(TimeSpan.FromSeconds(2));
        }
        catch (AggregateException)
        {
            // The worker records its own failure in Stats.Error.
        }
    }
}
