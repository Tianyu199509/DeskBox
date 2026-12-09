using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using DeskBox.Platform;

namespace DeskBox.Tests;

public sealed class AuthenticodeTrustVerifierTests : IDisposable
{
    private readonly string _tempRoot = Path.Combine(
        Path.GetTempPath(),
        "DeskBox.AuthenticodeTests",
        Guid.NewGuid().ToString("N"));

    public AuthenticodeTrustVerifierTests()
    {
        Directory.CreateDirectory(_tempRoot);
    }

    [Fact]
    public void VerifyFile_RejectsUnsignedBinaryWithNoSignatureStatus()
    {
        string unsignedExe = Path.Combine(_tempRoot, "unsigned.exe");
        File.WriteAllBytes(unsignedExe, "MZ-unsigned-test-payload"u8.ToArray());

        AuthenticodeVerificationResult result = AuthenticodeTrustVerifier.VerifyFile(unsignedExe);

        Assert.False(result.IsTrustedOfficialRelease);
        Assert.False(result.HasAnyValidAuthenticodeSignature);
        Assert.Equal(AuthenticodeTrustVerifier.TrustENoSignature, result.WinTrustStatus);
        Assert.False(string.IsNullOrWhiteSpace(result.FailureReason));
    }

    [Fact]
    public void VerifyFile_RecognizesValidThirdPartyAuthenticodeSignature_ButRejectsNonDeskBoxPublisher()
    {
        string? signedHostBinary = ResolveEmbeddedSignedHostBinary();
        Assert.False(string.IsNullOrWhiteSpace(signedHostBinary));

        AuthenticodeVerificationResult result = AuthenticodeTrustVerifier.VerifyFile(signedHostBinary);

        Assert.True(result.HasAnyValidAuthenticodeSignature, $"Expected valid OS/runtime Authenticode signature on '{signedHostBinary}', got 0x{result.WinTrustStatus:X8}: {result.FailureReason}");
        Assert.False(result.IsTrustedOfficialRelease);
        Assert.NotEqual(AuthenticodeTrustVerifier.ExpectedSignerCommonName, result.SignerCommonName);
    }

    [Fact]
    public void VerifyFile_RejectsTamperedSignedBinaryWithBadDigest()
    {
        string? signedHostBinary = ResolveEmbeddedSignedHostBinary();
        Assert.False(string.IsNullOrWhiteSpace(signedHostBinary));

        string tamperedCopy = Path.Combine(_tempRoot, "tampered-signed.exe");
        byte[] bytes = File.ReadAllBytes(signedHostBinary!);
        Assert.True(bytes.Length > 32768);
        // Flip a byte at 0x1200 inside the .text section (past the 0x1000 PE header, well before the trailing PKCS#7 signature table).
        bytes[0x1200] ^= 0xFF;
        File.WriteAllBytes(tamperedCopy, bytes);

        AuthenticodeVerificationResult result = AuthenticodeTrustVerifier.VerifyFile(tamperedCopy);

        Assert.False(result.IsTrustedOfficialRelease);
        Assert.False(result.HasAnyValidAuthenticodeSignature);
        // Under WTD_SAFER_FLAG (0x100), after an embedded digest mismatch fails
        // WinVerifyTrust's SAFER fallback also probes system catalogs by hash
        // and reports TRUST_E_NOSIGNATURE when the tampered digest is absent.
        Assert.True(
            result.WinTrustStatus is AuthenticodeTrustVerifier.TrustEBadDigest or AuthenticodeTrustVerifier.TrustENoSignature,
            $"Unexpected WinVerifyTrust status for tampered binary: 0x{result.WinTrustStatus:X8}");
    }

