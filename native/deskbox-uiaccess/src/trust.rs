use std::{
    ffi::{OsStr, OsString, c_void},
    fs::{File, OpenOptions},
    mem::{offset_of, size_of, zeroed},
    os::windows::{
        ffi::{OsStrExt, OsStringExt},
        fs::OpenOptionsExt,
        io::AsRawHandle,
    },
    path::{Component, Path, PathBuf},
    ptr::{null, null_mut},
};

use windows::{
    Win32::{
        Foundation::{CloseHandle, HANDLE, INVALID_HANDLE_VALUE},
        Security::{GetTokenInformation, TOKEN_QUERY, TokenUIAccess},
        Storage::FileSystem::{
            FILE_ATTRIBUTE_REPARSE_POINT, FILE_SHARE_READ, GetFileAttributesW,
            INVALID_FILE_ATTRIBUTES,
        },
        System::{
            Com::CoTaskMemFree,
            LibraryLoader::GetModuleFileNameW,
            Threading::{
                GetCurrentProcess, OpenProcessToken, PROCESS_NAME_WIN32,
                QueryFullProcessImageNameW,
            },
        },
        UI::Shell::{
            FOLDERID_ProgramFiles, FOLDERID_ProgramFilesX86, FOLDERID_System,
            KF_FLAG_DONT_VERIFY, SHGetKnownFolderPath,
        },
    },
    core::{GUID, PCWSTR, PWSTR},
};

const EXPECTED_SIGNER_CN: &str = "Tianyu Zhu";
const EXPECTED_SIGNER_COUNTRY: &str = "CN";
const OID_COMMON_NAME: &[u8] = b"2.5.4.3\0";
const OID_COUNTRY_NAME: &[u8] = b"2.5.4.6\0";
const OID_PKIX_KP_CODE_SIGNING: &[u8] = b"1.3.6.1.5.5.7.3.3\0";

// Official Certum Root CA SPKI SHA-256 hashes:
// - 6B3B57E9EC88D1BB3D01637FF33C7698B3C9758255E9F01EA9178F3E7F3B2B52
// - AA2630A7B617B04D0A294BAB7A8CAAA5016E6DBE604837A83A85719FAB667EB5
// - 681DC482C296C8402C6EBB20E68309A3BC846523AE34B984A84EE697A3312DB7
const TRUSTED_CERTUM_ROOT_SPKI_SHA256: [[u8; 32]; 3] = [
    [
        0x6B, 0x3B, 0x57, 0xE9, 0xEC, 0x88, 0xD1, 0xBB, 0x3D, 0x01, 0x63, 0x7F, 0xF3, 0x3C,
        0x76, 0x98, 0xB3, 0xC9, 0x75, 0x82, 0x55, 0xE9, 0xF0, 0x1E, 0xA9, 0x17, 0x8F, 0x3E,
        0x7F, 0x3B, 0x2B, 0x52,
    ],
    [
        0xAA, 0x26, 0x30, 0xA7, 0xB6, 0x17, 0xB0, 0x4D, 0x0A, 0x29, 0x4B, 0xAB, 0x7A, 0x8C,
        0xAA, 0xA5, 0x01, 0x6E, 0x6D, 0xBE, 0x60, 0x48, 0x37, 0xA8, 0x3A, 0x85, 0x71, 0x9F,
        0xAB, 0x66, 0x7E, 0xB5,
    ],
    [
        0x68, 0x1D, 0xC4, 0x82, 0xC2, 0x96, 0xC8, 0x40, 0x2C, 0x6E, 0xBB, 0x20, 0xE6, 0x83,
        0x09, 0xA3, 0xBC, 0x84, 0x65, 0x23, 0xAE, 0x34, 0xB9, 0x84, 0xA8, 0x4E, 0xE6, 0x97,
        0xA3, 0x31, 0x2D, 0xB7,
    ],
];

// Official Certum Root CA SHA-1 thumbprints:
// - D3DD483E2BBF4C05E8AF10F5FA7626CFD3DC3092
// - 07E032E020B72C3F192F0628A2593A19A70F069E
// - C88344C018AE9FCCF187B78F22D1C5D74584BAE5
// - FE7696567BE03A22C6A0C268C1C6C3046522422B
const TRUSTED_CERTUM_ROOT_SHA1: [[u8; 20]; 4] = [
    [
        0xD3, 0xDD, 0x48, 0x3E, 0x2B, 0xBF, 0x4C, 0x05, 0xE8, 0xAF, 0x10, 0xF5, 0xFA, 0x76,
        0x26, 0xCF, 0xD3, 0xDC, 0x30, 0x92,
    ],
    [
        0x07, 0xE0, 0x32, 0xE0, 0x20, 0xB7, 0x2C, 0x3F, 0x19, 0x2F, 0x06, 0x28, 0xA2, 0x59,
        0x3A, 0x19, 0xA7, 0x0F, 0x06, 0x9E,
    ],
    [
        0xC8, 0x83, 0x44, 0xC0, 0x18, 0xAE, 0x9F, 0xCC, 0xF1, 0x87, 0xB7, 0x8F, 0x22, 0xD1,
        0xC5, 0xD7, 0x45, 0x84, 0xBA, 0xE5,
    ],
    [
        0xFE, 0x76, 0x96, 0x56, 0x7B, 0xE0, 0x3A, 0x22, 0xC6, 0xA0, 0xC2, 0x68, 0xC1, 0xC6,
        0xC3, 0x04, 0x65, 0x22, 0x42, 0x2B,
    ],
];

const WINTRUST_ACTION_GENERIC_VERIFY_V2: GUID = GUID::from_values(
    0x00AAC56B,
    0xCD44,
    0x11D0,
    [0x8C, 0xC2, 0x00, 0xC0, 0x4F, 0xC2, 0x95, 0xEE],
);

const WTD_UI_NONE: u32 = 2;
const WTD_REVOKE_NONE: u32 = 0;
const WTD_CHOICE_FILE: u32 = 1;
const WTD_STATEACTION_VERIFY: u32 = 1;
const WTD_STATEACTION_CLOSE: u32 = 2;
const WTD_SAFER_FLAG: u32 = 0x0000_0100;

