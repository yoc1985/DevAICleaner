# devaicleaner-u6-worker — V-C1

## Result

`ok`: verified the uncommitted `feat/closeout-c1` candidate from `D:/AgentWork/WorkTrees/DevAICleaner/C1` over detached base `a42b7be81a38a188c69324ad6b4d46104528d4e9` in an isolated checkout; 35 focused candidate cases passed, with no regressions observed.

## Specs covered

- **C1 — initial agent panel: pass (test).** Constructed the actual `MainWindow` on an STA, without calling `Show`. Base selected the manual tab; the candidate selected the tab with automation ID `AgentAccessTab`. The selected WPF view reported `Acceso deshabilitado.`, both root lists were empty, and consent and active scope were collapsed.
- **C1 — no startup IPC, restored grant, shared roots or scan: pass (tests and inspection).** The unshown agent view had no default accept button, and its proposal controls were disabled. The STA service test counted zero endpoint opens, settings reads or scope binds until explicit `EnableAsync`; the manual view test counted zero scanner calls and verified that Analyze and Simulate start disabled. By inspection, `App.xaml` points at `MainWindow.xaml`; composition only creates the scanner and views and selects a tab. There is no `Loaded` or `SelectionChanged` handler that enables access or starts work. The draft and service attempt start empty and in memory; `Create` passes `WindowsAgentEndpoint.Open` as a delegate, not a call. Only `Enable_Click` calls `EnableAsync`; the service validates the explicit selection, binds the scope and only then opens the endpoint. Agent scanning is reached through an authenticated `StartScanArgs` request with granted IDs and modes; manual scanning requires the Analyze command. No attempt was made to open or probe the production pipe.
- **C1 — explicit rejection, acceptance and revocation: pass (synthetic tests; WPF handler inspection).** The STA dispatcher/service tests used a fake scanner, synthetic peer and unique `CurrentUserOnly` test pipes. Rejection returned `ACCESS_DENIED`, retired and disposed the bound scope/endpoint, did no validation or scan, and made the prompt unusable. Explicit acceptance plus the one-time channel proof reached `Connected`; pre-ready requests did not scan, and a stale prompt could not approve another connection. Revocation of an accepted session closed the channel, cleared scope and cancelled in-flight synthetic work; pending proposal/review and late metadata could not be restored. The corresponding WPF XAML/code-behind routes reject/accept to `Decide(false/true)` for the presented prompt, revokes on button click or `Unloaded` (including leaving the tab), and disposes access when the window closes. The tests did not click these controls in a displayed window.
- **MCP limits relevant to C1: pass (tests and inspection).** The scope test only forwarded locally selected roots and modes identified by granted opaque IDs. Proposal review/discard stayed local; inspection of the unchanged WPF view, connected request dispatch and MCP project reference found no path from MCP to edit rules, grant permissions or authorize/execute cleanup. Manual drive search, editable rules and save-time invalidation are later blocks, not claimed by C1. No real scan, production consent, owner UI or production endpoint was used.

## Changes

- None. No commits. The writer checkout and historical working directory were read-only. Only the following files were overlaid into the detached scratch checkout; source and overlay SHA-256 matched the brief, including after testing:
  - `8342089a6debb5a64300b33220b827507469baf463fc73bc8f466edc5f254c0f` — `src/DevAICleaner.Desktop/MainWindow.xaml.cs`
  - `a460328dd883ab7ebbbe31b980296421c89aa0df69438e0a8c7314026280f75d` — `tests/DevAICleaner.Desktop.Tests/Startup/AgentStartupTests.cs`

## RED / GREEN evidence

`$startup = 'FullyQualifiedName=DevAICleaner.Desktop.Tests.Startup.AgentStartupTests.StartupSelectsAgentAccessWithoutDraftOrActivePermissions'`.

- **RED:** `dotnet test tests/DevAICleaner.Desktop.Tests/DevAICleaner.Desktop.Tests.csproj --no-restore --disable-build-servers --filter $startup` with the exact startup test over base product code → exit 1, 1 failed, 0 skipped. The assertion expected `AgentAccessTab`; the manual tab's automation ID was empty.
- **GREEN:** After exact candidate overlay and forced rebuild, `dotnet test tests/DevAICleaner.Desktop.Tests/DevAICleaner.Desktop.Tests.csproj --no-build --disable-build-servers --filter $startup` → exit 0, 1 passed, 0 skipped. The first incremental build after copying the overlay reused the older DLL because the source copy preserved an earlier timestamp; its test reproduced RED. The bounded recheck forced a rebuild, changed the test-bound Desktop DLL SHA-256 from `840b93be3f1ac84908dc5b93bdd48610926987835d8d9f6c26c54a76621c4b29` to `38e38e77cc7dd2a97118207a10bbe7de5c37408f2671701fc3c231e50d3b4cda`, and passed without changing either candidate file or the assertions.

