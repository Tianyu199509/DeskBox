<#
.SYNOPSIS
Reads DeskBox startup checkpoints. By default this is a read-only analysis.
.EXAMPLE
.\measure-startup.ps1 -LogPath .\DeskBox-sanitized.log -Summary
.EXAMPLE
.\measure-startup.ps1 -ExePath .\DeskBox.exe -DataRoot .\test-profile -SimulateLogin
.DESCRIPTION
-ExePath launches one process for an interactive smoke test. It never terminates
another session. Use a development build that supports the supplied test root.
A simulated login measures the application only, not Windows sign-in latency.
#>
[CmdletBinding()]
param(
    [string]$ExePath,
    [int]$TimeoutSeconds = 60,
    [string]$LogPath,
    [string]$DataRoot,
    [switch]$SimulateLogin,
    [switch]$Summary
)
$ErrorActionPreference = 'Stop'
if (!$DataRoot) { $DataRoot = Join-Path $env:LOCALAPPDATA 'DeskBox' }
$DataRoot = [IO.Path]::GetFullPath($DataRoot)
if (!$LogPath) { $LogPath = Join-Path $DataRoot 'DeskBox.log' }

function Read-StartupCheckpoints {
    param([string]$FilePath, [int]$OnlyProcess, [long]$Offset)
    if (!(Test-Path -LiteralPath $FilePath -PathType Leaf)) { return }
    $sessions = @{}
    $records = [Collections.Generic.List[object]]::new()
    $stream = [IO.File]::Open($FilePath, 'Open', 'Read', [IO.FileShare]'ReadWrite,Delete')
    try {
        if ($Offset -le $stream.Length) { $stream.Position = $Offset }
        $reader = [IO.StreamReader]::new($stream, [Text.Encoding]::UTF8)
        while ($null -ne ($line = $reader.ReadLine())) {
            if ($line -notmatch '\[Startup\] pid=(\d+) (?:source=([\w-]+) )?phase=([\w-]+) processAgeMs=(\d+)') { continue }
            $processId = [int]$Matches[1]
            if ($OnlyProcess -and $processId -ne $OnlyProcess) { continue }
            $source = $Matches[2]
            $phase = $Matches[3]
            $age = [long]$Matches[4]
            $row = $sessions[$processId]
            if (!$row -or $phase -eq 'entry' -or ($phase -in 'on-launched','restore-start' -and
                    ($null -ne $row.ReadyMs -or $null -ne $row.RestoreStartMs))) {
                if (!$source) {
                    $source = if ($line -match 'login=True') { 'login' } else { 'manual' }
                }
                $stamp = if ($line -match '^\[([\d:. -]+)\]') { $Matches[1] } else { $null }
                $row = [pscustomobject]@{
                    Observed = $stamp
                    ProcessId = $processId
                    Source = $source
                    SessionAgeEstimateMs = $null
                    EntryMs = $null
                    DispatcherMs = $null
                    RestoreStartMs = $null
                    FirstVisibleMs = $null
                    FirstReadyMs = $null
                    RestoredMs = $null
                    ReadyMs = $null
                    DesktopLayerMs = $null
                }
                $sessions[$processId] = $row
                $records.Add($row)
            }
            switch ($phase) {
                'entry' {
                    $row.EntryMs = $age
                    if ($line -match 'sessionAgeEstimateMs=(\d+)') { $row.SessionAgeEstimateMs = [long]$Matches[1] }
                }
                'dispatcher-ready' { $row.DispatcherMs = $age }
                'restore-start' { $row.RestoreStartMs = $age }
                'first-widget-visible' {
                    # A later tray reveal of an intentionally hidden widget is not startup.
                    if ($null -eq $row.ReadyMs) { $row.FirstVisibleMs = $age }
                }
                'first-widget-ready' { $row.FirstReadyMs = $age }
                'restore-complete' { $row.RestoredMs = $age }
                'ready' { $row.ReadyMs = $age }
                'desktop-layer' { $row.DesktopLayerMs = $age }
            }
        }
    }
    finally { $stream.Dispose() }
    $records
}

