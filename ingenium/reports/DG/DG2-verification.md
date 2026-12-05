# DG2 — Independent verification and integration record

| Check | Result |
|---|---|
| V-DG2-R1, `77602fe` | `blocked worse=1`; 83 focused tests passed, but two independent probes reproduced staging of a stale folder after the picker was cleared during notification. |
| V-DG2-R2, `603e948af71401ba9181f604922ea8d8f3e2159e` | `ok worse=0`; 85 focused tests and five independent scenarios passed. The paired R1 probes had failed two of those scenarios; the corrected candidate passed both. |
| Integration candidate `277350e` | Same product and tests as `603e948`, plus the author report. Offline restore, zero-warning build and **483 solution tests** passed, none failed or skipped. |

The independent recheck exercised early picker clearing through the view-model setter and a real two-way WPF binding, ordinary complete/partial handoffs, and a reentrant unit-input edit. Only the valid choices staged the exact immediate containing folder. The shortcut did not start scope review, analysis, simulation, confirmation or cleanup. Tests used owned synthetic fixtures; no interactive F5, keyboard or high-contrast acceptance, real file cleanup, machine-wide scan or live MCP.

Full scratch reports: `D:/AgentWork/Temp/DevAICleaner/V-DG2-R1-verifier-report.md` and `D:/AgentWork/Temp/DevAICleaner/V-DG2-R2-verifier-report.md`.

Verified marker: `devaicleaner-vdg1-DONE: V-DG2-R2 ok worse=0 603e948af71401ba9181f604922ea8d8f3e2159e Clearing the picker never stages the old folder; all 85 focused tests passed.`
