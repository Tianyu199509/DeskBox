[CmdletBinding()]
param(
    [Parameter(Mandatory = $false)]
    [Alias("FilePath")]
    [string[]]$FilePaths = @(),

    [string]$Thumbprint = "auto",

    [string]$ExpectedSubjectContains = "",

    [string[]]$TimestampUrls = @(
        "http://timestamp.sectigo.com",
        "http://timestamp.acs.microsoft.com",
        "http://time.certum.pl",
        "http://timestamp.digicert.com"
    ),

    [string]$Description = "DeskBox",

    [string]$DescriptionUrl = "https://deskbox.fun",

    [switch]$AllowSelfSignedForTesting,

    [switch]$ResolveOnly
)

$ErrorActionPreference = "Stop"
Set-StrictMode -Version Latest

if ($PSVersionTable.PSEdition -eq "Desktop") {
    Import-Module (Join-Path $PSHOME "Modules\Microsoft.PowerShell.Security\Microsoft.PowerShell.Security.psd1") -ErrorAction SilentlyContinue
    Import-Module (Join-Path $PSHOME "Modules\Microsoft.PowerShell.Utility\Microsoft.PowerShell.Utility.psd1") -ErrorAction SilentlyContinue
}

function Get-SignToolPath {
    $hostSubdir = if ([System.Runtime.InteropServices.RuntimeInformation]::OSArchitecture -eq
        [System.Runtime.InteropServices.Architecture]::Arm64) { "arm64" } else { "x64" }

    $kitsRoot = Join-Path ${env:ProgramFiles(x86)} "Windows Kits\10\bin"
    if (Test-Path -LiteralPath $kitsRoot -PathType Container) {
        $sdkCandidate = Get-ChildItem -LiteralPath $kitsRoot -Directory |
            Where-Object { $_.Name -match '^\d+\.\d+\.\d+\.\d+$' } |
            Sort-Object { [version]$_.Name } -Descending |
            ForEach-Object { Join-Path $_.FullName "$hostSubdir\signtool.exe" } |
            Where-Object { Test-Path -LiteralPath $_ -PathType Leaf } |
            Select-Object -First 1
        if ($null -ne $sdkCandidate) {
            return [System.IO.Path]::GetFullPath($sdkCandidate)
        }
    }

    $cmd = Get-Command signtool.exe -ErrorAction SilentlyContinue
    if ($null -ne $cmd) {
        return $cmd.Source
    }

    throw "signtool.exe was not found under Windows Kits 10 or on PATH."
}

function Resolve-CodeSigningCertificate {
    param(
        [string]$RequestedThumbprint,
        [string]$SubjectFilter,
        [bool]$AllowSelfSigned
    )

    $now = Get-Date
    $allCodeSigning = @(
        Get-ChildItem -Path "Cert:\CurrentUser\My" -ErrorAction SilentlyContinue |
            Where-Object {
                $_.HasPrivateKey -and
                $_.NotBefore -le $now -and
                $_.NotAfter -gt $now -and
                ($_.EnhancedKeyUsageList | Where-Object { $_.ObjectId -eq "1.3.6.1.5.5.7.3.3" })
            }
    )

    if (-not [string]::IsNullOrWhiteSpace($RequestedThumbprint) -and
        $RequestedThumbprint.Trim() -ne "auto") {
        $normalized = ($RequestedThumbprint -replace '\s+', '').ToUpperInvariant()
        $exact = @($allCodeSigning | Where-Object { $_.Thumbprint.ToUpperInvariant() -eq $normalized })
        if ($exact.Count -eq 0) {
            throw (
                "Code-signing certificate '$normalized' was not found in Cert:\CurrentUser\My (or is expired / missing private key). " +
                "Make sure SimplySign Desktop is running and connected."
            )
        }

        $cert = $exact[0]
        if (-not $AllowSelfSigned -and $cert.Subject -eq $cert.Issuer) {
            throw "Refusing to sign release binaries with self-signed certificate '$($cert.Subject)' ($($cert.Thumbprint)). Pass -AllowSelfSignedForTesting only in local tests."
        }
        return $cert
    }

    $candidates = @(
        $allCodeSigning | Where-Object {
            ($AllowSelfSigned -or $_.Subject -ne $_.Issuer) -and
            ([string]::IsNullOrWhiteSpace($SubjectFilter) -or $_.Subject -like "*$SubjectFilter*")
        } | Sort-Object `
            @{ Expression = { if ($_.Issuer -match 'Certum') { 0 } else { 1 } } }, `
            @{ Expression = { $_.NotAfter }; Descending = $true }
    )

    if ($candidates.Count -eq 0) {
        throw (
            "No publicly issued code-signing certificate was found in Cert:\CurrentUser\My. " +
            "Log in to Certum SimplySign Desktop so the virtual smartcard is mounted, then retry."
        )
    }

    return $candidates[0]
}

