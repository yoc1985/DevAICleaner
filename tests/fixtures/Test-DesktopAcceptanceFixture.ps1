#Requires -Version 5.1
[CmdletBinding()]
param([Parameter(Mandatory)][string] $ScratchParent)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$generator = "$PSScriptRoot\New-DesktopAcceptanceFixture.ps1"
if (!(Test-Path -LiteralPath $generator -PathType Leaf)) { throw "Generator is missing: $generator" }
if ($PSVersionTable.PSEdition -ne 'Desktop' -or ![Environment]::Is64BitProcess) {
    throw 'Run this test in 64-bit Windows PowerShell 5.1.'
}

function Assert($Condition, [string] $Message) {
    if (!$Condition) { throw $Message }
}

# Load only the generator's top-level function declarations, not its entrypoint. In particular,
# scratch admission cannot run the generator or select the stock temp directory.
$tokens = $errors = $null
$ast = [System.Management.Automation.Language.Parser]::ParseFile($generator, [ref] $tokens, [ref] $errors)
Assert (!$errors) "Cannot parse generator: $errors"
foreach ($statement in $ast.EndBlock.Statements) {
    if ($statement -is [System.Management.Automation.Language.FunctionDefinitionAst]) {
        . ([scriptblock]::Create($statement.Extent.Text))
    }
}

