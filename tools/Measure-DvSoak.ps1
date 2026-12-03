#requires -Version 7.0
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Executable,
    [string]$Sequence,
    [string]$PowerTable,
    [ValidateRange(0.001, 43200.0)][double]$DurationMinutes = 720,
    [ValidateRange(1, 1000000)][int]$Rounds = 2000,
    [ValidateRange(1.0, 10000.0)][double]$TimeScale = 60,
    [ValidateRange(1, 300)][int]$SampleSeconds = 60,
    [ValidateRange(15, 3600)][int]$ShutdownGraceSeconds = 120,
    [ValidateRange(0.1, 100000.0)][double]$MinimumFreeGiB = 10,
    [string]$OutputRoot = (Join-Path ([IO.Path]::GetTempPath()) 'M57-DV-Soak')
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
if (!$Sequence) { $Sequence = Join-Path $root 'samples/Test Sequence/SGM8397-PreDV2-SequenceV3.5.xlsx' }
if (!$PowerTable) { $PowerTable = Join-Path $root 'samples/Test Power/1P.xlsx' }
$exePath = (Get-Item -LiteralPath $Executable).FullName
$sequencePath = (Get-Item -LiteralPath $Sequence).FullName
$powerPath = (Get-Item -LiteralPath $PowerTable).FullName
$runId = '{0:yyyyMMdd-HHmmss}-{1}' -f (Get-Date), ([guid]::NewGuid().ToString('N'))
$runRoot = Join-Path ([IO.Path]::GetFullPath($OutputRoot)) $runId
$data = Join-Path $runRoot 'data'
$metrics = Join-Path $runRoot 'metrics.csv'
$resultPath = Join-Path $runRoot 'cycle-result.json'
$reportPath = Join-Path $runRoot 'verification.json'
$volume = [IO.DriveInfo]::new([IO.Path]::GetPathRoot($runRoot))
if ($volume.AvailableFreeSpace / 1GB -lt $MinimumFreeGiB) {
    throw "Insufficient free space on $($volume.Name) before the simulation."
}
New-Item -ItemType Directory -Path $data | Out-Null

$culture = [Globalization.CultureInfo]::InvariantCulture
$launch = [Diagnostics.ProcessStartInfo]::new($exePath)
$launch.WorkingDirectory = Split-Path -Parent $exePath
$launch.UseShellExecute = $false
$launch.WindowStyle = [Diagnostics.ProcessWindowStyle]::Hidden
$launch.Environment['M57_DATA_DIR'] = $data
$arguments = @('--demo', 'run', '--script', $sequencePath, '--cycle', $powerPath,
    '--rounds', $Rounds.ToString($culture), '--interval', '60', '--timescale', $TimeScale.ToString($culture),
    '--soak-minutes', $DurationMinutes.ToString($culture), '--soak-result', $resultPath, '--exit')
foreach ($argument in $arguments) { $launch.ArgumentList.Add($argument) }

$inputFiles = @(Get-Item -LiteralPath $exePath, $sequencePath, $powerPath)
foreach ($name in @('FigKey Test Suite.dll', 'M57.Core.dll')) {
    $path = Join-Path $launch.WorkingDirectory $name
    if (Test-Path -LiteralPath $path -PathType Leaf) { $inputFiles += Get-Item -LiteralPath $path }
}
$manifest = [ordered]@{
    Mode = 'Simulation'
    Arguments = $arguments
    Files = @($inputFiles | ForEach-Object { Get-FileHash -LiteralPath $_.FullName })
    Volume = $volume.Name
    MinimumFreeGiB = $MinimumFreeGiB
    SampleSeconds = $SampleSeconds
    Started = [DateTimeOffset]::Now
}
$manifest | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath (Join-Path $runRoot 'manifest.json') -Encoding utf8
Write-Host "Evidence directory: $runRoot"

if (-not ('M57SoakGuiResources' -as [type])) {
    Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
public static class M57SoakGuiResources
{
    [DllImport("user32.dll")]
    public static extern uint GetGuiResources(IntPtr process, uint flags);
}
'@
}

