# The installer, uninstaller and NetworkReset.ps1: static rules for all three, then a real install,
# update and uninstall on this machine (the runner is an elevated administrator).

BeforeDiscovery {
    $installerDirectory = Join-Path $PSScriptRoot '..\..\installer'
    $installerScripts = @(Get-ChildItem -LiteralPath $installerDirectory -Filter '*.ps1' | ForEach-Object {
        @{ Name = $_.Name; ScriptPath = $_.FullName }
    })
}

Describe 'Installer script <Name>' -ForEach $installerScripts {
    BeforeAll {
        $tokens = $null
        $parseErrors = $null
        $ast = [System.Management.Automation.Language.Parser]::ParseFile($ScriptPath, [ref]$tokens, [ref]$parseErrors)
        $commandNames = @($ast.FindAll({ param($node) $node -is [System.Management.Automation.Language.CommandAst] }, $true) |
            ForEach-Object { $_.GetCommandName() } |
            Where-Object { $_ })
        $ownFunctions = @($ast.FindAll({ param($node) $node -is [System.Management.Automation.Language.FunctionDefinitionAst] }, $true) |
            ForEach-Object { $_.Name })
        $windowsDirectory = $env:windir
    }

    It 'parses with no errors' {
        $messages = @($parseErrors | Where-Object { $_ } | ForEach-Object { $_.Message })
        $messages.Count | Should -Be 0 -Because ($messages -join '; ')
    }

    It 'loads no module and requires none' {
        $ast.ScriptRequirements.RequiredModules | Should -BeNullOrEmpty
        @($ast.FindAll({ param($node) $node -is [System.Management.Automation.Language.UsingStatementAst] }, $true)).Count | Should -Be 0
        $commandNames | Should -Not -Contain 'Import-Module'
        $commandNames | Should -Not -Contain 'Install-Module'
    }

    It 'calls only commands that ship with Windows' {
        $notBuiltIn = foreach ($name in ($commandNames | Where-Object { $_ -notin $ownFunctions } | Sort-Object -Unique)) {
            $command = Get-Command -Name $name -ErrorAction SilentlyContinue | Select-Object -First 1
            if ($command -is [System.Management.Automation.AliasInfo]) {
                $command = $command.ResolvedCommand
            }

            if ($null -eq $command) {
                "$name (not found)"
            } elseif ($command.CommandType -eq 'Application') {
                if ($command.Source -notlike "$windowsDirectory\*") { "$name ($($command.Source))" }
            } elseif ($command.Module) {
                if ($command.Module.ModuleBase -notlike "$windowsDirectory\*") { "$name ($($command.Module.ModuleBase))" }
            } elseif ($command.PSSnapIn -and $command.PSSnapIn.Name -notlike 'Microsoft.PowerShell.*') {
                "$name (snap-in $($command.PSSnapIn.Name))"
            }
        }

        @($notBuiltIn) | Should -BeNullOrEmpty
    }

    It 'is ASCII, or UTF-8 with a byte order mark' {
        $bytes = [System.IO.File]::ReadAllBytes($ScriptPath)
        $hasBom = $bytes.Length -ge 3 -and $bytes[0] -eq 0xEF -and $bytes[1] -eq 0xBB -and $bytes[2] -eq 0xBF
        $isAscii = -not ($bytes | Where-Object { $_ -gt 0x7F })
        ($hasBom -or $isAscii) | Should -BeTrue
    }
}

