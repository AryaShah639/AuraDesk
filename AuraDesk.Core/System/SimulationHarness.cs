#if DEBUG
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
            case "reset":
                ForceBattery = null;
                ForceDisplayOn = null;
                ForceSessionLocked = null;
                break;
        }
    }
}

internal static class SimulationCliRunner
{
    public static int Execute(string[] args)
    {
        string cmd = args.Length > 1 ? args[1].ToLowerInvariant() : "status";

        if (cmd == "test-gates-math")
        {
            // 1. Negative Multi-Monitor Coordinate Math
            var monLeft = new Win32Native.RECT { Left = -1920, Top = -240, Right = 0, Bottom = 840 };
            var monPrimary = new Win32Native.RECT { Left = 0, Top = 0, Right = 2880, Bottom = 1800 };
            var relLeft = DesktopAttacher.ComputeRelativeBounds(monLeft, -1920, -240);
            var relPrimary = DesktopAttacher.ComputeRelativeBounds(monPrimary, -1920, -240);
            if (relLeft.Left != 0 || relPrimary.Left != 1920 || relPrimary.Top != 240)
                return 2;

            // 2. 50/50 Snapped Windows Occlusion Grid Math (must hit 64/64 >= 61 tiles)
            var work = new Win32Native.RECT { Left = 0, Top = 0, Right = 1366, Bottom = 736 };
            var leftSnap = new Win32Native.RECT { Left = 0, Top = 0, Right = 683, Bottom = 736 };
            var rightSnap = new Win32Native.RECT { Left = 683, Top = 0, Right = 1366, Bottom = 736 };
            ulong combinedMask = GridOcclusionMonitor.RasterizeWindowMask(work, leftSnap)
                               | GridOcclusionMonitor.RasterizeWindowMask(work, rightSnap);
            int pop = BitOperations.PopCount(combinedMask);
            if (pop != 64) return 3;

            Console.WriteLine($"[SIM] Math Gates PASS: NegCoord=(-1920,-240)->(0,0), 50/50 Snap Occlusion={pop}/64 tiles (100%).");
            return 0;
        }

        if (cmd == "status")
        {
            using TelemetryMmfStore mmf = new();
            if (!mmf.TryRead(out RuntimeStatusSnapshot snap))
            {
                Console.WriteLine("[SIM] Daemon telemetry not available.");
                return 1;
            }

            double ramMb = snap.CoreWorkingSetBytes / (1024.0 * 1024.0);
            Console.WriteLine($"[SIM] PID={snap.CoreProcessId} | State={snap.State} | PrivateWS={ramMb:F2} MB | Mons={snap.ActiveMonitorCount} | Occluded={snap.OccludedMonitorCount} (MaxTiles={snap.MaxOcclusionTileCount}/64) | Bat={snap.IsOnBattery} | DispOn={snap.IsDisplayOn} | Lock={snap.IsSessionLocked}");
            return 0;
        }

        PipeEnvelope env = cmd == "exit"
            ? new PipeEnvelope { Command = PipeCommandKind.ExitDaemon }
            : new PipeEnvelope { Command = PipeCommandKind.SimulationOverride, SimFlag = cmd, SimEnabled = true };

        try
        {
            ControlPipeChannel.SendOnceAsync(ControlPipeNames.ManagerToCore, env, connectTimeoutMs: 2500)
                .GetAwaiter().GetResult();

            if (cmd is "inspect-desktop" or "bench-4k")
            {
                string resultFile = Path.Combine(AppPaths.LogsDir, cmd == "bench-4k" ? "bench_4k.txt" : "desktop_hierarchy.txt");
                for (int i = 0; i < 40; i++)
                {
                    Thread.Sleep(150);
                    if (File.Exists(resultFile))
                    {
                        Console.WriteLine($"[SIM] {File.ReadAllText(resultFile).Trim()}");
                        break;
                    }
                }
            }
            else
            {
                Console.WriteLine($"[SIM] Dispatched '{cmd}'.");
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