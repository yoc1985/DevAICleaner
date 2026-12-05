# devaicleaner-dg3 — DG3

## Result

Worker: `ok`. `feat/manual-approved-roots` in `D:/AgentWork/WorkTrees/DevAICleaner/DG3` has candidate `cc5791065316f9c63a05be1c2f134ad41b402fcf`, ready for independent verification.

## Specs covered

- **S3 / DG3:** Explicitly approve, revoke, or stage a bounded saved folder in **IA y desarrollo → Carpetas**. **Usar en inspección** leaves **Revisar alcance** available and **Analizar** disabled until standard review succeeds. Verified Temp is informational and General-only. Ordinary manual folders still work without saving; no change to scanner admission, cleanup eligibility, General scanning, or MCP grants.
- **Saved-scope timing:** The selected row must match the exact current revision on Use. After staging, unrelated registry edits need not invalidate it, but the entry and directory must still match and pass current protection checks. Refresh and the checks before and after standard review and Analyze detect external loss. The normal reviewed plan must also carry the approved identity. Local revocation and detected loss discard the derived scope and its results; there is no background watcher. Selecting another tab retains the app's pre-existing agent-tab behavior; the registry itself has no MCP connection or permission side effects.

## Changes

- `847cae9c53144154c2bf0c0e7b32abb39d501f6f` — `Core/ApprovedRoots/`, `Windows/ApprovedRoots/`, and Scan tests: strict bounded `approved-roots.json` (32 roots, 512 KiB); explicit file/registry revision and root identity; isolated native validation; no-follow paths and existing directory lease and same-volume publication; separate create-new cooperative lock. First read writes nothing. Invalid roots remain removable without inspecting or changing the folder.
- `cc5791065316f9c63a05be1c2f134ad41b402fcf` — `Desktop/ApprovedRoots/`, `MainWindow.xaml.cs`, the manual and inspection workflow, and Desktop tests: separate picker, approve, revoke, refresh and Use commands; owned picker and current row/owner checks; scope provenance and generation-safe publication. The production per-user registry factory is only wired by the production window constructor.
- The original Temp decision report remains in `f8e3e86`; Amendment 1 resolved the policy conflict. `ScanProtectionContext.cs` was not changed.

## RED / GREEN evidence

- **Scan RED:** The exact Scan filtered test gate below against the public API scaffold: exit 1, 16 new failures, 14 existing cases passed. A later malformed surrogate-key case reproduced an unhandled JSON string decode (exit 1, 1 failure, 32 passed) before strict text rejection was added.
- **Desktop RED:** The exact Desktop filtered test gate below against the command scaffold: exit 1, 13 new failures, 85 existing cases passed. Follow-up focused gates reproduced the minimum-viewport list not being a tab stop and a reentrant scope change republishing a stale row. Each failed on its intended assertion before the fixes.
- **GREEN:** The final gates below passed **33 Scan** (19 approved-root cases) and **104 Desktop** (19 approved-root cases) tests. No failures or skips.

## Gates or probes

| Command | Observed result |
|---|---|
| `dotnet restore tests/DevAICleaner.Scan.Tests/DevAICleaner.Scan.Tests.csproj --ignore-failed-sources -p:NuGetAudit=false` | Exit 0; local-only restore, up to date at final gate. |
| `dotnet build tests/DevAICleaner.Scan.Tests/DevAICleaner.Scan.Tests.csproj --no-restore --disable-build-servers` | Exit 0; 0 warnings, 0 errors. |
| `dotnet test tests/DevAICleaner.Scan.Tests/DevAICleaner.Scan.Tests.csproj --no-build --disable-build-servers --filter 'FullyQualifiedName~ApprovedRoot\|FullyQualifiedName~ManualScope\|FullyQualifiedName~Inspection\|FullyQualifiedName~PreferenceWorkflowTests\|FullyQualifiedName~IncompleteAndUnitScopesCannotEnterCleanup'` | Exit 0; 33 passed, 0 failed, 0 skipped. |
| `dotnet restore tests/DevAICleaner.Desktop.Tests/DevAICleaner.Desktop.Tests.csproj --ignore-failed-sources -p:NuGetAudit=false` | Exit 0; local-only restore, up to date at final gate. |
| `dotnet build tests/DevAICleaner.Desktop.Tests/DevAICleaner.Desktop.Tests.csproj --no-restore --disable-build-servers` | Exit 0; 0 warnings, 0 errors. |
| `dotnet test tests/DevAICleaner.Desktop.Tests/DevAICleaner.Desktop.Tests.csproj --no-build --disable-build-servers --filter 'FullyQualifiedName~ApprovedRoot\|FullyQualifiedName~ManualScope\|FullyQualifiedName~Inspection\|FullyQualifiedName~PreferenceWorkflowTests\|FullyQualifiedName~IncompleteAndUnitScopesCannotEnterCleanup'` | Exit 0; 104 passed, 0 failed, 0 skipped. |
| `git diff --check 0ad98ab..HEAD` | Exit 0 on code candidate. |
| Populated unshown STA `HwndSource`, 858×605 content viewport | Checked command names, keyboard tab-stop properties, visible/reachable button bounds, list selection, documentation/status, Temp not in the list, and detached DataContext refusal. No interactive keyboard, screen reader, high-contrast, or real picker coverage. |

