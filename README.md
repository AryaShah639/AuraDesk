# AuraDesk (v3.1.2)

**A laptop-first, Field Chromatic live wallpaper and ambient desktop instrument for Windows 10 & Windows 11.**

Built on **C# 14 / .NET 10 LTS** with a pure-Win32 background daemon (`AuraDesk.Core.exe`), an isolated multi-head WebView2 renderer (`AuraDesk.Worker.Web.exe`), and an on-demand WPF Studio (`AuraDesk.Manager.exe`).

---

## Verified Automated Benchmarks (`Invoke-HermeticRegressionSuite.ps1`)

Every metric below is measured and enforced automatically by `tools/Invoke-HermeticRegressionSuite.ps1`:

| Metric | Enforced SLA | Verified `v3.1.2` Baseline |
|---|---|---|
| **Closed Studio UI (`AuraDesk.Manager.exe`)** | `0 MB` RAM | **`0 MB` RAM** (exits completely on close) |
| **Always-On Daemon (`AuraDesk.Core.exe`) Post-4K** | `< 25.0 MB` | **`~6.1 MB`** Private Working Set (`ZeroWinRtDll=True`) |
| **Battery / Job Object Worker + Browser Reap** | `< 500.0 ms` | **`~431 ms`** (`0` orphaned `msedgewebview2` processes) |
| **Deep Occlusion (`64/64` Tiles)** | `TrySuspendAsync` | **`TrySuspend=True`** (`0% GPU` behind fullscreen windows) |
| **Compact Laptop Display Fit (`1366x768`)** | `<= WorkArea` | **`1200x669`** (`0` vertical or horizontal clipping) |
| **OLED Focus Chronometer Wake (`Win+Alt+F`)** | `< 16.0 ms` | **`~5.6 ms`** raw-input dismiss (`FocusPreserved=True`) |

---

## Key Highlights

* **Zero-GPU Battery Mode with User Choice:** Automatically pauses motion and paints a crisp smoked-glass desktop clock + 5-bar battery badge + raw-COM Now Playing pill at `0% GPU` when unplugged - or choose *Preview Live (20s)* / *Play Until Battery Saver* in one click.
* **Effortless 3-Destination Studio (*Wallpapers*, *Clock & Focus*, *Preferences*):** Reactive gallery with instant search (`Ctrl+F`), Favorites, `.ZIP`/video/image/HTML drag-and-drop, inline rename (`F2`), and 6-second **Undo** delete protection.
* **In-Place Hardware Video Optimizer (Silent Loop or Preserved Audio):** Resizes heavy 4K clips to native panel dimensions and either bakes a `1.0s` seamless crossfade loop or preserves continuous audio (`Keep Video Audio`).
* **5 Built-In Showcase Scenes:** *Topographic Field* (WebGL2 GLSL), *Solaris Twilight* (WebGL2 GLSL), *Braun Studio Clock*, *Kinetic Dot Matrix*, and *Obsidian Dunes* (`2560x1600` zero-GPU still).
* **Global Shortcuts:** `Win + Alt + F` (25m OLED Focus Chronometer) and `Win + Alt + D` (Toggle Desktop Icons).

---

## Build, Verify & Package

```powershell
# 1. Zero-warning solution build
dotnet build AuraDesk.slnx -warnaserror

# 2. Full 4-Gate + 7-Point Hermetic Regression Suite (0 live profile touches)
pwsh -NoProfile -File .\tools\Invoke-HermeticRegressionSuite.ps1

# 3. Package win-x64 ReadyToRun Setup.exe & Portable.zip via Velopack
pwsh -NoProfile -File .\build-release.ps1 -Version "3.1.2"
```
