[CmdletBinding()]
param(
    [ValidateSet("x64", "ARM64")]
    [string]$Platform = "x64",

    [string]$DotNetPath = "",

    [string]$SignThumbprint = "",

    [string[]]$TimestampUrls = @(
        "http://timestamp.sectigo.com",
        "http://timestamp.acs.microsoft.com",
        "http://time.certum.pl",
        "http://timestamp.digicert.com"
    )
)

$ErrorActionPreference = "Stop"
Set-StrictMode -Version Latest

$repoRoot = [System.IO.Path]::GetFullPath((Join-Path $PSScriptRoot ".."))
$artifactRoot = [System.IO.Path]::GetFullPath((Join-Path $repoRoot ".artifacts\aot-retail"))
$runtimeIdentifier = if ($Platform -eq "ARM64") { "win-arm64" } else { "win-x64" }
$expectedMachine = if ($Platform -eq "ARM64") { 0xAA64 } else { 0x8664 }
$runRoot = [System.IO.Path]::GetFullPath((Join-Path $artifactRoot $runtimeIdentifier))
$buildArtifactsDir = Join-Path $runRoot "build"
$publishDir = Join-Path $runRoot "publish"
$symbolsDir = Join-Path $runRoot "symbols"
$rustIntermediateDir = Join-Path $runRoot "rust-staging"
$rustCargoTargetDir = Join-Path $runRoot "rust-target"
$qjsIntermediateDir = Join-Path $runRoot "qjs-staging"
$qjsObjDir = Join-Path $runRoot "qjs-obj"
$logPath = Join-Path $runRoot "publish.log"
$summaryPath = Join-Path $runRoot "summary.json"
$project = Join-Path $repoRoot "src\DeskBox\DeskBox.csproj"
$updaterProject = Join-Path $repoRoot "src\DeskBox.Updater\DeskBox.Updater.csproj"
$toolchainScript = Join-Path $PSScriptRoot "rust-arm64-msvc-environment.ps1"
$stopwatch = [System.Diagnostics.Stopwatch]::StartNew()

