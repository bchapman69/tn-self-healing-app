# Rules every script in playbooks/scripts must meet, whatever it does (docs/build-spec.md, "Playbook format").

BeforeDiscovery {
    $scriptsDirectory = Join-Path $PSScriptRoot '..\..\playbooks\scripts'
    $scripts = @(Get-ChildItem -LiteralPath $scriptsDirectory -Filter '*.ps1' | ForEach-Object {
        @{ Name = $_.Name; ScriptPath = $_.FullName }
    })
}

Describe 'Playbook scripts' {
    It 'include at least one script to check' -ForEach @(@{ ScriptCount = $scripts.Count }) {
        $ScriptCount | Should -BeGreaterThan 0
    }
}

Describe 'Playbook script <Name>' -ForEach $scripts {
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

    It 'takes no parameters, so there is nothing for user input to reach' {
        $ast.ParamBlock | Should -BeNullOrEmpty
    }

    It 'never reads $args or prompts' {
        $argsUses = $ast.FindAll({ param($node) $node -is [System.Management.Automation.Language.VariableExpressionAst] -and $node.VariablePath.UserPath -eq 'args' }, $true)
        @($argsUses).Count | Should -Be 0
        $commandNames | Should -Not -Contain 'Read-Host'
    }

    It 'loads no module and requires none' {
        $ast.ScriptRequirements.RequiredModules | Should -BeNullOrEmpty
        @($ast.FindAll({ param($node) $node -is [System.Management.Automation.Language.UsingStatementAst] }, $true)).Count | Should -Be 0
        $commandNames | Should -Not -Contain 'Import-Module'
        $commandNames | Should -Not -Contain 'Install-Module'
        $commandNames | Should -Not -Contain 'Install-Package'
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

    It 'is ASCII, or UTF-8 with a byte order mark, which Windows PowerShell 5.1 needs to read UTF-8' {
        $bytes = [System.IO.File]::ReadAllBytes($ScriptPath)
        $hasBom = $bytes.Length -ge 3 -and $bytes[0] -eq 0xEF -and $bytes[1] -eq 0xBB -and $bytes[2] -eq 0xBF
        $isAscii = -not ($bytes | Where-Object { $_ -gt 0x7F })
        ($hasBom -or $isAscii) | Should -BeTrue
    }
}
