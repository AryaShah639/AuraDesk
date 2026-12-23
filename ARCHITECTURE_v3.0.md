# AuraDesk: Master Execution & Architecture Blueprint (v3.1.0)

* **Document Status:** Definitive Production Reference — Verified & Packaged (`v3.1.0`, Supersedes `v3.0.0`)
* **Target Runtime:** C# 14 on `.NET 10.0 LTS` (`net10.0` / `net10.0-windows` / `net10.0-windows10.0.19041.0`)
* **Target OS:** Windows 10 (`19041+`) & Windows 11 (Hardened & Verified on `24H2` / `25H2` / `26H2`, Build `26100+` / `26300`)
* **Design System:** **Field Chromatic** Tactile Instrument UI (WCAG-AA contrast, 20 vector glyphs, 3-destination human workflow)

---

## 1. Project Identity, Vision & Verified Production SLAs

* **Working Codename:** AuraDesk
* **Primary Target Hardware:** Modern Windows laptops — hybrid GPU topologies (Intel/AMD iGPU + NVIDIA/AMD dGPU with Optimus / Advanced Optimus / MUX switches), high-DPI panels (`125%–250%` scaling), Dynamic Refresh Rate (`60Hz–240Hz`) displays, OLED panels, and multi-monitor USB-C/HDMI setups.
* **Core Product Vision:** A laptop-first, tactile live wallpaper and ambient desktop instrument delivering hardware-accelerated WebGL2 and video motion when desired while dropping to **0% continuous GPU, 0 Chromium processes, and `< 10 MB` daemon RAM** on battery power, session lock, or Modern Standby — with persistent Smoked-Glass Desktop Clock continuity across AC and Battery.

### 1.1 Deterministic Desktop Z-Order Stack (`Progman` / `WorkerW`)

```text
SHELLDLL_DefView (Desktop Icons — Always Interactive)
  └── AuraDesk_DesktopHudWnd (Click-Through UpdateLayeredWindow Clock & Battery Pill — AC & Battery)
        └── AuraDesk_WebSurfaceWnd (WebView2 Live Scene / Video — AC Live Only)
              └── AuraDesk_DesktopHostWnd (Zero-Retention Skia Backdrop & Crossfade Underlay)
                    └── WorkerW (Pushed to HWND_BOTTOM)
```

### 1.2 Solution Root & Build Commands

```powershell
# 1. Strict Zero-Warning Build
dotnet build E:\DevDrive\AuraDesk\AuraDesk.slnx -warnaserror

# 2. Hermetic Regression Suite (Zero touches to %LocalAppData%\AuraDesk)
pwsh -NoProfile -File .\tools\Invoke-HermeticRegressionSuite.ps1

# 3. Production ReadyToRun win-x64 Packaging
pwsh -NoProfile -File .\build-release.ps1 -Version "3.1.0"
```
