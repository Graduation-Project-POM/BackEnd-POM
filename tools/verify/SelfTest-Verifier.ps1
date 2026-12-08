<#
.SYNOPSIS
  Self-test of Test-CycleEvidence.ps1: builds synthetic evidence sets in a temporary directory (outside the
  repository) and proves that the verifier accepts a valid cycle and rejects every kind of invalid evidence.
  Exit 0 = every case behaved as expected.
#>
. (Join-Path $PSScriptRoot 'common.ps1')
$ErrorActionPreference = 'Stop'
$config = Get-PartitionConfig
$root = Join-Path ([IO.Path]::GetTempPath()) ("pmo-verify-selftest-" + [guid]::NewGuid().ToString('N'))
$commit = 'a' * 40
$tests = [ordered]@{
    '1'  = @('MIO2.Tests.Phase6LockTimeoutTests.Lock_one', 'MIO2.Tests.Phase6ConcurrencyTests.Race06_contest_submission_and_withdrawal')
    '1c' = @('MIO2.Tests.Phase6ConcurrencyTests.Race11_12_double_cancellation_while_several_students_submit')
    '1d' = @('MIO2.Tests.Phase6ConcurrencyTests.Race10_concurrent_grading_of_one_submission')
    '1e' = @('MIO2.Tests.Phase6ConcurrencyTests.Race01_two_bank_submissions_same_student_and_problem')
    '1b' = @('MIO2.Tests.Phase7ConcurrencyTests.Race_two')
    '2'  = @('MIO2.Tests.MediaUploadTests.Upload_one')
    '3a' = @('MIO2.Tests.RateLimitTests.Limit_one')
    '3a2' = @('MIO2.Tests.SignInProbeTests.Probe_one')
    '3b' = @('MIO2.Tests.Phase6OracleTests.Oracle_one')
    '3c' = @('MIO2.Tests.SomeOtherTests.Case(x: 1)', 'MIO2.Tests.SomeOtherTests.Case(x: 2)', 'MIO2.Tests.Outer+Inner.Nested')
}

