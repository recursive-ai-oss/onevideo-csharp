using System.Runtime.ExceptionServices;

namespace RecursiveAI.OneVideo.Android;

/// <summary>
/// Runs a codec's calls on a thread of its own, so that a call that never returns ends in an error. After that the codec is
/// not called again; its thread releases it if the call ever does return. Calls allocate nothing.
/// </summary>
/// <remarks>Use from one thread at a time.</remarks>
internal sealed class TimedCodec : ICodec
{
    private enum Call
    {
        Create,
        Start,
        DequeueInput,
        GetInput,
        QueueInput,
        DequeueOutput,
        GetOutput,
        ReleaseOutput,
        Flush,
        Dispose,
    }

    private readonly SemaphoreSlim _go = new(0);
    private readonly SemaphoreSlim _done = new(0);
    private readonly TimeSpan _limit;
    private Func<ICodec>? _create;
    private ICodec? _codec;
    private Call _call;
    private CodecSettings? _settings;
    private int _index;
    private int _size;
    private long _time;
    private bool _flag;
    private CodecOutput _output;
    private OutputLayout _layout;
    private nint _pointer;
    private Exception? _error;
    private bool _dead;

    public TimedCodec(Func<ICodec> create, TimeSpan limit)
    {
        _create = create;
        _limit = limit;
        new Thread(Run) { IsBackground = true, Name = "OneVideo codec" }.Start();
        try
        {
            Invoke(Call.Create);
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    public string Name { get; private set; } = "";

    public void Start(CodecSettings settings)
    {
        _settings = settings;
        Invoke(Call.Start);
    }

    public int DequeueInput(long timeoutUs)
    {
        _time = timeoutUs;
        Invoke(Call.DequeueInput);
        return _index;
    }

    public nint GetInput(int index, out int capacity)
    {
        _index = index;
        Invoke(Call.GetInput);
        capacity = _size;
        return _pointer;
    }

    public void QueueInput(int index, int size, long presentationTimeUs, bool endOfStream)
    {
        (_index, _size, _time, _flag) = (index, size, presentationTimeUs, endOfStream);
        Invoke(Call.QueueInput);
    }

    public bool DequeueOutput(long timeoutUs, out CodecOutput output)
    {
        _time = timeoutUs;
        Invoke(Call.DequeueOutput);
        output = _output;
        return _flag;
    }

    public nint GetOutput(int index, out int length, out OutputLayout layout)
    {
        _index = index;
        Invoke(Call.GetOutput);
        length = _size;
        layout = _layout;
        return _pointer;
    }

    public void ReleaseOutput(int index)
    {
        _index = index;
        Invoke(Call.ReleaseOutput);
    }

    public void Flush() => Invoke(Call.Flush);

    public void Dispose()
    {
        if (_dead)
        {
            return;
        }

        try
        {
            Invoke(Call.Dispose);
        }
        catch (CodecException)
        {
        }

        _dead = true;
    }

    private void Invoke(Call call)
    {
        if (_dead)
        {
            throw new CodecException("The codec is no longer usable.", hung: true);
        }

        _call = call;
        _go.Release();
        if (!_done.Wait(_limit))
        {
            Volatile.Write(ref _dead, true);
            // Seen by the thread when the call returns: release the codec and end.
            _go.Release();
            throw new CodecException($"The codec did not return from {call} in {_limit.TotalSeconds} s.", hung: true);
        }

        if (_error is { } error)
        {
            _error = null;
            ExceptionDispatchInfo.Throw(error);
        }
    }

    private void Run()
    {
        while (true)
        {
            _go.Wait();
            if (Volatile.Read(ref _dead))
            {
                break;
            }

            Call call = _call;
            try
            {
                Execute(call);
            }
            catch (Exception e)
            {
                _error = e is CodecException ? e : new CodecException($"The codec's {call} failed: {e.Message}");
            }

            _done.Release();
            if (call == Call.Dispose || Volatile.Read(ref _dead))
            {
                break;
            }
        }

        try
        {
            _codec?.Dispose();
        }
        catch (CodecException)
        {
        }

        _codec = null;
    }

    private void Execute(Call call)
    {
        if (call == Call.Create)
        {
            _codec = _create!();
            _create = null;
            Name = _codec.Name;
            return;
        }

        if (call == Call.Dispose)
        {
            _codec?.Dispose();
            _codec = null;
            return;
        }

        ICodec codec = _codec ?? throw new CodecException("The codec was not created.");
        switch (call)
        {
            case Call.Start:
                codec.Start(_settings!);
                break;
            case Call.DequeueInput:
                _index = codec.DequeueInput(_time);
                break;
            case Call.GetInput:
                _pointer = codec.GetInput(_index, out _size);
                break;
            case Call.QueueInput:
                codec.QueueInput(_index, _size, _time, _flag);
                break;
            case Call.DequeueOutput:
                _flag = codec.DequeueOutput(_time, out _output);
                break;
            case Call.GetOutput:
                _pointer = codec.GetOutput(_index, out _size, out _layout);
                break;
            case Call.ReleaseOutput:
                codec.ReleaseOutput(_index);
                break;
            default:
                codec.Flush();
                break;
        }
    }
}
