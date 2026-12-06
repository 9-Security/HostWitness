using WinDFIR.Core.Entities;

namespace WinDFIR.Core.Index;

/// <summary>An event with the index's insertion id (ids grow in insertion order).</summary>
public readonly record struct IndexEntry(long Id, ActivityEvent Event);

/// <summary>
/// Lets a view follow an append-only index without re-reading it: new events since a cursor, plus enough to
/// notice the two ways events disappear — eviction of the oldest (count grows) and <c>Clear</c> (generation changes).
/// </summary>
public interface IActivityIndexChangeFeed : IVersionedActivityIndex
{
    /// <summary>Changes when the index is cleared; a view must then re-read everything.</summary>
    long Generation { get; }

    /// <summary>Events evicted so far in this generation (only ever grows within a generation).</summary>
    long EvictedEvents { get; }

    /// <summary>Events still in the index with an id greater than <paramref name="afterId"/>, oldest first.</summary>
    IReadOnlyList<IndexEntry> GetEntriesAfter(long afterId);

    /// <summary>Whether the event with this id is still in the index (not evicted or cleared).</summary>
    bool IsActive(long id);
}
