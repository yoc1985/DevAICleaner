# devaicleaner-dg4a — DG4a

## Result

Worker: `ok`. Code candidate `f4416a785099006dd4836c0017ab61c1b04aa6e5` on `feat/manual-file-evidence` in `D:/AgentWork/WorkTrees/DevAICleaner/DG4a`, based on `1b35004`, is ready for independent verification.

## Specs covered

- **S3 / DG4a:** Associate the exact saved entry with a single reviewed IA/development folder scan and its local generation token, without modifying search behavior. Only that scanner's latest reference-equal completed manual result can start a check. Preview, ordinary scans and stale, partial, cancelled, or foreign observations do not supply saved-source provenance. An empty complete result is sufficient to start; it is not evidence that the file existed at scan time.
- **S4 / DG4a:** Check one canonical direct child under prepared/live matching volume, root and ancestor identities. Verify exact registry entry and effective Windows/session/store restrictions before observing the leaf and again before returning; do not reconstruct an entry by path. Use existing read-only, no-follow nodes and reject aliases, ambiguity, reparses, unsafe leaves, multiple links, named streams, `obj`, protected and settings/Temp paths, and changed or inaccessible state. Return a separate historical observation with no held handles and no file contents.
- **S4 / Git:** Check `.git` case-insensitively and conservatively refuse visible bare/admin patterns or inconclusive probes at each physical ancestor through the volume root. Do not execute Git, read marker contents, follow pointers, or claim the picker has established that a file is unversioned. A marker-free external binding or nonstandard layout may be unobservable.
- **Isolation:** No cleanup authority, permission, action, list/promotion, UI, rule editing, Shell integration, agent or MCP changes. The picker shares the existing bounded read slot; cancellation or timeout can return while the original worker unwinds, without freeing its slot early or publishing evidence later.

## Changes

- `src/DevAICleaner.Core/ManualSelection/ManualFileMetadata.cs`: Immutable path-component and leaf metadata.
- `src/DevAICleaner.Windows/ManualSelection/{ManualFileEvidence,WindowsManualFileSelection,ManualFileGit}.cs`: Saved-source scan entry point, one-file check, local Git marker probes and independent result contract.
- `src/DevAICleaner.Windows/Scanning/{WindowsManualScope,WindowsCleanupAdmission}.cs`: Capture existing prepared chain identities for the one-folder development shape; associate the saved source with the existing manual observation slot. Ordinary scanning and factory action admission are unchanged. `WindowsScanner.cs` did not need changes.
- `tests/DevAICleaner.Scan.Tests/ManualSelection/ManualSelectionTests.cs`: 39 cases, including exact-result provenance, same-path replacement/reapproval, registry/policy changes, path/metadata protections, `.NET obj`, Git marker presence and uncertainty, cancellation, deadline, supersession, busy slot retention, and intact files/registry. Supplemental hard-link and single-link control used the public API and a scratch fixture without introducing test P/Invoke or a product dependency.

Documentation: Reused the brief's Context7 Win32 evidence for `GetFileInformationByHandleEx`, `FileIdInfo`, volume serial, file identifier, and basic/standard/stream metadata. Resolved `.NET` to Context7 `/dotnet/docs` and checked [linked cancellation and disposal](https://learn.microsoft.com/en-us/dotnet/standard/threading/cancellation-in-managed-threads) (the resolver served current docs, not a 10.0-specific index); no new native API or dependency. CodeGraph was not initialized or updated.

## RED / GREEN evidence

- RED: `dotnet test tests/DevAICleaner.Scan.Tests/DevAICleaner.Scan.Tests.csproj --no-build --disable-build-servers --filter 'FullyQualifiedName~ManualSelection|FullyQualifiedName~ApprovedRoot|FullyQualifiedName~ManualScope|FullyQualifiedName~ManualPermanent|FullyQualifiedName~ManualRecycle'` → exit 1 against the no-evidence scaffold: 37 failed, 84 passed, 0 skipped. The new in-flight tests could not reach their checkpoint and timed out on the scaffold; ordinary scans and existing action tests passed after fixture environment correction. An earlier wrapper invocation had a Windows output-encoding error; it was rerun with UTF-8 output and then with `TEMP` matching the owned fixture parent required by the existing permanent test guard.
- GREEN: Same exact command → exit 0, 123 passed (39 DG4a, 84 existing), 0 failed, 0 skipped. Supplemental isolated hard-link probe: 2 passed (normal control accepted and hard link refused with both names/content unchanged).

## Gates or probes

