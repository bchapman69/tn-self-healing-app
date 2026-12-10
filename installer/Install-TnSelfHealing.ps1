# Installs or updates TN Self Healing. Rewst starts it through Ninja as SYSTEM; the package is this
# script's own folder (exe, scripts\, NetworkReset.ps1, Uninstall-TnSelfHealing.ps1).
#
# Exit codes: 0 installed, 1 failed, 2 not elevated, 3 the app is running (retry later).
# The device token is never written to output, files or the task; the registry is its only home.
param(
    [Parameter(Mandatory)][ValidateNotNullOrEmpty()][string]$DeviceToken,
    [Parameter(Mandatory)][ValidateNotNullOrEmpty()][string]$RewstBaseUrl,
    [string]$SupportPhone = '',
    [string]$LogMeInPath = ''
)

$ErrorActionPreference = 'Stop'

$AppExeName = 'TnSelfHealing.App.exe'
$TaskName = 'TN Self Healing Network Reset'
$ShortcutName = 'TN Self Healing.lnk'
$RegistryPath = 'HKLM:\SOFTWARE\ThrottleNet\SelfHealing'
$InstallDir = Join-Path $env:ProgramFiles 'ThrottleNet\SelfHealing'

# Everyone may read and run the task; only SYSTEM and administrators may change or delete it.
# FRFX = file read + execute: Read and Run, no write, delete or change-permissions rights.
$TaskSddl = 'D:(A;;FA;;;BA)(A;;FA;;;SY)(A;;FRFX;;;AU)'

$stage = 'starting'

function Stop-Install([int]$Code, [string]$Message) {
    Write-Output "TNSH_INSTALL_FAILED: $Message"
    exit $Code
}

function New-Sid([string]$Value) {
    New-Object System.Security.Principal.SecurityIdentifier($Value)
}

