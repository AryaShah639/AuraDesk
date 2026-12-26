param(
    [switch]$Watch,
    [switch]$Undo,
    [string]$RepoRoot = ''
)

$ErrorActionPreference = 'Stop'
if ([string]::IsNullOrWhiteSpace($RepoRoot)) {
    $RepoRoot = Split-Path $PSScriptRoot -Parent
}
$backupRoot = Join-Path $env:TEMP 'AuraDesk_StepBackup'
$backupFilesDir = Join-Path $backupRoot 'files'
$backupManifestPath = Join-Path $backupRoot 'manifest.json'
$liveConfigPath = Join-Path $env:LOCALAPPDATA 'AuraDesk\config.json'

function Get-LiveConfigStamp {
    if (-not (Test-Path $liveConfigPath)) {
        return [pscustomobject]@{ Exists = $false; Ticks = 0L; Hash = '' }
    }
    $item = Get-Item $liveConfigPath
    $hash = (Get-FileHash -Path $liveConfigPath -Algorithm SHA256).Hash
    return [pscustomobject]@{ Exists = $true; Ticks = $item.LastWriteTimeUtc.Ticks; Hash = $hash }
}

if ($Undo) {
    if (-not (Test-Path $backupManifestPath)) {
        Write-Host '[AuraStep] No backup manifest found to undo.' -ForegroundColor Yellow
        return
    }
    $m = Get-Content $backupManifestPath -Raw | ConvertFrom-Json
    foreach ($entry in $m.entries) {
        $target = Join-Path $RepoRoot $entry.relPath
        if ($entry.existed) {
            $src = Join-Path $backupFilesDir $entry.backupName
            $dir = Split-Path $target -Parent
            if (-not (Test-Path $dir)) { New-Item -ItemType Directory -Path $dir -Force | Out-Null }
            Copy-Item $src $target -Force
        } elseif (Test-Path $target) {
            Remove-Item $target -Force
        }
    }
    $msg = "# AURADESK-RECEIPT`nUNDONE Step: $($m.stepId)"
    Set-Clipboard -Value $msg
    Write-Host "[AuraStep] Rolled back $($m.stepId) cleanly (receipt copied to clipboard)." -ForegroundColor Green
    return
}

function Invoke-BoundedPowerShellTest([string]$scriptBody, [string]$workingDir, [string]$hermeticProfileDir, [int]$timeoutSec = 90) {
    $psi = [System.Diagnostics.ProcessStartInfo]::new('pwsh')
    $psi.ArgumentList.Add('-NoProfile')
    $psi.ArgumentList.Add('-NonInteractive')
    $psi.ArgumentList.Add('-Command')
    $psi.ArgumentList.Add($scriptBody)
    $psi.WorkingDirectory = $workingDir
    $psi.UseShellExecute = $false
    $psi.CreateNoWindow = $true
    $psi.RedirectStandardOutput = $true
    $psi.RedirectStandardError = $true
    $psi.Environment['AURADESK_PROFILE_DIR'] = $hermeticProfileDir

    $proc = [System.Diagnostics.Process]::new()
    $proc.StartInfo = $psi

    $sw = [System.Diagnostics.Stopwatch]::StartNew()
    $timedOut = $false
    try {
        [void]$proc.Start()
        $outTask = $proc.StandardOutput.ReadToEndAsync()
        $errTask = $proc.StandardError.ReadToEndAsync()

        $limitMs = [Math]::Max(5, $timeoutSec) * 1000L
        while (-not $proc.WaitForExit(200)) {
            if ($sw.ElapsedMilliseconds -ge $limitMs) {
                $timedOut = $true
                break
            }
        }

        if ($timedOut) {
            try { $proc.Kill($true) } catch {}
        }

        [void][System.Threading.Tasks.Task]::WaitAll(@($outTask, $errTask), 1500)
        $stdOut = if ($outTask.Status -eq [System.Threading.Tasks.TaskStatus]::RanToCompletion) { $outTask.Result } else { '' }
        $stdErr = if ($errTask.Status -eq [System.Threading.Tasks.TaskStatus]::RanToCompletion) { $errTask.Result } else { '' }
        $combined = ($stdOut + "`n" + $stdErr).Trim()

        if ($timedOut) {
            return [pscustomobject]@{
                ExitCode = 124
                Output   = ($combined + "`n[TIMEOUT] Test exceeded ${timeoutSec}s and process tree was killed.").Trim()
            }
        }

        return [pscustomobject]@{
            ExitCode = $proc.ExitCode
            Output   = $combined
        }
    } finally {
        if (-not $proc.HasExited) {
            try { $proc.Kill($true) } catch {}
        }
        $proc.Dispose()
    }
}

