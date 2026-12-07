<#
.SYNOPSIS
  Static verification before a regression gate.
.DESCRIPTION
  1. Repository state: branch, commit, clean tree (unless -AllowDirty).
  2. Full rebuild (--no-incremental): zero errors.
  3. Distinct compiler warnings compared with -WarningBaseline (file of normalized warnings): new ones fail
     unless -AllowNewWarnings; writes warnings.txt (normalized) for use as the next baseline.
  4. dotnet list package --vulnerable --include-transitive: none.
  5. dotnet ef migrations has-pending-model-changes: none.
  6. Migration files: exactly -ExpectedMigrations migrations, and Migrations/ identical to -MigrationsBaseRef.
  Exit 0 = all passed; 1 = a check failed. Results in <EvidenceDir>\static.json.
#>
param(
    [Parameter(Mandatory)] [string]$EvidenceDir,
    [Parameter(Mandatory)] [string]$WarningBaseline,
    [string]$MigrationsBaseRef = 'bcb297f',
    [int]$ExpectedMigrations = 57,
    [switch]$AllowDirty,
    [switch]$AllowNewWarnings
)
. (Join-Path $PSScriptRoot 'common.ps1')
$ErrorActionPreference = 'Continue'
$EvidenceDir = Assert-OutsideRepo $EvidenceDir
New-Item -ItemType Directory -Force $EvidenceDir | Out-Null
$fail = @()
$state = Get-RepoState
if ($state.DirtyFiles -ne 0 -and -not $AllowDirty) { $fail += "working tree has $($state.DirtyFiles) changed file(s)" }

Push-Location $script:RepoRoot
try {
    $env:MSBUILDDISABLENODEREUSE = '1'
    $build = & dotnet build MIO2.sln -nologo --disable-build-servers --no-incremental 2>&1
    $buildExit = $LASTEXITCODE
    $build | Out-File (Join-Path $EvidenceDir 'build.txt') -Encoding utf8
    if ($buildExit -ne 0) { $fail += "build failed (exit $buildExit)" }
    $repoKey = (Split-Path $script:RepoRoot -Leaf) + '\'
    $warnings = New-Object 'System.Collections.Generic.SortedSet[string]'
    foreach ($line in $build) {
        if ("$line".Trim() -match '^(.+?\.cs)\(\d+,\d+\): (warning (?:CS|EF)\d+: .*?) \[') {
            $p = $Matches[1]; $i = $p.IndexOf($repoKey)
            $null = $warnings.Add($(if ($i -ge 0) { $p.Substring($i + $repoKey.Length) } else { $p }) + ': ' + $Matches[2])
        }
    }
    $warnings | Out-File (Join-Path $EvidenceDir 'warnings.txt') -Encoding utf8
    $base = @(Get-Content $WarningBaseline | Where-Object { $_.Trim() -ne '' })
    $new = @($warnings | Where-Object { $base -notcontains $_ })
    $gone = @($base | Where-Object { -not $warnings.Contains($_) })
    $new | Out-File (Join-Path $EvidenceDir 'warnings_new.txt') -Encoding utf8
    $gone | Out-File (Join-Path $EvidenceDir 'warnings_gone.txt') -Encoding utf8
    if ($new.Count -gt 0 -and -not $AllowNewWarnings) { $fail += "$($new.Count) new warning(s) (warnings_new.txt)" }

    $vuln = & dotnet list MIO2.sln package --vulnerable --include-transitive 2>&1
    $vuln | Out-File (Join-Path $EvidenceDir 'vulnerable.txt') -Encoding utf8
    $clean = @($vuln | Where-Object { "$_" -match 'has no vulnerable packages' }).Count
    if ($clean -ne 2 -or @($vuln | Where-Object { "$_" -match '(?i)\b(critical|high|moderate|low)\b' }).Count -gt 0) { $fail += 'vulnerable packages reported (vulnerable.txt)' }

    $pending = & dotnet ef migrations has-pending-model-changes --project MIO2.csproj --no-build 2>&1
    $pendingExit = $LASTEXITCODE
    if ($pendingExit -ne 0 -or -not (@($pending) -match 'No changes have been made')) { $fail += 'pending model changes' }

    $migs = @(Get-ChildItem Migrations -Filter '*.cs' | Where-Object { $_.Name -notmatch '\.Designer\.cs$|ModelSnapshot' }).Count
    if ($migs -ne $ExpectedMigrations) { $fail += "migration files $migs, expected $ExpectedMigrations" }
    $migDiff = @(git diff --name-only $MigrationsBaseRef -- Migrations)
    $migUntracked = @(git ls-files --others --exclude-standard -- Migrations)
    if ($migDiff.Count -gt 0 -or $migUntracked.Count -gt 0) { $fail += "Migrations/ differs from $MigrationsBaseRef ($($migDiff.Count + $migUntracked.Count) file(s))" }
} finally { Pop-Location }

$result = [pscustomobject]@{
    Commit = $state.Commit; DirtyFiles = $state.DirtyFiles; BuildExit = $buildExit
    DistinctWarnings = $warnings.Count; BaselineWarnings = $base.Count; NewWarnings = $new.Count; GoneWarnings = $gone.Count
    VulnerableClean = ($clean -eq 2); PendingModelChanges = ($pendingExit -ne 0); MigrationFiles = $migs
    MigrationsChanged = ($migDiff.Count + $migUntracked.Count); Failures = $fail; Checked = (Get-Date).ToString('o')
}
Write-Json $result (Join-Path $EvidenceDir 'static.json')
Write-Output "static checks at $($state.Short): build=$buildExit warnings=$($warnings.Count) (baseline $($base.Count), new $($new.Count), gone $($gone.Count)) vulnerableClean=$($clean -eq 2) pendingModel=$($pendingExit -ne 0) migrations=$migs changed=$($migDiff.Count + $migUntracked.Count)"
if ($fail.Count) { Write-Output 'FAILED:'; $fail | ForEach-Object { "  $_" }; exit 1 }
exit 0
