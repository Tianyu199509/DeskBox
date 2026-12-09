[CmdletBinding()]
param(
    [ValidateSet("x64", "ARM64")]
    [string]$Platform = "x64",

    [ValidateSet("Debug", "Release")]
    [string]$Configuration = "Debug",

    [string]$OutputDirectory = "",

    [string]$CargoTargetDirectory = "",

    [ValidateSet("Dynamic", "Static")]
    [string]$CrtLinkage = "Static",

    [switch]$ValidateOnly
)

$ErrorActionPreference = "Stop"

$repoRoot = (Resolve-Path (Join-Path $PSScriptRoot "..")).Path
$manifestPath = Join-Path $repoRoot "native\Cargo.toml"
$targetTriple = if ($Platform -eq "ARM64") {
    "aarch64-pc-windows-msvc"
}
else {
    "x86_64-pc-windows-msvc"
}
$cargoProfile = if ($Configuration -eq "Release") { "release" } else { "debug" }
$cargoTargetRoot = if ([string]::IsNullOrWhiteSpace($CargoTargetDirectory)) {
    [System.IO.Path]::GetFullPath((Join-Path $repoRoot "native\target"))
}
else {
    [System.IO.Path]::GetFullPath($CargoTargetDirectory)
}
$outputRoot = if ([string]::IsNullOrWhiteSpace($OutputDirectory)) {
    [System.IO.Path]::GetFullPath((Join-Path $repoRoot ".artifacts\rust-shell-ext\$Platform\$Configuration"))
}
else {
    [System.IO.Path]::GetFullPath($OutputDirectory)
}

$requiredArtifacts = @(
    "deskbox_shell_ext.dll",
    "deskbox_shell_ext.pdb"
)
$requiredExportNames = @(
    "DllCanUnloadNow",
    "DllGetClassObject"
)

$peContractScript = Join-Path $PSScriptRoot "native-pe-contract.ps1"
$msvcEnvironmentScript = Join-Path $PSScriptRoot "rust-arm64-msvc-environment.ps1"
if (-not (Test-Path -LiteralPath $peContractScript -PathType Leaf)) {
    throw "Native PE contract helper was not found: '$peContractScript'."
}
if (-not (Test-Path -LiteralPath $msvcEnvironmentScript -PathType Leaf)) {
    throw "MSVC environment helper was not found: '$msvcEnvironmentScript'."
}
. $peContractScript
. $msvcEnvironmentScript

