using System.Collections.Concurrent;
using System.Diagnostics.Eventing.Reader;
using System.Globalization;
using WinDFIR.Core;

namespace WinDFIR.Providers;

/// <summary>State of one live channel subscription, for the status bar and the export manifest.</summary>
public sealed record LiveSubscriptionStatus(string Channel, long RecordsReceived, long RecordsFailed, string? Error);

/// <summary>
/// Live subscriptions: after a live channel is read, new records written to it are delivered as they arrive, so
/// Sigma and the timeline see activity that happens during the session. The subscription starts after a bookmark of
/// the last record the read processed (or at the start of a channel that was empty), so no record is read twice or
/// missed in between; when that is not possible, the gap is reported as a collection warning.
/// </summary>
/// <remarks>
/// A subscription query cannot filter on EventRecordID: Windows accepts such a query and then delivers nothing
/// (seen on Windows 11). A bookmark is the supported way to resume, so the last record is looked up again to get one.
/// </remarks>
public partial class EventLogProvider
{
    /// <summary>
    /// When true, each live channel that was read successfully stays subscribed until <see cref="StopAsync"/>.
    /// Off by default so a headless host that waits for <see cref="LiveReadCompletion"/> keeps a definite end.
    /// </summary>
    public bool SubscribeToNewRecords { get; init; }

    /// <summary>Serialises record processing between the read loop and subscription callbacks.</summary>
    private readonly object _recordLock = new();
    private readonly List<EventLogWatcher> _subscriptions = new();
    private readonly ConcurrentDictionary<string, SubscriptionState> _subscriptionStates = new(StringComparer.OrdinalIgnoreCase);

    public IReadOnlyList<LiveSubscriptionStatus> LiveSubscriptions =>
        _subscriptionStates.Values.Select(s => s.ToStatus()).OrderBy(s => s.Channel, StringComparer.OrdinalIgnoreCase).ToList();

    /// <summary>XPath selecting one record; queries (unlike subscriptions) do filter on EventRecordID.</summary>
    internal static string BuildRecordQuery(long recordId) =>
        string.Create(CultureInfo.InvariantCulture, $"*[System[EventRecordID={recordId}]]");

    /// <summary>Bookmark of a record, or null when it is gone (the channel was cleared or wrapped since the read).</summary>
    private static EventBookmark? ReadBookmark(string logName, long recordId)
    {
        using var reader = new EventLogReader(new EventLogQuery(logName, PathType.LogName, BuildRecordQuery(recordId)));
        using var record = reader.ReadEvent();
        return record?.Bookmark;
    }

    /// <param name="lastRecordId">The last record the read processed; null when it processed none.</param>
    /// <param name="channelWasEmpty">The read saw no records at all: every record in the channel now is new.</param>
    private void Subscribe(string logName, long? lastRecordId, bool channelWasEmpty, CancellationToken cancellationToken)
    {
        if (!SubscribeToNewRecords || cancellationToken.IsCancellationRequested)
            return;

        var state = new SubscriptionState(logName);
        _subscriptionStates[logName] = state;
        EventLogWatcher? watcher = null;
        try
        {
            watcher = CreateWatcher(logName, lastRecordId, channelWasEmpty, state);
            watcher.EventRecordWritten += (_, args) => OnSubscribedRecord(state, args);
            lock (_subscriptions)
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    watcher.Dispose();
                    return;
                }
                watcher.Enabled = true;
                _subscriptions.Add(watcher);
            }
        }
        catch (Exception ex) when (ex is EventLogException or UnauthorizedAccessException or InvalidOperationException)
        {
            watcher?.Dispose();
            state.Fail(ex.Message);
            CollectionWarnings.Add($"EventLog: cannot watch {logName} for new records — {ex.Message}");
        }
    }

    /// <summary>
    /// After the bookmark, records written since the read are delivered too. An empty channel is read from its start
    /// instead, which is the same thing. Without either (the last record is gone) only records written from now on
    /// are delivered, so the possible gap is reported.
    /// </summary>
    private static EventLogWatcher CreateWatcher(string logName, long? lastRecordId, bool channelWasEmpty, SubscriptionState state)
    {
        var query = new EventLogQuery(logName, PathType.LogName, "*");
        if (lastRecordId is null && channelWasEmpty)
            return new EventLogWatcher(query, bookmark: null, readExistingEvents: true);
        var bookmark = lastRecordId is long id ? ReadBookmark(logName, id) : null;
        if (bookmark is null)
            state.Warn("the last record read is gone (the channel was cleared or wrapped); records written between the read "
                       + "and the subscription may be missing");
        return new EventLogWatcher(query, bookmark, readExistingEvents: false);
    }

    private void OnSubscribedRecord(SubscriptionState state, EventRecordWrittenEventArgs args)
    {
        if (args.EventException is { } error)
        {
            state.RecordFailed(error.Message);
            state.Warn("the subscription reported an error (" + error.Message + "); new records may not arrive");
            return;
        }
        using var record = args.EventRecord;
        if (record is null)
            return;
        // Runs on a thread-pool thread: anything escaping here would end the process, so every failure is counted.
        try
        {
            lock (_recordLock)
                ProcessEventRecord(record, state.Channel);
            state.RecordReceived();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            state.RecordFailed(ex.Message);
        }
    }

    private void StopSubscriptions()
    {
        lock (_subscriptions)
        {
            foreach (var watcher in _subscriptions)
            {
                try
                {
                    watcher.Enabled = false;
                }
                catch (EventLogException)
                {
                    // Already detached (the channel was cleared or removed); disposing below still frees it.
                }
                watcher.Dispose();
            }
            _subscriptions.Clear();
        }
    }

    private sealed class SubscriptionState
    {
        private long _received;
        private long _failed;
        private string? _error;
        private int _warned;

        public SubscriptionState(string channel) => Channel = channel;

        public string Channel { get; }

        public void RecordReceived() => Interlocked.Increment(ref _received);

        public void RecordFailed(string message)
        {
            Interlocked.Increment(ref _failed);
            Volatile.Write(ref _error, message);
        }

        public void Fail(string message) => Volatile.Write(ref _error, message);

        /// <summary>Records the problem and tells the analyst once per channel, not only in the export manifest.</summary>
        public void Warn(string message)
        {
            Fail(message);
            if (Interlocked.Exchange(ref _warned, 1) == 0)
                CollectionWarnings.Add($"EventLog: live subscription to {Channel}: {message}.");
        }

        public LiveSubscriptionStatus ToStatus() =>
            new(Channel, Interlocked.Read(ref _received), Interlocked.Read(ref _failed), Volatile.Read(ref _error));
    }
}
