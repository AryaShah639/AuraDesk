using System.Runtime.InteropServices;

namespace AuraDesk.Shared.Models;

public enum OperatingState : byte
{
    Booting = 0,
    AcLive = 1,
    AcOccludedSoftFreeze = 2,
    AcOccludedDeepSuspend = 3,
    BatteryLivingStill = 4,
    SleepOrLocked = 5,
    FocusHubActive = 6,
    SafeMode = 7
}

[StructLayout(LayoutKind.Sequential, Pack = 8)]
public struct RuntimeStatusSnapshot
{
    public long TimestampUtcTicks;
    public long CoreWorkingSetBytes;
    public int CoreProcessId;
    public int WebWorkerProcessId;
    public int ActiveMonitorCount;
    public int OccludedMonitorCount;
    public int CircuitBreakerTrips;
    public OperatingState State;
    public byte IsOnBattery;
    public byte IsBatterySaver;
    public byte IsDisplayOn;
    public byte IsSessionLocked;
    public byte IsDgpuMuxOnly;
    public byte MaxOcclusionTileCount;
    public byte Reserved0;
}