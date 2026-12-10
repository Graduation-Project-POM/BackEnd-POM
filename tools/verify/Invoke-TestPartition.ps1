<#
.SYNOPSIS
  Runs one test partition of one cycle (one dotnet test process) and records its evidence.
.DESCRIPTION
  Writes c<cycle>p<partition>.trx, .txt (console), .json (record: commit, clean tree, exit code, duration,
  minimum free memory, peak test-host memory, leftovers before/after) into <EvidenceDir>\cycle<cycle>\.
  Requires a prior build (--no-build). Only resource settings are applied (GC conserve memory, no node reuse);
  test selection, repetitions and assertions are those of the test project.
  Exit code = the dotnet test exit code (0 = all selected tests passed).
#>
param(
    [Parameter(Mandatory)] [string]$EvidenceDir,
    [Parameter(Mandatory)] [int]$Cycle,
    [Parameter(Mandatory)] [string]$Partition
)
. (Join-Path $PSScriptRoot 'common.ps1')
$ErrorActionPreference = 'Continue'
$EvidenceDir = Assert-OutsideRepo $EvidenceDir
$config = Get-PartitionConfig
if ($config.Order -notcontains $Partition) { throw "unknown partition $Partition" }
$dir = Join-Path $EvidenceDir "cycle$Cycle"
New-Item -ItemType Directory -Force $dir | Out-Null
$tag = "c${Cycle}p${Partition}"
foreach ($ext in 'trx', 'txt', 'err', 'json') { Remove-Item (Join-Path $dir "$tag.$ext") -ErrorAction SilentlyContinue }

$before = Get-RepoState
$leftBefore = Get-LeftoverResources
$freeBefore = Get-FreeMemoryMB
$env:DOTNET_GCConserveMemory = '5'
$env:MSBUILDDISABLENODEREUSE = '1'
$filter = Get-PartitionFilter $Partition $config
$start = Get-Date
$sw = [Diagnostics.Stopwatch]::StartNew()
$p = Start-Process dotnet -WorkingDirectory $script:RepoRoot -ArgumentList @(
        'test', "`"$script:TestProject`"", '--no-build', '-nologo', '--disable-build-servers',
        '--filter', "`"$filter`"", '--logger', "`"trx;LogFileName=$tag.trx`"", '--results-directory', "`"$dir`"") `
    -RedirectStandardOutput (Join-Path $dir "$tag.txt") -RedirectStandardError (Join-Path $dir "$tag.err") -PassThru -NoNewWindow
$null = $p.Handle
$peak = 0; $minFree = [int]::MaxValue
while (-not $p.HasExited) {
    $ws = (Get-Process testhost -ErrorAction SilentlyContinue | Measure-Object WorkingSet64 -Sum).Sum
    if ($ws -gt $peak) { $peak = $ws }
    $f = Get-FreeMemoryMB; if ($f -lt $minFree) { $minFree = $f }
    "$(Get-Date -Format HH:mm:ss) $tag freeMB $f testhostMB $([math]::Round($ws / 1MB))" | Out-File (Join-Path $EvidenceDir 'memory.log') -Append -Encoding utf8
    Start-Sleep -Seconds 5
}
$p.WaitForExit(); $sw.Stop()
Start-Sleep -Seconds 3   # let the test host terminate completely
& dotnet build-server shutdown 2>&1 | Out-Null
$after = Get-RepoState
$record = [pscustomobject]@{
    Tag = $tag; Cycle = $Cycle; Partition = $Partition
    CommitBefore = $before.Commit; CommitAfter = $after.Commit
    DirtyBefore = $before.DirtyFiles; DirtyAfter = $after.DirtyFiles
    ExitCode = $p.ExitCode
    Start = $start.ToString('o'); End = (Get-Date).ToString('o')
    Minutes = [math]::Round($sw.Elapsed.TotalMinutes, 2)
    FreeMemoryBeforeMB = $freeBefore; MinFreeMemoryMB = $minFree; PeakTestHostMB = [math]::Round($peak / 1MB)
    LeftoversBefore = $leftBefore; LeftoversAfter = (Get-LeftoverResources)
    Settings = 'DOTNET_GCConserveMemory=5; MSBUILDDISABLENODEREUSE=1; --disable-build-servers; --no-build'
}
Write-Json $record (Join-Path $dir "$tag.json")
"$tag exit=$($record.ExitCode) minutes=$($record.Minutes) minFreeMB=$minFree peakTesthostMB=$($record.PeakTestHostMB) commit=$($after.Short) dirty=$($after.DirtyFiles)" |
    Tee-Object -FilePath (Join-Path $EvidenceDir 'summary.log') -Append
exit $p.ExitCode
