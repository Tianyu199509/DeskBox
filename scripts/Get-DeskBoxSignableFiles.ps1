<#
.SYNOPSIS
Resolves the canonical list of first-party signable payloads in a DeskBox Direct publish directory
and optionally enforces the reverse anti-missed-signing Authenticode gate across all binaries/packages.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [string]$PublishDirectory,

    [string]$RepositoryRoot = "",

    [switch]$DisableRepositoryFeatureProbes,

    [switch]$RequireAll163Payloads,

    [switch]$VerifySigned,

    [switch]$AllowSelfSignedForTesting
)

$ErrorActionPreference = "Stop"
Set-StrictMode -Version Latest

if ($PSVersionTable.PSEdition -eq "Desktop") {
    Import-Module (Join-Path $PSHOME "Modules\Microsoft.PowerShell.Security\Microsoft.PowerShell.Security.psd1") -ErrorAction SilentlyContinue
    Import-Module (Join-Path $PSHOME "Modules\Microsoft.PowerShell.Utility\Microsoft.PowerShell.Utility.psd1") -ErrorAction SilentlyContinue
}

$resolvedPublishDir = [System.IO.Path]::GetFullPath($PublishDirectory)
if (-not (Test-Path -LiteralPath $resolvedPublishDir -PathType Container)) {
    throw "Publish directory does not exist: '$resolvedPublishDir'."
}

if ([string]::IsNullOrWhiteSpace($RepositoryRoot)) {
    $RepositoryRoot = Join-Path $PSScriptRoot ".."
}
$resolvedRepoRoot = [System.IO.Path]::GetFullPath($RepositoryRoot)

function Test-IsMicrosoftSignedFrameworkFile {
    param(
        [Parameter(Mandatory = $true)]
        [System.Management.Automation.Signature]$Signature
    )

    if ($Signature.Status -ne [System.Management.Automation.SignatureStatus]::Valid -or
        $null -eq $Signature.SignerCertificate) {
        return $false
    }

    return $Signature.SignerCertificate.Subject -match '(?:^|,\s*)O=Microsoft Corporation(?:,|$)'
}

$requiredRelativeNames = [System.Collections.Generic.List[string]]::new()
foreach ($coreName in @(
        "DeskBox.exe",
        "DeskBox.Updater.exe",
        "DeskBox.ThumbnailProxy.exe",
        "deskbox_native.dll",
        "deskbox_qjs.dll"
    )) {
    $requiredRelativeNames.Add($coreName)
}

$uiAccessMergedInRepo = (-not $DisableRepositoryFeatureProbes) -and (
    (Test-Path -LiteralPath (Join-Path $resolvedRepoRoot "native\deskbox-uiaccess\Cargo.toml") -PathType Leaf) -or
    (Test-Path -LiteralPath (Join-Path $resolvedRepoRoot "scripts\build-rust-uiaccess.ps1") -PathType Leaf)
)
if ($RequireAll163Payloads -or
    $uiAccessMergedInRepo -or
    (Test-Path -LiteralPath (Join-Path $resolvedPublishDir "DeskBox.UIAccess.exe") -PathType Leaf)) {
    $requiredRelativeNames.Add("DeskBox.UIAccess.exe")
}

$shellExtMergedInRepo = (-not $DisableRepositoryFeatureProbes) -and (
    (Test-Path -LiteralPath (Join-Path $resolvedRepoRoot "native\deskbox-shell-ext\Cargo.toml") -PathType Leaf) -or
    (Test-Path -LiteralPath (Join-Path $resolvedRepoRoot "scripts\build-rust-shell-ext.ps1") -PathType Leaf)
)
if ($RequireAll163Payloads -or
    $shellExtMergedInRepo -or
    (Test-Path -LiteralPath (Join-Path $resolvedPublishDir "deskbox_shell_ext.dll") -PathType Leaf)) {
    $requiredRelativeNames.Add("deskbox_shell_ext.dll")
}

$sparseMsixMergedInRepo = (-not $DisableRepositoryFeatureProbes) -and (
    (Test-Path -LiteralPath (Join-Path $resolvedRepoRoot "scripts\build-direct-shell-sparse-msix.ps1") -PathType Leaf) -or
    (Test-Path -LiteralPath (Join-Path $resolvedRepoRoot "src\DeskBox\ShellExtension\SparseAppxManifest.template.xml") -PathType Leaf)
)
if ($RequireAll163Payloads -or
    $sparseMsixMergedInRepo -or
    (Test-Path -LiteralPath (Join-Path $resolvedPublishDir "DeskBox.Shell.msix") -PathType Leaf)) {
    $requiredRelativeNames.Add("DeskBox.Shell.msix")
}

