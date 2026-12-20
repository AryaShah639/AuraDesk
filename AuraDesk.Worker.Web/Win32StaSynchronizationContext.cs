using System.Collections.Concurrent;
using AuraDesk.Worker.Web.Interop;

namespace AuraDesk.Worker.Web;

internal sealed class Win32StaSynchronizationContext : SynchronizationContext
{
    private readonly nint _pumpHwnd;
    private readonly uint _staThreadId;
    private readonly ConcurrentQueue<(SendOrPostCallback Callback, object? State)> _queue = new();

    public Win32StaSynchronizationContext(nint pumpHwnd, uint staThreadId)
    {
        _pumpHwnd = pumpHwnd;
        _staThreadId = staThreadId;
    }

    public override void Post(SendOrPostCallback d, object? state)
    {
        _queue.Enqueue((d, state));
        _ = WorkerNative.PostMessageW(_pumpHwnd, WorkerNative.WM_APP_SYNC_CTX, 0, 0);
    }

    public override void Send(SendOrPostCallback d, object? state)
    {
        if (WorkerNative.GetCurrentThreadId() == _staThreadId)
        {
            d(state);
            return;
        }

        using ManualResetEventSlim done = new(false);
        Exception? captured = null;
        Post(_ =>
        {
            try { d(state); }
            catch (Exception ex) { captured = ex; }
            finally { done.Set(); }
        }, null);
        done.Wait();
        if (captured is not null)
            throw new AggregateException(captured);
    }

    public void DrainQueue()
    {
        while (_queue.TryDequeue(out var work))
        {
            work.Callback(work.State);
        }
    }

    public override SynchronizationContext CreateCopy() => this;
}