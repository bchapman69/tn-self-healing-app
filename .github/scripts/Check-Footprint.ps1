# Measures the published app against the footprint targets in docs/build-spec.md and fails on any miss.
param(
    [Parameter(Mandatory)][string]$PublishDir,
    [Parameter(Mandatory)][string[]]$ScriptsDir,
    [double]$MaxSizeMiB = 30,
    [double]$MaxColdStartSec = 2,
    [double]$MaxMemoryMiB = 100,
    [int]$MemorySampleSec = 10,
    [int]$CloseWithinSec = 3
)
$ErrorActionPreference = 'Stop'

$regPath = 'HKLM:\SOFTWARE\ThrottleNet\SelfHealing'
$exes = @(Get-ChildItem -LiteralPath $PublishDir -Filter *.exe)
if ($exes.Count -ne 1) { throw "Expected one exe in $PublishDir, found $($exes.Count)." }
$exe = $exes[0].FullName
$failures = New-Object System.Collections.Generic.List[string]
$rows = New-Object System.Collections.Generic.List[string]

function Get-Children([int]$ProcessId) {
    $found = @()
    foreach ($child in @(Get-CimInstance Win32_Process -Filter "ParentProcessId = $ProcessId")) {
        $found += [int]$child.ProcessId
        $found += Get-Children ([int]$child.ProcessId)
    }
    $found
}

function Start-App {
    [pscustomobject]@{ Stopwatch = [Diagnostics.Stopwatch]::StartNew(); Process = (Start-Process -FilePath $exe -PassThru) }
}

# Closes the window the way a user would and returns whatever is still alive after the grace period.
function Stop-App($Process, [int[]]$ChildIds) {
    $null = $Process.CloseMainWindow()
    $deadline = [DateTime]::UtcNow.AddSeconds($CloseWithinSec)
    do {
        $alive = @($Process.Id) + $ChildIds | Where-Object { Get-Process -Id $_ -ErrorAction SilentlyContinue }
        if (-not $alive) { return @() }
        Start-Sleep -Milliseconds 50
    } while ([DateTime]::UtcNow -lt $deadline)
    $left = @($alive)
    foreach ($id in $left) { Stop-Process -Id $id -Force -ErrorAction SilentlyContinue }
    $left
}

function Wait-Window($Run, [int]$TimeoutSec = 15) {
    while ($Run.Stopwatch.Elapsed.TotalSeconds -lt $TimeoutSec) {
        $Run.Process.Refresh()
        if ($Run.Process.HasExited) { throw "The app exited with code $($Run.Process.ExitCode) before showing a window." }
        if ($Run.Process.MainWindowHandle -ne [IntPtr]::Zero) {
            # The window exists before it is drawn; input idle means the first screen is up and the app is waiting for input.
            if (-not $Run.Process.WaitForInputIdle(5000)) { throw 'The app window appeared but the app was not input-idle within 5 s.' }
            return $Run.Stopwatch.Elapsed.TotalSeconds
        }
        Start-Sleep -Milliseconds 10
    }
    throw "No window appeared within $TimeoutSec s."
}

function Measure-Median([double[]]$Values) {
    $sorted = $Values | Sort-Object
    $sorted[[int][Math]::Floor($sorted.Count / 2)]
}

# Peak working set over the sample window, then the close check. Includes child processes.
function Measure-Scenario([string]$Name) {
    $run = Start-App
    $null = Wait-Window $run
    $peak = 0.0
    $children = @()
    $end = [DateTime]::UtcNow.AddSeconds($MemorySampleSec)
    while ([DateTime]::UtcNow -lt $end) {
        $run.Process.Refresh()
        if ($run.Process.HasExited) { throw "${Name}: the app exited during the memory sample (code $($run.Process.ExitCode))." }
        $children = @(Get-Children $run.Process.Id)
        $sum = [Math]::Max($run.Process.PeakWorkingSet64, $run.Process.WorkingSet64)
        foreach ($id in $children) {
            $child = Get-Process -Id $id -ErrorAction SilentlyContinue
            if ($child) { $sum += $child.WorkingSet64 }
        }
        $peak = [Math]::Max($peak, $sum / 1MB)
        Start-Sleep -Milliseconds 250
    }
    $left = @(Stop-App $run.Process $children)
    [pscustomobject]@{ Name = $Name; PeakMiB = $peak; Children = $children.Count; Left = $left }
}

# Installed size in MiB (1 MiB = 1,048,576 bytes, the unit Explorer shows): everything the exe needs beside it (not symbols) plus the scripts (every folder given, so the installer scripts count).
$shipped = @(Get-ChildItem -LiteralPath $PublishDir -File -Recurse | Where-Object { $_.Extension -ne '.pdb' })
$scripts = @(Get-ChildItem -LiteralPath $ScriptsDir -Filter *.ps1)
$bytes = ($shipped | Measure-Object Length -Sum).Sum + ($scripts | Measure-Object Length -Sum).Sum
$sizeMiB = $bytes / 1MB
$native = @($shipped | Where-Object { $_.Name -ne (Split-Path $exe -Leaf) })
$rows.Add(('| Installed size | {0:N2} MiB | <= {1} MiB | {2} |' -f $sizeMiB, $MaxSizeMiB, $(if ($sizeMiB -le $MaxSizeMiB) { 'pass' } else { 'FAIL' })))
if ($sizeMiB -gt $MaxSizeMiB) { $failures.Add("Installed size $([Math]::Round($sizeMiB, 2)) MiB exceeds $MaxSizeMiB MiB") }