try {
    $stage = 'checking the environment'
    if ([Environment]::Is64BitOperatingSystem -and -not [Environment]::Is64BitProcess) {
        # A 32-bit host would write to the WOW6432Node registry and the x86 Program Files.
        Stop-Install 1 'run this script in 64-bit PowerShell'
    }

    $identity = [Security.Principal.WindowsIdentity]::GetCurrent()
    $principal = New-Object Security.Principal.WindowsPrincipal($identity)
    if (-not ($identity.IsSystem -or $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator))) {
        Stop-Install 2 'must run as SYSTEM or an elevated administrator'
    }

    $baseUri = $null
    if (-not ([Uri]::TryCreate($RewstBaseUrl, [UriKind]::Absolute, [ref]$baseUri) -and $baseUri.Scheme -eq 'https')) {
        Stop-Install 1 'RewstBaseUrl must be a valid https:// URL'
    }

    $packageExe = Join-Path $PSScriptRoot $AppExeName
    if (-not (Test-Path -LiteralPath $packageExe -PathType Leaf)) {
        Stop-Install 1 "$AppExeName is not in the package folder"
    }

    if (-not (Test-Path -LiteralPath (Join-Path $PSScriptRoot 'NetworkReset.ps1') -PathType Leaf)) {
        Stop-Install 1 'NetworkReset.ps1 is not in the package folder'
    }

    $installedExe = Join-Path $InstallDir $AppExeName
    $running = Get-Process -Name ([IO.Path]::GetFileNameWithoutExtension($AppExeName)) -ErrorAction SilentlyContinue |
        Where-Object { -not $_.Path -or $_.Path -eq $installedExe }
    if ($running) {
        # Never end a user's session to update; Rewst retries.
        Stop-Install 3 'app in use, retry later'
    }

    # The process check above can miss a late launch, or a file held open by something else. An exclusive
    # open of the exe, before anything is changed, turns that into "app in use" instead of a half-updated
    # install (old scripts removed, new ones not yet complete). It is cheaper than staging and swapping a
    # folder that carries its own ACL and the logs.
    if (Test-Path -LiteralPath $installedExe) {
        try {
            [IO.File]::Open($installedExe, 'Open', 'ReadWrite', 'None').Dispose()
        } catch [IO.IOException] {
            Stop-Install 3 'app in use, retry later'
        }
    }

    $stage = 'copying files'
    New-Item -ItemType Directory -Path $InstallDir -Force | Out-Null

    # Inheritance off and only these entries, set before the copy so every file is created with them.
    $acl = Get-Acl -LiteralPath $InstallDir
    $acl.SetAccessRuleProtection($true, $false)
    foreach ($rule in @($acl.Access)) { [void]$acl.RemoveAccessRule($rule) }
    $inherit = [Security.AccessControl.InheritanceFlags]'ContainerInherit, ObjectInherit'
    $none = [Security.AccessControl.PropagationFlags]::None
    foreach ($entry in @(
            @('S-1-5-32-544', 'FullControl'),
            @('S-1-5-18', 'FullControl'),
            @('S-1-5-32-545', 'ReadAndExecute'))) {
        $acl.AddAccessRule((New-Object Security.AccessControl.FileSystemAccessRule((New-Sid $entry[0]), $entry[1], $inherit, $none, 'Allow')))
    }
    Set-Acl -LiteralPath $InstallDir -AclObject $acl

    if ((Resolve-Path -LiteralPath $PSScriptRoot).Path.TrimEnd('\') -ne (Resolve-Path -LiteralPath $InstallDir).Path.TrimEnd('\')) {
        # A script removed from the package must not linger from an older install.
        Remove-Item -LiteralPath (Join-Path $InstallDir 'scripts') -Recurse -Force -ErrorAction SilentlyContinue
        Get-ChildItem -LiteralPath $PSScriptRoot -Force | Copy-Item -Destination $InstallDir -Recurse -Force
    }

    # The network reset task logs here: readable by users, writable only by SYSTEM and administrators.
    New-Item -ItemType Directory -Path (Join-Path $InstallDir 'logs') -Force | Out-Null

    $stage = 'writing the registry key'
    New-Item -Path $RegistryPath -Force | Out-Null
    $values = @{ DeviceToken = $DeviceToken; RewstBaseUrl = $RewstBaseUrl; SupportPhone = $SupportPhone; LogMeInPath = $LogMeInPath }
    foreach ($name in $values.Keys) {
        if ([string]::IsNullOrWhiteSpace($values[$name])) {
            Remove-ItemProperty -Path $RegistryPath -Name $name -ErrorAction SilentlyContinue
        } else {
            New-ItemProperty -Path $RegistryPath -Name $name -Value $values[$name] -PropertyType String -Force | Out-Null
        }
    }

    $keyAcl = Get-Acl -Path $RegistryPath
    $keyAcl.SetAccessRuleProtection($true, $false)
    foreach ($rule in @($keyAcl.Access)) { [void]$keyAcl.RemoveAccessRule($rule) }
    foreach ($entry in @(
            @('S-1-5-32-544', 'FullControl'),
            @('S-1-5-18', 'FullControl'),
            @('S-1-5-32-545', 'ReadKey'))) {
        $keyAcl.AddAccessRule((New-Object Security.AccessControl.RegistryAccessRule((New-Sid $entry[0]), $entry[1], 'ContainerInherit', $none, 'Allow')))
    }
    Set-Acl -Path $RegistryPath -AclObject $keyAcl

    $stage = 'registering the scheduled task'
    $resetScript = Join-Path $InstallDir 'NetworkReset.ps1'
    $powershell = Join-Path $env:windir 'System32\WindowsPowerShell\v1.0\powershell.exe'
    $arguments = '-NoProfile -NonInteractive -ExecutionPolicy Bypass -File "' + $resetScript + '"'
    $taskXml = @"
<?xml version="1.0" encoding="UTF-16"?>
<Task version="1.2" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
  <RegistrationInfo>
    <Description>Offline network reset for TN Self Healing. Runs only when started on demand.</Description>
  </RegistrationInfo>
  <Principals>
    <Principal id="Author">
      <UserId>S-1-5-18</UserId>
      <RunLevel>HighestAvailable</RunLevel>
    </Principal>
  </Principals>
  <Settings>
    <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>
    <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>
    <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>
    <AllowHardTerminate>true</AllowHardTerminate>
    <StartWhenAvailable>false</StartWhenAvailable>
    <RunOnlyIfNetworkAvailable>false</RunOnlyIfNetworkAvailable>
    <AllowStartOnDemand>true</AllowStartOnDemand>
    <Enabled>true</Enabled>
    <Hidden>false</Hidden>
    <ExecutionTimeLimit>PT15M</ExecutionTimeLimit>
    <Priority>7</Priority>
  </Settings>
  <Actions Context="Author">
    <Exec>
      <Command>$([Security.SecurityElement]::Escape($powershell))</Command>
      <Arguments>$([Security.SecurityElement]::Escape($arguments))</Arguments>
    </Exec>
  </Actions>
</Task>
"@

    $service = New-Object -ComObject 'Schedule.Service'
    $service.Connect()
    $root = $service.GetFolder('\')
    $existing = $root.GetTasks(1) | Where-Object { $_.Name -eq $TaskName }
    if ($existing) {
        # Replacing, not updating, so the security descriptor below is applied afresh.
        $root.DeleteTask($TaskName, 0)
    }

    # 6 = create or update, 5 = run as a service account (SYSTEM), no password.
    [void]$root.RegisterTask($TaskName, $taskXml, 6, 'SYSTEM', $null, 5, $TaskSddl)

    $stage = 'creating the shortcut'
    $shortcutPath = Join-Path ([Environment]::GetFolderPath('CommonDesktopDirectory')) $ShortcutName
    $shell = New-Object -ComObject WScript.Shell
    $shortcut = $shell.CreateShortcut($shortcutPath)
    $shortcut.TargetPath = $installedExe
    $shortcut.WorkingDirectory = $InstallDir
    $shortcut.Description = 'TN Self Healing'
    $shortcut.Save()

    $stage = 'reading the installed version'
    $info = (Get-Item -LiteralPath $installedExe).VersionInfo
    $version = '{0}.{1}.{2}.{3}' -f $info.FileMajorPart, $info.FileMinorPart, $info.FileBuildPart, $info.FilePrivatePart
    Write-Output "TNSH_INSTALLED_VERSION=$version"
    exit 0
} catch {
    if ($stage -eq 'copying files' -and $_.Exception -is [IO.IOException]) {
        # The exe was locked after the check: the app was started meanwhile.
        Write-Output 'TNSH_INSTALL_FAILED: app in use, retry later'
        exit 3
    }

    $detail = $_.Exception.Message.Replace($DeviceToken, '***')
    Write-Output "TNSH_INSTALL_FAILED: failed while $stage - $detail"
    exit 1
}
