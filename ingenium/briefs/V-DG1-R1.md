# devaicleaner-vdg1 — V-DG1-R1: independent diagnosis verification

Read `$INGENIUM_HOME/skills/ingenium-orchestrator/assets/worker-rules.md` and `ingenium/charter.md`. You are independent of DG1's writer and the plan critic; never edit main or the writer's worktree.

## Spec and candidate

- `F:/WORK/PERSONAL/DevAICleaner/docs/PLAN.md`, “Diagnóstico y selección manual ampliada”, S1/DG1; read `F:/WORK/PERSONAL/DevAICleaner/ingenium/briefs/DG1-worker.md` and the writer's report `D:/AgentWork/WorkTrees/DevAICleaner/DG1/ingenium/reports/DG/DG1-worker-report.md`.
- Baseline `9d34045`; candidate `8677549b9f43e4cb387d37c8378abf1920fa0b6f`. Candidate worktree `D:/AgentWork/WorkTrees/DevAICleaner/V-DG1`, detached. Tests are allowed using isolated fixtures and build outputs there. No tracked changes or scan of real data; no real user preferences, real cleanup, MCP startup, elevation, browser or network. A temporary extra probe can live only in your owned scratch directory. Context7 WPF 10 (v10.0.105) evidence in writer brief; no new API or dependency at issue.
- Hard clauses: accurate effective mode/scope (including partial/no hits and omitting unrelated volumes), identity-deduplicated logical observations, no recyclable/free-space claim; stable grouping independent of filters; obsolete/cancelled/refused results never appear as a current summary; no new route into marks, simulation, actions or MCP. No regression in the folder workflow, nor hiding existing controls at the supported minimum size.

## Verification

- Independently inspect exact diff and relevant tests. Probe metadata, semantics and stale-state races; use controlled synthetic inputs. Compare to pinned base read-only source, or use a separate scratch checkout only if required. Test scope, accessible controls and synthetic WPF layout; distinguish unshown STA evidence from interactive checks. Consider an observation's `Original` provenance, mislabeled custom results, caller cancellation arriving before publication, and a prepared root that later cannot be inspected. Status/coverage must not imply a failed root was searched.
- Run separately; use only local cache/package sources and owned scratch (`DOTNET_GENERATE_ASPNET_CERTIFICATE=false`, `DOTNET_ADD_GLOBAL_TOOLS_TO_PATH=false`, see `assets/gate-notes.md`). Do not run full solution in this worker:
  - `dotnet restore tests/DevAICleaner.Desktop.Tests/DevAICleaner.Desktop.Tests.csproj --ignore-failed-sources -p:NuGetAudit=false`
  - `dotnet build tests/DevAICleaner.Desktop.Tests/DevAICleaner.Desktop.Tests.csproj --no-restore --disable-build-servers`
  - `dotnet test tests/DevAICleaner.Desktop.Tests/DevAICleaner.Desktop.Tests.csproj --no-build --disable-build-servers --filter 'FullyQualifiedName~Inspection|FullyQualifiedName~PreferenceWorkflowTests|FullyQualifiedName~IncompleteAndUnitScopesCannotEnterCleanup'`
  - `git diff --check 9d34045..HEAD`
- `blocked` for a realistic regression, failed hard clause or observable unmet requirement; `ok-debt` for verified advisory only; `ok` for none. Report exact evidentiary limits and independently searched modules omitted. No code fixes; one bounded correction batch from the writer if needed. List exact owned scratch paths; do not remove anyone else's worktree or data.

## Report

Use `assets/report.md`; write `D:/AgentWork/Temp/DevAICleaner/V-DG1-R1-verifier-report.md`, no commit. Last line exactly `devaicleaner-vdg1-DONE: V-DG1-R1 <ok|ok-debt|blocked> worse=<n> 8677549b9f43e4cb387d37c8378abf1920fa0b6f <one line>`. Notification: wait-only, stop after marker.
