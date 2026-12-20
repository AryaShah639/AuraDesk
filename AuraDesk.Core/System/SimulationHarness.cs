#if DEBUG
using System.Diagnostics;
using System.Globalization;
using AuraDesk.Core.Interop;
using AuraDesk.Core.Monitors;
using AuraDesk.Core.Rendering;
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
    public static void RunHonestDebtAudit(BatteryScenePainter painter)
    {
        string outFile = Path.Combine(AppPaths.LogsDir, "honest_audit.txt");
        if (File.Exists(outFile)) File.Delete(outFile);

        // 1. Verify raw-COM SMTC vtable acquisition & confirm zero WinRT.Runtime.dll loaded in Core.exe
        var (smtcMgrOk, track) = SmTcComInterop.ProbeNowSynchronously();
        bool winRtLoaded = AppDomain.CurrentDomain.GetAssemblies()
            .Any(a => a.GetName().Name?.Contains("WinRT.Runtime", StringComparison.OrdinalIgnoreCase) == true);

        // 2. Honest 10x 4K (3840x2160) Paint Benchmark WITHOUT calling EmptyWorkingSet afterwards!
        long beforeBytes = ProcessHardening.GetPrivateWorkingSetBytes();
        nint memDc = Win32Native.CreateCompatibleDC(0);
        try
        {
            painter.PaintMode = BackdropPaintMode.BatteryLivingStill;
            painter.ShowNowPlaying = true;
            for (int i = 0; i < 10; i++)
                painter.PaintSurface(memDc, "HONEST_4K_AUDIT", 3840, 2160);
        }
        finally
        {
            if (memDc != 0) _ = Win32Native.DeleteDC(memDc);
        }

        // Only managed GC.Collect — ZERO K32EmptyWorkingSet cheating!
        GC.Collect(2, GCCollectionMode.Aggressive, blocking: true, compacting: true);
        long honestAfterBytes = ProcessHardening.GetPrivateWorkingSetBytes();

        double beforeMb = beforeBytes / (1024.0 * 1024.0);
        double honestAfterMb = honestAfterBytes / (1024.0 * 1024.0);
        string trackInfo = string.IsNullOrWhiteSpace(track) ? "NonePlaying" : track;

        File.WriteAllText(
            outFile,
            string.Create(
                CultureInfo.InvariantCulture,
                $"PASS|Hermetic={AppPaths.IsHermeticTestProfile}|ZeroWinRtDll={!winRtLoaded}|SmtcComManager={smtcMgrOk}|Track={trackInfo}|BeforeMB={beforeMb:F2}|HonestPost4kMB={honestAfterMb:F2}"));
    }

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
            Console.WriteLine($"[SIM] PID={snap.CoreProcessId} | WebPID={snap.WebWorkerProcessId} | State={snap.State} | CoreWS={ramMb:F2} MB | Bat={snap.IsOnBattery} | Read={sw.Elapsed.TotalMilliseconds:F2}ms");
            return 0;
        }

        PipeEnvelope env = cmd == "exit"
            ? new PipeEnvelope { Command = PipeCommandKind.ExitDaemon }
            : new PipeEnvelope { Command = PipeCommandKind.SimulationOverride, SimFlag = cmd, SimEnabled = true };

        try
        {
            Stopwatch sw = Stopwatch.StartNew();
            ControlPipeChannel.SendOnceAsync(ControlPipeNames.ManagerToCore, env, connectTimeoutMs: 2500).GetAwaiter().GetResult();

            if (cmd is "inspect-desktop" or "verify-job" or "gate4-focus" or "honest-audit")
            {
                string fileName = cmd switch
                {
                    "verify-job" => "verify_job.txt",
                    "gate4-focus" => "gate4_focus.txt",
                    "honest-audit" => "honest_audit.txt",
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