using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;

namespace RecursiveAI.OneVideo.MacOS;

/// <summary>
/// Runs one decoder's calls into the system's decoder on a thread of its own, so that a call that never returns ends in an error. The
/// thread is then left to the call; should it return after all, the thread cleans up and ends. Calls allocate nothing.
/// </summary>
/// <remarks>Use from one thread at a time.</remarks>
internal sealed partial class DriverThread : IDisposable
{
    private const int Idle = 0;
    private const int Running = 1;
    private const int Abandoned = 2;

    private readonly SemaphoreSlim _go = new(0);
    private readonly SemaphoreSlim _done = new(0);
    private readonly Action _cleanup;
    private readonly Action<bool> _stuck;
    private Action? _work;
    private ExceptionDispatchInfo? _error;
    private int _state;
    private bool _stop;

    /// <param name="cleanup">Frees what the calls made; runs on the thread, last.</param>
    /// <param name="stuck">Told true when a call is given up on, and false if it returns later.</param>
    public DriverThread(Action cleanup, Action<bool> stuck)
    {
        _cleanup = cleanup;
        _stuck = stuck;
        new Thread(Loop) { IsBackground = true, Name = "OneVideo VideoToolbox" }.Start();
    }

    /// <summary>Whether a call was given up on; no other may follow.</summary>
    public bool IsAbandoned => Volatile.Read(ref _state) == Abandoned;

    /// <exception cref="VtException">The call did not return in time, or the system refused.</exception>
    public void Run(Action work, TimeSpan limit)
    {
        if (IsAbandoned)
        {
            throw new VtException("the system's decoder stopped answering", hung: true);
        }

        _work = work;
        Volatile.Write(ref _state, Running);
        _go.Release();
        if (!_done.Wait(limit))
        {
            _stuck(true);
            if (Interlocked.CompareExchange(ref _state, Abandoned, Running) == Running)
            {
                throw new VtException($"the system's decoder did not answer in {limit.TotalSeconds} s", hung: true);
            }

            _stuck(false); // it returned just now
            _done.Wait();
        }

        _error?.Throw();
    }

    /// <summary>Cleans up and ends the thread. A thread given up on is left alone.</summary>
    public void Stop(TimeSpan limit)
    {
        if (IsAbandoned || _stop)
        {
            return;
        }

        _stop = true;
        try
        {
            Run(_cleanup, limit);
        }
        catch (VtException)
        {
            // It is being thrown away.
        }
    }

    /// <summary>Call <see cref="Stop"/> first.</summary>
    public void Dispose()
    {
        if (!IsAbandoned)
        {
            _go.Dispose();
            _done.Dispose();
        }
    }

    private void Loop()
    {
        while (true)
        {
            _go.Wait();
            _error = null;
            // The frameworks autorelease objects, which a thread of .NET's has no pool for.
            nint objects = OperatingSystem.IsMacOS() ? PushPool() : 0;
            try
            {
                _work!();
            }
            catch (Exception e)
            {
                _error = ExceptionDispatchInfo.Capture(e);
            }
            finally
            {
                if (objects != 0)
                {
                    PopPool(objects);
                }
            }

            bool last = _stop;
            if (Interlocked.CompareExchange(ref _state, Idle, Running) == Abandoned)
            {
                try
                {
                    _cleanup();
                }
                catch (VtException)
                {
                    // Nobody is waiting.
                }

                _stuck(false);
                return;
            }

            _done.Release();
            if (last)
            {
                return;
            }
        }
    }

    [LibraryImport("/usr/lib/libobjc.A.dylib", EntryPoint = "objc_autoreleasePoolPush")]
    private static partial nint PushPool();

    [LibraryImport("/usr/lib/libobjc.A.dylib", EntryPoint = "objc_autoreleasePoolPop")]
    private static partial void PopPool(nint pool);
}
