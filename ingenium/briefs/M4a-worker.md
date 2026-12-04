# devaicleaner-m4a-worker — M4a: owned explicit confirmation for manual actions

Read `F:/WORK/PERSONAL/Ingenium/skills/ingenium-orchestrator/assets/worker-rules.md`, then main checkout's `ingenium/charter.md` §12 and `docs/PLAN-limpieza-real.md` Escritorio/M4. The old C4 report may be read, not its untracked candidate. No dependency on M1 required for this slice.

## Goal, specs and boundaries

Write reusable WPF confirmation for the two named actions, exact immutable ordered paths and counts including rows hidden upstream, explicit per-action button, permanent warning `No se puede deshacer`, focus and default on `Cancelar`, non-affirmative close/Escape/expiry invalidation, accessible full path detail and system theme colors. Open owned, not globally; expose only a single-use affirmative local return bound to the exact review/snapshot, never to a mutable list, never a generic Approve that could be reused for another action. Allow a UI-thread binding to invalidate a shown review and require fresh revalidation after the affirmative result. Keep the dialog free of I/O, backend execution, UI settings changes and session pairing; no production caller. This is the first slice of M4, not an integrated or verified action on its own (project plan). UI Spanish neutral; code/tests English where appropriate.

## Workspace and allowed files

Base `main` @ `469df8d8c4dc03cd25bcfd1170ad8a13ba453feb`. Assigned `D:/AgentWork/WorkTrees/DevAICleaner/M4a`, branch `feat/manual-cleanup-dialog`. Historical pane cwd is not the worktree. If absent create via `git -C F:/WORK/PERSONAL/DevAICleaner worktree add -b feat/manual-cleanup-dialog D:/AgentWork/WorkTrees/DevAICleaner/M4a 469df8d`; do not change main's index or HEAD. No index if explicit owner indexing consent required. Only new `src/DevAICleaner.Desktop/Cleanup/{CleanupConfirmation*,CleanupReview*}` and `tests/DevAICleaner.Desktop.Tests/Cleanup/CleanupConfirmation*.cs`, plus the report. Anything else report, do not edit. No main window/inspection wiring, no new dependencies.

## Steps and gates

1. Resolve/query WPF 10.0 in Context7, then official docs for `ShowDialog`, owner, default and Escape, initial keyboard focus, UIA and system colors. RED/GREEN use focused WPF STA tests for presentation and review identity, bindings and invalidation. Do not claim actual keyboard/high contrast runtime unless exercised. The interactive desktop slot goes to V-M0 first; M4a cannot show a foreground window, use global input, change the OS theme, or mutate nonfixture data. Any visible UI or full-flow probes reserved to a subsequent verifier with exclusive desktop use (task limitation).
2. Use unique off-system scratch for `TMPDIR`, `TEMP`, `TMP`, `DEV_AICLEANER_DESKTOP_FIXTURE_PARENT` as applicable; `DOTNET_ADD_GLOBAL_TOOLS_PATH=false`. Run separately from assigned worktree: `dotnet restore tests/DevAICleaner.Desktop.Tests/DevAICleaner.Desktop.Tests.csproj --source "$env:USERPROFILE/.nuget/packages"`; `dotnet build tests/DevAICleaner.Desktop.Tests/DevAICleaner.Desktop.Tests.csproj --no-restore`; `dotnet test tests/DevAICleaner.Desktop.Tests/DevAICleaner.Desktop.Tests.csproj --no-build --filter FullyQualifiedName~CleanupConfirmation`; and `git diff --check`. Follow `assets/gate-notes.md`; 15-minute own-process watchdog; no full suite. No elevation, browser/client access, real data, push or publication.

## Risk and report

High: human consent and accidental default action. Fresh independent verification on the integrated M4 candidate; no production shipping separately. Commit own source/tests only on branch; don't merge. Write `D:/AgentWork/WorkTrees/DevAICleaner/M4a/ingenium/reports/PLAN-limpieza-real/M4a-worker-report.md` per `assets/report.md`; report integration surface, exact commit and limits. Last line `devaicleaner-m4a-worker-DONE: M4a <ok|partial|blocked> <sha> <one line>`. Wait-only. No amendments yet.
