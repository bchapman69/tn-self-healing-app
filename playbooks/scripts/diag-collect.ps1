# Collects read-only diagnostics for the ticket. Output goes to the ticket, so it holds the
# computer name but no user names, file contents or secrets. Always exits 0.
$ErrorActionPreference = 'Continue'

function Show-Section($name, [scriptblock]$collect) {
    Write-Output "== $name"
    try {
        & $collect
    } catch {
        Write-Output "(unavailable: $($_.Exception.Message))"
    }
}

Show-Section 'Computer' {
    Write-Output "Name: $env:COMPUTERNAME"
}

Show-Section 'Operating system' {
    $os = Get-CimInstance -ClassName Win32_OperatingSystem
    Write-Output "Version: $($os.Caption) $($os.Version) (build $($os.BuildNumber))"
    $uptime = (Get-Date) - $os.LastBootUpTime
    Write-Output ('Uptime: {0}d {1}h {2}m' -f $uptime.Days, $uptime.Hours, $uptime.Minutes)
}

Show-Section 'System drive' {
    $disk = Get-CimInstance -ClassName Win32_LogicalDisk -Filter "DeviceID='$env:SystemDrive'"
    Write-Output ('{0} free {1} GB of {2} GB' -f $disk.DeviceID, [math]::Round($disk.FreeSpace / 1GB, 1), [math]::Round($disk.Size / 1GB, 1))
}

Show-Section 'Network adapters' {
    $addresses = Get-NetIPAddress -AddressFamily IPv4 -ErrorAction SilentlyContinue
    foreach ($adapter in Get-NetAdapter) {
        $ipv4 = ($addresses | Where-Object { $_.InterfaceIndex -eq $adapter.ifIndex } | ForEach-Object { $_.IPAddress }) -join ', '
        Write-Output "$($adapter.Name): $($adapter.Status), IPv4 $ipv4"
    }
}

Show-Section 'Default gateway' {
    $routes = Get-NetRoute -DestinationPrefix '0.0.0.0/0' -ErrorAction SilentlyContinue
    foreach ($route in $routes) {
        Write-Output $route.NextHop
    }
}

Show-Section 'DNS servers' {
    foreach ($entry in Get-DnsClientServerAddress -AddressFamily IPv4) {
        if ($entry.ServerAddresses) {
            Write-Output "$($entry.InterfaceAlias): $($entry.ServerAddresses -join ', ')"
        }
    }
}

Show-Section 'Rewst host' {
    # Only the base URL is read from the install's registry key, never the device token.
    $url = (Get-ItemProperty -Path 'HKLM:\SOFTWARE\ThrottleNet\SelfHealing' -Name 'RewstBaseUrl' -ErrorAction Stop).RewstBaseUrl
    $rewstHost = ([Uri]$url).Host
    try {
        $null = [System.Net.Dns]::GetHostAddresses($rewstHost)
        Write-Output "$rewstHost resolves"
    } catch {
        Write-Output "$rewstHost does not resolve"
    }
}

exit 0