const X509_ASN_ENCODING: u32 = 0x0000_0001;
const X509_PUBLIC_KEY_INFO_STRUCT_TYPE: *const u8 = 8usize as *const u8;
const CERT_FIND_EXT_ONLY_ENHKEY_USAGE_FLAG: u32 = 0x0000_0002;
const CERT_NAME_ATTR_TYPE: u32 = 3;
const CERT_HASH_PROP_ID: u32 = 3;

const VOLUME_NAME_DOS: u32 = 0x0;
const FILE_FLAG_BACKUP_SEMANTICS_RAW: u32 = 0x0200_0000;
const FILE_SHARE_ALL_RAW: u32 = 0x0000_0007;
const CSTR_EQUAL: i32 = 2;

pub const PASTE_LEASE_TTL_MS: u64 = 30_000;

/// Consumes (`take()`) a one-shot clipboard paste lease and validates that the
/// target window matches the leased foreground HWND within `PASTE_LEASE_TTL_MS`.
pub fn validate_and_consume_paste_lease(
    lease_slot: &mut Option<(isize, u64)>,
    target_hwnd: isize,
    now_ms: u64,
) -> bool {
    let Some((lease_hwnd, captured_ms)) = lease_slot.take() else {
        return false;
    };
    target_hwnd != 0
        && lease_hwnd != 0
        && lease_hwnd == target_hwnd
        && now_ms.saturating_sub(captured_ms) <= PASTE_LEASE_TTL_MS
}

const BCRYPT_SHA256_ALG_UTF16: &[u16] = &[
    b'S' as u16,
    b'H' as u16,
    b'A' as u16,
    b'2' as u16,
    b'5' as u16,
    b'6' as u16,
    0,
];

#[repr(C)]
#[derive(Clone, Copy)]
struct WinFileTime {
    dw_low_date_time: u32,
    dw_high_date_time: u32,
}

#[repr(C)]
struct WinTrustFileInfo {
    cb_struct: u32,
    pcwsz_file_path: *const u16,
    h_file: isize,
    pg_known_subject: *const GUID,
}

#[repr(C)]
struct WinTrustData {
    cb_struct: u32,
    p_policy_callback_data: *mut c_void,
    p_sip_client_data: *mut c_void,
    dw_ui_choice: u32,
    fdw_revocation_checks: u32,
    dw_union_choice: u32,
    p_file: *mut WinTrustFileInfo,
    dw_state_action: u32,
    h_wvt_state_data: isize,
    pwsz_url_reference: *mut u16,
    dw_prov_flags: u32,
    dw_ui_context: u32,
    p_signature_settings: *mut c_void,
}

#[repr(C)]
struct CryptDataBlob {
    cb_data: u32,
    pb_data: *mut u8,
}

#[repr(C)]
struct CryptBitBlob {
    cb_data: u32,
    pb_data: *mut u8,
    c_unused_bits: u32,
}

#[repr(C)]
struct CryptAlgorithmIdentifier {
    psz_obj_id: *mut u8,
    parameters: CryptDataBlob,
}

#[repr(C)]
struct CertPublicKeyInfo {
    algorithm: CryptAlgorithmIdentifier,
    public_key: CryptBitBlob,
}

#[repr(C)]
struct CertInfo {
    dw_version: u32,
    serial_number: CryptDataBlob,
    signature_algorithm: CryptAlgorithmIdentifier,
    issuer: CryptDataBlob,
    not_before: WinFileTime,
    not_after: WinFileTime,
    subject: CryptDataBlob,
    subject_public_key_info: CertPublicKeyInfo,
}

#[repr(C)]
struct CertContext {
    dw_cert_encoding_type: u32,
    pb_cert_encoded: *const u8,
    cb_cert_encoded: u32,
    p_cert_info: *const CertInfo,
    h_cert_store: *mut c_void,
}

#[repr(C)]
struct CryptProviderCert {
    cb_struct: u32,
    p_cert: *const CertContext,
    f_commercial: i32,
    f_trusted_root: i32,
    f_self_signed: i32,
    f_test_cert: i32,
    dw_revoked_reason: u32,
    dw_confidence: u32,
    dw_error: u32,
    p_trust_list_context: *const c_void,
    f_trust_list_signer_cert: i32,
    p_ctl_context: *const c_void,
    dw_ctl_error: u32,
    f_is_cyclic: i32,
    p_chain_element: *const c_void,
}

#[repr(C)]
struct CryptProviderSgnr {
    cb_struct: u32,
    sft_verify_as_of: WinFileTime,
    cs_cert_chain: u32,
    pas_cert_chain: *mut CryptProviderCert,
    dw_signer_type: u32,
    ps_signer: *mut c_void,
    dw_error: u32,
    cs_counter_signers: u32,
    pas_counter_signers: *mut CryptProviderSgnr,
    p_chain_context: *const c_void,
}

#[cfg(target_pointer_width = "64")]
const _: () = {
    assert!(size_of::<WinTrustFileInfo>() == 32);
    assert!(size_of::<WinTrustData>() == 88);

    assert!(offset_of!(CryptProviderSgnr, cb_struct) == 0);
    assert!(offset_of!(CryptProviderSgnr, sft_verify_as_of) == 4);
    assert!(offset_of!(CryptProviderSgnr, cs_cert_chain) == 12);
    assert!(offset_of!(CryptProviderSgnr, pas_cert_chain) == 16);
    assert!(offset_of!(CryptProviderSgnr, dw_error) == 40);
    assert!(size_of::<CryptProviderSgnr>() == 64);

    assert!(offset_of!(CryptProviderCert, cb_struct) == 0);
    assert!(offset_of!(CryptProviderCert, p_cert) == 8);
    assert!(offset_of!(CryptProviderCert, f_commercial) == 16);
    assert!(offset_of!(CryptProviderCert, f_trusted_root) == 20);
    assert!(offset_of!(CryptProviderCert, f_self_signed) == 24);
    assert!(offset_of!(CryptProviderCert, f_test_cert) == 28);
    assert!(offset_of!(CryptProviderCert, dw_error) == 40);
    assert!(size_of::<CryptProviderCert>() == 88);

    assert!(offset_of!(CertContext, p_cert_info) == 24);
    assert!(offset_of!(CertInfo, subject) == 80);
    assert!(offset_of!(CertInfo, subject_public_key_info) == 96);
};

