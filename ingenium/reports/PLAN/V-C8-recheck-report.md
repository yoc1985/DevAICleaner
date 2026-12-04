# devaicleaner-c8-verifier — V-C8 bounded recheck

## Result

`ok`: B1 and B2 are cleared on the uncommitted `feat/closeout-c8` candidate at `7facbb2564bba3b3e6fa97b547838ae7e6c0df71` in `D:/AgentWork/WorkTrees/DevAICleaner/C8`. This is a bounded recheck of Amendment 1, not a new whole-product acceptance or an integration.

## Specs covered

- **B1 — fresh explicit copy and refusal of stale results: pass.** An independent STA test called the existing copy command with a fake sink. It observed no implicit copy, exactly one path on an explicit fresh copy, and no new sink write after an ordinary second `DetectionCatalogStore` instance saved a different valid revision while the prior row remained focused. The gate went unavailable, discarded the old rows and prompted explicit preference reload. Explicit reload, rescan, and a new click restored copy. The input file and committed fixture settings bytes were unchanged by copying; there was no folder-open call, item revalidation or implicit scan on copy.
- **B1 — superseded focus/row: pass.** Two independent variants paused the preference read, then either moved focus away and back to the same row or rescanned and focused a different row object with the same path. Neither pending command wrote to the sink; a new explicit copy did. Static review of `InspectionViewModel.cs:175–186,713–733` confirmed that the preference result is checked before the effect, with the original scan generation, focus revision and row reference all required on return.
- **B2 — cancellation while verifying preferences: pass.** An independent blocked-read probe verified that Cancel completed the command while the read was still held, set `Análisis cancelado.`, recorded one cancellation omission, cleared scanning state and made no scanner calls. A second variant cancelled and performed an explicit editor refresh while the old read was held. The newer `Preferencias verificadas…` status and empty omissions survived the old command, which never invoked the scanner. `InspectionViewModel.cs:374–379,413–442` checks generation before handling a cancelled wait; the cancellation and finalization paths only publish for the owning generation.
- **Touched existing behavior: pass.** Legacy explicit copy/fresh-folder opening, cancellation without eligibility, and late result/progress suppression passed. The fixture save/retirement and late preference check tests also passed. All other prior verdicts are carried forward only for unchanged bytes, subject to the limitations in [the original V-C8 report](V-C8-verifier-report.md). The prior six-tool MCP evidence was not rerun here; the MCP-related candidate files and baseline contracts were unchanged.

## Changes

- None to the product, writer checkout, or main Git state. The independent probe file was added and removed only in the scratch overlay. This report is the only project write.
- The original worker and verifier manifests agreed. The corrected manifest has the same 20 paths: 15 modified tracked files and 5 new product/test files. Exactly these two hashes changed, both within Amendment 1. The other 18 entries have the original verified hashes.

| File | Original SHA256 | Corrected SHA256 |
|---|---|---|
| `src/DevAICleaner.Desktop/Workflow/InspectionViewModel.cs` | `7aa3ae3666fd4a90c3cde28548e7354574c3e464309571bcac597fd9aa2a7a84` | `71118f45824bf92f42100e9fb29e6b6be2e4902f6d0caeae4599756ddb39e1d4` |
| `tests/DevAICleaner.Desktop.Tests/Closeout/PreferenceWorkflowTests.cs` | `47914cb521847184f030898f196b342e6a060028c73d54ab0511cfbee470cd50` | `6160a96ee594d8d6c7aa02adf77baec3999e5d66ca67f60df130d3c24f1628d2` |

All 20 writer hashes matched the corrected manifest before cloning; all 20 exact bytes matched immediately after overlaying the clean detached base. After gates and probe removal, all 20 writer and overlay hashes, both source deltas and the base SHA matched again. `git -c core.safecrlf=false diff --check` passed.

## RED / GREEN evidence

- **RED:** The prior independent `probe-native` run (V-C8 report) exited 1: a second copy hit the fake sink after a preference change, and early cancellation left `Cancelando la espera del análisis…`. The correction worker reported 4 RED cases on the original candidate. This round did not recreate or edit the original candidate.
- **GREEN:** The ordinary B1/B2 scenarios were reimplemented in an independent scratch STA probe with synthetic data. `PROBES` below exited 0 (5 passed). The manifest-only focused and retirement gates exited 0 (16 passed). In total: **21 passed, 0 failed, 0 skipped** in this recheck. No hangs or watchdog expirations.

## Gates or probes

