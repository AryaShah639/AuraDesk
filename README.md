# AuraDesk (v3.0.0)

**A laptop-first, Field Chromatic live wallpaper and ambient desktop instrument for Windows 10 & Windows 11.**

Built on **C# 14 / .NET 10 LTS** with a pure-Win32 background daemon (`AuraDesk.Core.exe`), an isolated multi-head WebView2 renderer (`AuraDesk.Worker.Web.exe`), and a closeable WPF Studio (`AuraDesk.Manager.exe`).

---

## Verified Hardware Benchmarks (Windows 11 26H2)

| Metric | Target SLA | Measured v3.0.0 |
|---|---|---|
| **Closed Studio UI (`AuraDesk.Manager.exe`)** | `0 MB` RAM | **`0 MB` RAM** (exits completely on close) |
| **Always-On Daemon (`AuraDesk.Core.exe`) Post-4K** | `< 25.0 MB` | **`5.96 MB`** Private Working Set (`ZeroWinRtDll`) |
| **Battery / Force-Kill Worker Reap** | `< 500 ms` | **`240 ms`** (`0` orphaned Edge processes) |
| **Live Wallpaper Switch Latency** | `< 150 ms` | **`21 ms`** IPC + **`220 ms`** alpha crossfade |
| **In-Place Hardware Video Optimizer** | `>= 50%` load cut | **`93.7%`** pixel-rate reduction, `0.0` loop seam delta |
| **OLED Focus Chronometer Wake (`Win+Alt+F`)** | `< 16.0 ms` | **`1.69 ms`** raw-input dismiss (preserves focus) |

---

## Key Highlights

* **Zero-GPU Battery Mode with User Choice:** Automatically pauses motion and paints a crisp smoked-glass desktop clock + 5-bar battery badge + raw-COM Now Playing pill at `0% GPU` when unplugged — or choose *Preview Live (20s)* / *Play Until Battery Saver* in one click.
* **Effortless 3-Destination Studio (*Wallpapers*, *Clock & Focus*, *Preferences*):** Reactive MVVM gallery with instant search (`Ctrl+F`), Favorites, `.ZIP`/video/image drag-and-drop, inline rename (`F2`), and 6-second **Undo** delete protection.
* **In-Place Hardware Video Optimizer:** Resizes heavy 4K clips to native panel dimensions and bakes a head-trimmed `1.0s` seamless crossfade loop in the background with zero duplicate clutter.
* **5 Built-In Showcase Scenes:** *Topographic Field* (WebGL2 GLSL), *Solaris Twilight* (WebGL2 GLSL), *Braun Studio Clock*, *Kinetic Dot Matrix*, and *Obsidian Dunes* (`2560x1600` zero-GPU still).
* **Global Shortcuts:** `Win + Alt + F` (25m OLED Focus Chronometer) and `Win + Alt + D` (Toggle Desktop Icons).

---

## Build & Package

```powershell
dotnet build AuraDesk.slnx -warnaserror
powershell -NoProfile -ExecutionPolicy Bypass -File .\build-release.ps1 -Version "3.0.0"
```

Full architectural details live in [`ARCHITECTURE_v3.0.md`](./ARCHITECTURE_v3.0.md).