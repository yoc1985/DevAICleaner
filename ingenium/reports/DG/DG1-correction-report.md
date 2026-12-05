# devaicleaner-dg1 — DG1 correction

## Result

`ok` — `feat/diagnosis-summary` in `D:\AgentWork\WorkTrees\DevAICleaner\DG1`, correction commit `67fd46edffb1b24e216e55ac65a01e9eb5fdffa6` after author report commit `231198c`.

## Specs covered

- `S1`, B1: The summary distinguishes planned roots from scan coverage. A real General/Unidades scan with its sole prepared Temp directory moved before Analyze returned partial, zero visited entries and zero findings; it retained the root and global `ObjectChanged` omission without claiming coverage or suggesting folder review.
- `S1`, B2: Conflicting observed and original rule, kind, reason, path or identity cannot produce a specific family. Reserved or noncanonical IDs do not identify a custom rule. Real custom, factory Temp and factory .NET observations still classify correctly; no category or recycling flag determines classification.
- `S1`, B3: Cancellation and generation ownership are checked at the diagnosis commit, after the pre-assignment callback. Tests exercised direct command cancellation and reentrant mode and scope invalidation at that callback. A separate observer invalidated after assignment and received only the new generation's clear notification for `HasDiagnostics`. Existing late completion, preference change and snapshot clearing tests passed.
- `DG1`, B4: Both ends of an accepted oversized long-path row are reachable at 858×623 in the unshown WPF viewport. The probe traverses the actual wrapped body with line scrolling and checks the existing controls remain reachable. Existing ordinary populated minimum/default geometry, read-only action boundaries and folder marking coverage passed.

## Changes

- `src/DevAICleaner.Desktop/Workflow/InspectionDiagnostics.cs`: Labels planned roots and partial coverage, retains global omissions/no-hit display, and checks classification evidence without changing accounting.
- `src/DevAICleaner.Desktop/Workflow/InspectionViewModel.cs`: Stages the diagnosis, guards assignment and subsequent notifications by ownership, and clears the diagnosis before notifying observers.
- `src/DevAICleaner.Desktop/Workflow/InspectionView.xaml`: Sets pixel scrolling on the diagnosis list only; leaves virtualization, styling and other controls unchanged.
- `tests/DevAICleaner.Desktop.Tests/InspectionDiagnosticsTests.cs`: Added 11 cases for lost-root coverage, metadata contradictions and genuine observations, publication-boundary reentrancy, and long-row scroll geometry. Updated the mixed fixture to use a canonical custom rule ID while retaining deduplication, saturation and order assertions; reserved-ID assertions are in the contradiction tests.
- Documentation checked: Used the brief's Context7 WPF 10 evidence (`/dotnet/wpf`, served v10.0.105, including UI Automation) and its checked [Microsoft `VirtualizingPanel.ScrollUnit` reference for .NET 10](https://learn.microsoft.com/en-us/dotnet/api/system.windows.controls.virtualizingpanel.scrollunit?view=windowsdesktop-10.0) where Context7 lacked property details. No new dependency or live documentation request.

## RED / GREEN evidence

- RED: `dotnet test tests/DevAICleaner.Desktop.Tests/DevAICleaner.Desktop.Tests.csproj --no-build --disable-build-servers --filter 'FullyQualifiedName~InspectionDiagnostics'` on `231198c` plus regression tests → exit 1, 10 failed, 13 passed, 0 skipped. The lost root still read as a search root, four inconsistent inputs got specific families, all three before-assignment probes recorded publication, and a superseded publication emitted an extra notification. The accepted long-path row was about 383 DIPs tall in the 170-DIP inner viewport and its tail was still clipped after scrolling to the bottom.
- GREEN: `dotnet test tests/DevAICleaner.Desktop.Tests/DevAICleaner.Desktop.Tests.csproj --no-build --disable-build-servers --filter 'FullyQualifiedName~Inspection'` → final exit 0, 51 passed, 0 failed/skipped. An earlier corrected build reached the tail and start of the row but failed the added control reachability check because `BringIntoView` put the mode control's top at −7.1×10⁻¹⁵ DIPs; the test now returns to the pane's top for that control, as the existing geometry test does, with the original containment assertion and no tolerance change.