    [Fact]
    public void NativeCertificateHelpers_ExtractExactRdnAttributesEkuAndSpkiHash_PreventingOtherFieldSpoofing()
    {
        using RSA rsa = RSA.Create(2048);

        // 1) Official-shaped subject RDN + Code Signing EKU:
        var officialSubjectRequest = new CertificateRequest(
            "CN=Tianyu Zhu, O=Tianyu Zhu, L=Wuhan, S=Hubei, C=CN",
            rsa,
            HashAlgorithmName.SHA256,
            RSASignaturePadding.Pkcs1);
        officialSubjectRequest.CertificateExtensions.Add(
            new X509EnhancedKeyUsageExtension(
                [new Oid(AuthenticodeTrustVerifier.CodeSigningEkuOid)],
                critical: false));
        using X509Certificate2 codeSigningCert = officialSubjectRequest.CreateSelfSigned(
            DateTimeOffset.UtcNow.AddMinutes(-5),
            DateTimeOffset.UtcNow.AddDays(1));

        Assert.Equal("Tianyu Zhu", AuthenticodeTrustVerifier.ReadSubjectRdnAttribute(codeSigningCert.Handle, "2.5.4.3\0"u8));
        Assert.Equal("CN", AuthenticodeTrustVerifier.ReadSubjectRdnAttribute(codeSigningCert.Handle, "2.5.4.6\0"u8));
        Assert.True(AuthenticodeTrustVerifier.CertificateHasExtendedKeyUsage(
            codeSigningCert.Handle,
            AuthenticodeTrustVerifier.CodeSigningEkuOid));

        string expectedSpkiSha256 = Convert.ToHexString(
            SHA256.HashData(codeSigningCert.PublicKey.ExportSubjectPublicKeyInfo()));
        Assert.Equal(expectedSpkiSha256, AuthenticodeTrustVerifier.ComputeCertificateSpkiSha256Hex(codeSigningCert.Handle));
        Assert.Equal(codeSigningCert.Thumbprint, AuthenticodeTrustVerifier.ComputeCertificateSha1Hex(codeSigningCert.Handle));

        // 2) Spoofed O=Tianyu Zhu with CN=Attacker must NOT match CN=="Tianyu Zhu":
        var spoofedOrgRequest = new CertificateRequest(
            "CN=Someone Else, O=Tianyu Zhu, C=CN",
            rsa,
            HashAlgorithmName.SHA256,
            RSASignaturePadding.Pkcs1);
        using X509Certificate2 spoofedOrgCert = spoofedOrgRequest.CreateSelfSigned(
            DateTimeOffset.UtcNow.AddMinutes(-5),
            DateTimeOffset.UtcNow.AddDays(1));

        Assert.Equal("Someone Else", AuthenticodeTrustVerifier.ReadSubjectRdnAttribute(spoofedOrgCert.Handle, "2.5.4.3\0"u8));
        Assert.False(AuthenticodeTrustVerifier.CertificateHasExtendedKeyUsage(
            spoofedOrgCert.Handle,
            AuthenticodeTrustVerifier.CodeSigningEkuOid));

        // 3) TLS Server Auth EKU without Code Signing EKU must be rejected:
        var tlsOnlyRequest = new CertificateRequest(
            "CN=Tianyu Zhu, C=CN",
            rsa,
            HashAlgorithmName.SHA256,
            RSASignaturePadding.Pkcs1);
        tlsOnlyRequest.CertificateExtensions.Add(
            new X509EnhancedKeyUsageExtension(
                [new Oid("1.3.6.1.5.5.7.3.1")],
                critical: false));
        using X509Certificate2 tlsOnlyCert = tlsOnlyRequest.CreateSelfSigned(
            DateTimeOffset.UtcNow.AddMinutes(-5),
            DateTimeOffset.UtcNow.AddDays(1));

        Assert.False(AuthenticodeTrustVerifier.CertificateHasExtendedKeyUsage(
            tlsOnlyCert.Handle,
            AuthenticodeTrustVerifier.CodeSigningEkuOid));
    }

