param(
    [switch]$SkipBuild,
    [switch]$NoRestoreLiveDaemon
)

$ErrorActionPreference = 'Stop'
$repoRoot = Split-Path $PSScriptRoot -Parent
Set-Location $repoRoot

$liveCfg = Join-Path $env:LOCALAPPDATA 'AuraDesk\config.json'
$liveExisted = Test-Path $liveCfg
$liveTicksBefore = if ($liveExisted) { (Get-Item $liveCfg).LastWriteTimeUtc.Ticks } else { 0L }
$liveHashBefore  = if ($liveExisted) { (Get-FileHash $liveCfg -Algorithm SHA256).Hash } else { '' }

$existingLiveCoreExe = $null
$runningCore = Get-Process AuraDesk.Core -ErrorAction SilentlyContinue | Select-Object -First 1
if ($runningCore -and $runningCore.Path) {
    $existingLiveCoreExe = $runningCore.Path
}

Get-Process AuraDesk.Core, AuraDesk.Worker.Web, AuraDesk.Manager -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
Start-Sleep -Milliseconds 350

if (-not $SkipBuild) {
    Write-Host '[Gate 1/4] Building AuraDesk.slnx (-warnaserror)...' -ForegroundColor Cyan
    & dotnet build (Join-Path $repoRoot 'AuraDesk.slnx') -warnaserror -nologo -v quiet
    if ($LASTEXITCODE -ne 0) { throw 'Zero-warning solution build failed!' }
}

$coreExe = Join-Path $repoRoot 'AuraDesk.Core\bin\Debug\net10.0-windows\AuraDesk.Core.exe'
$mgrExe  = Join-Path $repoRoot 'AuraDesk.Manager\bin\Debug\net10.0-windows10.0.19041.0\AuraDesk.Manager.exe'