## Gates or probes

| Command | Observed result |
|---|---|
| `dotnet restore tests/DevAICleaner.Desktop.Tests/DevAICleaner.Desktop.Tests.csproj --ignore-failed-sources -p:NuGetAudit=false` | Exit 0; five projects restored from cache with an empty owned local feed; final run up to date. |
| `dotnet build tests/DevAICleaner.Desktop.Tests/DevAICleaner.Desktop.Tests.csproj --no-restore --disable-build-servers` | Exit 0; 0 warnings, 0 errors. |
| `dotnet test tests/DevAICleaner.Desktop.Tests/DevAICleaner.Desktop.Tests.csproj --no-build --disable-build-servers --filter 'FullyQualifiedName~Inspection'` | Final exit 0; 51 passed, 0 failed, 0 skipped. |
| `git diff --check` | Exit 0, only LF/CRLF normalization notices. Staged check also exited 0. |
| `dotnet test tests/DevAICleaner.Desktop.Tests/DevAICleaner.Desktop.Tests.csproj --no-build --disable-build-servers --filter 'FullyQualifiedName~Inspection\|FullyQualifiedName~PreferenceWorkflowTests\|FullyQualifiedName~IncompleteAndUnitScopesCannotEnterCleanup'` | Exit 0; 62 passed, 0 failed, 0 skipped. |

Discovery: `git grep -l -E 'InspectionViewModel|InspectionView|InspectionObservation|InspectionResult|InspectionDiagnosis|HasDiagnostics|ClearSnapshot|InspectionDiagnostics|InspectionScopePreparation|ScanAsync|ManualScanPreparation|ManualRootSelection|CustomRuleInspection' HEAD -- tests`. Ran Desktop.Tests `InspectionTests.cs`, `InspectionViewTests.cs`, `InspectionDiagnosticsTests.cs`, `Closeout/PreferenceWorkflowTests.cs`, and the focused boundary case in `Cleanup/ManualCleanupWorkflowTests.cs`. Discovered but not run:

- Desktop.Tests: other cases in `Cleanup/ManualCleanupWorkflowTests.cs`, plus `Cleanup/PermanentCleanupCompositionTests.cs` and `Cleanup/RecycleCompositionTests.cs`.
- AgentAccess.Tests: `Closeout/PreferenceRetirementTests.cs`, `Fixtures.cs` (support module).
- Mcp.Tests: `PipeTests.cs`, `StdioTests.cs`.
- Scan.Tests: `CatalogTests.cs`, `Closeout/CatalogScanTests.cs`, `ContainmentTests.cs`, `DevelopmentTests.cs`, `RestoreProvenanceTests.cs`, `ScanScopeTests.cs`, `ScanWaitTests.cs`, `ScannerTests.cs`, `ScopeSelection/ManualMountInventoryTests.cs`, `ScopeSelection/ManualScopeTests.cs`.

No full solution gate, interactive accessibility check, shown production app, real-data scan, live preferences, MCP, or real cleanup.

## Blockers and open questions

- None.

## Advisories

- The independent verifier reproduced intermittent multi-STA XAML construction failures on both the original candidate and the base. This correction did not change construction or test scheduling, and neither final gate reproduced the issue.

## Scratch paths

- `D:\AgentWork\Temp\DevAICleaner\ingenium-t6jb6a71` — isolated CLI home, local feed, temp and fixture parent. Fixture parent was empty after the final gates.

devaicleaner-dg1-DONE: DG1 ok 67fd46edffb1b24e216e55ac65a01e9eb5fdffa6 Corrected B1–B4; 62 extended tests passed.
