# Shared helpers for the local verification scripts (dot-source this file).
# Windows PowerShell 5.1 compatible. Never prints secrets or connection strings, never writes to PMO_Dev,
# never deletes anything: leftovers are only reported.

$ErrorActionPreference = 'Stop'
$script:RepoRoot = (Resolve-Path (Join-Path $PSScriptRoot '..\..')).Path
$script:TestProject = Join-Path $script:RepoRoot 'tests\MIO2.Tests\MIO2.Tests.csproj'
$script:TestNamespace = 'MIO2.Tests'
$script:LocalDbServer = '(localdb)\MSSQLLocalDB'

function Get-PartitionConfig {
    $cfg = Get-Content (Join-Path $PSScriptRoot 'partitions.json') -Raw | ConvertFrom-Json
    $map = @{}
    foreach ($p in $cfg.partitions.PSObject.Properties) { $map[$p.Name] = @($p.Value) }
    # An entry is a class ("Foo") or one exact test method ("Foo::Bar"). Each entry belongs to one
    # partition only, and a class is either listed whole or split by method, never both.
    $seen = @{}; $wholeClasses = @{}; $splitClasses = @{}
    foreach ($k in $map.Keys) { foreach ($c in $map[$k]) {
        if ($seen.ContainsKey($c)) { throw "partitions.json: $c is listed in partitions $($seen[$c]) and $k" }
        $seen[$c] = $k
        if ($c.Contains('::')) { $splitClasses[$c.Substring(0, $c.IndexOf('::'))] = $true } else { $wholeClasses[$c] = $true } } }
    foreach ($c in $splitClasses.Keys) {
        if ($wholeClasses.ContainsKey($c)) { throw "partitions.json: class $c is listed whole and split by method" } }
    [pscustomobject]@{ Order = @($cfg.order); Classes = $map }
}

# Class name of a test from its fully qualified display name, e.g.
# "MIO2.Tests.Foo.Bar(x: 1)" -> "Foo"; nested classes "MIO2.Tests.Outer+Inner.M" -> "Outer+Inner".
function Get-TestClass([string]$testName) {
    $name = $testName
    $paren = $name.IndexOf('(')
    if ($paren -ge 0) { $name = $name.Substring(0, $paren) }
    $prefix = "$script:TestNamespace."
    if (-not $name.StartsWith($prefix)) { return $null }
    $rest = $name.Substring($prefix.Length)
    $lastDot = $rest.LastIndexOf('.')
    if ($lastDot -lt 0) { return $null }
    return $rest.Substring(0, $lastDot)
}

# Method name of a test ("MIO2.Tests.Foo.Bar(x: 1)" -> "Bar").
function Get-TestMethod([string]$testName) {
    $name = $testName
    $paren = $name.IndexOf('(')
    if ($paren -ge 0) { $name = $name.Substring(0, $paren) }
    return $name.Substring($name.LastIndexOf('.') + 1)
}

function Get-PartitionOf([string]$testName, $config) {
    $class = Get-TestClass $testName
    $entry = "${class}::$(Get-TestMethod $testName)"
    foreach ($k in $config.Classes.Keys) { if ($config.Classes[$k] -contains $entry) { return $k } }
    foreach ($k in $config.Classes.Keys) { if ($config.Classes[$k] -contains $class) { return $k } }
    return '3c'
}

# Filter term for one entry: a whole class (prefix) or one exact method (all its cases).
function Get-EntryFilter([string]$entry, [bool]$exclude) {
    if ($entry.Contains('::')) {
        $fqn = "$script:TestNamespace.$($entry.Replace('::', '.'))"
        if ($exclude) { return "FullyQualifiedName!=$fqn" } else { return "FullyQualifiedName=$fqn" }
    }
    if ($exclude) { return "FullyQualifiedName!~$script:TestNamespace.$entry." } else { return "FullyQualifiedName~$script:TestNamespace.$entry." }
}

# dotnet test --filter expression selecting exactly one partition.
function Get-PartitionFilter([string]$partition, $config) {
    if ($config.Classes.ContainsKey($partition)) {
        return ($config.Classes[$partition] | ForEach-Object { Get-EntryFilter $_ $false }) -join '|'
    }
    if ($partition -ne '3c') { throw "unknown partition $partition" }
    $all = @(); foreach ($k in $config.Classes.Keys) { $all += $config.Classes[$k] }
    # Whole classes first, then single methods.
    $all = @($all | Where-Object { -not $_.Contains('::') }) + @($all | Where-Object { $_.Contains('::') })
    return ($all | ForEach-Object { Get-EntryFilter $_ $true }) -join '&'
}

# Evidence must live outside the repository (it may contain local paths, timings and database fingerprints).
function Assert-OutsideRepo([string]$path) {
    $full = [IO.Path]::GetFullPath($path)
    if ($full.StartsWith($script:RepoRoot, [StringComparison]::OrdinalIgnoreCase)) {
        throw "Evidence directory must be outside the repository: $full"
    }
    $parent = Split-Path $script:RepoRoot -Parent
    if ((Test-Path (Join-Path $parent '.git')) -and $full.StartsWith($parent, [StringComparison]::OrdinalIgnoreCase)) {
        throw "Evidence directory must be outside the parent repository: $full"
    }
    return $full
}

function Get-FreeMemoryMB { [math]::Round((Get-CimInstance Win32_OperatingSystem).FreePhysicalMemory / 1KB) }

function Invoke-LocalDbScalar([string]$query) {
    $out = & sqlcmd -S $script:LocalDbServer -E -h -1 -W -b -Q "SET NOCOUNT ON; $query" 2>&1
    if ($LASTEXITCODE -ne 0) { throw "sqlcmd failed" }
    return (($out | Where-Object { "$_".Trim() -ne '' }) | Select-Object -First 1).ToString().Trim()
}

# Disposable resources created by the test suite. Reported only; this tooling never deletes them.
function Get-LeftoverResources {
    $media = Join-Path $env:TEMP 'pmo-test-media'
    [pscustomobject]@{
        TestDatabases = [int](Invoke-LocalDbScalar "SELECT COUNT(*) FROM sys.databases WHERE name LIKE 'PMO[_]Test[_]%'")
        MediaFolders  = if (Test-Path $media) { @(Get-ChildItem $media -Directory).Count } else { 0 }
        TestHosts     = @(Get-Process -Name testhost -ErrorAction SilentlyContinue).Count
    }
}

function Get-RepoState {
    Push-Location $script:RepoRoot
    try {
        [pscustomobject]@{
            Commit     = (git rev-parse HEAD).Trim()
            Short      = (git rev-parse --short HEAD).Trim()
            Branch     = (git rev-parse --abbrev-ref HEAD).Trim()
            DirtyFiles = @(git status --porcelain).Count
        }
    } finally { Pop-Location }
}

function Write-Json($object, [string]$path) {
    $object | ConvertTo-Json -Depth 6 | Out-File -FilePath $path -Encoding utf8
}
