# devaicleaner-u6-worker — V-C6

## Result

`ok-debt`: independently verified the uncommitted nine-file candidate on `feat/closeout-c6` at base `a42b7be81a38a188c69324ad6b4d46104528d4e9`, in a detached scratch clone overlaid from `D:/AgentWork/WorkTrees/DevAICleaner/C6`. No hard-clause failures or regressions found; one consumer error-handling advisory below.

## Specs covered

- **C6 / strict versioned preferences — pass.** Reviewed `CatalogJson` and `DetectionCatalogStore` and ran the RuleEditing suite within the brief's limits. Input is byte-bounded, UTF-8 checked, and schema/depth/type/member checked; validation rejects unknown or duplicate identifiers, invalid paths/metadata, and excessive rules or effective protections. Independent public probes accepted exactly 65,536 v1 and 524,288 v2 bytes and rejected one byte over each without returning a snapshot or changing the input/committed bytes.
- **Flow 2 / migration, restore and editable catalog — pass.** Fixture tests covered no write on open, v1 disabled rules and personal paths, migration to v2 without rewriting v1, persistence of the inherited floor after v1 disappears, merging later v1 restrictions, and restoring factory rules without dropping either set of protections. Add/edit/duplicate/disable/remove round-trip; the retained factory source and returned collections are immutable.
- **Flow 2 / read, save and conflict failures — pass.** A bad or unreadable present file cannot yield defaults or a usable new snapshot. Stale revision, held writer lock, denied replacement and invalid draft do not publish the draft; the prior snapshot stays unchanged. As reviewed, the store takes an exclusive writer lock, verifies the two input revisions, flushes a unique sibling temp, rechecks revisions, and performs a single same-volume replacement on verified local NTFS. There is no copy fallback or rewrite in place. The fixture with a blocked replacement kept identical destination bytes and left no temp.
- **Action limits / provenance, preview and paths — pass.** Only a nominal, unchanged and enabled factory row returns the original `ScanCatalog.Factory` reference. Custom/edited/duplicated rows do not acquire one, even with identical fields after round-trip. Preview is pure in-memory matching with component-bound scope and exclusions; it rejects ambiguous path syntax, cannot authorize or traverse a path, and does not execute patterns as code. A typed root fully covered by a protection is refused or disabled, and the protection still takes precedence over descendant matches. Reparse refusal was reviewed in the reused handle-relative open/tag checks; the symbolic-link test was outside this verifier's runtime probe grant.
- **Action limits / scanner, MCP and composition — pass for C6.** The only existing runtime diffs are shared constants and an internal settings construction helper. No desktop, scanner orchestration, MCP or action-policy changes. The same 29 focused legacy tests passed on base and the candidate, including injected v1 restrictions, scoped grants, `.NET obj` inspection-only behavior, and the MCP tool surface. C7/C8 composition and destructive runtime behavior were not tested.

## Changes

None to the candidate, writer checkout, or production source. Only this report was written outside owned scratch. The independent probe project was kept beside, not in, the clone.

## RED / GREEN evidence

- RED: not applicable to independent verification; no candidate code or tests were fixed. The negative assertions ran against the candidate and checked exact failure statuses, null snapshots, and unchanged bytes as applicable.
- GREEN: candidate restore and forced rebuild passed; 44 authorized RuleEditing cases and 29 focused base-matched legacy cases passed (73 candidate tests, 0 failures or skips in the selected runs). Three additional independent public probe scenarios passed.

## Gates or probes

Candidate identity: writer `HEAD`/branch read as `a42b7be` / `feat/closeout-c6`. `git --no-optional-locks -C <writer> status --porcelain=v1 --untracked-files=all` yielded only the nine mapped files and the writer report. `Get-FileHash -Algorithm SHA256` matched each source before copying and each overlay after copying, and matched both sets again after the gates (9/9 each time). `git diff --check` exited 0 with LF/CRLF normalization notices for the two tracked files. No CodeGraph initialization, commits, or writes to writer state.

