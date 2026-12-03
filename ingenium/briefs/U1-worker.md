# devaicleaner-u1-worker — U1: Start the WPF desktop shell

Read `$INGENIUM_HOME/skills/ingenium-orchestrator/assets/worker-rules.md` and `ingenium/charter.md` as part of this brief.

## Goal
Provide the root SLNX and its single runnable WPF project. Starting the executable must only show an inert window; the IDE F5 acceptance gate belongs to the orchestrator.

## Spec
- **Project doc (`docs/PLAN.md`):** Stack and organization, U1 row, and Visual Studio startup. `docs/DevAICleaner.csproj` and `docs/app.manifest` are reference only and must stay unchanged. Carry over `asInvoker` with `uiAccess=false`, `longPathAware`, and `PerMonitorV2`. Use neutral Spanish for UI.
- **Owner:** U1 only, WPF, C# 14, `net10.0-windows`; no scanning, deletion, MCP, push or PR. The only commit expressly authorized is the initial documents baseline; leave your source and report uncommitted. No new account or remote action.
- **This task only:** Keep U1 dependency-free beyond the framework: no MVVM toolkit package until needed, no extra projects, no settings or file access at startup. Pin the installed stable SDK `11.0.100` in `global.json` with `latestPatch` and `allowPrerelease: false`; it is the matching SDK for VS 2026 18.12, supports down-level targeting, and does not change the app's runtime target or language version. Ignore local IDE and build output, not unrelated workspace files.
- **This task only:** Check current Microsoft docs through Context7 (resolve then query) before writing; if unavailable, report it and use https://learn.microsoft.com/en-us/dotnet/core/project-sdk/msbuild-props-desktop and https://learn.microsoft.com/en-us/dotnet/core/porting/versioning-sdk-msbuild-vs. The orchestrator confirmed `Microsoft.NET.Sdk`/`UseWPF`, `StartupUri`, and the SDK/VS combination there.

## Workspace
- Base: `master` @ `3a251df`.
- Worktree: `D:\AgentWork\WorkTrees\DevAICleaner\U1`; branch `feat/u1-wpf-startup`. Do not touch the main checkout.

## Allowed files
- `DevAICleaner.slnx`, `global.json`, `.gitignore`.
- `src/DevAICleaner.Desktop/` (not `Workflow/` or `AgentAccess/`).
- Report only: `ingenium/reports/PLAN/U1-worker-report.md` in your worktree.
- Anything else: stop and report the exact path and reason.

## Steps
1. RED: run `dotnet sln DevAICleaner.slnx list` before scaffolding; the missing solution is the expected failure for a new project.
2. GREEN: add a minimal WPF shell with `App.xaml` starting `MainWindow.xaml`. Make the single project a `WinExe`, use explicit `LangVersion` `14.0`, and apply the project-local manifest. Keep startup free of work beyond displaying the window.
3. Check solution membership, built properties, and source scope. Do not start the UI in the worker; the orchestrator owns the interactive slot and integration gates.

## Gates (each command separately, no pipes)
- `dotnet --version`
- `dotnet sln DevAICleaner.slnx list`
- `dotnet restore DevAICleaner.slnx`
- `dotnet build DevAICleaner.slnx --no-restore`
- `git diff --check` plus review of untracked authored files. No tests exist at this bootstrap. Do not modify environment or install missing tools/packages globally; stop and report blockers.

## Risk
Launch permissions (`asInvoker`); the orchestrator will arrange independent verification and only claim observed runtime gates.

## Report and notify
- Use the fields in `$INGENIUM_HOME/skills/ingenium-orchestrator/assets/report.md` in `ingenium/reports/PLAN/U1-worker-report.md`, leaving it uncommitted. List all source files and exact evidence.
- Last line: `devaicleaner-u1-worker-DONE: U1 <ok|partial|blocked> 3a251df <one line; note uncommitted candidate>` (the SHA is the base, not a U1 commit).
- Notification: `wait-only`. No notice. Stop.

## Amendments
