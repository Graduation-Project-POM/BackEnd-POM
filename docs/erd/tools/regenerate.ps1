# Rebuilds every diagram and the DBML from the backend source. Never opens a database connection.
# Needs: .NET 9 SDK, Node.js 18+, Google Chrome (or set $env:CHROME_PATH).
$ErrorActionPreference = 'Stop'
$tools = $PSScriptRoot
$backend = (Resolve-Path (Join-Path $tools '..\..\..')).Path.Replace('\', '/')
$work = Join-Path ([IO.Path]::GetTempPath()) "pmo-erd-$PID"
New-Item -ItemType Directory -Force $work | Out-Null

Copy-Item "$tools\Program.cs.txt" "$work\Program.cs"
Copy-Item "$tools\efdump.csproj.txt" "$work\efdump.csproj"
Copy-Item "$tools\package.json.txt" "$work\package.json"
Copy-Item "$tools\gen.js", "$tools\academic.js", "$tools\dbml.js", "$tools\verify.js" $work

function Invoke-Step { param($Exe, $Arguments) & $Exe @Arguments; if ($LASTEXITCODE -ne 0) { throw "$Exe failed" } }

Push-Location $work
try {
    Invoke-Step dotnet @('build', 'efdump.csproj', '-v', 'q', '--nologo', "-p:Backend=$backend", '-o', 'out')
    Invoke-Step dotnet @('out\efdump.dll', 'schema.json', 'create.sql')
    Invoke-Step npm @('install', '--no-audit', '--no-fund')
    $env:PMO_BACKEND = $backend
    $env:PMO_SCHEMA = Join-Path $work 'schema.json'
    $env:PMO_SQL = Join-Path $work 'create.sql'
    Invoke-Step node @('gen.js')
    Invoke-Step node @('academic.js')
    Invoke-Step node @('dbml.js')
    Invoke-Step node @('verify.js')
}
finally {
    Pop-Location
    Remove-Item -Recurse -Force $work -ErrorAction SilentlyContinue
}
