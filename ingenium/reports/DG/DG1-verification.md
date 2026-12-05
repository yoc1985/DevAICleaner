# DG1 — Independent verification and integration record

| Check | Result |
|---|---|
| V-DG1-R1, `8677549` | `blocked worse=0`; 51 focused tests passed on the final run. Independent probes identified four defects in the new summary. |
| V-DG1-R2, `67fd46edffb1b24e216e55ac65a01e9eb5fdffa6` | `ok-debt worse=0`; 62 focused tests and 10 independently executed scenarios passed. All four blockers closed. |
| Integration candidate `6e51995` | Same product and tests as `67fd46e`, plus the author report. Offline restore succeeded. Build: no warnings or errors. Solution: 460 passed, none failed or skipped. |

## Independent probes

- **B1 — Planned scope is not coverage.** The actual scanner used a synthetic volume inventory. Losing the sole prepared Temp root produced a partial result with no entries and one aggregate omission; the summary did not claim that the root was searched. The two-root controls retained General's verified-Temp restriction and IA/development's single-mode behavior.
- **B2 — Evidence controls classification.** Genuine factory Temp, custom and .NET observations retained their categories. Contradictory IDs, reasons, identity or original evidence remained generic; an editable category conferred no authority.
- **B3 — The current scan owns publication.** Late cancellation and reentrant mode/scope changes did not publish stale summaries. A valid summary followed by invalidation produced only the current generation's clear notification.
- **B4 — Long paths remain readable.** An accepted 985-character path produced a wrapped row taller than the viewport. Pixel scrolling exposed both ends at 858×623 in an unshown STA window, without displacing existing controls or enabling marking.

The independent verdict preserves one advisory: intermittent multi-STA XAML construction failures were reproduced on both the original baseline and candidate in R1 stress; they did not recur in the R2 gate. Unshown layout tests do not establish interactive F5, keyboard, screen-reader or high-contrast acceptance. No real-data scan, live MCP use or user cleanup was performed. Integration tests exercised existing isolated fixtures only.

Full scratch reports: `D:/AgentWork/Temp/DevAICleaner/V-DG1-R1-verifier-report.md` and `D:/AgentWork/Temp/DevAICleaner/V-DG1-R2-verifier-report.md`. See also `DG1-worker-report.md` and `DG1-correction-report.md` on the implementation branch.

Verified marker: `devaicleaner-vdg1-DONE: V-DG1-R2 ok-debt worse=0 67fd46edffb1b24e216e55ac65a01e9eb5fdffa6 B1–B4 verified; 62 scoped tests passed; known XAML advisory only.`
