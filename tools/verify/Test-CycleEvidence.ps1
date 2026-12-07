<#
.SYNOPSIS
  Verifies that one regression cycle is complete and valid, from its machine-readable evidence only.
.DESCRIPTION
  A cycle counts only if ALL of the following hold:
   - the inventory (inventory.txt/.json) exists, is valid, and was taken on a clean tree at the expected commit;
   - every partition in the run order has a TRX file and a run record, both well-formed;
   - every run record: exit code 0, same expected commit before and after, clean tree before and after,
     no leftover test hosts, test databases or media folders afterwards;
   - every TRX: counters consistent with its results, zero failed, zero not executed, every result Passed;
   - executed tests = inventory exactly: zero missing, zero extra, zero duplicates, zero in the wrong partition.
  Writes cycle<N>\verdict.json. Exit 0 = valid cycle, 1 = invalid (reasons listed). It never trusts a
  partition's exit code or summary line alone.
#>
param(
    [Parameter(Mandatory)] [string]$EvidenceDir,
    [Parameter(Mandatory)] [int]$Cycle,
    [string]$ExpectedCommit
)
. (Join-Path $PSScriptRoot 'common.ps1')
$ErrorActionPreference = 'Stop'
$config = Get-PartitionConfig
$reasons = New-Object System.Collections.Generic.List[string]
$dir = Join-Path $EvidenceDir "cycle$Cycle"

$invTxt = Join-Path $EvidenceDir 'inventory.txt'
$invJson = Join-Path $EvidenceDir 'inventory.json'
$inventory = @()
if (-not (Test-Path $invTxt) -or -not (Test-Path $invJson)) { $reasons.Add('inventory missing') }
else {
    $inventory = @(Get-Content $invTxt | Where-Object { $_.Trim() -ne '' })
    try { $inv = Get-Content $invJson -Raw | ConvertFrom-Json } catch { $inv = $null; $reasons.Add('inventory.json malformed') }
    if ($inv) {
        if (-not $ExpectedCommit) { $ExpectedCommit = $inv.Commit }
        if ($inv.Commit -ne $ExpectedCommit) { $reasons.Add("inventory taken at $($inv.Commit), expected $ExpectedCommit") }
        if ($inv.DirtyFiles -ne 0) { $reasons.Add('inventory taken on a dirty tree') }
        if (@($inv.Problems).Count -gt 0) { $reasons.Add('inventory has problems: ' + (@($inv.Problems) -join '; ')) }
        if ($inv.Count -ne $inventory.Count) { $reasons.Add("inventory.json count $($inv.Count) != inventory.txt lines $($inventory.Count)") }
    }
    if ($inventory.Count -eq 0) { $reasons.Add('inventory empty') }
}

$executed = New-Object System.Collections.Generic.List[object]
$records = @()
foreach ($p in $config.Order) {
    $tag = "c${Cycle}p$p"
    $trxPath = Join-Path $dir "$tag.trx"
    $recPath = Join-Path $dir "$tag.json"
    if (-not (Test-Path $recPath)) { $reasons.Add("${tag}: run record missing") }
    else {
        try { $rec = Get-Content $recPath -Raw | ConvertFrom-Json } catch { $rec = $null; $reasons.Add("${tag}: run record malformed") }
        if ($rec) {
            $records += $rec
            if ($rec.ExitCode -ne 0) { $reasons.Add("${tag}: exit code $($rec.ExitCode)") }
            if ($rec.CommitBefore -ne $ExpectedCommit -or $rec.CommitAfter -ne $ExpectedCommit) { $reasons.Add("${tag}: commit $($rec.CommitBefore)/$($rec.CommitAfter) differs from $ExpectedCommit") }
            if ($rec.DirtyBefore -ne 0 -or $rec.DirtyAfter -ne 0) { $reasons.Add("${tag}: working tree not clean") }
            $l = $rec.LeftoversAfter
            if (-not $l -or $l.TestHosts -ne 0 -or $l.TestDatabases -ne 0 -or $l.MediaFolders -ne 0) { $reasons.Add("${tag}: leftover resources after the run") }
        }
    }
    if (-not (Test-Path $trxPath)) { $reasons.Add("${tag}: TRX missing"); continue }
    try { [xml]$trx = Get-Content $trxPath -Raw } catch { $reasons.Add("${tag}: TRX malformed"); continue }
    if (-not $trx.TestRun -or -not $trx.TestRun.ResultSummary) { $reasons.Add("${tag}: TRX malformed"); continue }
    $c = $trx.TestRun.ResultSummary.Counters
    $results = @($trx.TestRun.Results.UnitTestResult)
    if ($results.Count -eq 0 -or $null -eq $results[0]) { $reasons.Add("${tag}: TRX has no results"); continue }
    if ([int]$c.total -ne $results.Count -or [int]$c.executed -ne $results.Count) { $reasons.Add("${tag}: TRX counters ($($c.total)/$($c.executed)) do not match $($results.Count) results") }
    if ([int]$c.failed -ne 0) { $reasons.Add("${tag}: $($c.failed) failed") }
    if ([int]$c.notExecuted -ne 0) { $reasons.Add("${tag}: $($c.notExecuted) not executed") }
    foreach ($r in $results) {
        $executed.Add([pscustomobject]@{ Name = $r.testName; Outcome = $r.outcome; Partition = $p })
    }
}

