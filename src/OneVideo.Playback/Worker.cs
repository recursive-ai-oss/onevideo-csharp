namespace RecursiveAI.OneVideo.Playback;

/// <summary>Runs a step function on its own thread until there is nothing to do, then sleeps until woken or a few milliseconds pass.</summary>
internal sealed class Worker : IDisposable
{
    private readonly AutoResetEvent _wake = new(false);
    private readonly Func<bool> _step;
    private readonly Thread _thread;
    private volatile bool _stop;

    public Worker(string name, Func<bool> step)
    {
        _step = step;
        _thread = new Thread(Run) { IsBackground = true, Name = name };
        _thread.Start();
    }

    public void Wake() => _wake.Set();

    /// <summary>Asks the thread to end once its step returns.</summary>
    public void Stop()
    {
        _stop = true;
        _wake.Set();
    }

    public bool Join(int milliseconds) => _thread.Join(milliseconds);

    public void Dispose()
    {
        Stop();
        _thread.Join();
        _wake.Dispose();
    }

    private void Run()
    {
        while (!_stop)
        {
            if (!_step())
            {
                _wake.WaitOne(5);
            }
        }
    }
}
