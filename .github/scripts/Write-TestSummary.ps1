# Adds the totals from every .trx file under -Path to the job summary and fails when nothing ran.
param(
    [Parameter(Mandatory)][string]$Title,
    [Parameter(Mandatory)][string]$Path
)
$ErrorActionPreference = 'Stop'

$total = 0; $passed = 0; $failed = 0; $skipped = 0
$files = @(Get-ChildItem -Path $Path -Filter *.trx -Recurse)
foreach ($file in $files) {
    $xml = [xml](Get-Content -LiteralPath $file.FullName -Raw)
    $counters = $xml.TestRun.ResultSummary.Counters
    $total += [int]$counters.total
    $passed += [int]$counters.passed
    $failed += [int]$counters.failed
    $skipped += [int]$counters.total - [int]$counters.executed
}

$line = "- **$Title**: $passed passed, $failed failed, $skipped skipped, $total total"
Write-Host $line
if ($env:GITHUB_STEP_SUMMARY) { Add-Content -LiteralPath $env:GITHUB_STEP_SUMMARY -Value $line }
if ($files.Count -eq 0 -or $total -eq 0) { throw "No test results found under $Path" }