| SHA256 | File |
|---|---|
| `c16b4dcb684860d3bc5c25809d3a732048e05224a08c124ca6daa9205ef547e5` | `src/DevAICleaner.Core/ScanCatalog.cs` |
| `ccb753ab66e2f157c08ef33970c00f70d24c123eed375b443624814860ea8328` | `src/DevAICleaner.Core/ScanPolicy.cs` |
| `3eeadfde1e4177f23fd2f2399950ff3b6b2949e174a497bfa0473a505d25f7a8` | `src/DevAICleaner.Core/RuleEditing/DetectionCatalog.cs` |
| `c597c2017222375b2f5a073fd93798176378040e9d174173470b216d4b1285c2` | `src/DevAICleaner.Core/RuleEditing/DetectionRule.cs` |
| `98e5f4bfabe4173d15f330282d3ec2969ff3693171be2637d40f388e4e7163c2` | `src/DevAICleaner.Windows/RuleEditing/CatalogDirectoryLease.cs` |
| `5402046a35377c5c0fe0c9e5402fa3d37bad8559d54d29057d3a1fa65af64bf4` | `src/DevAICleaner.Windows/RuleEditing/CatalogJson.cs` |
| `607a8ac903024b46c63185f1fb2e2bb2a9f6d69204a893fcf7452bdf9f1aeac9` | `src/DevAICleaner.Windows/RuleEditing/DetectionCatalogStore.cs` |
| `05f27bca38e103816d7cc977676f2d90abb551473d1d372cc42b9bd93cdf6b17` | `tests/DevAICleaner.Scan.Tests/RuleEditing/DetectionCatalogStoreTests.cs` |
| `ab4e3313323f07a4caf16469563d331b6ee25277aa47114d07cca6d950066676` | `tests/DevAICleaner.Scan.Tests/RuleEditing/DetectionCatalogTests.cs` |

`ROOT=D:/AgentWork/Temp/DevAICleaner/ingenium-bd5tfyof`; `EMPTY=ROOT/empty-feed`, `PKGS=ROOT/packages`, `CACHE` is the pre-existing per-user NuGet package cache, used solely as a read-only local package feed. `python gate.py` executed each `dotnet` command separately from `ROOT/repo`; it decoded output with UTF-8 replacement, tracked native exit codes, and enforced the 15-minute no-output limit against its own child tree. None timed out. The five specified temp/fixture variables all pointed to `ROOT/fixtures`, separate from build output. `D:` was verified off the system drive, fixed NTFS, with no reparse ancestors. SDK `11.0.100`, test target `.NET 10`.

| Command | Observed result |
|---|---|
| `git clone --no-local --no-checkout -- D:/AgentWork/WorkTrees/DevAICleaner/C6 ROOT/repo`; `git checkout --detach a42b7be`; `git rev-parse HEAD` | 0 each; correct base and no pre-existing `bin`/`obj`. |
| Base: `dotnet restore DevAICleaner.slnx --source EMPTY -p:NuGetAudit=false` | 1, NU1101: isolated empty feed lacked cached packages. |
| Base and candidate separately: `dotnet restore DevAICleaner.slnx --source CACHE --packages PKGS -p:NuGetAudit=false` | 0 each; all nine projects restored on base, up to date on candidate. No remote package source. |
| Base: `dotnet build DevAICleaner.slnx --no-restore -p:UseSharedCompilation=false --disable-build-servers` | 0; 0 warnings, 0 errors. |
| Candidate: `dotnet build DevAICleaner.slnx --no-restore -t:Rebuild -p:UseSharedCompilation=false --disable-build-servers` | 0; forced rebuild, 0 warnings, 0 errors. |
| Candidate: `dotnet test tests/DevAICleaner.Scan.Tests/DevAICleaner.Scan.Tests.csproj --no-build --filter 'FullyQualifiedName~RuleEditing&FullyQualifiedName!~ReparseSettingsFileIsNotTreatedAsMissingOrWrittenThrough'` | 0; 44 passed, 0 failed/skipped. The existing OS symbolic-link case was not selected under the no-privilege/no-adversarial-OS restriction. |
| Base and candidate separately: `dotnet test DevAICleaner.slnx --no-build --filter "$legacyFilter"` | 0 each; Scan 25, Desktop 1, AgentAccess 2, MCP 1; each run 29 passed, 0 failed/skipped. |
| `dotnet restore ../probe/Probe.csproj --source EMPTY --packages PKGS -p:NuGetAudit=false` | 0; no package dependencies. |
| `dotnet build ../probe/Probe.csproj --no-restore -p:UseSharedCompilation=false --disable-build-servers` | 0; 0 warnings, 0 errors. |
| `dotnet ../probe/bin/Debug/net10.0-windows/Probe.dll` | 0; three checks passed: v1 exact/over limit, v2 exact/over limit, and stale conflict retaining custom provenance and legacy restrictions. |

