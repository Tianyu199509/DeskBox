<#
.SYNOPSIS
Verifies local signed DeskBox release assets before publishing to GitHub Releases, stable.json, Partner Center, and winget.

.DESCRIPTION
Automates final verification of:
1. Dual-architecture Direct installers (`DeskBox_Setup_<ver>_x64.exe` and `DeskBox_Setup_<ver>_arm64.exe`):
   - Authenticode `Status == Valid`, signer contains `CN=Tianyu Zhu`, issuer contains `Certum Code Signing`,
     and non-null RFC 3161 `TimeStamperCertificate`;
   - PE architecture (`0x8664` / `0xAA64`), PE `VersionInfo` (`<ver>` / `<ver>.0`), and `CompanyName == "Tianyu Zhu"`;
   - Byte-exact post-signing SHA-256 match against each `.exe.sha256` sidecar.
2. Combined Store upload package (`DeskBox_<ver>.0_x64_arm64.msixupload` or `DeskBox_<ver>_x64_arm64.msixupload`):
   - Contains `x64` + `arm64` `.appxsym` symbol archives and `.msixbundle`;
   - `AppxBundleManifest.xml` and both inner `x64`/`arm64` `AppxManifest.xml` files match `<ver>.0`,
     Store Identity (`D1FC332A.DeskBoxWidgets`), and Store `<PublisherDisplayName>朱天雨</PublisherDisplayName>`.
3. Repository version alignment via `Test-DeskBoxDirectReleaseConsistency.ps1`.
#>
[CmdletBinding()]
param(
    [string]$Version = "",

    [string]$ReleaseDirectory = "",

    [string]$X64InstallerPath = "",

    [string]$Arm64InstallerPath = "",

    [string]$MsixUploadPath = "",

    [string]$ExpectedSignerSubjectContains = "CN=Tianyu Zhu",

    [string]$ExpectedIssuerContains = "Certum Code Signing",

    [string]$ExpectedInstallerPublisher = "Tianyu Zhu",

    [string]$ExpectedStoreIdentityName = "D1FC332A.DeskBoxWidgets",

    [string]$ExpectedStoreIdentityPublisher = "CN=3B75AA4A-2433-4F71-9CC1-B644B26F474A",

    # Unicode escape keeps Windows PowerShell 5.1 independent of the host ANSI code page.
    [string]$ExpectedStorePublisherDisplayName = ([regex]::Unescape('\u6731\u5929\u96E8')),

    [switch]$SkipRepositoryConsistencyCheck,

    [switch]$AllowSelfSignedForTesting
)

$ErrorActionPreference = "Stop"
Set-StrictMode -Version Latest

if ($PSVersionTable.PSEdition -eq "Desktop") {
    Import-Module (Join-Path $PSHOME "Modules\Microsoft.PowerShell.Security\Microsoft.PowerShell.Security.psd1") -ErrorAction SilentlyContinue
    Import-Module (Join-Path $PSHOME "Modules\Microsoft.PowerShell.Utility\Microsoft.PowerShell.Utility.psd1") -ErrorAction SilentlyContinue
}

Add-Type -AssemblyName System.IO.Compression
Add-Type -AssemblyName System.IO.Compression.FileSystem

$repoRoot = [System.IO.Path]::GetFullPath((Join-Path $PSScriptRoot ".."))
$artifactRoot = [System.IO.Path]::GetFullPath((Join-Path $repoRoot ".artifacts"))

if ([string]::IsNullOrWhiteSpace($Version)) {
    $propsPath = Join-Path $repoRoot "src\Directory.Build.props"
    $propsText = Get-Content -LiteralPath $propsPath -Raw
    $verMatch = [regex]::Match($propsText, '<Version>([^<]+)</Version>')
    if (-not $verMatch.Success) {
        throw "Could not determine <Version> from '$propsPath'; supply -Version explicitly."
    }
    $Version = $verMatch.Groups[1].Value.Trim()
}

if ($Version -notmatch '^\d+\.\d+\.\d+$') {
    throw "Version must use 3-part SemVer format '<major>.<minor>.<patch>'; got '$Version'."
}
$fourPartVersion = "$Version.0"

