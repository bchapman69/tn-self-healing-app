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

AfterAll {
    Remove-Variable -Name tnshAdapterList, tnshStatuses, tnshAdapterCalls, tnshNetshCalls -Scope Global -ErrorAction SilentlyContinue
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

        # The first Get-NetAdapter call is the script's adapter search and returns the list set here.
        # Every later call is a status poll and returns the next entry of $Statuses, repeating the last.
        # Calls are told apart by their order, not by parameter binding, so the mock does not depend on
        # how Pester binds parameters on a given PowerShell version. State is global because the mock
        # body runs outside the test's script scope.
        function Set-AdapterSequence($List, [string[]]$Statuses) {
            $global:tnshAdapterList = $List
            $global:tnshStatuses = $Statuses
            $global:tnshAdapterCalls = 0
            Mock Get-NetAdapter {
                $global:tnshAdapterCalls++
                if ($global:tnshAdapterCalls -eq 1) { return $global:tnshAdapterList }
                $index = [math]::Min($global:tnshAdapterCalls - 2, $global:tnshStatuses.Count - 1)
                [pscustomobject]@{ Name = 'Wi-Fi'; ifIndex = 7; Status = $global:tnshStatuses[$index]; PhysicalMediaType = 'Native 802.11' }
            }
        }

        function Get-Why($Result) {
            "script output: [$($Result.Output)]; adapter calls: $($global:tnshAdapterCalls); netsh calls: [$($global:tnshNetshCalls -join ' | ')]"
        }
    }

    BeforeEach {
        $global:tnshNetshCalls = @()
        Mock Start-Sleep { }
        Mock netsh { $global:tnshNetshCalls += "$args"; $global:LASTEXITCODE = 0 }
    }

    It 'skips with exit 0 on a PC with no Wi-Fi adapter' {
        Set-AdapterSequence ([pscustomobject]@{ Name = 'Ethernet'; ifIndex = 3; Status = 'Up'; PhysicalMediaType = '802.3' }) @('Up')
        $result = Invoke-NetworkScript $wifiScript
        $result.ExitCode | Should -Be 0 -Because (Get-Why $result)
        $result.Output | Should -Match 'No Wi-Fi adapter; skipped'
        $global:tnshNetshCalls.Count | Should -Be 0
    }

    It 'disconnects and reconnects the connected profile, then exits 0 once the adapter is up' {
        Set-AdapterSequence (& $wifiAdapter 'Up') @('Disconnected', 'Up')
        Mock Get-NetConnectionProfile { [pscustomobject]@{ Name = 'OfficeWifi' } }
        $result = Invoke-NetworkScript $wifiScript
        $result.ExitCode | Should -Be 0 -Because (Get-Why $result)
        $result.Output | Should -Match 'OfficeWifi'
        $result.Output | Should -Match 'Wi-Fi reconnected'
        @($global:tnshNetshCalls | Where-Object { $_ -match 'disconnect' }).Count | Should -Be 1 -Because (Get-Why $result)
        @($global:tnshNetshCalls | Where-Object { $_ -match 'connect' -and $_ -notmatch 'disconnect' -and $_ -match 'OfficeWifi' }).Count | Should -Be 1 -Because (Get-Why $result)
    }

    It 'skips with exit 0 when the adapter is not connected and has no single known profile' {
        Set-AdapterSequence (& $wifiAdapter 'Disconnected') @('Disconnected')
        Mock netsh {
            $global:tnshNetshCalls += "$args"
            $global:LASTEXITCODE = 0
            'Profiles on interface Wi-Fi:'; ''; '    All User Profile     : HomeA'; '    All User Profile     : HomeB'
        }
        $result = Invoke-NetworkScript $wifiScript
        $result.ExitCode | Should -Be 0 -Because (Get-Why $result)
        $result.Output | Should -Match 'No Wi-Fi profile to reconnect to'
        @($global:tnshNetshCalls | Where-Object { $_ -match 'connect' }).Count | Should -Be 0 -Because (Get-Why $result)
    }

    It 'reconnects the only known profile when the adapter is disconnected' {
        Set-AdapterSequence (& $wifiAdapter 'Disconnected') @('Disconnected', 'Up')
        Mock netsh {
            $global:tnshNetshCalls += "$args"
            $global:LASTEXITCODE = 0
            'Profiles on interface Wi-Fi:'; ''; '    All User Profile     : HomeOnly'
        }
        $result = Invoke-NetworkScript $wifiScript
        $result.ExitCode | Should -Be 0 -Because (Get-Why $result)
        $result.Output | Should -Match 'HomeOnly'
        @($global:tnshNetshCalls | Where-Object { $_ -match 'connect' -and $_ -notmatch 'disconnect' -and $_ -match 'HomeOnly' }).Count | Should -Be 1 -Because (Get-Why $result)
    }

    It 'judges by adapter state when netsh writes to stderr' {
        Set-AdapterSequence (& $wifiAdapter 'Up') @('Disconnected', 'Up')
        Mock Get-NetConnectionProfile { [pscustomobject]@{ Name = 'OfficeWifi' } }
        Mock netsh { Write-Error 'The wireless interface is not ready.'; $global:LASTEXITCODE = 1 }
        $result = Invoke-NetworkScript $wifiScript
        $result.ExitCode | Should -Be 0 -Because (Get-Why $result)
        $result.Output | Should -Match 'Wi-Fi reconnected'
    }

    It 'does not die when the profile listing writes to stderr' {
        Set-AdapterSequence (& $wifiAdapter 'Disconnected') @('Disconnected')
        Mock netsh { Write-Error 'The Wireless AutoConfig Service is not running.'; $global:LASTEXITCODE = 1 }
        $result = Invoke-NetworkScript $wifiScript
        $result.ExitCode | Should -Be 0 -Because (Get-Why $result)
        $result.Output | Should -Match 'No Wi-Fi profile to reconnect to'
    }

    It 'exits non-zero when the adapter never comes back' {
        Set-AdapterSequence (& $wifiAdapter 'Up') @('Disconnected')
        Mock Get-NetConnectionProfile { [pscustomobject]@{ Name = 'OfficeWifi' } }
        $result = Invoke-NetworkScript $wifiScript
        $result.ExitCode | Should -Not -Be 0 -Because (Get-Why $result)
        $result.Output | Should -Match 'did not reconnect'
    }

    It 'prints no IP or MAC address and never asks netsh for a key' {
        Set-AdapterSequence (& $wifiAdapter 'Up') @('Disconnected', 'Up')
        Mock Get-NetConnectionProfile { [pscustomobject]@{ Name = 'OfficeWifi' } }
        $result = Invoke-NetworkScript $wifiScript
        $result.Output | Should -Not -Match '\b\d{1,3}(\.\d{1,3}){3}\b'
        $result.Output | Should -Not -Match '\b[0-9A-Fa-f]{2}([:-][0-9A-Fa-f]{2}){5}\b'
        @($global:tnshNetshCalls | Where-Object { $_ -match 'key' }).Count | Should -Be 0 -Because (Get-Why $result)
    }
}
