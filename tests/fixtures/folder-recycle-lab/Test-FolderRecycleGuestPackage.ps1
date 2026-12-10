#Requires -Version 5.1
[CmdletBinding(PositionalBinding = $false)]
param([Parameter(Mandatory)][string] $Stage)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
function Assert($Condition, [string] $Message) {
    if (!$Condition) { throw $Message }
}

$lab = Join-Path $Stage 'Invoke-FolderRecycleLab.ps1'
$dotnet = Join-Path $Stage 'sdk\dotnet.exe'
$adapter = Join-Path $Stage 'adapter\DevAICleaner.Scan.Tests.dll'
Assert ([IO.File]::Exists($adapter)) 'Missing opt-in fixture adapter.'
$packRoot = Split-Path -Parent $Stage
$config = Join-Path $packRoot 'FolderRecycleLab.wsb'
[xml] $wsb = [IO.File]::ReadAllText($config)
[xml] $template = [IO.File]::ReadAllText((Join-Path $PSScriptRoot 'FolderRecycleLab.wsb'))
$mount = $wsb.SelectSingleNode('/Configuration/MappedFolders/MappedFolder/HostFolder')
Assert ($mount.InnerText -ceq $Stage) 'Mount must address just the supplied stage.'
$mount.InnerText = $template.SelectSingleNode('/Configuration/MappedFolders/MappedFolder/HostFolder').InnerText
Assert ($wsb.DocumentElement.OuterXml -ceq $template.DocumentElement.OuterXml) 'Pack must alter only HostFolder.'
Assert (([IO.Directory]::GetFileSystemEntries($Stage).ForEach({ [IO.Path]::GetFileName($_) }) | Sort-Object) -join ' ' -ceq
    'adapter Invoke-FolderRecycleLab.ps1 sdk') 'Stage must contain only adapter, kit and SDK.'
Assert (([IO.Directory]::GetFileSystemEntries((Split-Path -Parent $adapter)).ForEach({ [IO.Path]::GetFileName($_) }) | Sort-Object) -join ' ' -ceq
    'DevAICleaner.Core.dll DevAICleaner.Scan.Tests.deps.json DevAICleaner.Scan.Tests.dll DevAICleaner.Scan.Tests.runtimeconfig.json DevAICleaner.Windows.dll') 'Unexpected adapter contents.'

$entries = [Collections.Generic.Stack[string]]::new()
$entries.Push($Stage)
$recorded = [IO.File]::ReadAllLines((Join-Path $packRoot 'stage.sha256'))
Assert ($recorded[0] -cmatch '\ASourceRevision: [0-9a-f]{40}\z') 'Missing source revision.'
$manifest = [Collections.Generic.HashSet[string]]::new([string[]] $recorded[1..($recorded.Length - 1)], [StringComparer]::Ordinal)
while ($entries.Count) {
    $item = $entries.Pop()
    $attr = [IO.File]::GetAttributes($item)
    Assert (!($attr -band [IO.FileAttributes]'ReparsePoint, Offline, Device')) "Unexpected stage object: $item"
    if ($attr -band [IO.FileAttributes]::Directory) {
        foreach ($child in [IO.Directory]::EnumerateFileSystemEntries($item)) { $entries.Push($child) }
    } else {
        $relative = $item.Substring($Stage.Length + 1).Replace('\','/')
        Assert ($manifest.Remove("$((Get-FileHash -LiteralPath $item -Algorithm SHA256).Hash)  $relative")) "Unrecorded stage file: $relative"
    }
}
Assert ($manifest.Count -eq 0) 'Manifest has entries not present in the stage.'
$runId = 'c0ffee00000000000000000000000000'
function Invoke-Adapter([int] $Code, [string] $Text, [string[]] $Arguments) {
    # Native stderr is captured separately: exit status must not depend on formatting or stderr.
    $start = [Diagnostics.ProcessStartInfo]::new($dotnet, ('"{0}" {1}' -f $adapter, ($Arguments -join ' ')))
    $start.WorkingDirectory = $Stage
    $start.UseShellExecute = $false
    $start.RedirectStandardInput = $true
    $start.RedirectStandardOutput = $true
    $start.RedirectStandardError = $true
    $process = [Diagnostics.Process]::Start($start)
    try {
        $process.StandardInput.Close()
        $output = $process.StandardOutput.ReadToEndAsync()
        $errors = $process.StandardError.ReadToEndAsync()
        if (!$process.WaitForExit(120000)) {
            $process.Kill()
            $process.WaitForExit()
            throw 'Fixture adapter did not settle on time.'
        }
        $observed = "$($output.Result)`n$($errors.Result)"
        Assert ($process.ExitCode -eq $Code -and $observed.Contains($Text)) "Expected $Code/$Text, got $($process.ExitCode): $observed"
        $observed.Trim()
    } finally { $process.Dispose() }
}

Invoke-Adapter 0 'PREFLIGHT_ONLY' @()
Invoke-Adapter 2 'Usage:' @('C:\obj')
Invoke-Adapter 2 'Usage:' @($runId, '--recycle', 'YES')
Invoke-Adapter 1 'Guest' @($runId)
Invoke-Adapter 1 'Guest' @($runId, '--recycle')
Assert (@([IO.Directory]::EnumerateFileSystemEntries($env:TMPDIR)).Count -eq 0) 'Rejected launches must not create fixtures.'

foreach ($kind in 'obj','bin') {
    $run = & $lab -Mode Control -Phase New -Qualified -Kind $kind
    $id = $run.RunId
    $observe = @{ Mode = 'Control'; RunId = $id }
    Assert ($run.Original -ceq "$($run.Project)\$kind") 'The target must be one exact project child.'
    Invoke-Adapter 1 'baseline.txt' @($id, '--record')
    $sealed = & $lab @observe -Phase Seal
    try { $null = & $lab @observe -Phase ClaimRecycle; throw 'Control unexpectedly claimed a native attempt.' }
    catch { Assert ($_.Exception.Message.Contains('Guest only')) "Unexpected claim failure: $_" }
    Invoke-Adapter 0 'RECORDED_ADMISSION_ONLY' @($id, '--record')
    Assert ((& $lab @observe -Phase Refused).BaselineSha256 -ceq $sealed.BaselineSha256) 'Recording changed the fixture.'
    Assert (![IO.File]::Exists("$($run.Root)\recycle-attempted.txt")) 'Recording cannot claim a native attempt.'
    $held = Join-Path $run.Root 'held-by-control'
    [IO.Directory]::Move($run.Original, $held)
    try { Assert ((& $lab @observe -Phase Absent).Observation -ceq 'ORIGINAL_ABSENT_ONLY') 'Absent must check the chosen kind only.' }
    finally { [IO.Directory]::Move($held, $run.Original) }
    Assert ((& $lab @observe -Phase Restored).BaselineSha256 -ceq $sealed.BaselineSha256) 'Simulated exact restoration did not match.'
    # An intact synthetic tree with a missing branch object is not actionable, even if resealed.
    $bad = & $lab -Mode Control -Phase New -Qualified -Kind $kind
    [IO.File]::Move("$($bad.Project)\.git\refs\heads\main", "$($bad.Root)\held-ref.txt")
    $null = & $lab -Mode Control -Phase Seal -RunId $bad.RunId
    Invoke-Adapter 1 'REVIEW_REFUSED' @($bad.RunId, '--record')
}
'GUEST_PACKAGE_HOST_ASSERTIONS_OK (recording only; no native action)'