`$legacyFilter` (identical for both runs):

```text
FullyQualifiedName~.CatalogTests&FullyQualifiedName!~ReparseProtectionReportsSpecificCauseAndNeverToursRoots|FullyQualifiedName~TempAgeIsExclusiveAndLogicalBytesAreLong|FullyQualifiedName~RootAndDescendantProtectionsDoNotMatchSiblingPrefixes|FullyQualifiedName~ExplicitScopeDoesNotIncludeAdjacentPaths|FullyQualifiedName~RevalidationRecomputesAgeAndSettings|FullyQualifiedName~OldUnclassifiedFileIsNotATemporaryCandidate|FullyQualifiedName~RecognizesTransitionalRestoreFilesInContiguousSdkProject|FullyQualifiedName~GenuineOfflinePackageFreeRestoreSetIsVisibleButNeverCurrent|FullyQualifiedName~OlderRecognizedDevelopmentItemsCannotEnterRevalidation|FullyQualifiedName~BindingAndValidationDoNotEnumerateAndScanOnlySelectedRootsAndModes|FullyQualifiedName~SessionProtectionsOrDisabledRulesThatChangeThePolicyInvalidateTheGrant|FullyQualifiedName~UnreadableOrInvalidSettingsRefuseBothNewBindsAndPreviouslyValidGrants|FullyQualifiedName~RealScannerSimulationLeavesSyntheticBytesAndRestrictionsUnchanged|FullyQualifiedName~LocalChoicesAndOpaqueScopeAreTheOnlyInputsToTheScanner|FullyQualifiedName~InspectionOnlyItemsCannotEnterAProposalAndExpiredDetailsAreRemoved|FullyQualifiedName~SchemasMatchTheSixTypedOperationsAndResultsAreInspectionOnly
```