function Wait-CorePipeReady([System.Diagnostics.Process]$proc) {
    for ($i = 0; $i -lt 60; $i++) {
        if ($proc.HasExited) {
            throw "AuraDesk.Core.exe exited prematurely with code $($proc.ExitCode)!"
        }
        $hasPipe = [System.IO.Directory]::GetFiles('\\.\pipe\') | Where-Object { $_ -like '*AuraDesk_Ctrl_MgrToCore*' }
        if ($hasPipe) {
            $st = (& $coreExe --sim status 2>$null | Out-String).Trim()
            if ($LASTEXITCODE -eq 0 -and $st -match 'PID=') {
                return
            }
        }
        Start-Sleep -Milliseconds 200
    }
    throw 'Timed out waiting for AuraDesk.Core.exe IPC pipe readiness!'
}

function Wait-ReadyDomState([string]$expectedWpId) {
    $latest = ''
    for ($attempt = 0; $attempt -lt 32; $attempt++) {
        Start-Sleep -Milliseconds 280
        $latest = (& $coreExe --sim dump-web-state | Out-String).Trim()
        if ($latest -match 'fps=[0-9]' -and $latest -match ('Wp=' + [regex]::Escape($expectedWpId))) {
            Start-Sleep -Milliseconds 120
            return (& $coreExe --sim dump-web-state | Out-String).Trim()
        }
    }
    return $latest
}

$hermeticDir = Join-Path $env:TEMP ('AuraDesk_RegSuite_' + [guid]::NewGuid().ToString('N').Substring(0, 8))
New-Item -ItemType Directory -Path $hermeticDir -Force | Out-Null
$prevProfile = $env:AURADESK_PROFILE_DIR

try {
    $env:AURADESK_PROFILE_DIR = $hermeticDir
    $logsDir = Join-Path $hermeticDir 'Logs'

    Write-Host '[Gate 2/4] Running Studio, Compact Display Fit, Starter Labels/Posters, Real H.264 Synthesis, HSL Color & Import Safety...' -ForegroundColor Cyan
    $mgrProc = Start-Process -FilePath $mgrExe -ArgumentList '--run-regression-suite' -PassThru
    if (-not $mgrProc.WaitForExit(25000)) {
        Stop-Process -Id $mgrProc.Id -Force -ErrorAction SilentlyContinue
        $lastStage = if (Test-Path (Join-Path $logsDir 'studio_regression.txt')) { Get-Content (Join-Path $logsDir 'studio_regression.txt') -Raw } else { 'NO_REPORT' }
        throw "Manager regression runner timed out at: $lastStage"
    }

    $studioReportFile = Join-Path $logsDir 'studio_regression.txt'
    if (-not (Test-Path $studioReportFile)) { throw "studio_regression.txt was not written! ExitCode=$($mgrProc.ExitCode)" }
    $studioReport = (Get-Content $studioReportFile -Raw).Trim()
    Write-Host "  -> $studioReport" -ForegroundColor Green
    if (-not $studioReport.StartsWith('PASS|')) { throw "Studio regression failed: $studioReport" }

    Get-Process AuraDesk.Core, AuraDesk.Worker.Web, AuraDesk.Manager -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
    Start-Sleep -Milliseconds 250

    Write-Host '[Gate 3/4] Verifying Live WebView2 Replay, Cursor Bridge, Pipe Deltas, Clock Suppression, Job Reap & Real H.264 Decode...' -ForegroundColor Cyan
    $libDir = Join-Path $hermeticDir 'Library'
    New-Item -ItemType Directory -Path $libDir -Force | Out-Null

    $shaderDir = Join-Path $libDir 'pkg_probe01'
    New-Item -ItemType Directory -Path $shaderDir -Force | Out-Null
    [IO.File]::WriteAllText((Join-Path $shaderDir 'auradesk.json'), '{"title":"Probe Shader","entryFile":"index.html","targetFps":30,"isInteractive":true}')
    [IO.File]::WriteAllText((Join-Path $shaderDir 'Properties.json'), '{"accentColor":{"type":"color","text":"Accent","value":"#FF5A36"},"gridMode":{"type":"dropdown","text":"Mode","value":0,"items":["Minimal","Ultra"]}}')
    [IO.File]::WriteAllText((Join-Path $shaderDir 'index.html'), '<!DOCTYPE html><html><body style="margin:0;background:#0b0e13"><script>window.__regProbe={};window.auraPropertyListener=(k,v)=>{window.__regProbe[k]=v;};window.auraCursorListener=(x,y,nx,ny,act)=>{window.__regProbe.cur=nx.toFixed(2)+":"+ny.toFixed(2)+":"+act;};window.addEventListener("mousemove",e=>{window.__regProbe.mm=e.clientX+":"+e.clientY;});window.addEventListener("mouseleave",()=>{window.__regProbe.ml="true";});</script></body></html>')

    $vidDir = Join-Path $libDir 'wp_vid01'
    New-Item -ItemType Directory -Path $vidDir -Force | Out-Null
    $realProbeMp4 = Join-Path $hermeticDir 'gate3_real_probe.mp4'
    if (-not (Test-Path $realProbeMp4)) { throw 'gate3_real_probe.mp4 missing from Gate 2!' }
    Copy-Item $realProbeMp4 (Join-Path $vidDir 'media.mp4') -Force

    $cfgObj = @{
        schemaVersion = 3
        monitorLayout = 'Clone'
        powerMode = 'Automatic'
        batteryPolicy = 'EcoStillOnBattery'
        defaultWallpaperId = 'probe01'
        showBatteryClockOverlay = $true
        showBatteryPillOverlay = $true
        wallpapers = @(
            @{
                id = 'probe01'
                title = 'Probe Shader'
                folderPath = $shaderDir
                entryFile = 'index.html'
                kind = 'Web'
                isInteractive = $true
                targetFps = 30
                brightnessPercent = 120
                contrastPercent = 100
                saturationPercent = 100
                dimOverlayPercent = 40
                properties = @{
                    accentColor = @{ key = 'accentColor'; label = 'Accent'; kind = 'Color'; value = '#3898FF'; defaultValue = '#FF5A36' }
                    gridMode    = @{ key = 'gridMode'; label = 'Mode'; kind = 'Dropdown'; value = 'Ultra'; defaultValue = 'Minimal'; options = @('Minimal','Ultra') }
                }
            },
            @{
                id = 'vid01'
                title = 'Real H264 Preserved Audio Video'
                folderPath = $vidDir
                entryFile = 'media.mp4'
                kind = 'Video'
                isInteractive = $false
                fitMode = 'Contain'
                enableAcAudio = $true
                acVolume = 0.75
                isLaptopOptimized = $true
                hasPreservedAudio = $true
                targetFps = 30
                brightnessPercent = 100
                contrastPercent = 100
                saturationPercent = 100
                dimOverlayPercent = 25
                properties = @{}
            }
        )
    }
    $cfgPath = Join-Path $hermeticDir 'config.json'
    ($cfgObj | ConvertTo-Json -Depth 12) | Set-Content -Path $cfgPath -Encoding UTF8

    $coreProc = Start-Process -FilePath $coreExe -PassThru -WindowStyle Hidden
    Wait-CorePipeReady $coreProc

    # Blind Spot #1: Audit real GridOcclusionMonitor BEFORE applying --sim unoccluded
    $coldRealOcc = (& $coreExe --sim eval-real-occlusion | Out-String).Trim()
    Write-Host "  -> Cold-Start Real Shell Boundary Audit: $coldRealOcc" -ForegroundColor Green
    if ($coldRealOcc -notmatch 'PASS\|' -or $coldRealOcc -notmatch 'ShellZStopHit=True' -or $coldRealOcc -notmatch 'ShellSelfTiles=0') {
        throw "Cold-start real desktop shell Z-stop failed: $coldRealOcc"
    }

    & $coreExe --sim unoccluded | Out-Null
    & $coreExe --sim ac | Out-Null

    $domInitial = Wait-ReadyDomState 'probe01'
    Write-Host "  -> Initial Load DOM: $domInitial" -ForegroundColor Green
    if ($domInitial -notmatch '#3898FF' -or $domInitial -notmatch 'Ultra' -or $domInitial -notmatch 'hudVis=true' -or $domInitial -notmatch 'CurTimer=True' -or $domInitial -notmatch 'brightness\((120%|1\.2)\)' -or $domInitial -notmatch 'dim=0\.4') {
        throw "Saved custom properties, CurTimer=True, HUD clock, or visual filters failed on initial load! DOM=$domInitial"
    }

    # Blind Spot #3A: Run --sim verify-job WHILE Worker.Web & msedgewebview2 are actively running
    $liveJobCheck = (& $coreExe --sim verify-job | Out-String).Trim()
    Write-Host "  -> Live Atomic Job Guard: $liveJobCheck" -ForegroundColor Green
    if ($liveJobCheck -notmatch 'WorkerPID=([1-9]\d*)\(InJob=True\)' -or $liveJobCheck -notmatch 'BrowserPID=([1-9]\d*)\(InJob=True\)') {
        throw "Worker or Browser process missing from atomic Job Object! $liveJobCheck"
    }
    $trackedBrowserPid = [int]([regex]::Match($liveJobCheck, 'BrowserPID=(\d+)').Groups[1].Value)

    # Blind Spot #6 + Cursor Bridge: Live UpdatePropertyDelta + Desktop Cursor Dispatch & Release + Clock Suppression + Foreign Isolation
    & $coreExe --sim prop probe01 accentColor '#2AD88E' | Out-Null
    & $coreExe --sim prop probe01 __aura_suppress_clock true | Out-Null
    & $coreExe --sim prop probe01 __aura_cursor_sim '0.25,0.75,true' | Out-Null
    & $coreExe --sim prop vid01 accentColor '#FF0000' | Out-Null
    Start-Sleep -Milliseconds 160
    & $coreExe --sim prop probe01 __aura_cursor_sim '0.25,0.75,false' | Out-Null
    Start-Sleep -Milliseconds 160
    $domLiveMutated = (& $coreExe --sim dump-web-state | Out-String).Trim()
    Write-Host "  -> Live Pipe Delta + Cursor Bridge + Clock Suppression DOM: $domLiveMutated" -ForegroundColor Green
    if ($domLiveMutated -notmatch '#2AD88E' -or $domLiveMutated -match '#FF0000' -or $domLiveMutated -notmatch 'hudVis=false' -or $domLiveMutated -notmatch '0\.25:0\.75:false' -or $domLiveMutated -notmatch 'ml\\":\\"true') {
        throw "Live UpdatePropertyDelta, cursor dispatch/release, foreign isolation, or clock suppression failed! DOM=$domLiveMutated"
    }
    & $coreExe --sim prop probe01 __aura_suppress_clock false | Out-Null

    $cfgReload = Get-Content $cfgPath -Raw | ConvertFrom-Json -Depth 15
    $cfgReload.wallpapers[0].targetFps = 60
    ($cfgReload | ConvertTo-Json -Depth 15) | Set-Content -Path $cfgPath -Encoding UTF8

    $ewh = [System.Threading.EventWaitHandle]::OpenExisting('Local\AuraDesk_ReloadConfig')
    [void]$ewh.Set(); $ewh.Dispose()

    $dom60 = ''
    for ($k = 0; $k -lt 20; $k++) {
        $dom60 = Wait-ReadyDomState 'probe01'
        if ($dom60 -match 'fps=16\.7') { break }
        Start-Sleep -Milliseconds 220
    }
    Write-Host "  -> Post 60FPS Switch DOM: $dom60" -ForegroundColor Green
    if ($dom60 -notmatch 'fps=16\.7' -or $dom60 -notmatch '#3898FF' -or $dom60 -notmatch 'Ultra' -or $dom60 -notmatch 'hudVis=true') {
        throw "Custom properties or HUD clock reset after 30->60 FPS reload! DOM=$dom60"
    }

    # Blind Spot #3B: Battery transition -> Job Object reap < 500 ms SLA + zero Worker.Web AND zero msedgewebview2 orphans
    & $coreExe --sim battery | Out-Null
    $e2eSw = [Diagnostics.Stopwatch]::StartNew()
    for ($r = 0; $r -lt 250; $r++) {
        $wAny = Get-Process AuraDesk.Worker.Web -ErrorAction SilentlyContinue
        $bAlive = Get-Process -Id $trackedBrowserPid -ErrorAction SilentlyContinue
        if (-not $wAny -and -not $bAlive) { break }
        Start-Sleep -Milliseconds 10
    }
    $e2eSw.Stop()

    if (Get-Process AuraDesk.Worker.Web -ErrorAction SilentlyContinue) { throw 'Worker.Web survived battery reap!' }
    if (Get-Process -Id $trackedBrowserPid -ErrorAction SilentlyContinue) { throw "Orphaned msedgewebview2 BrowserPID=$trackedBrowserPid survived battery reap!" }

    $postReapJob = (& $coreExe --sim verify-job | Out-String).Trim()
    if ($postReapJob -notmatch 'LastReapMs=([0-9\.]+)') { throw "verify-job missing LastReapMs: $postReapJob" }
    $daemonReapMs = [double]([regex]::Match($postReapJob, 'LastReapMs=([0-9\.]+)').Groups[1].Value)
    Write-Host "  -> Battery Worker+Browser Reap: JobReap=$daemonReapMs ms (< 500 ms SLA) | E2E=$($e2eSw.ElapsedMilliseconds) ms | 0 msedgewebview2 orphans | $postReapJob" -ForegroundColor Green
    if ($daemonReapMs -le 0.0 -or $daemonReapMs -ge 500.0) { throw "Daemon Job Object reap breached 500 ms SLA: $daemonReapMs ms" }

    # Blind Spot #5: Real H.264 MP4 frame decode + Preserved Audio + Contain Fit + CurTimer=False on non-interactive video
    $cfgReload.defaultWallpaperId = 'vid01'
    ($cfgReload | ConvertTo-Json -Depth 15) | Set-Content -Path $cfgPath -Encoding UTF8
    $ewh2 = [System.Threading.EventWaitHandle]::OpenExisting('Local\AuraDesk_ReloadConfig')
    [void]$ewh2.Set(); $ewh2.Dispose()
    & $coreExe --sim ac | Out-Null

    $domVid = ''
    for ($vAttempt = 0; $vAttempt -lt 20; $vAttempt++) {
        $domVid = Wait-ReadyDomState 'vid01'
        if ($domVid -match 'vw=320;vh=180;rs=[234]') { break }
        Start-Sleep -Milliseconds 220
    }
    Write-Host "  -> Real H.264 Decode + Audio + CurTimer=False DOM: $domVid" -ForegroundColor Green
    if ($domVid -notmatch 'WvMuted=False' -or $domVid -notmatch 'CurTimer=False' -or $domVid -notmatch 'muted=false;vol=0\.75;vw=320;vh=180;rs=[234]' -or $domVid -notmatch 'fit=contain' -or $domVid -notmatch 'hudVis=true') {
        throw "Real H.264 video decode, CurTimer=False guard, audio/volume, FitMode, or HUD clock failed! DOM=$domVid"
    }

    Write-Host '[Gate 4/4] Verifying Z-Order, Real 64/64 Occlusion, SoftFreeze + DeepSuspend -> Wake Cycle, Numeric 4K RAM (<25MB) & Focus Wake (<16ms)...' -ForegroundColor Cyan

    $hierCheck = (& $coreExe --sim inspect-desktop | Out-String).Trim()
    $webPos = $hierCheck.IndexOf('AuraDesk_WebSurfaceWnd')
    $hstPos = $hierCheck.IndexOf('AuraDesk_DesktopHostWnd')
    if ($webPos -lt 0 -or $hstPos -lt 0 -or -not ($webPos -lt $hstPos)) {
        throw "Z-Order check failed (WebSurface must sit above DesktopHost): $hierCheck"
    }

    if (-not ('AuraWin32NativeCover' -as [type])) {
        Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;

public static class AuraWin32NativeCover {
    [StructLayout(LayoutKind.Sequential)]
    public struct MSG {
        public IntPtr hwnd;
        public uint message;
        public UIntPtr wParam;
        public IntPtr lParam;
        public uint time;
        public int ptX;
        public int ptY;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct RECT {
        public int Left, Top, Right, Bottom;
    }

    [DllImport("user32.dll")] private static extern IntPtr SetThreadDpiAwarenessContext(IntPtr dpiContext);
    [DllImport("user32.dll")] private static extern int GetSystemMetrics(int nIndex);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateWindowExW(
        uint dwExStyle, string lpClassName, string lpWindowName, uint dwStyle,
        int x, int y, int nWidth, int nHeight,
        IntPtr hWndParent, IntPtr hMenu, IntPtr hInstance, IntPtr lpParam);
    [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);
    [DllImport("user32.dll")] private static extern bool UpdateWindow(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(
        IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);
    [DllImport("user32.dll")] private static extern bool DestroyWindow(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern bool PeekMessageW(
        out MSG lpMsg, IntPtr hWnd, uint wMsgFilterMin, uint wMsgFilterMax, uint wRemoveMsg);
    [DllImport("user32.dll")] private static extern bool TranslateMessage(ref MSG lpMsg);
    [DllImport("user32.dll")] private static extern IntPtr DispatchMessageW(ref MSG lpMsg);
    [DllImport("user32.dll")] private static extern int IsWindowVisible(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);
    [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(
        IntPtr hwnd, uint dwAttribute, out int pvAttribute, uint cbAttribute);

    public static IntPtr CreateFullVirtualScreenCover() {
        try { SetThreadDpiAwarenessContext(new IntPtr(-4)); } catch { }
        int vx = GetSystemMetrics(76);
        int vy = GetSystemMetrics(77);
        int vw = GetSystemMetrics(78);
        int vh = GetSystemMetrics(79);
        if (vw <= 0) vw = GetSystemMetrics(0);
        if (vh <= 0) vh = GetSystemMetrics(1);

        uint exStyle = 0x08000088u; // WS_EX_TOPMOST | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE
        uint style   = 0x80000004u; // WS_POPUP | SS_BLACKRECT
        IntPtr hwnd = CreateWindowExW(exStyle, "STATIC", "AuraDeskGate4Cover", style, vx, vy, vw, vh, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
        if (hwnd != IntPtr.Zero) {
            ShowWindow(hwnd, 4); // SW_SHOWNOACTIVATE
            SetWindowPos(hwnd, new IntPtr(-1), vx, vy, vw, vh, 0x0010u | 0x0040u);
            UpdateWindow(hwnd);
            PumpMessages();
        }
        return hwnd;
    }

    public static void PumpMessages() {
        MSG msg;
        while (PeekMessageW(out msg, IntPtr.Zero, 0, 0, 1)) {
            TranslateMessage(ref msg);
            DispatchMessageW(ref msg);
        }
    }

    public static string DescribeState(IntPtr hwnd) {
        if (hwnd == IntPtr.Zero) return "HWND=0";
        int vis = IsWindowVisible(hwnd);
        int cloaked = 0;
        DwmGetWindowAttribute(hwnd, 14u, out cloaked, 4u);
        RECT r;
        GetWindowRect(hwnd, out r);
        return string.Format("HWND=0x{0:X};Vis={1};Cloaked={2};Rect={3},{4},{5}x{6}",
            hwnd.ToInt64(), vis, cloaked, r.Left, r.Top, r.Right - r.Left, r.Bottom - r.Top);
    }

    public static void DestroyCover(IntPtr hwnd) {
        if (hwnd != IntPtr.Zero) {
            DestroyWindow(hwnd);
            PumpMessages();
        }
    }
}
'@
    }

    $coverHwnd = [AuraWin32NativeCover]::CreateFullVirtualScreenCover()
    try {
        for ($p = 0; $p -lt 4; $p++) {
            [AuraWin32NativeCover]::PumpMessages()
            Start-Sleep -Milliseconds 40
        }
        $coverDiag = [AuraWin32NativeCover]::DescribeState($coverHwnd)
        $fullOccCheck = (& $coreExe --sim eval-real-occlusion | Out-String).Trim()
        Write-Host "  -> Real 64/64 Cover Window Audit ($coverDiag): $fullOccCheck" -ForegroundColor Green
        if ($fullOccCheck -notmatch 'LiveTiles=64' -or $fullOccCheck -notmatch 'LiveTier=DeepSuspend') {
            throw "Real desktop 64/64 fullscreen window failed to register DeepSuspend ($coverDiag): $fullOccCheck"
        }
    } finally {
        [AuraWin32NativeCover]::DestroyCover($coverHwnd)
    }

    # Blind Spot #4: Test BOTH SoftFreeze AND DeepSuspend (TrySuspendAsync) -> Unoccluded instant wake cycle
    & $coreExe --sim occluded-soft | Out-Null
    Start-Sleep -Milliseconds 450
    $domSoft = (& $coreExe --sim dump-web-state | Out-String).Trim()
    if ($domSoft -notmatch 'Tier=SoftFreeze' -or $domSoft -notmatch 'CurTimer=False' -or $domSoft -notmatch 'frozen=true') {
        throw "SoftFreeze failed to freeze WebView2 DOM or disarm CurTimer: $domSoft"
    }

    & $coreExe --sim occluded-deep | Out-Null
    Start-Sleep -Milliseconds 650
    $domDeep = (& $coreExe --sim dump-web-state | Out-String).Trim()
    Write-Host "  -> DeepSuspend State: $domDeep" -ForegroundColor Green
    if ($domDeep -notmatch 'Tier=DeepSuspend' -or $domDeep -notmatch 'CurTimer=False' -or $domDeep -notmatch 'suspended=true') {
        throw "DeepSuspend failed to enter suspended state: $domDeep"
    }

    & $coreExe --sim unoccluded | Out-Null
    Start-Sleep -Milliseconds 400
    $domWoke = (& $coreExe --sim dump-web-state | Out-String).Trim()
    Write-Host "  -> Post-DeepSuspend Wake DOM: $domWoke" -ForegroundColor Green
    if ($domWoke -notmatch 'Tier=Unoccluded' -or $domWoke -notmatch 'frozen=false' -or $domWoke -notmatch 'vw=320') {
        throw "DeepSuspend -> Unoccluded wake failed to resume live DOM/video! DOM=$domWoke"
    }

    # Blind Spot #2: Parse and enforce strict numeric SLA thresholds (< 25.0 MB post-4K RAM & < 16.0 ms Focus wake)
    $auditOut = (& $coreExe --sim honest-audit | Out-String).Trim()
    $focusOut = (& $coreExe --sim gate4-focus | Out-String).Trim()
    Write-Host "  -> $auditOut" -ForegroundColor Green
    Write-Host "  -> $focusOut" -ForegroundColor Green

    if ($auditOut -notmatch 'PASS\|Hermetic=True\|ZeroWinRtDll=True' -or $auditOut -notmatch 'HonestPost4kMB=([0-9\.]+)') {
        throw "Honest RAM audit failed: $auditOut"
    }
    $post4kMb = [double]([regex]::Match($auditOut, 'HonestPost4kMB=([0-9\.]+)').Groups[1].Value)
    if ($post4kMb -ge 25.0) {
        throw "Core Post-4K Working Set breached 25.0 MB SLA: $post4kMb MB"
    }

    if ($focusOut -notmatch 'PASS\|BlockedDuringVideo=True\|FocusPreserved=True\|WakeMs=([0-9\.]+)') {
        throw "Focus wake flags failed: $focusOut"
    }
    $wakeMs = [double]([regex]::Match($focusOut, 'WakeMs=([0-9\.]+)').Groups[1].Value)
    if ($wakeMs -ge 16.0) {
        throw "Focus wake latency breached 16.0 ms SLA: $wakeMs ms"
    }
} finally {
    try { & $coreExe --sim exit 2>$null | Out-Null } catch {}
    Start-Sleep -Milliseconds 350
    Get-Process AuraDesk.Core, AuraDesk.Worker.Web, AuraDesk.Manager -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
    Start-Sleep -Milliseconds 250
    $env:AURADESK_PROFILE_DIR = $prevProfile
    if (Test-Path $hermeticDir) { Remove-Item $hermeticDir -Recurse -Force -ErrorAction SilentlyContinue }
}

if ($liveExisted) {
    $afterItem = Get-Item $liveCfg
    $afterHash = (Get-FileHash $liveCfg -Algorithm SHA256).Hash
    if ($afterItem.LastWriteTimeUtc.Ticks -ne $liveTicksBefore -or $afterHash -ne $liveHashBefore) {
        throw 'CRITICAL: Live %LocalAppData%\AuraDesk\config.json was modified!'
    }
}

if (-not $NoRestoreLiveDaemon) {
    $restoreTarget = if ($existingLiveCoreExe -and (Test-Path $existingLiveCoreExe)) { $existingLiveCoreExe } elseif ($liveExisted -and (Test-Path $coreExe)) { $coreExe } else { $null }
    if ($restoreTarget) {
        $escapedTarget = $restoreTarget.Replace("'", "''")
        $relaunchCmd = "Remove-Item Env:\AURADESK_PROFILE_DIR -ErrorAction SilentlyContinue; Start-Sleep -Milliseconds 1400; if (-not (Get-Process AuraDesk.Core -ErrorAction SilentlyContinue)) { Start-Process -FilePath '$escapedTarget' -ArgumentList '--silent' -WindowStyle Hidden }"
        $psiRestore = [System.Diagnostics.ProcessStartInfo]::new('pwsh')
        $psiRestore.Arguments = "-NoProfile -WindowStyle Hidden -Command `"$relaunchCmd`""
        $psiRestore.UseShellExecute = $true
        $psiRestore.WindowStyle = [System.Diagnostics.ProcessWindowStyle]::Hidden
        [void][System.Diagnostics.Process]::Start($psiRestore)
        Write-Host '[Live Desktop] Scheduled seamless live AuraDesk.Core.exe restore (+1.4s post-ProfileGuard).' -ForegroundColor Cyan
    }
}

Write-Host '[ALL 4 REGRESSION GATES + ALL 7 ADVERSARIAL CHECKS PASSED - 0 LIVE PROFILE TOUCHES]' -ForegroundColor Green