function New-Trx([string]$path, [object[]]$results, [string]$totalOverride) {
    $sb = New-Object Text.StringBuilder
    $null = $sb.Append('<?xml version="1.0" encoding="utf-8"?><TestRun xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010"><Results>')
    foreach ($r in $results) { $null = $sb.Append("<UnitTestResult testName=""$([Security.SecurityElement]::Escape($r.Name))"" outcome=""$($r.Outcome)"" />") }
    $failed = @($results | Where-Object Outcome -eq 'Failed').Count
    $notExec = @($results | Where-Object Outcome -eq 'NotExecuted').Count
    $total = if ($totalOverride) { $totalOverride } else { $results.Count }
    $null = $sb.Append("</Results><ResultSummary outcome=""Completed""><Counters total=""$total"" executed=""$($results.Count - $notExec)"" passed=""$($results.Count - $failed - $notExec)"" failed=""$failed"" notExecuted=""$notExec"" /></ResultSummary></TestRun>")
    [IO.File]::WriteAllText($path, $sb.ToString())
}
function New-Record([string]$path, [string]$tag, [int]$exit, [string]$c, [int]$dirty, [int]$leftDbs) {
    Write-Json ([pscustomobject]@{ Tag = $tag; ExitCode = $exit; CommitBefore = $c; CommitAfter = $c; DirtyBefore = 0; DirtyAfter = $dirty
        Minutes = 1; MinFreeMemoryMB = 4000; PeakTestHostMB = 500
        LeftoversAfter = [pscustomobject]@{ TestHosts = 0; TestDatabases = $leftDbs; MediaFolders = 0 } }) $path
}
# Builds one evidence set; $mutate receives a hashtable of partition -> result list plus options.
function New-Case([string]$name, [scriptblock]$mutate) {
    $dir = Join-Path $root $name
    New-Item -ItemType Directory -Force (Join-Path $dir 'cycle1') | Out-Null
    $all = @(); foreach ($k in $tests.Keys) { $all += $tests[$k] }
    $all | Sort-Object | Out-File (Join-Path $dir 'inventory.txt') -Encoding utf8
    $state = @{ Results = @{}; Exit = @{}; Commit = @{}; Dirty = @{}; LeftDbs = @{}; SkipTrx = @{}; SkipRecord = @{}; BadTrx = @{}; TotalOverride = @{}; InvDirty = 0; InvCommit = $commit }
    foreach ($k in $tests.Keys) {
        $state.Results[$k] = New-Object Collections.ArrayList
        foreach ($t in $tests[$k]) { $null = $state.Results[$k].Add([pscustomobject]@{ Name = $t; Outcome = 'Passed' }) }
        $state.Exit[$k] = 0; $state.Commit[$k] = $commit; $state.Dirty[$k] = 0; $state.LeftDbs[$k] = 0
    }
    & $mutate $state
    Write-Json ([pscustomobject]@{ Commit = $state.InvCommit; DirtyFiles = $state.InvDirty; Count = $all.Count; Problems = @() }) (Join-Path $dir 'inventory.json')
    foreach ($k in $tests.Keys) {
        $tag = "c1p$k"
        if (-not $state.SkipRecord[$k]) { New-Record (Join-Path $dir "cycle1\$tag.json") $tag $state.Exit[$k] $state.Commit[$k] $state.Dirty[$k] $state.LeftDbs[$k] }
        if ($state.SkipTrx[$k]) { continue }
        if ($state.BadTrx[$k]) { [IO.File]::WriteAllText((Join-Path $dir "cycle1\$tag.trx"), '<TestRun><Results>'); continue }
        New-Trx (Join-Path $dir "cycle1\$tag.trx") $state.Results[$k] $state.TotalOverride[$k]
    }
    return $dir
}
$cases = [ordered]@{
    'valid'                 = @{ Expect = 0; Mutate = { param($s) } }
    'missing-test'          = @{ Expect = 1; Reason = 'missing tests'; Mutate = { param($s) $s.Results['3c'].RemoveAt(0) } }
    'duplicate-test'        = @{ Expect = 1; Reason = 'duplicate tests'; Mutate = { param($s) $null = $s.Results['3c'].Add([pscustomobject]@{ Name = 'MIO2.Tests.SomeOtherTests.Case(x: 1)'; Outcome = 'Passed' }) } }
    'unexpected-test'       = @{ Expect = 1; Mutate = { param($s) $null = $s.Results['3c'].Add([pscustomobject]@{ Name = 'MIO2.Tests.SomeOtherTests.Surprise'; Outcome = 'Passed' }) } }
    'wrong-partition'       = @{ Expect = 1; Reason = 'wrong partition'; Mutate = { param($s) $s.Results['3c'].RemoveAt(0); $null = $s.Results['1'].Add([pscustomobject]@{ Name = 'MIO2.Tests.SomeOtherTests.Case(x: 1)'; Outcome = 'Passed' }) } }
    'failed-test'           = @{ Expect = 1; Reason = '1 failed'; Mutate = { param($s) $s.Results['2'][0].Outcome = 'Failed' } }
    'skipped-test'          = @{ Expect = 1; Reason = 'not executed'; Mutate = { param($s) $s.Results['3a'][0].Outcome = 'NotExecuted' } }
    'nonzero-exit'          = @{ Expect = 1; Mutate = { param($s) $s.Exit['3b'] = 1 } }
    'mixed-commit'          = @{ Expect = 1; Mutate = { param($s) $s.Commit['2'] = ('b' * 40) } }
    'inventory-other-commit'= @{ Expect = 1; Mutate = { param($s) $s.InvCommit = ('b' * 40) } }
    'dirty-tree'            = @{ Expect = 1; Mutate = { param($s) $s.Dirty['3c'] = 2 } }
    'dirty-inventory'       = @{ Expect = 1; Mutate = { param($s) $s.InvDirty = 1 } }
    'leftover-database'     = @{ Expect = 1; Mutate = { param($s) $s.LeftDbs['1'] = 1 } }
    'missing-trx'           = @{ Expect = 1; Mutate = { param($s) $s.SkipTrx['2'] = $true } }
    'malformed-trx'         = @{ Expect = 1; Mutate = { param($s) $s.BadTrx['3a'] = $true } }
    'counter-mismatch'      = @{ Expect = 1; Mutate = { param($s) $s.TotalOverride['3b'] = '5' } }
    'incomplete-cycle'      = @{ Expect = 1; Mutate = { param($s) $s.SkipTrx['3c'] = $true; $s.SkipRecord['3c'] = $true } }
}
$failures = 0
try {
    foreach ($name in $cases.Keys) {
        $dir = New-Case $name $cases[$name].Mutate
        $out = & (Join-Path $PSScriptRoot 'Test-CycleEvidence.ps1') -EvidenceDir $dir -Cycle 1 -ExpectedCommit $commit 2>&1
        $code = $LASTEXITCODE
        $ok = ($code -eq $cases[$name].Expect)
        if ($cases[$name].Reason -and -not ((@($out) -join ' ') -match [regex]::Escape($cases[$name].Reason))) { $ok = $false }
        if (-not $ok) { $failures++ }
        $first = (@($out) | Where-Object { "$_" -match 'INVALID|VALID' } | Select-Object -First 1)
        $detail = (@($out) | Select-Object -Skip 1 -First 1)
        Write-Output ("{0,-24} expected={1} got={2} {3}  {4}" -f $name, $cases[$name].Expect, $code, $(if ($ok) { 'OK' } else { 'WRONG' }), "$detail".Trim())
    }
    # Partition helpers: class extraction and filters.
    if ((Get-TestClass 'MIO2.Tests.Outer+Inner.Nested') -ne 'Outer+Inner') { $failures++; 'Get-TestClass nested: WRONG' }
    if ((Get-TestClass 'MIO2.Tests.SomeOtherTests.Case(x: "a.b")') -ne 'SomeOtherTests') { $failures++; 'Get-TestClass args with dots: WRONG' }
    if ((Get-PartitionFilter '3c' $config) -notmatch '^FullyQualifiedName!~MIO2\.Tests\.') { $failures++; 'filter 3c: WRONG' }
} finally {
    Remove-Item -Recurse -Force $root -ErrorAction SilentlyContinue   # only the temporary directory created above
}
if ($failures) { Write-Output "SELF-TEST FAILED ($failures)"; exit 1 }
Write-Output "SELF-TEST PASSED ($($cases.Count) evidence cases + helper checks)"
exit 0
