#Requires -Version 7.0
param(
    [Parameter(Mandatory)][string]$ScratchParent,
    [switch]$SkipRebuild, # Negative control: the same verification must still fail.
    [switch]$WholeTree # Check a fresh exact install tree, not the ambiguous seeded tree below.
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

if (!$IsWindows -or $ScratchParent -notmatch '^[A-Za-z]:[\\/]') {
    throw 'Supply an absolute Windows scratch parent on a non-system drive.'
}
$parent = Get-Item -LiteralPath ([IO.Path]::GetFullPath($ScratchParent)) -Force
if (!$parent.PSIsContainer -or $parent.Root.Name.Substring(0, 2) -eq $env:SystemDrive -or
    [IO.DriveInfo]::new($parent.Root.Name).DriveType -ne [IO.DriveType]::Fixed) {
    throw 'Scratch must be an existing directory on a fixed, non-system drive.'
}
for ($dir = $parent; $null -ne $dir; $dir = $dir.Parent) {
    if ($dir.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw 'Linked scratch is not supported.' }
}
$fixture = Join-Path $parent.FullName ('npm-leaf-' + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $fixture | Out-Null
Write-Host "Fixture: $fixture"
$project = Join-Path $fixture 'project'
$package = Join-Path $fixture 'owned-package'
$homePath = Join-Path $fixture 'home'
New-Item -ItemType Directory -Path $project, $package, $homePath | Out-Null
$userConfig = Join-Path $homePath 'user.npmrc'
$globalConfig = Join-Path $homePath 'global.npmrc'
Set-Content -LiteralPath $userConfig, $globalConfig -Value '# synthetic npm config' -Encoding utf8

$node = (Get-Command node.exe -CommandType Application | Select-Object -First 1).Source
$npm = Join-Path (Split-Path -Parent $node) 'node_modules/npm/bin/npm-cli.js'

function Invoke-Node([string]$Directory, [string[]]$Arguments) {
    $start = [Diagnostics.ProcessStartInfo]::new($node)
    $start.UseShellExecute = $false
    $start.WorkingDirectory = $Directory
    $start.RedirectStandardOutput = $true
    $start.Environment.Clear()
    $start.Environment['SystemRoot'] = $env:SystemRoot
    foreach ($name in 'HOME', 'USERPROFILE', 'APPDATA', 'LOCALAPPDATA', 'TEMP', 'TMP') {
        $start.Environment[$name] = $homePath
    }
    foreach ($argument in $Arguments) { $start.ArgumentList.Add($argument) }
    $process = [Diagnostics.Process]::Start($start)
    try {
        $output = $process.StandardOutput.ReadToEndAsync()
        if (!$process.WaitForExit(60000)) {
            $process.Kill($true)
            throw 'Isolated Node child timed out.'
        }
        if ($process.ExitCode -ne 0) { throw "Node child exited $($process.ExitCode): $($Arguments -join ' ')" }
        return $output.GetAwaiter().GetResult().Trim()
    } finally {
        $process.Dispose()
    }
}

$npmOptions = @('--offline', '--ignore-scripts', '--no-audit', '--no-fund', '--no-workspaces',
    '--no-update-notifier', '--registry=https://registry.invalid/', "--userconfig=$userConfig",
    "--globalconfig=$globalConfig", "--cache=$(Join-Path $fixture 'cache')")
function Invoke-Npm([string]$Directory, [string[]]$Arguments) {
    Invoke-Node $Directory (@($npm) + $npmOptions + $Arguments)
}

$name = 'dg5-owned'
$archiveName = "$name-1.0.0.tgz"
Set-Content -LiteralPath "$package/package.json" -Encoding utf8 -Value '{"name":"dg5-owned","version":"1.0.0"}'
Set-Content -LiteralPath "$package/payload.txt" -Encoding utf8 -Value 'Synthetic npm payload'
Set-Content -LiteralPath "$project/package.json" -Encoding utf8 `
    -Value '{"name":"dg5-root","version":"1.0.0","private":true,"dependencies":{"dg5-owned":"file:dg5-owned-1.0.0.tgz"}}'
Set-Content -LiteralPath "$project/.npmrc" -Encoding utf8 -Value '# project config sentinel'
Set-Content -LiteralPath "$project/keep.data" -Encoding utf8 -Value 'Unclassified root sentinel'

$nodeVersion = Invoke-Node $project @('--version')
if ($nodeVersion -cne 'v24.15.0') { throw "Expected Node v24.15.0, got $nodeVersion." }
$npmVersion = Invoke-Npm $project @('--version')
if ($npmVersion -cne '11.12.1') { throw "Expected npm 11.12.1, got $npmVersion." }
Write-Host "Node $nodeVersion / npm $npmVersion"
Write-Host (Invoke-Npm $package @('pack', "--pack-destination=$project"))
$archive = Get-Item -LiteralPath "$project/$archiveName"
$archive.IsReadOnly = $true
$integrity = 'sha512-' + [Convert]::ToBase64String([Security.Cryptography.SHA512]::HashData(
    [IO.File]::ReadAllBytes($archive.FullName)))

$tree = Join-Path $project 'node_modules'
$installed = Join-Path $tree $name
$hidden = Join-Path $tree '.package-lock.json'
$sibling = Join-Path $tree 'keep.data'
if ($WholeTree) {
    Write-Host (Invoke-Npm $project @('install'))
    $files = @('.package-lock.json', "$name/package.json", "$name/payload.txt")
    function Read-CleanTree([string]$Root) {
        $entries = @(Get-ChildItem -LiteralPath $Root -Force | Sort-Object Name)
        if (($entries.Name -join ',') -cne ".package-lock.json,$name" -or $entries[0].PSIsContainer -or
            !$entries[1].PSIsContainer -or @($entries | Where-Object { $_.Attributes -band [IO.FileAttributes]::ReparsePoint }).Count) {
            throw 'Unexpected root tree entries.'
        }
        $payloads = @(Get-ChildItem -LiteralPath "$Root/$name" -Force | Sort-Object Name)
        if (($payloads.Name -join ',') -cne 'package.json,payload.txt' -or @($payloads | Where-Object {
            $_.PSIsContainer -or ($_.Attributes -band [IO.FileAttributes]::ReparsePoint)
        }).Count) { throw 'Unexpected installed package entries.' }
        return ($files | ForEach-Object { "$_=$((Get-FileHash -LiteralPath "$Root/$_" -Algorithm SHA256).Hash)" }) -join ';'
    }
    $stable = @("$project/package.json", "$project/package-lock.json", "$project/.npmrc", "$project/keep.data", $archive.FullName)
    $outside = @(Get-FileHash -LiteralPath $stable -Algorithm SHA256).Hash -join ';'
    $expected = Read-CleanTree $tree
    foreach ($file in 'package.json', 'payload.txt') {
        if ((Get-FileHash -LiteralPath "$installed/$file").Hash -cne (Get-FileHash -LiteralPath "$package/$file").Hash) {
            throw "Installed bytes differ from the owned tarball source: $file"
        }
    }
    $saved = Join-Path $fixture 'saved-node_modules'
    [IO.Directory]::Move($tree, $saved)
    if (Test-Path -LiteralPath $tree) { throw 'The exact tree is not absent.' }
    if (!$SkipRebuild) { Write-Host (Invoke-Npm $project @('ci')) }
    if (!(Test-Path -LiteralPath $tree -PathType Container)) { throw 'The exact tree was not regenerated.' }
    if ((Read-CleanTree $tree) -cne $expected -or (Read-CleanTree $saved) -cne $expected -or
        (@(Get-FileHash -LiteralPath $stable -Algorithm SHA256).Hash -join ';') -cne $outside) {
        throw 'Regenerated tree, saved tree, or preserved files differ.'
    }
    Write-Host 'PASS: full owned node_modules tree restored with identical paths and bytes; project and lockfile unchanged.'
    return
}
# Seed from the complete fixture, including this unknown peer, not from a different tree.
New-Item -ItemType Directory -Path $tree | Out-Null
Set-Content -LiteralPath $sibling -Encoding utf8 -Value 'Unclassified install-tree sentinel'
$siblingHandle = [IO.File]::Open($sibling, 'Open', 'Read', 'Read')
try {
    Write-Host (Invoke-Npm $project @('install'))
} finally {
    $siblingHandle.Dispose()
}
$treePeers = @("$installed/package.json", "$installed/payload.txt", $sibling)
$peers = @("$project/package.json", "$project/package-lock.json", "$project/.npmrc", "$project/keep.data",
    $archive.FullName, $userConfig, $globalConfig) + $treePeers
function Get-Digest([string]$Path) { (Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash }
function Assert-Peers {
    foreach ($path in $peers) {
        if ((Get-Digest $path) -cne $before[$path]) { throw "Peer bytes changed: $path" }
    }
}
function Read-Mapping([string]$Stage) {
    if (!(Test-Path -LiteralPath $hidden -PathType Leaf)) { throw "$Stage hidden lockfile is missing: $hidden" }
    if ((Get-Item -LiteralPath $hidden -Force).Attributes -band [IO.FileAttributes]::ReparsePoint) {
        throw "$Stage hidden lockfile is linked."
    }
    $entries = (Get-ChildItem -LiteralPath $tree -Force | Sort-Object Name).Name -join ','
    $files = (Get-ChildItem -LiteralPath $installed -Force | Sort-Object Name).Name -join ','
    if ($entries -cne ".package-lock.json,$name,keep.data" -or $files -cne 'package.json,payload.txt') {
        throw "$Stage installed tree has unexpected entries."
    }
    $lock = Get-Content -LiteralPath $hidden -Raw | ConvertFrom-Json -AsHashtable
    $rootLock = Get-Content -LiteralPath "$project/package-lock.json" -Raw | ConvertFrom-Json -AsHashtable
    $location = "node_modules/$name"
    $entry = $lock.packages[$location]
    $unknown = $lock.packages['node_modules/keep.data'] | ConvertTo-Json -Compress
    if ($lock.name -cne 'dg5-root' -or $lock.version -cne '1.0.0' -or $lock.lockfileVersion -ne 3 -or
        $lock.packages.Count -ne 2 -or $unknown -cne '{"extraneous":true}' -or $null -eq $entry -or
        $entry.version -cne '1.0.0' -or $entry.resolved -cne "file:$archiveName" -or
        $entry.integrity -cne $integrity -or $entry.Contains('link') -or
        $rootLock.packages[''].dependencies[$name] -cne "file:$archiveName" -or
        ($rootLock.packages[$location] | ConvertTo-Json -Compress) -cne ($entry | ConvertTo-Json -Compress)) {
        throw "$Stage hidden lockfile does not describe the exact local tarball install and extraneous peer."
    }
    foreach ($file in 'package.json', 'payload.txt') {
        if ((Get-Digest "$installed/$file") -cne (Get-Digest "$package/$file")) {
            throw "$Stage installed payload differs from the owned package: $file"
        }
    }
    return ($lock.packages | ConvertTo-Json -Compress -Depth 10)
}

$before = @{}
foreach ($path in $peers) { $before[$path] = Get-Digest $path }
$seed = Read-Mapping 'Seed'
Write-Host "Seed mapping: $seed"
$held = @()
try {
    # Keep installed files open for read only, denying writes/deletes during reification.
    foreach ($path in $treePeers) { $held += [IO.File]::Open($path, 'Open', 'Read', 'Read') }
    Remove-Item -LiteralPath $hidden
    if (Test-Path -LiteralPath $hidden) { throw 'The seed hidden lockfile is not absent.' }
    Assert-Peers
    Write-Host "Absent: $hidden; peer hashes intact."
    if (!$SkipRebuild) { Write-Host (Invoke-Npm $project @('install')) }
    if ((Read-Mapping 'Rebuilt') -cne $seed) { throw 'The rebuilt mapping differs from the seed.' }
    Assert-Peers
} finally {
    foreach ($handle in $held) { $handle.Dispose() }
}
Write-Host 'PASS: hidden lockfile restored with the same install mapping and unchanged peers.'
