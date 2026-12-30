# Code Signing and Integrity Verification Policy

DeskBox distributes builds through two channels with different signing and verification flows:

- **Microsoft Store (`MSIX`)**: Signed by Microsoft Partner Center during Store ingestion and publishing.
- **Direct Installers (`DeskBox_Setup_<version>_x64.exe` and `DeskBox_Setup_<version>_arm64.exe`)**: Authenticode-signed (starting with **DeskBox 1.6.3+**) and published to GitHub Releases and `deskbox.fun` alongside matching `.sha256` sidecars.

## Current Direct-Installer Policy

Because DeskBox adopts a dual-licensing model (`GPL-3.0-only` + Commercial License, see [LICENSING.md](../LICENSING.md)), official Direct releases use a self-managed commercial Authenticode code-signing certificate rather than OSS-only foundation signing services.

- **Active Authenticode signing (`1.6.3` and later)**:
  - **Signer**: `CN=Tianyu Zhu, O=Tianyu Zhu, L=Wuhan, S=Hubei, C=CN`
  - **Issuing CA**: `CN=Certum Code Signing 2021 CA, O=Asseco Data Systems S.A., C=PL` (RSA-4096, backed by Certum SimplySign Cloud HSM, trusted under the Microsoft Trusted Root Program)
  - **Timestamping**: RFC 3161 SHA-256 timestamp so signatures remain valid after certificate expiration. `scripts\Sign-DeskBoxFiles.ps1` tries public timestamp authorities in a fixed failover order (Sectigo → Microsoft ACS → Certum → DigiCert) and fails the file when none answers.
  - **Signed scope**: All first-party payloads resolved by `scripts/Get-DeskBoxSignableFiles.ps1` (`DeskBox.exe`, `DeskBox.Updater.exe`, `DeskBox.ThumbnailProxy.exe`, `deskbox_native.dll`, `deskbox_qjs.dll`, plus `DeskBox.UIAccess.exe`, `deskbox_shell_ext.dll`, and `DeskBox.Shell.msix` once present) are signed and verified by a pre-Inno reverse Authenticode scan gate prior to packaging, and Inno Setup signs the inner setup bootstrapper, uninstaller (`SignedUninstaller=yes`), and outer `DeskBox_Setup_<version>_<arch>.exe` before `.sha256` sidecar generation.
- **Historical releases (`1.6.2` and earlier)**: Published prior to commercial certificate issuance as unsigned binaries accompanied by `.sha256` sidecars.

## How to Verify

```powershell
# 1. Authenticode signature & RFC 3161 timestamp (1.6.3 and later)
Get-AuthenticodeSignature .\DeskBox_Setup_x.y.z_x64.exe | Format-List Status, SignerCertificate, TimeStamperCertificate

# 2. SHA-256 checksum (any release)
Get-FileHash .\DeskBox_Setup_x.y.z_x64.exe -Algorithm SHA256
```

Expected Authenticode output for `1.6.3+` official Direct installers:

- `Status`: `Valid`
- `SignerCertificate.Subject`: contains `CN=Tianyu Zhu`
- `SignerCertificate.Issuer`: contains `Certum Code Signing 2021 CA`
- `TimeStamperCertificate`: non-null RFC 3161 timestamp authority certificate

## Release Signing Commands (Maintainer)

With **SimplySign Desktop** signed in and connected on the release machine, and after the source is final (an installer is a release candidate only when its embedded `DeskBox.exe` comes from the same source the test suite ran on):