if (-not $SkipRepositoryConsistencyCheck) {
    & (Join-Path $PSScriptRoot "Test-DeskBoxDirectReleaseConsistency.ps1") -ExpectedVersion $Version | Out-Host
}

function Get-PeMachine {
    param([Parameter(Mandatory = $true)][string]$Path)

    $stream = [System.IO.File]::OpenRead($Path)
    $reader = [System.IO.BinaryReader]::new($stream)
    try {
        if ($reader.ReadUInt16() -ne 0x5A4D) {
            throw "'$Path' is not a valid MZ/PE image."
        }
        $stream.Position = 0x3C
        $peOffset = $reader.ReadInt32()
        $stream.Position = $peOffset
        if ($reader.ReadUInt32() -ne 0x00004550) {
            throw "'$Path' does not contain a valid PE signature."
        }
        return $reader.ReadUInt16()
    }
    finally {
        $reader.Dispose()
        $stream.Dispose()
    }
}

function Get-MakeAppxPath {
    $hostSubdir = if ([System.Runtime.InteropServices.RuntimeInformation]::OSArchitecture -eq
        [System.Runtime.InteropServices.Architecture]::Arm64) { "arm64" } else { "x64" }

    $kitsRoot = Join-Path ${env:ProgramFiles(x86)} "Windows Kits\10\bin"
    if (Test-Path -LiteralPath $kitsRoot -PathType Container) {
        $candidate = Get-ChildItem -LiteralPath $kitsRoot -Directory |
            Where-Object { $_.Name -match '^\d+\.\d+\.\d+\.\d+$' } |
            Sort-Object { [version]$_.Name } -Descending |
            ForEach-Object { Join-Path $_.FullName "$hostSubdir\makeappx.exe" } |
            Where-Object { Test-Path -LiteralPath $_ -PathType Leaf } |
            Select-Object -First 1
        if ($null -ne $candidate) {
            return [System.IO.Path]::GetFullPath($candidate)
        }
    }

    $cmd = Get-Command makeappx.exe -ErrorAction SilentlyContinue
    if ($null -ne $cmd) {
        return $cmd.Source
    }

    throw "makeappx.exe was not found under Windows Kits 10 or on PATH."
}

