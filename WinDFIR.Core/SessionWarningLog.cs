namespace WinDFIR.Core;

/// <summary>
/// Collection warnings kept for a whole interactive session, so an export can record them after the status bar has
/// already drained <see cref="CollectionWarnings"/>. Bounded like it: repeated messages are kept once, and past
/// <see cref="CollectionWarnings.MaxMessages"/> distinct messages the rest are only counted.
/// </summary>
public sealed class SessionWarningLog
{
    private readonly object _lock = new();
    private readonly List<string> _messages = new();
    private readonly HashSet<string> _seen = new(StringComparer.Ordinal);
    private long _notKept;

    public void AddRange(IEnumerable<string> messages)
    {
        ArgumentNullException.ThrowIfNull(messages);
        lock (_lock)
        {
            foreach (var message in messages)
            {
                if (string.IsNullOrWhiteSpace(message) || _seen.Contains(message))
                    continue;
                if (_messages.Count >= CollectionWarnings.MaxMessages)
                {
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
                copy.Add($"… {_notKept:N0} more warning(s) not kept (limit {CollectionWarnings.MaxMessages}).");
            return copy;
        }
    }
}