| Command | Observed result |
|---|---|
| `dotnet restore tests/DevAICleaner.Scan.Tests/DevAICleaner.Scan.Tests.csproj --ignore-failed-sources -p:NuGetAudit=false` | Exit 0; local-only restore (three projects on first restore, all up to date at final gate). |
| `dotnet build tests/DevAICleaner.Scan.Tests/DevAICleaner.Scan.Tests.csproj --no-restore --disable-build-servers` | Exit 0, 0 warnings, 0 errors. |
| `dotnet test tests/DevAICleaner.Scan.Tests/DevAICleaner.Scan.Tests.csproj --no-build --disable-build-servers --filter 'FullyQualifiedName~ManualSelection\|FullyQualifiedName~ApprovedRoot\|FullyQualifiedName~ManualScope\|FullyQualifiedName~ManualPermanent\|FullyQualifiedName~ManualRecycle'` | Exit 0; 123 passed, 0 failed, 0 skipped. Existing factory action tests were limited to their owned synthetic fixtures. DG4a did not actuate any file. |
| `git diff --check 1b35004..HEAD` | Exit 0 on code candidate. |
| `python D:/AgentWork/Temp/DevAICleaner/ingenium-86qck7a6/probe/make_fixture.py` | Exit 0; `os.link` created an owned synthetic fixture, no Shell API or Git. |
| `dotnet restore D:/AgentWork/Temp/DevAICleaner/ingenium-86qck7a6/probe/HardLink.csproj --ignore-failed-sources -p:NuGetAudit=false` | Exit 0, local-only. |
| `dotnet run --project D:/AgentWork/Temp/DevAICleaner/ingenium-86qck7a6/probe/HardLink.csproj --no-restore --disable-build-servers -- 'D:\AgentWork\Temp\DevAICleaner\ingenium-86qck7a6\probe\hardlink-irkw01b4'` | Exit 0, two cases using the built candidate DLLs. First invocation supplied forward slashes and failed the probe's canonical path precondition; rerun used the exact canonical DOS path. |

Gates invoked separately through the owned `gate.py`, preserving exact native arguments and exit codes. SDK 11.0.100 built the existing `net10.0-windows` target. `HOME`, `USERPROFILE`, CLI home, HTTP/plugin caches, `TMPDIR`/`TEMP`/`TMP`, and fixture parent were isolated. Explicit package cache `C:/Users/Yaran/.nuget/packages`; `RestoreSources` was the empty owned `feed` folder. CLI PATH changes, certificate generation and telemetry were disabled. UTF-8 output with replacement; 15-minute no-output watchdog did not fire.

Test discovery: `git grep --untracked -l -E 'ScanApprovedRootManualAsync|CheckManualFileAsync|ManualFileEvidence|ScanManualAsync|PrepareCatalogManualAsync|IsApprovedRootPlan|ApprovedRootRegistry|ScanWait|ActiveRead|ProtectionPolicy|RequireUnnamedStream|RequireManualDrive|ManualObservation' -- tests`, and dependency search `git grep -l -E 'CreateIsolatedPermanentScanner|ManualPermanentCommitGate|WindowsScanner|ManualScanPlan|ManualScope|CatalogSnapshot' -- tests`. Modules found but not run:

- Scan: `CatalogTests`, `CatalogScanTests`, `DetectionCatalogStoreTests`, `ScanScopeTests`, `ScanWaitTests`, `ScannerTests`, `ManualMountInventoryTests`. `Fixture.cs` is shared support, not a runnable module.
- Desktop: `ApprovedRootsWorkflowTests`, `ManualCleanupWorkflowTests`, `PreferenceWorkflowTests`, `InspectionDiagnosticsTests`, `InspectionFolderReviewTests`, `InspectionTests`, `InspectionViewTests`, `RuleEditorTests`, `AgentStartupTests`.
- AgentAccess: `EndToEndTests`, `PairingTests`.

## Blockers and open questions

- No implementation blocker for DG4a. Independent verification remains required. No full suite, production-profile run, or interactive acceptance was requested or performed. No drive remapping, mounted-volume, non-NTFS or physical removal experiment; the implementation reuses the established fixed local NTFS/volume identity gates. Git fixtures were confined to owned folders, not placed at the real volume root.

## Advisories

- The consumer must call the saved-source scan entry point from the reviewed local generation and own cancellation on selection, view, mode, new analysis, effective preferences, or authority loss. At publication, recheck local owner, generation, exact analysis and exact current selection; keep an identity-deduplicated, bounded list separate from findings and mark nothing automatically. The returned observation is not refreshed, tracked, or guaranteed current after return.
- Before a future action, the owner must resolve the Git limit and independently qualify each action. Invalidate affected local authority before starting persistent revoke, even if it fails; serialize the local commitment with cancellation and scope/selection/authority changes. After exact action/path confirmation and immediately before each handoff, independently revalidate the saved entry, effective policy, physical volume/ancestor/leaf identity and metadata, and current local Git evidence. Use the existing single mutation/settlement slot, stop on lost authority or ambiguous completion, and never retry or substitute actions automatically. Neither a read check nor a local gate promises atomicity with outside writers or rollback of a handoff.
- No production settings, personal data, elevation, remote activity, or cleanup outside the existing owned fixture gates. No push, merge, or publication.

## Scratch paths

- `D:/AgentWork/Temp/DevAICleaner/ingenium-86qck7a6` — owned gate script, local feed, homes, caches, test fixtures and `probe/hardlink-irkw01b4`; left for orchestrator cleanup.

devaicleaner-dg4a-DONE: DG4a ok f4416a7 Read-only file evidence implemented; 123 focused tests passed.