function Build-CombinedStoreUploadFromStage7C1 {
    param(
        [Parameter(Mandatory = $true)][string]$StageRoot,
        [Parameter(Mandatory = $true)][string]$ThreePartVersion,
        [Parameter(Mandatory = $true)][string]$FourPartVersion
    )

    $x64StoreDir = Join-Path $StageRoot "win-x64\store"
    $arm64StoreDir = Join-Path $StageRoot "win-arm64\store"
    if (-not (Test-Path -LiteralPath $x64StoreDir -PathType Container) -or
        (-not (Test-Path -LiteralPath $arm64StoreDir -PathType Container))) {
        return $null
    }

    $x64Msix = Get-ChildItem -LiteralPath $x64StoreDir -Filter "DeskBox_${FourPartVersion}_x64.msix" -Recurse -File |
        Where-Object { $_.FullName -notmatch '[\\/]Dependencies[\\/]' } |
        Sort-Object LastWriteTime -Descending |
        Select-Object -First 1
    $arm64Msix = Get-ChildItem -LiteralPath $arm64StoreDir -Filter "DeskBox_${FourPartVersion}_arm64.msix" -Recurse -File |
        Where-Object { $_.FullName -notmatch '[\\/]Dependencies[\\/]' } |
        Sort-Object LastWriteTime -Descending |
        Select-Object -First 1
    $x64Sym = Get-ChildItem -LiteralPath $x64StoreDir -Filter "DeskBox_${FourPartVersion}_x64.appxsym" -Recurse -File |
        Sort-Object LastWriteTime -Descending |
        Select-Object -First 1
    $arm64Sym = Get-ChildItem -LiteralPath $arm64StoreDir -Filter "DeskBox_${FourPartVersion}_arm64.appxsym" -Recurse -File |
        Sort-Object LastWriteTime -Descending |
        Select-Object -First 1

    if ($null -eq $x64Msix -or $null -eq $arm64Msix -or $null -eq $x64Sym -or $null -eq $arm64Sym) {
        return $null
    }

    $combinedDir = Join-Path $StageRoot "store-combined"
    $combinedUploadPath = Join-Path $combinedDir "DeskBox_${FourPartVersion}_x64_arm64.msixupload"
    $newestInputTime = @(
        $x64Msix.LastWriteTimeUtc,
        $arm64Msix.LastWriteTimeUtc,
        $x64Sym.LastWriteTimeUtc,
        $arm64Sym.LastWriteTimeUtc
    ) | Sort-Object -Descending | Select-Object -First 1

    if ((Test-Path -LiteralPath $combinedUploadPath -PathType Leaf) -and
        (Get-Item -LiteralPath $combinedUploadPath).LastWriteTimeUtc -ge $newestInputTime) {
        return $combinedUploadPath
    }

    Write-Host "Assembling combined dual-architecture Store upload '$combinedUploadPath'..." -ForegroundColor Cyan
    if (Test-Path -LiteralPath $combinedDir) {
        Remove-Item -LiteralPath $combinedDir -Recurse -Force
    }
    $bundleInputDir = Join-Path $combinedDir "bundle-input"
    $uploadInputDir = Join-Path $combinedDir "upload-input"
    New-Item -ItemType Directory -Path $bundleInputDir -Force | Out-Null
    New-Item -ItemType Directory -Path $uploadInputDir -Force | Out-Null

    Copy-Item -LiteralPath $x64Msix.FullName -Destination (Join-Path $bundleInputDir $x64Msix.Name) -Force
    Copy-Item -LiteralPath $arm64Msix.FullName -Destination (Join-Path $bundleInputDir $arm64Msix.Name) -Force

    $bundlePath = Join-Path $combinedDir "DeskBox_${FourPartVersion}_x64_arm64.msixbundle"
    $makeAppx = Get-MakeAppxPath
    & $makeAppx bundle /d $bundleInputDir /p $bundlePath /bv $FourPartVersion /o | Out-Host
    if ($LASTEXITCODE -ne 0) {
        throw "makeappx.exe bundle failed with exit code $LASTEXITCODE."
    }

    Copy-Item -LiteralPath $bundlePath -Destination (Join-Path $uploadInputDir ([System.IO.Path]::GetFileName($bundlePath))) -Force
    Copy-Item -LiteralPath $x64Sym.FullName -Destination (Join-Path $uploadInputDir $x64Sym.Name) -Force
    Copy-Item -LiteralPath $arm64Sym.FullName -Destination (Join-Path $uploadInputDir $arm64Sym.Name) -Force

    [System.IO.Compression.ZipFile]::CreateFromDirectory(
        $uploadInputDir,
        $combinedUploadPath,
        [System.IO.Compression.CompressionLevel]::NoCompression,
        $false)

    return $combinedUploadPath
}

function Find-FileUnderDirectory {
    param(
        [Parameter(Mandatory = $true)][string]$Directory,
        [Parameter(Mandatory = $true)][string[]]$CandidateNames
    )

    foreach ($name in $CandidateNames) {
        $direct = Join-Path $Directory $name
        if (Test-Path -LiteralPath $direct -PathType Leaf) {
            return [System.IO.Path]::GetFullPath($direct)
        }
    }

    foreach ($name in $CandidateNames) {
        $nested = Get-ChildItem -LiteralPath $Directory -Filter $name -Recurse -File -ErrorAction SilentlyContinue |
            Sort-Object LastWriteTime -Descending |
            Select-Object -First 1
        if ($null -ne $nested) {
            return [System.IO.Path]::GetFullPath($nested.FullName)
        }
    }

    return ""
}

$expectedX64Name = "DeskBox_Setup_${Version}_x64.exe"
$expectedArm64Name = "DeskBox_Setup_${Version}_arm64.exe"
$expectedUploadNames = @(
    "DeskBox_${fourPartVersion}_x64_arm64.msixupload",
    "DeskBox_${Version}_x64_arm64.msixupload"
)

