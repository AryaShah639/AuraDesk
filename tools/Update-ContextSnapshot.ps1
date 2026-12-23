$ErrorActionPreference = "Stop"
$repoRoot  = Split-Path $PSScriptRoot -Parent
Set-Location $repoRoot
$utf8NoBom = [System.Text.UTF8Encoding]::new($false)
$outPath   = Join-Path $repoRoot "CONTEXT_SNAPSHOT.txt"

$excludedDirs = @('\bin\', '\obj\', '\.git\', '\.vs\', '\artifacts\', '\Releases\')
$textExts     = @('.sln', '.slnx', '.csproj', '.cs', '.xaml', '.json', '.manifest', '.ps1', '.md', '.txt')

$sb = [System.Text.StringBuilder]::new(512 * 1024)
[void]$sb.AppendLine("====================================================================")
[void]$sb.AppendLine("AURADESK -- COMPLETE REPOSITORY SNAPSHOT (AryaShah639/AuraDesk)")
[void]$sb.AppendLine("Generated UTC: $((Get-Date).ToUniversalTime().ToString('yyyy-MM-dd HH:mm:ss'))Z")
[void]$sb.AppendLine("====================================================================")
[void]$sb.AppendLine()

[void]$sb.AppendLine("=== 1. GIT COMMIT LOG ===")
[void]$sb.AppendLine(((git log --oneline -n 25 2>&1) | Out-String).Trim())
[void]$sb.AppendLine()

[void]$sb.AppendLine("=== 2. BINARY ASSETS AND LOCAL RELEASE ARTIFACTS ===")
foreach ($binRel in @("Assets\AuraDesk.ico", "Releases\AuraDesk-win-Setup.exe", "Releases\AuraDesk-win-Portable.zip", "Releases\RELEASES")) {
    $fullBin = Join-Path $repoRoot $binRel
    if (Test-Path $fullBin) {
        $fi   = Get-Item $fullBin
        $size = if ($fi.Length -ge 1MB) { "$([Math]::Round($fi.Length / 1MB, 2)) MB" } else { "$([Math]::Round($fi.Length / 1KB, 1)) KB" }
        $hash = (Get-FileHash $fullBin -Algorithm SHA256).Hash.Substring(0, 16)
        [void]$sb.AppendLine("  PRESENT: $binRel ($size | SHA256:$hash)")
    } else {
        [void]$sb.AppendLine("  MISSING: $binRel")
    }
}
[void]$sb.AppendLine()

$allFiles = Get-ChildItem -Path $repoRoot -Recurse -File -Force | Where-Object {
    $full = $_.FullName
    if ($full -eq $outPath -or $full -like "*AuraDesk_Full_Codebase_*") { return $false }
    foreach ($ex in $excludedDirs) {
        if ($full.IndexOf($ex, [StringComparison]::OrdinalIgnoreCase) -ge 0) { return $false }
    }
    return ($textExts -contains $_.Extension.ToLowerInvariant()) -or ($_.Name -in @('.gitignore', '.gitattributes'))
} | Sort-Object FullName

[void]$sb.AppendLine("=== 3. TRACKED SOURCE TREE ($($allFiles.Count) FILES) ===")
foreach ($f in $allFiles) {
    $rel = $f.FullName.Substring($repoRoot.Length + 1)
    [void]$sb.AppendLine("  - $rel ($($f.Length) bytes)")
}
[void]$sb.AppendLine()

[void]$sb.AppendLine("=== 4. FULL UNABRIDGED SOURCE FILES ===")
foreach ($f in $allFiles) {
    $rel = $f.FullName.Substring($repoRoot.Length + 1)
    [void]$sb.AppendLine("--------------------------------------------------------------------")
    [void]$sb.AppendLine("FILE: $rel")
    [void]$sb.AppendLine("--------------------------------------------------------------------")
    [void]$sb.AppendLine([IO.File]::ReadAllText($f.FullName).TrimEnd())
    [void]$sb.AppendLine()
}

[IO.File]::WriteAllText($outPath, $sb.ToString(), $utf8NoBom)
Write-Host "[PASS] Generated CONTEXT_SNAPSHOT.txt ($($allFiles.Count) files, $([Math]::Round((Get-Item $outPath).Length / 1KB, 1)) KB)" -ForegroundColor Green