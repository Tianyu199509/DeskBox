param(
    [ValidateSet("Debug", "Release")]
    [string]$Configuration = "Release",

    [ValidateSet("x64", "ARM64")]
    [string]$Platform = "x64",

    [string]$PackageCertificateKeyFile = "",

    [switch]$SignPackage,

    [switch]$NativeAot,

    [ValidateSet("SideloadOnly", "StoreUpload", "CI")]
    [string]$PackageBuildMode = "SideloadOnly",

    [string]$AppxBundle = "Never",

    [string]$OutputDir = ""
)

$ErrorActionPreference = "Stop"

$repoRoot = Resolve-Path (Join-Path $PSScriptRoot "..")
$project = Join-Path $repoRoot "src\DeskBox\DeskBox.csproj"
$dotnetFromRepo = Join-Path $repoRoot ".codex-temp\dotnet10\dotnet.exe"
$dotnet = if (Test-Path $dotnetFromRepo) { $dotnetFromRepo } else { "dotnet" }
$runtimeIdentifier = if ($Platform -eq "ARM64") { "win-arm64" } else { "win-x64" }

if ([string]::IsNullOrWhiteSpace($OutputDir)) {
    $OutputDir = Join-Path $repoRoot "artifacts\store-msix\"
}
elseif (-not [System.IO.Path]::IsPathRooted($OutputDir)) {
    $OutputDir = Join-Path $repoRoot $OutputDir
}

$OutputDir = [System.IO.Path]::GetFullPath($OutputDir)
$appxPackageDir = $OutputDir.TrimEnd(
        [System.IO.Path]::DirectorySeparatorChar,
        [System.IO.Path]::AltDirectorySeparatorChar) +
    [System.IO.Path]::DirectorySeparatorChar

New-Item -ItemType Directory -Path $OutputDir -Force | Out-Null

$signingEnabled = if ($SignPackage.IsPresent) { "true" } else { "false" }

$properties = @(
    "-p:Platform=$Platform",
    "-p:RuntimeIdentifier=$runtimeIdentifier",
    "-p:DeskBoxDistribution=Store",
    "-p:DeskBoxCreateMsixPackage=true",
    "-p:SelfContained=true",
    "-p:WindowsAppSDKSelfContained=false",
    "-p:PublishSingleFile=false",
    "-p:UapAppxPackageBuildMode=$PackageBuildMode",
    "-p:AppxBundle=$AppxBundle",
    "-p:AppxPackageDir=$appxPackageDir",
    "-p:AppxPackageSigningEnabled=$signingEnabled"
)

if ($NativeAot.IsPresent) {
    $properties += @(
        "-p:DeskBoxAotAudit=true",
        "-p:DeskBoxAotSmokeHarness=false",
        "-p:PublishAot=true",
        "-p:DeskBoxRustNative=true",
        "-p:DeskBoxQjsNative=true",
        "-p:DeskBoxRustCrtLinkage=Static",
        "-p:JsonSerializerIsReflectionEnabledByDefault=false",
        "-p:IlcUseEnvironmentalTools=true",
        "-p:PublishTrimmed=true"
    )
}
else {
    $properties += "-p:PublishTrimmed=false"
}

if (-not [string]::IsNullOrWhiteSpace($PackageCertificateKeyFile)) {
    $properties += "-p:PackageCertificateKeyFile=$PackageCertificateKeyFile"
}

# Store symbol packaging needs VCToolsInstallDir to retain its trailing
# separator. Supplying that path as a command-line property is unsafe when the
# Visual Studio root contains spaces, because Windows argument quoting can
# merge the next dotnet argument into the property. Reuse the scoped MSVC
# environment for both AOT and ordinary Store builds instead.
$environmentScript = Join-Path $PSScriptRoot "rust-arm64-msvc-environment.ps1"
. $environmentScript
$msvcEnvironment = Get-DeskBoxMsvcEnvironment -Platform $Platform
$environmentState = Enter-DeskBoxMsvcEnvironment -Toolchain $msvcEnvironment

try {
    & $dotnet publish $project -c $Configuration @properties -v:minimal
    $publishExitCode = $LASTEXITCODE
}
finally {
    if ($null -ne $environmentState) {
        Exit-DeskBoxMsvcEnvironment -State $environmentState
    }
}

if ($publishExitCode -ne 0) {
    exit $publishExitCode
}

if ($NativeAot -and $PackageBuildMode -eq 'StoreUpload' -and $AppxBundle -eq 'Never') {
    $publish = Join-Path $repoRoot "src\DeskBox\bin\$Platform\$Configuration\net10.0-windows10.0.22621.0\$runtimeIdentifier\publish"
    $msix = Get-ChildItem -LiteralPath $OutputDir -Filter "DeskBox_*_$Platform.msix" -Recurse -File |
        Sort-Object LastWriteTimeUtc -Descending | Select-Object -First 1
    if (!$msix) { throw "Missing Store MSIX for $Platform." }
    $sym = [IO.Path]::ChangeExtension($msix.FullName, '.appxsym')
    $upload = Join-Path $OutputDir ($msix.BaseName + '.msixupload')
    & python (Join-Path $PSScriptRoot 'assemble_store_symbols.py') $msix.FullName $publish $sym $upload
    if ($LASTEXITCODE -ne 0) { throw "StoreUpload native symbol verification failed for $Platform." }
}

Write-Host "Store MSIX output:" -ForegroundColor Cyan
Get-ChildItem -Path $OutputDir -Recurse -Include *.msix,*.msixbundle,*.msixupload,*.appxsym |
    Sort-Object LastWriteTime -Descending |
    Select-Object FullName, Length, LastWriteTime
