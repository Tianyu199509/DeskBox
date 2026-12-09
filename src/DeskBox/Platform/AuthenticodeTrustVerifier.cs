// Shared source file: compiled into DeskBox AND DeskBox.Updater (linked in
// DeskBox.Updater.csproj). Keep it self-contained — BCL and Win32 P/Invoke
// only, no app-project types and no heavy managed ASN.1/X509 stacks so the
// standalone Native AOT updater stays compact and reflection-free.

using System.Collections.Frozen;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Microsoft.Win32.SafeHandles;

#if DESKBOX_UPDATER
namespace DeskBox.UpdaterPlatform;
#else
namespace DeskBox.Platform;
#endif

internal readonly record struct AuthenticodeVerificationResult(
    bool IsTrustedOfficialRelease,
    bool HasAnyValidAuthenticodeSignature,
    int WinTrustStatus,
    string? SignerCommonName,
    string? RootThumbprint,
    string FailureReason);

internal readonly record struct AuthenticodeChainInspection(
    int WinTrustStatus,
    bool HasCodeSigningEku,
    bool IsTestRoot,
    string? SignerCommonName,
    string? SignerCountry,
    string? RootThumbprintSha1,
    string? RootSpkiSha256);

/// <summary>
/// Verifies PE Authenticode signatures via Win32 <c>wintrust.dll</c> and
/// <c>crypt32.dll</c>, enforcing DeskBox's official publisher identity
/// (<c>CN=Tianyu Zhu, C=CN</c>, Code Signing EKU <c>1.3.6.1.5.5.7.3.3</c>) and
/// pinning the validated chain root to Certum's Microsoft-trusted root CAs
/// without pinning the annually rotating leaf certificate thumbprint.
/// </summary>
internal static partial class AuthenticodeTrustVerifier
{
    internal const string ExpectedSignerCommonName = "Tianyu Zhu";
    internal const string ExpectedSignerCountry = "CN";
    internal const string CodeSigningEkuOid = "1.3.6.1.5.5.7.3.3";

    internal const int TrustENoSignature = unchecked((int)0x800B0100);
    internal const int TrustEProviderUnknown = unchecked((int)0x800B0001);
    internal const int TrustESubjectFormUnknown = unchecked((int)0x800B0003);
    internal const int TrustEExplicitDistrust = unchecked((int)0x800B0111);
    internal const int TrustESubjectNotTrusted = unchecked((int)0x800B0004);
    internal const int TrustEBadDigest = unchecked((int)0x80096010);
    internal const int CertEUntrustedRoot = unchecked((int)0x800B0109);
    internal const int CryptESecuritySettings = unchecked((int)0x80092026);

    private const uint WtdUiNone = 2;
    private const uint WtdRevokeNone = 0;
    private const uint WtdChoiceFile = 1;
    private const uint WtdStateActionVerify = 1;
    private const uint WtdStateActionClose = 2;
    private const uint WtdSaferFlag = 0x00000100;

    private const uint CertNameAttrType = 3;
    private const uint CertFindExtOnlyEnhKeyUsageFlag = 0x00000002;
    private const uint X509AsnEncoding = 0x00000001;
    private static readonly IntPtr X509PublicKeyInfoStructType = new(8);
    private static readonly IntPtr InvalidHandleValue = new(-1);

    private static readonly Guid WinTrustActionGenericVerifyV2 = new(
        0x00AAC56B, 0xCD44, 0x11D0, 0x8C, 0xC2, 0x00, 0xC0, 0x4F, 0xC2, 0x95, 0xEE);

