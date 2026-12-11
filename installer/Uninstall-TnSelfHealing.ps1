# Removes TN Self Healing: the task, shortcut, registry key and install folder. Anything already
# gone is fine. Rewst disables the device token itself; this script makes no network call.
#
# Exit codes: 0 removed (or nothing to remove), 1 failed, 2 not elevated, 3 the app is running.
$ErrorActionPreference = 'Stop'

$AppExeName = 'TnSelfHealing.App.exe'
$TaskName = 'TN Self Healing Network Reset'
$ShortcutName = 'TN Self Healing.lnk'
$VendorKey = 'HKLM:\SOFTWARE\ThrottleNet'
$RegistryPath = "$VendorKey\SelfHealing"
$VendorDir = Join-Path $env:ProgramFiles 'ThrottleNet'
$InstallDir = Join-Path $VendorDir 'SelfHealing'

$stage = 'starting'

function Stop-Uninstall([int]$Code, [string]$Message) {
    Write-Output "TNSH_UNINSTALL_FAILED: $Message"
    exit $Code
}

try {
    $stage = 'checking the environment'
    if ([Environment]::Is64BitOperatingSystem -and -not [Environment]::Is64BitProcess) {
        Stop-Uninstall 1 'run this script in 64-bit PowerShell'
    }

    $identity = [Security.Principal.WindowsIdentity]::GetCurrent()
    $principal = New-Object Security.Principal.WindowsPrincipal($identity)
    if (-not ($identity.IsSystem -or $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator))) {
        Stop-Uninstall 2 'must run as SYSTEM or an elevated administrator'
    }

    $installedExe = Join-Path $InstallDir $AppExeName
    $running = Get-Process -Name ([IO.Path]::GetFileNameWithoutExtension($AppExeName)) -ErrorAction SilentlyContinue |
        Where-Object { -not $_.Path -or $_.Path -eq $installedExe }
    if ($running) {
        Stop-Uninstall 3 'app in use, retry later'
    }

    $stage = 'removing the scheduled task'
    $service = New-Object -ComObject 'Schedule.Service'
    $service.Connect()
    $root = $service.GetFolder('\')
    if ($root.GetTasks(1) | Where-Object { $_.Name -eq $TaskName }) {
        $root.DeleteTask($TaskName, 0)
    }

    $stage = 'removing the shortcut'
    Remove-Item -LiteralPath (Join-Path ([Environment]::GetFolderPath('CommonDesktopDirectory')) $ShortcutName) -Force -ErrorAction SilentlyContinue

    $stage = 'removing the registry key'
    if (Test-Path -Path $RegistryPath) {
        Remove-Item -Path $RegistryPath -Recurse -Force
    }

    if ((Test-Path -Path $VendorKey) -and -not (Get-Item -Path $VendorKey).GetSubKeyNames() -and -not (Get-Item -Path $VendorKey).GetValueNames()) {
        Remove-Item -Path $VendorKey -Force
    }

    $stage = 'removing the install folder'
    # This script may be running from inside the folder it deletes.
    Set-Location -LiteralPath $env:windir
    if (Test-Path -LiteralPath $InstallDir) {
        Remove-Item -LiteralPath $InstallDir -Recurse -Force
    }

    if ((Test-Path -LiteralPath $VendorDir) -and -not (Get-ChildItem -LiteralPath $VendorDir -Force)) {
        Remove-Item -LiteralPath $VendorDir -Force
    }

    Write-Output 'TNSH_UNINSTALLED'
    exit 0
} catch {
    Write-Output "TNSH_UNINSTALL_FAILED: failed while $stage - $($_.Exception.Message)"
    exit 1
}