$names = @($executed | ForEach-Object Name)
$invSet = New-Object 'System.Collections.Generic.HashSet[string]'
foreach ($n in $inventory) { $null = $invSet.Add($n) }
$exeSet = New-Object 'System.Collections.Generic.HashSet[string]'
foreach ($n in $names) { $null = $exeSet.Add($n) }
$missing = @($inventory | Where-Object { -not $exeSet.Contains($_) })
$extra = @($names | Where-Object { -not $invSet.Contains($_) } | Sort-Object -Unique)
$dupes = @($names | Group-Object | Where-Object Count -gt 1)
$wrong = @($executed | Where-Object { (Get-PartitionOf $_.Name $config) -ne $_.Partition })
$notPassed = @($executed | Where-Object Outcome -ne 'Passed')
if ($missing.Count) { $reasons.Add("missing tests: $($missing.Count)") }
if ($extra.Count) { $reasons.Add("unexpected tests: $($extra.Count)") }
if ($dupes.Count) { $reasons.Add("duplicate tests: $($dupes.Count)") }
if ($wrong.Count) { $reasons.Add("tests in the wrong partition: $($wrong.Count)") }
if ($notPassed.Count) { $reasons.Add("results not Passed: $($notPassed.Count)") }

$per = @{}; foreach ($g in ($executed | Group-Object Partition)) { $per[$g.Name] = $g.Count }
$verdict = [pscustomobject]@{
    Cycle = $Cycle; ExpectedCommit = $ExpectedCommit; Valid = ($reasons.Count -eq 0)
    Inventory = $inventory.Count; Executed = $executed.Count; PerPartition = $per
    Missing = $missing.Count; Extra = $extra.Count; Duplicates = $dupes.Count; WrongPartition = $wrong.Count; NotPassed = $notPassed.Count
    Minutes = [math]::Round((@($records | ForEach-Object { [double]$_.Minutes }) | Measure-Object -Sum).Sum, 2)
    MinFreeMemoryMB = (@($records | ForEach-Object { $_.MinFreeMemoryMB }) | Measure-Object -Minimum).Minimum
    PeakTestHostMB = (@($records | ForEach-Object { $_.PeakTestHostMB }) | Measure-Object -Maximum).Maximum
    Reasons = @($reasons)
    SampleMissing = @($missing | Select-Object -First 5); SampleExtra = @($extra | Select-Object -First 5)
    SampleNotPassed = @($notPassed | Select-Object -First 5 | ForEach-Object { "$($_.Outcome): $($_.Name)" })
    Checked = (Get-Date).ToString('o')
}
if (Test-Path $dir) { Write-Json $verdict (Join-Path $dir 'verdict.json') }
if ($verdict.Valid) {
    Write-Output "cycle $Cycle VALID: $($executed.Count)/$($inventory.Count) passed at $ExpectedCommit; 0 missing/extra/duplicate/wrong-partition; $($verdict.Minutes) min; minFree $($verdict.MinFreeMemoryMB) MB; peak testhost $($verdict.PeakTestHostMB) MB"
    exit 0
}
Write-Output "cycle $Cycle INVALID:"
$reasons | ForEach-Object { Write-Output "  $_" }
exit 1
