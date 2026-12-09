#Requires -Version 5.1
<#
.SYNOPSIS
Creates a fresh synthetic pair for the stock Desktop's manual review. Does not launch Desktop.
.PARAMETER DeveloperParent
An existing ordinary local fixed NTFS folder outside profiles, protected paths, visible Git
layouts and obj ancestry. No case-sensitive ancestors. Use its full canonical path with no
trailing separator. Only a new uniquely named child is created.
.PARAMETER TestOnlyTempParent
For standalone generator tests only: an existing ordinary off-system NTFS parent outside
protected paths and Git checkouts and separate from DeveloperParent. Does NOT redirect Desktop.
Omit this parameter for manual Desktop review. The stock path is LocalApplicationData\Temp.
.PARAMETER IncludeDotnetProjects
Also create two independent synthetic SDK projects beside DeveloperRoot. Requires the exact
SDK 11.0.100 in the standard x64 .NET installation. Does not launch Desktop or run cleanup.
.PARAMETER IncludeNpmProject
Also create one synthetic locked npm project beside DeveloperRoot for read-only inspection.
Writes known fixture bytes; does not run npm, install packages, or authorize cleanup.
.EXAMPLE
$fixture = & .\New-DesktopAcceptanceFixture.ps1 -DeveloperParent 'D:\FixtureStaging'
$fixture.TempRoot; $fixture.DeveloperRoot; $fixture.Files
.OUTPUTS
One object with the run ID, temp mode, both full folder paths and a map of full file paths.
When IncludeDotnetProjects is supplied, Dotnet lists the exact project and output paths.
When IncludeNpmProject is supplied, Npm lists the exact project, installed root and payload paths.
On failure, any partial synthetic output is left in place; do not use it as a complete fixture.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string] $DeveloperParent,
    [ValidateNotNullOrEmpty()][string] $TestOnlyTempParent,
    [switch] $IncludeDotnetProjects,
    [switch] $IncludeNpmProject
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
if ($PSVersionTable.PSEdition -ne 'Desktop' -or ![Environment]::Is64BitProcess) {
    throw 'Run this generator in 64-bit Windows PowerShell 5.1.'
}

# Define only the needed native signatures in memory. Win32 provides canonical NTFS volume
# checks; NtCreateFile provides an atomic create-and-pin (no mkdir/reopen window), relative
# to the already pinned parent. It also avoids MAX_PATH and does not change Windows policy.
function New-FixtureInterop([hashtable] $TestImports = @{}) {
    $name = [Reflection.AssemblyName]::new("DesktopFixture$([guid]::NewGuid().ToString('N'))")
    $assembly = [AppDomain]::CurrentDomain.DefineDynamicAssembly($name, [Reflection.Emit.AssemblyBuilderAccess]::Run)
    $type = $assembly.DefineDynamicModule($name.Name).DefineType('DesktopFixtureNative', 'Public')
    $buffer = [Text.StringBuilder]
    $pointer = [IntPtr]
    $handle = [Microsoft.Win32.SafeHandles.SafeFileHandle]
    $u32ref = [uint32].MakeByRefType()
    $imports = @{
        GetDriveTypeW = @('kernel32.dll', [uint32], [string])
        GetVolumeNameForVolumeMountPointW = @('kernel32.dll', [int], [string], $buffer, [uint32])
        QueryDosDeviceW = @('kernel32.dll', [uint32], [string], $buffer, [uint32])
        CreateFileW = @('kernel32.dll', $handle, [string], [uint32], [uint32], $pointer, [uint32], [uint32], $pointer)
        GetFinalPathNameByHandleW = @('kernel32.dll', [uint32], $handle, $buffer, [uint32], [uint32])
        GetFileInformationByHandleEx = @('kernel32.dll', [int], $handle, [int], [uint64].MakeByRefType(), [uint32])
        GetVolumeInformationByHandleW = @('kernel32.dll', [int], $handle, $pointer, [uint32], $pointer, $pointer, $pointer, $buffer, [uint32])
        GetProfilesDirectoryW = @('userenv.dll', [int], $buffer, $u32ref)
        SetFileTime = @('kernel32.dll', [int], $handle, $pointer, $pointer, [long].MakeByRefType())
        NtCreateFile = @('ntdll.dll', [int], $pointer.MakeByRefType(), [uint32], $pointer, $pointer,
            $pointer, [uint32], [uint32], [uint32], [uint32], $pointer, [uint32])
        NtQueryInformationFile = @('ntdll.dll', [int], $handle, $pointer, $u32ref, [uint32], [int])
    }
    foreach ($entry in $TestImports.GetEnumerator()) { $imports.Add($entry.Key, $entry.Value) }
    foreach ($entry in $imports.GetEnumerator()) {
        $dll, $result, $arguments = $entry.Value
        $method = $type.DefinePInvokeMethod($entry.Key, $dll, $entry.Key, 'Public, Static, PinvokeImpl', 'Standard',
            $result, [type[]] $arguments, 'Winapi', 'Unicode')
        $method.SetImplementationFlags($method.GetMethodImplementationFlags() -bor [Reflection.MethodImplAttributes]::PreserveSig)
    }
    $type.CreateType()
}

