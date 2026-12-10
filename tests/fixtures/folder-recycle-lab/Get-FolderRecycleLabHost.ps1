#Requires -Version 5.1
[CmdletBinding(PositionalBinding = $false)]
param()

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
if (![Environment]::Is64BitProcess -or $env:OS -ne 'Windows_NT') {
    throw 'Use 64-bit Windows PowerShell.'
}

$windows = Get-ItemProperty -LiteralPath 'HKLM:\SOFTWARE\Microsoft\Windows NT\CurrentVersion' `
    -Name EditionID, CurrentBuildNumber, UBR
$feature = 'Unknown'
try {
    $result = @(Get-CimInstance -ClassName Win32_OptionalFeature -Filter "Name='Containers-DisposableClientVM'" `
        -Property Name, InstallState -OperationTimeoutSec 10)
    if ($result.Count -eq 0) { $feature = 'NotReported' }
    if ($result.Count -eq 1) {
        switch ($result[0].InstallState) {
            1 { $feature = 'Enabled' }
            2 { $feature = 'Disabled' }
            3 { $feature = 'Absent' }
        }
    }
}
catch { $feature = 'QueryFailed' }

$launcher = Test-Path -LiteralPath ([IO.Path]::Combine([Environment]::SystemDirectory, 'WindowsSandbox.exe')) -PathType Leaf
$status = if ($windows.EditionID -like 'Core*' -or $feature -in 'Disabled','Absent' -or
    (!$launcher -and $feature -eq 'NotReported')) {
    'Unavailable'
} elseif ($launcher -and $feature -eq 'Enabled') {
    'CandidateOnly'
} else {
    'Unconfirmed'
}

[pscustomobject] @{
    Status = $status
    Edition = $windows.EditionID
    Build = "$($windows.CurrentBuildNumber).$($windows.UBR)"
    SandboxFeature = $feature
    InboxLauncherPresent = $launcher
    GuestLaunched = $false
}
