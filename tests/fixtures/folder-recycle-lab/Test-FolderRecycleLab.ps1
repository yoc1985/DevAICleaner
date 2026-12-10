#Requires -Version 5.1
[CmdletBinding(PositionalBinding = $false)]
param()

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$lab = Join-Path $PSScriptRoot 'Invoke-FolderRecycleLab.ps1'

function Assert($Condition, [string] $Message) {
    if (!$Condition) { throw $Message }
}

function Expect-Failure([scriptblock] $Action, [string] $Text) {
    try { $null = & $Action }
    catch {
        Assert ($_.Exception.Message.Contains($Text)) "Expected '$Text', got: $_"
        return
    }
    throw "Expected failure: $Text; action returned normally: $Action"
}

function With-CaseChangedDirectory([string] $Path, [string] $WrongName, [scriptblock] $Action) {
    $parent = [IO.Path]::GetDirectoryName($Path)
    $heldPath = Join-Path $parent 'ancestor-held-by-control'
    $wrongPath = Join-Path $parent $WrongName
    [IO.Directory]::Move($Path, $heldPath)
    try {
        [IO.Directory]::Move($heldPath, $wrongPath)
        try {
            $names = @([IO.Directory]::EnumerateDirectories($parent, $WrongName))
            Assert ($names.Count -eq 1 -and
                [string]::Equals([IO.Path]::GetFileName($names[0]), $WrongName, [StringComparison]::Ordinal)) 'Control did not change the on-disk spelling.'
            & $Action
        } finally { [IO.Directory]::Move($wrongPath, $heldPath) }
    } finally { [IO.Directory]::Move($heldPath, $Path) }
}

$hostProbe = & (Join-Path $PSScriptRoot 'Get-FolderRecycleLabHost.ps1')
Assert ($hostProbe.Status -in 'CandidateOnly','Unavailable','Unconfirmed') 'Invalid host probe classification.'
Assert (!$hostProbe.GuestLaunched) 'Host probe must never launch a guest.'

[xml] $wsb = [IO.File]::ReadAllText((Join-Path $PSScriptRoot 'FolderRecycleLab.wsb'))
Assert ($wsb.DocumentElement.Name -ceq 'Configuration' -and $wsb.Configuration.ChildNodes.Count -eq 8) 'Unexpected Sandbox configuration.'
foreach ($key in 'VGpu','Networking','AudioInput','VideoInput','PrinterRedirection','ClipboardRedirection') {
    Assert (@($wsb.Configuration.SelectNodes($key)).Count -eq 1 -and $wsb.Configuration.$key -ceq 'Disable') "$key must be disabled."
}
Assert ($wsb.Configuration.ProtectedClient -ceq 'Enable') 'Protected Client must be enabled.'
$mounts = @($wsb.Configuration.SelectNodes('MappedFolders/MappedFolder'))
Assert ($mounts.Count -eq 1 -and $mounts[0].ChildNodes.Count -eq 3 -and
    $mounts[0].ReadOnly -ceq 'true' -and $mounts[0].SandboxFolder -ceq 'C:\FolderRecycleInput') 'Expected exactly one fixed read-only input mount.'

Expect-Failure { & $lab -Phase Preflight } 'Guest kit must be run from'
$preflight = & $lab -Mode Control -Phase Preflight
Assert ($preflight.Observation -ceq 'PREFLIGHT_ONLY') 'Preflight must not claim action evidence.'
$scratch = $env:TMPDIR
$entries = [IO.Directory]::EnumerateFileSystemEntries($scratch).GetEnumerator()
try { Assert (!$entries.MoveNext()) 'Expected a fresh scratch directory; preflight must not write to it.' }
finally { $entries.Dispose() }
try {
    $env:TMPDIR = $env:SystemRoot
    Expect-Failure { & $lab -Mode Control -Phase Preflight } 'Control requires a unique'
} finally { $env:TMPDIR = $scratch }