## Gates or probes

Commands ran in scratch (with `TEMP` and `TMP` pointed to its unique parent for .NET gates), except read-only candidate inventory checks and explicit documentation lookups. CodeGraph was not initialized as instructed; the scratch checkout had no index. No interactive shared slot was used.

| Command | Observed result |
|---|---|
| `git -C D:/AgentWork/WorkTrees/DevAICleaner/C1 status --short --branch`; `git -C D:/AgentWork/WorkTrees/DevAICleaner/C1 rev-parse HEAD`; `Get-FileHash -Algorithm SHA256` on both inventory paths | Writer on `feat/closeout-c1` at `a42b7be81a38a188c69324ad6b4d46104528d4e9`, with expected tracked change and new Startup directory; source hashes matched. |
| `python -c "import os, tempfile; print(tempfile.mkdtemp(prefix='ingenium-', dir=os.environ['TMPDIR']))"` | Exit 0; created the unique scratch directory below. |
| `git clone --local --no-hardlinks --no-checkout -- D:/AgentWork/WorkTrees/DevAICleaner/C1 checkout`; `git -C checkout switch --detach a42b7be`; `git -C checkout rev-parse HEAD` | Exit 0 each; local independent checkout at exact base. |
| `git diff --no-index -- ./src/DevAICleaner.Desktop/MainWindow.xaml.cs D:/AgentWork/WorkTrees/DevAICleaner/C1/src/DevAICleaner.Desktop/MainWindow.xaml.cs` | Exit 1 (difference found): `SelectedIndex = 0` replaced with `SelectedItem = agentTab`; no other product delta. |
| `dotnet --version`; `dotnet nuget locals global-packages --list` | Exit 0 each; SDK `11.0.100`, offline packages in `C:/Users/Yaran/.nuget/packages`. The WPF tests ran on .NET `10.0.15`. |
| `dotnet restore DevAICleaner.slnx --source 'C:/Users/Yaran/.nuget/packages' --ignore-failed-sources -p:NuGetAudit=false` | Exit 0; nine projects restored, offline source only. |
| Startup test, base and candidate | RED/GREEN as above. |
| `dotnet build DevAICleaner.slnx --no-restore --disable-build-servers` | Exit 0, 0 warnings, 0 errors; incremental run reused Desktop output as noted above. |
| `dotnet build DevAICleaner.slnx --no-restore --disable-build-servers -t:Rebuild` | Exit 0, 0 warnings, 0 errors; nine projects rebuilt. |
| `dotnet test tests/DevAICleaner.Desktop.Tests/DevAICleaner.Desktop.Tests.csproj --no-build --disable-build-servers --filter 'FullyQualifiedName=DevAICleaner.Desktop.Tests.InspectionViewTests.UnshownViewHasStableControlsAndNoStartupScanOrSimulation\|FullyQualifiedName=DevAICleaner.Desktop.Tests.InspectionTests.StartsEmptyAndOnlyScansExplicitRootsInEitherMode'` | Exit 0, 2 passed, 0 skipped. |
| `dotnet test tests/DevAICleaner.AgentAccess.Tests/DevAICleaner.AgentAccess.Tests.csproj --no-build --disable-build-servers --filter $filter --logger 'console;verbosity=normal'` | Exit 0, 32 passed, 0 skipped. Explicit filter construction below. |
| `git ls-files --stage -- src/DevAICleaner.Desktop/MainWindow.xaml.cs`; `git -c core.safecrlf=false diff --check`; `git status --short --untracked-files=all`; `Get-FileHash -Algorithm SHA256` on both overlay paths | Exit 0; only the two expected paths differed from base, no tracked whitespace errors, and exact hashes were unchanged. |
| `Get-CimInstance Win32_Process` scoped to scratch build/test/product paths; Python `os.lstat` walk and `shutil.rmtree` on the owned path | No matching processes or reparse points; cleanup exit 0. |

