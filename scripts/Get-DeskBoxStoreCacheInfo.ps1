# Read-only, for the affected Windows account. Output contains no paths or account identifiers.
[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'
$family = 'D1FC332A.DeskBoxWidgets_9wrwyy7mdh7s8'
$result = [ordered]@{
    WindowsBuild = [Environment]::OSVersion.Version.Build
    PackageVersion = 'unknown'
    PackageDrive = 'unknown'
    LocalCache = 'unknown'
    LinkType = 'unknown'
    TargetDrive = 'unknown'
    TargetLayout = 'unknown'
}
try {
    $package = Get-AppxPackage -Name 'D1FC332A.DeskBoxWidgets' |
        Where-Object { $_.PackageFamilyName -eq $family } | Select-Object -First 1
    if ($null -ne $package) {
        $result.PackageVersion = $package.Version.ToString()
        if ($package.InstallLocation -match '^([A-Za-z]:)\\') { $result.PackageDrive = $Matches[1] }
    }
    else { $result.PackageVersion = 'not registered' }
}
catch { $result.PackageVersion = 'package query unavailable' }

try {
    $entry = Get-Item -LiteralPath (Join-Path $env:LOCALAPPDATA "Packages\$family\LocalCache") -Force
    if (($entry.Attributes -band [IO.FileAttributes]::ReparsePoint) -eq 0) {
        $result.LocalCache = 'ordinary directory'
        $result.LinkType = 'none'
    }
    else {
        $result.LocalCache = 'reparse point'
        if ($entry.LinkType -in 'Junction', 'SymbolicLink') { $result.LinkType = $entry.LinkType }
        # Inspect link metadata only. Do not read the target or enumerate any user files.
        $target = [string](@($entry.Target)[0])
        if ($target.StartsWith('\??\') -or $target.StartsWith('\\?\')) { $target = $target.Substring(4) }
        if ($target -match '^([A-Za-z]:)\\') {
            $result.TargetDrive = $Matches[1]
            $user = [Security.Principal.WindowsIdentity]::GetCurrent()
            try {
                $expected = "$($result.TargetDrive)\WpSystem\$($user.User.Value)\AppData\Local\Packages\$family\LocalCache"
                if ($target.TrimEnd('\') -eq $expected) { $result.TargetLayout = 'WpSystem (current account and package)' }
                else { $result.TargetLayout = 'other local layout' }
            }
            finally { $user.Dispose() }
        }
    }
}
catch [System.Management.Automation.ItemNotFoundException] { $result.LocalCache = 'missing' }
catch { $result.LocalCache = 'unavailable' }

[pscustomobject]$result | Format-List
