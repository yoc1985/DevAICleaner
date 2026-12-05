# devaicleaner-dg2 — DG2 correction

## Result

Worker: `ok`. Branch `feat/diagnosis-folder-review`, worktree `D:/AgentWork/WorkTrees/DevAICleaner/DG2`, correction and tests at `603e948af71401ba9181f604922ea8d8f3e2159e`, from author report commit `e0dc4a0`; independent verification pending.

## Specs covered

- **S2:** A picker edit during `EffectiveScope` notification, before the diagnosis is retired, prevents the shortcut from staging the old folder. The prior unit input remains, the broad diagnosis and preparation are retired, and no cleanup action becomes available. A reentrant scope edit still wins. On normal retirement, the picker clears without vetoing the handoff: only the immediate containing folder is staged, and preparation, complete analysis, marking and explicit confirmation remain separate steps.

## Changes

- `src/DevAICleaner.Desktop/Workflow/InspectionFolderReview.cs`: Advance the picker revision only for a selection change through the setter, not when retiring or replacing the scan-owned offer. Recheck that revision after scope invalidation callbacks and before writing the new root, alongside the existing generation, cancellation, busy and preference guards. Use a scope-neutral review prompt if the transition is superseded by a picker edit.
- `tests/DevAICleaner.Desktop.Tests/InspectionFolderReviewTests.cs`: Reproduce the early clear through both the VM setter and the actual two-way WPF picker, and assert that neither path changes the scope to Folders. Extend the existing populated viewport test to confirm normal picker retirement and exact single-root staging.

No changes to scan policy, DG1 summary semantics, cleanup or confirmation backends, settings, or agent authority. The initial worker report is unchanged.

## RED / GREEN evidence

- RED: Focused `dotnet test` gate below on `e0dc4a0` plus the tests → exit 1, 83 passed, 2 failed, 0 skipped. Each callback verified the picker had cleared in the VM while the old diagnosis was still present; both then found `Folders` instead of `Volumes`.
- GREEN: Same gate with the fix → exit 0, 85 passed, 0 failed, 0 skipped. Includes both new regressions, the existing reentrant scope-edit and delayed preference cases, the valid complete/partial staging cases, and the populated WPF success path.

## Gates or probes

| Command | Observed result |
|---|---|
| `dotnet restore tests/DevAICleaner.Desktop.Tests/DevAICleaner.Desktop.Tests.csproj --ignore-failed-sources -p:NuGetAudit=false` | Exit 0; five projects restored on the RED setup, all up to date on the final run. |
| `dotnet build tests/DevAICleaner.Desktop.Tests/DevAICleaner.Desktop.Tests.csproj --no-restore --disable-build-servers` | Exit 0 on both runs, 0 warnings, 0 errors. |
| `dotnet test tests/DevAICleaner.Desktop.Tests/DevAICleaner.Desktop.Tests.csproj --no-build --disable-build-servers --filter 'FullyQualifiedName~Inspection\|FullyQualifiedName~PreferenceWorkflowTests\|FullyQualifiedName~IncompleteAndUnitScopesCannotEnterCleanup'` | Final exit 0; 85 passed, 0 failed, 0 skipped. |
| `git diff --check` | Exit 0; working-copy line-ending normalization notices only. `git diff --cached --check` also exited 0 on the behavior and test changes. |

- Gate environment: isolated CLI home, off-system temp and owned fixture parent, local NuGet cache and empty local restore source, telemetry and workload update notices disabled, `DOTNET_GENERATE_ASPNET_CERTIFICATE=false`, `DOTNET_ADD_GLOBAL_TOOLS_TO_PATH=false`. The wrapper preserved native exit codes and decoded byte output with replacement; the 15-minute no-output watchdog did not fire.
- Dependency documentation checked from the brief and first worker report: Context7 WPF 10 (`/dotnet/wpf`) and Microsoft Learn WPF `VirtualizingPanel.ScrollUnit`/`UIElement.PredictFocus` and MVVM Toolkit RelayCommand/AsyncRelayCommand binding and command-notification guidance. The prior CommunityToolkit Context7 lookup had no match/quota; the worker used the official fallback. The correction reuses existing APIs and binding patterns; no new API, dependency, or network lookup.
- Test search: `codegraph callers ResetScope`, `codegraph impact ResetScope`, and `git grep -l -E 'InspectionView(Model)?|InspectionDiagnosis|ManualScopeKind|PrepareScopeCommand|ReviewFolderCommand|SelectedDiagnosticGroup|EffectiveScope|ResetScope|NotifyDiagnostics|InspectionDiagnosticGroup|InvalidateManualScope|NotifyEffectiveScope|ClearSnapshot|SetFolderReviewOffer|SetScopeSelection' -- tests`. Ran `InspectionFolderReviewTests`, `InspectionDiagnosticsTests`, `InspectionTests`, `InspectionViewTests`, `PreferenceWorkflowTests` and `IncompleteAndUnitScopesCannotEnterCleanup` in `ManualCleanupWorkflowTests`. Found but not run: other cases in `ManualCleanupWorkflowTests`, `PermanentCleanupCompositionTests`, `RecycleCompositionTests`, `PreferenceRetirementTests`, `ManualPermanentTests`, `ManualRecycleTests`, `CatalogScanTests`, `ManualMountInventoryTests`, and `ManualScopeTests`.

## Blockers and open questions

- None. Independent scope/authority verification is still required.

## Advisories

- Evidence is from owned synthetic fixtures. The 858 × 623 WPF probe exercised the two-way binding and the existing accessibility and geometry assertions, not a physical keyboard, screen reader, high contrast, or F5 session. No full-suite run, live drive scan, real cleanup, elevation, or MCP operation.

## Scratch paths

- `D:/AgentWork/Temp/DevAICleaner/ingenium-l_hjjfpp` — gate wrapper, CLI home, local source and test temp; fixture parent empty at handoff.

devaicleaner-dg2-DONE: DG2 ok 603e948af71401ba9181f604922ea8d8f3e2159e Reentrant picker clearing no longer stages a stale folder; 85 focused tests passed.