if (-not [string]::IsNullOrWhiteSpace($ReleaseDirectory)) {
    if (-not [System.IO.Path]::IsPathRooted($ReleaseDirectory)) {
        $ReleaseDirectory = Join-Path $repoRoot $ReleaseDirectory
    }
    $resolvedReleaseDir = [System.IO.Path]::GetFullPath($ReleaseDirectory)
    if (-not (Test-Path -LiteralPath $resolvedReleaseDir -PathType Container)) {
        throw "ReleaseDirectory does not exist: '$resolvedReleaseDir'."
    }

    if ([string]::IsNullOrWhiteSpace($X64InstallerPath)) {
        $X64InstallerPath = Find-FileUnderDirectory -Directory $resolvedReleaseDir -CandidateNames @($expectedX64Name)
    }
    if ([string]::IsNullOrWhiteSpace($Arm64InstallerPath)) {
        $Arm64InstallerPath = Find-FileUnderDirectory -Directory $resolvedReleaseDir -CandidateNames @($expectedArm64Name)
    }
    if ([string]::IsNullOrWhiteSpace($MsixUploadPath)) {
        $MsixUploadPath = Find-FileUnderDirectory -Directory $resolvedReleaseDir -CandidateNames $expectedUploadNames
    }
}
else {
    $stageRoot = Join-Path $artifactRoot "stage7c1-distribution"
    $releaseRootCandidate = Join-Path $artifactRoot "release-$Version"

    if ([string]::IsNullOrWhiteSpace($X64InstallerPath)) {
        foreach ($candidate in @(
                (Join-Path $releaseRootCandidate $expectedX64Name),
                (Join-Path $artifactRoot "release-${Version}-win-x64\direct-installer\$expectedX64Name"),
                (Join-Path $stageRoot "win-x64\direct-installer\$expectedX64Name"),
                (Join-Path $artifactRoot "signed-release-win-x64\direct-installer\$expectedX64Name")
            )) {
            if (Test-Path -LiteralPath $candidate -PathType Leaf) {
                $X64InstallerPath = $candidate
                break
            }
        }
    }

    if ([string]::IsNullOrWhiteSpace($Arm64InstallerPath)) {
        foreach ($candidate in @(
                (Join-Path $releaseRootCandidate $expectedArm64Name),
                (Join-Path $artifactRoot "release-${Version}-win-arm64\direct-installer\$expectedArm64Name"),
                (Join-Path $stageRoot "win-arm64\direct-installer\$expectedArm64Name"),
                (Join-Path $artifactRoot "signed-release-win-arm64\direct-installer\$expectedArm64Name")
            )) {
            if (Test-Path -LiteralPath $candidate -PathType Leaf) {
                $Arm64InstallerPath = $candidate
                break
            }
        }
    }

    if ([string]::IsNullOrWhiteSpace($MsixUploadPath)) {
        foreach ($dirCandidate in @(
                $releaseRootCandidate,
                (Join-Path $artifactRoot "release-${Version}-store-combined"),
                (Join-Path $stageRoot "store-combined")
            )) {
            if (Test-Path -LiteralPath $dirCandidate -PathType Container) {
                $found = Find-FileUnderDirectory -Directory $dirCandidate -CandidateNames $expectedUploadNames
                if (-not [string]::IsNullOrWhiteSpace($found)) {
                    $MsixUploadPath = $found
                    break
                }
            }
        }

        if ([string]::IsNullOrWhiteSpace($MsixUploadPath) -and (Test-Path -LiteralPath $stageRoot -PathType Container)) {
            $builtUpload = Build-CombinedStoreUploadFromStage7C1 `
                -StageRoot $stageRoot `
                -ThreePartVersion $Version `
                -FourPartVersion $fourPartVersion
            if (-not [string]::IsNullOrWhiteSpace($builtUpload)) {
                $MsixUploadPath = $builtUpload
            }
        }
    }
}

if ([string]::IsNullOrWhiteSpace($X64InstallerPath) -or -not (Test-Path -LiteralPath $X64InstallerPath -PathType Leaf)) {
    throw "Could not locate signed x64 installer '$expectedX64Name'. Supply -ReleaseDirectory or -X64InstallerPath."
}
if ([string]::IsNullOrWhiteSpace($Arm64InstallerPath) -or -not (Test-Path -LiteralPath $Arm64InstallerPath -PathType Leaf)) {
    throw "Could not locate signed ARM64 installer '$expectedArm64Name'. Supply -ReleaseDirectory or -Arm64InstallerPath."
}
if ([string]::IsNullOrWhiteSpace($MsixUploadPath) -or -not (Test-Path -LiteralPath $MsixUploadPath -PathType Leaf)) {
    throw "Could not locate combined Store upload ($($expectedUploadNames -join ' or ')). Supply -ReleaseDirectory or -MsixUploadPath."
}

$X64InstallerPath = [System.IO.Path]::GetFullPath($X64InstallerPath)
$Arm64InstallerPath = [System.IO.Path]::GetFullPath($Arm64InstallerPath)
$MsixUploadPath = [System.IO.Path]::GetFullPath($MsixUploadPath)

function Assert-SignedDirectInstaller {
    param(
        [Parameter(Mandatory = $true)][string]$InstallerPath,
        [Parameter(Mandatory = $true)][string]$ExpectedFileName,
        [Parameter(Mandatory = $true)][string]$ArchitectureLabel
    )

    $actualFileName = [System.IO.Path]::GetFileName($InstallerPath)
    if ($actualFileName -cne $ExpectedFileName) {
        throw "$ArchitectureLabel installer file name mismatch: actual '$actualFileName', expected '$ExpectedFileName'."
    }

    $sidecarPath = "$InstallerPath.sha256"
    if (-not (Test-Path -LiteralPath $sidecarPath -PathType Leaf)) {
        throw "$ArchitectureLabel installer SHA-256 sidecar is missing: '$sidecarPath'."
    }

    $peMachine = Get-PeMachine -Path $InstallerPath
    # Inno Setup 6 outer SetupLdr stub uses 0x014C (or 0x8664/0xAA64 on native SetupLdr builds).
    if ($peMachine -notin @([uint16]0x014C, [uint16]0x8664, [uint16]0xAA64)) {
        throw "$ArchitectureLabel installer has unexpected PE machine 0x$($peMachine.ToString('X4'))."
    }

    $sig = Get-AuthenticodeSignature -LiteralPath $InstallerPath
    if (-not $AllowSelfSignedForTesting) {
        if ($sig.Status -ne [System.Management.Automation.SignatureStatus]::Valid) {
            throw "$ArchitectureLabel installer '$actualFileName' Authenticode status is '$($sig.Status)' ($($sig.StatusMessage)); expected 'Valid'."
        }
        if ($null -eq $sig.SignerCertificate) {
            throw "$ArchitectureLabel installer '$actualFileName' has no SignerCertificate."
        }
        if ($sig.SignerCertificate.Subject -notlike "*$ExpectedSignerSubjectContains*") {
            throw "$ArchitectureLabel installer '$actualFileName' signer Subject '$($sig.SignerCertificate.Subject)' does not contain '$ExpectedSignerSubjectContains'."
        }
        if ($sig.SignerCertificate.Issuer -notlike "*$ExpectedIssuerContains*") {
            throw "$ArchitectureLabel installer '$actualFileName' issuer '$($sig.SignerCertificate.Issuer)' does not contain '$ExpectedIssuerContains'."
        }
        if ($null -eq $sig.TimeStamperCertificate) {
            throw "$ArchitectureLabel installer '$actualFileName' is missing an RFC 3161 TimeStamperCertificate."
        }
    }
    else {
        if ($sig.Status -eq [System.Management.Automation.SignatureStatus]::NotSigned -or $null -eq $sig.SignerCertificate) {
            throw "$ArchitectureLabel installer '$actualFileName' is unsigned."
        }
    }

    $actualSha256 = (Get-FileHash -LiteralPath $InstallerPath -Algorithm SHA256).Hash.ToUpperInvariant()
    $sidecarRaw = (Get-Content -LiteralPath $sidecarPath -Raw).Trim()
    # Support bare 64-hex sidecar (DeskBox convention) while rejecting malformed or mismatched hashes.
    if ($sidecarRaw -notmatch '^[0-9A-Fa-f]{64}$') {
        throw "$ArchitectureLabel sidecar '$sidecarPath' must contain a bare 64-character SHA-256 hex digest; got '$sidecarRaw'."
    }
    if ($sidecarRaw.ToUpperInvariant() -ne $actualSha256) {
        throw (
            "$ArchitectureLabel sidecar SHA-256 mismatch for '$actualFileName': " +
            "sidecar='$($sidecarRaw.ToUpperInvariant())' vs signed installer='$actualSha256'. " +
            "Regenerate the .sha256 sidecar AFTER Authenticode signing!"
        )
    }

    $versionInfo = (Get-Item -LiteralPath $InstallerPath).VersionInfo
    $fileTextVersion = ([string]$versionInfo.FileVersion).Trim()
    $productVersion = ([string]$versionInfo.ProductVersion).Trim()
    $numericFileVersion = "{0}.{1}.{2}.{3}" -f `
        $versionInfo.FileMajorPart,
        $versionInfo.FileMinorPart,
        $versionInfo.FileBuildPart,
        $versionInfo.FilePrivatePart
    $companyName = ([string]$versionInfo.CompanyName).Trim()

    if ($fileTextVersion -ne $Version -and $fileTextVersion -ne $fourPartVersion) {
        throw "$ArchitectureLabel installer FileVersion '$fileTextVersion' does not match '$Version'."
    }
    if ($productVersion -ne $fourPartVersion -and $productVersion -ne $Version) {
        throw "$ArchitectureLabel installer ProductVersion '$productVersion' does not match '$fourPartVersion'."
    }
    if ($numericFileVersion -ne $fourPartVersion) {
        throw "$ArchitectureLabel installer numeric VS_FIXEDFILEINFO version '$numericFileVersion' does not match '$fourPartVersion'."
    }
    if ($companyName -cne $ExpectedInstallerPublisher) {
        throw "$ArchitectureLabel installer CompanyName/Publisher '$companyName' does not match '$ExpectedInstallerPublisher'."
    }

    return [ordered]@{
        path              = $InstallerPath
        sidecar           = $sidecarPath
        bytes             = (Get-Item -LiteralPath $InstallerPath).Length
        sha256            = $actualSha256
        peMachine         = "0x$($peMachine.ToString('X4'))"
        fileVersion       = $numericFileVersion
        textVersion       = $fileTextVersion
        publisher         = $companyName
        signatureStatus   = $sig.Status.ToString()
        signerSubject     = $sig.SignerCertificate.Subject
        signerIssuer      = $sig.SignerCertificate.Issuer
        signerThumbprint  = $sig.SignerCertificate.Thumbprint
        timestamper       = if ($null -ne $sig.TimeStamperCertificate) { $sig.TimeStamperCertificate.Subject } else { $null }
    }
}

function Assert-StoreMsixUpload {
    param([Parameter(Mandatory = $true)][string]$UploadPath)

    $uploadZip = [System.IO.Compression.ZipFile]::OpenRead($UploadPath)
    try {
        $entryNames = @($uploadZip.Entries | ForEach-Object { $_.FullName } | Sort-Object)
        $bundleEntries = @($uploadZip.Entries | Where-Object { $_.FullName -like '*.msixbundle' })
        $symEntries = @($uploadZip.Entries | Where-Object { $_.FullName -like '*.appxsym' })

        if ($bundleEntries.Count -ne 1) {
            throw "Store upload '$UploadPath' must contain exactly 1 .msixbundle entry; found $($bundleEntries.Count) ($($entryNames -join ', '))."
        }
        if ($symEntries.Count -ne 2 -or
            -not ($symEntries | Where-Object { $_.Name -match '_x64\.appxsym$' }) -or
            -not ($symEntries | Where-Object { $_.Name -match '_arm64\.appxsym$' })) {
            throw "Store upload '$UploadPath' must contain both x64 and arm64 .appxsym symbol archives; found: $($symEntries.Name -join ', ')."
        }

        $bundleMemory = [System.IO.MemoryStream]::new()
        try {
            $bundleStream = $bundleEntries[0].Open()
            try {
                $bundleStream.CopyTo($bundleMemory)
            }
            finally {
                $bundleStream.Dispose()
            }
            $bundleMemory.Position = 0

            $sha256Engine = [System.Security.Cryptography.SHA256]::Create()
            try {
                $bundleSha256 = [System.BitConverter]::ToString(
                    $sha256Engine.ComputeHash($bundleMemory.ToArray())).Replace("-", "")
            }
            finally {
                $sha256Engine.Dispose()
            }
            $bundleMemory.Position = 0

            $bundleZip = [System.IO.Compression.ZipArchive]::new($bundleMemory, [System.IO.Compression.ZipArchiveMode]::Read, $true)
            try {
                $bundleManifestEntry = $bundleZip.GetEntry("AppxMetadata/AppxBundleManifest.xml")
                if ($null -eq $bundleManifestEntry) {
                    throw "Inner bundle '$($bundleEntries[0].FullName)' is missing AppxMetadata/AppxBundleManifest.xml."
                }

                $manifestReader = [System.IO.StreamReader]::new($bundleManifestEntry.Open(), [System.Text.Encoding]::UTF8, $true)
                try {
                    [xml]$bundleXml = $manifestReader.ReadToEnd()
                }
                finally {
                    $manifestReader.Dispose()
                }

                $bundleIdentity = $bundleXml.Bundle.Identity
                if ([string]$bundleIdentity.Name -cne $ExpectedStoreIdentityName -or
                    [string]$bundleIdentity.Publisher -cne $ExpectedStoreIdentityPublisher -or
                    [string]$bundleIdentity.Version -cne $fourPartVersion) {
                    throw (
                        "AppxBundleManifest Identity mismatch: Name='$($bundleIdentity.Name)', " +
                        "Publisher='$($bundleIdentity.Publisher)', Version='$($bundleIdentity.Version)' " +
                        "(expected Name='$ExpectedStoreIdentityName', Publisher='$ExpectedStoreIdentityPublisher', Version='$fourPartVersion')."
                    )
                }

                $appPackages = @($bundleXml.Bundle.Packages.Package | Where-Object { $_.Type -eq "application" })
                if ($appPackages.Count -ne 2) {
                    throw "AppxBundleManifest must contain exactly 2 application packages (x64 + arm64); found $($appPackages.Count)."
                }

                $verifiedArchs = [System.Collections.Generic.List[string]]::new()
                foreach ($expectedArch in @("x64", "arm64")) {
                    $pkgNode = $appPackages | Where-Object { ([string]$_.Architecture).ToLowerInvariant() -eq $expectedArch } | Select-Object -First 1
                    if ($null -eq $pkgNode) {
                        throw "AppxBundleManifest is missing application package for architecture '$expectedArch'."
                    }
                    if ([string]$pkgNode.Version -cne $fourPartVersion) {
                        throw "AppxBundleManifest '$expectedArch' package Version '$($pkgNode.Version)' does not match '$fourPartVersion'."
                    }

                    $innerMsixName = [string]$pkgNode.FileName
                    $innerMsixEntry = $bundleZip.GetEntry($innerMsixName)
                    if ($null -eq $innerMsixEntry) {
                        throw "Inner MSIX '$innerMsixName' referenced by AppxBundleManifest is missing from the bundle."
                    }

                    $msixMemory = [System.IO.MemoryStream]::new()
                    try {
                        $msixStream = $innerMsixEntry.Open()
                        try {
                            $msixStream.CopyTo($msixMemory)
                        }
                        finally {
                            $msixStream.Dispose()
                        }
                        $msixMemory.Position = 0

                        $msixZip = [System.IO.Compression.ZipArchive]::new($msixMemory, [System.IO.Compression.ZipArchiveMode]::Read, $true)
                        try {
                            & (Join-Path $PSScriptRoot 'Assert-DeskBoxRetailContent.ps1') -Paths @(
                                $msixZip.Entries | ForEach-Object { $_.FullName }
                            )
                            $appxManifestEntry = $msixZip.GetEntry("AppxManifest.xml")
                            if ($null -eq $appxManifestEntry) {
                                throw "Inner MSIX '$innerMsixName' is missing AppxManifest.xml."
                            }
                            $appxReader = [System.IO.StreamReader]::new($appxManifestEntry.Open(), [System.Text.Encoding]::UTF8, $true)
                            try {
                                [xml]$appxXml = $appxReader.ReadToEnd()
                            }
                            finally {
                                $appxReader.Dispose()
                            }

                            $pkgIdentity = $appxXml.Package.Identity
                            $pkgPubDisplay = [string]$appxXml.Package.Properties.PublisherDisplayName
                            if ([string]$pkgIdentity.Name -cne $ExpectedStoreIdentityName -or
                                [string]$pkgIdentity.Publisher -cne $ExpectedStoreIdentityPublisher -or
                                [string]$pkgIdentity.Version -cne $fourPartVersion -or
                                ([string]$pkgIdentity.ProcessorArchitecture).ToLowerInvariant() -ne $expectedArch) {
                                throw (
                                    "Inner MSIX '$innerMsixName' Identity mismatch: " +
                                    "Name='$($pkgIdentity.Name)', Publisher='$($pkgIdentity.Publisher)', " +
                                    "Version='$($pkgIdentity.Version)', Arch='$($pkgIdentity.ProcessorArchitecture)'."
                                )
                            }
                            if ($pkgPubDisplay -cne $ExpectedStorePublisherDisplayName) {
                                throw (
                                    "Inner MSIX '$innerMsixName' PublisherDisplayName '$pkgPubDisplay' does not match " +
                                    "Partner Center reserved display name '$ExpectedStorePublisherDisplayName'."
                                )
                            }
                            $verifiedArchs.Add($expectedArch)
                        }
                        finally {
                            $msixZip.Dispose()
                        }
                    }
                    finally {
                        $msixMemory.Dispose()
                    }
                }

                return [ordered]@{
                    path                  = $UploadPath
                    bytes                 = (Get-Item -LiteralPath $UploadPath).Length
                    sha256                = (Get-FileHash -LiteralPath $UploadPath -Algorithm SHA256).Hash.ToUpperInvariant()
                    entries               = $entryNames
                    bundleName            = $bundleEntries[0].Name
                    bundleBytes           = $bundleEntries[0].Length
                    bundleSha256          = $bundleSha256
                    bundleVersion         = $fourPartVersion
                    verifiedArchitectures = @($verifiedArchs.ToArray())
                    publisherDisplayName  = $ExpectedStorePublisherDisplayName
                }
            }
            finally {
                $bundleZip.Dispose()
            }
        }
        finally {
            $bundleMemory.Dispose()
        }
    }
    finally {
        $uploadZip.Dispose()
    }
}

$x64Verified = Assert-SignedDirectInstaller `
    -InstallerPath $X64InstallerPath `
    -ExpectedFileName $expectedX64Name `
    -ArchitectureLabel "x64"

$arm64Verified = Assert-SignedDirectInstaller `
    -InstallerPath $Arm64InstallerPath `
    -ExpectedFileName $expectedArm64Name `
    -ArchitectureLabel "ARM64"

if ($x64Verified.sha256 -eq $arm64Verified.sha256) {
    throw "x64 and ARM64 installers have identical SHA-256 digests ($($x64Verified.sha256)); verify distinct architecture builds."
}

$storeVerified = Assert-StoreMsixUpload -UploadPath $MsixUploadPath

Write-Host "Verified DeskBox $Version signed release assets (x64 + ARM64 Direct installers, SHA-256 sidecars, and dual-arch Store upload)." -ForegroundColor Green

[pscustomobject]@{
    Status         = "passed"
    Version        = $Version
    FileVersion    = $fourPartVersion
    X64Installer   = $x64Verified
    Arm64Installer = $arm64Verified
    StoreUpload    = $storeVerified
}
