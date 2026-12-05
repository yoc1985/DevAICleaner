# devaicleaner-dg2 — DG2: stage a folder from broad diagnosis

Read `$INGENIUM_HOME/skills/ingenium-orchestrator/assets/worker-rules.md`, `ingenium/charter.md`, and `F:/WORK/PERSONAL/DevAICleaner/docs/PLAN.md`, “Diagnóstico y selección manual ampliada”, spec S2 and unit DG2. Main-checkout docs are inputs only.

## Goal and behavior

Add an accessible **Revisar para limpiar** shortcut in the broad diagnosis. It selects exactly the immediate containing folder from a genuine factory-temp group of the current General diagnosis, then leaves the desktop in **General → Carpetas → Revisar alcance**. It does not prepare, Analyze, mark, simulate, perform cleanup, or grant access. The ordinary commands must provide the fresh preparation and full analysis. An action can later be taken only under the existing complete-folder and explicit confirmation rules.

## Contract and limits

- Project doc (`ingenium/charter.md`): no edits to cleanup eligibility, scanner scope, file policy, action backends, preferences storage, agent access, or MCP; no production app/settings, live drive scan, real cleanup, elevation, publication, or remote operations. Test on owned synthetic fixtures only.
- This task only: choose from structured results of the **current** diagnosis, never parse a rendered line, accept a free-form folder parameter as a shortcut, trust a detached group merely by value equality, or use a custom/.NET result. Bind to the current accepted diagnosis and generation. Old/forged row, missing or malformed parent, drive root, cancelled/refused/stale results, busy operations, or changed/unavailable preferences cannot stage a folder. A surviving qualified factory row in a `Partial` result is sufficient for staging only. Do not infer the cause or completeness of its root using aggregate omissions.
- This task only: reuse the existing scope invalidation; retire broad results, marks, plans and previews. Seed one folder; do not retain other roots or unit input, or bypass **Revisar alcance**. Do not let an await, state-change callback, or stale selection seed the new scope. Preserve the normal folder commands; keep the minimum-view controls reachable/keyboard usable without stretching the diagnosis.
- Dependency evidence: prior Context7 WPF 10 (`/dotnet/wpf`, served v10.0.105) and official .NET 10 `VirtualizingPanel.ScrollUnit` guidance cover existing controls. Context7 `/communitytoolkit/dotnet` 8.4.2 had no match for `RelayCommand<T>`; official [MVVM Toolkit RelayCommand](https://learn.microsoft.com/en-us/dotnet/communitytoolkit/mvvm/relaycommand) fallback verified delegate binding and `NotifyCanExecuteChanged`. Do not add a dependency.

## Workspace and allowed files

Base `main` at `82aa23e`; `D:/AgentWork/WorkTrees/DevAICleaner/DG2`, branch `feat/diagnosis-folder-review`. Allowed paths:

- `src/DevAICleaner.Desktop/Workflow/InspectionFolderReview.cs` (new)
- `src/DevAICleaner.Desktop/Workflow/InspectionViewModel.cs`
- `src/DevAICleaner.Desktop/Workflow/ManualScopeViewModel.cs`
- `src/DevAICleaner.Desktop/Workflow/InspectionDiagnostics.cs`
- `src/DevAICleaner.Desktop/Workflow/InspectionView.xaml`
- `tests/DevAICleaner.Desktop.Tests/InspectionFolderReviewTests.cs` (new)
- Report only: `ingenium/reports/DG/DG2-worker-report.md`.

## Steps and gates

1. RED: current complete/partial genuine broad temp group, immediate folder only, no scan/marks/cleanup until independently reviewed; stale/forged/IA/custom/refused/cancelled/invalid folder negatives. Include reentrant switch or preference invalidation. In a bounded WPF fixture check keyboard reachability, meaningful label, disabled/no shortcut when inapplicable and the existing pane layout.
2. GREEN: satisfy S2 with the smallest view-model and binding change. Avoid changing DG1's summary/byte semantics. Preserve the marks/confirmation boundary in tests. Follow `assets/gate-notes.md` for Windows child processes, isolated .NET home and UI geometry.
3. Run separately, from your worktree, on local cache/owned fixtures (set `DEV_AICLEANER_DESKTOP_FIXTURE_PARENT`, `NUGET_PACKAGES`, `DOTNET_GENERATE_ASPNET_CERTIFICATE=false`, `DOTNET_ADD_GLOBAL_TOOLS_TO_PATH=false`):
   - `dotnet restore tests/DevAICleaner.Desktop.Tests/DevAICleaner.Desktop.Tests.csproj --ignore-failed-sources -p:NuGetAudit=false`
   - `dotnet build tests/DevAICleaner.Desktop.Tests/DevAICleaner.Desktop.Tests.csproj --no-restore --disable-build-servers`
   - `dotnet test tests/DevAICleaner.Desktop.Tests/DevAICleaner.Desktop.Tests.csproj --no-build --disable-build-servers --filter 'FullyQualifiedName~Inspection|FullyQualifiedName~PreferenceWorkflowTests|FullyQualifiedName~IncompleteAndUnitScopesCannotEnterCleanup'`
   - `git diff --check`

## Risk and reporting

Scope/authority handoff requires independent verification. Commit the behavior and tests together, then report and commit using `assets/report.md`. Report exit codes, test counts and evidence limits. Last line exactly `devaicleaner-dg2-DONE: DG2 <ok|partial|blocked> <sha> <one line>`. Notification: wait-only, stop after marker.

## Amendment 1 — 2026-12-05 UTC: stale picker correction

Read `D:/AgentWork/Temp/DevAICleaner/V-DG2-R1-verifier-report.md`, single blocker. From author report commit `e0dc4a0`, reproduce early picker clearing during `EffectiveScope` notification before the old diagnosis is retired: test both the VM setter and the actual two-way WPF picker binding where practical. The invalidated selection must never seed the old folder. Preserve scope-edit precedence and the existing correct success path where the operation itself legitimately retires its diagnosis and picker. Prefer one ordered transition (no observable callback between final authority check and committing the new state), or the smallest existing revision check guaranteed to distinguish an external picker change from that expected retirement. No new public mode/gate, no scanner or action changes, and no unrelated UI fixes. Run the existing focused gates, same file map. Additional report `ingenium/reports/DG/DG2-correction-report.md`; preserve the first report and use the same marker format with the corrected SHA.