#[repr(C)]
struct CertEnhKeyUsage {
    c_usage_identifier: u32,
    rgpsz_usage_identifier: *mut *mut u8,
}

struct WinTrustStateGuard<'a> {
    trust_data: &'a mut WinTrustData,
}

impl Drop for WinTrustStateGuard<'_> {
    fn drop(&mut self) {
        self.trust_data.dw_state_action = WTD_STATEACTION_CLOSE;
        unsafe {
            let _ = WinVerifyTrust(
                -1isize,
                &WINTRUST_ACTION_GENERIC_VERIFY_V2,
                self.trust_data,
            );
        }
    }
}

#[derive(Debug, Clone, PartialEq, Eq)]
pub(crate) struct VerifiedChainClaims {
    pub win_trust_status: i32,
    pub signer_error: u32,
    pub chain_len: u32,
    pub leaf_error: u32,
    pub root_error: u32,
    pub leaf_is_test_cert: bool,
    pub root_is_test_cert: bool,
    pub root_is_trusted: bool,
    pub leaf_has_code_signing_eku: bool,
    pub leaf_cn: Option<String>,
    pub leaf_country: Option<String>,
    pub root_spki_sha256: Option<[u8; 32]>,
    pub root_sha1: Option<[u8; 20]>,
}

#[link(name = "kernel32")]
unsafe extern "system" {
    fn GetFinalPathNameByHandleW(
        h_file: HANDLE,
        lpsz_file_path: *mut u16,
        cch_file_path: u32,
        dw_flags: u32,
    ) -> u32;

    fn CompareStringOrdinal(
        lp_string1: *const u16,
        cch_count1: i32,
        lp_string2: *const u16,
        cch_count2: i32,
        b_ignore_case: i32,
    ) -> i32;
}

#[link(name = "wintrust")]
unsafe extern "system" {
    fn WinVerifyTrust(
        hwnd: isize,
        pg_action_id: *const GUID,
        p_wvt_data: *mut WinTrustData,
    ) -> i32;

    fn WTHelperProvDataFromStateData(h_state_data: isize) -> *mut c_void;

    fn WTHelperGetProvSignerFromChain(
        p_prov_data: *mut c_void,
        idx_signer: u32,
        f_counter_signer: i32,
        idx_counter_signer: u32,
    ) -> *mut CryptProviderSgnr;

    fn WTHelperGetProvCertFromChain(
        p_sgnr: *mut CryptProviderSgnr,
        idx_cert: u32,
    ) -> *mut CryptProviderCert;
}

#[link(name = "crypt32")]
unsafe extern "system" {
    fn CertGetNameStringW(
        p_cert_context: *const CertContext,
        dw_type: u32,
        dw_flags: u32,
        pv_type_para: *const c_void,
        psz_name_string: *mut u16,
        cch_name_string: u32,
    ) -> u32;

    fn CertGetEnhancedKeyUsage(
        p_cert_context: *const CertContext,
        dw_flags: u32,
        p_usage: *mut CertEnhKeyUsage,
        pcb_usage: *mut u32,
    ) -> i32;

    fn CertGetCertificateContextProperty(
        p_cert_context: *const CertContext,
        dw_prop_id: u32,
        pv_data: *mut u8,
        pcb_data: *mut u32,
    ) -> i32;

    fn CryptEncodeObjectEx(
        dw_cert_encoding_type: u32,
        lpsz_struct_type: *const u8,
        pv_struct_info: *const c_void,
        dw_flags: u32,
        p_encode_para: *const c_void,
        pv_encoded: *mut c_void,
        pcb_encoded: *mut u32,
    ) -> i32;

    fn CryptHashCertificate2(
        pwsz_cng_hash_algid: *const u16,
        dw_flags: u32,
        pv_reserved: *mut c_void,
        pb_encoded: *const u8,
        cb_encoded: u32,
        pb_computed_hash: *mut u8,
        pcb_computed_hash: *mut u32,
    ) -> i32;
}

pub fn current_process_has_uiaccess() -> bool {
    unsafe {
        let mut token = HANDLE::default();
        if OpenProcessToken(GetCurrentProcess(), TOKEN_QUERY, &mut token).is_err() {
            return false;
        }
        let mut ui_access: u32 = 0;
        let mut return_len: u32 = 0;
        let ok = GetTokenInformation(
            token,
            TokenUIAccess,
            Some((&mut ui_access as *mut u32).cast()),
            size_of::<u32>() as u32,
            &mut return_len,
        )
        .is_ok();
        let _ = CloseHandle(token);
        ok && ui_access != 0
    }
}

pub fn verify_parent_and_self(parent_process: HANDLE) -> bool {
    let Some(raw_self_path) = query_self_image_path() else {
        return false;
    };
    let Some(raw_parent_path) = query_process_image_path(parent_process) else {
        return false;
    };

    if has_reparse_point_in_hierarchy(&raw_self_path)
        || has_reparse_point_in_hierarchy(&raw_parent_path)
    {
        return false;
    }

    // Open locked read-only File handles (FILE_SHARE_READ only, blocking concurrent
    // write/rename/delete) and normalize paths directly from the opened kernel file
    // handles via GetFinalPathNameByHandleW before WinVerifyTrust inspects the exact
    // same handle.
    let Some((self_file, self_path)) = open_locked_and_normalize_executable(&raw_self_path) else {
        return false;
    };
    let Some((parent_file, parent_path)) = open_locked_and_normalize_executable(&raw_parent_path)
    else {
        return false;
    };

    let Some(self_name) = self_path.file_name() else {
        return false;
    };
    let Some(parent_name) = parent_path.file_name() else {
        return false;
    };

    if !os_str_equals_ordinal_ignore_case(self_name, OsStr::new("DeskBox.UIAccess.exe"))
        || !os_str_equals_ordinal_ignore_case(parent_name, OsStr::new("DeskBox.exe"))
    {
        return false;
    }

    let Some(self_dir) = self_path.parent() else {
        return false;
    };
    let Some(parent_dir) = parent_path.parent() else {
        return false;
    };

    if !paths_equal_case_insensitive(self_dir, parent_dir) {
        return false;
    }

    if !is_under_trusted_system_directory(&self_path)
        || !is_under_trusted_system_directory(&parent_path)
    {
        return false;
    }

    if has_reparse_point_in_hierarchy(&self_path) || has_reparse_point_in_hierarchy(&parent_path) {
        return false;
    }

    let self_wide = to_wide_null(&self_path);
    let parent_wide = to_wide_null(&parent_path);

    unsafe {
        verify_locked_file(&self_file, &self_wide)
            && verify_locked_file(&parent_file, &parent_wide)
    }
}