function Assert-FixturePath([string] $Path) {
    if ($Path -cnotmatch '^[A-Za-z]:\\.' -or $Path.Length -gt 1024) {
        throw "An ordinary absolute local folder path is required: '$Path'."
    }
    $parts = $Path.Substring(3).Split('\')
    if ($parts.Length -gt 60) { throw "Too many path components: '$Path'." }
    foreach ($part in $parts) {
        if (!$part -or $part.Length -gt 255 -or $part.StartsWith(' ') -or $part.EndsWith(' ') -or
            $part.EndsWith('.') -or $part -match '[/:*?"<>|~\p{Cc}\p{Cs}\p{Cf}]' -or
            $part.Split('.')[0].TrimEnd() -match '^(CON|PRN|AUX|NUL|CONIN\$|CONOUT\$|(?:COM|LPT)[0-9\u00B9\u00B2\u00B3])$') {
            throw "Refusing an ambiguous folder path: '$Path'."
        }
    }
}

function Test-AtOrBelow([string] $Path, [string] $Root) {
    $Path.Equals($Root, [StringComparison]::OrdinalIgnoreCase) -or
        $Path.StartsWith("$Root\", [StringComparison]::OrdinalIgnoreCase)
}

function Assert-OutsideProtected([string] $Path, [bool] $StockTemp, [string] $Volume) {
    # Stock Temp alone can be inside the current user profile/LocalApplicationData.
    $blocked = $protection.Blocked
    if (!$StockTemp) { $blocked += $protection.NonStockBlocked }
    foreach ($root in $blocked) {
        if ((Test-AtOrBelow $Path $root) -or ($Volume -and
            (Test-AtOrBelow $Path.Substring(2) $root.Substring(2)) -and
            $Volume.Equals((Get-FixtureVolume $root.Substring(0, 3)), [StringComparison]::OrdinalIgnoreCase))) {
            throw "Refusing a protected folder path: '$Path'."
        }
    }
    foreach ($part in $Path.Substring(3).ToLowerInvariant().Split('\')) {
        if ($part -cmatch '^dac-(temp|dev|dotnet|npm)-[0-9a-f]{32}$') { throw "An existing fixture cannot be a parent: '$Path'." }
        # Match the stock scanner's immutable protected component rules.
        if ($part -cmatch '^(windows|program files|program files \(x86\)|programdata|windowsapps|system volume information|\$recycle\.bin|recovery|storage|workspacestorage|globalstorage|sessions?|config|configuration|secrets|credentials|\.ssh|\.aws|\.azure|\.gnupg|\.vscode|\.idea|\.vs|models|runtimes)$' -or
            $part -cmatch '^(\.env|\.git|appsettings\.|id_rsa|id_ed25519)' -or
            $part -cmatch '(^|[._-])(secrets?|credentials?|tokens?|passwords?|sessions?|config|settings)([._-]|$)' -or
            $part -cmatch '(^|[._-])(pem|key|pfx|p12|kdbx|keystore|ini)$') {
            throw "Refusing a protected folder component: '$Path'."
        }
    }
}

function Get-FixtureVolume([string] $Drive) {
    $volume = [Text.StringBuilder]::new(64)
    if ($native::GetDriveTypeW($Drive) -ne 3 -or
        !$native::GetVolumeNameForVolumeMountPointW($Drive, $volume, 64) -or
        $volume.ToString() -notmatch '^\\\\\?\\Volume\{[0-9a-f-]{36}\}\\$') {
        throw "Expected a fixed local volume: '$Drive'."
    }
    # A DOS alias, including SUBST, must not redirect either protection checks or writes.
    $dos, $device = [Text.StringBuilder]::new(4096), [Text.StringBuilder]::new(4096)
    $guid = $volume.ToString()
    if (!$native::QueryDosDeviceW($Drive.Substring(0, 2), $dos, 4096) -or
        !$native::QueryDosDeviceW($guid.Substring(4).TrimEnd('\'), $device, 4096) -or
        !$dos.ToString().Equals($device.ToString(), [StringComparison]::OrdinalIgnoreCase)) {
        throw "Refusing an aliased drive: '$Drive'."
    }
    $guid
}

function Open-FixtureChild($Parent, [string] $Name, [string] $Kind, [switch] $WritableTestDirectory) {
    # x64 layout: UNICODE_STRING (0..15), OBJECT_ATTRIBUTES (16..63), IO_STATUS_BLOCK (64..79).
    $marshal = [Runtime.InteropServices.Marshal]
    $storage = $marshal::AllocHGlobal(80)
    $text = [IntPtr]::Zero
    try {
        $text = $marshal::StringToHGlobalUni($Name)
        $marshal::Copy([byte[]]::new(80), 0, $storage, 80)
        $marshal::WriteInt16($storage, 0, [int16] ($Name.Length * 2))
        $marshal::WriteInt16($storage, 2, [int16] (($Name.Length + 1) * 2))
        $marshal::WriteIntPtr($storage, 8, $text)
        $marshal::WriteInt32($storage, 16, 48)
        $marshal::WriteIntPtr($storage, 24, $Parent.DangerousGetHandle())
        $marshal::WriteIntPtr($storage, 32, $storage)
        $marshal::WriteInt32($storage, 40, 0x1040) # OBJ_DONT_REPARSE | OBJ_CASE_INSENSITIVE

        # FILE_OPEN / FILE_CREATE (never open-if/overwrite); no write or delete sharing.
        # A pinned directory requests LIST_DIRECTORY as well as SYNCHRONIZE | READ_ATTRIBUTES
        # so the pin participates in read/write/delete sharing. Git probes need no data access.
        $disposition, $access, $share = 1, 0x100081, 1
        $options, $attributes = 0x600120, 0 # OPEN_REPARSE_POINT | OPEN_NO_RECALL | COMPLETE_IF_OPLOCKED | SYNCHRONOUS_IO_NONALERT
        if ($Kind -eq 'Git probe') {
            $access = 0x100080
        } elseif ($Kind -eq 'Creating folder') {
            $disposition, $options = 2, 0x21 # FILE_DIRECTORY_FILE | SYNCHRONOUS_IO_NONALERT
            if ($WritableTestDirectory) { $access = $access -bor 0x100 } # FILE_WRITE_ATTRIBUTES
        } elseif ($Kind -eq 'Creating file') {
            $disposition, $options = 2, 0x60 # FILE_NON_DIRECTORY_FILE | SYNCHRONOUS_IO_NONALERT
            $access = 0x100182 # SYNCHRONIZE | READ_ATTRIBUTES | WRITE_ATTRIBUTES | WRITE_DATA
            $share, $attributes = 0, 0x80 # exclusive file; FILE_ATTRIBUTE_NORMAL
        }

        $raw = [IntPtr]::Zero
        $ntstatus = $native::NtCreateFile([ref] $raw, $access, [IntPtr]::Add($storage, 16),
            [IntPtr]::Add($storage, 64), [IntPtr]::Zero, $attributes, $share, $disposition,
            $options, [IntPtr]::Zero, 0)
        $result = [Microsoft.Win32.SafeHandles.SafeFileHandle]::new($raw, $true)
        $opened = $ntstatus -eq 0 -and !$result.IsInvalid
        if ($opened -and $Kind -ne 'Git probe') { return $result }
        $result.Dispose()
        if ($Kind -eq 'Git probe') {
            if ($opened) { return $true }
            # Only STATUS_OBJECT_NAME_NOT_FOUND proves the marker absent at this level.
            if ($ntstatus -eq -1073741772) { return $false }
            throw "Refusing an indeterminate Git marker: '$Name' (NTSTATUS 0x$($ntstatus.ToString('X8')))."
        }
        if ($ntstatus -eq -1073741771) { throw "$Kind '$Name' collided with an existing entry; no reuse or retry." }
        throw "$Kind '$Name' failed (NTSTATUS 0x$($ntstatus.ToString('X8')))."
    } finally {
        $marshal::FreeHGlobal($text)
        $marshal::FreeHGlobal($storage)
    }
}

function Assert-OrdinaryDirectory($Handle, [string] $Path, [bool] $AllowHidden) {
    [uint64] $tag = 0
    if (!$native::GetFileInformationByHandleEx($Handle, 9, [ref] $tag, 8) -or # FileAttributeTagInfo
        !($tag -band 0x10) -or ($tag -band 0x445444) -or (!$AllowHidden -and ($tag -band 2))) {
        throw "Not an ordinary directory: '$Path'."
    }
}

function Assert-FixtureAncestor($Handle, [string] $Path, [bool] $ForPicker) {
    # Match the stock WindowsNode query on every pinned directory, including the volume root.
    $marshal = [Runtime.InteropServices.Marshal]
    $ioStatus = $marshal::AllocHGlobal(16)
    try {
        [uint32] $flags = 0
        $result = $native::NtQueryInformationFile($Handle, $ioStatus, [ref] $flags, 4, 71) # FileCaseSensitiveInformation
        if ($result -ne 0 -or $marshal::ReadInt64($ioStatus, 8) -ne 4) {
            throw "Cannot verify directory case sensitivity: '$Path' (NTSTATUS 0x$($result.ToString('X8')))."
        }
        if ($flags -ne 0) { throw "Refusing a case-sensitive directory: '$Path'." }
    } finally { $marshal::FreeHGlobal($ioStatus) }

    if (Open-FixtureChild $Handle '.git' 'Git probe') { throw "Refusing a Git checkout: '$Path'." }
    if (!$ForPicker) { return }
    # Match ManualFileGit's visible evidence; do not read markers or follow them.
    foreach ($marker in @('commondir', 'gitdir', 'packed-refs', 'reftable')) {
        if (Open-FixtureChild $Handle $marker 'Git probe') { throw "Refusing a visible Git layout: '$Path'." }
    }
    $head = Open-FixtureChild $Handle 'HEAD' 'Git probe'
    $objects = Open-FixtureChild $Handle 'objects' 'Git probe'
    $refs = Open-FixtureChild $Handle 'refs' 'Git probe'
    if (($objects -and $refs) -or ($head -and ($objects -or $refs))) {
        throw "Refusing a visible Git layout: '$Path'."
    }
    if ($head) {
        foreach ($marker in @('config', 'index', 'logs', 'hooks', 'info')) {
            if (Open-FixtureChild $Handle $marker 'Git probe') { throw "Refusing a visible Git layout: '$Path'." }
        }
    }
}

function Open-FixtureParent([string] $Path, [string] $Volume, [bool] $StockTemp, [switch] $ForPicker) {
    $drive = $Path.Substring(0, 2).ToUpperInvariant()
    $root = $native::CreateFileW($Volume, 0x100081, 1, [IntPtr]::Zero, 3, 0x02300000, [IntPtr]::Zero)
    $pins.Add($root)
    $format = [Text.StringBuilder]::new(16)
    if ($root.IsInvalid -or
        !$native::GetVolumeInformationByHandleW($root, [IntPtr]::Zero, 0, [IntPtr]::Zero,
            [IntPtr]::Zero, [IntPtr]::Zero, $format, 16) -or $format.ToString() -cne 'NTFS') {
        throw "Expected an accessible fixed NTFS volume: '$drive'."
    }
    $current, $resolved = $root, "$drive\"
    Assert-FixtureAncestor $root $resolved $ForPicker
    foreach ($part in $Path.Substring(3).Split('\')) {
        $current = Open-FixtureChild $current $part 'Opening folder'
        $pins.Add($current)
        $resolved += $part
        Assert-OrdinaryDirectory $current $resolved ($StockTemp -and $resolved -ine $Path)
        $actual = [Text.StringBuilder]::new(1100)
        $length = $native::GetFinalPathNameByHandleW($current, $actual, 1100, 1) # normalized name, volume GUID
        $physical = $actual.ToString()
        if (!$length -or $length -ge 1100 -or !$physical.StartsWith($Volume, [StringComparison]::OrdinalIgnoreCase) -or
            !$physical.Substring($Volume.Length).Equals($resolved.Substring(3), [StringComparison]::Ordinal)) {
            throw "Refusing a non-canonical or aliased folder: '$resolved'."
        }
        Assert-FixtureAncestor $current $resolved $ForPicker
        $resolved += '\'
    }
    [pscustomobject] @{ Path = $resolved.TrimEnd('\'); Handle = $current }
}

function New-FixtureDirectory($Parent, [string] $Name) {
    $handle = Open-FixtureChild $Parent $Name 'Creating folder'
    $pins.Add($handle)
    Assert-OrdinaryDirectory $handle $Name $false
    $handle
}

function Write-NewFixtureBytes($Parent, [string] $Name, [byte[]] $Bytes, [datetime] $LastWrite = [datetime]::MinValue) {
    $handle = Open-FixtureChild $Parent $Name 'Creating file'
    try {
        $stream = [IO.FileStream]::new($handle, [IO.FileAccess]::Write, 4096, $false)
        try {
            $stream.Write($Bytes, 0, $Bytes.Length)
            $stream.Flush()
            if ($LastWrite -ne [datetime]::MinValue) {
                [long] $fileTime = $LastWrite.ToFileTimeUtc()
                if (!$native::SetFileTime($handle, [IntPtr]::Zero, [IntPtr]::Zero, [ref] $fileTime)) {
                    throw "Could not set the fixture age: '$Name'."
                }
            }
        } finally { $stream.Dispose() }
    } finally { $handle.Dispose() }
}

function Get-FixtureKnownFolder([Environment+SpecialFolder] $Folder) {
    $path = [Environment]::GetFolderPath($Folder, [Environment+SpecialFolderOption]::DoNotVerify)
    Assert-FixturePath $path
    $path
}
function Get-FixtureProtection {
    $local = Get-FixtureKnownFolder LocalApplicationData
    $currentProfile = Get-FixtureKnownFolder UserProfile
    $windows = Get-FixtureKnownFolder Windows
    $stockTempPath = "$local\Temp"
    $profileBuffer = [Text.StringBuilder]::new(1100)
    [uint32] $profileCapacity = $profileBuffer.Capacity
    if (!$native::GetProfilesDirectoryW($profileBuffer, [ref] $profileCapacity)) { throw 'Cannot verify the profiles directory.' }
    $profiles = $profileBuffer.ToString()
    Assert-FixturePath $profiles
    $protectedPaths = @($windows, "$local\DevAICleaner")
    foreach ($key in @('System', 'ProgramFiles', 'ProgramFilesX86', 'CommonProgramFiles', 'CommonProgramFilesX86',
        'CommonApplicationData', 'ApplicationData')) {
        $protectedPaths += Get-FixtureKnownFolder $key
    }
    $machine = [Microsoft.Win32.RegistryKey]::OpenBaseKey('LocalMachine', 'Registry64')
    try {
        $profileList = $machine.OpenSubKey('SOFTWARE\Microsoft\Windows NT\CurrentVersion\ProfileList', $false)
        if (!$profileList) { throw 'Cannot verify registered profile paths.' }
        try {
            $profileNames = $profileList.GetSubKeyNames()
            if ($profileNames.Length -gt 128) { throw 'Cannot bound registered profile paths.' }
            foreach ($name in $profileNames) {
                $profile = $profileList.OpenSubKey($name, $false)
                if (!$profile) { throw 'Cannot verify a registered profile path.' }
                try {
                    $image = $profile.GetValue('ProfileImagePath', $null, 'DoNotExpandEnvironmentNames')
                    if ($image -isnot [string]) { throw 'Cannot verify a registered profile path.' }
                    $image = $image -ireplace '%SystemDrive%', $windows.Substring(0, 2) -ireplace '%SystemRoot%', $windows
                    if ($image.Contains('%')) { throw 'Cannot resolve a registered profile path.' }
                    Assert-FixturePath $image
                    if ($image -ine $currentProfile -and !(Test-AtOrBelow $image $profiles) -and !(Test-AtOrBelow $image $windows)) {
                        $protectedPaths += $image
                    }
                } finally { $profile.Dispose() }
            }
        } finally { $profileList.Dispose() }
    } finally { $machine.Dispose() }
    [pscustomobject] @{
        Windows = $windows
        StockTemp = $stockTempPath
        Blocked = $protectedPaths
        NonStockBlocked = @($profiles, $currentProfile, $local, $stockTempPath)
    }
}

function New-FixtureProject($Parent, [string] $Name) {
    $project = New-FixtureDirectory $Parent $Name
    Write-NewFixtureBytes $project 'Sample.csproj' ([Text.Encoding]::UTF8.GetBytes(
        '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>'))
    Write-NewFixtureBytes $project 'Library.cs' ([Text.Encoding]::UTF8.GetBytes(
        "public static class Library { public static int Value => 42; }`n"))

    # Same conventional empty tree, commit and v2 index as CreateOwnedProject. Fixed bytes
    # avoid invoking Git, copying a repository, or inheriting templates, hooks or config.
    $git = New-FixtureDirectory $project '.git'
    $objects = New-FixtureDirectory $git 'objects'
    $refs = New-FixtureDirectory $git 'refs'
    $heads = New-FixtureDirectory $refs 'heads'
    $null = New-FixtureDirectory $git 'info'
    $null = New-FixtureDirectory $objects 'info'
    $null = New-FixtureDirectory $objects 'pack'
    $treeBucket = New-FixtureDirectory $objects '4b'
    $commitBucket = New-FixtureDirectory $objects 'ab'
    Write-NewFixtureBytes $treeBucket '825dc642cb6eb9a060e54bf8d69288fbee4904' ([Convert]::FromBase64String('eJwrKUpNVTBgAAAKLAIB'))
    Write-NewFixtureBytes $commitBucket '91a557fc651fe7c5cb039b438bd0c8bff4c460' ([Convert]::FromBase64String(
        'eJyVjU0KwjAUBl3nFG8vyGt4DQmIdOXWM+TnCwaaVkKqPb6gXsDdLGaYuNZaOg1GH3oDSILVY4pGdAwGwXk2jFFCtsk4bW0OgDgW5bd+Xxtdy963BjrnL0zYfX3MOJXl6eeSLjTQkZlZxc+p459G3V4LEv089QbaJziK'))
    Write-NewFixtureBytes $git 'index' ([Convert]::FromBase64String('RElSQwAAAAIAAAAAOdiQE57lNWx+9XIhbOvNJ6pB+d8='))
    Write-NewFixtureBytes $git 'HEAD' ([Text.Encoding]::ASCII.GetBytes("ref: refs/heads/main`n"))
    Write-NewFixtureBytes $git 'config' ([Text.Encoding]::ASCII.GetBytes("[core]`nrepositoryformatversion = 0`nbare = false`n"))
    Write-NewFixtureBytes $heads 'main' ([Text.Encoding]::ASCII.GetBytes("ab91a557fc651fe7c5cb039b438bd0c8bff4c460`n"))
}

function Invoke-FixtureSdk([string] $WorkingDirectory, [string[]] $SdkArguments) {
    # Use only the known SDK host and a minimal child environment. None of the arguments is
    # caller-supplied; all files passed to the SDK have constant names relative to the project.
    $start = [Diagnostics.ProcessStartInfo]::new($sdkHost, ($SdkArguments -join ' '))
    $start.WorkingDirectory = $WorkingDirectory
    $start.UseShellExecute = $false
    $start.CreateNoWindow = $true
    $start.RedirectStandardOutput = $true
    $start.RedirectStandardError = $true
    $envMap = $start.EnvironmentVariables
    $envMap.Clear()
    $envMap['SystemRoot'] = $envMap['windir'] = $protection.Windows
    $envMap['PATH'] = "$(Split-Path -Parent $sdkHost);$([Environment]::SystemDirectory)"
    foreach ($key in @('HOME', 'USERPROFILE', 'DOTNET_CLI_HOME', 'LOCALAPPDATA', 'APPDATA', 'ProgramData',
        'ALLUSERSPROFILE', 'NUGET_COMMON_APPLICATION_DATA', 'MSBuildUserExtensionsPath')) {
        $envMap[$key] = "$($dotnet.Root)\home"
    }
    # NuGet also discovers machine-wide configuration through the Windows x86 program files path.
    $envMap['ProgramFiles'] = Get-FixtureKnownFolder ProgramFiles
    $envMap['ProgramFiles(x86)'] = "$($dotnet.Root)\home"
    foreach ($key in @('TEMP', 'TMP', 'TMPDIR', 'NUGET_SCRATCH', 'NUGET_HTTP_CACHE_PATH', 'NUGET_PLUGINS_CACHE_PATH')) {
        $envMap[$key] = "$($dotnet.Root)\scratch"
    }
    $envMap['NUGET_PACKAGES'] = "$($dotnet.Root)\packages"
    $envMap['DOTNET_ADD_GLOBAL_TOOLS_TO_PATH'] = 'false'
    $envMap['DOTNET_GENERATE_ASPNET_CERTIFICATE'] = 'false'
    $envMap['DOTNET_CLI_TELEMETRY_OPTOUT'] = '1'
    $envMap['DOTNET_CLI_WORKLOAD_UPDATE_NOTIFY_DISABLE'] = 'true'
    $envMap['DOTNET_NOLOGO'] = 'true'
    $envMap['MSBuildEnableWorkloadResolver'] = 'false'
    $child = [Diagnostics.Process]::Start($start)
    try {
        $output = $child.StandardOutput.ReadToEndAsync()
        $errors = $child.StandardError.ReadToEndAsync()
        if (!$child.WaitForExit(30000)) {
            $child.Kill()
            throw "Owned SDK command timed out in '$WorkingDirectory': $($start.Arguments)"
        }
        if ($child.ExitCode -ne 0) {
            throw "Owned SDK command failed in '$WorkingDirectory': $($start.Arguments)`n$($output.Result)`n$($errors.Result)"
        }
        $output.Result.Trim()
    } finally { $child.Dispose() }
}

function New-DotnetFixture($Parent, [string] $Name) {
    $handle = New-FixtureDirectory $Parent $Name
    foreach ($dir in @('home', 'scratch', 'feed', 'packages')) { $null = New-FixtureDirectory $handle $dir }
    Write-NewFixtureBytes $handle 'global.json' ([Text.Encoding]::UTF8.GetBytes(
        ('{{"sdk":{{"version":"{0}","rollForward":"disable","allowPrerelease":false}}}}' -f $dotnet.SdkVersion)))
    Write-NewFixtureBytes $handle 'NuGet.Config' ([Text.Encoding]::UTF8.GetBytes(
        '<configuration><packageSources><clear /><add key="Fixture" value="feed" /></packageSources><fallbackPackageFolders><clear /></fallbackPackageFolders></configuration>'))
    New-FixtureProject $handle 'restore-only'
    New-FixtureProject $handle 'debug-release'

    if ((Invoke-FixtureSdk $dotnet.Root @('--version')) -cne $dotnet.SdkVersion) {
        throw "The standard .NET host did not select SDK $($dotnet.SdkVersion)."
    }
    $isolated = @('--disable-build-servers', '-noAutoResponse', '-p:UseSharedCompilation=false',
        '-p:ImportDirectoryBuildProps=false', '-p:ImportDirectoryBuildTargets=false', '-p:ImportDirectoryPackagesProps=false')
    foreach ($project in @($dotnet.RestoreProject, $dotnet.BuildProject)) {
        $null = Invoke-FixtureSdk $project (@('restore', 'Sample.csproj', '--configfile', '..\NuGet.Config', '-p:NuGetAudit=false') + $isolated)
    }
    foreach ($configuration in @('Debug', 'Release')) {
        $null = Invoke-FixtureSdk $dotnet.BuildProject (@('build', 'Sample.csproj', '--configuration', $configuration, '--no-restore') + $isolated)
    }
}

function New-NpmFixture($Parent, [string] $Name) {
    # Same immutable, synthetic local package used by the T16 scanner fixture. All
    # descendants are created exclusively under pinned directories; no CLI is started.
    $project = New-FixtureDirectory $Parent $Name
    $modules = New-FixtureDirectory $project 'node_modules'
    $package = New-FixtureDirectory $modules 'dg5-owned'
    $packed = [Convert]::FromBase64String('H4sIAAAAAAAC/+3TSwrCMBCA4VkL3iHMWuNEkwi9hicIbahVm4Q2Pop4d0GlG12WgiXfZmB2A/MHkx9NaVfhPfmh9Q4GRkRaSvZr/6KIwUZpEkJrkgxICCUFA4IRnNtoGiAa4EgiYv38E3d0praYYVGqpb86W+ACL7ZpK+8wQ8GJEz7mM0gmKfT9dydvCh5vEcbuf7396l+q1P8odp2LexurnLlQs88XpNyTJEkm7wlLSravAAwAAA==')
    $encoding = [Text.Encoding]::ASCII
    $manifest = '{"name":"dg5-root","version":"1.0.0","private":true,"dependencies":{"dg5-owned":"file:dg5-owned-1.0.0.tgz"}}'
    $lockHeader = '{"name":"dg5-root","version":"1.0.0","lockfileVersion":3,"requires":true,"packages":{'
    $rootRecord = '"":{"name":"dg5-root","version":"1.0.0","dependencies":{"dg5-owned":"file:dg5-owned-1.0.0.tgz"}},'
    $locked = '"node_modules/dg5-owned":{"version":"1.0.0","resolved":"file:dg5-owned-1.0.0.tgz","integrity":"sha512-y6G8sWp9mIdkEDyR+z7rpo3ldna6DVWHWXXeXLmwYBXmbrEMj5Dr5FkUxiTpJFQK1+qYRw5pvSJnvQA6D/vTzw=="}'
    $installed = '{"name":"dg5-owned","version":"1.0.0"}' + "`r`n"
    Write-NewFixtureBytes $project 'package.json' ($encoding.GetBytes($manifest))
    Write-NewFixtureBytes $project 'package-lock.json' ($encoding.GetBytes($lockHeader + $rootRecord + $locked + '}}'))
    Write-NewFixtureBytes $project 'dg5-owned-1.0.0.tgz' $packed
    Write-NewFixtureBytes $modules '.package-lock.json' ($encoding.GetBytes($lockHeader + $locked + '}}'))
    Write-NewFixtureBytes $package 'package.json' ($encoding.GetBytes($installed))
    Write-NewFixtureBytes $package 'payload.txt' ($encoding.GetBytes("Synthetic npm payload`r`n"))
}

$native = New-FixtureInterop
$protection = Get-FixtureProtection
$usingStockTemp = !$PSBoundParameters.ContainsKey('TestOnlyTempParent')
$tempParent = if ($usingStockTemp) { $protection.StockTemp } else { $TestOnlyTempParent }
Assert-FixturePath $DeveloperParent
Assert-FixturePath $tempParent
if ($DeveloperParent.Substring(3).Split('\') -icontains 'obj') {
    throw "Refusing a developer path with an obj ancestor: '$DeveloperParent'."
}
Assert-OutsideProtected $DeveloperParent $false
Assert-OutsideProtected $tempParent $usingStockTemp
if ((Test-AtOrBelow $DeveloperParent $tempParent) -or (Test-AtOrBelow $tempParent $DeveloperParent)) {
    throw 'Use separate temp and developer parents (neither under the other).'
}

$tempVolume = Get-FixtureVolume $tempParent.Substring(0, 3)
$devVolume = Get-FixtureVolume $DeveloperParent.Substring(0, 3)
if (!$usingStockTemp) {
    $systemVolume = Get-FixtureVolume $protection.Windows.Substring(0, 3)
    if ($tempVolume -ieq $systemVolume) {
        throw 'The test-only temp parent must be off the system volume.'
    }
    if ($devVolume -ieq $systemVolume -and $IncludeDotnetProjects) {
        throw 'The test-only .NET developer parent must be off the system volume.'
    }
    if ($devVolume -ieq $systemVolume -and $IncludeNpmProject) {
        throw 'The test-only npm developer parent must be off the system volume.'
    }
}
Assert-OutsideProtected $DeveloperParent $false $devVolume
Assert-OutsideProtected $tempParent $usingStockTemp $tempVolume
if ($tempVolume -ieq $devVolume -and ((Test-AtOrBelow $DeveloperParent.Substring(2) $tempParent.Substring(2)) -or
    (Test-AtOrBelow $tempParent.Substring(2) $DeveloperParent.Substring(2)))) {
    throw 'Use separate temp and developer parents (neither under the other on disk).'
}

$runId = [guid]::NewGuid().ToString('N')
$tempName, $devName = "dac-temp-$runId", "dac-dev-$runId"
$longName, $deepName = ('long-' + ('a' * 118)), ('deep-' + ('b' * 118))
$pins = [Collections.Generic.List[Microsoft.Win32.SafeHandles.SafeFileHandle]]::new()
try {
    # Verify both existing parents and all output path classes before creating anything.
    $temp = Open-FixtureParent $tempParent $tempVolume $usingStockTemp
    $dev = Open-FixtureParent $DeveloperParent $devVolume $false -ForPicker
    $tempRoot, $devRoot = "$($temp.Path)\$tempName", "$($dev.Path)\$devName"
    $files = [ordered] @{
        Recycle = "$tempRoot\recycle-restore.tmp"
        PermanentNormal = "$tempRoot\permanent-normal.tmp"
        PermanentLong = "$tempRoot\$longName\$deepName\permanent-long.tmp"
        Cancel = "$tempRoot\cancel.tmp"
        Changed = "$tempRoot\changed-after-scan.tmp"
        Protected = "$tempRoot\config\protected.tmp"
        Recent = "$tempRoot\recent.tmp"
        Neighbor = "$tempRoot\neighbor.txt"
        Draft = "$devRoot\draft-note.txt"
    }
    foreach ($key in $files.Keys) {
        $length = $files[$key].Length
        if (($key -eq 'PermanentLong' -and ($length -le 259 -or $length -gt 1024)) -or
            ($key -ne 'PermanentLong' -and $length -gt 259)) {
            throw "The parent path length cannot produce the requested fixture classes: '$($files[$key])'."
        }
    }

    if ($IncludeNpmProject) {
        $npmName = "dac-npm-$runId"
        $npmProject = "$($dev.Path)\$npmName"
        $npm = [pscustomobject] @{
            Project = $npmProject
            NodeModules = "$npmProject\node_modules"
            Payload = "$npmProject\node_modules\dg5-owned\payload.txt"
        }
        $longNpmPath = "$($npm.NodeModules)\dg5-owned\package.json"
        Assert-FixturePath $longNpmPath
        if ($longNpmPath.Length -gt 259) { throw "The parent path is too long for the npm fixture: '$longNpmPath'." }
    }
    if ($IncludeDotnetProjects) {
        $dotnetName = "dac-dotnet-$runId"
        $dotnetRoot = "$($dev.Path)\$dotnetName"
        $dotnet = [pscustomobject] @{
            SdkVersion = '11.0.100'
            Root = $dotnetRoot
            RestoreProject = "$dotnetRoot\restore-only"
            RestoreObj = "$dotnetRoot\restore-only\obj"
            BuildProject = "$dotnetRoot\debug-release"
            BuildBin = "$dotnetRoot\debug-release\bin"
            BuiltObj = "$dotnetRoot\debug-release\obj"
        }
        $longSdkPath = "$($dotnet.BuiltObj)\Release\net10.0\Sample.GeneratedMSBuildEditorConfig.editorconfig"
        Assert-FixturePath $longSdkPath
        if ($longSdkPath.Length -gt 259) { throw "The parent path is too long for the .NET fixture: '$longSdkPath'." }
        $sdkHost = "$(Get-FixtureKnownFolder ProgramFiles)\dotnet\dotnet.exe"
        if (![IO.File]::Exists($sdkHost)) { throw "Install the pinned x64 .NET SDK in its standard location: '$sdkHost'." }
        New-DotnetFixture $dev.Handle $dotnetName
    }
    if ($IncludeNpmProject) { New-NpmFixture $dev.Handle $npmName }

    $tempHandle = New-FixtureDirectory $temp.Handle $tempName
    $devHandle = New-FixtureDirectory $dev.Handle $devName
    $longHandle = New-FixtureDirectory $tempHandle $longName
    $deepHandle = New-FixtureDirectory $longHandle $deepName
    $protectedHandle = New-FixtureDirectory $tempHandle 'config'
    $now = [datetime]::UtcNow
    foreach ($key in $files.Keys) {
        $parent = switch ($key) {
            'Draft' { $devHandle }
            'PermanentLong' { $deepHandle }
            'Protected' { $protectedHandle }
            default { $tempHandle }
        }
        $lastWrite = if ($key -in @('Recent', 'Draft')) { $now } else { $now.AddDays(-3) }
        $leaf = $files[$key].Substring($files[$key].LastIndexOf('\') + 1)
        $content = [Text.Encoding]::UTF8.GetBytes("DevAICleaner synthetic Desktop acceptance $runId $key`n")
        Write-NewFixtureBytes $parent $leaf $content $lastWrite
    }
    $manifest = [ordered] @{
        RunId = $runId
        TempMode = if ($usingStockTemp) { 'Stock LocalApplicationData\Temp' } else { 'TEST ONLY (not stock Desktop)' }
        TempRoot = $tempRoot
        DeveloperRoot = $devRoot
        Files = $files
    }
    if ($IncludeDotnetProjects) { $manifest['Dotnet'] = $dotnet }
    if ($IncludeNpmProject) { $manifest['Npm'] = $npm }
    [pscustomobject] $manifest
} finally {
    for ($i = $pins.Count - 1; $i -ge 0; --$i) { $pins[$i].Dispose() }
}
