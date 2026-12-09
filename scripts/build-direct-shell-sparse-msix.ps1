[CmdletBinding()]
param(
    [ValidateSet("x64", "ARM64")]
    [string]$Platform = "x64",

    [string]$Version = "",

    [string]$OutputDirectory = "",

    [string]$IntermediateDirectory = ""
)

$ErrorActionPreference = "Stop"
Set-StrictMode -Version Latest

if ($PSVersionTable.PSEdition -eq "Desktop") {
    Import-Module (Join-Path $PSHOME "Modules\Microsoft.PowerShell.Utility\Microsoft.PowerShell.Utility.psd1") -ErrorAction SilentlyContinue
}

$repoRoot = [System.IO.Path]::GetFullPath((Join-Path $PSScriptRoot ".."))
$propsPath = Join-Path $repoRoot "src\Directory.Build.props"
$templatePath = Join-Path $repoRoot "src\DeskBox\ShellExtension\SparseAppxManifest.template.xml"

if (-not (Test-Path -LiteralPath $templatePath -PathType Leaf)) {
    throw "Sparse AppxManifest template was not found: '$templatePath'."
}

if ([string]::IsNullOrWhiteSpace($Version)) {
    [xml]$propsXml = Get-Content -LiteralPath $propsPath -Raw
    $fileVersionNode = $propsXml.SelectSingleNode("/Project/PropertyGroup/FileVersion")
    if ($null -eq $fileVersionNode -or [string]::IsNullOrWhiteSpace($fileVersionNode.InnerText)) {
        throw "Could not resolve <FileVersion> from '$propsPath'."
    }
    $Version = $fileVersionNode.InnerText.Trim()
}

$parsedVer = $null
if (-not [Version]::TryParse($Version, [ref]$parsedVer)) {
    throw "Invalid MSIX version '$Version'; expected a 3- or 4-part numeric version."
}
$fourPartVersion = "{0}.{1}.{2}.{3}" -f `
    $parsedVer.Major, `
    $parsedVer.Minor, `
    ([Math]::Max(0, $parsedVer.Build)), `
    ([Math]::Max(0, $parsedVer.Revision))

$archToken = if ($Platform -eq "ARM64") { "arm64" } else { "x64" }
$outputRoot = if ([string]::IsNullOrWhiteSpace($OutputDirectory)) {
    [System.IO.Path]::GetFullPath((Join-Path $repoRoot ".artifacts\direct-shell-sparse-msix\$Platform"))
}
else {
    [System.IO.Path]::GetFullPath($OutputDirectory)
}
$stagingRoot = if ([string]::IsNullOrWhiteSpace($IntermediateDirectory)) {
    [System.IO.Path]::GetFullPath((Join-Path $repoRoot ".artifacts\direct-shell-sparse-msix\staging-$Platform-$PID"))
}
else {
    [System.IO.Path]::GetFullPath($IntermediateDirectory)
}

function Get-MakeAppxPath {
    $command = Get-Command makeappx.exe -ErrorAction SilentlyContinue
    if ($null -ne $command) {
        return $command.Source
    }

    $processArchitecture = [System.Runtime.InteropServices.RuntimeInformation]::ProcessArchitecture
    $preferredArchitecture = if ($processArchitecture -eq [System.Runtime.InteropServices.Architecture]::Arm64) {
        "arm64"
    }
    else {
        "x64"
    }

    $kitsBin = Join-Path ${env:ProgramFiles(x86)} "Windows Kits\10\bin"
    $candidate = Get-ChildItem -LiteralPath $kitsBin -Filter makeappx.exe -Recurse -File -ErrorAction SilentlyContinue |
        Where-Object {
            $_.Directory.Name -ieq $preferredArchitecture -or
            ($preferredArchitecture -eq "arm64" -and $_.Directory.Name -ieq "x64")
        } |
        Sort-Object FullName -Descending |
        Select-Object -First 1
    if ($null -eq $candidate) {
        throw "MakeAppx.exe was not found in PATH or Windows Kits\10\bin."
    }

    return $candidate.FullName
}

$makeAppx = Get-MakeAppxPath
$storeAssetsDir = Join-Path $repoRoot "src\DeskBox\Assets\Store"
$sourceStoreLogo = Join-Path $storeAssetsDir "StoreLogo.png"
$sourceSquare44 = Join-Path $storeAssetsDir "Square44x44Logo.png"
$sourceSquare150 = Join-Path $storeAssetsDir "Square150x150Logo.png"

foreach ($asset in @($sourceStoreLogo, $sourceSquare44, $sourceSquare150)) {
    if (-not (Test-Path -LiteralPath $asset -PathType Leaf)) {
        throw "Required logo asset for Sparse MSIX was not found: '$asset'."
    }
}

if (Test-Path -LiteralPath $stagingRoot) {
    Remove-Item -LiteralPath $stagingRoot -Recurse -Force
}
$stagingAssetsDir = Join-Path $stagingRoot "Assets"
New-Item -ItemType Directory -Path $stagingAssetsDir -Force | Out-Null
New-Item -ItemType Directory -Path $outputRoot -Force | Out-Null

$manifestContent = (Get-Content -LiteralPath $templatePath -Raw) `
    -replace '__VERSION__', $fourPartVersion `
    -replace '__ARCH__', $archToken
$stagedManifestPath = Join-Path $stagingRoot "AppxManifest.xml"
[System.IO.File]::WriteAllText(
    $stagedManifestPath,
    $manifestContent,
    [System.Text.UTF8Encoding]::new($false))

Copy-Item -LiteralPath $sourceStoreLogo -Destination (Join-Path $stagingAssetsDir "ShellLogo.png") -Force
Copy-Item -LiteralPath $sourceSquare44 -Destination (Join-Path $stagingAssetsDir "ShellSquare44x44Logo.png") -Force
Copy-Item -LiteralPath $sourceSquare150 -Destination (Join-Path $stagingAssetsDir "ShellSquare150x150Logo.png") -Force

$outputMsix = Join-Path $outputRoot "DeskBox.Shell.msix"
if (Test-Path -LiteralPath $outputMsix -PathType Leaf) {
    Remove-Item -LiteralPath $outputMsix -Force
}

try {
    # /nv skips checking external payload files (DeskBox.ThumbnailProxy.exe and deskbox_shell_ext.dll
    # live in the external install directory via uap10:AllowExternalContent), while full XSD validation runs.
    $packOutput = (& $makeAppx pack /d $stagingRoot /p $outputMsix /nv /o 2>&1) | Out-String
    if ($LASTEXITCODE -ne 0) {
        throw "MakeAppx pack failed (exit $LASTEXITCODE):`n$packOutput"
    }
}
finally {
    if ([string]::IsNullOrWhiteSpace($IntermediateDirectory) -and (Test-Path -LiteralPath $stagingRoot)) {
        Remove-Item -LiteralPath $stagingRoot -Recurse -Force -ErrorAction SilentlyContinue
    }
}

if (-not (Test-Path -LiteralPath $outputMsix -PathType Leaf)) {
    throw "Sparse MSIX build did not produce '$outputMsix'."
}

$msixItem = Get-Item -LiteralPath $outputMsix
$msixItem.LastWriteTimeUtc = [DateTime]::UtcNow

[PSCustomObject]@{
    Platform = $Platform
    Architecture = $archToken
    Version = $fourPartVersion
    MsixPath = $outputMsix
    Bytes = $msixItem.Length
    Sha256 = (Get-FileHash -LiteralPath $outputMsix -Algorithm SHA256).Hash
    MakeAppx = $makeAppx
}
