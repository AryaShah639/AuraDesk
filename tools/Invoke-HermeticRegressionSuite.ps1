param(
    [switch]$SkipBuild
)

$ErrorActionPreference = 'Stop'
$repoRoot = Split-Path $PSScriptRoot -Parent
Set-Location $repoRoot

$liveCfg = Join-Path $env:LOCALAPPDATA 'AuraDesk\config.json'
$liveExisted = Test-Path $liveCfg
$liveTicksBefore = if ($liveExisted) { (Get-Item $liveCfg).LastWriteTimeUtc.Ticks } else { 0L }
$liveHashBefore  = if ($liveExisted) { (Get-FileHash $liveCfg -Algorithm SHA256).Hash } else { '' }

Get-Process AuraDesk.Core, AuraDesk.Worker.Web, AuraDesk.Manager -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
Start-Sleep -Milliseconds 350

if (-not $SkipBuild) {
    Write-Host '[Gate 1/4] Building AuraDesk.slnx (-warnaserror)...' -ForegroundColor Cyan
    & dotnet build (Join-Path $repoRoot 'AuraDesk.slnx') -warnaserror -nologo -v quiet
    if ($LASTEXITCODE -ne 0) { throw 'Zero-warning solution build failed!' }
}

$coreExe = Join-Path $repoRoot 'AuraDesk.Core\bin\Debug\net10.0-windows\AuraDesk.Core.exe'
$mgrExe  = Join-Path $repoRoot 'AuraDesk.Manager\bin\Debug\net10.0-windows10.0.19041.0\AuraDesk.Manager.exe'