function Get-StartupPercentile {
    param([object[]]$Rows, [string]$Field, [double]$Fraction)
    $samples = @($Rows | ForEach-Object { if ($null -ne $_.$Field) { $_.$Field } } | Sort-Object)
    if (!$samples.Count) { return $null }
    if ($Fraction -eq 0.5 -and ($samples.Count % 2) -eq 0) {
        $mid = [int]($samples.Count / 2)
        return ($samples[$mid - 1] + $samples[$mid]) / 2
    }
    $samples[[int][Math]::Ceiling($Fraction * $samples.Count) - 1]
}

if ($ExePath) {
    $exe = (Resolve-Path -LiteralPath $ExePath).Path
    $start = [Diagnostics.ProcessStartInfo]::new($exe)
    $start.WorkingDirectory = Split-Path -Parent $exe
    $start.UseShellExecute = $false
    $start.WindowStyle = [Diagnostics.ProcessWindowStyle]::Hidden
    if ($PSBoundParameters.ContainsKey('DataRoot')) {
        $start.EnvironmentVariables['DESKBOX_DEV_DATA_ROOT'] = $DataRoot
        $start.EnvironmentVariables['DESKBOX_AOT_PREVIEW_DATA_ROOT'] = $DataRoot
    }
    if ($SimulateLogin) { $start.Arguments = '--startup' }
    $offset = if (Test-Path -LiteralPath $LogPath) { (Get-Item -LiteralPath $LogPath).Length } else { 0 }
    $process = [Diagnostics.Process]::Start($start)
    try {
        $deadline = [DateTime]::UtcNow.AddSeconds($TimeoutSeconds)
        do {
            Start-Sleep -Milliseconds 250
            $rows = @(Read-StartupCheckpoints $LogPath $process.Id $offset)
            if ($rows.Count -and $null -ne $rows[-1].ReadyMs) { break }
        } while (!$process.HasExited -and [DateTime]::UtcNow -lt $deadline)
        if (!$rows.Count -or $null -eq $rows[-1].ReadyMs) {
            Write-Warning "No ready checkpoint for PID $($process.Id). Check the log path, build and existing instance."
        }
    }
    finally { $process.Dispose() }
}
else {
    if ($SimulateLogin) { throw '-SimulateLogin requires -ExePath.' }
    if (!(Test-Path -LiteralPath $LogPath)) { throw "Missing log file $LogPath" }
    $rows = @(Read-StartupCheckpoints $LogPath 0 0)
}
if (!$rows.Count) { Write-Warning 'No matching startup checkpoints.'; return }
if (!$Summary) { $rows; return }

foreach ($group in ($rows | Group-Object Source)) {
    $samples = $group.Group
    # Acceptance targets from the startup investigation, relative to process creation.
    $firstTarget = if ($group.Name -eq 'manual') { 1000 } else { 3000 }
    [pscustomobject]@{
        Source = $group.Name
        Attempts = $samples.Count
        Completed = @($samples | Where-Object { $null -ne $_.ReadyMs }).Count
        WithReadyWidget = @($samples | Where-Object { $null -ne $_.FirstReadyMs }).Count
        FirstReadyTargetMs = $firstTarget
        FirstReadyWithinTarget = @($samples | Where-Object {
            $null -ne $_.FirstReadyMs -and $_.FirstReadyMs -le $firstTarget
        }).Count
        RestoreTargetMs = 5000
        WithRestoreTime = @($samples | Where-Object { $null -ne $_.RestoredMs }).Count
        RestoredWithinTarget = @($samples | Where-Object {
            $null -ne $_.RestoredMs -and $_.RestoredMs -le 5000
        }).Count
        FirstVisibleMedianMs = Get-StartupPercentile $samples FirstVisibleMs 0.5
        FirstReadyMedianMs = Get-StartupPercentile $samples FirstReadyMs 0.5
        FirstReadyP95Ms = Get-StartupPercentile $samples FirstReadyMs 0.95
        RestoreMedianMs = Get-StartupPercentile $samples RestoredMs 0.5
        RestoreP95Ms = Get-StartupPercentile $samples RestoredMs 0.95
        ReadyMedianMs = Get-StartupPercentile $samples ReadyMs 0.5
    }
}