```powershell
# Full Native AOT audit + retail publish + signed Direct installer + Store upload.
# Installers land in .artifacts\stage7c1-distribution\<rid>\direct-installer.
.\scripts\build-stage-7c1-distribution.ps1 -Platform x64 -SignThumbprint auto
.\scripts\build-stage-7c1-distribution.ps1 -Platform ARM64 -SignThumbprint auto

# Or sign and repackage an already-published AOT retail payload directory.
# Installers land in .artifacts\signed-release-<rid>\direct-installer.
.\scripts\Repackage-SignedDirectInstaller.ps1 -Platform x64 -SignThumbprint auto
.\scripts\Repackage-SignedDirectInstaller.ps1 -Platform ARM64 -SignThumbprint auto

# Final local verification across signed x64/ARM64 installers, post-signing .sha256
# sidecars, and dual-arch Store upload. Pass the paths of the chain that was run.
# After build-stage-7c1-distribution.ps1:
.\scripts\Verify-DeskBoxSignedReleaseAssets.ps1 -Version 1.6.3 `
  -X64InstallerPath .\.artifacts\stage7c1-distribution\win-x64\direct-installer\DeskBox_Setup_1.6.3_x64.exe `
  -Arm64InstallerPath .\.artifacts\stage7c1-distribution\win-arm64\direct-installer\DeskBox_Setup_1.6.3_arm64.exe

# After Repackage-SignedDirectInstaller.ps1:
.\scripts\Verify-DeskBoxSignedReleaseAssets.ps1 -Version 1.6.3 `
  -X64InstallerPath .\.artifacts\signed-release-win-x64\direct-installer\DeskBox_Setup_1.6.3_x64.exe `
  -Arm64InstallerPath .\.artifacts\signed-release-win-arm64\direct-installer\DeskBox_Setup_1.6.3_arm64.exe
```

Always pass the two installer paths. Without them the script searches a default candidate order (`release-<version>-win-<arch>`, then `.artifacts\stage7c1-distribution\<rid>`, then `.artifacts\signed-release-win-<arch>`), so an unsigned `build-stage-7c1-distribution.ps1` run without `-SignThumbprint` that is still on the machine would be picked up before a signed Repackage output and fail with `NotSigned`. A build with a custom `-OutputDirectory` is only reachable through the explicit paths.

Both architectures have to be rebuilt after any source change; a signed installer from before the last fix is not a release candidate.

CI covers an x64 build on an x64 host and an ARM64 build on a native ARM64 host (the `distribution-audit` ARM64 job refuses another host). An ARM64 installer built on an x64 host is cross-compiled and has no CI coverage: it gets an install-and-run check on ARM64 hardware before it ships.

`scripts\Sign-DeskBoxFiles.ps1` refuses self-signed test certificates by default unless `-AllowSelfSignedForTesting` is explicitly specified.

### Unsigned output is opt-in

`installer\DeskBox.iss` and `installer\DeskBox.arm64.iss` refuse to compile a retail installer without signing. A build that intentionally produces an unsigned artifact has to say so with `/DDeskBoxAllowUnsignedOutput=1`; only three callers do: the CI distribution audit (`build-stage-7c1-distribution.ps1` without `-SignThumbprint`), the installer contract tests, and never-distributed local test builds. `Output\` is scratch space for such manual builds — nothing in the release pipeline writes to or reads from it. Release artifacts live under `.artifacts\`.

After signing, `Sign-DeskBoxFiles.ps1` re-reads each file's signature and throws unless the signer thumbprint equals the requested certificate's and (outside test mode) the status is `Valid` with an RFC 3161 timestamp.

### App-side trust policy

The updater and the app verify installers and the UIAccess helper with `WinVerifyTrust` using `WTD_REVOKE_NONE`: no CRL or OCSP lookup is made, so verification works offline and cannot be stalled by an unreachable revocation endpoint. Trust rests on root SPKI pinning (the Certum roots) plus subject and EKU pinning, not on a leaf thumbprint, so yearly certificate rotation needs no release. The cost is that a certificate revoked inside its validity window is still accepted for already-downloaded packages; the response to a revocation is a new release signed with the replacement certificate.

### Profile selection during installation

An ordinary Direct install uses the regular Windows user's profile, including a configured custom data root. This also applies to same-version repair, a change of signature and an upgrade from a legacy uninstall registration without an owner field. The unsigned build opt-in only authorizes creation of a local artifact. The installer records manual updates for that build. Existing signature checks still apply to automatic updates.

- For an isolated test, use an unpacked build in its own unregistered directory, or build Setup with `/DDeskBoxIsolatedProfile=1` for a clean test machine. Setup also accepts `/DESKBOXOWNER=INDEPENDENT` for a fresh installation or an in-place update of a test install. An isolated installer cannot take over a regular installation. Both installer modes share the Inno application ID.
- When regular Setup finds a previous independent install, the interactive choice keeps the profiles separate. Select the regular profile to reopen it or keep the existing isolated profile. Setup leaves both data sets in place. An unattended run cannot make that choice. Do not change scope while switching profiles.
- Automatic updates require the original channel, scope, architecture and directory and a newer version. Package-manager deployments must retain their owner argument. A manual downgrade with these installers requires confirmation and a separate rollback profile. After returning to at least the recorded original version the previous owner resumes. Older installers already in circulation follow their own rules. Back up data before rolling back, including files in mapped folders.

## Post-Release Reputation & Package Manager SOP (Maintainer)

After `Verify-DeskBoxSignedReleaseAssets.ps1` passes for a new release:

1. **Seed initial cloud reputation via Microsoft Security Intelligence (WDSI)**:
   - Open the **Microsoft Security Intelligence developer file submission portal** (<https://www.microsoft.com/wdsi/filesubmission>, select *Software developer*).
   - Submit both signed installers (`DeskBox_Setup_<version>_x64.exe` and `DeskBox_Setup_<version>_arm64.exe`) so Microsoft Defender SmartScreen and the Intelligent Security Graph (ISG) index the new release hashes and Certum signer chain immediately.
2. **Generate, validate, and submit `winget` (and `Scoop`) manifests**:
   ```powershell
   .\scripts\New-DeskBoxWingetManifest.ps1 `
     -Version 1.6.3 `
     -X64InstallerPath .\.artifacts\stage7c1-distribution\win-x64\direct-installer\DeskBox_Setup_1.6.3_x64.exe `
     -Arm64InstallerPath .\.artifacts\stage7c1-distribution\win-arm64\direct-installer\DeskBox_Setup_1.6.3_arm64.exe

   winget validate --manifest .\.artifacts\winget\manifests\t\Tianyu199509\DeskBox\1.6.3\
   wingetcreate submit .\.artifacts\winget\manifests\t\Tianyu199509\DeskBox\1.6.3\
   ```
   `New-DeskBoxWingetManifest.ps1` verifies `Get-AuthenticodeSignature` on both installers before writing `Tianyu199509.DeskBox*.yaml` (and `.artifacts\scoop\deskbox.json`), refusing unsigned or self-signed builds.

