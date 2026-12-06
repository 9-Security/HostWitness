using System.Collections.Concurrent;

namespace WinDFIR.Core;

/// <summary>
/// Thread-safe collection of file-lock or access warnings from providers.
/// UI can snapshot and clear to show "Warnings: ..." and avoid duplicate spam.
/// Used to fully address LIMITATIONS §1 (file locking visibility).
/// Bounded: messages often carry host-controlled file names, so a host seeded with many bad files must not grow
/// this without limit or flood the console/manifest. Messages are sanitized and length-capped on entry.
/// </summary>
public static class CollectionWarnings
{
    /// <summary>Most messages kept between snapshots; further ones are only counted.</summary>
    public const int MaxMessages = 500;

    /// <summary>Longest message kept (characters).</summary>
    public const int MaxMessageLength = 500;

    private static readonly ConcurrentQueue<string> _messages = new();
    private static int _count;
    private static int _suppressed;

    /// <summary>Add a warning (e.g. "BrowserHistory: file locked").</summary>
    public static void Add(string message)
    {
        if (string.IsNullOrWhiteSpace(message)) return;
        if (Interlocked.Increment(ref _count) > MaxMessages)
        {
            Interlocked.Increment(ref _suppressed);
            return;
        }
        _messages.Enqueue(TextSanitizer.ForDisplay(message.Trim(), MaxMessageLength));
    }

    /// <summary>
    /// Take a snapshot of current messages and clear the queue. Returns empty if none. When messages were dropped
    /// over <see cref="MaxMessages"/>, a final line says how many.
    /// </summary>
    public static string[] SnapshotAndClear()
    {
        var list = new List<string>(Drain(out var suppressed));
        if (suppressed > 0)
            list.Add(OverflowLine(suppressed));
        return list.ToArray();
    }

    /// <summary>
    /// Takes the current messages and clears the queue, reporting separately how many were dropped over
    /// <see cref="MaxMessages"/> (instead of as a final text line), for callers that keep their own count.
    /// </summary>
    public static string[] Drain(out int suppressed)
    {
        var list = new List<string>();
        while (_messages.TryDequeue(out var msg))
            list.Add(msg);
        suppressed = Interlocked.Exchange(ref _suppressed, 0);
        Interlocked.Exchange(ref _count, 0);
        return list.ToArray();
    }

    /// <summary>The line that stands for <paramref name="count"/> warnings that were not kept.</summary>
    public static string OverflowLine(long count) => $"… {count:N0} more warning(s) not kept (limit {MaxMessages}).";
}
