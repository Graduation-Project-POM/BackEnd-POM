<#
.SYNOPSIS
  Discovers the complete test inventory of the built test project and proves that the partitions are
  mutually exclusive and cover it exactly.
.DESCRIPTION
  Writes inventory.txt (one fully qualified test case per line, parameterized cases individually) and
  inventory.json (commit, count, per-partition counts) to the evidence directory. Requires a prior build.
  Exit code 0 = valid; 1 = invalid (empty inventory, duplicate names, a configured class with no tests,
  a test outside the test namespace).
#>
param(
    [Parameter(Mandatory)] [string]$EvidenceDir
)
. (Join-Path $PSScriptRoot 'common.ps1')
$EvidenceDir = Assert-OutsideRepo $EvidenceDir
New-Item -ItemType Directory -Force $EvidenceDir | Out-Null
$config = Get-PartitionConfig
$state = Get-RepoState

$env:MSBUILDDISABLENODEREUSE = '1'
$raw = & dotnet test $script:TestProject --no-build --list-tests -nologo 2>&1
if ($LASTEXITCODE -ne 0) { Write-Output 'INVALID: test discovery failed'; exit 1 }
$started = $false
$tests = foreach ($line in $raw) {
    $l = "$line"
    if ($l -match 'The following Tests are available') { $started = $true; continue }
    if ($started -and $l.Trim() -ne '') { $l.Trim() }
}
$tests = @($tests)
$problems = @()
if ($tests.Count -eq 0) { $problems += 'empty inventory' }
$dupes = @($tests | Group-Object | Where-Object Count -gt 1)
if ($dupes.Count -gt 0) { $problems += "duplicate test names: $($dupes.Count)" }
$foreign = @($tests | Where-Object { -not (Get-TestClass $_) })
if ($foreign.Count -gt 0) { $problems += "tests outside namespace ${script:TestNamespace}: $($foreign.Count)" }

$classes = @{}; foreach ($t in $tests) { $classes[(Get-TestClass $t)] = $true; $classes["$(Get-TestClass $t)::$(Get-TestMethod $t)"] = $true }
foreach ($k in $config.Classes.Keys) { foreach ($c in $config.Classes[$k]) {
    if (-not $classes.ContainsKey($c)) { $problems += "partition $k lists $c, which has no tests" } } }

$per = @{}; foreach ($p in $config.Order) { $per[$p] = 0 }
foreach ($t in $tests) {
    $p = Get-PartitionOf $t $config
    if (-not $per.ContainsKey($p)) { $problems += "test assigned to partition $p, which is not in the run order" ; continue }
    $per[$p]++
}
$sum = ($per.Values | Measure-Object -Sum).Sum
if ($sum -ne $tests.Count) { $problems += "partition counts $sum do not add up to inventory $($tests.Count)" }

$tests | Sort-Object | Out-File (Join-Path $EvidenceDir 'inventory.txt') -Encoding utf8
Write-Json ([pscustomobject]@{
    Commit = $state.Commit; DirtyFiles = $state.DirtyFiles; Count = $tests.Count
    PerPartition = $per; Problems = $problems; Created = (Get-Date).ToString('o')
}) (Join-Path $EvidenceDir 'inventory.json')

$summary = ($config.Order | ForEach-Object { "P$_=$($per[$_])" }) -join ' '
if ($problems.Count -gt 0) {
    Write-Output "INVALID inventory ($($tests.Count) tests; $summary)"
    $problems | ForEach-Object { Write-Output "  $_" }
    exit 1
}
Write-Output "inventory $($tests.Count) tests at $($state.Short): $summary"
exit 0
