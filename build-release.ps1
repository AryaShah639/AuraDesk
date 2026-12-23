param(
    [string]$Version = "3.1.0"
)

$ErrorActionPreference = "Stop"
Set-Location $PSScriptRoot

$StageDir   = Join-Path $PSScriptRoot "artifacts\publish"
$ReleaseDir = Join-Path $PSScriptRoot "Releases"

if (Test-Path $StageDir)   { Remove-Item $StageDir -Recurse -Force }
if (Test-Path $ReleaseDir) { Remove-Item $ReleaseDir -Recurse -Force }
New-Item -ItemType Directory -Force -Path $StageDir, $ReleaseDir | Out-Null

Write-Host "[1/4] Publishing AuraDesk.Core (Release win-x64, R2R)..." -ForegroundColor Cyan
dotnet publish AuraDesk.Core\AuraDesk.Core.csproj -c Release -r win-x64 --self-contained true -p:PublishReadyToRun=true -p:PublishTrimmed=false -o $StageDir
if ($LASTEXITCODE -ne 0) { throw "Core publish failed!" }

Write-Host "[2/4] Publishing AuraDesk.Worker.Web (Release win-x64, R2R)..." -ForegroundColor Cyan
dotnet publish AuraDesk.Worker.Web\AuraDesk.Worker.Web.csproj -c Release -r win-x64 --self-contained true -p:PublishReadyToRun=true -p:PublishTrimmed=false -o $StageDir
if ($LASTEXITCODE -ne 0) { throw "Worker.Web publish failed!" }

Write-Host "[3/4] Publishing AuraDesk.Manager (Release win-x64, R2R, Untrimmed WPF)..." -ForegroundColor Cyan
dotnet publish AuraDesk.Manager\AuraDesk.Manager.csproj -c Release -r win-x64 --self-contained true -p:PublishReadyToRun=true -p:PublishTrimmed=false -o $StageDir
if ($LASTEXITCODE -ne 0) { throw "Manager publish failed!" }

Write-Host "[4/4] Packing Per-User x64 Setup.exe & Portable.zip via Velopack (vpk)..." -ForegroundColor Cyan
cmd /c "vpk pack --packId AuraDesk --packVersion $Version --runtime win-x64 --packDir `"$StageDir`" --mainExe AuraDesk.Manager.exe --packTitle `"AuraDesk Live Desktop`" --outputDir `"$ReleaseDir`" --yes --skip-updates"
if ($LASTEXITCODE -ne 0) { throw "vpk pack failed!" }

Get-ChildItem $ReleaseDir | Select-Object Name, @{N="SizeMB";E={[math]::Round($_.Length / 1MB, 2)}} | Format-Table -AutoSize