    [Fact]
    public void EvaluatePolicy_AcceptsOfficialCertumChainAcrossLeafRenewal_AndRejectsAllForgeryCases()
    {
        // Official release chain (no leaf thumbprint pin -> survives annual renewal):
        var officialInspection = new AuthenticodeChainInspection(
            WinTrustStatus: 0,
            HasCodeSigningEku: true,
            IsTestRoot: false,
            SignerCommonName: "Tianyu Zhu",
            SignerCountry: "CN",
            RootThumbprintSha1: "D3DD483E2BBF4C05E8AF10F5FA7626CFD3DC3092",
            RootSpkiSha256: "6B3B57E9EC88D1BB3D01637FF33C7698B3C9758255E9F01EA9178F3E7F3B2B52");

        AuthenticodeVerificationResult accepted = AuthenticodeTrustVerifier.EvaluatePolicy(in officialInspection);
        Assert.True(accepted.IsTrustedOfficialRelease);
        Assert.True(accepted.HasAnyValidAuthenticodeSignature);
        Assert.Equal("Tianyu Zhu", accepted.SignerCommonName);
        Assert.Equal("D3DD483E2BBF4C05E8AF10F5FA7626CFD3DC3092", accepted.RootThumbprint);

        // Self-signed untrusted root rejected by WinVerifyTrust:
        AuthenticodeVerificationResult untrustedRoot = AuthenticodeTrustVerifier.EvaluatePolicy(
            officialInspection with { WinTrustStatus = AuthenticodeTrustVerifier.CertEUntrustedRoot });
        Assert.False(untrustedRoot.IsTrustedOfficialRelease);
        Assert.False(untrustedRoot.HasAnyValidAuthenticodeSignature);

        // Test root rejected even if WinTrustStatus == 0:
        AuthenticodeVerificationResult testRoot = AuthenticodeTrustVerifier.EvaluatePolicy(
            officialInspection with { IsTestRoot = true });
        Assert.False(testRoot.IsTrustedOfficialRelease);
        Assert.True(testRoot.HasAnyValidAuthenticodeSignature);

        // Missing Code Signing EKU rejected:
        AuthenticodeVerificationResult noEku = AuthenticodeTrustVerifier.EvaluatePolicy(
            officialInspection with { HasCodeSigningEku = false });
        Assert.False(noEku.IsTrustedOfficialRelease);

        // Wrong Country RDN rejected:
        AuthenticodeVerificationResult wrongCountry = AuthenticodeTrustVerifier.EvaluatePolicy(
            officialInspection with { SignerCountry = "PL" });
        Assert.False(wrongCountry.IsTrustedOfficialRelease);

        // Valid Certum signature for another subscriber rejected:
        AuthenticodeVerificationResult otherCertumSubscriber = AuthenticodeTrustVerifier.EvaluatePolicy(
            officialInspection with { SignerCommonName = "Another Developer" });
        Assert.False(otherCertumSubscriber.IsTrustedOfficialRelease);

        // Non-Certum root rejected:
        AuthenticodeVerificationResult nonCertumRoot = AuthenticodeTrustVerifier.EvaluatePolicy(
            officialInspection with
            {
                RootThumbprintSha1 = new string('A', 40),
                RootSpkiSha256 = new string('B', 64)
            });
        Assert.False(nonCertumRoot.IsTrustedOfficialRelease);
    }

    private static string? ResolveEmbeddedSignedHostBinary()
    {
        string[] candidates =
        [
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "dotnet", "dotnet.exe"),
            Environment.ProcessPath ?? string.Empty,
            typeof(object).Assembly.Location
        ];

        foreach (string candidate in candidates)
        {
            if (!string.IsNullOrWhiteSpace(candidate) && File.Exists(candidate))
            {
                AuthenticodeVerificationResult probe = AuthenticodeTrustVerifier.VerifyFile(candidate);
                if (probe.HasAnyValidAuthenticodeSignature)
                {
                    return candidate;
                }
            }
        }

        return null;
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempRoot))
        {
            try { Directory.Delete(_tempRoot, recursive: true); } catch { }
        }
    }
}