fn open_locked_and_normalize_executable(path: &Path) -> Option<(File, PathBuf)> {
    let file = OpenOptions::new()
        .read(true)
        .share_mode(FILE_SHARE_READ.0)
        .open(path)
        .ok()?;
    let raw_handle = HANDLE(file.as_raw_handle());
    let final_path = normalize_path_by_handle(raw_handle)?;
    Some((file, final_path))
}

fn normalize_directory_path(dir: &Path) -> PathBuf {
    if let Ok(dir_handle) = OpenOptions::new()
        .access_mode(0)
        .share_mode(FILE_SHARE_ALL_RAW)
        .custom_flags(FILE_FLAG_BACKUP_SEMANTICS_RAW)
        .open(dir)
    {
        let raw_handle = HANDLE(dir_handle.as_raw_handle());
        if let Some(normalized) = normalize_path_by_handle(raw_handle) {
            return normalized;
        }
    }

    let wide: Vec<u16> = dir.as_os_str().encode_wide().collect();
    strip_extended_dos_prefix(&wide)
}

fn normalize_path_by_handle(handle: HANDLE) -> Option<PathBuf> {
    if handle.is_invalid() || handle == INVALID_HANDLE_VALUE {
        return None;
    }

    let mut buf = vec![0u16; 1024];
    loop {
        let len = unsafe {
            GetFinalPathNameByHandleW(
                handle,
                buf.as_mut_ptr(),
                buf.len() as u32,
                VOLUME_NAME_DOS,
            )
        } as usize;
        if len == 0 {
            return None;
        }
        if len < buf.len() {
            return Some(strip_extended_dos_prefix(&buf[..len]));
        }
        if len >= 32768 || buf.len() >= 32768 {
            return None;
        }
        buf.resize(len + 1, 0);
    }
}

pub(crate) fn strip_extended_dos_prefix(wide: &[u16]) -> PathBuf {
    const EXT_PREFIX: [u16; 4] = [b'\\' as u16, b'\\' as u16, b'?' as u16, b'\\' as u16];
    const UNC_PART: [u16; 4] = [b'U' as u16, b'N' as u16, b'C' as u16, b'\\' as u16];

    if wide.len() >= 8
        && wide[..4] == EXT_PREFIX
        && wide_equals_ordinal_ignore_case(&wide[4..8], &UNC_PART)
    {
        let mut unc = Vec::with_capacity(2 + (wide.len() - 8));
        unc.push(b'\\' as u16);
        unc.push(b'\\' as u16);
        unc.extend_from_slice(&wide[8..]);
        return PathBuf::from(OsString::from_wide(&unc));
    }

    if wide.len() >= 4 && wide[..4] == EXT_PREFIX {
        return PathBuf::from(OsString::from_wide(&wide[4..]));
    }

    PathBuf::from(OsString::from_wide(wide))
}

fn wide_equals_ordinal_ignore_case(left: &[u16], right: &[u16]) -> bool {
    let Ok(l_len) = i32::try_from(left.len()) else {
        return false;
    };
    let Ok(r_len) = i32::try_from(right.len()) else {
        return false;
    };
    if l_len != r_len {
        return false;
    }
    if l_len == 0 {
        return true;
    }
    unsafe { CompareStringOrdinal(left.as_ptr(), l_len, right.as_ptr(), r_len, 1) == CSTR_EQUAL }
}

fn os_str_equals_ordinal_ignore_case(left: &OsStr, right: &OsStr) -> bool {
    let l_wide: Vec<u16> = left.encode_wide().collect();
    let r_wide: Vec<u16> = right.encode_wide().collect();
    wide_equals_ordinal_ignore_case(&l_wide, &r_wide)
}

fn query_self_image_path() -> Option<PathBuf> {
    let mut buf = vec![0u16; 1024];
    loop {
        let len = unsafe { GetModuleFileNameW(None, &mut buf) } as usize;
        if len == 0 {
            return None;
        }
        if len < buf.len() {
            return Some(strip_extended_dos_prefix(&buf[..len]));
        }
        if buf.len() >= 32768 {
            return None;
        }
        buf.resize(buf.len() * 2, 0);
    }
}

fn query_process_image_path(process: HANDLE) -> Option<PathBuf> {
    let mut buf = vec![0u16; 1024];
    loop {
        let mut size = buf.len() as u32;
        let ok = unsafe {
            QueryFullProcessImageNameW(
                process,
                PROCESS_NAME_WIN32,
                PWSTR(buf.as_mut_ptr()),
                &mut size,
            )
            .is_ok()
        };
        if ok && (size as usize) > 0 && (size as usize) < buf.len() {
            return Some(strip_extended_dos_prefix(&buf[..size as usize]));
        }
        if buf.len() >= 32768 {
            return None;
        }
        buf.resize(buf.len() * 2, 0);
    }
}

fn known_folder_path(folder_id: &GUID) -> Option<PathBuf> {
    unsafe {
        let raw: PWSTR = SHGetKnownFolderPath(folder_id, KF_FLAG_DONT_VERIFY, None).ok()?;
        let mut len = 0usize;
        while *raw.0.add(len) != 0 {
            len += 1;
        }
        let slice = std::slice::from_raw_parts(raw.0, len);
        let os = OsString::from_wide(slice);
        CoTaskMemFree(Some(raw.0.cast()));
        if os.is_empty() {
            None
        } else {
            Some(normalize_directory_path(Path::new(&os)))
        }
    }
}

