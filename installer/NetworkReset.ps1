# Offline network reset. Runs as SYSTEM from the scheduled task 'TN Self Healing Network Reset' and
# takes no parameters. It reads nothing a standard user can write: no profile, %TEMP% or ProgramData.
#
# Every step runs even if an earlier one failed (a failed renew should not stop the DNS flush), and the
# exit code is 1 if any step failed. It never restarts the PC; the Winsock reset finishes after a restart.
#
# The log is logs\network-reset.log next to this script, inside the install folder. That folder is
# writable only by SYSTEM and administrators and readable by users, so a user can read what the reset
# did but cannot forge or erase it.
$ErrorActionPreference = 'Continue'

function Write-Log([string]$Path, [string]$Level, [string]$Message) {
    $line = '{0} [{1}] {2}' -f (Get-Date -Format 'yyyy-MM-ddTHH:mm:ss'), $Level, $Message
    Write-Output $line
    try {
        if ((Test-Path -LiteralPath $Path) -and (Get-Item -LiteralPath $Path).Length -gt 524288) {
            Move-Item -LiteralPath $Path -Destination "$Path.old" -Force
        }

        Add-Content -LiteralPath $Path -Value $line -Encoding ASCII
    } catch {
        # The console output still carries the line.
    }
}

# Runs a native tool by full path and returns its exit code. Its own output is dropped: it can hold
# addresses and is not wanted in a ticket.
function Invoke-Native([string]$FilePath, [string[]]$Arguments) {
    $previous = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    try {
        & $FilePath @Arguments 2>&1 | Out-Null
        return $LASTEXITCODE
    } finally {
        $ErrorActionPreference = $previous
    }
}

# Emits log lines, then the exit code (an [int]) as the last object.
function Invoke-NetworkReset([string]$LogDirectory) {
    New-Item -ItemType Directory -Path $LogDirectory -Force -ErrorAction SilentlyContinue | Out-Null
    $log = Join-Path $LogDirectory 'network-reset.log'
    $system32 = Join-Path $env:windir 'System32'
    $failed = 0

    Write-Log $log 'INFO' 'Network reset started'

    Write-Log $log 'INFO' 'Step 1: restart physical network adapters'
    try {
        $adapters = @(Get-NetAdapter -Physical -ErrorAction Stop | Where-Object { $_.Status -ne 'Disabled' -and $_.Status -ne 'Not Present' })
        if ($adapters.Count -eq 0) {
            Write-Log $log 'INFO' 'No enabled physical adapters found; nothing to restart'
        }

        foreach ($adapter in $adapters) {
            try {
                Restart-NetAdapter -Name $adapter.Name -Confirm:$false -ErrorAction Stop
                Write-Log $log 'INFO' "Restarted adapter $($adapter.Name)"
            } catch {
                Write-Log $log 'ERROR' "Could not restart adapter $($adapter.Name): $($_.Exception.Message)"
                $failed++
            }
        }

        if ($adapters.Count -gt 0) {
            Start-Sleep -Seconds 5
        }
    } catch {
        Write-Log $log 'ERROR' "Could not list adapters: $($_.Exception.Message)"
        $failed++
    }

    $steps = @(
        @{ Title = 'Step 2: release DHCP leases'; Tool = 'ipconfig.exe'; Arguments = @('/release') },
        @{ Title = 'Step 3: renew DHCP leases'; Tool = 'ipconfig.exe'; Arguments = @('/renew') },
        @{ Title = 'Step 4: flush the DNS cache'; Tool = 'ipconfig.exe'; Arguments = @('/flushdns') },
        @{ Title = 'Step 5: reset Winsock'; Tool = 'netsh.exe'; Arguments = @('winsock', 'reset') }
    )
    foreach ($step in $steps) {
        Write-Log $log 'INFO' $step.Title
        $code = Invoke-Native (Join-Path $system32 $step.Tool) $step.Arguments
        if ($code -eq 0) {
            Write-Log $log 'INFO' "$($step.Tool) $($step.Arguments -join ' ') succeeded"
            if ($step.Tool -eq 'netsh.exe') {
                Write-Log $log 'INFO' 'Restart the PC to finish the Winsock reset. It was not restarted.'
            }
        } else {
            Write-Log $log 'ERROR' "$($step.Tool) $($step.Arguments -join ' ') failed with exit code $code"
            $failed++
        }
    }

    if ($failed -eq 0) {
        Write-Log $log 'INFO' 'Network reset finished: all steps succeeded'
        return 0
    }

    Write-Log $log 'ERROR' "Network reset finished: $failed step(s) failed"
    return 1
}

# Dot-sourcing (the tests) only loads the functions above.
if ($MyInvocation.InvocationName -ne '.') {
    $exitCode = 1
    Invoke-NetworkReset (Join-Path $PSScriptRoot 'logs') | ForEach-Object {
        if ($_ -is [int]) { $exitCode = $_ } else { $_ }
    }

    exit $exitCode
}
