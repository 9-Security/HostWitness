namespace WinDFIR.Core.IO;

/// <summary>
/// Read-only, forward-only view of a file whose clusters are described by NTFS data runs (here: <c>$MFT</c> on a raw
/// volume), so the whole table can be streamed without holding it in memory. Reads from the volume in whole-run
/// chunks of at most <see cref="ChunkBytes"/>, which keeps every device read cluster-aligned, and stops at the
/// file's logical size.
/// </summary>
internal sealed class MftRunStream : Stream
{
    internal const int ChunkBytes = 1 << 20;

    private readonly Stream _volume;
    private readonly bool _ownsVolume;
    private readonly IReadOnlyList<(long OffsetBytes, long LengthBytes)> _runs;
    private readonly long _logicalSize;
    private readonly long _volumeStartOffsetBytes;
    private readonly byte[] _chunk = new byte[ChunkBytes];
    private int _chunkLength;
    private int _chunkPosition;
    private int _runIndex;
    private long _runConsumed;
    private long _position;

    public MftRunStream(Stream volume, IReadOnlyList<(long OffsetBytes, long LengthBytes)> runs, long logicalSize,
        long volumeStartOffsetBytes = 0, bool ownsVolume = false)
    {
        _volume = volume ?? throw new ArgumentNullException(nameof(volume));
        _runs = runs ?? throw new ArgumentNullException(nameof(runs));
        if (logicalSize < 0)
            throw new ArgumentOutOfRangeException(nameof(logicalSize));
        _logicalSize = logicalSize;
        _volumeStartOffsetBytes = volumeStartOffsetBytes;
        _ownsVolume = ownsVolume;
    }

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => _logicalSize;

    public override long Position
    {
        get => _position;
        set => throw new NotSupportedException();
    }

    public override int Read(byte[] buffer, int offset, int count)
    {
        ArgumentNullException.ThrowIfNull(buffer);
        if (offset < 0 || count < 0 || offset + count > buffer.Length)
            throw new ArgumentOutOfRangeException(nameof(count));

        var total = 0;
        while (total < count && _position < _logicalSize)
        {
            if (_chunkPosition == _chunkLength && !FillChunk())
                break;
            var take = (int)Math.Min(Math.Min(count - total, _chunkLength - _chunkPosition), _logicalSize - _position);
            Buffer.BlockCopy(_chunk, _chunkPosition, buffer, offset + total, take);
            _chunkPosition += take;
            _position += take;
            total += take;
        }
        return total;
    }

    /// <summary>Reads the next piece of the current run; false at the end of the run list.</summary>
    private bool FillChunk()
    {
        while (_runIndex < _runs.Count && _runConsumed >= _runs[_runIndex].LengthBytes)
        {
            _runIndex++;
            _runConsumed = 0;
        }
        if (_runIndex >= _runs.Count)
            return false;

        var run = _runs[_runIndex];
        var want = (int)Math.Min(ChunkBytes, run.LengthBytes - _runConsumed);
        _volume.Seek(checked(_volumeStartOffsetBytes + run.OffsetBytes + _runConsumed), SeekOrigin.Begin);
        var read = 0;
        while (read < want)
        {
            var n = _volume.Read(_chunk, read, want - read);
            if (n <= 0)
                throw new IOException($"$MFT run {_runIndex} ended early: read {_runConsumed + read:N0} of {run.LengthBytes:N0} bytes.");
            read += n;
        }
        _runConsumed += read;
        _chunkLength = read;
        _chunkPosition = 0;
        return true;
    }

    public override void Flush()
    {
    }

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing && _ownsVolume)
            _volume.Dispose();
        base.Dispose(disposing);
    }
}
