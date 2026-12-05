# devaicleaner-dg3 — DG3 correction

## Result

Worker: `ok`. `feat/manual-approved-roots` in `D:/AgentWork/WorkTrees/DevAICleaner/DG3` has correction candidate `4bf30fef2c80bb2df1351defdf1e61ff56a0dce2` on `bd44a57`, pending independent recheck.

## Specs covered

- **S3 / DG3, finding 1:** Use checks its row, owner and scope generation across synchronous publication, including `Mode`. A lost handoff retires only the source it installed, leaves no reviewable saved scope, and does not navigate. A newer independent edit survives. Successful Use still stops before review or analysis.
- **S3 / DG3, finding 2:** A local session protection covering the staged root itself or a path-component ancestor immediately discards its derived selection, reviewed scope and results. The approval record and folder remain intact; refresh shows the unavailable row with revocation still possible. Descendant-only and prefix-neighbor protections preserve the saved selection and require ordinary re-review; a manually entered selection of the same path retains ordinary behavior.
- **S3 / DG3, finding 3:** The actual selectable WPF item peers expose each row's exact path as its accessible name and its verification state as item status. Both verified and unverifiable rows were checked with the populated unshown 858 × 605 STA viewport.

## Changes

- `src/DevAICleaner.Desktop/ApprovedRoots/SavedInspectionScope.cs` and `ApprovedRootsViewModel.cs`: keep the check and rollback in the same handoff, reusing source identity and `RetireSavedScope`.
- `src/DevAICleaner.Desktop/Workflow/InspectionViewModel.cs`: apply the existing retirement path for a known session protection of the saved root or one of its ancestors. This is an early refusal only; the scanner and registry still perform their ordinary authoritative checks.
- `src/DevAICleaner.Desktop/ApprovedRoots/ApprovedRootsView.xaml`: place name and status on the item container and reuse the status as visible row text.
- `tests/DevAICleaner.Desktop.Tests/ApprovedRoots/ApprovedRootsWorkflowTests.cs`: reproduce the three verifier findings and add handoff, protection and disabled/enabled controls.
- Original registry candidate `847cae9c53144154c2bf0c0e7b32abb39d501f6f`, original Desktop candidate `cc5791065316f9c63a05be1c2f134ad41b402fcf`, and the first complete worker report are unchanged in history. Amendment 2 changes only Desktop and its focused tests; no registry, native code, scan policy, cleanup or MCP changes.

## RED / GREEN evidence

- **RED:** Desktop restore and build succeeded with the new assertions and unchanged `bd44a57` production code. The exact Desktop test gate below exited 1: **6 failed, 107 passed, 0 skipped**. The `Mode` callback retired the owner but left `SavedSelection`; the row callback and status callback had the same failure. Exact-folder and ancestor protection left `SavedSelection` after clearing results. The row-peer assertion received the type name instead of the path. Newer independent input, descendant protection, prefix-neighbor protection and ordinary-scope controls already passed.
- **GREEN:** The same Desktop test gate passed all **113** cases (28 approved-root cases), and the unchanged Scan gate passed all **33** cases (19 approved-root cases). The viewport probe checked both individual peer names and statuses, selection patterns, Use refusal for the unverifiable row, revocation availability, and reachability of the existing actions after scrolling.

## Gates or probes

`<filter>` below is exactly `FullyQualifiedName~ApprovedRoot|FullyQualifiedName~ManualScope|FullyQualifiedName~Inspection|FullyQualifiedName~PreferenceWorkflowTests|FullyQualifiedName~IncompleteAndUnitScopesCannotEnterCleanup`.

| Command | Observed result |
|---|---|
| `dotnet restore tests/DevAICleaner.Scan.Tests/DevAICleaner.Scan.Tests.csproj --ignore-failed-sources -p:NuGetAudit=false` | Exit 0; local-only restore. |
| `dotnet build tests/DevAICleaner.Scan.Tests/DevAICleaner.Scan.Tests.csproj --no-restore --disable-build-servers` | Exit 0; 0 warnings, 0 errors. |
| `dotnet test tests/DevAICleaner.Scan.Tests/DevAICleaner.Scan.Tests.csproj --no-build --disable-build-servers --filter '<filter>'` | Exit 0; 33 passed, 0 failed, 0 skipped. |
| `dotnet restore tests/DevAICleaner.Desktop.Tests/DevAICleaner.Desktop.Tests.csproj --ignore-failed-sources -p:NuGetAudit=false` | Exit 0; local-only restore, up to date at final gate. |
| `dotnet build tests/DevAICleaner.Desktop.Tests/DevAICleaner.Desktop.Tests.csproj --no-restore --disable-build-servers` | Exit 0; 0 warnings, 0 errors. |
| `dotnet test tests/DevAICleaner.Desktop.Tests/DevAICleaner.Desktop.Tests.csproj --no-build --disable-build-servers --filter '<filter>'` | Exit 0; 113 passed, 0 failed, 0 skipped. |
| `git diff --check 0ad98ab..HEAD` | Exit 0; no output on the code candidate. |