fn is_under_trusted_system_directory(candidate: &Path) -> bool {
    if has_relative_navigation_components(candidate) {
        return false;
    }

    let roots = [
        known_folder_path(&FOLDERID_ProgramFiles),
        known_folder_path(&FOLDERID_ProgramFilesX86),
        known_folder_path(&FOLDERID_System),
    ];

    roots
        .iter()
        .flatten()
        .any(|root| is_strict_descendant_case_insensitive(candidate, root))
}

fn has_relative_navigation_components(path: &Path) -> bool {
    path.components()
        .any(|c| matches!(c, Component::CurDir | Component::ParentDir))
}

fn normalized_wide_components(path: &Path) -> Option<Vec<Vec<u16>>> {
    let raw_wide: Vec<u16> = path.as_os_str().encode_wide().collect();
    let stripped = strip_extended_dos_prefix(&raw_wide);
    if has_relative_navigation_components(&stripped) {
        return None;
    }

    let comps: Vec<Vec<u16>> = stripped
        .components()
        .map(|c| c.as_os_str().encode_wide().collect())
        .collect();
    if comps.is_empty() {
        None
    } else {
        Some(comps)
    }
}

pub fn is_strict_descendant_case_insensitive(candidate: &Path, root: &Path) -> bool {
    let Some(cand_comps) = normalized_wide_components(candidate) else {
        return false;
    };
    let Some(root_comps) = normalized_wide_components(root) else {
        return false;
    };

    if cand_comps.len() <= root_comps.len() {
        return false;
    }

    cand_comps[..root_comps.len()]
        .iter()
        .zip(root_comps.iter())
        .all(|(c, r)| wide_equals_ordinal_ignore_case(c, r))
}

fn paths_equal_case_insensitive(left: &Path, right: &Path) -> bool {
    let Some(l) = normalized_wide_components(left) else {
        return false;
    };
    let Some(r) = normalized_wide_components(right) else {
        return false;
    };

    l.len() == r.len()
        && l.iter()
            .zip(r.iter())
            .all(|(lc, rc)| wide_equals_ordinal_ignore_case(lc, rc))
}

fn to_wide_null(path: &Path) -> Vec<u16> {
    let mut wide: Vec<u16> = path.as_os_str().encode_wide().collect();
    wide.push(0);
    wide
}

fn has_reparse_point_in_hierarchy(path: &Path) -> bool {
    let mut current = Some(path);
    while let Some(p) = current {
        let wide = to_wide_null(p);
        let attrs = unsafe { GetFileAttributesW(PCWSTR(wide.as_ptr())) };
        if attrs == INVALID_FILE_ATTRIBUTES {
            return true;
        }
        if (attrs & FILE_ATTRIBUTE_REPARSE_POINT.0) != 0 {
            return true;
        }
        let parent = p.parent();
        if parent == Some(p) {
            break;
        }
        current = parent;
    }
    false
}

pub fn verify_authenticode_official_binary(path: &Path) -> bool {
    let Some((file, normalized_path)) = open_locked_and_normalize_executable(path) else {
        return false;
    };
    let wide_path = to_wide_null(&normalized_path);
    unsafe { verify_locked_file(&file, &wide_path) }
}

unsafe fn verify_locked_file(locked_file: &File, wide_path: &[u16]) -> bool {
    let Some(claims) = (unsafe { extract_verified_chain_claims(locked_file, wide_path) }) else {
        return false;
    };
    evaluate_official_chain_policy(&claims)
}

unsafe fn extract_verified_chain_claims(
    locked_file: &File,
    wide_path: &[u16],
) -> Option<VerifiedChainClaims> {
    let mut file_info = WinTrustFileInfo {
        cb_struct: size_of::<WinTrustFileInfo>() as u32,
        pcwsz_file_path: wide_path.as_ptr(),
        h_file: locked_file.as_raw_handle() as isize,
        pg_known_subject: null(),
    };

    let mut trust_data: WinTrustData = unsafe { zeroed() };
    trust_data.cb_struct = size_of::<WinTrustData>() as u32;
    trust_data.dw_ui_choice = WTD_UI_NONE;
    trust_data.fdw_revocation_checks = WTD_REVOKE_NONE;
    trust_data.dw_union_choice = WTD_CHOICE_FILE;
    trust_data.p_file = &mut file_info;
    trust_data.dw_state_action = WTD_STATEACTION_VERIFY;
    trust_data.dw_prov_flags = WTD_SAFER_FLAG;

    let status = unsafe {
        WinVerifyTrust(-1isize, &WINTRUST_ACTION_GENERIC_VERIFY_V2, &mut trust_data)
    };

    // Keep WTD_STATEACTION_VERIFY open while inspecting the WinVerifyTrust-validated
    // (RFC 3161 timestamp-honoring) chain, and ALWAYS release state data on drop.
    let state_guard = WinTrustStateGuard {
        trust_data: &mut trust_data,
    };

    if status != 0 {
        return None;
    }

    let h_state_data = state_guard.trust_data.h_wvt_state_data;
    if h_state_data == 0 {
        return None;
    }

    let p_prov_data = unsafe { WTHelperProvDataFromStateData(h_state_data) };
    if p_prov_data.is_null() {
        return None;
    }

    let p_prov_signer = unsafe { WTHelperGetProvSignerFromChain(p_prov_data, 0, 0, 0) };
    if p_prov_signer.is_null() {
        return None;
    }

    let prov_signer = unsafe { &*p_prov_signer };
    let chain_len = prov_signer.cs_cert_chain;
    if chain_len == 0 {
        return None;
    }

    let p_leaf_prov_cert = unsafe { WTHelperGetProvCertFromChain(p_prov_signer, 0) };
    let p_root_prov_cert =
        unsafe { WTHelperGetProvCertFromChain(p_prov_signer, chain_len - 1) };
    if p_leaf_prov_cert.is_null() || p_root_prov_cert.is_null() {
        return None;
    }

    let leaf_prov = unsafe { &*p_leaf_prov_cert };
    let root_prov = unsafe { &*p_root_prov_cert };
    if leaf_prov.p_cert.is_null() || root_prov.p_cert.is_null() {
        return None;
    }

    let leaf_cert = leaf_prov.p_cert;
    let root_cert = root_prov.p_cert;

    let has_non_empty_subject = unsafe {
        let cert_ctx = &*leaf_cert;
        !cert_ctx.p_cert_info.is_null() && (*cert_ctx.p_cert_info).subject.cb_data > 0
    };

    let (leaf_cn, leaf_country) = if has_non_empty_subject {
        (
            unsafe { read_cert_rdn_attr(leaf_cert, OID_COMMON_NAME) },
            unsafe { read_cert_rdn_attr(leaf_cert, OID_COUNTRY_NAME) },
        )
    } else {
        (None, None)
    };

    let leaf_has_code_signing_eku = unsafe { cert_has_code_signing_eku(leaf_cert) };
    let root_spki_sha256 = unsafe { read_cert_spki_sha256(root_cert) };
    let root_sha1 = unsafe { read_cert_sha1_thumbprint(root_cert) };

    Some(VerifiedChainClaims {
        win_trust_status: status,
        signer_error: prov_signer.dw_error,
        chain_len,
        leaf_error: leaf_prov.dw_error,
        root_error: root_prov.dw_error,
        leaf_is_test_cert: leaf_prov.f_test_cert != 0,
        root_is_test_cert: root_prov.f_test_cert != 0,
        root_is_trusted: root_prov.f_trusted_root != 0,
        leaf_has_code_signing_eku,
        leaf_cn,
        leaf_country,
        root_spki_sha256,
        root_sha1,
    })
}

