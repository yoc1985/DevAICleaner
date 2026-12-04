# Project charter: DevAICleaner

> Status: approved, with a limited cleanup amendment | Updated: 2026-12-03 | Owner approval: [original record](../docs/PLAN.md#especificación-del-propietario-literal) and [cleanup amendment](../docs/PLAN.md#propuesta-de-cierre-ampliada).

## 1. Purpose and scope

- Windows 11 desktop utility for finding regenerable development artifacts and temporary files. The user chooses separate local actions for eligible individual files: simulation, recycling, or permanent deletion with a distinct explicit confirmation. A local AI client can inspect shared roots and submit proposals, but cannot authorize or execute either destructive action.
- Out of scope: elevation, remote access, unattended or recursive deletion, whole-drive deletion, other user profiles, Windows Update cleanup, emptying the Recycle Bin, and unverified agent storage. Selecting a drive for inspection would not authorize deleting the drive or bypassing any protection. The expanded search and catalog editor are staged in the plan, not implemented or covered by the earlier cleanup approval.
- Done when the solution starts with F5, the approved staged behaviors pass [the feature plan](../docs/PLAN.md), and independent review covers the destructive and agent boundaries.

## 2. Stack and structure

- Windows 11, Visual Studio 2026, C# 14, .NET 10, WPF/MVVM, local JSON settings, official C# MCP SDK over stdio.
- Keep `Core` independent of the UI, IPC and destructive OS APIs. `Desktop` owns execution and confirmation. `Mcp` uses only the bounded IPC contract and does not reference cleanup adapters.
- Per worktree: restore the root `DevAICleaner.slnx` with an SDK that supports `net10.0-windows`. Use dry-run and synthetic fixtures; destructive integration tests use only isolated disposable fixtures after the applicable gates pass.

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
| Recycle, permanent deletion, scan policy or MCP consent | Relevant fixture and contract tests plus independent verification against the feature plan. |

The orchestrator owns full-suite runs, with one full run per machine at a time.

## 6. Risk areas

- Windows path containment/identity, rule eligibility, reversible and irreversible deletion, permission changes, cancellation, and MCP/IPC root grants and human confirmation. Independent verification is required before integrating changes to these boundaries.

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

## 12. Approved amendment: real cleanup

Approved 2026-12-03; see the [literal approval and complete acceptance matrix](../docs/PLAN-limpieza-real.md#aprobación-literal-y-orden-de-revisión). This amendment governs the new feature without reopening U1–U6 or C1/C5–C8. Local `main` only; no push, PR, publication, elevation, real-data cleanup, or whole-drive deletion. Delegate execution and independent real-app probes using synthetic isolated fixtures; no intermediate Visual Studio check is required from the owner.

- Start with factory-eligible individual stale `.tmp` files in the verified current-user temporary directory on admitted fixed local NTFS volumes, one link only. Require exact identity and no-follow containment through commit, action-specific local consent, and the plan's immediate rechecks of enumerated externally mutable sources. Search scope and editable detection rules confer no cleanup authority.
- The native Recycle Bin must receive the exact verified object, restore it at its original path, and leave the original intact if recycling is unavailable. Unsupported cases stay disabled; never fall back to permanent deletion. Verify permanent deletion on ordinary and long paths independently. The Desktop is the only confirmation and execution authority.
- The MCP scope extension permits an action-specific, expiring request after explicit per-folder and per-action grant. It never lets an agent grant, confirm or execute. Do not implement, enable or exercise the new MCP flow before the owner explicitly accepts both verified manual actions. Real-app verification and owner acceptance are separate records.

## 13. Approved amendment: manual cleanup at action time

The owner's [approval of the practical manual model](../docs/PLAN-limpieza-real.md#enmienda-aprobada-verificación-al-actuar) supersedes §12's continuous object/ancestor binding requirement for manual cleanup only. Revalidate each selected file and its scope, identity and protections after local confirmation, immediately before attempting the requested action. Do not promise to freeze the filesystem across review or eliminate every possible concurrent change. Use the validated open handle for permanent disposition. For native Recycle Bin use a recycle-only API, refuse detectable changes before handoff and require independent synthetic evidence of correct restore and intact rejection for admitted cases. Never approve a Shell fallback to permanent deletion or elevation, or send generic affirmative input to OS dialogs. Continue after independent per-file refusals, report each outcome, and stop on lost batch authority or ambiguous operation completion. Do not retry automatically. All other §12 and owner constraints persist; the new MCP flow remains gated.
