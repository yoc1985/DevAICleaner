# devaicleaner-u1-verifier — V-U1

## Result

`ok`: all assigned probes passed for the uncommitted `feat/u1-wpf-startup` candidate at `D:\AgentWork\WorkTrees\DevAICleaner\U1`, based on `3a251df`; the nine files in main matched the writer's copy byte for byte.

## Specs covered

- **Pass — solution, stack and SDK:** One WPF `WinExe` targeting `net10.0-windows` with C# `14.0`; no packages or project references. `global.json` selects `11.0.100`, `latestPatch`, and `allowPrerelease: false`; CLI selected `11.0.100`.
- **Pass — executable manifest:** Independently extracted PE manifest resource `#1`: `asInvoker`, `uiAccess=false`, `longPathAware=true`, `dpiAwareness=PerMonitorV2`.
- **Pass — inert startup (static):** `App.xaml` sets `StartupUri="MainWindow.xaml"`; `App` has no custom startup code. The window constructor calls only `InitializeComponent()` and the XAML displays an inert Spanish status message. No scanning, cleanup, MCP, or custom startup file operations.
- **Pass — reference-only docs:** No `docs/` diff against `3a251df` in either checkout; no `docs/` input copied into scratch or included in the solution.
- **Out of scope — F5 and observed launch:** No GUI or executable launch. Interactive acceptance remains with the orchestrator.

## Changes

- None to the candidate.

## RED / GREEN evidence

- RED not rerun: read-only verification of the authored candidate; no test projects found.
- GREEN: independent CLI gates below.

## Gates or probes

| Command | Observed result |
|---|---|
| `git rev-parse --short HEAD` in both checkouts; `git branch --show-current` in writer | Exit 0; both at `3a251df`; writer on `feat/u1-wpf-startup`. |
| PowerShell `Get-FileHash` over the report's nine paths in main, writer, and fresh scratch | Exit 0; 9/9 SHA-256 matches across all three, before build. Copied only those nine inputs. |
| `codegraph init -y <scratch>`; `codegraph sync -q <scratch>`; `codegraph explore 'App MainWindow InitializeComponent StartupUri test projects' --path <scratch>` | Exit 0 for each; two C# files indexed and both startup classes reviewed. Checked XAML/solution/configuration separately with `Get-Content`. No checkout index was changed. |
| `dotnet sln DevAICleaner.slnx list` | Exit 0; only `src\DevAICleaner.Desktop\DevAICleaner.Desktop.csproj`. |
| `dotnet restore DevAICleaner.slnx` | Exit 0; sole project restored with `RestoreSources` restricted to scratch for offline execution. |
| `dotnet build DevAICleaner.slnx --no-restore` | Exit 0; 0 warnings, 0 errors. |
| `dotnet --version` | `11.0.100`. |
| `dotnet msbuild src/DevAICleaner.Desktop/DevAICleaner.Desktop.csproj '-getProperty:OutputType,TargetFramework,UseWPF,LangVersion,ApplicationManifest,UseAppHost' '-getItem:PackageReference,ProjectReference,FrameworkReference'` | Exit 0; `WinExe`, `net10.0-windows`, `true`, `14.0`, `app.manifest`, `true`; no package or project references, only implicit .NET and WPF frameworks. |
| Windows SDK `10.0.26100.0\x64\mt.exe "-inputresource:<built exe>;#1" -out:built.manifest`; PowerShell XML namespace-aware `SelectSingleNode` and `GetAttribute` | Extraction succeeded; final assertion exit 0: `asInvoker,false,true,PerMonitorV2`. Two initial XPath assertions exited 1 in the verifier script (wrong namespace path first, then attribute retrieval); neither was a candidate failure. |
| `git diff --exit-code 3a251df -- docs` in both checkouts; `git ls-files --cached --others --exclude-standard -- docs` in main | Exit 0; no tracked docs changes, four baseline docs only in main. |
| `git ls-files --cached --others --exclude-standard` with case-insensitive `**/test*/**`, `**/*test*.csproj`, `**/*test*.cs` globs; `git grep --untracked -n -i -E 'Microsoft.NET.Test.Sdk\|IsTestProject\|xunit\|nunit\|mstest\|InitializeComponent\|StartupUri\|MainWindow' -- '*.csproj' '*.cs' '*.xaml'` in both checkouts | Exit 0; no test paths or framework markers; symbol hits only in startup sources. No test modules to run or omit. |

Documentation checked independently via Context7 resolution and queries: Microsoft Learn [desktop SDK properties](https://learn.microsoft.com/en-us/dotnet/core/project-sdk/msbuild-props-desktop), [WPF StartupUri](https://learn.microsoft.com/en-us/dotnet/desktop/wpf/windows/how-to-get-set-main-application-window), and [SDK/Visual Studio compatibility and down-level targeting](https://learn.microsoft.com/en-us/dotnet/core/porting/versioning-sdk-msbuild-vs).

## Blockers and open questions

- None. F5 remains with the orchestrator.

## Worse than base

- None observed. The baseline documentation was unchanged, the baseline has no app startup to regress, and the added startup path has no custom side effects in source.

## Scratch paths

- Removed `D:\AgentWork\Temp\DevAICleaner\ingenium-ytfq1p18` (including build outputs, extracted manifest and its local CodeGraph index). First cleanup command had a PowerShell parser typo and made no changes; corrected run exited 0 after checking process command lines/executable paths and inspecting the entire scratch tree for reparse points. Confirmed the directory no longer exists.

devaicleaner-u1-verifier-DONE: V-U1 ok worse=0 3a251df Uncommitted candidate passed all assigned probes; F5 pending orchestrator