pub(crate) fn evaluate_official_chain_policy(claims: &VerifiedChainClaims) -> bool {
    if claims.win_trust_status != 0
        || claims.signer_error != 0
        || claims.chain_len < 2
        || claims.leaf_error != 0
        || claims.root_error != 0
    {
        return false;
    }

    if claims.leaf_is_test_cert || claims.root_is_test_cert || !claims.root_is_trusted {
        return false;
    }

    if !claims.leaf_has_code_signing_eku {
        return false;
    }

    if claims.leaf_cn.as_deref() != Some(EXPECTED_SIGNER_CN)
        || claims.leaf_country.as_deref() != Some(EXPECTED_SIGNER_COUNTRY)
    {
        return false;
    }

    let spki_pinned = claims
        .root_spki_sha256
        .is_some_and(|spki| TRUSTED_CERTUM_ROOT_SPKI_SHA256.contains(&spki));
    let sha1_pinned = claims
        .root_sha1
        .is_some_and(|sha1| TRUSTED_CERTUM_ROOT_SHA1.contains(&sha1));

    spki_pinned || sha1_pinned
}

unsafe fn read_cert_rdn_attr(cert: *const CertContext, oid_ascii_nul: &[u8]) -> Option<String> {
    let needed = unsafe {
        CertGetNameStringW(
            cert,
            CERT_NAME_ATTR_TYPE,
            0,
            oid_ascii_nul.as_ptr().cast(),
            null_mut(),
            0,
        )
    };
    if needed <= 1 || needed > 512 {
        return None;
    }
    let mut buf = vec![0u16; needed as usize];
    let written = unsafe {
        CertGetNameStringW(
            cert,
            CERT_NAME_ATTR_TYPE,
            0,
            oid_ascii_nul.as_ptr().cast(),
            buf.as_mut_ptr(),
            needed,
        )
    };
    if written <= 1 {
        return None;
    }
    Some(String::from_utf16_lossy(&buf[..(written as usize - 1)]))
}

unsafe fn cert_has_code_signing_eku(cert: *const CertContext) -> bool {
    let mut len: u32 = 0;
    if unsafe {
        CertGetEnhancedKeyUsage(
            cert,
            CERT_FIND_EXT_ONLY_ENHKEY_USAGE_FLAG,
            null_mut(),
            &mut len,
        )
    } == 0
        || len == 0
        || len > 16384
    {
        return false;
    }
    let mut buf = vec![0u8; len as usize];
    let usage_ptr = buf.as_mut_ptr().cast::<CertEnhKeyUsage>();
    if unsafe {
        CertGetEnhancedKeyUsage(
            cert,
            CERT_FIND_EXT_ONLY_ENHKEY_USAGE_FLAG,
            usage_ptr,
            &mut len,
        )
    } == 0
    {
        return false;
    }

    let usage = unsafe { &*usage_ptr };
    if usage.c_usage_identifier == 0 || usage.rgpsz_usage_identifier.is_null() {
        return false;
    }

    let expected_oid = &OID_PKIX_KP_CODE_SIGNING[..OID_PKIX_KP_CODE_SIGNING.len() - 1];
    for i in 0..(usage.c_usage_identifier as usize) {
        let oid_ptr = unsafe { *usage.rgpsz_usage_identifier.add(i) };
        if oid_ptr.is_null() {
            continue;
        }
        let mut oid_len = 0usize;
        while oid_len < 128 && unsafe { *oid_ptr.add(oid_len) } != 0 {
            oid_len += 1;
        }
        let oid_bytes = unsafe { std::slice::from_raw_parts(oid_ptr, oid_len) };
        if oid_bytes == expected_oid {
            return true;
        }
    }
    false
}

unsafe fn read_cert_spki_sha256(cert: *const CertContext) -> Option<[u8; 32]> {
    if cert.is_null() {
        return None;
    }
    let cert_ctx = unsafe { &*cert };
    if cert_ctx.p_cert_info.is_null() {
        return None;
    }
    let cert_info = unsafe { &*cert_ctx.p_cert_info };

    let mut der_len: u32 = 0;
    if unsafe {
        CryptEncodeObjectEx(
            X509_ASN_ENCODING,
            X509_PUBLIC_KEY_INFO_STRUCT_TYPE,
            (&cert_info.subject_public_key_info as *const CertPublicKeyInfo).cast(),
            0,
            null(),
            null_mut(),
            &mut der_len,
        )
    } == 0
        || der_len == 0
        || der_len > 65536
    {
        return None;
    }

    let mut spki_der = vec![0u8; der_len as usize];
    if unsafe {
        CryptEncodeObjectEx(
            X509_ASN_ENCODING,
            X509_PUBLIC_KEY_INFO_STRUCT_TYPE,
            (&cert_info.subject_public_key_info as *const CertPublicKeyInfo).cast(),
            0,
            null(),
            spki_der.as_mut_ptr().cast(),
            &mut der_len,
        )
    } == 0
        || der_len == 0
        || (der_len as usize) > spki_der.len()
    {
        return None;
    }

    let mut sha256 = [0u8; 32];
    let mut hash_len = sha256.len() as u32;
    if unsafe {
        CryptHashCertificate2(
            BCRYPT_SHA256_ALG_UTF16.as_ptr(),
            0,
            null_mut(),
            spki_der.as_ptr(),
            der_len,
            sha256.as_mut_ptr(),
            &mut hash_len,
        )
    } == 0
        || hash_len != 32
    {
        return None;
    }

    Some(sha256)
}