if (-not $ValidateOnly.IsPresent) {
    $defaultCargoBin = Join-Path $env:USERPROFILE ".cargo\bin"
    if (-not (Get-Command cargo -ErrorAction SilentlyContinue) -and (Test-Path -LiteralPath (Join-Path $defaultCargoBin "cargo.exe") -PathType Leaf)) {
        $env:PATH = "$defaultCargoBin;$env:PATH"
    }
    $cargo = (Get-Command cargo -ErrorAction Stop).Source
    $rustc = (Get-Command rustc -ErrorAction Stop).Source

    $previousErrorActionPreference = $ErrorActionPreference
    $ErrorActionPreference = "Continue"
    $targetLibDirectory = @(& $rustc --print target-libdir --target $targetTriple 2>$null |
        Where-Object { $_ -is [string] })
    $ErrorActionPreference = $previousErrorActionPreference
    if ($LASTEXITCODE -ne 0 -or
        $targetLibDirectory.Count -ne 1 -or
        -not (Test-Path -LiteralPath $targetLibDirectory[0] -PathType Container)) {
        throw "Rust target '$targetTriple' is not installed for the pinned toolchain."
    }

    $cargoArguments = @(
        "build",
        "--manifest-path", $manifestPath,
        "--package", "deskbox-shell-ext",
        "--locked",
        "--target", $targetTriple,
        "--target-dir", $cargoTargetRoot
    )
    if ($Configuration -eq "Release") {
        $cargoArguments += "--release"
    }

    $msvcToolchain = Get-DeskBoxMsvcEnvironment -Platform $Platform
    $msvcEnvironmentState = Enter-DeskBoxMsvcEnvironment -Toolchain $msvcToolchain

    $previousCargoColor = [Environment]::GetEnvironmentVariable("CARGO_TERM_COLOR", "Process")
    $previousEncodedRustFlags =
        [Environment]::GetEnvironmentVariable("CARGO_ENCODED_RUSTFLAGS", "Process")
    $previousRustFlags = [Environment]::GetEnvironmentVariable("RUSTFLAGS", "Process")
    $crtTargetFeature = if ($CrtLinkage -eq "Static") {
        "target-feature=+crt-static"
    }
    else {
        "target-feature=-crt-static"
    }
    # Hosted out-of-process inside system dllhost.exe via SurrogateServer:
    # enforce panic=abort and static CRT so zero unwinding or VCRUNTIME/ucrtbase DLLs are needed.
    $encodedRustFlags = @("-C", $crtTargetFeature, "-C", "panic=abort") -join [char]0x1F
    try {
        [Environment]::SetEnvironmentVariable("CARGO_TERM_COLOR", "never", "Process")
        [Environment]::SetEnvironmentVariable(
            "CARGO_ENCODED_RUSTFLAGS",
            $encodedRustFlags,
            "Process")
        [Environment]::SetEnvironmentVariable("RUSTFLAGS", $null, "Process")
        Push-Location $repoRoot
        try {
            & $cargo @cargoArguments
            if ($LASTEXITCODE -ne 0) {
                throw "Rust shell extension build failed with exit code $LASTEXITCODE."
            }
        }
        finally {
            Pop-Location
        }
    }
    finally {
        [Environment]::SetEnvironmentVariable("CARGO_TERM_COLOR", $previousCargoColor, "Process")
        [Environment]::SetEnvironmentVariable(
            "CARGO_ENCODED_RUSTFLAGS",
            $previousEncodedRustFlags,
            "Process")
        [Environment]::SetEnvironmentVariable("RUSTFLAGS", $previousRustFlags, "Process")
        if ($null -ne $msvcEnvironmentState) {
            Exit-DeskBoxMsvcEnvironment -State $msvcEnvironmentState
        }
    }

    $cargoOutput = Join-Path $cargoTargetRoot "$targetTriple\$cargoProfile"
    if ($outputRoot -ne $cargoOutput) {
        New-Item -ItemType Directory -Path $outputRoot -Force | Out-Null
        $stampUtc = [DateTime]::UtcNow
        foreach ($artifactName in $requiredArtifacts) {
            $sourcePath = Join-Path $cargoOutput $artifactName
            if (-not (Test-Path -LiteralPath $sourcePath -PathType Leaf)) {
                throw "Rust shell extension build did not produce '$sourcePath'."
            }
            $destinationPath = Join-Path $outputRoot $artifactName
            Copy-Item -LiteralPath $sourcePath -Destination $destinationPath -Force
            (Get-Item -LiteralPath $destinationPath).LastWriteTimeUtc = $stampUtc
        }
    }
}

$copiedDll = Join-Path $outputRoot "deskbox_shell_ext.dll"
$copiedPdb = Join-Path $outputRoot "deskbox_shell_ext.pdb"
if (-not (Test-Path -LiteralPath $copiedDll -PathType Leaf)) {
    throw "Rust shell extension output is missing '$copiedDll'."
}

