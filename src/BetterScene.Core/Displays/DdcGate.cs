namespace BetterScene.Core.Displays;

/// <summary>
/// Serializes DDC/CI access while allowing urgent brightness writes to preempt
/// multi-step background scans between individual DDC operations.
/// </summary>
public sealed class DdcGate
{
    private readonly object _lock = new();
    private int _urgentWaiters;

    public bool TryRunUrgent(int timeoutMs, Action? onAcquired, Action work)
    {
        Interlocked.Increment(ref _urgentWaiters);
        bool entered = false;

        try
        {
            if (!Monitor.TryEnter(_lock, timeoutMs)) return false;
            entered = true;
            onAcquired?.Invoke();
            work();
            return true;
        }
        finally
        {
            Interlocked.Decrement(ref _urgentWaiters);
            if (entered)
            {
                Monitor.PulseAll(_lock);
                Monitor.Exit(_lock);
            }
        }
    }

    public bool TryRunBackgroundStep(int timeoutMs, Func<bool> step)
    {
        long deadline = MonoClock.NowMs + timeoutMs;
        if (!Monitor.TryEnter(_lock, timeoutMs)) return false;

        try
        {
            while (Volatile.Read(ref _urgentWaiters) > 0)
            {
                long remaining = deadline - MonoClock.NowMs;
                if (remaining <= 0) return false;
                Monitor.Wait(_lock, (int)Math.Min(remaining, 200));
            }

            return step();
        }
        finally
        {
            Monitor.Exit(_lock);
        }
    }

    public bool TryEnterNormal(int timeoutMs) => Monitor.TryEnter(_lock, timeoutMs);

    public void ExitNormal()
    {
        Monitor.PulseAll(_lock);
        Monitor.Exit(_lock);
    }
}
