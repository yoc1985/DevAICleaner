#Requires -Version 5.1
[CmdletBinding()]
param([Parameter(Mandatory)][string] $ScratchParent)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$generator = "$PSScriptRoot\New-DesktopAcceptanceFixture.ps1"
if (!(Test-Path -LiteralPath $generator -PathType Leaf)) { throw "Generator is missing: $generator" }
if ($PSVersionTable.PSEdition -ne 'Desktop') { throw 'Run this test in Windows PowerShell 5.1.' }

function Assert($Condition, [string] $Message) {
    if (!$Condition) { throw $Message }
}

$system = [Environment]::GetFolderPath('Windows').Substring(0, 3)
$ScratchParent = [IO.Path]::GetFullPath($ScratchParent)
$scratchBase = [IO.Path]::GetFullPath($env:TMPDIR).TrimEnd('\')
$scratch = [IO.DirectoryInfo]::new($ScratchParent)
Assert ($ScratchParent -cmatch '^[A-Za-z]:\\' -and !$ScratchParent.StartsWith($system, [StringComparison]::OrdinalIgnoreCase) -and
    $scratch.Exists -and $scratch.Name -match '^ingenium-' -and $scratch.Parent -and
    $scratch.Parent.FullName -ieq $scratchBase) 'Use a fresh off-system ingenium-* directory directly under TMPDIR.'
for ($ancestor = $scratch; $ancestor; $ancestor = $ancestor.Parent) {
    Assert (!($ancestor.Attributes -band [IO.FileAttributes]::ReparsePoint)) "Scratch ancestor is a reparse point: $ancestor"
}
$test = [IO.Directory]::CreateDirectory("$ScratchParent\fixture-test-$([guid]::NewGuid().ToString('N'))").FullName
Write-Host "Scratch retained: $test"
$temp = [IO.Directory]::CreateDirectory("$test\temp-test").FullName
$development = [IO.Directory]::CreateDirectory("$test\development").FullName
$redirected = [IO.Directory]::CreateDirectory("$test\redirected-temp").FullName
$before = [datetime]::UtcNow
foreach ($parent in @($temp, $development, $redirected)) {
    [IO.File]::WriteAllText("$parent\existing.tmp", "caller bytes in $parent")
}

function Assert-Refused([string] $Developer, [string] $TestTemp, [string] $Reason) {
    $failure = $null
    try { $null = & $generator -DeveloperParent $Developer -TestOnlyTempParent $TestTemp }
    catch { $failure = $_ }
    Assert ($failure -and $failure.Exception.Message -match $Reason) "Expected refusal '$Reason' for '$Developer'; got: $failure"
    Assert (@([IO.Directory]::EnumerateFileSystemEntries($temp)).Count -eq 1) 'A rejected call polluted the temp parent.'
    Assert (@([IO.Directory]::EnumerateFileSystemEntries($development)).Count -eq 1) 'A rejected call polluted the developer parent.'
}

$envTemp, $envTmp = $env:TEMP, $env:TMP
try {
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
    Assert-Refused $PSScriptRoot $temp 'Git checkout'
    $gitLike = [IO.Directory]::CreateDirectory("$test\git-like").FullName
    [IO.File]::WriteAllText("$gitLike\.git", 'synthetic marker; not a gitdir')
    Assert-Refused $gitLike $temp 'Git checkout'
    $junction = New-Item -ItemType Junction -Path "$test\junction" -Target $development
    Assert ($junction.Attributes -band [IO.FileAttributes]::ReparsePoint) 'The junction case was not materialized.'
    Assert-Refused $junction.FullName $temp 'ordinary directory|Opening folder'

    $first = & $generator -DeveloperParent $development -TestOnlyTempParent $temp
    $second = & $generator -DeveloperParent $development -TestOnlyTempParent $temp
    Assert ($first.RunId -ne $second.RunId) 'Two calls reused a run ID.'
    foreach ($run in @($first, $second)) {
        Assert ($run.TempMode -eq 'TEST ONLY (not stock Desktop)') 'Test mode was not labeled.'
        Assert ($run.TempRoot -ceq "$temp\dac-temp-$($run.RunId)") 'Wrong temp root.'
        Assert ($run.DeveloperRoot -ceq "$development\dac-dev-$($run.RunId)") 'Wrong developer root.'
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
} finally {
    $env:TEMP, $env:TMP = $envTemp, $envTmp
}