    // SubjectPublicKeyInfo SHA-256 hashes of Certum's built-in root CAs:
    // 1) Certum Trusted Network CA 2 (primary anchor, valid to 2046-10-06)
    // 2) Certum Trusted Network CA (cross-root contingency)
    // 3) Certum Trusted Root CA (Asseco newer root contingency)
    internal static readonly FrozenSet<string> TrustedCertumRootSpkiSha256 = new[]
    {
        "6B3B57E9EC88D1BB3D01637FF33C7698B3C9758255E9F01EA9178F3E7F3B2B52",
        "AA2630A7B617B04D0A294BAB7A8CAAA5016E6DBE604837A83A85719FAB667EB5",
        "681DC482C296C8402C6EBB20E68309A3BC846523AE34B984A84EE697A3312DB7",
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    // Root certificate thumbprints (SHA-1) for Certum's built-in roots.
    internal static readonly FrozenSet<string> TrustedCertumRootThumbprints = new[]
    {
        "D3DD483E2BBF4C05E8AF10F5FA7626CFD3DC3092", // Certum Trusted Network CA 2
        "07E032E020B72C3F192F0628A2593A19A70F069E", // Certum Trusted Network CA
        "C88344C018AE9FCCF187B78F22D1C5D74584BAE5", // Certum Trusted Root CA (Windows Root Store)
        "FE7696567BE03A22C6A0C268C1C6C3046522422B", // Certum Trusted Root CA (cross-root variant)
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    [LibraryImport("wintrust.dll", SetLastError = true)]
    private static unsafe partial int WinVerifyTrust(
        IntPtr hwnd,
        ref Guid pgActionID,
        ref WinTrustData pWVTData);

    [LibraryImport("wintrust.dll")]
    private static partial IntPtr WTHelperProvDataFromStateData(IntPtr hStateData);

    [LibraryImport("wintrust.dll")]
    private static partial IntPtr WTHelperGetProvSignerFromChain(
        IntPtr pProvData,
        uint idxSigner,
        int fCounterSigner,
        uint idxCounterSigner);

    [LibraryImport("wintrust.dll")]
    private static partial IntPtr WTHelperGetProvCertFromChain(
        IntPtr pSgnr,
        uint idxCert);

    [LibraryImport("crypt32.dll", SetLastError = true)]
    private static unsafe partial uint CertGetNameStringW(
        IntPtr pCertContext,
        uint dwType,
        uint dwFlags,
        byte* pvTypePara,
        char* pszNameString,
        uint cchNameString);

    [LibraryImport("crypt32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static unsafe partial bool CertGetEnhancedKeyUsage(
        IntPtr pCertContext,
        uint dwFlags,
        void* pUsage,
        ref uint pcbUsage);

    [LibraryImport("crypt32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static unsafe partial bool CryptEncodeObjectEx(
        uint dwCertEncodingType,
        IntPtr lpszStructType,
        void* pvStructInfo,
        uint dwFlags,
        IntPtr pEncodePara,
        byte* pbEncoded,
        ref uint pcbEncoded);

    [StructLayout(LayoutKind.Sequential)]
    private unsafe struct WinTrustFileInfo
    {
        public uint cbStruct;
        public char* pcwszFilePath;
        public IntPtr hFile;
        public Guid* pgKnownSubject;
    }

    [StructLayout(LayoutKind.Sequential)]
    private unsafe struct WinTrustData
    {
        public uint cbStruct;
        public IntPtr pPolicyCallbackData;
        public IntPtr pSIPClientData;
        public uint dwUIChoice;
        public uint fdwRevocationChecks;
        public uint dwUnionChoice;
        public WinTrustFileInfo* pFile;
        public uint dwStateAction;
        public IntPtr hWVTStateData;
        public char* pwszURLReference;
        public uint dwProvFlags;
        public uint dwUIContext;
        public IntPtr pSignatureSettings;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeFileTime
    {
        public uint dwLowDateTime;
        public uint dwHighDateTime;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CryptProviderSgnrPrefix
    {
        public uint cbStruct;
        public NativeFileTime sftVerifyAsOf;
        public uint csCertChain;
        public IntPtr pasCertChain;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CryptProviderCertPrefix
    {
        public uint cbStruct;
        public IntPtr pCert;
        public int fCommercial;
        public int fTrustedRoot;
        public int fSelfSigned;
        public int fTestCert;
    }

    [StructLayout(LayoutKind.Sequential)]
    private unsafe struct CryptDataBlob
    {
        public uint cbData;
        public byte* pbData;
    }

    [StructLayout(LayoutKind.Sequential)]
    private unsafe struct CryptBitBlob
    {
        public uint cbData;
        public byte* pbData;
        public uint cUnusedBits;
    }

    [StructLayout(LayoutKind.Sequential)]
    private unsafe struct CryptAlgorithmIdentifier
    {
        public byte* pszObjId;
        public CryptDataBlob Parameters;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CertPublicKeyInfoNative
    {
        public CryptAlgorithmIdentifier Algorithm;
        public CryptBitBlob PublicKey;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CertInfoPrefix
    {
        public uint dwVersion;
        public CryptDataBlob SerialNumber;
        public CryptAlgorithmIdentifier SignatureAlgorithm;
        public CryptDataBlob Issuer;
        public NativeFileTime NotBefore;
        public NativeFileTime NotAfter;
        public CryptDataBlob Subject;
        public CertPublicKeyInfoNative SubjectPublicKeyInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private unsafe struct CertContextNative
    {
        public uint dwCertEncodingType;
        public byte* pbCertEncoded;
        public uint cbCertEncoded;
        public CertInfoPrefix* pCertInfo;
        public IntPtr hCertStore;
    }

    [StructLayout(LayoutKind.Sequential)]
    private unsafe struct CertEnhKeyUsageNative
    {
        public uint cUsageIdentifier;
        public byte** rgpszUsageIdentifier;
    }

    public static AuthenticodeVerificationResult VerifyFile(string? filePath) =>
        VerifyFile(filePath, openFileHandle: null);

    public static unsafe AuthenticodeVerificationResult VerifyFile(
        string? filePath,
        SafeFileHandle? openFileHandle)
    {
        if (string.IsNullOrWhiteSpace(filePath))
        {
            return new AuthenticodeVerificationResult(
                IsTrustedOfficialRelease: false,
                HasAnyValidAuthenticodeSignature: false,
                WinTrustStatus: unchecked((int)0x80070057),
                SignerCommonName: null,
                RootThumbprint: null,
                FailureReason: "File path is empty.");
        }

        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(filePath);
        }
        catch (Exception ex)
        {
            return new AuthenticodeVerificationResult(
                IsTrustedOfficialRelease: false,
                HasAnyValidAuthenticodeSignature: false,
                WinTrustStatus: unchecked((int)0x80070057),
                SignerCommonName: null,
                RootThumbprint: null,
                FailureReason: $"Invalid file path: {ex.Message}");
        }

        bool hasUsableHandle = openFileHandle is { IsInvalid: false, IsClosed: false };
        if (!hasUsableHandle && !File.Exists(fullPath))
        {
            return new AuthenticodeVerificationResult(
                IsTrustedOfficialRelease: false,
                HasAnyValidAuthenticodeSignature: false,
                WinTrustStatus: unchecked((int)0x80070002),
                SignerCommonName: null,
                RootThumbprint: null,
                FailureReason: "Target file does not exist.");
        }

        bool handleRefAdded = false;
        try
        {
            IntPtr nativeFileHandle = IntPtr.Zero;
            if (hasUsableHandle)
            {
                openFileHandle!.DangerousAddRef(ref handleRefAdded);
                nativeFileHandle = openFileHandle.DangerousGetHandle();
            }

            Guid actionId = WinTrustActionGenericVerifyV2;
            fixed (char* pFilePath = fullPath)
            {
                var fileInfo = new WinTrustFileInfo
                {
                    cbStruct = (uint)sizeof(WinTrustFileInfo),
                    pcwszFilePath = pFilePath,
                    hFile = nativeFileHandle,
                    pgKnownSubject = null
                };

                var winTrustData = new WinTrustData
                {
                    cbStruct = (uint)sizeof(WinTrustData),
                    pPolicyCallbackData = IntPtr.Zero,
                    pSIPClientData = IntPtr.Zero,
                    dwUIChoice = WtdUiNone,
                    fdwRevocationChecks = WtdRevokeNone,
                    dwUnionChoice = WtdChoiceFile,
                    pFile = &fileInfo,
                    dwStateAction = WtdStateActionVerify,
                    hWVTStateData = IntPtr.Zero,
                    pwszURLReference = null,
                    dwProvFlags = WtdSaferFlag,
                    dwUIContext = 0,
                    pSignatureSettings = IntPtr.Zero
                };

                bool verifyInvoked = false;
                try
                {
                    verifyInvoked = true;
                    int status = WinVerifyTrust(InvalidHandleValue, ref actionId, ref winTrustData);
                    if (status != 0)
                    {
                        int effectiveStatus = ResolveEffectiveWinTrustFailureStatus(
                            status,
                            Marshal.GetLastPInvokeError());
                        return EvaluatePolicy(new AuthenticodeChainInspection(
                            WinTrustStatus: effectiveStatus,
                            HasCodeSigningEku: false,
                            IsTestRoot: false,
                            SignerCommonName: null,
                            SignerCountry: null,
                            RootThumbprintSha1: null,
                            RootSpkiSha256: null));
                    }

                    if (!TryInspectValidatedState(winTrustData.hWVTStateData, out AuthenticodeChainInspection inspection, out string inspectError))
                    {
                        return new AuthenticodeVerificationResult(
                            IsTrustedOfficialRelease: false,
                            HasAnyValidAuthenticodeSignature: true,
                            WinTrustStatus: 0,
                            SignerCommonName: null,
                            RootThumbprint: null,
                            FailureReason: inspectError);
                    }

                    return EvaluatePolicy(in inspection);
                }
                finally
                {
                    if (verifyInvoked)
                    {
                        winTrustData.dwStateAction = WtdStateActionClose;
                        _ = WinVerifyTrust(InvalidHandleValue, ref actionId, ref winTrustData);
                    }
                }
            }
        }
        finally
        {
            if (handleRefAdded)
            {
                openFileHandle!.DangerousRelease();
            }
        }
    }

    internal static AuthenticodeVerificationResult EvaluatePolicy(in AuthenticodeChainInspection inspection)
    {
        if (inspection.WinTrustStatus != 0)
        {
            return new AuthenticodeVerificationResult(
                IsTrustedOfficialRelease: false,
                HasAnyValidAuthenticodeSignature: false,
                WinTrustStatus: inspection.WinTrustStatus,
                SignerCommonName: inspection.SignerCommonName,
                RootThumbprint: inspection.RootThumbprintSha1,
                FailureReason: DescribeWinTrustFailure(inspection.WinTrustStatus));
        }

        if (inspection.IsTestRoot)
        {
            return new AuthenticodeVerificationResult(
                IsTrustedOfficialRelease: false,
                HasAnyValidAuthenticodeSignature: true,
                WinTrustStatus: 0,
                SignerCommonName: inspection.SignerCommonName,
                RootThumbprint: inspection.RootThumbprintSha1,
                FailureReason: "Signer chain terminates in a test root certificate.");
        }

        if (!inspection.HasCodeSigningEku)
        {
            return new AuthenticodeVerificationResult(
                IsTrustedOfficialRelease: false,
                HasAnyValidAuthenticodeSignature: true,
                WinTrustStatus: 0,
                SignerCommonName: inspection.SignerCommonName,
                RootThumbprint: inspection.RootThumbprintSha1,
                FailureReason: $"Leaf certificate does not carry Code Signing EKU ({CodeSigningEkuOid}).");
        }

        if (!string.Equals(inspection.SignerCommonName, ExpectedSignerCommonName, StringComparison.Ordinal) ||
            !string.Equals(inspection.SignerCountry, ExpectedSignerCountry, StringComparison.Ordinal))
        {
            return new AuthenticodeVerificationResult(
                IsTrustedOfficialRelease: false,
                HasAnyValidAuthenticodeSignature: true,
                WinTrustStatus: 0,
                SignerCommonName: inspection.SignerCommonName,
                RootThumbprint: inspection.RootThumbprintSha1,
                FailureReason:
                    $"Signer subject RDN mismatch (CN='{inspection.SignerCommonName ?? string.Empty}', " +
                    $"C='{inspection.SignerCountry ?? string.Empty}').");
        }

        if (!IsTrustedCertumRoot(inspection.RootSpkiSha256, inspection.RootThumbprintSha1))
        {
            return new AuthenticodeVerificationResult(
                IsTrustedOfficialRelease: false,
                HasAnyValidAuthenticodeSignature: true,
                WinTrustStatus: 0,
                SignerCommonName: inspection.SignerCommonName,
                RootThumbprint: inspection.RootThumbprintSha1,
                FailureReason:
                    $"Root CA is not in the official Certum anchor allowlist " +
                    $"(thumbprint='{inspection.RootThumbprintSha1 ?? string.Empty}', " +
                    $"spki='{inspection.RootSpkiSha256 ?? string.Empty}').");
        }

        return new AuthenticodeVerificationResult(
            IsTrustedOfficialRelease: true,
            HasAnyValidAuthenticodeSignature: true,
            WinTrustStatus: 0,
            SignerCommonName: inspection.SignerCommonName,
            RootThumbprint: inspection.RootThumbprintSha1,
            FailureReason: string.Empty);
    }

    internal static bool IsTrustedCertumRoot(string? rootSpkiSha256, string? rootThumbprintSha1)
    {
        if (!string.IsNullOrWhiteSpace(rootSpkiSha256) &&
            TrustedCertumRootSpkiSha256.Contains(rootSpkiSha256))
        {
            return true;
        }

        return !string.IsNullOrWhiteSpace(rootThumbprintSha1) &&
               TrustedCertumRootThumbprints.Contains(rootThumbprintSha1);
    }

    private static unsafe bool TryInspectValidatedState(
        IntPtr hWVTStateData,
        out AuthenticodeChainInspection inspection,
        out string error)
    {
        inspection = default;
        if (hWVTStateData == IntPtr.Zero)
        {
            error = "WinVerifyTrust state handle is null.";
            return false;
        }

        IntPtr pProvData = WTHelperProvDataFromStateData(hWVTStateData);
        if (pProvData == IntPtr.Zero)
        {
            error = "WTHelperProvDataFromStateData returned null.";
            return false;
        }

        IntPtr pProvSigner = WTHelperGetProvSignerFromChain(pProvData, idxSigner: 0, fCounterSigner: 0, idxCounterSigner: 0);
        if (pProvSigner == IntPtr.Zero)
        {
            error = "WTHelperGetProvSignerFromChain returned null for primary signer.";
            return false;
        }

        var signerPrefix = *(CryptProviderSgnrPrefix*)pProvSigner;
        if (signerPrefix.cbStruct < sizeof(CryptProviderSgnrPrefix) || signerPrefix.csCertChain == 0)
        {
            error = "Validated signer certificate chain is empty.";
            return false;
        }

        IntPtr pLeafProvCert = WTHelperGetProvCertFromChain(pProvSigner, idxCert: 0);
        IntPtr pRootProvCert = WTHelperGetProvCertFromChain(pProvSigner, idxCert: signerPrefix.csCertChain - 1);
        if (pLeafProvCert == IntPtr.Zero || pRootProvCert == IntPtr.Zero)
        {
            error = "Could not retrieve leaf or root certificate from WinTrust provider chain.";
            return false;
        }

        var leafProvCert = *(CryptProviderCertPrefix*)pLeafProvCert;
        var rootProvCert = *(CryptProviderCertPrefix*)pRootProvCert;
        if (leafProvCert.pCert == IntPtr.Zero || rootProvCert.pCert == IntPtr.Zero)
        {
            error = "Certificate context pointer in WinTrust chain is null.";
            return false;
        }

        bool isTestRoot = leafProvCert.fTestCert != 0 || rootProvCert.fTestCert != 0 || rootProvCert.fTrustedRoot == 0;
        bool hasCodeSigningEku = CertificateHasExtendedKeyUsage(leafProvCert.pCert, CodeSigningEkuOid);
        string? signerCn = ReadSubjectRdnAttribute(leafProvCert.pCert, "2.5.4.3\0"u8);
        string? signerCountry = ReadSubjectRdnAttribute(leafProvCert.pCert, "2.5.4.6\0"u8);
        string? rootThumbprintSha1 = ComputeCertificateSha1Hex(rootProvCert.pCert);
        string? rootSpkiSha256 = ComputeCertificateSpkiSha256Hex(rootProvCert.pCert);

        inspection = new AuthenticodeChainInspection(
            WinTrustStatus: 0,
            HasCodeSigningEku: hasCodeSigningEku,
            IsTestRoot: isTestRoot,
            SignerCommonName: signerCn,
            SignerCountry: signerCountry,
            RootThumbprintSha1: rootThumbprintSha1,
            RootSpkiSha256: rootSpkiSha256);
        error = string.Empty;
        return true;
    }

    internal static unsafe string? ReadSubjectRdnAttribute(IntPtr pCertContext, ReadOnlySpan<byte> nullTerminatedAsciiOid)
    {
        if (pCertContext == IntPtr.Zero || nullTerminatedAsciiOid.IsEmpty)
        {
            return null;
        }

        fixed (byte* pOid = nullTerminatedAsciiOid)
        {
            uint charCount = CertGetNameStringW(pCertContext, CertNameAttrType, 0, pOid, null, 0);
            if (charCount <= 1 || charCount > 4096)
            {
                return null;
            }

            Span<char> buffer = charCount <= 256
                ? stackalloc char[(int)charCount]
                : new char[(int)charCount];
            fixed (char* pBuffer = buffer)
            {
                uint written = CertGetNameStringW(pCertContext, CertNameAttrType, 0, pOid, pBuffer, charCount);
                return written <= 1
                    ? null
                    : new string(buffer[..(int)(written - 1)]);
            }
        }
    }

    internal static unsafe bool CertificateHasExtendedKeyUsage(IntPtr pCertContext, string requiredOid)
    {
        if (pCertContext == IntPtr.Zero || string.IsNullOrWhiteSpace(requiredOid))
        {
            return false;
        }

        uint cbUsage = 0;
        if (!CertGetEnhancedKeyUsage(pCertContext, CertFindExtOnlyEnhKeyUsageFlag, null, ref cbUsage) ||
            cbUsage < sizeof(CertEnhKeyUsageNative) ||
            cbUsage > 65536)
        {
            return false;
        }

        IntPtr buffer = Marshal.AllocHGlobal((int)cbUsage);
        try
        {
            if (!CertGetEnhancedKeyUsage(pCertContext, CertFindExtOnlyEnhKeyUsageFlag, (void*)buffer, ref cbUsage))
            {
                return false;
            }

            var usage = *(CertEnhKeyUsageNative*)buffer;
            if (usage.cUsageIdentifier == 0 || usage.rgpszUsageIdentifier == null)
            {
                return false;
            }

            for (uint index = 0; index < usage.cUsageIdentifier; index++)
            {
                byte* oidPtr = usage.rgpszUsageIdentifier[index];
                if (oidPtr == null)
                {
                    continue;
                }

                string? oid = Marshal.PtrToStringAnsi((IntPtr)oidPtr);
                if (string.Equals(oid, requiredOid, StringComparison.Ordinal))
                {
                    return true;
                }
            }

            return false;
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    internal static unsafe string? ComputeCertificateSha1Hex(IntPtr pCertContext)
    {
        if (pCertContext == IntPtr.Zero)
        {
            return null;
        }

        var context = *(CertContextNative*)pCertContext;
        if (context.pbCertEncoded == null || context.cbCertEncoded == 0 || context.cbCertEncoded > 1024 * 1024)
        {
            return null;
        }

        var encodedSpan = new ReadOnlySpan<byte>(context.pbCertEncoded, (int)context.cbCertEncoded);
        Span<byte> sha1 = stackalloc byte[20];
        return SHA1.TryHashData(encodedSpan, sha1, out _)
            ? Convert.ToHexString(sha1)
            : null;
    }

    internal static unsafe string? ComputeCertificateSpkiSha256Hex(IntPtr pCertContext)
    {
        if (pCertContext == IntPtr.Zero)
        {
            return null;
        }

        var context = *(CertContextNative*)pCertContext;
        if (context.pCertInfo == null)
        {
            return null;
        }

        uint cbEncoded = 0;
        if (!CryptEncodeObjectEx(
                X509AsnEncoding,
                X509PublicKeyInfoStructType,
                &context.pCertInfo->SubjectPublicKeyInfo,
                0,
                IntPtr.Zero,
                null,
                ref cbEncoded) ||
            cbEncoded == 0 ||
            cbEncoded > 65536)
        {
            return null;
        }

        byte[]? rented = null;
        Span<byte> encodedSpki = cbEncoded <= 1024
            ? stackalloc byte[(int)cbEncoded]
            : (rented = new byte[(int)cbEncoded]);
        fixed (byte* pEncoded = encodedSpki)
        {
            if (!CryptEncodeObjectEx(
                    X509AsnEncoding,
                    X509PublicKeyInfoStructType,
                    &context.pCertInfo->SubjectPublicKeyInfo,
                    0,
                    IntPtr.Zero,
                    pEncoded,
                    ref cbEncoded))
            {
                return null;
            }
        }

        Span<byte> sha256 = stackalloc byte[32];
        return SHA256.TryHashData(encodedSpki[..(int)cbEncoded], sha256, out _)
            ? Convert.ToHexString(sha256)
            : null;
    }

    private static int ResolveEffectiveWinTrustFailureStatus(int winTrustStatus, int lastError)
    {
        // Per WinVerifyTrust documentation, under WTD_SAFER_FLAG a corrupt or
        // digest-mismatched embedded signature returns TRUST_E_NOSIGNATURE while
        // placing the specific failure (such as TRUST_E_BAD_DIGEST) in GetLastError().
        if (winTrustStatus == TrustENoSignature &&
            lastError < 0 &&
            lastError != TrustENoSignature &&
            lastError != TrustESubjectFormUnknown &&
            lastError != TrustEProviderUnknown)
        {
            return lastError;
        }

        return winTrustStatus;
    }

    private static string DescribeWinTrustFailure(int status) =>
        status switch
        {
            TrustENoSignature => "File has no Authenticode signature.",
            TrustEBadDigest => "Authenticode digest mismatch (file modified or corrupted).",
            CertEUntrustedRoot => "Signer certificate chain terminates in an untrusted root.",
            TrustEExplicitDistrust => "Certificate or publisher is explicitly distrusted.",
            TrustESubjectNotTrusted => "Subject is not trusted for Authenticode verification.",
            CryptESecuritySettings => "Cryptographic verification blocked by local security settings.",
            _ => $"WinVerifyTrust failed with HRESULT 0x{status:X8}."
        };
}