function New-TestJunction($Parent, [string] $Name, [string] $Target, [string] $Volume) {
    # Create and retain the new directory, then set the mount-point data on that same handle.
    # The substitute name is volume-GUID based; no drive substitution is needed for this test.
    $handle = Open-FixtureChild $Parent $Name 'Creating folder' -WritableTestDirectory
    try {
        $substitute = [Text.Encoding]::Unicode.GetBytes(('\??\' + $Volume.Substring(4) + $Target.Substring(3)))
        $print = [Text.Encoding]::Unicode.GetBytes($Target)
        $printOffset = $substitute.Length + 2
        $buffer = [byte[]]::new(16 + $printOffset + $print.Length + 2)
        [BitConverter]::GetBytes([uint32] 2684354563).CopyTo($buffer, 0) # IO_REPARSE_TAG_MOUNT_POINT
        [BitConverter]::GetBytes([uint16] ($buffer.Length - 8)).CopyTo($buffer, 4)
        [BitConverter]::GetBytes([uint16] $substitute.Length).CopyTo($buffer, 10)
        [BitConverter]::GetBytes([uint16] $printOffset).CopyTo($buffer, 12)
        [BitConverter]::GetBytes([uint16] $print.Length).CopyTo($buffer, 14)
        $substitute.CopyTo($buffer, 16)
        $print.CopyTo($buffer, 16 + $printOffset)
        [uint32] $returned = 0
        Assert ($native::DeviceIoControl($handle, 0x900A4, $buffer, $buffer.Length, [IntPtr]::Zero, 0,
            [ref] $returned, [IntPtr]::Zero)) 'Could not materialize the synthetic junction.'
    } finally { $handle.Dispose() }
}

function New-CaseSensitiveTestAncestor($Parent, [string] $Name) {
    $handle = Open-FixtureChild $Parent $Name 'Creating folder' -WritableTestDirectory
    $pins.Add($handle)
    $marshal = [Runtime.InteropServices.Marshal]
    $status = $marshal::AllocHGlobal(16)
    try {
        [uint32] $flags = 1 # FILE_CS_FLAG_CASE_SENSITIVE_DIR
        $result = $native::NtSetInformationFile($handle, $status, [ref] $flags, 4, 71)
        Assert ($result -eq 0) "Could not materialize the case-sensitive scratch directory (NTSTATUS 0x$($result.ToString('X8')))."
    } finally { $marshal::FreeHGlobal($status) }
    $handle
}

function Assert-Collision([scriptblock] $Create) {
    $failure = $null
    try { $null = & $Create } catch { $failure = $_ }
    Assert ($failure -and $failure.Exception.Message -match 'collided with an existing entry') "Expected exclusive create collision; got: $failure"
}

function Assert-Refused([string] $Developer, [string] $TestTemp, [string] $Reason) {
    $tempCount = @([IO.Directory]::EnumerateFileSystemEntries($temp)).Count
    $devCount = @([IO.Directory]::EnumerateFileSystemEntries($development)).Count
    $failure = $null
    try { $null = & $generator -DeveloperParent $Developer -TestOnlyTempParent $TestTemp }
    catch { $failure = $_ }
    Assert ($failure -and $failure.Exception.Message -match $Reason) "Expected refusal '$Reason' for '$Developer'; got: $failure"
    Assert (@([IO.Directory]::EnumerateFileSystemEntries($temp)).Count -eq $tempCount) 'A rejected call polluted the temp parent.'
    Assert (@([IO.Directory]::EnumerateFileSystemEntries($development)).Count -eq $devCount) 'A rejected call polluted the developer parent.'
}

$pointer = [IntPtr]
$safeHandle = [Microsoft.Win32.SafeHandles.SafeFileHandle]
$u32ref = [uint32].MakeByRefType()
$native = New-FixtureInterop @{
    DeviceIoControl = @('kernel32.dll', [int], $safeHandle, [uint32], [byte[]], [uint32], $pointer, [uint32], $u32ref, $pointer)
    NtSetInformationFile = @('ntdll.dll', [int], $safeHandle, $pointer, $u32ref, [uint32], [int])
}
$protection = Get-FixtureProtection
$system = $protection.Windows.Substring(0, 3)
$scratchBase = $env:TMPDIR
Assert-FixturePath $scratchBase
Assert-FixturePath $ScratchParent
$split = $ScratchParent.LastIndexOf('\')
Assert ($ScratchParent.Substring(0, $split) -ceq $scratchBase -and
    $ScratchParent.Substring($split + 1) -cmatch '^ingenium-.+$') 'Use a fresh off-system ingenium-* directory directly under TMPDIR.'
$volume = Get-FixtureVolume $ScratchParent.Substring(0, 3)
Assert ($volume -ine (Get-FixtureVolume $system)) 'Scratch must be off the system volume.'
Assert-OutsideProtected $ScratchParent $false $volume
$pins = [Collections.Generic.List[Microsoft.Win32.SafeHandles.SafeFileHandle]]::new()
$envTemp, $envTmp, $envTmpdir = $env:TEMP, $env:TMP, $env:TMPDIR
try {
    $scratch = Open-FixtureParent $ScratchParent $volume $false
    $testName = "fixture-test-$([guid]::NewGuid().ToString('N'))"
    $testHandle = New-FixtureDirectory $scratch.Handle $testName
    $test = "$($scratch.Path)\$testName"
    Write-Host "Scratch retained: $test"
    $temp = "$test\temp-test"
    $development = "$test\development"
    $redirected = "$test\redirected-temp"
    $tempHandle = New-FixtureDirectory $testHandle 'temp-test'
    $devHandle = New-FixtureDirectory $testHandle 'development'
    $redirectedHandle = New-FixtureDirectory $testHandle 'redirected-temp'
    $before = [datetime]::UtcNow
    $seeds = @(
        @{ Path = $temp; Handle = $tempHandle }
        @{ Path = $development; Handle = $devHandle }
        @{ Path = $redirected; Handle = $redirectedHandle }
    )
    foreach ($seed in $seeds) {
        Write-NewFixtureBytes $seed.Handle 'existing.tmp' ([Text.Encoding]::UTF8.GetBytes("caller bytes in $($seed.Path)"))
    }
    Assert-Collision { New-FixtureDirectory $scratch.Handle $testName }
    Assert-Collision { Write-NewFixtureBytes $tempHandle 'existing.tmp' ([byte[]] @(0)) }

    $env:TEMP = $env:TMP = $redirected
    Assert-Refused '.' $temp 'ordinary absolute'
    Assert-Refused ([IO.Path]::GetPathRoot($development)) $temp 'ordinary absolute'
    Assert-Refused "\\?\$development" $temp 'ordinary absolute'
    Assert-Refused "\\localhost\C$\unavailable" $temp 'ordinary absolute'
    Assert-Refused "$development\..\development" $temp 'ambiguous'
    Assert-Refused "$development\." $temp 'ambiguous'
    Assert-Refused "${development}:stream" $temp 'ambiguous'
    Assert-Refused "$development\DEVELO~1" $temp 'ambiguous'
    Assert-Refused "$test\Development" $temp 'non-canonical'
    Assert-Refused "$development\missing" $temp 'Opening folder'
    Assert-Refused $temp $temp 'separate'
    Assert-Refused $test $temp 'separate'
    Assert-Refused $development $system 'ordinary absolute'
    Assert-Refused $development "${system}dac-test-no-staging-here" 'off the system volume'
    Assert-Refused ([Environment]::GetFolderPath('Windows')) $temp 'protected'
    Assert-Refused "$test\config" $temp 'protected'
    Assert-Refused "$test\dac-dev-0123456789abcdef0123456789abcdef" $temp 'existing fixture'
    $gitLike = New-FixtureDirectory $testHandle 'git-like'
    Write-NewFixtureBytes $gitLike '.git' ([Text.Encoding]::UTF8.GetBytes('synthetic marker; not a gitdir'))
    $null = New-FixtureDirectory $gitLike 'nested'
    Assert-Refused "$test\git-like\nested" $temp 'Git checkout'
    Assert (@([IO.Directory]::EnumerateFileSystemEntries("$test\git-like\nested")).Count -eq 0) 'A .git ancestor admitted a developer fixture.'

    $aliasTarget = New-FixtureDirectory $testHandle 'alias-target'
    $null = New-FixtureDirectory $aliasTarget 'ingenium-alias-probe'
    $junction = "$test\junction"
    New-TestJunction $testHandle 'junction' "$test\alias-target" $volume
    Assert ([IO.File]::GetAttributes($junction) -band [IO.FileAttributes]::ReparsePoint) 'The junction case was not materialized.'
    Assert ([IO.Directory]::Exists("$junction\ingenium-alias-probe")) 'The junction did not resolve to the owned target.'
    Assert-Refused $junction $temp 'ordinary directory|Opening folder'
    $failure = $null
    try {
        $env:TMPDIR = $junction
        & $PSCommandPath -ScratchParent "$junction\ingenium-alias-probe"
    } catch { $failure = $_ }
    finally { $env:TMPDIR = $envTmpdir }
    Assert ($failure -and $failure.Exception.Message -match "(Not an ordinary directory: .*\\junction|Opening folder 'junction')") `
        "Expected native scratch alias refusal; got: $failure"
    Assert (@([IO.Directory]::EnumerateFileSystemEntries("$test\alias-target\ingenium-alias-probe")).Count -eq 0) `
        'The standalone harness wrote through the scratch alias.'
    Write-Host 'Native scratch junction refusal left the backing directory empty.'

    $obj = New-FixtureDirectory $testHandle 'obj'
    $null = New-FixtureDirectory $obj 'nested'
    $bare = New-FixtureDirectory $testHandle 'bare-like'
    Write-NewFixtureBytes $bare 'HEAD' ([Text.Encoding]::UTF8.GetBytes('synthetic HEAD'))
    $null = New-FixtureDirectory $bare 'objects'
    $null = New-FixtureDirectory $bare 'refs'
    $null = New-FixtureDirectory $bare 'nested'
    $admin = New-FixtureDirectory $testHandle 'admin-like'
    Write-NewFixtureBytes $admin 'packed-refs' ([Text.Encoding]::UTF8.GetBytes('synthetic marker'))
    $null = New-FixtureDirectory $admin 'nested'
    $negativeFailures = @(
        foreach ($negative in @(
            @{ Child = 'obj'; Reason = 'obj.*ancestor' }
            @{ Child = 'bare-like'; Reason = 'visible Git layout' }
            @{ Child = 'admin-like'; Reason = 'visible Git layout' }
        )) {
            $candidate = "$test\$($negative.Child)\nested"
            try { Assert-Refused $candidate $temp $negative.Reason } catch { $_.Exception.Message }
            if (@([IO.Directory]::EnumerateFileSystemEntries($candidate)).Count -ne 0) {
                "A refused developer path was populated: '$candidate'."
            }
        }
    )
    Assert ($negativeFailures.Count -eq 0) ($negativeFailures -join "`n")

    $first = & $generator -DeveloperParent $development -TestOnlyTempParent $temp
    $second = & $generator -DeveloperParent $development -TestOnlyTempParent $temp
    Assert ($first.RunId -ne $second.RunId) 'Two calls reused a run ID.'
    foreach ($run in @($first, $second)) {
        Assert ($run.TempMode -eq 'TEST ONLY (not stock Desktop)') 'Test mode was not labeled.'
        Assert ($run.TempRoot -ceq "$temp\dac-temp-$($run.RunId)") 'Wrong temp root.'
        Assert ($run.DeveloperRoot -ceq "$development\dac-dev-$($run.RunId)") 'Wrong developer root.'
        Assert (!$run.PSObject.Properties['Dotnet']) 'Default call added .NET outputs to the manifest.'
        Assert (!$run.PSObject.Properties['Npm']) 'Default call added npm outputs to the manifest.'
        Assert ($run.Files.Count -eq 9) 'Wrong file count.'
        $relative = [ordered]@{
            Recycle = 'recycle-restore.tmp'
            PermanentNormal = 'permanent-normal.tmp'
            PermanentLong = ('long-' + ('a' * 118) + '\deep-' + ('b' * 118) + '\permanent-long.tmp')
            Cancel = 'cancel.tmp'
            Changed = 'changed-after-scan.tmp'
            Protected = 'config\protected.tmp'
            Recent = 'recent.tmp'
            Neighbor = 'neighbor.txt'
            Draft = 'draft-note.txt'
        }
        foreach ($key in $relative.Keys) {
            $root = if ($key -eq 'Draft') { $run.DeveloperRoot } else { $run.TempRoot }
            $path = "$root\$($relative[$key])"
            Assert ($run.Files[$key] -ceq $path) "Wrong path: $key"
            $extended = "\\?\$path"
            $expected = "DevAICleaner synthetic Desktop acceptance $($run.RunId) $key`n"
            $actual = [IO.File]::ReadAllBytes($extended)
            Assert ([Convert]::ToBase64String($actual) -ceq
                [Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes($expected))) "Wrong bytes: $key"
            $lastWrite = [IO.File]::GetLastWriteTimeUtc($extended)
            if ($key -in @('Recent', 'Draft')) {
                Assert ($lastWrite -ge $before.AddSeconds(-2) -and $lastWrite -le [datetime]::UtcNow.AddSeconds(2)) "Wrong recent age: $key"
            } else {
                Assert ($lastWrite -ne [datetime]::FromFileTimeUtc(0) -and
                    $lastWrite -ge $before.AddDays(-3).AddSeconds(-2) -and
                    $lastWrite -le [datetime]::UtcNow.AddDays(-3).AddSeconds(2)) "Wrong stale age: $key"
            }
            if ($key -eq 'PermanentLong') {
                Assert ($path.Length -gt 259 -and $path.Length -le 1024) "Wrong long path length: $($path.Length)"
            } else {
                Assert ($path.Length -le 259) "Unexpected long path: $key"
            }
        }
        Assert (@([IO.Directory]::EnumerateFileSystemEntries($run.TempRoot)).Count -eq 8) 'Unexpected temp root entries.'
        $direct = @([IO.Directory]::EnumerateFileSystemEntries($run.DeveloperRoot))
        Assert ($direct.Count -eq 1 -and $direct[0] -ceq $run.Files.Draft) 'Developer root is not a one-file direct-child case.'
        Write-Host "Run $($run.RunId) ($($run.Files.PermanentLong.Length)-character file)"
        foreach ($key in $run.Files.Keys) { Write-Host "  ${key}: $($run.Files[$key])" }
    }

    $failure = $null
    try { $null = & $generator -DeveloperParent $first.DeveloperRoot -TestOnlyTempParent $temp }
    catch { $failure = $_ }
    Assert ($failure -and $failure.Exception.Message -match 'existing fixture') 'A prior run was accepted as a parent.'
    Assert (@([IO.Directory]::EnumerateFileSystemEntries($first.DeveloperRoot)).Count -eq 1) 'A prior run was altered.'
    Assert (@([IO.Directory]::EnumerateFileSystemEntries($temp)).Count -eq 3) 'Unexpected entries in the temp parent.'
    Assert (@([IO.Directory]::EnumerateFileSystemEntries($development)).Count -eq 3) 'Unexpected entries in the developer parent.'
    Assert (@([IO.Directory]::EnumerateFileSystemEntries($redirected)).Count -eq 1) 'Redirected TEMP/TMP was used.'
    foreach ($parent in @($temp, $development, $redirected)) {
        Assert ([IO.File]::ReadAllText("$parent\existing.tmp") -ceq "caller bytes in $parent") "Caller file changed: $parent"
    }
    Write-Host 'PASS: fresh pairs, exact bytes and ages, long path, preserved neighbors, and unsafe parent refusals.'

    # Owned malformed overrides catch any evaluation of inherited build files. Do not put these
    # in the separate scanner fixture: production intentionally rejects override ancestry.
    $buildOverrides = @('Directory.Build.props', 'Directory.Build.targets', 'Directory.Build.rsp', 'Directory.Packages.props')
    foreach ($name in $buildOverrides) {
        Write-NewFixtureBytes $testHandle $name ([Text.Encoding]::ASCII.GetBytes('not a build directive'))
    }
    $sdkEnv = @{
        MSBuildSDKsPath = "$redirected\no-ambient-sdk"
        DOTNET_HOST_PATH = "$redirected\no-ambient-host.exe"
        BaseIntermediateOutputPath = "$redirected\no-ambient-intermediates"
    }
    $savedSdkEnv = @{}
    try {
        foreach ($key in $sdkEnv.Keys) {
            $savedSdkEnv[$key] = [Environment]::GetEnvironmentVariable($key)
            [Environment]::SetEnvironmentVariable($key, $sdkEnv[$key], 'Process')
        }
        $withProjects = & $generator -DeveloperParent $development -TestOnlyTempParent $temp -IncludeDotnetProjects
        foreach ($key in $sdkEnv.Keys) {
            Assert ([Environment]::GetEnvironmentVariable($key) -ceq $sdkEnv[$key]) "The generator changed caller variable '$key'."
        }
    } finally {
        foreach ($key in $savedSdkEnv.Keys) { [Environment]::SetEnvironmentVariable($key, $savedSdkEnv[$key], 'Process') }
    }
    $dotnet = $withProjects.Dotnet
    Assert ($dotnet.Root -ceq "$development\dac-dotnet-$($withProjects.RunId)" -and $dotnet.SdkVersion -ceq '11.0.100') 'Wrong .NET run root or SDK.'
    Assert ($dotnet.RestoreObj -ceq "$($dotnet.RestoreProject)\obj" -and
        $dotnet.BuildBin -ceq "$($dotnet.BuildProject)\bin" -and $dotnet.BuiltObj -ceq "$($dotnet.BuildProject)\obj") 'Wrong .NET output paths.'
    Assert (@([IO.Directory]::EnumerateFiles($dotnet.RestoreObj)).Count -eq 5) 'Wrong restore-only obj file count.'
    Assert (![IO.Directory]::Exists("$($dotnet.RestoreProject)\bin")) 'A restore-only project was built.'
    foreach ($configuration in @('Debug', 'Release')) {
        $path = "$($dotnet.BuildBin)\$configuration\net10.0"
        Assert (([IO.Directory]::GetFiles($path) | ForEach-Object { [IO.Path]::GetFileName($_) } | Sort-Object) -join ',' `
            -ceq 'Sample.deps.json,Sample.dll,Sample.pdb') "Wrong $configuration build payload."
    }
    Assert ([IO.Directory]::Exists($dotnet.BuiltObj)) 'No built obj negative control.'
    Assert ($withProjects.Files.Count -eq 9 -and @([IO.Directory]::GetFileSystemEntries($withProjects.DeveloperRoot)).Count -eq 1) `
        'The opt-in changed the existing developer fixture.'
    Assert (@([IO.Directory]::GetFileSystemEntries($redirected)).Count -eq 1) 'The SDK wrote to the caller temp or intermediates.'
    foreach ($name in $buildOverrides) {
        Assert ([IO.File]::ReadAllText("$test\$name") -ceq 'not a build directive') "Caller file changed: $name"
    }
    $failure = $null
    try { $null = & $generator -DeveloperParent $dotnet.BuildProject -TestOnlyTempParent $temp -IncludeDotnetProjects }
    catch { $failure = $_ }
    Assert ($failure -and $failure.Exception.Message -match 'existing fixture') 'An opt-in project was accepted as a parent.'
    Write-Host "PASS: SDK $($dotnet.SdkVersion), isolated restore and Debug/Release builds with inherited overrides ignored."
    $dotnet | Format-List | Out-Host
    Assert (!$withProjects.PSObject.Properties['Npm']) '.NET opt-in added an npm project.'

    $npmRuns = @(
        & $generator -DeveloperParent $development -TestOnlyTempParent $temp -IncludeNpmProject
        & $generator -DeveloperParent $development -TestOnlyTempParent $temp -IncludeNpmProject
    )
    $firstPaths = $null
    foreach ($run in $npmRuns) {
        $npm = $run.Npm
        Assert (!$run.PSObject.Properties['Dotnet'] -and $run.Files.Count -eq 9) 'npm opt-in changed unrelated fixtures.'
        Assert ($npm.Project -ceq "$development\dac-npm-$($run.RunId)" -and
            $npm.NodeModules -ceq "$($npm.Project)\node_modules") 'Wrong npm fixture paths.'
        Assert ($npm.Payload -ceq "$($npm.NodeModules)\dg5-owned\payload.txt") 'Wrong npm payload path.'
        $names = @([IO.Directory]::EnumerateFileSystemEntries($npm.Project) | ForEach-Object { [IO.Path]::GetFileName($_) })
        $wanted = @('dg5-owned-1.0.0.tgz', 'node_modules', 'package-lock.json', 'package.json')
        Assert (!(Compare-Object $wanted $names -CaseSensitive)) "Wrong npm project members: $($names -join ',')."
        $names = @([IO.Directory]::EnumerateFileSystemEntries($npm.NodeModules) | ForEach-Object { [IO.Path]::GetFileName($_) })
        Assert (!(Compare-Object @('.package-lock.json', 'dg5-owned') $names -CaseSensitive)) 'Wrong installed root members.'
        $names = @([IO.Directory]::EnumerateFileSystemEntries("$($npm.NodeModules)\dg5-owned") | ForEach-Object { [IO.Path]::GetFileName($_) })
        Assert (!(Compare-Object @('package.json', 'payload.txt') $names -CaseSensitive)) 'Wrong installed package members.'
        $rootManifest = [IO.File]::ReadAllText("$($npm.Project)\package.json") | ConvertFrom-Json
        Assert ($rootManifest.private -eq $true -and $rootManifest.dependencies.'dg5-owned' -ceq 'file:dg5-owned-1.0.0.tgz') `
            'Wrong npm package manifest.'
        $rootLockText = [IO.File]::ReadAllText("$($npm.Project)\package-lock.json")
        # Windows PowerShell cannot materialize the valid empty-string lockfile key as a PSObject.
        Assert ($rootLockText.Contains('"":{') -and $rootLockText.Contains('"node_modules/dg5-owned":{')) 'Wrong root lock members.'
        $hidden = [IO.File]::ReadAllText("$($npm.NodeModules)\.package-lock.json") | ConvertFrom-Json
        $entry = $hidden.packages.'node_modules/dg5-owned'
        $tarball = [IO.File]::ReadAllBytes("$($npm.Project)\dg5-owned-1.0.0.tgz")
        $sha = [Security.Cryptography.SHA512]::Create()
        try { $integrity = 'sha512-' + [Convert]::ToBase64String($sha.ComputeHash($tarball)) }
        finally { $sha.Dispose() }
        $pinned = 'sha512-y6G8sWp9mIdkEDyR+z7rpo3ldna6DVWHWXXeXLmwYBXmbrEMj5Dr5FkUxiTpJFQK1+qYRw5pvSJnvQA6D/vTzw=='
        Assert ($integrity -ceq $pinned -and $hidden.lockfileVersion -eq 3 -and $entry.resolved -ceq 'file:dg5-owned-1.0.0.tgz' -and
            $entry.integrity -ceq $integrity -and $rootLockText.Contains($integrity)) 'The two locks do not bind the same tarball.'
        Assert ([IO.File]::ReadAllText("$($npm.NodeModules)\dg5-owned\package.json") -ceq
            ('{"name":"dg5-owned","version":"1.0.0"}' + "`r`n")) 'Wrong installed package manifest bytes.'
        Assert ([IO.File]::ReadAllText($npm.Payload) -ceq "Synthetic npm payload`r`n") 'Wrong installed payload bytes.'
        Assert-Refused $npm.Project $temp 'existing fixture'
        if ($firstPaths) {
            Assert ($firstPaths.Project -cne $npm.Project -and $firstPaths.NodeModules -cne $npm.NodeModules) 'npm run reused paths.'
            Assert ([IO.File]::ReadAllText($firstPaths.Payload) -ceq "Synthetic npm payload`r`n") 'The second run changed the first.'
        }
        $firstPaths = $npm
    }
    Write-Host 'PASS: fresh npm projects with exact locks, archive, installed payload and reuse refusal.'

    # Keep this capability check mandatory, but report independent results first if the
    # current Windows token cannot materialize the case-sensitive negative control.
    $caseParent = New-CaseSensitiveTestAncestor $testHandle 'case-parent'
    $null = New-FixtureDirectory $caseParent 'nested'
    $caseCandidate = "$test\case-parent\nested"
    Assert-Refused $caseCandidate $temp 'case-sensitive directory: .*\\case-parent'
    Assert (@([IO.Directory]::EnumerateFileSystemEntries($caseCandidate)).Count -eq 0) 'A case-sensitive path was populated.'
    Write-Host 'PASS: case-sensitive ancestor refused.'
} finally {
    $env:TEMP, $env:TMP, $env:TMPDIR = $envTemp, $envTmp, $envTmpdir
    for ($i = $pins.Count - 1; $i -ge 0; --$i) { $pins[$i].Dispose() }
}
