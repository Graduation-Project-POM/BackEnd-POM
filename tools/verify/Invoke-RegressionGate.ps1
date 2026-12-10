<#
.SYNOPSIS
  Runs (or resumes) a complete regression gate: N full cycles, each = every partition, one at a time,
  on one exact commit, each cycle verified by Test-CycleEvidence.ps1.
.DESCRIPTION
  - Refuses a dirty tree. The evidence directory belongs to one commit: if it holds an inventory of another
    commit the gate refuses (use a new directory after any code or test change).
  - Resumable: a partition whose run record shows exit 0 at the same commit with a TRX present is not re-run
    (the cycle verifier still re-checks its evidence). An interrupted or failed partition is re-run only if
    -RerunFailed is given; otherwise the gate stops and reports.
  - -MaxPartitions limits how many partitions this invocation runs (exit 3 = gate incomplete, resume later).
  - Waits (up to 10 min) for -MinFreeMemoryMB before each partition and records memory; it never disables
    or works around memory protection of the calling environment.
  Exit 0 = all cycles valid; 1 = a cycle or partition invalid; 3 = incomplete (resume).
#>
param(
    [Parameter(Mandatory)] [string]$EvidenceDir,
    [int]$Cycles = 3,
    [int]$MaxPartitions = 0,
    [int]$MinFreeMemoryMB = 1500,
    [switch]$RerunFailed
)
. (Join-Path $PSScriptRoot 'common.ps1')
$ErrorActionPreference = 'Continue'
$EvidenceDir = Assert-OutsideRepo $EvidenceDir
New-Item -ItemType Directory -Force $EvidenceDir | Out-Null
$config = Get-PartitionConfig
$state = Get-RepoState
if ($state.DirtyFiles -ne 0) { Write-Output "Refused: working tree has $($state.DirtyFiles) changed file(s)."; exit 1 }
$invJson = Join-Path $EvidenceDir 'inventory.json'
if (Test-Path $invJson) {
    $inv = Get-Content $invJson -Raw | ConvertFrom-Json
    if ($inv.Commit -ne $state.Commit) { Write-Output "Refused: $EvidenceDir holds evidence of commit $($inv.Commit); HEAD is $($state.Commit). Use a new directory."; exit 1 }
} else {
    & (Join-Path $PSScriptRoot 'New-TestInventory.ps1') -EvidenceDir $EvidenceDir
    if ($LASTEXITCODE -ne 0) { exit 1 }
}
$ran = 0
for ($c = 1; $c -le $Cycles; $c++) {
    foreach ($p in $config.Order) {
        $tag = "c${c}p$p"
        $rec = Join-Path $EvidenceDir "cycle$c\$tag.json"
        $trx = Join-Path $EvidenceDir "cycle$c\$tag.trx"
        if (Test-Path $rec) {
            $r = Get-Content $rec -Raw | ConvertFrom-Json
            if ($r.ExitCode -eq 0 -and $r.CommitAfter -eq $state.Commit -and (Test-Path $trx)) { continue }
            if (-not $RerunFailed) { Write-Output "$tag previously failed or was interrupted (exit $($r.ExitCode)); stopping. Investigate, then resume with -RerunFailed."; exit 1 }
        } elseif ((Test-Path $trx) -and -not $RerunFailed) {
            Write-Output "$tag has a TRX but no run record (interrupted); stopping. Resume with -RerunFailed."; exit 1
        }
        if ($MaxPartitions -gt 0 -and $ran -ge $MaxPartitions) { Write-Output "gate incomplete: stopped before $tag (resume)"; exit 3 }
        $waited = 0
        while ((Get-FreeMemoryMB) -lt $MinFreeMemoryMB -and $waited -lt 600) { Start-Sleep -Seconds 15; $waited += 15 }
        $left = Get-LeftoverResources
        if ($left.TestHosts -ne 0 -or $left.TestDatabases -ne 0) { Write-Output "Refused to start ${tag}: leftover test hosts/databases from an earlier run (report; nothing deleted)."; exit 1 }
        & (Join-Path $PSScriptRoot 'Invoke-TestPartition.ps1') -EvidenceDir $EvidenceDir -Cycle $c -Partition $p
        $exit = $LASTEXITCODE
        $ran++
        if ($exit -ne 0) { Write-Output "$tag failed (exit $exit); gate stopped. Evidence kept for investigation."; exit 1 }
        $now = Get-RepoState
        if ($now.Commit -ne $state.Commit -or $now.DirtyFiles -ne 0) { Write-Output 'Repository changed during the gate; stopping.'; exit 1 }
    }
    & (Join-Path $PSScriptRoot 'Test-CycleEvidence.ps1') -EvidenceDir $EvidenceDir -Cycle $c -ExpectedCommit $state.Commit
    if ($LASTEXITCODE -ne 0) { exit 1 }
}
Write-Output "GATE PASSED: $Cycles valid cycles at $($state.Short) ($EvidenceDir)"
exit 0
