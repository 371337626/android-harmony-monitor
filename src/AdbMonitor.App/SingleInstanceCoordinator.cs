using System;
using System.Threading;

namespace AdbMonitor.App;

public sealed class SingleInstanceCoordinator : IDisposable
{
    private readonly Mutex _mutex;
    private readonly EventWaitHandle _activationEvent;
    private RegisteredWaitHandle? _activationWait;
    private bool _disposed;

    public SingleInstanceCoordinator(string mutexName, string activationEventName)
    {
        _mutex = new Mutex(true, mutexName, out var createdNew);
        IsPrimary = createdNew;
        _activationEvent = new EventWaitHandle(false, EventResetMode.AutoReset, activationEventName);
    }

    public bool IsPrimary { get; }
    public event Action? ActivationRequested;

    public void StartListening()
    {
        if (!IsPrimary || _activationWait != null) return;
        _activationWait = ThreadPool.RegisterWaitForSingleObject(
            _activationEvent,
            (_, timedOut) =>
            {
                if (!timedOut && !_disposed)
                    ActivationRequested?.Invoke();
            },
            null,
            Timeout.Infinite,
            executeOnlyOnce: false);
    }

    public void RequestActivation()
    {
        if (!IsPrimary && !_disposed)
            _activationEvent.Set();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _activationWait?.Unregister(null);
        _activationEvent.Dispose();
        if (IsPrimary)
        {
            try { _mutex.ReleaseMutex(); } catch (ApplicationException) { }
        }
        _mutex.Dispose();
    }
}
