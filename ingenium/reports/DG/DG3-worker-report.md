# devaicleaner-dg3 — DG3

## Result

Worker: `partial`. `feat/manual-approved-roots` in `D:/AgentWork/WorkTrees/DevAICleaner/DG3` has no implementation candidate beyond base `0ad98abb5eea9a40c52546f40a93f94740558217`; this report is the only change.

## Specs covered

- **S3 / DG3:** Not implemented. Production Temp cannot pass the unchanged manual policy for the required destination, **IA y desarrollo → Carpetas**. No saved approvals, workflow changes, or grants were introduced.

## Changes

- None in product or test code. This report records the map conflict and the decision needed to proceed.

## RED / GREEN evidence

- RED and GREEN: not run. Work stopped at the out-of-map policy conflict before writing tests or implementation. No runtime coverage is claimed.

## Gates or probes

| Command | Observed result |
|---|---|
| `codegraph init -y D:/AgentWork/WorkTrees/DevAICleaner/DG3`; `codegraph sync -q D:/AgentWork/WorkTrees/DevAICleaner/DG3` | Initialized this worktree's own index; synced successfully. |
| `codegraph explore`, `codegraph callers IsHiddenScanComponent`, `codegraph impact CheckRoot` and bounded source inspection | Confirmed the production Temp refusal below. Examined both scope transitions (`AnalyzeAsync`, `ResetScope`, `PrepareScopeAsync`, and `ReviewDiagnosticFolderAsync`) and strict catalog read/lock/revision/atomic publication (`CatalogJson`, `DetectionCatalogStore`, and `CatalogDirectoryLease`). |
| Scan: `dotnet restore tests/DevAICleaner.Scan.Tests/DevAICleaner.Scan.Tests.csproj --ignore-failed-sources -p:NuGetAudit=false` | Not run. |
| Scan: `dotnet build tests/DevAICleaner.Scan.Tests/DevAICleaner.Scan.Tests.csproj --no-restore --disable-build-servers` | Not run. |
| Scan: `dotnet test tests/DevAICleaner.Scan.Tests/DevAICleaner.Scan.Tests.csproj --no-build --disable-build-servers --filter 'FullyQualifiedName~ApprovedRoot\|FullyQualifiedName~ManualScope\|FullyQualifiedName~Inspection\|FullyQualifiedName~PreferenceWorkflowTests\|FullyQualifiedName~IncompleteAndUnitScopesCannotEnterCleanup'` | Not run; 0 tests executed. |
| Desktop: `dotnet restore tests/DevAICleaner.Desktop.Tests/DevAICleaner.Desktop.Tests.csproj --ignore-failed-sources -p:NuGetAudit=false` | Not run. |
| Desktop: `dotnet build tests/DevAICleaner.Desktop.Tests/DevAICleaner.Desktop.Tests.csproj --no-restore --disable-build-servers` | Not run. |
| Desktop: `dotnet test tests/DevAICleaner.Desktop.Tests/DevAICleaner.Desktop.Tests.csproj --no-build --disable-build-servers --filter 'FullyQualifiedName~ApprovedRoot\|FullyQualifiedName~ManualScope\|FullyQualifiedName~Inspection\|FullyQualifiedName~PreferenceWorkflowTests\|FullyQualifiedName~IncompleteAndUnitScopesCannotEnterCleanup'` | Not run; 0 tests executed. No STA geometry or interactive probe. |
| `git diff --check 0ad98ab..HEAD` | Exit 0 on the unchanged code candidate. |

Documentation: Context7 resolution for .NET and WPF returned a quota error. Checked Microsoft Learn's `JsonDocument.Parse`, `AutomationProperties`, `Window.ShowDialog`, and `OpenFolderDialog` references instead; the brief supplied prior Toolkit verification. No application, live preferences, scans, or MCP activity.

Discovery: `git grep -l -E 'InspectionViewModel|MainWindow|ManualScope|IncompleteAndUnitScopesCannotEnterCleanup|DetectionCatalogStore|ScanProtectionContext' -- tests`. Modules found but not run:

- Desktop: `Cleanup/ManualCleanupWorkflowTests.cs`, `Cleanup/PermanentCleanupCompositionTests.cs`, `Cleanup/RecycleCompositionTests.cs`, `Closeout/PreferenceWorkflowTests.cs`, `InspectionDiagnosticsTests.cs`, `InspectionFolderReviewTests.cs`, `InspectionTests.cs`, `InspectionViewTests.cs`, `RuleEditor/RuleEditorTests.cs`, `Startup/AgentStartupTests.cs`.
- Scan: `CatalogTests.cs`, `Cleanup/ManualPermanentTests.cs`, `Cleanup/ManualRecycleTests.cs`, `Closeout/CatalogScanTests.cs`, `Fixture.cs` (support), `RuleEditing/DetectionCatalogStoreTests.cs`, `ScanScopeTests.cs`, `ScopeSelection/ManualMountInventoryTests.cs`, `ScopeSelection/ManualScopeTests.cs`.
- AgentAccess (outside the requested gates): `Closeout/PreferenceRetirementTests.cs`, `EndToEndTests.cs`.

## Blockers and open questions

- **Out of map: `src/DevAICleaner.Windows/Scanning/ScanProtectionContext.cs`.** `Resolve` defines the production suggestion as `LocalApplicationData\Temp` and includes `LocalApplicationData` in `TempAncestorExceptions` (lines 38–53). `ProtectionPolicy.IsProtected` only waives that containing protection for `CleanMode.General` at or below Temp (lines 267–273); `IsHiddenScanComponent` independently rejects hidden ancestors in `CleanMode.AiDev` (lines 256–264). For a folder selection, `WindowsManualScope.cs:155–165` passes the requested mode unmodified into `ManualRootAnchor.Open`, and `ScanEnvironment.cs:88–110` rejects the protected root before creating a plan. The protection also applies on the resolved physical path. Verifying Temp under General would establish no usability under IA y desarrollo. Making the factory suggestion approvable and usable in IA y desarrollo under that same manual policy would require a new, expressly approved exception to those out-of-map production guards. No exception, bypass, or inert approval was added.
- **Decision requested:** Can DG3 show the verified Temp folder as an informational, General-only suggestion that cannot be saved, while supporting explicit approval and IA y desarrollo staging for folders admitted by the unchanged IA y desarrollo policy?

## Advisories

- A positive fixture using the public `ScanProtectionContext` constructor alone would miss this production conflict: that constructor passes an empty Temp-ancestor exception list.
- Any eventual persistent-authority and scope-transition implementation still needs independent verification.

## Scratch paths

- `D:/AgentWork/Temp/DevAICleaner/ingenium-8661vlnx` (owned, empty; left for orchestrator cleanup).

devaicleaner-dg3-DONE: DG3 partial 0ad98abb5eea9a40c52546f40a93f94740558217 Production Temp is protected in the required IA y desarrollo scope; no policy bypass or code changes.
