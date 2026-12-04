# devaicleaner-c8-verifier — M2: native Windows Recycle Bin contract admission

Read `F:/WORK/PERSONAL/Ingenium/skills/ingenium-orchestrator/assets/worker-rules.md`, then main checkout's `ingenium/charter.md` §12, `docs/PLAN-limpieza-real.md` M2, and `ingenium/reports/PLAN/V-C2-verifier-report.md`.

## Goal, scope and workspace

First stage is assessment of **supported contracts only**. Seek a documented Windows 11 Shell path that binds native Recycle Bin delivery to the verified original object and documents source unchanged when recycling cannot happen. Include how native restore retains the original path. Search beyond the old candidate and distinguish what each API documents from what you infer. Assess ordinary local fixed NTFS first, long paths separately. Include typed transfer handler versus delete-with-recycle flags, documented identity semantics, whether any supported transactional handoff with unchanged-source rejection is available, and limits of any explicit no-fallback or receipt claim. Cite exact primary-doc wording and do not infer atomicity from a callback, path, Shell item equality or runtime success. If an API is not known to meet a hard clause, stop with `blocked`, naming what is missing and reconsider conditions. Do not silently substitute Explorer or an app-managed recycle store (owner/project plan).

Baseline `main` @ `469df8d8c4dc03cd25bcfd1170ad8a13ba453feb`. Historical launch cwd is irrelevant; read only from `F:/WORK/PERSONAL/DevAICleaner`. No worktree creation, edits to repo source, executable probes, reparse/TOCTOU exploit reproductions, Shell operations, OS settings changes, deletion, recycling, elevation, pairing, credentials, personal data or browser grants (this stage only). Even if a candidate passes, report then stop; actual M2 implementation requires separate scope and independent contract review.

## Gates

- Context7 resolve/query current Win32 API docs then official Microsoft references. If unavailable, record that and use primary docs. No user browser. Separate contract verdict by exact-object handoff, rejection unchanged, restoration, and each path/volume class; distinguish missing documentation from known impossible and recommend only checks within approved scope. No RED/GREEN runtime gates for this document-only stage.
- Write only `D:/AgentWork/Temp/DevAICleaner/M2-contract-report.md`, follow `assets/report.md`, and preserve the final marker: `devaicleaner-c8-verifier-DONE: M2 <ok|blocked> 469df8d <one line>`. Wait-only. A fresh verifier independently reviews any candidate contract before mutation. No amendments yet.
