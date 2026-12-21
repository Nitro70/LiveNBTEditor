namespace LiveNBT.App.Services;

/// <summary>
/// One LiveNBT per Windows user session (C15): the first instance owns a named mutex and waits on
/// a named event; a second launch sets the event and exits, and the first brings its window
/// forward. Two instances would each poll the game and fight over the same settings file.
/// </summary>
public sealed class SingleInstance : IDisposable
{
    private readonly Mutex _mutex;
    private readonly EventWaitHandle _signal;
    private readonly RegisteredWaitHandle? _wait;

    private SingleInstance(Mutex mutex, EventWaitHandle signal, Action onSecondLaunch)
    {
        _mutex = mutex;
        _signal = signal;
        _wait = ThreadPool.RegisterWaitForSingleObject(signal, (_, _) => onSecondLaunch(), null, Timeout.Infinite, executeOnlyOnce: false);
    }

    public static string DefaultName => "LiveNBT.App." + Environment.UserName;

    /// <summary>True with the owner object when this is the first instance; false when another one
    /// runs (it has been told to come forward).</summary>
    public static bool TryAcquire(string name, Action onSecondLaunch, out SingleInstance? owner)
    {
        owner = null;
        var mutex = new Mutex(initiallyOwned: true, @"Local\" + name + ".mutex", out bool created);
        var signal = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\" + name + ".show");
        if (!created)
        {
            signal.Set();
            signal.Dispose();
            mutex.Dispose();
            return false;
        }
        owner = new SingleInstance(mutex, signal, onSecondLaunch);
        return true;
    }

    public void Dispose()
    {
        _wait?.Unregister(null);
        _signal.Dispose();
        try { _mutex.ReleaseMutex(); } catch (ApplicationException) { /* released on another thread */ }
        _mutex.Dispose();
    }
}
