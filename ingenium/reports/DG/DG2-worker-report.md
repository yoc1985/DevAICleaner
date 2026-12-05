# devaicleaner-dg2 — DG2

## Result

Worker: `ok`. Branch `feat/diagnosis-folder-review`, worktree `D:/AgentWork/WorkTrees/DevAICleaner/DG2`, behavior and tests at `77602fef6ec6c4806d372bf6f3a6252298b95dab`; independent verification pending.

## Specs covered

- **S2:** In the current General broad diagnosis, select an observed factory-temp group and use **Revisar para limpiar**. The command retires the broad result, stages only that group's immediate containing folder, and leaves **Revisar alcance** available but **Analizar** disabled. A surviving qualified group in a partial diagnosis can stage a folder without any claim about that root's coverage. Preparing and completing a new folder scan, marking, and explicit action confirmation remain separate steps.

## Changes

- `src/DevAICleaner.Desktop/Workflow/InspectionFolderReview.cs`: Binds structured groups by reference to the accepted diagnosis, generation and preferences. Validates the lexical parent with the ordinary picker syntax, rejects stale selection and busy/cancelled work, and rechecks ownership after the preference guard and after invalidation callbacks.
- `src/DevAICleaner.Desktop/Workflow/InspectionViewModel.cs`: Publishes and retires review options with the diagnosis; reports whether scope invalidation retained ownership.
- `src/DevAICleaner.Desktop/Workflow/ManualScopeViewModel.cs`: Shares the scope-selection update and invalidates the old scope before notifying a unit-input edit.
- `src/DevAICleaner.Desktop/Workflow/InspectionView.xaml`: Adds a labeled, noneditable folder picker and command within the bounded diagnosis; preserves the scrollable read-only summary and existing panes.
- `tests/DevAICleaner.Desktop.Tests/InspectionFolderReviewTests.cs`: Adds synthetic complete/partial, stale/forged, malformed path, rule family, busy/reentrant/cancelled/refused, preference, confirmation and populated WPF viewport coverage.

DG1 grouping, bytes, and wording are unchanged. No scanner, catalog, cleanup or agent boundary was modified.

## RED / GREEN evidence

- RED: `dotnet test tests/DevAICleaner.Desktop.Tests/DevAICleaner.Desktop.Tests.csproj --no-build --disable-build-servers --filter 'FullyQualifiedName~InspectionFolderReviewTests'` → exit 1, 0/17 passed on base plus tests. The shortcut binding and control were absent. The custom-rule fixture also failed to reach its nested file on this run; its depth was corrected before the green run.
- RED: Same project/runner with `--filter 'FullyQualifiedName~ChangedVolumeInputCannotStageFromItsNotification|FullyQualifiedName~CopyInProgressCannotOverlapFolderStaging|FullyQualifiedName~CancellingAtDiagnosisPublicationCannotLeaveAnEnabledShortcut'` → exit 1, 2 failed and 1 passed before the unit-edit and busy-copy guards; the two failures showed the shortcut enabled at those boundaries.
- GREEN: `dotnet test tests/DevAICleaner.Desktop.Tests/DevAICleaner.Desktop.Tests.csproj --no-build --disable-build-servers --filter 'FullyQualifiedName~InspectionFolderReviewTests'` → exit 0, 21 passed, 0 failed, 0 skipped. The three boundary probes also passed in the final 83-case gate below.

## Gates or probes

| Command | Observed result |
|---|---|
| `dotnet restore tests/DevAICleaner.Desktop.Tests/DevAICleaner.Desktop.Tests.csproj --ignore-failed-sources -p:NuGetAudit=false` | Exit 0; five projects restored from cache with an empty local source; final repeat up to date. |
| `dotnet build tests/DevAICleaner.Desktop.Tests/DevAICleaner.Desktop.Tests.csproj --no-restore --disable-build-servers` | Exit 0; 0 warnings, 0 errors. |
| `dotnet test tests/DevAICleaner.Desktop.Tests/DevAICleaner.Desktop.Tests.csproj --no-build --disable-build-servers --filter 'FullyQualifiedName~Inspection\|FullyQualifiedName~PreferenceWorkflowTests\|FullyQualifiedName~IncompleteAndUnitScopesCannotEnterCleanup'` | Exit 0; 83 passed, 0 failed, 0 skipped. |
| `git diff --check` | Exit 0; also checked all five staged files with `git diff --cached --check` (exit 0). |

- Gate environment: isolated CLI home and off-system temp/fixtures, existing local `NUGET_PACKAGES`, empty local `RestoreSources`, `DOTNET_GENERATE_ASPNET_CERTIFICATE=false`, `DOTNET_ADD_GLOBAL_TOOLS_TO_PATH=false`. The wrapper preserved native exit codes and used a 15-minute no-output watchdog; no watchdog fired.
- Docs checked: WPF 10 Context7 (`/dotnet/wpf`) and `VirtualizingPanel.ScrollUnit` guidance cited in the brief. The fresh CommunityToolkit Context7 resolve returned a quota error. Official Microsoft Learn fallback covered [AsyncRelayCommand](https://learn.microsoft.com/en-us/dotnet/communitytoolkit/mvvm/asyncrelaycommand), [delegate overloads](https://learn.microsoft.com/en-us/dotnet/api/communitytoolkit.mvvm.input.asyncrelaycommand-1.-ctor?view=dotnet-comm-toolkit-8.4), and WPF [PredictFocus](https://learn.microsoft.com/en-us/dotnet/api/system.windows.uielement.predictfocus?view=windowsdesktop-10.0). No new dependency.
- Test search: `git grep -l --untracked -E 'InspectionView(Model)?|InspectionDiagnosis|ManualScopeKind|PrepareScopeCommand|ReviewFolderCommand|SelectedDiagnosticGroup|InspectionControls|ResetScope|NotifyDiagnostics|InspectionDiagnosticGroup' -- tests`, plus `codegraph impact ResetScope`. Found and ran `InspectionFolderReviewTests`, `InspectionDiagnosticsTests`, `InspectionTests`, `InspectionViewTests`, `PreferenceWorkflowTests`, and the scoped `IncompleteAndUnitScopesCannotEnterCleanup` case in `ManualCleanupWorkflowTests`. Not run: the other `ManualCleanupWorkflowTests` cases; `PermanentCleanupCompositionTests`, `RecycleCompositionTests`, `PreferenceRetirementTests`, `ManualPermanentTests`, `ManualRecycleTests`, `CatalogScanTests`, `ManualMountInventoryTests`, and `ManualScopeTests`. No full-suite run.

## Blockers and open questions

- None. Independent scope/authority verification is still required.

## Advisories

- Positive staging used the `Unidades` form of the broad scope against an owned synthetic temp tree. No live `Toda la PC` scan was run. The shortcut validates the reported parent as a path selection, not current filesystem identity or access; those checks belong to the separate scope review.
- The 858 × 623 WPF fixture checked accessible naming, tab-stop eligibility, directional focus prediction, stale-selection retirement, and viewport geometry. No physical keyboard, screen reader, F5, high-contrast, or real cleanup run. The confirmation probe used a cancelling fake presenter and observed zero cleanup calls.

## Scratch paths

- `D:/AgentWork/Temp/DevAICleaner/ingenium-xtziook3` — wrapper, CLI home, local source and test temp; fixture parent empty at handoff.

devaicleaner-dg2-DONE: DG2 ok 77602fef6ec6c4806d372bf6f3a6252298b95dab Folder review shortcut and 83 focused cases passed; independent verification pending.