$peContract = Get-DeskBoxNativePeContract `
    -Path $copiedDll `
    -ExpectedPlatform $Platform `
    -RequiredExports $requiredExportNames

if ($peContract.ExportCount -ne 2) {
    throw "deskbox_shell_ext.dll must export only DllCanUnloadNow and DllGetClassObject; found $($peContract.ExportCount): $($peContract.Exports -join ', ')."
}

$importedModules = @($peContract.ImportedModules)
$forbiddenCrtImports = @(
    $importedModules | Where-Object {
        $_ -match '^(?:VCRUNTIME|MSVCP|VCCORLIB|CONCRT|ucrtbase|api-ms-win-crt-)'
    }
)
if ($CrtLinkage -eq "Static" -and $forbiddenCrtImports.Count -gt 0) {
    throw "Static CRT build of deskbox_shell_ext.dll still imports dynamic CRT/UCRT modules: $($forbiddenCrtImports -join ', ')."
}

$processArchitecture =
    [System.Runtime.InteropServices.RuntimeInformation]::ProcessArchitecture.ToString()
$expectedProcessArchitecture = if ($Platform -eq "ARM64") { "Arm64" } else { "X64" }
$runtimeProbeExecuted = $processArchitecture -eq $expectedProcessArchitecture

if ($runtimeProbeExecuted) {
    if (-not ("DeskBoxShellExtComProbe" -as [type])) {
        Add-Type -TypeDefinition @"
using System;
using System.ComponentModel;
using System.Runtime.InteropServices;

public static class DeskBoxShellExtComProbe
{
    private static readonly Guid IClassFactoryGuid = new Guid("00000001-0000-0000-C000-000000000046");
    private static readonly Guid[] SupportedClsids = new[]
    {
        new Guid("8A7E4C10-5B92-4D3E-9A11-2F6C8B40E101"),
        new Guid("8A7E4C11-5B92-4D3E-9A11-2F6C8B40E102"),
        new Guid("8A7E4C20-5B92-4D3E-9A11-2F6C8B40E201"),
        new Guid("8A7E4C21-5B92-4D3E-9A11-2F6C8B40E202")
    };

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int DllGetClassObjectDelegate(ref Guid clsid, ref Guid iid, out IntPtr ppv);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int DllCanUnloadNowDelegate();

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr LoadLibraryExW(string fileName, IntPtr file, uint flags);

    [DllImport("kernel32.dll", CharSet = CharSet.Ansi, SetLastError = true)]
    private static extern IntPtr GetProcAddress(IntPtr module, string exportName);

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool FreeLibrary(IntPtr module);

    public static void VerifyComEntrypoints(string modulePath)
    {
        const uint LoadLibrarySearchDllLoadDir = 0x00000100;
        const uint LoadLibrarySearchSystem32 = 0x00000800;
        IntPtr module = LoadLibraryExW(
            modulePath,
            IntPtr.Zero,
            LoadLibrarySearchDllLoadDir | LoadLibrarySearchSystem32);
        if (module == IntPtr.Zero)
        {
            throw new Win32Exception(Marshal.GetLastWin32Error(), "Unable to load deskbox_shell_ext.dll.");
        }

        try
        {
            IntPtr getClassObjPtr = GetProcAddress(module, "DllGetClassObject");
            IntPtr canUnloadPtr = GetProcAddress(module, "DllCanUnloadNow");
            if (getClassObjPtr == IntPtr.Zero || canUnloadPtr == IntPtr.Zero)
            {
                throw new EntryPointNotFoundException("Missing COM export on deskbox_shell_ext.dll.");
            }

            var getClassObj = (DllGetClassObjectDelegate)Marshal.GetDelegateForFunctionPointer(
                getClassObjPtr, typeof(DllGetClassObjectDelegate));
            var canUnload = (DllCanUnloadNowDelegate)Marshal.GetDelegateForFunctionPointer(
                canUnloadPtr, typeof(DllCanUnloadNowDelegate));

            if (canUnload() != 0)
            {
                throw new InvalidOperationException("Initial DllCanUnloadNow must return S_OK (0).");
            }

            Guid iid = IClassFactoryGuid;
            foreach (Guid clsid in SupportedClsids)
            {
                Guid targetClsid = clsid;
                IntPtr factoryPtr;
                int hr = getClassObj(ref targetClsid, ref iid, out factoryPtr);
                if (hr != 0 || factoryPtr == IntPtr.Zero)
                {
                    throw new InvalidOperationException(
                        string.Format("DllGetClassObject failed for CLSID {0}: 0x{1:X8}", clsid, hr));
                }

                // While a class factory is alive, DllCanUnloadNow must return S_FALSE (1).
                if (canUnload() != 1)
                {
                    Marshal.Release(factoryPtr);
                    throw new InvalidOperationException("DllCanUnloadNow did not report S_FALSE while factory was alive.");
                }

                Marshal.Release(factoryPtr);
            }

            if (canUnload() != 0)
            {
                throw new InvalidOperationException("DllCanUnloadNow did not return to S_OK after releasing all factories.");
            }
        }
        finally
        {
            FreeLibrary(module);
        }
    }
}
"@
    }

    [DeskBoxShellExtComProbe]::VerifyComEntrypoints($copiedDll)
}

[PSCustomObject]@{
    Platform = $Platform
    Configuration = $Configuration
    Target = $targetTriple
    CrtLinkage = $CrtLinkage
    CargoTargetDirectory = $cargoTargetRoot
    OutputDirectory = $outputRoot
    RequiredExports = $peContract.Exports
    ExportCount = $peContract.ExportCount
    Machine = $peContract.Machine
    MachineHex = $peContract.MachineHex
    SizeOfImage = $peContract.SizeOfImage
    ImportedModules = $importedModules
    VcRuntimeImports = $forbiddenCrtImports
    RuntimeProbeExecuted = $runtimeProbeExecuted
    ValidationOnly = $ValidateOnly.IsPresent
    Dll = $copiedDll
    Pdb = if (Test-Path -LiteralPath $copiedPdb -PathType Leaf) { $copiedPdb } else { $null }
}