Gates ran separately in the listed order with isolated homes and owned fixtures, an empty local restore source and the local package cache, CLI side effects disabled, UTF-8 output decoded with replacement, and native exit codes. The 15-minute no-output watchdog did not fire.

Documentation: Context7 `/dotnet/docs` and `/dotnet/wpf` returned quota errors; no version-specific Context7 output was available. Checked Microsoft Learn [`JsonDocument.Parse`](https://learn.microsoft.com/en-us/dotnet/api/system.text.json.jsondocument.parse?view=net-10.0), [`FileOptions`](https://learn.microsoft.com/en-us/dotnet/api/system.io.fileoptions?view=net-10.0), [`AutomationProperties`](https://learn.microsoft.com/en-us/dotnet/api/system.windows.automation.automationproperties?view=windowsdesktop-10.0), and [.NET 10 `OpenFolderDialog`](https://learn.microsoft.com/en-us/dotnet/api/microsoft.win32.openfolderdialog?view=windowsdesktop-10.0), including inherited `ShowDialog(Window)`, `AddToRecent`, `DereferenceLinks`, and `FolderName`. Toolkit evidence was supplied by DG2; used existing project APIs and no new dependencies. Examined existing broad/folder transitions and the strict catalog read/lock/publish code before editing. The CodeGraph index was untouched during the amendment.

Discovery: `git grep -l -E 'InspectionViewModel|MainWindow|ManualScope|IncompleteAndUnitScopesCannotEnterCleanup|DetectionCatalogStore|ScanProtectionContext|ApprovedRoot' -- tests`, plus filtered `dotnet test --list-tests` on both projects. Modules found but not run:

- Desktop: `Cleanup/PermanentCleanupCompositionTests.cs`, `Cleanup/RecycleCompositionTests.cs`, `RuleEditor/RuleEditorTests.cs`, `Startup/AgentStartupTests.cs`. Only `IncompleteAndUnitScopesCannotEnterCleanup` ran from `Cleanup/ManualCleanupWorkflowTests.cs`.
- Scan: `CatalogTests.cs`, `Cleanup/ManualPermanentTests.cs`, `Cleanup/ManualRecycleTests.cs`, `Closeout/CatalogScanTests.cs`, `RuleEditing/DetectionCatalogStoreTests.cs`, `ScanScopeTests.cs`, `ScopeSelection/ManualMountInventoryTests.cs`. `Fixture.cs` is support; only the matched inspection case ran from `DevelopmentTests.cs`.
- AgentAccess (outside the requested gates): `Closeout/PreferenceRetirementTests.cs`, `EndToEndTests.cs`.

## Blockers and open questions

- No implementation blocker. Independent verification is still required. No full-suite, F5, production profile or interactive run. Filesystem negatives used synthetic protected/profile paths, reparse links, and an unmapped drive; no removable, SUBST, or non-NTFS volume was provisioned.

## Advisories

- Writes use a cooperative lock, exact revision comparisons and the existing leased-directory atomic rename; they do not claim a compare-and-swap against non-cooperating same-user filesystem writes in the final rename interval. The registry does not freeze a selected folder between commands or confer traversal authority. The ordinary scanner still verifies the plan when it runs.
- No production app, live preferences, live data scans, cleanup, elevation, agent/MCP operations, merges, push, or publication.

## Scratch paths

- `D:/AgentWork/Temp/DevAICleaner/ingenium-bbwsursv` — owned gate script, homes, local-feed folder, and synthetic fixture parent.
- `D:/AgentWork/Temp/DevAICleaner/ingenium-8661vlnx` — owned empty folder from the original report.

devaicleaner-dg3-DONE: DG3 ok cc5791065316f9c63a05be1c2f134ad41b402fcf Saved manual inspection roots implemented; 137 focused tests passed.