$clock = [Diagnostics.Stopwatch]::StartNew()
$process = $null
$processId = $null
$exitCode = $null
$sampleCount = 0
$uiRespondingSamples = 0
$uiNotRespondingSamples = 0
$consecutiveUnresponsive = 0
$failures = [Collections.Generic.List[string]]::new()
$forcedStop = $false
try {
    $process = [Diagnostics.Process]::Start($launch)
    $processId = $process.Id
    while (!$process.HasExited) {
        $elapsed = $clock.Elapsed
        $free = $volume.AvailableFreeSpace / 1GB
        if ($free -lt $MinimumFreeGiB) {
            $failures.Add("The data volume dropped below $MinimumFreeGiB GiB free.")
            break
        }
        if ($elapsed.TotalSeconds -ge ($DurationMinutes * 60 + $ShutdownGraceSeconds)) {
            $failures.Add('The application exceeded the duration and shutdown grace period.')
            break
        }
        try {
            $process.Refresh()
            $privateMiB = [Math]::Round($process.PrivateMemorySize64 / 1MB, 2)
            $handles = $process.HandleCount
            $gdi = [M57SoakGuiResources]::GetGuiResources($process.Handle, 0)
            $userObjects = [M57SoakGuiResources]::GetGuiResources($process.Handle, 1)
            $ui = $null
            if ($process.MainWindowHandle -ne [IntPtr]::Zero) {
                $ui = $process.Responding
                if ($ui) { $uiRespondingSamples++ } else { $uiNotRespondingSamples++ }
            }
            $consecutiveUnresponsive = if ($ui -eq $false) { $consecutiveUnresponsive + 1 } else { 0 }
            [pscustomobject][ordered]@{
                Time = [DateTimeOffset]::Now.ToString('o')
                ElapsedSeconds = [Math]::Round($elapsed.TotalSeconds, 3)
                Pid = $processId
                PrivMiB = $privateMiB
                WsMiB = [Math]::Round($process.WorkingSet64 / 1MB, 2)
                Handles = $handles
                GdiObjects = $gdi
                UserObjects = $userObjects
                Threads = $process.Threads.Count
                UiResponding = $ui
                CpuSeconds = [Math]::Round($process.TotalProcessorTime.TotalSeconds, 3)
                FreeDiskGiB = [Math]::Round($free, 3)
            } | Export-Csv -LiteralPath $metrics -Append -NoTypeInformation -Encoding utf8
            $sampleCount++
        } catch [InvalidOperationException] {
            if (!$process.HasExited) { throw }
            break
        }
        if ($consecutiveUnresponsive -ge 2) {
            $failures.Add('The main window was unresponsive in two consecutive samples.')
            break
        }
        if ($privateMiB -gt 1000 -or $handles -gt 2500 -or $gdi -gt 500 -or $userObjects -gt 500) {
            $failures.Add("The application exceeded a resource ceiling (PrivateMiB=$privateMiB, Handles=$handles, GDI=$gdi, USER=$userObjects).")
            break
        }
        [void]$process.WaitForExit($SampleSeconds * 1000)
    }
} catch {
    $failures.Add($_.Exception.Message)
} finally {
    if ($null -ne $process) {
        if (!$process.HasExited) {
            $forcedStop = $true
            try {
                $process.Kill($true)
                if (!$process.WaitForExit(10000)) { $failures.Add('The isolated simulation process is still running.') }
            } catch {
                if (!$process.HasExited) { $failures.Add($_.Exception.Message) }
            }
        }
        if ($process.HasExited) { $exitCode = $process.ExitCode }
        $process.Dispose()
    }
    $clock.Stop()
}

$result = $null
if ($exitCode -ne 0) { $failures.Add("Application exit code: $exitCode") }
if (Test-Path -LiteralPath $resultPath -PathType Leaf) {
    try { $result = Get-Content -LiteralPath $resultPath -Raw | ConvertFrom-Json }
    catch { $failures.Add("Cannot read application result: $($_.Exception.Message)") }
} else {
    $failures.Add('The application did not produce a final cycle result.')
}

if ($null -ne $result) {
    if ($result.ProcessId -ne $processId -or !$result.ApplicationShutdownCompleted -or !$result.LogsFlushed) {
        $failures.Add('The application result does not confirm shutdown and log flush for the launched PID.')
    }
    $cycle = $result.Result
    if ($null -eq $cycle) {
        $failures.Add('The application did not complete a cycle run.')
    } else {
        if (!$cycle.DurationLimitReached -or $cycle.RoundsCompleted -lt 1) {
            $failures.Add('The cycle did not complete a full round at or after the requested duration.')
        }
        if ($cycle.Overall -ne 'PASS' -or $cycle.FailSteps -ne 0 -or $cycle.FailRows -ne 0 -or $cycle.Aborted) {
            $failures.Add("The application reported $($cycle.Overall) with $($cycle.FailSteps) failed steps and $($cycle.FailRows) fail rows.")
        }
        if ($cycle.BusLogWriteFailures -ne 0) { $failures.Add('The application reported CAN/UDS log write failures.') }
        foreach ($status in @('Pass', 'Fail', 'Warn', 'Skip')) {
            $count = ($cycle.Stations | Measure-Object -Property $status -Sum).Sum
            if ($count -ne $cycle.("${status}Steps")) { $failures.Add("Station totals do not match $status steps.") }
        }
        if (@($cycle.Stations.Index | Sort-Object -Unique).Count -ne 6 -or @($cycle.Stations | Where-Object Pass -lt 1).Count -gt 0) {
            $failures.Add('All six stations must have at least one passing step.')
        }
    }
}

$logDirectory = Join-Path $data 'logs'
$exceptionLogs = @(Get-ChildItem -LiteralPath $logDirectory -Filter 'app_exceptions_*.log' -File -ErrorAction SilentlyContinue)
if ($exceptionLogs.Count -gt 0) { $failures.Add("The application produced $($exceptionLogs.Count) exception log file(s).") }
$logFiles = @(Get-ChildItem -LiteralPath $logDirectory -Filter '*.log' -File -ErrorAction SilentlyContinue |
    Where-Object Name -NotLike 'app_exceptions_*')
if ($logFiles.Count -eq 0) { $failures.Add('No execution log files were found.') }
foreach ($file in $logFiles) {
    try {
        $errorLine = Select-String -LiteralPath $file.FullName -Pattern "`tERROR`t" -SimpleMatch -List
        if ($errorLine) { $failures.Add("$($file.Name) contains an ERROR entry.") }
    } catch {
        $failures.Add("Cannot verify execution log $($file.Name): $($_.Exception.Message)")
    }
}

[ordered]@{
    Passed = $failures.Count -eq 0
    ProcessId = $processId
    ApplicationExitCode = $exitCode
    ForcedStop = $forcedStop
    ElapsedSeconds = [Math]::Round($clock.Elapsed.TotalSeconds, 3)
    Samples = $sampleCount
    UiRespondingSamples = $uiRespondingSamples
    UiNotRespondingSamples = $uiNotRespondingSamples
    UiUnobservableSamples = $sampleCount - $uiRespondingSamples - $uiNotRespondingSamples
    FinalDataBytes = (Get-ChildItem -LiteralPath $data -Recurse -File | Measure-Object Length -Sum).Sum
    Failures = @($failures.ToArray())
} | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath $reportPath -Encoding utf8
Get-Content -LiteralPath $reportPath
if ($failures.Count -gt 0) { exit 1 }
