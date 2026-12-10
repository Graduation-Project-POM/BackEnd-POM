<#
.SYNOPSIS
  Sanitized secret scan of the staged diff. Prints pattern names and counts only, never matched values.
  Exit 0 = nothing found; 1 = a pattern matched or a risky file name is staged.
#>
. (Join-Path $PSScriptRoot 'common.ps1')
Push-Location $script:RepoRoot
try {
    $diff = (git -c core.quotepath=off diff --cached -U0 --no-color --text) -join "`n"
    $files = @(git -c core.quotepath=off diff --cached --name-only)
} finally { Pop-Location }
$added = (($diff -split "`n") | Where-Object { $_.StartsWith('+') -and -not $_.StartsWith('+++') } | ForEach-Object { $_.Substring(1) }) -join "`n"
$patterns = [ordered]@{
    aws_access_key        = 'AKIA[0-9A-Z]{16}'
    aws_secret_like       = '(?i)secret[_-]?key\s*[:=]\s*[''"][A-Za-z0-9/+]{30,}'
    private_key           = '-----BEGIN [A-Z ]*PRIVATE KEY'
    connection_password   = '(?i)(password|pwd)\s*=\s*[^;"''\s{$]{4,};'
    jwt                   = 'eyJ[A-Za-z0-9_-]{10,}\.[A-Za-z0-9_-]{10,}'
    email_not_example     = '[A-Za-z0-9._%+-]+@(?!example\.(test|com)\b)(?!localhost\b)[A-Za-z0-9-]+\.[A-Za-z.]{2,}'
    gmail                 = '(?i)gmail\.com'
    signing_key_value     = '(?i)signingkey"?\s*[:=]\s*"[^"]{8,}'
}
$hits = 0
foreach ($k in $patterns.Keys) {
    $n = [regex]::Matches($added, $patterns[$k]).Count
    $hits += $n
    Write-Output "${k}: $n"
}
$risky = @($files | Where-Object { $_ -match '(?i)(appsettings\.(?!json$|Development\.json$)|(^|/)secrets?\.json$|(^|/)\.env|\.bak$|backup|\.pfx$|\.key$|docs/backend-audit|\.idea|dataSources|\.trx$|fingerprint.*\.txt$)' })
Write-Output "risky file names: $($risky.Count)"
Write-Output "staged files: $($files.Count)"
if ($hits -gt 0 -or $risky.Count -gt 0) { exit 1 }
exit 0