- Independent search: base `git grep -l -E 'ScanSettings|ScanCatalog|ScanPolicy|TemporaryName|WindowsScanner|settings\.json|SettingsUnavailable|StaleUserTemporaryFile|ArtifactProvenanceUnverified' -- tests`; candidate repeat with `--untracked` and `DetectionCatalog|DetectionRule|CatalogStatus|RulePreview|` prepended to the regex; both exited 0. Supplemental `git grep -n -E 'DEVAICLEANER_TEST_SCRATCH|DEV_AICLEANER_DESKTOP_FIXTURE_PARENT|GetTempPath|LocalApplicationData|Stdio|NamedPipe'` over MCP tests and Scan/AgentAccess/Desktop fixtures (exit 0), followed by test-method search (exit 0), identified the fake-transport MCP schema test and fixture boundaries.
- Omitted discovered modules: `Scan.Tests/Fixture.cs` and `AgentAccess.Tests/Fixtures.cs` (helpers); `AgentAccess.Tests/AccessTests.cs`, `EndToEndTests.cs`, `PairingTests.cs`, `RetirementTests.cs`; `Mcp.Tests/PipeTests.cs`, `ProcessSmokeTests.cs`; `Scan.Tests/ContainmentTests.cs`. Partial modules ran only the cases named by the filters: `Scan.Tests/{CatalogTests,DevelopmentTests,RestoreProvenanceTests,ScannerTests,ScanScopeTests,ScanWaitTests}.cs`, `Scan.Tests/RuleEditing/DetectionCatalogStoreTests.cs`, `Desktop.Tests/InspectionTests.cs`, `AgentAccess.Tests/InspectionTests.cs`, and `Mcp.Tests/StdioTests.cs`. No full test suite, OS link or privilege probe, live MCP operation, app startup, owner data or browser.
- Docs checked: Context7 Win32 `/websites/learn_microsoft_en-us_windows_win32_api` for `CreateFileW` access/share/directory/reparse flags, `GetFinalPathNameByHandleW`, and `MoveFileExW` replacement and copy behavior. Context7 returned no relevant .NET 10 JSON documentation; verified against Microsoft Learn [JsonDocumentOptions](https://learn.microsoft.com/en-us/dotnet/api/system.text.json.jsondocumentoptions?view=net-10.0), [duplicate-property handling](https://learn.microsoft.com/en-us/dotnet/api/system.text.json.jsondocumentoptions.allowduplicateproperties?view=net-10.0), [strict serializer options](https://learn.microsoft.com/en-us/dotnet/api/system.text.json.jsonserializeroptions.strict?view=net-10.0), and [FileStream.Flush](https://learn.microsoft.com/en-us/dotnet/api/system.io.filestream.flush?view=net-10.0).

## Blockers and open questions

- No C6 blockers. **Advisory for C7/C8:** handle unavailable or unsupported per-user settings locations at bootstrap as well as `Open`/`Save` failures. `DetectionCatalogStore.ForCurrentUser()` builds and validates the path before a `CatalogStoreResult` exists, so a resolved path outside supported DOS syntax can throw `ArgumentException` at construction. Surface the failure; do not substitute defaults.
- **C8 seam:** bind each draft to the snapshot it came from. Use `Open(previousSnapshot)` on refresh. On failure keep the last valid snapshot for display but start no search or grant and authorize no revalidation; never publish an unsaved draft or silently retry it against a different revision. Manual uses `ForMode` and `ManualProtections` intersected with explicitly selected roots and all mandatory protection and identity checks. Never treat a custom/edited match as more than inspection-only; an original factory reference dispatches to independent verification, it does not confer eligibility. MCP keeps runtime factory rules and expressly shared folders and may consume only `LegacyRestrictions`, which retains inherited v1 disable IDs. After successful save, invalidate affected selections and simulations and retire the active MCP generation before publishing new results, as required by the plan. These consumer behaviors were reviewed as requirements, not exercised here.
- **Continuity limit:** the store serializes cooperating writers. The two-file fingerprint detects changes observed before publication; `Open(previous)` rejects source downgrade and loss of the observed inherited v1 floor. Neither makes rename a two-file compare-and-swap against non-cooperating writers, proves freshness of an otherwise valid replacement with the same inherited floor, or detects identical-byte replacement. After restart without a trusted prior snapshot, removal of both files is indistinguishable from first use; v1 restrictions observed but not yet copied into v2 are not recoverable if deleted. This is atomic publication of a preferences file for ordinary operation, not a tamper-proof authorization mechanism or a verified power-loss recovery protocol.

## Worse than base

- None (`worse=0`). Same 29 focused cases on both inputs: legacy settings fail-closed behavior, temp age/name and scope, project artifacts staying inspection-only, Desktop simulation, MCP scope restrictions and operation schema.

## Scratch paths

- Removed `D:/AgentWork/Temp/DevAICleaner/ingenium-bd5tfyof` in full, including `repo`, `probe`, `fixtures`, `packages`, `empty-feed`, `cli`, `http-cache` and `gate.py`. Checked for owned gate processes and walked without following reparses (none found). Initial cleanup exited 1 on read-only Git pack files; retry cleared read-only attributes only on the owned single-link pack files, exited 0, and verified the scratch root no longer existed.

devaicleaner-u6-worker-DONE: V-C6 ok-debt worse=0 a42b7be 9 hashes matched; 73 candidate tests and 3 independent probes passed; bootstrap advisory for C7/C8