### Download routes for mainland China

For Direct clients with the Windows home region set to `CN`, the stable feed can supply optional routes for the same signed GitHub Release asset. The client checks the architecture-specific SHA-256 and publisher before marking the installer ready.

| Optional field in `stable.json` | Meaning |
| --- | --- |
| `chinaMirrorHosts` | Ordered subset of `gh-proxy.org`, `ghfast.top`, and `v4.gh-proxy.org`. Omitting it uses that default order. An empty list disables public mirrors for this manifest. |
| `chinaDownloadUrl` and `arm64ChinaDownloadUrl` | HTTPS URLs for DeskBox-hosted x64 and ARM64 copies. Use a `deskbox.fun` host and the original installer filename. A configured copy is the first fallback after GitHub. |

Automatic downloads and user-initiated downloads start at the original URL. Each download can switch automatically twice. Users can also select an available route from the download progress panel. To retire a public route for a release, omit its hostname from an explicit list. Verify both architectures with a full-file hash and a nonzero byte range before enabling a new route.

## Windows 11 Smart App Control (SAC) Considerations

On Windows 11 systems where **Smart App Control (SAC)** is in enforcement mode:

- **DeskBox `1.6.3` and later**: Official Direct installers and all bundled first-party `.exe`/`.dll` binaries carry valid Certum Authenticode signatures trusted by Windows Code Integrity and run directly under SAC without disabling system protections.
- **Historical unsigned releases (`1.6.2` and earlier) or custom local builds**: Unsigned binaries whose hashes have not accumulated cloud reputation in Microsoft's Intelligent Security Graph (ISG) may be blocked by SAC (`ERROR_SYSTEM_INTEGRITY_POLICY_VIOLATION` / Win32 `4551` and `ERROR_SYSTEM_INTEGRITY_REPUTATION_*`). Users encountering this on older versions should install the latest signed release (`1.6.3+`) or use the Microsoft Store (`MSIX`) edition rather than turning off Smart App Control (which cannot be re-enabled without resetting Windows). `DeskBox.Updater` retains `blocked-by-policy` diagnostics as defense in depth.

## Privacy Statement

DeskBox is a local-first desktop application and will not transfer user information to external networked systems unless explicitly requested by the user or operator (such as weather queries, user-configured WebDAV backups, update checks, or explicitly submitted feedback/diagnostic packages).
