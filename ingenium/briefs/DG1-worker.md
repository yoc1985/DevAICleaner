# devaicleaner-dg1 — DG1: broad-scan diagnosis summary

Read `$INGENIUM_HOME/skills/ingenium-orchestrator/assets/worker-rules.md`, `ingenium/charter.md`, and the approved `F:/WORK/PERSONAL/DevAICleaner/docs/PLAN.md` section “Diagnóstico y selección manual ampliada”, spec S1 and unit DG1. The main-checkout plan is input only.

## Goal

Expose a compact, accessible, read-only diagnosis of the observations in a manual Unidades or Toda la PC scan. A user can distinguish factory `.tmp` observations reviewable via a separate folder scan from development and custom observations that have no cleaning action. No navigation shortcut in this unit; DG2 owns it.

## Contract and limits

- Project doc (`ingenium/charter.md`): no mutating cleanup or scope-policy edits, file-system scan outside owned fixtures, sharing, MCP edits/start, user preferences, elevation, publication, or remote operations. Base behavior for Carpeta marks, simulation, and both cleanup actions remains unchanged.
- Task only: use inspection observations already published by the current view model; do not generate observations, reopen scan targets, or infer provenance from filenames. Distinguish stale factory user temp, .NET inspection observations and custom detections by observed kind/rule metadata. Group by family and direct containing folder (or identifiable project context only when supported by observation provenance). Count file identities once, not folder contents via folder sizes, and use saturated byte totals with deterministic display order. Do not equate observed bytes with reclaimable space.
- Task only: retain omissions and status visibly. Publish completed or partial results only if still current; use non-actionable wording for partial results. A cancelled/refused run, changed mode/scope/preferences or new scan must not retain an actionable or stale diagnosis. Filters on the item table must not silently change the totals for the run; label this scope. Present the summary without pushing crucial existing controls out of reach, with useful automation labels, keyboard navigation and default system colors. Keep Spanish UI copy neutral and accessible; no new dependencies.
- Reconciled design review: General only covers verified Temp; IA y desarrollo does not run General. Preserve effective roots and reasons even when zero files matched. Require a retained original that proves a file for the temp classification. Factory `dotnet_obj` hits are `InspectionOnly` with `ArtifactProvenanceUnverified` or `GitUnverified`, not `RecognizedDotnetIntermediate`; custom hits use `CustomRuleInspection`. Unknown combinations stay generic inspection-only. Group by lexical parent location, not verified project identity. Deduplicate by full file identity before grouping; directory matches contribute zero file bytes. Never use `RecyclingAvailable` (always false) as an action verdict. Wording for temp: requires a fresh folder review, no guarantee. Do not feed summary rows into marks, simulation, cleanup commands or agent state.
- Publish alongside accepted result using its current generation/effective cancellation; clear with `ClearSnapshot`, including scope preparation and new scans. Add focused tests for complete-with-omissions or partial-with-no-items and cancelled/late completion. Preserve existing status and omission meaning; never attribute aggregate omissions to a group.
- Dependency evidence: Context7 `/dotnet/wpf`, requested 10 and served v10.0.105, including WPF UI Automation reference. Use ordinary existing XAML bindings and the built-in automation properties. If a new framework API is needed, consult relevant current Context7 docs or official docs fallback first and log it.

## Workspace and allowed files

- Base: `main` at `9d34045`; `D:/AgentWork/WorkTrees/DevAICleaner/DG1`, branch `feat/diagnosis-summary`. Never edit main checkout or `ingenium/live-state.md`.
- `src/DevAICleaner.Desktop/Workflow/InspectionDiagnostics.cs` (new)
- `src/DevAICleaner.Desktop/Workflow/InspectionViewModel.cs`
- `src/DevAICleaner.Desktop/Workflow/InspectionView.xaml`
- `tests/DevAICleaner.Desktop.Tests/InspectionDiagnosticsTests.cs` (new)
- Report only: `ingenium/reports/DG/DG1-worker-report.md`.
- Any other file: stop with `partial` and report the exact needed edit.

## Steps and gates

