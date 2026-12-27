<#
.SYNOPSIS
Generates multi-file Windows Package Manager (`winget-pkgs`) YAML manifests and a `Scoop` JSON manifest
for an Authenticode-signed DeskBox Direct release, in accordance with LICENSING.md Section 2.

.DESCRIPTION
Refuses to generate public package-manager manifests for unsigned or self-signed installers
(unless `-AllowSelfSignedForTesting` is explicitly supplied in automated local tests).
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [string]$Version,

    [Parameter(Mandatory = $true)]
    [string]$X64InstallerPath,

    [Parameter(Mandatory = $true)]
    [string]$Arm64InstallerPath,

    [string]$OutputDirectory = "",

    [string]$ScoopOutputPath = "",

    [switch]$SkipScoopManifest,

    [string]$ReleaseDate = "",

    [string]$DownloadUrlBase = "https://github.com/Tianyu199509/DeskBox/releases/download",

    [string]$ManifestSchemaVersion = "1.9.0",

    [string]$ExpectedSignerSubjectContains = "CN=Tianyu Zhu",

    [string]$ExpectedIssuerContains = "Certum Code Signing",

    [switch]$AllowSelfSignedForTesting
)

$ErrorActionPreference = "Stop"
Set-StrictMode -Version Latest

if ($PSVersionTable.PSEdition -eq "Desktop") {
    Import-Module (Join-Path $PSHOME "Modules\Microsoft.PowerShell.Security\Microsoft.PowerShell.Security.psd1") -ErrorAction SilentlyContinue
    Import-Module (Join-Path $PSHOME "Modules\Microsoft.PowerShell.Utility\Microsoft.PowerShell.Utility.psd1") -ErrorAction SilentlyContinue
}

if ($Version -notmatch '^\d+\.\d+\.\d+$') {
    throw "Version must use 3-part SemVer format '<major>.<minor>.<patch>'; got '$Version'."
}

$repoRoot = [System.IO.Path]::GetFullPath((Join-Path $PSScriptRoot ".."))
$artifactRoot = [System.IO.Path]::GetFullPath((Join-Path $repoRoot ".artifacts"))

$resolvedX64Path = [System.IO.Path]::GetFullPath($X64InstallerPath)
$resolvedArm64Path = [System.IO.Path]::GetFullPath($Arm64InstallerPath)

if (-not (Test-Path -LiteralPath $resolvedX64Path -PathType Leaf)) {
    throw "x64 installer does not exist: '$resolvedX64Path'."
}
if (-not (Test-Path -LiteralPath $resolvedArm64Path -PathType Leaf)) {
    throw "ARM64 installer does not exist: '$resolvedArm64Path'."
}

if ([string]::IsNullOrWhiteSpace($OutputDirectory)) {
    $OutputDirectory = Join-Path $artifactRoot "winget\manifests\t\Tianyu199509\DeskBox\$Version"
}
elseif (-not [System.IO.Path]::IsPathRooted($OutputDirectory)) {
    $OutputDirectory = Join-Path $repoRoot $OutputDirectory
}
$resolvedOutputDir = [System.IO.Path]::GetFullPath($OutputDirectory)

if (-not $SkipScoopManifest) {
    if ([string]::IsNullOrWhiteSpace($ScoopOutputPath)) {
        $ScoopOutputPath = Join-Path $artifactRoot "scoop\deskbox.json"
    }
    elseif (-not [System.IO.Path]::IsPathRooted($ScoopOutputPath)) {
        $ScoopOutputPath = Join-Path $repoRoot $ScoopOutputPath
    }
    $ScoopOutputPath = [System.IO.Path]::GetFullPath($ScoopOutputPath)
}