unsafe fn read_cert_sha1_thumbprint(cert: *const CertContext) -> Option<[u8; 20]> {
    if cert.is_null() {
        return None;
    }
    let mut sha1 = [0u8; 20];
    let mut sha1_len = sha1.len() as u32;
    if unsafe {
        CertGetCertificateContextProperty(
            cert,
            CERT_HASH_PROP_ID,
            sha1.as_mut_ptr(),
            &mut sha1_len,
        )
    } == 0
        || sha1_len != 20
    {
        return None;
    }
    Some(sha1)
}

#[cfg(test)]
mod tests {
    use super::*;

    fn valid_baseline_claims() -> VerifiedChainClaims {
        VerifiedChainClaims {
            win_trust_status: 0,
            signer_error: 0,
            chain_len: 3,
            leaf_error: 0,
            root_error: 0,
            leaf_is_test_cert: false,
            root_is_test_cert: false,
            root_is_trusted: true,
            leaf_has_code_signing_eku: true,
            leaf_cn: Some("Tianyu Zhu".to_string()),
            leaf_country: Some("CN".to_string()),
            root_spki_sha256: Some(TRUSTED_CERTUM_ROOT_SPKI_SHA256[0]),
            root_sha1: None,
        }
    }

    fn decode_hex<const N: usize>(hex: &str) -> [u8; N] {
        assert_eq!(hex.len(), N * 2);
        let mut out = [0u8; N];
        for (i, slot) in out.iter_mut().enumerate() {
            *slot = u8::from_str_radix(&hex[i * 2..i * 2 + 2], 16).unwrap();
        }
        out
    }

    #[test]
    fn strict_descendant_rejects_root_itself_and_sibling_prefixes() {
        assert!(is_strict_descendant_case_insensitive(
            Path::new(r"C:\Program Files\DeskBox\DeskBox.UIAccess.exe"),
            Path::new(r"C:\Program Files")
        ));
        assert!(is_strict_descendant_case_insensitive(
            Path::new(r"c:\program files (x86)\DeskBox\DeskBox.exe"),
            Path::new(r"C:\Program Files (x86)")
        ));
        assert!(is_strict_descendant_case_insensitive(
            Path::new(r"\\?\C:\Program Files\DeskBox\DeskBox.exe"),
            Path::new(r"C:\Program Files")
        ));
        // Non-ASCII ordinal case-folding via Win32 CompareStringOrdinal(..., TRUE)
        assert!(is_strict_descendant_case_insensitive(
            Path::new("C:\\Program Files\\ÜmlautDir\\DeskBox.exe"),
            Path::new("C:\\Program Files\\ümlautdir")
        ));
        assert!(!is_strict_descendant_case_insensitive(
            Path::new(r"C:\Program Files"),
            Path::new(r"C:\Program Files")
        ));
        assert!(!is_strict_descendant_case_insensitive(
            Path::new(r"C:\Program Files_Evil\DeskBox\DeskBox.UIAccess.exe"),
            Path::new(r"C:\Program Files")
        ));
        assert!(!is_strict_descendant_case_insensitive(
            Path::new(r"C:\Users\alice\AppData\Local\Programs\DeskBox\DeskBox.UIAccess.exe"),
            Path::new(r"C:\Program Files")
        ));
    }

    #[test]
    fn strip_extended_dos_prefix_normalizes_local_and_unc_paths() {
        let local_wide: Vec<u16> = OsStr::new(r"\\?\C:\Program Files\DeskBox\DeskBox.exe")
            .encode_wide()
            .collect();
        assert_eq!(
            strip_extended_dos_prefix(&local_wide),
            PathBuf::from(r"C:\Program Files\DeskBox\DeskBox.exe")
        );

        let unc_wide: Vec<u16> = OsStr::new(r"\\?\UNC\fileserver\share\DeskBox.exe")
            .encode_wide()
            .collect();
        assert_eq!(
            strip_extended_dos_prefix(&unc_wide),
            PathBuf::from(r"\\fileserver\share\DeskBox.exe")
        );
    }

