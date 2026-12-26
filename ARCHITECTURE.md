# AuraDesk Architecture Reference (v3.1.2)

* **Runtime:** C# 14 on `.NET 10.0` (`net10.0` / `net10.0-windows` / `net10.0-windows10.0.19041.0`)
* **Target OS:** Windows 10 (`19041+`) & Windows 11 (`24H2` / `25H2` / `26H2`)
* **Packaging:** Self-contained `win-x64` ReadyToRun via Velopack (`Setup.exe` & `Portable.zip`)

---

## 1. Process Isolation & Fault Boundaries

| Binary | Lifetime | Responsibility |
|---|---|---|
| `AuraDesk.Core.exe` | Always-on (`EcoQoS`) | Pure Win32/GDI/COM daemon (`0` WinRT DLLs), 64-tile DWM occlusion, Job Object guard, Living Still & Focus Hub renderer. |
| `AuraDesk.Worker.Web.exe` | AC-live only | Out-of-process WebView2 host mapped to `https://{token}.auradesk.local/` inside a kill-on-close Win32 Job Object. |
| `AuraDesk.Manager.exe` | On-demand UI | Untrimmed WPF (`FluentWindow`) Studio, WinRT `MediaComposition` video optimizer, and dynamic property inspector. |

---

## 2. Desktop Shell Z-Order Hierarchy

```text
SHELLDLL_DefView (Explorer Desktop Icons - Always Interactive)
  \-- AuraDesk_WebSurfaceWnd (Layered Child WebView2 Scene / Video + Smoked-Glass HUD - AC Live)
        \-- AuraDesk_DesktopHostWnd (Zero-Retention Skia/GDI Backdrop + Battery Living Still HUD)
              \-- Explorer WorkerW / Progman (Hard Z-Stop Boundary in GridOcclusionMonitor)
```

---

## 3. IPC & Persistence Contracts

* **Named Pipes (`ControlPipeChannel`):** Length-prefixed UTF-8 `PipeEnvelope` frames serialized via `AuraDeskPipeJsonContext` (`AuraDesk_Ctrl_MgrToCore`, `AuraDesk_Ctrl_CoreToWeb`, `AuraDesk_Ctrl_WebToCore`).
* **Zero-Disk Live Slider Conflation (`PropertyDeltaConflator`):** Coalesces UI edits at `60 Hz` (`16 ms`) over IPC and writes atomically to `config.json` (`ConfigStore.SaveAtomic`) only when drag completes.
* **Shared Telemetry (`TelemetryMmfStore`):** Lock-free SeqLock memory-mapped snapshot (`RuntimeStatusSnapshot`) polled by Studio at `2 Hz`.

---

## 4. Verification & Release Commands

```powershell
# 1. Zero-warning solution build
dotnet build AuraDesk.slnx -warnaserror

# 2. 4-Gate + 7-Point Adversarial Hermetic Suite (isolated via AURADESK_PROFILE_DIR)
pwsh -NoProfile -File .\tools\Invoke-HermeticRegressionSuite.ps1

# 3. Production win-x64 ReadyToRun packaging
pwsh -NoProfile -File .\build-release.ps1 -Version "3.1.2"
```
