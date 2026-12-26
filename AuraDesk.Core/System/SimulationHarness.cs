#if DEBUG
using System.Diagnostics;
using System.Globalization;
using System.Text;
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
    public const double CoreRamBudgetMb = 25.0;

    public static void DeleteIfPresentWithRetry(string path)
    {
        if (!File.Exists(path)) return;
        for (int attempt = 0; attempt < 10; attempt++)
        {
            try { File.Delete(path); return; }
            catch (IOException) when (attempt < 9) { Thread.Sleep(15); }
            catch (UnauthorizedAccessException) when (attempt < 9) { Thread.Sleep(15); }
        }
    }

    public static void WriteSimResultAtomic(string path, string content)
    {
        string tmp = $"{path}.{Guid.NewGuid():N}.tmp";
        File.WriteAllText(tmp, content, Encoding.UTF8);
        for (int attempt = 0; attempt < 12; attempt++)
        {
            try
            {
                File.Move(tmp, path, overwrite: true);
                return;
            }
            catch (IOException) when (attempt < 11)
            {
                Thread.Sleep(15);
            }
            catch (UnauthorizedAccessException) when (attempt < 11)
            {
                Thread.Sleep(15);
            }
        }
    }

    private static bool TryReadSharedText(string path, out string content)
    {
        content = string.Empty;
        try
        {
            using FileStream fs = new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using StreamReader sr = new(fs, Encoding.UTF8);
            content = sr.ReadToEnd();
            return content.Length > 0;
        }
        catch (IOException)
        {
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }

    public static void RunHonestDebtAudit(BatteryScenePainter painter)
    {
        string outFile = Path.Combine(AppPaths.LogsDir, "honest_audit.txt");
        DeleteIfPresentWithRetry(outFile);

        var (smtcMgrOk, track) = SmTcComInterop.ProbeNowSynchronously();
        bool winRtLoaded = AppDomain.CurrentDomain.GetAssemblies()
            .Any(a => a.GetName().Name?.Contains("WinRT.Runtime", StringComparison.OrdinalIgnoreCase) == true);

        long beforeBytes = ProcessHardening.GetPrivateWorkingSetBytes();

        nint memDc = Win32Native.CreateCompatibleDC(0);
        try
        {
            painter.PaintMode = BackdropPaintMode.BatteryLivingStill;
            painter.ShowNowPlaying = true;
            for (int i = 0; i < 4; i++)
                painter.PaintSurface(memDc, "HONEST_4K_AUDIT", 3840, 2160);
        }
        finally
        {
            if (memDc != 0) _ = Win32Native.DeleteDC(memDc);
        }

        GC.Collect(2, GCCollectionMode.Aggressive, blocking: true, compacting: true);
        long honestAfterBytes = ProcessHardening.GetPrivateWorkingSetBytes();

        double beforeMb = beforeBytes / (1024.0 * 1024.0);
        double honestAfterMb = honestAfterBytes / (1024.0 * 1024.0);
        bool slaOk = AppPaths.IsHermeticTestProfile && !winRtLoaded && honestAfterMb < CoreRamBudgetMb;
        string verdict = slaOk ? "PASS" : "FAIL";
        string trackInfo = string.IsNullOrWhiteSpace(track) ? "NonePlaying" : track;

        WriteSimResultAtomic(
            outFile,
            string.Create(
                CultureInfo.InvariantCulture,
                $"{verdict}|Hermetic={AppPaths.IsHermeticTestProfile}|ZeroWinRtDll={!winRtLoaded}|SmtcComManager={smtcMgrOk}|Track={trackInfo}|BeforeMB={beforeMb:F2}|HonestPost4kMB={honestAfterMb:F2}"));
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

        if (cmd == "prop" && args.Length >= 5)
        {
            try
            {
                PipeEnvelope delta = new()
                {
                    Command = PipeCommandKind.UpdatePropertyDelta,
                    WallpaperId = args[2],
                    PropertyKey = args[3],
                    PropertyValue = args[4]
                };
                ControlPipeChannel.SendOnceAsync(ControlPipeNames.ManagerToCore, delta, connectTimeoutMs: 2500).GetAwaiter().GetResult();
                Console.WriteLine($"[SIM] Sent prop delta {args[2]}:{args[3]}={args[4]}");
                return 0;
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[SIM-ERR] Failed 'prop': {ex.Message}");
                return 1;
            }
        }

        string? resultFile = cmd switch
        {
            "inspect-desktop"     => Path.Combine(AppPaths.LogsDir, "desktop_hierarchy.txt"),
            "verify-job"          => Path.Combine(AppPaths.LogsDir, "verify_job.txt"),
            "eval-real-occlusion" => Path.Combine(AppPaths.LogsDir, "real_occlusion.txt"),
            "gate4-focus"         => Path.Combine(AppPaths.LogsDir, "gate4_focus.txt"),
            "honest-audit"        => Path.Combine(AppPaths.LogsDir, "honest_audit.txt"),
            "dump-web-state"      => Path.Combine(AppPaths.LogsDir, "web_dom_state.txt"),
            _                     => null
        };

        if (resultFile is not null)
            DeleteIfPresentWithRetry(resultFile);

        PipeEnvelope env = cmd == "exit"
            ? new PipeEnvelope { Command = PipeCommandKind.ExitDaemon }
            : new PipeEnvelope { Command = PipeCommandKind.SimulationOverride, SimFlag = cmd };

        try
        {
            Stopwatch sw = Stopwatch.StartNew();
            ControlPipeChannel.SendOnceAsync(ControlPipeNames.ManagerToCore, env, connectTimeoutMs: 2500).GetAwaiter().GetResult();

            if (resultFile is not null)
            {
                for (int i = 0; i < 400; i++)
                {
                    Thread.Sleep(40);
                    if (File.Exists(resultFile) && TryReadSharedText(resultFile, out string text))
                    {
                        sw.Stop();
                        Console.WriteLine($"[SIM] ({sw.ElapsedMilliseconds}ms) {text.Trim()}");
                        return 0;
                    }
                }
                Console.WriteLine($"[SIM-TIMEOUT] Timed out after {sw.ElapsedMilliseconds}ms waiting for {Path.GetFileName(resultFile)}");
                return 2;
            }

            sw.Stop();
            Console.WriteLine($"[SIM] Dispatched '{cmd}' in {sw.ElapsedMilliseconds}ms.");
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