AgentAccess filter:

```powershell
$names = @(
  'EnabledOnlyByExplicitLocalGesture',
  'WpfViewStartsOffWithoutReadingSettingsAndHasNoDefaultGrantOrActionButton',
  'LocalDenialOrExpiryCannotBeReused',
  'MissingWindowsIdentityNeverPostsPrompt',
  'IdentityMustStillBeCurrentAfterLocalAcceptance',
  'NoOperationBeforeReadyAndNoRetry',
  'SingleSessionAndNoAutomaticReopenAfterEof',
  'ProofIsNotARequestAndCannotBeConsumedTwice',
  'ApprovalFromARetiredPromptCannotAuthorizeANewChannel',
  'CloseDuringBindingDisposesLateScopeAndNeverCreatesEndpoint',
  'RetirementDoesNotWaitForAnOwnedReadOrRestoreLateState',
  'StaleQueuedReviewCannotRestorePrivateDetails',
  'RevocationWhileRequestValidationWaitsNeverPublishesCachedMetadata',
  'UnavailableSessionRestrictionsDoNotBindOrOpenAnything',
  'TerminalAttemptDropsQueuedPublicationBeforeOwnerTeardown',
  'ConsentExecutableUsesReadableLosslessInertText',
  'LocalChoicesAndOpaqueScopeAreTheOnlyInputsToTheScanner',
  'ReviewShowsExactlySubmittedPathsLocallyAndDiscardIsOneUse'
)
$filter = ($names.ForEach({'FullyQualifiedName=DevAICleaner.AgentAccess.Tests.AccessTests.'+$_}) -join '|')
```

**Independent test search:** `rg -l -i 'MainWindow|AgentAccessView|AgentAccessTab|SelectionChanged|InspectionView|AgentAccessService|AgentEndpoint|WindowsAgentEndpoint|PendingConsent|revoke|pairing|consent' tests -g '*.cs' -g '*.csproj'` on base and candidate (exit 0 both); checked class/method definitions under `tests/DevAICleaner.Desktop.Tests` and `tests/DevAICleaner.AgentAccess.Tests` to build the filters. Candidate matches not run as test modules: AgentAccess `EndToEndTests.cs` (native/SDK path includes a filesystem scan); MCP `PipeTests.cs` and `ProcessSmokeTests.cs` (unchanged transport/client modules beyond this startup probe). AgentAccess `Fixtures.cs` supported the tests and `Program.cs` is a helper entry point, not a test module. Cases outside the explicit filters in Desktop `InspectionTests.cs` and AgentAccess `CorrectionTests.cs`, `PairingTests.cs`, `RetirementTests.cs`, and `InspectionTests.cs` were not run. No full-suite run.

**Docs checked:** Context7 resolved Microsoft Learn WPF (`/websites/learn_microsoft_en-us_dotnet_desktop_wpf`) and returned current [dispatcher/thread-affinity](https://learn.microsoft.com/en-us/dotnet/desktop/wpf/advanced/threading-model) and [TabControl](https://learn.microsoft.com/en-us/dotnet/desktop/wpf/controls/tabcontrol) guidance; the index had no 10.0-specific snapshot. Cross-checked the official [.NET 10 Windows Desktop `Selector.SelectedItem` reference](https://learn.microsoft.com/en-us/dotnet/api/system.windows.controls.primitives.selector.selecteditem?view=windowsdesktop-10.0).

## Blockers and open questions

- None for C1. Owner acceptance remains: interactive Visual Studio F5 with `DevAICleaner.Desktop` as startup project, keyboard and high-contrast checks, and approval/rejection/revocation with an authorized real local client. Headless construction does not establish rendered layout, keyboard/focus behavior, or a full UI-to-real-client exchange.

## Worse than base

- None observed. The intended initial-tab change is covered by RED/GREEN; the manual startup and explicit-scan guards, disabled agent startup, rejection, accepted-session revocation and no-late-publication behavior passed the relevant probes.

## Scratch paths

- `D:/AgentWork/Temp/DevAICleaner/ingenium-5xno133t` (including `checkout` and its build/test outputs): removed after checking for processes and reparse points. No leftovers.

devaicleaner-u6-worker-DONE: V-C1 ok worse=0 a42b7be Startup tab and synthetic consent boundary verified; 35 focused cases passed.
