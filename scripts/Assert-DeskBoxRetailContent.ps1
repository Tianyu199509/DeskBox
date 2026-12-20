# The desktop app, test runner and separately distributed Agent share a
# repository or build machine. Their file sets must stay separate. Never
# silently strip a file from a package that is about to be signed or audited.
[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [string[]]$Paths
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$blockedNames = @(
    'DeskBox\.Tests(?:\.|$)'
    'testhost(?:\.|$)'
    'xunit(?:\.|$)'
    'Microsoft\.(?:VisualStudio\.)?TestPlatform(?:\.|$)'
    'deskbox-install\.ps1$'
)
$pattern = '^(?:' + ($blockedNames -join '|') + ')'
$unexpected = @(
    foreach ($path in $Paths) {
        $leaf = ($path -split '[/\\]')[-1]
        if ($leaf -match $pattern) {
            $path
        }
    }
)
if ($unexpected.Count -gt 0) {
    throw "DeskBox retail payload includes test or Agent files: $($unexpected -join ', ')"
}