$signTool = Get-SignToolPath
$certificate = Resolve-CodeSigningCertificate `
    -RequestedThumbprint $Thumbprint `
    -SubjectFilter $ExpectedSubjectContains `
    -AllowSelfSigned ([bool]$AllowSelfSignedForTesting)

function Assert-AppxPublisherMatchesCertificate {
    param(
        [Parameter(Mandatory = $true)][string]$PackagePath,
        [Parameter(Mandatory = $true)][System.Security.Cryptography.X509Certificates.X509Certificate2]$SigningCertificate
    )

    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $archive = [System.IO.Compression.ZipFile]::OpenRead($PackagePath)
    try {
        $manifestEntry = $archive.Entries |
            Where-Object { $_.FullName -in @("AppxManifest.xml", "AppxMetadata/AppxBundleManifest.xml") } |
            Select-Object -First 1
        if ($null -eq $manifestEntry) {
            throw "Package '$PackagePath' does not contain AppxManifest.xml or AppxMetadata/AppxBundleManifest.xml."
        }

        $reader = [System.IO.StreamReader]::new($manifestEntry.Open(), [System.Text.Encoding]::UTF8, $true)
        try {
            [xml]$manifestXml = $reader.ReadToEnd()
        }
        finally {
            $reader.Dispose()
        }

        $identityNode = $manifestXml.DocumentElement.Identity
        $manifestPublisher = if ($null -ne $identityNode) { [string]$identityNode.Publisher } else { "" }
        if ([string]::IsNullOrWhiteSpace($manifestPublisher)) {
            throw "Package '$PackagePath' manifest does not declare an <Identity Publisher='...' /> attribute."
        }

        $expectedDn = $SigningCertificate.SubjectName.Format($false)
        $actualDn = try {
            ([System.Security.Cryptography.X509Certificates.X500DistinguishedName]::new($manifestPublisher)).Format($false)
        }
        catch {
            $manifestPublisher.Trim()
        }

        if ($actualDn -ne $expectedDn -and $manifestPublisher.Trim() -ne $SigningCertificate.Subject.Trim()) {
            throw (
                "MSIX/AppX Identity Publisher mismatch for '$PackagePath': manifest Publisher='$manifestPublisher' " +
                "does not match signing certificate Subject='$($SigningCertificate.Subject)' (AppxSip 0x8007000B)."
            )
        }
    }
    finally {
        $archive.Dispose()
    }
}

if ($ResolveOnly) {
    [pscustomobject]@{
        SignTool   = $signTool
        Thumbprint = $certificate.Thumbprint
        Subject    = $certificate.Subject
        Issuer     = $certificate.Issuer
        NotAfter   = $certificate.NotAfter.ToString("O")
    }
    return
}

if ($FilePaths.Count -eq 0) {
    throw "Specify at least one file via -FilePaths / -FilePath, or pass -ResolveOnly."
}

$results = [System.Collections.Generic.List[object]]::new()
foreach ($rawPath in $FilePaths) {
    $resolvedPath = [System.IO.Path]::GetFullPath($rawPath.Trim('"'))
    if (-not (Test-Path -LiteralPath $resolvedPath -PathType Leaf)) {
        throw "File to sign does not exist: '$resolvedPath'."
    }

    $ext = [System.IO.Path]::GetExtension($resolvedPath)
    if ($ext -in @(".msix", ".msixbundle", ".appx", ".appxbundle")) {
        Assert-AppxPublisherMatchesCertificate -PackagePath $resolvedPath -SigningCertificate $certificate
    }

    $signed = $false
    $lastOutput = ""
    if ($AllowSelfSignedForTesting -and $TimestampUrls.Count -eq 0) {
        $args = @(
            "sign",
            "/fd", "SHA256",
            "/d", $Description,
            "/du", $DescriptionUrl,
            "/sha1", $certificate.Thumbprint,
            $resolvedPath
        )
        $lastOutput = (& $signTool @args 2>&1) | Out-String
        if ($LASTEXITCODE -eq 0) {
            $signed = $true
        }
    }
    else {
        $flattenedTimestampUrls = @(
            foreach ($rawTs in $TimestampUrls) {
                if (-not [string]::IsNullOrWhiteSpace($rawTs)) {
                    $rawTs -split ',' | ForEach-Object { $_.Trim().Trim('"') } | Where-Object { $_ }
                }
            }
        )
        foreach ($tsUrl in $flattenedTimestampUrls) {
            if ([string]::IsNullOrWhiteSpace($tsUrl)) { continue }
            $args = @(
                "sign",
                "/fd", "SHA256",
                "/tr", $tsUrl,
                "/td", "SHA256",
                "/d", $Description,
                "/du", $DescriptionUrl,
                "/sha1", $certificate.Thumbprint,
                $resolvedPath
            )
            $lastOutput = (& $signTool @args 2>&1) | Out-String
            if ($LASTEXITCODE -eq 0) {
                $signed = $true
                break
            }
            Write-Warning "Timestamping '$($resolvedPath)' via '$tsUrl' failed; trying next server..."
        }
    }

    if (-not $signed) {
        throw "signtool.exe failed for '$resolvedPath':`n$lastOutput"
    }

    $sig = Get-AuthenticodeSignature -LiteralPath $resolvedPath
    $actualThumbprint = if ($null -ne $sig.SignerCertificate) { $sig.SignerCertificate.Thumbprint } else { $null }
    # Checked for test signatures too: chain trust is bypassed in that mode, so this is the
    # only thing proving the requested certificate, not some other store entry, signed the file.
    if ($null -eq $actualThumbprint -or
        -not [string]::Equals($actualThumbprint, $certificate.Thumbprint, [System.StringComparison]::OrdinalIgnoreCase)) {
        throw "Signed file '$resolvedPath' carries signer '$actualThumbprint' instead of the requested certificate '$($certificate.Thumbprint)'."
    }
    if (-not $AllowSelfSignedForTesting) {
        if ($sig.Status -ne [System.Management.Automation.SignatureStatus]::Valid) {
            throw "Signature verification failed for '$resolvedPath': status=$($sig.Status) ($($sig.StatusMessage))."
        }
        if ($null -eq $sig.TimeStamperCertificate) {
            throw "Signed file '$resolvedPath' is missing an RFC 3161 timestamp."
        }
    }
    elseif ($sig.Status -eq [System.Management.Automation.SignatureStatus]::NotSigned) {
        throw "Test signature was not embedded in '$resolvedPath'."
    }

    Write-Host "Signed: $([System.IO.Path]::GetFileName($resolvedPath)) [$($certificate.Subject)]" -ForegroundColor Green
    $results.Add([pscustomobject]@{
        Path             = $resolvedPath
        Status           = $sig.Status.ToString()
        SignerSubject    = $sig.SignerCertificate.Subject
        Thumbprint       = $sig.SignerCertificate.Thumbprint
        TimestampSubject = if ($null -ne $sig.TimeStamperCertificate) { $sig.TimeStamperCertificate.Subject } else { $null }
    })
}

return $results