1. RED: exercise summary projection and lifecycle through the inspection view model or view with synthetic observations; show the same old observation cannot become marked. Test complete/partial, mixed families, de-duplication, zero files, stable order, and clear on scope/mode/new scan. Document the pre-feature failure.
2. GREEN: implement the view and projection, then verify the same tests and existing inspection coverage. Review the XAML at the minimum/default viewport with a populated fixture through isolated tests if available; no production app or settings path. See `assets/gate-notes.md` for Windows child processes, isolated .NET home and UI geometry.
3. Run separately from the worktree (restore offline/from cache; `DOTNET_GENERATE_ASPNET_CERTIFICATE=false`, `DOTNET_ADD_GLOBAL_TOOLS_TO_PATH=false`, all fixtures under owned scratch, no full solution gate in this worker):
   - `dotnet restore tests/DevAICleaner.Desktop.Tests/DevAICleaner.Desktop.Tests.csproj --ignore-failed-sources -p:NuGetAudit=false`
   - `dotnet build tests/DevAICleaner.Desktop.Tests/DevAICleaner.Desktop.Tests.csproj --no-restore --disable-build-servers`
   - `dotnet test tests/DevAICleaner.Desktop.Tests/DevAICleaner.Desktop.Tests.csproj --no-build --disable-build-servers --filter 'FullyQualifiedName~Inspection'`
   - `git diff --check`

## Risk and reporting

Read-only change, but user-visible scoping and stale-state regressions matter. Independent verification follows before integration. Keep the work unit and tests together in a Conventional Commit, without AI attribution; then commit the report using `assets/report.md`. Report exact exit codes and counts; do not claim a visual or accessibility check not run. Last line exactly `devaicleaner-dg1-DONE: DG1 <ok|partial|blocked> <sha> <one line>`. Notification: wait-only; stop after marker.

## Amendment 1 — 2026-12-05 UTC: one bounded correction batch

Read `D:/AgentWork/Temp/DevAICleaner/V-DG1-R1-verifier-report.md`, findings B1–B4. Work on existing DG1 branch from author report commit `231198c`. Reproduce the exact symptoms with focused RED tests, then fix only this diagnosis cluster and use the original gates. Do not fix neighboring XAML construction flakiness (reproduced on base); report its evidence if it affects the observed test gate. Also run the extended verifier filter `FullyQualifiedName~Inspection|FullyQualifiedName~PreferenceWorkflowTests|FullyQualifiedName~IncompleteAndUnitScopesCannotEnterCleanup` with owned `DEV_AICLEANER_DESKTOP_FIXTURE_PARENT`.

- B1: roots prepared are not root-by-root coverage evidence. Label them as planned and explicitly flag unconfirmed coverage on partial results, retaining aggregate omissions and no-hit display. Verify a real fixture root lost after preparation.
- B2: require consistency of available original observation data and projected metadata to give a specific family. Reserved factory IDs with custom reasons or contrary `Original` provenance are generic inspection, not a named family; verify genuine custom/factory positives. Do not change the scanner, add rules, or rely on the category label.
- B3: make generation and effective cancellation the authority at diagnosis commit. Stage projection before the final guard and leave no reentrant notification between final check and field assignment (or check after any pre-assignment callback). Prevent an old notification or clearing an old result from affecting a new generation. Probe cancellation and reentrant mode/scope invalidation at publication, following the verifier's exact before-correction scenario.
- B4: oversized wrapped rows must be readable top to bottom on the minimum viewport. Use a small scroll configuration change, not a new layout subsystem. Context7 WPF 10 query lacked details for this property; official fallback checked [`VirtualizingPanel.ScrollUnit`](https://learn.microsoft.com/en-us/dotnet/api/system.windows.controls.virtualizingpanel.scrollunit?view=windowsdesktop-10.0), which supports pixel scroll units on .NET 10. Probe an accepted long-path row and maintain access to existing controls.

Same four implementation/test paths. Additional allowed report path `ingenium/reports/DG/DG1-correction-report.md`; preserve the first report. Commit this correction and report separately; final marker format unchanged with the new implementation SHA.
