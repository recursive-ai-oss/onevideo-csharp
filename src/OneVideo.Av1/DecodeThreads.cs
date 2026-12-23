namespace RecursiveAI.OneVideo;

/// <summary>
/// A decoder's work as units that are ready or not. A unit, once taken, runs to its end without waiting for anything, so
/// stopping and disposal only ever have to wait for the units already running.
/// </summary>
internal interface IDecodeWork<TUnit>
    where TUnit : struct
{
    /// <summary>Claims a unit that can run now. Called under <see cref="DecodeThreads{TUnit}.Sync"/>.</summary>
    bool TryTake(out TUnit unit);

    /// <summary>Runs a claimed unit, outside the lock. It must not throw.</summary>
    /// <param name="unit">The unit.</param>
    /// <param name="worker">Which worker runs it, from 0, for scratch memory.</param>
    void Run(in TUnit unit, int worker);

    /// <summary>Records that a unit is done. Called under <see cref="DecodeThreads{TUnit}.Sync"/>.</summary>
    void Complete(in TUnit unit);
}

/// <summary>
/// The threads of one decoder. With a thread count of 1 none are started and <see cref="Run"/> does the work on the calling
/// thread. Apart from <see cref="Sync"/>'s owner there is one client thread, which calls every member.
/// </summary>
internal sealed class DecodeThreads<TUnit> : IDisposable
    where TUnit : struct
{
    private readonly IDecodeWork<TUnit> _work;
    private readonly Thread?[] _threads;

    // Set whenever a unit completes; the client resets it before looking at what it waits for.
    private readonly ManualResetEventSlim _progress = new(false);
    private int _idle;
    private int _running;
    private bool _paused;
    private bool _stop;
    private bool _started;

    public DecodeThreads(IDecodeWork<TUnit> work, int count)
    {
        _work = work;
        Count = count;
        _threads = count > 1 ? new Thread?[count] : [];
    }

    public int Count { get; }

    /// <summary>Guards the work's state. A monitor, for its wait and pulse.</summary>
    public object Sync { get; } = new();

    /// <summary>Tells a worker that there may be work, or without workers does all the work that is ready.</summary>
    public void Run()
    {
        if (_threads.Length == 0)
        {
            while (_work.TryTake(out TUnit unit))
            {
                _work.Run(unit, 0);
                _work.Complete(unit);
            }

            return;
        }

        if (!_started)
        {
            _started = true;
            for (int i = 0; i < _threads.Length; i++)
            {
                Thread thread = new(Work) { IsBackground = true, Name = "OneVideo decode" };
                _threads[i] = thread;
                thread.Start(i);
            }
        }

        lock (Sync)
        {
            Monitor.Pulse(Sync);
        }
    }

    /// <summary>Blocks until the condition, read under <see cref="Sync"/>, holds. It must become true by units completing.</summary>
    public void WaitUntil<TState>(TState state, Func<TState, bool> condition)
    {
        while (true)
        {
            lock (Sync)
            {
                if (condition(state))
                {
                    return;
                }

                _progress.Reset();
            }

            _progress.Wait();
        }
    }

    /// <summary>Lets the running units finish and starts no more until <see cref="Resume"/>.</summary>
    public void Pause()
    {
        lock (Sync)
        {
            _paused = true;
        }

        WaitUntil(this, static threads => threads._running == 0);
    }

    public void Resume()
    {
        lock (Sync)
        {
            _paused = false;
        }
    }

    public void Dispose()
    {
        lock (Sync)
        {
            _stop = true;
            Monitor.PulseAll(Sync);
        }

        foreach (Thread? thread in _threads)
        {
            thread?.Join();
        }

        _progress.Dispose();
    }

    private void Work(object? state)
    {
        int worker = (int)state!;
        TUnit unit = default;
        bool have = false;
        while (true)
        {
            lock (Sync)
            {
                if (have)
                {
                    _work.Complete(unit);
                    _running--;
                    _progress.Set();
                }

                while (true)
                {
                    if (_stop)
                    {
                        return;
                    }

                    if (!_paused && _work.TryTake(out unit))
                    {
                        break;
                    }

                    _idle++;
                    Monitor.Wait(Sync);
                    _idle--;
                }

                have = true;
                _running++;

                // There may be more: wake one more worker, which does the same.
                if (_idle > 0)
                {
                    Monitor.Pulse(Sync);
                }
            }

            _work.Run(unit, worker);
        }
    }
}
