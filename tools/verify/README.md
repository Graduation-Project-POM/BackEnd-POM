# Local verification scripts

Reproducible local verification for this backend on a Windows development machine (Windows PowerShell 5.1,
.NET SDK, SQL Server LocalDB, `dotnet-ef` local tool). These scripts are **not** hosted CI: they do not
configure GitHub Actions and do not resolve TEST-01, ARCH-09 or the CI parts of SEC-01/SEC-20.

## Safety properties

- No credentials in any script; no connection string is printed.
- Evidence (TRX files, logs, fingerprints, memory records) is written **outside** the repository; the scripts
  refuse an evidence directory inside this repository or its parent repository.
- Never push, merge, deploy, rewrite history, apply migrations, repair counters or change business data.
- The only database access outside disposable test databases is `Test-PmoDevIntegrity.ps1`, which reads
  `PMO_Dev` on `(localdb)\MSSQLLocalDB` only, only with `-ReadOnlyPmoDev`, and refuses a SQL file that could write.
- Leftover test databases, media folders and test hosts are **reported, never deleted**.
- One test process at a time; resource settings only (`DOTNET_GCConserveMemory=5`, no MSBuild node reuse,
  no build servers). Test selection, repetitions and assertions are those of the test project.

## Files

| File | Purpose |
|---|---|
| `partitions.json` | Deterministic partitions: explicit class lists for P1, P2, P3a, P3b; P3c is the complement |
| `common.ps1` | Shared helpers (partition mapping, filters, repository state, leftovers) |
| `Invoke-StaticChecks.ps1` | Clean tree, full rebuild, warning comparison, vulnerability scan, pending model changes, migration count and unchanged `Migrations/` |
| `Invoke-StagedSecretScan.ps1` | Sanitized scan of the staged diff (pattern counts only) |
| `New-TestInventory.ps1` | Complete test inventory (`--list-tests`, parameterized cases individually) and partition proof |
| `Invoke-TestPartition.ps1` | Runs one partition of one cycle; TRX + run record (commit, clean tree, exit code, duration, memory, leftovers) |
| `Test-CycleEvidence.ps1` | Verifies one cycle from evidence only: 0 missing / extra / duplicate / wrong-partition / failed / skipped; exit codes; same commit; clean tree; no leftovers |
| `Invoke-RegressionGate.ps1` | Runs or resumes N cycles (default 3) and verifies each |
| `Test-PmoDevIntegrity.ps1` | Read-only: PMO_Dev migration count, fingerprint vs. baseline, reconciliation dry run |
| `SelfTest-Verifier.ps1` | Proves the verifier rejects invalid evidence (17 cases) |
| `fingerprint.sql` | Read-only deterministic database fingerprint |

## Running a package verification gate

```powershell
$t = '.\tools\verify'
$e = 'C:\Users\<you>\PMO_Verification\<package>_<commit>'       # outside the repository, new per commit

powershell -NoProfile -ExecutionPolicy Bypass -File $t\SelfTest-Verifier.ps1
powershell -NoProfile -ExecutionPolicy Bypass -File $t\Invoke-StaticChecks.ps1 -EvidenceDir $e -WarningBaseline <previous gate>\warnings.txt
powershell -NoProfile -ExecutionPolicy Bypass -File $t\Invoke-RegressionGate.ps1 -EvidenceDir $e -Cycles 3
powershell -NoProfile -ExecutionPolicy Bypass -File $t\Test-PmoDevIntegrity.ps1 -ReadOnlyPmoDev -BaselineFingerprint <baseline fingerprint> -EvidenceDir $e
```

`Invoke-RegressionGate.ps1` is resumable: completed partitions of the same commit are kept; use
`-MaxPartitions 1` to run one partition per invocation. A failed or interrupted partition stops the gate; after
investigation resume with `-RerunFailed`. Any change to code, tests, dependencies or test configuration needs a
new evidence directory (the gate refuses evidence of another commit). A gate passes only when every cycle's
`verdict.json` is valid — a script exit code alone is not accepted as evidence.

Exit codes: 0 passed; 1 failed/invalid; 2 refused (usage or unsafe target); 3 gate incomplete (resume).
