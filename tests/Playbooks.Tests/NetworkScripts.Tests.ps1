# Behaviour of network-dns-flush.ps1 and network-wifi-reconnect.ps1 with the Windows network
# commands mocked. The scripts run through the call operator, so their exit codes come back in
# $LASTEXITCODE. The static rules for every script are in PlaybookScripts.Tests.ps1.

BeforeAll {
    $script:dnsScript = (Resolve-Path (Join-Path $PSScriptRoot '..\..\playbooks\scripts\network-dns-flush.ps1')).Path
    $script:wifiScript = (Resolve-Path (Join-Path $PSScriptRoot '..\..\playbooks\scripts\network-wifi-reconnect.ps1')).Path

    function Invoke-NetworkScript([string]$Path) {
        $global:LASTEXITCODE = 0
        $lines = @(& $Path 6>&1 | ForEach-Object { "$_" })
        $exit = $LASTEXITCODE
        [pscustomobject]@{ ExitCode = $exit; Output = ($lines -join "`n") }
    }
}

Describe 'network-dns-flush.ps1' {
    It 'exits 0 and reports the flush when Clear-DnsClientCache works' {
        Mock Clear-DnsClientCache { }
        Mock ipconfig { }
        $result = Invoke-NetworkScript $dnsScript
        $result.ExitCode | Should -Be 0
        $result.Output | Should -Match 'DNS cache flushed'
        Should -Invoke ipconfig -Times 0 -Exactly
    }

    It 'falls back to ipconfig when the cmdlet is refused' {
        Mock Clear-DnsClientCache { throw 'Access is denied' }
        Mock ipconfig { $global:LASTEXITCODE = 0 }
        $result = Invoke-NetworkScript $dnsScript
        $result.ExitCode | Should -Be 0
        $result.Output | Should -Match 'ipconfig /flushdns\)'
        Should -Invoke ipconfig -Times 1 -Exactly
    }

    It 'survives native stderr output: still exits 0 with the not-flushed line' {
        Mock Clear-DnsClientCache { throw 'Access is denied' }
        Mock ipconfig { Write-Error 'The requested operation requires elevation.'; $global:LASTEXITCODE = 1 }
        $result = Invoke-NetworkScript $dnsScript
        $result.ExitCode | Should -Be 0
        $result.Output | Should -Match 'not flushed'
    }

    It 'says so and still exits 0 when neither works' {
        Mock Clear-DnsClientCache { throw 'Access is denied' }
        Mock ipconfig { $global:LASTEXITCODE = 1 }
        $result = Invoke-NetworkScript $dnsScript
        $result.ExitCode | Should -Be 0
        $result.Output | Should -Match 'not flushed'
    }
}

