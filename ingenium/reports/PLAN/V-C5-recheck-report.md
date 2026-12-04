# devaicleaner-u6-scope-verifier — V-C5 bounded recheck

## Result

Verifier: `ok`. B1 is closed for the 15-file corrected overlay on `feat/closeout-c5`, `D:\AgentWork\WorkTrees\DevAICleaner\C5`, with writer `HEAD` at `a42b7be81a38a188c69324ad6b4d46104528d4e9`; verified in a fresh scratch clone without commits.

## Specs covered

- **C5 / Flow 1 / B1 — pass.** The native inventory keeps logical drives and Mount Manager GUID/path records separate. `WindowsManualScope.cs:138–159,176–205` reconciles volume GUIDs only after effective DOS roots have passed ordinary validation and coalescing. A mounted volume without a verified effective root is explicitly omitted, including when its nominal letter is absent, belongs to another verified volume, or fails validation. Unknown identity cannot suppress an omission. Mount metadata supplies labels only; it is not opened as a search root.
- **B1 positive and negative cases — pass.** Synthetic tests confirmed absent, different, failed, ambiguous and unknown mappings, GUID/name fallback when paths are unavailable, and a represented volume with ordinary duplicate drive aliases. Independent cases also verified that a proven GUID match under a different letter suppresses the mount omission, but a matching letter with a different GUID does not. Mixed inventories retained the allowed fixture observation once and reported `Partial` both at preparation and on execution, with the expected omission counts and no re-inventory. A represented-only case remained `Complete`; with no effective root the scanner refused and showed the omission.
- **B1 boundedness — pass.** Native enumeration limits volume records and uses a fixed-size path buffer. The combined preview allows 128 rows and refuses with `TraversalCapacity` and no plan at 129; the independent probe verified both edges. Candidate cases also checked too many mounts and too many mount paths. Overflow does not silently truncate into a successful plan.

## Changes

- None to the candidate or base. Only this report was retained; the synthetic probe existed solely in owned scratch.

### Manifest verification

Verified all 15 writer hashes before overlay, all 15 scratch hashes immediately after the byte copy, then both writer and scratch hashes after the separate gates. The 12 unchanged entries match the exact hashes in `V-C5-verifier-report.md`; no original manifest entry was removed, and the two handoff reports were excluded. These were the only differences against the prior 14-file candidate:

| Candidate path | Delta | SHA-256 |
|---|---|---|
| `src/DevAICleaner.Windows/Scanning/ManualVolumeInventory.cs` | Revised | `eb7b122bb2730afdc1b879bd49c0d7b6d6dbb870ab25909b037a05e48e98a4f3` |
| `src/DevAICleaner.Windows/Scanning/WindowsManualScope.cs` | Revised | `ce0aeab320dd5d84b9a774306d8cbeec69c1cfe423a2895531b2994e3a5a28cc` |
| `tests/DevAICleaner.Scan.Tests/ScopeSelection/ManualMountInventoryTests.cs` | Added | `e5b12f5865a3aa741b2e721853b7d9186cc0dd11e2c87e3e4cd8170c03ef8e91` |

## RED / GREEN evidence

- RED: Not rerun by the verifier. The prior finding was static; the correction worker's report records seven failures under the former predicate using synthetic metadata, not host mappings.
- GREEN: 22/22 ScopeSelection tests passed; the nine B1 cases passed again under a separate direct filter. Five independent scratch probe cases passed.

## Gates or probes

`$r` was `D:\AgentWork\Temp\DevAICleaner\ingenium-zvkbmqsd`. SDK `11.0.100`; target .NET 10. For every .NET gate, `TMPDIR`, `TMP`, `TEMP` pointed to `$r\tmp`; `DEVAICLEANER_TEST_SCRATCH`, `DEV_AICLEANER_DESKTOP_FIXTURE_PARENT`, and `DEVAICLEANER_U6_TEST_SCRATCH` pointed to `$r\scan`, `$r\desktop`, and `$r\u6`, respectively, using canonical backslashes. `DOTNET_CLI_TELEMETRY_OPTOUT=1`. All gates ran separately with native exit codes and completed within the watchdog window.

