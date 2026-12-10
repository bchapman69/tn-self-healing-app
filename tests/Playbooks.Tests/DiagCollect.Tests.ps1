# Runs playbooks/scripts/diag-collect.ps1 for real, as Windows PowerShell 5.1, the way the app's runner does.

BeforeAll {
    $script:diagScript = (Resolve-Path (Join-Path $PSScriptRoot '..\..\playbooks\scripts\diag-collect.ps1')).Path
    $script:powershell = Join-Path $env:windir 'System32\WindowsPowerShell\v1.0\powershell.exe'
    $script:maxOutput = 4000
    $script:fakeToken = 'tnsh-test-token-' + [guid]::NewGuid().ToString('N')
    $script:keyPath = 'HKLM:\SOFTWARE\ThrottleNet\SelfHealing'
    $script:registryPath = 'HKEY_LOCAL_MACHINE\SOFTWARE\ThrottleNet\SelfHealing'

    # Save what the machine already has so the test leaves it as it found it.
    $script:parentExisted = Test-Path 'HKLM:\SOFTWARE\ThrottleNet'
    $script:savedValues = $null
    if (Test-Path $keyPath) {
        $existing = Get-Item $keyPath
        $script:savedValues = @($existing.GetValueNames() | ForEach-Object {
            @{
                Name  = $_
                Value = $existing.GetValue($_, $null, [Microsoft.Win32.RegistryValueOptions]::DoNotExpandEnvironmentNames)
                Kind  = $existing.GetValueKind($_)
            }
        })
        Remove-Item -LiteralPath $keyPath -Recurse -Force
    }

    # An unresolvable host keeps the Rewst section fast and offline.
    [Microsoft.Win32.Registry]::SetValue($registryPath, 'DeviceToken', $fakeToken, [Microsoft.Win32.RegistryValueKind]::String)
    [Microsoft.Win32.Registry]::SetValue($registryPath, 'RewstBaseUrl', 'https://rewst.tnsh-test.invalid/', [Microsoft.Win32.RegistryValueKind]::String)

    function Invoke-Diag {
        $outFile = [System.IO.Path]::GetTempFileName()
        $errFile = [System.IO.Path]::GetTempFileName()
        try {
            $process = Start-Process -FilePath $powershell -Wait -PassThru -WindowStyle Hidden `
                -ArgumentList '-NoProfile', '-NonInteractive', '-ExecutionPolicy', 'Bypass', '-File', "`"$diagScript`"" `
                -RedirectStandardOutput $outFile -RedirectStandardError $errFile
            $text = [System.IO.File]::ReadAllText($outFile)
            [pscustomobject]@{
                ExitCode = $process.ExitCode
                Output   = $text
                Errors   = [System.IO.File]::ReadAllText($errFile)
                Sections = @($text -split "`r?`n" | Where-Object { $_ -like '== *' })
            }
        } finally {
            Remove-Item -LiteralPath $outFile, $errFile -Force -ErrorAction SilentlyContinue
        }
    }
}

AfterAll {
    if (Test-Path $keyPath) {
        Remove-Item -LiteralPath $keyPath -Recurse -Force
    }

    if ($null -ne $script:savedValues) {
        foreach ($saved in $script:savedValues) {
            [Microsoft.Win32.Registry]::SetValue($registryPath, $saved.Name, $saved.Value, $saved.Kind)
        }
    } elseif (-not $script:parentExisted -and (Test-Path 'HKLM:\SOFTWARE\ThrottleNet')) {
        Remove-Item -LiteralPath 'HKLM:\SOFTWARE\ThrottleNet' -Force
    }
}

Describe 'diag-collect.ps1' {
    BeforeAll {
        $script:first = Invoke-Diag
        $script:second = Invoke-Diag
    }

    It 'exits 0' {
        $first.ExitCode | Should -Be 0
    }

    It 'writes the computer name under its section' {
        $first.Output | Should -Match '== Computer'
        $first.Output | Should -Match ([regex]::Escape("Name: $env:COMPUTERNAME"))
    }

    It 'keeps all sections inside the 4000 characters the runner and the session/step call allow' {
        $first.Output.Length | Should -BeGreaterThan 0
        $first.Output.Length | Should -BeLessOrEqual $maxOutput
    }

    It 'writes nothing to the error stream' {
        $first.Errors | Should -BeNullOrEmpty
    }

    It 'is idempotent: a second run exits 0 and reports the same sections' {
        $second.ExitCode | Should -Be 0
        $second.Output.Length | Should -BeLessOrEqual $maxOutput
        ($second.Sections -join '|') | Should -Be ($first.Sections -join '|')
    }

    It 'reads the Rewst host from the key but never prints the device token' {
        $first.Output | Should -Match 'rewst\.tnsh-test\.invalid'
        $first.Output | Should -Not -Match ([regex]::Escape($fakeToken))
        $first.Errors | Should -Not -Match ([regex]::Escape($fakeToken))
        $second.Output | Should -Not -Match ([regex]::Escape($fakeToken))
    }
}