function Wait-ReadyDomState([string]$expectedWpId) {
    $latest = ''
    for ($attempt = 0; $attempt -lt 30; $attempt++) {
        Start-Sleep -Milliseconds 350
        $latest = (& $coreExe --sim dump-web-state | Out-String).Trim()
        if ($latest -match 'Dom=' -and $latest -match ("Wp=" + [regex]::Escape($expectedWpId))) {
            Start-Sleep -Milliseconds 150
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

    Write-Host '[Gate 2/4] Running Studio, Schema, HSL Color, Dropdown & Import Safety checks...' -ForegroundColor Cyan
    $mgrProc = Start-Process -FilePath $mgrExe -ArgumentList '--run-regression-suite' -PassThru
    if (-not $mgrProc.WaitForExit(25000)) {
        Stop-Process -Id $mgrProc.Id -Force -ErrorAction SilentlyContinue
        throw 'Manager regression runner timed out!'
    }

    $studioReportFile = Join-Path $logsDir 'studio_regression.txt'
    if (-not (Test-Path $studioReportFile)) { throw 'studio_regression.txt was not written!' }
    $studioReport = (Get-Content $studioReportFile -Raw).Trim()
    Write-Host "  -> $studioReport" -ForegroundColor Green
    if (-not $studioReport.StartsWith('PASS|')) { throw "Studio regression failed: $studioReport" }

    & $coreExe --sim exit 2>$null | Out-Null
    Start-Sleep -Milliseconds 500
    Get-Process AuraDesk.Core, AuraDesk.Worker.Web -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
    Start-Sleep -Milliseconds 250

    Write-Host '[Gate 3/4] Verifying Live WebView2 DOM Property Replay, Smoked-Glass HUD Clock, FPS Switch, Battery Reap & Video Audio...' -ForegroundColor Cyan
    $libDir = Join-Path $hermeticDir 'Library'
    New-Item -ItemType Directory -Path $libDir -Force | Out-Null

    $shaderDir = Join-Path $libDir 'pkg_probe01'
    New-Item -ItemType Directory -Path $shaderDir -Force | Out-Null
    [IO.File]::WriteAllText((Join-Path $shaderDir 'auradesk.json'), '{"title":"Probe Shader","entryFile":"index.html","targetFps":30}')
    [IO.File]::WriteAllText((Join-Path $shaderDir 'Properties.json'), '{"accentColor":{"type":"color","text":"Accent","value":"#FF5A36"},"gridMode":{"type":"dropdown","text":"Mode","value":0,"items":["Minimal","Ultra"]}}')
    [IO.File]::WriteAllText((Join-Path $shaderDir 'index.html'), '<!DOCTYPE html><html><body style="margin:0;background:#0b0e13"><script>window.__regProbe={};window.auraPropertyListener=(k,v)=>{window.__regProbe[k]=v;};</script></body></html>')

    $vidDir = Join-Path $libDir 'wp_vid01'
    New-Item -ItemType Directory -Path $vidDir -Force | Out-Null
    [IO.File]::WriteAllBytes((Join-Path $vidDir 'media.mp4'), [byte[]]@(0,0,0,24,102,116,121,112,109,112,52,50))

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
                title = 'Audio Probe Video'
                folderPath = $vidDir
                entryFile = 'media.mp4'
                kind = 'Video'
                fitMode = 'Contain'
                enableAcAudio = $true
                acVolume = 0.75
                isLaptopOptimized = $false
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
    Start-Sleep -Milliseconds 1000
    & $coreExe --sim ac | Out-Null
    & $coreExe --sim unoccluded | Out-Null

    $domInitial = Wait-ReadyDomState 'probe01'
    Write-Host "  -> Initial Load DOM: $domInitial" -ForegroundColor Green
    if ($domInitial -notmatch '#3898FF' -or $domInitial -notmatch 'Ultra' -or $domInitial -notmatch 'hudVis=true' -or $domInitial -notmatch 'brightness\(120%\)' -or $domInitial -notmatch 'dim=0\.4') {
        throw "Saved custom properties, HUD clock, or visual filters failed on initial load! DOM=$domInitial"
    }

    $cfgReload = Get-Content $cfgPath -Raw | ConvertFrom-Json -Depth 15
    $cfgReload.wallpapers[0].targetFps = 60
    ($cfgReload | ConvertTo-Json -Depth 15) | Set-Content -Path $cfgPath -Encoding UTF8
    $ewh = [System.Threading.EventWaitHandle]::OpenExisting('Local\AuraDesk_ReloadConfig')
    [void]$ewh.Set(); $ewh.Dispose()
    Start-Sleep -Milliseconds 400

    $dom60 = ''
    for ($k = 0; $k -lt 20; $k++) {
        $dom60 = Wait-ReadyDomState 'probe01'
        if ($dom60 -match 'fps=16\.7') { break }
        Start-Sleep -Milliseconds 250
    }
    Write-Host "  -> Post 60FPS Switch DOM: $dom60" -ForegroundColor Green
    if ($dom60 -notmatch 'fps=16\.7' -or $dom60 -notmatch '#3898FF' -or $dom60 -notmatch 'Ultra' -or $dom60 -notmatch 'hudVis=true') {
        throw "Custom properties or HUD clock reset after 30->60 FPS reload! DOM=$dom60"
    }

    $reapSw = [Diagnostics.Stopwatch]::StartNew()
    & $coreExe --sim battery | Out-Null
    for ($r = 0; $r -lt 20; $r++) {
        if (-not (Get-Process AuraDesk.Worker.Web -ErrorAction SilentlyContinue)) { break }
        Start-Sleep -Milliseconds 35
    }
    $reapSw.Stop()
    if (Get-Process AuraDesk.Worker.Web -ErrorAction SilentlyContinue) { throw 'Worker.Web was not reaped on battery!' }
    Write-Host "  -> Battery Worker Reap: $($reapSw.ElapsedMilliseconds) ms (0 Worker.Web PIDs)" -ForegroundColor Green

    $cfgReload.defaultWallpaperId = 'vid01'
    ($cfgReload | ConvertTo-Json -Depth 15) | Set-Content -Path $cfgPath -Encoding UTF8
    $ewh2 = [System.Threading.EventWaitHandle]::OpenExisting('Local\AuraDesk_ReloadConfig')
    [void]$ewh2.Set(); $ewh2.Dispose()
    & $coreExe --sim ac | Out-Null

    $domVid = Wait-ReadyDomState 'vid01'
    Write-Host "  -> Video Audio, HUD Clock & Contain Fit DOM: $domVid" -ForegroundColor Green
    if ($domVid -notmatch 'WvMuted=False' -or $domVid -notmatch 'muted=false;vol=0\.75' -or $domVid -notmatch 'fit=contain' -or $domVid -notmatch 'hudVis=true') {
        throw "Video audio/volume, FitMode, or HUD clock failed! DOM=$domVid"
    }

    Write-Host '[Gate 4/4] Verifying Desktop Z-Order, Occlusion Freeze, Honest 4K RAM & Focus Wake SLA...' -ForegroundColor Cyan
    $hierCheck = (& $coreExe --sim inspect-desktop | Out-String).Trim()
    $webPos = $hierCheck.IndexOf('AuraDesk_WebSurfaceWnd')
    $hstPos = $hierCheck.IndexOf('AuraDesk_DesktopHostWnd')
    if ($webPos -lt 0 -or $hstPos -lt 0 -or -not ($webPos -lt $hstPos)) {
        throw "Z-Order check failed (WebSurface must sit above DesktopHost): $hierCheck"
    }

    & $coreExe --sim occluded-soft | Out-Null
    Start-Sleep -Milliseconds 500
    $domFrozen = (& $coreExe --sim dump-web-state | Out-String).Trim()
    if ($domFrozen -notmatch 'frozen=true') { throw "SoftFreeze failed to freeze WebView2 DOM: $domFrozen" }
    & $coreExe --sim unoccluded | Out-Null

    $auditOut = (& $coreExe --sim honest-audit | Out-String).Trim()
    $focusOut = (& $coreExe --sim gate4-focus | Out-String).Trim()
    Write-Host "  -> $auditOut" -ForegroundColor Green
    Write-Host "  -> $focusOut" -ForegroundColor Green
    if ($auditOut -notmatch 'PASS\|Hermetic=True\|ZeroWinRtDll=True') { throw "Honest RAM audit failed: $auditOut" }
    if ($focusOut -notmatch 'PASS\|BlockedDuringVideo=True\|FocusPreserved=True') { throw "Focus wake SLA failed: $focusOut" }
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

Write-Host '[ALL 4 REGRESSION GATES PASSED - 0 LIVE PROFILE TOUCHES]' -ForegroundColor Green
