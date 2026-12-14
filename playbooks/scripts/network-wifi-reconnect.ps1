# Reconnects the Wi-Fi adapter to the profile it is using. Runs as the logged-in standard user.
# Safe to run twice. Success is judged from the adapter state, not from netsh text, because netsh
# output is translated on non-English Windows. Profile names come from the value after the colon on
# each line of "netsh wlan show profiles", so no label text is matched. Only a profile name is
# printed: no keys, addresses or SSID details.
$ErrorActionPreference = 'Stop'
$attempts = 8
$pauseSeconds = 2

# Runs a native tool and returns its exit code. Its output is dropped. Stderr is merged, so the
# preference is relaxed: under 'Stop', Windows PowerShell 5.1 turns any stderr line into a
# terminating error.
function Invoke-Native([string]$Name, [string[]]$Arguments) {
    $previous = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    try {
        & $Name @Arguments 2>&1 | Out-Null
        return $LASTEXITCODE
    } finally {
        $ErrorActionPreference = $previous
    }
}

$wifi = @(Get-NetAdapter -Physical -ErrorAction SilentlyContinue |
    Where-Object { $_.PhysicalMediaType -match '802\.11|Wireless' })

if ($wifi.Count -eq 0) {
    Write-Output 'No Wi-Fi adapter; skipped'
    exit 0
}

$adapter = $wifi[0]
$interface = $adapter.Name

if ($adapter.Status -eq 'Disabled' -or $adapter.Status -eq 'Not Present') {
    Write-Output 'Wi-Fi adapter is disabled; skipped'
    exit 0
}

$profileName = $null
if ($adapter.Status -eq 'Up') {
    $connection = Get-NetConnectionProfile -InterfaceIndex $adapter.ifIndex -ErrorAction SilentlyContinue | Select-Object -First 1
    if ($connection) {
        $profileName = $connection.Name
    }
}

if (-not $profileName) {
    $previous = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    try {
        $listing = @(& netsh wlan show profiles interface="$interface" 2>&1 | ForEach-Object { "$_" })
    } finally {
        $ErrorActionPreference = $previous
    }

    $known = @($listing |
        Where-Object { $_ -match '^\s+\S.*?\s:\s(.+?)\s*$' } |
        ForEach-Object { $Matches[1] })
    if ($known.Count -eq 1) {
        $profileName = $known[0]
    }
}

if (-not $profileName) {
    Write-Output 'No Wi-Fi profile to reconnect to; skipped'
    exit 0
}

Write-Output "Reconnecting Wi-Fi profile: $profileName"
$null = Invoke-Native 'netsh' @('wlan', 'disconnect', "interface=$interface")
# Wait for the adapter to drop so a stale "Up" is not mistaken for the reconnect.
for ($i = 0; $i -lt $attempts; $i++) {
    Start-Sleep -Seconds $pauseSeconds
    if ((Get-NetAdapter -Name $interface -ErrorAction SilentlyContinue).Status -ne 'Up') { break }
}

$null = Invoke-Native 'netsh' @('wlan', 'connect', "name=$profileName", "interface=$interface")

$status = $null
for ($i = 0; $i -lt $attempts; $i++) {
    Start-Sleep -Seconds $pauseSeconds
    $status = (Get-NetAdapter -Name $interface -ErrorAction SilentlyContinue).Status
    if ($status -eq 'Up') { break }
}

if ($status -eq 'Up') {
    Write-Output 'Wi-Fi reconnected'
    exit 0
}

Write-Output "Wi-Fi did not reconnect within $($attempts * $pauseSeconds) seconds"
exit 1
