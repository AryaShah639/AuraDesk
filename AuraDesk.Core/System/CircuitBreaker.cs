namespace AuraDesk.Core.System;

internal sealed class CircuitBreaker
{
    private const int MaxStrikes = 3;
    private static readonly long WindowTicks = TimeSpan.FromSeconds(60).Ticks;

    private readonly long[] _strikeTicks = new long[MaxStrikes];
    private int _writeIndex;

    public int TotalTrips { get; private set; }
    public bool IsTripped { get; private set; }

    public bool RecordFailureAndCheckTrip()
    {
        if (IsTripped) return true;

        long now = Environment.TickCount64 * TimeSpan.TicksPerMillisecond;
        _strikeTicks[_writeIndex] = now;
        _writeIndex = (_writeIndex + 1) % MaxStrikes;

        long oldest = _strikeTicks[_writeIndex];
        if (oldest > 0 && (now - oldest) <= WindowTicks)
        {
            IsTripped = true;
            TotalTrips++;
            return true;
        }

        return false;
    }

    public void Reset()
    {
        Array.Clear(_strikeTicks);
        _writeIndex = 0;
        IsTripped = false;
    }
}