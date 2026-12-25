// Compiled into each package that hands video to a platform's decoder; it needs only the decoder interface's package.
namespace RecursiveAI.OneVideo;

/// <summary>A packet as it was sent, kept so that a new decoder can be given it again.</summary>
internal struct KeptPacket
{
    public int Offset;
    public int Length;
    public long Id;
    public TimeSpan Timestamp;
    public TimeSpan Duration;
    public bool IsKeyframe;

    /// <summary>Its picture has been given out, and is not to be given again.</summary>
    public bool Done;
}

/// <summary>
/// The packets since the last point decoding can start at, their bytes one after another in one buffer. Ids must follow one
/// another. Where they outgrow the bound they are all let go, and nothing is kept until the next such point.
/// </summary>
internal sealed class KeptPackets(int maxBytes)
{
    private const int MaxPackets = 36_000; // ten minutes at 60 frames a second

    private KeptPacket[] _packets = new KeptPacket[64];
    private byte[] _bytes = [];
    private int _used;
    private long _startId;

    public int Count { get; private set; }

    /// <summary>Whether what is kept starts where decoding can.</summary>
    public bool Complete { get; private set; }

    public ref KeptPacket this[int index] => ref _packets[index];

    public ReadOnlySpan<byte> Data(int index) => _bytes.AsSpan(_packets[index].Offset, _packets[index].Length);

    public void Add(in VideoPacket packet, long id, bool restartable)
    {
        if (restartable)
        {
            if (!Complete)
            {
                Clear();
                Complete = true;
            }

            _startId = id;
        }

        if (!Complete)
        {
            return;
        }

        int length = packet.Data.Length;
        if (!Fits(length))
        {
            Trim();
            if (!Fits(length))
            {
                Clear();
                return;
            }
        }

        if (_bytes.Length - _used < length)
        {
            Array.Resize(ref _bytes, (int)Math.Max((long)_used + length, Math.Min(2L * _bytes.Length, maxBytes)));
        }

        if (Count == _packets.Length)
        {
            Array.Resize(ref _packets, Count * 2);
        }

        packet.Data.CopyTo(_bytes.AsSpan(_used));
        _packets[Count++] = new KeptPacket
        {
            Offset = _used,
            Length = length,
            Id = id,
            Timestamp = packet.Timestamp,
            Duration = packet.Duration,
            IsKeyframe = packet.IsKeyframe,
        };
        _used += length;

        bool Fits(int more) => Count < MaxPackets && (long)_used + more <= maxBytes;
    }

    /// <summary>
    /// The picture of packet <paramref name="id"/> has been given out. Decoders give pictures in presentation order, so from
    /// the newest starting point's on, nothing before that point is needed again.
    /// </summary>
    /// <returns>How many packets were let go from the front.</returns>
    public int Settle(long id)
    {
        if (Count > 0 && id >= _packets[0].Id && id - _packets[0].Id < Count)
        {
            _packets[(int)(id - _packets[0].Id)].Done = true;
        }

        return id >= _startId ? Trim() : 0;
    }

    public void Clear()
    {
        Count = 0;
        _used = 0;
        Complete = false;
    }

    // Lets go of what came before the newest starting point.
    private int Trim()
    {
        int count = Count > 0 ? (int)Math.Clamp(_startId - _packets[0].Id, 0, Count) : 0;
        if (count == 0)
        {
            return 0;
        }

        int start = count < Count ? _packets[count].Offset : _used;
        _bytes.AsSpan(start, _used - start).CopyTo(_bytes);
        _used -= start;
        Count -= count;
        _packets.AsSpan(count, Count).CopyTo(_packets);
        for (int i = 0; i < Count; i++)
        {
            _packets[i].Offset -= start;
        }

        return count;
    }
}