if ([string]::IsNullOrWhiteSpace($ReleaseDate)) {
    $ReleaseDate = (Get-Date).ToString("yyyy-MM-dd")
}
elseif ($ReleaseDate -notmatch '^\d{4}-\d{2}-\d{2}$') {
    throw "ReleaseDate must match 'YYYY-MM-DD'; got '$ReleaseDate'."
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

function Assert-SignedInstallerAndGetSha256 {
    param(
        [Parameter(Mandatory = $true)][string]$Path,
        [Parameter(Mandatory = $true)][string]$ExpectedSuffix,
        [Parameter(Mandatory = $true)][string]$ArchLabel
    )

    if (-not $Path.EndsWith($ExpectedSuffix, [System.StringComparison]::OrdinalIgnoreCase)) {
        throw "$ArchLabel installer file name '$([System.IO.Path]::GetFileName($Path))' must end with '$ExpectedSuffix'."
    }

    $sig = Get-AuthenticodeSignature -LiteralPath $Path
    if ($sig.Status -eq [System.Management.Automation.SignatureStatus]::NotSigned -or
        $null -eq $sig.SignerCertificate) {
        throw "Refusing to generate package-manager manifest: $ArchLabel installer '$Path' is not Authenticode-signed."
    }

    if (-not $AllowSelfSignedForTesting) {
        if ($sig.SignerCertificate.Subject -eq $sig.SignerCertificate.Issuer) {
            throw "Refusing to generate public manifest from self-signed certificate '$($sig.SignerCertificate.Subject)' on '$Path'."
        }
        if ($sig.Status -ne [System.Management.Automation.SignatureStatus]::Valid) {
            throw "$ArchLabel installer '$Path' Authenticode signature is not Valid: status=$($sig.Status) ($($sig.StatusMessage))."
        }
        if ($sig.SignerCertificate.Subject -notlike "*$ExpectedSignerSubjectContains*") {
            throw "$ArchLabel installer '$Path' signer '$($sig.SignerCertificate.Subject)' does not contain '$ExpectedSignerSubjectContains'."
        }
        if ($sig.SignerCertificate.Issuer -notlike "*$ExpectedIssuerContains*") {
            throw "$ArchLabel installer '$Path' issuer '$($sig.SignerCertificate.Issuer)' does not contain '$ExpectedIssuerContains'."
        }
        if ($null -eq $sig.TimeStamperCertificate) {
            throw "$ArchLabel installer '$Path' is missing an RFC 3161 TimeStamperCertificate."
        }
    }

    $machine = Get-PeMachine -Path $Path
    # Inno Setup's outer bootstrapper stub (SetupLdr) is 0x014C (x86) or 0x8664/0xAA64 depending on Inno build.
    if ($machine -notin @([uint16]0x014C, [uint16]0x8664, [uint16]0xAA64)) {
        throw "$ArchLabel installer '$Path' has unexpected PE machine 0x$($machine.ToString('X4'))."
    }

    $sha256 = (Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash.ToUpperInvariant()
    $sidecarPath = "$Path.sha256"
    if (Test-Path -LiteralPath $sidecarPath -PathType Leaf) {
        $sidecarHash = (Get-Content -LiteralPath $sidecarPath -Raw).Trim().ToUpperInvariant()
        if ($sidecarHash -ne $sha256) {
            throw "$ArchLabel sidecar '$sidecarPath' ($sidecarHash) does not match signed installer SHA-256 ($sha256)."
        }
    }

    return $sha256
}

$x64Sha256 = Assert-SignedInstallerAndGetSha256 -Path $resolvedX64Path -ExpectedSuffix "_x64.exe" -ArchLabel "x64"
$arm64Sha256 = Assert-SignedInstallerAndGetSha256 -Path $resolvedArm64Path -ExpectedSuffix "_arm64.exe" -ArchLabel "ARM64"
if ($x64Sha256 -eq $arm64Sha256) {
    throw "x64 and ARM64 installers resolved to the exact same SHA-256 ($x64Sha256); check input paths."
}

$trimmedBase = $DownloadUrlBase.TrimEnd('/')
$x64Url = "$trimmedBase/v$Version/DeskBox_Setup_${Version}_x64.exe"
$arm64Url = "$trimmedBase/v$Version/DeskBox_Setup_${Version}_arm64.exe"
$packageIdentifier = "Tianyu199509.DeskBox"
$innoProductCode = "{5E052824-3456-427E-9759-3BCAE078A1D3}_is1"

if (Test-Path -LiteralPath $resolvedOutputDir) {
    Remove-Item -LiteralPath $resolvedOutputDir -Recurse -Force
}
New-Item -ItemType Directory -Path $resolvedOutputDir -Force | Out-Null

$utf8NoBom = [System.Text.UTF8Encoding]::new($false)
function Write-LfUtf8File {
    param(
        [Parameter(Mandatory = $true)][string]$FilePath,
        [Parameter(Mandatory = $true)][string]$Content
    )

    $normalized = ($Content -replace "`r`n", "`n").TrimEnd("`n") + "`n"
    [System.IO.File]::WriteAllText($FilePath, $normalized, $utf8NoBom)
}

$versionManifestPath = Join-Path $resolvedOutputDir "$packageIdentifier.yaml"
$installerManifestPath = Join-Path $resolvedOutputDir "$packageIdentifier.installer.yaml"
$enUsManifestPath = Join-Path $resolvedOutputDir "$packageIdentifier.locale.en-US.yaml"
$zhCnManifestPath = Join-Path $resolvedOutputDir "$packageIdentifier.locale.zh-CN.yaml"

$versionManifest = @"
# yaml-language-server: `$schema=https://aka.ms/winget-manifest.version.$ManifestSchemaVersion.schema.json

PackageIdentifier: $packageIdentifier
PackageVersion: $Version
DefaultLocale: en-US
ManifestType: version
ManifestVersion: $ManifestSchemaVersion
"@

$installerManifest = @"
# yaml-language-server: `$schema=https://aka.ms/winget-manifest.installer.$ManifestSchemaVersion.schema.json

PackageIdentifier: $packageIdentifier
PackageVersion: $Version
MinimumOSVersion: 10.0.19041.0
InstallerType: inno
UpgradeBehavior: install
InstallModes:
  - interactive
  - silent
  - silentWithProgress
Protocols:
  - deskbox
FileExtensions:
  - dbxwidget
ReleaseDate: $ReleaseDate
AppsAndFeaturesEntries:
  - DisplayName: DeskBox $Version
    Publisher: Tianyu Zhu
    DisplayVersion: $Version
    ProductCode: '$innoProductCode'
Installers:
  - Architecture: x64
    Scope: user
    InstallerUrl: $x64Url
    InstallerSha256: $x64Sha256
    InstallerSwitches:
      Custom: /CURRENTUSER /DESKBOXOWNER=WINGET
    ProductCode: '$innoProductCode'
  - Architecture: x64
    Scope: machine
    ElevationRequirement: elevatesSelf
    InstallerUrl: $x64Url
    InstallerSha256: $x64Sha256
    InstallerSwitches:
      Custom: /ALLUSERS /DESKBOXOWNER=WINGET
    ProductCode: '$innoProductCode'
  - Architecture: arm64
    Scope: user
    InstallerUrl: $arm64Url
    InstallerSha256: $arm64Sha256
    InstallerSwitches:
      Custom: /CURRENTUSER /DESKBOXOWNER=WINGET
    ProductCode: '$innoProductCode'
  - Architecture: arm64
    Scope: machine
    ElevationRequirement: elevatesSelf
    InstallerUrl: $arm64Url
    InstallerSha256: $arm64Sha256
    InstallerSwitches:
      Custom: /ALLUSERS /DESKBOXOWNER=WINGET
    ProductCode: '$innoProductCode'
ManifestType: installer
ManifestVersion: $ManifestSchemaVersion
"@

$enUsManifest = @"
# yaml-language-server: `$schema=https://aka.ms/winget-manifest.defaultLocale.$ManifestSchemaVersion.schema.json

PackageIdentifier: $packageIdentifier
PackageVersion: $Version
PackageLocale: en-US
Publisher: Tianyu Zhu
PublisherUrl: https://deskbox.fun
PublisherSupportUrl: https://github.com/Tianyu199509/DeskBox/issues
PrivacyUrl: https://github.com/Tianyu199509/DeskBox/blob/main/docs/code-signing.md#privacy-statement
Author: Tianyu Zhu
PackageName: DeskBox
PackageUrl: https://deskbox.fun
License: GPL-3.0-or-Commercial
LicenseUrl: https://github.com/Tianyu199509/DeskBox/blob/main/LICENSING.md
Copyright: Copyright (c) 2026 Tianyu Zhu. All rights reserved.
ShortDescription: Native Windows 10/11 desktop organizer, workspace boxes, productivity widgets, and custom widget studio.
Description: DeskBox is a native Windows 10/11 desktop organization and lightweight widget suite built with WinUI 3, .NET Native AOT, and Rust. Organize desktop icons into collapsible workspace boxes, search files, manage todos, quick notes, clipboard history, Pomodoro timers, media controls, and declarative custom widgets offline.
Moniker: deskbox
Tags:
  - clipboard
  - desktop
  - desktop-customization
  - desktop-organizer
  - fences
  - launcher
  - productivity
  - todo
  - widgets
  - winui3
ReleaseNotesUrl: https://github.com/Tianyu199509/DeskBox/releases/tag/v$Version
ManifestType: defaultLocale
ManifestVersion: $ManifestSchemaVersion
"@

$zhShortDesc = [regex]::Unescape('\u539F\u751F Windows 10/11 \u684C\u9762\u6536\u7EB3\u683C\u3001\u6548\u7387\u5C0F\u7EC4\u4EF6\u4E0E\u81EA\u5B9A\u4E49\u7EC4\u4EF6\u5DE5\u574A\u3002')
$zhFullDesc = [regex]::Unescape('DeskBox \u662F\u57FA\u4E8E WinUI 3\u3001.NET Native AOT \u4E0E Rust \u539F\u751F\u5C42\u6784\u5EFA\u7684\u8F7B\u91CF\u7EA7 Windows 10/11 \u684C\u9762\u6574\u7406\u4E0E\u6548\u7387\u7EC4\u4EF6\u5DE5\u5177\uFF0C\u652F\u6301\u6587\u4EF6\u6536\u7EB3\u683C\u3001\u6587\u4EF6\u5939\u6620\u5C04\u3001\u5FEB\u6377\u7C98\u8D34\u3001\u5F85\u529E\u3001\u968F\u8BB0\u3001\u756A\u8304\u949F\u3001\u684C\u9762\u641C\u7D22\u4E0E\u58F0\u660E\u5F0F\u81EA\u5B9A\u4E49\u7EC4\u4EF6\u5DE5\u574A\u3002')
$zhTagClipboard = [regex]::Unescape('\u526A\u8D34\u677F')
$zhTagWidgets = [regex]::Unescape('\u5C0F\u7EC4\u4EF6')
$zhTagTodo = [regex]::Unescape('\u5F85\u529E')
$zhTagProductivity = [regex]::Unescape('\u6548\u7387')
$zhTagOrganizer = [regex]::Unescape('\u684C\u9762\u6574\u7406')
$zhTagBoxes = [regex]::Unescape('\u684C\u9762\u6536\u7EB3')
$zhTagDesktopWidgets = [regex]::Unescape('\u684C\u9762\u7EC4\u4EF6')

$zhCnManifest = @"
# yaml-language-server: `$schema=https://aka.ms/winget-manifest.locale.$ManifestSchemaVersion.schema.json

PackageIdentifier: $packageIdentifier
PackageVersion: $Version
PackageLocale: zh-CN
Publisher: Tianyu Zhu
PublisherUrl: https://deskbox.fun
PublisherSupportUrl: https://github.com/Tianyu199509/DeskBox/issues
PrivacyUrl: https://github.com/Tianyu199509/DeskBox/blob/main/docs/code-signing.md#privacy-statement
Author: Tianyu Zhu
PackageName: DeskBox
PackageUrl: https://deskbox.fun
License: GPL-3.0-or-Commercial
LicenseUrl: https://github.com/Tianyu199509/DeskBox/blob/main/LICENSING.md
Copyright: Copyright (c) 2026 Tianyu Zhu. All rights reserved.
ShortDescription: $zhShortDesc
Description: $zhFullDesc
Tags:
  - $zhTagClipboard
  - $zhTagWidgets
  - $zhTagTodo
  - $zhTagProductivity
  - $zhTagOrganizer
  - $zhTagBoxes
  - $zhTagDesktopWidgets
ReleaseNotesUrl: https://github.com/Tianyu199509/DeskBox/releases/tag/v$Version
ManifestType: locale
ManifestVersion: $ManifestSchemaVersion
"@

Write-LfUtf8File -FilePath $versionManifestPath -Content $versionManifest
Write-LfUtf8File -FilePath $installerManifestPath -Content $installerManifest
Write-LfUtf8File -FilePath $enUsManifestPath -Content $enUsManifest
Write-LfUtf8File -FilePath $zhCnManifestPath -Content $zhCnManifest

if (-not $SkipScoopManifest) {
    $scoopDir = Split-Path -Parent $ScoopOutputPath
    New-Item -ItemType Directory -Path $scoopDir -Force | Out-Null

    $scoopObject = [ordered]@{
        version     = $Version
        description = "Native Windows 10/11 desktop organizer, workspace boxes, and custom widget studio."
        homepage    = "https://deskbox.fun"
        license     = [ordered]@{
            identifier = "GPL-3.0-or-Commercial"
            url        = "https://github.com/Tianyu199509/DeskBox/blob/main/LICENSING.md"
        }
        architecture = [ordered]@{
            "64bit" = [ordered]@{
                url  = $x64Url
                hash = $x64Sha256.ToLowerInvariant()
            }
            "arm64" = [ordered]@{
                url  = $arm64Url
                hash = $arm64Sha256.ToLowerInvariant()
            }
        }
        installer   = [ordered]@{
            args = @(
                "/VERYSILENT",
                "/SUPPRESSMSGBOXES",
                "/NORESTART",
                "/CURRENTUSER",
                "/DESKBOXOWNER=SCOOP",
                '/DIR="$dir"'
            )
        }
        uninstaller = [ordered]@{
            file = "unins000.exe"
            args = @(
                "/VERYSILENT",
                "/SUPPRESSMSGBOXES",
                "/NORESTART"
            )
        }
        shortcuts   = @(
            , @("DeskBox.exe", "DeskBox")
        )
        checkver    = [ordered]@{
            github = "https://github.com/Tianyu199509/DeskBox"
        }
        autoupdate  = [ordered]@{
            architecture = [ordered]@{
                "64bit" = [ordered]@{
                    url  = "$trimmedBase/v`$version/DeskBox_Setup_`$version_x64.exe"
                    hash = [ordered]@{
                        url = "$trimmedBase/v`$version/DeskBox_Setup_`$version_x64.exe.sha256"
                    }
                }
                "arm64" = [ordered]@{
                    url  = "$trimmedBase/v`$version/DeskBox_Setup_`$version_arm64.exe"
                    hash = [ordered]@{
                        url = "$trimmedBase/v`$version/DeskBox_Setup_`$version_arm64.exe.sha256"
                    }
                }
            }
        }
    }

    Write-LfUtf8File -FilePath $ScoopOutputPath -Content ($scoopObject | ConvertTo-Json -Depth 8)
}

Write-Host "Generated winget manifests in '$resolvedOutputDir'." -ForegroundColor Green

[pscustomobject]@{
    Version           = $Version
    PackageIdentifier = $packageIdentifier
    WingetDirectory   = $resolvedOutputDir
    WingetFiles       = @(
        $versionManifestPath,
        $installerManifestPath,
        $enUsManifestPath,
        $zhCnManifestPath
    )
    ScoopManifest     = if (-not $SkipScoopManifest) { $ScoopOutputPath } else { $null }
    X64Sha256         = $x64Sha256
    Arm64Sha256       = $arm64Sha256
}
