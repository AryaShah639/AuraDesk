using AuraDesk.Core.Interop;
using AuraDesk.Shared.Diagnostics;

namespace AuraDesk.Core.System;

internal static unsafe class ProcessHardening
{
    public static void ApplyDaemonLimits(BoundedLogWriter log)
    {
        nint hProcess = Win32Native.GetCurrentProcess();

        // 1. CPU Priority -> BelowNormal so foreground apps always preempt daemon
        int prioOk = Win32Native.SetPriorityClass(hProcess, Win32Native.BELOW_NORMAL_PRIORITY_CLASS);

        // 2. EcoQoS -> Pin to Efficiency cores / low-power frequency states
        Win32Native.PROCESS_POWER_THROTTLING_STATE powerState = new()
        {
            Version = Win32Native.PROCESS_POWER_THROTTLING_CURRENT_VERSION,
            ControlMask = Win32Native.PROCESS_POWER_THROTTLING_EXECUTION_SPEED,
            StateMask = Win32Native.PROCESS_POWER_THROTTLING_EXECUTION_SPEED
        };
        int ecoOk = Win32Native.SetProcessInformation(
            hProcess,
            Win32Native.ProcessPowerThrottling,
            &powerState,
            (uint)sizeof(Win32Native.PROCESS_POWER_THROTTLING_STATE));

        // 3. Memory Priority -> Low (2) so OS reclaims cold pages cleanly
        Win32Native.MEMORY_PRIORITY_INFORMATION memPrio = new()
        {
            MemoryPriority = Win32Native.MEMORY_PRIORITY_LOW
        };
        int memOk = Win32Native.SetProcessInformation(
            hProcess,
            Win32Native.ProcessMemoryPriority,
            &memPrio,
            (uint)sizeof(Win32Native.MEMORY_PRIORITY_INFORMATION));

        log.Info($"ProcessHardening applied: BelowNormal={prioOk != 0}, EcoQoS={ecoOk != 0}, LowMemPrio={memOk != 0}");
    }

    public static void TrimStartupWorkingSet()
    {
        GC.Collect(2, GCCollectionMode.Aggressive, blocking: true, compacting: true);
        _ = Win32Native.K32EmptyWorkingSet(Win32Native.GetCurrentProcess());
    }

    public static long GetPrivateWorkingSetBytes()
    {
        Win32Native.PROCESS_MEMORY_COUNTERS_EX2 counters = default;
        counters.cb = (uint)sizeof(Win32Native.PROCESS_MEMORY_COUNTERS_EX2);

        if (Win32Native.K32GetProcessMemoryInfo(Win32Native.GetCurrentProcess(), &counters, counters.cb) != 0 &&
            counters.PrivateWorkingSetSize > 0)
        {
            return (long)counters.PrivateWorkingSetSize;
        }

        return Environment.WorkingSet;
    }
}