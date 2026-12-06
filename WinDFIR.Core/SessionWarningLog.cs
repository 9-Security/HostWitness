namespace WinDFIR.Core;

/// <summary>
/// Collection warnings kept for a whole interactive session, so an export can record them after the status bar has
/// already drained <see cref="CollectionWarnings"/>. Bounded like it: repeated messages are kept once, and past
/// <see cref="CollectionWarnings.MaxMessages"/> distinct messages the rest are only counted, each distinct message
/// once (a warning repeated on every status tick is not counted again). Past <see cref="MaxOverflowTracked"/>
/// distinct uncounted messages, repeats can no longer be told apart and every further one is counted.
/// </summary>
public sealed class SessionWarningLog
{
    /// <summary>Most distinct messages remembered (not kept) once the log is full, to count each only once.</summary>
    public const int MaxOverflowTracked = 10_000;

    private readonly object _lock = new();
    private readonly List<string> _messages = new();
    private readonly HashSet<string> _seen = new(StringComparer.Ordinal);
    private readonly HashSet<string> _overflowSeen = new(StringComparer.Ordinal);
    private long _notKept;

    /// <param name="messages">Warnings to keep.</param>
    /// <param name="droppedUpstream">
    /// Warnings the source already dropped without their text (see <see cref="CollectionWarnings.Drain"/>); they are
    /// counted as not kept.
    /// </param>
    public void AddRange(IEnumerable<string> messages, long droppedUpstream = 0)
    {
        ArgumentNullException.ThrowIfNull(messages);
        ArgumentOutOfRangeException.ThrowIfNegative(droppedUpstream);
        lock (_lock)
        {
            _notKept += droppedUpstream;
            foreach (var message in messages)
            {
                if (string.IsNullOrWhiteSpace(message) || _seen.Contains(message) || _overflowSeen.Contains(message))
                    continue;
                if (_messages.Count >= CollectionWarnings.MaxMessages)
                {
                    if (_overflowSeen.Count < MaxOverflowTracked)
                        _overflowSeen.Add(message);
                    _notKept++;
                    continue;
                }
                _seen.Add(message);
                _messages.Add(message);
            }
        }
    }

    /// <summary>The kept messages, plus a final line counting any that were not kept.</summary>
    public IReadOnlyList<string> Snapshot()
    {
        lock (_lock)
        {
            var copy = new List<string>(_messages);
            if (_notKept > 0)
                copy.Add(CollectionWarnings.OverflowLine(_notKept));
            return copy;
        }
    }
}