$missingFiles = [System.Collections.Generic.List[string]]::new()
$resolvedFirstPartyPaths = [System.Collections.Generic.List[string]]::new()
$firstPartyPathSet = [System.Collections.Generic.HashSet[string]]::new([System.StringComparer]::OrdinalIgnoreCase)

foreach ($relativeName in $requiredRelativeNames) {
    $fullPath = [System.IO.Path]::GetFullPath((Join-Path $resolvedPublishDir $relativeName))
    if (-not (Test-Path -LiteralPath $fullPath -PathType Leaf)) {
        $missingFiles.Add($relativeName)
        continue
    }
    $resolvedFirstPartyPaths.Add($fullPath)
    [void]$firstPartyPathSet.Add($fullPath)
}

if ($missingFiles.Count -gt 0) {
    throw "Direct publish directory '$resolvedPublishDir' is missing required first-party signable payload(s): $($missingFiles -join ', ')."
}

$signableExtensions = [System.Collections.Generic.HashSet[string]]::new([System.StringComparer]::OrdinalIgnoreCase)
foreach ($ext in @(".exe", ".dll", ".msix")) {
    [void]$signableExtensions.Add($ext)
}

$allBinaryOrPackageFiles = @(
    Get-ChildItem -LiteralPath $resolvedPublishDir -Recurse -File |
        Where-Object { $signableExtensions.Contains($_.Extension) } |
        Sort-Object FullName
)

$unlistedNonMicrosoftFiles = [System.Collections.Generic.List[string]]::new()
$signatureFailures = [System.Collections.Generic.List[string]]::new()
$publishRootPrefixLength = $resolvedPublishDir.TrimEnd('\', '/').Length + 1

foreach ($candidate in $allBinaryOrPackageFiles) {
    $candidateFull = [System.IO.Path]::GetFullPath($candidate.FullName)
    $relativePath = $candidateFull.Substring($publishRootPrefixLength).Replace('\', '/')
    $isRegisteredFirstParty = $firstPartyPathSet.Contains($candidateFull)
    $sig = Get-AuthenticodeSignature -LiteralPath $candidateFull
    $isMicrosoftFramework = Test-IsMicrosoftSignedFrameworkFile -Signature $sig

    if (-not $isRegisteredFirstParty -and -not $isMicrosoftFramework) {
        $unlistedNonMicrosoftFiles.Add("$relativePath (Status=$($sig.Status))")
    }

    if ($VerifySigned -and -not $isMicrosoftFramework) {
        if ($AllowSelfSignedForTesting) {
            if ($sig.Status -eq [System.Management.Automation.SignatureStatus]::NotSigned -or
                $null -eq $sig.SignerCertificate) {
                $signatureFailures.Add("$relativePath (Status=$($sig.Status): missing signature)")
            }
        }
        else {
            if ($sig.Status -ne [System.Management.Automation.SignatureStatus]::Valid) {
                $signatureFailures.Add("$relativePath (Status=$($sig.Status): $($sig.StatusMessage))")
            }
            elseif ($null -eq $sig.TimeStamperCertificate) {
                $signatureFailures.Add("$relativePath (Status=Valid, but missing RFC 3161 TimeStamperCertificate)")
            }
        }
    }
}

if ($unlistedNonMicrosoftFiles.Count -gt 0) {
    throw (
        "Unlisted non-Microsoft signable file(s) found in '$resolvedPublishDir': " +
        ($unlistedNonMicrosoftFiles -join ", ") +
        ". Register every first-party .exe/.dll/.msix in scripts/Get-DeskBoxSignableFiles.ps1 so nothing ships unsigned."
    )
}

if ($VerifySigned -and $signatureFailures.Count -gt 0) {
    throw (
        "Reverse Authenticode scan failed before installer compilation in '$resolvedPublishDir':`n" +
        ($signatureFailures | ForEach-Object { " - $_" } | Out-String).TrimEnd()
    )
}

return [string[]]$resolvedFirstPartyPaths.ToArray()