function Invoke-StepFromRaw([string]$raw) {
    $trimmed = $raw.Trim()
    if (-not $trimmed.StartsWith('# AURADESK-STEP-V1')) {
        Write-Host '[AuraStep] Clipboard does not start with # AURADESK-STEP-V1.' -ForegroundColor Yellow
        return $false
    }

    $nl = $trimmed.IndexOf("`n")
    if ($nl -lt 0) { throw 'Malformed step payload (missing JSON body).' }
    $jsonBody = $trimmed.Substring($nl + 1).Trim()
    $step = $jsonBody | ConvertFrom-Json -Depth 30

    $stepId = [string]$step.stepId
    $summary = [string]$step.summary
    Write-Host "`n=== [AuraStep] Running $stepId : $summary ===" -ForegroundColor Cyan

    $beforeStamp = Get-LiveConfigStamp
    $utf8NoBom = [System.Text.UTF8Encoding]::new($false)
    $touched = [System.Collections.Generic.List[string]]::new()

    if (($step.PSObject.Properties['writeFiles'] -and $step.writeFiles.Count -gt 0) -or
        ($step.PSObject.Properties['deleteFiles'] -and $step.deleteFiles.Count -gt 0)) {

        if (Test-Path $backupRoot) { Remove-Item $backupRoot -Recurse -Force }
        New-Item -ItemType Directory -Path $backupFilesDir -Force | Out-Null
        $backupEntries = [System.Collections.Generic.List[object]]::new()
        $idx = 0

        if ($step.PSObject.Properties['deleteFiles']) {
            foreach ($rel in $step.deleteFiles) {
                $idx++
                $full = [System.IO.Path]::GetFullPath((Join-Path $RepoRoot $rel))
                if (-not $full.StartsWith($RepoRoot, [System.StringComparison]::OrdinalIgnoreCase)) {
                    throw "Blocked path outside repo: $rel"
                }
                $existed = Test-Path $full
                $bName = "b_$idx.bak"
                if ($existed) {
                    Copy-Item $full (Join-Path $backupFilesDir $bName) -Force
                    Remove-Item $full -Force
                }
                $backupEntries.Add([pscustomobject]@{ relPath = $rel; existed = $existed; backupName = $bName })
                $touched.Add("DEL $rel")
            }
        }

        if ($step.PSObject.Properties['writeFiles']) {
            foreach ($wf in $step.writeFiles) {
                $idx++
                $rel = [string]$wf.path
                $full = [System.IO.Path]::GetFullPath((Join-Path $RepoRoot $rel))
                if (-not $full.StartsWith($RepoRoot, [System.StringComparison]::OrdinalIgnoreCase)) {
                    throw "Blocked path outside repo: $rel"
                }
                $existed = Test-Path $full
                $bName = "b_$idx.bak"
                if ($existed) {
                    Copy-Item $full (Join-Path $backupFilesDir $bName) -Force
                }
                $parent = Split-Path $full -Parent
                if (-not (Test-Path $parent)) { New-Item -ItemType Directory -Path $parent -Force | Out-Null }

                $tmp = "$full.auratmp"
                [System.IO.File]::WriteAllText($tmp, [string]$wf.content, $utf8NoBom)
                Move-Item $tmp $full -Force

                $backupEntries.Add([pscustomobject]@{ relPath = $rel; existed = $existed; backupName = $bName })
                $touched.Add("WRITE $rel")
            }
        }

        (@{ stepId = $stepId; entries = $backupEntries } | ConvertTo-Json -Depth 10) |
            Set-Content -Path $backupManifestPath -Encoding UTF8
    }

    $buildStatus = 'SKIPPED'
    $buildOutput = ''
    $buildOk = $true
    $shouldBuild = ($touched.Count -gt 0) -or ($step.PSObject.Properties['forceBuild'] -and [bool]$step.forceBuild)
    if ($step.PSObject.Properties['runBuild'] -and ([bool]$step.runBuild -eq $false)) { $shouldBuild = $false }

    if ($shouldBuild) {
        Get-Process AuraDesk.Core, AuraDesk.Worker.Web, AuraDesk.Manager -ErrorAction SilentlyContinue |
            Where-Object { $_.Path -and $_.Path.StartsWith($RepoRoot, [System.StringComparison]::OrdinalIgnoreCase) } |
            Stop-Process -Force -ErrorAction SilentlyContinue
        Start-Sleep -Milliseconds 250

        $sw = [System.Diagnostics.Stopwatch]::StartNew()
        $sln = Join-Path $RepoRoot 'AuraDesk.slnx'
        $outLines = & dotnet build $sln -warnaserror -nologo -v quiet 2>&1
        $exitCode = $LASTEXITCODE
        $sw.Stop()
        $buildOutput = ($outLines | Out-String).Trim()
        if ($exitCode -eq 0) {
            $buildStatus = "PASS ($($sw.ElapsedMilliseconds) ms)"
            Write-Host "[Build] $buildStatus" -ForegroundColor Green
        } else {
            $buildStatus = "FAIL (Exit $exitCode)"
            $buildOk = $false
            Write-Host "[Build] $buildStatus`n$buildOutput" -ForegroundColor Red
        }
    }

    $testStatus = 'NONE'
    $testOutput = ''
    $testOk = $true
    if ($buildOk -and $step.PSObject.Properties['testScript'] -and -not [string]::IsNullOrWhiteSpace($step.testScript)) {
        $timeoutSec = if ($step.PSObject.Properties['testTimeoutSec']) { [int]$step.testTimeoutSec } else { 90 }
        $hermeticDir = Join-Path $env:TEMP ("AuraDesk_Hermetic_" + $stepId + "_" + [guid]::NewGuid().ToString('N').Substring(0, 8))
        New-Item -ItemType Directory -Path $hermeticDir -Force | Out-Null
        try {
            $res = Invoke-BoundedPowerShellTest -scriptBody ([string]$step.testScript) -workingDir $RepoRoot -hermeticProfileDir $hermeticDir -timeoutSec $timeoutSec
            $testOutput = $res.Output
            if ($res.ExitCode -eq 0) {
                $testStatus = 'PASS'
                Write-Host '[Tests] PASS' -ForegroundColor Green
            } else {
                $testStatus = "FAIL (Exit $($res.ExitCode))"
                $testOk = $false
                Write-Host "[Tests] $testStatus`n$testOutput" -ForegroundColor Red
            }
        } finally {
            if (Test-Path $hermeticDir) { Remove-Item $hermeticDir -Recurse -Force -ErrorAction SilentlyContinue }
        }
    }

    $readDump = [System.Text.StringBuilder]::new()
    if ($step.PSObject.Properties['readFiles'] -and $step.readFiles.Count -gt 0) {
        foreach ($req in $step.readFiles) {
            $candidate = Join-Path $RepoRoot ([string]$req)
            if (Test-Path $candidate -PathType Leaf) {
                $relP = [System.IO.Path]::GetRelativePath($RepoRoot, $candidate).Replace('\', '/')
                [void]$readDump.AppendLine("=== FILE: $relP ===")
                [void]$readDump.AppendLine([System.IO.File]::ReadAllText($candidate))
            } else {
                $found = Get-ChildItem -Path $RepoRoot -Recurse -File -Filter ([string]$req) -ErrorAction SilentlyContinue |
                    Where-Object { $_.FullName -notmatch '\\(bin|obj|\.git|Releases)\\' }
                if (-not $found) {
                    [void]$readDump.AppendLine("=== MISSING: $req ===")
                } else {
                    foreach ($f in $found) {
                        $relP = [System.IO.Path]::GetRelativePath($RepoRoot, $f.FullName).Replace('\', '/')
                        [void]$readDump.AppendLine("=== FILE: $relP ===")
                        [void]$readDump.AppendLine([System.IO.File]::ReadAllText($f.FullName))
                    }
                }
            }
        }
    }

    $commitInfo = 'NONE'
    if ($buildOk -and $testOk -and $step.PSObject.Properties['milestoneCommit'] -and -not [string]::IsNullOrWhiteSpace($step.milestoneCommit)) {
        $snapScript = Join-Path $RepoRoot 'tools\Update-ContextSnapshot.ps1'
        if (Test-Path $snapScript) {
            Push-Location $RepoRoot
            try { & $snapScript | Out-Null } finally { Pop-Location }
        }
        & git -C $RepoRoot add -A
        $cOut = & git -C $RepoRoot commit -m ([string]$step.milestoneCommit) 2>&1
        $commitInfo = ($cOut | Out-String).Trim()
        if ($step.PSObject.Properties['gitPush'] -and [bool]$step.gitPush) {
            $pOut = & git -C $RepoRoot push 2>&1
            $commitInfo += "`nPUSH: " + (($pOut | Out-String).Trim())
        }
        Write-Host "[Git] Committed milestone: $($step.milestoneCommit)" -ForegroundColor Green
    }

    $afterStamp = Get-LiveConfigStamp
    $profileGuard = 'CLEAN (0 live profile touches)'
    if ($beforeStamp.Exists -and ($beforeStamp.Ticks -ne $afterStamp.Ticks -or $beforeStamp.Hash -ne $afterStamp.Hash)) {
        $profileGuard = 'VIOLATION: Live %LocalAppData%\AuraDesk\config.json changed!'
        Write-Host "[CRITICAL] $profileGuard" -ForegroundColor Red
    }

    $gitShort = (& git -C $RepoRoot status --short 2>&1 | Out-String).Trim()
    $sb = [System.Text.StringBuilder]::new()
    [void]$sb.AppendLine("# AURADESK-RECEIPT: $stepId")
    [void]$sb.AppendLine("Build: $buildStatus | Tests: $testStatus | ProfileGuard: $profileGuard")
    if ($touched.Count -gt 0) { [void]$sb.AppendLine("Touched ($($touched.Count)): " + ($touched -join ', ')) }
    if ($commitInfo -ne 'NONE') { [void]$sb.AppendLine("Commit: $commitInfo") }
    if (-not [string]::IsNullOrWhiteSpace($buildOutput) -and -not $buildOk) {
        [void]$sb.AppendLine('--- BUILD DIAGNOSTICS ---')
        [void]$sb.AppendLine($buildOutput)
    }
    if (-not [string]::IsNullOrWhiteSpace($testOutput)) {
        [void]$sb.AppendLine('--- TEST OUTPUT ---')
        [void]$sb.AppendLine($testOutput)
    }
    if (-not [string]::IsNullOrWhiteSpace($gitShort)) {
        [void]$sb.AppendLine('--- GIT STATUS ---')
        [void]$sb.AppendLine($gitShort)
    }
    if ($readDump.Length -gt 0) {
        [void]$sb.AppendLine('--- READ FILES ---')
        [void]$sb.Append($readDump.ToString())
    }

    Set-Clipboard -Value $sb.ToString()
    Write-Host '[AuraStep] Receipt copied to clipboard -> press Ctrl+V in chat!' -ForegroundColor Green
    return $true
}

if ($Watch) {
    Write-Host '[AuraStep Watch] Monitoring clipboard for # AURADESK-STEP-V1 payloads (Ctrl+C to stop)...' -ForegroundColor Cyan
    $lastSeenId = ''
    while ($true) {
        Start-Sleep -Milliseconds 450
        $clip = Get-Clipboard -Raw -ErrorAction SilentlyContinue
        if ([string]::IsNullOrEmpty($clip)) { continue }
        $t = $clip.TrimStart()
        if (-not $t.StartsWith('# AURADESK-STEP-V1')) { continue }
        try {
            $nl = $t.IndexOf("`n")
            if ($nl -lt 0) { continue }
            $preview = ($t.Substring($nl + 1) | ConvertFrom-Json -Depth 5)
            if ($preview.stepId -eq $lastSeenId) { continue }
            $lastSeenId = [string]$preview.stepId
            Write-Host "`n[Ready] $($preview.stepId): $($preview.summary)" -ForegroundColor Yellow
            $ans = Read-Host 'Press [Enter] to execute ([S] skip, [Q] quit watch)'
            if ($ans -match '^[Qq]') { break }
            if ($ans -match '^[Ss]') { continue }
            [void](Invoke-StepFromRaw $clip)
        } catch {
            Write-Host "[AuraStep Watch Error] $($_.Exception.Message)" -ForegroundColor Red
        }
    }
} else {
    $clip = Get-Clipboard -Raw
    if ([string]::IsNullOrEmpty($clip)) {
        Write-Host '[AuraStep] Clipboard is empty.' -ForegroundColor Yellow
        return
    }
    [void](Invoke-StepFromRaw $clip)
}
