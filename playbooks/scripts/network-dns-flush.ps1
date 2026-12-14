# Flushes the DNS client cache. Runs as the logged-in standard user. Safe to run twice.
# Clear-DnsClientCache is tried first; ipconfig /flushdns is the fallback. Neither is known to work
# without elevation on every Windows build, so when both are refused the script says so and exits 0:
# the playbook's next steps (including the SYSTEM adapter reset) still run and the ticket log shows
# that the cache was not flushed here.
$ErrorActionPreference = 'Stop'

# Runs a native tool and returns its exit code. Its output is dropped. Stderr is merged, so the
# preference is relaxed: under 'Stop', Windows PowerShell 5.1 turns any stderr line into a
# terminating error.
function Invoke-Native([string]$Name, [string[]]$Arguments) {
    $previous = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    try {
        & $Name @Arguments 2>&1 | Out-Null
        return $LASTEXITCODE
    } finally {
        $ErrorActionPreference = $previous
    }
}

$flushed = $false
try {
    Clear-DnsClientCache
    $flushed = $true
    Write-Output 'DNS cache flushed (Clear-DnsClientCache)'
} catch {
    Write-Output "Clear-DnsClientCache did not run: $($_.Exception.Message)"
}

if (-not $flushed) {
    $code = Invoke-Native 'ipconfig' @('/flushdns')
    if ($code -eq 0) {
        $flushed = $true
        Write-Output 'DNS cache flushed (ipconfig /flushdns)'
    } else {
        Write-Output "ipconfig /flushdns did not run (exit $code)"
    }
}

if (-not $flushed) {
    Write-Output 'DNS cache not flushed without elevation; continuing'
}

exit 0
