# Publishes the app as a native AOT win-x64 build and fails on any trim or AOT warning, including
# the ones raised inside packages, which the compiler's warnings-as-errors setting does not always cover.
param(
    [Parameter(Mandatory)][string]$Output,
    [string]$PinnedThumbprints = ''
)
$ErrorActionPreference = 'Stop'

$publishArgs = @(
    'publish', 'src/TnSelfHealing.App', '-c', 'Release', '-r', 'win-x64', '-o', $Output,
    '-p:TrimmerSingleWarn=false', '-nologo'
)
if ($PinnedThumbprints) { $publishArgs += "-p:TnshPinnedThumbprints=$PinnedThumbprints" }

$log = Join-Path $env:RUNNER_TEMP 'publish-aot.log'
& dotnet @publishArgs 2>&1 | Tee-Object -FilePath $log
if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed with exit code $LASTEXITCODE" }

$warnings = @(Select-String -Path $log -Pattern 'warning\s+(IL\d{4}|NETSDK\d+|NU\d+|CS\d+|CA\d+)' | ForEach-Object { $_.Line.Trim() } | Sort-Object -Unique)
if ($warnings.Count -gt 0) {
    $summary = @('### AOT publish warnings', '', '```') + ($warnings | Select-Object -First 50) + '```'
    Add-Content -LiteralPath $env:GITHUB_STEP_SUMMARY -Value $summary
    throw "AOT publish raised $($warnings.Count) warning(s)"
}

$files = @(Get-ChildItem -LiteralPath $Output -File | Where-Object { $_.Extension -ne '.pdb' })
$lines = @('### AOT publish', '', "Published $($files.Count) file(s), no trim or AOT warnings:", '')
$lines += $files | Sort-Object Length -Descending | ForEach-Object { '- `{0}` {1:N2} MB' -f $_.Name, ($_.Length / 1MB) }
Add-Content -LiteralPath $env:GITHUB_STEP_SUMMARY -Value $lines
