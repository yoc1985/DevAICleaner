# Project charter: DevAICleaner

> Status: approved | Updated: 2026-12-02 | Owner approval: [literal record in the plan](../docs/PLAN.md#especificación-del-propietario-literal), including approval to continue the remaining units within the charter safeguards.

## 1. Purpose and scope

- Windows 11 desktop utility for finding regenerable development artifacts and temporary files. The user chooses what to recycle; a local AI client can inspect shared roots and submit proposals, but cannot authorize or execute them.
- Out of scope for the first release: permanent deletion, elevation, remote access, whole-drive cleaning, other user profiles, Windows Update cleanup, emptying the Recycle Bin, and unverified agent storage.
- Done when the solution starts with F5, the approved staged behaviors pass [the feature plan](../docs/PLAN.md), and independent review covers the destructive and agent boundaries.

## 2. Stack and structure

- Windows 11, Visual Studio 2026, C# 14, .NET 10, WPF/MVVM, local JSON settings, official C# MCP SDK over stdio.
- Keep `Core` independent of the UI, IPC and destructive OS APIs. `Desktop` owns execution and confirmation. `Mcp` uses only the bounded IPC contract and does not reference cleanup adapters.
- Per worktree: restore the root `DevAICleaner.slnx` with an SDK that supports `net10.0-windows`. Use dry-run and synthetic fixtures until the gates permit recycle tests in scratch space.

## 3. Repositories, worktrees and paths

| Item | Value |
|---|---|
| Main checkout | `F:\WORK\PERSONAL\DevAICleaner` |
| Integration branch | `main` (local; `master` retains the initial baseline) |
| Worktrees | `$INGENIUM_WORK_ROOT/WorkTrees/DevAICleaner/<unit-id>` |
| Worker scratch | `$INGENIUM_WORK_ROOT/Temp/DevAICleaner` |
| Briefs | `ingenium/briefs/<unit-id>-<role>.md` |
| Reports | `ingenium/reports/<feature>/` in the writer worktree or in the main checkout for verifiers |
| Live state | `ingenium/live-state.md` after the first launch |

## 4. Languages

- Owner communication: Rioplatense Spanish. Product docs and UI: neutral Spanish. Code, commits, briefs and reports: English.

## 5. Gates by area

| Area | Gates before integration |
|---|---|
| Docs and reference inputs | Review links and consistency; parse `docs/rules.json`, `docs/DevAICleaner.csproj` and `docs/app.manifest`. |
| Application | `dotnet restore DevAICleaner.slnx`; `dotnet build DevAICleaner.slnx --no-restore`; `dotnet test DevAICleaner.slnx --no-build` once tests exist. Run each command separately and verify F5 on Windows. |
| Recycle, scan policy or MCP consent | Relevant fixture and contract tests plus independent verification against the feature plan. |

The orchestrator owns full-suite runs, with one full run per machine at a time.

## 6. Risk areas

- Windows path containment/identity, rule eligibility, Recycle Bin semantics, permission changes, cancellation, and MCP/IPC root grants and human confirmation. Independent verification is required before integrating changes to these boundaries.

## 7. Owner reservations

- Explicit plan approval before implementation; changes to product scope or the non-negotiable guards; actual cleanup of non-fixture data during development; account or credential use; any new remote operation; push, PR, release or distribution.
- No grant to the owner's signed-in browser for this plan.

## 8. Permanent constraints

- No secrets, private file contents, real user profile data or raw diagnostics from personal cleanups in source control or fixtures. Do not copy personal folders into test data.
- Prefer permissive dependencies with verified licenses; new restrictive/proprietary dependencies require owner approval. Do not rewrite approved specifications silently; record scope amendments explicitly.
- No automated MCP execution, no permanent fallback from recycle, no loosening immutable protections via settings, and no elevation by default.

## 9. Shared resources

| Resource | Capacity | Access rule |
|---|---|---|
| Windows interactive desktop / real Recycle Bin | 1 | Exclusive verified scratch-fixture run; individual test artifacts and manual restoration where applicable. |
| Solution build outputs | One checkout per writer | Keep build output and disposable fixtures local to each worktree. |

## 10. Agents

- Use only catalog-eligible workers through the Ingenium launcher after approval. Verify on a fresh instance, never the writer. No provider or paid account is newly authorized by this charter.

## 11. Communication

- Report finished units, verification results, integration status and decisions pending. Notify the owner before any authorized non-fixture run; report Ingenium proposals separately.
