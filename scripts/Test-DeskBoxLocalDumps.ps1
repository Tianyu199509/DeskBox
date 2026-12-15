[CmdletBinding()]
param(
    [ValidateSet('DeskBox.exe', 'DeskBox.Updater.exe')]
    [string]$ExecutableName = 'DeskBox.exe',
    [string]$DumpFolder,
    [DateTimeOffset]$Since = [DateTimeOffset]::UtcNow.AddDays(-7),
    [ValidateRange(0, 2147483647)]
    [int]$ProcessId = 0
)

# Read-only. Do not start or crash DeskBox, change system settings or emit
# filenames, paths or dump payloads. A registry entry alone is not a dump.
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$key = Join-Path 'HKLM:\Software\Microsoft\Windows\Windows Error Reporting\LocalDumps' $ExecutableName
$configured = Test-Path -LiteralPath $key
if (-not $DumpFolder -and $configured) {
    $DumpFolder = (Get-Item -LiteralPath $key).GetValue('DumpFolder', '')
}
if (-not $DumpFolder) { $DumpFolder = '%LOCALAPPDATA%\CrashDumps' }
$folder = [Environment]::ExpandEnvironmentVariables($DumpFolder)
$pattern = '^' + [regex]::Escape($ExecutableName) + '\.([1-9][0-9]*)\.dmp$'
$observed = $null
if (Test-Path -LiteralPath $folder -PathType Container) {
    $files = Get-ChildItem -LiteralPath $folder -File -Filter "$ExecutableName.*.dmp" |
        Where-Object { $_.LastWriteTimeUtc -ge $Since.UtcDateTime -and $_.Length -ge 32 -and
            -not ($_.Attributes -band [IO.FileAttributes]::ReparsePoint) } |
        Sort-Object LastWriteTimeUtc -Descending
    foreach ($file in $files) {
        if ($file.Name -notmatch $pattern) { continue }
        $number = 0
        if (-not [int]::TryParse($Matches[1], [ref]$number) -or ($ProcessId -and $number -ne $ProcessId)) { continue }
        try {
            $reader = [IO.BinaryReader]::new([IO.File]::OpenRead($file.FullName))
            try {
                if ($reader.ReadUInt32() -ne 0x504D444D) { continue }
                $null = $reader.ReadUInt32()
                $streams = $reader.ReadUInt32()
                $directory = $reader.ReadUInt32()
                if ($streams -eq 0 -or $directory -lt 32 -or ($directory + 12L * $streams) -gt $file.Length) { continue }
            } finally { $reader.Dispose() }
        } catch [IO.IOException] { continue }
        $observed = $file
        break
    }
}
[pscustomobject]@{
    Executable = $ExecutableName
    MachinePerExeKeyPresent = $configured
    DumpHeaderFound = $null -ne $observed
    ProcessId = $(if ($observed) { $number })
    LastWriteTimeUtc = $(if ($observed) { $observed.LastWriteTimeUtc })
    Bytes = $(if ($observed) { $observed.Length })
}