    #[test]
    fn normalize_path_by_handle_strips_extended_prefix_on_real_handle() {
        let Some(sys_root) = known_folder_path(&FOLDERID_System) else {
            return;
        };
        let kernel32 = sys_root.join("kernel32.dll");
        let Some((_file, normalized)) = open_locked_and_normalize_executable(&kernel32) else {
            panic!("expected kernel32.dll to open and normalize");
        };
        let normalized_str = normalized.to_string_lossy();
        assert!(
            !normalized_str.starts_with(r"\\?\"),
            "normalized path still had extended prefix: {normalized_str}"
        );
        assert!(is_strict_descendant_case_insensitive(&normalized, &sys_root));
    }

    #[test]
    fn policy_accepts_all_certum_spki_sha256_and_sha1_root_pins() {
        let expected_spki_hex = [
            "6B3B57E9EC88D1BB3D01637FF33C7698B3C9758255E9F01EA9178F3E7F3B2B52",
            "AA2630A7B617B04D0A294BAB7A8CAAA5016E6DBE604837A83A85719FAB667EB5",
            "681DC482C296C8402C6EBB20E68309A3BC846523AE34B984A84EE697A3312DB7",
        ];
        for hex in expected_spki_hex {
            let mut claims = valid_baseline_claims();
            claims.root_spki_sha256 = Some(decode_hex::<32>(hex));
            claims.root_sha1 = None;
            assert!(
                evaluate_official_chain_policy(&claims),
                "expected SPKI SHA-256 pin {hex} to be accepted"
            );
        }

        let expected_sha1_hex = [
            "D3DD483E2BBF4C05E8AF10F5FA7626CFD3DC3092",
            "07E032E020B72C3F192F0628A2593A19A70F069E",
            "C88344C018AE9FCCF187B78F22D1C5D74584BAE5",
            "FE7696567BE03A22C6A0C268C1C6C3046522422B",
        ];
        for hex in expected_sha1_hex {
            let mut claims = valid_baseline_claims();
            claims.root_spki_sha256 = None;
            claims.root_sha1 = Some(decode_hex::<20>(hex));
            assert!(
                evaluate_official_chain_policy(&claims),
                "expected SHA-1 thumbprint pin {hex} to be accepted"
            );
        }
    }

    #[test]
    fn policy_rejects_test_certs_untrusted_roots_missing_eku_and_subject_mismatch() {
        let mut leaf_test = valid_baseline_claims();
        leaf_test.leaf_is_test_cert = true;
        assert!(!evaluate_official_chain_policy(&leaf_test));

        let mut root_test = valid_baseline_claims();
        root_test.root_is_test_cert = true;
        assert!(!evaluate_official_chain_policy(&root_test));

        let mut untrusted_root_flag = valid_baseline_claims();
        untrusted_root_flag.root_is_trusted = false;
        assert!(!evaluate_official_chain_policy(&untrusted_root_flag));

        let mut missing_eku = valid_baseline_claims();
        missing_eku.leaf_has_code_signing_eku = false;
        assert!(!evaluate_official_chain_policy(&missing_eku));

        let mut wrong_cn = valid_baseline_claims();
        wrong_cn.leaf_cn = Some("Contoso Publisher".to_string());
        assert!(!evaluate_official_chain_policy(&wrong_cn));

        let mut wrong_case_cn = valid_baseline_claims();
        wrong_case_cn.leaf_cn = Some("tianyu zhu".to_string());
        assert!(!evaluate_official_chain_policy(&wrong_case_cn));

        let mut wrong_country = valid_baseline_claims();
        wrong_country.leaf_country = Some("US".to_string());
        assert!(!evaluate_official_chain_policy(&wrong_country));

        let mut missing_country = valid_baseline_claims();
        missing_country.leaf_country = None;
        assert!(!evaluate_official_chain_policy(&missing_country));

        let mut unpinned_root = valid_baseline_claims();
        unpinned_root.root_spki_sha256 = Some([0x11; 32]);
        unpinned_root.root_sha1 = Some([0x22; 20]);
        assert!(!evaluate_official_chain_policy(&unpinned_root));

        let mut single_cert_chain = valid_baseline_claims();
        single_cert_chain.chain_len = 1;
        assert!(!evaluate_official_chain_policy(&single_cert_chain));

        let mut signer_err = valid_baseline_claims();
        signer_err.signer_error = 0x800B_0109;
        assert!(!evaluate_official_chain_policy(&signer_err));
    }

    #[test]
    fn cng_sha256_matches_nist_test_vector() {
        let msg = b"abc";
        let mut digest = [0u8; 32];
        let mut digest_len = digest.len() as u32;
        let ok = unsafe {
            CryptHashCertificate2(
                BCRYPT_SHA256_ALG_UTF16.as_ptr(),
                0,
                null_mut(),
                msg.as_ptr(),
                msg.len() as u32,
                digest.as_mut_ptr(),
                &mut digest_len,
            )
        };
        assert_ne!(ok, 0);
        assert_eq!(digest_len, 32);
        assert_eq!(
            digest,
            decode_hex::<32>("BA7816BF8F01CFEA414140DE5DAE2223B00361A396177A9CB410FF61F20015AD")
        );
    }

    #[test]
    fn wintrust_chain_inspection_rejects_valid_non_deskbox_system_binary() {
        let Some(sys_root) = known_folder_path(&FOLDERID_System) else {
            return;
        };
        // explorer.exe carries an embedded Authenticode signature from Microsoft,
        // exercising WTHelper* chain inspection + SPKI SHA-256 + publisher pinning rejection.
        let explorer = sys_root
            .parent()
            .map(|win_dir| win_dir.join("explorer.exe"))
            .unwrap_or_else(|| sys_root.join("notepad.exe"));
        if !explorer.exists() {
            return;
        }
        assert!(!verify_authenticode_official_binary(&explorer));
    }

    #[test]
    fn wintrust_chain_inspection_accepts_staged_signed_deskbox_binaries_when_present() {
        let staged_dir = PathBuf::from(env!("CARGO_MANIFEST_DIR"))
            .join("..")
            .join("..")
            .join(".artifacts")
            .join("signed-release-win-x64")
            .join("publish");
        for name in ["DeskBox.exe", "DeskBox.UIAccess.exe", "deskbox_shell_ext.dll"] {
            let candidate = staged_dir.join(name);
            if candidate.exists() {
                assert!(
                    verify_authenticode_official_binary(&candidate),
                    "Expected official Certum signature to pass trust.rs verification for {}",
                    candidate.display()
                );
            }
        }
    }

    #[test]
    fn one_shot_paste_lease_requires_exact_hwnd_within_ttl_and_consumes_immediately() {
        let mut lease = None;
        assert!(!validate_and_consume_paste_lease(&mut lease, 0x20010, 1_000));

        lease = Some((0x20010, 10_000));
        assert!(validate_and_consume_paste_lease(&mut lease, 0x20010, 40_000));
        assert!(lease.is_none());
        // Replay with identical HWND must fail after one-shot consumption.
        assert!(!validate_and_consume_paste_lease(&mut lease, 0x20010, 40_000));

        // Expired (> 30_000ms) must reject and clear.
        lease = Some((0x20010, 10_000));
        assert!(!validate_and_consume_paste_lease(&mut lease, 0x20010, 40_001));
        assert!(lease.is_none());

        // Mismatched target HWND must reject AND consume the lease immediately.
        lease = Some((0x20010, 10_000));
        assert!(!validate_and_consume_paste_lease(&mut lease, 0x99990, 10_500));
        assert!(lease.is_none());
        assert!(!validate_and_consume_paste_lease(&mut lease, 0x20010, 10_500));
    }
}