$run = & $lab -Mode Control -Phase New
$other = & $lab -Mode Control -Phase New
Assert ($run.RunId -cne $other.RunId -and $run.Root -cne $other.Root -and $run.Observation -ceq 'FIXTURE_CREATED') 'New must use fresh roots.'
$params = @{ Mode = 'Control'; RunId = $run.RunId }
Expect-Failure { & $lab @params -Phase Before } 'baseline.txt'
Expect-Failure { & $lab -Mode Control -Phase Before -RunId '..\project' } 'RunId'
Expect-Failure { & $lab @params -Phase Before -TargetPath 'C:\obj' } 'TargetPath'
$unowned = [guid]::NewGuid().ToString('N')
[void] [IO.Directory]::CreateDirectory((Join-Path $scratch "lab-$unowned"))
Expect-Failure { & $lab -Mode Control -Phase Before -RunId $unowned } 'owner.txt'
$sealed = & $lab @params -Phase Seal
Expect-Failure { & $lab @params -Phase Seal } 'Baseline already exists'
Assert (($(& $lab @params -Phase Before).BaselineSha256) -ceq $sealed.BaselineSha256) 'Before must match the sealed baseline.'
Expect-Failure { & $lab @params -Phase Absent } 'OBSERVATION_MISMATCH'

# Simulate path states with ordinary test-only renames within owned scratch.
# No Recycle/restore call. No deletion. Retain all artifacts for review.
$held = Join-Path $run.Root 'held-by-control'
[IO.Directory]::Move($run.Original, $held)
Assert ((& $lab @params -Phase Absent).Observation -ceq 'ORIGINAL_ABSENT_ONLY') 'Exact absence not observed.'
Expect-Failure { & $lab @params -Phase Restored } 'OBSERVATION_MISMATCH'
Expect-Failure { & $lab @params -Phase Refused } 'OBSERVATION_MISMATCH'
$wrong = Join-Path $run.Project 'Obj'
[IO.Directory]::Move($held, $wrong)
Expect-Failure { & $lab @params -Phase Restored } 'OBSERVATION_MISMATCH'
Expect-Failure { & $lab @params -Phase Absent } 'OBSERVATION_MISMATCH'
[IO.Directory]::Move($wrong, $held)
[IO.Directory]::Move($held, $run.Original)
Assert ((& $lab @params -Phase Restored).Observation -ceq 'RESTORED_SHAPE_ONLY') 'Exact path and tree should match.'
Assert ((& $lab @params -Phase Refused).Observation -ceq 'REFUSAL_SHAPE_ONLY') 'Intact tree should match.'
$parentHeld = Join-Path $run.Root 'parent-held-by-control'
$wrongParent = Join-Path $run.Root 'Project'
[IO.Directory]::Move($run.Project, $parentHeld)
[IO.Directory]::Move($parentHeld, $wrongParent)
try { Expect-Failure { & $lab @params -Phase Restored } 'OBSERVATION_MISMATCH' }
finally {
    [IO.Directory]::Move($wrongParent, $parentHeld)
    [IO.Directory]::Move($parentHeld, $run.Project)
}

With-CaseChangedDirectory $run.Root "LAB-$($run.RunId)" {
    Expect-Failure { & $lab @params -Phase Restored } 'OBSERVATION_MISMATCH'
    Expect-Failure { & $lab @params -Phase Refused } 'OBSERVATION_MISMATCH'
}
$before = & $lab @params -Phase Before
Assert ($before.Observation -ceq 'BEFORE_MATCH' -and $before.BaselineSha256 -ceq $sealed.BaselineSha256 -and
    [string]::Equals($before.Original, $run.Original, [StringComparison]::Ordinal)) 'Before must match again at the original spelling.'