Gates ran separately in the listed order. The owned empty feed was the only restore source recorded in both asset files; packages came from the existing local cache. Homes and fixture parents were isolated; CLI side effects were disabled. Output was decoded with UTF-8 replacement and native exit codes were used. The no-output watchdog did not fire.

**Docs checked:** Context7 WPF discovery returned a quota error. Reused the brief's prior WPF evidence and checked first-party Microsoft Learn [ItemContainerStyle](https://learn.microsoft.com/en-us/dotnet/api/system.windows.controls.itemscontrol.itemcontainerstyle?view=windowsdesktop-10.0), [AutomationProperties.Name](https://learn.microsoft.com/en-us/dotnet/api/system.windows.automation.automationproperties.name?view=windowsdesktop-10.0), [AutomationProperties.ItemStatus](https://learn.microsoft.com/en-us/dotnet/api/system.windows.automation.automationproperties.itemstatus?view=windowsdesktop-10.0), [ListBoxItemAutomationPeer](https://learn.microsoft.com/en-us/dotnet/api/system.windows.automation.peers.listboxitemautomationpeer?view=windowsdesktop-10.0), and [attached-property binding paths](https://learn.microsoft.com/en-us/dotnet/desktop/wpf/advanced/propertypath-xaml-syntax#single-property-attached-or-otherwise-type-qualified). No dependencies or index operations.

**Discovery:** Ran `git grep -l -E 'InspectionViewModel|ProtectPath|SavedScope|SavedSelection|StageSavedRoot|ApprovedRoot|ManualScope|IncompleteAndUnitScopesCannotEnterCleanup|InspectionFolderReview|InspectionPreferences|MainWindow|DetectionCatalogStore|ScanProtectionContext' -- tests`, and `dotnet test` with the gate filter plus `--list-tests` on both projects (both exit 0). Found but not run, relative to each test project:

- Desktop: `Cleanup/PermanentCleanupCompositionTests.cs`, `Cleanup/RecycleCompositionTests.cs`, `RuleEditor/RuleEditorTests.cs`, `Startup/AgentStartupTests.cs`. Only `IncompleteAndUnitScopesCannotEnterCleanup` ran from `Cleanup/ManualCleanupWorkflowTests.cs`.
- Scan: `CatalogTests.cs`, `Cleanup/ManualPermanentTests.cs`, `Cleanup/ManualRecycleTests.cs`, `Closeout/CatalogScanTests.cs`, `RuleEditing/DetectionCatalogStoreTests.cs`, `ScanScopeTests.cs`, `ScopeSelection/ManualMountInventoryTests.cs`. `Fixture.cs` is support. Only `InspectionIsNotCurrentAndAnUnclassifiedSiblingStillSuppressesTheWholeTree` ran from `DevelopmentTests.cs`.
- AgentAccess (outside both gates): `Closeout/PreferenceRetirementTests.cs`, `EndToEndTests.cs`.

## Blockers and open questions

- No implementation blocker. Independent verification is still required. No full-suite, F5, interactive keyboard, screen reader, high-contrast or live picker acceptance.

## Advisories

- Cross-process rechecks remain at the previously documented boundaries, not continuous. No production app, live preferences, live data scans, cleanup, elevation, live MCP, merges or remote operations.

## Scratch paths

- `D:/AgentWork/Temp/DevAICleaner/ingenium-fxow1b99` — owned gate wrapper, isolated homes, empty feed and fixture parent.

devaicleaner-dg3-DONE: DG3 ok 4bf30fef2c80bb2df1351defdf1e61ff56a0dce2 Corrected all three Desktop findings; 146 focused tests passed.
