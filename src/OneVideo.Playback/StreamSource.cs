using System.Diagnostics;
using RecursiveAI.OneMedia;

namespace RecursiveAI.OneVideo.Playback;

/// <summary>
/// A seekable stream as the source of a file, whose reads may block for as long as the data takes to arrive. They are made by
/// decoding threads; the player's thread only looks at how long the one under way has taken, never waits for it.
/// </summary>
internal sealed class StreamSource : IMediaSource
{
    // A read that has taken this long, in real time, is waiting for data and not merely being made.
    private static readonly TimeSpan BlockedAfter = TimeSpan.FromMilliseconds(30);

    private readonly Stream _stream;
    private readonly bool _leaveOpen;
    private readonly Lock _gate = new();
    private long _readSince;
    private volatile bool _closed;

    public StreamSource(Stream stream, bool leaveOpen)
    {
        if (!stream.CanRead || !stream.CanSeek)
        {
            throw new ArgumentException("The stream must be readable and seekable.", nameof(stream));
        }

        _stream = stream;
        _leaveOpen = leaveOpen;
    }

    /// <summary>A read is under way that the stream has not been able to answer yet.</summary>
    public bool Blocked
    {
        get
        {
            long since = Interlocked.Read(ref _readSince);
            return since != 0 && Stopwatch.GetElapsedTime(since) >= BlockedAfter;
        }
    }

    /// <summary>A read is under way, however long it has taken.</summary>
    public bool Reading => Interlocked.Read(ref _readSince) != 0;

    public long Length
    {
        get
        {
            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_closed, this);
                return _stream.Length;
            }
        }
    }

    public int Read(long offset, Span<byte> destination, CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        lock (_gate)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ObjectDisposedException.ThrowIf(_closed, this);

            // Some streams refuse to be positioned far past their end.
            if (offset >= _stream.Length)
            {
                return 0;
            }

            _stream.Position = offset;
            Interlocked.Exchange(ref _readSince, Stopwatch.GetTimestamp());
            try
            {
                return _stream.ReadAtLeast(destination, destination.Length, throwOnEndOfStream: false);
            }
            finally
            {
                Interlocked.Exchange(ref _readSince, 0);
            }
        }
    }

    /// <summary>No more reads are wanted: those that follow fail at once.</summary>
    public void Close() => _closed = true;

    /// <summary>
    /// Closes, and disposes a stream that is ours to dispose without waiting for the read under way: for a network stream that
    /// is the usual way to end one.
    /// </summary>
    public void Dispose()
    {
        _closed = true;
        if (!_leaveOpen)
        {
            _stream.Dispose();
        }
    }
}
