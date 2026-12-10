# NetworkReset.ps1 with every adapter and native call mocked: the runner's real network is never touched.

BeforeAll {
    $script:resetScript = (Resolve-Path (Join-Path $PSScriptRoot '..\..\installer\NetworkReset.ps1')).Path
    . $script:resetScript
    $script:system32 = Join-Path $env:windir 'System32'
    $script:linePattern = '^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2} \[(INFO|ERROR)\] .+$'

    # Runs the reset and splits the stream into log lines and the exit code (the last object).
    function Invoke-Reset {
        $items = @(Invoke-NetworkReset -LogDirectory $script:logDirectory)
        [pscustomobject]@{
            ExitCode = $items[-1]
            Lines    = @($items | Select-Object -SkipLast 1)
        }
    }
}

Describe 'NetworkReset.ps1' {
    BeforeEach {
        $script:calls = [System.Collections.Generic.List[string]]::new()
        $script:nativeResults = @{}
        $script:logDirectory = Join-Path $TestDrive ('logs-' + [guid]::NewGuid().ToString('N'))

        Mock Get-NetAdapter {
            @(
                [pscustomobject]@{ Name = 'Ethernet'; Status = 'Up' },
                [pscustomobject]@{ Name = 'Wi-Fi'; Status = 'Disconnected' },
                [pscustomobject]@{ Name = 'Old NIC'; Status = 'Disabled' },
                [pscustomobject]@{ Name = 'Ghost NIC'; Status = 'Not Present' }
            )
        }
        Mock Restart-NetAdapter { $script:calls.Add("restart $Name") }
        Mock Start-Sleep { $script:calls.Add('sleep') }
        Mock Invoke-Native {
            $text = "$([IO.Path]::GetFileName($FilePath)) $($Arguments -join ' ')"
            $script:calls.Add($text)
            if ($script:nativeResults.ContainsKey($text)) { $script:nativeResults[$text] } else { 0 }
        }
    }

    It 'restarts enabled physical adapters, then releases, renews, flushes DNS and resets Winsock, in that order' {
        $result = Invoke-Reset

        $result.ExitCode | Should -Be 0
        $script:calls -join '|' | Should -Be 'restart Ethernet|restart Wi-Fi|sleep|ipconfig.exe /release|ipconfig.exe /renew|ipconfig.exe /flushdns|netsh.exe winsock reset'
    }

    It 'calls the native tools by full System32 path' {
        Invoke-Reset | Out-Null

        Should -Invoke Invoke-Native -Times 4 -Exactly -ParameterFilter { $FilePath -like "$script:system32\*.exe" }
    }

    It 'exits 0 and still runs the other steps when there are no physical adapters' {
        Mock Get-NetAdapter { @() }

        $result = Invoke-Reset

        $result.ExitCode | Should -Be 0
        $result.Lines -join "`n" | Should -Match 'No enabled physical adapters'
        $script:calls -join '|' | Should -Be 'ipconfig.exe /release|ipconfig.exe /renew|ipconfig.exe /flushdns|netsh.exe winsock reset'
    }

    It 'runs every later step after a failed one and exits 1' {
        $script:nativeResults['ipconfig.exe /renew'] = 1

        $result = Invoke-Reset

        $result.ExitCode | Should -Be 1
        $script:calls | Should -Contain 'ipconfig.exe /flushdns'
        $script:calls | Should -Contain 'netsh.exe winsock reset'
        $result.Lines -join "`n" | Should -Match '\[ERROR\] ipconfig\.exe /renew failed with exit code 1'
    }

    It 'exits 1 when an adapter will not restart, and carries on with the other adapter and steps' {
        Mock Restart-NetAdapter {
            $script:calls.Add("restart $Name")
            if ($Name -eq 'Ethernet') { throw 'adapter busy' }
        }

        $result = Invoke-Reset

        $result.ExitCode | Should -Be 1
        $script:calls | Should -Contain 'restart Wi-Fi'
        $script:calls | Should -Contain 'netsh.exe winsock reset'
        $result.Lines -join "`n" | Should -Match 'Could not restart adapter Ethernet: adapter busy'
    }

    It 'exits 1 when the adapters cannot be listed' {
        Mock Get-NetAdapter { throw 'no CIM' }

        $result = Invoke-Reset

        $result.ExitCode | Should -Be 1
        $script:calls | Should -Contain 'ipconfig.exe /release'
    }

    It 'writes every line as "yyyy-MM-ddTHH:mm:ss [LEVEL] message" to stdout and to the same text in the log file' {
        $script:nativeResults['ipconfig.exe /renew'] = 1

        $result = Invoke-Reset

        $result.Lines.Count | Should -BeGreaterThan 5
        foreach ($line in $result.Lines) { $line | Should -Match $script:linePattern }
        $logged = @(Get-Content -LiteralPath (Join-Path $script:logDirectory 'network-reset.log'))
        ($logged -join "`n") | Should -Be ($result.Lines -join "`n")
    }

    It 'creates the log folder when it is missing and appends on a second run' {
        Invoke-Reset | Out-Null
        $first = @(Get-Content -LiteralPath (Join-Path $script:logDirectory 'network-reset.log')).Count

        $second = Invoke-Reset

        $second.ExitCode | Should -Be 0
        @(Get-Content -LiteralPath (Join-Path $script:logDirectory 'network-reset.log')).Count | Should -Be ($first * 2)
    }

    It 'says the Winsock reset needs a restart, and does not restart the PC' {
        $result = Invoke-Reset

        $result.Lines -join "`n" | Should -Match 'Restart the PC to finish the Winsock reset\. It was not restarted\.'
        $script:calls -join '|' | Should -Not -Match 'shutdown|Restart-Computer'
    }

    It 'gives no restart notice when the Winsock reset itself failed' {
        $script:nativeResults['netsh.exe winsock reset'] = 1

        $result = Invoke-Reset

        $result.ExitCode | Should -Be 1
        $result.Lines -join "`n" | Should -Not -Match 'Restart the PC'
    }
}

Describe 'NetworkReset.ps1 source' {
    BeforeAll {
        $tokens = $null
        $parseErrors = $null
        $ast = [System.Management.Automation.Language.Parser]::ParseFile($script:resetScript, [ref]$tokens, [ref]$parseErrors)
    }

    It 'takes no parameters' {
        $ast.ParamBlock | Should -BeNullOrEmpty
    }

    It 'never calls Restart-Computer, shutdown or an elevated reboot' {
        $names = @($ast.FindAll({ param($node) $node -is [System.Management.Automation.Language.CommandAst] }, $true) | ForEach-Object { $_.GetCommandName() })
        $names | Should -Not -Contain 'Restart-Computer'
        $names | Should -Not -Contain 'shutdown'
        $names | Should -Not -Contain 'shutdown.exe'
    }

    It 'reads no user-writable location' {
        $variables = @($ast.FindAll({ param($node) $node -is [System.Management.Automation.Language.VariableExpressionAst] }, $true) |
            ForEach-Object { $_.VariablePath.UserPath } |
            Where-Object { $_ -match '^env:(TEMP|TMP|USERPROFILE|APPDATA|LOCALAPPDATA|ProgramData|HOMEPATH|HOMEDRIVE)$' -or $_ -eq 'HOME' })
        $variables.Count | Should -Be 0
        $strings = @($ast.FindAll({ param($node) $node -is [System.Management.Automation.Language.StringConstantExpressionAst] }, $true) |
            ForEach-Object { $_.Value } |
            Where-Object { $_ -match 'ProgramData|AppData|\\Users\\|%TEMP%' })
        $strings.Count | Should -Be 0
    }
}
