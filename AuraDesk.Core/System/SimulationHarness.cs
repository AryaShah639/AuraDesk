#if DEBUG
using System.Diagnostics;
using System.Numerics;
using AuraDesk.Core.Desktop;
using AuraDesk.Core.Interop;
using AuraDesk.Core.Monitors;
using AuraDesk.Shared.Ipc;
using AuraDesk.Shared.Models;
using AuraDesk.Shared.Paths;

namespace AuraDesk.Core.System;

internal sealed class SimulationState
{
    public bool? ForceBattery { get; set; }
    public bool? ForceDisplayOn { get; set; }
    public bool? ForceSessionLocked { get; set; }
    public OcclusionTier? ForceOcclusion { get; set; }

    public void ApplyFlag(string? flag)
    {
        switch (flag?.ToLowerInvariant())
        {
            case "battery": ForceBattery = true; break;
            case "ac": ForceBattery = false; break;
            case "s0-off": ForceDisplayOn = false; break;
            case "s0-on": ForceDisplayOn = true; break;
            case "lock": ForceSessionLocked = true; break;
            case "unlock": ForceSessionLocked = false; break;
            case "unoccluded": ForceOcclusion = OcclusionTier.Unoccluded; break;
            case "occluded-soft": ForceOcclusion = OcclusionTier.SoftFreeze; break;
            case "occluded-deep": ForceOcclusion = OcclusionTier.DeepSuspend; break;
            case "reset":
                ForceBattery = null; ForceDisplayOn = null; ForceSessionLocked = null; ForceOcclusion = null;
                break;
        }
    }
}

internal static class SimulationCliRunner
{
    public static int Execute(string[] args)
    {
        string cmd = args.ElementAtOrDefault(1)?.ToLowerInvariant() ?? "status";

        if (cmd == "status")
        {
            Stopwatch sw = Stopwatch.StartNew();
            using TelemetryMmfStore mmf = new();
            if (!mmf.TryRead(out RuntimeStatusSnapshot snap))
            {
                Console.WriteLine("[SIM] Daemon telemetry not available.");
                return 1;
            }
            sw.Stop();
            double ramMb = snap.CoreWorkingSetBytes / (1024.0 * 1024.0);
            Console.WriteLine($"[SIM] PID={snap.CoreProcessId} | WebPID={snap.WebWorkerProcessId} | State={snap.State} | CoreWS={ramMb:F2} MB | Mons={snap.ActiveMonitorCount} | Occl={snap.OccludedMonitorCount}({snap.MaxOcclusionTileCount}/64) | Bat={snap.IsOnBattery} | Read={sw.Elapsed.TotalMilliseconds:F2}ms");
            return 0;
        }

        PipeEnvelope env = cmd == "exit"
            ? new PipeEnvelope { Command = PipeCommandKind.ExitDaemon }
            : new PipeEnvelope { Command = PipeCommandKind.SimulationOverride, SimFlag = cmd, SimEnabled = true };

        try
        {
            Stopwatch sw = Stopwatch.StartNew();
            ControlPipeChannel.SendOnceAsync(ControlPipeNames.ManagerToCore, env, connectTimeoutMs: 2500).GetAwaiter().GetResult();

            if (cmd is "inspect-desktop" or "verify-job" or "gate4-focus")
            {
                string fileName = cmd switch
                {
                    "verify-job" => "verify_job.txt",
                    "gate4-focus" => "gate4_focus.txt",
                    _ => "desktop_hierarchy.txt"
                };
                string resultFile = Path.Combine(AppPaths.LogsDir, fileName);
                for (int i = 0; i < 40; i++)
                {
                    Thread.Sleep(100);
                    if (File.Exists(resultFile))
                    {
                        sw.Stop();
                        Console.WriteLine($"[SIM] ({sw.ElapsedMilliseconds}ms) {File.ReadAllText(resultFile).Trim()}");
                        break;
                    }
                }
            }
            else
            {
                sw.Stop();
                Console.WriteLine($"[SIM] Dispatched '{cmd}' in {sw.ElapsedMilliseconds}ms.");
            }
            return 0;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[SIM-ERR] Failed '{cmd}': {ex.Message}");
            return 1;
        }
    }
}
#endif