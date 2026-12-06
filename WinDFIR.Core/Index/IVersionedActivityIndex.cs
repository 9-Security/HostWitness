namespace WinDFIR.Core.Index;

/// <summary>
/// An index that can say whether its contents changed: <see cref="Version"/> differs after any add, eviction or
/// clear. Views use it to skip re-reading an index that has not changed (read the version before reading events:
/// a change during the read then shows as a newer version next time).
/// </summary>
public interface IVersionedActivityIndex
{
    long Version { get; }
}
