# devaicleaner-u1-verifier — V-U1: Independent WPF bootstrap verification

Read `$INGENIUM_HOME/skills/ingenium-orchestrator/assets/worker-rules.md` and `ingenium/charter.md` as part of this brief. This is a fresh read-only verifier, not the writer.

## Spec
Read `docs/PLAN.md` (U1 row, stack, startup), the writer's brief `ingenium/briefs/U1-worker.md`, and `D:\AgentWork\WorkTrees\DevAICleaner\U1\ingenium\reports\PLAN\U1-worker-report.md`. Hard clauses: only one executable project, WPF/C# 14/`net10.0-windows`; `asInvoker` with `uiAccess=false`, `longPathAware` and `PerMonitorV2` in the built executable; no scan/cleanup/MCP or startup file operations. `docs` stays reference-only. Do not install tools, commit, push, open a PR, or start the GUI; the orchestrator owns the interactive slot and F5 acceptance.

## Candidate
- Base: `master` @ `3a251df`. Candidate: the nine uncommitted authored files listed in the worker report. The main checkout at `F:\WORK\PERSONAL\DevAICleaner` has a copy; confirm SHA-256 parity for those nine files against the writer checkout, not against ignored output. Both checkouts are read-only to you, except for your report in main.

## How to probe
- Make your own fresh scratch copy under `D:\AgentWork\Temp\DevAICleaner` for builds; copy only the nine candidate inputs. Run `dotnet sln DevAICleaner.slnx list`, `dotnet restore DevAICleaner.slnx`, then `dotnet build DevAICleaner.slnx --no-restore` separately. Inspect evaluated properties and independently extract the built executable's manifest. Compare to the plan and inspect startup code for scope violations. Search for test projects and record the result. Do not write to the writer's worktree or alter the main candidate. No shared GUI resource used. Remove only your own exact scratch after the probes, checking for links/processes per worker rules.
- Context7 was used for WPF project properties and `StartupUri`; for any framework/SDK dependency facts needed, resolve then query Context7 before evaluating them, or report unavailability and consult the official links in the writer brief.

## Severity and scope
`blocked` for a failed hard clause or CLI gate; `ok-debt` for advisory only; `ok` for all assigned probes passed. F5 is explicitly outside this verifier's probe scope. Report any observed worse-than-base behavior and the probe. One bounded correction round if needed.

## Report and notify
- Use `assets/report.md` in the skill, report `F:\WORK\PERSONAL\DevAICleaner\ingenium\reports\PLAN\V-U1-verifier-report.md`, no commit. Include exact probe results and scratch cleanup.
- Last line: `devaicleaner-u1-verifier-DONE: V-U1 <ok|ok-debt|blocked> worse=<n> 3a251df <one line; SHA is the base of the uncommitted candidate>`.
- Notification: `wait-only`. No notice. Stop.
