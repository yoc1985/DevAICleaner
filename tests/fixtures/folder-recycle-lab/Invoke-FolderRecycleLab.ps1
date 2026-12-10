#Requires -Version 5.1
[CmdletBinding(PositionalBinding = $false)]
param(
    [Parameter(Mandatory)][ValidateSet('Preflight','New','Seal','Before','Absent','Restored','Refused')]
    [string] $Phase,
    [ValidateSet('Guest','Control')][string] $Mode = 'Guest',
    [ValidatePattern('\A[0-9a-f]{32}\z')][string] $RunId
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
if ($env:OS -ne 'Windows_NT' -or ![Environment]::Is64BitProcess) { throw 'Use 64-bit Windows PowerShell.' }
if (($Phase -in 'Preflight','New') -eq $PSBoundParameters.ContainsKey('RunId')) {
    throw 'Omit RunId for Preflight/New; use the exact New output for other phases.'
}

function Get-AttributesOrMissing([string] $Path) {
    try { [IO.File]::GetAttributes($Path) }
    catch [IO.FileNotFoundException], [IO.DirectoryNotFoundException] { $null }
}

function Assert-Plain([string] $Path, [bool] $Directory) {
    $attributes = Get-AttributesOrMissing $Path
    if ($null -eq $attributes) { throw "Missing fixture path: $Path" }
    $unsafe = [IO.FileAttributes]'ReparsePoint, Offline, Device'
    if (($attributes -band $unsafe) -ne 0 -or
        [bool] ($attributes -band [IO.FileAttributes]::Directory) -ne $Directory) {
        throw "Expected an ordinary fixture $(if ($Directory) {'directory'} else {'file'}): $Path"
    }
}

function Assert-LocalParent([string] $Path, [bool] $MayBeMissing) {
    $root = [IO.Path]::GetPathRoot($Path)
    $drive = [IO.DriveInfo]::new($root)
    if (!$drive.IsReady -or $drive.DriveType -ne 'Fixed' -or $drive.DriveFormat -cne 'NTFS') {
        throw "Expected ready fixed NTFS: $root"
    }
    $dir = [IO.DirectoryInfo]::new($Path)
    if ($MayBeMissing -and $null -eq (Get-AttributesOrMissing $Path)) { $dir = $dir.Parent }
    $parents = [Collections.Generic.Stack[string]]::new()
    for (; $null -ne $dir; $dir = $dir.Parent) { $parents.Push($dir.FullName) }
    while ($parents.Count) { Assert-Plain $parents.Pop() $true }
}

function Get-VolumeName([string] $DriveRoot) {
    $mountvol = [IO.Path]::Combine([Environment]::SystemDirectory, 'mountvol.exe')
    $lines = & $mountvol $DriveRoot /L
    $name = ($lines -join "`n").Trim()
    if ($LASTEXITCODE -ne 0 -or $name -notmatch '\A\\\\\?\\Volume\{[0-9a-f-]{36}\}\\\z') {
        throw "Expected a mounted local volume, not an alias: $DriveRoot"
    }
    $name
}

function Assert-ExactAnchor([string] $Path) {
    # Look up the already validated anchor itself. Do not list its parent.
    try {
        $fs = New-Object -ComObject Scripting.FileSystemObject
        $name = $fs.GetFolder($Path).Name
    } catch { throw 'OBSERVATION_MISMATCH: exact fixture anchor spelling is unavailable.' }
    if (![string]::Equals($name, [IO.Path]::GetFileName($Path), [StringComparison]::Ordinal)) {
        throw 'OBSERVATION_MISMATCH: the fixture anchor has different spelling.'
    }
}

function Assert-ExactChildDirectory([string] $Parent, [string] $Name) {
    # Parents are already checked; the enumeration supplies the actual child name, not the prefix.
    $children = [IO.Directory]::EnumerateDirectories($Parent, $Name).GetEnumerator()
    try {
        if (!$children.MoveNext() -or
            ![string]::Equals([IO.Path]::GetFileName($children.Current), $Name, [StringComparison]::Ordinal) -or
            $children.MoveNext()) {
            throw "OBSERVATION_MISMATCH: no unique exact fixture directory named '$Name'."
        }
    } finally { $children.Dispose() }
    Assert-Plain "$Parent\$Name" $true
}

$systemVolume = [IO.Path]::GetPathRoot([Environment]::SystemDirectory)
if ($Mode -eq 'Guest') {
    # This path is a guardrail, not attestation of Sandbox or its redirection settings.
    if ($PSScriptRoot -ine 'C:\FolderRecycleInput' -or $systemVolume -ine 'C:\') {
        throw 'Guest kit must be run from C:\FolderRecycleInput inside the reviewed Windows Sandbox session.'
    }
    if ([Environment]::UserName -ine 'WDAGUtilityAccount') {
        throw 'Expected the default Windows Sandbox guest account. Do not use a host profile.'
    }
    $base = 'C:\FolderRecycleRuns'
    Assert-LocalParent $base $true
    $sdkHost = 'C:\FolderRecycleInput\sdk\dotnet.exe'
    foreach ($inputFile in $sdkHost, 'C:\FolderRecycleInput\sdk\sdk\11.0.100\dotnet.dll') {
        if (!(Test-Path -LiteralPath $inputFile -PathType Leaf)) { throw "Missing staged offline SDK input: $inputFile" }
    }
} else {
    $base = $env:TMPDIR
    if ($base -cnotmatch '\A[A-Za-z]:\\(?:[A-Za-z0-9_-]+(?:[ .][A-Za-z0-9_-]+)*\\){0,8}ingenium-[A-Za-z0-9_]{8}\z' -or
        $base -cne [IO.Path]::GetFullPath($base) -or [IO.Path]::GetPathRoot($base) -ieq $systemVolume) {
        throw 'Control requires a unique ingenium-* TMPDIR on ordinary off-system storage.'
    }
    Assert-LocalParent $base $false
    if ((Get-VolumeName ([IO.Path]::GetPathRoot($base))) -ieq (Get-VolumeName $systemVolume)) {
        throw 'Control requires a unique ingenium-* TMPDIR on ordinary off-system storage.'
    }
}

$baseMayBeCreated = $Mode -eq 'Guest' -and $Phase -in 'Preflight','New' -and $null -eq (Get-AttributesOrMissing $base)
if (!$baseMayBeCreated) { Assert-ExactAnchor $base }

if ($Phase -eq 'Preflight') {
    [pscustomobject] @{ Observation = 'PREFLIGHT_ONLY'; Mode = $Mode; FixtureParent = $base }
    return
}

function New-Directory([string] $Path) {
    if ($null -ne (Get-AttributesOrMissing $Path)) { throw "Fixture path already exists: $Path" }
    [void] [IO.Directory]::CreateDirectory($Path)
    Assert-Plain $Path $true
}

function Write-NewBytes([string] $Path, [byte[]] $Bytes) {
    $stream = [IO.File]::Open($Path, 'CreateNew', 'Write', 'None')
    try { $stream.Write($Bytes, 0, $Bytes.Length) }
    finally { $stream.Dispose() }
}

function Write-NewText([string] $Path, [string] $Text) {
    Write-NewBytes $Path ([Text.Encoding]::UTF8.GetBytes($Text))
}

function Read-BoundedText([string] $Path, [int] $Limit) {
    Assert-Plain $Path $false
    $stream = [IO.File]::Open($Path, 'Open', 'Read', 'Read')
    try {
        if ($stream.Length -gt $Limit) { throw "Fixture metadata cap exceeded: $Path" }
        $r = [IO.StreamReader]::new($stream, [Text.Encoding]::UTF8)
        try { $r.ReadToEnd() }
        finally { $r.Dispose() }
    } finally { $stream.Dispose() }
}

function Invoke-OfflineRestore([string] $WorkingDirectory) {
    $arguments = "restore Sample.csproj --configfile $run\NuGet.Config --disable-build-servers -noAutoResponse " +
        '-p:NuGetAudit=false -p:ImportDirectoryBuildProps=false -p:ImportDirectoryBuildTargets=false ' +
        '-p:ImportDirectoryPackagesProps=false'
    $start = [Diagnostics.ProcessStartInfo]::new($sdkHost, $arguments)
    $start.WorkingDirectory = $WorkingDirectory
    $start.UseShellExecute = $false
    $start.RedirectStandardOutput = $true
    $start.RedirectStandardError = $true
    $childEnv = $start.EnvironmentVariables
    $childEnv.Clear()
    $childEnv['SystemRoot'] = $env:SystemRoot
    $childEnv['PATH'] = "C:\FolderRecycleInput\sdk;$([Environment]::SystemDirectory)"
    foreach ($key in 'HOME','USERPROFILE','APPDATA','LOCALAPPDATA','DOTNET_CLI_HOME','ProgramData',
        'ALLUSERSPROFILE','NUGET_COMMON_APPLICATION_DATA','MSBuildUserExtensionsPath','ProgramFiles(x86)') {
        $childEnv[$key] = "$run\home"
    }
    foreach ($key in 'TMP','TEMP','TMPDIR','NUGET_SCRATCH','NUGET_HTTP_CACHE_PATH','NUGET_PLUGINS_CACHE_PATH') {
        $childEnv[$key] = "$run\tmp"
    }
    $childEnv['NUGET_PACKAGES'] = "$run\packages"
    $childEnv['DOTNET_ADD_GLOBAL_TOOLS_TO_PATH'] = 'false'
    $childEnv['DOTNET_GENERATE_ASPNET_CERTIFICATE'] = 'false'
    $childEnv['DOTNET_CLI_TELEMETRY_OPTOUT'] = '1'
    $childEnv['DOTNET_CLI_WORKLOAD_UPDATE_NOTIFY_DISABLE'] = 'true'
    $childEnv['MSBuildEnableWorkloadResolver'] = 'false'
    $process = [Diagnostics.Process]::Start($start)
    try {
        $output = $process.StandardOutput.ReadToEndAsync()
        $errors = $process.StandardError.ReadToEndAsync()
        if (!$process.WaitForExit(60000)) {
            $process.Kill()
            [void] $process.WaitForExit(5000)
            throw 'Offline SDK restore timed out; discard this guest.'
        }
        if ($process.ExitCode -ne 0) { throw "Offline SDK restore failed:`n$($output.Result)`n$($errors.Result)" }
    } finally { $process.Dispose() }
}

function New-ProjectFiles([string] $Path) {
    Write-NewText "$Path\Sample.csproj" '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>'
    Write-NewText "$Path\Library.cs" "public static class Library { public static int Value => 42; }`n"
}

function New-DisposableGitSeed {
    # Empty tree/HEAD and v2 index from New-DesktopAcceptanceFixture.ps1. No Git CLI, hooks, or real repo.
    foreach ($part in '.git','.git\objects','.git\refs','.git\refs\heads','.git\info',
        '.git\objects\info','.git\objects\pack','.git\objects\4b','.git\objects\ab') {
        New-Directory "$project\$part"
    }
    Write-NewBytes "$project\.git\objects\4b\825dc642cb6eb9a060e54bf8d69288fbee4904" (
        [Convert]::FromBase64String('eJwrKUpNVTBgAAAKLAIB'))
    Write-NewBytes "$project\.git\objects\ab\91a557fc651fe7c5cb039b438bd0c8bff4c460" (
        [Convert]::FromBase64String('eJyVjU0KwjAUBl3nFG8vyGt4DQmIdOXWM+TnCwaaVkKqPb6gXsDdLGaYuNZaOg1GH3oDSILVY4pGdAwGwXk2jFFCtsk4bW0OgDgW5bd+Xxtdy963BjrnL0zYfX3MOJXl6eeSLjTQkZlZxc+p459G3V4LEv089QbaJziK'))
    Write-NewBytes "$project\.git\index" ([Convert]::FromBase64String('RElSQwAAAAIAAAAAOdiQE57lNWx+9XIhbOvNJ6pB+d8='))
    Write-NewText "$project\.git\HEAD" "ref: refs/heads/main`n"
    Write-NewText "$project\.git\config" "[core]`nrepositoryformatversion = 0`nbare = false`n"
    Write-NewText "$project\.git\refs\heads\main" "ab91a557fc651fe7c5cb039b438bd0c8bff4c460`n"
}

if ($Phase -eq 'New') { $RunId = [guid]::NewGuid().ToString('N') }
if ($RunId -cnotmatch '\A[0-9a-f]{32}\z') { throw 'RunId must be 32 lowercase hexadecimal characters.' }
$runName = "lab-$RunId"
$run = "$base\$runName"
$project = "$run\project"
$target = "$project\obj"
$neighborProject = "$project\neighbor"
$neighbor = "$neighborProject\obj"
$source = "$project\Library.cs"
$owner = "$run\owner.txt"
$ownerText = "FolderRecycleLab/v1 $Mode $RunId"
$baseline = "$run\baseline.txt"

function New-Observation([string] $Observation, [string] $Digest) {
    [pscustomobject] @{
        Observation = $Observation; Mode = $Mode; RunId = $RunId; Root = $run; Project = $project
        Original = $target; Neighbor = $neighbor; Source = $source; BaselineSha256 = $Digest
    }
}

if ($Phase -eq 'New') {
    if ($baseMayBeCreated) {
        New-Directory $base
        Assert-ExactAnchor $base
    }
    New-Directory $run
    New-Directory $project
    New-Directory $neighborProject
    New-ProjectFiles $project
    New-ProjectFiles $neighborProject
    New-DisposableGitSeed
    if ($Mode -eq 'Guest') {
        foreach ($part in 'home','tmp','feed','packages') { New-Directory "$run\$part" }
        Write-NewText "$run\global.json" '{"sdk":{"version":"11.0.100","rollForward":"disable","allowPrerelease":false}}'
        Write-NewText "$run\NuGet.Config" '<configuration><packageSources><clear /><add key="Fixture" value="feed" /></packageSources><fallbackPackageFolders><clear /></fallbackPackageFolders></configuration>'
        foreach ($dir in $project, $neighborProject) { Invoke-OfflineRestore $dir }
        foreach ($obj in $target, $neighbor) {
            Assert-Plain $obj $true
            foreach ($name in 'project.assets.json','project.nuget.cache','Sample.csproj.nuget.dgspec.json',
                'Sample.csproj.nuget.g.props','Sample.csproj.nuget.g.targets') { Assert-Plain "$obj\$name" $false }
        }
    } else {
        New-Directory $target
        New-Directory "$target\nested"
        New-Directory "$target\empty"
        New-Directory $neighbor
        Write-NewBytes "$target\nested\marker.bin" ([byte[]] (0x46, 0, 0xff, 13, 10))
        Write-NewBytes "$neighbor\marker.bin" ([byte[]] (0x4e, 0, 0x80))
    }
    Write-NewText $owner $ownerText
    New-Observation 'FIXTURE_CREATED'
    return
}

Assert-ExactChildDirectory $base $runName
if ((Read-BoundedText $owner 256) -cne $ownerText) { throw 'Fixture owner marker does not match this run.' }
Assert-ExactChildDirectory $run 'project'

function Get-ProjectRecords {
    # Enumerate immediate children only. Bound depth, entry count and bytes. Never follow links.
    $state = @{ Entries = 0; Bytes = 0L }
    $lines = [Collections.Generic.List[string]]::new()
    $sha = [Security.Cryptography.SHA256]::Create()
    try { Add-DirectoryRecords $project '' 0 }
    finally { $sha.Dispose() }
    $lines.Sort([StringComparer]::Ordinal)
    $lines.ToArray()
}

function Add-DirectoryRecords([string] $Path, [string] $Prefix, [int] $Depth) {
    if ($Depth -gt 8) { throw 'Fixture depth cap exceeded.' }
    Assert-Plain $Path $true
    foreach ($entry in [IO.Directory]::EnumerateFileSystemEntries($Path)) {
        if ((++$state.Entries) -gt 96) { throw 'Fixture entry cap exceeded.' }
        $name = [IO.Path]::GetFileName($entry)
        if ($name -cnotmatch '\A[A-Za-z0-9._-]{1,80}\z' -or $name.EndsWith('.')) { throw 'Unexpected fixture entry name.' }
        $relative = "$Prefix$name"
        $attributes = [IO.File]::GetAttributes($entry)
        if ($attributes -band [IO.FileAttributes]::Directory) {
            $lines.Add("D|$relative")
            Add-DirectoryRecords $entry "$relative\" ($Depth + 1)
        } else {
            Assert-Plain $entry $false
            $stream = [IO.File]::Open($entry, 'Open', 'Read', 'Read')
            try {
                $length = $stream.Length
                $state.Bytes += $length
                if ($length -gt 262144 -or $state.Bytes -gt 2097152) { throw "Fixture file cap exceeded: $relative" }
                $hash = [BitConverter]::ToString($sha.ComputeHash($stream)).Replace('-', '')
                $lines.Add("F|$relative|$length|$hash")
            } finally { $stream.Dispose() }
        }
    }
}

function Join-Records([string[]] $Records) { [string]::Join("`n", $Records) }

function Test-RecordPrefix([string[]] $Records, [string] $Prefix) {
    foreach ($record in $Records) {
        if ($record.StartsWith($Prefix, [StringComparison]::Ordinal)) { return $true }
    }
    $false
}

function Get-TextDigest([string] $Text) {
    $sha = [Security.Cryptography.SHA256]::Create()
    try { [BitConverter]::ToString($sha.ComputeHash([Text.Encoding]::UTF8.GetBytes($Text))).Replace('-', '') }
    finally { $sha.Dispose() }
}

$actual = @(Get-ProjectRecords)
if ($Phase -eq 'Seal') {
    $records = [Collections.Generic.HashSet[string]]::new([string[]] $actual, [StringComparer]::Ordinal)
    if (!$records.Contains('D|obj') -or !$records.Contains('D|neighbor\obj') -or
        !(Test-RecordPrefix $actual 'F|obj\') -or !(Test-RecordPrefix $actual 'F|neighbor\obj\') -or
        !(Test-RecordPrefix $actual 'F|Library.cs|')) { throw 'Incomplete fixture: target, neighbor or source missing.' }
    if ($null -ne (Get-AttributesOrMissing $baseline)) { throw 'Baseline already exists; use a fresh run.' }
    $reference = Join-Records $actual
    Write-NewText $baseline $reference
    New-Observation 'BASELINE_SEALED' (Get-TextDigest $reference)
    return
}

$reference = Read-BoundedText $baseline 65536
$expected = if ($Phase -eq 'Absent') {
    ($reference -split "`n") | Where-Object {
        ![string]::Equals($_, 'D|obj', [StringComparison]::Ordinal) -and
        !$_.StartsWith('D|obj\', [StringComparison]::Ordinal) -and
        !$_.StartsWith('F|obj\', [StringComparison]::Ordinal)
    }
} else { $reference -split "`n" }
if (![string]::Equals((Join-Records $actual), (Join-Records $expected), [StringComparison]::Ordinal)) {
    throw "OBSERVATION_MISMATCH: $Phase; original tree, source or unchecked neighbor disagrees with the sealed baseline."
}
$label = @{ Before = 'BEFORE_MATCH'; Absent = 'ORIGINAL_ABSENT_ONLY'
    Restored = 'RESTORED_SHAPE_ONLY'; Refused = 'REFUSAL_SHAPE_ONLY' }
New-Observation $label[$Phase] (Get-TextDigest $reference)
