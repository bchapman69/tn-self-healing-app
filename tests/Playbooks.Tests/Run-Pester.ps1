# Runs every *.Tests.ps1 here under a pinned Pester 5 and exits non-zero on any failure.
# Windows PowerShell 5.1 ships Pester 3, so the pinned version is installed for the current user
# when it is missing.
$ErrorActionPreference = 'Stop'
$pesterVersion = '5.5.0'

if (-not (Get-Module -ListAvailable -Name Pester | Where-Object { $_.Version -eq [version]$pesterVersion })) {
    [Net.ServicePointManager]::SecurityProtocol = [Net.ServicePointManager]::SecurityProtocol -bor [Net.SecurityProtocolType]::Tls12
    Install-PackageProvider -Name NuGet -MinimumVersion 2.8.5.201 -Scope CurrentUser -Force | Out-Null
    Install-Module -Name Pester -RequiredVersion $pesterVersion -Scope CurrentUser -Force -SkipPublisherCheck
}

Import-Module Pester -RequiredVersion $pesterVersion -Force

$configuration = New-PesterConfiguration
$configuration.Run.Path = $PSScriptRoot
$configuration.Run.PassThru = $true
$configuration.Output.Verbosity = 'Detailed'
$result = Invoke-Pester -Configuration $configuration

if ($result.TotalCount -eq 0 -or $result.FailedCount -gt 0 -or $result.FailedBlocksCount -gt 0 -or $result.FailedContainersCount -gt 0) {
    Write-Output "Pester failed: $($result.FailedCount) failed, $($result.FailedBlocksCount) blocks, $($result.FailedContainersCount) containers, $($result.TotalCount) total."
    exit 1
}

exit 0