With-CaseChangedDirectory $other.Root "LAB-$($other.RunId)" {
    Expect-Failure { & $lab -Mode Control -RunId $other.RunId -Phase Seal } 'OBSERVATION_MISMATCH'
    Assert (![IO.File]::Exists((Join-Path $scratch "LAB-$($other.RunId)\baseline.txt"))) 'A mismatched ancestor must not be sealed.'
}
Assert ((& $lab -Mode Control -RunId $other.RunId -Phase Seal).Observation -ceq 'BASELINE_SEALED') 'Seal must accept the original spelling.'

$anchorSuffix = $other.RunId.Substring(0, 8)
$env:TMPDIR = Join-Path $scratch "ingenium-$anchorSuffix"
[void] [IO.Directory]::CreateDirectory($env:TMPDIR)
try {
    With-CaseChangedDirectory $env:TMPDIR "Ingenium-$anchorSuffix" {
        Expect-Failure { & $lab -Mode Control -Phase Preflight } 'OBSERVATION_MISMATCH'
    }
    Assert ((& $lab -Mode Control -Phase Preflight).Observation -ceq 'PREFLIGHT_ONLY') 'Preflight must accept the original anchor spelling.'
} finally { $env:TMPDIR = $scratch }

$sourceBytes = [IO.File]::ReadAllBytes($run.Source)
$sourceChange = [byte[]] $sourceBytes.Clone()
$sourceChange[0] = $sourceChange[0] -bxor 1
[IO.File]::WriteAllBytes($run.Source, $sourceChange)
Expect-Failure { & $lab @params -Phase Refused } 'OBSERVATION_MISMATCH'
[IO.File]::WriteAllBytes($run.Source, $sourceBytes)

$neighborFile = Join-Path $run.Neighbor 'marker.bin'
$neighborBytes = [IO.File]::ReadAllBytes($neighborFile)
$neighborChange = [byte[]] $neighborBytes.Clone()
$neighborChange[0] = $neighborChange[0] -bxor 1
[IO.File]::WriteAllBytes($neighborFile, $neighborChange)
Expect-Failure { & $lab @params -Phase Restored } 'OBSERVATION_MISMATCH'
[IO.Directory]::Move($run.Original, $held)
Expect-Failure { & $lab @params -Phase Absent } 'OBSERVATION_MISMATCH'
[IO.Directory]::Move($held, $run.Original)
[IO.File]::WriteAllBytes($neighborFile, $neighborBytes)

$targetFile = Join-Path $run.Original 'nested\marker.bin'
$heldFile = Join-Path $run.Original 'nested\marker-held-by-control.bin'
$wrongFile = Join-Path $run.Original 'nested\Marker.bin'
[IO.File]::Move($targetFile, $heldFile)
[IO.File]::Move($heldFile, $wrongFile)
try { Expect-Failure { & $lab @params -Phase Restored } 'OBSERVATION_MISMATCH' }
finally {
    [IO.File]::Move($wrongFile, $heldFile)
    [IO.File]::Move($heldFile, $targetFile)
}
Assert ((& $lab @params -Phase Restored).Observation -ceq 'RESTORED_SHAPE_ONLY') 'Restored must accept the original file spelling.'
$targetBytes = [IO.File]::ReadAllBytes($targetFile)
$targetChange = [byte[]] $targetBytes.Clone()
$targetChange[0] = $targetChange[0] -bxor 1
[IO.File]::WriteAllBytes($targetFile, $targetChange)
Expect-Failure { & $lab @params -Phase Restored } 'OBSERVATION_MISMATCH'
[IO.File]::WriteAllBytes($targetFile, $targetBytes)
[void] [IO.Directory]::CreateDirectory((Join-Path $run.Original 'extra-empty'))
Expect-Failure { & $lab @params -Phase Restored } 'OBSERVATION_MISMATCH'
[IO.File]::WriteAllBytes((Join-Path $run.Original 'oversized.bin'), [byte[]]::new(262145))
Expect-Failure { & $lab @params -Phase Restored } 'Fixture file cap exceeded'

"CONTROL_ASSERTIONS_OK (no native action): $($run.Root), $($other.Root)"