| Command | Observed result |
|---|---|
| Writer `git rev-parse HEAD`, `git branch --show-current`; `python -c "import os, tempfile; print(tempfile.mkdtemp(prefix='ingenium-', dir=os.environ['TMPDIR']))"` | Exit 0; verified writer branch/base and allocated new off-system scratch. |
| `git clone --no-local --no-checkout <writer> "$r\repo"`; `git -C "$r\repo" checkout --detach a42b7be81a38a188c69324ad6b4d46104528d4e9` | Exit 0; isolated local clone. No CodeGraph setup. |
| `git ls-files --modified --others --exclude-standard` in writer and overlay; `Get-FileHash -LiteralPath <file> -Algorithm SHA256` at each check; `git diff --check` after gates | Exit 0; authorized deltas only; exact hashes as above. Git reported line-ending notices only. |
| `dotnet restore DevAICleaner.slnx --source "$r\nuget-offline-source" --ignore-failed-sources -p:NuGetAudit=false` | Exit 0; nine projects, cache-only with an empty local source. |
| `dotnet build DevAICleaner.slnx --no-restore --disable-build-servers` | Exit 0; zero warnings/errors. |
| `dotnet test tests/DevAICleaner.Scan.Tests/DevAICleaner.Scan.Tests.csproj --no-build --filter 'FullyQualifiedName~.ScopeSelection.' --disable-build-servers` | Exit 0; 22 passed, 0 skipped. |
| `dotnet test tests/DevAICleaner.Scan.Tests/DevAICleaner.Scan.Tests.csproj --no-build --filter 'FullyQualifiedName~.ManualMountInventoryTests.' --disable-build-servers` | Exit 0; all nine B1 cases passed again, not counted as additional unique tests. |
| In `$r\probe`: `dotnet restore Recheck.csproj --source "$r\nuget-offline-source" --ignore-failed-sources -p:NuGetAudit=false`; separately `dotnet build Recheck.csproj --no-restore --disable-build-servers`; separately `dotnet run --project Recheck.csproj --no-build --no-restore` | Exit 0 each; zero warnings/errors. Five independent cases passed: absent and represented volumes in one inventory, matching letter/different GUID, matching GUID/different letter, exactly 128 combined rows, 129 rows refused. The probe referenced the verified assemblies and created one disposable file. |

**Test discovery:** `rg -n 'ManualVolumeSnapshot|ManualMountedVolume|ManualVolume|SnapshotManualVolumes|PrepareManualAsync|ManualScopeKind\.WholeComputer|MountInventory' tests -g '*.cs'` and `rg -l 'ManualRootAnchor|IsIncompleteSelection|ManualRootSelection|ManualScanPreparation|SkipReason\.UnsupportedVolume|TraversalCapacity' tests -g '*.cs'` both exited 0 (pipes in these expressions are regex alternation). `ManualMountInventoryTests.cs` and `ManualScopeTests.cs` ran. `ScannerTests.cs` matched only because it checks directory traversal capacity, not mount inventory; it was not rerun. Desktop, AgentAccess, standalone MCP and the full suite were outside this blockers-only recheck.

**Documentation:** Context7 resolved `/websites/learn_microsoft_en-us_windows_win32_api` and `/dotnet/docs`. Checked `FindFirstVolumeW`, `FindNextVolumeW`, `GetVolumePathNamesForVolumeNameW` (MULTI_SZ/length), `GetVolumeNameForVolumeMountPointW` (GUID) and `QueryDosDevice` mapping semantics. Context7 returned current .NET path-format docs in lieu of an indexed 10.0 version; official Microsoft Learn fallback covered `.NET 10 DriveInfo.GetDrives`, `FindNextVolumeW` termination and local-vs-global DOS name precedence.

## Blockers and open questions

- None for B1. The native inventory and actual mount mappings were reviewed statically, not invoked against the host. Whole PC used simulated metadata and only disposable fixture paths; the existing explicit-drive fixture test verified backing-drive metadata and traversed only its synthetic Temp subtree. No production data, profile inventory, endpoint, owner UI, elevation or destructive operation.

## Worse than base

- None observed in the bounded recheck. The 13 existing C5 ScopeSelection cases remained green and the new reconciliation produced the expected complete, partial or refused outcome. No new base-wide comparison was run.

## Scratch paths

- Removed owned root `D:\AgentWork\Temp\DevAICleaner\ingenium-zvkbmqsd`, including `repo`, `probe`, `tmp`, `scan`, `desktop`, `u6` and `nuget-offline-source`. No process referenced that root before cleanup; one reparse entry was unlinked without following it. Root absence was verified, with no leftovers.

devaicleaner-u6-scope-verifier-DONE: V-C5 ok worse=0 a42b7be B1 closed: unrepresented mounts are explicit and the preview remains bounded.
