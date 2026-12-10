<#
.SYNOPSIS
  Read-only integrity check of the protected local database PMO_Dev.
.DESCRIPTION
  Only on (localdb)\MSSQLLocalDB, only database PMO_Dev, only reads:
   - applied migration count (must equal -ExpectedMigrations),
   - deterministic fingerprint (fingerprint.sql) compared line by line with -BaselineFingerprint,
   - the application's own reconciliation dry run (reconcile-counters without --apply; must exit 0).
  Never writes, repairs or restores anything. Must be run explicitly with -ReadOnlyPmoDev.
  Exit 0 = unchanged and consistent; 1 = a difference (stop and report; do not repair); 2 = usage.
#>
param(
    [switch]$ReadOnlyPmoDev,
    [Parameter(Mandatory)] [string]$BaselineFingerprint,
    [Parameter(Mandatory)] [string]$EvidenceDir,
    [int]$ExpectedMigrations = 57
)
. (Join-Path $PSScriptRoot 'common.ps1')
if (-not $ReadOnlyPmoDev) { Write-Output 'Refused: pass -ReadOnlyPmoDev to confirm a read-only check of PMO_Dev.'; exit 2 }
$EvidenceDir = Assert-OutsideRepo $EvidenceDir
New-Item -ItemType Directory -Force $EvidenceDir | Out-Null
$sqlFile = Join-Path $PSScriptRoot 'fingerprint.sql'
if ((Get-Content $sqlFile -Raw) -match '(?im)^\s*(UPDATE|DELETE|DROP|ALTER|CREATE|MERGE|TRUNCATE|EXEC\s+sp_(?!executesql))\b|INSERT\s+(INTO\s+)?(?!@)') {
    Write-Output 'Refused: fingerprint.sql contains a statement that could write.'; exit 2
}
$problems = @()
$isLocal = Invoke-LocalDbScalar "SELECT CAST(SERVERPROPERTY('IsLocalDB') AS int)"
if ($isLocal -ne '1') { Write-Output 'Refused: server is not LocalDB.'; exit 2 }
$mig = [int](& sqlcmd -S $script:LocalDbServer -E -d PMO_Dev -h -1 -W -b -Q "SET NOCOUNT ON; SELECT COUNT(*) FROM __EFMigrationsHistory" | Select-Object -First 1)
if ($mig -ne $ExpectedMigrations) { $problems += "migrations $mig, expected $ExpectedMigrations" }

$stamp = Get-Date -Format 'yyyyMMdd_HHmmss'
$fpPath = Join-Path $EvidenceDir "pmo_dev_fingerprint_$stamp.txt"
& sqlcmd -S $script:LocalDbServer -E -d PMO_Dev -h -1 -W -b -i $sqlFile | Out-File $fpPath -Encoding utf8
if ($LASTEXITCODE -ne 0) { $problems += 'fingerprint query failed' }
$diff = @(Compare-Object (Get-Content $BaselineFingerprint) (Get-Content $fpPath))
if ($diff.Count -gt 0) { $problems += "fingerprint differs from the baseline in $($diff.Count) line(s)" }

$conn = "Server=$script:LocalDbServer;Database=PMO_Dev;Trusted_Connection=True;TrustServerCertificate=True"
$dry = & dotnet run --no-build --project (Join-Path $script:RepoRoot 'MIO2.csproj') -- reconcile-counters --connection $conn 2>&1
$dryExit = $LASTEXITCODE
$dry | Out-File (Join-Path $EvidenceDir "pmo_dev_dryrun_$stamp.txt") -Encoding utf8
if ($dryExit -ne 0) { $problems += "reconciliation dry run exit $dryExit" }

Write-Output "PMO_Dev: migrations=$mig fingerprintDiffLines=$($diff.Count) dryRunExit=$dryExit"
if ($problems.Count) { Write-Output 'INTEGRITY PROBLEM (stop; do not repair or restore):'; $problems | ForEach-Object { "  $_" }; exit 1 }
Write-Output 'PMO_Dev unchanged and consistent.'
exit 0