Describe 'network-wifi-reconnect.ps1' {
    BeforeAll {
        $script:wifiAdapter = { param($Status) [pscustomobject]@{ Name = 'Wi-Fi'; ifIndex = 7; Status = $Status; PhysicalMediaType = 'Native 802.11' } }
    }

    BeforeEach {
        Mock Start-Sleep { }
        Mock netsh { $global:LASTEXITCODE = 0 }
    }

    It 'skips with exit 0 on a PC with no Wi-Fi adapter' {
        Mock Get-NetAdapter { [pscustomobject]@{ Name = 'Ethernet'; ifIndex = 3; Status = 'Up'; PhysicalMediaType = '802.3' } }
        $result = Invoke-NetworkScript $wifiScript
        $result.ExitCode | Should -Be 0
        $result.Output | Should -Match 'No Wi-Fi adapter; skipped'
        Should -Invoke netsh -Times 0 -Exactly
    }

    It 'disconnects and reconnects the connected profile, then exits 0 once the adapter is up' {
        $script:polls = 0
        Mock Get-NetAdapter {
            if ($PSBoundParameters.ContainsKey('Name')) {
                $script:polls++
                # First poll: dropped after the disconnect. Later polls: back up.
                & $wifiAdapter $(if ($script:polls -le 1) { 'Disconnected' } else { 'Up' })
            } else {
                & $wifiAdapter 'Up'
            }
        }
        Mock Get-NetConnectionProfile { [pscustomobject]@{ Name = 'OfficeWifi' } }
        $result = Invoke-NetworkScript $wifiScript
        $result.ExitCode | Should -Be 0
        $result.Output | Should -Match 'OfficeWifi'
        $result.Output | Should -Match 'Wi-Fi reconnected'
        Should -Invoke netsh -Times 1 -Exactly -ParameterFilter { "$args" -match 'disconnect' }
        Should -Invoke netsh -Times 1 -Exactly -ParameterFilter { "$args" -match 'connect' -and "$args" -match 'OfficeWifi' -and "$args" -notmatch 'disconnect' }
    }

    It 'skips with exit 0 when the adapter is not connected and has no single known profile' {
        Mock Get-NetAdapter { & $wifiAdapter 'Disconnected' }
        Mock netsh { $global:LASTEXITCODE = 0; 'Profiles on interface Wi-Fi:'; ''; '    All User Profile     : HomeA'; '    All User Profile     : HomeB' }
        $result = Invoke-NetworkScript $wifiScript
        $result.ExitCode | Should -Be 0
        $result.Output | Should -Match 'No Wi-Fi profile to reconnect to'
        Should -Invoke netsh -Times 0 -Exactly -ParameterFilter { "$args" -match 'connect' }
    }

    It 'reconnects the only known profile when the adapter is disconnected' {
        $script:polls = 0
        Mock Get-NetAdapter {
            if ($PSBoundParameters.ContainsKey('Name')) {
                $script:polls++
                & $wifiAdapter $(if ($script:polls -le 1) { 'Disconnected' } else { 'Up' })
            } else {
                & $wifiAdapter 'Disconnected'
            }
        }
        Mock netsh {
            $global:LASTEXITCODE = 0
            if ("$args" -match 'show') { 'Profiles on interface Wi-Fi:'; ''; '    All User Profile     : HomeOnly' }
        }
        $result = Invoke-NetworkScript $wifiScript
        $result.ExitCode | Should -Be 0
        $result.Output | Should -Match 'HomeOnly'
        Should -Invoke netsh -Times 1 -Exactly -ParameterFilter { "$args" -match 'connect' -and "$args" -match 'HomeOnly' -and "$args" -notmatch 'disconnect' }
    }

    It 'judges by adapter state when netsh writes to stderr' {
        $script:polls = 0
        Mock Get-NetAdapter {
            if ($PSBoundParameters.ContainsKey('Name')) {
                $script:polls++
                & $wifiAdapter $(if ($script:polls -le 1) { 'Disconnected' } else { 'Up' })
            } else {
                & $wifiAdapter 'Up'
            }
        }
        Mock Get-NetConnectionProfile { [pscustomobject]@{ Name = 'OfficeWifi' } }
        Mock netsh { Write-Error 'The wireless interface is not ready.'; $global:LASTEXITCODE = 1 }
        $result = Invoke-NetworkScript $wifiScript
        $result.ExitCode | Should -Be 0
        $result.Output | Should -Match 'Wi-Fi reconnected'
    }

    It 'does not die when the profile listing writes to stderr' {
        Mock Get-NetAdapter { & $wifiAdapter 'Disconnected' }
        Mock netsh { Write-Error 'The Wireless AutoConfig Service is not running.'; $global:LASTEXITCODE = 1 }
        $result = Invoke-NetworkScript $wifiScript
        $result.ExitCode | Should -Be 0
        $result.Output | Should -Match 'No Wi-Fi profile to reconnect to'
    }

    It 'exits non-zero when the adapter never comes back' {
        Mock Get-NetAdapter {
            if ($PSBoundParameters.ContainsKey('Name')) { & $wifiAdapter 'Disconnected' } else { & $wifiAdapter 'Up' }
        }
        Mock Get-NetConnectionProfile { [pscustomobject]@{ Name = 'OfficeWifi' } }
        $result = Invoke-NetworkScript $wifiScript
        $result.ExitCode | Should -Not -Be 0
        $result.Output | Should -Match 'did not reconnect'
    }

    It 'prints no IP or MAC address and never asks netsh for a key' {
        $script:polls = 0
        Mock Get-NetAdapter {
            if ($PSBoundParameters.ContainsKey('Name')) {
                $script:polls++
                & $wifiAdapter $(if ($script:polls -le 1) { 'Disconnected' } else { 'Up' })
            } else {
                & $wifiAdapter 'Up'
            }
        }
        Mock Get-NetConnectionProfile { [pscustomobject]@{ Name = 'OfficeWifi' } }
        $result = Invoke-NetworkScript $wifiScript
        $result.Output | Should -Not -Match '\b\d{1,3}(\.\d{1,3}){3}\b'
        $result.Output | Should -Not -Match '\b[0-9A-Fa-f]{2}([:-][0-9A-Fa-f]{2}){5}\b'
        Should -Invoke netsh -Times 0 -Exactly -ParameterFilter { "$args" -match 'key' }
    }
}
