namespace AuraDesk.Shared.Models;

public enum PipeCommandKind : byte
{
    Ping = 0,
    ApplyWallpaper = 1,
    UpdatePropertyDelta = 2,
    SetOcclusionTier = 3,
    RegisterWorkerHwnd = 4,
    ShutdownWorker = 5,
    SimulationOverride = 6,
    ExitDaemon = 7
}

public enum OcclusionTier : byte
{
    Unoccluded = 0,
    SoftFreeze = 1,
    DeepSuspend = 2
}

public sealed class PipeEnvelope
{
    public PipeCommandKind Command { get; set; }
    public string? MonitorDeviceName { get; set; }
    public string? WallpaperId { get; set; }
    public string? PropertyKey { get; set; }
    public string? PropertyValue { get; set; }
    public long HwndValue { get; set; }
    public OcclusionTier Tier { get; set; }
    public string? SimFlag { get; set; }
    public bool SimEnabled { get; set; }
}