$hadKey = Test-Path $regPath
$backup = @()
if ($hadKey) {
    $key = Get-Item -LiteralPath $regPath
    foreach ($name in $key.GetValueNames()) {
        $backup += [pscustomobject]@{
            Name  = $name
            Kind  = [string]$key.GetValueKind($name)
            Value = $key.GetValue($name, $null, [Microsoft.Win32.RegistryValueOptions]::DoNotExpandEnvironmentNames)
        }
    }
}
try {
    # Scenario 1: no key, so the not-set-up screen.
    if ($hadKey) { Remove-Item -LiteralPath $regPath -Recurse -Force }

    # The untimed run loads the exe and its libraries into the disk cache, so the timed runs measure
    # startup and not a cold disk. The runner has no way to flush the cache.
    $warm = Start-App
    $null = Wait-Window $warm
    $null = Stop-App $warm.Process @(Get-Children $warm.Process.Id)

    $starts = @()
    for ($i = 0; $i -lt 3; $i++) {
        $run = Start-App
        $starts += Wait-Window $run
        $null = Stop-App $run.Process @(Get-Children $run.Process.Id)
    }
    $startMedian = Measure-Median $starts
    $startList = ($starts | ForEach-Object { '{0:N2}' -f $_ }) -join ', '
    $ok = $startMedian -le $MaxColdStartSec
    $rows.Add(('| Warm start, cache primed (median of 3; runs {0} s) | {1:N2} s | <= {2} s | {3} |' -f $startList, $startMedian, $MaxColdStartSec, $(if ($ok) { 'pass' } else { 'FAIL' })))
    if (-not $ok) { $failures.Add("Warm start median $([Math]::Round($startMedian, 2)) s exceeds $MaxColdStartSec s") }

    $notSetUp = Measure-Scenario 'not set up'

    # Scenario 2: key present, base URL unreachable, so the checking then offline path.
    New-Item -Path $regPath -Force | Out-Null
    New-ItemProperty -LiteralPath $regPath -Name DeviceToken -Value 'ci-footprint-token' -PropertyType String | Out-Null
    New-ItemProperty -LiteralPath $regPath -Name RewstBaseUrl -Value 'https://127.0.0.1:9' -PropertyType String | Out-Null
    $offline = Measure-Scenario 'checking, then offline'

    foreach ($result in @($notSetUp, $offline)) {
        $ok = $result.PeakMiB -le $MaxMemoryMiB
        $rows.Add(('| Peak memory, {0} ({1} s) | {2:N1} MiB | <= {3} MiB | {4} |' -f $result.Name, $MemorySampleSec, $result.PeakMiB, $MaxMemoryMiB, $(if ($ok) { 'pass' } else { 'FAIL' })))
        if (-not $ok) { $failures.Add("Peak memory on '$($result.Name)' $([Math]::Round($result.PeakMiB, 1)) MiB exceeds $MaxMemoryMiB MiB") }

        $ok = $result.Left.Count -eq 0
        $rows.Add(('| Left running {0} s after close, {1} | {2} process(es) ({3} child) | none | {4} |' -f $CloseWithinSec, $result.Name, $result.Left.Count, $result.Children, $(if ($ok) { 'pass' } else { 'FAIL' })))
        if (-not $ok) { $failures.Add("'$($result.Name)': $($result.Left.Count) process(es) still running $CloseWithinSec s after CloseMainWindow") }
    }
}
finally {
    # A thrown error mid-run would otherwise leave the app open.
    Get-Process -Name ([IO.Path]::GetFileNameWithoutExtension($exe)) -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
    if (Test-Path $regPath) { Remove-Item -LiteralPath $regPath -Recurse -Force }
    if ($hadKey) {
        New-Item -Path $regPath -Force | Out-Null
        foreach ($value in $backup) {
            # An unnamed (default) value is addressed as '(default)' by New-ItemProperty.
            $name = if ($value.Name -eq '') { '(default)' } else { $value.Name }
            New-ItemProperty -LiteralPath $regPath -Name $name -Value $value.Value -PropertyType $value.Kind | Out-Null
        }
    }
}

$summary = @('### Footprint', '', '| Measure | Result | Target | |', '| --- | --- | --- | --- |') + $rows
$summary += ''
$summary += 'Shipped files:'
$summary += ''
$summary += @($shipped + $scripts | Sort-Object Length -Descending | ForEach-Object { '- `{0}` {1:N2} MiB' -f $_.Name, ($_.Length / 1MB) })
$summary += ''
$summary += "Totals: $($shipped.Count) ($($native.Count) beside the exe: $(($native | ForEach-Object Name) -join ', ')) plus $($scripts.Count) script(s)."
$summary | ForEach-Object { Write-Host $_ }
Add-Content -LiteralPath $env:GITHUB_STEP_SUMMARY -Value $summary
if ($failures.Count -gt 0) { throw ("Footprint targets missed:`n" + ($failures -join "`n")) }