Each command was invoked separately in the scratch clone with a native exit code and UTF-8 replacement decoding. SDK `11.0.100`, targets .NET 10. `<Desktop>` and `<AgentAccess>` below expand to `tests/DevAICleaner.<P>.Tests/DevAICleaner.<P>.Tests.csproj`.

| Command | Observed result |
|---|---|
| `dotnet restore DevAICleaner.slnx --source C:/Users/Yaran/.nuget/packages --ignore-failed-sources -p:NuGetAudit=false` | 0; nine projects, offline cache. |
| `dotnet build DevAICleaner.slnx --no-restore --disable-build-servers` | 0; 0 warnings, 0 errors. |
| `dotnet test <Desktop> --no-build --disable-build-servers --filter FOCUSED` | 0; 14 passed. |
| `dotnet test <AgentAccess> --no-build --disable-build-servers --filter RETIREMENT` | 0; 2 passed using existing fixture IPC. |
| `dotnet build <Desktop> --no-restore --disable-build-servers` with scratch-only probe | 0; 0 warnings, 0 errors. |
| `dotnet test <Desktop> --no-build --disable-build-servers --filter PROBES` | 0; 5 passed. |
| Full solution tests, six-tool schema rerun or actual UI/client checks | Not run in this bounded recheck. |

```text
FOCUSED: FullyQualifiedName~.Closeout.PreferenceWorkflowTests.|FullyQualifiedName~CopiesOnlyOnRequestAndOpensOnlyFreshContainingFolder|FullyQualifiedName~ACancelRequestNeverTurnsAnInTimeCompleteResponseIntoAnEligibleSnapshot|FullyQualifiedName~NewScanCannotPublishLateRowsOrProgressFromSupersededScan
RETIREMENT: FullyQualifiedName~CheckingDuringManualScanAndPendingProposalRetiresBothBeforeSave|FullyQualifiedName~LateSuccessfulPreferenceCheckCannotBindRetiredAttempt
PROBES: FullyQualifiedName~.Closeout.VerifierRecheckProbes.
```

- Independent module search: `git grep --untracked -l -E 'CopyFocusedCommand|CopyFocusedAsync|focusRevision|CancelScanCommand|InspectionViewModel|InspectionPreferences|ACancelRequestNeverTurnsAnInTimeCompleteResponseIntoAnEligibleSnapshot|CopiesOnlyOnRequestAndOpensOnlyFreshContainingFolder' -- tests`. Found Desktop `InspectionTests.cs`, Desktop `Closeout/PreferenceWorkflowTests.cs`, and AgentAccess `Closeout/PreferenceRetirementTests.cs`. All three modules had focused cases executed; the remaining `InspectionTests.cs` cases were outside the recheck. CodeGraph had no index after sync/explore; no initialization was performed.
- Documentation checked via Context7: current MVVM Toolkit async-command docs (`8.4.2` requested), current `/dotnet/docs` (`10.0` requested) for `Task.WaitAsync` cancelling the wait rather than the underlying work, and `/dotnet/wpf` `.NET 10` thread affinity. Context7's WPF result did not cover the continuation details; Microsoft's [WPF threading model](https://learn.microsoft.com/en-us/dotnet/desktop/wpf/advanced/threading-model) did.

## Blockers and open questions

- None in B1/B2. If copy discovers changed preferences, reload them successfully in **Rutas y reglas de búsqueda**, review the selected scope and rescan before copying again. No previous row is copied or restored.
- Prior limitations remain: no F5 or keyboard/focus/high-contrast acceptance in a displayed window, real clipboard, production endpoint, actual client consent/revocation, live inventory, real data or destructive calls. Unchanged `ProtectFocused` is a local session-only restriction and was not extended to perform a freshness read in this correction.

## Worse than base

- None in the bounded recheck. The B2 regression is cleared for both normal and superseded cancellation. Existing fresh copy and terminal cancellation cases passed; B1's new revision requirement is now met.

## Scratch paths

- Removed `D:/AgentWork/Temp/DevAICleaner/ingenium-1aa_hgxv` entirely, including the candidate clone, build outputs, unique fixture directories, CLI/NuGet caches and gate wrapper/logs. `TMPDIR`, `TMP`, `TEMP` pointed to `tmp`; `DEVAICLEANER_TEST_SCRATCH`, `DEV_AICLEANER_DESKTOP_FIXTURE_PARENT` and `DEVAICLEANER_U6_TEST_SCRATCH` pointed to `scan`, `desktop` and `u6` under that canonical root. No recheck leftovers. Prior-round scratch was outside this recheck and was not touched.

devaicleaner-c8-verifier-DONE: V-C8 ok worse=0 7facbb2 B1 stale copy and B2 pre-analysis cancellation cleared
