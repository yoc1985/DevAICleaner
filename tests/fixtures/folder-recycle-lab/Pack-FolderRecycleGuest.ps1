#Requires -Version 5.1
[CmdletBinding(PositionalBinding = $false)]
param([Parameter(Mandatory)][string] $SdkRoot)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$lab = Join-Path $PSScriptRoot 'Invoke-FolderRecycleLab.ps1'
# Reuse the kit's exclusive, plain, off-system NTFS scratch predicate. No guest operation here.
$scratch = (& $lab -Mode Control -Phase Preflight).FixtureParent
if (@([IO.Directory]::EnumerateFileSystemEntries($scratch)).Count -ne 0) { throw 'Pack requires a fresh, empty TMPDIR.' }
$repo = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..\..\..'))
if (($scratch + '\').StartsWith($repo + '\', [StringComparison]::OrdinalIgnoreCase)) { throw 'Pack TMPDIR must be outside the source tree.' }
$status = & git --no-optional-locks -C $repo status --porcelain --untracked-files=all
if ($LASTEXITCODE -ne 0 -or $status) { throw 'Pack requires a clean committed source tree.' }
$revision = & git --no-optional-locks -C $repo rev-parse HEAD
if ($LASTEXITCODE -ne 0 -or $revision -cnotmatch '\A[0-9a-f]{40}\z') { throw 'Cannot identify package source revision.' }
if ($SdkRoot -notmatch '\A[A-Za-z]:\\' -or [IO.Path]::GetFullPath($SdkRoot) -cne $SdkRoot) {
    throw 'Give the exact ordinary local SDK root (not a relative path or a network location).'
}
$sdkDrive = [IO.DriveInfo]::new([IO.Path]::GetPathRoot($SdkRoot))
if ($sdkDrive.DriveType -ne 'Fixed' -or !$sdkDrive.IsReady -or $sdkDrive.DriveFormat -cne 'NTFS') {
    throw 'Expected an SDK on ready fixed NTFS storage.'
}

function Assert-PlainItem([string] $Path) {
    $attr = [IO.File]::GetAttributes($Path)
    if ($attr -band [IO.FileAttributes]'ReparsePoint, Offline, Device') { throw "Unexpected packaging input: $Path" }
    $attr
}

for ($dir = [IO.DirectoryInfo]::new($SdkRoot); $null -ne $dir; $dir = $dir.Parent) {
    if (!((Assert-PlainItem $dir.FullName) -band [IO.FileAttributes]::Directory)) { throw 'Expected an ordinary SDK directory.' }
}

function Copy-Plain([string] $Source, [string] $Destination) {
    $attr = Assert-PlainItem $Source
    if ($attr -band [IO.FileAttributes]::Directory) {
        [void] [IO.Directory]::CreateDirectory($Destination)
        foreach ($child in [IO.Directory]::EnumerateFileSystemEntries($Source)) {
            Copy-Plain $child (Join-Path $Destination ([IO.Path]::GetFileName($child)))
        }
    } else {
        [void] [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($Destination))
        [IO.File]::Copy($Source, $Destination)
    }
}

$stage = Join-Path $scratch 'input'
$stageSdk = Join-Path $stage 'sdk'
$adapter = Join-Path $stage 'adapter'
$build = Join-Path $scratch 'driver-build'
$outputs = Join-Path $scratch 'artifacts'
$homeDir = Join-Path $scratch 'cli-home'
$tmp = Join-Path $scratch 'build-tmp'
foreach ($dir in $homeDir,$tmp) { [void] [IO.Directory]::CreateDirectory($dir) }
# Copy only the pinned SDK cohort from a trusted local Microsoft distribution. No home or repo is mounted.
foreach ($part in 'dotnet.exe','LICENSE.txt','ThirdPartyNotices.txt','host\fxr\11.0.0','sdk\11.0.100',
    'shared\Microsoft.NETCore.App\10.0.15','shared\Microsoft.NETCore.App\11.0.0',
    'packs\Microsoft.NETCore.App.Ref\10.0.15','packs\Microsoft.WindowsDesktop.App.Ref\10.0.15',
    'packs\Microsoft.AspNetCore.App.Ref\10.0.15') {
    Copy-Plain (Join-Path $SdkRoot $part) (Join-Path $stageSdk $part)
}
$dotnet = Join-Path $stageSdk 'dotnet.exe'
$nuget = Join-Path $scratch 'NuGet.Config'
$pin = Join-Path $scratch 'global.json'
[IO.File]::WriteAllText($nuget, '<configuration><packageSources><clear /></packageSources><fallbackPackageFolders><clear /></fallbackPackageFolders></configuration>')
[IO.File]::WriteAllText($pin, '{"sdk":{"version":"11.0.100","rollForward":"disable","allowPrerelease":false}}')

function Invoke-PinnedDotnet([string[]] $Parts) {
    # This quoting is for Windows PowerShell 5.1 and Windows native argument parsing.
    # The arguments are fixed switches and validated paths (no quotes or trailing separators).
    $quoted = ($Parts | ForEach-Object { '"' + $_ + '"' }) -join ' '
    $start = [Diagnostics.ProcessStartInfo]::new($dotnet, $quoted)
    $start.WorkingDirectory = $scratch
    $start.UseShellExecute = $false
    $child = $start.EnvironmentVariables
    $child.Clear()
    $child['SystemRoot'] = [IO.Path]::GetDirectoryName([Environment]::SystemDirectory)
    $child['PATH'] = "$stageSdk;$([Environment]::SystemDirectory)"
    foreach ($key in 'HOME','USERPROFILE','APPDATA','LOCALAPPDATA','DOTNET_CLI_HOME','ProgramData',
        'ALLUSERSPROFILE','NUGET_COMMON_APPLICATION_DATA','MSBuildUserExtensionsPath','ProgramFiles(x86)') {
        $child[$key] = $homeDir
    }
    foreach ($key in 'TMP','TEMP','TMPDIR','NUGET_SCRATCH','NUGET_HTTP_CACHE_PATH','NUGET_PLUGINS_CACHE_PATH') { $child[$key] = $tmp }
    $child['NUGET_PACKAGES'] = Join-Path $scratch 'packages'
    $child['DOTNET_ADD_GLOBAL_TOOLS_TO_PATH'] = 'false'
    $child['DOTNET_GENERATE_ASPNET_CERTIFICATE'] = 'false'
    $child['DOTNET_CLI_TELEMETRY_OPTOUT'] = '1'
    $child['DOTNET_CLI_WORKLOAD_UPDATE_NOTIFY_DISABLE'] = 'true'
    $child['DOTNET_SDK_VULNERABILITY_CHECK_DISABLE'] = 'true'
    $child['MSBuildEnableWorkloadResolver'] = 'false'
    $process = [Diagnostics.Process]::Start($start)
    try {
        $process.WaitForExit()
        if ($process.ExitCode -ne 0) { throw "Offline dotnet $($Parts[0]) failed ($($process.ExitCode)); stage is incomplete." }
    } finally { $process.Dispose() }
}

$project = Join-Path $repo 'tests\DevAICleaner.Scan.Tests\DevAICleaner.Scan.Tests.csproj'
$common = @('--artifacts-path', $outputs, '--disable-build-servers', '-noAutoResponse',
    '-p:Configuration=Release', '-p:FolderRecycleGuestDriver=true', '-p:NuGetAudit=false',
    '-p:DebugType=none', '-p:DebugSymbols=false',
    '-p:ImportDirectoryBuildProps=false', '-p:ImportDirectoryBuildTargets=false', '-p:ImportDirectoryPackagesProps=false')
Invoke-PinnedDotnet (@('restore', $project, '--configfile', $nuget) + $common)
Invoke-PinnedDotnet (@('build', $project, '--no-restore', '--output', $build) + $common)

Copy-Plain $lab (Join-Path $stage 'Invoke-FolderRecycleLab.ps1')
foreach ($file in 'DevAICleaner.Scan.Tests.dll','DevAICleaner.Scan.Tests.deps.json','DevAICleaner.Scan.Tests.runtimeconfig.json',
    'DevAICleaner.Windows.dll','DevAICleaner.Core.dll') {
    Copy-Plain (Join-Path $build $file) (Join-Path $adapter $file)
}
[xml] $wsb = [IO.File]::ReadAllText((Join-Path $PSScriptRoot 'FolderRecycleLab.wsb'))
$wsb.SelectSingleNode('/Configuration/MappedFolders/MappedFolder/HostFolder').InnerText = [string] $stage
$wsb.Save((Join-Path $scratch 'FolderRecycleLab.wsb'))

# Manifest records every file in the exact staged tree. Keep it and the launcher outside the mount.
$files = [string[]] [IO.Directory]::GetFiles($stage, '*', [IO.SearchOption]::AllDirectories)
[Array]::Sort($files, [StringComparer]::Ordinal)
$manifest = foreach ($file in $files) {
    $relative = $file.Substring($stage.Length + 1).Replace('\','/')
    "$((Get-FileHash -Algorithm SHA256 -LiteralPath $file).Hash)  $relative"
}
$hashList = Join-Path $scratch 'stage.sha256'
[IO.File]::WriteAllLines($hashList, [string[]] (@("SourceRevision: $revision") + $manifest))
[pscustomobject] @{ SourceRevision = $revision; Stage = $stage; Files = $files.Length; Manifest = $hashList
    ManifestSha256 = (Get-FileHash -Algorithm SHA256 -LiteralPath $hashList).Hash; SandboxConfig = (Join-Path $scratch 'FolderRecycleLab.wsb') }
