# devaicleaner-dg-critic — DG-PLAN: independent design review

Read `$INGENIUM_HOME/skills/ingenium-orchestrator/assets/worker-rules.md` and `ingenium/charter.md`.

## Goal and scope

Critique the approved diagnosis and manual-selection plan (`docs/PLAN.md`, “Diagnóstico y selección manual ampliada”, S1–S6) against the integrated base `9d34045`. Identify concrete conflicts and propose the smallest corrections, especially blockers for the read-only DG1 unit. Inspect production scoping, state invalidation, what observation fields actually prove, Git exclusions, and the existing manual/MCP gate. Check S2's preparation boundary and the distinction between root approval and exact-file consent. Cite paths, lines, and the expected behavior; distinguish future-slice advice from DG1 blockers.

## Workspace and limits

- Base: `main` at `9d34045`; main checkout used read-only. Plan/docs in the working tree are orchestrator inputs, not candidate code.
- Project doc (`ingenium/charter.md`): no edits in the repository, no staging, builds, real-data scan, application/MCP use, destructive probes, or remote operations. Read-only static analysis. Only write the scratch report below.
- This task only: review the documented scope, do not implement or resolve product decisions on behalf of the owner. Existing WPF 10 reference checked via Context7 (`/dotnet/wpf`) for the presentation design; no new API or dependency is proposed in DG1.

## Report

Write `D:/AgentWork/Temp/DevAICleaner/DG-plan-critic-report.md`. Include a verdict, blockers with mitigations, advisories, and coverage. Last line exactly `devaicleaner-dg-critic-DONE: DG-PLAN <ok|blocked> 9d34045 <one line>`. Notification: wait-only; stop after the marker.