function Assert-PathInsideRoot {
    param(
        [Parameter(Mandatory)][string]$Root,
        [Parameter(Mandatory)][string]$Candidate
    )

    $normalizedRoot = [System.IO.Path]::GetFullPath($Root).TrimEnd('\', '/')
    $normalizedCandidate = [System.IO.Path]::GetFullPath($Candidate)
    if (-not $normalizedCandidate.StartsWith(
            $normalizedRoot + [System.IO.Path]::DirectorySeparatorChar,
            [System.StringComparison]::OrdinalIgnoreCase)) {
        throw "Refusing to modify an AOT retail path outside '$normalizedRoot': '$normalizedCandidate'."
    }
}

function Copy-WindowsAppRuntimeInsightsResource {
    param(
        [Parameter(Mandatory)][string]$AssetsPath,
        [Parameter(Mandatory)][ValidateSet("x64", "arm64")][string]$NativePlatform,
        [Parameter(Mandatory)][string]$DestinationDirectory
    )

    if (-not (Test-Path -LiteralPath $AssetsPath -PathType Leaf)) {
        throw "The restored DeskBox assets file is missing: '$AssetsPath'."
    }

    $assets = Get-Content -LiteralPath $AssetsPath -Raw | ConvertFrom-Json
    $runtimeLibraries = @(
        $assets.libraries.PSObject.Properties |
            Where-Object Name -Like "Microsoft.WindowsAppSDK.Runtime/*"
    )
    if ($runtimeLibraries.Count -ne 1) {
        throw "Expected exactly one restored Microsoft.WindowsAppSDK.Runtime package, found $($runtimeLibraries.Count)."
    }

    $runtimeLibrary = $runtimeLibraries[0]
    $packageRelativePath = [string]$runtimeLibrary.Value.path
    $frameworkMsixRelativePath =
        "tools/MSIX/win10-$NativePlatform/Microsoft.WindowsAppRuntime.2.msix"
    if ($frameworkMsixRelativePath -notin @($runtimeLibrary.Value.files)) {
        throw "The restored $($runtimeLibrary.Name) package does not declare '$frameworkMsixRelativePath'."
    }

    $runtimePackageDirectories = @(
        foreach ($packageRootValue in @($assets.packageFolders.PSObject.Properties.Name)) {
            $packageRoot = [System.IO.Path]::GetFullPath($packageRootValue).TrimEnd('\', '/')
            $candidate = [System.IO.Path]::GetFullPath((Join-Path $packageRoot $packageRelativePath))
            if (-not $candidate.StartsWith(
                    $packageRoot + [System.IO.Path]::DirectorySeparatorChar,
                    [System.StringComparison]::OrdinalIgnoreCase)) {
                throw "Refusing to read a restored package path outside '$packageRoot': '$candidate'."
            }
            if (Test-Path -LiteralPath $candidate -PathType Container) {
                $candidate
            }
        }
    )
    if ($runtimePackageDirectories.Count -eq 0) {
        throw "The restored $($runtimeLibrary.Name) package directory was not found in any NuGet package folder."
    }

    $frameworkMsixCandidates = @(
        foreach ($packageDirectory in $runtimePackageDirectories) {
            $candidate = Join-Path $packageDirectory $frameworkMsixRelativePath
            if (Test-Path -LiteralPath $candidate -PathType Leaf) {
                $candidate
            }
        }
    )
    if ($frameworkMsixCandidates.Count -eq 0) {
        throw "The restored $($runtimeLibrary.Name) framework MSIX is missing for '$NativePlatform'."
    }

    # WindowsAppSDK 2.7.0 resolves Foundation 2.7.0, whose self-contained
    # component payload omits this signed resource DLL even though the matching
    # Runtime framework MSIX contains it. Extract the file from that exact,
    # restore-locked MSIX so app-local RuntimeInfo/AppNotification startup does
    # not fail with ERROR_MOD_NOT_FOUND on Windows 10.
    $resourceFileName = "Microsoft.WindowsAppRuntime.Insights.Resource.dll"
    $destinationPath = Join-Path $DestinationDirectory $resourceFileName
    Assert-PathInsideRoot -Root $DestinationDirectory -Candidate $destinationPath

    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $archive = [System.IO.Compression.ZipFile]::OpenRead($frameworkMsixCandidates[0])
    try {
        $entry = $archive.GetEntry($resourceFileName)
        if ($null -eq $entry) {
            throw "The restored $($runtimeLibrary.Name) framework MSIX does not contain '$resourceFileName'."
        }

        $sourceStream = $entry.Open()
        try {
            $destinationStream = [System.IO.File]::Open(
                $destinationPath,
                [System.IO.FileMode]::Create,
                [System.IO.FileAccess]::Write,
                [System.IO.FileShare]::None)
            try {
                $sourceStream.CopyTo($destinationStream)
            }
            finally {
                $destinationStream.Dispose()
            }
        }
        finally {
            $sourceStream.Dispose()
        }

        $publishedResource = Get-Item -LiteralPath $destinationPath
        if ($publishedResource.Length -ne $entry.Length) {
            throw "The extracted '$resourceFileName' size does not match the restored framework MSIX entry."
        }
    }
    finally {
        $archive.Dispose()
    }

    [ordered]@{
        package = $runtimeLibrary.Name
        sourceArchive = $frameworkMsixRelativePath
        file = $resourceFileName
        bytes = (Get-Item -LiteralPath $destinationPath).Length
        sha256 = (Get-FileHash -LiteralPath $destinationPath -Algorithm SHA256).Hash
    }
}

function Get-TextSha256 {
    param([AllowEmptyString()][string]$Value)

    $sha256 = [System.Security.Cryptography.SHA256]::Create()
    try {
        return ([System.BitConverter]::ToString(
                $sha256.ComputeHash([System.Text.Encoding]::UTF8.GetBytes($Value)))).Replace("-", "")
    }
    finally {
        $sha256.Dispose()
    }
}

function Get-WorkingTreeSnapshot {
    $commit = (& git -C $repoRoot rev-parse HEAD).Trim()
    if ($LASTEXITCODE -ne 0) {
        throw "Unable to resolve the repository commit."
    }

    $status = (& git -C $repoRoot status --porcelain=v1 --untracked-files=all) -join "`n"
    if ($LASTEXITCODE -ne 0) {
        throw "Unable to capture the repository status."
    }

    $diff = (& git -C $repoRoot diff --no-ext-diff --binary HEAD) -join "`n"
    if ($LASTEXITCODE -ne 0) {
        throw "Unable to capture the repository diff."
    }

    [pscustomobject]@{
        GitCommit = $commit
        GitDirty = -not [string]::IsNullOrWhiteSpace($status)
        Fingerprint = Get-TextSha256 -Value ($status + "`n" + $diff)
        StatusEntries = @($status -split "`n" | Where-Object { $_ })
    }
}

function Get-PeMachine {
    param([Parameter(Mandatory)][string]$Path)

    $stream = [System.IO.File]::OpenRead($Path)
    $reader = [System.IO.BinaryReader]::new($stream)
    try {
        if ($reader.ReadUInt16() -ne 0x5A4D) {
            throw "'$Path' is not a PE image."
        }
        $stream.Position = 0x3C
        $peOffset = $reader.ReadInt32()
        $stream.Position = $peOffset
        if ($reader.ReadUInt32() -ne 0x00004550) {
            throw "'$Path' does not contain a PE signature."
        }
        return $reader.ReadUInt16()
    }
    finally {
        $reader.Dispose()
        $stream.Dispose()
    }
}

function Find-BinaryTextTokens {
    param(
        [Parameter(Mandatory)][string]$Path,
        [Parameter(Mandatory)][string[]]$Tokens
    )

    $bytes = [System.IO.File]::ReadAllBytes($Path)
    $ascii = [System.Text.Encoding]::ASCII.GetString($bytes)
    $unicode = [System.Text.Encoding]::Unicode.GetString($bytes)
    @(
        $Tokens |
            Where-Object {
                $ascii.IndexOf($_, [System.StringComparison]::Ordinal) -ge 0 -or
                $unicode.IndexOf($_, [System.StringComparison]::Ordinal) -ge 0
            } |
            Sort-Object -Unique
    )
}

if (-not (Test-Path -LiteralPath $toolchainScript -PathType Leaf)) {
    throw "The explicit MSVC environment helper is missing: '$toolchainScript'."
}
. $toolchainScript

$dotnet = if ([string]::IsNullOrWhiteSpace($DotNetPath)) {
    (Get-Command dotnet -ErrorAction Stop).Source
}
else {
    $candidate = [System.IO.Path]::GetFullPath($DotNetPath)
    if (-not (Test-Path -LiteralPath $candidate -PathType Leaf)) {
        throw "The explicitly selected dotnet host does not exist: '$candidate'."
    }
    $candidate
}
$toolchain = Get-DeskBoxMsvcEnvironment -Platform $Platform
$sourceSnapshotBefore = Get-WorkingTreeSnapshot

Assert-PathInsideRoot -Root $artifactRoot -Candidate $runRoot
if (Test-Path -LiteralPath $runRoot -PathType Container) {
    Remove-Item -LiteralPath $runRoot -Recurse -Force
}
New-Item -ItemType Directory -Path $publishDir -Force | Out-Null
New-Item -ItemType Directory -Path $symbolsDir -Force | Out-Null

$commonProperties = @(
    "-p:Platform=$Platform",
    "-p:RuntimeIdentifier=$runtimeIdentifier",
    "-p:DeskBoxDistribution=Direct",
    "-p:DeskBoxAotAudit=true",
    "-p:DeskBoxAotSmokeHarness=false",
    "-p:PublishAot=true",
    "-p:DeskBoxRustNative=true",
    "-p:DeskBoxRustCrtLinkage=Static",
    "-p:DeskBoxQjsNative=true",
    "-p:JsonSerializerIsReflectionEnabledByDefault=false",
    "-p:IlcUseEnvironmentalTools=true",
    "-p:SelfContained=true",
    "-p:WindowsAppSDKSelfContained=true"
)

$previousCliLanguage = [Environment]::GetEnvironmentVariable("DOTNET_CLI_UI_LANGUAGE", "Process")
$previousNoLogo = [Environment]::GetEnvironmentVariable("DOTNET_NOLOGO", "Process")
$environmentState = Enter-DeskBoxMsvcEnvironment -Toolchain $toolchain
try {
    [Environment]::SetEnvironmentVariable("DOTNET_CLI_UI_LANGUAGE", "en-US", "Process")
    [Environment]::SetEnvironmentVariable("DOTNET_NOLOGO", "1", "Process")

    foreach ($restoreProject in @($project, $updaterProject)) {
        $restoreArguments = @(
            "restore",
            $restoreProject,
            "--artifacts-path", $buildArtifactsDir,
            "-v:minimal"
        ) + $commonProperties
        & $dotnet @restoreArguments 2>&1 | Tee-Object -FilePath $logPath -Append
        if ($LASTEXITCODE -ne 0) {
            throw "AOT retail restore failed for '$restoreProject'. See '$logPath'."
        }
    }

    $publishArguments = @(
        "publish",
        $project,
        "--configuration", "Release",
        "--output", $publishDir,
        "--artifacts-path", $buildArtifactsDir,
        "--no-restore",
        "-p:DeskBoxRustNativeIntermediateDir=$rustIntermediateDir",
        "-p:DeskBoxRustNativeCargoTargetDir=$rustCargoTargetDir",
        "-p:DeskBoxQjsIntermediateDir=$qjsIntermediateDir",
        "-p:DeskBoxQjsObjDir=$qjsObjDir",
        "-p:PublishSingleFile=false",
        "-v:minimal"
    ) + $commonProperties
    & $dotnet @publishArguments 2>&1 | Tee-Object -FilePath $logPath -Append
    if ($LASTEXITCODE -ne 0) {
        throw "Native AOT retail publish failed. See '$logPath'."
    }
}
finally {
    [Environment]::SetEnvironmentVariable("DOTNET_CLI_UI_LANGUAGE", $previousCliLanguage, "Process")
    [Environment]::SetEnvironmentVariable("DOTNET_NOLOGO", $previousNoLogo, "Process")
    Exit-DeskBoxMsvcEnvironment -State $environmentState
}

$deskBoxProjectAssetsPath = Join-Path $buildArtifactsDir "obj\DeskBox\project.assets.json"
$windowsAppRuntimeInsightsResource = Copy-WindowsAppRuntimeInsightsResource `
    -AssetsPath $deskBoxProjectAssetsPath `
    -NativePlatform ($runtimeIdentifier.Substring(4)) `
    -DestinationDirectory $publishDir

$nativeValidation = & (Join-Path $PSScriptRoot "build-rust-native.ps1") `
    -Platform $Platform `
    -Configuration Release `
    -OutputDirectory $publishDir `
    -ValidateOnly
$nativeStagingPath = Join-Path $rustIntermediateDir "deskbox_native.dll"
$nativePublishPath = Join-Path $publishDir "deskbox_native.dll"
foreach ($requiredPath in @(
        $nativeStagingPath,
        $nativePublishPath)) {
    if (-not (Test-Path -LiteralPath $requiredPath -PathType Leaf)) {
        throw "AOT retail native payload is missing '$requiredPath'."
    }
}
$nativeStagingSha256 = (Get-FileHash -LiteralPath $nativeStagingPath -Algorithm SHA256).Hash
$nativePublishSha256 = (Get-FileHash -LiteralPath $nativePublishPath -Algorithm SHA256).Hash
if ($nativeStagingSha256 -cne $nativePublishSha256) {
    throw "AOT retail Rust module does not match this run's isolated staging output."
}

$qjsValidation = & (Join-Path $PSScriptRoot "build-qjs-native.ps1") `
    -Platform $Platform `
    -Configuration Release `
    -CrtLinkage Static `
    -OutputDirectory $publishDir `
    -ValidateOnly
$qjsStagingPath = Join-Path $qjsIntermediateDir "deskbox_qjs.dll"
$qjsPublishPath = Join-Path $publishDir "deskbox_qjs.dll"
foreach ($requiredPath in @(
        $qjsStagingPath,
        $qjsPublishPath)) {
    if (-not (Test-Path -LiteralPath $requiredPath -PathType Leaf)) {
        throw "AOT retail QuickJS payload is missing '$requiredPath'."
    }
}
$qjsStagingSha256 = (Get-FileHash -LiteralPath $qjsStagingPath -Algorithm SHA256).Hash
$qjsPublishSha256 = (Get-FileHash -LiteralPath $qjsPublishPath -Algorithm SHA256).Hash
if ($qjsStagingSha256 -cne $qjsPublishSha256) {
    throw "AOT retail QuickJS module does not match this run's isolated staging output."
}

$pdbFiles = @(Get-ChildItem -LiteralPath $publishDir -Filter "*.pdb" -File -Recurse)
foreach ($pdb in $pdbFiles) {
    Assert-PathInsideRoot -Root $publishDir -Candidate $pdb.FullName
    $relativePath = $pdb.FullName.Substring($publishDir.TrimEnd('\', '/').Length + 1)
    $destination = Join-Path $symbolsDir $relativePath
    New-Item -ItemType Directory -Path (Split-Path -Parent $destination) -Force | Out-Null
    Move-Item -LiteralPath $pdb.FullName -Destination $destination -Force
}

# Strip compile-time WinMD metadata, unused WindowsAppSDK AI/Search/Widgets/Workloads
# payloads, and unsupported satellite .mui locale directories before generating the install manifest.
# Note: Microsoft.UI.Xaml.Phone.dll MUST be retained because Microsoft.ui.xaml.dll dynamically
# LoadLibrary's it at runtime when instantiating ComboBox/Picker/NavigationView templates in SettingsWindow.
$pruneFilePatterns = @(
    "*.winmd",
    "Microsoft.Windows.Search.dll",
    "Microsoft.Asg.SemanticIndex.AiFabric.Compatibility.dll",
    "Microsoft.Windows.Widgets.dll",
    "PerceptiveStreaming.dll",
    "Microsoft.Windows.AI.*.dll",
    "Microsoft.Windows.Workloads*.dll",
    "Microsoft.Windows.Workloads.pri",
    "WorkloadsSessionHost*",
    "workloads*.json",
    "NPUDetect.dll"
)
foreach ($pattern in $pruneFilePatterns) {
    foreach ($candidate in @(Get-ChildItem -LiteralPath $publishDir -Filter $pattern -File -Recurse -ErrorAction SilentlyContinue)) {
        Assert-PathInsideRoot -Root $publishDir -Candidate $candidate.FullName
        Remove-Item -LiteralPath $candidate.FullName -Force
    }
}

$retainedTopLevelDirectories = [System.Collections.Generic.HashSet[string]]::new([System.StringComparer]::OrdinalIgnoreCase)
foreach ($dirName in @(
        "Assets",
        "Strings",
        "Microsoft.UI.Xaml",
        "ar-SA",
        "bn-BD",
        "bn-IN",
        "de-DE",
        "en-US",
        "en-GB",
        "es-ES",
        "fr-FR",
        "hi-IN",
        "ja-JP",
        "ko-KR",
        "pt-BR",
        "ru-RU",
        "tr-TR",
        "zh-CN",
        "zh-TW")) {
    [void]$retainedTopLevelDirectories.Add($dirName)
}
foreach ($topDir in @(Get-ChildItem -LiteralPath $publishDir -Directory -ErrorAction SilentlyContinue)) {
    if (-not $retainedTopLevelDirectories.Contains($topDir.Name)) {
        Assert-PathInsideRoot -Root $publishDir -Candidate $topDir.FullName
        Remove-Item -LiteralPath $topDir.FullName -Recurse -Force
    }
}

$installManifestName = "DeskBox.InstallManifest.txt"
$installManifestPath = Join-Path $publishDir $installManifestName
$installManifestEntries = [System.Collections.Generic.List[string]]::new()
foreach ($publishedFile in Get-ChildItem -LiteralPath $publishDir -File -Recurse) {
    if ($publishedFile.FullName.Equals(
            $installManifestPath,
            [System.StringComparison]::OrdinalIgnoreCase)) {
        continue
    }

    $relativePath = $publishedFile.FullName.Substring(
        $publishDir.TrimEnd('\', '/').Length + 1).Replace('\', '/')
    $installManifestEntries.Add($relativePath)
}
$installManifestEntries.Add($installManifestName)
$installManifestEntries = @($installManifestEntries | Sort-Object -Unique)
& (Join-Path $PSScriptRoot 'Assert-DeskBoxRetailContent.ps1') -Paths $installManifestEntries
[System.IO.File]::WriteAllLines(
    $installManifestPath,
    $installManifestEntries,
    [System.Text.UTF8Encoding]::new($false))

$requiredFiles = @(
    "DeskBox.exe",
    "DeskBox.Updater.exe",
    "DeskBox.ThumbnailProxy.exe",
    "DeskBox.UIAccess.exe",
    "DeskBox.Shell.msix",
    "DeskBox.pri",
    "deskbox_native.dll",
    "deskbox_shell_ext.dll",
    "deskbox_qjs.dll",
    "Microsoft.UI.Input.dll",
    "Microsoft.UI.Xaml.Phone.dll",
    "Microsoft.ui.xaml.dll",
    "Microsoft.WindowsAppRuntime.dll",
    "Microsoft.WindowsAppRuntime.Insights.Resource.dll",
    "Strings\ar-SA.json",
    "Strings\bn-BD.json",
    "Strings\de-DE.json",
    "Strings\en-US.json",
    "Strings\es-ES.json",
    "Strings\fr-FR.json",
    "Strings\hi-IN.json",
    "Strings\ja-JP.json",
    "Strings\ko-KR.json",
    "Strings\pt-BR.json",
    "Strings\ru-RU.json",
    "Strings\tr-TR.json",
    "Strings\zh-CN.json",
    "Strings\zh-TW.json",
    "Assets\CustomWidgets\Templates\agent-hud\manifest.json",
    "Assets\CustomWidgets\Templates\ai-inbox\manifest.json",
    "Assets\CustomWidgets\Templates\ai-pulse\manifest.json",
    "Assets\CustomWidgets\Templates\countdown\manifest.json",
    "Assets\CustomWidgets\Templates\dev-toolbox\manifest.json",
    "Assets\CustomWidgets\Templates\focus-dial\manifest.json",
    "Assets\CustomWidgets\Templates\hydration\manifest.json",
    "Assets\CustomWidgets\Templates\news-rss\manifest.json",
    "Assets\CustomWidgets\Templates\pomodoro\manifest.json",
    "Assets\CustomWidgets\Templates\snippet-grid\manifest.json",
    "Assets\CustomWidgets\Templates\sys-pulse\manifest.json",
    "Assets\CustomWidgets\Templates\todo-agenda\manifest.json",
    "Assets\CustomWidgets\Templates\weather-desk\manifest.json",
    "Assets\CustomWidgets\Templates\world-clock\manifest.json",
    $installManifestName
)
foreach ($requiredFile in $requiredFiles) {
    if (-not (Test-Path -LiteralPath (Join-Path $publishDir $requiredFile) -PathType Leaf)) {
        throw "AOT retail output is missing '$requiredFile'."
    }
}

$symbolFiles = @(Get-ChildItem -LiteralPath $symbolsDir -File -Recurse)
foreach ($requiredSymbolFile in @(
        "DeskBox.pdb",
        "DeskBox.Updater.pdb",
        "DeskBox.ThumbnailProxy.pdb",
        "DeskBox.UIAccess.pdb",
        "deskbox_native.pdb",
        "deskbox_shell_ext.pdb",
        "deskbox_qjs.pdb")) {
    if (-not ($symbolFiles | Where-Object Name -eq $requiredSymbolFile)) {
        throw "AOT retail symbols are missing '$requiredSymbolFile'."
    }
}

$publishedFiles = @(Get-ChildItem -LiteralPath $publishDir -File -Recurse)
$forbiddenNames = @(
    "coreclr.dll",
    "clrjit.dll",
    "hostfxr.dll",
    "hostpolicy.dll",
    "System.Private.CoreLib.dll",
    "DeskBox.dll",
    "DeskBox.deps.json",
    "DeskBox.runtimeconfig.json",
    # The settings host is DeskBox.exe --settings; a separate settings image
    # would statically duplicate the whole Native AOT app.
    "DeskBox.Settings.exe",
    "DeskBox.Settings.pri",
    "DeskBox.Settings.dll",
    "DeskBox.Settings.deps.json",
    "DeskBox.Settings.runtimeconfig.json",
    "DeskBox.Updater.dll",
    "DeskBox.Updater.deps.json",
    "DeskBox.Updater.runtimeconfig.json"
)
$forbiddenNamePatterns = @(
    '^EverythingSdk\.dll$',
    '^H\.NotifyIcon(?:\.WinUI)?\.dll$',
    '^deskbox_search_core(?:\.|$)',
    # WinAppSDK AI / App Content Search / Widgets components and compile-time WinMD metadata
    # are excluded from the retail Native AOT payload.
    '\.winmd$',
    '^Microsoft\.Windows\.(?:AI\.|Search\.|Widgets\.|Workloads\.)',
    '^Microsoft\.Asg\.',
    '^PerceptiveStreaming\.dll$',
    '^NPUDetect\.dll$',
    '^workloads(?:\.[a-z0-9]+)?\.json$'
)
$forbiddenNameRegex = $forbiddenNamePatterns -join '|'
$forbiddenFiles = @(
    $publishedFiles | Where-Object {
        $_.Name -in $forbiddenNames -or
        $_.Extension -eq ".pdb" -or
        $_.Name -match $forbiddenNameRegex
    }
)
if ($forbiddenFiles.Count -gt 0) {
    throw "AOT retail output contains forbidden managed/JIT/symbol files: $($forbiddenFiles.Name -join ', ')."
}

if (-not [string]::IsNullOrWhiteSpace($SignThumbprint)) {
    $signHelperPath = Join-Path $PSScriptRoot "Sign-DeskBoxFiles.ps1"
    # Single source of truth: Get-DeskBoxSignableFiles.ps1 resolves core payloads plus
    # 1.6.3 DeskBox.UIAccess.exe, deskbox_shell_ext.dll, and DeskBox.Shell.msix.
    $signableListScript = Join-Path $PSScriptRoot "Get-DeskBoxSignableFiles.ps1"
    $firstPartySignablePaths = @(& $signableListScript -PublishDirectory $publishDir)
    & $signHelperPath `
        -Thumbprint $SignThumbprint `
        -TimestampUrls $TimestampUrls `
        -FilePaths $firstPartySignablePaths | Out-Null
    & $signableListScript -PublishDirectory $publishDir -VerifySigned | Out-Null
    $nativePublishSha256 = (Get-FileHash -LiteralPath $nativePublishPath -Algorithm SHA256).Hash
    $qjsPublishSha256 = (Get-FileHash -LiteralPath $qjsPublishPath -Algorithm SHA256).Hash
}

$peResults = @(
    foreach ($fileName in @(
            "DeskBox.exe",
            "DeskBox.Updater.exe",
            "DeskBox.ThumbnailProxy.exe",
            "DeskBox.UIAccess.exe",
            "deskbox_native.dll",
            "deskbox_shell_ext.dll",
            "deskbox_qjs.dll",
            "Microsoft.WindowsAppRuntime.Insights.Resource.dll")) {
        $path = Join-Path $publishDir $fileName
        $machine = Get-PeMachine -Path $path
        if ($machine -ne $expectedMachine) {
            throw "Unexpected PE machine for '$fileName': 0x$($machine.ToString('X4'))."
        }
        [ordered]@{
            file = $fileName
            machine = "0x$($machine.ToString('X4'))"
            bytes = (Get-Item -LiteralPath $path).Length
            sha256 = (Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash
        }
    }
)

$smokeHarnessTokens = @(
    "DESKBOX_AOT_SHORTCUT_SMOKE",
    "DESKBOX_AOT_SHELL_SMOKE",
    "DESKBOX_AOT_QUICK_ACCESS_MUTATION_SMOKE",
    "DESKBOX_AOT_MUSIC_VOLUME_READ_SMOKE",
    "DESKBOX_AOT_MUSIC_VOLUME_MUTATION_SMOKE",
    "DESKBOX_AOT_MUSIC_VOLUME_SESSION_MUTATION_SMOKE",
    "DESKBOX_AOT_MANAGED_UI_SMOKE",
    "DESKBOX_AOT_HOTKEY_SMOKE",
    "DESKBOX_AOT_TODO_RECURRENCE_REMINDER_SMOKE",
    "DESKBOX_AOT_TODO_NOTIFICATION_SMOKE",
    "DESKBOX_AOT_TODO_NOTIFICATION_ACTIVATION_SMOKE",
    "DESKBOX_AOT_TODO_NOTIFICATION_FORWARDING_SMOKE",
    "DESKBOX_AOT_TODO_NOTIFICATION_SURFACE_SMOKE",
    "DESKBOX_AOT_TODO_NOTIFICATION_USER_CLICK_SMOKE",
    "AotManagedUiSmokeResult",
    "AotWeatherSurfaceFixture",
    "AotShellMoveFixture",
    "AotFilePropertiesFixture"
)
$smokeHarnessMatches = @(
    Find-BinaryTextTokens `
        -Path (Join-Path $publishDir "DeskBox.exe") `
        -Tokens $smokeHarnessTokens
)
if ($smokeHarnessMatches.Count -gt 0) {
    throw "AOT retail executable still contains smoke-harness tokens: $($smokeHarnessMatches -join ', ')."
}

$warningCodeRegex = [regex]::new(
    "\b(?:IL|CS|MSB|WMC|MVVMTK|CsWinRT|NETSDK|SYSLIB)\d+\b",
    [System.Text.RegularExpressions.RegexOptions]::IgnoreCase)
$matchedWarningCodes = @(
    foreach ($line in @(Get-Content -LiteralPath $logPath)) {
        foreach ($match in $warningCodeRegex.Matches($line)) {
            $match.Value.ToUpperInvariant()
        }
    }
)
$warningCodes = @($matchedWarningCodes | Sort-Object -Unique)
$allowedWarningCodes = @("CS0108", "CS0169", "CS0414", "CS8601", "CS8602", "WMC1510")
$unexpectedWarningCodes = @($warningCodes | Where-Object { $_ -notin $allowedWarningCodes })
if ($unexpectedWarningCodes.Count -gt 0) {
    throw "AOT retail publish produced unexpected warning codes: $($unexpectedWarningCodes -join ', ')."
}
$maximumWmc1510Count = 788
$actualWmc1510Count = @($matchedWarningCodes | Where-Object { $_ -eq "WMC1510" }).Count
if ($actualWmc1510Count -gt $maximumWmc1510Count) {
    throw "AOT retail publish WMC1510 warning count exceeded ratchet: maximum=$maximumWmc1510Count actual=$actualWmc1510Count."
}

$sourceSnapshotAfter = Get-WorkingTreeSnapshot
$sourceStableDuringPublish =
    $sourceSnapshotBefore.GitCommit -eq $sourceSnapshotAfter.GitCommit -and
    $sourceSnapshotBefore.Fingerprint -eq $sourceSnapshotAfter.Fingerprint
if (-not $sourceStableDuringPublish) {
    throw "The repository changed during the AOT retail publish; the output is not trusted."
}

$stopwatch.Stop()
$symbolFiles = @(Get-ChildItem -LiteralPath $symbolsDir -File -Recurse)
$summary = [ordered]@{
    schemaVersion = 1
    generatedAtUtc = [DateTime]::UtcNow.ToString("O")
    durationMilliseconds = $stopwatch.ElapsedMilliseconds
    productProfile = "retail"
    deploymentProfile = "full"
    smokeHarnessEnabled = $false
    selfContained = $true
    windowsAppSdkSelfContained = $true
    windowsAppRuntimeInsightsResource = $windowsAppRuntimeInsightsResource
    gitCommit = $sourceSnapshotBefore.GitCommit
    gitDirty = $sourceSnapshotBefore.GitDirty
    gitStatusEntries = $sourceSnapshotBefore.StatusEntries
    workingTreeFingerprint = $sourceSnapshotBefore.Fingerprint
    sourceStableDuringPublish = $sourceStableDuringPublish
    dotnetHost = $dotnet
    dotnetSdkVersion = (& $dotnet --version).Trim()
    configuration = "Release"
    platform = $Platform
    runtimeIdentifier = $runtimeIdentifier
    publishDirectory = $publishDir
    symbolsDirectory = $symbolsDir
    installManifest = $installManifestPath
    installManifestFileCount = $installManifestEntries.Count
    publishFileCount = $publishedFiles.Count
    publishBytes = ($publishedFiles | Measure-Object -Property Length -Sum).Sum
    symbolFileCount = $symbolFiles.Count
    symbolBytes = ($symbolFiles | Measure-Object -Property Length -Sum).Sum
    warningCodes = $warningCodes
    allowedWarningCodes = $allowedWarningCodes
    unexpectedWarningCodes = $unexpectedWarningCodes
    wmc1510Count = $actualWmc1510Count
    maximumWmc1510Count = $maximumWmc1510Count
    smokeHarnessSourceExclusions = @("**\*.Aot*Smoke.cs", "Services\Aot*Fixture.cs")
    smokeHarnessScannedTokens = $smokeHarnessTokens
    smokeHarnessBinaryMatches = $smokeHarnessMatches
    peFiles = $peResults
    rustNative = [ordered]@{
        abiVersion = $nativeValidation.AbiVersion
        capabilities = $nativeValidation.Capabilities
        publishMatchesStaging = $true
        sha256 = $nativePublishSha256
    }
    qjsNative = [ordered]@{
        abiVersion = $qjsValidation.AbiVersion
        crtLinkage = $qjsValidation.CrtLinkage
        requiredExports = @($qjsValidation.RequiredExports)
        publishMatchesStaging = $true
        sha256 = $qjsPublishSha256
    }
}
[System.IO.File]::WriteAllText(
    $summaryPath,
    ($summary | ConvertTo-Json -Depth 8) + [Environment]::NewLine,
    [System.Text.UTF8Encoding]::new($false))

[pscustomobject]@{
    Summary = $summaryPath
    PublishDirectory = $publishDir
    SymbolsDirectory = $symbolsDir
    RuntimeIdentifier = $runtimeIdentifier
    PublishFiles = $publishedFiles.Count
    PublishMiB = [Math]::Round($summary.publishBytes / 1MB, 1)
    SmokeHarnessEnabled = $false
}
