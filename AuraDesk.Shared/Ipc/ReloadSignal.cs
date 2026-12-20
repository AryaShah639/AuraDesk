namespace AuraDesk.Shared.Ipc;

public sealed class ReloadSignal : IDisposable
{
    public const string SignalName = @"Local\AuraDesk_ReloadConfig";
    private readonly EventWaitHandle _eventHandle;
    private RegisteredWaitHandle? _registeredWait;

    public ReloadSignal()
    {
        _eventHandle = new EventWaitHandle(false, EventResetMode.AutoReset, SignalName);
    }

    public void Pulse() => _eventHandle.Set();

    public void RegisterListener(Action onReload)
    {
        _registeredWait?.Unregister(null);
        _registeredWait = ThreadPool.RegisterWaitForSingleObject(
            _eventHandle,
            static (state, timedOut) =>
            {
                if (!timedOut && state is Action callback)
                    callback();
            },
            onReload,
            Timeout.Infinite,
            executeOnlyOnce: false);
    }

    public void Dispose()
    {
        _registeredWait?.Unregister(null);
        _registeredWait = null;
        _eventHandle.Dispose();
    }
}