BeforeAll {
    $script:installerSource = (Resolve-Path (Join-Path $PSScriptRoot '..\..\installer')).Path
    $script:powershell = Join-Path $env:windir 'System32\WindowsPowerShell\v1.0\powershell.exe'
    $script:vendorDir = Join-Path $env:ProgramFiles 'ThrottleNet'
    $script:installDir = Join-Path $vendorDir 'SelfHealing'
    $script:backupDir = Join-Path $vendorDir 'SelfHealing.tnsh-backup'
    $script:exeName = 'TnSelfHealing.App.exe'
    $script:installedExe = Join-Path $installDir $exeName
    $script:taskName = 'TN Self Healing Network Reset'
    $script:vendorKey = 'HKLM:\SOFTWARE\ThrottleNet'
    $script:keyPath = 'HKLM:\SOFTWARE\ThrottleNet\SelfHealing'
    $script:registryPath = 'HKEY_LOCAL_MACHINE\SOFTWARE\ThrottleNet\SelfHealing'
    $script:shortcutPath = Join-Path ([Environment]::GetFolderPath('CommonDesktopDirectory')) 'TN Self Healing.lnk'
    $script:resetArguments = '-NoProfile -NonInteractive -ExecutionPolicy Bypass -File "' + (Join-Path $installDir 'NetworkReset.ps1') + '"'
    $script:token1 = 'tnsh-token-' + [guid]::NewGuid().ToString('N')
    $script:token2 = 'tnsh-token-' + [guid]::NewGuid().ToString('N')
    $script:url = 'https://rewst.tnsh-test.invalid/'
    $script:runningApp = $null

    function Invoke-Script([string]$Path, [string[]]$Arguments) {
        $outFile = [System.IO.Path]::GetTempFileName()
        $errFile = [System.IO.Path]::GetTempFileName()
        try {
            # Start-Process joins the list with spaces, so a value with a space must carry its own quotes.
            $quoted = @($Arguments | ForEach-Object { if ($_ -match '\s') { "`"$_`"" } else { $_ } })
            $all = @('-NoProfile', '-NonInteractive', '-ExecutionPolicy', 'Bypass', '-File', "`"$Path`"") + $quoted
            $process = Start-Process -FilePath $script:powershell -ArgumentList $all -Wait -PassThru -WindowStyle Hidden `
                -RedirectStandardOutput $outFile -RedirectStandardError $errFile
            [pscustomobject]@{
                ExitCode = $process.ExitCode
                Output   = [System.IO.File]::ReadAllText($outFile) + [System.IO.File]::ReadAllText($errFile)
            }
        } finally {
            Remove-Item -LiteralPath $outFile, $errFile -Force -ErrorAction SilentlyContinue
        }
    }

    function Get-Task {
        $service = New-Object -ComObject 'Schedule.Service'
        $service.Connect()
        $service.GetFolder('\').GetTasks(1) | Where-Object { $_.Name -eq $script:taskName }
    }

    function Get-AccessSummary($Rules) {
        foreach ($rule in $Rules) {
            [pscustomobject]@{
                Sid  = $rule.IdentityReference.Translate([System.Security.Principal.SecurityIdentifier]).Value
                Mask = [int]$(if ($rule.PSObject.Properties['FileSystemRights']) { $rule.FileSystemRights } else { $rule.RegistryRights })
                Type = [string]$rule.AccessControlType
            }
        }
    }

    function Test-FileContains([string]$Path, [string]$Text) {
        $bytes = [System.IO.File]::ReadAllBytes($Path)
        ([System.Text.Encoding]::GetEncoding(28591).GetString($bytes).Contains($Text)) -or
            ([System.Text.Encoding]::Unicode.GetString($bytes).Contains($Text))
    }

    # Write rights for the bits that matter: write data/append/EA/attributes, delete, delete-child, change permissions, take ownership.
    $script:writeBits = 0xD0156
    $script:genericWriteBits = 0x50000000

    # Save whatever is installed so the machine ends as it began.
    $script:vendorDirExisted = Test-Path -LiteralPath $vendorDir
    $script:vendorKeyExisted = Test-Path $vendorKey
    $script:folderBacked = $false
    if (Test-Path -LiteralPath $installDir) {
        Rename-Item -LiteralPath $installDir -NewName 'SelfHealing.tnsh-backup'
        $script:folderBacked = $true
    }

    $script:savedValues = $null
    if (Test-Path $keyPath) {
        $existing = Get-Item $keyPath
        $script:savedValues = @($existing.GetValueNames() | ForEach-Object {
            @{ Name = $_; Value = $existing.GetValue($_, $null, [Microsoft.Win32.RegistryValueOptions]::DoNotExpandEnvironmentNames); Kind = $existing.GetValueKind($_) }
        })
        Remove-Item -LiteralPath $keyPath -Recurse -Force
    }

    $script:savedTaskXml = $null
    if (Get-ScheduledTask -TaskName $taskName -ErrorAction SilentlyContinue) {
        $script:savedTaskXml = Export-ScheduledTask -TaskName $taskName
        Unregister-ScheduledTask -TaskName $taskName -Confirm:$false
    }

    $script:shortcutBacked = $false
    if (Test-Path -LiteralPath $shortcutPath) {
        Rename-Item -LiteralPath $shortcutPath -NewName 'TN Self Healing.lnk.tnsh-backup'
        $script:shortcutBacked = $true
    }

    # A fake package: cmd.exe renamed to the app exe, a dummy playbook, the real installer scripts.
    $script:package = Join-Path ([System.IO.Path]::GetTempPath()) ('tnsh-package-' + [guid]::NewGuid().ToString('N'))
    New-Item -ItemType Directory -Path (Join-Path $package 'scripts') | Out-Null
    Copy-Item -LiteralPath (Join-Path $env:windir 'System32\cmd.exe') -Destination (Join-Path $package $exeName)
    Set-Content -LiteralPath (Join-Path $package 'scripts\x.ps1') -Value 'exit 0' -Encoding Ascii
    Set-Content -LiteralPath (Join-Path $package 'NetworkReset.ps1') -Value 'exit 0' -Encoding Ascii
    Copy-Item -LiteralPath (Join-Path $installerSource 'Uninstall-TnSelfHealing.ps1') -Destination $package
    Copy-Item -LiteralPath (Join-Path $installerSource 'Install-TnSelfHealing.ps1') -Destination $package
    $script:installScript = Join-Path $package 'Install-TnSelfHealing.ps1'
    $script:uninstallScript = Join-Path $package 'Uninstall-TnSelfHealing.ps1'
    $info = (Get-Item -LiteralPath (Join-Path $package $exeName)).VersionInfo
    $script:expectedVersion = '{0}.{1}.{2}.{3}' -f $info.FileMajorPart, $info.FileMinorPart, $info.FileBuildPart, $info.FilePrivatePart
}

AfterAll {
    Get-Process -Name 'TnSelfHealing.App' -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
    Start-Sleep -Seconds 1

    if (Get-ScheduledTask -TaskName $taskName -ErrorAction SilentlyContinue) {
        Unregister-ScheduledTask -TaskName $taskName -Confirm:$false
    }

    Remove-Item -LiteralPath $shortcutPath -Force -ErrorAction SilentlyContinue
    if (Test-Path $keyPath) { Remove-Item -LiteralPath $keyPath -Recurse -Force }
    if (Test-Path -LiteralPath $installDir) { Remove-Item -LiteralPath $installDir -Recurse -Force }
    Remove-Item -LiteralPath $package -Recurse -Force -ErrorAction SilentlyContinue

    if ($script:folderBacked) { Rename-Item -LiteralPath $backupDir -NewName 'SelfHealing' }
    if ($script:shortcutBacked) { Rename-Item -LiteralPath ($shortcutPath + '.tnsh-backup') -NewName 'TN Self Healing.lnk' }
    if ($null -ne $script:savedTaskXml) { Register-ScheduledTask -TaskName $taskName -Xml ($script:savedTaskXml | Out-String) | Out-Null }
    if ($null -ne $script:savedValues) {
        foreach ($saved in $script:savedValues) {
            [Microsoft.Win32.Registry]::SetValue($registryPath, $saved.Name, $saved.Value, $saved.Kind)
        }
    }

    if (-not $script:vendorKeyExisted -and (Test-Path $vendorKey) -and -not (Get-Item $vendorKey).GetSubKeyNames()) {
        Remove-Item -LiteralPath $vendorKey -Force
    }

    if (-not $script:vendorDirExisted -and (Test-Path -LiteralPath $vendorDir) -and -not (Get-ChildItem -LiteralPath $vendorDir -Force)) {
        Remove-Item -LiteralPath $vendorDir -Force
    }
}

Describe 'Install-TnSelfHealing.ps1' {
    Context 'a first install with every option' {
        BeforeAll {
            $script:first = Invoke-Script $installScript @('-DeviceToken', $token1, '-RewstBaseUrl', $url, '-SupportPhone', '555-0100', '-LogMeInPath', 'C:\Program Files\LogMeIn\card.exe')
        }

        It 'exits 0 and prints the installed version on its own line' {
            $first.ExitCode | Should -Be 0 -Because "the script printed: $($first.Output)"
            $first.Output | Should -Match "(?m)^TNSH_INSTALLED_VERSION=$([regex]::Escape($expectedVersion))\s*$"
        }

        It 'copies the exe, scripts, NetworkReset.ps1 and uninstaller, and makes a logs folder' {
            Test-Path -LiteralPath $installedExe | Should -BeTrue
            Test-Path -LiteralPath (Join-Path $installDir 'scripts\x.ps1') | Should -BeTrue
            Test-Path -LiteralPath (Join-Path $installDir 'NetworkReset.ps1') | Should -BeTrue
            Test-Path -LiteralPath (Join-Path $installDir 'Uninstall-TnSelfHealing.ps1') | Should -BeTrue
            Test-Path -LiteralPath (Join-Path $installDir 'logs') -PathType Container | Should -BeTrue
        }

        It 'locks the install folder: no inheritance, administrators and SYSTEM full control, users read and execute only' {
            $acl = Get-Acl -LiteralPath $installDir
            $acl.AreAccessRulesProtected | Should -BeTrue
            $rules = @(Get-AccessSummary $acl.Access)
            ($rules | Sort-Object Sid | ForEach-Object { $_.Sid }) -join ',' | Should -Be 'S-1-5-18,S-1-5-32-544,S-1-5-32-545'
            ($rules | Where-Object { $_.Type -ne 'Allow' }) | Should -BeNullOrEmpty
            foreach ($sid in 'S-1-5-18', 'S-1-5-32-544') {
                ($rules | Where-Object Sid -eq $sid).Mask -band 0x1F01FF | Should -Be 0x1F01FF
            }

            $users = $rules | Where-Object Sid -eq 'S-1-5-32-545'
            ($users.Mask -band $writeBits) | Should -Be 0
            ($users.Mask -band 0x20) | Should -Be 0x20
        }

        It 'gives the files the same protection, so users cannot write the exe or the scripts' {
            foreach ($path in $installedExe, (Join-Path $installDir 'NetworkReset.ps1'), (Join-Path $installDir 'scripts\x.ps1'), (Join-Path $installDir 'logs')) {
                $acl = Get-Acl -LiteralPath $path
                $acl.AreAccessRulesProtected | Should -BeFalse -Because $path
                $rules = @(Get-AccessSummary $acl.Access)
                ($rules | Sort-Object Sid | ForEach-Object { $_.Sid }) -join ',' | Should -Be 'S-1-5-18,S-1-5-32-544,S-1-5-32-545' -Because $path
                ($rules | Where-Object { $_.Type -ne 'Allow' }) | Should -BeNullOrEmpty -Because $path
                $users = @($rules | Where-Object Sid -eq 'S-1-5-32-545')
                ($users | Where-Object { ($_.Mask -band $writeBits) -ne 0 }) | Should -BeNullOrEmpty -Because $path
            }
        }

        It 'writes the four registry values as strings' {
            $key = Get-Item $keyPath
            $key.GetValue('DeviceToken') | Should -Be $token1
            $key.GetValue('RewstBaseUrl') | Should -Be $url
            $key.GetValue('SupportPhone') | Should -Be '555-0100'
            $key.GetValue('LogMeInPath') | Should -Be 'C:\Program Files\LogMeIn\card.exe'
            foreach ($name in $key.GetValueNames()) { [string]$key.GetValueKind($name) | Should -Be 'String' }
        }

        It 'locks the registry key: no inheritance, administrators and SYSTEM full control, users read only' {
            $acl = Get-Acl -Path $keyPath
            $acl.AreAccessRulesProtected | Should -BeTrue
            $rules = @(Get-AccessSummary $acl.Access)
            ($rules | Sort-Object Sid | ForEach-Object { $_.Sid }) -join ',' | Should -Be 'S-1-5-18,S-1-5-32-544,S-1-5-32-545'
            $users = $rules | Where-Object Sid -eq 'S-1-5-32-545'
            ($users.Mask -band 0xD0006) | Should -Be 0
            ($users.Mask -band 0x1) | Should -Be 1
            ($rules | Where-Object Sid -eq 'S-1-5-18').Mask | Should -Be 0xF003F
            ($rules | Where-Object Sid -eq 'S-1-5-32-544').Mask | Should -Be 0xF003F
        }

        It 'registers a SYSTEM task with highest privileges, no triggers and the exact action' {
            $task = Get-ScheduledTask -TaskName $taskName
            @($task).Count | Should -Be 1
            $task.Principal.UserId | Should -BeIn @('SYSTEM', 'S-1-5-18', 'NT AUTHORITY\SYSTEM')
            [string]$task.Principal.RunLevel | Should -Be 'Highest'
            @($task.Triggers | Where-Object { $_ }).Count | Should -Be 0
            @($task.Actions).Count | Should -Be 1
            $task.Actions[0].Execute | Should -Be (Join-Path $env:windir 'System32\WindowsPowerShell\v1.0\powershell.exe')
            $task.Actions[0].Arguments | Should -Be $resetArguments
        }

        It 'lets authenticated users read and run the task but not change or delete it' {
            $sddl = (Get-Task).GetSecurityDescriptor(4)
            $sd = New-Object System.Security.AccessControl.RawSecurityDescriptor($sddl)
            $aces = @($sd.DiscretionaryAcl)
            $aces.Count | Should -BeGreaterThan 0
            $authenticated = @($aces | Where-Object { $_.SecurityIdentifier.Value -eq 'S-1-5-11' })
            $authenticated.Count | Should -Be 1
            ($authenticated[0].AccessMask -band 0x21) | Should -Be 0x21
            ($authenticated[0].AccessMask -band ($writeBits -bor $genericWriteBits)) | Should -Be 0
            foreach ($ace in $aces | Where-Object { $_.SecurityIdentifier.Value -notin 'S-1-5-11', 'S-1-5-18', 'S-1-5-32-544' }) {
                ($ace.AccessMask -band ($writeBits -bor $genericWriteBits)) | Should -Be 0 -Because $ace.SecurityIdentifier.Value
            }
        }

        It 'puts a public desktop shortcut on the installed exe' {
            $link = (New-Object -ComObject WScript.Shell).CreateShortcut($shortcutPath)
            $link.TargetPath | Should -Be $installedExe
        }

        It 'never prints the token, and never writes it to a file under the install folder or into the task' {
            $first.Output | Should -Not -Match ([regex]::Escape($token1))
            foreach ($file in Get-ChildItem -LiteralPath $installDir -Recurse -File -Force) {
                (Test-FileContains $file.FullName $token1) | Should -BeFalse -Because $file.FullName
            }

            (Export-ScheduledTask -TaskName $taskName) | Should -Not -Match ([regex]::Escape($token1))
        }
    }

    Context 'an update over the existing install, with the optional values left out' {
        BeforeAll {
            Set-Content -LiteralPath (Join-Path $installDir 'scripts\old.ps1') -Value 'exit 0' -Encoding Ascii
            $script:second = Invoke-Script $installScript @('-DeviceToken', $token2, '-RewstBaseUrl', $url)
        }

        It 'works a second time and prints the version again' {
            $second.ExitCode | Should -Be 0 -Because "the script printed: $($second.Output)"
            $second.Output | Should -Match "(?m)^TNSH_INSTALLED_VERSION=$([regex]::Escape($expectedVersion))\s*$"
        }

        It 'replaces the token, and an omitted optional value is absent' {
            $key = Get-Item $keyPath
            $key.GetValue('DeviceToken') | Should -Be $token2
            $key.GetValueNames() | Should -Not -Contain 'SupportPhone'
            $key.GetValueNames() | Should -Not -Contain 'LogMeInPath'
        }

        It 'removes a script the new package no longer has, and keeps one task, one shortcut and the same ACLs' {
            Test-Path -LiteralPath (Join-Path $installDir 'scripts\old.ps1') | Should -BeFalse
            Test-Path -LiteralPath (Join-Path $installDir 'scripts\x.ps1') | Should -BeTrue
            @(Get-ScheduledTask -TaskName $taskName).Count | Should -Be 1
            (Get-Acl -LiteralPath $installDir).AreAccessRulesProtected | Should -BeTrue
            @((Get-Acl -Path $keyPath).Access).Count | Should -Be 3
        }

        It 'still never shows either token' {
            $second.Output | Should -Not -Match ([regex]::Escape($token2))
            $second.Output | Should -Not -Match ([regex]::Escape($token1))
            foreach ($file in Get-ChildItem -LiteralPath $installDir -Recurse -File -Force) {
                (Test-FileContains $file.FullName $token2) | Should -BeFalse -Because $file.FullName
            }
        }
    }

    Context 'refusals' {
        It 'refuses a base URL that is not https, changes nothing and does not echo the token' {
            $result = Invoke-Script $installScript @('-DeviceToken', $token1, '-RewstBaseUrl', 'http://rewst.tnsh-test.invalid/')

            $result.ExitCode | Should -Not -Be 0 -Because "the script printed: $($result.Output)"
            $result.Output | Should -Match 'https'
            $result.Output | Should -Not -Match ([regex]::Escape($token1))
            (Get-Item $keyPath).GetValue('DeviceToken') | Should -Be $token2
        }

        It 'refuses with exit 3 and leaves the old install whole when the exe is locked but no app process is found' {
            Set-Content -LiteralPath (Join-Path $installDir 'scripts\keep.ps1') -Value 'exit 0' -Encoding Ascii
            $lock = [System.IO.File]::Open($installedExe, 'Open', 'Read', 'Read')
            try {
                $result = Invoke-Script $installScript @('-DeviceToken', $token2, '-RewstBaseUrl', $url)

                $result.ExitCode | Should -Be 3 -Because "the script printed: $($result.Output)"
                $result.Output | Should -Match 'app in use, retry later'
                Test-Path -LiteralPath (Join-Path $installDir 'scripts\keep.ps1') | Should -BeTrue
            } finally {
                $lock.Dispose()
                Remove-Item -LiteralPath (Join-Path $installDir 'scripts\keep.ps1') -Force -ErrorAction SilentlyContinue
            }
        }

        It 'refuses a base URL with a space in it' {
            $result = Invoke-Script $installScript @('-DeviceToken', $token1, '-RewstBaseUrl', 'https://a b')

            $result.ExitCode | Should -Be 1 -Because "the script printed: $($result.Output)"
            $result.Output | Should -Match 'https'
            $result.Output | Should -Not -Match ([regex]::Escape($token1))
        }

        It 'refuses with exit 3 and "app in use" while the app runs, and the uninstaller does the same' {
            $app = Start-Process -FilePath $installedExe -ArgumentList '/c', 'ping -n 120 127.0.0.1 >nul' -PassThru -WindowStyle Hidden
            try {
                $install = Invoke-Script $installScript @('-DeviceToken', $token2, '-RewstBaseUrl', $url)
                $uninstall = Invoke-Script $uninstallScript @()

                $install.ExitCode | Should -Be 3 -Because "the script printed: $($install.Output)"
                $install.Output | Should -Match 'app in use, retry later'
                $uninstall.ExitCode | Should -Be 3 -Because "the script printed: $($uninstall.Output)"
                $uninstall.Output | Should -Match 'app in use, retry later'
                Test-Path -LiteralPath $installedExe | Should -BeTrue
                @(Get-ScheduledTask -TaskName $taskName).Count | Should -Be 1
            } finally {
                Stop-Process -Id $app.Id -Force -ErrorAction SilentlyContinue
                $app.WaitForExit(10000) | Out-Null
            }
        }
    }
}

Describe 'Uninstall-TnSelfHealing.ps1' {
    It 'removes the folder, key, task and shortcut and exits 0' {
        $result = Invoke-Script $uninstallScript @()

        $result.ExitCode | Should -Be 0 -Because "the script printed: $($result.Output)"
        Test-Path -LiteralPath $installDir | Should -BeFalse
        Test-Path $keyPath | Should -BeFalse
        Get-ScheduledTask -TaskName $taskName -ErrorAction SilentlyContinue | Should -BeNullOrEmpty
        Test-Path -LiteralPath $shortcutPath | Should -BeFalse
    }

    It 'removes the ThrottleNet key and folder too when it left them empty' {
        if (-not $script:vendorKeyExisted) { Test-Path $vendorKey | Should -BeFalse }
        if (-not $script:vendorDirExisted) { Test-Path -LiteralPath $vendorDir | Should -BeFalse }
    }

    It 'exits 0 when everything is already gone' {
        $result = Invoke-Script $uninstallScript @()

        $result.ExitCode | Should -Be 0 -Because "the script printed: $($result.Output)"
    }

    It 'can install again after an uninstall' {
        $result = Invoke-Script $installScript @('-DeviceToken', $token1, '-RewstBaseUrl', $url)

        $result.ExitCode | Should -Be 0 -Because "the script printed: $($result.Output)"
        Test-Path -LiteralPath $installedExe | Should -BeTrue
    }
}
